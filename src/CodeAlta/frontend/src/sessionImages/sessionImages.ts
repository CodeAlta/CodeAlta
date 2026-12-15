import { combinedImageSource, type TimelineImage, type TimelineImageReader, type TimelineImageSource } from "../timelineImages";

/** One image a session keeps: where the page reads it (the offset of its record and its index there), and what it is. */
export type SessionImage = Readonly<{ offset: string; index: number; title: string; mediaType: string | null; fromUser: boolean;
  tool: string | null; timestamp: string }>;

/** The images of a session, newest last, or the reason they could not be listed. */
export type SessionImageList = Readonly<{ status: "ok"; images: readonly SessionImage[]; truncated: boolean }
  | { status: "failed"; reason: string }>;

/** Which images the window shows: all of them, those the user gave, or those tools gave. */
export type SessionImageFilter = "all" | "user" | "tools";

/** The images of one day, newest first. */
export type SessionImageDay = Readonly<{ day: string; images: readonly SessionImage[] }>;

type ListRequest = { expectedEpoch: string; sessionId: string };
type Invoke = (request: ListRequest, options: { timeoutMilliseconds: number }) => Promise<unknown>;

const maximumImages = 2000;
const maximumTitleLength = 256;

/** Reads the list of the images of a session through `promptImages.list`; a failed transport is a failed list. */
export async function listSessionImages(invoke: Invoke, expectedEpoch: string, sessionId: string): Promise<SessionImageList> {
  try {
    return projectSessionImages(await invoke({ expectedEpoch, sessionId }, { timeoutMilliseconds: 60_000 }));
  } catch {
    return { status: "failed", reason: "read_failed" };
  }
}

/** Accepts the reply of `promptImages.list`; anything malformed is a failed list. */
export function projectSessionImages(reply: unknown): SessionImageList {
  if (!reply || typeof reply !== "object") return { status: "failed", reason: "read_failed" };
  const { status, images, truncated } = reply as Record<string, unknown>;
  if (status !== "ok") return { status: "failed", reason: typeof status === "string" ? status : "read_failed" };
  if (!Array.isArray(images) || images.length > maximumImages) return { status: "failed", reason: "read_failed" };
  const result: SessionImage[] = [];
  for (const value of images) {
    if (!value || typeof value !== "object") return { status: "failed", reason: "read_failed" };
    const { offset, index, title, mediaType, fromUser, tool, timestamp } = value as Record<string, unknown>;
    if (typeof offset !== "string" || !/^\d{1,19}$/.test(offset) || typeof index !== "number" || !Number.isInteger(index) || index < 0
      || typeof title !== "string" || !title || title.length > maximumTitleLength || mediaType !== null && typeof mediaType !== "string"
      || typeof fromUser !== "boolean" || tool !== null && typeof tool !== "string" || typeof timestamp !== "string" || Number.isNaN(Date.parse(timestamp)))
      return { status: "failed", reason: "read_failed" };
    result.push({ offset, index, title, mediaType: mediaType ?? null, fromUser, tool: tool ?? null, timestamp });
  }
  return { status: "ok", images: result, truncated: truncated === true };
}

/** The images a filter and a search keep, newest first. The search looks in the title and in the name of the tool. */
export function filterSessionImages(images: readonly SessionImage[], filter: SessionImageFilter, query: string): SessionImage[] {
  const words = query.toLocaleLowerCase().split(/\s+/).filter(Boolean);
  const kept: SessionImage[] = [];
  for (let position = images.length - 1; position >= 0; position--) {
    const image = images[position];
    if (filter === "user" && !image.fromUser || filter === "tools" && image.fromUser) continue;
    const text = `${image.title} ${image.tool ?? ""}`.toLocaleLowerCase();
    if (words.every(word => text.includes(word))) kept.push(image);
  }
  return kept;
}

/** Groups images that are newest first by the local day they were recorded, keeping their order. */
export function groupSessionImagesByDay(images: readonly SessionImage[]): SessionImageDay[] {
  const days: { day: string; images: SessionImage[] }[] = [];
  for (const image of images) {
    const day = localDay(new Date(image.timestamp));
    const last = days[days.length - 1];
    if (last?.day === day) last.images.push(image);
    else days.push({ day, images: [image] });
  }
  return days;
}

/** The local day of a time as `YYYY-MM-DD`. */
export function localDay(time: Date): string {
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${time.getFullYear()}-${pad(time.getMonth() + 1)}-${pad(time.getDate())}`;
}

/**
 * The images in the order given as one list for the image viewer, read through the images of their records: the
 * viewer goes from one to the next across messages. Consecutive images of one record share its source.
 */
export function sessionImageSource(images: readonly SessionImage[], read: TimelineImageReader): Readonly<{ images: TimelineImage[]; source: TimelineImageSource }> {
  const parts: { source: TimelineImageSource; images: TimelineImage[] }[] = [];
  for (const image of images) {
    const last = parts[parts.length - 1];
    const shown: TimelineImage = { index: image.index, title: image.title, mediaType: image.mediaType };
    if (last && last.source.key === read(image.offset).key) last.images.push(shown);
    else parts.push({ source: read(image.offset), images: [shown] });
  }
  return combinedImageSource(parts);
}

/** Widest thumbnail kept, in pixels: the window shows them at about half of it, twice as sharp on a dense screen. */
export const thumbnailWidth = 320;

/**
 * A small copy of a loaded image, as a `data:` URL: the window keeps only these, never the images themselves, so
 * that a session with hundreds of images does not hold them all. WebP where the page can write it, PNG otherwise,
 * which keeps transparency. An image that cannot be drawn keeps its own URL.
 */
export async function thumbnailUrl(url: string, width = thumbnailWidth): Promise<string> {
  try {
    const image = new Image();
    image.src = url;
    await image.decode();
    if (!(image.naturalWidth > 0) || !(image.naturalHeight > 0)) return url;
    const scale = Math.min(1, width / image.naturalWidth);
    if (scale === 1 && url.length < 64 * 1024) return url;
    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.round(image.naturalWidth * scale));
    canvas.height = Math.max(1, Math.round(image.naturalHeight * scale));
    const context = canvas.getContext("2d");
    if (!context) return url;
    context.drawImage(image, 0, 0, canvas.width, canvas.height);
    const webp = canvas.toDataURL("image/webp", 0.82);
    return webp.startsWith("data:image/webp") ? webp : canvas.toDataURL("image/png");
  } catch {
    return url;
  }
}
