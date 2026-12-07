import { useEffect, useId, useMemo, useState, type ReactNode } from "react";
import { Button, Checkbox, PopoverNext, Tag } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import type { ReviewTier } from "./memoryModel";

/**
 * The rows of a list that are checked: all of them, or none, until the user checks or unchecks some. What is kept is
 * what the user changed, for the rows the list holds: a row that comes later is as the others were at first, and one
 * that left and comes back too, so nothing that is not shown is ever checked. `keys` is the same array while the list is.
 */
export function useChecked(keys: readonly string[], all = false) {
  const [flipped, setFlipped] = useState<ReadonlySet<string>>(() => new Set());
  useEffect(() => setFlipped(current => {
    const listed = new Set(keys);
    const kept = [...current].filter(key => listed.has(key));
    return kept.length === current.size ? current : new Set(kept);
  }), [keys]);
  const has = (key: string) => all !== flipped.has(key);
  const set = (changed: readonly string[], checked: boolean) => setFlipped(current => {
    const next = new Set(current);
    for (const key of changed) if (checked === all) next.delete(key); else next.add(key);
    return next;
  });
  return { has, toggle: (key: string) => set([key], !has(key)), set };
}

/** The check box of a row, as its list gives it. */
export type RowPick = Readonly<{ checked: boolean; onToggle: () => void }>;

/**
 * One tier of what waits for the user, acted on together: the routine ones, all checked, which one button accepts at
 * once, or the ones to read one by one, none checked, with the same actions for the ones the user checks. The list is
 * as tall as a few rows and scrolls, and the group folds, so that hundreds of rows keep the page short. Nothing is
 * drawn for a tier that is empty.
 */
export function MemoryTriageGroup<T>({ tier, title, help, items, keyOf, busy, acceptAll, rejectQuestion, onAccept, onReject, children }: {
  tier: ReviewTier; title: string;
  /** What the tier holds and what to do with it, in a sentence. */
  help: string;
  items: readonly T[];
  keyOf: (item: T) => string;
  busy: boolean;
  /** The words of the button that accepts a routine tier whole; with some rows unchecked, it accepts the checked ones. */
  acceptAll?: MessageKey;
  /** Asked before the checked rows are rejected, when a rejection cannot be taken back. */
  rejectQuestion?: string;
  onAccept: (items: readonly T[]) => void;
  onReject: (items: readonly T[]) => void;
  /** Draws a row, with its check box. */
  children: (item: T, pick: RowPick) => ReactNode;
}) {
  const { t } = useShellLanguage();
  const listId = useId();
  const [open, setOpen] = useState(true);
  const keys = useMemo(() => items.map(keyOf), [items]);
  const picks = useChecked(keys, tier === "routine");
  if (items.length === 0) return null;
  const picked = items.filter(item => picks.has(keyOf(item)));
  const all = picked.length === items.length;
  const none = busy || picked.length === 0;
  const rejectLabel = t("Reject selected ({count})", { count: picked.length });
  const reject = <Button size="small" variant="minimal" intent="danger" className="memory-triage-reject" icon={<AppIcon name="close" size={14} />} disabled={none}
    onClick={rejectQuestion ? undefined : () => onReject(picked)}>{rejectLabel}</Button>;
  return <section className="memory-triage" data-review-tier={tier} aria-label={title}>
    <div className="memory-triage-heading">
      <Button variant="minimal" size="small" className="memory-triage-toggle" aria-expanded={open} aria-controls={listId}
        icon={<AppIcon name={open ? "chevronDown" : "chevronRight"} size={14} />} onClick={() => setOpen(value => !value)}>{title}</Button>
      <Tag round minimal intent={tier === "routine" ? "success" : "warning"} className="memory-triage-count">{items.length}</Tag>
      <span className="memory-spacer" />
      {open && <>
        <Checkbox className="memory-check memory-triage-all" checked={all} indeterminate={picked.length > 0 && !all} disabled={busy}
          label={t("{selected} of {count} selected", { selected: picked.length, count: items.length })} onChange={() => picks.set(keys, !all)} />
        {rejectQuestion ? <PopoverNext placement="bottom-end" disabled={none} content={<div className="provider-settings-confirm">
          <p>{rejectQuestion}</p>
          <Button className="bp6-popover-dismiss memory-triage-reject-confirm" intent="danger" onClick={() => onReject(picked)}>{rejectLabel}</Button></div>}>{reject}</PopoverNext> : reject}
        <Button size="small" intent="success" variant={acceptAll ? "solid" : "outlined"} className="memory-triage-accept" icon={<AppIcon name="check" size={14} />} disabled={none}
          onClick={() => onAccept(picked)}>{acceptAll && all ? t(acceptAll, { count: picked.length }) : t("Accept selected ({count})", { count: picked.length })}</Button>
      </>}
    </div>
    {open && <>
      <p className="memory-triage-help">{help}</p>
      <ul id={listId} className="memory-triage-list" aria-label={title}>{items.map(item => { const key = keyOf(item); return children(item, { checked: picks.has(key), onToggle: () => picks.toggle(key) }); })}</ul>
    </>}
  </section>;
}
