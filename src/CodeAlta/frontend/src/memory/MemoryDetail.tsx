import { useState, type ReactNode } from "react";
import { SegmentedControl, Tag } from "@blueprintjs/core";
import type { MemoryRecordDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { MarkdownContent } from "../MarkdownContent";
import { timelineTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import { originName, scopeIcons, scopeName, typeName } from "./memoryModel";

/**
 * One memory, whole: its name, what kind of fact it is, where it belongs and who wrote it, what it is about, its text
 * (read as Markdown, or as the source its file holds) and the facts of its file. `actions` are what can be done with it.
 * The links of its text open nothing: a memory is text an agent may have written.
 */
export function MemoryDetail({ item, actions }: { item: MemoryRecordDto; actions?: ReactNode }) {
  const { t, locale } = useShellLanguage();
  const [source, setSource] = useState(false);
  const created = timelineTime(item.created, locale), modified = timelineTime(item.modified, locale);
  const body = item.body.trim();
  return <article className="memory-detail" aria-label={item.name} data-memory-detail={item.id} data-memory-scope={item.scope} data-memory-bucket={item.bucket}>
    <header className="memory-detail-heading">
      <h3 title={item.name}>{item.name}</h3>
      {actions && <span className="memory-detail-actions">{actions}</span>}
    </header>
    <div className="memory-item-tags memory-detail-tags">
      <Tag minimal round className="memory-type" data-type={item.type}>{typeName(item.type, t)}</Tag>
      <Tag minimal round className="memory-scope" icon={<AppIcon name={scopeIcons[item.scope] ?? "folder"} size={11} />}>{scopeName(item.scope, t)}</Tag>
      <Tag minimal round className="memory-origin" data-origin={item.origin}>{originName(item.origin, t)}</Tag>
      {item.promotedTo && <Tag minimal round intent="success" className="memory-promoted" icon={<AppIcon name="arrowUp" size={11} />}
        title={t("Promoted to {path}", { path: item.promotedTo })}><bdi>{item.promotedTo}</bdi></Tag>}
    </div>
    {item.description && <p className="memory-detail-description">{item.description}</p>}
    <div className="memory-detail-toolbar">
      <SegmentedControl size="small" aria-label={t("View")} value={source ? "source" : "read"} onValueChange={value => setSource(value === "source")}
        options={[{ value: "read", label: t("Read") }, { value: "source", label: t("Source") }]} />
    </div>
    <div className="memory-detail-body" data-view={source ? "source" : "read"}>
      {!body ? <p className="memory-empty">{t("This memory has no text.")}</p>
        : source ? <pre tabIndex={0}>{body}</pre> : <MarkdownContent source={body} onOpenLink={null} />}
    </div>
    <dl className="memory-detail-facts">
      <div><dt>{t("Id")}</dt><dd><code>{item.id}</code></dd></div>
      <div><dt>{t("Created")}</dt><dd><time dateTime={created.dateTime} title={created.title}>{created.label}</time></dd></div>
      <div><dt>{t("Changed")}</dt><dd><time dateTime={modified.dateTime} title={modified.title}>{modified.label}</time></dd></div>
      {item.sourceSessions.length > 0 && <div><dt>{t("Learned in")}</dt>
        <dd title={item.sourceSessions.join("\n")}>{item.sourceSessions.length === 1 ? t("1 session") : t("{count} sessions", { count: item.sourceSessions.length })}</dd></div>}
    </dl>
  </article>;
}
