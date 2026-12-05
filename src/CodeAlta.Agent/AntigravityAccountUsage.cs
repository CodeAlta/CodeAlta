using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace CodeAlta.Agent;

/// <summary>The Antigravity CLI of Google (<c>agy</c>), which runs as an ACP agent (<c>agy acp</c>).</summary>
public static class AntigravityCli
{
    /// <summary>
    /// Gets whether a command line starts the ACP server of the CLI: its executable (<c>agy</c>, or
    /// <c>antigravity</c> as its archive names it) with the argument <c>acp</c>.
    /// </summary>
    /// <param name="command">The executable: a name on <c>PATH</c> or a path, with the separators of any system.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <returns>True for the ACP server of the CLI.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static bool IsAcpServer(string command, IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(arguments);
        var name = Path.GetFileNameWithoutExtension(command[(command.LastIndexOfAny(['/', '\\']) + 1)..]);
        return (name.Equals("agy", StringComparison.OrdinalIgnoreCase) || name.Equals("antigravity", StringComparison.OrdinalIgnoreCase)) &&
               arguments.Contains("acp", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Removes explicit profile directory flags (<c>--gemini-dir</c>, <c>--gemini_dir</c>, <c>--app-data-dir</c>,
    /// <c>--app_data_dir</c>) and their values from an argument list so a duplicated provider does not override its own
    /// isolated <c>data_dir</c>.
    /// </summary>
    /// <param name="arguments">The arguments to filter.</param>
    /// <returns>The remaining arguments in their original order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is null.</exception>
    public static IReadOnlyList<string> StripProfileFlags(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var list = arguments as IReadOnlyList<string> ?? [.. arguments];
        var result = new List<string>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            var argument = list[i];
            if (IsProfileFlagWithValue(argument))
            {
                continue;
            }

            if (IsProfileFlagName(argument))
            {
                if (i + 1 < list.Count)
                {
                    i++;
                }

                continue;
            }

            result.Add(argument);
        }

        return result;
    }

    /// <summary>
    /// Gets whether the effective profile of <c>agy acp</c> (<paramref name="arguments"/> and
    /// <paramref name="dataDirectory"/>) targets a folder other than the user's default <c>.gemini</c> profile, so
    /// file-based token storage (<c>AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1</c>) should isolate OAuth credentials from the
    /// shared OS keyring.
    /// </summary>
    /// <param name="dataDirectory">Optional data folder of the provider (leading <c>~</c> expanded).</param>
    /// <param name="arguments">Optional arguments configured on the ACP provider.</param>
    /// <param name="userHome">The user's home directory, or <see langword="null"/> when unavailable.</param>
    /// <returns><see langword="true"/> when the effective profile is isolated from the user's default profile.</returns>
    public static bool IsIsolatedProfile(string? dataDirectory, IEnumerable<string>? arguments, string? userHome)
    {
        var args = arguments is null ? [] : arguments as IReadOnlyList<string> ?? [.. arguments];
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var normalizedUserHome = string.IsNullOrWhiteSpace(userHome)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userHome));

        if (TryGetFlagValue(args, "--app-data-dir", "--app_data_dir") is { Length: > 0 } appDataDir &&
            !string.Equals(appDataDir.Trim(), "antigravity-cli", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (TryGetFlagValue(args, "--gemini-dir", "--gemini_dir") is { Length: > 0 } geminiDir)
        {
            var expanded = ExpandPath(geminiDir, userHome);
            if (expanded is null)
            {
                return true;
            }

            if (!Path.IsPathFullyQualified(geminiDir.Trim()) && !geminiDir.Trim().StartsWith('~') && normalizedUserHome is not null)
            {
                expanded = Path.GetFullPath(Path.Combine(normalizedUserHome, geminiDir.Trim()));
            }

            if (normalizedUserHome is null)
            {
                return true;
            }

            var defaultGeminiDir = Path.TrimEndingDirectorySeparator(Path.Combine(normalizedUserHome, ".gemini"));
            return !string.Equals(Path.TrimEndingDirectorySeparator(expanded), defaultGeminiDir, comparison);
        }

        if (ExpandPath(dataDirectory, userHome) is { } expandedDataDir)
        {
            return normalizedUserHome is null ||
                !string.Equals(Path.TrimEndingDirectorySeparator(expandedDataDir), normalizedUserHome, comparison);
        }

        return false;
    }

    /// <summary>
    /// Resolves the <c>HOME</c>/<c>USERPROFILE</c> directory for <c>agy --print /usage</c> so it matches the effective
    /// profile of <c>agy acp</c> (honoring explicit <c>--gemini-dir</c> / <c>--app-data-dir</c> flags before
    /// <paramref name="dataDirectory"/>). Returns <see langword="false"/> when explicit flags select a layout that
    /// <c>agy --print /usage</c> cannot target without risking reading the wrong account.
    /// </summary>
    internal static bool TryResolveUsageProfile(
        string? dataDirectory,
        IEnumerable<string>? arguments,
        string? userHome,
        out string? usageHome,
        out bool isolated)
    {
        usageHome = null;
        isolated = false;
        var args = arguments is null ? [] : arguments as IReadOnlyList<string> ?? [.. arguments];

        // `agy --print /usage` always reads `<HOME>/.gemini/antigravity-cli`: a custom --app-data-dir cannot be addressed by HOME.
        if (TryGetFlagValue(args, "--app-data-dir", "--app_data_dir") is { Length: > 0 } appDataDir &&
            !string.Equals(appDataDir.Trim(), "antigravity-cli", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var normalizedUserHome = string.IsNullOrWhiteSpace(userHome)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userHome));

        // Explicit --gemini-dir wins over data_dir in `agy acp`: resolve its parent when it ends with `.gemini`.
        if (TryGetFlagValue(args, "--gemini-dir", "--gemini_dir") is { Length: > 0 } geminiDir)
        {
            var expanded = ExpandPath(geminiDir, userHome);
            if (expanded is null)
            {
                return false;
            }

            if (!Path.IsPathFullyQualified(geminiDir.Trim()) && !geminiDir.Trim().StartsWith('~') && normalizedUserHome is not null)
            {
                expanded = Path.GetFullPath(Path.Combine(normalizedUserHome, geminiDir.Trim()));
            }

            var trimmed = Path.TrimEndingDirectorySeparator(expanded);
            if (!string.Equals(Path.GetFileName(trimmed), ".gemini", StringComparison.OrdinalIgnoreCase) ||
                Path.GetDirectoryName(trimmed) is not { Length: > 0 } parent)
            {
                return false;
            }

            var normalizedParent = Path.TrimEndingDirectorySeparator(parent);
            isolated = normalizedUserHome is null ||
                !string.Equals(normalizedParent, normalizedUserHome, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            usageHome = normalizedParent;
            return true;
        }

        if (ExpandPath(dataDirectory, userHome) is { } expandedDataDir)
        {
            var normalizedData = Path.TrimEndingDirectorySeparator(expandedDataDir);
            usageHome = normalizedData;
            isolated = normalizedUserHome is null ||
                !string.Equals(normalizedData, normalizedUserHome, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            return true;
        }

        return true;
    }

    internal static string? TryGetFlagValue(IReadOnlyList<string> arguments, string primaryFlag, string alternateFlag)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (argument.StartsWith(primaryFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                return argument[(primaryFlag.Length + 1)..];
            }

            if (argument.StartsWith(alternateFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                return argument[(alternateFlag.Length + 1)..];
            }

            if ((string.Equals(argument, primaryFlag, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(argument, alternateFlag, StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < arguments.Count)
            {
                return arguments[i + 1];
            }
        }

        return null;
    }

    internal static string? ExpandPath(string? path, string? home)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(home))
            {
                throw new InvalidOperationException("The user home folder is not available.");
            }

            trimmed = trimmed.Length == 1 ? home : Path.Combine(home, trimmed[2..]);
        }

        return Path.GetFullPath(trimmed);
    }

    private static bool IsProfileFlagName(string argument)
        => string.Equals(argument, "--gemini-dir", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(argument, "--gemini_dir", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(argument, "--app-data-dir", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(argument, "--app_data_dir", StringComparison.OrdinalIgnoreCase);

    private static bool IsProfileFlagWithValue(string argument)
        => argument.StartsWith("--gemini-dir=", StringComparison.OrdinalIgnoreCase) ||
           argument.StartsWith("--gemini_dir=", StringComparison.OrdinalIgnoreCase) ||
           argument.StartsWith("--app-data-dir=", StringComparison.OrdinalIgnoreCase) ||
           argument.StartsWith("--app_data_dir=", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Reads what a Google AI plan has left for Antigravity by asking the Antigravity CLI, which is the one that knows
/// the account: for each group of models, the five-hour window and the week. A short-lived process answers
/// (<c>agy --print /usage --output-format json</c>) and exits; no model is called, and CodeAlta never reads the
/// credentials of the CLI.
/// </summary>
public static class AntigravityAccountUsage
{
    private const long FiveHourMinutes = 5 * 60;
    private const long SevenDayMinutes = 7 * 24 * 60;
    private const int MaximumLimits = 16;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Starts the CLI, asks it for the usage of its account, and waits for it to exit.</summary>
    /// <param name="executable">The executable of the CLI: a name on <c>PATH</c> or a path.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The usage; that the CLI is missing or not signed in; or not available when its account has no limits of a plan.</returns>
    /// <exception cref="ArgumentException"><paramref name="executable"/> is blank.</exception>
    /// <exception cref="InvalidOperationException">The CLI did not answer, or answered with something else than its usage.</exception>
    /// <exception cref="OperationCanceledException">The reading was canceled.</exception>
    public static Task<AgentSubscriptionUsageReading> ReadAsync(string executable, CancellationToken cancellationToken)
        => ReadAsync(executable, dataDirectory: null, arguments: null, environmentVariables: null, cancellationToken);

    /// <summary>
    /// Starts the CLI with an optional isolated data folder and environment variables, asks it for the usage of its
    /// account, and waits for it to exit.
    /// </summary>
    /// <param name="executable">The executable of the CLI: a name on <c>PATH</c> or a path.</param>
    /// <param name="dataDirectory">
    /// Optional data folder of the provider (leading <c>~</c> expanded): set as <c>HOME</c>/<c>USERPROFILE</c> for
    /// this short-lived process so the CLI reads <c>.gemini/antigravity-cli</c> and <c>.gemini/config</c> from it.
    /// </param>
    /// <param name="environmentVariables">Optional environment variables configured on the provider.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The usage; that the CLI is missing or not signed in; or not available when its account has no limits of a plan.</returns>
    /// <exception cref="ArgumentException"><paramref name="executable"/> is blank.</exception>
    /// <exception cref="InvalidOperationException">The CLI did not answer, or answered with something else than its usage.</exception>
    /// <exception cref="OperationCanceledException">The reading was canceled.</exception>
    public static Task<AgentSubscriptionUsageReading> ReadAsync(
        string executable,
        string? dataDirectory,
        IReadOnlyDictionary<string, string>? environmentVariables,
        CancellationToken cancellationToken)
        => ReadAsync(executable, dataDirectory, arguments: null, environmentVariables, cancellationToken);

    /// <summary>
    /// Starts the CLI with the effective profile of an ACP provider (<paramref name="arguments"/> and
    /// <paramref name="dataDirectory"/>) and its environment variables, asks it for the usage of its account, and waits
    /// for it to exit.
    /// </summary>
    /// <param name="executable">The executable of the CLI: a name on <c>PATH</c> or a path.</param>
    /// <param name="dataDirectory">Optional data folder of the provider (leading <c>~</c> expanded).</param>
    /// <param name="arguments">Optional arguments configured on the ACP provider, used to honor explicit profile flags.</param>
    /// <param name="environmentVariables">Optional environment variables configured on the provider.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The usage; that the CLI is missing or not signed in; or not available when its account has no limits or uses a layout <c>/usage</c> cannot target.</returns>
    /// <exception cref="ArgumentException"><paramref name="executable"/> is blank.</exception>
    /// <exception cref="InvalidOperationException">The CLI did not answer, or answered with something else than its usage.</exception>
    /// <exception cref="OperationCanceledException">The reading was canceled.</exception>
    public static async Task<AgentSubscriptionUsageReading> ReadAsync(
        string executable,
        string? dataDirectory,
        IReadOnlyList<string>? arguments,
        IReadOnlyDictionary<string, string>? environmentVariables,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!AntigravityCli.TryResolveUsageProfile(dataDirectory, arguments, home, out var usageHome, out var isolated))
        {
            return AgentSubscriptionUsageReading.NotAvailable;
        }

        if (Path.IsPathFullyQualified(executable) && !File.Exists(executable))
        {
            return AgentSubscriptionUsageReading.NoTool;
        }

        // The process works in the profile of the user, or the provider's isolated data folder when configured: /usage opens no conversation.
        if (usageHome is not null)
        {
            Directory.CreateDirectory(usageHome);
        }

        var workingDirectory = usageHome ?? (string.IsNullOrWhiteSpace(home) ? Environment.CurrentDirectory : home);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        if (environmentVariables is { Count: > 0 })
        {
            foreach (var (name, value) in environmentVariables)
            {
                start.Environment[name] = value;
            }
        }

        if (isolated && !start.Environment.Keys.Any(static key => string.Equals(key, "AGY_CLI_FORCE_FILE_TOKEN_STORAGE", StringComparison.OrdinalIgnoreCase)))
        {
            start.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
        }

        // Apply usageHome after provider env so a provider HOME/USERPROFILE override cannot undo --gemini-dir / data_dir selection.
        if (usageHome is not null)
        {
            start.Environment["HOME"] = usageHome;
            start.Environment["USERPROFILE"] = usageHome;
        }

        foreach (var argument in (string[])["--print", "/usage", "--output-format", "json"])
        {
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return AgentSubscriptionUsageReading.NoTool;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        string output;
        string error;
        var promptedForSignIn = false;
        try
        {
            process.StandardInput.Close();
            var errorBuilder = new System.Text.StringBuilder();
            var errorTask = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
                {
                    if (errorBuilder.Length > 0)
                    {
                        errorBuilder.Append('\n');
                    }

                    errorBuilder.Append(line);
                    if (LooksSignedOut(line))
                    {
                        promptedForSignIn = true;
                        Stop(process);
                        break;
                    }
                }
            }, CancellationToken.None);
            output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
            error = errorBuilder.ToString();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            cancellationToken.ThrowIfCancellationRequested();
            if (promptedForSignIn)
            {
                return AgentSubscriptionUsageReading.NotSignedIn;
            }

            throw new InvalidOperationException($"The Antigravity CLI at '{executable}' did not answer.");
        }

        if (promptedForSignIn && !output.Contains("\"groups\"", StringComparison.Ordinal))
        {
            return AgentSubscriptionUsageReading.NotSignedIn;
        }

        return Parse(output, error, DateTimeOffset.UtcNow)
            ?? throw new InvalidOperationException($"The Antigravity CLI at '{executable}' did not answer with its usage (exit code {process.ExitCode}).");
    }

    /// <summary>
    /// Reads the usage of what the CLI wrote, or <see langword="null"/> when it is not an answer to <c>/usage</c>. The
    /// shape of the answer is not a contract: what is missing is left out.
    /// </summary>
    internal static AgentSubscriptionUsageReading? Parse(string output, string error, DateTimeOffset now)
    {
        // A CLI that is not signed in says so in words, on either stream, and writes no usage.
        if (LooksSignedOut(output + "\n" + error) && !output.Contains("\"groups\"", StringComparison.Ordinal))
        {
            return AgentSubscriptionUsageReading.NotSignedIn;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(output);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.Object ||
                !command.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var limits = new List<AgentSubscriptionLimit>();
            if (data.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            {
                foreach (var group in groups.EnumerateArray())
                {
                    if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    // The shorter window first, as the other providers give theirs.
                    var name = Text(group, "name");
                    limits.AddRange(buckets.EnumerateArray()
                        .Select(bucket => Window(bucket, name))
                        .OfType<AgentSubscriptionLimit>()
                        .OrderBy(static limit => limit.WindowMinutes ?? long.MaxValue));
                }
            }

            return limits.Count == 0
                ? AgentSubscriptionUsageReading.NotAvailable
                : new(AgentSubscriptionUsageReading.Ok, new AgentSubscriptionUsage(null, [.. limits.Take(MaximumLimits)], now));
        }
    }

    // A bucket says what is left of it (remaining_fraction, from 0 to 1) and when it starts over; a window nothing was
    // used of yet has not started, and comes with the first instant of Unix time.
    private static AgentSubscriptionLimit? Window(JsonElement bucket, string? group)
    {
        if (bucket.ValueKind != JsonValueKind.Object || Text(bucket, "id") is not { } id ||
            !bucket.TryGetProperty("remaining_fraction", out var remaining) || remaining.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        long? minutes = Text(bucket, "window") switch
        {
            "5h" => FiveHourMinutes,
            "weekly" => SevenDayMinutes,
            _ => null,
        };
        DateTimeOffset? resetsAt = Text(bucket, "reset_time") is { } text &&
                                   DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) &&
                                   at > DateTimeOffset.UnixEpoch
            ? at
            : null;
        return new AgentSubscriptionLimit(id, group, UsedPercent: Math.Clamp((1 - remaining.GetDouble()) * 100, 0, 100), ResetsAt: resetsAt, WindowMinutes: minutes);
    }

    private static bool LooksSignedOut(string text)
        => text.Contains("sign in", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("authentication required", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("visit the url to log in", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("not logged into antigravity", StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // It ended by itself.
        }
    }
}
