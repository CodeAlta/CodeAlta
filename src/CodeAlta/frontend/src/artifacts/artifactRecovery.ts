import type { ArtifactViewOpened } from "./artifactHost";

/** How long a page that follows a change of its files runs without a problem before it takes the place of the page before. */
export const artifactSettleMilliseconds = 1200;
/** How long a page that follows a change of its files has to be read and run: one that is not by then is a page with a problem. */
export const artifactStartMilliseconds = 5000;

/** The frame of a view: what stays of a view once the host closed it, the page it drew; and what that view was trusted with. */
export type ArtifactKeptFrame = Readonly<{ token: string; url: string; trust: string }>;

/**
 * Why the page before stays shown: the new one reported a `problem`, or is `late` (it was not read and run in time);
 * null while the new one is still given its time.
 */
export type ArtifactBroken = "problem" | "late" | null;

// A page that reaches the network is not left running once its view is closed: only a page that reaches nothing stays.
const keeps = (kept: ArtifactKeptFrame | null, before: ArtifactViewOpened, good: boolean): ArtifactKeptFrame | null =>
  kept ?? (good && before.network.length === 0 ? { token: before.token, url: before.url, trust: before.trust } : null);

/**
 * The page that stays shown when the files of an artifact change and its view is opened again: the page before, when
 * it was read and ran without a problem, until the new one has done the same. A page already kept stays the one kept:
 * it is the last that was good. Nothing is kept when the person asked for the reload, when the page reaches the
 * network, nor when what the artifact is trusted with changed: a page keeps what it was opened with.
 */
export function keptAfterReload(kept: ArtifactKeptFrame | null, before: ArtifactViewOpened, after: ArtifactViewOpened, good: boolean, asked: boolean): ArtifactKeptFrame | null {
  if (asked || after.network.length > 0 || after.trust !== (kept?.trust ?? before.trust)) return null;
  return keeps(kept, before, good);
}

/**
 * The page that stays shown when the artifact does not open after a change of its files (its entry is being saved, its
 * manifest does not read): the same page as when it opens, until the person asks for a reload.
 */
export function keptAfterFailure(kept: ArtifactKeptFrame | null, before: ArtifactViewOpened, good: boolean, asked: boolean): ArtifactKeptFrame | null {
  return asked ? null : keeps(kept, before, good);
}

/** Whether a page that was kept stays when its artifact opens again: it reaches nothing, and is trusted as the kept page was. */
export function keptAfterOpen(kept: ArtifactKeptFrame | null, after: ArtifactViewOpened): ArtifactKeptFrame | null {
  return kept && after.network.length === 0 && after.trust === kept.trust ? kept : null;
}

/**
 * What comes next while a page is kept in front of the one that follows it: a reason the kept page stays (`set`), or
 * a wait (`after`, in milliseconds) that ends with the new page shown (`show`) or found late. Null when nothing does.
 * A page that reported a problem stays behind until the person or the next change decides; one that was only late is
 * given its time again once it is read and run.
 */
export function recoveryNext(kept: boolean, broken: ArtifactBroken, loaded: boolean, failing: boolean):
  Readonly<{ set: ArtifactBroken }> | Readonly<{ after: number; then: "show" | "late" }> | null {
  if (!kept) return null;
  if (failing) return broken === "problem" ? null : { set: "problem" };
  if (broken === "problem") return null;
  if (broken === "late") return loaded ? { set: null } : null;
  return loaded ? { after: artifactSettleMilliseconds, then: "show" } : { after: artifactStartMilliseconds, then: "late" };
}
