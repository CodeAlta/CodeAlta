import { existsSync } from "node:fs";
import { spawn, type ChildProcess } from "node:child_process";
import { readFile } from "node:fs/promises";
import { homedir } from "node:os";
import { join } from "node:path";
import type { Readable } from "node:stream";
import type { DevToolsCommand } from "./browserPointer";
import { browserStartLimit, devToolsAnswerLimit, testLimit, testLimitRanOut } from "./testTime";

/** The variable that names the browser to drive, in the place of the Edge the system has. */
export const browserVariable = "CODEALTA_TEST_BROWSER";

/**
 * Where Edge is looked for, in order. A path the variable gives is taken as it is: a browser that was asked for
 * and is not there fails the tests at its start, it does not skip them.
 */
export function findBrowser(env: NodeJS.ProcessEnv, home: string, exists: (path: string) => boolean): string | undefined {
  const named = env[browserVariable]?.trim();
  if (named) return named;
  return [
    "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
    "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
    join(home, "Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"),
    "/usr/bin/microsoft-edge",
    "/usr/bin/microsoft-edge-stable",
    "/opt/microsoft/msedge/msedge",
  ].find(exists);
}

/** The browser the `*.browser.test.ts` files drive, or undefined when there is none and they skip. */
export const browserExecutable: string | undefined = findBrowser(process.env, homedir(), existsSync);

/** CDP modifier bit for the host's primary command key: Meta (Cmd, 4) on macOS, Control (2) elsewhere. */
export const primaryModifier = process.platform === "darwin" ? 4 : 2;

/** Selects all text in the focused native `<input>` or `<textarea>` (macOS CDP needs `commands: ["selectAll"]`). */
export async function selectAllInput(command: DevToolsCommand): Promise<void> {
  await command("Input.dispatchKeyEvent", {
    type: "keyDown", key: "a", code: "KeyA", windowsVirtualKeyCode: 65, modifiers: primaryModifier,
    ...(process.platform === "darwin" ? { commands: ["selectAll"] } : {}),
  });
  await command("Input.dispatchKeyEvent", { type: "keyUp", key: "a", code: "KeyA", windowsVirtualKeyCode: 65, modifiers: primaryModifier });
}

/**
 * Script for `Page.addScriptToEvaluateOnNewDocument` that emulates macOS or Windows consistently for both
 * application code (`navigator.platform`) and Monaco (`navigator.userAgent`).
 */
export function emulatePlatformScript(mac: boolean): string {
  const platform = JSON.stringify(mac ? "MacIntel" : "Win32");
  const os = JSON.stringify(mac ? "(Macintosh; Intel Mac OS X 10_15_7)" : "(Windows NT 10.0; Win64; x64)");
  return `Object.defineProperty(navigator,'platform',{get:()=>${platform}});`
    + `{ const agent=navigator.userAgent.replace(/\\([^)]*\\)/,${os}); Object.defineProperty(navigator,'userAgent',{get:()=>agent}); }`;
}

/**
 * Ends the browser a test started, and returns once it is gone. Edge's launcher can exit while the browser it
 * started goes on, so a test asks the browser itself to close (`Browser.close`) before it calls this; what is
 * left is ended here: the whole process tree on Windows, where a kill of the launcher leaves its children, and
 * the process elsewhere.
 */
export async function endBrowser(browser: ChildProcess | undefined, timeoutMs = testLimit(5000)): Promise<void> {
  if (!browser?.pid) return;
  if (process.platform === "win32") {
    const killer = spawn("taskkill", ["/F", "/T", "/PID", String(browser.pid)], { stdio: "ignore", windowsHide: true });
    await new Promise(resolve => { killer.once("exit", resolve); killer.once("error", resolve); });
    return;
  }
  if (browser.exitCode !== null || browser.signalCode !== null) return;
  let timer: NodeJS.Timeout | undefined;
  const gone = new Promise<void>(resolve => browser.once("exit", () => resolve()));
  browser.kill("SIGKILL");
  await Promise.race([gone, new Promise(resolve => { timer = setTimeout(resolve, timeoutMs); })]);
  clearTimeout(timer);
}

/**
 * What every one of those files starts the browser with, before its own options, its `--user-data-dir` and its
 * `--remote-debugging-port`.
 *
 * `--guest` is there for more than tidiness. A profile that has never signed in makes Edge ask the operating
 * system for an identity when it starts, and on Windows that is an interactive logon for the account the tests
 * run as. Where that account is a local one it has no password Edge can present, so the attempt fails and
 * counts as a wrong password (event 4625, `msedge.exe` as the caller). Each of these files starts a browser of
 * its own and the runner starts them together, so one `npm test` spent a dozen failed logons in seconds, which
 * is enough to trip a ten-attempt account lockout policy and lock the user out of their own machine. Guest mode
 * carries no profile identity, so nothing is asked of the operating system.
 *
 * `--lang=en-US` and `--accept-lang=en-US` keep the pages in English whatever the language of the system: the app
 * follows `navigator.languages` when no language is chosen, and the tests look for its English labels. On macOS
 * Edge ignores `--lang` and takes the languages of the system; the headless `--accept-lang` sets them there.
 *
 * `--blink-settings` makes `prefers-color-scheme` dark whatever the theme of the system (`preferredColorScheme=0`): the
 * pages that follow it (the phone page, a window on the system theme) render the same on every machine. It also gives
 * the page a fine pointer that can hover (`primaryPointerType=4`, `primaryHoverType=2`, and the same available): a
 * headless browser on a Linux machine without a mouse says `(hover: none)` and `(pointer: none)`, so the controls a
 * row shows under the pointer would always be drawn and the tests of the desktop would fail there alone. Chromium
 * takes one `--blink-settings`: the settings stay in this one.
 */
export const browserBaseArgs: readonly string[] = Object.freeze([
  "--headless=new",
  "--disable-gpu",
  "--no-first-run",
  "--disable-background-networking",
  "--disable-extensions",
  "--edge-skip-compat-layer-relaunch",
  "--guest",
  // Headless Edge still has an NSWindow. On navigation AppKit has crashed posting its title-change AX
  // notification (EXC_GUARD in _XMIGPostNotification). Keep the native title fixed, not the page title.
  ...(process.platform === "darwin" ? ["--window-name=CodeAlta browser test"] : []),
  "--lang=en-US",
  "--accept-lang=en-US",
  "--blink-settings=preferredColorScheme=0,primaryPointerType=4,availablePointerTypes=4,primaryHoverType=2,availableHoverTypes=2",
]);

/**
 * What a browser is doing when a DevTools command got no answer, for the message of that failure: whether the process
 * the test started is still there, and whether the socket is open. A page that only waits and a browser that is gone
 * read the same without it.
 */
export function browserStateOf(browser: ChildProcess | undefined, socket: { readyState: number } | undefined): string {
  const process = !browser ? "no browser was started" : browser.exitCode !== null ? `the process the test started exited with code ${browser.exitCode}`
    : browser.signalCode ? `the process the test started was ended by ${browser.signalCode}` : `the process the test started runs (pid ${browser.pid ?? "none"})`;
  const state = socket ? ["connecting", "open", "closing", "closed"][socket.readyState] ?? String(socket.readyState) : "not there";
  return `${process}; the DevTools socket is ${state}`;
}

/** Routes replies and page events on an open socket. A disconnected browser cannot answer any pending command. */
export function browserCommands(browser: ChildProcess, socket: Pick<WebSocket, "readyState" | "addEventListener" | "send">, onEvent?: (event: Record<string, any>) => void): DevToolsCommand {
  let sequence = 0;
  const pending = new Map<number, { reply: (message: Record<string, any>) => void; fail: (reason: string) => void }>();
  socket.addEventListener("close", event => {
    for (const request of pending.values()) request.fail(`DevTools socket closed (code ${event.code})`);
    pending.clear();
  });
  socket.addEventListener("message", event => {
    const message = JSON.parse(String(event.data));
    if (message.id === undefined) { onEvent?.(message); return; }
    pending.get(message.id)?.reply(message);
    pending.delete(message.id);
  });
  return (method, params = {}) => new Promise((resolve, reject) => {
    const what = method === "Runtime.evaluate" && "expression" in params && typeof params.expression === "string"
      ? `${method}: ${params.expression.replace(/\s+/g, " ").slice(0, 240)}` : method;
    const failure = (reason: string) => new Error(`${reason} ${browserStateOf(browser, socket)}.`);
    if (socket.readyState !== WebSocket.OPEN) { reject(failure(`Cannot send ${what}.`)); return; }
    const id = ++sequence;
    const timer = setTimeout(() => {
      pending.delete(id);
      reject(failure(testLimitRanOut(devToolsAnswerLimit, `the answer to ${what}`)));
    }, devToolsAnswerLimit);
    pending.set(id, {
      reply: message => { clearTimeout(timer); message.error ? reject(new Error(JSON.stringify(message.error))) : resolve(message.result ?? {}); },
      fail: reason => { clearTimeout(timer); reject(failure(`${reason} before the answer to ${what}.`)); },
    });
    try { socket.send(JSON.stringify({ id, method, params })); }
    catch (error) { clearTimeout(timer); pending.delete(id); reject(error); }
  });
}

/** Waits through missing/partial port files, with a real deadline and bounded launch diagnostics. */
export async function waitForBrowserPort(profile: string, browser: ChildProcess, timeoutMs = browserStartLimit): Promise<string> {
  let stderr = "", probe = "not read", launchError: Error | undefined;
  let exitCode = browser.exitCode, signal = browser.signalCode;
  const capture = (chunk: Buffer | string) => { stderr = (stderr + chunk.toString()).slice(-4096); };
  const failed = (error: Error) => { launchError = error; };
  const exited = (code: number | null, endedBy: NodeJS.Signals | null) => { exitCode = code; signal = endedBy; };
  browser.on("error", failed);
  browser.on("exit", exited);
  browser.stderr?.on("data", capture);
  const failure = (reason: string) => new Error(`Browser startup ${reason}; pid=${browser.pid ?? "none"}; exit=${exitCode ?? "none"}; signal=${signal ?? "none"}; profile=${profile}; ${probe}\n${stderr}`, { cause: launchError });
  try {
    const deadline = performance.now() + timeoutMs;
    while (performance.now() < deadline) {
      if (launchError) throw failure(`failed: ${launchError.message}`);
      // Edge's launcher may exit successfully while the browser it started is still coming up.
      if (exitCode !== null && exitCode !== 0 || signal !== null) throw failure("exited before readiness");
      try {
        const lines = (await readFile(join(profile, "DevToolsActivePort"), "utf8")).split(/\r?\n/);
        const port = lines[0];
        if (/^\d+$/.test(port) && Number(port) > 0 && Number(port) <= 65535 && lines[1]?.startsWith("/devtools/browser/")) return port;
        probe = "DevToolsActivePort is empty or incomplete";
      } catch (error) { probe = `DevToolsActivePort read: ${(error as NodeJS.ErrnoException).code ?? "failed"}`; }
      // Delay on empty/partial files too: an attempt counter otherwise expires in milliseconds.
      await new Promise(resolve => setTimeout(resolve, Math.min(50, Math.max(0, deadline - performance.now()))));
    }
    throw failure(`timed out after ${timeoutMs} ms`);
  } finally {
    browser.off("error", failed);
    browser.off("exit", exited);
    browser.stderr?.off("data", capture);
    browser.stderr?.resume(); // Keep the pipe drained after readiness without retaining its contents.
    // What the browser leaves behind holds the other end of the pipe (Edge's crash handler, on macOS for minutes
    // after the browser is gone): the pipe alone does not keep the process of the test alive.
    (browser.stderr as (Readable & { unref?: () => void }) | null)?.unref?.();
  }
}
