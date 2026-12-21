import type { SessionPromptImage } from "#neoastra";
import { AttachmentError, attachmentBytes, attachmentLimits, isImageAttachment, readAttachedFile } from "./promptImages";

/**
 * Files and folders dropped on the window from the file manager, as the host tells it with a `files-dropped` notice.
 * On Linux and Windows NeoAstra takes such a drop away from the page, which never gets its `drop` event: the host gives
 * the point in CSS pixels, the folders by their path and the files by an id the page reads their content with, once.
 * On macOS the page gets the drop itself and the host tells nothing.
 */
export type HostDrop = Readonly<{ x: number; y: number; folders: readonly string[]; files: readonly HostDroppedFile[] }>;
export type HostDroppedFile = Readonly<{ id: string; name: string; size: number }>;

/** What the composer under the point gets, as the detail of a `hostDropEvent` on the element of its surface. */
export type HostDropDetail = Readonly<{ files: File[]; folders: string[] }>;

/** The event the composer surface under a host drop receives. */
export const hostDropEvent = "codealta-host-drop";

/** The event a focused slide stage under a host drop receives when media files are dropped onto it. */
export const slideHostDropEvent = "codealta-slide-host-drop";

/** Dropped media files delivered to a focused slide stage. */
export type SlideHostDropDetail = Readonly<{ files: readonly Readonly<{ name: string; base64: string }>[] }>;

const slideMediaName = /\.(?:png|jpe?g|webp|gif|svg|mp4|webm)$/iu;

/**
 * A dropped file that was not attached: larger than an attachment, past what the prompt can still take in all, or that
 * the host could not read.
 */
export type HostDropProblem = Readonly<{ name: string; reason: "too_large" | "over_total" | "unreadable" }>;

type ReadDroppedFile = (request: { id: string }) => Promise<unknown>;

/** Makes a file the attachment it becomes in a prompt: an image as a PNG, any other file as it is (`readAttachedFile`). */
export type NormalizeDroppedFile = (file: File) => Promise<SessionPromptImage>;

// WebKitGTK reports Dolphin files as a URI list and screenshots as image data, but withholds the URIs, the image and File objects.
// Never intercept links with a text representation, ordinary text or synthetic paste events.
export function needsFilePaste(trusted: boolean, types: readonly string[], count: number, platform: string, html = ""): boolean {
  if (!trusted || !platform.startsWith("Linux") || count !== 0 || types.includes("text/plain")) return false;
  const uriOnly = types.length === 1 && types[0] === "text/uri-list";
  const image = types.some(type => type.startsWith("image/"));
  const nothingReadable = types.every(type => type === "Files");
  const copiedWebImage = types.length === 1 && types[0] === "text/html" && isImageOnlyHtml(html);
  return uriOnly || image || nothingReadable || copiedWebImage;
}

export function isImageOnlyHtml(html: string): boolean {
  if (!/<img\b/iu.test(html)) return false;
  const visibleText = html
    .replace(/<!--[\s\S]*?-->/gu, "")
    .replace(/<(script|style)\b[\s\S]*?<\/\1\s*>/giu, "")
    .replace(/<[^>]*>/gu, "")
    .replace(/&nbsp;|&#160;|&#xa0;/giu, "");
  return visibleText.trim() === "";
}

/** Raised when pasted clipboard files would exceed the total attachment limit of a prompt. */
export class ClipboardLimitError extends Error {
  constructor() { super("Clipboard files exceed the prompt limit."); }
}

/** Normalize one file at a time: only its attached size counts, and a refused image takes no space. */
export async function readClipboardFiles(
  items: readonly HostDroppedFile[],
  read: ReadDroppedFile,
  current: () => boolean,
  alreadyAttachedBytes = 0,
  normalize: (file: File) => Promise<SessionPromptImage | null> = file => readAttachedFile(file, null),
): Promise<SessionPromptImage[]> {
  const files: SessionPromptImage[] = [];
  let left = Math.max(0, attachmentLimits.totalBytes - alreadyAttachedBytes);
  for (const item of items) {
    if (!current()) return [];
    if (item.size <= 0 || item.size > attachmentLimits.fileBytes) throw new AttachmentError(item.name);
    if (left <= 0 || item.size > left && !imageName.test(item.name)) throw new ClipboardLimitError();
    let file: File;
    try {
      file = await readHostFile(item, read);
    } catch (error) {
      // Folders are already excluded on the host; a failed read here is not a folder error.
      if (error instanceof AttachmentError && error.unreadable) throw new Error(`Could not read clipboard file ${item.name}.`);
      throw error;
    }
    if (!current()) return [];
    if (file.size <= 0 || file.size > attachmentLimits.fileBytes) throw new AttachmentError(item.name);
    const attachment = await normalize(file);
    if (!current()) return [];
    if (!attachment) continue;
    left -= attachmentBytes([attachment]);
    if (left < 0) throw new ClipboardLimitError();
    files.push(attachment);
  }
  return files;
}

async function readHostFile(file: HostDroppedFile, read: ReadDroppedFile): Promise<File> {
  const reply = await readReply(read, file.id);
  if (reply.status === "too_large") throw new AttachmentError(file.name);
  const bytes = reply.status === "ok" && typeof reply.base64 === "string" ? decode(reply.base64) : null;
  if (!bytes) throw new AttachmentError(file.name, true);
  const type = typeof reply.mediaType === "string" && reply.mediaType.length <= 128 ? reply.mediaType : "";
  return new File([bytes], file.name, { type });
}

// The names of the images a prompt converts to PNG, by which a file may be smaller once attached than dropped.
const imageName = /\.(?:png|jpe?g|webp|gif|bmp)$/iu;

const idPattern = /^[0-9a-f]{32}$/u;

/** The drop of a `files-dropped` notice, or null for one that is not understood. */
export function readHostDrop(value: unknown): HostDrop | null {
  if (!value || typeof value !== "object") return null;
  const { x, y, folders, files } = value as Record<string, unknown>;
  if (typeof x !== "number" || typeof y !== "number" || !Number.isFinite(x) || !Number.isFinite(y)) return null;
  if (!Array.isArray(folders) || !Array.isArray(files) || folders.length + files.length === 0 || folders.length + files.length > 256) return null;
  if (!folders.every(path => typeof path === "string" && path.trim() !== "" && path.length <= 4096 && !path.includes("\0"))) return null;
  const read: HostDroppedFile[] = [];
  for (const file of files as unknown[]) {
    const { id, name, size } = (file ?? {}) as Record<string, unknown>;
    if (typeof id !== "string" || !idPattern.test(id) || typeof name !== "string" || !name.trim() || name.length > 1024
      || typeof size !== "number" || !Number.isInteger(size) || size < 0) return null;
    read.push(Object.freeze({ id, name, size }));
  }
  return Object.freeze({ x, y, folders: Object.freeze([...folders as string[]]), files: Object.freeze(read) });
}

/**
 * The composer surface a drop at a point goes to: the one under the point, else the one of the pane under the point, the
 * nearest region around the point that holds exactly one shown surface. Null over a dialog, or where the region holds
 * several (between two panes) or none.
 */
export function dropSurface(root: Document, x: number, y: number): HTMLElement | null {
  const hit = root.elementFromPoint(x, y);
  if (!hit) return null;
  const shown = (element: Element) => element.getClientRects().length > 0 && !element.closest("[inert]");
  const own = hit.closest<HTMLElement>(".prompt-surface");
  if (own) return shown(own) ? own : null;
  for (let node: Element | null = hit; node; node = node.parentElement) {
    if (node.matches("dialog, [role='dialog'], [role='alertdialog'], [aria-modal='true']")) return null;
    const inside = Array.from(node.querySelectorAll<HTMLElement>(".prompt-surface")).filter(shown);
    if (inside.length === 1) return inside[0];
    if (inside.length > 1) return null;
  }
  return null;
}

/**
 * Gives a host drop to the composer under its point: reads the content of each file from the host, then sends the
 * files and the folders to that composer's surface, which attaches them as it attaches a drop of the page and a folder
 * of Add folder…. A file larger than an attachment is not read. The others are read one at a time and counted as the
 * attachment they become (an image as its PNG), as the composer counts them, within what the prompt can still take in
 * all: what it holds already (`data-attached-bytes` of its surface) and the files read before. An image is given as its
 * PNG, so that the page never holds more than one prompt takes, whatever the number of files dropped; a file that is
 * not an image and is larger than what is left is not read, and none is once nothing is left.
 * @returns Whether a composer was under the point, and the files that could not be attached.
 */
export async function deliverHostDrop(drop: HostDrop, read: ReadDroppedFile, root: Document = document,
  normalize: NormalizeDroppedFile = file => readAttachedFile(file, null)): Promise<{ delivered: boolean; problems: HostDropProblem[] }> {
  const hit = root.elementFromPoint(drop.x, drop.y);
  const slideTarget = hit?.closest<HTMLElement>("[data-slide-drop-target]");
  if (slideTarget && slideTarget.getClientRects().length > 0 && !slideTarget.closest("[inert]") && drop.files.length > 0) {
    const mediaFiles: { name: string; base64: string }[] = [];
    const slideProblems: HostDropProblem[] = [];
    for (const file of drop.files) {
      if (!slideMediaName.test(file.name)) continue;
      if (file.size > attachmentLimits.fileBytes) { slideProblems.push({ name: file.name, reason: "too_large" }); continue; }
      const reply = await readReply(read, file.id);
      if (reply.status === "too_large") { slideProblems.push({ name: file.name, reason: "too_large" }); continue; }
      if (reply.status !== "ok" || typeof reply.base64 !== "string" || !reply.base64) { slideProblems.push({ name: file.name, reason: "unreadable" }); continue; }
      mediaFiles.push({ name: file.name, base64: reply.base64 });
    }
    if (slideTarget.isConnected && mediaFiles.length > 0) {
      slideTarget.dispatchEvent(new CustomEvent<SlideHostDropDetail>(slideHostDropEvent, { detail: Object.freeze({ files: Object.freeze(mediaFiles) }) }));
      return { delivered: true, problems: slideProblems };
    }
    if (slideProblems.length > 0) return { delivered: true, problems: slideProblems };
  }
  const target = dropSurface(root, drop.x, drop.y);
  if (!target) return { delivered: false, problems: [] };
  const files: File[] = [];
  const problems: HostDropProblem[] = [];
  let left = attachmentLimits.totalBytes - attachedBytes(target);
  for (const file of drop.files) {
    if (file.size > attachmentLimits.fileBytes) { problems.push({ name: file.name, reason: "too_large" }); continue; }
    if (left <= 0 || file.size > left && !imageName.test(file.name)) { problems.push({ name: file.name, reason: "over_total" }); continue; }
    let dropped: File;
    let attachment: SessionPromptImage;
    try {
      dropped = await readHostFile(file, read);
      attachment = await normalize(dropped);
    }
    catch (error) {
      problems.push({ name: file.name, reason: error instanceof AttachmentError && !error.unreadable ? "too_large" : "unreadable" }); continue;
    }
    // The file may also have grown since it was dropped.
    const size = attachmentBytes([attachment]);
    if (size > left) { problems.push({ name: file.name, reason: "over_total" }); continue; }
    left -= size;
    files.push(isImageAttachment(attachment) ? new File([decodeAttachment(attachment)], file.name, { type: "image/png" }) : dropped);
  }
  if (!target.isConnected) return { delivered: false, problems };
  if (files.length || drop.folders.length)
    target.dispatchEvent(new CustomEvent<HostDropDetail>(hostDropEvent, { detail: Object.freeze({ files, folders: [...drop.folders] }) }));
  return { delivered: true, problems };
}

// The bytes the prompt of a composer surface holds already, as the surface says them.
function attachedBytes(target: HTMLElement): number {
  const value = Number(target.dataset?.attachedBytes);
  return Number.isFinite(value) && value > 0 ? value : 0;
}

// The answer of `desktopShell.readDroppedFile`; a call that fails is a file that could not be read.
async function readReply(read: ReadDroppedFile, id: string): Promise<{ status?: unknown; mediaType?: unknown; base64?: unknown }> {
  try {
    const reply = await read({ id });
    return reply && typeof reply === "object" ? reply as { status?: unknown; mediaType?: unknown; base64?: unknown } : {};
  } catch { return {}; }
}

// The PNG of an image the prompt converted, which the composer attaches again as it is.
function decodeAttachment(attachment: SessionPromptImage): Uint8Array<ArrayBuffer> {
  return decode(attachment.base64) ?? new Uint8Array();
}

function decode(base64: string): Uint8Array<ArrayBuffer> | null {
  try { return Uint8Array.from(atob(base64), value => value.charCodeAt(0)); } catch { return null; }
}
