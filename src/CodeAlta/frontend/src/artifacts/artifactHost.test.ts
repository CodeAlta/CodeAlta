import assert from "node:assert/strict";
import test from "node:test";
import { createArtifactsHost, isOfView, targetOfView, type ArtifactsApi, type ArtifactViewOpened } from "./artifactHost";

// The requests a test does not look at answer that the host is not there.
const silent = { status: "unavailable" };
const others: Pick<ArtifactsApi, "context" | "formats" | "export" | "push" | "revisions" | "exportDecide" | "saveTweaks" | "operate" | "invoke" | "download" | "capture" | "picture" | "comments" | "comment" | "reply" | "editComment" | "deleteComment" | "resolve" | "sendReview" | "fontCatalog" | "fontPreview" | "installFont"> = {
  saveTweaks: async () => silent, operate: async () => silent, invoke: async () => silent, download: async () => silent, capture: async () => silent, picture: async () => silent, formats: async () => silent, export: async () => silent, push: async () => silent, revisions: async () => silent, exportDecide: async () => silent, context: async () => silent, comments: async () => silent, comment: async () => silent, reply: async () => silent, editComment: async () => silent, deleteComment: async () => silent, resolve: async () => silent, sendReview: async () => silent, fontCatalog: async () => silent, fontPreview: async () => silent, installFont: async () => silent,
};

const opened = (token: string): ArtifactViewOpened => ({
  token, url: `artifact://origin/v/${token}/index.html`, prefix: `artifact://origin/v/${token}/`, folder: "/projects/contoso/artifacts/report",
  title: "Report", typeId: "page", revision: "r1", trust: "project", hasCode: false, network: [], stamp: "s1",
});

test("a view of an artifact opens for a folder, and what does not open says why", async () => {
  const requests: unknown[] = [];
  const api: ArtifactsApi = {
    ...others,
    open: async request => { requests.push(request); return request.folder.endsWith("report") ? { status: "ok", view: opened("a") } : { status: "not_found", view: null }; },
    reload: async () => ({ status: "closed" }),
    close: async () => undefined,
    stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
  };
  const host = createArtifactsHost(api, "epoch-1");

  assert.deepEqual(await host.open("/projects/contoso/artifacts/report"), { view: opened("a") });
  assert.deepEqual(await host.open("/projects/contoso/artifacts/none"), { error: "not_found" });
  assert.deepEqual(requests, [
    { expectedEpoch: "epoch-1", folder: "/projects/contoso/artifacts/report", space: null },
    { expectedEpoch: "epoch-1", folder: "/projects/contoso/artifacts/none", space: null },
  ]);
  // The window says the space it shows, as it is when the view is opened: also for a view that is opened again.
  let shown = "work";
  const inSpace = createArtifactsHost(api, "epoch-1", () => shown);
  await inSpace.open("/projects/contoso/artifacts/report");
  shown = "personal";
  await inSpace.reload(opened("a"));
  assert.deepEqual(requests.slice(2), [
    { expectedEpoch: "epoch-1", folder: "/projects/contoso/artifacts/report", space: "work" },
    { expectedEpoch: "epoch-1", folder: "/projects/contoso/artifacts/report", space: "personal" },
  ]);
});

test("a reload gives the view of an artifact a new token, and opens from the folder a view the host no longer has", async () => {
  const calls: string[] = [];
  let known = true;
  const api: ArtifactsApi = {
    ...others,
    open: async request => { calls.push(`open ${request.folder}`); return { status: "ok", view: opened("c") }; },
    reload: async request => { calls.push(`reload ${request.token}`); return known ? { status: "ok", view: opened("b") } : { status: "closed" }; },
    close: async request => { calls.push(`close ${request.token}`); throw new Error("the host is gone"); },
    stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
  };
  const host = createArtifactsHost(api, "epoch-1");

  assert.deepEqual(await host.reload(opened("a")), { view: opened("b") });
  known = false;
  assert.deepEqual(await host.reload(opened("b")), { view: opened("c") });
  // A close that fails is nothing to tell: the view is gone with its host.
  host.close("c");
  await Promise.resolve();
  assert.deepEqual(calls, ["reload a", "reload b", "open /projects/contoso/artifacts/report", "close c"]);
});

test("the files of a view changed when their stamp is another one, and a host that cannot say says nothing", async () => {
  let reply: { status: string; stamp?: string | null } | Error = { status: "ok", stamp: "s1" };
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined,
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
    stamp: async request => { assert.deepEqual(request, { expectedEpoch: "epoch-1", token: "a" }); if (reply instanceof Error) throw reply; return reply; },
  };
  const host = createArtifactsHost(api, "epoch-1");

  assert.equal(await host.changed(opened("a")), false);
  reply = { status: "ok", stamp: "s2" };
  assert.equal(await host.changed(opened("a")), true);
  for (const unknown of [{ status: "failed", stamp: null }, { status: "ok" }, { status: "stale_epoch" }, new Error("the host is gone")]) {
    reply = unknown;
    assert.equal(await host.changed(opened("a")), false);
  }
  // A view the host closed (what its artifact is trusted with changed) no longer shows what it opened with.
  reply = { status: "closed" };
  assert.equal(await host.changed(opened("a")), true);
});

test("a trust is asked for the hash the view showed, and only a confirmation of the person is one", async () => {
  const requests: unknown[] = [];
  let status: string | Error = "trusted";
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    browse: async () => ({ status: "unavailable" }),
    trust: async request => { requests.push(request); if (status instanceof Error) throw status; return { status }; },
    revoke: async request => { requests.push(request); if (status instanceof Error) throw status; return { status }; },
  };
  const host = createArtifactsHost(api, "epoch-1");
  const asking = { ...opened("a"), trust: "untrusted", asks: { hash: "h1", canBeTrusted: true, pluginFiles: ["plugin/plugin.cs"], packages: [], network: [], downloads: false, sessions: false, problems: [] } };

  assert.equal(await host.trust(asking), "trusted");
  assert.deepEqual(requests, [{ expectedEpoch: "epoch-1", token: "a", hash: "h1" }]);
  for (const [given, answer] of [["declined", "declined"], ["unavailable", "unavailable"], ["changed", "changed"], ["refused", "failed"], ["closed", "failed"], ["stale_epoch", "failed"]] as const) {
    status = given;
    assert.equal(await host.trust(asking), answer, given);
  }
  status = new Error("the host is gone");
  assert.equal(await host.trust(asking), "failed");
  // A view that asks for nothing has nothing to trust: the host is not even asked.
  const before = requests.length;
  assert.equal(await host.trust(opened("b")), "failed");
  assert.equal(requests.length, before);

  status = "ok";
  assert.equal(await host.revoke(asking), true);
  assert.deepEqual(requests.at(-1), { expectedEpoch: "epoch-1", token: "a" });
  status = "none";
  assert.equal(await host.revoke(asking), true);
  status = "failed";
  assert.equal(await host.revoke(asking), false);
  status = new Error("the host is gone");
  assert.equal(await host.revoke(asking), false);
});

test("the address of an artifact in the browser is one of this computer, as the host serves it, or none", async () => {
  let reply: { status: string; url?: string | null } | Error = { status: "ok", url: "http://127.0.0.1:54961/a/20ca62d1670c68cb711d4df41abb3e9e/" };
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }),
    browse: async request => { assert.deepEqual(request, { expectedEpoch: "epoch-1", token: "a" }); if (reply instanceof Error) throw reply; return reply; },
  };
  const host = createArtifactsHost(api, "epoch-1");

  assert.deepEqual(await host.browse(opened("a")), { url: "http://127.0.0.1:54961/a/20ca62d1670c68cb711d4df41abb3e9e/" });
  for (const other of [{ status: "unavailable" }, { status: "closed", url: null }, { status: "ok" }, { status: "ok", url: "https://example.com/a/20ca62d1670c68cb711d4df41abb3e9e/" },
    { status: "ok", url: "http://localhost:54961/a/20ca62d1670c68cb711d4df41abb3e9e/" }, { status: "ok", url: "http://127.0.0.1:54961/a/20ca62d1670c68cb711d4df41abb3e9e/page/../../x" },
    { status: "ok", url: "file:///etc/hosts" }, new Error("the host is gone")]) {
    reply = other;
    // Why there is no address: what the host said, or that what it gave is no address to open.
    const expected = other instanceof Error || other.status === "ok" ? "failed" : other.status;
    assert.deepEqual(await host.browse(opened("a")), { error: expected });
  }
  reply = { status: "from_outside", url: null };
  assert.deepEqual(await host.browse(opened("a")), { error: "from_outside" });
});

test("a frame of an artifact shows only the documents under the prefix of its view", () => {
  const view = opened("a");
  assert.equal(isOfView(view, view.url), true);
  assert.equal(isOfView(view, view.prefix + "pages/two.html#part"), true);
  for (const url of [
    "artifact://origin/v/b/index.html", "artifact://other/v/a/index.html", "https://example.com/", view.prefix + "../b/index.html",
    "artifact://user@origin/v/a/index.html", "not a url",
  ]) assert.equal(isOfView(view, url), false, url);
});

test("the person comments an artifact, answers and resolves its threads, and sends what is open to a session", async () => {
  const requests: unknown[] = [];
  const thread = { id: "t1", status: "open", kind: "element", page: "index.html", selector: "main > h1", text: "Start", stamp: "s-t1",
    comments: [{ id: "c1", author: "user", authorKind: "user", createdAt: "2026-11-27T08:00:00Z", body: "Too long." }] };
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "ok", view: opened("a") }), reload: async () => ({ status: "closed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
    comments: async request => { requests.push(["comments", request]); return { status: "ok", threads: [thread] }; },
    comment: async request => { requests.push(["comment", request]); return request.body ? { status: "ok", threads: [thread] } : { status: "invalid" }; },
    reply: async request => { requests.push(["reply", request]); return { status: "read_only" }; },
    editComment: async request => { requests.push(["editComment", request]); return request.body ? { status: "ok", threads: [thread] } : { status: "invalid" }; },
    deleteComment: async request => { requests.push(["deleteComment", request]); return request.thread === "t1" ? { status: "ok", threads: [] } : { status: "not_found" }; },
    resolve: async request => { requests.push(["resolve", request]); throw new Error("the host is gone"); },
    sendReview: async request => { requests.push(["sendReview", request]); return request.sessionId === "s1" ? { status: "ok", threads: 2 } : { status: "send_failed", threads: 0 }; },
  };
  const host = createArtifactsHost(api, "e1");
  const view = opened("a");

  assert.deepEqual(await host.comments(view), { threads: [thread] });
  // An element the page described, and the artifact as a whole: what is empty is not sent as a value.
  assert.deepEqual(await host.comment(view, { page: "index.html", selector: "main > h1", text: "", rect: { x: 1, y: 2, width: 3, height: 4 } }, "Too long."), { threads: [thread] });
  assert.deepEqual(await host.comment(view, null, "A summary."), { threads: [thread] });
  assert.deepEqual(requests.slice(1), [
    ["comment", { expectedEpoch: "e1", token: "a", page: "index.html", selector: "main > h1", text: null, rect: { x: 1, y: 2, width: 3, height: 4 }, body: "Too long.", picture: null, typeAnchor: null }],
    ["comment", { expectedEpoch: "e1", token: "a", page: null, selector: null, text: null, rect: null, body: "A summary.", picture: null, typeAnchor: null }],
  ]);
  // What the host refuses says why, and a host that does not answer is a failure, not an exception.
  assert.deepEqual(await host.comment(view, null, ""), { error: "invalid" });
  assert.deepEqual(await host.reply(view, "t1", "Shorter."), { error: "read_only" });
  assert.deepEqual(await host.editComment(view, "t1", "c1", "Much shorter."), { threads: [thread] });
  assert.deepEqual(requests.at(-1), ["editComment", { expectedEpoch: "e1", token: "a", thread: "t1", comment: "c1", body: "Much shorter." }]);
  assert.deepEqual(await host.editComment(view, "t1", "c1", ""), { error: "invalid" });
  assert.deepEqual(await host.deleteComment(view, "t1"), { threads: [] });
  assert.deepEqual(requests.at(-1), ["deleteComment", { expectedEpoch: "e1", token: "a", thread: "t1", comment: null }]);
  assert.deepEqual(await host.deleteComment(view, "t1", "c1"), { threads: [] });
  assert.deepEqual(requests.at(-1), ["deleteComment", { expectedEpoch: "e1", token: "a", thread: "t1", comment: "c1" }]);
  assert.deepEqual(await host.deleteComment(view, "none"), { error: "not_found" });
  assert.deepEqual(await host.resolve(view, "t1"), { error: "failed" });
  // What is sent is what was shown: the open threads, each with the stamp it was read with. One that is not open, or
  // that the host gave no stamp for, is not sent, and nothing is asked of the host when none is left.
  const shown = [thread, { ...thread, id: "t2", status: "resolved", stamp: "s-t2" }, { ...thread, id: "t3", stamp: null }];
  assert.deepEqual(await host.sendReview(view, "s1", shown), { sent: 2 });
  assert.deepEqual(requests.at(-1), ["sendReview", { expectedEpoch: "e1", token: "a", sessionId: "s1", threads: [{ id: "t1", stamp: "s-t1" }] }]);
  assert.deepEqual(await host.sendReview(view, "s2", shown), { sent: 0, error: "send_failed" });
  const asked = requests.length;
  assert.deepEqual(await host.sendReview(view, "s1", shown.slice(1)), { sent: 0, error: "nothing" });
  assert.equal(requests.length, asked);
});

test("a view the host no longer has is opened again from what it was opened on: the plain file, not its folder", async () => {
  const asked: string[] = [];
  const api: ArtifactsApi = {
    ...others,
    open: async request => { asked.push(request.folder); return { status: "ok", view: { ...opened("b"), folder: "/projects/contoso/site", document: "notes.html" } }; },
    reload: async () => ({ status: "closed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
  };
  const host = createArtifactsHost(api, "e1");
  const plain = { ...opened("a"), folder: "/projects/contoso/site", document: "notes.html" };
  assert.equal((await host.reload(plain)).view?.document, "notes.html");
  await host.reload(opened("c"));
  await host.reload({ ...plain, folder: "C:\\code\\site" });
  assert.deepEqual(asked, ["/projects/contoso/site/notes.html", "/projects/contoso/artifacts/report", "C:\\code\\site\\notes.html"]);
  assert.equal(targetOfView(opened("c")), "/projects/contoso/artifacts/report");
});

test("the host is told what a tab shows beside a session, and that it shows beside none", async () => {
  const requests: unknown[] = [];
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
    context: async request => { requests.push(request); if (request.sessionId === "gone") throw new Error("the host is gone"); return { status: "ok" }; },
  };
  const host = createArtifactsHost(api, "e1");
  const view = opened("a");

  // The latest problems of the page, each cut to what the host keeps, with how many there were.
  host.shows(view, "s1", { page: "pages/start.html", commenting: true, selector: "main > h1", text: "Start", problems: ["one", "two", "x".repeat(3000), "four"], dirty: true, selection: ["slide-2"] });
  host.shows(view, "s1", { page: "index.html", commenting: false, selector: "", text: "", problems: [] });
  host.shows(view, null);
  // A host that does not answer changes nothing for the tab.
  host.shows(view, "gone");
  await Promise.resolve();
  assert.deepEqual(requests, [
    { expectedEpoch: "e1", token: "a", sessionId: "s1", page: "pages/start.html", commenting: true, selector: "main > h1", text: "Start", problemCount: 4, problems: ["two", "x".repeat(2000), "four"], dirty: true, selection: ["slide-2"], presence: null },
    { expectedEpoch: "e1", token: "a", sessionId: "s1", page: "index.html", commenting: false, selector: null, text: null, problemCount: 0, problems: null, dirty: false, selection: null, presence: null },
    { expectedEpoch: "e1", token: "a", sessionId: null, page: null, commenting: false, selector: null, text: null, problemCount: 0, problems: null, dirty: false, selection: null, presence: null },
    { expectedEpoch: "e1", token: "a", sessionId: "gone", page: null, commenting: false, selector: null, text: null, problemCount: 0, problems: null, dirty: false, selection: null, presence: null },
  ]);
});

test("an artifact is exported to a format, and an export in which secrets were found waits for the decision of the person", async () => {
  const requests: unknown[] = [];
  const finding = { path: "notes.md", line: 3, rule: "known-secret", preview: "corr… (28 characters)" };
  const kept = { store: "zip", storeName: "Zip files", location: null, name: "Shared", kept: true, choice: "c-kept" };
  const shared = { store: "zip", storeName: "Zip files", location: "/drive/other", name: "Other", kept: false, choice: "c-other" };
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
    formats: async request => request.token === "a" ? { status: "ok", formats: [{ id: "zip", name: "CodeAlta artifact", extension: ".alta-artifact.zip" }] }
      : request.token === "k" ? { status: "ok", formats: [], places: [kept, shared], kept: { store: "zip", storeName: "Zip files", location: "/drive", revision: "r1" } } : { status: "closed" },
    push: async request => {
      requests.push(request);
      if (request.choice === "c-gone") throw new Error("the host is gone");
      return request.choice === "c-kept" ? { status: "ok", file: "Zip files", findings: [], losses: [], store: true, revision: "r2", conflict: true, currentRevision: "r9" }
        : request.choice === "c-plain" ? { status: "ok", file: "Zip files (Plain)", store: true }
        : { status: "conflict", store: true, currentRevision: "r9" };
    },
    revisions: async request => request.token === "k"
      ? { status: "ok", storeName: "Zip files", revisions: [{ id: "r2", modifiedAt: "2026-11-27T10:00:00+00:00", author: null, pinned: false, current: true }] } : { status: "not_kept" },
    export: async request => {
      requests.push(request);
      if (request.format === "gone") throw new Error("the host is gone");
      return { status: "secrets", file: null, findings: [finding], exportId: "x1" };
    },
    exportDecide: async request => {
      requests.push(request);
      if (request.exportId !== "x1") throw new Error("the host is gone");
      return request.allow ? { status: "ok", file: "/out/report.alta-artifact.zip", findings: [finding], losses: null } : { status: "cancelled" };
    },
  };
  const host = createArtifactsHost(api, "e1");

  assert.deepEqual(await host.leaving(opened("a")), { formats: [{ id: "zip", name: "CodeAlta artifact", extension: ".alta-artifact.zip" }], places: [], kept: null });
  assert.deepEqual(await host.leaving(opened("b")), { formats: [], places: [], kept: null });
  // The places of the stores the person connected, and where the artifact is kept already.
  assert.deepEqual(await host.leaving(opened("k")), { formats: [], places: [kept, shared], kept: { store: "zip", storeName: "Zip files", location: "/drive", revision: "r1" } });
  // A place is named to the host by what the list gave for it, and by nothing the tab makes itself; the store says
  // when somebody else saved at the same time.
  assert.deepEqual(await host.push(opened("k"), kept, false),
    { status: "ok", file: "Zip files", findings: [], losses: [], exportId: null, stored: { revision: "r2", currentRevision: "r9", conflict: true } });
  assert.deepEqual(requests.at(-1), { expectedEpoch: "e1", token: "k", choice: "c-kept", includeReview: false });
  assert.deepEqual(await host.push(opened("k"), shared, true),
    { status: "conflict", file: null, findings: [], losses: [], exportId: null, stored: { revision: null, currentRevision: "r9", conflict: false } });
  // A store that tells no revision of what it wrote is a store all the same.
  assert.deepEqual(await host.push(opened("k"), { ...shared, choice: "c-plain" }, true),
    { status: "ok", file: "Zip files (Plain)", findings: [], losses: [], exportId: null, stored: { revision: null, currentRevision: null, conflict: false } });
  assert.deepEqual(await host.push(opened("k"), { ...shared, choice: "c-gone" }, true), { status: "failed", findings: [], losses: [] });
  assert.deepEqual(await host.revisions(opened("k")),
    { status: "ok", storeName: "Zip files", revisions: [{ id: "r2", modifiedAt: "2026-11-27T10:00:00+00:00", author: null, pinned: false, current: true }] });
  assert.deepEqual(await host.revisions(opened("a")), { status: "not_kept", storeName: null, revisions: [] });
  requests.length = 0;
  assert.deepEqual(await host.export(opened("a"), "zip", true), { status: "secrets", file: null, findings: [finding], losses: [], exportId: "x1" });
  // The decision names the export that waits: nothing of what was found goes back.
  assert.deepEqual(await host.exportDecide(opened("a"), "x1", true), { status: "ok", file: "/out/report.alta-artifact.zip", findings: [finding], losses: [], exportId: null });
  assert.deepEqual(await host.exportDecide(opened("a"), "x1", false), { status: "cancelled", file: null, findings: [], losses: [], exportId: null });
  assert.deepEqual(requests, [
    { expectedEpoch: "e1", token: "a", format: "zip", includeReview: true },
    { expectedEpoch: "e1", token: "a", exportId: "x1", allow: true },
    { expectedEpoch: "e1", token: "a", exportId: "x1", allow: false },
  ]);
  assert.deepEqual(await host.export(opened("a"), "gone", false), { status: "failed", findings: [], losses: [] });
  assert.deepEqual(await host.exportDecide(opened("a"), "x2", true), { status: "failed", findings: [], losses: [] });
});

test("an operation of the editor of a type is asked of the host at a revision, with its input as JSON", async () => {
  const requests: unknown[] = [];
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
    operate: async request => { requests.push(request); if (request.operation === "gone") throw new Error("the host is gone"); return { status: "ok", revision: "r2", changed: ["deck.json"], output: "{}" }; },
  };
  const host = createArtifactsHost(api, "e1");
  const view = opened("a");

  assert.deepEqual(await host.operate(view, "add-slide", { title: "Costs" }, "r1"), { status: "ok", revision: "r2", changed: ["deck.json"], output: "{}" });
  assert.equal((await host.operate(view, "list-slides", null, "r2")).status, "ok");
  assert.deepEqual(requests, [
    { expectedEpoch: "e1", token: "a", operation: "add-slide", input: '{"title":"Costs"}', expectedRevision: "r1" },
    { expectedEpoch: "e1", token: "a", operation: "list-slides", input: null, expectedRevision: "r2" },
  ]);
  // Without a revision nothing is asked, and a host that does not answer is a failure the editor is told.
  assert.equal((await host.operate(view, "add-slide", null, "")).status, "invalid");
  assert.equal(requests.length, 2);
  assert.equal((await host.operate(view, "gone", null, "r2")).status, "failed");
});

test("a call of the page to the plugin of its artifact names the view, and a host that does not answer is a failure", async () => {
  const requests: unknown[] = [];
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
    invoke: async request => { requests.push(request); if (request.handler === "gone") throw new Error("the host is gone"); return { status: "ok", output: "[1]" }; },
  };
  const host = createArtifactsHost(api, "e1");

  assert.deepEqual(await host.invoke(opened("a"), "rows", '{"from":1}'), { status: "ok", output: "[1]" });
  assert.deepEqual(requests, [{ expectedEpoch: "e1", token: "a", handler: "rows", input: '{"from":1}' }]);
  assert.equal((await host.invoke(opened("a"), "gone", null)).status, "failed");
});

test("a picture of what a comment is about is taken for the view, named by the comment, and read back as an image", async () => {
  const requests: unknown[] = [];
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
    capture: async request => { requests.push(request); if (request.x < 0) throw new Error("the host is gone"); return request.width > 1000 ? { status: "too_large" } : { status: "ok", id: "p1" }; },
    comment: async request => { requests.push(request); return { status: "ok", threads: [] }; },
    picture: async request => { requests.push(request); return request.thread === "t1" ? { status: "ok", png: "iVBORw==" } : { status: "not_found" }; },
  };
  const host = createArtifactsHost(api, "e1");
  const view = opened("a");

  assert.equal(await host.capture(view, { x: 10, y: 20, width: 300, height: 200 }), "p1");
  assert.equal(await host.capture(view, { x: 10, y: 20, width: 3000, height: 200 }), null, "No picture is no failure of the comment.");
  assert.equal(await host.capture(view, { x: -1, y: 20, width: 300, height: 200 }), null);
  await host.comment(view, { page: "index.html", selector: "#total", text: "42", rect: null }, "Too large.", "p1");
  await host.comment(view, null, "As a whole.");
  assert.deepEqual([requests[0], requests[3], (requests[4] as { picture: unknown }).picture], [
    { expectedEpoch: "e1", token: "a", x: 10, y: 20, width: 300, height: 200 },
    { expectedEpoch: "e1", token: "a", page: "index.html", selector: "#total", text: "42", rect: null, body: "Too large.", picture: "p1", typeAnchor: null }, null]);
  assert.deepEqual([await host.picture(view, "t1"), await host.picture(view, "t2")], ["data:image/png;base64,iVBORw==", null]);
});

test("a file the page asks to save names the view, and a host that does not answer is a failure", async () => {
  const requests: unknown[] = [];
  const api: ArtifactsApi = {
    ...others,
    open: async () => ({ status: "failed" }), reload: async () => ({ status: "failed" }), close: async () => undefined, stamp: async () => ({ status: "closed" }),
    trust: async () => ({ status: "failed" }), revoke: async () => ({ status: "failed" }), browse: async () => ({ status: "unavailable" }),
    download: async request => { requests.push(request); if (request.name === "gone.csv") throw new Error("the host is gone"); return { status: "cancelled" }; },
  };
  const host = createArtifactsHost(api, "e1");

  assert.equal(await host.download(opened("a"), "rows.csv", "YSxi"), "cancelled");
  assert.deepEqual(requests, [{ expectedEpoch: "e1", token: "a", name: "rows.csv", content: "YSxi" }]);
  assert.equal(await host.download(opened("a"), "gone.csv", "YSxi"), "failed");
});
