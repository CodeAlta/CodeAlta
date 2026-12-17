import type { ClipboardEvent } from "react";
import { desktopShell } from "#neoastra";
import { ClipboardLimitError, needsFilePaste, readClipboardFiles } from "./hostDrops";

export { ClipboardLimitError };

/** Capture browser files synchronously. Defer a native read until the composer has reserved the draft. */
export function promptFilePaste(event: ClipboardEvent<HTMLElement>): File[] | "clipboard" | null {
  const { files, types } = event.clipboardData;
  if (files.length) return Array.from(files);
  return needsFilePaste(event.isTrusted, types, files.length, navigator.platform) ? "clipboard" : null;
}

export async function nativePaste(current: () => boolean, alreadyAttachedBytes = 0): Promise<File[]> {
  const { files } = await desktopShell.pasteFiles({});
  return readClipboardFiles(files, desktopShell.readDroppedFile, current, alreadyAttachedBytes);
}

export const filePasteFailure = "Could not paste files. Try dropping them on the prompt.";
