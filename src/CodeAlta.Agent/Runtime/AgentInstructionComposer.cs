using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Agent.Runtime.Tools;

namespace CodeAlta.Agent.Runtime;

internal static class AgentInstructionComposer
{
    public static AgentInstructionBundle Compose(
        AgentSessionCreateOptions options,
        IReadOnlyList<AgentLoadedSkillState>? loadedSkills = null,
        string? sessionInstructions = null)
        => Compose(options, loadedSkills, new AgentInstructionFileReader(), sessionInstructions);

    internal static AgentInstructionBundle Compose(
        AgentSessionCreateOptions options,
        IReadOnlyList<AgentLoadedSkillState>? loadedSkills,
        AgentInstructionFileReader instructionFiles,
        string? sessionInstructions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(instructionFiles);

        var systemMessage = Normalize(options.SystemMessage);
        var developerInstructionsInput = Normalize(options.DeveloperInstructions);
        var runtimeContext = options.InstructionsAlreadyComposed || ContainsSection(developerInstructionsInput, "# Runtime Context")
            ? string.Empty
            : BuildRuntimeContextSection(ExecutionDirectory(options), options.ProjectRoots, options.DisabledBuiltInTools?.Contains("shell_command") != true);
        var developerSections = new List<string>();
        if (!string.IsNullOrWhiteSpace(developerInstructionsInput))
        {
            developerSections.Add(developerInstructionsInput);
        }

        if (!options.InstructionsAlreadyComposed && !options.ProjectInstructionsHandled && !ContainsSection(developerInstructionsInput, "# Project Context"))
        {
            // The folders above a worktree are not the project's: the files are looked for from the folder the session
            // belongs to, as for a session that works there.
            foreach (var path in EnumerateAgentInstructionFiles(options.WorkingDirectory, options.ProjectRoots, instructionFiles))
            {
                var content = instructionFiles.ReadAllText(path);
                if (string.IsNullOrEmpty(content))
                {
                    continue;
                }

                developerSections.Add(
                    $"""
                    File: {path}
                    {content}
                    """);
            }
        }

        if (!options.InstructionsAlreadyComposed && (options.BoundSkillNames.Count > 0 ||
            (!ContainsSection(developerInstructionsInput, "# Active Skills") && !ContainsSection(developerInstructionsInput, "<active_skills>"))))
        {
            var activeSkillsSection = BuildActiveSkillsSection(options.BoundSkillNames.Count > 0 && loadedSkills is not null
                ? [.. loadedSkills.Where(skill => skill.IsMcp || !options.BoundSkillNames.Contains(skill.Name, StringComparer.OrdinalIgnoreCase))]
                : loadedSkills);
            if (!string.IsNullOrWhiteSpace(activeSkillsSection))
            {
                developerSections.Add(activeSkillsSection);
            }
        }

        var developerInstructions = developerSections.Count == 0
            ? null
            : string.Join(Environment.NewLine + Environment.NewLine, developerSections);
        // What is of this session alone, sent last (AgentTurnRequest.SessionInstructions): what the host says of it (where
        // it works, its parent), then what the session adds for the state it is in now (how it is titled), so that a
        // change of that state changes one paragraph of the instructions and nothing else.
        var session = string.Join(Environment.NewLine + Environment.NewLine,
            new[] { Normalize(options.SessionInstructions), Normalize(sessionInstructions) }.Where(static part => part is not null));
        var sessionPart = session.Length == 0 ? null : session;
        var hash = ComputeHash(systemMessage, developerInstructions, sessionPart is null ? runtimeContext : runtimeContext + "\n" + sessionPart);
        return new AgentInstructionBundle(systemMessage, developerInstructions, runtimeContext, hash, instructionFiles.Diagnostics)
        {
            SessionInstructions = sessionPart,
        };
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Where the session works: its worktree when it has one.
    private static string? ExecutionDirectory(AgentSessionCreateOptions options)
        => options.LeaveWorktree || string.IsNullOrWhiteSpace(options.WorktreeDirectory) ? options.WorkingDirectory : options.WorktreeDirectory;

    private static bool ContainsSection(string? value, string marker)
        => !string.IsNullOrWhiteSpace(value) && value.Contains(marker, StringComparison.OrdinalIgnoreCase);

    private static string BuildRuntimeContextSection(string? workingDirectory, IReadOnlyList<string> projectRoots, bool hasShell)
    {
        var lines = new List<string>
        {
            $"Current date: {DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            $"Platform: {GetPlatformLabel()}",
        };
        // A session without the shell is not told which one it would have.
        if (hasShell) lines.Add($"Default shell for `shell_command`: `{GetDefaultShellLabel()}`");

        var normalizedWorkingDirectory = NormalizePath(workingDirectory);
        if (normalizedWorkingDirectory is not null)
        {
            lines.Add($"Current working directory: `{normalizedWorkingDirectory}`");
        }

        var normalizedProjectRoots = projectRoots
            .Select(NormalizePath)
            .Where(static path => path is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToArray();
        if (normalizedProjectRoots.Length > 0)
        {
            lines.Add(
                normalizedProjectRoots.Length == 1
                    ? $"Project root: `{normalizedProjectRoots[0]}`"
                    : $"Project roots: {string.Join(", ", normalizedProjectRoots.Select(static root => $"`{root}`"))}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static IReadOnlyList<string> EnumerateAgentInstructionFiles(string? workingDirectory, IReadOnlyList<string> projectRoots, AgentInstructionFileReader instructionFiles)
    {
        var files = new List<string>();
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddWalk(string? root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return;
            }

            var current = Path.GetFullPath(root);
            var stack = new Stack<string>();
            while (!string.IsNullOrWhiteSpace(current))
            {
                stack.Push(current);
                var parent = Directory.GetParent(current);
                if (parent is null)
                {
                    break;
                }

                current = parent.FullName;
            }

            while (stack.Count > 0)
            {
                var directory = stack.Pop();
                if (!seenDirectories.Add(directory)) continue;
                var selectedFile = instructionFiles.SelectLargestFile(directory);
                if (selectedFile is not null)
                {
                    files.Add(selectedFile);
                }
            }
        }

        AddWalk(workingDirectory);
        foreach (var projectRoot in projectRoots)
        {
            AddWalk(projectRoot);
        }

        return files;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string GetPlatformLabel()
    {
        if (OperatingSystem.IsWindows())
        {
            return "Windows";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "macOS";
        }

        if (OperatingSystem.IsLinux())
        {
            return "Linux";
        }

        return RuntimeInformation.OSDescription.Trim();
    }

    private static string GetDefaultShellLabel()
    {
        if (OperatingSystem.IsWindows())
        {
            return AgentBuiltInToolFactory.GetWindowsShellFileNameForCurrentProcess();
        }

        var shell = Environment.GetEnvironmentVariable("SHELL");
        return string.IsNullOrWhiteSpace(shell)
            ? "/bin/sh"
            : shell.Trim();
    }

    private static string ComputeHash(string? systemMessage, string? developerInstructions, string? runtimeContext)
    {
        var payload = $"{systemMessage ?? string.Empty}\n---\n{developerInstructions ?? string.Empty}\n---\n{runtimeContext ?? string.Empty}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes);
    }

    private static string? BuildActiveSkillsSection(IReadOnlyList<AgentLoadedSkillState>? loadedSkills)
    {
        if (loadedSkills is not { Count: > 0 })
        {
            return null;
        }

        var orderedSkills = loadedSkills
            .OrderBy(static skill => skill.ActivatedAt)
            .ThenBy(static skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var builder = new StringBuilder();
        builder.AppendLine("The following skills are already active in this session. Treat them as loaded host-managed context.");
        builder.AppendLine("Use the skill root when resolving relative paths mentioned by a loaded skill.");
        if (orderedSkills.Any(static skill => skill.IsMcp))
        {
            builder.AppendLine("A skill in `skill_unloaded` is not loaded any more: load it again before following it.");
        }

        builder.AppendLine();
        builder.AppendLine("<active_skills>");

        foreach (var skill in orderedSkills)
        {
            // A skill of an MCP server is not put back: what its server serves now was not checked against what was
            // approved. It is unloaded, and loaded again from its server when the session needs it.
            if (skill.IsMcp)
            {
                builder.Append("  <skill_unloaded name=\"").Append(EscapeXml(skill.Name))
                    .Append("\" source_kind=\"mcp\" server=\"").Append(EscapeXml(skill.McpServer ?? string.Empty))
                    .Append("\" uri=\"").Append(EscapeXml(skill.McpUri ?? string.Empty)).Append("\">")
                    .Append(EscapeXml($"This skill of the MCP server `{skill.McpServer}` was unloaded with the compaction: load it again with `alta mcp skill activate --server {skill.McpServer} {skill.McpUri}` if it is still needed."))
                    .AppendLine("</skill_unloaded>");
                continue;
            }

            if (!skill.IsAvailable)
            {
                builder.Append("  <skill_missing name=\"")
                    .Append(EscapeXml(skill.Name))
                    .Append("\" path=\"")
                    .Append(EscapeXml(skill.SkillFilePath))
                    .Append("\">")
                    .Append(EscapeXml(skill.MissingReason ?? "Skill content was restored from session history but the on-disk skill is no longer available."))
                    .AppendLine("</skill_missing>");
            }

            builder.AppendLine(skill.Payload.Trim());
        }

        builder.AppendLine("</active_skills>");
        return builder.ToString().Trim();
    }

    private static string EscapeXml(string value)
        => value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
}

internal sealed record AgentInstructionBundle(
    string? SystemMessage,
    string? DeveloperInstructions,
    string RuntimeContext,
    string InstructionHash,
    IReadOnlyList<AgentInstructionFileDiagnostic> Diagnostics)
{
    // What is of this session alone, which a provider sends last (AgentTurnRequest.SessionInstructions); null for none.
    public string? SessionInstructions { get; init; }
}
