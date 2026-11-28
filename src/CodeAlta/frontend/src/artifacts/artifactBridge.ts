import { safeMarkdownHref } from "../markdownLinks";

/** The version of the conversation between the page of an artifact and the window that shows it. */
export const artifactBridgeVersion = "1.0";

/** The most problems of a page the window keeps: the latest ones. */
export const maximumPageErrors = 50;

/** The longest text of one problem the window takes from a page. */
const messageLimit = 2000;
/** A page proposes a link once in this time at most, in milliseconds. */
const linkInterval = 1000;
/** A page proposes a message for a session once in this time at most, in milliseconds; and the longest such message. */
const draftInterval = 2000;
export const maximumDraftLength = 16 * 1024;
/** The longest selector and the longest text of an element a page gives for a comment. */
const pickSelectorLimit = 512, pickTextLimit = 300;
/** The longest id of a request a page gives, which the answer carries back. */
const idLimit = 64;
/** The most elements of a page that are selected at once. */
export const maximumSelection = 32;
/** A page tells what is selected once in this time at most, in milliseconds: what it says in between is told at its end, the last only. */
export const selectionInterval = 100;

/** Something that went wrong in the page: an uncaught error, a rejected promise, what its policy refused, `console.error`. */
export type ArtifactPageError = Readonly<{ kind: "error" | "rejection" | "policy" | "console"; message: string; source?: string; line?: number; column?: number }>;

/** An element of a page the person pointed at, as the page describes it: data of the page, bounded and checked. */
export type ArtifactPick = Readonly<{ page: string; selector: string; tag: string; text: string; rect: Readonly<{ x: number; y: number; width: number; height: number }> | null }>;

/** Where a document is scrolled. */
export type ArtifactScroll = Readonly<{ x: number; y: number }>;

/** What the window does for the page of an artifact. */
export type ArtifactBridgeHost = Readonly<{
  theme(): "light" | "dark";
  /**
   * A page proposes a link to the web: the window shows where it goes, and the user opens it or not. A page says that
   * the user clicked; the window cannot know it, so nothing opens on the word of a page. False when it is not shown.
   */
  proposeLink(url: string): boolean;
  /**
   * A page proposes a message for the session beside it: the window shows it to the person, who puts it in their
   * prompt or not, and sends it or not. A page never writes in a prompt and never sends one. False when it is not shown.
   */
  proposeMessage?(text: string): boolean;
  /** A document of the artifact is there: the first of a view, or the one a link of the page led to. */
  onDocument(path: string): void;
  /** The document that is there was read and ran the scripts it starts with: one whose script never ends does not say so. */
  onLoaded?(): void;
  onError(error: ArtifactPageError): void;
  /** Whether the keys go to a field of the page. */
  onFocus(editable: boolean): void;
  /** Where the document at a path was scrolled when it was last shown; null when it was not. */
  scrollOf(path: string): ArtifactScroll | null;
  onScroll(path: string, scroll: ArtifactScroll): void;
  /** The values of the tweaks of the artifact a document starts with, by the id of each; none when the artifact has no tweak. */
  tweaks?(): Readonly<Record<string, string>>;
  /** The person pointed at an element while the window asked them to; null when they left the mode in the page (Escape). */
  onPick?(pick: ArtifactPick | null): void;
  /** The elements selected in the document that shows, by the ids its markup gives them (`data-alta-id`); none for a document that starts. */
  onSelection?(ids: readonly string[]): void;
}>;

/** The end of the port a page hands over, as much of it as the bridge uses: a `MessagePort` is one. */
// (`any` for its event: the event of a real port and the one a test gives both fit.)
export type ArtifactPort = { postMessage(message: unknown): void; close(): void; onmessage: ((event: any) => unknown) | null };

type Message = { jsonrpc?: unknown; id?: unknown; method?: unknown; params?: unknown };
const record = (value: unknown): value is Record<string, unknown> => !!value && typeof value === "object" && !Array.isArray(value);
const kinds = new Set(["error", "rejection", "policy", "console"]);

/**
 * The window's side of the conversation with the page of an artifact. The frame of the page hands over a port with its
 * first message (`artifact/initialize`), which its caller has checked to come from that frame and from the origin of
 * its view; everything else goes over the port. A document that follows another one in the frame hands over a new
 * port: the one before is closed.
 *
 * Nothing a page says is trusted: every value is checked for its kind and its size, and the page gets only what is
 * listed here. It cannot reach a session, a file or the network through the bridge, and it opens nothing: a link it
 * names is shown to the user, who decides.
 */
export class ArtifactBridge {
  private port: ArtifactPort | null = null;
  private path = "";
  private linkedAt = Number.NEGATIVE_INFINITY;
  private draftedAt = Number.NEGATIVE_INFINITY;
  private picking = false;
  private selectedAt = Number.NEGATIVE_INFINITY;
  private selectionLater: { ids: string[]; timer: ReturnType<typeof setTimeout> } | null = null;

  constructor(private readonly host: ArtifactBridgeHost, private readonly now: () => number = Date.now) {}

  /** Takes the first message of a document and its port. False when the message is not the one that starts the conversation. */
  connect(data: unknown, port: ArtifactPort | null | undefined): boolean {
    if (!port || !record(data) || data.jsonrpc !== "2.0" || data.method !== "artifact/initialize" || data.id !== 0) return false;
    const params = record(data.params) ? data.params : {};
    // The document before is gone with its port: nothing it still says is heard.
    this.stop();
    this.port = port;
    this.path = typeof params.path === "string" ? params.path.slice(0, 1024) : "";
    port.onmessage = (event: { data: unknown }) => this.receive(event.data);
    // A page written for a later bridge is answered that this one is not it: it then works as without a window.
    if (typeof params.bridgeVersion !== "string" || !/^1\.\d{1,4}$/u.test(params.bridgeVersion)) {
      port.postMessage({ jsonrpc: "2.0", id: 0, error: { code: -32600, message: `This window speaks version ${artifactBridgeVersion} of the bridge.` } });
      this.stop();
      return true;
    }
    port.postMessage({ jsonrpc: "2.0", id: 0, result: {
      bridgeVersion: artifactBridgeVersion, theme: this.host.theme(), scroll: this.host.scrollOf(this.path), tweaks: this.host.tweaks?.() ?? {},
    } });
    this.host.onDocument(this.path);
    // A document that follows another one ends the pointing: the person asked to point at the page they saw, and a
    // port that is handed over while they point is not told that they do.
    if (this.picking) { this.picking = false; this.host.onPick?.(null); }
    // What was selected was selected in the document before.
    this.host.onSelection?.([]);
    return true;
  }

  /** Sets what is selected in the page: the page marks those elements, and does not say it back. */
  select(ids: readonly string[]): void {
    this.port?.postMessage({ jsonrpc: "2.0", method: "host/selection.set", params: { ids: selectionOf(ids) } });
  }

  /** Gives the page the values of the tweaks of its artifact, as the person set them. */
  applyTweaks(values: Readonly<Record<string, string>>): void {
    this.port?.postMessage({ jsonrpc: "2.0", method: "host/tweaks-apply", params: { values } });
  }

  /** Asks the person to point at an element of the page, or ends that: the page then marks nothing. */
  pickMode(on: boolean): void {
    this.picking = on;
    this.port?.postMessage({ jsonrpc: "2.0", method: "host/pick-mode", params: { on } });
  }

  /** Tells the page that the theme of the window changed. */
  contextChanged(): void {
    this.port?.postMessage({ jsonrpc: "2.0", method: "host/context-changed", params: { theme: this.host.theme() } });
  }

  /** Ends the conversation: the page is told nothing more, and nothing it says is heard. */
  stop(): void {
    if (this.port) { this.port.onmessage = null; this.port.close(); }
    this.port = null;
    if (this.selectionLater) clearTimeout(this.selectionLater.timer);
    this.selectionLater = null;
  }

  // What a page says is selected, no more often than the window follows: a page that changes it without end costs one
  // update per interval, and the last thing it said is the one that stays.
  private selected(ids: string[]): void {
    const now = this.now();
    if (this.selectionLater) { this.selectionLater.ids = ids; return; }
    if (now - this.selectedAt >= selectionInterval) { this.selectedAt = now; this.host.onSelection?.(ids); return; }
    const later = this.selectionLater = { ids, timer: setTimeout(() => {
      if (this.selectionLater !== later) return;
      this.selectionLater = null;
      this.selectedAt = this.now();
      this.host.onSelection?.(later.ids);
    }, selectionInterval - (now - this.selectedAt)) };
  }

  private receive(data: unknown): void {
    const message = data as Message;
    if (!record(data) || message.jsonrpc !== "2.0" || typeof message.method !== "string") return;
    const params = record(message.params) ? message.params : {};
    // The id of a request goes back with its answer: a number, or a short text.
    const asked = (typeof message.id === "number" && Number.isFinite(message.id)) || (typeof message.id === "string" && message.id.length <= idLimit);
    switch (message.method) {
      case "artifact/ready": return;
      case "artifact/loaded": this.host.onLoaded?.(); return;
      case "artifact/error": {
        if (typeof params.kind !== "string" || !kinds.has(params.kind) || typeof params.message !== "string") return;
        const number = (value: unknown) => typeof value === "number" && Number.isInteger(value) && value >= 0 && value < 10_000_000 ? value : undefined;
        this.host.onError({
          kind: params.kind as ArtifactPageError["kind"], message: params.message.slice(0, messageLimit),
          ...typeof params.source === "string" && params.source ? { source: params.source.slice(0, 1024) } : {},
          ...number(params.line) !== undefined ? { line: number(params.line) } : {}, ...number(params.column) !== undefined ? { column: number(params.column) } : {},
        });
        return;
      }
      case "artifact/focus": this.host.onFocus(params.editable === true); return;
      case "artifact/scroll": {
        const { x, y } = params;
        if (typeof x === "number" && typeof y === "number" && Number.isFinite(x) && Number.isFinite(y) && x >= 0 && y >= 0) this.host.onScroll(this.path, { x: Math.round(x), y: Math.round(y) });
        return;
      }
      case "artifact/pick.selected": {
        // Heard only while the window asked: a page does not open the form of a comment by itself.
        if (!this.picking) return;
        this.picking = false;
        const { selector, tag, text, rect } = params;
        const box = record(rect) && [rect.x, rect.y, rect.width, rect.height].every(value => typeof value === "number" && Number.isFinite(value)) && (rect.width as number) >= 0
          && (rect.height as number) >= 0
          ? { x: Math.round(rect.x as number), y: Math.round(rect.y as number), width: Math.round(rect.width as number), height: Math.round(rect.height as number) } : null;
        this.host.onPick?.({
          // The element is named as the helper of the host names one, or not at all: nothing else a page says is kept.
          page: pageOfPath(this.path), selector: typeof selector === "string" && isElementSelector(selector) ? selector : "",
          tag: typeof tag === "string" && /^[a-z][a-z0-9-]{0,40}$/u.test(tag) ? tag : "",
          text: typeof text === "string" ? text.replace(/\s+/gu, " ").trim().slice(0, pickTextLimit) : "", rect: box,
        });
        return;
      }
      case "artifact/selection.changed": this.selected(selectionOf(params.ids)); return;
      case "artifact/pick.cancelled": {
        if (!this.picking) return;
        this.picking = false;
        this.host.onPick?.(null);
        return;
      }
      case "artifact/open-link": {
        if (!asked) return;
        const url = params.url;
        // Only an address of the web that a link of a message may have, and one at a time. It is proposed to the user,
        // never opened for the page.
        const allowed = typeof url === "string" && safeMarkdownHref(url) && this.now() - this.linkedAt >= linkInterval;
        if (allowed) this.linkedAt = this.now();
        this.answer(message.id, { opened: false, proposed: allowed && this.host.proposeLink(url as string) });
        return;
      }
      case "artifact/send-message": {
        if (!asked) return;
        const text = params.text;
        // A text of a bounded size, and one at a time. It is proposed to the person, who alone writes in their prompt.
        const allowed = typeof text === "string" && text.trim().length > 0 && text.length <= maximumDraftLength && this.now() - this.draftedAt >= draftInterval;
        if (allowed) this.draftedAt = this.now();
        this.answer(message.id, { sent: false, proposed: allowed && this.host.proposeMessage?.(text as string) === true });
        return;
      }
      default:
        if (asked) this.port?.postMessage({ jsonrpc: "2.0", id: message.id, error: { code: -32601, message: "The window has no such method." } });
    }
  }

  private answer(id: unknown, result: unknown): void {
    this.port?.postMessage({ jsonrpc: "2.0", id, result });
  }
}

/** The ids of the elements a page says are selected: those that can be the id of one, once each, and no more than a selection holds. */
export function selectionOf(ids: unknown): string[] {
  const kept: string[] = [];
  for (const id of Array.isArray(ids) ? ids.slice(0, maximumSelection) : []) {
    if (typeof id === "string" && /^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}$/u.test(id) && !kept.includes(id)) kept.push(id);
  }
  return kept;
}

/**
 * Whether a text names an element as the helper of the host names one: its id, or a path of tags from one with an id
 * or from the top, each with its place among its siblings where they are alike. The host checks the same.
 */
export function isElementSelector(selector: string): boolean {
  const id = "#[A-Za-z][A-Za-z0-9_-]{0,63}", part = `[A-Za-z][A-Za-z0-9-]{0,40}(?:${id}|:nth-of-type\\([0-9]{1,5}\\))?`;
  return selector.length <= pickSelectorLimit && new RegExp(`^(?:${id}|${part}(?: > ${part}){0,9})$`, "u").test(selector) && !selector.includes("\n");
}

/**
 * The document of an artifact a path of its view names: decoded, and `index.html` for a folder. What cannot be a path
 * inside the artifact gives the entry of the folder it is in, or of the artifact.
 */
export function pageOfPath(path: string): string {
  let decoded = path;
  try { decoded = decodeURIComponent(path); } catch { /* A path that does not decode is kept as it is written. */ }
  return decoded === "" || decoded.endsWith("/") ? `${decoded}index.html` : decoded;
}

/** The origin of the documents of a view, as a message of its frame names it: `artifact://<host>`. */
export function originOfView(prefix: string): string {
  const end = prefix.indexOf("/v/");
  return end > 0 ? prefix.slice(0, end) : prefix;
}
