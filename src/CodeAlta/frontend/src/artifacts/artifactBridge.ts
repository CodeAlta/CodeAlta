import { safeMarkdownHref } from "../markdownLinks";
import type { ArtifactViewTweak } from "./artifactHost";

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
/** How long after the person closed the dialog of a file to save a page is not heard for another, in milliseconds. */
export const downloadPause = 5000;
export const maximumDraftLength = 16 * 1024;
/** The longest input of a call of a page to the plugin of its artifact, as JSON, in characters. */
export const maximumInvokeLength = 256 * 1024;
/** The most calls of a page to the plugin of its artifact that run at a time. */
export const maximumInvokes = 4;
/** The largest file a page saves, in bytes: what the window carries in one message. */
export const maximumDownloadBytes = 768 * 1024;
/** The longest selector and the longest text of an element a page gives for a comment. */
const pickSelectorLimit = 512, pickTextLimit = 300;
/** The longest id of a request a page gives, which the answer carries back. */
const idLimit = 64;
/** The furthest a place of a page is told, in its pixels: the host keeps no rectangle beyond it. */
export const maximumPageUnit = 10_000_000;
/** The most elements of a page that are selected at once. */
export const maximumSelection = 32;
/** A page tells what is selected once in this time at most, in milliseconds: what it says in between is told at its end, the last only. */
export const selectionInterval = 100;
/** The most controls a page declares while it runs, and the most values it says at once. */
export const maximumPageTweaks = 32, maximumTweakValues = 64;
/** A page declares its controls and says the values the person set with them once in this time at most, in milliseconds; and the most steps that wait meanwhile. */
export const tweaksInterval = 100;
const maximumTweakSteps = 8;
/** The longest label of a control, the most options of a list, the longest option and the longest value. */
const tweakLabelLimit = 80, tweakOptionsLimit = 32, tweakOptionLimit = 100, tweakValueLimit = 500;

/** Something that went wrong in the page: an uncaught error, a rejected promise, what its policy refused, `console.error`. */
export type ArtifactPageError = Readonly<{ kind: "error" | "rejection" | "policy" | "console"; message: string; source?: string; line?: number; column?: number }>;

/** What open threads are about in a page, for the page that marks it: an element by what names it, or an area in the pixels of the page. */
export type ArtifactThreadMark = { selector?: string; rect?: { x: number; y: number; width: number; height: number }; count: number };

/** An element of a page the person pointed at, or an area they drew (no selector), as the page describes it: data of the page, bounded and checked. */
export type ArtifactPick = Readonly<{
  page: string; selector: string; tag: string; text: string; rect: Readonly<{ x: number; y: number; width: number; height: number }> | null;
  /** Where it is in the frame of the page when it was chosen, in the pixels of that frame: what a picture of it is taken of. */
  seen?: Readonly<{ x: number; y: number; width: number; height: number }> | null;
}>;

/** An existing comment pin badge the person clicked inside a page. */
export type ArtifactThreadClick = Readonly<{
  page: string;
  selector: string;
  rect: Readonly<{ x: number; y: number; width: number; height: number }> | null;
  seen?: Readonly<{ x: number; y: number; width: number; height: number }> | null;
}>;

/** Bounded live visual preview patch applied inside the artifact frame without touching disk. */
export type ArtifactPreviewPatch = Readonly<{
  /** Optional board ID target (`"__focused__"` targets only the focused board in Focus mode; omitted broadcasts to all). */
  targetBoardId?: string;
  cssVars?: Readonly<Record<string, string | null>>;
  mode?: string;
  nodeStyles?: Readonly<Record<string, Readonly<Record<string, string>>>>;
  frameRects?: Readonly<Record<string, Readonly<{ x?: number; y?: number; width?: number; height?: number; rotation?: number; layer?: number }>>>;
  clear?: boolean;
}>;

/** Subtle overlay status indicating an agent is actively editing the artifact. */
export type ArtifactAgentPresence = Readonly<{ active: boolean; label?: string; targetId?: string; status?: string }>;

/** Forwarded Ctrl/Meta+wheel gesture from inside an iframe (in Interact mode). */
export type ArtifactStageWheel = Readonly<{ deltaY: number; deltaX: number; clientX: number; clientY: number; ctrlKey: boolean; metaKey: boolean }>;

/** Forwarded Space key state from inside an iframe (in Interact mode). */
export type ArtifactStageKey = Readonly<{ code: "Space"; down: boolean }>;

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
  /** The person clicked an existing comment pin badge on the page to inspect/reply inline. */
  onThreadClick?(hit: ArtifactThreadClick): void;
  /** The elements selected in the document that shows, by the ids its markup gives them (`data-alta-id`); none for a document that starts. */
  onSelection?(ids: readonly string[]): void;
  /**
   * The document that shows declares controls of its own, beside those of its manifest: all of them, each time. The
   * window answers with the values the page is given then, or with nothing when it has nothing to give.
   */
  onTweaksRegistered?(tweaks: readonly ArtifactViewTweak[]): Readonly<Record<string, string>> | null;
  /**
   * The page says values the person set with a control of the page itself. The window keeps those of the controls
   * the page declared that their controls allow, and answers with the values the page is given then; with nothing
   * when nothing changed and nothing was refused.
   */
  onTweaksChanged?(values: Readonly<Record<string, string>>): Readonly<Record<string, string>> | null;
  /**
   * The page calls a handler of the plugin its artifact carries, with an input as JSON (null for none). Given only
   * for an artifact whose code may run; the host of the window decides again at each call. The answer: `ok` with what
   * the handler answered as JSON, or why not.
   */
  invokePlugin?(handler: string, input: string | null): Promise<Readonly<{ status: string; output?: string | null }>>;
  /**
   * The page asks to save a file it made, under a name it proposes, with its bytes in base64: the person says where
   * in the dialog of the system, or closes it. Given only for an artifact that may save files; the host of the window
   * decides again at each call. The answer: `ok`, or why not.
   */
  download?(name: string, content: string): Promise<string>;
  /** Forwarded Ctrl/Meta+wheel zoom gesture from inside an interactive artboard frame. */
  onStageWheel?(wheel: ArtifactStageWheel): void;
  /** Forwarded Space key transition from inside an interactive artboard frame. */
  onStageKey?(key: ArtifactStageKey): void;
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
  // The calls to the plugin of the artifact that run. They stay with the bridge, as the pacing does: a page that hands
  // over a new port is not given more of them for it.
  private invoking = 0;
  // Whether a file of the page waits for the person to say where it goes: one dialog at a time, whatever the ports.
  private downloading = false;
  private downloadClosedAt = Number.NEGATIVE_INFINITY;
  // What a page says often (what is selected; its controls and their values): each is heard once per interval, and
  // what was said in between is heard at its end, the last only. When each was last heard stays with the bridge: a
  // page hands over a new port whenever it wants, and is not heard more often for it.
  private readonly paced = new Map<string, { at: number; later: { value: unknown; timer: ReturnType<typeof setTimeout> } | null }>();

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

  /**
   * Marks the elements and the areas of the page that open threads are about, each with how many (none takes the
   * marks away). An element is named as the helper names one: a thread that came with an artifact from elsewhere
   * names it any way.
   */
  markThreads(marks: readonly Readonly<ArtifactThreadMark>[]): void {
    const area = (rect: ArtifactThreadMark["rect"]) => !!rect && [rect.x, rect.y, rect.width, rect.height].every(value => typeof value === "number" && Number.isFinite(value) && Math.abs(value) <= maximumPageUnit)
      && rect.width >= 0 && rect.height >= 0;
    const kept = marks.filter(mark => Number.isInteger(mark.count) && mark.count > 0 && (typeof mark.selector === "string" ? isElementSelector(mark.selector) : area(mark.rect))).slice(0, 64)
      .map(mark => typeof mark.selector === "string" ? { selector: mark.selector, count: Math.min(mark.count, 99) }
        : { rect: { x: Math.round(mark.rect!.x), y: Math.round(mark.rect!.y), width: Math.round(mark.rect!.width), height: Math.round(mark.rect!.height) }, count: Math.min(mark.count, 99) });
    this.port?.postMessage({ jsonrpc: "2.0", method: "host/threads-mark", params: { marks: kept } });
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

  /** Sends a bounded 60fps live preview patch (CSS custom properties, mode, or whitelisted node styles) with zero disk writes. */
  previewPatch(patch: ArtifactPreviewPatch): void {
    const clean: {
      cssVars?: Record<string, string | null>;
      mode?: string;
      nodeStyles?: Record<string, Record<string, string>>;
      clear?: boolean;
    } = {};
    const safeCssVal = (v: unknown): v is string =>
      typeof v === "string"
      && v.length <= 240
      && !/[{};\\]|(?:url|image-set|image|cross-fade|element|attr|expression|behavior)\s*\(|@import/iu.test(v);
    const allowedProps = new Set([
      "color", "backgroundColor", "borderColor", "borderRadius", "borderWidth", "opacity",
      "fontSize", "fontWeight", "lineHeight", "letterSpacing", "fontFamily",
      "padding", "margin", "gap", "width", "height", "boxShadow",
    ]);
    if (patch.clear === true) clean.clear = true;
    if (typeof patch.mode === "string" && /^[a-z0-9-]{1,32}$/u.test(patch.mode)) clean.mode = patch.mode;
    if (patch.cssVars && typeof patch.cssVars === "object") {
      const vars: Record<string, string | null> = {};
      let count = 0;
      for (const [k, v] of Object.entries(patch.cssVars)) {
        if (count >= 128) break;
        if (!/^--[a-zA-Z0-9_-]{1,80}$/u.test(k)) continue;
        if (v === null) { vars[k] = null; count++; }
        else if (safeCssVal(v)) { vars[k] = v; count++; }
      }
      if (count > 0) clean.cssVars = vars;
    }
    if (patch.nodeStyles && typeof patch.nodeStyles === "object") {
      const nodes: Record<string, Record<string, string>> = {};
      let nodeCount = 0;
      for (const [id, styles] of Object.entries(patch.nodeStyles)) {
        if (nodeCount >= 64 || !id || id.length > 120 || !styles || typeof styles !== "object") continue;
        const kept: Record<string, string> = {};
        let propCount = 0;
        for (const [prop, val] of Object.entries(styles)) {
          if (propCount >= 24) break;
          if (!allowedProps.has(prop) || !safeCssVal(val)) continue;
          kept[prop] = val;
          propCount++;
        }
        if (propCount > 0) { nodes[id] = kept; nodeCount++; }
      }
      if (nodeCount > 0) clean.nodeStyles = nodes;
    }
    this.port?.postMessage({ jsonrpc: "2.0", method: "host/preview-patch", params: clean });
  }

  /** Displays or clears a subtle agent-editing presence pill in the frame's isolated overlay layer. */
  agentPresence(presence: ArtifactAgentPresence): void {
    this.port?.postMessage({ jsonrpc: "2.0", method: "host/agent-presence", params: presence });
  }

  /** Ends the conversation: the page is told nothing more, and nothing it says is heard. */
  stop(): void {
    if (this.port) { this.port.onmessage = null; this.port.close(); }
    this.port = null;
    // What waited to be heard was said on the port that is gone.
    for (const slot of this.paced.values()) {
      if (slot.later) clearTimeout(slot.later.timer);
      slot.later = null;
    }
  }

  // What a page says of one thing, no more often than the window follows: a page that says it without end costs one
  // update per interval, and the last thing it said is the one that stays (`merge` puts two that wait together).
  private pace<T>(what: string, interval: number, value: T, hear: (value: T) => void, merge?: (waiting: T, value: T) => T): void {
    const now = this.now();
    let slot = this.paced.get(what);
    if (!slot) this.paced.set(what, slot = { at: Number.NEGATIVE_INFINITY, later: null });
    if (slot.later) { slot.later.value = merge ? merge(slot.later.value as T, value) : value; return; }
    if (now - slot.at >= interval) { slot.at = now; hear(value); return; }
    const waiting = slot, later = slot.later = { value: value as unknown, timer: setTimeout(() => {
      if (waiting.later !== later || this.paced.get(what) !== waiting) return;
      waiting.later = null;
      waiting.at = this.now();
      hear(later.value as T);
    }, interval - (now - slot.at)) };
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
      case "artifact/stage.wheel": {
        const { deltaY, deltaX, clientX, clientY, ctrlKey, metaKey } = params;
        if (typeof deltaY === "number" && Number.isFinite(deltaY) && typeof clientX === "number" && Number.isFinite(clientX) && typeof clientY === "number" && Number.isFinite(clientY)) {
          this.host.onStageWheel?.({ deltaY, deltaX: typeof deltaX === "number" && Number.isFinite(deltaX) ? deltaX : 0, clientX, clientY, ctrlKey: ctrlKey === true, metaKey: metaKey === true });
        }
        return;
      }
      case "artifact/stage.key": {
        if (params.code === "Space" && typeof params.down === "boolean") this.host.onStageKey?.({ code: "Space", down: params.down });
        return;
      }
      case "artifact/scroll": {
        const { x, y } = params;
        if (typeof x === "number" && typeof y === "number" && Number.isFinite(x) && Number.isFinite(y) && x >= 0 && y >= 0) this.host.onScroll(this.path, { x: Math.round(x), y: Math.round(y) });
        return;
      }
      case "artifact/pick.selected": {
        // Heard only while the window asked: a page does not open the form of a comment by itself.
        if (!this.picking) return;
        this.picking = false;
        const { selector, tag, text, rect, seen } = params;
        const boxOf = (rect: unknown) => record(rect) && [rect.x, rect.y, rect.width, rect.height].every(value => typeof value === "number" && Number.isFinite(value) && Math.abs(value) <= maximumPageUnit)
          && (rect.width as number) >= 0 && (rect.height as number) >= 0
          ? { x: Math.round(rect.x as number), y: Math.round(rect.y as number), width: Math.round(rect.width as number), height: Math.round(rect.height as number) } : null;
        const box = boxOf(rect);
        this.host.onPick?.({
          // The element is named as the helper of the host names one, or not at all: nothing else a page says is kept.
          page: pageOfPath(this.path), selector: typeof selector === "string" && isElementSelector(selector) ? selector : "",
          tag: typeof tag === "string" && /^[a-z][a-z0-9-]{0,40}$/u.test(tag) ? tag : "",
          text: typeof text === "string" ? text.replace(/\s+/gu, " ").trim().slice(0, pickTextLimit) : "", rect: box,
          // (Where it is in the frame now, when the helper says it: what a picture of it is taken of.)
          ...boxOf(seen) ? { seen: boxOf(seen) } : {},
        });
        return;
      }
      case "artifact/selection.changed": this.pace("selection", selectionInterval, selectionOf(params.ids), ids => this.host.onSelection?.(ids)); return;
      // The controls of the document (all of them each time: what it declared before is replaced) and the values the
      // person set with them are heard together and in their order: a value said after a declaration is never heard
      // before it, and one that waited when the controls are declared again was said of the controls before.
      case "artifact/tweaks.register": this.tweaksSaid({ declared: pageTweaksOf(params.tweaks), values: {} }); return;
      case "artifact/tweaks.changed": this.tweaksSaid({ declared: null, values: tweakValuesOf(params.values) }); return;
      case "artifact/pick.cancelled": {
        if (!this.picking) return;
        this.picking = false;
        this.host.onPick?.(null);
        return;
      }
      case "artifact/thread.clicked": {
        const { selector, rect, seen } = params;
        const boxOf = (value: unknown) => record(value) && [value.x, value.y, value.width, value.height].every(v => typeof v === "number" && Number.isFinite(v) && Math.abs(v) <= maximumPageUnit)
          && (value.width as number) >= 0 && (value.height as number) >= 0
          ? { x: Math.round(value.x as number), y: Math.round(value.y as number), width: Math.round(value.width as number), height: Math.round(value.height as number) } : null;
        const cleanSelector = typeof selector === "string" && isElementSelector(selector) ? selector : "";
        const cleanRect = boxOf(rect);
        if (!cleanSelector && !cleanRect) return;
        this.host.onThreadClick?.({
          page: pageOfPath(this.path),
          selector: cleanSelector,
          rect: cleanRect,
          ...boxOf(seen) ? { seen: boxOf(seen) } : {},
        });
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
      case "artifact/plugin.invoke": {
        if (!asked) return;
        // The answer goes to the document that asked: one that is gone by then is told nothing.
        const port = this.port, id = message.id;
        const answer = (result: unknown) => { if (this.port === port) this.answer(id, result); };
        const handler = params.handler;
        // (No code that may run: the page is told so, whatever it asked. What it sent is read only for a call that
        // can be made: a page that may call nothing, or that waits for its calls, costs the window nothing.)
        if (!this.host.invokePlugin) { answer({ ok: false, error: "untrusted" }); return; }
        if (typeof handler !== "string" || !/^[a-z0-9-]{1,64}$/u.test(handler)) { answer({ ok: false, error: "invalid" }); return; }
        if (this.invoking >= maximumInvokes) { answer({ ok: false, error: "busy" }); return; }
        const input = invokeInputOf(params.input);
        if (input === undefined) { answer({ ok: false, error: "invalid" }); return; }
        this.invoking++;
        void this.host.invokePlugin(handler, input).then(result => result, () => ({ status: "failed" as string, output: null })).then(result => {
          this.invoking--;
          let status = invokeErrors.has(result.status) || result.status === "ok" ? result.status : "failed";
          let value: unknown = null;
          if (status === "ok" && typeof result.output === "string") {
            try { value = JSON.parse(result.output); } catch { status = "failed"; }
          }

          answer(status === "ok" ? { ok: true, result: value } : { ok: false, error: status });
        });
        return;
      }
      case "artifact/download": {
        if (!asked) return;
        const port = this.port, id = message.id;
        const answer = (error: string | null) => { if (this.port === port) this.answer(id, error ? { saved: false, error } : { saved: true }); };
        const name = params.name;
        if (!this.host.download) { answer("untrusted"); return; }
        if (typeof name !== "string" || !/^[^\u0000-\u001f/\\:]{1,100}$/u.test(name)) { answer("invalid"); return; }
        // One dialog at a time, and none right after the person closed one: a page does not open it again in a loop.
        if (this.downloading || this.now() - this.downloadClosedAt < downloadPause) { answer("busy"); return; }
        const content = downloadContentOf(params);
        if (content === null) { answer("invalid"); return; }
        this.downloading = true;
        void this.host.download(name, content).then(status => status, () => "failed").then(status => {
          this.downloading = false;
          if (status === "cancelled") this.downloadClosedAt = this.now();
          answer(status === "ok" ? null : status === "invalid_name" ? "invalid" : downloadErrors.has(status) ? status : "failed");
        });
        return;
      }
      default:
        if (asked) this.port?.postMessage({ jsonrpc: "2.0", id: message.id, error: { code: -32601, message: "The window has no such method." } });
    }
  }

  private answer(id: unknown, result: unknown): void {
    this.port?.postMessage({ jsonrpc: "2.0", id, result });
  }

  // What waits is the steps a page took, as it took them and in their order: each declaration is a step, and values
  // said one after the other are one (the latest of each id, and no more ids than a page says at once). A page has no
  // reason for more steps in one interval than wait: one that takes more is heard for its last declaration and what
  // it said after it, and before that for the controls it declared all along (`compactSteps`).
  private tweaksSaid(said: ArtifactTweakStep): void {
    // (Values that name nothing are no step.)
    if (!said.declared && Object.keys(said.values).length === 0) return;
    this.pace<ArtifactTweakStep[]>("tweaks", tweaksInterval, [said], steps => {
      let given: Readonly<Record<string, string>> | null = null;
      for (const step of steps) {
        if (step.declared) given = this.host.onTweaksRegistered?.(step.declared) ?? given;
        else given = this.host.onTweaksChanged?.(step.values) ?? given;
      }
      if (given) this.applyTweaks(given);
    }, (waiting, [next]) => {
      const last = waiting.at(-1)!;
      if (!next.declared && !last.declared) {
        let count = Object.keys(last.values).length;
        for (const id of Object.keys(next.values)) {
          if (!Object.hasOwn(last.values, id)) { if (count >= maximumTweakValues) continue; count++; }
          last.values[id] = next.values[id];
        }
        return waiting;
      }

      // (A declaration said twice in a row is said once: controls taken back twice are taken back once.)
      if (next.declared && last.declared && JSON.stringify(next.declared) === JSON.stringify(last.declared)) return waiting;
      const kept = waiting.length < maximumTweakSteps ? waiting : compactSteps(waiting);
      kept.push(next);
      return kept;
    });
  }
}

/** A step a page took with its controls: it declared them all (`declared`), or said values the person set in it. */
export type ArtifactTweakStep = { declared: ArtifactViewTweak[] | null; values: Record<string, string> };

/**
 * The steps of a page that are too many to wait, told in fewer: its last declaration and what it said after it. A
 * control that was not declared all along, or was of another kind for a time, lost what the person set for it: the
 * controls that were declared all along are told first, so that it still does.
 */
export function compactSteps(waiting: ArtifactTweakStep[]): ArtifactTweakStep[] {
  let at = waiting.length - 1;
  while (at >= 0 && !waiting[at].declared) at--;
  if (at < 0) return waiting.slice(-1);
  const last = waiting[at].declared!;
  const along = last.filter(tweak => waiting.slice(0, at).every(step => !step.declared || step.declared.some(known => known.id === tweak.id && known.kind === tweak.kind)));
  return [...along.length < last.length ? [{ declared: along, values: {} }] : [], ...waiting.slice(at)];
}

// Why a file of a page was not saved, as the page is told.
const downloadErrors = new Set(["untrusted", "cancelled", "busy", "invalid", "unavailable", "failed"]);

/**
 * The bytes of a file a page asks to save, in base64: those it gave so (`base64`), or its text (`text`) as UTF-8.
 * Null for what is neither, or is larger than a file a page saves.
 */
export function downloadContentOf(params: Readonly<Record<string, unknown>>): string | null {
  const { base64, text } = params;
  if (typeof base64 === "string") return base64.length <= Math.ceil(maximumDownloadBytes / 3) * 4 && /^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/u.test(base64) ? base64 : null;
  if (typeof text !== "string" || text.length > maximumDownloadBytes) return null;
  const bytes = new TextEncoder().encode(text);
  if (bytes.length > maximumDownloadBytes) return null;
  let binary = "";
  for (let at = 0; at < bytes.length; at += 0x8000) binary += String.fromCharCode(...bytes.subarray(at, at + 0x8000));
  return btoa(binary);
}

// Why a call to the plugin of an artifact gave nothing, as a page is told.
const invokeErrors = new Set(["untrusted", "unknown", "busy", "too_large", "invalid", "failed"]);

/** What a page sends to a handler of the plugin of its artifact, as JSON: null for nothing, undefined for what cannot be sent (not JSON, or too long). */
export function invokeInputOf(input: unknown): string | null | undefined {
  if (input === undefined || input === null) return null;
  try {
    const text = JSON.stringify(input);
    return typeof text === "string" && text.length <= maximumInvokeLength ? text : undefined;
  } catch {
    return undefined;
  }
}

/**
 * The part of the page of the window that shows what was chosen in the page of an artifact: the rectangle the frame
 * says (`seen`, in its own pixels), where the frame is in the window (`frame`, with its inner size, which says how
 * much the frame is scaled), a margin around it, and no more than the frame shows of it in the window (`shown`: the
 * window, cut by the box the frame scrolls in, so that nothing beside the frame is in the picture). Null when nothing
 * of it shows, or when it is too small to be a picture.
 */
export function pictureRegionOf(seen: Readonly<{ x: number; y: number; width: number; height: number }> | null | undefined,
  frame: Readonly<{ left: number; top: number; width: number; height: number; innerWidth: number; innerHeight: number }>,
  shown: Readonly<{ left: number; top: number; right: number; bottom: number }>, margin = 12): { x: number; y: number; width: number; height: number } | null {
  if (!seen || !(frame.innerWidth > 0) || !(frame.innerHeight > 0) || !(frame.width > 0) || !(frame.height > 0)) return null;
  const [scaleX, scaleY] = [frame.width / frame.innerWidth, frame.height / frame.innerHeight];
  const left = Math.max(frame.left, shown.left, frame.left + seen.x * scaleX - margin), top = Math.max(frame.top, shown.top, frame.top + seen.y * scaleY - margin);
  const right = Math.min(frame.left + frame.width, shown.right, frame.left + (seen.x + seen.width) * scaleX + margin);
  const bottom = Math.min(frame.top + frame.height, shown.bottom, frame.top + (seen.y + seen.height) * scaleY + margin);
  const region = { x: Math.floor(left), y: Math.floor(top), width: Math.ceil(right - left), height: Math.ceil(bottom - top) };
  return region.width >= 8 && region.height >= 8 && [region.x, region.y, region.width, region.height].every(Number.isFinite) ? region : null;
}

/**
 * The part of the window in which a frame can show: the window, and no more than the box that clips the frame (the one
 * it scrolls in), given by its inner rectangle. A frame wider than that box lies behind what is beside the box.
 */
export function shownPartOf(viewport: Readonly<{ width: number; height: number }>,
  clip?: Readonly<{ left: number; top: number; width: number; height: number }> | null): { left: number; top: number; right: number; bottom: number } {
  return clip
    ? { left: Math.max(0, clip.left), top: Math.max(0, clip.top), right: Math.min(viewport.width, clip.left + clip.width), bottom: Math.min(viewport.height, clip.top + clip.height) }
    : { left: 0, top: 0, right: viewport.width, bottom: viewport.height };
}

/**
 * Whether the person acts on the page of a frame: the window has the keys, and they are in that frame (the person
 * clicked or typed in it last). What a page says of this itself is the word of the page; this is what the window sees.
 */
export function actsInFrame(frame: unknown, shownDocument: Readonly<{ activeElement: unknown; hasFocus(): boolean }>): boolean {
  return !!frame && shownDocument.hasFocus() && shownDocument.activeElement === frame;
}

/** The ids of the elements a page says are selected: those that can be the id of one, once each, and no more than a selection holds. */
export function selectionOf(ids: unknown): string[] {
  const kept: string[] = [];
  for (const id of Array.isArray(ids) ? ids.slice(0, maximumSelection) : []) {
    if (typeof id === "string" && /^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}$/u.test(id) && !kept.includes(id)) kept.push(id);
  }
  return kept;
}

/** Whether a text is the id of a tweak: what a custom property of a page can be named by (`--tweak-<id>`). */
export function isTweakId(id: unknown): id is string {
  return typeof id === "string" && /^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/u.test(id);
}

/**
 * The controls a page declares while it runs, as the window takes them: those that have an id and a label, once each,
 * each bounded, and no more than a page declares. A kind the window does not know is a text, as for a manifest.
 */
export function pageTweaksOf(tweaks: unknown): ArtifactViewTweak[] {
  const kept: ArtifactViewTweak[] = [];
  const number = (value: unknown) => typeof value === "number" && Number.isFinite(value) && Math.abs(value) <= 1e12 ? value : null;
  // A line of text of a page, for the window: no control, and nothing that changes the direction of the words beside
  // it (the words of the window follow it). Only the start of a long text is looked at.
  const line = (value: unknown, limit: number) => typeof value === "string"
    ? value.slice(0, limit * 4).replace(/[\u0000-\u001f\u007f-\u009f\u061c\u200e\u200f\u202a-\u202e\u2066-\u2069\s]+/gu, " ").trim().slice(0, limit) : "";
  for (const tweak of Array.isArray(tweaks) ? tweaks.slice(0, maximumPageTweaks * 4) : []) {
    if (kept.length >= maximumPageTweaks || !record(tweak) || !isTweakId(tweak.id) || kept.some(known => known.id === tweak.id)) continue;
    const label = line(tweak.label, tweakLabelLimit);
    if (!label) continue;
    const kind = typeof tweak.kind === "string" && ["number", "boolean", "select", "color"].includes(tweak.kind) ? tweak.kind : "text";
    const options = kind === "select" && Array.isArray(tweak.options)
      // (The empty text is a choice like another, when the page gave it as a text.)
      ? [...new Set(tweak.options.slice(0, tweakOptionsLimit).filter(option => typeof option === "string").map(option => line(option, tweakOptionLimit)))] : [];
    // A list without a choice is no control.
    if (kind === "select" && options.length === 0) continue;
    const start = tweakText(tweak.default);
    kept.push({
      id: tweak.id, label, kind, options, fromPage: true, value: start,
      ...kind === "number" ? { min: number(tweak.min), max: number(tweak.max), step: number(tweak.step) !== null && (number(tweak.step) as number) > 0 ? number(tweak.step) : null } : {},
    });
  }
  return kept;
}

/** The values a page says its controls have, by the id of each: texts, bounded, and no more than a page says at once. */
export function tweakValuesOf(values: unknown): Record<string, string> {
  const kept: Record<string, string> = {};
  if (!record(values)) return kept;
  // (Its first members only, as they come: what a page says is not listed whole to take a part of it.)
  let looked = 0;
  for (const id in values) {
    if (++looked > maximumTweakValues) break;
    if (!Object.hasOwn(values, id)) continue;
    const value = tweakText(values[id]);
    if (isTweakId(id) && value !== null) kept[id] = value;
  }
  return kept;
}

// A value of a tweak as a text: a page gives a text, a number or a switch.
function tweakText(value: unknown): string | null {
  const text = typeof value === "string" ? value : typeof value === "boolean" || (typeof value === "number" && Number.isFinite(value)) ? String(value) : null;
  return text !== null && text.length <= tweakValueLimit ? text : null;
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
