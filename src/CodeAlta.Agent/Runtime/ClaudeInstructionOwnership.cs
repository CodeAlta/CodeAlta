using System.Text.Json;

namespace CodeAlta.Agent.Runtime;

/// <summary>Resolves which instruction files the Claude Code CLI loads for a launch.</summary>
public static class ClaudeInstructionOwnership
{
    private const string ConfigDirectoryVariable = "CLAUDE_CONFIG_DIR";

    /// <summary>Environment variable that disables Claude Code's native CLAUDE.md and auto-memory loading.</summary>
    public const string DisableClaudeMdsVariable = "CLAUDE_CODE_DISABLE_CLAUDE_MDS";

    /// <summary>Gets the account folder in launch order: config_dir overrides even the provider's environment.</summary>
    /// <exception cref="ArgumentException">The configured folder is not a valid path.</exception>
    public static string ResolveAccountFolder(string? configDir, IReadOnlyDictionary<string, string>? providerEnv,
        AgentProcessEnvironment? sessionEnv, Func<string, string?>? inherited)
        => ResolveAccountFolder(configDir, providerEnv, sessionEnv, inherited, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string ResolveAccountFolder(string? configDir, IReadOnlyDictionary<string, string>? providerEnv,
        AgentProcessEnvironment? sessionEnv, Func<string, string?>? inherited, string home)
        => ConfigurationFolder.ExpandConfigDirectory(configDir, home)
            ?? ConfigurationFolder.ExpandConfigDirectory(LaunchVariable(ConfigDirectoryVariable, providerEnv, sessionEnv, inherited), home)
            ?? Path.Combine(home, ".claude");

    /// <summary>Determines whether the environment at launch disables native instruction loading.</summary>
    public static bool IsNativeClaudeMdsDisabled(
        bool disableClaudeMdsToggle,
        IReadOnlyDictionary<string, string>? providerEnvironment = null,
        AgentProcessEnvironment? sessionEnvironment = null,
        Func<string, string?>? inheritedEnvironment = null)
        => IsTruthyFlag(LaunchVariable(DisableClaudeMdsVariable, providerEnvironment, sessionEnvironment, inheritedEnvironment,
            disableClaudeMdsToggle ? "1" : null));

    private static string? LaunchVariable(string name, IReadOnlyDictionary<string, string>? provider,
        AgentProcessEnvironment? session, Func<string, string?>? inherited, string? toggle = null)
        => provider?.GetValueOrDefault(name) ?? toggle ?? session?.Get(name) ?? (inherited ?? Environment.GetEnvironmentVariable)(name);

    // Claude Code overlays settings.env on its launch environment, even for an explicit "0".
    // Read highest precedence first. Managed settings aren't part of user discovery.
    internal static bool? SettingsDisableClaudeMds(IReadOnlyList<string>? arguments, string? account, string? workingDirectory)
    {
        if (arguments is not null)
        {
            for (var i = arguments.Count - 1; i >= 0; i--)
            {
                var arg = arguments[i];
                var value = arg.StartsWith("--settings=", StringComparison.Ordinal) ? arg["--settings=".Length..]
                    : arg == "--settings" && i + 1 < arguments.Count ? arguments[i + 1] : null;
                if (value is null) continue;
                if (ReadSetting(value, workingDirectory) is { } disabled) return disabled;
                break;
            }
        }

        return ReadSetting(Path.Combine(".claude", "settings.local.json"), workingDirectory)
            ?? ReadSetting(Path.Combine(".claude", "settings.json"), workingDirectory)
            ?? ReadSetting("settings.json", account);
    }

    private static bool? ReadSetting(string value, string? directory)
    {
        try
        {
            var json = value.Trim();
            if (!json.StartsWith('{'))
            {
                if (directory is null && !Path.IsPathFullyQualified(json)) return null;
                var file = directory is null ? json : Path.GetFullPath(json, directory);
                var read = InstructionDocumentLoader.TryReadSafeTextFile(file, null, null, requireContainment: false,
                    maxBytes: InstructionDocumentLoader.MaximumTopLevelInstructionBytes, userCodeAltaRoot: null);
                if (read.Text is null) return null;
                json = read.Text;
            }

            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("env", out var env) &&
                env.ValueKind == JsonValueKind.Object && env.TryGetProperty(DisableClaudeMdsVariable, out var flag) &&
                flag.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number)
            {
                return IsTruthyFlag(flag.ToString());
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            // Missing or malformed settings contribute no override.
        }

        return null;
    }

    private static bool IsTruthyFlag(string? value)
    {
        var trimmed = value?.Trim();
        return trimmed is "1" || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase) || string.Equals(trimmed, "on", StringComparison.OrdinalIgnoreCase);
    }
}
