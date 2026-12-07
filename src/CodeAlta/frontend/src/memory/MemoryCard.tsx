import { useState, type ReactNode } from "react";
import { Button, Tag } from "@blueprintjs/core";
import type { MemoryRecordDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { timelineTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import { originName, scopeIcons, scopeName, typeName } from "./memoryModel";

/**
 * One memory: its name, what kind of fact it is, who wrote it, what it is about and when it last changed. Its text, the
 * Markdown of its file, is one click away. `actions` are what the list it is in offers for it.
 */
export function MemoryCard({ item, showScope = false, actions }: {
  item: MemoryRecordDto;
  /** Whether the card says which scope the memory belongs to: in a list that mixes scopes. */
  showScope?: boolean;
  actions?: ReactNode;
}) {
  const { t, locale } = useShellLanguage();
  const [open, setOpen] = useState(false);
  const modified = timelineTime(item.modified, locale);
  const bodyId = `memory-body-${item.scope}-${item.id}`;
  return <li className="memory-item" data-memory-id={item.id} data-memory-scope={item.scope} data-memory-type={item.type} data-memory-origin={item.origin}>
    <div className="memory-item-heading">
      <Button variant="minimal" size="small" className="memory-item-toggle" aria-expanded={open} aria-controls={bodyId}
        aria-label={t(open ? "Hide the text of {name}" : "Show the text of {name}", { name: item.name })}
        icon={<AppIcon name={open ? "chevronDown" : "chevronRight"} size={14} />} onClick={() => setOpen(value => !value)} />
      <strong className="memory-item-name" title={item.name}>{item.name}</strong>
      <span className="memory-item-tags">
        <Tag minimal round className="memory-type" data-type={item.type}>{typeName(item.type, t)}</Tag>
        {showScope && <Tag minimal round className="memory-scope" icon={<AppIcon name={scopeIcons[item.scope] ?? "folder"} size={11} />}>{scopeName(item.scope, t)}</Tag>}
        <Tag minimal round className="memory-origin" data-origin={item.origin}>{originName(item.origin, t)}</Tag>
        {item.promotedTo && <Tag minimal round intent="success" className="memory-promoted" icon={<AppIcon name="arrowUp" size={11} />}
          title={t("Promoted to {path}", { path: item.promotedTo })}><bdi>{item.promotedTo}</bdi></Tag>}
      </span>
      <time className="memory-item-time" dateTime={modified.dateTime} title={modified.title}>{modified.label}</time>
      {actions && <span className="memory-item-actions">{actions}</span>}
    </div>
    {item.description && <p className="memory-item-description">{item.description}</p>}
    {open && <div className="memory-item-body" id={bodyId}>
      {item.body.trim() ? <pre tabIndex={0}>{item.body.trim()}</pre> : <p className="memory-empty">{t("This memory has no text.")}</p>}
      <p className="memory-item-facts"><code>{item.id}</code>
        {item.sourceSessions.length > 0 && <span title={item.sourceSessions.join("\n")}>
          {item.sourceSessions.length === 1 ? t("Learned in 1 session") : t("Learned in {count} sessions", { count: item.sourceSessions.length })}</span>}
      </p>
    </div>}
  </li>;
}
