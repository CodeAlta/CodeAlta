import { useState } from "react";
import { Button, Card, HTMLSelect, Tag } from "@blueprintjs/core";
import type { MemoryHygieneLogDto, MemoryHygieneProposalDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { timelineTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import { logKindName, memoryScopes, proposalKindName, scopeLabels, scopeName, typeName } from "./memoryModel";

/**
 * The hygiene of the memories: a check the user starts, which asks the quick model of the space what repeats itself,
 * went stale or belongs in the instructions of the project; the proposals that wait, each accepted or rejected; and the
 * log of what the background work did, which holds counts and outcomes, never the text of a memory.
 */
export function MemoryHygienePanel({ proposals, log, busy, available, hasProject, onRun, onAccept, onReject }: {
  proposals: readonly MemoryHygieneProposalDto[]; log: readonly MemoryHygieneLogDto[]; busy: boolean;
  /** Whether memory is on where the page looks: a check needs it. */
  available: boolean;
  hasProject: boolean;
  onRun: (scope: string) => void;
  onAccept: (proposal: MemoryHygieneProposalDto) => void;
  onReject: (proposal: MemoryHygieneProposalDto) => void;
}) {
  const { t, locale } = useShellLanguage();
  const [scope, setScope] = useState(hasProject ? "project" : "user");
  const shownScope = scope === "project" && !hasProject ? "user" : scope;
  return <Card className="appearance-settings memory-hygiene" aria-labelledby="settings-memory-hygiene-title" data-setting="memory.hygiene">
    <div className="memory-explorer-heading">
      <h2 id="settings-memory-hygiene-title">{t("Hygiene")}</h2>
      {proposals.length > 0 && <Tag minimal round intent="primary" className="memory-proposal-count">{proposals.length}</Tag>}
      <span className="memory-spacer" />
      <HTMLSelect className="memory-hygiene-scope" aria-label={t("Scope to check")} value={shownScope} disabled={busy || !available} onChange={event => setScope(event.target.value)}>
        {memoryScopes.filter(value => value !== "project" || hasProject).map(value => <option key={value} value={value}>{t(scopeLabels[value])}</option>)}
      </HTMLSelect>
      <Button className="memory-hygiene-run" icon={<AppIcon name="eraser" size={14} />} disabled={busy || !available} onClick={() => onRun(shownScope)}>{t("Run hygiene check now")}</Button>
    </div>
    <p className="settings-field-help">{t("A check sends the names and the texts of the memories of one scope to the quick model of the space, once, without tools. Nothing changes until you accept a proposal; what a proposal removes goes to the Trash.")}</p>

    {proposals.length === 0 ? <p className="memory-empty">{t("No proposal waits.")}</p>
      : <ul className="memory-proposals" aria-label={t("Hygiene proposals")}>
        {proposals.map(proposal => <li key={`${proposal.scope}:${proposal.id}`} className="memory-proposal" data-proposal-id={proposal.id} data-proposal-kind={proposal.kind}>
          <div className="memory-item-heading">
            <Tag minimal round intent="primary" className="memory-proposal-kind" data-kind={proposal.kind}>{proposalKindName(proposal.kind, t)}</Tag>
            <Tag minimal round className="memory-scope">{scopeName(proposal.scope, t)}</Tag>
            {proposal.proposedName && <strong className="memory-item-name">{proposal.proposedName}</strong>}
            <span className="memory-spacer" />
            <span className="memory-item-actions">
              <Button size="small" intent="success" icon={<AppIcon name="check" size={14} />} disabled={busy} onClick={() => onAccept(proposal)}>{t("Accept")}</Button>
              <Button size="small" variant="minimal" intent="danger" icon={<AppIcon name="close" size={14} />} disabled={busy} onClick={() => onReject(proposal)}>{t("Reject")}</Button>
            </span>
          </div>
          <p className="memory-proposal-rationale">{proposal.rationale}</p>
          {proposal.targetIds.length > 0 && <p className="memory-proposal-targets"><span>{t("Concerns")}</span>{proposal.targetIds.map(id => <code key={id}>{id}</code>)}</p>}
          {(proposal.proposedDescription || proposal.proposedBody) && <div className="memory-proposal-text">
            {proposal.proposedType && <Tag minimal round className="memory-type" data-type={proposal.proposedType}>{typeName(proposal.proposedType, t)}</Tag>}
            {proposal.proposedDescription && <p className="memory-item-description">{proposal.proposedDescription}</p>}
            {proposal.proposedBody && <pre tabIndex={0}>{proposal.proposedBody.trim()}</pre>}
          </div>}
        </li>)}
      </ul>}

    <details className="memory-log" data-setting="memory.log">
      <summary>{t("Recent activity")}{log.length > 0 && <small>{log.length}</small>}</summary>
      {log.length === 0 ? <p className="memory-empty">{t("Nothing ran in the background yet.")}</p>
        : <div className="memory-log-table" role="table" aria-label={t("Recent activity")}>
          <div role="row" className="memory-log-head"><span role="columnheader">{t("When")}</span><span role="columnheader">{t("What")}</span>
            <span role="columnheader">{t("Scope")}</span><span role="columnheader">{t("Outcome")}</span><span role="columnheader">{t("Result")}</span></div>
          {log.map((entry, index) => {
            const when = timelineTime(entry.timestamp, locale);
            return <div role="row" key={`${entry.timestamp}:${index}`} data-outcome={entry.outcome}>
              <time role="cell" dateTime={when.dateTime} title={when.title}>{when.label}</time>
              <span role="cell">{logKindName(entry.kind, t)}</span>
              <span role="cell" className="memory-log-scope" title={entry.scopeKey}><bdi>{entry.scopeKey}</bdi></span>
              <span role="cell" className="memory-log-outcome">{entry.outcome}</span>
              <span role="cell" className="memory-log-summary" title={entry.summary}>
                {entry.memoriesAdded > 0 && <Tag minimal round intent="success">+{entry.memoriesAdded}</Tag>}
                {entry.proposalsCreated > 0 && <Tag minimal round intent="primary">{entry.proposalsCreated === 1 ? t("1 proposal") : t("{count} proposals", { count: entry.proposalsCreated })}</Tag>}
                {entry.summary}</span>
            </div>;
          })}
        </div>}
    </details>
  </Card>;
}
