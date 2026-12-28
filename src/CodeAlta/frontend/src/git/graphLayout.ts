/** A commit as the graph needs it: its id and the ids of its parents, the first one first. */
export type GraphCommit = Readonly<{ id: string; parents: readonly string[] }>;

/** A line from the middle of a row to the middle of the next one, between two lanes. `soft` is the line of what is not committed. */
export type GraphLink = Readonly<{ from: number; to: number; color: number; soft?: boolean }>;

/** A row of the graph: where its commit is, and the lines that leave it for the next row. */
export type GraphRow = Readonly<{ lane: number; color: number; links: readonly GraphLink[]; merge: boolean }>;

type Lane = { id: string; color: number; soft?: boolean } | null;
type Leaving = { from: number; lane: number; color: number; soft?: boolean };

/** How many colors the lanes go through; the styles have one for each. */
export const graphColors = 8;

/**
 * Lays the history out in lanes, a page at a time: `add` takes the next commits, the newest first, and gives back all the
 * rows. A row that was given never changes, but for the lines that leave the last one, which wait for the row they go to.
 *
 * A lane is a line on its way to a commit that was not met yet. A commit takes the leftmost of the lanes that go to it,
 * and ends the others there. Its first parent goes on in its lane; two lines on their way to the same commit become one
 * at once, so that many branches that start from one commit do not each keep a lane down to it.
 */
export class GraphLayout {
  readonly rows: GraphRow[] = [];
  private lanes: Lane[] = [];
  private leaving: Leaving[] = [];
  private readonly met = new Set<string>();
  private colors = 0;

  /**
   * @param head The commit that is checked out: the first lane is kept for it and its first parents, whatever is newer.
   * @param uncommitted Whether the first row is that of the changes that are not committed, on top of `head`.
   * @param firstParent Only the first parents are followed.
   */
  constructor(head: string | null, uncommitted: boolean, private readonly firstParent: boolean) {
    if (!head) return;
    this.lanes.push({ id: head, color: this.colors++, soft: true });
    if (uncommitted) {
      this.rows.push({ lane: 0, color: 0, links: [], merge: false });
      this.leaving = [{ from: 0, lane: 0, color: 0, soft: true }];
    }
  }

  add(commits: readonly GraphCommit[]): readonly GraphRow[] {
    for (const commit of commits) this.next(commit);
    // The lines of the last row go straight down until its next row is known.
    const last = this.rows.length - 1;
    if (last >= 0) this.rows[last] = { ...this.rows[last], links: this.leaving.map(line => ({ from: line.from, to: line.lane, color: line.color, ...line.soft ? { soft: true } : {} })) };
    return this.rows;
  }

  private next(commit: GraphCommit) {
    const reached = this.lanes.flatMap((lane, index) => lane?.id === commit.id ? [index] : []);
    const ends = new Set(reached);
    const lane = reached[0] ?? this.free(0);
    const color = this.lanes[lane]?.color ?? this.colors++ % graphColors;
    // The lines that left the row before arrive: those on their way to this commit at its place, the others where they are.
    const before = this.rows.length - 1;
    if (before >= 0) this.rows[before] = { ...this.rows[before], links: this.leaving.map(line => ({ from: line.from, to: ends.has(line.lane) ? lane : line.lane, color: line.color,
      ...line.soft ? { soft: true } : {} })) };
    for (const index of reached) this.lanes[index] = null;
    this.met.add(commit.id);

    const leaving: Leaving[] = [], crossed = new Set(this.leaving.map(line => line.lane)), places = new Map<string, number>();
    // The lane kept for the head has no line until something leads to it.
    this.lanes.forEach((value, index) => { if (!value) return;
      if (!places.has(value.id)) places.set(value.id, index);
      if (crossed.has(index)) leaving.push({ from: index, lane: index, color: value.color, soft: value.soft });
    });
    // The place of the commit is taken while its other parents look for one.
    this.lanes[lane] = { id: "", color };
    const parents = (this.firstParent ? commit.parents.slice(0, 1) : commit.parents).filter((parent, index, all) => all.indexOf(parent) === index && !this.met.has(parent));
    let kept = false;
    parents.forEach((parent, index) => {
      const known = places.get(parent) ?? -1;
      if (index === 0 && commit.parents[0] === parent) {
        if (known < 0 || known > lane) {
          // The line goes on in the lane of the commit; one further right that goes to the same parent joins it.
          this.lanes[lane] = { id: parent, color };
          kept = true;
          if (known >= 0) {
            this.lanes[known] = null;
            for (const line of leaving) if (line.lane === known) line.lane = lane;
          }
          leaving.push({ from: lane, lane, color });
        } else leaving.push({ from: lane, lane: known, color });
        return;
      }
      const target = known >= 0 ? known : this.free(lane + 1);
      if (known < 0) this.lanes[target] = { id: parent, color: this.colors++ % graphColors };
      leaving.push({ from: lane, lane: target, color: this.lanes[target]!.color });
    });
    if (!kept) this.lanes[lane] = null;
    // A line that was that of the uncommitted changes, or none yet, is one of commits once a commit leads there.
    for (const line of leaving) if (line.from === lane && this.lanes[line.lane]?.soft) this.lanes[line.lane] = { ...this.lanes[line.lane]!, soft: false };
    while (this.lanes.length && !this.lanes[this.lanes.length - 1]) this.lanes.pop();
    this.leaving = leaving;
    this.rows.push({ lane, color, links: [], merge: commit.parents.length > 1 });
  }

  private free(from: number): number {
    for (let index = from; index < this.lanes.length; index++) if (!this.lanes[index]) return index;
    while (this.lanes.length < from) this.lanes.push(null);
    this.lanes.push(null);
    return this.lanes.length - 1;
  }
}

/** The lanes a range of rows uses, the lines that cross it included. */
export function laneCount(rows: readonly GraphRow[], start = 0, end = rows.length): number {
  let count = 1;
  for (let index = Math.max(0, start); index < Math.min(rows.length, end); index++) {
    count = Math.max(count, rows[index].lane + 1);
    for (const link of rows[index].links) count = Math.max(count, link.from + 1, link.to + 1);
  }
  return count;
}

/** The path of a line from the middle of a row to the middle of the next, in a drawing where `x` places a lane. */
export function linkPath(link: GraphLink, x: (lane: number) => number, top: number, height: number): string {
  const from = x(link.from), to = x(link.to), bottom = top + height;
  if (from === to) return `M${from} ${top}V${bottom}`;
  const bend = height * 0.55;
  return `M${from} ${top}C${from} ${top + bend} ${to} ${bottom - bend} ${to} ${bottom}`;
}
