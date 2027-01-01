// What the page writes to the log of its host. It is the first import of main.tsx: an error of a module that loads after
// it, which leaves an empty window, is in the log too. The build puts libraries and the modules that several parts of the
// page share in files of their own, which run before it: an error while one of these loads is not in the log.
import { boot } from "#neoastra";
import { createHostReport, type HostReport } from "./hostReport";
import { forwardPageLog } from "./pageLog";

const send = (level: string, message: string) => boot.report({ level, message });

// The demo has no host. Otherwise the console is the log: what the page has to say, it writes there.
if (import.meta.env.VITE_DEMO_MODE !== "true") forwardPageLog(window, send);

/** Writes to the log, for the modules that are given where to report. */
export const reportToLog: HostReport = (level, message) => console[level === "error" ? "error" : level === "warning" ? "warn" : "info"](message);

/** The slow calls have a limit of their own: many of them come at once, and would hide the other warnings (#695). */
export const reportSlowCall = createHostReport(send);
