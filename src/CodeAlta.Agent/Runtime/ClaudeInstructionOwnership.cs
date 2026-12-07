namespace CodeAlta.Agent.Runtime;

/// <summary>
/// Resolves effective ownership of Claude Code native instruction files (<c>CLAUDE.md</c>, <c>.claude/CLAUDE.md</c>,
/// <c>CLAUDE.local.md</c>, <c>.claude/rules/**</c>) using the exact environment precedence applied at CLI launch.
/// </summary>
public static class ClaudeInstructionOwnership
{
    /// <summary>Environment variable that disables Claude Code's native CLAUDE.md and auto-memory loading.</summary>
    public const string DisableClaudeMdsVariable = "CLAUDE_CODE_DISABLE_CLAUDE_MDS";

    /// <summary>
    /// Determines whether Claude Code native CLAUDE.md loading will be disabled for a launch, combining provider
    /// environment overrides, the provider's <c>disable_claude_mds</c> toggle, session environment variables, and
    /// inherited process environment variables in exact launch precedence order.
    /// </summary>
    public static bool IsNativeClaudeMdsDisabled(
        bool disableClaudeMdsToggle,
        IReadOnlyDictionary<string, string>? providerEnvironment = null,
        CodeAlta.Agent.AgentProcessEnvironment? sessionEnvironment = null,
        Func<string, string?>? inheritedEnvironment = null)
    {
        // 1. Provider explicit environment variables have highest precedence (applied last in ClaudeCodeLauncher.CreateEnvironment).
        if (providerEnvironment is not null && TryGetCaseInsensitive(providerEnvironment, DisableClaudeMdsVariable, out var providerValue))
        {
            return IsTruthyFlag(providerValue);
        }

        // 2. Provider `disable_claude_mds` toggle sets CLAUDE_CODE_DISABLE_CLAUDE_MDS=1 when true.
        if (disableClaudeMdsToggle)
        {
            return true;
        }

        // 3. Session environment (applied before provider overrides).
        if (sessionEnvironment is not null)
        {
            var probe = new Dictionary<string, string?>(StringComparer.Ordinal);
            sessionEnvironment.ApplyTo(probe);
            if (TryGetCaseInsensitiveNullable(probe, DisableClaudeMdsVariable, out var sessionValue))
            {
                return IsTruthyFlag(sessionValue);
            }
        }

        // 4. Inherited process environment.
        var inherited = (inheritedEnvironment ?? Environment.GetEnvironmentVariable)(DisableClaudeMdsVariable);
        return IsTruthyFlag(inherited);
    }

    private static bool IsTruthyFlag(string? value)
    {
        var trimmed = value?.Trim();
        return string.Equals(trimmed, "1", StringComparison.Ordinal) ||
               string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetCaseInsensitive(IReadOnlyDictionary<string, string> env, string key, out string? value)
    {
        if (env.TryGetValue(key, out value)) return true;
        foreach (var (k, v) in env)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool TryGetCaseInsensitiveNullable(IReadOnlyDictionary<string, string?> env, string key, out string? value)
    {
        if (env.TryGetValue(key, out value)) return true;
        foreach (var (k, v) in env)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }

        value = null;
        return false;
    }
}
