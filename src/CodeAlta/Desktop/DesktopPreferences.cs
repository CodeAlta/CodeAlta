using System.Collections.Immutable;
using System.Text.Json;
using CodeAlta.Core.IO;

namespace CodeAlta.Desktop;

/// <summary>What closing the window does.</summary>
internal enum DesktopCloseBehavior
{
    /// <summary>The user is asked, each time, until an answer is remembered.</summary>
    Ask,

    /// <summary>
    /// The window is hidden and the application keeps running, with its icon in the notification area (the menu
    /// bar on macOS); sessions keep running.
    /// </summary>
    KeepRunning,

    /// <summary>The application exits.</summary>
    Exit,
}

/// <summary>
/// What the host itself has to know about how the window behaves; kept in the application data root, beside
/// the appearance. The page's own preferences (theme, language, layout) stay in the page.
/// </summary>
/// <param name="OnClose">What closing the window does.</param>
/// <param name="McpServer">Whether the MCP server of the application runs: other applications drive the window through it.</param>
/// <param name="SessionWidth">
/// The width of the conversations, in percent of the space of a session: the host keeps it because the
/// <c>alta appearance</c> commands read and change it.
/// </param>
/// <param name="Zoom">
/// The zoom of the window's view, in percent: the host keeps it because it applies it to the view before the page
/// loads.
/// </param>
/// <param name="ReviewPermissions">
/// Whether the commands and the file changes of a session are reviewed instead of being approved automatically,
/// when neither the session nor its provider has a permission mode that says it. Off unless the user turned it
/// on: the sessions bypass permissions, as they did before the setting existed. The host keeps it because it is
/// the default permission policy of the sessions it owns, read at every send.
/// </param>
/// <param name="InheritPermissions">
/// Whether a session that another session creates takes the permission mode of its creator. Off unless the user
/// turned it on: such a session does not ask. The host keeps it because it reads it when a session is created.
/// </param>
/// <param name="ReconnectRemoteControl">
/// Whether the sessions that had Remote Control on when CodeAlta exited have it turned on again when it starts.
/// Off unless the user turned it on.
/// </param>
/// <param name="KeepAwake">
/// Whether the computer is kept from going to idle sleep while CodeAlta runs, so that its sessions, automations and
/// reminders keep going with the window hidden. On unless the user turned it off.
/// </param>
internal sealed record DesktopPreferences(DesktopCloseBehavior OnClose, bool McpServer = true, int SessionWidth = DesktopPreferences.DefaultSessionWidth,
    int Zoom = DesktopPreferences.DefaultZoom, bool ReviewPermissions = false, bool InheritPermissions = false, bool ReconnectRemoteControl = false,
    bool KeepAwake = true)
{
    /// <summary>The most sessions whose Remote Control is remembered, the last turned on first.</summary>
    internal const int MaximumRemoteControlSessions = 32;

    /// <summary>
    /// The sessions that have Remote Control on, the last turned on first: those the reconnect setting turns on
    /// again when CodeAlta starts.
    /// </summary>
    internal ImmutableArray<string> RemoteControlSessions { get; init; } = [];

    /// <summary>
    /// The editor the user chose to open folders and files in beside the code editor of CodeAlta; none until the
    /// user chose one, and then the first editor found on the machine is used.
    /// </summary>
    internal ExternalEditorChoice ExternalEditor { get; init; } = ExternalEditorChoice.None;

    /// <summary>
    /// Whether the MCP server listens on the Tailscale network when the computer is on one, for the applications of
    /// the other computers of that network. Off unless the user turned it on.
    /// </summary>
    internal bool McpTailnet { get; init; }

    /// <summary>
    /// What tells the user that a session is done or waits for them while CodeAlta is in the background: a notification
    /// and the mark of the application unless the user chose otherwise.
    /// </summary>
    internal DesktopTurnAlertMode TurnAlerts { get; init; } = DesktopTurnAlertMode.All;

    /// <summary>
    /// Whether external <c>codealta://</c> deep links are accepted and registered with the operating system.
    /// On unless the user turned it off (or an organization policy disables it).
    /// </summary>
    internal bool DeepLinks { get; init; } = true;

    /// <summary>Global session scene selection (<c>"none"</c> by default for zero overhead, or a qualified <c>SceneRef</c>).</summary>
    internal string Scene { get; init; } = CodeAlta.Catalog.Scenes.ScopedAppearance.SceneNone;

    /// <summary>Unconditional rendering kill switch independent of scoped selections (safe reset).</summary>
    internal bool ScenesDisabled { get; init; }

    /// <summary>Whether selecting a scene applies its preferred theme and color scheme by default.</summary>
    internal bool MatchSceneTheme { get; init; } = true;

    /// <summary>Global scene animation mode: <c>"auto"</c>, <c>"on"</c>, or <c>"off"</c>.</summary>
    internal string SceneMotion { get; init; } = "auto";

    /// <summary>Whether global timeline/prompt opacity sliders override each scene's proposed defaults.</summary>
    internal bool SceneCustomOpacity { get; init; }

    /// <summary>Global timeline surface opacity override (30–100) used when <see cref="SceneCustomOpacity"/> is true.</summary>
    internal int SceneTimelineOpacity { get; init; } = CodeAlta.Catalog.Scenes.ScopedAppearance.DefaultDarkTimelineOpacity;

    /// <summary>Global prompt composer surface opacity override (45–100) used when <see cref="SceneCustomOpacity"/> is true.</summary>
    internal int ScenePromptOpacity { get; init; } = CodeAlta.Catalog.Scenes.ScopedAppearance.DefaultDarkPromptOpacity;

    /// <summary>Whether the GPU draws the windows on Linux: <c>auto</c>, <c>on</c> or <c>off</c> (see <see cref="DesktopGpuRendering"/>). Read at the start.</summary>
    internal string GpuRendering { get; init; } = DesktopGpuRendering.Automatic;

    /// <summary>The shortest delay before a prompt trigger character opens its popup, in milliseconds (immediate).</summary>
    internal const int MinimumPromptPopupDelay = 0;

    /// <summary>The default delay before a prompt trigger character opens its popup, in milliseconds (immediate).</summary>
    internal const int DefaultPromptPopupDelay = 0;

    /// <summary>The longest delay before a prompt trigger character opens its popup, in milliseconds.</summary>
    internal const int MaximumPromptPopupDelay = 2000;

    /// <summary>Whether a delay in milliseconds is within the supported bounds for prompt popups.</summary>
    internal static bool IsPromptPopupDelay(int value) => value is >= MinimumPromptPopupDelay and <= MaximumPromptPopupDelay;

    /// <summary>
    /// Milliseconds to wait after typing a prompt trigger character (<c>/</c>, <c>#</c> or <c>@</c>) before opening
    /// its popup (0–2000). Zero opens the popup immediately.
    /// </summary>
    internal int PromptPopupDelay { get; init; } = DefaultPromptPopupDelay;

    /// <summary>Gets whether <paramref name="value"/> is a valid scene animation mode (<c>auto</c>, <c>on</c>, or <c>off</c>).</summary>
    internal static bool IsSceneMotion(string? value) => value is "auto" or "on" or "off";

    /// <summary>
    /// The preferences CodeAlta starts with: without the reconnect setting, the sessions that had Remote Control on
    /// are off now, and are forgotten, so that the setting turned on later turns on again only those that are on
    /// when CodeAlta exits next.
    /// </summary>
    internal DesktopPreferences AtStart() => ReconnectRemoteControl || RemoteControlSessions.IsDefaultOrEmpty ? this : this with { RemoteControlSessions = [] };

    /// <summary>The least width of a conversation, in percent.</summary>
    internal const int MinimumSessionWidth = CodeAlta.LiveTool.IAltaAppearance.MinimumSessionWidth;

    /// <summary>The width of a conversation until the user changes it, in percent.</summary>
    internal const int DefaultSessionWidth = CodeAlta.LiveTool.IAltaAppearance.DefaultSessionWidth;

    /// <summary>The width of a conversation that takes the whole space of a session.</summary>
    internal const int MaximumSessionWidth = CodeAlta.LiveTool.IAltaAppearance.MaximumSessionWidth;

    /// <summary>Whether a number is a width that can be kept.</summary>
    internal static bool IsSessionWidth(int value) => value is >= MinimumSessionWidth and <= MaximumSessionWidth;

    /// <summary>The zoom of a view that is not zoomed, in percent.</summary>
    internal const int DefaultZoom = 100;

    // The steps of the zoom keys: Chrome's preset zoom levels, in whole percent. The first and the last are the
    // bounds of a zoom that is kept, and NeoAstra's own bounds of a zoom factor.
    private static readonly ImmutableArray<int> ZoomSteps = [25, 33, 50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200, 250, 300, 400, 500];

    /// <summary>Whether a number is a zoom that can be kept.</summary>
    internal static bool IsZoom(int value) => value >= ZoomSteps[0] && value <= ZoomSteps[^1];

    /// <summary>
    /// The zoom one step above (<paramref name="direction"/> 1) or below (-1) <paramref name="zoom"/>, within the
    /// bounds; 0 resets it.
    /// </summary>
    internal static int NextZoom(int zoom, int direction) => direction switch
    {
        > 0 => ZoomSteps.FirstOrDefault(step => step > zoom, ZoomSteps[^1]),
        < 0 => ZoomSteps.LastOrDefault(step => step < zoom, ZoomSteps[0]),
        _ => DefaultZoom,
    };

    private const string FileName = "preferences.json";
    private const int MaximumFileBytes = 16 * 1024;

    /// <summary>The preferences of a new profile: closing the window asks what to do.</summary>
    internal static DesktopPreferences Default { get; } = new(DesktopCloseBehavior.Ask);

    /// <summary>Reads the preferences; an unreadable file gives the defaults with external links off.</summary>
    internal static DesktopPreferences Load(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        try
        {
            var path = Path.Combine(dataRoot, FileName);
            using var file = StagedFileReplacement.OpenReplacedFile(path);
            if (file is null) return Default;
            if (file.Length is 0 or > MaximumFileBytes) return Default with { DeepLinks = false };
            using var document = JsonDocument.Parse(file);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Default with { DeepLinks = false };
            // The server runs unless it was turned off: a file written before it existed says nothing about it.
            var server = !(root.TryGetProperty("mcpServer", out var running) && running.ValueKind == JsonValueKind.False);
            // The default width unless the file says otherwise, with a width that is one.
            var width = root.TryGetProperty("sessionWidth", out var wide) && wide.ValueKind == JsonValueKind.Number && wide.TryGetInt32(out var percent) && IsSessionWidth(percent)
                ? percent : DefaultSessionWidth;
            // Approved automatically unless the file says otherwise: only the choice to review is written.
            var review = root.TryGetProperty("reviewPermissions", out var reviewed) && reviewed.ValueKind == JsonValueKind.True;
            // A session another session creates does not ask unless the file says otherwise.
            var inherit = root.TryGetProperty("inheritPermissions", out var inherited) && inherited.ValueKind == JsonValueKind.True;
            var zoom = root.TryGetProperty("zoom", out var zoomed) && zoomed.ValueKind == JsonValueKind.Number && zoomed.TryGetInt32(out var factor) && IsZoom(factor)
                ? factor : DefaultZoom;
            // Not reconnected unless the file says so; a session that is not one is left out.
            var reconnect = root.TryGetProperty("reconnectRemoteControl", out var reconnected) && reconnected.ValueKind == JsonValueKind.True;
            // Kept awake unless it was turned off: a file written before the setting existed says nothing about it.
            var awake = !(root.TryGetProperty("keepAwake", out var kept) && kept.ValueKind == JsonValueKind.False);
            ImmutableArray<string> remote = root.TryGetProperty("remoteControlSessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array
                ? [.. sessions.EnumerateArray().Where(static id => id.ValueKind == JsonValueKind.String).Select(static id => id.GetString()!)
                    .Where(IsSessionId).Distinct(StringComparer.Ordinal).Take(MaximumRemoteControlSessions)]
                : [];
            // No editor chosen unless the file names one that is one.
            var editor = root.TryGetProperty("externalEditor", out var chosen) && chosen.ValueKind == JsonValueKind.Object
                ? ExternalEditorChoice.Valid(Text(chosen, "id"), Text(chosen, "program"), Text(chosen, "arguments")) ?? ExternalEditorChoice.None
                : ExternalEditorChoice.None;
            // The server listens on this computer alone unless the file says otherwise.
            var tailnet = root.TryGetProperty("mcpTailnet", out var onTailnet) && onTailnet.ValueKind == JsonValueKind.True;
            // A notification and the mark unless the file names another choice.
            var alerts = root.TryGetProperty("turnAlerts", out var alerted) && alerted.ValueKind == JsonValueKind.String && TryParseTurnAlerts(alerted.GetString(), out var mode)
                ? mode : DesktopTurnAlertMode.All;
            // Older versions have no key. A malformed setting cannot turn the handler back on.
            var deepLinks = !root.TryGetProperty("deepLinks", out var links) || links.ValueKind == JsonValueKind.True;
            var scene = root.TryGetProperty("scene", out var sceneEl) && sceneEl.ValueKind == JsonValueKind.String
                && CodeAlta.Catalog.Scenes.ScopedAppearance.NormalizeSceneValue(sceneEl.GetString()) is { } normScene
                ? normScene : CodeAlta.Catalog.Scenes.ScopedAppearance.SceneNone;
            var scenesDisabled = root.TryGetProperty("scenesDisabled", out var sdEl) && sdEl.ValueKind == JsonValueKind.True;
            var matchSceneTheme = !root.TryGetProperty("matchSceneTheme", out var mstEl) || mstEl.ValueKind != JsonValueKind.False;
            var sceneMotion = root.TryGetProperty("sceneMotion", out var smEl) && smEl.ValueKind == JsonValueKind.String && IsSceneMotion(smEl.GetString())
                ? smEl.GetString()! : "auto";
            var sceneCustomOpacity = root.TryGetProperty("sceneCustomOpacity", out var scoEl) && scoEl.ValueKind == JsonValueKind.True;
            var sceneTlOpacity = root.TryGetProperty("sceneTimelineOpacity", out var stlEl) && stlEl.ValueKind == JsonValueKind.Number
                && stlEl.TryGetInt32(out var stlVal)
                && stlVal is >= CodeAlta.Catalog.Scenes.ScopedAppearance.MinimumTimelineOpacity and <= CodeAlta.Catalog.Scenes.ScopedAppearance.MaximumOpacity
                ? stlVal : CodeAlta.Catalog.Scenes.ScopedAppearance.DefaultDarkTimelineOpacity;
            var scenePrOpacity = root.TryGetProperty("scenePromptOpacity", out var sprEl) && sprEl.ValueKind == JsonValueKind.Number
                && sprEl.TryGetInt32(out var sprVal)
                && sprVal is >= CodeAlta.Catalog.Scenes.ScopedAppearance.MinimumPromptOpacity and <= CodeAlta.Catalog.Scenes.ScopedAppearance.MaximumOpacity
                ? sprVal : CodeAlta.Catalog.Scenes.ScopedAppearance.DefaultDarkPromptOpacity;
            var promptPopupDelay = root.TryGetProperty("promptPopupDelay", out var delayEl) && delayEl.ValueKind == JsonValueKind.Number
                && delayEl.TryGetInt32(out var delayVal) && IsPromptPopupDelay(delayVal)
                ? delayVal : DefaultPromptPopupDelay;
            var gpuRendering = Text(root, "gpuRendering") is { } gpu && DesktopGpuRendering.IsMode(gpu) ? gpu : DesktopGpuRendering.Automatic;
            if (root.TryGetProperty("onClose", out var value) && value.ValueKind == JsonValueKind.String && TryParse(value.GetString(), out var behavior))
                return new(behavior, server, width, zoom, review, inherit, reconnect, awake)
                {
                    RemoteControlSessions = remote, ExternalEditor = editor, McpTailnet = tailnet, TurnAlerts = alerts, DeepLinks = deepLinks,
                    Scene = scene, ScenesDisabled = scenesDisabled, MatchSceneTheme = matchSceneTheme, SceneMotion = sceneMotion,
                    SceneCustomOpacity = sceneCustomOpacity, SceneTimelineOpacity = sceneTlOpacity, ScenePromptOpacity = scenePrOpacity,
                    PromptPopupDelay = promptPopupDelay, GpuRendering = gpuRendering,
                };
            // Written before the question existed, by the switch of the settings: the user had chosen.
            return root.TryGetProperty("closeToTray", out var tray) && tray.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? new(tray.GetBoolean() ? DesktopCloseBehavior.KeepRunning : DesktopCloseBehavior.Exit, server, width, zoom, review, inherit, reconnect, awake)
                {
                    RemoteControlSessions = remote, ExternalEditor = editor, McpTailnet = tailnet, TurnAlerts = alerts, DeepLinks = deepLinks,
                    Scene = scene, ScenesDisabled = scenesDisabled, MatchSceneTheme = matchSceneTheme, SceneMotion = sceneMotion,
                    SceneCustomOpacity = sceneCustomOpacity, SceneTimelineOpacity = sceneTlOpacity, ScenePromptOpacity = scenePrOpacity,
                    PromptPopupDelay = promptPopupDelay, GpuRendering = gpuRendering,
                }
                : Default with
                {
                    McpServer = server, SessionWidth = width, Zoom = zoom, ReviewPermissions = review, InheritPermissions = inherit,
                    ReconnectRemoteControl = reconnect, KeepAwake = awake, RemoteControlSessions = remote, ExternalEditor = editor, McpTailnet = tailnet, TurnAlerts = alerts, DeepLinks = deepLinks,
                    Scene = scene, ScenesDisabled = scenesDisabled, MatchSceneTheme = matchSceneTheme, SceneMotion = sceneMotion,
                    SceneCustomOpacity = sceneCustomOpacity, SceneTimelineOpacity = sceneTlOpacity, ScenePromptOpacity = scenePrOpacity,
                    PromptPopupDelay = promptPopupDelay, GpuRendering = gpuRendering,
                };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return Default with { DeepLinks = false };
        }
    }

    /// <summary>Writes the preferences; a failure leaves the previous file, and the choice holds until the application exits.</summary>
    internal bool Save(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        try
        {
            Directory.CreateDirectory(dataRoot);
            var path = Path.Combine(dataRoot, FileName);
            // The server runs unless the file says otherwise: only the choice to turn it off is written.
            SafeFile.WriteAllText(path, "{\"onClose\":\"" + Name(OnClose) + "\"" + (McpServer ? "" : ",\"mcpServer\":false")
                + (McpTailnet ? ",\"mcpTailnet\":true" : "")
                + (SessionWidth == DefaultSessionWidth ? "" : ",\"sessionWidth\":" + SessionWidth.ToString(System.Globalization.CultureInfo.InvariantCulture))
                + (Zoom == DefaultZoom ? "" : ",\"zoom\":" + Zoom.ToString(System.Globalization.CultureInfo.InvariantCulture))
                + (ReviewPermissions ? ",\"reviewPermissions\":true" : "") + (InheritPermissions ? ",\"inheritPermissions\":true" : "")
                + (ReconnectRemoteControl ? ",\"reconnectRemoteControl\":true" : "")
                + (KeepAwake ? "" : ",\"keepAwake\":false")
                + (DeepLinks ? "" : ",\"deepLinks\":false")
                + (TurnAlerts == DesktopTurnAlertMode.All ? "" : ",\"turnAlerts\":\"" + Name(TurnAlerts) + "\"")
                + (RemoteControlSessions.IsDefaultOrEmpty ? "" : ",\"remoteControlSessions\":" + JsonSerializer.Serialize(RemoteControlSessions.ToArray(), DesktopPreferencesJson.Default.StringArray))
                + (ExternalEditor.Id is not { } editor ? "" : ",\"externalEditor\":{\"id\":" + Quoted(editor)
                    + (ExternalEditor.Program is { } program ? ",\"program\":" + Quoted(program) : "")
                    + (ExternalEditor.Arguments is { } arguments ? ",\"arguments\":" + Quoted(arguments) : "") + "}")
                + (Scene == CodeAlta.Catalog.Scenes.ScopedAppearance.SceneNone ? "" : ",\"scene\":" + Quoted(Scene))
                + (ScenesDisabled ? ",\"scenesDisabled\":true" : "")
                + (MatchSceneTheme ? "" : ",\"matchSceneTheme\":false")
                + (SceneMotion == "auto" ? "" : ",\"sceneMotion\":" + Quoted(SceneMotion))
                + (SceneCustomOpacity ? ",\"sceneCustomOpacity\":true" : "")
                + (SceneTimelineOpacity == CodeAlta.Catalog.Scenes.ScopedAppearance.DefaultDarkTimelineOpacity ? "" : ",\"sceneTimelineOpacity\":" + SceneTimelineOpacity.ToString(System.Globalization.CultureInfo.InvariantCulture))
                + (ScenePromptOpacity == CodeAlta.Catalog.Scenes.ScopedAppearance.DefaultDarkPromptOpacity ? "" : ",\"scenePromptOpacity\":" + ScenePromptOpacity.ToString(System.Globalization.CultureInfo.InvariantCulture))
                + (PromptPopupDelay == DefaultPromptPopupDelay ? "" : ",\"promptPopupDelay\":" + PromptPopupDelay.ToString(System.Globalization.CultureInfo.InvariantCulture))
                + (GpuRendering == DesktopGpuRendering.Automatic ? "" : ",\"gpuRendering\":" + Quoted(GpuRendering))
                + "}");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string Quoted(string value) => JsonSerializer.Serialize(value, DesktopPreferencesJson.Default.String);

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // A session identity as the catalog writes them: what the file says of another thing is left out.
    private static bool IsSessionId(string value) => value.Length is > 0 and <= 128 && !value.Any(char.IsControl) && value == value.Trim();

    /// <summary>The name of a behavior in the file and for the page: <c>ask</c>, <c>keep</c> or <c>exit</c>.</summary>
    internal static string Name(DesktopCloseBehavior behavior) => behavior switch
    {
        DesktopCloseBehavior.KeepRunning => "keep",
        DesktopCloseBehavior.Exit => "exit",
        _ => "ask",
    };

    /// <summary>The name of a mode of the alerts in the file and for the page: <c>all</c>, <c>mark</c> or <c>off</c>.</summary>
    internal static string Name(DesktopTurnAlertMode mode) => mode switch
    {
        DesktopTurnAlertMode.Mark => "mark",
        DesktopTurnAlertMode.Off => "off",
        _ => "all",
    };

    /// <summary>The mode of the alerts that <paramref name="name"/> names; false for anything else.</summary>
    internal static bool TryParseTurnAlerts(string? name, out DesktopTurnAlertMode mode)
    {
        mode = name switch
        {
            "mark" => DesktopTurnAlertMode.Mark,
            "off" => DesktopTurnAlertMode.Off,
            _ => DesktopTurnAlertMode.All,
        };
        return name is "all" or "mark" or "off";
    }

    /// <summary>The behavior that <paramref name="name"/> names; false for anything else.</summary>
    internal static bool TryParse(string? name, out DesktopCloseBehavior behavior)
    {
        behavior = name switch
        {
            "keep" => DesktopCloseBehavior.KeepRunning,
            "exit" => DesktopCloseBehavior.Exit,
            _ => DesktopCloseBehavior.Ask,
        };
        return name is "ask" or "keep" or "exit";
    }
}

/// <summary>
/// Writes the preferences of the application one write at a time, each with the preferences as they are when it is
/// made: two changes made at the same time (a setting of the user, a session that turns Remote Control on) never
/// leave the file with the older one.
/// </summary>
/// <param name="dataRoot">Where the preferences are kept.</param>
/// <param name="latest">The preferences as they are now.</param>
internal sealed class DesktopPreferencesWriter(string dataRoot, Func<DesktopPreferences> latest)
{
    private readonly Lock _gate = new();

    /// <summary>Writes the preferences as they are now; false when the file could not be written.</summary>
    internal bool Write()
    {
        lock (_gate) return latest().Save(dataRoot);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class DesktopPreferencesJson : System.Text.Json.Serialization.JsonSerializerContext;
