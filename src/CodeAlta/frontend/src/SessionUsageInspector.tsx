import { useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from "react";
import { Button, Callout, Tag } from "@blueprintjs/core";
import { providerUsage, sessionUsage, type SessionUsageObservation, type SessionUsageResponse, type SessionUsageSummary } from "#neoastra";
import { AppIcon } from "./AppIcon";
import { ProviderIcon } from "./ProviderIcon";
import { AppWindow } from "./AppWindow";
import { compactTokens, contextSegments, contextUsage, costText, groupedTokens, inputTokens, mergeUsageObservation, operationSegments, persistedCacheExpiry, persistedContextUsage,
  persistedOperation, persistedSignInExpiry, persistedUsageFields, persistedUsageIsEstimate, usageIntent, usageMarkdown, type UsageSegment } from "./contextUsage";
import { UsageLimitList, usageNote, useProviderUsage } from "./UsageLimits";
import { CacheCountdown, ContextRing, GenerationRate, SignInEnd } from "./promptSurface/PromptSurfaceParts";
import { signInEnd } from "./promptSurface/promptSurface";
import { limitsMarkdown, planLabel, providerLimits, sessionLimits, withLiveWindows } from "./subscriptionUsage";
import { createUsageReads, sessionTotalsAfterRead, usageMessage, validateUsage, type UsageReadEvents, type UsageReadReason, type UsageTarget } from "./sessionUsage";
import { formatDuration } from "./toolCall";
import type { createMutationCapability } from "./sessionOperations";
import { useShellLanguage } from "./shellLanguage";
import { formatLocale, type MessageKey } from "./localization";
import { ProviderUsageQuickView } from "./providerUsage/ProviderUsageQuickView";

const minimumReadInterval = 4000;
const segmentLabels: Record<string, MessageKey> = { active: "Active context", headroom: "Input headroom", input: "Input", uncachedInput: "Uncached input",
  output: "Output", cacheWrite: "Cache write", cachedInput: "Cached input", reasoning: "Reasoning" };

/** A proportional stacked bar with its legend (value and share per slice), the TUI's breakdown chart. */
function UsageBreakdown({ segments, label }: { segments: readonly UsageSegment[]; label: string }) {
  const { t, locale } = useShellLanguage();
  if (!segments.length) return null;
  const regional = formatLocale(locale);
  const share = (value: number) => (value / 100).toLocaleString(regional, { style: "percent", maximumFractionDigits: 1 });
  return <div className="usage-breakdown" role="img" aria-label={`${label}: ${segments.map(segment => `${t(segmentLabels[segment.key])} ${groupedTokens(segment.tokens, regional)} (${share(segment.share)})`).join(", ")}`}>
    <div className="usage-breakdown-bar" aria-hidden="true">{segments.map(segment =>
      <span key={segment.key} data-segment={segment.key} style={{ flexGrow: Math.max(segment.share, .6) }} />)}</div>
    <ul className="usage-breakdown-legend" aria-hidden="true">{segments.map(segment => <li key={segment.key} data-segment={segment.key}>
      <span className="usage-breakdown-dot" /><span>{t(segmentLabels[segment.key])}</span>
      <strong>{groupedTokens(segment.tokens, regional)}</strong><small>{share(segment.share)}</small></li>)}</ul>
  </div>;
}

function UsageCard({ title, aside, children }: { title: ReactNode; aside?: ReactNode; children: ReactNode }) {
  return <section className="usage-card"><header><h3>{title}</h3>{aside && <span className="usage-card-aside">{aside}</span>}</header>{children}</section>;
}

/**
 * Compact context-usage meter for the composer bar, with a details window that carries what the TUI
 * usage popup shows: context pressure, the last operation's token breakdown, the usage of the subscription and the
 * provider's session totals. The toolbar and details window share a subscription reading, supplemented by the
 * windows the turns reported. It reads the last observed usage when the session is shown and again
 * (at most every few seconds) when `refreshKey` changes; until the host has an observation it falls
 * back to the last persisted usage record of the loaded timeline. The totals of the whole session are read from its
 * journal when the window opens and on a refresh, once each, and stay shown until the window closes.
 */
export function SessionUsageInspector({ target, capability, refreshKey, persisted, provider, model, limit = null, generationRate, subscription = providerUsage, onOpenDocumentation, active = true, localProvider = true }: {
  target: UsageTarget; capability: ReturnType<typeof createMutationCapability>;
  /** Changes when a new observation is likely (run state or live revision). */
  refreshKey?: string;
  /** Text of the newest persisted usage record in the loaded timeline, if any. */
  persisted?: string | null;
  /** Session provider and selected model, shown until an operation reports its own model. */
  provider?: string | null; model?: string | null;
  /** The size of context the session uses, where its model has several: shown at once, before a turn reports it. */
  limit?: string | null;
  generationRate?: number | null;
  /** Reads the usage of the subscription of the provider: all its limits, where the turns report two windows at most. */
  subscription?: Pick<typeof providerUsage, "read">;
  /** Hidden tabs do not start provider reads; a remote provider must not read a same-named local account. */
  active?: boolean; localProvider?: boolean;
  /** Opens a page of the user guide, for the note of a usage that is only estimated. */
  onOpenDocumentation?: (page: string, anchor: string | null) => void;
}) {
  const { t, locale } = useShellLanguage();
  const regional = useMemo(() => formatLocale(locale), [locale]);
  const trigger = useRef<HTMLButtonElement>(null);
  const lastRead = useRef(0);
  const runtime = useRef<string | null>(null);
  // Fields accumulate across the events of one attachment; a new attachment starts over.
  const attachment = useRef<string | null>(null);
  const [open, setOpen] = useState(false);
  const [pending, setPending] = useState(false);
  const [copied, setCopied] = useState<boolean | null>(null);
  const [status, setStatus] = useState<MessageKey | { raw: string } | null>(null);
  const [snapshot, setSnapshot] = useState<SessionUsageResponse | null>(null);
  const [observation, setObservation] = useState<SessionUsageObservation | null>(null);
  // The totals of the whole session, as the last read that brought some gave them.
  const [totals, setTotals] = useState<SessionUsageSummary | null>(null);
  const allowed = useSyncExternalStore(capability.subscribe, capability.canMutate);

  const events = useRef<UsageReadEvents>(null!);
  events.current = {
    started: () => setPending(true),
    response(value) {
      // Only a reply that names a host says it changed: a malformed one is refused below, without holding the window.
      if (typeof value?.hostEpoch === "string" && (value.status === "stale_epoch" || value.hostEpoch !== target.epoch))
        capability.observe({ status: "stale_epoch", epoch: value.hostEpoch });
      if (!capability.canMutate()) return;
      const verified = validateUsage(target, value);
      if (!verified) { setSnapshot(null); setObservation(null); setStatus("Invalid or foreign usage response; no observation established."); return; }
      if (runtime.current && verified.runtimeInstanceId && verified.runtimeInstanceId !== runtime.current) {
        capability.observe({ status: "stale_runtime", epoch: target.epoch });
        setSnapshot(null); setObservation(null); setStatus("Runtime changed; reload before reading usage."); return;
      }
      if (verified.runtimeInstanceId) runtime.current = verified.runtimeInstanceId;
      setSnapshot(verified);
      setTotals(shown => sessionTotalsAfterRead(shown, verified));
      setStatus(verified.status === "ok" || verified.status === "saved_session" ? null : { raw: usageMessage(verified.status) });
      const identity = verified.attachmentGeneration ? `${verified.runtimeInstanceId}:${verified.attachmentGeneration}` : null;
      if (verified.status === "ok" && verified.observation) {
        const sameAttachment = attachment.current === identity;
        attachment.current = identity;
        const incoming = verified.observation;
        setObservation(previous => sameAttachment ? mergeUsageObservation(previous, incoming) : incoming);
      } else if (verified.status === "saved_session" || identity && attachment.current !== identity) {
        attachment.current = identity; setObservation(null);
      }
    },
    // A failed refresh keeps the previous observation; the details window says the read failed.
    failed: () => setStatus("Usage read failed; no observation established. Refresh explicitly if needed."),
    ended: () => setPending(false),
  };
  const [reads] = useState(() => createUsageReads(target, (request, options) => sessionUsage.read(request, options), {
    started: () => events.current.started(), response: value => events.current.response(value),
    failed: () => events.current.failed(), ended: () => events.current.ended() }));
  function read(reason: UsageReadReason = "periodic") {
    if (!capability.canMutate()) return;
    lastRead.current = Date.now();
    reads.read(reason);
  }
  function close() {
    setOpen(false);
    setTotals(null);
    reads.closeTotals();
  }
  // Read when shown and whenever the refresh key changes, but never more often than the minimum interval.
  useEffect(() => {
    if (!allowed) return;
    const wait = Math.max(0, lastRead.current + minimumReadInterval - Date.now());
    const timer = setTimeout(() => read(), wait);
    return () => clearTimeout(timer);
  }, [allowed, refreshKey]);
  useEffect(() => () => reads.abort(), [reads]);
  useEffect(() => { if (!allowed) { reads.abort(); setOpen(false); setSnapshot(null); setObservation(null); setTotals(null); attachment.current = null; } }, [allowed, reads]);
  useEffect(() => { if (copied === null) return; const timer = setTimeout(() => setCopied(null), 2500); return () => clearTimeout(timer); }, [copied]);

  const observed = contextUsage(observation?.window?.currentTokens, limit ?? observation?.window?.tokenLimit);
  const saved = persistedContextUsage(persisted);
  const usage = observed ?? (saved && limit ? contextUsage(saved.used, limit) : saved);
  const fromHistory = !observed && !!usage;
  // The provider has reported no usage: the host estimated the context from the conversation.
  const estimated = observed ? observation?.source === "LocalEstimate" : !!usage && persistedUsageIsEstimate(persisted);
  const percent = usage?.percent ?? null;
  const intent = usageIntent(percent);
  const compact = (value: string) => compactTokens(value, regional);
  const grouped = (value: string | null | undefined) => groupedTokens(value, regional);
  const summary = usage ? `${estimated ? "~" : ""}${compact(usage.used)}${usage.limit ? ` / ${compact(usage.limit)}` : ""}` : null;
  const meterPercent = percent === null ? null : (percent / 100).toLocaleString(regional, { style: "percent" });
  const shownSummary = meterPercent === null ? summary! : `${meterPercent} · ${summary}`;
  const label = usage
    ? estimated ? t("Estimated context usage: {summary}", { summary: shownSummary }) : t("Context usage: {summary}", { summary: shownSummary })
    : t("Context usage unknown");
  const operation = observation?.lastOperation ?? persistedOperation(persisted);
  const history = new Map(persistedUsageFields(persisted).map(field => [field.label.toLowerCase(), field.value]));
  const savedMessages = history.get("messages in context");
  const messages = observation?.window?.messageCount ?? (savedMessages && /^\d+$/.test(savedMessages) ? Number(savedMessages) : null);
  const modelName = operation?.model ?? model ?? null;
  const limits = observation?.rateLimits ?? null;
  const total = observation?.sessionTotal ?? null;
  const sessionInput = inputTokens(totals?.operation);
  const sessionSegments = operationSegments(totals?.operation);
  const sessionDuration = totals?.operation.durationMs ? formatDuration(Number(totals.operation.durationMs)) : "";
  const sessionFacts = totals ? [sessionInput && sessionInput.uncached !== sessionInput.total && t("{count} input tokens", { count: grouped(sessionInput.total) }),
    sessionDuration && t("duration {duration}", { duration: sessionDuration }),
    ...totals.costs.map(cost => t("cost {cost}", { cost: costText(cost, regional) ?? cost.cost }))].filter((value): value is string => !!value) : [];
  const updated = observation?.sourceUpdatedAt ?? observation?.eventTimestamp ?? null;
  const updatedTime = updated && !Number.isNaN(new Date(updated).getTime()) ? new Date(updated).toLocaleTimeString(regional) : null;
  const envelope = [observation?.window?.totalContextEnvelope && t("context window {tokens} tokens", { tokens: grouped(observation.window.totalContextEnvelope) }),
    observation?.window?.maxOutputTokens && t("max output {tokens} tokens", { tokens: grouped(observation.window.maxOutputTokens) })].filter(Boolean).join("; ");
  // The slices show the input in its parts; their sum is said once, beside the title.
  const wholeInput = inputTokens(operation);
  const operationFacts = operation ? [wholeInput && wholeInput.uncached !== wholeInput.total && t("{count} input tokens", { count: grouped(wholeInput.total) }),
    operation.reasoningEffort && t("effort {effort}", { effort: operation.reasoningEffort }),
    operation.initiator && t("initiator {initiator}", { initiator: operation.initiator }),
    operation.durationMs && formatDuration(Number(operation.durationMs)) && t("duration {duration}", { duration: formatDuration(Number(operation.durationMs)) }),
    operation.cost && t("cost {cost}", { cost: costText(operation, regional) ?? operation.cost })].filter((value): value is string => !!value) : [];
  // The provider knows more than the two windows the turns report (the limit of a model, the credits spent): it is
  // asked for the selected provider while the session is visible. What the turns reported is shown until it answers,
  // and when it cannot. Opening either usage view reads again through the same host cache.
  const live = useMemo(() => sessionLimits(limits), [limits]);
  const asked = useProviderUsage(target.epoch, provider ?? null, active && allowed && localProvider, subscription, "meter");
  const reading = asked.response?.status === "ok" && asked.response.limits.length > 0 ? asked.response : null;
  const shownLimits = useMemo(() => reading ? withLiveWindows(providerLimits(reading.limits), live) : live, [reading, live]);
  const plan = reading?.plan ?? limits?.planType ?? null;
  const subscriptionNote = !shownLimits.length && asked.response?.supported ? usageNote(asked.response) : null;
  async function copy() {
    const markdown = [usageMarkdown({ provider: provider ?? null, model: modelName, usage, messages, window: observation?.window ?? null,
      operation, rateLimits: reading ? null : limits, sessionTotal: total, currentSession: totals }), ...(reading ? limitsMarkdown(shownLimits, plan, Date.now()) : [])].join("\n");
    try { await navigator.clipboard.writeText(markdown); setCopied(true); } catch { setCopied(false); }
  }
  const operations = operationSegments(operation);
  // When the prompt cache of the provider expires, where the provider says it: the live observation, else the saved usage.
  const cacheExpiresAt = observation?.promptCacheExpiresAt ?? persistedCacheExpiry(persisted);
  // When the sign-in of the account of the provider ends, where the provider says it (the claude.ai sign-in of Claude Code).
  const signInExpiresAt = observation?.signInExpiresAt ?? persistedSignInExpiry(persisted);
  const signIn = signInEnd(signInExpiresAt, Date.now(), Number.POSITIVE_INFINITY);
  const signInDate = signInExpiresAt ? new Date(signInExpiresAt).toLocaleString(regional, { dateStyle: "medium", timeStyle: "short" }) : "";
  return <>
    {provider && localProvider && <ProviderUsageQuickView key={provider} epoch={target.epoch} provider={provider}
      selected={asked} limits={shownLimits} api={subscription} disabled={!allowed || !active} />}
    <Button ref={trigger} id="session-usage-trigger" data-usage-target={JSON.stringify(target)} variant="minimal" className="context-usage" data-intent={intent}
      disabled={!allowed} aria-label={label} aria-haspopup="dialog" aria-expanded={open && allowed} title={label} onClick={() => { if (capability.canMutate()) { if (!open) asked.reread(); setOpen(true); read(open ? "periodic" : "open"); } }}>
      {usage ? <ContextRing percent={percent} /> : <AppIcon name="usage" size={15} />}
      {usage && meterPercent !== null && <span className="context-usage-text">{meterPercent}</span>}
      {usage && <span className="context-usage-tokens">{estimated && "~"}{compact(usage.used)}{usage.limit ? <><span className="context-usage-slash">/</span>{compact(usage.limit)}</> : null}</span>}
    </Button>
    <GenerationRate rate={generationRate} />
    <CacheCountdown expiresAt={cacheExpiresAt} />
    <SignInEnd expiresAt={signInExpiresAt} provider={provider} />
    {open && allowed && <AppWindow storageKey="codealta.desktop.window.usage.v2" className="session-usage-dialog" titleId="session-usage-title" title={t("Context usage")}
      preferredSize={viewport => ({ width: Math.min(620, viewport.width - 40), height: Math.min(720, viewport.height - 40) })} minimumSize={{ width: 400, height: 320 }}
      onClose={close} closeLabel={t("Close usage inspector")}
      onCancel={event => { event.preventDefault(); close(); }} onKeyDown={event => event.stopPropagation()}
      headerActions={<>
        <Button variant="minimal" size="small" icon={<AppIcon name={copied ? "check" : "copy"} size={15} />} aria-label={t("Copy as Markdown")} title={t("Copy as Markdown")} onClick={() => void copy()} />
        <Button variant="minimal" size="small" icon={<AppIcon name="refresh" size={15} />} disabled={pending} aria-label={t("Refresh usage")} title={t("Refresh usage")} onClick={() => { read("refresh"); asked.refresh(); }} /></>}>
      <div className="context-usage-details">
        <header className="context-usage-subject">
          <div><strong className="with-logo"><ProviderIcon providerKey={provider} size={15} />{provider ?? t("session provider")}</strong>{modelName && <span>{modelName}</span>}</div>
          <div>{fromHistory && <Tag minimal round>{t("From saved history")}</Tag>}
            {estimated && <Tag minimal round>{t("Estimated")}</Tag>}
            {updatedTime && <span className="bp6-text-muted">{t("updated {time}", { time: updatedTime })}</span>}
            <span role="status" className="bp6-text-muted">{copied === true ? t("Usage copied.") : copied === false ? t("Clipboard unavailable; nothing copied.") : ""}</span></div>
        </header>
        <UsageCard title={t("Context window")} aside={messages !== null && t("{count} messages", { count: messages.toLocaleString(regional) })}>
          <div className="context-usage-headline" data-intent={intent}><strong>{percent === null ? "—" : (percent / 100).toLocaleString(regional, { style: "percent", minimumFractionDigits: 1, maximumFractionDigits: 1 })}</strong>
            <span>{usage ? usage.limit ? t("{used} / {limit} input tokens", { used: grouped(usage.used), limit: grouped(usage.limit) })
              : t("{used} tokens", { used: grouped(usage.used) }) : t("Waiting for usage data from the active session.")}</span></div>
          <UsageBreakdown segments={contextSegments(usage)} label={t("Context window")} />
          {estimated && <p className="usage-card-note context-usage-estimate">
            {t("Estimated from the conversation: the provider of this session has not reported its token usage. Agents that run their own loop, such as ACP agents, may never report it.")}
            {!usage?.limit && <> {t("The context limit of the model is not known.")}</>}
            {onOpenDocumentation && <> <a href="#" onClick={event => { event.preventDefault(); close(); onOpenDocumentation("model-providers/acp-agents.md", "limitations"); }}>
              {t("Limitations of ACP agents")}</a></>}</p>}
          {envelope &&<p className="usage-card-note">{t("Indicative model limits")}: {envelope}</p>}
        </UsageCard>
        {operation && <UsageCard title={operation.label ?? t("Last operation")} aside={operationFacts.join(" · ")}>
          {operations.length ? <UsageBreakdown segments={operations} label={operation.label ?? t("Last operation")} />
            : <p className="usage-card-note">{t("No token counts were reported for this operation.")}</p>}
        </UsageCard>}
        {totals && <UsageCard title={t("Current session")} aside={sessionFacts.join(" · ")}>
          {sessionSegments.length ? <UsageBreakdown segments={sessionSegments} label={t("Current session")} />
            : <p className="usage-card-note">{t("No token counts were reported for this session.")}</p>}
        </UsageCard>}
        {(shownLimits.length > 0 || subscriptionNote || asked.loading) && <UsageCard title={t("Subscription usage")} aside={planLabel(plan)}>
          {shownLimits.length > 0 ? <UsageLimitList limits={shownLimits} />
            : <p className="usage-card-note">{subscriptionNote ? t(subscriptionNote.key, subscriptionNote.tool ? { tool: subscriptionNote.tool } : undefined) : t("Reading the usage…")}</p>}
        </UsageCard>}
        {signIn && <UsageCard title={t("Sign-in")} aside={signIn.text}>
          <p className="usage-card-note" data-state={signIn.state}>{signIn.state === "ended"
            ? t("Ended on {date}: the turns of this provider fail until it is signed in again.", { date: signInDate })
            : t("Ends on {date}. Sign in again before then: once it ends, the turns of this provider fail until it is signed in again.", { date: signInDate })}</p>
        </UsageCard>}
        {total && <UsageCard title={t("Session total")} aside={t("{used} tokens", { used: grouped(total.totalTokens) })}>
          <dl className="context-usage-grid">
            <div><dt>{t("Input")}</dt><dd>{grouped(total.inputTokens)}</dd></div>
            <div><dt>{t("Output")}</dt><dd>{grouped(total.outputTokens)}</dd></div>
            <div><dt>{t("Cached input")}</dt><dd>{grouped(total.cachedInputTokens)}</dd></div>
            <div><dt>{t("Reasoning")}</dt><dd>{grouped(total.reasoningTokens)}</dd></div>
          </dl>
        </UsageCard>}
        {status && !fromHistory && snapshot?.status !== "no_observation" && snapshot?.status !== "missing_session"
          && <Callout compact intent="warning" role="status">{typeof status === "string" ? t(status) : status.raw}</Callout>}
      </div>
    </AppWindow>}
  </>;
}
