import type { ClipboardEvent } from "react";
import { desktopShell, type SessionPromptImage } from "#neoastra";
import { attachmentBytes, attachmentLimits, isImageFile, readComposerFile } from "./promptImages";
import { ClipboardLimitError, needsFilePaste, readClipboardFiles } from "./hostDrops";

export { ClipboardLimitError };

/** Capture browser files synchronously. Defer a native read until the composer has reserved the draft. */
export function promptFilePaste(event: ClipboardEvent<HTMLElement>): File[] | "clipboard" | null {
  const { files, types } = event.clipboardData;
  if (files.length) return Array.from(files);
  return needsFilePaste(event.isTrusted, types, files.length, navigator.platform) ? "clipboard" : null;
}

/** Prepare a single batch for the captured draft, preserving filenames from the file manager. */
export async function readPromptFiles(source: readonly File[] | "clipboard", current: () => boolean,
  alreadyAttachedBytes: number, pasted: boolean, allowImages = true) {
  let refusedImages = false;
  async function normalize(file: File, asPasted = pasted) {
    if (!allowImages && isImageFile(file)) { refusedImages = true; return null; }
    return readComposerFile(file, asPasted);
  }
  if (source === "clipboard") {
    const { files, isImage } = await desktopShell.pasteFiles({});
    const added = await readClipboardFiles(files, desktopShell.readDroppedFile, current, alreadyAttachedBytes, file => normalize(file, isImage === true));
    return { added, refusedImages };
  }
  const added: SessionPromptImage[] = [];
  let total = alreadyAttachedBytes;
  for (const file of source) {
    const attachment = await normalize(file);
    if (!current()) break;
    if (!attachment) continue;
    total += attachmentBytes([attachment]);
    if (total > attachmentLimits.totalBytes) throw new ClipboardLimitError();
    added.push(attachment);
  }
  return { added, refusedImages };
}

export const filePasteFailure = "Could not paste files. Try dropping them on the prompt.";
