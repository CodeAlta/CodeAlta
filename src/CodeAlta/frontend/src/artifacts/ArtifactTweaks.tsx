import { useId } from "react";
import { Button, HTMLSelect, InputGroup, Slider, Switch } from "@blueprintjs/core";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import type { ArtifactViewTweak } from "./artifactHost";

/** The values of the tweaks of a view, by the id of each, as texts: what its page is given. */
export type ArtifactTweakValues = Readonly<Record<string, string>>;

/**
 * The value of a tweak among values, by its id: its own, and a text. An id is whatever its manifest says
 * (`constructor` is one), and names nothing of an object but what was set under it.
 */
export function tweakValue(values: ArtifactTweakValues, id: string): string | undefined {
  const value = Object.hasOwn(values, id) ? values[id] : undefined;
  return typeof value === "string" ? value : undefined;
}

/** The values a page starts with: those its manifest gives, for the tweaks that have one. */
export function startingTweaks(tweaks: readonly ArtifactViewTweak[]): ArtifactTweakValues {
  return Object.fromEntries(tweaks.filter(tweak => typeof tweak.value === "string").map(tweak => [tweak.id, tweak.value as string]));
}

/** The values a page is given: those the person set that their controls allow. A number half typed is not a value yet. */
export function givenTweaks(tweaks: readonly ArtifactViewTweak[], values: ArtifactTweakValues): ArtifactTweakValues {
  return Object.fromEntries(tweaks.map(tweak => [tweak.id, tweakValue(values, tweak.id)] as const).filter((entry): entry is readonly [string, string] =>
    entry[1] !== undefined && allowedTweak(tweaks.find(tweak => tweak.id === entry[0])!, entry[1])));
}

/**
 * The values of a view that follows another one of the same artifact (its files changed, or the person reloaded it):
 * what the person changed and did not save is kept, for the tweaks that are still there; the rest starts as the
 * manifest says.
 */
export function carriedTweaks(tweaks: readonly ArtifactViewTweak[], before: ArtifactTweakValues, saved: ArtifactTweakValues): ArtifactTweakValues {
  const start: Record<string, string> = { ...startingTweaks(tweaks) };
  for (const tweak of tweaks) {
    const kept = tweakValue(before, tweak.id);
    if (kept !== undefined && kept !== tweakValue(saved, tweak.id) && allowedTweak(tweak, kept)) start[tweak.id] = kept;
  }
  return start;
}

/** Whether a control allows a value: the host checks the same before it saves. */
export function allowedTweak(tweak: ArtifactViewTweak, value: string): boolean {
  if (typeof value !== "string") return false;
  switch (tweak.kind) {
    case "number": {
      // A number as it is written everywhere: digits, a point, an exponent. Not what a language reads as one (`0x10`).
      if (!/^[+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?$/u.test(value)) return false;
      const number = Number(value);
      if (!Number.isFinite(number) || (typeof tweak.min === "number" && number < tweak.min) || (typeof tweak.max === "number" && number > tweak.max)) return false;
      // One its control steps on: from its lowest value, by its step.
      if (typeof tweak.step !== "number" || typeof tweak.min !== "number") return true;
      const steps = (number - tweak.min) / tweak.step;
      return Math.abs(steps - Math.round(steps)) < 1e-6;
    }
    case "boolean": return value === "true" || value === "false";
    case "select": return tweak.options.includes(value);
    case "color": return /^#(?:[0-9a-f]{3}|[0-9a-f]{6})$/iu.test(value);
    default: return value.length <= 500 && !/[\u0000-\u001f\u007f-\u009f]/u.test(value);
  }
}

/** The tweaks whose value is not the one the manifest gives: what a save would write. */
export function changedTweaks(tweaks: readonly ArtifactViewTweak[], values: ArtifactTweakValues): { id: string; value: string }[] {
  return tweaks.map(tweak => ({ id: tweak.id, value: tweakValue(values, tweak.id), start: tweak.value ?? undefined }))
    .filter((entry): entry is { id: string; value: string; start: string | undefined } => entry.value !== undefined && entry.value !== entry.start)
    .map(entry => ({ id: entry.id, value: entry.value }));
}

/**
 * Whether a slider draws a number: its control has both ends and a step that divides them into a number of places a
 * person can point at. A range the slider would draw place by place for ever is a field.
 */
export function slidTweak(tweak: ArtifactViewTweak): boolean {
  if (tweak.kind !== "number" || typeof tweak.min !== "number" || typeof tweak.max !== "number" || !(tweak.max > tweak.min)) return false;
  const places = (tweak.max - tweak.min) / (typeof tweak.step === "number" ? tweak.step : (tweak.max - tweak.min) / 100);
  return Number.isFinite(places) && places >= 1 && places <= 1000 && Math.abs(tweak.min) <= 1e9 && Math.abs(tweak.max) <= 1e9;
}

/** A colour as the control of the system takes it: six digits. */
export function sixDigitColor(value: string): string {
  const short = /^#([0-9a-f])([0-9a-f])([0-9a-f])$/iu.exec(value);
  return short ? `#${short[1]}${short[1]}${short[2]}${short[2]}${short[3]}${short[3]}`.toLowerCase() : /^#[0-9a-f]{6}$/iu.test(value) ? value.toLowerCase() : "#000000";
}

/** Why the tweaks were not saved, in words. */
export function tweaksProblem(status: string): MessageKey {
  return status === "read_only" ? "This artifact is shown, not changed: its tweaks are tried here and not saved."
    : status === "changed" ? "The artifact changed meanwhile: nothing was saved. Save again to write your values over it."
    : status === "invalid" ? "A value is not one its control allows: nothing was saved."
    : "The tweaks could not be saved.";
}

/**
 * The tweaks of an artifact, beside its page: the controls its manifest declares. A value the person changes is given
 * to the page at once, and kept in the tab; it is written into the artifact when they save, by the operation of its
 * type that an agent runs too.
 */
export function ArtifactTweaks({ tweaks, values, problem, busy, width, onChange, onReset, onSave }: {
  tweaks: readonly ArtifactViewTweak[];
  values: ArtifactTweakValues;
  problem: MessageKey | null;
  busy: boolean;
  /** Optional width in pixels when resized by the user (`260`–`520`). */
  width?: number;
  onChange: (id: string, value: string) => void;
  onReset: () => void;
  onSave: () => void;
}) {
  const { t } = useShellLanguage();
  // The inputs of this panel are named for it: another artifact's panel in the same window may have a tweak of the
  // same id, and a label acts on the input of its own panel.
  const panel = useId();
  // What a save writes is of the manifest; a control of the page is tried, and reset with the others.
  const changed = changedTweaks(tweaks.filter(tweak => !tweak.fromPage), values).length, tried = changedTweaks(tweaks, values).length;
  return <aside className="artifact-comments artifact-tweaks" aria-label={t("Tweaks")} style={width ? { width, maxWidth: "55%" } : undefined}>
    <header><h3>{t("Tweaks")}</h3></header>
    {problem && <p className="artifact-comments-problem" role="alert">{t(problem)}</p>}
    <div className="artifact-threads">
      {tweaks.map(tweak => {
        const set = tweakValue(values, tweak.id), value = set ?? "";
        // (The place of what is chosen in a list; none while the list has no value, or one that is none of its choices.)
        const chosenAt = set === undefined ? -1 : tweak.options.indexOf(set);
        const number = Number(value);
        const id = `${panel}-tweak-${tweak.id}`;
        return <div key={tweak.id} className="artifact-tweak" data-kind={tweak.kind} data-from-page={tweak.fromPage || undefined}>
          {/* (The words of a page are kept to themselves: they do not reorder the words of the window beside them.) */}
          <label htmlFor={id}><bdi>{tweak.label}</bdi>{tweak.fromPage && <small> · {t("from the page, not saved")}</small>}</label>
          {tweak.kind === "boolean" ? <Switch id={id} checked={value === "true"} onChange={event => onChange(tweak.id, String(event.currentTarget.checked))} />
            // (A choice is named by its place in the list: one of them may be the empty text.)
            : tweak.kind === "select" ? <HTMLSelect id={id} fill value={String(chosenAt)}
              onChange={event => { const chosen = tweak.options[Number(event.currentTarget.value)]; if (chosen !== undefined) onChange(tweak.id, chosen); }}>
              {/* (A list that has no value yet says so: its first choice is not shown as if it were chosen.) */}
              {chosenAt < 0 && <option value="-1">—</option>}
              {tweak.options.map((option, index) => <option key={index} value={String(index)}>{option}</option>)}
            </HTMLSelect>
            : tweak.kind === "color" ? <span className="artifact-tweak-color">
              <input id={id} type="color" value={sixDigitColor(value)} onChange={event => onChange(tweak.id, event.currentTarget.value)} />
              <code>{value}</code>
            </span>
            : slidTweak(tweak)
              ? <Slider min={tweak.min!} max={tweak.max!} stepSize={tweak.step ?? (tweak.max! - tweak.min!) / 100} labelValues={[tweak.min!, tweak.max!]}
                labelRenderer={shown => String(Math.round(shown * 1000) / 1000)}
                value={value.trim() !== "" && Number.isFinite(number) ? Math.min(tweak.max!, Math.max(tweak.min!, number)) : tweak.min!} onChange={next => onChange(tweak.id, String(next))} />
              : <InputGroup id={id} fill type={tweak.kind === "number" ? "number" : "text"} value={value} intent={value !== "" && !allowedTweak(tweak, value) ? "danger" : "none"}
                onValueChange={next => onChange(tweak.id, next)} />}
        </div>;
      })}
    </div>
    <footer>
      <p>{t(changed === 0 ? "The page shows the values of the artifact." : "The page shows your values. Save them to keep them in the artifact.")}</p>
      <div className="artifact-comment-actions">
        <Button variant="minimal" disabled={busy || tried === 0} onClick={onReset}>{t("Reset")}</Button>
        <Button intent="primary" disabled={busy || changed === 0} onClick={onSave}>{t("Save")}</Button>
      </div>
    </footer>
  </aside>;
}
