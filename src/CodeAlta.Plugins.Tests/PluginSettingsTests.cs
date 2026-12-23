using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

/// <summary>Tests of the settings plugins declare: what is kept, where the values go, and who is told of a change.</summary>
[TestClass]
public sealed class PluginSettingsTests
{
    private static readonly PluginDescriptor Builds = new() { RuntimeKey = "source:builds", DisplayName = "Builds", TypeName = "Builds.Plugin", AssemblyName = "Builds" };

    [TestMethod]
    public void Validation_KeepsTheValidSettings_AndSaysWhyTheOthersAreLeftOut()
    {
        var diagnostics = new List<PluginRuntimeDiagnostic>();
        var kept = PluginSettingValidation.Filter(Builds, PluginScope.Global,
        [
            Setting.Integer("poll_minutes", "Check every", "Minutes between two looks.", 5, 1, 120),
            Setting.Boolean("Bad-Key", "Bad", null, true),
            Setting.Boolean("enabled", "Enabled", null, true),
            Setting.Integer("poll_minutes", "Again", null, 5),
            Setting.Integer("too_big", "Too big", null, 500, 1, 120),
            new PluginSettingContribution { Key = "empty_choice", Label = "Nothing to choose", Kind = PluginSettingKind.Choice },
            Setting.Choice("notify", "Tell me when a build", null, ["failed", "always"], "failed") with { Agents = PluginSettingAccess.ReadWrite },
        ], diagnostics);
        CollectionAssert.AreEqual(new[] { "poll_minutes", "notify" }, kept.Select(static setting => setting.Key).ToArray());
        Assert.AreEqual(5, diagnostics.Count);
        Assert.IsTrue(diagnostics.All(static diagnostic => diagnostic.Severity == PluginDiagnosticSeverity.Warning && diagnostic.RuntimeKey == "source:builds"));
        StringAssert.Contains(diagnostics.Single(static diagnostic => diagnostic.Message.Contains("'enabled'", StringComparison.Ordinal)).Message, "keeps for itself");

        var many = Enumerable.Range(0, PluginSettingLimits.Settings + 3).Select(static index => Setting.Boolean($"flag_{index}", $"Flag {index}", null, false));
        diagnostics.Clear();
        Assert.AreEqual(PluginSettingLimits.Settings, PluginSettingValidation.Filter(Builds, PluginScope.Global, many, diagnostics).Count);
        Assert.AreEqual(3, diagnostics.Count);
    }

    [TestMethod]
    public void APluginOfAProject_KeepsEveryOneOfItsSettingsInThatProject()
    {
        var kept = PluginSettingValidation.Filter(Builds, PluginScope.Project, [Setting.Boolean("notify", "Notify", null, true)], []);
        Assert.AreEqual(PluginSettingScope.Project, kept.Single().Scope, "a plugin a repository brings never writes the configuration of the user");

        using var root = new TemporaryRoot();
        var project = Directory.CreateDirectory(System.IO.Path.Combine(root.Path, "repo")).FullName;
        var store = new PluginSettingsStore(root.ConfigPath, id => id == "p1" ? project : null);
        var view = (PluginSettingsStore.PluginScopedSettings)store.ForPlugin("builds", "p1");
        IPluginSettingsService reads = view;
        view.Declare(kept);
        store.Write("builds", kept.Single(), Json("false"), "p1");
        Assert.AreEqual(false, reads.GetBoolean("notify"));
        Assert.AreEqual(false, reads.GetBoolean("notify", "p2"), "it reads its own project, whatever it asks");
        Assert.IsFalse(File.Exists(root.ConfigPath));

        // Even a setting of the user that reached the view: the plugin of a project reads it from its project.
        view.Declare([Setting.Boolean("notify", "Notify", null, true)]);
        Assert.AreEqual(false, reads.GetBoolean("notify"));
    }

    [TestMethod]
    public void AWholeNumber_IsWrittenExactly()
    {
        using var root = new TemporaryRoot();
        var store = root.Store();
        var big = Setting.Integer("big", "Big", null, 0);
        store.Write("builds", big, Json("9007199254740993"), null);
        StringAssert.Contains(File.ReadAllText(root.ConfigPath), "big = 9007199254740993");
        Assert.AreEqual(9007199254740993L, store.Read("builds", big, null).Value!.Value.GetInt64());
    }

    [TestMethod]
    public void AValue_IsTheDefaultUntilWritten_ThenKeptUnderThePlugin_WithTheRestOfTheFile()
    {
        using var root = new TemporaryRoot();
        File.WriteAllText(root.ConfigPath, "# My configuration\n[plugins.builds]\nenabled = true # on\n\n[sessions]\ntitle = \"model\"\n");
        var store = root.Store();
        var poll = Setting.Integer("poll_minutes", "Check every", null, 5, 1, 120);
        Assert.AreEqual((5L, false), Read(store, poll));

        store.Write("builds", poll, Json("15"), null);
        Assert.AreEqual((15L, true), Read(store, poll));
        var text = File.ReadAllText(root.ConfigPath);
        StringAssert.Contains(text, "# My configuration");
        StringAssert.Contains(text, "enabled = true # on");
        StringAssert.Contains(text, "poll_minutes = 15");
        StringAssert.Contains(text, "title = \"model\"");

        // A value that does not fit the setting is neither written nor read.
        Assert.ThrowsExactly<ArgumentException>(() => store.Write("builds", poll, Json("500"), null));
        File.WriteAllText(root.ConfigPath, File.ReadAllText(root.ConfigPath).Replace("poll_minutes = 15", "poll_minutes = \"often\"", StringComparison.Ordinal));
        Assert.AreEqual((5L, false), Read(store, poll), "a hand edit that does not fit gives the default");

        store.Write("builds", poll, Json("20"), null);
        store.Write("builds", poll, null, null);
        Assert.AreEqual((5L, false), Read(store, poll), "a reset removes the value");
    }

    [TestMethod]
    public void TurningThePluginOffAndOn_KeepsItsSettings()
    {
        using var root = new TemporaryRoot();
        var store = root.Store();
        var notify = Setting.Choice("notify", "Tell me when a build", null, ["failed", "always"], "failed");
        var hosts = Setting.List("hosts", "Hosts", null);
        store.Write("builds", notify, Json("\"always\""), null);
        store.Write("builds", hosts, Json("[\"ci.example\", \"build.example\"]"), null);
        var config = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = root.Path });
        config.SaveGlobalPluginEnabled("builds", false);
        config.SaveGlobalPluginEnabled("builds", true);
        Assert.AreEqual("always", store.Read("builds", notify, null).Value!.Value.GetString());
        CollectionAssert.AreEqual(new[] { "ci.example", "build.example" }, store.Read("builds", hosts, null).Value!.Value.EnumerateArray().Select(static item => item.GetString()).ToArray());
    }

    [TestMethod]
    public async Task APlugin_ReadsItsSettingsWhenItStarts_IsToldOfEachChangeWhileItRuns_AndNotOnceStopped()
    {
        using var root = new TemporaryRoot();
        var home = System.IO.Path.Combine(root.Path, "home");
        Directory.CreateDirectory(home);
        var config = System.IO.Path.Combine(home, "config.toml");
        File.WriteAllText(config, "[plugins.builds]\nenabled = true\npoll_minutes = 9\n");
        var store = new PluginSettingsStore(config, static _ => null);
        var instances = new List<SettingsPlugin>();
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = home, IsHeadless = true, Services = new WithSettings(store),
            BuiltIns = [new BuiltInPluginDefinition { Id = "builds", DisplayName = "Builds", PluginType = typeof(SettingsPlugin), Factory = () => { var plugin = new SettingsPlugin(); instances.Add(plugin); return plugin; } }],
        });
        var plugin = instances.Single();
        Assert.AreEqual(9L, plugin.AtStart, "the settings are read from OnActivatedAsync on");
        var active = runtime.ActivePlugins.Single(static active => active.Descriptor.RuntimeKey == "builtin:builds");

        await store.NotifyChangedAsync(active, "poll_minutes", null, "agent");
        Assert.AreEqual(("poll_minutes", "agent"), (plugin.Told.Single().Key, plugin.Told.Single().Origin));

        File.WriteAllText(config, "[plugins.builds]\nenabled = false\n");
        Assert.AreEqual(PluginPackageChange.Stopped, await runtime.ApplyBuiltInAsync("builds"));
        await store.NotifyChangedAsync(active, "poll_minutes", null, "agent");
        Assert.AreEqual(1, plugin.Told.Count, "a plugin that stopped is not called");
    }

    [TestMethod]
    public void ASettingOfEachProject_IsWrittenInTheFileOfThatProject()
    {
        using var root = new TemporaryRoot();
        var project = Directory.CreateDirectory(System.IO.Path.Combine(root.Path, "repo")).FullName;
        var store = new PluginSettingsStore(root.ConfigPath, id => id == "p1" ? project : null);
        var branch = Setting.Text("branch", "Release branch", null, "main") with { Scope = PluginSettingScope.Project };
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Write("builds", branch, Json("\"release\""), null), "a project is named");
        store.Write("builds", branch, Json("\"release\""), "p1");
        StringAssert.Contains(File.ReadAllText(System.IO.Path.Combine(project, ".alta", "config.toml")), "branch = \"release\"");
        Assert.IsFalse(File.Exists(root.ConfigPath), "the file of the user is left alone");
        Assert.AreEqual("release", store.Read("builds", branch, "p1").Value!.Value.GetString());
        Assert.AreEqual("main", store.Read("builds", branch, "p2").Value!.Value.GetString());
    }

    [TestMethod]
    [DataRow(null, 5L)]
    [DataRow("poll_minutes = 9", 9L)]
    [DataRow("poll_minutes = 'invalid'", 5L)]
    public async Task HeadlessRuntime_ReadsConfiguredSettingsAndDefaults_WithoutWritingConfiguration(string? value, long expected)
    {
        using var root = new TemporaryRoot();
        var text = value is null ? null : $"[plugins.builds]\n{value}\n";
        if (text is not null) File.WriteAllText(root.ConfigPath, text);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = root.Path, IsHeadless = true, Frontend = PluginFrontends.Cli,
            Config = new CodeAltaConfigOptions { ReadOnly = true },
            BuiltIns = [SettingsBuiltIn()],
        });

        var plugin = (SettingsPlugin)runtime.ActivePlugins.Single().Instance!;
        Assert.AreEqual(expected, plugin.AtStart);
        Assert.IsNull(plugin.ReadSettings.GetValue("undeclared"));
        Assert.IsNull(plugin.ReadSettings.GetValue("enabled"));
        Assert.AreEqual(text, File.Exists(root.ConfigPath) ? File.ReadAllText(root.ConfigPath) : null);
    }

    [TestMethod]
    [DataRow(false, false, 9L)]
    [DataRow(true, false, 5L)]
    [DataRow(false, true, 17L)]
    [DataRow(true, true, 17L)]
    public async Task HeadlessRuntime_HonorsConfigurationLayers_AndIgnoredUserConfig(bool ignoreUserConfig, bool overlay, long expected)
    {
        using var root = new TemporaryRoot();
        const string text = "[plugins.builds]\npoll_minutes = 9\n";
        File.WriteAllText(root.ConfigPath, text);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = root.Path, IsHeadless = true, Frontend = PluginFrontends.Cli,
            // Hosts that supply other services, but no settings implementation, need the same fallback.
            Services = NoopPluginServices.Create(),
            Config = new CodeAltaConfigOptions
            {
                ReadOnly = true, IgnoreUserConfig = ignoreUserConfig,
                Overlays = overlay
                    ? [CodeAltaConfigOverlay.FromContent("inline", "[plugins.builds]\npoll_minutes = 13\n"),
                        CodeAltaConfigOverlay.FromAssignment("plugins.builds.poll_minutes=17")]
                    : [],
            },
            BuiltIns = [SettingsBuiltIn()],
        });

        var plugin = (SettingsPlugin)runtime.ActivePlugins.Single().Instance!;
        Assert.AreEqual(expected, plugin.AtStart);
        var view = (PluginSettingsStore.PluginScopedSettings)plugin.ReadSettings;
        Assert.ThrowsExactly<InvalidOperationException>(() => view.Store.Write("builds", Setting.Integer("poll_minutes", "Poll", null, 5), Json("20"), null));
        Assert.AreEqual(text, File.ReadAllText(root.ConfigPath));
    }

    [TestMethod]
    public void ConfigurationLayers_KeepProjectValuesSeparate_AndAreNeverWritten()
    {
        using var root = new TemporaryRoot();
        var project = System.IO.Path.Combine(root.Path, "repo");
        var catalog = new CatalogOptions
        {
            GlobalRoot = root.Path,
            Config = new CodeAltaConfigOptions { Overlays = [CodeAltaConfigOverlay.FromAssignment("plugins.builds.poll_minutes=17")] },
        };
        var store = new PluginSettingsStore(new CodeAltaConfigStore(catalog), id => id == "own" ? project : null);
        var poll = Setting.Integer("poll_minutes", "Poll", null, 5);
        var projectPoll = poll with { Scope = PluginSettingScope.Project };
        Assert.AreEqual(17L, store.Read("builds", poll, null).Value!.Value.GetInt64(), "An overlay is read without a file.");
        Assert.IsFalse(File.Exists(root.ConfigPath));
        Assert.AreEqual(5L, store.Read("builds", projectPoll, "own").Value!.Value.GetInt64());

        store.Write("builds", poll, Json("9"), null);
        store.Write("builds", projectPoll, Json("12"), "own");
        Assert.AreEqual(17L, store.Read("builds", poll, null).Value!.Value.GetInt64());
        Assert.AreEqual(12L, store.Read("builds", projectPoll, "own").Value!.Value.GetInt64());
        Assert.AreEqual(9L, root.Store().Read("builds", poll, null).Value!.Value.GetInt64(), "The file holds the write, not the overlay.");

        var ignored = new PluginSettingsStore(new CodeAltaConfigStore(new CatalogOptions
        {
            GlobalRoot = root.Path, Config = new CodeAltaConfigOptions { IgnoreUserConfig = true },
        }), id => id == "own" ? project : null);
        Assert.AreEqual(5L, ignored.Read("builds", poll, null).Value!.Value.GetInt64());
        Assert.ThrowsExactly<InvalidOperationException>(() => ignored.Write("builds", poll, Json("20"), null));
        Assert.AreEqual(12L, ignored.Read("builds", projectPoll, "own").Value!.Value.GetInt64());

        File.WriteAllText(root.ConfigPath, "[plugins.builds");
        Assert.AreEqual(5L, store.Read("builds", poll, null).Value!.Value.GetInt64(), "A file that no longer parses with the overlay falls back to the default.");
    }

    [TestMethod]
    public async Task HeadlessRuntime_ReadsProjectSettings_ForAnUnregisteredCurrentProject()
    {
        using var root = new TemporaryRoot();
        var project = System.IO.Path.Combine(root.Path, "repo");
        var config = Directory.CreateDirectory(System.IO.Path.Combine(project, ".alta")).FullName;
        File.WriteAllText(System.IO.Path.Combine(config, "config.toml"), "[plugins.builds]\nbranch = 'release'\npoll_minutes = 99\n");
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = root.Path, IsHeadless = true, Frontend = PluginFrontends.Cli,
            Config = new CodeAltaConfigOptions { ReadOnly = true },
            ProjectContext = new PluginProjectContext { ProjectId = "current", ProjectPath = project },
            BuiltIns = [SettingsBuiltIn()],
        });

        var plugin = (SettingsPlugin)runtime.ActivePlugins.Single().Instance!;
        Assert.AreEqual(5L, plugin.AtStart, "A user setting does not read the project's value.");
        Assert.AreEqual("release", plugin.ReadSettings.GetString("branch", "current"));
        Assert.AreEqual("main", plugin.ReadSettings.GetString("branch", "unknown"));
        Assert.AreEqual("main", plugin.ReadSettings.GetString("branch"));
        Assert.IsFalse(File.Exists(root.ConfigPath));
        Assert.IsFalse(Directory.Exists(System.IO.Path.Combine(root.Path, "projects")));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("own")]
    public async Task ProjectPlugin_WithoutHostSettings_ReadsOnlyItsOwnProject(string? projectId)
    {
        using var root = new TemporaryRoot();
        File.WriteAllText(root.ConfigPath, "[plugins.builds]\npoll_minutes = 9\n");
        var project = System.IO.Path.Combine(root.Path, "repo");
        var config = Directory.CreateDirectory(System.IO.Path.Combine(project, ".alta")).FullName;
        var projectConfig = System.IO.Path.Combine(config, "config.toml");
        File.WriteAllText(projectConfig, "[plugins.builds]\npoll_minutes = 12\n");
        var package = new SourcePluginPackage
        {
            PackageId = "builds", PackageDirectory = project, EntryFilePath = System.IO.Path.Combine(project, "plugin.cs"),
            Root = new PluginRoot { RootPath = project, Scope = PluginScope.Project, ProjectId = projectId, ProjectPath = project },
        };
        var activation = await new PluginRuntimeActivator(new PluginContributionRegistry()).ActivateAsync(
            new DiscoveredPluginType { Type = typeof(SettingsPlugin), Descriptor = Builds }, package, null,
            new PluginActivationOptions
            {
                HostInfo = new PluginHostInfo { ApplicationName = "Tests", Version = "1.0", HostApiVersion = PluginAuthoringPolicy.HostApiVersion, UserDataDirectory = root.Path },
                Config = new CodeAltaConfigOptions { ReadOnly = true, IgnoreUserConfig = true },
            });
        Assert.IsTrue(activation.Succeeded, string.Join("\n", activation.Diagnostics.Select(static item => item.Message)));
        await using var active = activation.ActivePlugin!;
        var plugin = (SettingsPlugin)active.Instance!;
        Assert.AreEqual(12L, plugin.AtStart);
        Assert.AreEqual(12L, plugin.ReadSettings.GetInt64("poll_minutes", "another-project"));
        File.WriteAllText(projectConfig, "[plugins.builds]\npoll_minutes = 21\n");
        Assert.AreEqual(21L, plugin.ReadSettings.GetInt64("poll_minutes"), "Hand edits are seen on the next read.");
    }

    [TestMethod]
    public async Task Runtime_PreservesHostSuppliedSettingsService()
    {
        using var root = new TemporaryRoot();
        File.WriteAllText(root.ConfigPath, "[plugins.builds]\npoll_minutes = 9\n");
        IPluginSettingsService settings = new FixedSettings();
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = root.Path, IsHeadless = true, Services = new WithSettings(settings),
            BuiltIns = [SettingsBuiltIn()],
        });
        var plugin = (SettingsPlugin)runtime.ActivePlugins.Single().Instance!;
        Assert.AreSame(settings, plugin.ReadSettings);
        Assert.AreEqual(37L, plugin.AtStart);
    }

    [TestMethod]
    public async Task HeadlessRuntime_KeepsConfigurationLayers_WhenAPluginIsReactivated()
    {
        using var root = new TemporaryRoot();
        File.WriteAllText(root.ConfigPath, "[plugins.builds]\nenabled = false\npoll_minutes = 9\n");
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = root.Path, IsHeadless = true, Frontend = PluginFrontends.Cli,
            Config = new CodeAltaConfigOptions
            {
                ReadOnly = true, Overlays = [CodeAltaConfigOverlay.FromAssignment("plugins.builds.poll_minutes=17")],
            },
            BuiltIns = [SettingsBuiltIn()],
        });
        Assert.AreEqual(0, runtime.ActivePlugins.Count);

        File.WriteAllText(root.ConfigPath, "[plugins.builds]\nenabled = true\npoll_minutes = 9\n");
        Assert.AreEqual(PluginPackageChange.Started, await runtime.ApplyBuiltInAsync("builds"));
        Assert.AreEqual(17L, ((SettingsPlugin)runtime.ActivePlugins.Single().Instance!).AtStart);
    }

    private static BuiltInPluginDefinition SettingsBuiltIn() => new()
    {
        Id = "builds", DisplayName = "Builds", PluginType = typeof(SettingsPlugin),
        Factory = static () => new SettingsPlugin(), Frontends = PluginFrontends.All | PluginFrontends.Cli,
    };

    public sealed class SettingsPlugin : PluginBase
    {
        public long? AtStart { get; private set; }

        public IPluginSettingsService ReadSettings => Services.Settings;

        public List<PluginSettingChangedEventArgs> Told { get; } = [];

        public override IEnumerable<PluginSettingContribution> GetSettings()
        {
            yield return Setting.Integer("poll_minutes", "Check every", null, 5);
            yield return Setting.Text("branch", "Branch", null, "main") with { Scope = PluginSettingScope.Project };
        }

        public override ValueTask OnActivatedAsync(CancellationToken cancellationToken = default)
        {
            AtStart = Services.Settings.GetInt64("poll_minutes");
            Services.Settings.Changed += (_, change) => { lock (Told) Told.Add(change); };
            return ValueTask.CompletedTask;
        }
    }

    // The services of a host that keeps the settings of its plugins, and nothing else.
    private sealed class WithSettings(IPluginSettingsService settings) : IPluginServices
    {
        private readonly NoopPluginServices _inner = new(XenoAtom.Logging.LogManager.GetLogger("test"));

        public XenoAtom.Logging.Logger Logger => _inner.Logger;

        public IPluginUiService Ui => _inner.Ui;

        public IPluginStateStore State => _inner.State;

        public IPluginWorkspaceService Workspace => _inner.Workspace;

        public IPluginSessionService Sessions => _inner.Sessions;

        public IPluginPromptService Prompts => _inner.Prompts;

        public IPluginAgentService Agents => _inner.Agents;

        public IPluginTaskService Tasks => _inner.Tasks;

        public IPluginAltaService Alta => _inner.Alta;

        public IPluginSettingsService Settings => settings;
    }

    private sealed class FixedSettings : IPluginSettingsService
    {
        public event EventHandler<PluginSettingChangedEventArgs>? Changed { add { } remove { } }

        public JsonElement? GetValue(string key, string? projectId = null) => Json("37");
    }

    private static (long Value, bool Written) Read(PluginSettingsStore store, PluginSettingContribution setting)
    {
        var (value, written) = store.Read("builds", setting, null);
        return (value!.Value.GetInt64(), written);
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private sealed class TemporaryRoot : IDisposable
    {
        public TemporaryRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CodeAlta.PluginSettingsTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string ConfigPath => System.IO.Path.Combine(Path, "config.toml");

        public PluginSettingsStore Store() => new(ConfigPath, static _ => null);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The temporary folder is removed later.
            }
        }
    }
}
