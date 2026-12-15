import { combinedImageSource, type TimelineImage, type TimelineImageReader, type TimelineImageSource } from "../timelineImages";

/**
 * One attachment a session keeps: an image of a message or of a tool result, or a file attached to a message. The page
 * reads an image, or shows a file, by the offset of its record and its index among those of its kind there.
 */
export type SessionAttachment = Readonly<{ kind: "image" | "file"; offset: string; index: number; title: string; mediaType: string | null;
  fromUser: boolean; tool: string | null; timestamp: string }>;

/** The attachments of a session, newest last, and whether a file can be shown in the file manager; or why they could not be listed. */
export type SessionAttachmentList = Readonly<{ status: "ok"; attachments: readonly SessionAttachment[]; truncated: boolean; canReveal: boolean }
  | { status: "failed"; reason: string }>;

/** Which attachments the window shows: all of them, the images the user pasted, the images tools gave, or the files. */
export type SessionAttachmentFilter = "all" | "pasted" | "tools" | "files";

/** The attachments of one day, newest first. */
export type SessionAttachmentDay = Readonly<{ day: string; attachments: readonly SessionAttachment[] }>;

type ListRequest = { expectedEpoch: string; sessionId: string };
type Invoke = (request: ListRequest, options: { signal?: AbortSignal }) => Promise<unknown>;

const maximumAttachments = 2000;
const maximumTitleLength = 256;

/** Reads the list of the attachments of a session through `promptImages.list`; a failed transport is a failed list. */
export async function listSessionAttachments(invoke: Invoke, expectedEpoch: string, sessionId: string, signal?: AbortSignal): Promise<SessionAttachmentList> {
  try {
    return projectSessionAttachments(await invoke({ expectedEpoch, sessionId }, { signal }));
  } catch {
    return { status: "failed", reason: "read_failed" };
  }
}

/** Accepts the reply of `promptImages.list`; anything malformed is a failed list. */
export function projectSessionAttachments(reply: unknown): SessionAttachmentList {
  if (!reply || typeof reply !== "object") return { status: "failed", reason: "read_failed" };
  const { status, attachments, truncated, canReveal } = reply as Record<string, unknown>;
  if (status !== "ok") return { status: "failed", reason: typeof status === "string" ? status : "read_failed" };
  if (!Array.isArray(attachments) || attachments.length > maximumAttachments) return { status: "failed", reason: "read_failed" };
  const result: SessionAttachment[] = [];
  const seen = new Set<string>();
  for (const value of attachments) {
    if (!value || typeof value !== "object") return { status: "failed", reason: "read_failed" };
    const { kind, offset, index, title, mediaType, fromUser, tool, timestamp } = value as Record<string, unknown>;
    if (kind !== "image" && kind !== "file" || typeof offset !== "string" || !/^(0|[1-9]\d{0,18})$/.test(offset)
      || offset.length === 19 && offset > "9223372036854775807" || typeof index !== "number" || !Number.isInteger(index) || index < 0 || index > 2147483647
      || typeof title !== "string" || !title || title.length > maximumTitleLength || mediaType !== null && typeof mediaType !== "string"
      || typeof fromUser !== "boolean" || tool !== null && typeof tool !== "string" || typeof timestamp !== "string" || Number.isNaN(Date.parse(timestamp)))
      return { status: "failed", reason: "read_failed" };
    const key = `${kind}:${offset}:${index}`;
    if (seen.has(key)) return { status: "failed", reason: "read_failed" };
    seen.add(key);
    result.push({ kind, offset, index, title, mediaType: mediaType ?? null, fromUser, tool: tool ?? null, timestamp });
  }
  return { status: "ok", attachments: result, truncated: truncated === true, canReveal: canReveal === true };
}

/** Whether an attachment is one a filter keeps. */
export function attachmentMatches(attachment: SessionAttachment, filter: SessionAttachmentFilter): boolean {
  return filter === "all" || (filter === "files" ? attachment.kind === "file"
    : attachment.kind === "image" && (filter === "pasted") === attachment.fromUser);
}

/** The attachments a filter and a search keep, newest first. The search looks in the title and in the name of the tool. */
export function filterSessionAttachments(attachments: readonly SessionAttachment[], filter: SessionAttachmentFilter, query: string): SessionAttachment[] {
  const words = query.toLocaleLowerCase().split(/\s+/).filter(Boolean);
  const kept: SessionAttachment[] = [];
  for (let position = attachments.length - 1; position >= 0; position--) {
    const attachment = attachments[position];
    if (!attachmentMatches(attachment, filter)) continue;
    const text = `${attachment.title} ${attachment.tool ?? ""}`.toLocaleLowerCase();
    if (words.every(word => text.includes(word))) kept.push(attachment);
  }
  return kept;
}

/** Groups attachments that are newest first by the local day they were recorded, keeping their order. */
export function groupSessionAttachmentsByDay(attachments: readonly SessionAttachment[]): SessionAttachmentDay[] {
  const days: { day: string; attachments: SessionAttachment[] }[] = [];
  for (const attachment of attachments) {
    const day = localDay(new Date(attachment.timestamp));
    const last = days[days.length - 1];
    if (last?.day === day) last.attachments.push(attachment);
    else days.push({ day, attachments: [attachment] });
  }
  return days;
}

/** The local day of a time as `YYYY-MM-DD`. */
export function localDay(time: Date): string {
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${time.getFullYear()}-${pad(time.getMonth() + 1)}-${pad(time.getDate())}`;
}

/**
 * The images among attachments, in the order given, as one list for the image viewer, read through the images of their
 * records: the viewer goes from one image to the next across messages, and passes the files. Consecutive images of one
 * record share its source. `positions` gives, for each attachment, its place in the list of the viewer, or -1 for a file.
 */
export function sessionImageSource(attachments: readonly SessionAttachment[], read: TimelineImageReader):
  Readonly<{ images: TimelineImage[]; source: TimelineImageSource; positions: number[] }> {
  const parts: { source: TimelineImageSource; images: TimelineImage[] }[] = [];
  const positions: number[] = [];
  let count = 0;
  for (const attachment of attachments) {
    if (attachment.kind !== "image") { positions.push(-1); continue; }
    positions.push(count++);
    const last = parts[parts.length - 1];
    const shown: TimelineImage = { index: attachment.index, title: attachment.title, mediaType: attachment.mediaType };
    const source = read(attachment.offset);
    if (last && last.source.key === source.key) last.images.push(shown);
    else parts.push({ source, images: [shown] });
  }
  return { ...combinedImageSource(parts), positions };
}

/** The short name of the type of a file, from its media type: `PDF`, `MP3`, `TXT`; null when it says nothing. */
export function fileTypeLabel(mediaType: string | null): string | null {
  if (!mediaType || mediaType === "application/octet-stream") return null;
  const subtype = mediaType.split(";")[0].split("/")[1]?.trim();
  if (!subtype) return null;
  const known: Record<string, string> = { "vnd.openxmlformats-officedocument.wordprocessingml.document": "DOCX", "msword": "DOC",
    "vnd.openxmlformats-officedocument.spreadsheetml.sheet": "XLSX", "vnd.ms-excel": "XLS", "vnd.openxmlformats-officedocument.presentationml.presentation": "PPTX",
    "vnd.ms-powerpoint": "PPT", "epub+zip": "EPUB", "plain": "TXT", "markdown": "MD", "mpeg": "MP3", "x-wav": "WAV", "javascript": "JS", "x-python": "PY" };
  const label = Object.hasOwn(known, subtype) ? known[subtype] : subtype.replace(/^(x-|vnd\.)/u, "").split(/[.+-]/u)[0];
  return label && label.length <= 6 ? label.toUpperCase() : null;
}

/** The sizes a tile of the window can have, in CSS pixels: the width it takes at least in the grid, by steps. */
export const tileSizes = Object.freeze({ minimum: 100, maximum: 360, step: 20, initial: 160 });

/** Where the window keeps the size its tiles were given last. */
export const tileSizeKey = "codealta.desktop.session-attachments.tile-size.v1";

/** A size of the tiles within the bounds and on a step; the initial size for anything that is not a number. */
export function clampTileSize(value: unknown): number {
  const number = typeof value === "string" ? Number(value) : value;
  if (typeof number !== "number" || !Number.isFinite(number)) return tileSizes.initial;
  const stepped = tileSizes.minimum + Math.round((number - tileSizes.minimum) / tileSizes.step) * tileSizes.step;
  return Math.min(tileSizes.maximum, Math.max(tileSizes.minimum, stepped));
}

/** The size of the tiles the window was given last; the initial size when none was kept or storage is not available. */
export function readTileSize(storage?: Pick<Storage, "getItem"> | null): number {
  try { return clampTileSize((storage === undefined ? globalThis.localStorage : storage)?.getItem(tileSizeKey) ?? undefined); } catch { return tileSizes.initial; }
}

/** Keeps the size of the tiles for the next window; storage that refuses keeps nothing. */
export function writeTileSize(size: number, storage?: Pick<Storage, "setItem"> | null): void {
  try { (storage === undefined ? globalThis.localStorage : storage)?.setItem(tileSizeKey, String(clampTileSize(size))); } catch { /* The size is only not kept. */ }
}

/** The size of the tiles one step larger or smaller. */
export function steppedTileSize(size: number, step: 1 | -1): number {
  return clampTileSize(clampTileSize(size) + step * tileSizes.step);
}

/**
 * How wide the small copy of an image is for tiles of a size, in pixels: twice the size, for a dense screen, by steps of
 * 80 and between 240 and 720. A tile the grid stretches past its size draws it a little larger.
 */
export function thumbnailWidthFor(tileSize: number): number {
  return Math.min(720, Math.max(240, Math.ceil(clampTileSize(tileSize) * 2 / 80) * 80));
}

/** Widest thumbnail kept for the initial size of the tiles, in pixels. */
export const thumbnailWidth = thumbnailWidthFor(tileSizes.initial);

/**
 * A small copy of a loaded image, as a `data:` URL: the window keeps only these, never the images themselves, so
 * that a session with hundreds of images does not hold them all. WebP where the page can write it, PNG otherwise,
 * which keeps transparency. A failed decode never puts a full-size image in the thumbnail cache.
 */
export async function thumbnailUrl(url: string, width = thumbnailWidth): Promise<string | null> {
  try {
    const image = new Image();
    image.src = url;
    await image.decode();
    if (!(image.naturalWidth > 0) || !(image.naturalHeight > 0)) return null;
    const scale = Math.min(1, width / Math.max(image.naturalWidth, image.naturalHeight));
    if (scale === 1 && url.length < 64 * 1024) return url;
    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.round(image.naturalWidth * scale));
    canvas.height = Math.max(1, Math.round(image.naturalHeight * scale));
    const context = canvas.getContext("2d");
    if (!context) return null;
    context.drawImage(image, 0, 0, canvas.width, canvas.height);
    const webp = canvas.toDataURL("image/webp", 0.82);
    return webp.startsWith("data:image/") ? webp : null;
  } catch {
    return null;
  }
}
