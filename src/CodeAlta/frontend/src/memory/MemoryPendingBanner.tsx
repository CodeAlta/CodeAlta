import { useMemo, useState } from "react";
import { Button, Callout, Tag } from "@blueprintjs/core";
import type { MemoryRecordDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { MemoryCard } from "./MemoryCard";
import { byReviewTier, pendingTierLabels, reviewTiers } from "./memoryModel";
import { MemoryTriageGroup } from "./MemoryTriage";

const keyOf = (item: MemoryRecordDto) => `${item.scope}:${item.id}`;

/**
 * The memories that wait for the user: what a session wanted to remember after it read text from outside, from a
 * sandbox, for another scope than its project, or what a pass in the background proposed. None of them is given to a
 * session until it is accepted here; a rejected one is deleted. The host sorts them in two tiers, so that a long queue
 * is not read one memory at a time: the routine ones, which one button accepts together, and the ones that say why they
 * are to be read by themselves.
 */
export function MemoryPendingBanner({ count, items, busy, onAccept, onReject, onAcceptBatch, onRejectBatch }: {
  /** How many wait, as the host counts them; the list may still be on its way. */
  count: number;
  items: readonly MemoryRecordDto[] | null;
  busy: boolean;
  onAccept: (item: MemoryRecordDto) => void;
  onReject: (item: MemoryRecordDto) => void;
  /** Accepts several at once; `routineOnly` asks the host to refuse any of them it does not hold to be routine. */
  onAcceptBatch: (items: readonly MemoryRecordDto[], routineOnly: boolean) => void;
  onRejectBatch: (items: readonly MemoryRecordDto[]) => void;
}) {
  const { t } = useShellLanguage();
  const [open, setOpen] = useState(false);
  const tiers = useMemo(() => items ? byReviewTier(items) : null, [items]);
  if (count <= 0) return null;
  return <Callout className="memory-pending" intent="warning" icon={<AppIcon name="later" size={16} className="bp6-icon" />} role="region" aria-label={t("Memories waiting for your review")}>
    <div className="memory-pending-heading">
      <span className="memory-pending-title">
        <strong>{count === 1 ? t("1 memory waits for your review") : t("{count} memories wait for your review", { count })}</strong>
        <Tag round minimal intent="warning" className="memory-pending-count">{count}</Tag>
        {tiers && reviewTiers.map(tier => tiers[tier].length > 0 && <Tag key={tier} round minimal intent={tier === "routine" ? "success" : "warning"} className="memory-pending-tier"
          data-review-tier={tier}>{t(pendingTierLabels[tier])} · {tiers[tier].length}</Tag>)}
      </span>
      <Button size="small" className="memory-pending-review" aria-expanded={open} icon={<AppIcon name={open ? "chevronDown" : "chevronRight"} size={14} />}
        onClick={() => setOpen(value => !value)}>{t(open ? "Hide" : "Review")}</Button>
    </div>
    <p className="memory-pending-help">{t("Agents do not see a memory that waits. Accept it to keep it as yours, or reject it to delete it.")}</p>
    {open && (tiers === null ? <p className="memory-empty" role="status">{t("Loading…")}</p> : <div className="memory-pending-groups">
      {reviewTiers.map(tier => <MemoryTriageGroup key={tier} tier={tier} title={t(pendingTierLabels[tier])} items={tiers[tier]} keyOf={keyOf} busy={busy}
        help={t(tier === "routine" ? "New notes of the project from sessions that read nothing from outside. Uncheck the ones to keep waiting, then accept the rest at once."
          : "Each of these says why it is to be read by itself. Open it before you accept it.")}
        acceptAll={tier === "routine" ? "Accept all routine ({count})" : undefined}
        rejectQuestion={t("Reject and delete the checked memories? This cannot be undone.")}
        onAccept={checked => onAcceptBatch(checked, tier === "routine")} onReject={onRejectBatch}>
        {(item, pick) => <MemoryCard key={keyOf(item)} item={item} showScope pick={pick} actions={tier === "routine" ? <>
          <Button size="small" variant="minimal" intent="success" icon={<AppIcon name="check" size={14} />} disabled={busy} aria-label={t("Accept {name}", { name: item.name })} title={t("Accept")} onClick={() => onAccept(item)} />
          <Button size="small" variant="minimal" intent="danger" icon={<AppIcon name="close" size={14} />} disabled={busy} aria-label={t("Reject {name}", { name: item.name })} title={t("Reject")} onClick={() => onReject(item)} />
        </> : <>
          <Button size="small" intent="success" icon={<AppIcon name="check" size={14} />} disabled={busy} onClick={() => onAccept(item)}>{t("Accept")}</Button>
          <Button size="small" variant="minimal" intent="danger" icon={<AppIcon name="close" size={14} />} disabled={busy} onClick={() => onReject(item)}>{t("Reject")}</Button>
        </>} />}
      </MemoryTriageGroup>)}
    </div>)}
  </Callout>;
}
