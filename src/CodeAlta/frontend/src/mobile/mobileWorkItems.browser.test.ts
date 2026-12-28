import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import type { Options, TimelineEvent } from "./contract";
import { fixtureMachines, session, workItem } from "./fixtureServer";
import { openPhone } from "./phoneBrowser";
import { testLimit } from "../testTime";

// Where the pictures of this test go, when a person wants to look at them.
const shots = process.env.CODEALTA_SHOTS ?? "";

const options: Options = {
  models: [{ provider: "codex", id: "gpt-6.1", name: "GPT-6.1", providerName: "Codex", efforts: ["low", "medium", "high"], defaultEffort: "medium" }],
  prompts: [{ id: "default", name: "Default", description: null }, { id: "plan", name: "Plan", description: null }],
  tiers: [{ tier: "standard", provider: "codex", model: "gpt-6.1", reasoning: "medium", error: null }],
  defaultTier: "standard", defaults: { provider: "codex", model: "gpt-6.1", reasoning: "medium", prompt: "default" }, permissionModes: {}, error: null,
};

const parser = "2026-11-08-fix-the-parser-p53b", provider = "2026-11-09-report-the-provider-error-q9rh", plan = "2026-11-20-speed-up-the-list";

test("the phone lists the work items of the computer, opens one from the list, from a task named in a message and from a link to its file, acts on it and starts it", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const now = new Date().toISOString();
  const events: TimelineEvent[] = [
    { seq: 1, at: now, kind: "user.message", text: "What is left?", activityId: null },
    { seq: 2, at: now, kind: "assistant.message", activityId: null,
      text: `I proposed \`q9rh\`, and the plan is [ready](.alta/plans/${plan}.md). Not a task: \`zzzz\`. The notes are in [notes](docs/notes.md). Another project has [its own](../other/.alta/plans/${plan}.md).` },
  ];
  const phone = await openPhone(server => {
    server.state.machines = fixtureMachines().filter(machine => machine.this);
    server.state.options = options;
    server.state.sessions = [session("s1", "Review the parser", "p1", 1), session("s2", "Site header", "p2", 3)];
    server.state.events.set("s1", events);
    server.state.linkedFiles.set("s1/2/docs/notes.md", "Notes of the parser.");
    server.state.linkedFiles.set(`s1/2/../other/.alta/plans/${plan}.md`, "The plan of the other project.");
    server.state.work = [
      workItem(parser, "Fix the parser", "p1", { tags: ["parser", "bug"], created: "2026-11-08" }),
      workItem(provider, "Report the provider error", "p1", { category: "gap", created: "2026-11-09" }),
      workItem("2026-10-01-tidy-the-header-k2m4", "Tidy the header", "p2", { category: "improvement", status: "later", stage: "later", created: "2026-10-01" }),
      workItem("2026-11-02-cache-the-tokens-w7c1", "Cache the tokens", "p1", { stage: "running", session: { id: "s1", title: "Review the parser" }, created: "2026-11-02" }),
      workItem(plan, "Speed up the list", "p1", { kind: "plan", created: "2026-11-20" }, "# Speed up the list\n\n- [ ] Measure\n- [ ] Cache"),
      workItem("2026-09-01-old-work-a1b2", "Old work", "p1", { status: "done", stage: "closed", created: "2026-09-01" }),
      workItem("2026-09-05-dismissed-work-d3e4", "Skipped work", "p1", { status: "dismissed", stage: "closed", created: "2026-09-05" }),
      workItem("2026-10-10-finished-plan", "Finished plan", "p1", { kind: "plan", status: "done", stage: "closed", created: "2026-10-10" }, "# Finished plan"),
      // A task of a project the phone does not see.
      workItem("2026-11-01-elsewhere-zz99", "Elsewhere", "hidden"),
    ];
  }, shots);
  const { server, evaluate, waitFor, click, texts, shot } = phone;
  const posts = (suffix: string) => server.requests.filter(request => request.method === "POST" && request.path.endsWith(suffix));
  const shownOf = (selector: string) => evaluate<boolean>(`(() => { const e = document.querySelector(${JSON.stringify(selector)}); return !!e && getComputedStyle(e).display !== "none"; })()`);
  const commands = () => texts("#work-item .work-actions > *");
  const itemTitle = (title: string) => `!document.getElementById("work-item").hidden && document.querySelector("#work-item .work-title")?.textContent === ${JSON.stringify(title)}`;
  try {
    await phone.signIn();

    // ---- Over the sessions of this computer, a link to its work items; the four stages with their counts at the top ----
    assert.equal(await shownOf("#work-link"), true);
    await click("#work-link");
    await waitFor(`location.hash === "#/work" && document.querySelectorAll("#work .work-row").length === 3`, "the inbox of work items");
    assert.equal(await evaluate(`document.getElementById("home").hidden`), true, "in place of the sessions");
    const stageTabs = () => evaluate<[string, string, string][]>(`[...document.querySelectorAll("#work .work-tab")].map(t => [t.firstChild.textContent, t.querySelector(".work-tab-count").textContent, t.getAttribute("aria-selected")])`);
    assert.deepEqual(await stageTabs(), [
      ["Inbox", "3", "true"], ["In progress", "1", "false"], ["Backlog", "1", "false"], ["Closed", "3", "false"],
    ], "all four stages with accurate counts, excluding hidden projects");
    assert.deepEqual(await texts("#work .work-row .title"), ["Speed up the list", "Report the provider error", "Fix the parser"]);
    assert.ok(!server.requests.some(request => request.path === "/api/work" && request.query.includes("status=closed")), "closed items are not read until Closed is opened");
    // What tells them apart: what each is, its short id, its project, its tags, and its status where the stage does not say it.
    assert.deepEqual(await texts(`#work .work-row[data-key$="${parser}"] .work-facts > *`), ["Problem", "p53b", "parser", "#parser", "#bug"]);
    assert.deepEqual(await texts(`#work .work-row[data-key$="${plan}"] .work-facts > *`), ["Plan", "Ready", "parser"]);
    assert.equal(await evaluate(`document.querySelector('#work .work-row[data-key$="${provider}"] .work-kind').dataset.tone`), "warning", "a gap is yellow");
    assert.equal(await evaluate(`document.querySelector("#bar").dataset.page`), "work");
    assert.equal(await evaluate(`document.getElementById("back").hidden || document.getElementById("filter").hidden || !document.getElementById("new").hidden`), false, "Back and the project filter, no New session");
    assert.ok(await evaluate<boolean>("document.documentElement.scrollWidth <= innerWidth"), "the list fits the phone");
    await shot("work-list.png");

    // ---- Switching between In progress, Backlog and Closed; Closed loads on demand and supports reading and reopening ----
    const openRequestsBefore = server.requests.filter(request => request.path === "/api/work").length;
    await click('#work .work-tab[data-stage="running"]');
    await waitFor(`document.querySelectorAll("#work .work-row").length === 1 && document.querySelector("#work .work-row .title").textContent === "Cache the tokens"`, "In progress stage");
    await click('#work .work-tab[data-stage="later"]');
    await waitFor(`document.querySelectorAll("#work .work-row").length === 1 && document.querySelector("#work .work-row .title").textContent === "Tidy the header"`, "Backlog stage");
    assert.equal(server.requests.filter(request => request.path === "/api/work").length, openRequestsBefore, "switching between open stages needs no extra request");

    await click('#work .work-tab[data-stage="closed"]');
    await waitFor(`document.querySelectorAll("#work .work-row").length === 3`, "Closed stage loaded");
    assert.deepEqual(await texts("#work .work-row .title"), ["Finished plan", "Skipped work", "Old work"], "newest closed items first");
    assert.deepEqual(await texts(`#work .work-row[data-key$="2026-10-10-finished-plan"] .work-facts > *`), ["Plan", "Done", "parser"]);
    assert.deepEqual(await texts(`#work .work-row[data-key$="2026-09-05-dismissed-work-d3e4"] .work-facts > *`), ["Problem", "Dismissed", "d3e4", "parser"]);
    assert.ok(server.requests.some(request => request.path === "/api/work" && request.query.includes("status=closed")), "Closed fetched with status=closed");

    // Reopening a closed task puts it back in Inbox and updates the counts.
    await click(`#work .work-row[data-key$="2026-09-01-old-work-a1b2"] .card-link`);
    await waitFor(itemTitle("Old work"), "the closed task");
    assert.deepEqual(await commands(), ["Back to Inbox"]);
    await click('#work-item .work-command[data-action="reopen"]');
    await waitFor(`document.querySelector("#work-item .work-status")?.textContent === "Inbox"`, "reopened closed task");
    assert.deepEqual(await commands(), ["Start", "Backlog", "Mark done", "Dismiss"]);
    await click("#back");
    await waitFor(`location.hash === "#/work" && document.querySelectorAll("#work .work-row").length === 2`, "Closed now has 2 items");
    assert.deepEqual(await stageTabs(), [
      ["Inbox", "4", "false"], ["In progress", "1", "false"], ["Backlog", "1", "false"], ["Closed", "2", "true"],
    ]);

    // Back to Inbox for the rest of the flow.
    await click('#work .work-tab[data-stage="todo"]');
    await waitFor(`document.querySelectorAll("#work .work-row").length === 4`, "Inbox shows the reopened task too");

    // ---- An item: what it is, its text, and what the desktop offers for it where it is ----
    await click(`#work .work-row[data-key$="${parser}"] .card-link`);
    await waitFor(itemTitle("Fix the parser"), "the task");
    assert.equal(await evaluate("location.hash"), `#/work/p1/task/${parser}`);
    assert.deepEqual(await texts("#work-item .work-item > .work-facts > *"), ["Problem", "Inbox", "p53b", "#parser", "#bug"]);
    assert.deepEqual(await texts("#work-item .work-text h2"), ["Why", "What to do"], "its Markdown, drawn");
    assert.deepEqual(await commands(), ["Start", "Backlog", "Mark done", "Dismiss"]);
    assert.ok(await evaluate<boolean>("document.documentElement.scrollWidth <= innerWidth"), "the item fits the phone");
    await shot("work-item.png");

    await click('#work-item .work-command[data-action="later"]');
    await waitFor(`document.querySelector("#work-item .work-status")?.textContent === "Backlog"`, "the task in the backlog");
    assert.deepEqual(posts("/act").at(-1)!.body, { action: "later" });
    assert.equal(posts("/act").at(-1)!.path, `/api/work/p1/task/${parser}/act`);
    assert.deepEqual(await commands(), ["Start", "Back to Inbox", "Mark done", "Dismiss"]);
    assert.match(await evaluate<string>(`document.getElementById("toast").textContent`), /Moved to the backlog: “Fix the parser”/u);

    // ---- What may delete the file asks again in its own button; the item gone, the list is back without it ----
    await click('#work-item .work-command[data-action="dismiss"]');
    await waitFor(`document.querySelector('#work-item .work-command[data-action="dismiss"]').textContent === "Dismiss?"`, "the question in the button");
    assert.equal(posts("/act").length, 2, "one tap dismisses nothing");
    await click('#work-item .work-command[data-action="dismiss"]');
    await waitFor(`location.hash === "#/work" && document.querySelectorAll("#work .work-row").length === 3`, "the list without the dismissed task");
    assert.deepEqual(posts("/act").at(-1)!.body, { action: "dismiss" });
    assert.ok(!server.state.work.some(entry => entry.item.id === parser));

    // ---- A task a message names in code is a chip that opens it; Back returns to the session ----
    await click("#back");
    await waitFor(`location.hash === "#/" && !document.getElementById("home").hidden`, "the sessions");
    await click('#sessions .row[data-id="s1"] .card-link');
    await waitFor(`document.querySelector("#timeline code[data-task-ref]")`, "the task named in the answer, as a chip");
    assert.deepEqual(await evaluate(`[...document.querySelectorAll("#timeline code")].map(code => [code.textContent, code.getAttribute("data-task-ref"), code.getAttribute("role")])`),
      [["q9rh", provider, "link"], ["zzzz", null, null]], "only the code that names a task of the project");
    assert.equal(await evaluate(`document.querySelector("#timeline code[data-task-ref]").getAttribute("aria-label")`), "Gap Report the provider error: Inbox");
    // Both colours as the browser computes them, whatever the way each is written.
    assert.equal(await evaluate(`(() => {
      const probe = document.createElement("span");
      document.body.append(probe);
      const computed = color => { probe.style.color = color; return getComputedStyle(probe).color; };
      const same = computed(getComputedStyle(document.querySelector("#timeline code[data-task-ref]")).getPropertyValue("--tone")) === computed("var(--yellow)") && computed("var(--yellow)") !== computed("var(--accent)");
      probe.remove();
      return same;
    })()`), true, "in the colour of a gap");
    await shot("work-chip.png");
    await click("#timeline code[data-task-ref]");
    await waitFor(itemTitle("Report the provider error"), "the task the answer names");
    assert.equal(await evaluate(`document.getElementById("back").getAttribute("aria-label")`), "Back");
    await click("#back");
    await waitFor(`location.hash === "#/session/s1" && !document.getElementById("detail").hidden && document.querySelector('#timeline a[href$="notes.md"]')`, "the session again");
    assert.ok(await evaluate<boolean>(`!!document.querySelector("#timeline code[data-task-ref]")`), "the chip is there at once: the tasks of the project were read");

    // ---- A link to the file of a plan opens the plan; a link to another file still opens the file ----
    await click('#timeline a[href$="notes.md"]');
    await waitFor(`document.querySelector(".output-viewer")?.textContent.includes("Notes of the parser.")`, "the file of the other link");
    await evaluate("history.back()");
    await waitFor(`!document.querySelector(".output-viewer") || document.querySelector(".output-viewer").hidden`, "the file closed");
    // A plan of the same name in another folder is not the plan of this project: its file opens, and nothing can be done to it.
    await click(`#timeline a[href^="../other/"]`);
    await waitFor(`document.querySelector(".output-viewer")?.textContent.includes("The plan of the other project.")`, "the file of the other project");
    assert.equal(await evaluate("location.hash"), "#/session/s1");
    assert.ok(!server.requests.some(request => request.path.startsWith("/api/work/") && request.method === "GET" && request.path.endsWith(plan)), "the plan of this project was not asked for");
    await evaluate("history.back()");
    await waitFor(`!document.querySelector(".output-viewer") || document.querySelector(".output-viewer").hidden`, "the file closed");
    await click(`#timeline a[href="${`.alta/plans/${plan}.md`}"]`);
    await waitFor(itemTitle("Speed up the list"), "the plan the answer links");
    assert.equal(await evaluate("location.hash"), `#/work/p1/plan/${plan}`);
    assert.deepEqual(await texts("#work-item .work-item > .work-facts > *"), ["Plan", "Ready"]);
    assert.deepEqual(await commands(), ["Start", "Mark done"]);
    assert.equal(await evaluate(`document.querySelectorAll("#work-item .work-text .markdown-task").length`), 2, "its checklist");

    // ---- Start: the new-session form with the item in place of the prompt, in its project, with the model the phone chooses ----
    await click("#work-item .work-start");
    await waitFor(`location.hash.endsWith("/start") && !document.getElementById("create").hidden && document.getElementById("new-model-name").textContent !== ""`, "the form that starts the plan");
    assert.deepEqual(await texts("#new-work > *"), ["Plan", "Speed up the list"]);
    assert.deepEqual([await shownOf("#new-text"), await shownOf("#new-attach"), await shownOf("#new-work")], [false, false, true], "the item, in place of a prompt and its files");
    assert.deepEqual(await evaluate(`[document.getElementById("new-project").value, document.getElementById("new-project").disabled, document.getElementById("new-project").options.length]`), ["p1", true, 1]);
    assert.match(await evaluate<string>(`document.getElementById("new-model-name").textContent`), /Standard/u, "the choice of a new session");
    await shot("work-start.png");
    server.state.workStartError = "No model provider is enabled.";
    await click("#new-start");
    await waitFor(`document.getElementById("new-note").textContent.includes("Not started: No model provider is enabled.")`, "why it did not start");
    await evaluate(`document.getElementById("new-worktree").checked = true`);
    await click("#new-start");
    await waitFor(`location.hash === "#/session/new1"`, "the session that carries the plan out");
    const started = posts("/start").at(-1)!;
    assert.equal(started.path, `/api/work/p1/plan/${plan}/start`);
    assert.deepEqual(started.body, { worktree: true, prompt: "default", tier: "standard" });
    assert.ok(started.requestId, "a command of its own: a request made again starts nothing twice");
    assert.equal(posts("/api/sessions").length, 0, "no session of the form itself");

    // ---- The plan is in progress now: its session opens from it, and it is not started again ----
    await evaluate(`location.hash = "#/work/p1/plan/${plan}"`);
    await waitFor(`${itemTitle("Speed up the list")} && document.querySelector("#work-item .work-status").textContent === "In progress"`, "the plan in progress");
    assert.deepEqual(await commands(), ["Mark done"]);
    assert.equal(await evaluate(`document.querySelector("#work-item .work-session").getAttribute("href")`), "#/session/new1");
    await click("#back");
    await waitFor(`location.hash === "#/session/new1"`, "the session the item was opened from");

    // ---- A work item the phone may not see is not found, and says so; Back from an item opened by its address is the list ----
    await click("#back");
    await waitFor(`location.hash === "#/" && !document.getElementById("home").hidden`, "the sessions");
    await evaluate(`location.hash = "#/work/hidden/task/2026-11-01-elsewhere-zz99"`);
    await waitFor(`document.querySelector("#work-item .work-note").textContent.includes("Not read: Unknown work item.")`, "an item of a project the phone does not see");
    assert.equal(await shownOf("#work-item .work-item"), false);
    await click("#back");
    await waitFor(`location.hash === "#/work" && document.querySelectorAll("#work .work-row").length === 2`, "the list of work items (Inbox now has 2 after plan started)");

    // ---- A list that holds only a part of the work items says so ----
    server.state.workTruncated = true;
    await click("#refresh");
    await waitFor(`document.querySelector("#work .work-note").textContent.startsWith("Only the first 5 work items are listed")`, "that the list is cut");
    assert.deepEqual(phone.failures, []);
  } finally { await phone.close(); }
});

test("all four work item stages stay visible with 0 counts, show empty states, and remember the last stage across reloads", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const phone = await openPhone(server => {
    server.state.machines = fixtureMachines().filter(machine => machine.this);
    server.state.options = options;
    server.state.sessions = [session("s1", "Review the parser", "p1", 1)];
    // Only Inbox has an item; In progress, Backlog and Closed are all empty (0).
    server.state.work = [
      workItem(parser, "Fix the parser", "p1", { created: "2026-11-08" }),
    ];
  }, shots);
  const { server, evaluate, waitFor, click, command } = phone;
  const stageTabs = () => evaluate<[string, string, string][]>(`[...document.querySelectorAll("#work .work-tab")].map(t => [t.firstChild.textContent, t.querySelector(".work-tab-count").textContent, t.getAttribute("aria-selected")])`);
  try {
    await phone.signIn();
    await click("#work-link");
    await waitFor(`location.hash === "#/work" && document.querySelectorAll("#work .work-row").length === 1`, "Inbox with one item");
    assert.deepEqual(await stageTabs(), [
      ["Inbox", "1", "true"], ["In progress", "0", "false"], ["Backlog", "0", "false"], ["Closed", "0", "false"],
    ], "every stage stays visible even when its count is 0");

    // Empty stages show a clear message instead of disappearing.
    await click('#work .work-tab[data-stage="running"]');
    await waitFor(`document.querySelector("#work .work-empty")?.textContent === "Nothing is in progress."`, "empty In progress message");
    await click('#work .work-tab[data-stage="later"]');
    await waitFor(`document.querySelector("#work .work-empty")?.textContent === "Nothing is set aside for later."`, "empty Backlog message");
    await click('#work .work-tab[data-stage="closed"]');
    await waitFor(`document.querySelector("#work .work-empty")?.textContent.includes("Nothing here.")`, "empty Closed message");

    // Add a done plan and reload: the phone remembers Closed, opens directly on it, and still shows accurate counts for all 4 stages.
    server.state.work.push(workItem("2026-11-25-done-plan", "Done plan", "p1", { kind: "plan", status: "done", stage: "closed", created: "2026-11-25" }, "# Done plan"));
    await command("Page.reload");
    await waitFor(`location.hash === "#/work" && document.querySelectorAll("#work .work-row").length === 1 && document.querySelector("#work .work-row .title").textContent === "Done plan"`, "remembered Closed stage after reload");
    assert.deepEqual(await stageTabs(), [
      ["Inbox", "1", "false"], ["In progress", "0", "false"], ["Backlog", "0", "false"], ["Closed", "1", "true"],
    ]);
    assert.ok(await evaluate<boolean>("document.documentElement.scrollWidth <= innerWidth"), "fits the phone");
    assert.deepEqual(phone.failures, []);
  } finally { await phone.close(); }
});

test("a computer that serves no work items, such as a node, shows none of them on the phone", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const now = new Date().toISOString();
  const phone = await openPhone(server => {
    // This computer alone, saying what it offers: what a node offers, without the work items.
    server.state.machines = [{ id: "local", deviceId: "device-local", name: "NODE", this: true, state: "online", path: null, lastSeen: null, can: { view: true, drive: true, start: true },
      features: ["sessions.read", "provider", "archive", "jobs", "jobs.stop", "permissions"], waiting: 0 }];
    server.state.sessions = [session("s1", "Review the parser", "p1", 1)];
    server.state.events.set("s1", [{ seq: 1, at: now, kind: "assistant.message", activityId: null, text: `I proposed \`q9rh\`, and the plan is [ready](.alta/plans/${plan}.md).` }]);
    server.state.linkedFiles.set(`s1/1/.alta/plans/${plan}.md`, "# Speed up the list");
    server.state.work = [workItem(provider, "Report the provider error", "p1"), workItem(plan, "Speed up the list", "p1", { kind: "plan" })];
  }, shots);
  const { server, evaluate, waitFor, click } = phone;
  try {
    await phone.signIn();
    assert.equal(await evaluate(`document.getElementById("work-link").hidden`), true, "no link to the work items");
    // Their address shows the sessions, and asks the computer nothing.
    await evaluate(`location.hash = "#/work"`);
    await waitFor(`!document.getElementById("home").hidden && document.getElementById("work").hidden`, "the sessions");
    // In a session, a task named in code stays code, and a link to the file of a plan is a link to a file, which a node does not hand over.
    await click('#sessions .row[data-id="s1"] .card-link');
    await waitFor(`document.querySelector('#timeline a[href$=".md"]')`, "the answer");
    await click('#timeline a[href$=".md"]');
    await waitFor(`!document.getElementById("toast").hidden && document.getElementById("toast").textContent.includes("does not hand over the files")`, "what a link to a file says on a node");
    assert.equal(await evaluate("location.hash"), "#/session/s1");
    assert.equal(await evaluate(`document.querySelectorAll("#timeline code[data-task-ref]").length`), 0);
    assert.deepEqual(server.requests.filter(request => request.path.startsWith("/api/work")), []);
    assert.deepEqual(phone.failures, []);
  } finally { await phone.close(); }
});
