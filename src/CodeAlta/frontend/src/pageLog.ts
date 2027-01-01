import { boundedText, createHostReport, maximumReport, omittedText, type HostReportLevel } from "./hostReport";
import { rpcFailureCode } from "./rpcDiagnostics";

/** An entry that comes again within this time is counted, and its count is reported once the time is over. */
export const repeatWindow = 60_000;

const maximumFrames = 12;
const maximumNames = 20;
/** Leave room for frames. A longer message is omitted in full, never cut before masking. */
const maximumMessage = 1_000;
/** More different entries than this at once are a page that fails everywhere: the limit of the reports holds them. */
const maximumTracked = 100;

type Timers = Readonly<{ now?(): number; setTimeout(callback: () => void, milliseconds: number): unknown }>;

/** The level in the log of what is written to the console; `console.debug` stays there. */
const consoleLevels = { error: "error", warn: "warning", info: "information", log: "information" } as const satisfies Record<string, HostReportLevel>;

/** What of the window is logged. */
export type PageLogTarget = Readonly<{
  addEventListener(type: "error" | "unhandledrejection", listener: (event: Event) => void): void;
  location: Readonly<{ origin: string }>;
  console: Record<keyof typeof consoleLevels, (...data: unknown[]) => void>;
}>;

type Add = (level: HostReportLevel, text: string) => void;

/**
 * Sends to the log of the host what a developer would read in the console of the page, which nobody sees. It comes from
 * two places, since the browser writes there without calling `console`:
 *
 * - what the page and its libraries write with `console` ({@link forwardConsole});
 * - what fails and nobody handles ({@link forwardUncaught}).
 *
 * What the policy of the page refuses is not sent: the browser also prints refusals for harmless text that is only parsed.
 *
 * The same entry is sent once, then counted, and each level has a limit of its own. The log is made to be shared: see
 * {@link describeValue} for what of an object is in it.
 */
export function forwardPageLog(target: PageLogTarget, send: (level: string, message: string) => Promise<unknown>, timers: Timers = { setTimeout: (callback, milliseconds) => setTimeout(callback, milliseconds) }): void {
  const reports = { error: createHostReport(send, timers.now), warning: createHostReport(send, timers.now), information: createHostReport(send, timers.now) };
  const repeats = new Map<string, number>();
  const add: Add = (level, text) => {
    const message = boundedText(text);
    const entry = `${level} ${message}`;
    const count = repeats.get(entry);
    if (count !== undefined) { repeats.set(entry, count + 1); return; }
    const sent = reports[level](level, message);
    if (!sent || repeats.size >= maximumTracked) return;
    repeats.set(entry, 0);
    // Coalesce while the call is pending. Only an accepted error can be downgraded on repeat.
    void sent.then(accepted => {
      if (!accepted) { repeats.delete(entry); return; }
      const countLevel = level === "error" ? "warning" : level;
      timers.setTimeout(() => {
        const again = repeats.get(entry);
        repeats.delete(entry);
        if (again) reports[countLevel](countLevel, `${again} more times in a minute: ${message}`);
      }, repeatWindow);
    });
  };
  forwardConsole(target, add);
  forwardUncaught(target, add);
}

// Forwarding never fails itself: an error here would be one more to send.
const safely = (work: () => void) => { try { work(); } catch { /* A value that cannot be described. */ } };

/** Replaces the functions of `console` by ones that also add what is written to the log. */
function forwardConsole({ console, location }: PageLogTarget, add: Add): void {
  let writing = false; // What describing an entry writes to the console is not one more entry.
  for (const method of Object.keys(consoleLevels) as (keyof typeof consoleLevels)[]) {
    const write = console[method].bind(console);
    console[method] = (...data) => {
      write(...data);
      if (writing) return;
      writing = true;
      safely(() => add(data.some(isCancellation) ? "information" : consoleLevels[method], formatConsole(data, location.origin)));
      writing = false;
    };
  }
}

/**
 * Adds the exceptions nobody caught and the promises whose failure nobody awaits. The browser itself prints these in red in
 * its console, without calling `console.error`, so {@link forwardConsole} does not see them; it tells the page with an event.
 */
function forwardUncaught(target: PageLogTarget, add: Add): void {
  const { origin } = target.location;
  const level = (error: unknown) => isCancellation(error) ? "information" : "error";
  target.addEventListener("error", event => safely(() => {
    const { error, message, filename, lineno, colno } = event as ErrorEvent;
    if (error !== undefined && error !== null) add(level(error), `Uncaught error: ${describeFailure(error, origin)}`);
    // An observer whose callback resized what it observes gets the rest in the next frame: nothing failed, and the browser
    // tells it as an error all the same.
    else add(message.startsWith("ResizeObserver loop") ? "warning" : "error", `Uncaught error: ${boundedText(message)}${filename ? ` (${shorten(`${boundedText(filename)}:${lineno}:${colno}`, origin)})` : ""}`);
  }));
  target.addEventListener("unhandledrejection", event => safely(() => {
    const { reason } = event as PromiseRejectionEvent;
    add(level(reason), `Unhandled promise rejection: ${describeFailure(reason, origin)}`);
  }));
}

/** Work that was given up on purpose: an `AbortError` of the browser, the `Canceled` of Monaco, a call to the host that was aborted. */
function isCancellation(value: unknown): boolean {
  return value instanceof Error && (value.name === "AbortError" || value.name === "Canceled" || (value as { code?: unknown }).code === "operation_canceled")
    || typeof DOMException !== "undefined" && value instanceof DOMException && value.name === "AbortError";
}

/**
 * The name and the message of an error, without the messages that hold what the page was given: of a failed call to the
 * host (see {@link rpcFailureCode}) or to a plugin only the code is told, and a text that is no JSON is quoted by the error
 * of its parser.
 */
function headOf(error: Error): string {
  if (error.name === "NeoRpcError") return `${error.name}: ${rpcFailureCode(error)}`;
  if (error.name === "AltaError") {
    const { code } = error as { code?: unknown };
    return `${error.name}: ${typeof code === "string" && /^[\w.-]{1,64}$/.test(code) ? code : "a call to a plugin failed"}`;
  }
  if (error.name === "SyntaxError" && error.message.includes("JSON")) return `${error.name}: a text that is not valid JSON`;
  const name = /^[\w$.]{1,64}$/.test(error.name) ? error.name : "Error";
  return `${name}: ${error.message.length > maximumMessage ? omittedText : error.message}`;
}

/** An error on one line: its name, its message, the calls that led to it, and its cause. */
export function describeFailure(value: unknown, origin: string): string {
  if (!(value instanceof Error)) return describeValue(value);
  const head = headOf(value);
  // The stack of Chromium starts with the message after a name, the one the error had when it was made; that of WebKit
  // holds the calls only.
  const stack = value.stack ?? "";
  // Do not split or copy a huge stack (Chromium may include the whole message in it).
  const message = value.message.length <= 4 * maximumReport ? `: ${value.message}` : "";
  const start = message && stack.length <= 4 * maximumReport ? stack.indexOf(message) : -1;
  const calls = stack.length > 4 * maximumReport ? [omittedText]
    : (start >= 0 && /^[\w$.]*$/.test(stack.slice(0, start)) ? stack.slice(start + message.length) : stack).split("\n").map(line => line.trim()).filter(Boolean);
  const frames = calls.slice(0, maximumFrames).map(line => shorten(line.startsWith("at ") ? line : `at ${line}`, origin));
  if (calls.length > maximumFrames) frames.push(`(${calls.length - maximumFrames} more)`);
  const cause = value.cause === undefined || value.cause === value ? "" : ` | caused by ${value.cause instanceof Error ? headOf(value.cause) : describeValue(value.cause)}`;
  return boundedText([head, ...frames].join(" | ") + cause);
}

/**
 * A value that is no error. Of an object only its `code` and the names of its parts are told: what it holds may be a prompt,
 * a path or an answer of a provider, which a log to share must not have. Texts and the messages of other errors than those of {@link headOf} are told whole.
 */
function describeValue(value: unknown): string {
  if (typeof value === "function") return "[function]";
  if (typeof value !== "object" || value === null) return boundedText(String(value));
  if (Array.isArray(value)) return `[${value.length} items]`;
  const { code } = value as { code?: unknown };
  const names = Object.keys(value).filter(name => name !== "code" && /^[\w.-]{1,64}$/.test(name)).slice(0, maximumNames);
  const knownCode = typeof code === "number" || typeof code === "string" && /^[\w.-]{1,64}$/.test(code);
  return `{${[...(knownCode ? [`code: ${code}`] : []), ...names].join(", ")}}`;
}

// The first argument of a console call may say where the others go.
function formatConsole(data: readonly unknown[], origin: string): string {
  if (data.length > 32 || typeof data[0] === "string" && data[0].length > maximumReport) return omittedText;
  const describe = (value: unknown) => describeFailure(value, origin);
  if (typeof data[0] !== "string") return data.map(describe).join(" ");
  const rest = data.slice(1);
  const text = data[0].replace(/%[sdifoOc%]/g, mark => mark === "%%" ? "%" : rest.length === 0 ? mark : mark === "%c" ? (rest.shift(), "") : describe(rest.shift()));
  return boundedText([text, ...rest.map(describe)].join(" "));
}

// Every script of the page comes from the same place: what follows it says which one.
const shorten = (text: string, origin: string) => text.replaceAll(`${origin}/`, "");
