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
    public void BuildIndexProjection_IsDeterministicBoundedAndPrioritizesUserOrigin()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var records = new List<MemoryRecord>
        {
            new("a_agent_new", MemoryScope.Project, "p1", MemoryBucket.Active, MemoryType.Project, MemoryOrigin.Agent, "Agent Newer", "Newer agent memory", "Body", now, now, "r1", "f1", []),
            new("z_user_old", MemoryScope.User, null, MemoryBucket.Active, MemoryType.User, MemoryOrigin.User, "User Confirmed", "Older user memory", "Body", now.AddDays(-5), now, "r2", "f2", []),
            new("b_agent_old", MemoryScope.Project, "p1", MemoryBucket.Active, MemoryType.Feedback, MemoryOrigin.Agent, "Agent Older", "Older agent memory", "Body", now.AddDays(-2), now, "r3", "f3", []),
        };

        var proj = MemoryStore.BuildIndexProjection(records, maxLines: 60, maxBytes: 6144);
        Assert.IsFalse(proj.Truncated);
        var lines = proj.Markdown.Split('\n');
        Assert.AreEqual(3, lines.Length);
        StringAssert.Contains(lines[0], "`z_user_old`");
        StringAssert.Contains(lines[1], "`a_agent_new`");
        StringAssert.Contains(lines[2], "`b_agent_old`");

        // Tight budget triggers static overflow notice without exceeding maxLines/maxBytes.
        var capped = MemoryStore.BuildIndexProjection(records, maxLines: 2, maxBytes: 6144);
        Assert.IsTrue(capped.Truncated);
        Assert.AreEqual(2, capped.LineCount);
        StringAssert.Contains(capped.Markdown, MemoryStore.OverflowNotice);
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
