import assert from "node:assert/strict";
import test from "node:test";
import { memoryStore } from "./api";
import type { WorkItem } from "./contract";
import { linksProjectItem, parseWorkHash, plansFolderOfItems, readWorkStage, workCommands, workDay, workDoneText, workHash, workItemLink, workKindLabel, workStageCounts, workStageEmptyText, workStageItems, workStageKey, workStageLabel, workStages, workStartHash, workStartable, workStatusLabel, workStatusTone } from "./workItems";

const item = (id: string, extra: Partial<WorkItem> = {}): WorkItem => ({
  projectId: "p1", project: "parser", kind: "task", id, shortId: id.slice(-4), title: `Title of ${id}`, summary: null, category: "problem", status: "pending", statusText: null,
  stage: "todo", tags: [], created: "2026-11-08", file: `.alta/tasks/${id}.md`, session: null, ...extra,
});

test("an address of the work items names their list, an item or the form that starts it, with ids of any characters", () => {
  assert.deepEqual(parseWorkHash("#/work"), { page: "list" });
  const plan = { projectId: "p 1/x", kind: "plan" as const, id: "2026-11-08 plan#1" };
  assert.deepEqual(parseWorkHash(workHash(plan)), { page: "item", ...plan });
  assert.deepEqual(parseWorkHash(workStartHash(plan)), { page: "start", ...plan });
  for (const hash of ["#/", "#/session/s1", "#/work/", "#/work/p1/issue/x", "#/work/p1/task", "#/work/p1/task/x/y", "#/work/p1/task/%E0%A4%A"]) assert.equal(parseWorkHash(hash), null, hash);
});

test("an item says what it is and where it is as the desktop says it", () => {
  assert.equal(workKindLabel(item("a")), "Problem");
  assert.equal(workKindLabel(item("a", { category: "gap" })), "Gap");
  assert.equal(workKindLabel(item("a", { category: null })), "Improvement");
  assert.equal(workKindLabel(item("a", { kind: "plan", category: null })), "Plan");
  assert.deepEqual([workStatusLabel(item("a")), workStatusTone(item("a"))], ["Inbox", "warning"]);
  assert.deepEqual([workStatusLabel(item("a", { stage: "running" })), workStatusTone(item("a", { stage: "running" }))], ["In progress", "primary"]);
  assert.equal(workStatusLabel(item("a", { status: "later", stage: "later" })), "Backlog");
  assert.equal(workStatusLabel(item("a", { status: "dismissed", stage: "closed" })), "Dismissed");
  const plan = (status: string, stage: WorkItem["stage"] = "todo") => item("p", { kind: "plan", status, stage });
  assert.deepEqual(["draft", "approved", "blocked"].map(status => workStatusLabel(plan(status))), ["Draft", "Ready", "Blocked"]);
  assert.deepEqual([workStatusLabel(plan("done", "closed")), workStatusTone(plan("done", "closed"))], ["Done", "success"]);
  assert.equal(workStatusTone(plan("blocked")), "danger");
  // A plan whose file says it is in progress is, whoever carries it out.
  assert.equal(workStatusLabel(plan("in-progress", "running")), "In progress");
});

test("each stage filters and orders its items newest first, reports counts, and remembers the last chosen stage", () => {
  const all = [
    item("old", { created: "2026-10-01" }), item("b", { created: "2026-11-08", title: "B" }), item("a", { created: "2026-11-08", title: "A" }), item("undated", { created: null }),
    item("set-aside", { status: "later", stage: "later" }), item("doing", { stage: "running" }), item("plan", { kind: "plan", status: "approved", created: "2026-11-09" }),
    item("closed-old", { status: "done", stage: "closed", created: "2026-09-01" }), item("closed-new", { kind: "plan", status: "done", stage: "closed", created: "2026-11-10" }),
  ];
  assert.deepEqual(workStages.map(workStageLabel), ["Inbox", "In progress", "Backlog", "Closed"]);
  assert.deepEqual(workStageItems(all, "todo").map(entry => entry.id), ["plan", "a", "b", "old", "undated"]);
  assert.deepEqual(workStageItems(all, "running").map(entry => entry.id), ["doing"]);
  assert.deepEqual(workStageItems(all, "later").map(entry => entry.id), ["set-aside"]);
  assert.deepEqual(workStageItems(all, "closed").map(entry => entry.id), ["closed-new", "closed-old"]);
  assert.deepEqual(workStageItems([], "todo"), []);
  assert.deepEqual(workStageCounts(all), { todo: 5, running: 1, later: 1, closed: 2 }, "counted from items when server omits counts");
  assert.deepEqual(workStageCounts([], { todo: 3, running: 0, later: 1, closed: 4 }), { todo: 3, running: 0, later: 1, closed: 4 }, "prefers server counts");
  for (const stage of workStages) assert.ok(workStageEmptyText(stage).length > 0, stage);
  assert.equal(readWorkStage(memoryStore()), "todo");
  assert.equal(readWorkStage(memoryStore({ [workStageKey]: "closed" })), "closed");
  assert.equal(readWorkStage(memoryStore({ [workStageKey]: "later" })), "later");
  assert.equal(readWorkStage(memoryStore({ [workStageKey]: "unknown" })), "todo");
});

test("an item offers what the desktop offers where it is, and asks again before what may delete its file", () => {
  const commands = (entry: WorkItem) => workCommands(entry).map(command => `${command.action}${command.confirm ? "?" : ""}`);
  assert.deepEqual(commands(item("a")), ["later", "complete?", "dismiss?"]);
  assert.deepEqual(commands(item("a", { status: "later", stage: "later" })), ["reopen", "complete?", "dismiss?"]);
  assert.deepEqual(commands(item("a", { stage: "running" })), ["complete?"]);
  assert.deepEqual(commands(item("a", { status: "done", stage: "closed" })), ["reopen"]);
  assert.deepEqual(commands(item("p", { kind: "plan", status: "draft" })), ["ready", "complete?"]);
  assert.deepEqual(commands(item("p", { kind: "plan", status: "approved" })), ["complete?"]);
  assert.deepEqual(commands(item("p", { kind: "plan", status: "done", stage: "closed" })), ["reopen"]);
  assert.deepEqual([item("a"), item("a", { stage: "later" }), item("a", { stage: "running" }), item("a", { stage: "closed" })].map(workStartable), [true, true, false, false]);
  assert.equal(workDoneText("dismiss", item("a", { title: "Fix the parser" })), "Dismissed: “Fix the parser”");
  assert.equal(workDoneText("reopen", item("p", { kind: "plan", title: "x".repeat(60) })), `Reopened: “${"x".repeat(39)}…”`);
});

test("a link to the file of a task or a plan names it and the folder it is in", () => {
  assert.deepEqual(workItemLink(".alta/tasks/2026-11-08-fix-the-parser-p53b.md"), { kind: "task", id: "2026-11-08-fix-the-parser-p53b", folder: "" });
  assert.deepEqual(workItemLink("./.alta/plans/x.md"), { kind: "plan", id: "x", folder: "" });
  assert.deepEqual(workItemLink("C:\\code\\parser\\.alta\\plans\\2026-10-07-task-cards.md#L12"), { kind: "plan", id: "2026-10-07-task-cards", folder: "C:\\code\\parser" });
  assert.deepEqual(workItemLink("/home/me/parser/.alta/plans/a%20plan.md:40"), { kind: "plan", id: "a plan", folder: "/home/me/parser" });
  assert.deepEqual(workItemLink("../other/.alta/tasks/x.md"), { kind: "task", id: "x", folder: "../other" });
  assert.deepEqual(workItemLink("docs/plans/2026-12-10-custom.md", "docs/plans"), { kind: "plan", id: "2026-12-10-custom", folder: "" });
  assert.deepEqual(workItemLink("C:\\code\\parser\\docs\\plans\\2026-12-10-custom.md#L4", "docs/plans"), { kind: "plan", id: "2026-12-10-custom", folder: "C:\\code\\parser" });
  assert.equal(workItemLink(".alta/plans/2026-12-10-old.md", "docs/plans"), null);
  assert.equal(plansFolderOfItems([{ kind: "plan", file: "docs/plans/2026-12-10-custom.md" }]), "docs/plans");
  assert.equal(plansFolderOfItems([{ kind: "task", file: ".alta/tasks/t.md" }]), ".alta/plans");
  for (const href of [null, "", "readme.md", ".alta/tasks/", ".alta/tasks/x.txt", ".alta/tasks/sub/x.md", "alta/tasks/x.md", "https://example.org/.alta/issues/x.md",
    // Where cases tell folders apart, these are other files.
    ".ALTA/tasks/x.md", ".alta/Plans/x.md", ".alta/tasks/x.MD"]) assert.equal(workItemLink(href), null, String(href));
});

test("only a file in the folder of the project is the item of the project: one of a worktree or of another project is the file it is", () => {
  const link = (href: string) => workItemLink(href)!;
  // A path relative to the session: the folder of the project, unless the session works in a worktree.
  assert.equal(linksProjectItem(link(".alta/plans/x.md"), { worktree: null }, "C:\\code\\parser"), true);
  assert.equal(linksProjectItem(link(".alta/plans/x.md"), {}, null), true);
  assert.equal(linksProjectItem(link(".alta/plans/x.md"), { worktree: "rosy-kingfisher" }, "C:\\code\\parser"), false);
  // A whole path: the folder of the project itself, however its separators are written. Another case may be another folder.
  assert.equal(linksProjectItem(link("C:/code/parser/.alta/tasks/x.md"), { worktree: "rosy-kingfisher" }, "C:\\code\\parser\\"), true);
  assert.equal(linksProjectItem(link("c:/code/Parser/.alta/tasks/x.md"), {}, "C:\\code\\parser"), false);
  assert.equal(linksProjectItem(link("/home/me/parser/.alta/tasks/x.md"), {}, "/home/me/parser"), true);
  assert.equal(linksProjectItem(link("/home/me/Parser/.alta/tasks/x.md"), {}, "/home/me/parser"), false);
  // The same id in another project, in a worktree, or when the folder of the project is not known.
  assert.equal(linksProjectItem(link("C:\\code\\other\\.alta\\plans\\x.md"), {}, "C:\\code\\parser"), false);
  assert.equal(linksProjectItem(link("../other/.alta/plans/x.md"), {}, "C:\\code\\parser"), false);
  assert.equal(linksProjectItem(link("C:\\worktrees\\parser\\a\\.alta\\plans\\x.md"), { worktree: "a" }, "C:\\code\\parser"), false);
  assert.equal(linksProjectItem(link("C:\\code\\parser\\.alta\\plans\\x.md"), {}, null), false);
});

test("a card says the day an item was created, with the year when it is another one", () => {
  const now = new Date(2026, 11, 5);
  assert.equal(workDay("2026-11-08", now, "en-US"), "Nov 8");
  assert.equal(workDay("2025-11-08", now, "en-US"), "Nov 8, 2025");
  assert.equal(workDay(null, now, "en-US"), null);
  assert.equal(workDay("soon", now, "en-US"), null);
});
