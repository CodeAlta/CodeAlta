import type { ArtifactViewTweak } from "./artifactHost";
import { allowedTweak, tweakValue, type ArtifactTweakValues } from "./ArtifactTweaks";

/**
 * The controls the page of an artifact declared while it runs, and what the person set for them: kept apart from the
 * tweaks of the manifest, which a page never changes and which alone are saved.
 *
 * A control of the page has the value the person set for it (in the panel, or with a control of the page itself) when
 * its control allows it, else the value the page starts it with. What the person set stays while the same document
 * shows, also when it is read again; another document, or a page that takes its controls back, starts anew.
 */
export type ArtifactPageTweaks = Readonly<{
  /** The controls of the document that shows: none of them has the id of a tweak of the manifest. */
  controls: readonly ArtifactViewTweak[];
  /** The document they are of; null before any document. */
  path: string | null;
  /** What the person set, by the id of each control: only that, never a value a page starts with. */
  edits: ArtifactTweakValues;
  /** The kind of the control each value was set for: a control declared again as another kind is another control. */
  kinds: Readonly<Record<string, string>>;
  /**
   * A document the person does not see yet (the page before is kept in front), and what it declared, taken when it is
   * shown: null while it declared nothing, which is not the same as having declared none. `edits` is what stays of
   * what the person set, once it declared: each declaration is heard as it would be were the document shown.
   */
  staged: Readonly<{ path: string; declared: readonly ArtifactViewTweak[] | null; edits?: ArtifactTweakValues }> | null;
}>;

/** No control of a page. */
export const noPageTweaks: ArtifactPageTweaks = Object.freeze({ controls: [], path: null, edits: {}, kinds: {}, staged: null });

/**
 * A document starts: it has no control yet. What the person set stays for the same document read again, and for no
 * other. A document the person does not see yet (`unseen`) changes nothing that shows: it waits (`pageShown`).
 */
export function pageDocumentStarted(state: ArtifactPageTweaks, path: string, unseen = false): ArtifactPageTweaks {
  return unseen ? { ...state, staged: { path, declared: null } } : { controls: [], path, edits: state.path === path ? state.edits : {}, kinds: state.path === path ? state.kinds : {}, staged: null };
}

/**
 * The view of the tab changed: the frame of the document before is gone, or is kept in front (`kept`) while another
 * one starts behind it. What waited is of a view that is gone. Without a page in front there is no control until a
 * document declares some; what the person set stays for the same document. A control the manifest has by now is the
 * manifest's, and what was set for it as a control of a page is nothing of it.
 */
export function pageViewChanged(state: ArtifactPageTweaks, manifest: readonly ArtifactViewTweak[], kept: boolean): ArtifactPageTweaks {
  const own = (id: string) => !manifest.some(known => known.id === id);
  const controls = kept ? state.controls.filter(tweak => own(tweak.id)) : [];
  const edits = Object.fromEntries(Object.entries(state.edits).filter(([id]) => own(id)));
  const same = !state.staged && controls.length === state.controls.length && Object.keys(edits).length === Object.keys(state.edits).length;
  return same ? state : { controls, path: state.path, edits, kinds: state.kinds, staged: null };
}

/**
 * The document declares its controls, all of them: those the manifest does not have, each with the value it starts
 * with only when its control allows that value. A document the person does not see yet (`unseen`) changes nothing
 * that shows: what it declared waits (`pageShown`). A page that declares none takes its controls back, with what was
 * set for them.
 */
export function pageDeclared(state: ArtifactPageTweaks, manifest: readonly ArtifactViewTweak[], declared: readonly ArtifactViewTweak[], unseen: boolean): ArtifactPageTweaks {
  const controls = declared.filter(tweak => !manifest.some(known => known.id === tweak.id))
    .map(tweak => typeof tweak.value === "string" && !allowedTweak(tweak, tweak.value) ? { ...tweak, value: null } : tweak);
  if (unseen) {
    const path = state.staged?.path ?? state.path ?? "";
    return { ...state, staged: { path, declared: controls, edits: stayingEdits(state.staged?.edits ?? (path === state.path ? state.edits : {}), state.kinds, controls) } };
  }

  if (controls.length === 0) return state.controls.length === 0 && Object.keys(state.edits).length === 0 && !state.staged ? state : { ...state, controls: [], edits: {}, staged: null };
  const edits = stayingEdits(state.edits, state.kinds, controls);
  // (A page that declares what it has declared already changed nothing: it is told nothing again.)
  return !state.staged && same(controls, state.controls) && same(edits, state.edits) ? state : { ...state, controls, edits, staged: null };
}

// What stays of what the person set when a page declares its controls. What was set for a control that is gone is
// gone with it; so is what was set for a control of another kind under that id, and what the control declared now
// does not allow: the panel shows what the page is given.
function stayingEdits(edits: ArtifactTweakValues, kinds: Readonly<Record<string, string>>, controls: readonly ArtifactViewTweak[]): ArtifactTweakValues {
  return Object.fromEntries(controls.map(tweak => [tweak.id, tweakValue(edits, tweak.id), tweak] as const)
    .filter((entry): entry is readonly [string, string, ArtifactViewTweak] => entry[1] !== undefined && (!Object.hasOwn(kinds, entry[0]) || kinds[entry[0]] === entry[2].kind) && allowedTweak(entry[2], entry[1]))
    .map(([id, value]) => [id, value]));
}

const same = (left: unknown, right: unknown) => JSON.stringify(left) === JSON.stringify(right);

/** The document that waited is the one the person sees now: what it declared is taken. */
export function pageShown(state: ArtifactPageTweaks, manifest: readonly ArtifactViewTweak[]): ArtifactPageTweaks {
  if (!state.staged) return state;
  const begun = pageDocumentStarted({ ...state, staged: null }, state.staged.path);
  const started = state.staged.edits ? { ...begun, edits: state.staged.edits } : begun;
  // (A document that declared nothing yet took nothing back: what was set for it stays for when it declares. One
  // that declared none did.)
  return state.staged.declared === null ? started : pageDeclared(started, manifest, state.staged.declared, false);
}

/** The values the page is given for its own controls: what the person set where the control allows it, else what the page starts with. */
export function pageTweakValues(state: ArtifactPageTweaks): ArtifactTweakValues {
  const values: Record<string, string> = {};
  for (const tweak of state.controls) {
    const edit = tweakValue(state.edits, tweak.id);
    if (edit !== undefined && allowedTweak(tweak, edit)) values[tweak.id] = edit;
    else if (typeof tweak.value === "string") values[tweak.id] = tweak.value;
  }
  return values;
}

/** The values the panel shows for the controls of the page: what the person typed, also a number half typed, else what the page starts with. */
export function pagePanelValues(state: ArtifactPageTweaks): ArtifactTweakValues {
  const values: Record<string, string> = {};
  for (const tweak of state.controls) {
    const edit = tweakValue(state.edits, tweak.id);
    if (edit !== undefined) values[tweak.id] = edit;
    else if (typeof tweak.value === "string") values[tweak.id] = tweak.value;
  }
  return values;
}

/** The person set a value in the panel, for a control of the page. */
export function pageEdited(state: ArtifactPageTweaks, id: string, value: string): ArtifactPageTweaks {
  const control = state.controls.find(tweak => tweak.id === id);
  return control ? { ...state, edits: { ...state.edits, [id]: value }, kinds: { ...state.kinds, [id]: control.kind } } : state;
}

/** The person asked for the values the page starts with. */
export function pageReset(state: ArtifactPageTweaks): ArtifactPageTweaks {
  return Object.keys(state.edits).length === 0 ? state : { ...state, edits: {} };
}

/**
 * The page says values the person set with a control of the page itself (`said`). Only its own controls are heard:
 * a page changes no tweak of the manifest. A value its control allows is kept. `answer` says whether the page is
 * given its values back: when one changed, or when one was refused and the page must show what there is. A page
 * that says what the tab has already is answered nothing, so that a page that echoes what it is given comes to rest.
 */
export function pageSaid(state: ArtifactPageTweaks, said: ArtifactTweakValues): Readonly<{ state: ArtifactPageTweaks; answer: boolean }> {
  const before = pageTweakValues(state);
  const edits: Record<string, string> = { ...state.edits };
  const kinds: Record<string, string> = { ...state.kinds };
  let changed = false, refused = false, typed = false;
  for (const tweak of state.controls) {
    const value = tweakValue(said, tweak.id);
    if (value === undefined) continue;
    if (!allowedTweak(tweak, value)) { refused = true; continue; }
    if (tweakValue(before, tweak.id) === value) {
      // The page has that value already. What the person was typing in the panel and did not finish gives way to it.
      if (tweakValue(edits, tweak.id) !== undefined && tweakValue(edits, tweak.id) !== value) { edits[tweak.id] = value; kinds[tweak.id] = tweak.kind; typed = true; }
      continue;
    }
    edits[tweak.id] = value;
    kinds[tweak.id] = tweak.kind;
    changed = true;
  }
  return { state: changed || typed ? { ...state, edits, kinds } : state, answer: changed || refused };
}
