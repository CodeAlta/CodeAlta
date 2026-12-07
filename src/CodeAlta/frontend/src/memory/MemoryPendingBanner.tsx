import { useState } from "react";
import { Button, Callout, Tag } from "@blueprintjs/core";
import type { MemoryRecordDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { MemoryCard } from "./MemoryCard";

/**
 * The memories that wait for the user: what a session wanted to remember after it read text from outside, from a
 * sandbox, for another scope than its project, or what a pass in the background proposed. None of them is given to a
 * session until it is accepted here; a rejected one is deleted.
 */
export function MemoryPendingBanner({ count, items, busy, onAccept, onReject }: {
  /** How many wait, as the host counts them; the list may still be on its way. */
  count: number;
  items: readonly MemoryRecordDto[] | null;
  busy: boolean;
  onAccept: (item: MemoryRecordDto) => void;
  onReject: (item: MemoryRecordDto) => void;
}) {
  const { t } = useShellLanguage();
  const [open, setOpen] = useState(false);
  if (count <= 0) return null;
  return <Callout className="memory-pending" intent="warning" icon={<AppIcon name="later" size={16} className="bp6-icon" />} role="region" aria-label={t("Memories waiting for your review")}>
    <div className="memory-pending-heading">
      <span className="memory-pending-title">
        <strong>{count === 1 ? t("1 memory waits for your review") : t("{count} memories wait for your review", { count })}</strong>
        <Tag round minimal intent="warning" className="memory-pending-count">{count}</Tag>
      </span>
      <Button size="small" className="memory-pending-review" aria-expanded={open} icon={<AppIcon name={open ? "chevronDown" : "chevronRight"} size={14} />}
        onClick={() => setOpen(value => !value)}>{t(open ? "Hide" : "Review")}</Button>
    </div>
    <p className="memory-pending-help">{t("Agents do not see a memory that waits. Accept it to keep it as yours, or reject it to delete it.")}</p>
    {open && (items === null ? <p className="memory-empty" role="status">{t("Loading…")}</p>
      : <ul className="memory-list memory-pending-list" aria-label={t("Memories waiting for your review")}>
        {items.map(item => <MemoryCard key={`${item.scope}:${item.id}`} item={item} showScope actions={<>
          <Button size="small" intent="success" icon={<AppIcon name="check" size={14} />} disabled={busy} onClick={() => onAccept(item)}>{t("Accept")}</Button>
          <Button size="small" variant="minimal" intent="danger" icon={<AppIcon name="close" size={14} />} disabled={busy} onClick={() => onReject(item)}>{t("Reject")}</Button>
        </>} />)}
      </ul>)}
  </Callout>;
}
