import assert from "node:assert/strict";
import test from "node:test";
import { reportsPerMinute } from "./hostReport";
import { describeFailure, forwardPageLog, repeatWindow, type PageLogTarget } from "./pageLog";
import { AltaError } from "./pluginScript/alta";

const origin = "https://app.invalid";

function page(status: () => string = () => "ok", now = () => 0) {
  const listeners = new Map<string, (event: Event) => void>();
  const written: unknown[][] = [], reports: string[] = [], waiting: { callback: () => void; milliseconds: number }[] = [];
  const write = (...data: unknown[]) => { written.push(data); };
  const target: PageLogTarget = { location: { origin }, console: { error: write, warn: write, info: write, log: write },
    addEventListener: (type, listener) => { listeners.set(type, listener); } };
  forwardPageLog(target, async (level, message) => { reports.push(`${level} ${message}`); return { status: status() }; },
    { setTimeout: (callback, milliseconds) => waiting.push({ callback, milliseconds }), now });
  return { written, reports, waiting, console: target.console,
    raise: (type: "error" | "unhandledrejection", event: object) => listeners.get(type)!(event as Event) };
}

/** An error with the stack an engine gives it. */
function failure(stack: string, name = "TypeError", message = "x is undefined"): Error {
  const error = new Error(message);
  error.name = name;
  error.stack = stack;
  return error;
}

test("an error nothing caught is reported with the calls that led to it, as Chromium and WebKit name them", () => {
  const at = page();
  at.raise("error", { error: failure(`TypeError: x is undefined\n    at open (${origin}/assets/main.js:1:20)\n    at click (${origin}/assets/main.js:1:40)`) });
  at.raise("unhandledrejection", { reason: failure(`open@${origin}/assets/main.js:1:20\n@${origin}/assets/main.js:1:40`) });
  assert.deepEqual(at.reports, [
    "error Uncaught error: TypeError: x is undefined | at open (assets/main.js:1:20) | at click (assets/main.js:1:40)",
    "error Unhandled promise rejection: TypeError: x is undefined | at open@assets/main.js:1:20 | at @assets/main.js:1:40",
  ]);
});

test("a failure without an Error, without a stack or with a cause is still told", () => {
  const at = page();
  at.raise("error", { error: null, message: "Script error.", filename: `${origin}/assets/main.js`, lineno: 3, colno: 9 });
  at.raise("unhandledrejection", { reason: undefined });
  at.raise("unhandledrejection", { reason: { code: "denied" } });
  const circular: Record<string, unknown> = {};
  circular.self = circular;
  at.raise("unhandledrejection", { reason: circular });
  assert.deepEqual(at.reports, ["error Uncaught error: Script error. (assets/main.js:3:9)",
    "error Unhandled promise rejection: undefined", "error Unhandled promise rejection: {code: denied}",
    "error Unhandled promise rejection: {self}"]);
  const error = failure("");
  error.cause = new RangeError("too far");
  assert.equal(describeFailure(error, origin), "TypeError: x is undefined | caused by RangeError: too far");
});

test("a long message leaves room for the calls that led to the error", () => {
  const message = "x".repeat(5_000);
  const text = describeFailure(failure(`TypeError: ${message}\n    at open (${origin}/assets/main.js:1:20)`, "TypeError", message), origin);
  assert.ok(text.length < 1_100);
  assert.ok(!text.includes("xxxxx"), "the head is omitted whole, never a partial credential");
  assert.ok(text.endsWith(" | at open (assets/main.js:1:20)"));
});

test("oversized arguments, causes and frames never cross the bridge whole or in part", () => {
  const at = page(), large = "private".repeat(100_000);
  at.console.error(large);
  at.console.warn(Object.assign(new Error("cause"), { cause: new Error(large) }));
  at.console.log(failure(large));
  at.console.info({ code: large });
  at.raise("error", { message: large });
  assert.equal(at.reports.length, 5);
  for (const text of at.reports) {
    assert.ok(text.length < 4200);
    assert.ok(!text.includes("private"));
  }
});

test("a refused first error can be sent again as an error", async () => {
  let status = "limited";
  const at = page(() => status);
  at.console.error("failure");
  await Promise.resolve();
  await Promise.resolve();
  status = "ok";
  at.console.error("failure");
  assert.deepEqual(at.reports, ["error failure", "error failure (1 more reports were left out)"]);
});

test("an error outside the local quota does not suppress its next occurrence", () => {
  let now = 0;
  const at = page(undefined, () => now);
  for (let i = 0; i < reportsPerMinute; i++) at.console.error(i);
  now = repeatWindow - 1;
  at.console.error("failure");
  now = repeatWindow + 1;
  at.console.error("failure");
  assert.equal(at.reports.at(-1), "error failure (1 more reports were left out)");
});

test("the same error is reported once, then with the count of a minute", async () => {
  const at = page();
  for (let index = 0; index < 5; index++) at.raise("error", { error: failure("") });
  assert.deepEqual(at.reports, ["error Uncaught error: TypeError: x is undefined"]);
  await Promise.resolve();
  await Promise.resolve();
  assert.equal(at.waiting[0].milliseconds, repeatWindow);
  at.waiting[0].callback();
  assert.equal(at.reports[1], "warning 4 more times in a minute: Uncaught error: TypeError: x is undefined");
  // Afterwards it is new again; one that did not come back adds nothing.
  at.raise("error", { error: failure("") });
  await Promise.resolve();
  await Promise.resolve();
  at.waiting[1].callback();
  assert.equal(at.reports.length, 3);
});

test("console.error still writes to the console, and is reported with its arguments in place", () => {
  const at = page();
  at.console.error("%s failed in %cred%c: 100%%", "zoom", "color: red", "", failure(""), 7);
  at.console.error(failure(""));
  assert.equal(at.written.length, 2);
  assert.deepEqual(at.reports, ["error zoom failed in red: 100% TypeError: x is undefined 7", "error TypeError: x is undefined"]);
});

test("what is written to the console is reported at its level, each with a limit of its own", () => {
  const at = page();
  at.console.warn("[CodeAlta History] page request failed", { code: "busy" });
  at.console.info("ready");
  assert.deepEqual(at.reports, ["warning [CodeAlta History] page request failed {code: busy}", "information ready"]);
  for (let index = 0; index < reportsPerMinute; index++) at.console.log(index);
  at.console.warn("still told");
  at.console.error("told too");
  assert.deepEqual(at.reports.slice(-2), ["warning still told", "error told too"]);
  assert.equal(at.written.length, reportsPerMinute + 4, "each is in the console once");
});

test("of an object the log has the names of its parts, not what they hold", () => {
  const at = page();
  at.console.warn("refused", { code: 7, prompt: "private", path: "/home/me/secret" }, ["private"]);
  assert.deepEqual(at.reports, ["warning refused {code: 7, prompt, path} [1 items]"]);
});

test("an error that quotes what the page was given is told without it", () => {
  const at = page();
  // The name of a failed call is set after it is made: its stack starts with the one of every error.
  const call = Object.assign(failure(`Error: No session /home/me/secret\n    at call (${origin}/assets/main.js:1:20)`, "NeoRpcError", "No session /home/me/secret"), { code: "internal_error" });
  at.raise("unhandledrejection", { reason: call });
  at.console.error("zoom failed", call);
  const parsed = failure(`SyntaxError: Unexpected token 'p', "private" is not valid JSON\n    at JSON.parse (<anonymous>)`, "SyntaxError", `Unexpected token 'p', "private" is not valid JSON`);
  at.raise("error", { error: parsed });
  at.raise("error", { error: Object.assign(failure(""), { cause: call }) });
  assert.deepEqual(at.reports, ["error Unhandled promise rejection: NeoRpcError: internal_error | at call (assets/main.js:1:20)",
    "error zoom failed NeoRpcError: internal_error | at call (assets/main.js:1:20)",
    "error Uncaught error: SyntaxError: a text that is not valid JSON | at JSON.parse (<anonymous>)",
    "error Uncaught error: TypeError: x is undefined | caused by NeoRpcError: internal_error"]);
});

test("of a failed call to a plugin the code is told, which the plugin chooses, and not its message", () => {
  const at = page();
  const call = (code: string) => new AltaError(code, "No file /home/me/secret");
  for (const code of ["artifact.conflict", "No file /home/me/secret"]) at.raise("unhandledrejection", { reason: Object.assign(call(code), { stack: "" }) });
  assert.deepEqual(at.reports, ["error Unhandled promise rejection: AltaError: artifact.conflict", "error Unhandled promise rejection: AltaError: a call to a plugin failed"]);
  assert.ok(!describeFailure(call("timeout"), origin).includes("secret"), "nor in the stack");
});

test("a resize the browser tells in the next frame is no error", () => {
  const at = page();
  at.raise("error", { error: null, message: "ResizeObserver loop completed with undelivered notifications.", filename: "", lineno: 0, colno: 0 });
  assert.deepEqual(at.reports, ["warning Uncaught error: ResizeObserver loop completed with undelivered notifications."]);
});

test("cancelled work is no failure, and is still told, as information", () => {
  const at = page();
  at.raise("unhandledrejection", { reason: new DOMException("The operation was aborted.", "AbortError") });
  at.raise("unhandledrejection", { reason: failure("", "Canceled", "Canceled") });
  at.raise("unhandledrejection", { reason: Object.assign(failure("", "NeoRpcError", "Canceled."), { code: "operation_canceled" }) });
  at.console.error(new DOMException("The operation was aborted.", "AbortError"));
  assert.deepEqual(at.reports.map(report => report.split(" ")[0]), Array(4).fill("information"));
});
