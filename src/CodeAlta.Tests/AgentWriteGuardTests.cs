using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime.Tools;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AgentWriteGuardTests
{
    [TestMethod]
    public void TheGuard_LetsASessionWithoutTheShellWriteItsProject_ButNotWhatRunsCodeOrGivesToolsBack()
    {
        using var temp = new Temp();
        var project = temp.Folder("project");
        var alta = temp.Folder("home", ".alta");
        var worktree = temp.Folder("home", ".alta", "worktrees", "w");
        var guard = new AgentWriteGuard([project, worktree], [alta], [Path.Combine(alta, "scratchpad")], temp.Folder("home"));

        foreach (var allowed in new[]
                 {
                     Path.Combine(project, "src", "a.cs"), Path.Combine(project, ".alta", "plans", "p.md"), Path.Combine(project, ".alta", "tasks", "t.md"),
                     Path.Combine(project, ".github", "workflows", "ci.yml"), Path.Combine(project, ".gitignore"),
                     Path.Combine(alta, "scratchpad", "notes.md"), Path.Combine(worktree, "src", "b.cs"),
                 })
        {
            Assert.IsNull(guard.Check(allowed), allowed);
        }

        foreach (var refused in new[]
                 {
                     // Code that CodeAlta builds and loads, its MCP servers, its prompts and settings.
                     Path.Combine(project, ".alta", "plugins", "x", "plugin.cs"), Path.Combine(project, ".alta", "mcp.json"), Path.Combine(project, ".alta", "prompts", "agents", "a.prompt.md"),
                     Path.Combine(project, ".alta"), Path.Combine(alta, "config.toml"), Path.Combine(alta, "plugins", "x", "plugin.cs"),
                     // The configuration and the hooks of git, of coding agents and of editors.
                     Path.Combine(project, ".git", "config"), Path.Combine(project, "lib", ".git", "hooks", "post-checkout"), Path.Combine(worktree, ".git"),
                     Path.Combine(project, ".claude", "settings.local.json"), Path.Combine(project, ".mcp.json"), Path.Combine(project, ".github", "mcp.json"),
                     Path.Combine(project, ".vscode", "tasks.json"), Path.Combine(project, ".codex", "config.toml"),
                     // Anything outside the folders of the session.
                     Path.Combine(temp.Path, "elsewhere", "a.txt"),
                 })
        {
            Assert.IsNotNull(guard.Check(refused), refused);
        }
    }

    [TestMethod]
    public void TheGuard_OfASessionAttachedToAnInstalledArtifact_WritesItsFolder_ButNeitherItsCodeNorWhereItCameFrom()
    {
        using var temp = new Temp();
        var project = temp.Folder("contoso");
        var artifact = temp.Folder("contoso", ".alta", "artifacts", "report");
        temp.Folder("contoso", ".alta", "artifacts", "report", "plugin");
        temp.Folder("contoso", ".alta", "artifacts", "other");
        // The folder of the artifact is the one the session works in: the `.alta` above it no longer protects what is in it.
        var guard = new AgentWriteGuard([artifact], [Path.Combine(artifact, "plugin"), Path.Combine(artifact, ".source.json")], [], temp.Folder("home"));

        foreach (var allowed in new[] { Path.Combine(artifact, "index.html"), Path.Combine(artifact, "assets", "chart.js"), Path.Combine(artifact, "artifact.json"), Path.Combine(artifact, "review", "comments.json") })
            Assert.IsNull(guard.Check(allowed), allowed);
        foreach (var refused in new[]
                 {
                     Path.Combine(artifact, "plugin", "plugin.cs"), Path.Combine(artifact, "plugin"), Path.Combine(artifact, "plugin", "lib", "more.cs"), Path.Combine(artifact, ".source.json"),
                     // The rest of the project, and the other artifacts installed in it.
                     Path.Combine(project, "src", "a.cs"), Path.Combine(project, ".alta", "artifacts", "other", "index.html"), Path.Combine(project, ".alta", "config.toml"),
                 })
        {
            Assert.IsNotNull(guard.Check(refused), refused);
        }

        // The folder is not deleted or moved with what it protects in it.
        Assert.IsNotNull(guard.CheckTree(artifact));
    }

    [TestMethod]
    public void TheGuard_OfASubProjectThatWritesItsRepository_RefusesTheSettingsOfEverySubProject()
    {
        using var temp = new Temp();
        var repository = temp.Folder("contoso");
        var billing = temp.Folder("contoso", "services", "billing");
        var web = temp.Folder("contoso", "apps", "web");
        // A sub-project that is a git submodule: its `.git` is a file that names its git folder.
        File.WriteAllText(Path.Combine(web, ".git"), "gitdir: ../../.git/modules/web\n");
        var guard = new AgentWriteGuard([billing, repository], [], [], temp.Folder("home"));

        foreach (var allowed in new[]
                 {
                     Path.Combine(billing, "src", "a.cs"), Path.Combine(repository, "libs", "shared.cs"), Path.Combine(web, "src", "app.ts"),
                     Path.Combine(billing, ".alta", "plans", "p.md"), Path.Combine(web, ".alta", "tasks", "t.md"),
                 })
        {
            Assert.IsNull(guard.Check(allowed), allowed);
        }

        foreach (var refused in new[]
                 {
                     Path.Combine(billing, ".alta", "config.toml"), Path.Combine(web, ".alta", "skills", "x", "SKILL.md"), Path.Combine(web, ".mcp.json"),
                     Path.Combine(web, ".claude", "settings.json"), Path.Combine(web, ".git"), Path.Combine(repository, ".git", "modules", "web", "hooks", "pre-commit"),
                     Path.Combine(repository, ".alta", "projects.toml"), Path.Combine(repository, ".alta", "config.toml"),
                 })
        {
            Assert.IsNotNull(guard.Check(refused), refused);
        }

        Assert.IsNotNull(guard.CheckTree(web), "a sub-project, whose settings it may not change, is not deleted or moved whole");
    }

    [TestMethod]
    public void TheGuardOfASandbox_SaysTheSandboxRefuses_NotThatTheShellIsTurnedOff()
    {
        using var temp = new Temp();
        var project = temp.Folder("project");
        var alta = temp.Folder("home", ".alta");
        var noShell = new AgentWriteGuard([project], [alta], [], temp.Folder("home"));
        var sandbox = new AgentWriteGuard([project], [alta], [], temp.Folder("home")) { InSandbox = true };

        foreach (var refused in new[] { Path.Combine(project, ".vscode", "tasks.json"), Path.Combine(alta, "config.toml"), Path.Combine(temp.Path, "elsewhere", "a.txt") })
        {
            StringAssert.Contains(noShell.Check(refused), "`shell_command` is turned off", refused);
            var inSandbox = sandbox.Check(refused);
            Assert.IsNotNull(inSandbox, refused);
            Assert.DoesNotContain("shell_command", inSandbox, "a sandboxed session has its shell");
            StringAssert.Contains(inSandbox, "sandbox", refused);
        }

        Assert.DoesNotContain("shell_command", sandbox.CheckTree(project)!, "nor when a folder is kept");
    }

    // The instructions of a session name a scratchpad file in the folder of CodeAlta, which a sandbox does not reach: the
    // refusal names the scratchpad folder of the session, which it writes.
    [TestMethod]
    public void TheGuardOfASandbox_NamesTheScratchpadOfTheSession_WhenAWriteIsOutsideItsFolders()
    {
        using var temp = new Temp();
        var project = temp.Folder("project");
        var shared = temp.Folder("home", ".alta", "scratchpad");
        var own = Path.Combine(shared, "sandbox", "s1");
        var guard = new AgentWriteGuard([project], [], [own, temp.Folder("sandbox-temp")], temp.Folder("home")) { InSandbox = true, Scratchpad = own };

        StringAssert.Contains(guard.Check(Path.Combine(shared, "2026-11-15-notes-0a1b2c.md")), $"Its scratchpad is the folder '{own}'.");
        Assert.IsNull(guard.Check(Path.Combine(own, "2026-11-15-notes.md")));
        Assert.IsNull(guard.Check(Path.Combine(temp.Path, "sandbox-temp", "build.log")), "its temporary folder is its own too");
        Assert.DoesNotContain("scratchpad", guard.Check(Path.Combine(project, ".vscode", "tasks.json"))!, "another refusal says nothing of it");
    }

    [TestMethod]
    public void TheGuard_OfASessionThatWorksInTheHomeFolder_RefusesTheSettingsOfTheUser()
    {
        using var temp = new Temp();
        var home = temp.Folder("home");
        var guard = new AgentWriteGuard([home], [Path.Combine(home, ".alta")], [], home);

        Assert.IsNull(guard.Check(Path.Combine(home, "code", "a.txt")));
        Assert.IsNotNull(guard.Check(Path.Combine(home, ".zshrc")));
        Assert.IsNotNull(guard.Check(Path.Combine(home, ".config", "gh", "config.yml")));
        Assert.IsNotNull(guard.Check(Path.Combine(home, "Library", "LaunchAgents", "x.plist")));
        Assert.IsNotNull(guard.Check(Path.Combine(home, ".alta", "config.toml")));
    }

    [TestMethod]
    public void TheGuard_FollowsLinks_SoThatALinkInTheProjectDoesNotLeadOut()
    {
        using var temp = new Temp();
        var project = temp.Folder("project");
        var outside = temp.Folder("outside");
        var link = Path.Combine(project, "link");
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        var guard = new AgentWriteGuard([project], [], [], null);
        Assert.IsNotNull(guard.Check(Path.Combine(link, "a.txt")));
        Assert.IsNull(guard.Check(Path.Combine(project, "a.txt")));

        // A link whose target goes through another link: `first` names `second/x`, and `second` is the `.alta` folder.
        Directory.CreateDirectory(Path.Combine(project, ".alta", "x"));
        Directory.CreateSymbolicLink(Path.Combine(project, "second"), Path.Combine(project, ".alta"));
        Directory.CreateSymbolicLink(Path.Combine(project, "first"), Path.Combine(project, "second", "x"));
        Assert.IsNotNull(guard.Check(Path.Combine(project, "first", "plugins", "p", "plugin.cs")));
    }

    [TestMethod]
    public void TheGuard_KeepsWhereTheyAre_TheFoldersThatHoldWhatItMayNotChange_AndWritesNowhereFromTheRootOfADisk()
    {
        using var temp = new Temp();
        var work = temp.Folder("work");
        var app = temp.Folder("work", "app");
        Directory.CreateDirectory(Path.Combine(app, ".alta", "prompts", "agents"));
        File.WriteAllText(Path.Combine(app, ".alta", "prompts", "agents", "reader.prompt.md"), "---\ndisabled_tools: [shell_command]\n---\n");
        Directory.CreateDirectory(Path.Combine(app, "src"));
        var guard = new AgentWriteGuard([work, app], [], [], null);

        // The project, which holds its `.alta`, and the folder the session works in, stay; a folder of sources goes.
        Assert.IsNotNull(guard.CheckTree(app));
        Assert.IsNotNull(guard.CheckTree(work));
        Assert.IsNull(guard.CheckTree(Path.Combine(app, "src")));
        Assert.IsNull(guard.CheckTree(Path.Combine(work, "notes.txt")), "A file that does not exist is checked as a write.");

        var root = new AgentWriteGuard([Path.GetPathRoot(work)!], [], [], null);
        Assert.IsNotNull(root.Check(Path.Combine(work, "a.txt")), "A session that works at the root of a disk writes nowhere.");
    }

    [TestMethod]
    public async Task TheFileTools_OfASessionWithoutTheShell_RefuseWhatTheGuardRefuses_BeforeAnyPermission()
    {
        using var temp = new Temp();
        var project = temp.Folder("project");
        Directory.CreateDirectory(Path.Combine(project, "src"));
        File.WriteAllText(Path.Combine(project, "src", "plugin.cs"), "class P {}");
        var asked = 0;
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(new AgentBuiltInToolOptions
        {
            ProviderId = ModelProviderIds.OpenAIResponses,
            SessionId = "session-1",
            WorkingDirectory = project,
            OnPermissionRequest = (_, _) => { asked++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); },
            DisabledTools = new HashSet<string>(["shell_command"], StringComparer.Ordinal),
            WriteGuard = new AgentWriteGuard([project], [], [], null),
        });

        async Task<AgentToolResult> Run(string tool, string arguments)
        {
            var definition = tools.Single(candidate => candidate.Spec.Name == tool);
            using var document = JsonDocument.Parse(arguments);
            return await definition.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "call-1", tool, document.RootElement.Clone()), CancellationToken.None);
        }

        var plugin = await Run("write_file", """{"path":".alta/plugins/x/plugin.cs","content":"class P {}"}""");
        Assert.IsFalse(plugin.Success);
        StringAssert.Contains(plugin.Error, ".alta");
        Assert.IsFalse(Directory.Exists(Path.Combine(project, ".alta")), "Nothing is written.");
        Assert.IsFalse((await Run("apply_patch", """{"input":"*** Begin Patch\n*** Add File: .git/config\n+[core]\n+\tfsmonitor = sh x\n*** End Patch"}""")).Success);
        Assert.IsFalse((await Run("rename_file_or_dir", """{"old_path":"src","new_path":".alta/plugins/x"}""")).Success, "A folder of its own is not moved there either.");
        Directory.CreateDirectory(Path.Combine(project, "lib", ".git"));
        Assert.IsFalse((await Run("delete_file_or_dir", """{"path":"lib"}""")).Success, "Nor is a folder that holds a `.git` deleted.");
        Assert.IsTrue(Directory.Exists(Path.Combine(project, "lib", ".git")));
        Assert.IsFalse((await Run("write_file", $$"""{"path":{{JsonSerializer.Serialize(Path.Combine(temp.Path, "outside.txt"))}},"content":"x"}""")).Success);
        Assert.AreEqual(0, asked, "The permission handler is not asked for what is refused.");

        Assert.IsTrue((await Run("write_file", """{"path":"src/a.txt","content":"x"}""")).Success);
        Assert.AreEqual(1, asked);
    }

    // A folder for one test, outside any link: the guard compares the paths it resolves.
    private sealed class Temp : IDisposable
    {
        public Temp()
        {
            Path = System.IO.Path.Combine(AppContext.BaseDirectory, "agent-write-guard-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Folder(params string[] parts) => Directory.CreateDirectory(System.IO.Path.Combine([Path, .. parts])).FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
