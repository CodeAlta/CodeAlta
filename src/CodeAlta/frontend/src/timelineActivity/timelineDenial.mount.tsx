// Disposable page: a real History timeline with denied outside-sandbox and regular tool calls.
import { StrictMode, useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import type { HistoryResponse } from "#neoastra";
import { History } from "../HistoryPanel";
import { colorSchemeOf, defaultColorScheme, schemePalette, showAppearance } from "../colorSchemes";
import { dismissDialogsOnOutsidePress } from "../modalDialogs";
import { ShellLanguageContext } from "../shellLanguage";
import { TimelineEmphasisContext } from "../timelineEmphasis/useTimelineEmphasis";
import { createTimelineEmphasisStore } from "../timelineEmphasis/timelineEmphasisStore";

type Entry = HistoryResponse["entries"][number];
const entry = (offset: string, overrides: Partial<Entry> = {}): Entry => ({
  offset, eventType: "contentCompleted", providerId: "provider", sessionId: "session-denial", runId: "run-1",
  timestamp: `2026-12-28T10:00:${offset.padStart(2, "0")}Z`, kind: "Assistant", phase: null,
  contentId: `content-${offset}`, activityId: null, parentActivityId: null, interactionId: null, sourceSessionId: null, prompt: null, name: null,
  tool: null, files: null, images: null, text: null, details: null, textTruncated: false, detailsTruncated: false, bodyOmitted: false, ...overrides,
});

const outsideCommand = "python3 -c 'import urllib.request as u,urllib.parse as p,json; print(u.urlopen(\"https://api.github.com/search/issues\").read())'";
const outsideReply = "you should already have access to api.github.com";
const outsideError = `shell_command did not run: the user did not allow it to run outside the sandbox. The user said: ${outsideReply}`;
const writeReply = "write the scratch output under tmp/ instead of editing src/app.ts";
const writeError = `write_file was not run. The user denied this action in CodeAlta. The user said: ${writeReply}`;

const entries: Entry[] = [
  entry("1", { kind: "User", text: "go check the github to see if this is something that has been mentioned" }),
  entry("2", { eventType: "activity", kind: "ToolCall", contentId: null, activityId: "call-web", name: "web_search", phase: "Completed",
    tool: { primary: 'site:github.com/anomalyco/blood/issues "preemption"', isCommand: false, output: "3 results", outputLines: 3, outputBytes: 120, exitCode: null, added: null, removed: null, fields: [] } as unknown as Entry["tool"] }),
  entry("3", { eventType: "activity", kind: "ToolCall", contentId: null, activityId: "call-outside", name: "shell_command", phase: "Started",
    details: JSON.stringify({ arguments: { command: outsideCommand, outsideSandbox: true } }),
    tool: { primary: outsideCommand, isCommand: true, output: null, outputLines: 0, outputBytes: null, exitCode: null, added: null, removed: null, fields: [{ path: "arguments", text: JSON.stringify({ command: outsideCommand }), truncated: false }] } as unknown as Entry["tool"] }),
  entry("4", { eventType: "activity", kind: "ToolCall", contentId: null, activityId: "call-outside", name: "shell_command", phase: "Failed",
    text: outsideError,
    details: JSON.stringify({ arguments: { command: outsideCommand, outsideSandbox: true } }),
    tool: { primary: outsideCommand, isCommand: true, output: outsideError.slice(0, 160), outputLines: 1, outputBytes: outsideError.length, exitCode: null, added: null, removed: null, fields: [{ path: "arguments", text: JSON.stringify({ command: outsideCommand }), truncated: false }] } as unknown as Entry["tool"] }),
  entry("5", { kind: "ToolOutput", parentActivityId: "call-outside", contentId: null, text: outsideError,
    tool: { primary: null, isCommand: false, output: outsideError.slice(0, 160), outputLines: 1, outputBytes: outsideError.length, exitCode: null, added: null, removed: null, fields: [] } as unknown as Entry["tool"] }),
  entry("6", { eventType: "activity", kind: "ToolCall", contentId: null, activityId: "call-write", name: "write_file", phase: "Failed",
    text: writeError,
    tool: { primary: "src/app.ts", isCommand: false, output: writeError, outputLines: 1, outputBytes: writeError.length, exitCode: null, added: null, removed: null, fields: [] } as unknown as Entry["tool"] }),
  entry("7", { eventType: "activity", kind: "ToolCall", contentId: null, activityId: "call-fail", name: "shell_command", phase: "Failed",
    text: "Command exited with code 1",
    tool: { primary: "npm test", isCommand: true, output: "1 test failed", outputLines: 1, outputBytes: 13, exitCode: 1, added: null, removed: null, fields: [] } as unknown as Entry["tool"] }),
];

const noop = () => {};

function Fixture() {
  const [running, setRunning] = useState(true);
  Object.assign(window, { denialFixture: { setRunning: (value: boolean) => flushSync(() => setRunning(value)) } });
  const read = async (): Promise<HistoryResponse> => ({ status: "ok", entries, next: null, tailOmitted: false });
  return <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: noop }}>
    <div className="ide-shell" style={{ display: "block", padding: 16, maxWidth: 920 }}>
      <History sessionId="session-denial" live={null} running={running} read={read}
        onNotesChange={noop} onSettled={noop} onBeforeOlder={noop} onAfterOlder={noop} />
    </div>
  </ShellLanguageContext.Provider>;
}

dismissDialogsOnOutsidePress(document);
showAppearance(document.documentElement, "bp6-dark", {
  theme: "dark", scheme: defaultColorScheme,
  palette: schemePalette(colorSchemeOf(defaultColorScheme), "dark"),
});
const store = createTimelineEmphasisStore(() => JSON.stringify({ focused: true }), noop);
createRoot(document.getElementById("root")!).render(<StrictMode>
  <TimelineEmphasisContext.Provider value={store}><Fixture /></TimelineEmphasisContext.Provider>
</StrictMode>);
