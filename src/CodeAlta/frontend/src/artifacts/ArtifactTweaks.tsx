import { Button, HTMLSelect, InputGroup, Slider, Switch } from "@blueprintjs/core";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import type { ArtifactViewTweak } from "./artifactHost";

/** The values of the tweaks of a view, by the id of each, as texts: what its page is given. */
export type ArtifactTweakValues = Readonly<Record<string, string>>;

/** The values a page starts with: those its manifest gives, for the tweaks that have one. */
export function startingTweaks(tweaks: readonly ArtifactViewTweak[]): ArtifactTweakValues {
  return Object.fromEntries(tweaks.filter(tweak => typeof tweak.value === "string").map(tweak => [tweak.id, tweak.value as string]));
}

/**
 * The values of a view that follows another one of the same artifact (its files changed, or the person reloaded it):
 * what the person changed and did not save is kept, for the tweaks that are still there; the rest starts as the
 * manifest says.
 */
export function carriedTweaks(tweaks: readonly ArtifactViewTweak[], before: ArtifactTweakValues, saved: ArtifactTweakValues): ArtifactTweakValues {
  const start: Record<string, string> = { ...startingTweaks(tweaks) };
  for (const tweak of tweaks) {
    const kept = before[tweak.id];
    if (kept !== undefined && kept !== saved[tweak.id] && allowedTweak(tweak, kept)) start[tweak.id] = kept;
  }
  return start;
}

/** Whether a control allows a value: the host checks the same before it saves. */
export function allowedTweak(tweak: ArtifactViewTweak, value: string): boolean {
  switch (tweak.kind) {
    case "number": {
      const number = Number(value);
      return value.trim() !== "" && Number.isFinite(number) && !(typeof tweak.min === "number" && number < tweak.min) && !(typeof tweak.max === "number" && number > tweak.max);
    }
    case "boolean": return value === "true" || value === "false";
    case "select": return tweak.options.includes(value);
    case "color": return /^#(?:[0-9a-f]{3}|[0-9a-f]{6})$/iu.test(value);
    default: return value.length <= 500 && !/[\u0000-\u001f\u007f]/u.test(value);
  }
}

/** The tweaks whose value is not the one the manifest gives: what a save would write. */
export function changedTweaks(tweaks: readonly ArtifactViewTweak[], values: ArtifactTweakValues): { id: string; value: string }[] {
  return tweaks.filter(tweak => values[tweak.id] !== undefined && values[tweak.id] !== (tweak.value ?? undefined)).map(tweak => ({ id: tweak.id, value: values[tweak.id]! }));
}

/** Why the tweaks were not saved, in words. */
export function tweaksProblem(status: string): MessageKey {
  return status === "read_only" ? "This artifact is shown, not changed: its tweaks are tried here and not saved."
    : status === "invalid" ? "A value is not one its control allows: nothing was saved."
    : "The tweaks could not be saved.";
}

/**
 * The tweaks of an artifact, beside its page: the controls its manifest declares. A value the person changes is given
 * to the page at once, and kept in the tab; it is written into the artifact when they save, by the operation of its
 * type that an agent runs too.
 */
export function ArtifactTweaks({ tweaks, values, problem, busy, onChange, onReset, onSave }: {
  tweaks: readonly ArtifactViewTweak[];
  values: ArtifactTweakValues;
  problem: MessageKey | null;
  busy: boolean;
  onChange: (id: string, value: string) => void;
  onReset: () => void;
  onSave: () => void;
}) {
  const { t } = useShellLanguage();
  const changed = changedTweaks(tweaks, values).length;
  return <aside className="artifact-comments artifact-tweaks" aria-label={t("Tweaks")}>
    <header><h3>{t("Tweaks")}</h3></header>
    {problem && <p className="artifact-comments-problem" role="alert">{t(problem)}</p>}
    <div className="artifact-threads">
      {tweaks.map(tweak => {
        const value = values[tweak.id] ?? "";
        const id = `artifact-tweak-${tweak.id}`;
        return <div key={tweak.id} className="artifact-tweak" data-kind={tweak.kind}>
          <label htmlFor={id}>{tweak.label}</label>
          {tweak.kind === "boolean" ? <Switch id={id} checked={value === "true"} onChange={event => onChange(tweak.id, String(event.currentTarget.checked))} />
            : tweak.kind === "select" ? <HTMLSelect id={id} fill value={value} onChange={event => onChange(tweak.id, event.currentTarget.value)}>
              {tweak.options.map(option => <option key={option} value={option}>{option}</option>)}
            </HTMLSelect>
            : tweak.kind === "color" ? <span className="artifact-tweak-color">
              <input id={id} type="color" value={/^#[0-9a-f]{6}$/iu.test(value) ? value : "#000000"} onChange={event => onChange(tweak.id, event.currentTarget.value)} />
              <code>{value}</code>
            </span>
            : tweak.kind === "number" && typeof tweak.min === "number" && typeof tweak.max === "number" && tweak.max > tweak.min
              ? <Slider min={tweak.min} max={tweak.max} stepSize={tweak.step ?? (tweak.max - tweak.min) / 100} labelStepSize={tweak.max - tweak.min}
                value={Math.min(tweak.max, Math.max(tweak.min, Number(value) || tweak.min))} onChange={next => onChange(tweak.id, String(next))} />
              : <InputGroup id={id} fill type={tweak.kind === "number" ? "number" : "text"} value={value} intent={value !== "" && !allowedTweak(tweak, value) ? "danger" : "none"}
                onValueChange={next => onChange(tweak.id, next)} />}
        </div>;
      })}
    </div>
    <footer>
      <p>{t(changed === 0 ? "The page shows the values of the artifact." : "The page shows your values. Save them to keep them in the artifact.")}</p>
      <div className="artifact-comment-actions">
        <Button variant="minimal" disabled={busy || changed === 0} onClick={onReset}>{t("Reset")}</Button>
        <Button intent="primary" disabled={busy || changed === 0} onClick={onSave}>{t("Save")}</Button>
      </div>
    </footer>
  </aside>;
}
