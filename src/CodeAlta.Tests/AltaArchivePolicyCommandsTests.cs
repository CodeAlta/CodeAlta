using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;

namespace CodeAlta.Tests;

/// <summary>
/// Tests of <c>alta session archive-policy</c>: the policies of the user's file change only where a window tells the user,
/// and those of a project are written in the file of the project.
/// </summary>
[TestClass]
public sealed class AltaArchivePolicyCommandsTests
{
    private static readonly AltaCallerIdentity Agent = new() { Kind = "agent", SourceSessionId = "session-1" };

    [TestMethod]
    public async Task AnAgent_AddsListsAndRemovesAPolicyOfTheUser_AndTheWindowIsToldOfEachChange()
    {
        using var fixture = Fixture.Create();
        var added = Changed(await fixture.OkAsync("session", "archive-policy", "add", "--label", "audit,pr-review", "--older-than-days", "7"));
        Assert.AreEqual(("added", 1, "user"), (added.GetProperty("change").GetString(), added.GetProperty("number").GetInt32(), added.GetProperty("scope").GetString()));
        CollectionAssert.AreEqual(new[] { "audit", "pr-review" }, Texts(added, "labels"));
        Assert.AreEqual("alta session archive-policy remove 1", added.GetProperty("undo").GetString());
        var store = new CodeAltaConfigStore(fixture.Options);
        Assert.AreEqual(TimeSpan.FromDays(7), store.LoadGlobalSessionArchivePolicies().Single().OlderThan);

        var told = fixture.Settings.Announced.Single();
        Assert.AreEqual(("sessions.archive_policies", "[]", AltaSettingOrigins.Agent, "session-1"), (told.Id, told.Previous, told.Origin.Kind, told.Origin.SessionId));
        Assert.AreEqual("""[{"labels":["audit","pr-review"],"automations":[],"olderThanDays":7,"keepLast":null,"applied":true}]""", told.Value);

        // The same policy again changes nothing, and says nothing to the window.
        var again = Changed(await fixture.OkAsync("session", "archive-policy", "add", "--label", "pr-review", "--label", "audit", "--older-than-days", "7"));
        Assert.AreEqual(("unchanged", 1), (again.GetProperty("change").GetString(), again.GetProperty("number").GetInt32()));
        Assert.HasCount(1, fixture.Settings.Announced);

        await fixture.OkAsync("session", "archive-policy", "add", "--automation", "Nightly review", "--keep-last", "10");
        var listed = Records(await fixture.OkAsync("session", "archive-policy", "list")).Where(static line => Type(line) == "alta.session.archive_policy").ToArray();
        Assert.HasCount(2, listed);
        Assert.AreEqual((2, true, 10), (listed[1].GetProperty("number").GetInt32(), listed[1].GetProperty("applied").GetBoolean(), listed[1].GetProperty("keepLast").GetInt32()));
        CollectionAssert.AreEqual(new[] { "Nightly review" }, Texts(listed[1], "automations"));

        var removed = Changed(await fixture.OkAsync("session", "archive-policy", "remove", "1"));
        Assert.AreEqual("removed", removed.GetProperty("change").GetString());
        Assert.AreEqual("alta session archive-policy add --label audit,pr-review --older-than-days 7", removed.GetProperty("undo").GetString());
        Assert.HasCount(3, fixture.Settings.Announced);
        CollectionAssert.AreEqual(new[] { "Nightly review" }, store.LoadGlobalSessionArchivePolicies().Single().Automations.ToArray());
        await fixture.FailsAsync(AltaExitCodes.NotFound, "archivePolicy.notFound", "session", "archive-policy", "remove", "2");
    }

    [TestMethod]
    public async Task ThePoliciesOfTheUser_AreNotChanged_WhereNoWindowTellsTheUser_OrWhereAgentsMayNot()
    {
        using (var headless = Fixture.Create(service: false))
        {
            await headless.FailsAsync(AltaExitCodes.ServiceUnavailable, "settings.unavailable", "session", "archive-policy", "add", "--label", "audit", "--keep-last", "3");
            await headless.FailsAsync(AltaExitCodes.ServiceUnavailable, "settings.unavailable", "session", "archive-policy", "remove", "1");
            Assert.IsFalse(File.Exists(headless.Options.ConfigPath));
            // What is read, and the file of a project, need no window.
            await headless.OkAsync("session", "archive-policy", "list");
            var added = Changed(await headless.OkAsync("session", "archive-policy", "add", "--label", "audit", "--keep-last", "3", "--project", headless.ProjectId));
            Assert.AreEqual(("project", headless.ProjectId), (added.GetProperty("scope").GetString(), added.GetProperty("projectId").GetString()));
        }

        using var fixture = Fixture.Create();
        fixture.Settings.Agents = AltaSettingAccess.Read;
        await fixture.FailsAsync(AltaExitCodes.PolicyDenied, "settings.readOnly", "session", "archive-policy", "add", "--label", "audit", "--keep-last", "3");
        Assert.IsFalse(File.Exists(fixture.Options.ConfigPath));
        Assert.HasCount(0, fixture.Settings.Announced);
    }

    [TestMethod]
    public async Task AProjectWhoseFileIsTheFileOfTheUser_IsGuardedAndToldAsTheUserFile()
    {
        // The profile is the `.alta` folder of the project, as it is for a project that is the home folder.
        using (var headless = Fixture.Create(service: false, profileInProject: true))
        {
            await headless.FailsAsync(AltaExitCodes.ServiceUnavailable, "settings.unavailable", "session", "archive-policy", "add", "--label", "audit", "--keep-last", "3", "--project", headless.ProjectId);
            await headless.FailsAsync(AltaExitCodes.ServiceUnavailable, "settings.unavailable", "session", "archive-policy", "remove", "1", "--project", headless.ProjectId);
            Assert.IsFalse(File.Exists(headless.Options.ConfigPath));
        }

        using var fixture = Fixture.Create(profileInProject: true);
        fixture.Settings.Agents = AltaSettingAccess.Read;
        await fixture.FailsAsync(AltaExitCodes.PolicyDenied, "settings.readOnly", "session", "archive-policy", "add", "--label", "audit", "--keep-last", "3", "--project", fixture.ProjectId);
        Assert.IsFalse(File.Exists(fixture.Options.ConfigPath));
        fixture.Settings.Agents = AltaSettingAccess.ReadWrite;
        var added = Changed(await fixture.OkAsync("session", "archive-policy", "add", "--label", "audit", "--keep-last", "3", "--project", fixture.ProjectId));
        Assert.AreEqual("user", added.GetProperty("scope").GetString());
        Assert.AreEqual("sessions.archive_policies", fixture.Settings.Announced.Single().Id);
        Assert.HasCount(1, new CodeAltaConfigStore(fixture.Options).LoadGlobalSessionArchivePolicies());
    }

    [TestMethod]
    public async Task APolicyOfAProject_IsWrittenInItsFile_AndTheWindowIsNotTold()
    {
        using var fixture = Fixture.Create();
        var added = Changed(await fixture.OkAsync("session", "archive-policy", "add", "--label", "sre", "--older-than-days", "3", "--keep-last", "5", "--project", fixture.ProjectId));
        Assert.AreEqual($"alta session archive-policy remove 1 --project {fixture.ProjectId}", added.GetProperty("undo").GetString());
        var store = new CodeAltaConfigStore(fixture.Options);
        var policy = store.LoadProjectSessionArchivePolicies(fixture.ProjectRoot).Single();
        Assert.AreEqual((TimeSpan.FromDays(3), 5), (policy.OlderThan!.Value, policy.KeepLast!.Value));
        Assert.HasCount(0, store.LoadGlobalSessionArchivePolicyEntries());
        Assert.HasCount(0, fixture.Settings.Announced);

        Assert.HasCount(0, Records(await fixture.OkAsync("session", "archive-policy", "list")).Where(static line => Type(line) == "alta.session.archive_policy").ToArray());
        var listed = Records(await fixture.OkAsync("session", "archive-policy", "list", "--project", fixture.ProjectId)).Single(static line => Type(line) == "alta.session.archive_policy");
        Assert.AreEqual("project", listed.GetProperty("scope").GetString());
        await fixture.OkAsync("session", "archive-policy", "remove", "1", "--project", fixture.ProjectId);
        Assert.HasCount(0, store.LoadProjectSessionArchivePolicies(fixture.ProjectRoot));
        await fixture.FailsAsync(AltaExitCodes.NotFound, "project.notFound", "session", "archive-policy", "list", "--project", "no-such-project");
    }

    [TestMethod]
    public async Task APolicy_ThatWouldArchiveWhatNobodyChose_IsRefused_AndAListSaysWhyAPolicyIsNotApplied()
    {
        using var fixture = Fixture.Create();
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingSessions", "session", "archive-policy", "add", "--older-than-days", "7");
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingWhen", "session", "archive-policy", "add", "--label", "audit");
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.invalidNumber", "session", "archive-policy", "add", "--label", "audit", "--older-than-days", "soon");
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.invalidPolicy", "session", "archive-policy", "add", "--label", "audit", "--older-than-days", "0");
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.invalidPolicy", "session", "archive-policy", "add", "--label", "audit", "--keep-last", "10001");
        await fixture.FailsAsync(AltaExitCodes.Usage, "label.invalid", "session", "archive-policy", "add", "--label", "Not a label!", "--keep-last", "3");
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.invalidNumber", "session", "archive-policy", "remove", "first");
        Assert.IsFalse(File.Exists(fixture.Options.ConfigPath));
        Assert.HasCount(0, fixture.Settings.Announced);

        File.WriteAllText(fixture.Options.ConfigPath, "[[sessions.archive_policies]]\nlabels = [\"audit\"]\n");
        var listed = Records(await fixture.OkAsync("session", "archive-policy", "list")).Single(static line => Type(line) == "alta.session.archive_policy");
        Assert.IsFalse(listed.GetProperty("applied").GetBoolean());
        StringAssert.Contains(listed.GetProperty("problem").GetString(), "older_than_days");
        // What is not applied is removed like another policy, and cannot be added again as it was.
        var removed = Changed(await fixture.OkAsync("session", "archive-policy", "remove", "1"));
        Assert.IsFalse(removed.TryGetProperty("undo", out var undo) && undo.ValueKind != JsonValueKind.Null);

        File.WriteAllText(fixture.Options.ConfigPath, "[[sessions.archive_policies]\n");
        await fixture.FailsAsync(AltaExitCodes.Failure, "config.invalid", "session", "archive-policy", "list");
        await fixture.FailsAsync(AltaExitCodes.Failure, "config.invalid", "session", "archive-policy", "add", "--label", "audit", "--keep-last", "3");
    }

    [TestMethod]
    public async Task TheCommands_AreDeclared_AndASandboxedSessionOnlyLists()
    {
        using var fixture = Fixture.Create();
        var policies = Records(await fixture.OkAsync("tool", "list", "--detailed"))
            .Where(static line => line.TryGetProperty("path", out var path) && path.GetString()!.StartsWith("session archive-policy ", StringComparison.Ordinal))
            .ToDictionary(static line => line.GetProperty("path").GetString()!, static line => line.GetProperty("isMutating").GetBoolean());
        CollectionAssert.AreEquivalent(new[] { "session archive-policy list", "session archive-policy add", "session archive-policy remove" }, policies.Keys.ToArray());
        Assert.IsTrue(policies["session archive-policy add"] && policies["session archive-policy remove"]);
        Assert.IsFalse(policies["session archive-policy list"]);
        Assert.IsTrue(AltaSandboxGate.Allows("alta session archive-policy list"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta session archive-policy add"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta session archive-policy remove"));
        StringAssert.Contains((await fixture.OkAsync("session", "archive-policy", "add", "--help")).Stdout, "only when the user asks for it");
    }

    private static JsonElement Changed(AltaCommandResult result) => Records(result).Single(static line => Type(line) == "alta.session.archive_policy.changed");

    private static string[] Texts(JsonElement record, string name) => [.. record.GetProperty(name).EnumerateArray().Select(static item => item.GetString()!)];

    private static string Type(JsonElement line) => line.TryGetProperty("type", out var type) ? type.GetString() ?? "" : "";

    private static List<JsonElement> Records(AltaCommandResult result)
    {
        var values = new List<JsonElement>();
        foreach (var line in (result.Stdout + "\n" + result.Stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            using var document = JsonDocument.Parse(line);
            values.Add(document.RootElement.Clone());
        }

        return values;
    }

    // The settings as the commands see them: the archive policies, a list of items agents may change unless a test says otherwise.
    private sealed class FakeSettings : IAltaSettings
    {
        public string Agents { get; set; } = AltaSettingAccess.ReadWrite;

        public List<(string Id, string Value, string Previous, AltaSettingOrigin Origin)> Announced { get; } = [];

        public IReadOnlyList<AltaSettingDescriptor> List() =>
        [
            new("sessions.archive_policies", "Archive policies", null, "storage", "Advanced › Storage", "Automatic cleanup", AltaSettingKinds.Collection, [], null, null, null, Agents, [])
            {
                ManagedBy = "alta session archive-policy",
            },
        ];

        public ValueTask<AltaSettingRead> GetAsync(string id, string? projectId, CancellationToken cancellationToken) => new(new AltaSettingRead(AltaSettingStatus.Managed, null, null, null));

        public ValueTask<AltaSettingWrite> SetAsync(string id, JsonElement? value, string? projectId, AltaSettingOrigin origin, CancellationToken cancellationToken)
            => new(new AltaSettingWrite(AltaSettingStatus.Managed, null, null, null));

        public void Announce(string id, JsonElement value, JsonElement previous, AltaSettingOrigin origin) => Announced.Add((id, value.GetRawText(), previous.GetRawText(), origin));

        public bool Open(string? page, string? id, string? callerSessionId) => true;
    }

    private sealed class Fixture : IDisposable
    {
        private Fixture(string root, CatalogOptions options)
        {
            Root = root;
            Options = options;
        }

        public string Root { get; }

        public CatalogOptions Options { get; }

        public string ProjectRoot { get; private set; } = "";

        public string ProjectId { get; private set; } = "";

        public FakeSettings Settings { get; } = new();

        public AltaCommandDispatcher Dispatcher { get; private set; } = null!;

        public static Fixture Create(bool service = true, bool profileInProject = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "CodeAlta.AltaArchivePolicyCommandsTests", Guid.NewGuid().ToString("N"));
            var projectRoot = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var options = new CatalogOptions { GlobalRoot = Directory.CreateDirectory(profileInProject ? Path.Combine(projectRoot, ".alta") : Path.Combine(root, "global")).FullName };
            var fixture = new Fixture(root, options) { ProjectRoot = projectRoot };
            var projects = new ProjectCatalog(options);
            fixture.ProjectId = projects.UpsertFromPathAsync(fixture.ProjectRoot, null).GetAwaiter().GetResult().Id;
            var services = new AltaServiceCollection().Add(options).Add(projects);
            if (service) services.Add<IAltaSettings>(fixture.Settings);
            var registry = new AltaCommandRegistry();
            services.Add(registry);
            fixture.Dispatcher = new AltaCommandDispatcher(registry, services);
            return fixture;
        }

        public Task<AltaCommandResult> OkAsync(params string[] args) => RunAsync(AltaExitCodes.Success, args);

        public async Task<JsonElement> FailsAsync(int exitCode, string code, params string[] args)
        {
            var result = await RunAsync(exitCode, args);
            var error = Records(result).First(static line => Type(line) == "alta.error");
            Assert.AreEqual(code, error.GetProperty("code").GetString(), string.Join(' ', args));
            return error;
        }

        private async Task<AltaCommandResult> RunAsync(int exitCode, string[] args)
        {
            var result = await Dispatcher.InvokeAsync(args, caller: Agent);
            Assert.AreEqual(exitCode, result.ExitCode, $"alta {string.Join(' ', args)}: {result.Stdout}{result.Stderr}");
            return result;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A file the test left open is removed with the temporary folder later.
            }
        }
    }
}
