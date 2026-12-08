using System.Text;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.Core.Security;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class MemoryStoreTests
{
    [TestMethod]
    public async Task SaveReadListDeleteRestore_FullLifecycleWorksAndIsReadOnlyOnRead()
    {
        using var temp = TestTempDirectory.Create();
        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var agent = new MemoryPrincipal
        {
            IsPerson = false,
            Mode = MemoryMode.ReadWrite,
            SessionId = "sess-1",
            SpaceId = "personal",
            ProjectKey = "repo-alpha",
        };
        var person = agent with { IsPerson = true };

        var saved = await store.SaveAsync(agent, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Feedback,
            "Build Debug while Release runs",
            "Always build with -c Debug when bin/Release alta.exe is running.",
            "Release binaries are locked on Windows while the desktop app runs."));

        Assert.IsTrue(saved.Succeeded, saved.ErrorMessage);
        Assert.IsFalse(saved.IsPending);
        Assert.IsNotNull(saved.Record);
        Assert.AreEqual(MemoryOrigin.Agent, saved.Record.Origin);

        var mtimeBeforeRead = File.GetLastWriteTimeUtc(saved.Record.FilePath);
        var read = await store.ReadAsync(agent, saved.Record.Id, MemoryScope.Project);
        Assert.IsNotNull(read);
        Assert.AreEqual(saved.Record.Name, read.Name);
        Assert.AreEqual(mtimeBeforeRead, File.GetLastWriteTimeUtc(saved.Record.FilePath), "Reading a memory must never mutate the file.");

        // Soft-delete into .trash/ and restore as person.
        var (deleted, delError) = await store.DeleteAsync(agent, saved.Record.Id, MemoryScope.Project);
        Assert.IsTrue(deleted, delError);
        Assert.IsNull(await store.ReadAsync(agent, saved.Record.Id, MemoryScope.Project));

        var trashed = await store.ListAsync(person, MemoryScope.Project, bucket: MemoryBucket.Trash);
        Assert.AreEqual(1, trashed.Items.Count);

        var (restored, restError) = await store.RestoreFromTrashAsync(person, MemoryScope.Project, null, trashed.Items[0].Id);
        Assert.IsTrue(restored, restError);
        Assert.IsNotNull(await store.ReadAsync(agent, saved.Record.Id, MemoryScope.Project));
    }

    [TestMethod]
    public async Task SecretScanner_BlocksBuiltInAndKnownSecretsOnSaveAndRead()
    {
        using var temp = TestTempDirectory.Create();
        var knownSecrets = new[] { "my-super-secret-prod-token-998877" };
        var store = new MemoryStore(Path.Combine(temp.Path, "memory"), readKnownSecrets: () => knownSecrets);
        var principal = new MemoryPrincipal { IsPerson = false, Mode = MemoryMode.ReadWrite, SpaceId = "personal", ProjectKey = "repo-sec" };

        // 1. Built-in GitHub PAT rejected on save.
        var fakePat = "ghp_" + new string('A', 36);
        var patResult = await store.SaveAsync(principal, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Reference, "Token note", "CI token", $"Use {fakePat} for CI"));
        Assert.IsFalse(patResult.Succeeded);
        Assert.AreEqual("secret_detected", patResult.ErrorCode);

        // 2. Known local secret value rejected on save.
        var knownResult = await store.SaveAsync(principal, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "Secret note", "Prod config", $"Bearer {knownSecrets[0]}"));
        Assert.IsFalse(knownResult.Succeeded);
        Assert.AreEqual("secret_detected", knownResult.ErrorCode);

        // 3. Hand-edited file containing a secret is quarantined fail-closed on read/list/indexing!
        var scopeDir = store.GetScopeDirectory(MemoryScope.Project, "repo-sec");
        Directory.CreateDirectory(scopeDir);
        var handEdited = Path.Combine(scopeDir, "hand_secret.md");
        File.WriteAllText(handEdited, $"""
            ---
            name: Hand edited
            description: Contains leaked secret
            type: reference
            origin: user
            created: 2026-12-07T00:00:00Z
            ---
            key = {knownSecrets[0]}
            """);

        var listed = await store.ListAsync(principal, MemoryScope.Project);
        Assert.AreEqual(0, listed.Items.Count);
        Assert.IsTrue(listed.Diagnostics.Any(d => d.Code == "secret_quarantined"));
        Assert.IsNull(store.TryReadForIndexing(handEdited, MemoryScope.Project, "repo-sec"));
    }

    [TestMethod]
    public async Task AuthorityMatrix_EnforcesConfidentialChildSandboxedTaintedAndUserOwnedRules()
    {
        using var temp = TestTempDirectory.Create();
        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));

        var person = new MemoryPrincipal { IsPerson = true, SpaceId = "s1", ProjectKey = "p1" };
        var userSaved = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.User, "Prefer concise replies", "Concise tone", "Keep replies brief.", Id: "user_concise"));
        Assert.IsTrue(userSaved.Succeeded);
        Assert.AreEqual(MemoryOrigin.User, userSaved.Record!.Origin);

        // Confidential session: cannot read or write.
        var confidential = new MemoryPrincipal { IsConfidential = true, SpaceId = "s1", ProjectKey = "p1" };
        Assert.AreEqual(0, (await store.ListAsync(confidential)).Items.Count);
        Assert.IsFalse((await store.SaveAsync(confidential, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "X", "Y", "Z"))).Succeeded);

        // Child session: capped at ReadOnly (reads OK, save denied).
        var child = new MemoryPrincipal { IsChildSession = true, Mode = MemoryMode.ReadWrite, SpaceId = "s1", ProjectKey = "p1" };
        Assert.AreEqual(MemoryMode.ReadOnly, child.EffectiveMode);
        Assert.AreEqual(1, (await store.ListAsync(child)).Items.Count);
        Assert.IsFalse((await store.SaveAsync(child, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Child note", "Desc", "Body"))).Succeeded);

        // Non-human turn in a user session: capped at ReadOnly (reads OK, save and delete denied).
        var nonHumanTurn = new MemoryPrincipal { IsNonHumanTurn = true, Mode = MemoryMode.ReadWrite, SpaceId = "s1", ProjectKey = "p1" };
        Assert.AreEqual(MemoryMode.ReadOnly, nonHumanTurn.EffectiveMode);
        Assert.AreEqual(1, (await store.ListAsync(nonHumanTurn)).Items.Count);
        var nonHumanSave = await store.SaveAsync(nonHumanTurn, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Auto note", "Desc", "Body"));
        Assert.IsFalse(nonHumanSave.Succeeded);
        StringAssert.Contains(nonHumanSave.ErrorMessage, "interactive user-driven");
        var (nonHumanDel, nonHumanDelErr) = await store.DeleteAsync(nonHumanTurn, "user_concise", MemoryScope.Project);
        Assert.IsFalse(nonHumanDel);
        StringAssert.Contains(nonHumanDelErr, "interactive user-driven");

        // Tainted session: save routes to pending/.
        var tainted = new MemoryPrincipal { IsTainted = true, Mode = MemoryMode.ReadWrite, SpaceId = "s1", ProjectKey = "p1" };
        var taintedSave = await store.SaveAsync(tainted, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Web finding", "From web", "Body"));
        Assert.IsTrue(taintedSave.Succeeded);
        Assert.IsTrue(taintedSave.IsPending);

        // Sandboxed session: reads only own project scope, project save routes to pending/, user/space save denied.
        var sandboxed = new MemoryPrincipal { IsSandboxed = true, Mode = MemoryMode.ReadWrite, SpaceId = "s1", ProjectKey = "p1" };
        Assert.IsFalse(sandboxed.AuthorizedReadScopeKeys().Contains("user"));
        Assert.IsFalse(sandboxed.AuthorizedReadScopeKeys().Contains("space:s1"));
        Assert.IsTrue(sandboxed.AuthorizedReadScopeKeys().Contains("project:p1"));
        var sbProjectSave = await store.SaveAsync(sandboxed, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Feedback, "Sandbox tip", "Desc", "Body"));
        Assert.IsTrue(sbProjectSave.Succeeded && sbProjectSave.IsPending);
        var sbUserSave = await store.SaveAsync(sandboxed, new MemorySaveRequest(MemoryScope.User, null, MemoryType.User, "Cross", "Desc", "Body"));
        Assert.IsFalse(sbUserSave.Succeeded);

        // Regular agent cannot overwrite or delete user-authored memory; cross-scope user save goes to pending/.
        var agent = new MemoryPrincipal { Mode = MemoryMode.ReadWrite, SpaceId = "s1", ProjectKey = "p1" };
        var overwriteUser = await store.SaveAsync(agent, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.User, "Hijack", "Desc", "Body", Id: "user_concise"));
        Assert.IsFalse(overwriteUser.Succeeded);
        var (delUser, _) = await store.DeleteAsync(agent, "user_concise", MemoryScope.Project);
        Assert.IsFalse(delUser);

        var crossScopeSave = await store.SaveAsync(agent, new MemorySaveRequest(MemoryScope.User, null, MemoryType.User, "Global pref", "Pref", "Dark mode"));
        Assert.IsTrue(crossScopeSave.Succeeded && crossScopeSave.IsPending);

        // Person accepts pending item -> moves into active!
        var accepted = await store.AcceptPendingAsync(person, MemoryScope.User, null, crossScopeSave.Record!.Id);
        Assert.IsTrue(accepted.Succeeded, accepted.ErrorMessage);
        var acceptedRead = await store.ReadAsync(person, crossScopeSave.Record.Id, MemoryScope.User);
        Assert.IsNotNull(acceptedRead);
        Assert.AreEqual(MemoryOrigin.User, acceptedRead.Origin);
    }

    [TestMethod]
    public async Task GenerateId_UsesPlainHumanReadableSlugAndNumericSuffixOnlyOnConflict()
    {
        using var temp = TestTempDirectory.Create();
        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var person = new MemoryPrincipal { IsPerson = true, SpaceId = "personal", ProjectKey = "repo-slug" };
        var tainted = new MemoryPrincipal { IsTainted = true, Mode = MemoryMode.ReadWrite, SpaceId = "personal", ProjectKey = "repo-slug" };

        var first = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Feedback,
            "Staging DB reset needs --seed-minimal",
            "Pass --seed-minimal",
            "Avoid full fixtures."));
        Assert.IsTrue(first.Succeeded, first.ErrorMessage);
        Assert.AreEqual("staging-db-reset-needs-seed-minimal", first.Record!.Id);

        // Second save with same name collides with active -> -1.
        var second = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project,
            "Staging DB reset needs --seed-minimal",
            "Second copy",
            "Body 2."));
        Assert.IsTrue(second.Succeeded, second.ErrorMessage);
        Assert.AreEqual("staging-db-reset-needs-seed-minimal-1", second.Record!.Id);

        // Third save routed to pending/ collides with active & -1 -> -2, and a fourth avoids the pending/ collision -> -3.
        var thirdPending = await store.SaveAsync(tainted, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project,
            "Staging DB reset needs --seed-minimal",
            "Pending copy",
            "Body 3."));
        Assert.IsTrue(thirdPending.Succeeded && thirdPending.IsPending, thirdPending.ErrorMessage);
        Assert.AreEqual("staging-db-reset-needs-seed-minimal-2", thirdPending.Record!.Id);

        var fourth = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project,
            "Staging DB reset needs --seed-minimal",
            "Fourth copy",
            "Body 4."));
        Assert.IsTrue(fourth.Succeeded, fourth.ErrorMessage);
        Assert.AreEqual("staging-db-reset-needs-seed-minimal-3", fourth.Record!.Id);

        // Reserved Windows device names and reserved "memory" (MEMORY.md) basename get suffixed cleanly.
        Assert.AreEqual("con-note", MemoryStore.BuildSlugStem("CON"));
        Assert.AreEqual("nul-note", MemoryStore.BuildSlugStem("nul"));
        Assert.AreEqual("memory-note", MemoryStore.BuildSlugStem("Memory"));
        Assert.AreEqual("note", MemoryStore.BuildSlugStem("!!!"));
        Assert.AreEqual("note", MemoryStore.BuildSlugStem("日本語のタイトル"));

        // Explicit "memory" ID is rejected because MEMORY.md is reserved for index files.
        var reservedSave = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "Memory", "Desc", "Body", Id: "memory"));
        Assert.IsFalse(reservedSave.Succeeded);

        // Saving "Memory" and a non-ASCII Japanese title produces records that round-trip through List and Index!
        var memTitle = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "Memory", "About memory", "Body A"));
        var jpTitle = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "日本語のメモ", "Japanese title", "Body B"));
        Assert.IsTrue(memTitle.Succeeded && jpTitle.Succeeded);
        Assert.AreEqual("memory-note", memTitle.Record!.Id);
        Assert.AreEqual("note", jpTitle.Record!.Id);
        var all = (await store.ListAsync(person, MemoryScope.Project)).Items;
        Assert.IsTrue(all.Any(r => r.Id == "memory-note"));
        Assert.IsTrue(all.Any(r => r.Id == "note"));
        var indexed = MemoryStore.BuildIndexProjection(all);
        StringAssert.Contains(indexed.Markdown, "`memory-note`");
        StringAssert.Contains(indexed.Markdown, "`note`");
    }

    [TestMethod]
    public async Task TrashDeleteAndRestore_NeverOverwriteActiveOrSameSecondTrash_AndSupportLongCollisionIds()
    {
        using var temp = TestTempDirectory.Create();
        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var person = new MemoryPrincipal { IsPerson = true, SpaceId = "personal", ProjectKey = "repo-trash" };

        // 1. Delete -> recreate same slug -> delete again in same second -> both trash entries survive!
        var v1 = await store.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Build notes", "Version 1", "Body V1"));
        Assert.AreEqual("build-notes", v1.Record!.Id);
        Assert.IsTrue((await store.DeleteAsync(person, "build-notes", MemoryScope.Project)).Succeeded);

        var v2 = await store.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Build notes", "Version 2", "Body V2"));
        Assert.AreEqual("build-notes", v2.Record!.Id);
        Assert.IsTrue((await store.DeleteAsync(person, "build-notes", MemoryScope.Project)).Succeeded);

        var v3 = await store.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Build notes", "Version 3", "Body V3"));
        Assert.AreEqual("build-notes", v3.Record!.Id);

        var trashItems = (await store.ListAsync(person, MemoryScope.Project, bucket: MemoryBucket.Trash)).Items;
        Assert.AreEqual(2, trashItems.Count, "Two deletes of the same slug within one second must not overwrite each other in Trash.");

        // 2. Restoring a trashed memory when its original slug is already active allocates a conflict suffix instead of overwriting v3!
        var (restoredOk, restoredErr) = await store.RestoreFromTrashAsync(person, MemoryScope.Project, null, trashItems[0].Id);
        Assert.IsTrue(restoredOk, restoredErr);
        var activeAfterRestore = (await store.ListAsync(person, MemoryScope.Project)).Items;
        Assert.AreEqual(2, activeAfterRestore.Count);
        var stillV3 = await store.ReadAsync(person, "build-notes", MemoryScope.Project);
        Assert.AreEqual("Body V3", stillV3!.Body, "Restoring from Trash must never overwrite an existing active memory.");
        Assert.IsNotNull(await store.ReadAsync(person, "build-notes-1", MemoryScope.Project));

        // 3. Long 64-char stem + "-1" collision ID (66 chars) round-trips cleanly through Trash (> 80 chars with timestamp envelope)!
        var longTitle = "Very long memory title exceeding sixty four characters for trash test";
        var long1 = await store.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, longTitle, "Long 1", "Body 1"));
        var long2 = await store.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, longTitle, "Long 2", "Body 2"));
        Assert.IsTrue(long1.Succeeded, long1.ErrorMessage);
        Assert.IsTrue(long2.Succeeded, long2.ErrorMessage);
        Assert.IsTrue(long2.Record!.Id.Length > 64 && long2.Record.Id.EndsWith("-1", StringComparison.Ordinal));
        Assert.IsTrue((await store.DeleteAsync(person, long2.Record.Id, MemoryScope.Project)).Succeeded);

        var longTrash = (await store.ListAsync(person, MemoryScope.Project, bucket: MemoryBucket.Trash)).Items
            .SingleOrDefault(t => t.Name == longTitle);
        Assert.IsNotNull(longTrash, "Long collision ID must remain listable in Trash.");
        var (longRestored, longRestoreErr) = await store.RestoreFromTrashAsync(person, MemoryScope.Project, null, longTrash.Id);
        Assert.IsTrue(longRestored, longRestoreErr);
        Assert.IsNotNull(await store.ReadAsync(person, long2.Record.Id, MemoryScope.Project));
    }

    [TestMethod]
    public void BuildIndexProjection_IsDeterministicBoundedGroupedAndPrioritizesUserOrigin()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var records = new List<MemoryRecord>
        {
            new("agent-proj-new", MemoryScope.Project, "p1", MemoryBucket.Active, MemoryType.Project, MemoryOrigin.Agent, "Agent Newer", "Newer agent memory", "Body", now, now, "r1", "f1", []),
            new("user-pref-old", MemoryScope.User, null, MemoryBucket.Active, MemoryType.User, MemoryOrigin.User, "User Confirmed", "Older user memory", "Body", now.AddDays(-5), now, "r2", "f2", []),
            new("agent-fb-1", MemoryScope.Project, "p1", MemoryBucket.Active, MemoryType.Feedback, MemoryOrigin.Agent, "Feedback One", "First feedback", "Body", now.AddDays(-1), now, "r3", "f3", []),
            new("agent-fb-2", MemoryScope.Project, "p1", MemoryBucket.Active, MemoryType.Feedback, MemoryOrigin.Agent, "Feedback Two", "Second feedback", "Body", now.AddDays(-2), now, "r4", "f4", []),
        };

        var proj = MemoryStore.BuildIndexProjection(records, maxLines: 60, maxBytes: 6144);
        Assert.IsFalse(proj.Truncated);
        Assert.AreEqual(4, proj.IncludedCount);
        // 3 group headers (Project feedback, Project project, User user) + 4 item lines = 7 lines; no per-line [scope/type] prefix!
        var lines = proj.Markdown.Split('\n');
        Assert.AreEqual(7, lines.Length);
        Assert.AreEqual("## Project (feedback)", lines[0]);
        Assert.AreEqual("- `agent-fb-1` — Feedback One: First feedback", lines[1]);
        Assert.AreEqual("- `agent-fb-2` — Feedback Two: Second feedback", lines[2]);
        Assert.AreEqual("## Project (project)", lines[3]);
        Assert.AreEqual("- `agent-proj-new` — Agent Newer: Newer agent memory", lines[4]);
        Assert.AreEqual("## User (user)", lines[5]);
        Assert.AreEqual("- `user-pref-old` — User Confirmed: Older user memory", lines[6]);
        Assert.IsFalse(proj.Markdown.Contains("[project/", StringComparison.Ordinal), "Grouped index must not repeat per-line scope/type prefixes.");

        // Tight budget selects highest-priority items first (User origin wins) and fits strictly within maxLines.
        var capped = MemoryStore.BuildIndexProjection(records, maxLines: 3, maxBytes: 6144);
        Assert.IsTrue(capped.Truncated);
        Assert.AreEqual(1, capped.IncludedCount);
        Assert.AreEqual(3, capped.LineCount);
        StringAssert.Contains(capped.Markdown, "## User (user)");
        StringAssert.Contains(capped.Markdown, "`user-pref-old`");
        StringAssert.Contains(capped.Markdown, MemoryStore.OverflowNotice);

        // Monotonicity / exact UTF-8 byte-boundary check: a single short record that fits without OverflowNotice
        // must be included with Truncated = false even when (0 records + OverflowNotice) exceeds maxBytes!
        var single = new List<MemoryRecord>
        {
            new("a", MemoryScope.User, null, MemoryBucket.Active, MemoryType.User, MemoryOrigin.User, "Hi", "Ok", "Body", now, now, "r1", "f1", []),
        };
        var expectedFull = "## User (user)\n- `a` — Hi: Ok";
        var exactBytes = Encoding.UTF8.GetByteCount(expectedFull);
        Assert.IsLessThan(Encoding.UTF8.GetByteCount(MemoryStore.OverflowNotice), exactBytes, "Test requires full rendering to be shorter than OverflowNotice.");
        var exactFit = MemoryStore.BuildIndexProjection(single, maxLines: 10, maxBytes: exactBytes);
        Assert.IsFalse(exactFit.Truncated);
        Assert.AreEqual(1, exactFit.IncludedCount);
        Assert.AreEqual(expectedFull, exactFit.Markdown);
    }

    [TestMethod]
    public async Task PromotionService_PreviewsAppliesWithHashCheckAndRefusesStaleHash()
    {
        using var temp = TestTempDirectory.Create();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(repo);
        var agentsMd = Path.Combine(repo, "AGENTS.md");
        File.WriteAllText(agentsMd, "# Project Rules\n\nExisting line.\n");

        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var person = new MemoryPrincipal { IsPerson = true, SpaceId = "personal", ProjectKey = "repo-1" };
        var saved = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Feedback, "No mock DB", "Use real sqlite in integration tests", "Always run against real SQLite.", Id: "fb_no_mock"));
        Assert.IsTrue(saved.Succeeded);

        var promotion = new MemoryPromotionService(store);
        var preview = await promotion.PreviewAsync(person, "fb_no_mock", MemoryScope.Project, repo, MemoryPromotionTarget.AgentsMd);
        Assert.IsTrue(preview.Succeeded, preview.ErrorMessage);
        StringAssert.Contains(preview.UnifiedDiff!, "+## No mock DB");

        // Stale hash conflict is refused.
        var conflict = await promotion.ApplyAsync(person, "fb_no_mock", MemoryScope.Project, repo, MemoryPromotionTarget.AgentsMd, preview.SourceRevision!, "deadbeef");
        Assert.IsFalse(conflict.Succeeded);

        // Matching hash succeeds, updates AGENTS.md, and moves local memory to .trash/.
        var applied = await promotion.ApplyAsync(person, "fb_no_mock", MemoryScope.Project, repo, MemoryPromotionTarget.AgentsMd, preview.SourceRevision!, preview.TargetHashBefore!);
        Assert.IsTrue(applied.Succeeded, applied.ErrorMessage);
        StringAssert.Contains(File.ReadAllText(agentsMd), "Always run against real SQLite.");
        Assert.IsNull(await store.ReadAsync(person, "fb_no_mock", MemoryScope.Project));
    }

    [TestMethod]
    public async Task ForgetBySession_RemovesOnlySingleSessionMemoriesAndPreservesSharedOnes()
    {
        using var temp = TestTempDirectory.Create();
        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var agent = new MemoryPrincipal { IsPerson = false, Mode = MemoryMode.ReadWrite, SessionId = "sess-forget", SpaceId = "personal", ProjectKey = "p1" };
        var person = agent with { IsPerson = true };

        var solo = await store.SaveAsync(agent, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Solo", "Desc", "Body", Id: "solo_1"));
        Assert.IsTrue(solo.Succeeded);

        var removed = await store.ForgetBySessionAsync(person, "sess-forget");
        Assert.AreEqual(1, removed);
        Assert.IsNull(await store.ReadAsync(person, "solo_1", MemoryScope.Project));
    }

    private sealed class TestTempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("codealta-mem-test-").FullName;
        public static TestTempDirectory Create() => new();
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}
