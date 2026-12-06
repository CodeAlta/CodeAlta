import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { AutomationItem, AutomationRunItem, AutomationTriggerItem, WorkspaceProject, WorkspaceSession } from "#neoastra";
import { locales, translate } from "../localization";
import { ShellLanguageContext } from "../shellLanguage";
import { AutomationsPanel } from "./AutomationsPanel";
import { denseTimeline } from "./automations";
import type { AutomationsHub, AutomationsState } from "./automationsHub";
import { AutomationOriginLabel } from "./AutomationOrigin";

const never = () => assert.fail("rendering must not act");
const trigger = (type: string, change: Partial<AutomationTriggerItem> = {}): AutomationTriggerItem =>
  ({ type, minute: 0, every: 1, at: [], days: [], expression: null, event: "opened", authors: "trusted", command: null, folder: null, integration: null, source: null, ...change });
const item = (id: string, change: Partial<AutomationItem> = {}): AutomationItem => ({
  id, name: `Automation ${id}`, enabled: true, prompt: "Do the thing.", projectId: "p", projectName: "Alpha", projectFolder: "/p", storeProjectId: null, space: null, file: "/home/config.toml",
  provider: null, model: null, effort: null, tier: null, agent: null, permissionMode: null, reviewBeforeCommit: null, sandbox: null, catchUp: false, triggers: [], problem: null, nextRunAt: null, running: false, lastRun: null, repository: null, watchProblem: null, allowed: true, script: null, scriptArguments: null, scriptMode: null, scriptAccess: null, options: null, runsOn: null, runsOnTags: null, maxRuns: null, notify: null, publishTo: null, placement: null, autonomy: null, ...change,
});
const run = (id: string, change: Partial<AutomationRunItem> = {}): AutomationRunItem =>
  ({ id, automationId: "a", name: "Nightly", sessionId: null, projectId: "p", startedAt: "2026-10-06T12:00:00Z", endedAt: null, trigger: "daily", detail: null, status: "completed", message: null, machineId: null, reply: null, output: null, calls: null, ...change });
const projects: WorkspaceProject[] = [{ id: "p", name: "Alpha", path: "/p", archived: false }];
const session = (id: string): WorkspaceSession => ({
  messageCount: null, automationId: "a", worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, createdAt: null, id, title: "Nightly", fullTitle: "Nightly", fullTitleTruncated: false, parentSessionId: null, scopeKind: "project", projectId: "p",
  lineageIssue: null, workspacePath: "/p", providerKey: "codex", updatedAt: "2026-10-06T12:00:00Z",
});

// A hub that shows one state and is asked nothing: a rendering reads, it does not call the host.
function render(state: Partial<AutomationsState>, change: { projects?: WorkspaceProject[]; sessions?: WorkspaceSession[]; locale?: typeof locales[number] } = {}) {
  const snapshot: AutomationsState = { loaded: true, available: true, paused: false, scanned: true, items: [], faults: [], runs: [], upcoming: [], ...state };
  const hub = { subscribe: () => () => { }, getSnapshot: () => snapshot, refresh: never, save: never, remove: never, setEnabled: never, setPaused: never, run: never, runs: never, preview: never,
    connect: never } as unknown as AutomationsHub;
  const locale = change.locale ?? "en";
  return renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
    createElement(AutomationsPanel, { hub, projects: change.projects ?? projects, sessions: change.sessions ?? [], projectId: "p", providers: [{ id: "codex", name: "Codex", isDefault: true, defaultModel: null, defaultReasoning: null }], epoch: "epoch", visible: false,
      onActivate: never, onOpenSession: never })));
}
const cards = (html: string) => html.split('<li class="automation-card"').slice(1);

test("before the host answers there is nothing to show, and a host without automations says so", () => {
  const waiting = render({ loaded: false, available: false });
  assert.doesNotMatch(waiting, /automations-header|New automation/);
  const none = render({ available: false });
  assert.match(none, /Automations are unavailable in this window\./);
  assert.doesNotMatch(none, /New automation/);
});

test("without automations the tab invites to write one, in every language; templates of a repository wait for a project", () => {
  for (const locale of locales) {
    const html = render({}, { locale });
    assert.ok(html.includes(translate(locale, "Let CodeAlta do the routine")) && html.includes(translate(locale, "Start from a template")), locale);
    assert.ok(html.includes(translate(locale, "Issue triage")) && html.includes(translate(locale, "Daily brief")), locale);
    assert.doesNotMatch(html, /automation-timeline|automations-side/);
  }
  assert.doesNotMatch(render({}), /class="automation-template" disabled/);
  const alone = render({}, { projects: [] });
  assert.equal(alone.split('class="automation-template" disabled=""').length - 1, 8, "Every template but the chat needs a project.");
  assert.match(alone, /class="automation-template"><span[^>]*data-file-tone="teal"[\s\S]*?Daily brief/);
});

test("a card says what starts its automation, where it runs and what it waits for", () => {
  const html = render({ items: [
    item("daily", { name: "Morning", triggers: [trigger("daily", { at: ["09:00"] })], nextRunAt: new Date(Date.now() + 3 * 3600_000 + 60_000).toISOString(), provider: "codex", model: "gpt" }),
    item("chat", { name: "Brief", space: "deleted", projectId: null, projectName: null, projectFolder: null, triggers: [] }),
    item("event", { name: "Review", triggers: [trigger("pull_request")], repository: "org/repo" }),
    item("blind", { name: "Triage", triggers: [trigger("issue")], watchProblem: "GitHub asks to sign in." }),
    item("off", { name: "Off", enabled: false, triggers: [trigger("hourly")] }),
    item("lost", { name: "Lost", projectId: null, projectName: null, projectFolder: "/gone", problem: "'/gone' is not the folder of a project of CodeAlta.", triggers: [trigger("daily", { at: ["09:00"] })] }),
    item("busy", { name: "Busy", running: true, triggers: [trigger("issue")], lastRun: run("r", { status: "failed" }) }),
  ] });
  const [daily, chat, event, blind, off, lost, busy] = cards(html);
  assert.match(daily, /<strong>Morning<\/strong><span class="automation-card-when">Daily at 09:00<\/span>/);
  assert.match(daily, /data-kind="project"[\s\S]*<span>Alpha<\/span>[\s\S]*<span>gpt<\/span>/);
  assert.match(daily, /class="automation-card-state"[^>]*>Next in 3 hr\.</);
  assert.match(daily, /automation-card-switch"><input[^>]*aria-label="Enabled"[^>]*checked=""/);
  // A chat that is run by hand: no switch, since it has no trigger to turn off.
  assert.match(chat, /Manual[\s\S]*data-kind="chat"[\s\S]*<span>Chat<\/span>[\s\S]*Run it when you need it/);
  assert.match(daily, /Space: Automatic/);
  assert.match(chat, /Unavailable space: deleted/);
  assert.doesNotMatch(chat, /automation-card-switch/);
  assert.match(event, /When a pull request is opened[\s\S]*class="automation-card-state"[^>]*>Watches org\/repo</);
  // What keeps a trigger from seeing its repository is said in place of what it waits for; it still runs by hand.
  assert.match(blind, /class="automation-card-state" data-problem="true" title="GitHub asks to sign in\.">GitHub asks to sign in\.</);
  assert.doesNotMatch(blind, /aria-label="Run now"[^>]*disabled/);
  assert.match(off, /^[^>]*data-off="true"[\s\S]*class="automation-card-state"[^>]*>Disabled</);
  assert.match(lost, /data-problem="true"[^>]*>&#x27;\/gone&#x27; is not the folder of a project of CodeAlta\.</);
  assert.match(lost, /disabled=""[^>]*aria-label="Run now"|aria-label="Run now"[^>]*disabled=""/);
  assert.match(busy, /class="automation-card-state"[^>]*>Running<[\s\S]*class="automation-card-last" title="Failed/);
  assert.match(html, /Your automations<span class="count">7<\/span>/);
});

test("a card of an automation that runs on a paired machine names the machine, and what kept it from being copied", () => {
  const placed = (state: string, message: string | null) => ({ machineId: "mini", machineName: "Mac mini", state, message, copiedAt: null, members: null });
  const html = render({ items: [
    item("copied", { name: "On the mini", runsOn: "mini", publishTo: null, placement: placed("copied", null), triggers: [trigger("daily", { at: ["09:00"] })] }),
    item("refused", { name: "Refused", runsOn: "mini", publishTo: null, placement: placed("failed", "Mac mini does not let this computer give it automations."), triggers: [trigger("daily", { at: ["09:00"] })] }),
    item("waiting", { name: "Moved", runsOn: "mini", publishTo: null, placement: placed("waiting", "It waits until Laptop takes away its copy."), triggers: [trigger("daily", { at: ["09:00"] })] }),
    item("back", { name: "Back here", runsOn: null, publishTo: null, placement: placed("waiting", "It waits until Mac mini takes away its copy."), triggers: [trigger("daily", { at: ["09:00"] })] }),
  ] });
  const [copied, refused, waiting, back] = cards(html);
  // Back on this computer while the machine it left is away: it waits the same way, and runs nowhere else.
  assert.match(back, /class="automation-card-state" title="It waits until Mac mini takes away its copy\."[^>]*>Waits for the machine it left</);
  assert.match(back, /<span class="bp6-button-text">Start anyway…<\/span>/);
  assert.doesNotMatch(back, /automation-chip[^>]*>[\s\S]*<span>On /);
  for (const locale of locales.filter(locale => locale !== "en")) assert.notEqual(translate(locale, "Start it on this computer now?"), "Start it on this computer now?", locale);
  // Moved while the machine it left is away: it says so, and the user may start it anyway, after a question that says both may run it.
  assert.match(waiting, /class="automation-card-state" title="It waits until Laptop takes away its copy\."[^>]*>Waits for the machine it left</);
  assert.match(waiting, /<span class="bp6-button-text">Start anyway…<\/span>/);
  assert.doesNotMatch(copied, /Start anyway/);
  for (const locale of locales) assert.ok(translate(locale, "Start it on {machine} now?", { machine: "M" }).includes("M"), locale);
  assert.match(copied, /automation-chip[^>]*>[\s\S]*<span>On Mac mini<\/span>/);
  assert.match(copied, /class="automation-card-state"[^>]*>On Mac mini</, "Its machine fires its schedule: this computer shows where it runs.");
  assert.match(refused, /class="automation-card-state" data-problem="true"[^>]*>Mac mini does not let this computer give it automations\.</);
});

test("an automation that came with its project waits for the user, who allows it from its card", () => {
  const html = render({ items: [
    item("shared", { name: "Shared", allowed: false, storeProjectId: "p", triggers: [trigger("daily", { at: ["09:00"] })] }),
    item("manual", { name: "By hand", allowed: false, storeProjectId: "p", triggers: [] }),
    item("mine", { name: "Mine", triggers: [trigger("daily", { at: ["09:00"] })], nextRunAt: new Date(Date.now() + 3600_000).toISOString() }),
    item("lost", { name: "Lost", allowed: false, problem: "Its project is gone.", triggers: [trigger("issue")] }),
  ] });
  const [shared, manual, mine, lost] = cards(html);
  assert.match(shared, /class="automation-card-state"[^>]*>Waits for you to allow it<[\s\S]*title="Let its triggers start it"[^>]*><span class="bp6-button-text">Allow<\/span>/);
  assert.doesNotMatch(shared, /aria-label="Run now"[^>]*disabled|disabled=""[^>]*aria-label="Run now"/, "Running it by hand needs no allowance.");
  // Nothing of an automation that is run by hand starts by itself: there is nothing to allow.
  assert.doesNotMatch(manual, /Allow<|Waits for you/);
  assert.doesNotMatch(mine, /Allow<|Waits for you/);
  // What cannot run is said first.
  assert.match(lost, /data-problem="true"[^>]*>Its project is gone\.</);
  assert.doesNotMatch(lost, /Allow</);
  for (const locale of locales) {
    const local = cards(render({ items: [item("shared", { allowed: false, triggers: [trigger("issue")] })] }, { locale }))[0];
    assert.ok(local.includes(translate(locale, "Waits for you to allow it")) && local.includes(`>${translate(locale, "Allow")}<`), locale);
  }
});

test("paused, nothing waits: the cards say so and the watch problems are not news", () => {
  const html = render({ paused: true, items: [item("a", { triggers: [trigger("daily", { at: ["09:00"] })] }), item("b", { triggers: [trigger("issue")], watchProblem: "GitHub asks to sign in." })] });
  assert.match(html, /automations-pause"><input[^>]*type="checkbox"\/><span class="bp6-control-indicator"><\/span>Paused</);
  for (const card of cards(html)) assert.match(card, /class="automation-card-state"[^>]*>Paused</);
  assert.doesNotMatch(html, /GitHub asks to sign in/);
  assert.match(render({ items: [item("a")] }), /automations-pause"><input[^>]*checked=""\/><span class="bp6-control-indicator"><\/span>Running</);
});

test("the day to come has a mark for each time, and a band for an automation that runs all along", () => {
  const at = (hours: number) => new Date(Date.now() + hours * 3600_000).toISOString();
  const items = [item("twice", { name: "Twice", triggers: [trigger("daily", { at: ["09:00", "17:30"] })] }), item("often", { name: "Often", triggers: [trigger("cron", { expression: "* * * * *" })] })];
  const html = render({ items, upcoming: [{ automationId: "twice", at: at(2) }, ...Array.from({ length: denseTimeline }, (_value, index) => ({ automationId: "often", at: at(index / 2 + 0.1) })),
    { automationId: "twice", at: at(10) }, { automationId: "gone", at: at(3) }] });
  assert.equal(html.split('class="automation-timeline-mark"').length - 1, 2);
  assert.equal(html.split('class="automation-timeline-band"').length - 1, 1);
  assert.match(html, /class="automation-timeline-band" data-file-tone="teal"[^>]*title="Often · Cron \* \* \* \* \*"/);
  assert.match(html, /class="automation-timeline-mark" data-file-tone="gold"[^>]*title="Twice · /);
  assert.doesNotMatch(render({ items }), /automation-timeline/);
});

test("the recent runs name their automation and open their session while it exists", () => {
  const html = render({ items: [item("a")], runs: [run("r1", { sessionId: "s1", detail: "#12 Crash" , trigger: "issue" }), run("r2", { sessionId: "gone", status: "failed", message: "No model." }),
    run("r3", { status: "skipped", name: null, message: "The previous run was still in progress." })] }, { sessions: [session("s1")] });
  const [first, second, third] = html.split("<li data-tone=").slice(1);
  assert.match(first, /^"ok"><button type="button" class="automation-run" title="Open the session">[\s\S]*<strong>Nightly<\/strong><span>Completed · Issue · #12 Crash<\/span>/);
  assert.match(second, /^"failed"><div class="automation-run">[\s\S]*<span>Failed · Daily · No model\.<\/span>/);
  assert.match(third, /^"muted"><div class="automation-run">[\s\S]*<strong>Automation<\/strong><span>Skipped · Daily · The previous run was still in progress\.<\/span>/);
  assert.match(render({ items: [item("a")] }), /Recent runs<\/h4><p class="automation-empty">No run yet\.<\/p>/);
});

test("a run of another machine opens its session from the run, also before this window lists it", () => {
  const html = render({ items: [item("a")], runs: [run("r1", { sessionId: "remote-s", machineId: "mini" }), run("r2", { sessionId: "gone" })] });
  const [remote, local] = html.split("<li data-tone=").slice(1);
  assert.match(remote, /^"ok"><button type="button" class="automation-run" title="Open the session">/);
  assert.match(local, /^"ok"><div class="automation-run">/, "a session of this computer that no longer exists does not open");
});

test("a run that waits for a person offers to take it over, and a try lists the calls it recorded, in every language", () => {
  const runs = [run("r1", { status: "waiting", sessionId: "s1" }), run("r2", { status: "waiting", sessionId: "remote-s", machineId: "mini" }),
    run("r3", { trigger: "try", calls: ["jira_comment {\"issue\":\"PLAT-7\"}"] })];
  const html = render({ items: [item("a")], runs }, { sessions: [session("s1")] });
  const [local, remote, tried] = html.split("<li data-tone=").slice(1);
  assert.match(local, /^"running">[\s\S]*<span>Waits for you · Daily<\/span>[\s\S]*The run waits for you: answer it in its session, or take it over\.[\s\S]*>Take over</);
  assert.match(remote, /open its session on its machine to answer it\.[\s\S]*>Take over</);
  assert.doesNotMatch(tried, /Take over/);
  assert.match(tried, /class="automation-run-calls"><li title="jira_comment \{&quot;issue&quot;:&quot;PLAT-7&quot;\}">Recorded, not made: jira_comment/);
  for (const locale of locales) {
    const shown = render({ items: [item("a")], runs: [runs[0]] }, { sessions: [session("s1")], locale });
    assert.ok(shown.includes(translate(locale, "Take over")) && shown.includes(translate(locale, "Waits for you")), locale);
  }
});

test("what could not be read as an automation is listed with its file", () => {
  const html = render({ faults: [{ file: "/p/.alta/config.toml", projectId: "p", key: "broken", message: "An automation has a name." }, { file: "/home/config.toml", projectId: null, key: "", message: "The configuration file could not be read." }] });
  assert.match(html, /Not read as automations[\s\S]*<code>broken<\/code><span>An automation has a name\.<\/span><small title="\/p\/\.alta\/config\.toml">/);
  assert.match(html, /<code>…<\/code><span>The configuration file could not be read\.<\/span>/);
});

test("the card of the prompt of an automation names it and leads back to it, in every language", () => {
  for (const locale of locales) {
    const label = (name: string | null, summary: string | null, open = true) => renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
      createElement(AutomationOriginLabel, { name, summary, onOpen: open ? never : undefined })));
    const known = label("Nightly <review>", "Issue · #12 Crash");
    assert.ok(known.includes(`title="${translate(locale, "Open the automation")}">Nightly &lt;review&gt;</button> · Issue · #12 Crash`), known);
    assert.ok(!label("Nightly", null).includes(" · "), "Without the run, the automation alone is named.");
    // An automation that was deleted is said to be gone, and opens nothing.
    const gone = label(null, "Manual");
    assert.ok(gone.includes(translate(locale, "This automation no longer exists")) && !gone.includes("<button") && !gone.includes("Manual"), gone);
    // A window that owns no host names the automation without a way to it.
    assert.match(label("Nightly", null, false), /<strong>Nightly<\/strong>/);
    assert.doesNotMatch(label("Nightly", null, false), /<button/);
  }
});
