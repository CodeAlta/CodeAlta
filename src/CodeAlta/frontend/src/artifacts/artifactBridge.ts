import { safeMarkdownHref } from "../markdownLinks";

/** The version of the conversation between the page of an artifact and the window that shows it. */
export const artifactBridgeVersion = "1.0";

/** The most problems of a page the window keeps: the latest ones. */
export const maximumPageErrors = 50;

/** The longest text of one problem the window takes from a page. */
const messageLimit = 2000;
/** A page proposes a link once in this time at most, in milliseconds. */
const linkInterval = 1000;
/** The longest id of a request a page gives, which the answer carries back. */
const idLimit = 64;

/** Something that went wrong in the page: an uncaught error, a rejected promise, what its policy refused, `console.error`. */
export type ArtifactPageError = Readonly<{ kind: "error" | "rejection" | "policy" | "console"; message: string; source?: string; line?: number; column?: number }>;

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
  /** A document of the artifact is there: the first of a view, or the one a link of the page led to. */
  onDocument(path: string): void;
  onError(error: ArtifactPageError): void;
  /** Whether the keys go to a field of the page. */
  onFocus(editable: boolean): void;
  /** Where the document at a path was scrolled when it was last shown; null when it was not. */
  scrollOf(path: string): ArtifactScroll | null;
  onScroll(path: string, scroll: ArtifactScroll): void;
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
    port.postMessage({ jsonrpc: "2.0", id: 0, result: { bridgeVersion: artifactBridgeVersion, theme: this.host.theme(), scroll: this.host.scrollOf(this.path) } });
    this.host.onDocument(this.path);
    return true;
  }

  /** Tells the page that the theme of the window changed. */
  contextChanged(): void {
    this.port?.postMessage({ jsonrpc: "2.0", method: "host/context-changed", params: { theme: this.host.theme() } });
  }

  /** Ends the conversation: the page is told nothing more, and nothing it says is heard. */
  stop(): void {
    if (this.port) { this.port.onmessage = null; this.port.close(); }
    this.port = null;
  }

  private receive(data: unknown): void {
    const message = data as Message;
    if (!record(data) || message.jsonrpc !== "2.0" || typeof message.method !== "string") return;
    const params = record(message.params) ? message.params : {};
    // The id of a request goes back with its answer: a number, or a short text.
    const asked = (typeof message.id === "number" && Number.isFinite(message.id)) || (typeof message.id === "string" && message.id.length <= idLimit);
    switch (message.method) {
      case "artifact/ready": return;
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
      default:
        if (asked) this.port?.postMessage({ jsonrpc: "2.0", id: message.id, error: { code: -32601, message: "The window has no such method." } });
    }
  }

  private answer(id: unknown, result: unknown): void {
    this.port?.postMessage({ jsonrpc: "2.0", id, result });
  }
}

/** The origin of the documents of a view, as a message of its frame names it: `artifact://<host>`. */
export function originOfView(prefix: string): string {
  const end = prefix.indexOf("/v/");
  return end > 0 ? prefix.slice(0, end) : prefix;
}
