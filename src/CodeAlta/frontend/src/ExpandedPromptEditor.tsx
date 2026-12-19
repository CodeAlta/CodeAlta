import { useRef, type ClipboardEventHandler, type RefObject, type ReactNode } from "react";
import type { AttachmentReferences } from "./promptImages";
import { AppWindow } from "./AppWindow";
import { dispatchExpandedComposerKey } from "./composerKeyboard";
import { ProjectReferencePicker } from "./ProjectReferencePicker";
import { ReferencePicker } from "./ReferencePicker";
import { ModelReferencePicker } from "./modelReference/ModelReferencePicker";
import { useShellLanguage } from "./shellLanguage";
import { PromptEditor, type PromptInput } from "./PromptEditor";

export function ExpandedPromptEditor({ text, onChange, onClose, onPaste, attachments, input, attachmentReferences, onCompositionStart, allowModelReferences = true, allowSnippetCreate }: {
  text: string; onChange: (text: string) => void; onClose: () => void;
  onPaste?: ClipboardEventHandler<HTMLElement>; attachments?: ReactNode;
  input?: RefObject<PromptInput | null>; attachmentReferences?: AttachmentReferences;
  onCompositionStart?: () => void; allowModelReferences?: boolean;
  allowSnippetCreate?: boolean;
}) {
  const { t } = useShellLanguage();
  const ownInput = useRef<PromptInput>(null);
  const editor = input ?? ownInput;
  const escape = () => { if (!editor.current?.cancelSnippetDraft()) onClose(); };

  return <AppWindow storageKey="codealta.desktop.window.prompt-editor.v1" className="expanded-prompt-dialog" titleId="expanded-prompt-title" title={t("Edit prompt")}
    preferredSize={viewport => ({ width: Math.min(1000, viewport.width - 40), height: Math.min(760, viewport.height - 40) })}
    minimumSize={{ width: 420, height: 280 }} onClose={onClose} closeLabel={t("Close")}
    // StrictMode remounts Monaco after the dialog opens. Focus the editor that survives that commit.
    onOpened={() => queueMicrotask(() => editor.current?.focus())}
    onCancel={event => { event.preventDefault(); escape(); }} onKeyDown={event => {
      // Modal editing must never fall through to shell shortcuts or the regular composer's Send/Steer.
      event.stopPropagation();
      // Metadata/picker buttons retain native keyboard activation. Only Monaco
      // editing keys (and dialog-wide Escape) use the editor close shortcut.
      if (!editor.current?.contains(event.target as Node) && event.key !== "Escape") return;
      if (dispatchExpandedComposerKey({ key: event.key, ctrlKey: event.ctrlKey, shiftKey: event.shiftKey,
        altKey: event.altKey, metaKey: event.metaKey, repeat: event.repeat,
        isComposing: event.nativeEvent.isComposing, keyCode: event.nativeEvent.keyCode,
        defaultPrevented: event.defaultPrevented }, event.key === "Escape" ? escape : onClose)) event.preventDefault();
      else if (event.key === "Escape") event.preventDefault();
    }}>
    {attachments}
    <div className="expanded-prompt-panes">
      <PromptEditor ref={editor} allowSnippetCreate={allowSnippetCreate} attachmentReferences={attachmentReferences} expanded label={t("Expanded prompt")}
        value={text} onChange={onChange} onPaste={onPaste} onCompositionStart={onCompositionStart}
        onKeyDown={event => {
          if (dispatchExpandedComposerKey({ ...event, isComposing: event.nativeEvent.isComposing,
            keyCode: event.nativeEvent.keyCode }, onClose)) { event.preventDefault(); event.stopPropagation(); }
        }} />
    </div>
    <ProjectReferencePicker text={text} edit={onChange} input={editor} />
    <ReferencePicker edit={onChange} input={editor} />
    {allowModelReferences && <ModelReferencePicker input={editor} />}
    <p id="expanded-prompt-hint">{t("Escape / Ctrl+Enter close · Enter new line · Draft preserved; nothing is sent.")}</p>
  </AppWindow>;
}
