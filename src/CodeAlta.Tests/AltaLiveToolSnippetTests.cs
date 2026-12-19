using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.CodeMode;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Snippets;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AltaLiveToolSnippetTests
{
    [TestMethod]
    public async Task SnippetCommands_ExistWhereSnippetCatalogIsRegistered_AndHaveScriptAnnotations()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") });
        var with = CreateDispatcher(new AltaServiceCollection().Add(catalog));
        var without = CreateDispatcher(new AltaServiceCollection());

        var help = await with.InvokeAsync(["snippet", "--help"]);
        Assert.AreEqual(AltaExitCodes.Success, help.ExitCode, help.Transcript);
        var commands = with.Describe(AltaCallerIdentity.Cli, root.Path).ToDictionary(command => command.Path);
        foreach (var verb in new[] { "list", "show", "create", "update", "move", "delete" })
        {
            StringAssert.Contains(help.Stdout, verb);
            var policy = commands["snippet " + verb].Policy!;
            Assert.AreEqual(verb is not ("list" or "show"), policy.IsMutating);
            Assert.AreEqual(verb == "delete", policy.IsDisruptive);
            Assert.IsTrue(AltaScriptAnnotations.Commands.ContainsKey("snippet " + verb), $"Missing annotation for snippet {verb}.");
        }

        var capabilities = await with.InvokeAsync(["tool", "capability", "list", "--detailed"]);
        StringAssert.Contains(capabilities.Stdout, "snippet list");
        StringAssert.Contains(capabilities.Stdout, "snippet create");
        Assert.IsFalse((await without.InvokeAsync(["--help"])).Stdout.Contains("snippet", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SnippetLifecycle_CreateListShowUpdateMoveDelete_AndShortcutPrecedence()
    {
        using var root = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") };
        var projectDir = Directory.CreateDirectory(Path.Combine(root.Path, "repo")).FullName;
        var worktreeDir = Directory.CreateDirectory(Path.Combine(root.Path, "repo-wt")).FullName;
        var projects = new ProjectCatalog(options);
        var project = await projects.UpsertFromPathAsync(projectDir);
        var catalog = new SnippetCatalog(options);
        var sessions = new StubSessionQuery(new SessionViewDescriptor
        {
            SessionId = "s-wt",
            Title = "Worktree session",
            Kind = SessionViewKind.ProjectSession,
            ProjectRef = project.Id,
            WorkingDirectory = worktreeDir,
            WorktreeDirectory = worktreeDir,
            SpaceId = "engineering",
        });

        var dispatcher = CreateDispatcher(new AltaServiceCollection()
            .Add(catalog)
            .Add(projects)
            .Add<IAltaSessionQueryService>(sessions));
        var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "s-wt" };

        // Create defaults to project scope AND writes to main checkout (not worktree).
        var createdProj = await dispatcher.InvokeAsync(
            ["snippet", "create", "--title", "Review diff", "--shortcut", "1", "--stdin"],
            stdin: "Check tests and formatting.",
            caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, createdProj.ExitCode, createdProj.Transcript);
        StringAssert.Contains(createdProj.Stdout, "\"scope\":\"project\"");
        Assert.IsTrue(File.Exists(Path.Combine(SnippetCatalog.ProjectFolder(projectDir), "review-diff.md")));
        Assert.IsFalse(Directory.Exists(SnippetCatalog.ProjectFolder(worktreeDir)));

        // Create global snippet on same shortcut 1 -> overridden by project.
        var createdGlobal = await dispatcher.InvokeAsync(
            ["snippet", "create", "--scope", "global", "--title", "Global 1", "--shortcut", "1", "--text", "Global text"],
            caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, createdGlobal.ExitCode, createdGlobal.Transcript);
        StringAssert.Contains(createdGlobal.Stdout, "\"overriddenBy\":\"project\"");

        // Same-scope collision requires --replace-shortcut.
        var collision = await dispatcher.InvokeAsync(
            ["snippet", "create", "--scope", "global", "--title", "Global 1b", "--shortcut", "1", "--text", "Another"],
            caller: caller);
        Assert.AreEqual(AltaExitCodes.Failure, collision.ExitCode, collision.Transcript);
        StringAssert.Contains(collision.Transcript, "snippet.shortcutTaken");

        var replaced = await dispatcher.InvokeAsync(
            ["snippet", "create", "--scope", "global", "--title", "Global 1b", "--shortcut", "1", "--replace-shortcut", "--text", "Another"],
            caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, replaced.ExitCode, replaced.Transcript);
        StringAssert.Contains(replaced.Stdout, "\"displacedId\":\"global-1\"");

        var invalid = await dispatcher.InvokeAsync(["snippet", "update", "review-diff", "--text", "ignored", "--stdin"], stdin: "ignored", caller: caller);
        Assert.AreEqual(AltaExitCodes.Usage, invalid.ExitCode);
        var outside = await dispatcher.InvokeAsync(["snippet", "create", "--project", worktreeDir, "--title", "Unregistered", "--text", "Text"], caller: caller);
        Assert.AreEqual(AltaExitCodes.NotFound, outside.ExitCode);
        Assert.IsFalse(Directory.Exists(SnippetCatalog.ProjectFolder(worktreeDir)));

        // Update title and shortcut.
        var updated = await dispatcher.InvokeAsync(
            ["snippet", "update", "review-diff", "--title", "Review PR", "--shortcut", "2"],
            caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, updated.ExitCode, updated.Transcript);
        StringAssert.Contains(updated.Stdout, "\"title\":\"Review PR\"");
        StringAssert.Contains(updated.Stdout, "\"effectiveShortcut\":2");

        // Show returns body.
        var shown = await dispatcher.InvokeAsync(["snippet", "show", "review-diff"], caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, shown.ExitCode, shown.Transcript);
        StringAssert.Contains(shown.Stdout, "Check tests and formatting.");

        // Move to space scope (session's space "engineering").
        var moved = await dispatcher.InvokeAsync(["snippet", "move", "review-diff", "--to", "space"], caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, moved.ExitCode, moved.Transcript);
        StringAssert.Contains(moved.Stdout, "\"toScope\":\"space\"");
        StringAssert.Contains(moved.Stdout, "\"spaceId\":\"engineering\"");

        // Delete.
        var deleted = await dispatcher.InvokeAsync(["snippet", "delete", "review-diff", "--scope", "space"], caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, deleted.ExitCode, deleted.Transcript);
        StringAssert.Contains(deleted.Stdout, "\"type\":\"alta.snippet.deleted\"");
    }

    [TestMethod]
    public async Task CodeModeBindsSnippetStdinAndListsBodiesOnlyWhenRequested()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = root.Path });
        var dispatcher = CreateDispatcher(new AltaServiceCollection().Add(catalog));
        var binding = new AltaScriptBinding(dispatcher.Describe(AltaCallerIdentity.Cli, root.Path), runsCommandLines: true);
        var script = CodeModeSource.Prepare("""
            const empty = await alta.snippet.list({ scope: "global" });
            const created = await alta.snippet.create({ scope: "global", title: "Script", shortcut: "3", stdin: "One\nTwo" });
            const short = await alta.snippet.list({ scope: "global" });
            const full = await alta.snippet.show({ id: created.id });
            await alta.snippet.create({ scope: "global", title: "Another", text: "Other" });
            const many = await alta.snippet.list({ scope: "global", body: true });
            return { noRecords: empty === undefined, short, full, many };
            """);
        var result = await new CodeModeHost(new CodeModeApi(binding.Functions), new CodeModeScriptCache())
            .RunAsync(script, new AltaScriptCallHandler(dispatcher, binding, AltaCallerIdentity.Cli with { ScriptRunId = "snippet-test" }, null));
        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        Assert.IsTrue(value.RootElement.GetProperty("noRecords").GetBoolean());
        Assert.IsFalse(value.RootElement.GetProperty("short").TryGetProperty("body", out _));
        Assert.AreEqual(2, value.RootElement.GetProperty("many").GetArrayLength());
        Assert.IsTrue(value.RootElement.GetProperty("many").EnumerateArray().All(item => item.TryGetProperty("body", out _)));
        var full = value.RootElement.GetProperty("full");
        Assert.AreEqual("One\nTwo", full.GetProperty("body").GetString());
        Assert.AreEqual(3, full.GetProperty("effectiveShortcut").GetInt32());
    }

    [TestMethod]
    public async Task GlobalChatWorkingDirectoryIsNotASnippetProject()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "profile") });
        var session = new SessionViewDescriptor { SessionId = "chat", Kind = SessionViewKind.GlobalSession, WorkingDirectory = root.Path };
        var dispatcher = CreateDispatcher(new AltaServiceCollection().Add(catalog).Add<IAltaSessionQueryService>(new StubSessionQuery(session)));
        var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "chat" };
        var denied = await dispatcher.InvokeAsync(["snippet", "create", "--title", "Test", "--text", "Text"], caller: caller);
        Assert.AreEqual(AltaExitCodes.Usage, denied.ExitCode, denied.Transcript);
        Assert.IsFalse(Directory.Exists(SnippetCatalog.ProjectFolder(root.Path)));
        var saved = await dispatcher.InvokeAsync(["snippet", "create", "--scope", "space", "--title", "Team", "--shortcut", "2", "--stdin"], stdin: "First\nSecond", caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, saved.ExitCode, saved.Transcript);
        var cleared = await dispatcher.InvokeAsync(["snippet", "update", "team", "--shortcut", "none"], caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, cleared.ExitCode, cleared.Transcript);
        var item = catalog.Get(SnippetScope.Space, "team", SpaceDescriptor.DefaultId)!;
        Assert.AreEqual("First\nSecond", item.Body);
        Assert.IsNull(item.Shortcut);
    }

    [TestMethod]
    public async Task SessionlessNonPersonCaller_IsDeniedFailClosed()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") });
        var dispatcher = CreateDispatcher(new AltaServiceCollection().Add(catalog));

        var denied = await dispatcher.InvokeAsync(["snippet", "list"], caller: new AltaCallerIdentity { Kind = "agent" });
        Assert.AreEqual(AltaExitCodes.PolicyDenied, denied.ExitCode, denied.Transcript);
        StringAssert.Contains(denied.Transcript, "snippet.unauthorizedCaller");
        var stale = await dispatcher.InvokeAsync(["snippet", "list"], caller: new AltaCallerIdentity { Kind = "agent", SourceSessionId = "missing" });
        Assert.AreEqual(AltaExitCodes.PolicyDenied, stale.ExitCode, stale.Transcript);
    }

    private static AltaCommandDispatcher CreateDispatcher(AltaServiceCollection services)
    {
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, services);
        services.Add(registry).Add(dispatcher);
        return dispatcher;
    }

    private sealed class StubSessionQuery(SessionViewDescriptor session) : IAltaSessionQueryService
    {
        public async IAsyncEnumerable<AltaSessionInfo> LoadAsync(AltaCommandContext context)
        {
            await Task.Yield();
            yield return new AltaSessionInfo(session, null, IsRunning: false, HasActiveSession: false, "idle");
        }
    }
}
