namespace CodeAlta.Cli.Tests;

/// <summary>Plugin settings through the actual headless command path, in a disposable profile.</summary>
[TestClass]
public sealed class CliPluginSettingsTests
{
    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task Alta_PluginSettings_ReadConfiguredDefaultsAndOverlays_WithoutChangingTheProfileConfig()
    {
        using var root = new CliTestRoot();
        var profile = Directory.CreateDirectory(Path.Combine(root.Root, "separate-profile")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(profile, "plugins", "settings-repro")).FullName;
        File.WriteAllText(Path.Combine(folder, "plugin.cs"), """
            using CodeAlta.Plugins.Abstractions;
            using XenoAtom.CommandLine;

            [Plugin("settings-repro", Frontends = PluginFrontends.Cli)]
            public sealed class SettingsReproPlugin : PluginBase
            {
                private string? _atStart;

                public override IEnumerable<PluginSettingContribution> GetSettings()
                {
                    yield return Setting.Text("greeting", "Greeting", null, "the default");
                }

                public override ValueTask OnActivatedAsync(CancellationToken cancellationToken = default)
                {
                    _atStart = Services.Settings.GetString("greeting");
                    return ValueTask.CompletedTask;
                }

                public override IEnumerable<PluginAltaCommandContribution> GetAltaCommands()
                {
                    yield return new PluginAltaCommandContribution
                    {
                        Path = "settings-repro",
                        CreateCommandNode = context =>
                        {
                            var command = new XenoAtom.CommandLine.Command("settings-repro", "Prints the setting.");
                            command.Add((_, _) =>
                            {
                                context.Stdout.WriteLine($"greeting: {Services.Settings.GetString("greeting") ?? "null"}; start: {_atStart ?? "null"}");
                                return ValueTask.FromResult(0);
                            });
                            return command;
                        },
                    };
                }
            }
            """);
        // A separate profile must not take the setting of the ordinary profile.
        Directory.CreateDirectory(root.Profile);
        File.WriteAllText(Path.Combine(root.Profile, "config.toml"), "[plugins.settings-repro]\ngreeting = 'wrong profile'\n");
        var config = Path.Combine(profile, "config.toml");
        const string configured = "[plugins.settings-repro]\ngreeting = 'from config.toml'\n";
        File.WriteAllText(config, configured);
        await CheckAsync("from config.toml");
        Assert.AreEqual(configured, File.ReadAllText(config));

        await CheckAsync("the default", "--ignore-user-config");
        root.Variables["CODEALTA_CONFIG_CONTENT"] = "[plugins.settings-repro]\ngreeting = 'from environment'\n";
        await CheckAsync("from environment");
        await CheckAsync("from command line", "-c", "plugins.settings-repro.greeting='from command line'");
        Assert.AreEqual(configured, File.ReadAllText(config), "Overlays are never persisted.");

        root.Variables.Remove("CODEALTA_CONFIG_CONTENT");
        File.Delete(config);
        await CheckAsync("the default");
        Assert.IsFalse(File.Exists(config), "Reading a default does not create config.toml.");

        async Task CheckAsync(string expected, params string[] options)
        {
            var run = await root.RunAsync(new FakeProvider(), ["alta", "--profile", profile, "--offline", "--no-mcp", .. options, "settings-repro"]);
            Assert.AreEqual(0, run.ExitCode, run.Stdout + run.Stderr + string.Join("\n", root.LastHost?.PluginRuntime.Diagnostics.Select(static item => item.Message) ?? []));
            StringAssert.Contains(run.Stdout, $"greeting: {expected}; start: {expected}");
        }
    }
}
