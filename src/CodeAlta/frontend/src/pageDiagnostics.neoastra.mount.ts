// The window over an isolated host whose log and system the test reads and changes.
import { applicationLogs as baseLogs, boot as baseBoot, desktopShell as baseShell } from "./selectedSessionMenu.neoastra.mount";
export * from "./selectedSessionMenu.neoastra.mount";

const reports: { level: string; message: string }[] = [];
let unseen = false;
let tell = () => {};
const mark = (value: boolean) => { if (unseen !== value) { unseen = value; tell(); } };
// The web view stops drawing when the test says so: no frame that is asked for comes, and the page goes on.
const held: FrameRequestCallback[] = [];
let stopped = false;
const request = window.requestAnimationFrame.bind(window);
window.requestAnimationFrame = callback => stopped ? held.push(callback) : request(callback);

export const boot = { ...baseBoot,
  // As the host does: an error of the page is an error of the log.
  report: async (report: { level: string; message: string }) => { reports.push(report); if (report.level === "error") mark(true); return { status: "ok" }; },
  systemInfo: async () => ({ status: "ok", facts: [{ label: "Operating system", value: "EndeavourOS" }, { label: "Web view", value: "webkitgtk 2.54.5" }] }) };
export const applicationLogs = { ...baseLogs,
  seen: async () => { mark(false); return { unseen }; },
  errors: async () => ({ unseen }) };
// The notices of the host, as its shell sends them.
export const desktopShell = { ...baseShell, watch: async () => (async function* () {
  for (;;) {
    await new Promise<void>(resolve => { tell = resolve; });
    yield { kind: "log-errors", runningSessions: 0 };
  }
})() };
Object.assign(window, { pageDiagnostics: { reports, draw(value: boolean) { stopped = !value; if (value) for (const callback of held.splice(0)) request(callback); } } });
