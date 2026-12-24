using System.Text.Json;
using CodeAlta.LiveTool;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Settings;

/// <summary>
/// The settings the running plugins declare (<see cref="PluginBase.GetSettings"/>), in the registry of the settings: each one
/// is <c>plugins.&lt;id&gt;.&lt;key&gt;</c>, on the settings page of its plugin, and its value is kept by
/// <see cref="PluginSettingsStore"/> in <c>config.toml</c>. A change is told to the plugin.
/// </summary>
internal sealed class DesktopPluginSettings : IDesktopSettingsExtension
{
    private readonly Func<IReadOnlyList<ActivePluginInstance>> _plugins;
    private readonly PluginSettingsStore _store;

    /// <summary>Creates the settings over the running plugins and the store of their values.</summary>
    /// <param name="plugins">Gives the running plugins now.</param>
    /// <param name="store">Keeps the values.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    internal DesktopPluginSettings(Func<IReadOnlyList<ActivePluginInstance>> plugins, PluginSettingsStore store)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        ArgumentNullException.ThrowIfNull(store);
        _plugins = plugins;
        _store = store;
    }

    /// <inheritdoc />
    public event Action? Changed;

    /// <summary>Tells the registry that the plugins changed: one started, stopped or was built again.</summary>
    internal void OnPluginsChanged() => Changed?.Invoke();

    /// <inheritdoc />
    public IReadOnlyList<AltaSettingDescriptor> List()
    {
        var list = new List<AltaSettingDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in Plugins())
        {
            foreach (var setting in plugin.Settings)
            {
                var descriptor = Describe(plugin, setting);
                if (seen.Add(descriptor.Id)) list.Add(descriptor);
            }
        }

        foreach (var plugin in _plugins())
        {
            foreach (var setting in BuiltInCanvasSettings(plugin))
            {
                if (seen.Add(setting.Id)) list.Add(setting);
            }
        }

        return list;
    }

    /// <inheritdoc />
    public ValueTask<AltaSettingRead> GetAsync(AltaSettingDescriptor setting, string? projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(setting);
        if (setting.Kind == AltaSettingKinds.Complex) return new(new AltaSettingRead(AltaSettingStatus.Complex, null, null, $"{setting.Id} is read on its page: Settings › {setting.PagePath}."));
        if (Resolve(setting) is not { } found) return new(new AltaSettingRead(AltaSettingStatus.Unavailable, null, null, $"The plugin of {setting.Id} is not running."));
        var target = ProjectOf(found.Plugin, found.Setting, projectId);
        if (target.Refused is { } refused) return new(new AltaSettingRead(AltaSettingStatus.Unavailable, null, null, refused));
        var project = target.ProjectId;
        var (value, written) = _store.Read(found.Plugin.Id, found.Setting, project);
        return new(new AltaSettingRead(AltaSettingStatus.Ok, value, written ? project is null ? "user" : "project" : "default", null));
    }

    /// <inheritdoc />
    public ValueTask<AltaSettingWrite> SetAsync(AltaSettingDescriptor setting, JsonElement? value, string? projectId, AltaSettingOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(origin);
        if (Resolve(setting) is not { } found) return new(new AltaSettingWrite(AltaSettingStatus.Unavailable, null, null, $"The plugin of {setting.Id} is not running."));
        var target = ProjectOf(found.Plugin, found.Setting, projectId);
        if (target.Refused is { } refused) return new(new AltaSettingWrite(AltaSettingStatus.Unavailable, null, null, refused));
        var project = target.ProjectId;
        try
        {
            var previous = _store.Read(found.Plugin.Id, found.Setting, project).Value;
            _store.Write(found.Plugin.Id, found.Setting, value, project);
            var now = _store.Read(found.Plugin.Id, found.Setting, project).Value;
            // The plugin is told off this thread, admitted by its activation: the change does not wait for it.
            _ = _store.NotifyChangedAsync(found.Plugin.Instance, found.Setting.Key, project, origin.Kind)
                .ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return new(new AltaSettingWrite(AltaSettingStatus.Ok, now, previous, null));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            return new(new AltaSettingWrite(AltaSettingStatus.Failed, null, null, $"{setting.Id} could not be written: {exception.Message}"));
        }
    }

    // A plugin of a project keeps its settings in that project, and no other; a setting of each project of a plugin of the user, in the one named.
    private static (string? ProjectId, string? Refused) ProjectOf(PluginSettings plugin, PluginSettingContribution setting, string? projectId)
    {
        if (plugin.OwnProjectId is { } own)
        {
            return projectId is null || string.Equals(projectId, own, StringComparison.Ordinal)
                ? (own, null)
                : (null, $"plugins.{plugin.Id}.{setting.Key} belongs to the plugin of another project: it has no value for this one.");
        }

        if (setting.Scope == PluginSettingScope.User) return (null, null);
        return projectId is null ? (null, $"plugins.{plugin.Id}.{setting.Key} is kept by each project: name the project with --project.") : (projectId, null);
    }

    // The plugin of a setting: the one of its project for a plugin of a project, which two projects may both have.
    private (PluginSettings Plugin, PluginSettingContribution Setting)? Resolve(AltaSettingDescriptor setting)
    {
        var id = setting.Id;
        foreach (var plugin in Plugins())
        {
            var prefix = $"plugins.{plugin.Id}.";
            if (!id.StartsWith(prefix, StringComparison.Ordinal) || !string.Equals(plugin.OwnProjectId, setting.Project, StringComparison.Ordinal)) continue;
            var key = id[prefix.Length..];
            if (plugin.Settings.FirstOrDefault(setting => setting.Key == key) is { } found) return (plugin, found);
        }

        return null;
    }

    private IEnumerable<PluginSettings> Plugins()
    {
        foreach (var plugin in _plugins())
        {
            var settings = plugin.Contributions.Select(static registration => registration.Contribution).OfType<PluginSettingContribution>().ToArray();
            if (settings.Length == 0) continue;
            var runtimeKey = plugin.Descriptor.RuntimeKey;
            var id = PluginContributionRegistry.PluginIdOf(runtimeKey, plugin.SourcePackage?.PackageId);
            var canvas = plugin.Contributions.Select(static registration => registration.Contribution).OfType<PluginCanvasContribution>()
                .FirstOrDefault(static canvas => canvas.Placement == PluginCanvasPlacement.Settings);
            // The settings of a plugin are on its settings page: the one of its canvas, else one of their own.
            var page = canvas is null ? $"plugin/{runtimeKey}" : $"plugin/{runtimeKey}/{canvas.Id}";
            var ownProject = plugin.RuntimeContext.Scope == PluginScope.Project ? plugin.RuntimeContext.ScopeProjectId ?? "" : null;
            // The runtime keeps the settings of a plugin of a project for that project; checked again where they are written.
            if (ownProject is not null) settings = [.. settings.Select(static setting => setting.Scope == PluginSettingScope.Project ? setting : setting with { Scope = PluginSettingScope.Project })];
            yield return new PluginSettings(plugin, runtimeKey, id, plugin.Descriptor.DisplayName ?? id, page, ownProject, settings);
        }
    }

    private static AltaSettingDescriptor Describe(PluginSettings plugin, PluginSettingContribution setting)
        => new($"plugins.{plugin.Id}.{setting.Key}", setting.Label, setting.Description, plugin.Page, $"Extensions › {plugin.Name}", setting.Group, KindOf(setting.Kind),
            [.. setting.Choices.Select(static choice => new AltaSettingChoice(choice.Value, choice.Label))], setting.Minimum, setting.Maximum, setting.Default,
            setting.Agents == PluginSettingAccess.ReadWrite ? AltaSettingAccess.ReadWrite : AltaSettingAccess.Read, setting.Keywords)
        {
            Owner = "plugin",
            Applies = setting.AppliesOnRestart ? "nextStart" : "now",
            Scopes = setting.Scope == PluginSettingScope.Project ? ["project"] : ["user"],
            Plugin = plugin.Id,
            PluginName = plugin.Name,
            Project = plugin.OwnProjectId,
        };

    private static string KindOf(PluginSettingKind kind) => kind switch
    {
        PluginSettingKind.Boolean => AltaSettingKinds.Boolean,
        PluginSettingKind.Choice => AltaSettingKinds.Choice,
        PluginSettingKind.Integer => AltaSettingKinds.Integer,
        PluginSettingKind.Number => AltaSettingKinds.Number,
        PluginSettingKind.Path => AltaSettingKinds.Path,
        PluginSettingKind.List => AltaSettingKinds.List,
        _ => AltaSettingKinds.Text,
    };

    private static IEnumerable<AltaSettingDescriptor> BuiltInCanvasSettings(ActivePluginInstance plugin)
        => BuiltInCanvasSettings(plugin.Descriptor.RuntimeKey,
            PluginContributionRegistry.PluginIdOf(plugin.Descriptor.RuntimeKey, plugin.SourcePackage?.PackageId), plugin.Descriptor.DisplayName);

    internal static IEnumerable<AltaSettingDescriptor> BuiltInCanvasSettings(string runtimeKey, string pluginId, string? name)
    {
        if (runtimeKey == "builtin:browser")
        {
            const string page = "plugin/builtin:browser/browser-settings";
            var pluginName = name ?? "Browser";
            AltaSettingDescriptor Entry(string key, string section, string label, string? help, string kind, params string[] keywords)
                => new($"plugins.{pluginId}.{key}", label, help, page, $"Extensions › {pluginName}", section, kind, [], null, null, null, AltaSettingAccess.Read, keywords)
                { Owner = "plugin", Writable = false, Plugin = pluginId, PluginName = pluginName };
            yield return Entry("browser", "Browser", "Browser of the sessions", null, AltaSettingKinds.Complex,
                "default browser", "automatic external", "embedded", "chrome", "edge", "firefox", "safari", "program", "engine");
            yield return Entry("chrome_for_testing", "Browser", "Chrome for Testing", null, AltaSettingKinds.Complex,
                "download", "install", "update", "remove", "sandbox", "external browser");
            yield return Entry("profile", "Browser", "Profile of the sessions", null, AltaSettingKinds.Complex,
                "isolated", "persistent", "user profile", "cookies", "sign-ins");
            yield return Entry("headless", "Browser", "Without a window", null, AltaSettingKinds.Complex,
                "headless", "hidden browser", "show window");
            yield return Entry("evaluate_script", "Browser", "Scripts in pages", "Gives sessions evaluate_script, which runs JavaScript in the page.", AltaSettingKinds.Complex,
                "javascript", "evaluate_script", "page scripts");
            yield return Entry("embedded_keeps_sign_ins", "Browser", "Keep the sign-ins of the built-in browser",
                "Each session keeps its own cookies and sign-ins when CodeAlta ends. Off, each start begins without them.", AltaSettingKinds.Complex,
                "cookies", "persist sign-ins", "embedded browser");
            yield return Entry("persistent_profiles", "Persistent profiles", "Persistent profiles",
                "Open a profile to sign in to the sites agents use: the browser opens it with no agent. Close it before sessions browse in it.", AltaSettingKinds.Collection,
                "profile name", "open to sign in", "delete profile", "cookies");
            yield return Entry("user_profile_enabled", "Your own browser", "Let sessions ask for your browser",
                "A session asks you first, then for each new site. Chrome and Edge 144 or later need remote debugging turned on at chrome://inspect/#remote-debugging (edge://inspect/#remote-debugging); Firefox is started again on your profile once you close it.",
                AltaSettingKinds.Complex, "personal browser", "permission", "remote debugging", "sign-ins");
            yield return Entry("allowed_sites", "Your own browser", "Allowed sites", null, AltaSettingKinds.Complex,
                "allowlist", "trusted domains", "site permissions");
            yield return Entry("blocked_sites", "Your own browser", "Blocked sites", null, AltaSettingKinds.Complex,
                "blocklist", "denied domains", "site permissions");
            yield return Entry("browsers_found", "Browsers found", "Browsers found", null, AltaSettingKinds.Complex,
                "installed browsers", "browser detection", "version");
        }
        else if (runtimeKey == "builtin:mobile")
        {
            const string page = "plugin/builtin:mobile/mobile-settings";
            var pluginName = name ?? "Mobile";
            AltaSettingDescriptor Entry(string key, string section, string label, string? help, string kind, params string[] keywords)
                => new($"plugins.{pluginId}.{key}", label, help, page, $"Extensions › {pluginName}", section, kind, [], null, null, null, AltaSettingAccess.Read, keywords)
                { Owner = "plugin", Writable = false, Plugin = pluginId, PluginName = pluginName };
            yield return Entry("connect_phone", "Connect a phone", "Connect a phone", null, AltaSettingKinds.Complex,
                "pair phone", "qr code", "mobile tab");
            yield return Entry("provider", "Connection", "Phones connect through", null, AltaSettingKinds.Complex,
                "private network", "tailscale", "tailnet", "dev tunnels", "vpn", "own https address", "publish");
            yield return Entry("own_address", "Connection", "Your HTTPS address",
                "The address phones open through your reverse proxy on this computer.", AltaSettingKinds.Complex,
                "my own https address", "vpn", "router", "reverse proxy", "certificate");
            yield return Entry("port", "Connection", "Port on this computer", null, AltaSettingKinds.Complex,
                "local port", "listener", "loopback");
            yield return Entry("https_port", "Connection", "Port on the tailnet", null, AltaSettingKinds.Complex,
                "https port", "public port", "tailnet port", "port on the network");
            yield return Entry("show_other_machines", "Access", "Other machines",
                "Every connected phone can use the machines this computer reaches, with this computer's permissions.", AltaSettingKinds.Complex,
                "fleet", "other machines", "phone permissions", "remote access");
            yield return Entry("reset_access", "Access", "Access of the phones", null, AltaSettingKinds.Complex,
                "reset access", "revoke phone access", "disconnect phones", "new pairing code");
        }
        else if (runtimeKey == "builtin:pseudonymizer")
        {
            const string page = "plugin/builtin:pseudonymizer";
            var pluginName = name ?? "Pseudonymizer";
            yield return new($"plugins.{pluginId}.models", "Languages and their models",
                "A pseudonymized project chooses the language of its documents, and its names always or never hidden, in Pseudonymization, in the menu of the project. The model of a language is downloaded once, and runs on this computer.",
                page, $"Extensions › {pluginName}", "Languages and their models", AltaSettingKinds.Collection, [], null, null, null, AltaSettingAccess.Read,
                ["ner", "download model", "delete model", "language", "french", "english", "multilingual", "onnx"])
            { Owner = "plugin", Writable = false, Plugin = pluginId, PluginName = pluginName };
        }
    }

    private sealed record PluginSettings(ActivePluginInstance Instance, string RuntimeKey, string Id, string Name, string Page, string? OwnProjectId,
        IReadOnlyList<PluginSettingContribution> Settings);
}
