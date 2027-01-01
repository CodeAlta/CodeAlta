using System.Collections.Frozen;
using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Logging;
using CodeAlta.Catalog.Memory;
using CodeAlta.Catalog.Network;
using CodeAlta.Catalog.Storage;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Credentials;
using CodeAlta.LiveTool;

namespace CodeAlta.Desktop.Settings;

/// <summary>How the host reads and changes one setting it keeps.</summary>
/// <param name="Read">Reads the value now.</param>
/// <param name="Write">Changes it to a value already checked against the setting; returns why it was refused, or null. Null for a setting read only.</param>
internal sealed record DesktopSettingBinding(Func<JsonElement> Read, Func<JsonElement, string?>? Write)
{
    /// <summary>Gets whether the setting is there now; null when it always is.</summary>
    public Func<bool>? Available { get; init; }

    /// <summary>Gets the choices of a choice whose choices change; null when the catalog lists them.</summary>
    public Func<IReadOnlyList<AltaSettingChoice>>? Choices { get; init; }
}

/// <summary>What the bindings of the built-in settings read and change: the stores the pages of Settings already use.</summary>
internal sealed class DesktopSettingSources
{
    /// <summary>Gets the configuration of the user.</summary>
    public required CodeAltaConfigStore Config { get; init; }

    /// <summary>Gets the preferences of the window the host keeps; null where there is no window.</summary>
    public DesktopShell? Shell { get; init; }

    /// <summary>Gets the windows of the application; null where there is none.</summary>
    public Windows.DesktopWindows? Windows { get; init; }

    /// <summary>Gets the settings of the local search; null where search is not there.</summary>
    public Search.DesktopSearchHost? Search { get; init; }

    /// <summary>Gets the tasks and the plans, whose choices it keeps; null where they are not there.</summary>
    public WorkItemService? WorkItems { get; init; }

    /// <summary>Gets the credential broker of the vaults; null where credentials are not there.</summary>
    public CredentialBroker? Credentials { get; init; }

    /// <summary>Gets the session moves store of the fleet; null where fleet moves are not there.</summary>
    public Fleet.DesktopMoves? FleetMoves { get; init; }

    /// <summary>Gets the desktop node of the fleet; null where fleet node is not there.</summary>
    public Fleet.DesktopNode? FleetNode { get; init; }

    /// <summary>Gets who this instance is to the others that share a repository; null where it takes no shared work.</summary>
    public InstanceIdentity? Instance { get; init; }

    /// <summary>Gets what applies log levels once they are saved; null where the log takes them at the next start.</summary>
    public Action? LoggingSaved { get; init; }

    /// <summary>Gets what applies the proxy once it is saved; null where it applies at the next start.</summary>
    public Action? ProxySaved { get; init; }
}

/// <summary>
/// The bindings of the built-in settings the host keeps, by id. Each reads and writes through the store and the rules
/// the page of the setting uses, so that a change made by <c>alta settings</c> or by the search of Settings is the same
/// as one made on the page.
/// </summary>
internal static class DesktopSettingBindings
{
    /// <summary>Creates the bindings over the stores; a store that is missing leaves its settings unavailable.</summary>
    internal static FrozenDictionary<string, DesktopSettingBinding> Create(DesktopSettingSources sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var config = sources.Config;
        var shell = sources.Shell;
        var map = new Dictionary<string, DesktopSettingBinding>(StringComparer.Ordinal);
        void Add(string id, Func<JsonElement> read, Func<JsonElement, string?>? write, Func<bool>? available = null)
            => map[id] = new DesktopSettingBinding(read, write) { Available = available };
        void Bool(string id, Func<bool> read, Action<bool>? write, Func<bool>? available = null)
            => Add(id, () => SettingValues.Of(read()), write is null ? null : value => { write(value.GetBoolean()); return null; }, available);

        // The preferences of the window that the host keeps (preferences.json, windows.json).
        bool HasShell() => shell is not null;
        Add("appearance.session_width", () => SettingValues.Of(shell!.SessionWidth),
            value => shell!.SetSessionWidth(value.GetInt32()) ? null : "The width is a percentage from 40 to 100.", HasShell);
        Add("appearance.scene", () => SettingValues.Of(shell!.Preferences.Scene),
            value => shell!.SetScene(value.GetString()!) ? null : "The scene must be 'none' or a qualified scene reference such as builtin:sky-lanterns.", HasShell);
        Bool("appearance.scene_match_theme", () => shell!.Preferences.MatchSceneTheme, value => shell!.SetMatchSceneTheme(value), HasShell);
        Add("appearance.scene_motion", () => SettingValues.Of(shell!.Preferences.SceneMotion),
            value => shell!.SetSceneMotion(value.GetString()) ? null : "Scene animation must be auto, on, or off.", HasShell);
        Bool("appearance.scene_custom_opacity", () => shell!.Preferences.SceneCustomOpacity, value => shell!.SetSceneCustomOpacity(value), HasShell);
        Add("appearance.scene_timeline_opacity", () => SettingValues.Of(shell!.Preferences.SceneTimelineOpacity),
            value => shell!.SetSceneTimelineOpacity(value.GetInt32()) ? null : "Timeline opacity must be between 30 and 100.", HasShell);
        Add("appearance.scene_prompt_opacity", () => SettingValues.Of(shell!.Preferences.ScenePromptOpacity),
            value => shell!.SetScenePromptOpacity(value.GetInt32()) ? null : "Prompt opacity must be between 45 and 100.", HasShell);
        Bool("general.reconnect_remote_control", () => shell!.ReconnectRemoteControl, value => shell!.SetReconnectRemoteControl(value), HasShell);
        Add("general.on_close", () => SettingValues.Of(CloseName(shell!.OnClose)), value => { shell!.SetOnClose(CloseOf(value.GetString())); return null; }, HasShell);
        Bool("general.keep_awake", () => shell!.KeepAwake, value => shell!.SetKeepAwake(value), HasShell);
        Add("general.deep_links", () => SettingValues.Of(shell!.DeepLinksEffective),
            value =>
            {
                if (shell!.DeepLinksPolicyBlockedBy?.Invoke() is { } server)
                    return $"External codealta:// links are disabled by the policy of {server}.";
                shell.SetDeepLinks(value.GetBoolean());
                return null;
            }, HasShell);
        Add("general.turn_alerts", () => SettingValues.Of(DesktopPreferences.Name(shell!.TurnAlerts)),
            value => DesktopPreferences.TryParseTurnAlerts(value.GetString(), out var mode) ? Do(() => shell!.SetTurnAlerts(mode)) : "The alerts are all, mark or off.", HasShell);
        Add("general.prompt_popup_delay", () => SettingValues.Of(shell!.PromptPopupDelay),
            value => shell!.SetPromptPopupDelay(value.GetInt32()) ? null
                : $"The prompt popup delay must be between {DesktopPreferences.MinimumPromptPopupDelay} and {DesktopPreferences.MaximumPromptPopupDelay} milliseconds.", HasShell);
        Add("general.gpu_rendering", () => SettingValues.Of(shell!.GpuRendering),
            value => shell!.SetGpuRendering(value.GetString()) ? null : "GPU rendering is auto, on or off.", () => OperatingSystem.IsLinux() && HasShell());
        Add("general.external_editor", () => SettingValues.Write(writer =>
        {
            var editor = shell!.ExternalEditor;
            writer.WriteStartObject();
            writer.WriteString("id", editor.Id);
            writer.WriteString("program", editor.Program);
            writer.WriteString("arguments", editor.Arguments);
            writer.WriteEndObject();
        }), null, HasShell);
        Add("permissions.default_mode", () => SettingValues.Of(shell!.ReviewPermissions ? "default" : "bypassPermissions"),
            value => { shell!.SetReviewPermissions(value.GetString() == "default"); return null; }, HasShell);
        Add("permissions.created_sessions", () => SettingValues.Of(shell!.InheritPermissions ? "creator" : "bypassPermissions"),
            value => { shell!.SetInheritPermissions(value.GetString() == "creator"); return null; }, HasShell);
        Bool("mcp_host.server", () => shell!.McpServer, null, HasShell);
        Bool("mcp_host.tailnet", () => shell!.McpTailnet, null, HasShell);
        var windows = sources.Windows;
        Bool("windows.restore_at_startup", () => windows!.RestoreAtStartup, value => windows!.SetRestoreAtStartup(value), () => windows is not null);

        // The configuration of the user (config.toml).
        Add("sessions.title", () => SettingValues.Of(CodeAlta.Agent.AgentSessionTitles.NameOf(config.LoadGlobalSessionTitleMode())),
            value => CodeAlta.Agent.AgentSessionTitles.ParseMode(value.GetString()) is { } mode ? Do(() => config.SaveGlobalSessionTitleMode(mode)) : "Unknown title mode.");
        Add("other_tools.claude.folder", () => SettingValues.Of(config.LoadGlobal().OtherTools?.Claude?.Folder ?? ""),
            value => Do(() => config.UpdateOtherTools(tools => (tools.Claude ??= new()).Folder = string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim())));
        Bool("other_tools.claude.skills", () => config.LoadOtherTools(null).Claude.Skills,
            value => config.UpdateOtherTools(tools => (tools.Claude ??= new()).Skills = value));
        Bool("other_tools.claude.agents", () => config.LoadOtherTools(null).Claude.Agents,
            value => config.UpdateOtherTools(tools => (tools.Claude ??= new()).Agents = value));
        Bool("other_tools.claude.instructions", () => config.LoadOtherTools(null).Claude.Instructions,
            value => config.UpdateOtherTools(tools => (tools.Claude ??= new()).Instructions = value));
        Add("other_tools.copilot.folder", () => SettingValues.Of(config.LoadGlobal().OtherTools?.Copilot?.Folder ?? ""),
            value => Do(() => config.UpdateOtherTools(tools => (tools.Copilot ??= new()).Folder = string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim())));
        Bool("other_tools.copilot.skills", () => config.LoadOtherTools(null).Copilot.Skills,
            value => config.UpdateOtherTools(tools => (tools.Copilot ??= new()).Skills = value));
        Bool("other_tools.copilot.agents", () => config.LoadOtherTools(null).Copilot.Agents,
            value => config.UpdateOtherTools(tools => (tools.Copilot ??= new()).Agents = value));
        Bool("other_tools.copilot.instructions", () => config.LoadOtherTools(null).Copilot.Instructions,
            value => config.UpdateOtherTools(tools => (tools.Copilot ??= new()).Instructions = value));
        Bool("other_tools.copilot.mcp", () => config.LoadOtherTools(null).Copilot.Mcp,
            value => config.UpdateOtherTools(tools => (tools.Copilot ??= new()).Mcp = value));
        Bool("other_tools.shared.skills", () => config.LoadOtherTools(null).Shared.Skills,
            value => config.UpdateOtherTools(tools => (tools.Shared ??= new()).Skills = value));

        Bool("sessions.prompt_suggestions", config.LoadGlobalPromptSuggestions, config.SaveGlobalPromptSuggestions);
        Bool("sessions.claude_code_conversations", config.LoadGlobalClaudeCodeConversations, config.SaveGlobalClaudeCodeConversations);
        Bool("review.before_commit", config.LoadGlobalReviewBeforeCommit, config.SaveGlobalReviewBeforeCommit);
        Bool("commits.co_author", config.LoadGlobalCommitCoAuthor, config.SaveGlobalCommitCoAuthor);
        // The texts are checked by the store, as on the page: an empty one is the text of CodeAlta.
        Add("commits.co_author_trailer", () => SettingValues.Of(config.LoadGlobalAttributionSettings().CoAuthorTrailer),
            value => SaveAttribution(config, settings => settings with { CoAuthorTrailer = value.GetString()! }));
        Bool("external_writing.attribution", () => config.LoadGlobalAttributionSettings().ExternalWriting,
            value => config.UpdateGlobal(() => config.SaveGlobalAttributionSettings(config.LoadGlobalAttributionSettings() with { ExternalWriting = value })));
        Add("external_writing.instruction", () => SettingValues.Of(config.LoadGlobalAttributionSettings().ExternalWritingInstruction),
            value => SaveAttribution(config, settings => settings with { ExternalWritingInstruction = value.GetString()! }));
        // The id of this instance ([instance] id), made up the first time it is read; the identity checks a new one. An id
        // that is not valid reads as it is written, so that the page shows it and a valid one can replace it.
        var instance = sources.Instance;
        Add("instance.id", () => SettingValues.Of(ReadInstanceId(instance!, config)), value => instance!.SetInstanceId(value.GetString()), () => instance is not null);
        Add("code_mode.mode", () => SettingValues.Of(config.LoadCodeModeMode()), value => Do(() => config.SaveCodeModeMode(value.GetString()!)));
        Add("tools.disabled", () => SettingValues.Of(config.LoadGlobalDisabledTools().Order(StringComparer.Ordinal)),
            value => Do(() => config.SaveGlobalDisabledTools(value.EnumerateArray().Select(static item => item.GetString()!))));
        Add("sandbox.all_sessions", () => SettingValues.Of(config.LoadGlobalSandbox().AllSessions ?? "off"), null);

        // Memory ([memory]): each field is read and saved under the lock of the file, with the bounds of the catalog.
        Bool("memory.enabled", () => config.LoadGlobalMemorySettings().Enabled, value => SaveMemory(config, settings => settings with { Enabled = value }));
        Add("memory.default_session_mode", () => SettingValues.Of(MemoryModes.Format(config.LoadGlobalMemorySettings().DefaultSessionMode)),
            value => MemoryModes.Parse(value.GetString()) is { } mode ? Do(() => SaveMemory(config, settings => settings with { DefaultSessionMode = mode })) : "Unknown memory mode.");
        void MemoryNumber(string id, Func<MemorySettings, int> read, Func<MemorySettings, int, MemorySettings> write)
            => Add(id, () => SettingValues.Of(read(config.LoadGlobalMemorySettings())), value => Do(() => SaveMemory(config, settings => write(settings, value.GetInt32()))));
        void MemoryBool(string id, Func<MemorySettings, bool> read, Func<MemorySettings, bool, MemorySettings> write)
            => Bool(id, () => read(config.LoadGlobalMemorySettings()), value => SaveMemory(config, settings => write(settings, value)));
        MemoryNumber("memory.index_max_lines", static settings => settings.IndexMaxLines, static (settings, value) => settings with { IndexMaxLines = value });
        MemoryNumber("memory.index_max_bytes", static settings => settings.IndexMaxBytes, static (settings, value) => settings with { IndexMaxBytes = value });
        MemoryBool("memory.auto_recall", static settings => settings.AutoRecall, static (settings, value) => settings with { AutoRecall = value });
        MemoryNumber("memory.auto_recall_max_items", static settings => settings.AutoRecallMaxItems, static (settings, value) => settings with { AutoRecallMaxItems = value });
        MemoryBool("memory.ignore_external_context", static settings => settings.IgnoreExternalContext, static (settings, value) => settings with { IgnoreExternalContext = value });
        Add("memory.trusted_mcp_servers", () => SettingValues.Of(config.LoadGlobalMemorySettings().TrustedMcpServers.Order(StringComparer.OrdinalIgnoreCase)),
            value => Do(() => SaveMemory(config, settings => settings with
            {
                TrustedMcpServers = value.EnumerateArray().Select(static item => item.GetString()?.Trim() ?? "").Where(static name => name.Length > 0)
                    .ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            })));
        MemoryBool("memory.auto_extract", static settings => settings.AutoExtract, static (settings, value) => settings with { AutoExtract = value });
        MemoryNumber("memory.extract_idle_minutes", static settings => settings.ExtractIdleMinutes, static (settings, value) => settings with { ExtractIdleMinutes = value });
        MemoryNumber("memory.extract_min_turns", static settings => settings.ExtractMinTurns, static (settings, value) => settings with { ExtractMinTurns = value });
        MemoryBool("memory.auto_consolidate", static settings => settings.AutoConsolidate, static (settings, value) => settings with { AutoConsolidate = value });
        MemoryNumber("memory.consolidate_min_hours", static settings => settings.ConsolidateMinHours, static (settings, value) => settings with { ConsolidateMinHours = value });
        MemoryNumber("memory.consolidate_min_sessions", static settings => settings.ConsolidateMinSessions, static (settings, value) => settings with { ConsolidateMinSessions = value });
        MemoryBool("memory.allow_cross_provider_background", static settings => settings.AllowCrossProviderBackground,
            static (settings, value) => settings with { AllowCrossProviderBackground = value });
        MemoryNumber("memory.max_background_runs_per_day", static settings => settings.MaxBackgroundRunsPerDay, static (settings, value) => settings with { MaxBackgroundRunsPerDay = value });

        Add("worktrees.location", () => SettingValues.Of(WorktreeLocation(config)), value => Locked(config, () => SaveWorktrees(config, value.GetString(), WorktreeFolder(config))));
        Add("worktrees.folder", () => SettingValues.Of(WorktreeFolder(config) ?? ""), value => Locked(config, () =>
        {
            var folder = value.GetString();
            return SaveWorktrees(config, string.IsNullOrWhiteSpace(folder) && WorktreeLocation(config) == WorktreeSettings.CustomName ? WorktreeSettings.GlobalName : WorktreeLocation(config), folder);
        }));

        // A field of a table is read and saved under the lock of the file: two changes at once keep both.
        Bool("speech.enabled", () => config.LoadGlobalSpeechSettings().Enabled,
            value => config.UpdateGlobal(() => config.SaveGlobalSpeechSettings(config.LoadGlobalSpeechSettings() with { Enabled = value })));
        Add("speech.model", () => SettingValues.Of(config.LoadGlobalSpeechSettings().Model), null);
        Add("speech.send", () => SettingValues.Of(config.LoadGlobalSpeechSettings().Send),
            value => Do(() => config.UpdateGlobal(() => config.SaveGlobalSpeechSettings(config.LoadGlobalSpeechSettings() with { Send = value.GetString()! }))));

        Bool("storage.clear_scratchpad_on_startup", () => config.LoadGlobalStorageSettings().ClearScratchpadOnStartup,
            value => config.UpdateGlobal(() => config.SaveGlobalStorageSettings(config.LoadGlobalStorageSettings() with { ClearScratchpadOnStartup = value })));
        Add("storage.session_retention.enabled", () => SettingValues.Of(config.LoadGlobalStorageSettings().SessionRetention.Enabled),
            value => SaveRetention(config, retention => retention with { Enabled = value.GetBoolean() }));
        Add("storage.session_retention.amount", () => SettingValues.Of(config.LoadGlobalStorageSettings().SessionRetention.Amount),
            value => SaveRetention(config, retention => retention with { Amount = value.GetInt32() }));
        Add("storage.session_retention.unit", () => SettingValues.Of(config.LoadGlobalStorageSettings().SessionRetention.Unit),
            value => SaveRetention(config, retention => retention with { Unit = value.GetString()! }));

        Add("logging.level", () => SettingValues.Of(LoggingSettings.LevelName(config.LoadGlobalLoggingSettings().Level)), value =>
        {
            if (!LoggingSettings.TryParseLevel(value.GetString(), out var level) || !LoggingSettings.Levels.Contains(level)) return "Unknown log level.";
            var refused = Do(() => config.UpdateGlobal(() => config.SaveGlobalLoggingSettings(config.LoadGlobalLoggingSettings() with { Level = level })));
            if (refused is null) sources.LoggingSaved?.Invoke();
            return refused;
        });
        foreach (var feature in LogFeatures.All)
        {
            var featureId = feature.Id;
            Add($"logging.features.{featureId}", () =>
            {
                var current = config.LoadGlobalLoggingSettings();
                return SettingValues.Of(current.Features.TryGetValue(featureId, out var level) ? LoggingSettings.LevelName(level) : "default");
            }, value =>
            {
                var text = value.GetString();
                var useDefault = string.IsNullOrEmpty(text) || string.Equals(text, "default", StringComparison.OrdinalIgnoreCase);
                XenoAtom.Logging.LogLevel parsed = default;
                if (!useDefault && (!LoggingSettings.TryParseLevel(text, out parsed) || !LoggingSettings.Levels.Contains(parsed)))
                    return "Unknown log level.";
                var refused = Do(() => config.UpdateGlobal(() =>
                {
                    var current = config.LoadGlobalLoggingSettings();
                    var next = useDefault ? current.Features.Remove(featureId) : current.Features.SetItem(featureId, parsed);
                    config.SaveGlobalLoggingSettings(current with { Features = next });
                }));
                if (refused is null) sources.LoggingSaved?.Invoke();
                return refused;
            });
        }

        // The proxy: the mode is changed here too; the address, the hosts and the authentication on the page, which checks them.
        Add("network.proxy.mode", () => SettingValues.Of(ProxySettings.NameOf(config.LoadGlobalProxySettings().Mode)), value =>
        {
            if (ProxySettings.ParseMode(value.GetString()) is not { } mode) return "Unknown proxy mode.";
            var refused = Locked(config, () =>
            {
                var settings = config.LoadGlobalProxySettings() with { Mode = mode };
                return settings.GetError() ?? Do(() => config.SaveGlobalProxySettings(settings));
            });
            if (refused is null) sources.ProxySaved?.Invoke();
            return refused;
        });
        Add("network.proxy.url", () => SettingValues.Of(config.LoadGlobalProxySettings().Url ?? ""), null);
        Add("network.proxy.no_proxy", () => SettingValues.Of(config.LoadGlobalProxySettings().Bypass), null);
        Add("network.proxy.authentication", () => SettingValues.Of(ProxySettings.NameOf(config.LoadGlobalProxySettings().Authentication)), null);
        Add("network.proxy.user", () => SettingValues.Of(config.LoadGlobalProxySettings().User ?? ""), null);

        Bool("models.fallback.enabled", () => Models(config).Fallback.Enabled, value => SaveFallback(config, fallback => fallback with { Enabled = value }));
        Bool("models.fallback.on_quota", () => Models(config).Fallback.OnQuota, value => SaveFallback(config, fallback => fallback with { OnQuota = value }));
        Bool("models.fallback.on_unavailable", () => Models(config).Fallback.OnUnavailable, value => SaveFallback(config, fallback => fallback with { OnUnavailable = value }));
        Bool("models.fallback.resume", () => Models(config).Fallback.Resume, value => SaveFallback(config, fallback => fallback with { Resume = value }));
        Add("models.fallback.max_resumes", () => SettingValues.Of(Models(config).Fallback.MaxResumes),
            value => { SaveFallback(config, fallback => fallback with { MaxResumes = value.GetInt32() }); return null; });
        Add("models.tiers", () => SettingValues.Write(writer =>
        {
            var tiers = Models(config).Tiers;
            writer.WriteStartObject();
            foreach (var (name, targets) in new[] { ("complex", tiers.Complex), ("standard", tiers.Standard), ("quick", tiers.Quick) })
            {
                writer.WriteStartArray(name);
                foreach (var target in targets) writer.WriteStringValue(target.Format());
                writer.WriteEndArray();
            }

            if (tiers.CustomTiers.Count > 0)
            {
                writer.WriteStartArray("custom_tiers");
                foreach (var custom in tiers.CustomTiers)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", custom.Definition.Tier.Name);
                    if (custom.Definition.Label is not null) writer.WriteString("label", custom.Definition.Label);
                    if (custom.Definition.Description is not null) writer.WriteString("description", custom.Definition.Description);
                    writer.WriteStartArray("models");
                    foreach (var target in custom.Targets) writer.WriteStringValue(target.Format());
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }), null);

        var search = sources.Search;
        bool HasSearch() => search is not null;
        {
            Bool("search.enabled", () => search!.GetSettings().Enabled, value => search!.UpdateSettings(current => current with { Enabled = value }), HasSearch);
            Bool("search.sessions", () => search!.GetSettings().Sessions, value => search!.UpdateSettings(current => current with { Sessions = value }), HasSearch);
            Bool("search.semantic", () => search!.GetSettings().Semantic, null, HasSearch);
            Add("search.model", () => SettingValues.Of(search!.GetSettings().Model), null, HasSearch);
            Add("search.parallelism", () => SettingValues.Of(search!.GetSettings().Parallelism),
                value => { search!.UpdateSettings(current => current with { Parallelism = value.GetInt32() }); return null; }, HasSearch);
            Add("search.excluded", () => SettingValues.Write(writer =>
            {
                var settings = search!.GetSettings();
                writer.WriteStartObject();
                writer.WriteStartArray("projects");
                foreach (var project in settings.ExcludedProjects) writer.WriteStringValue(project);
                writer.WriteEndArray();
                writer.WriteStartArray("spaces");
                foreach (var space in settings.ExcludedSpaces) writer.WriteStringValue(space);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }), null, HasSearch);
        }

        var items = sources.WorkItems;
        bool HasItems() => items is not null;
        {
            Bool("work_items.propose", () => items!.Settings.Propose, value => items!.SaveSettings(items!.Settings with { Propose = value }), HasItems);
            Bool("work_items.notify", () => items!.Settings.Notify, value => items!.SaveSettings(items!.Settings with { Notify = value }), HasItems);
            Add("work_items.start", () => SettingValues.Of(WorkItemSettings.NameOf(items!.Settings.Start)),
                value => WorkItemSettings.ParseStart(value.GetString()) is { } start ? Do(() => items!.SaveSettings(items!.Settings with { Start = start })) : "Unknown start.", HasItems);
            Add("work_items.completed_tasks", () => SettingValues.Of(WorkItemSettings.NameOf(items!.Settings.CompletedTasks)),
                value => WorkItemSettings.ParseClosing(value.GetString()) is { } closing ? Do(() => items!.SaveSettings(items!.Settings with { CompletedTasks = closing })) : "Unknown choice.", HasItems);
            Add("work_items.dismissed_tasks", () => SettingValues.Of(WorkItemSettings.NameOf(items!.Settings.DismissedTasks)),
                value => WorkItemSettings.ParseClosing(value.GetString()) is { } closing ? Do(() => items!.SaveSettings(items!.Settings with { DismissedTasks = closing })) : "Unknown choice.", HasItems);
            Add("work_items.closed_task_days", () => SettingValues.Of(items!.Settings.ClosedTaskDays),
                value => Do(() => items!.SaveSettings(items!.Settings with { ClosedTaskDays = value.GetInt32() })), HasItems);
            Add("work_items.completed_plans", () => SettingValues.Of(WorkItemSettings.NameOf(items!.Settings.CompletedPlans)),
                value => WorkItemSettings.ParsePlanClosing(value.GetString()) is { } closing ? Do(() => items!.SaveSettings(items!.Settings with { CompletedPlans = closing })) : "Unknown choice.", HasItems);
            Add("work_items.plans_folder", () => SettingValues.Of(items!.Settings.PlansFolder),
                value => SavePlansFolder(items!, value.GetString()), HasItems);
        }

        var credentials = sources.Credentials;
        bool HasCredentials() => credentials is not null;
        Bool("secrets.developer_unlock", () => credentials!.Settings.DeveloperInstanceUnlocks(), null, HasCredentials);

        var fleetMoves = sources.FleetMoves;
        Bool("machines.receive_moves", () => fleetMoves!.ReceivesMoves, null, () => fleetMoves is not null);

        var fleetNode = sources.FleetNode;
        bool HasFleetNode() => fleetNode is not null;
        Bool("machines.this_computer.visible", () => fleetNode!.Visible, null, HasFleetNode);
        Bool("machines.this_computer.pair_both_ways", () => fleetNode!.PairBothWays, null, HasFleetNode);
        Bool("machines.this_computer.reachable_through_servers", () => fleetNode!.ReachableThroughServers, null, HasFleetNode);

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    // Reads and saves under the lock of the configuration; the refusal is the reason a change did not happen.
    private static string? Locked(CodeAltaConfigStore config, Func<string?> change)
    {
        string? refused = null;
        config.UpdateGlobal(() => refused = change());
        return refused;
    }

    private static string ReadInstanceId(InstanceIdentity instance, CodeAltaConfigStore config)
    {
        try
        {
            return instance.InstanceId;
        }
        catch (InvalidDataException) when (config.LoadGlobalInstanceIdText() is { } written)
        {
            return written;
        }
    }

    // Runs a save; the refusal of the store is the reason a change did not happen.
    private static string? Do(Action save)
    {
        try
        {
            save();
            return null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or InvalidOperationException or FormatException)
        {
            return exception.Message;
        }
    }

    private static string CloseName(DesktopCloseBehavior behavior) => behavior switch
    {
        DesktopCloseBehavior.KeepRunning => "keep",
        DesktopCloseBehavior.Exit => "exit",
        _ => "ask",
    };

    private static DesktopCloseBehavior CloseOf(string? name) => name switch
    {
        "keep" => DesktopCloseBehavior.KeepRunning,
        "exit" => DesktopCloseBehavior.Exit,
        _ => DesktopCloseBehavior.Ask,
    };

    private static CodeAlta.Catalog.ModelTiers.ModelSettings Models(CodeAltaConfigStore config) => config.LoadGlobalModelSettings();

    private static void SaveFallback(CodeAltaConfigStore config, Func<CodeAlta.Catalog.ModelTiers.ModelFallbackSettings, CodeAlta.Catalog.ModelTiers.ModelFallbackSettings> change)
        => config.UpdateGlobal(() =>
        {
            var settings = config.LoadGlobalModelSettings();
            config.SaveGlobalModelSettings(settings with { Fallback = change(settings.Fallback) });
        });

    // One field of [memory], changed under the lock of the file: two changes at once keep both.
    private static void SaveMemory(CodeAltaConfigStore config, Func<MemorySettings, MemorySettings> change)
        => config.UpdateGlobal(() => config.SaveGlobalMemorySettings(change(config.LoadGlobalMemorySettings())));

    private static string? SaveAttribution(CodeAltaConfigStore config, Func<AttributionSettings, AttributionSettings> change)
        => Do(() => config.UpdateGlobal(() => config.SaveGlobalAttributionSettings(change(config.LoadGlobalAttributionSettings()))));

    private static string? SaveRetention(CodeAltaConfigStore config, Func<SessionRetentionSettings, SessionRetentionSettings> change)
    {
        string? refused = null;
        config.UpdateGlobal(() =>
        {
            var storage = config.LoadGlobalStorageSettings();
            var retention = change(storage.SessionRetention);
            refused = retention.GetValidationError() ?? Do(() => config.SaveGlobalStorageSettings(storage with { SessionRetention = retention }));
        });
        return refused;
    }

    private static string WorktreeLocation(CodeAltaConfigStore config) => config.LoadGlobal().Worktrees?.Location is { Length: > 0 } location ? location : WorktreeSettings.GlobalName;

    private static string? WorktreeFolder(CodeAltaConfigStore config) => config.LoadGlobal().Worktrees?.Folder;

    private static string? SavePlansFolder(WorkItemService items, string? raw)
    {
        string folder;
        if (string.IsNullOrWhiteSpace(raw))
        {
            folder = WorkItemFiles.PlansFolder;
        }
        else if (!WorkItemFiles.TryNormalizePlansFolder(raw, out folder, out var error))
        {
            return error;
        }

        return Do(() => items.SaveSettings(items.Settings with { PlansFolder = folder }));
    }

    // The rules of the Worktrees page: a folder of the user's own needs a folder, and a folder must be one CodeAlta can use.
    private static string? SaveWorktrees(CodeAltaConfigStore config, string? location, string? folder)
    {
        folder = string.IsNullOrWhiteSpace(folder) ? null : folder.Trim();
        if (location is not (WorktreeSettings.GlobalName or WorktreeSettings.ProjectName or WorktreeSettings.CustomName)) return "Unknown place for worktrees.";
        if (folder is not null && WorktreeSettings.ResolveFolder(folder) is null) return "The folder for worktrees is not a full path.";
        if (location == WorktreeSettings.CustomName && folder is null) return "A folder you choose needs a folder for worktrees.";
        return Do(() => config.SaveGlobalWorktreeSettings(location, folder));
    }
}