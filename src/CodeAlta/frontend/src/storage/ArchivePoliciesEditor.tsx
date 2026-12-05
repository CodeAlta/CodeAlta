import { useEffect, useId, useMemo, useRef, useState, type FormEvent } from "react";
import { Button, HTMLSelect, NumericInput, Tag } from "@blueprintjs/core";
import { RemoveButton, ScopeChoice, type SettingsProject } from "../SettingsPage";
import { settingsFailure, type SettingsNotice, type SettingsScope } from "../settingsEditing";
import { useShellLanguage } from "../shellLanguage";
import { archivePoliciesSetting, archivePolicyText, automationTarget, draftArchivePolicy, labelTarget, maximumPolicyDays, maximumPolicyKeepLast,
  type ArchivePoliciesApi, type ArchivePolicy } from "./archivePolicies";

/**
 * The archive policies of sessions: those of the user's file and, with a project selected, those of its file. A row
 * removes a policy; the last row adds one for a label for sessions or an automation.
 */
export function ArchivePoliciesEditor({ epoch, api, project = null, labels, automations, revision, disabled, setNotice }: {
  epoch: string | null; api: ArchivePoliciesApi; project?: SettingsProject;
  /** The labels for sessions a policy can name. */
  labels: readonly Readonly<{ id: string; name: string }>[];
  /** The names of the automations a policy can name. */
  automations: readonly string[];
  /** Changes when someone else changed the policies: they are read again. */
  revision?: unknown; disabled?: boolean; setNotice: (notice: SettingsNotice | null) => void;
}) {
  const { t } = useShellLanguage();
  const title = useId();
  const [policies, setPolicies] = useState<readonly ArchivePolicy[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [target, setTarget] = useState("");
  const [days, setDays] = useState("");
  const [keep, setKeep] = useState("");
  const [chosenScope, setChosenScope] = useState<SettingsScope>("Global");
  const scope: SettingsScope = project ? chosenScope : "Global";
  const projectId = project?.id ?? null;
  const alive = useRef(true);
  useEffect(() => { alive.current = true; return () => { alive.current = false; }; }, []);
  useEffect(() => {
    const controller = new AbortController();
    if (!epoch) { setPolicies(null); return () => controller.abort(); }
    // The page says when the configuration cannot be read: here, the policies are then not shown.
    void api.archivePolicies({ expectedEpoch: epoch, projectId }, { signal: controller.signal, timeoutMilliseconds: 20_000 })
      .then(reply => { if (!controller.signal.aborted) setPolicies(reply.status === "ok" ? reply.policies : null); },
        () => { if (!controller.signal.aborted) setPolicies(null); });
    return () => controller.abort();
  }, [api, epoch, projectId, revision]);

  const labelNames = useMemo(() => new Map(labels.map(label => [label.id, label.name])), [labels]);
  const draft = draftArchivePolicy(target, days, keep, scope);
  const change = async (call: (expectedEpoch: string) => ReturnType<ArchivePoliciesApi["addArchivePolicy"]>) => {
    if (!epoch || busy) return false;
    setBusy(true); setNotice(null);
    try {
      const reply = await call(epoch);
      if (!alive.current) return false;
      if (reply.status === "ok") { setPolicies(reply.policies); return true; }
      setNotice(reply.status === "full" ? { key: "No more archive policies fit in this file.", intent: "warning" } : settingsFailure(reply.status));
      return false;
    } catch {
      if (alive.current) setNotice(settingsFailure("write_failed"));
      return false;
    } finally { if (alive.current) setBusy(false); }
  };
  const add = async (event: FormEvent) => {
    event.preventDefault();
    if (!draft) return;
    if (await change(expectedEpoch => api.addArchivePolicy({ expectedEpoch, projectId, scope, policy: draft }, { timeoutMilliseconds: 30_000 }))) { setTarget(""); setDays(""); setKeep(""); }
  };
  const remove = (policy: ArchivePolicy) => void change(expectedEpoch =>
    api.removeArchivePolicy({ expectedEpoch, projectId, scope: policy.scope, policy }, { timeoutMilliseconds: 30_000 }));

  if (!policies) return null;
  const off = busy || !!disabled;
  return <div className="settings-field storage-field storage-archive-policies" data-setting={archivePoliciesSetting}>
    <span className="settings-field-label" id={title}>{t("Archive policies")}</span>
    {policies.length > 0 && <ul className="storage-archive-policy-list" aria-labelledby={title}>
      {policies.map(policy => {
        const text = archivePolicyText(policy, labelNames, t);
        return <li key={`${policy.scope}:${policy.index}`} data-scope={policy.scope}>
          <span className="storage-archive-policy-text">{text}</span>
          {!policy.applied && <Tag minimal intent="warning">{t("Not applied")}</Tag>}
          {project && <Tag minimal round>{policy.scope === "Project" ? t("Project") : t("Global")}</Tag>}
          <RemoveButton name={text} disabled={off} onRemove={() => remove(policy)} />
        </li>;
      })}
    </ul>}
    <form className="storage-archive-policy-add" onSubmit={event => void add(event)}>
      <HTMLSelect aria-label={t("Sessions to archive")} value={target} disabled={off} onChange={event => setTarget(event.currentTarget.value)}>
        <option value="">{t("Label or automation")}</option>
        {labels.length > 0 && <optgroup label={t("Labels")}>{labels.map(label => <option key={label.id} value={labelTarget(label.id)}>{label.name}</option>)}</optgroup>}
        {automations.length > 0 && <optgroup label={t("Automations")}>{automations.map(name => <option key={name} value={automationTarget(name)}>{name}</option>)}</optgroup>}
      </HTMLSelect>
      <NumericInput aria-label={t("Inactive days")} placeholder={t("Inactive days")} value={days} min={1} max={maximumPolicyDays} stepSize={1} minorStepSize={null}
        clampValueOnBlur={false} buttonPosition="none" disabled={off} onValueChange={(_value, text) => setDays(text)} />
      <NumericInput aria-label={t("Sessions kept")} placeholder={t("Sessions kept")} value={keep} min={1} max={maximumPolicyKeepLast} stepSize={1} minorStepSize={null}
        clampValueOnBlur={false} buttonPosition="none" disabled={off} onValueChange={(_value, text) => setKeep(text)} />
      <ScopeChoice value={scope} project={project} disabled={off} onChange={setChosenScope} />
      <Button type="submit" size="small" disabled={off || !draft}>{t("Add")}</Button>
    </form>
  </div>;
}
