using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.CodeMode;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AltaScriptBindingTests
{
    private static (AltaCommandDispatcher Dispatcher, AltaScriptBinding Binding) Create(string globalRoot)
    {
        var registry = new AltaCommandRegistry();
        var services = new AltaServiceCollection().Add(new CatalogOptions { GlobalRoot = globalRoot }).Add(registry);
        var dispatcher = new AltaCommandDispatcher(registry, services);
        return (dispatcher, new AltaScriptBinding(dispatcher.Describe(AltaCallerIdentity.Cli, globalRoot), runsCommandLines: true));
    }

    private static Task<CodeModeRunResult> RunAsync(AltaCommandDispatcher dispatcher, AltaScriptBinding binding, string code)
        => new CodeModeHost(new CodeModeApi(binding.Functions), new CodeModeScriptCache())
            .RunAsync(CodeModeSource.Prepare(code), new AltaScriptCallHandler(dispatcher, binding, AltaCallerIdentity.Cli with { ScriptRunId = "run-test" }, null));

    [TestMethod]
    public void TheTree_BecomesFunctions_WithoutOlderNames()
    {
        using var root = TestTempDirectory.Create();
        var (_, binding) = Create(root.Path);
        var paths = binding.Functions.Select(static function => function.Path).ToHashSet(StringComparer.Ordinal);

        Assert.IsTrue(paths.Contains("alta.prompt.list"));
        Assert.IsTrue(paths.Contains("alta.prompt.create"));
        Assert.IsTrue(paths.Contains("alta.ask"), "a command that queues for the user is a command too");
        Assert.IsFalse(paths.Contains("alta.note.get"), "older names are left out");
        var declarations = new CodeModeApi(binding.Functions).Declarations;
        StringAssert.Contains(declarations, "declare const alta: {");
        StringAssert.Contains(declarations, "prompt: {");
    }

    [TestMethod]
    public async Task AScript_CallsCommandsWithAnObject_AndReceivesTheirRecords()
    {
        using var root = TestTempDirectory.Create();
        var (dispatcher, binding) = Create(root.Path);

        var result = await RunAsync(dispatcher, binding, """
            await alta.prompt.create({ promptId: "reviewer", scope: "global", stdin: "Review the changes." });
            const shown = await alta.prompt.show({ promptId: "reviewer", scope: "global" });
            return { type: shown.type, content: shown.content, version: shown.version, correlationId: shown.correlationId };
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        Assert.AreEqual("alta.prompt", value.RootElement.GetProperty("type").GetString());
        StringAssert.Contains(value.RootElement.GetProperty("content").GetString(), "Review the changes.");
        Assert.IsFalse(value.RootElement.TryGetProperty("version", out _), "the envelope fields of a record are left out");
        Assert.IsFalse(value.RootElement.TryGetProperty("correlationId", out _));
    }

    [TestMethod]
    public async Task AScript_AuthorsAnArtifact_FromItsCreationToItsCheck()
    {
        using var root = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "home") };
        Directory.CreateDirectory(options.GlobalRoot);
        var projects = new ProjectCatalog(options);
        var contoso = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root.Path, "contoso")).FullName);
        var registry = new AltaCommandRegistry();
        var services = new AltaServiceCollection().Add(options).Add(projects).Add(registry)
            .Add(new CodeAlta.Artifacts.ArtifactService(new CodeAlta.Artifacts.ArtifactServiceOptions
            {
                Types = static () => [new(CodeAlta.Plugin.Artifacts.PageArtifactType.Contribution, "artifacts")],
            }));
        var dispatcher = new AltaCommandDispatcher(registry, services);
        var binding = new AltaScriptBinding(dispatcher.Describe(AltaCallerIdentity.Cli, options.GlobalRoot), runsCommandLines: true);

        // Every command of an artifact is a function: a script does what an agent does one call at a time.
        var result = await RunAsync(dispatcher, binding, $$"""
            const project = "{{contoso.Slug}}";
            const created = await alta.artifact.create({ name: "q4-metrics", type: "page", title: "Q4 metrics", project });
            const page = JSON.stringify({ path: "index.html", content: "<!doctype html><title>Q4</title><h1>Q4</h1>" });
            const written = await alta.artifact.op({ ref: created.id, operation: "write-file", expectedRevision: created.revision, stdin: page });
            let conflict = null;
            try { await alta.artifact.op({ ref: created.id, operation: "write-file", expectedRevision: created.revision, stdin: page }); }
            catch (e) { conflict = e.code; }
            await alta.artifact.update({ ref: "q4-metrics", description: "Revenue and churn." });
            const thread = await alta.artifact.comment.add({ ref: "q4-metrics", body: "Check the legend." });
            await alta.artifact.comment.address({ ref: "q4-metrics", thread: thread.id });
            const check = await alta.artifact.check({ ref: created.id });
            const listed = await alta.artifact.list({ project });
            const shown = await alta.artifact.show({ ref: created.path });
            return {
              changed: written.changed, conflict, valid: check.valid, errors: check.errors.length,
              items: listed.filter((record) => record.type === "alta.artifact.item").map((record) => record.key),
              description: shown.description, sameArtifact: shown.id === created.id, moved: shown.revision !== created.revision,
            };
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        var answer = value.RootElement;
        Assert.AreEqual("index.html", answer.GetProperty("changed")[0].GetString());
        Assert.AreEqual("artifact.conflict", answer.GetProperty("conflict").GetString(), "A change of an artifact that moved since it was read is refused, with a code a script reads.");
        Assert.AreEqual((true, 0), (answer.GetProperty("valid").GetBoolean(), answer.GetProperty("errors").GetInt32()));
        Assert.AreEqual("q4-metrics", answer.GetProperty("items").EnumerateArray().Single().GetString());
        Assert.AreEqual(("Revenue and churn.", true, true), (answer.GetProperty("description").GetString(), answer.GetProperty("sameArtifact").GetBoolean(), answer.GetProperty("moved").GetBoolean()));
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(contoso.ProjectPath, "artifacts", "q4-metrics", "index.html")), "<h1>Q4</h1>");
    }

    [TestMethod]
    public async Task AScript_TakesAnArtifactFromItsCreationToItsExports_WithoutAWindow()
    {
        using var root = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "home") };
        Directory.CreateDirectory(options.GlobalRoot);
        var projects = new ProjectCatalog(options);
        var contoso = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root.Path, "contoso")).FullName);
        var fabrikam = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root.Path, "fabrikam")).FullName);
        var registry = new AltaCommandRegistry();
        var services = new AltaServiceCollection().Add(options).Add(projects).Add(registry)
            .Add(new CodeAlta.Artifacts.ArtifactService(new CodeAlta.Artifacts.ArtifactServiceOptions
            {
                Types = static () => [new(CodeAlta.Plugin.Artifacts.PageArtifactType.Contribution, "artifacts")],
                // The formats the built-in plugin brings, as a host gives them.
                Exporters = static () => [.. new CodeAlta.Plugin.Artifacts.ArtifactsPlugin().GetArtifactExporters().Select(static exporter => new CodeAlta.Artifacts.ArtifactExporterRegistration(exporter, "artifacts"))],
            }));
        var dispatcher = new AltaCommandDispatcher(registry, services);
        var binding = new AltaScriptBinding(dispatcher.Describe(AltaCallerIdentity.Cli, options.GlobalRoot), runsCommandLines: true);
        var output = Directory.CreateDirectory(Path.Combine(root.Path, "out")).FullName;
        string Js(string name) => JsonSerializer.Serialize(Path.Combine(output, name));

        // One script, no window and no person: the page, its tweaks, its check, its zip, a copy of it in another
        // project, and the formats for the people who have no CodeAlta.
        var result = await RunAsync(dispatcher, binding, $$"""
            const created = await alta.artifact.create({ name: "q4-metrics", type: "page", title: "Q4 metrics", project: "{{contoso.Slug}}" });
            const page = JSON.stringify({ path: "index.html", content: "<!doctype html><html><head><title>Q4</title><style>h1 { color: var(--tweak-accent, #2d72d2) }</style></head><body><h1>Q4</h1><p>Revenue and churn.</p></body></html>" });
            await alta.artifact.op({ ref: created.id, operation: "write-file", expectedRevision: created.revision, stdin: page });
            await alta.artifact.op({ ref: created.id, operation: "set-tweaks", stdin: JSON.stringify({ tweaks: [{ id: "accent", label: "Accent", kind: "color", default: "#2d72d2" }] }) });
            const check = await alta.artifact.check({ ref: created.id });
            const packed = await alta.artifact.pack({ ref: created.id, out: {{Js("q4-metrics.alta-artifact.zip")}} });
            const copy = await alta.artifact.unpack({ zip: packed.out, project: "{{fabrikam.Slug}}" });
            const html = await alta.artifact.export({ ref: created.id, format: "html", out: {{Js("q4.html")}} });
            const docx = await alta.artifact.export({ ref: created.id, format: "docx", out: {{Js("q4.docx")}} });
            let pdf;
            try { pdf = (await alta.artifact.export({ ref: created.id, format: "pdf", out: {{Js("q4.pdf")}} })).out; }
            catch (e) { pdf = "refused: " + e.message; }
            return { valid: check.valid, zip: packed.out, copy: [copy.scope, copy.path, String(copy.id === created.id)], html: html.out, docx: docx.out, pdf };
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        var answer = value.RootElement;
        Assert.IsTrue(answer.GetProperty("valid").GetBoolean());
        Assert.IsTrue(File.Exists(answer.GetProperty("zip").GetString()));
        // The copy is one that came from outside, of the same artifact, with what the script declared.
        var installed = Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", "q4-metrics");
        CollectionAssert.AreEqual(new[] { "installed", installed, "true" }, answer.GetProperty("copy").EnumerateArray().Select(static part => part.GetString()).ToArray());
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(installed, "artifact.json")), "\"accent\"");
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(installed, "index.html")), "<h1>Q4</h1>");
        // One HTML file that holds the page, and a Word document.
        StringAssert.Contains(await File.ReadAllTextAsync(answer.GetProperty("html").GetString()!), "Revenue and churn.");
        using (var docx = System.IO.Compression.ZipFile.OpenRead(answer.GetProperty("docx").GetString()!))
        {
            using var body = new StreamReader(docx.GetEntry("word/document.xml")!.Open());
            StringAssert.Contains(await body.ReadToEndAsync(), "Revenue and churn.");
        }

        // A PDF where a Chromium browser is installed: the refusal says so where there is none.
        var pdf = answer.GetProperty("pdf").GetString()!;
        if (pdf.StartsWith("refused: ", StringComparison.Ordinal)) StringAssert.Contains(pdf, "No Chromium browser");
        else CollectionAssert.AreEqual("%PDF-"u8.ToArray(), (await File.ReadAllBytesAsync(pdf)).Take(5).ToArray());
    }

    [TestMethod]
    public async Task AFailedCommand_ThrowsAnAltaErrorWithItsCode()
    {
        using var root = TestTempDirectory.Create();
        var (dispatcher, binding) = Create(root.Path);

        var result = await RunAsync(dispatcher, binding, """
            try { await alta.prompt.show({ promptId: "nope", scope: "global" }); return "no error"; }
            catch (e) { return [e.name, typeof e.code, e.data.exitCode > 0]; }
            """);

        Assert.AreEqual("""["AltaError","string",true]""", result.ValueJson, result.Error?.Message);
    }

    [TestMethod]
    public void AnUnknownProperty_IsRefusedWithTheNearestName()
    {
        using var root = TestTempDirectory.Create();
        var (_, binding) = Create(root.Path);

        Assert.IsFalse(binding.TryCreateCommandLine("alta.prompt.list", """{"scop":"global"}""", out _, out var error));

        Assert.AreEqual("TypeError", error!.Name);
        StringAssert.Contains(error.Message, "Did you mean `scope`?");
    }

    [TestMethod]
    public void Values_BecomeOptions_FlagsAndPositionalArguments()
    {
        using var root = TestTempDirectory.Create();
        var (_, binding) = Create(root.Path);

        Assert.IsTrue(binding.TryCreateCommandLine("alta.prompt.show", """{"promptId":"reviewer","system":true,"scope":"global"}""", out var line, out var error), error?.Message);

        CollectionAssert.AreEqual(new[] { "prompt", "show", "--system", "--scope=global", "--", "reviewer" }, line!.Arguments.ToArray());
        Assert.IsNull(line.Stdin);
    }

    [TestMethod]
    public void TheTree_AndItsAnnotations_AgreeWithEachOther()
    {
        using var root = TestTempDirectory.Create();
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, new AltaServiceCollection().Add(new CatalogOptions { GlobalRoot = root.Path }).Add(registry));
        var commands = dispatcher.Describe(AltaCallerIdentity.Cli, root.Path).ToDictionary(static command => command.Path, StringComparer.Ordinal);

        // A script is told what a command changes: every command declares its policy.
        var withoutPolicy = commands.Values.Where(static command => command.Policy is null).Select(static command => command.Path).ToArray();
        Assert.IsEmpty(withoutPolicy, "commands without a policy: " + string.Join(", ", withoutPolicy));

        // Each annotation names a command and its options as the tree has them, so the declarations never drift.
        foreach (var (path, annotation) in AltaScriptBinding.Annotations)
        {
            if (!commands.TryGetValue(path, out var command))
            {
                // A group exists only where its service or plugin is (`search`, `issue`, `job`, `mcp`): its whole
                // group is absent then, never one command of a group that is there.
                var group = path.Split(' ')[0];
                Assert.IsFalse(commands.Keys.Any(existing => existing.Split(' ')[0] == group), $"`{path}` is annotated but is not a command of `{group}`");
                continue;
            }

            var names = command.Options.Select(static option => option.Name).Concat(command.Arguments.Select(static argument => argument.Name)).ToHashSet(StringComparer.Ordinal);
            foreach (var name in annotation.Values.Keys.Concat(annotation.Required).Concat(annotation.Defaults.Keys))
            {
                Assert.IsTrue(names.Contains(name), $"`{path}` has no option or argument `{name}`");
            }

            if (annotation.Stdin != AltaStdinKind.None)
            {
                Assert.IsTrue(names.Contains("stdin"), $"`{path}` reads no stdin");
            }

            if (annotation.Result?.TrimEnd('[', ']') is { } result && !result.Contains('|', StringComparison.Ordinal) && result != "AltaRecord")
            {
                StringAssert.Contains(AltaScriptBinding.Types, $"interface {result} ", $"`{path}` answers `{result}`, which is not declared");
            }
        }
    }

    [TestMethod]
    public async Task APositionalValueThatStartsWithADash_IsAValue_NotAnOptionOfTheCommand()
    {
        using var root = TestTempDirectory.Create();
        var (dispatcher, binding) = Create(root.Path);

        // `prompt show --help` writes the help and succeeds: the value must reach the command as the id of a prompt.
        var result = await RunAsync(dispatcher, binding, """
            return await alta.prompt.show({ promptId: "--help", scope: "global" }).then(() => "ran as an option", (e) => e.name);
            """);

        Assert.AreEqual("\"AltaError\"", result.ValueJson, result.Error?.Message);
    }

    [TestMethod]
    public void WhatACommandTakes_IsWhatAScriptCanGive()
    {
        var binding = new AltaScriptBinding(
        [
            new AltaCommandDescriptor("pack add", "Adds.",
                [new AltaArgumentDescriptor("name", Optional: false, IsList: false), new AltaArgumentDescriptor(AltaArgumentDescriptor.RemainderName, Optional: true, IsList: true)],
                [
                    new AltaOptionDescriptor("optional", [], TakesValue: true) { ValueOptional = true },
                    new AltaOptionDescriptor("tag", ["t"], TakesValue: true),
                ]),
        ]);

        Assert.IsTrue(binding.TryCreateCommandLine("alta.pack.add", """{"name":"-n","rest":["--x","y"],"optional":true,"tag":["a","b"]}""", out var line, out var error), error?.Message);
        CollectionAssert.AreEqual(new[] { "pack", "add", "--optional", "--tag=a", "--tag=b", "--", "-n", "--x", "y" }, line!.Arguments.ToArray());

        Assert.IsTrue(binding.TryCreateCommandLine("alta.pack.add", """{"name":"n","optional":false}""", out line, out error), error?.Message);
        CollectionAssert.AreEqual(new[] { "pack", "add", "--optional=false", "--", "n" }, line!.Arguments.ToArray());

        Assert.IsFalse(binding.TryCreateCommandLine("alta.pack.add", """{"name":["a","b"]}""", out _, out error));
        StringAssert.Contains(error!.Message, "`name` takes one value, not an array");
        StringAssert.Contains(CodeModeDeclarations.RenderFunction(binding.Functions[0]), "optional?: boolean | string");
        Assert.IsFalse(binding.Contains(AltaScriptBinding.RunPath), "a binding gives command lines only when asked to");
    }

    [TestMethod]
    public async Task Run_RunsACommandLineAsItIs_AndGivesAllItWrote_AlsoWhenItFails()
    {
        using var root = TestTempDirectory.Create();
        var (dispatcher, binding) = Create(root.Path);

        var result = await RunAsync(dispatcher, binding, """
            const help = await alta.run({ args: ["prompt", "show", "--help"] });
            const asked = await alta.run({ args: ["prompt", "create", "reviewer", "--scope=global", "--stdin"], stdin: "Review." });
            const failed = await alta.run({ args: ["prompt", "show", "nope", "--scope=global"] });
            const refused = await alta.run({ args: "prompt list" }).catch((e) => e.name);
            return { help: help.output, helpRecords: help.records.length, created: asked.records[0].type, exitCode: failed.exitCode, error: failed.records[0].type, refused };
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        StringAssert.Contains(value.RootElement.GetProperty("help").GetString(), "Usage: alta prompt show");
        Assert.AreEqual(0, value.RootElement.GetProperty("helpRecords").GetInt32());
        StringAssert.StartsWith(value.RootElement.GetProperty("created").GetString(), "alta.prompt");
        Assert.AreNotEqual(0, value.RootElement.GetProperty("exitCode").GetInt32());
        Assert.AreEqual("alta.error", value.RootElement.GetProperty("error").GetString());
        Assert.AreEqual("TypeError", value.RootElement.GetProperty("refused").GetString());
        Assert.IsFalse(binding.IsReadOnly(AltaScriptBinding.RunPath), "a resumed script never reruns a command line by itself");
    }

    [TestMethod]
    public async Task EveryCommandAndEveryGroup_HasHelp_WhichIsWhatItsHelpOptionWrites()
    {
        using var root = TestTempDirectory.Create();
        var (dispatcher, binding) = Create(root.Path);

        var result = await RunAsync(dispatcher, binding, """
            return {
              command: await alta.prompt.show.help(),
              group: await alta.prompt.help(),
              all: await alta.help(),
              kind: typeof alta.prompt.show,
              missing: await alta.nope.help().catch((e) => e.name),
            };
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        StringAssert.StartsWith(value.RootElement.GetProperty("command").GetString(), "Usage: alta prompt show");
        StringAssert.StartsWith(value.RootElement.GetProperty("group").GetString(), "Usage: alta prompt");
        StringAssert.Contains(value.RootElement.GetProperty("group").GetString(), "show");
        StringAssert.StartsWith(value.RootElement.GetProperty("all").GetString(), "Usage: alta ");
        Assert.AreEqual("function", value.RootElement.GetProperty("kind").GetString(), "a command that has help is still called as before");
        Assert.AreEqual("TypeError", value.RootElement.GetProperty("missing").GetString());
        Assert.IsTrue(binding.IsReadOnly(AltaScriptBinding.HelpPath), "a help changes nothing: a resumed script reads it again");
        // The words of a command are its own, whatever its function is named in camelCase.
        Assert.IsTrue(binding.TryCreateCommandLine(AltaScriptBinding.HelpPath, """{"of":"alta.prompt.show"}""", out var line, out var error), error?.Message);
        CollectionAssert.AreEqual(new[] { "prompt", "show", "--help" }, line!.Arguments.ToArray());
    }

    [TestMethod]
    public void WhatACommandWroteThatIsNoRecord_IsItsText_NeverAnEmptyResult()
    {
        var text = AltaScriptBinding.ReadResult(new AltaCommandResult { ExitCode = 0, Stdout = "Three items\n- a\n", Stderr = string.Empty, CorrelationId = "c", Duration = TimeSpan.Zero }, "plugin report");
        var none = AltaScriptBinding.ReadResult(new AltaCommandResult { ExitCode = 0, Stdout = """{"type":"alta.result","version":1}""" + "\n", Stderr = string.Empty, CorrelationId = "c", Duration = TimeSpan.Zero }, "notes clear");

        var json = AltaScriptBinding.ReadResult(new AltaCommandResult { ExitCode = 0, Stdout = "{\"ok\":true}\n", Stderr = string.Empty, CorrelationId = "c", Duration = TimeSpan.Zero }, "plugin report");

        Assert.AreEqual("\"Three items\\n- a\"", text.ValueJson);
        Assert.AreEqual("\"{\\u0022ok\\u0022:true}\"", json.ValueJson, "JSON that is no record of alta is what the command wrote, too");
        Assert.IsNull(none.ValueJson);
    }

    [TestMethod]
    public void SessionDelete_TellsAScriptToNameEverySessionInOneCall_AndTakesThemAsAnArray()
    {
        using var root = TestTempDirectory.Create();
        var (_, binding) = Create(root.Path);
        var delete = binding.Functions.Single(static function => function.Path == "alta.session.delete");

        // Each call asks on a card of its own: a script that loops over the sessions would ask the user once per session.
        StringAssert.Contains(delete.Description!, "in one call");
        using var schema = JsonDocument.Parse(delete.InputSchemaJson!);
        var sessionId = schema.RootElement.GetProperty("properties").GetProperty("sessionId");
        Assert.AreEqual("array", sessionId.GetProperty("type").GetString());
        StringAssert.Contains(sessionId.GetProperty("description").GetString(), "in one call");

        Assert.IsTrue(binding.TryCreateCommandLine("alta.session.delete", """{"sessionId":["a","b"]}""", out var line, out var error), error?.Message);
        CollectionAssert.AreEqual(new[] { "session", "delete", "--", "a", "b" }, line!.Arguments.ToArray());
    }

    [TestMethod]
    public void AMissingRequiredArgument_IsRefusedBeforeTheCommandRuns()
    {
        using var root = TestTempDirectory.Create();
        var (_, binding) = Create(root.Path);

        Assert.IsFalse(binding.TryCreateCommandLine("alta.prompt.show", "{}", out _, out var error));

        StringAssert.Contains(error!.Message, "missing `promptId`");
    }

    [TestMethod]
    public void ArchivePolicyCommands_TakeListsAndNumbersInCodeMode()
    {
        using var root = TestTempDirectory.Create();
        var (_, binding) = Create(root.Path);

        Assert.IsTrue(binding.TryCreateCommandLine("alta.session.archivePolicy.add", """
            {"label":["audit","pr-review"],"automation":["Nightly review"],"olderThanDays":7,"keepLast":10,"project":"site"}
            """, out var added, out var error), error?.Message);
        CollectionAssert.AreEqual(
            new[] { "session", "archive-policy", "add", "--label=audit", "--label=pr-review", "--automation=Nightly review", "--older-than-days=7", "--keep-last=10", "--project=site" },
            added!.Arguments.ToArray());

        Assert.IsTrue(binding.TryCreateCommandLine("alta.session.archivePolicy.remove", """{"number":2}""", out var removed, out error), error?.Message);
        CollectionAssert.AreEqual(new[] { "session", "archive-policy", "remove", "--", "2" }, removed!.Arguments.ToArray());
        Assert.IsFalse(binding.TryCreateCommandLine("alta.session.archivePolicy.remove", "{}", out _, out error));
        StringAssert.Contains(error!.Message, "missing `number`");
        Assert.IsTrue(binding.TryCreateCommandLine("alta.session.archivePolicy.list", "{}", out var listed, out error), error?.Message);
        CollectionAssert.AreEqual(new[] { "session", "archive-policy", "list" }, listed!.Arguments.ToArray());
    }

    [TestMethod]
    public void ArtifactCommands_AcceptJsonObjectStdinAndRepeatableOptionsInCodeMode()
    {
        using var root = TestTempDirectory.Create();
        var registry = new AltaCommandRegistry();
        var services = new AltaServiceCollection()
            .Add(new CatalogOptions { GlobalRoot = root.Path })
            .Add(new CodeAlta.Artifacts.ArtifactService(new() { Types = static () => [] }))
            // `artifact open` and `artifact view` are commands of a host with a window only.
            .Add<IAltaArtifactView>(new NoArtifactWindow())
            .Add<IAltaArtifactLiveViews>(new NoArtifactWindow())
            .Add(registry);
        var dispatcher = new AltaCommandDispatcher(registry, services);
        var described = dispatcher.Describe(AltaCallerIdentity.Cli, root.Path);
        var commands = described.ToDictionary(static c => c.Path, StringComparer.Ordinal);
        foreach (var (path, annotation) in AltaScriptBinding.Annotations.Where(static p => p.Key.StartsWith("artifact ", StringComparison.Ordinal)))
        {
            Assert.IsTrue(commands.TryGetValue(path, out var command), $"Annotated artifact command `{path}` not found in command tree.");
            var names = command!.Options.Select(static o => o.Name).Concat(command.Arguments.Select(static a => a.Name)).ToHashSet(StringComparer.Ordinal);
            foreach (var name in annotation.Values.Keys.Concat(annotation.Required).Concat(annotation.Defaults.Keys))
                Assert.IsTrue(names.Contains(name), $"`{path}` has no option or argument `{name}`.");
            if (annotation.Stdin != AltaStdinKind.None)
                Assert.IsTrue(names.Contains("stdin"), $"`{path}` reads no stdin.");
        }
        var binding = new AltaScriptBinding(described, runsCommandLines: true);

        Assert.IsTrue(binding.TryCreateCommandLine("alta.artifact.op", """
            {"ref":"my-deck","operation":"insert-slide","expectedRevision":"rev-1","stdin":{"layout":"two-column","title":"Overview"}}
            """, out var opLine, out var opErr), opErr?.Message);
        CollectionAssert.AreEqual(new[] { "artifact", "op", "--expected-revision=rev-1", "--stdin", "--", "my-deck", "insert-slide" }, opLine!.Arguments.ToArray());
        Assert.AreEqual("""{"layout":"two-column","title":"Overview"}""", opLine.Stdin);

        Assert.IsTrue(binding.TryCreateCommandLine("alta.artifact.create", """
            {"name":"q4-deck","type":"slides","label":["q4","exec"],"use":["theme=acme-ds"],"stdin":{"theme":"editorial-dark"}}
            """, out var createLine, out var createErr), createErr?.Message);
        CollectionAssert.AreEqual(
            new[] { "artifact", "create", "--type=slides", "--label=q4", "--label=exec", "--use=theme=acme-ds", "--stdin", "--", "q4-deck" },
            createLine!.Arguments.ToArray());
        Assert.AreEqual("""{"theme":"editorial-dark"}""", createLine.Stdin);

        Assert.IsTrue(binding.TryCreateCommandLine("alta.artifact.export", """
            {"ref":"q4-deck","format":"pptx","out":"out/deck.pptx","stdin":{"profile":"editable","includeNotes":false}}
            """, out var exportLine, out var exportErr), exportErr?.Message);
        CollectionAssert.AreEqual(
            new[] { "artifact", "export", "--format=pptx", "--out=out/deck.pptx", "--stdin", "--", "q4-deck" },
            exportLine!.Arguments.ToArray());
        Assert.AreEqual("""{"profile":"editable","includeNotes":false}""", exportLine.Stdin);

        var opFn = binding.Functions.Single(static f => f.Path == "alta.artifact.op");
        Assert.AreEqual("ArtifactOperation", opFn.ResultType);
        Assert.IsFalse((opFn.InputSchemaJson ?? "").Contains("\"stdin\":{\"type\":\"string\"", StringComparison.Ordinal), "JSON stdin must accept plain JS objects, not only strings.");
    }

    // Stands for a host with a window, so that its commands are in the tree: no test here runs them.
    private sealed class NoArtifactWindow : IAltaArtifactView, IAltaArtifactLiveViews
    {
        public bool Show(string folder, string? title, string? projectId, string? callerSessionId) => false;

        public ValueTask<IReadOnlyList<ArtifactLiveViewInfo>> ListAsync(string? callerSessionId, CancellationToken cancellationToken)
            => ValueTask.FromResult<IReadOnlyList<ArtifactLiveViewInfo>>([]);

        public ValueTask<ArtifactLiveViewState?> GetStateAsync(string folder, string? callerSessionId, CancellationToken cancellationToken)
            => ValueTask.FromResult<ArtifactLiveViewState?>(null);

        public ValueTask<ArtifactLiveViewState?> WaitUntilOpenAsync(string folder, TimeSpan timeout, string? callerSessionId, CancellationToken cancellationToken)
            => ValueTask.FromResult<ArtifactLiveViewState?>(null);

        public ValueTask<ArtifactLiveViewActionResult> InvokeAsync(string folder, string action, string? inputJson, TimeSpan timeout, string? callerSessionId, CancellationToken cancellationToken)
            => ValueTask.FromResult(new ArtifactLiveViewActionResult("notOpen"));

        public ValueTask<ArtifactLiveViewActionResult> CloseAsync(string folder, TimeSpan timeout, string? callerSessionId, CancellationToken cancellationToken)
            => ValueTask.FromResult(new ArtifactLiveViewActionResult("notOpen"));
    }
}
