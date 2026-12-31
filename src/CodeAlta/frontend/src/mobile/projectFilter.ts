import { machineKey, type ProjectList, type Space } from "./contract";
import { el } from "./dom";
import { createSheet } from "./sheet";

/** A single machine's projects, qualified only when shown alongside other machines. */
export type FilterSource = Readonly<{ data: ProjectList; machine?: { id: string; name: string } }>;

type Choice = { id: string; name: string; projects: readonly string[]; machine?: string; path?: string; space?: Space | null };

/** Checking a label checks its projects. A project in several labels still has one check mark. */
function filterChoices(sources: readonly FilterSource[], selected: ReadonlySet<string>) {
  const labels: Choice[] = [], projects: Choice[] = [];
  for (const { data, machine } of sources) {
    const key = (id: string) => machineKey(machine?.id, id);
    for (const label of data.labels ?? []) {
      labels.push({ ...label, machine: machine?.name, id: key(label.id), projects: label.projects.map(key) });
    }
    for (const project of data.projects) {
      const id = key(project.id);
      projects.push({ ...project, machine: machine?.name, id, projects: [id] });
    }
  }
  projects.sort((a, b) => Number(selected.has(b.id)) - Number(selected.has(a.id)));
  return { labels, projects };
}

/** Search both sections together. A label match also shows the individual projects it would check. */
function matchesFor({ labels, projects }: ReturnType<typeof filterChoices>, query: string) {
  const text = query.trim().toLowerCase();
  const matches = (item: Choice) => [item.name, item.path, item.space?.name, item.machine].some(part => part?.toLowerCase().includes(text));
  const found = labels.filter(matches);
  const ids = new Set(found.flatMap(item => item.projects));
  for (const item of projects) if (matches(item)) ids.add(item.id);
  return { labels: new Set(found.map(item => item.id)), projects: ids };
}

/** One draft per opening. Taps leave the visible rows in place until the sheet closes. */
export function createProjectFilter(document: Document, spaceMark: (space: Space) => HTMLElement) {
  const byId = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T;
  const search = byId<HTMLInputElement>("filter-search"), done = byId("filter-done");
  const all = byId<HTMLButtonElement>("filter-all"), clear = byId<HTMLButtonElement>("filter-clear");
  const selected = new Set<string>();
  let apply: ((ids: string[]) => void) | undefined;
  const root = byId("sheet"), viewport = document.defaultView?.visualViewport;
  // The on-screen keyboard can cover the bottom of a fixed sheet without changing the layout viewport.
  function fit() {
    if (!viewport) return;
    root.style.top = `${viewport.offsetTop}px`;
    root.style.height = `${viewport.height}px`;
  }
  const sheet = createSheet(document, root, () => {
    viewport?.removeEventListener("resize", fit);
    viewport?.removeEventListener("scroll", fit);
    apply?.([...selected]);
    apply = undefined;
  });
  done.onclick = sheet.close;
  search.onkeydown = event => { if (event.key === "Enter" && !event.isComposing) search.blur(); };

  function open(sources: readonly FilterSource[], initial: readonly string[], spaces: boolean, choose: (ids: string[]) => void) {
    apply = choose;
    search.value = "";
    selected.clear();
    for (const id of initial) selected.add(id);
    const choices = filterChoices(sources, selected);
    const rows: { item: Choice; label: boolean; row: HTMLLIElement; button: HTMLButtonElement }[] = [];
    let visible = matchesFor(choices, "");

    function check(ids: Iterable<string>, on: boolean) {
      for (const id of ids) {
        if (on) selected.add(id);
        else selected.delete(id);
      }
      update();
    }

    function makeRow(item: Choice, label: boolean) {
      const row = el(document, "li"), button = el(document, "button", null, item.name);
      button.type = "button";
      button.dataset[label ? "label" : "project"] = item.id;
      const small = el(document, "small");
      if (item.machine) small.append(item.machine, " · ");
      if (spaces && item.space) small.append(spaceMark(item.space), label ? " · " : " ");
      if (label) small.append(`${item.projects.length} ${item.projects.length === 1 ? "project" : "projects"}`);
      if (item.path) small.append(item.path);
      if (small.childNodes.length) button.append(small);
      button.onclick = () => check(item.projects, !item.projects.every(id => selected.has(id)));
      row.append(button);
      rows.push({ item, label, row, button });
      return row;
    }

    function update() {
      for (const { item, label, row, button } of rows) {
        row.hidden = !(label ? visible.labels : visible.projects).has(item.id);
        const on = item.projects.every(id => selected.has(id));
        button.classList.toggle("on", on);
        button.setAttribute("aria-pressed", on ? "true" : item.projects.some(id => selected.has(id)) ? "mixed" : "false");
      }
      byId("filter-count").textContent = selected.size ? `${selected.size} selected` : "No filter";
      byId("filter-labels").hidden = !visible.labels.size;
      byId("filter-projects").hidden = !visible.projects.size;
      const note = byId("filter-note");
      note.hidden = visible.projects.size > 0;
      note.textContent = search.value.trim() ? "No matching projects or labels." : "No projects available.";
      all.disabled = !visible.projects.size || [...visible.projects].every(id => selected.has(id));
      clear.disabled = search.value.trim() ? ![...visible.projects].some(id => selected.has(id)) : !selected.size;
    }

    byId("label-list").replaceChildren(...choices.labels.map(item => makeRow(item, true)));
    byId("sheet-list").replaceChildren(...choices.projects.map(item => makeRow(item, false)));
    all.onclick = () => check(visible.projects, true);
    clear.onclick = () => check(search.value.trim() ? visible.projects : selected, false);
    search.oninput = () => {
      visible = matchesFor(choices, search.value);
      byId("filter-results").scrollTop = 0;
      update();
    };
    update();
    viewport?.addEventListener("resize", fit);
    viewport?.addEventListener("scroll", fit);
    fit();
    sheet.open(done);
    byId("filter-results").scrollTop = 0;
  }

  return { open, close: sheet.close };
}
