import { useEffect, useLayoutEffect, useRef, useState, type RefObject } from "react";
import { Button, Card, InputGroup, SegmentedControl, Tag } from "@blueprintjs/core";
import { showToast } from "../appToaster";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { matchSnippetGesture, scopeLabelKey, shortcutSlotStatus, type SnippetScope } from "./snippetModel";
import type { SnippetsController } from "./snippetsContext";

export type QuickCreateDraft = Readonly<{
  id: number;
  slot: number;
  body: string;
  defaultTitle: string;
  defaultScope: SnippetScope;
}>;

/**
 * Compact inline confirmation bar shown when quick-creating a snippet from selected text (`Ctrl+Shift+1..9`
 * or `Ctrl+Alt+1..9`). Nothing is written to disk until the user confirms with `Enter` or Save; `Esc` or Cancel
 * discards the draft cleanly while the selected range remains highlighted in the prompt editor.
 */
export function QuickCreateBar({
  draft,
  controller,
  onChangeSlot,
  savingRef,
  onDismiss,
}: {
  draft: QuickCreateDraft;
  controller: SnippetsController;
  onChangeSlot: (slot: number) => void;
  savingRef: RefObject<boolean>;
  onDismiss: (restoreFocus: boolean) => void;
}) {
  const { t } = useShellLanguage();
  const [title, setTitle] = useState(draft.defaultTitle);
  const [scope, setScope] = useState<SnippetScope>(draft.defaultScope);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const titleInputRef = useRef<HTMLInputElement>(null);
  const cancelButtonRef = useRef<HTMLButtonElement>(null);
  const barRef = useRef<HTMLDivElement>(null);

  useLayoutEffect(() => {
    const input = titleInputRef.current;
    if (input) {
      input.focus();
      input.select();
    }
  }, []);

  useLayoutEffect(() => {
    if (!saving && barRef.current === document.activeElement) titleInputRef.current?.focus();
  }, [saving, error]);

  useEffect(() => {
    setError(null);
  }, [draft.slot, scope]);

  const trimmedTitle = title.trim();
  const slotStatus = shortcutSlotStatus(controller.items, scope, draft.slot, null);

  async function confirmSave() {
    if (savingRef.current || !controller.available) return;
    if (!trimmedTitle) {
      setError(t("Enter a title for the snippet."));
      titleInputRef.current?.focus();
      return;
    }
    if ((scope === "project" && !controller.projectId) || (scope === "space" && !controller.spaceId)) return;
    savingRef.current = true;
    // Disabled controls lose focus to the page. Keep Escape here until the write settles.
    barRef.current?.focus({ preventScroll: true });
    setSaving(true);
    setError(null);
    try {
      const reply = await controller.save({
        scope,
        title: trimmedTitle,
        body: draft.body,
        shortcut: draft.slot,
        // A stale or incomplete list must not authorize displacement without a warning.
        replaceShortcut: !!slotStatus.sameScopeHolder,
      });
      if (!barRef.current || !savingRef.current) return;
      if (reply.status === "ok" && reply.snippet) {
        showToast({
          intent: "success",
          icon: <AppIcon name="check" size={16} />,
          message: t("Saved {title} on Ctrl+{slot}", { title: `“${reply.snippet.title}”`, slot: draft.slot }),
          timeout: 3500,
        }, "snippet-saved");
        onDismiss(barRef.current.contains(document.activeElement));
      } else {
        setError(reply.message || t("Could not save the snippet."));
      }
    } catch {
      if (barRef.current) setError(t("Could not save the snippet."));
    } finally {
      // A context change may have unmounted us and given the editor's lock to a new draft.
      if (barRef.current) {
        savingRef.current = false;
        setSaving(false);
      }
    }
  }

  return <Card
    ref={barRef}
    tabIndex={-1}
    elevation={2}
    compact
    className="snippet-quick-bar"
    role="region"
    aria-label={t("Save as snippet")}
    onKeyUpCapture={event => {
      // Blueprint buttons synthesize a click on Enter key-up, even after an ignored key-down.
      if (event.key === "Enter") event.stopPropagation();
    }}
    onKeyDownCapture={event => {
      const composing = event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229;
      if (event.key === "Enter") {
        if (composing && event.target === titleInputRef.current) return;
        const confirm = !event.defaultPrevented && !composing && !event.repeat && !event.shiftKey && !event.altKey && !event.metaKey && !event.ctrlKey;
        event.preventDefault();
        event.stopPropagation();
        if (!confirm || savingRef.current) return;
        if (cancelButtonRef.current?.contains(event.target as Node)) onDismiss(true);
        else void confirmSave();
        return;
      }
      if (event.defaultPrevented || composing) return;
      if (event.key === "Escape") {
        event.preventDefault();
        event.stopPropagation();
        if (!savingRef.current) onDismiss(true);
        return;
      }
      const gesture = matchSnippetGesture({
        key: event.key,
        code: event.code,
        ctrlKey: event.ctrlKey,
        altKey: event.altKey,
        shiftKey: event.shiftKey,
        metaKey: event.metaKey,
        repeat: event.repeat,
        isComposing: event.nativeEvent.isComposing,
        keyCode: event.nativeEvent.keyCode,
        defaultPrevented: event.defaultPrevented,
        getModifierState: key => event.nativeEvent.getModifierState(key),
      });
      if (gesture?.kind === "quickCreate") {
        event.preventDefault();
        event.stopPropagation();
        if (!savingRef.current) onChangeSlot(gesture.slot);
      }
    }}>
    <div className="snippet-quick-bar-row">
      <span className="snippet-quick-bar-lead">
        <AppIcon name="snippet" size={14} />
        <strong>{t("Save as snippet")}</strong>
        <Tag minimal intent="primary" className="snippet-key-tag">Ctrl+{draft.slot}</Tag>
      </span>
      <InputGroup
        inputRef={titleInputRef}
        small
        className="snippet-quick-bar-title"
        value={title}
        maxLength={80}
        disabled={saving}
        placeholder={t("Snippet title")}
        aria-label={t("Snippet title")}
        onChange={event => {
          setTitle(event.target.value);
          if (error) setError(null);
        }}
      />
      <SegmentedControl
        small
        className="snippet-quick-bar-scope"
        value={scope}
        disabled={saving}
        onValueChange={value => setScope(value as SnippetScope)}
        options={[
          { label: t("Project"), value: "project", disabled: !controller.projectId },
          { label: t("Space"), value: "space", disabled: !controller.spaceId },
          { label: t("Global"), value: "global" },
        ]}
      />
      <span className="snippet-quick-bar-actions">
        <Button
          size="small"
          intent="primary"
          loading={saving}
          disabled={saving || !trimmedTitle}
          endIcon={<kbd>Enter</kbd>}
          onClick={() => void confirmSave()}>
          {t("Save")}
        </Button>
        <Button
          ref={cancelButtonRef}
          size="small"
          variant="minimal"
          disabled={saving}
          endIcon={<kbd>Esc</kbd>}
          onClick={() => onDismiss(true)}>
          {t("Cancel")}
        </Button>
      </span>
    </div>
    {slotStatus.sameScopeHolder && (
      <div className="snippet-quick-bar-notice">
        <Tag
          minimal
          intent="warning"
          className="snippet-displaced-tag"
          icon={<AppIcon name="warning" size={12} />}
          title={t("Replaces Ctrl+{slot} of {title}", { slot: draft.slot, title: `“${slotStatus.sameScopeHolder.title}”` })}>
          {t("Replaces Ctrl+{slot} of {title}", { slot: draft.slot, title: `“${slotStatus.sameScopeHolder.title}”` })}
        </Tag>
      </div>
    )}
    {slotStatus.higherScopeHolder && (
      <div className="snippet-quick-bar-notice">
        <Tag
          minimal
          intent="none"
          className="snippet-override-tag"
          icon={<AppIcon name="info" size={12} />}
          title={t("Overridden by {scope}", { scope: `${t(scopeLabelKey(slotStatus.higherScopeHolder.scope))} (${slotStatus.higherScopeHolder.title})` })}>
          {t("Overridden by {scope}", { scope: t(scopeLabelKey(slotStatus.higherScopeHolder.scope)) })}
        </Tag>
      </div>
    )}
    {error && (
      <div className="snippet-quick-bar-error" role="alert">
        <AppIcon name="error" size={13} />
        <span>{error}</span>
      </div>
    )}
  </Card>;
}
