import { useRef, useState, useSyncExternalStore, type ClipboardEvent } from "react";
import type { SessionPromptImage } from "#neoastra";
import type { PromptInput } from "./PromptEditor";
import { appendReferencedFiles, attachmentTarget, editReferencedFile } from "./attachmentReferences";
import { AttachmentError, attachmentBytes, attachmentLimits, createImageDrafts, readComposerFile } from "./promptImages";
import { translate, type Locale, type MessageKey } from "./localization";
import { ClipboardLimitError, filePasteFailure, nativePaste, promptFilePaste } from "./promptFilePaste";
import { PromptImageAttachments } from "./PromptImageAttachments";

// App supplies positive owned-local-draft eligibility and a capture of its exact lifetime.
// This is draft storage only, never image-model or Send authority.
export function useLocalDraftImages(owner: ReturnType<typeof createImageDrafts>, key: string,
  capture: (editingChip?: boolean) => (() => boolean) | null, invalidate: () => void, locale: Locale) {
  useSyncExternalStore(owner.subscribe, owner.getSnapshot);
  const t = (key: MessageKey, parameters?: Record<string, string | number>) => translate(locale, key, parameters);
  const images = owner.get(key);
  const input = useRef<PromptInput>(null), expandedInput = useRef<PromptInput>(null);
  const editor = () => expandedInput.current ?? input.current;
  // What the last edit was refused for: true for the general refusal, or the message of a file that could not be attached.
  const [notice, setNotice] = useState<boolean | string>(false);
  function paste(event: ClipboardEvent<HTMLElement>) {
    const source = promptFilePaste(event);
    if (!source) return;
    event.preventDefault();
    void attach(source, event.currentTarget, source !== "clipboard");
  }
  // The files chosen, dropped or pasted: an image as a PNG, any other file as it is.
  async function attach(source: readonly File[] | "clipboard", origin: HTMLElement, pasted = false) {
    if (source !== "clipboard" && !source.length) return;
    invalidate();
    const target = attachmentTarget(editor());
    const current = capture();
    const original = owner.get(key);
    const valid = () => current?.() === true && origin.isConnected && !origin.closest("[inert]") && owner.get(key) === original;
    if (!valid()) { setNotice(true); return; }
    const finish = owner.beginRead(key);
    if (!finish) { setNotice(true); return; }
    try {
      const files = source === "clipboard" ? await nativePaste(valid, attachmentBytes(original)) : source;
      if (!valid()) return;
      if (!files.length) { setNotice(t(filePasteFailure)); return; }
      const added = [];
      let total = attachmentBytes(original);
      for (const file of files) {
        const attachment = await readComposerFile(file, pasted);
        if (!valid()) return;
        total += attachmentBytes([attachment]);
        if (total > attachmentLimits.totalBytes) { setNotice(t("The attachments of a prompt are limited to {size} MB in all.", { size: attachmentLimits.totalBytes / 1024 / 1024 })); return; }
        added.push(attachment);
      }
      if (!appendReferencedFiles(owner, key, original, added, target)) {
        setNotice(t("Couldn't update the attachments. Check the draft and prompt length, then try again.")); return;
      }
      invalidate(); setNotice(false);
    } catch (error) {
      if (!valid()) return;
      setNotice(error instanceof ClipboardLimitError
        ? t("The attachments of a prompt are limited to {size} MB in all.", { size: attachmentLimits.totalBytes / 1024 / 1024 })
        : !(error instanceof AttachmentError) ? (source === "clipboard" ? t(filePasteFailure) : true) : error.unreadable ? t("Could not read {name}: a folder cannot be attached.", { name: error.message })
          : t("Could not attach {name}: a file of 1 byte to {size} MB is required.", { name: error.message, size: attachmentLimits.fileBytes / 1024 / 1024 }));
    }
    finally { finish(); }
  }
  // The attachments that are no file of the user, once each: the links of the attach menu (issues, a folder), which become
  // text when the prompt is sent, and the outputs of the shell commands of the prompt.
  function addLinks(links: readonly SessionPromptImage[]) {
    invalidate();
    if (!capture()) { setNotice(true); return; }
    const current = owner.get(key);
    const added = links.filter(link => !current.some(item => item.mediaType === link.mediaType && item.base64 === link.base64));
    if (added.length) setNotice(!owner.replace(key, current, [...current, ...added]));
  }
  // Attachments taken out of the draft by their content: the output of a shell command its panel takes out.
  function remove(attachments: readonly SessionPromptImage[]) {
    invalidate();
    if (!capture()) { setNotice(true); return; }
    const current = owner.get(key);
    const kept = current.filter(item => !attachments.some(value => value.mediaType === item.mediaType && value.base64 === item.base64));
    if (kept.length !== current.length) setNotice(!owner.replace(key, current, kept));
  }
  const editable = !!capture(true);
  const attachments = <PromptImageAttachments images={images} disabled={!editable}
    notice={typeof notice === "string" ? notice : notice ? t("Local image edit refused. Use a supported image and a writable owned draft; original attachments are retained.") : null}
    rename={(index, title) => {
      invalidate(); if (!capture(true)) return;
      setNotice(editReferencedFile(owner, key, images, index, title, editor()) ? false
        : t("Couldn't update the attachments. Check the draft and prompt length, then try again."));
    }} remove={index => {
      invalidate(); if (capture(true)) setNotice(!editReferencedFile(owner, key, images, index, null, editor()));
    }} />;
  return { input, expandedInput, references: owner.references(key), images, paste, attach, addLinks, remove, attachments, invalidate };
}
