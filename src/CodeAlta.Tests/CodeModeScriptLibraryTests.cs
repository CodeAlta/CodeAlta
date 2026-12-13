using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Runtime.Scripts;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodeModeScriptLibraryTests
{
    [TestMethod]
    public void UnattributedCodeModeLookup_NeverPreparesOrShadowsWithExternalScripts()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        library.PluginScripts = () =>
        [
            new("tools/hidden", "return 'private';", "mcp") { Origin = new(Plugins.PluginOriginKind.External, "source", "generation") },
            new("tools/allowed", "return 'local';", "local"),
        ];
        Assert.IsNull(library.Find("tools/hidden", project));
        Assert.IsNull(library.FindHash("tools/hidden", project));
        Assert.AreEqual("tools/allowed", library.List(project).Single().Name);
    }

    [TestMethod]
    public void ScriptLibrary_DoesNotFollowLinksToPrivatePluginFiles()
    {
        TestLinks.RequireSymbolicLinks();
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        var folder = Directory.CreateDirectory(Path.Combine(root.Path, "home", "external-plugins", "staging")).FullName;
        var file = Path.Combine(folder, "private.js");
        File.WriteAllText(file, "return 'private';");
        Directory.CreateDirectory(library.GlobalFolder);
        File.CreateSymbolicLink(Path.Combine(library.GlobalFolder, "hidden.js"), file);
        Directory.CreateDirectory(Path.Combine(project, ".alta"));
        Directory.CreateSymbolicLink(CodeModeScriptLibrary.ProjectFolder(project), folder);
        Assert.IsEmpty(library.List(project));
        Assert.IsNull(library.Find("hidden", project));
        Assert.IsNull(library.FindHash("private", project));
        Assert.IsNotNull(library.Save("hidden", CodeModeScriptScope.Global, "return 2;", null, null).Refusal);
        Assert.IsFalse(library.Delete("private", CodeModeScriptScope.Project, project));
        Assert.AreEqual("return 'private';", File.ReadAllText(file));
    }

    private const string Review = """
        export const meta = { name: "review", description: "Reviews a pull request.", params: { pr: { type: "integer" }, depth: { type: "string", default: "quick" } } };
        return args.pr;
        """;

    [TestMethod]
    public void Save_WritesTheScopeOfTheScript_AndAProjectScriptWinsOverYours()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);

        var global = library.Save("review", CodeModeScriptScope.Global, Review, null, null);
        var local = library.Save("review", CodeModeScriptScope.Project, Review + "\n// project", project, null);
        library.Save("triage", CodeModeScriptScope.Global, "return 1;", null, null);

        Assert.AreEqual(Path.Combine(library.GlobalFolder, "review.js"), global.Script!.Path);
        Assert.AreEqual(Path.Combine(project, ".alta", "scripts", "review.js"), local.Script!.Path);
        Assert.AreEqual(CodeModeScriptScope.Project, library.Find("review", project)!.Scope);
        Assert.AreEqual(CodeModeScriptScope.Global, library.Find("review", null)!.Scope);
        CollectionAssert.AreEqual(new[] { ("review", CodeModeScriptScope.Project), ("triage", CodeModeScriptScope.Global) },
            library.List(project).Select(static script => (script.Name, script.Scope)).ToArray());
        Assert.AreEqual("Reviews a pull request.", library.Find("review", project)!.Source.Descriptor!.Description);
    }

    [TestMethod]
    public void Save_RefusesABadName_AScriptThatDoesNotParse_AndACopyThatChangedSinceItsHash()
    {
        using var root = TestTempDirectory.Create();
        var (library, _) = Create(root.Path);
        var first = library.Save("review", CodeModeScriptScope.Global, Review, null, null).Script!;
        library.Save("review", CodeModeScriptScope.Global, Review + "\n// changed by another session", null, first.Hash);

        StringAssert.Contains(library.Save("Review", CodeModeScriptScope.Global, Review, null, null).Refusal, "not a script name");
        StringAssert.Contains(library.Save("broken", CodeModeScriptScope.Global, "return (;", null, null).Refusal, "does not parse");
        StringAssert.Contains(library.Save("review", CodeModeScriptScope.Global, Review, null, first.Hash).Refusal, "changed since it was edited");
        StringAssert.Contains(library.Save("review", CodeModeScriptScope.BuiltIn, Review, null, null).Refusal, "samples");
        StringAssert.Contains(library.Find("review", null)!.Source.Original, "another session");
    }

    [TestMethod]
    public void EveryScope_HasANameOfItsOwn_ThatIsReadBack()
    {
        var scopes = Enum.GetValues<CodeModeScriptScope>();
        CollectionAssert.AreEqual(new[] { "builtin", "global", "project", "plugin" }, scopes.Select(CodeModeScriptScopeNames.NameOf).ToArray());
        CollectionAssert.AreEqual(scopes, scopes.Select(static scope => CodeModeScriptScopeNames.Parse(CodeModeScriptScopeNames.NameOf(scope).ToUpperInvariant())!.Value).ToArray());
        Assert.IsNull(CodeModeScriptScopeNames.Parse("sample"));
        Assert.IsNull(CodeModeScriptScopeNames.Parse(null));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(static () => CodeModeScriptScopeNames.NameOf((CodeModeScriptScope)99));
    }

    [TestMethod]
    public void OnlyYourScriptsAndThoseOfAProject_AreSavedAndDeleted()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        Assert.IsNull(library.Save("review", CodeModeScriptScope.Global, Review, null, null).Refusal);
        var file = library.Find("review", null)!.Path;

        foreach (var scope in new[] { CodeModeScriptScope.BuiltIn, CodeModeScriptScope.Plugin, (CodeModeScriptScope)99 })
        {
            var (saved, refusal) = library.Save("review", scope, Review + "\n// replaced", project, null);
            Assert.IsNull(saved, scope.ToString());
            Assert.IsNotNull(refusal, scope.ToString());
            Assert.IsNull(library.Save("other", scope, Review, project, null).Script, scope.ToString());
            Assert.IsFalse(library.Delete("review", scope, project), scope.ToString());
        }

        Assert.AreEqual(Review, File.ReadAllText(file), "your script of that name is neither replaced nor deleted");
        Assert.IsNull(library.Find("other", project), "nothing is written under a scope that is not saved");
    }

    // The script commands run here, outside the container, with the rights of the user: for a sandboxed session they open
    // no file and write none. It reads its file and writes its copy itself, with its own tools.
    [TestMethod]
    public async Task AltaScript_OpensAndWritesNoFileForASandboxedSession()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        var secret = Path.Combine(root.Path, "outside", "notes.js");
        Directory.CreateDirectory(Path.GetDirectoryName(secret)!);
        File.WriteAllText(secret, "return (;");
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, new AltaServiceCollection()
            .Add(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "home") }).Add(registry).Add(library)
            .Add(new AltaSandboxedSessions((_, _) => Task.FromResult<AltaSessionSandbox?>(new AltaSessionSandbox("workspace", [])))));
        var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "sandboxed" };

        var own = Path.Combine(project, "mine.js");
        File.WriteAllText(own, "return (;");
        // Not even a file of its own folder: a path that is checked could name another file by the time it is opened.
        foreach (var file in new[] { secret, Path.Combine(root.Path, "outside", "none.js"), own })
        {
            var refused = await dispatcher.InvokeAsync(["script", "check", file], cwd: project, caller: caller);
            Assert.AreEqual(AltaExitCodes.PolicyDenied, refused.ExitCode, refused.Stdout + refused.Stderr);
            StringAssert.Contains(refused.Stdout + refused.Stderr, "sandbox.fileDenied");
            Assert.IsFalse((refused.Stdout + refused.Stderr).Contains("SyntaxError", StringComparison.Ordinal), "nothing of the file is told");
            Assert.IsFalse((refused.Stdout + refused.Stderr).Contains("script.notFound", StringComparison.Ordinal), "nor whether it exists");
        }

        // `alta script edit` writes nothing for it: a file written here, in a folder the session writes, could land
        // elsewhere through a link. The session gets the source, and writes its copy itself.
        library.Save("review", CodeModeScriptScope.Global, Review, null, null);
        var edited = await dispatcher.InvokeAsync(["script", "edit", "review"], cwd: project, caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, edited.ExitCode, edited.Stdout + edited.Stderr);
        using (var edit = JsonDocument.Parse(edited.Stdout.Split('\n').Single(static line => line.Contains("\"alta.script.edit\"", StringComparison.Ordinal))))
        {
            Assert.IsFalse(edit.RootElement.GetProperty("written").GetBoolean());
            Assert.AreEqual(Review, edit.RootElement.GetProperty("source").GetString());
            StringAssert.Contains(edit.RootElement.GetProperty("nextStep").GetString(), "write `source`");
        }

        Assert.IsFalse(Directory.Exists(Path.Combine(root.Path, "home", "scratchpad")), "nothing was written for the sandboxed session");

        // The name of a script is a name, sandboxed or not: never a path that would put the copy elsewhere.
        foreach (var name in new[] { "../../outside/forged", "..\\..\\outside\\forged", Path.Combine(root.Path, "outside", "forged"), "Has Space", "a/b/c" })
        {
            foreach (var who in new AltaCallerIdentity?[] { caller, null })
            {
                var refused = await dispatcher.InvokeAsync(["script", "edit", name], cwd: project, caller: who);
                Assert.AreEqual(AltaExitCodes.Usage, refused.ExitCode, name + ": " + refused.Stdout + refused.Stderr);
                StringAssert.Contains(refused.Stdout + refused.Stderr, "script.invalidName");
            }
        }

        Assert.IsFalse(File.Exists(Path.Combine(root.Path, "outside", "forged.js")));

        // What the session read itself is checked as before, and a session that is not sandboxed has the file read.
        var given = await dispatcher.InvokeAsync(["script", "check", "--stdin"], "return (;", cwd: project, caller: caller);
        Assert.AreEqual(AltaExitCodes.Failure, given.ExitCode);
        StringAssert.Contains(given.Stdout, "SyntaxError");
        Assert.AreEqual(AltaExitCodes.Failure, (await dispatcher.InvokeAsync(["script", "check", secret], cwd: project)).ExitCode);
    }

    [TestMethod]
    public async Task AltaScript_EditsAScriptThroughACopy_ChecksIt_SavesIt_AndDeletesIt()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        library.Save("review", CodeModeScriptScope.Project, Review, project, null);
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, new AltaServiceCollection()
            .Add(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "home") }).Add(registry).Add(library));
        Task<AltaCommandResult> Invoke(string? stdin, params string[] args) => dispatcher.InvokeAsync(args, stdin, cwd: project).AsTask();

        library.Save("mine", CodeModeScriptScope.Global, "return 1;", null, null);
        var listed = await Invoke(null, "script", "list");
        library.Delete("mine", CodeModeScriptScope.Global, null);
        var declared = await Invoke(null, "script", "show", "review", "--declarations");
        var edited = await Invoke(null, "script", "edit", "review");
        using var edit = JsonDocument.Parse(edited.Stdout.Split('\n').Single(static line => line.Contains("\"alta.script.edit\"", StringComparison.Ordinal)));
        var copy = edit.RootElement.GetProperty("path").GetString()!;
        var hash = edit.RootElement.GetProperty("hash").GetString()!;
        File.WriteAllText(copy, Review.Replace("return args.pr;", "return args.pr * 2;", StringComparison.Ordinal));
        var checkedCopy = await Invoke(null, "script", "check", copy);
        var badCheck = await Invoke("return (;", "script", "check", "--stdin");
        var saved = await Invoke(null, "script", "save", "review", "--from", copy, "--hash", hash);
        var stale = await Invoke(null, "script", "save", "review", "--from", copy, "--hash", hash);
        var deleted = await Invoke(null, "script", "delete", "review");
        var gone = await Invoke(null, "script", "show", "review");

        StringAssert.Contains(listed.Stdout, "\"name\":\"review\"");
        StringAssert.Contains(listed.Stdout, "\"scope\":\"project\"");
        StringAssert.Contains(listed.Stdout.Split('\n').Single(static line => line.Contains("\"name\":\"mine\"", StringComparison.Ordinal)), "\"scope\":\"global\"", "a script of yours is not a sample");
        StringAssert.Contains(declared.Stdout, "declare function workflow(name: \\\"review\\\", args: { pr: number; depth?: string }): Promise<unknown>;");
        StringAssert.StartsWith(copy, Path.Combine(root.Path, "home", "scratchpad", "scripts"));
        Assert.AreEqual(AltaExitCodes.Success, checkedCopy.ExitCode, checkedCopy.Transcript);
        StringAssert.Contains(checkedCopy.Stdout, "\"valid\":true");
        Assert.AreNotEqual(AltaExitCodes.Success, badCheck.ExitCode);
        StringAssert.Contains(badCheck.Stdout, "\"valid\":false");
        Assert.AreEqual(AltaExitCodes.Success, saved.ExitCode, saved.Transcript);
        StringAssert.Contains(stale.Transcript, "script.saveRefused");
        Assert.AreEqual(AltaExitCodes.Success, deleted.ExitCode, deleted.Transcript);
        StringAssert.Contains(gone.Transcript, "script.notFound");
    }

    [TestMethod]
    public void AScriptOfYoursLimitedToSpaces_IsFoundOnlyThere_AndAProjectScriptEverywhere()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        var options = new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "home") };
        Directory.CreateDirectory(options.GlobalRoot);
        File.WriteAllText(Path.Combine(options.GlobalRoot, "config.toml"), "[scripts.spaces]\nreview = [\"work\"]\nlocal = [\"work\"]\n");
        library.Save("review", CodeModeScriptScope.Global, Review, null, null);
        library.Save("local", CodeModeScriptScope.Project, "return 1;", project, null);
        var store = new CodeAltaConfigStore(options);
        var home = SpaceFilter.Load(store, "home");
        var work = SpaceFilter.Load(store, "work");

        CollectionAssert.AreEqual(new[] { "local" }, library.List(project, home).Select(static script => script.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "local", "review" }, library.List(project, work).Select(static script => script.Name).ToArray());
        Assert.IsNull(library.Find("review", project, home));
        Assert.IsNotNull(library.Find("review", project, work));
        Assert.IsNotNull(library.Find("review", project), "without a space, every script");
        var prompt = CodeModeScriptRunPrompt.Build(library, "review", """{"pr":1}""", null, project, home, out var problem);
        Assert.IsNull(prompt);
        StringAssert.Contains(problem, "The script 'review' is not available in the space 'home'");
    }

    [TestMethod]
    public void TheCodeThePromptAsksFor_IsARunOfTheScript_AndOtherCodeIsNot()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        library.Save("review", CodeModeScriptScope.Project, Review, project, null);
        var prompt = CodeModeScriptRunPrompt.Build(library, "review", """{"pr":1,"depth":"a; b"}""", null, project, out _)!.ReplaceLineEndings("\n");
        var code = prompt[(prompt.IndexOf("```js\n", StringComparison.Ordinal) + 6)..prompt.LastIndexOf("\n```", StringComparison.Ordinal)];

        Assert.DoesNotContain("yield_ms", code);
        StringAssert.Contains(prompt, "end the turn");
        StringAssert.Contains(prompt, "as a prompt");
        Assert.IsTrue(CodeModeScriptRunPrompt.IsRunOfScript(code), code);
        Assert.IsTrue(CodeModeScriptRunPrompt.IsRunOfScript("```js\n" + code + "\n```"), "as a model may send it");
        Assert.IsTrue(CodeModeScriptRunPrompt.IsRunOfScript(code.Replace("\n", "\r\n", StringComparison.Ordinal)));
        Assert.IsFalse(CodeModeScriptRunPrompt.IsRunOfScript("const r = await workflow(\"review\", {});\nreturn r;"));
        Assert.IsFalse(CodeModeScriptRunPrompt.IsRunOfScript("present(\"x\");\nreturn await workflow(\"review\", {});"));
    }

    [TestMethod]
    public void TheEventThatStartedARun_ReachesAScriptAsAnObject_OrAsItsText()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        library.Save("onboard", CodeModeScriptScope.Project, """
            export const meta = { name: "onboard", params: { event: { type: "object" } } };
            return args.event;
            """, project, null);
        library.Save("triage", CodeModeScriptScope.Project, """
            export const meta = { name: "triage", params: { event: { type: "string" } } };
            return args.event;
            """, project, null);
        library.Save("untyped", CodeModeScriptScope.Project, """
            export const meta = { name: "untyped", params: { event: { description: "What started the run" } } };
            return args.event;
            """, project, null);

        var started = "\n\n---\nThis automation was started by the Project trigger (project): Added.";
        var asObject = CodeModeScriptRunPrompt.Build(library, "onboard", null, started, """{"on":"added","slug":"alpha"}""", project, null, out var problem);
        Assert.IsNotNull(asObject, problem);
        StringAssert.Contains(asObject, """workflow("onboard", {"event":{"on":"added","slug":"alpha"}})""");

        // Without an object, or with what is not one, the script gets the text that follows the prompt.
        var asText = CodeModeScriptRunPrompt.Build(library, "triage", null, started, "[1]", project, null, out problem);
        Assert.IsNotNull(asText, problem);
        StringAssert.Contains(asText, "\"event\":\"This automation was started by the Project trigger (project): Added.\"");
        // A script that explicitly declares event as a string keeps getting text even when structured eventJson is available.
        var stringWithObject = CodeModeScriptRunPrompt.Build(library, "triage", null, started, """{"kind":"pull_request","number":42}""", project, null, out problem);
        Assert.IsNotNull(stringWithObject, problem);
        StringAssert.Contains(stringWithObject, "\"event\":\"This automation was started by the Project trigger (project): Added.\"");
        const string repositoryEvent = """{"kind":"issue","number":42}""";
        StringAssert.Contains(CodeModeScriptRunPrompt.Build(library, "untyped", null, "---\nIssue #42", repositoryEvent, project, null, true, out _),
            """{"event":"Issue #42"}""");
        StringAssert.Contains(CodeModeScriptRunPrompt.Build(library, "untyped", null, "---\nIssue #42", repositoryEvent, project, null, out _),
            """{"event":{"kind":"issue","number":42}}""");
        // Arguments that give the event themselves keep it.
        StringAssert.Contains(CodeModeScriptRunPrompt.Build(library, "onboard", """{"event":{"slug":"fixed"}}""", started, """{"slug":"alpha"}""", project, null, out _),
            "\"slug\":\"fixed\"");
    }

    [TestMethod]
    public async Task AltaScriptRun_FromATerminalWhoseCodeAltaEndsWithTheCommand_IsRefusedWithWhatToDoInstead()
    {
        using var root = TestTempDirectory.Create();
        var (library, project) = Create(root.Path);
        library.Save("review", CodeModeScriptScope.Project, Review, project, null);
        await using var runs = new CodeModeRunRegistry(null);
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, new AltaServiceCollection()
            .Add(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "home") }).Add(registry).Add(library).Add(runs));

        var refused = await dispatcher.InvokeAsync(["script", "run", "review", "--arg", "pr=1"], caller: AltaCallerIdentity.Cli, cwd: project);

        Assert.AreEqual(AltaExitCodes.Unsupported, refused.ExitCode, refused.Transcript);
        StringAssert.Contains(refused.Transcript, "script.noSessionHost");
        StringAssert.Contains(refused.Transcript, "the Workflows tab of CodeAlta Desktop");
    }

    [TestMethod]
    public void ScriptArguments_AreJson_UnlessTheParameterIsAString()
    {
        var script = new CodeModeLibraryScript("q", CodeModeScriptScope.Global, "q.js", "h", CodeAlta.CodeMode.CodeModeSource.Prepare(
            """export const meta = { name: "q", params: { question: { type: "string" }, angles: { type: "integer" }, kinds: { type: "array" } } }; return 1;"""));

        Assert.IsNull(BuiltInAltaCommandContributor.ScriptArguments(script, ["question=42", "angles=3", "kinds=[\"a\",\"b\"]", "other=not json"], out var json));
        Assert.AreEqual("""{"question":"42","angles":3,"kinds":["a","b"],"other":"not json"}""", json);
        StringAssert.Contains(BuiltInAltaCommandContributor.ScriptArguments(script, ["angles"], out _), "--arg takes `<key>=<value>`");
    }

    [TestMethod]
    public void ProjectRootOf_FindsTheNearestFolderWithAltaOrGit()
    {
        using var root = TestTempDirectory.Create();
        var (_, project) = Create(root.Path);
        var deep = Directory.CreateDirectory(Path.Combine(project, "src", "app")).FullName;

        Assert.AreEqual(project, CodeModeScriptLibrary.ProjectRootOf(deep));
        Assert.IsNull(CodeModeScriptLibrary.ProjectRootOf(null));
    }

    private static (CodeModeScriptLibrary Library, string Project) Create(string root)
    {
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        return (new CodeModeScriptLibrary(new CatalogOptions { GlobalRoot = Path.Combine(root, "home") }), project);
    }
}
