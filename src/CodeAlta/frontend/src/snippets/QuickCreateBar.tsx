import { useEffect, useRef, useState } from "react";
import { Button, Card, InputGroup, SegmentedControl, Tag } from "@blueprintjs/core";
import type { SnippetItem } from "#neoastra";
import { showToast } from "../appToaster";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import type { SnippetScope } from "./snippetModel";
import type { SnippetsController } from "./snippetsContext";

export type QuickCreatedSnippet = Readonly<{
  snippet: SnippetItem;
  displaced: SnippetItem | null;
}>;

const autoDismissMs = 10_000;

/**
 * Compact floating confirmation bar shown right after quick-creating a snippet from selected text (`Ctrl+Shift+1..9`
 * or `Ctrl+Alt+1..9`). Allows immediate title edit, live scope switching (`Project | Space | Global`), or Undo while
 * the selected range remains highlighted in the prompt editor.
 */
export function QuickCreateBar({
  created,
  controller,
  onUpdate,
  onDismiss,
}: {
  created: QuickCreatedSnippet;
  controller: SnippetsController;
  onUpdate: (next: QuickCreatedSnippet) => void;
  onDismiss: () => void;
}) {
  const { t } = useShellLanguage();
  const [title, setTitle] = useState(created.snippet.title);
  const [busy, setBusy] = useState(false);
  const [paused, setPaused] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    setTitle(created.snippet.title);
  }, [created.snippet.id, created.snippet.title]);

  useEffect(() => {
    if (paused || busy) return;
    const timer = window.setTimeout(onDismiss, autoDismissMs); // not a limit
    return () => window.clearTimeout(timer);
  }, [paused, busy, created.snippet.id, created.snippet.scope, created.snippet.title, onDismiss]);

  const currentScope = created.snippet.scope as SnippetScope;

  function failed(status: string) {
    showToast({ intent: "danger", message: status === "conflict" || status === "not_found"
      ? t("This snippet changed on disk. Reload to see the latest version.") : t("The operation did not complete.") }, "snippet-change-failed");
  }

  async function commitTitle() {
    const trimmed = title.trim();
    if (!trimmed || trimmed === created.snippet.title || busy) {
      setTitle(created.snippet.title);
      return;
    }
    setBusy(true);
    try {
      const reply = await controller.save({
        scope: currentScope,
        id: created.snippet.id,
        title: trimmed,
        body: created.snippet.body,
        shortcut: created.snippet.shortcut,
        expectedRevision: created.snippet.revision,
        replaceShortcut: false,
      });
      if (reply.status === "ok" && reply.snippet) {
        onUpdate({ ...created, snippet: reply.snippet });
      } else {
        setTitle(created.snippet.title);
        failed(reply.status);
      }
    } finally {
      setBusy(false);
    }
  }

  async function changeScope(nextScope: string) {
    if (nextScope === currentScope || busy) return;
    const target = nextScope as SnippetScope;
    setBusy(true);
    try {
      const reply = await controller.move(created.snippet, created.displaced, target, title.trim() || created.snippet.title);
      if (reply.status === "ok" && reply.snippet) {
        onUpdate({ snippet: reply.snippet, displaced: reply.displaced });
      } else failed(reply.status);
    } finally {
      setBusy(false);
    }
  }

  async function undo() {
    if (busy) return;
    setBusy(true);
    try {
      const reply = await controller.remove(created.snippet, created.displaced);
      // A newer quick-create may have replaced this bar while Undo was in flight.
      if (!rootRef.current) return;
      if (reply.status === "ok") onDismiss();
      else failed(reply.status);
    } finally {
      setBusy(false);
    }
  }

  return <Card
    ref={rootRef}
    elevation={2}
    compact
    className="snippet-quick-bar"
    role="status"
    aria-label={t("Saved as snippet")}
    onMouseEnter={() => setPaused(true)}
    onMouseLeave={() => { if (!rootRef.current?.contains(document.activeElement)) setPaused(false); }}
    onFocusCapture={() => setPaused(true)}
    onBlurCapture={event => {
      if (!rootRef.current?.contains(event.relatedTarget as Node | null)) {
        setPaused(false);
        if (!busy) void commitTitle();
      }
    }}
    onKeyDown={event => {
      if (event.key === "Escape" && !event.nativeEvent.isComposing && event.nativeEvent.keyCode !== 229) {
        event.preventDefault();
        event.stopPropagation();
        onDismiss();
      }
    }}>
    <div className="snippet-quick-bar-row">
      <span className="snippet-quick-bar-lead">
        <AppIcon name="snippet" size={14} />
        <strong>{t("Saved as snippet")}</strong>
        {created.snippet.shortcut && <Tag minimal intent="primary" className="snippet-key-tag">Ctrl+{created.snippet.shortcut}</Tag>}
        {created.displaced && created.snippet.shortcut && (
          <Tag minimal intent="warning" className="snippet-displaced-tag">
            {t("Replaces Ctrl+{slot} of {title}", { slot: created.snippet.shortcut, title: `“${created.displaced.title}”` })}
          </Tag>
        )}
      </span>
      <InputGroup
        small
        className="snippet-quick-bar-title"
        value={title}
        maxLength={80}
        disabled={busy}
        aria-label={t("Snippet title")}
        onChange={event => setTitle(event.target.value)}
        onKeyDown={event => {
          if (event.key === "Enter" && !event.nativeEvent.isComposing && event.nativeEvent.keyCode !== 229 && !event.repeat) {
            event.preventDefault();
            void commitTitle();
          }
        }}
      />
      <SegmentedControl
        small
        className="snippet-quick-bar-scope"
        value={currentScope}
        disabled={busy}
        onValueChange={value => void changeScope(value)}
        options={[
          { label: t("Project"), value: "project", disabled: !controller.projectId },
          { label: t("Space"), value: "space", disabled: !controller.spaceId },
          { label: t("Global"), value: "global" },
        ]}
      />
      <Button
        small
        variant="minimal"
        intent="warning"
        icon={<AppIcon name="rewind" size={13} />}
        disabled={busy}
        onClick={() => void undo()}>
        {t("Undo")}
      </Button>
      <Button
        small
        variant="minimal"
        icon={<AppIcon name="close" size={13} />}
        aria-label={t("Close")}
        onClick={onDismiss}
      />
    </div>
  </Card>;
}
