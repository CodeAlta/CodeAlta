using System.Collections.Frozen;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.IO;

namespace CodeAlta.Agent.Runtime;

/// <summary>Compact audit receipt for a single instruction source considered during prompt composition.</summary>
/// <param name="DisplayPath">Project-relative path (or full path when outside the project root).</param>
/// <param name="Kind">Source kind: <c>shared</c>, <c>local</c>, <c>user</c>, <c>rule</c>, <c>scoped_rule</c>, or <c>import</c>.</param>
/// <param name="Status">Outcome: <c>loaded</c>, <c>imported</c>, <c>delegated</c>, <c>blocked</c>, <c>truncated</c>, or <c>skipped</c>.</param>
/// <param name="Reason">Optional short reason when blocked, delegated, truncated, or skipped.</param>
/// <param name="Bytes">UTF-8 byte length included (0 when not included).</param>
/// <param name="Sha256">Optional content hash of the included text.</param>
public sealed record InstructionSourceReceipt(
    string DisplayPath,
    string Kind,
    string Status,
    string? Reason = null,
    int Bytes = 0,
    string? Sha256 = null);

/// <summary>Diagnostic produced while processing instruction documents, imports, or rules.</summary>
/// <param name="Code">Stable machine-readable diagnostic code.</param>
/// <param name="Message">Human-readable warning message.</param>
/// <param name="Path">Optional offending path.</param>
public sealed record InstructionDocumentDiagnostic(string Code, string Message, string? Path);

/// <summary>Policy governing safe <c>@import</c> expansion inside instruction documents.</summary>
public sealed class InstructionImportPolicy
{
    /// <summary>Maximum recursive import depth.</summary>
    public const int DefaultMaxDepth = 4;

    /// <summary>Maximum imported files per prompt build.</summary>
    public const int DefaultMaxImportedFiles = 32;

    /// <summary>Maximum raw byte size of any imported file (256 KiB).</summary>
    public const int DefaultMaxFileBytes = 256 * 1024;

    /// <summary>Gets whether <c>@import</c> expansion is enabled.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Gets whether HTML comment stripping is enabled for imported documents.</summary>
    public bool StripHtmlComments { get; init; } = true;

    /// <summary>Gets whether user-home paths (<c>~/</c>) may be resolved.</summary>
    public bool ReadsUserHome { get; init; } = true;

    /// <summary>Gets the user profile root used for <c>~/</c> expansion.</summary>
    public string? UserProfileRoot { get; init; }

    /// <summary>Gets the canonical physical project/worktree roots within which repository imports are allowed.</summary>
    public IReadOnlyList<string> AllowedRepoRoots { get; init; } = [];

    /// <summary>
    /// Gets explicit user-level approved external import targets (loaded from user <c>config.toml</c> only, never
    /// from repository config). Trust is non-transitive.
    /// </summary>
    public IReadOnlyList<string> ApprovedExternalImports { get; init; } = [];

    /// <summary>Gets the maximum recursion depth.</summary>
    public int MaxDepth { get; init; } = DefaultMaxDepth;

    /// <summary>Gets the maximum number of imported files per prompt build.</summary>
    public int MaxImportedFiles { get; init; } = DefaultMaxImportedFiles;

    /// <summary>Gets the maximum raw bytes per imported file.</summary>
    public int MaxFileBytes { get; init; } = DefaultMaxFileBytes;
}

/// <summary>Discovered rule files partitioned into eager rules and path-scoped rules.</summary>
/// <param name="EagerRules">Rules without path globs (loaded eagerly subject to budget).</param>
/// <param name="ScopedRules">Rules with valid path globs (listed in the path-scoped manifest).</param>
public sealed record DiscoveredRuleSet(
    IReadOnlyList<DiscoveredEagerRule> EagerRules,
    IReadOnlyList<DiscoveredScopedRule> ScopedRules);

/// <summary>An unconditional rule file loaded eagerly into project context.</summary>
/// <param name="Path">Full path on disk.</param>
/// <param name="Body">Markdown body after stripping YAML frontmatter.</param>
public sealed record DiscoveredEagerRule(string Path, string Body);

/// <summary>A path-scoped rule advertised in the project context manifest.</summary>
/// <param name="Path">Full path on disk.</param>
/// <param name="Patterns">Normalized comma-separated glob patterns.</param>
/// <param name="SourceFolder">Logical folder label (<c>.alta/rules</c>, <c>.claude/rules</c>, or <c>.github/instructions</c>).</param>
public sealed record DiscoveredScopedRule(string Path, string Patterns, string SourceFolder);

/// <summary>
/// Pure, provider-neutral processor for instruction documents: HTML comment stripping, safe <c>@import</c> expansion,
/// unified recursive rule discovery, and UTF-8 line-boundary budgeting.
/// </summary>
public static class InstructionDocumentLoader
{
    /// <summary>Maximum scoped or eager rules loaded per prompt.</summary>
    public const int MaximumRules = 50;

    /// <summary>Maximum raw size of a single rule file (256 KiB).</summary>
    public const int MaximumRuleFileBytes = 256 * 1024;

    /// <summary>Warning threshold when aggregate instruction bytes exceed this value with no hard cap.</summary>
    public const int AggregateWarningBytes = 128 * 1024;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly FrozenSet<string> KnownTextImportExtensions = new[]
    {
        ".md", ".markdown", ".mdx", ".txt", ".rst", ".adoc",
        ".json", ".jsonc", ".yaml", ".yml", ".toml", ".xml", ".csv", ".ini", ".cfg",
        ".cs", ".fs", ".vb", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
        ".py", ".rb", ".go", ".rs", ".java", ".kt", ".swift", ".c", ".cc", ".cpp", ".h", ".hpp",
        ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".cmd", ".bat", ".sql", ".graphql", ".proto",
        ".css", ".scss", ".less", ".html", ".htm", ".svg",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ProtectedImportFileNames = new[]
    {
        ".env", ".npmrc", ".netrc", ".pypirc", "credentials.json", "secrets.json", "secrets.toml",
        "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ProtectedImportExtensions = new[]
    {
        ".pem", ".key", ".p12", ".pfx", ".jks", ".keystore",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Strips HTML comments (<c>&lt;!-- ... --&gt;</c>) outside fenced code blocks and inline backtick spans.
    /// Unclosed comments are left untouched to avoid silently dropping trailing instructions.
    /// </summary>
    /// <param name="text">Instruction markdown text.</param>
    /// <returns>The text with comments removed.</returns>
    public static string StripHtmlComments(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains("<!--", StringComparison.Ordinal))
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        var i = 0;
        var atLineStart = true;
        char? fenceChar = null;
        var fenceLen = 0;
        var inlineBackticks = 0;

        while (i < text.Length)
        {
            // Check for fenced code block open/close at line start (when not in inline code).
            if (atLineStart && inlineBackticks == 0 && TryMatchFence(text, i, out var leadEnd, out var matchedChar, out var matchedCount, out var lineEnd))
            {
                if (fenceChar is null)
                {
                    fenceChar = matchedChar;
                    fenceLen = matchedCount;
                    result.Append(text, i, lineEnd - i);
                    i = lineEnd;
                    atLineStart = true;
                    continue;
                }

                if (fenceChar == matchedChar && matchedCount >= fenceLen && IsOnlyWhitespace(text, leadEnd + matchedCount, lineEnd))
                {
                    fenceChar = null;
                    fenceLen = 0;
                    result.Append(text, i, lineEnd - i);
                    i = lineEnd;
                    atLineStart = true;
                    continue;
                }
            }

            if (fenceChar is not null)
            {
                var ch = text[i++];
                result.Append(ch);
                atLineStart = ch == '\n';
                continue;
            }

            if (text[i] == '`')
            {
                var runStart = i;
                while (i < text.Length && text[i] == '`') i++;
                var runLen = i - runStart;
                if (inlineBackticks == 0)
                {
                    inlineBackticks = runLen;
                }
                else if (inlineBackticks == runLen)
                {
                    inlineBackticks = 0;
                }

                result.Append(text, runStart, runLen);
                atLineStart = false;
                continue;
            }

            if (inlineBackticks == 0 && i + 3 < text.Length && text[i] == '<' && text[i + 1] == '!' && text[i + 2] == '-' && text[i + 3] == '-')
            {
                var close = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (close >= 0)
                {
                    var afterClose = close + 3;
                    // If the comment occupied its own line(s), also swallow the single trailing newline so we don't leave ghost blank lines.
                    if (atLineStart && afterClose < text.Length)
                    {
                        if (text[afterClose] == '\r' && afterClose + 1 < text.Length && text[afterClose + 1] == '\n')
                        {
                            afterClose += 2;
                        }
                        else if (text[afterClose] == '\n')
                        {
                            afterClose++;
                        }
                    }

                    i = afterClose;
                    continue;
                }
            }

            var current = text[i++];
            result.Append(current);
            atLineStart = current == '\n';
        }

        return result.ToString().Trim();
    }

    /// <summary>
    /// Expands safe <c>@path</c> directives inside <paramref name="content"/> while enforcing recursion depth,
    /// cycle detection, physical-path containment, protected-file denylist, and file-count caps.
    /// </summary>
    internal static string ExpandImports(
        string filePath,
        string content,
        bool originIsUserFile,
        InstructionImportPolicy policy,
        AgentInstructionFileReader reader,
        Func<string, string> displayPathFormatter,
        List<InstructionDocumentDiagnostic> diagnostics,
        List<InstructionSourceReceipt> receipts,
        HashSet<string>? includedPhysicalPaths = null)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(reader);

        if (!policy.Enabled || !content.Contains('@', StringComparison.Ordinal))
        {
            return content;
        }

        var resolvedAllowedRoots = ResolveRoots(policy.AllowedRepoRoots);
        var resolvedApprovedExternal = ResolveRoots(policy.ApprovedExternalImports);
        var activeStack = new HashSet<string>(PathComparer);
        var included = includedPhysicalPaths ?? new HashSet<string>(PathComparer);
        if (TryResolvePhysical(filePath, out var rootPhysical))
        {
            activeStack.Add(rootPhysical);
            included.Add(rootPhysical);
        }

        var importedCount = 0;
        return ExpandRecursive(
            filePath,
            content,
            originIsUserFile,
            depth: 0,
            policy,
            resolvedAllowedRoots,
            resolvedApprovedExternal,
            activeStack,
            included,
            ref importedCount,
            reader,
            displayPathFormatter,
            diagnostics,
            receipts);
    }

    /// <summary>
    /// Discovers rules across <c>.alta/rules</c>, <c>.claude/rules</c>, and <c>.github/instructions</c> recursively,
    /// applying physical containment, size, symlink, exclusion, and glob validation guards uniformly.
    /// </summary>
    internal static DiscoveredRuleSet DiscoverRules(
        IReadOnlyList<string> roots,
        bool excludeClaudeFiles,
        Func<string, (Dictionary<string, string> Frontmatter, string Body)> parseFrontmatter,
        AgentInstructionFileReader reader,
        Func<string, string> displayPathFormatter,
        List<InstructionSourceReceipt> receipts)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(parseFrontmatter);
        ArgumentNullException.ThrowIfNull(reader);

        var eager = new List<DiscoveredEagerRule>();
        var scoped = new List<DiscoveredScopedRule>();
        var seenPhysical = new HashSet<string>(PathComparer);

        var specs = excludeClaudeFiles
            ? new (string Subdir, string Pattern, string Label, bool AllowEager, bool IsClaude)[]
            {
                (Path.Combine(".alta", "rules"), "*.md", ".alta/rules", true, false),
                (Path.Combine(".github", "instructions"), "*.instructions.md", ".github/instructions", false, false),
            }
            : new (string Subdir, string Pattern, string Label, bool AllowEager, bool IsClaude)[]
            {
                (Path.Combine(".alta", "rules"), "*.md", ".alta/rules", true, false),
                (Path.Combine(".claude", "rules"), "*.md", ".claude/rules", true, true),
                (Path.Combine(".github", "instructions"), "*.instructions.md", ".github/instructions", false, false),
            };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (!TryResolvePhysical(root, out var physicalRoot)) continue;

            // When Claude files are delegated to Claude CLI natively, still record delegated receipts if `.claude/rules` has files.
            if (excludeClaudeFiles)
            {
                RecordDelegatedClaudeRules(root, physicalRoot, displayPathFormatter, receipts);
            }

            foreach (var (subdir, pattern, label, allowEager, _) in specs)
            {
                var folder = Path.Combine(root, subdir);
                string[] candidates;
                try
                {
                    if (!Directory.Exists(folder)) continue;
                    // Reject symlinked rule directories escaping the root.
                    if (!TryResolvePhysical(folder, out var physicalFolder) || !IsPathInside(physicalFolder, physicalRoot))
                    {
                        receipts.Add(new(displayPathFormatter(folder), "rule", "blocked", "symlink escapes project root"));
                        continue;
                    }

                    candidates = Directory.GetFiles(folder, pattern, SearchOption.AllDirectories);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
                {
                    reader.ReportFailure(folder, "inspected", exception);
                    continue;
                }

                foreach (var file in candidates.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
                {
                    if (scoped.Count >= MaximumRules && eager.Count >= MaximumRules) break;
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.LinkTarget is not null)
                        {
                            receipts.Add(new(displayPathFormatter(file), "rule", "blocked", "symlink rejected"));
                            continue;
                        }

                        if (!TryResolvePhysical(file, out var physicalFile) || !IsPathInside(physicalFile, physicalRoot))
                        {
                            receipts.Add(new(displayPathFormatter(file), "rule", "blocked", "path escapes project root"));
                            continue;
                        }

                        if (!seenPhysical.Add(physicalFile)) continue;

                        if (info.Length > MaximumRuleFileBytes)
                        {
                            receipts.Add(new(displayPathFormatter(file), "rule", "skipped", $"exceeds {MaximumRuleFileBytes} byte limit"));
                            continue;
                        }

                        var raw = File.ReadAllText(file);
                        var (frontmatter, body) = parseFrontmatter(raw);
                        if (frontmatter.TryGetValue("excludeAgent", out var excluded) &&
                            excluded.Contains("coding-agent", StringComparison.OrdinalIgnoreCase))
                        {
                            receipts.Add(new(displayPathFormatter(file), "rule", "skipped", "excludeAgent: coding-agent"));
                            continue;
                        }

                        var rawPatterns = ExtractRulePatterns(frontmatter);
                        if (rawPatterns is not null)
                        {
                            if (scoped.Count >= MaximumRules) continue;
                            if (rawPatterns.Length is > 0 and <= 400 && !rawPatterns.Any(char.IsControl) && !rawPatterns.Contains('`'))
                            {
                                scoped.Add(new(file, rawPatterns, label));
                                receipts.Add(new(displayPathFormatter(file), "scoped_rule", "loaded", rawPatterns, Encoding.UTF8.GetByteCount(rawPatterns)));
                            }
                            else
                            {
                                receipts.Add(new(displayPathFormatter(file), "scoped_rule", "skipped", "invalid path glob pattern"));
                            }
                        }
                        else if (allowEager)
                        {
                            if (eager.Count >= MaximumRules) continue;
                            var trimmedBody = body.Trim();
                            if (trimmedBody.Length > 0)
                            {
                                eager.Add(new(file, trimmedBody));
                            }
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
                    {
                        reader.ReportFailure(file, "read", exception);
                    }
                }
            }
        }

        return new DiscoveredRuleSet(eager, scoped);
    }

    /// <summary>
    /// Truncates <paramref name="text"/> to at most <paramref name="maxBytes"/> UTF-8 bytes on a valid code point
    /// and preferably line boundary.
    /// </summary>
    public static string TruncateUtf8OnLineBoundary(string text, int maxBytes, out bool truncated)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (maxBytes <= 0 || Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            truncated = false;
            return text;
        }

        truncated = true;
        var byteCount = 0;
        var lastSafeIndex = 0;
        var lastNewlineIndex = -1;

        for (var i = 0; i < text.Length;)
        {
            var charLen = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var runeBytes = Encoding.UTF8.GetByteCount(text.AsSpan(i, charLen));
            if (byteCount + runeBytes > maxBytes)
            {
                break;
            }

            byteCount += runeBytes;
            i += charLen;
            lastSafeIndex = i;
            if (charLen == 1 && text[i - 1] == '\n')
            {
                lastNewlineIndex = i;
            }
        }

        var cut = lastNewlineIndex > 0 ? lastNewlineIndex : lastSafeIndex;
        return text[..cut].TrimEnd();
    }

    /// <summary>Computes a short lowercase hex SHA-256 hash of UTF-8 text.</summary>
    public static string ComputeSha256(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string? ExtractRulePatterns(Dictionary<string, string> frontmatter)
    {
        string? value = null;
        if (frontmatter.TryGetValue("paths", out var paths) && !string.IsNullOrWhiteSpace(paths))
        {
            value = paths;
        }
        else if (frontmatter.TryGetValue("applyTo", out var applyTo) && !string.IsNullOrWhiteSpace(applyTo))
        {
            value = applyTo;
        }

        if (value is null) return null;
        var trimmed = value.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2)
        {
            trimmed = trimmed[1..^1];
        }

        var items = trimmed
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static item => item.Trim('"', '\''))
            .Where(static item => item.Length > 0)
            .ToArray();
        return items.Length == 0 ? null : string.Join(", ", items);
    }

    private static void RecordDelegatedClaudeRules(
        string root,
        string physicalRoot,
        Func<string, string> displayPathFormatter,
        List<InstructionSourceReceipt> receipts)
    {
        var folder = Path.Combine(root, ".claude", "rules");
        try
        {
            if (!Directory.Exists(folder)) return;
            if (!TryResolvePhysical(folder, out var physicalFolder) || !IsPathInside(physicalFolder, physicalRoot)) return;
            foreach (var file in Directory.GetFiles(folder, "*.md", SearchOption.AllDirectories).OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            {
                receipts.Add(new(displayPathFormatter(file), "rule", "delegated", "native Claude Code loader"));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    private static string ExpandRecursive(
        string currentFilePath,
        string content,
        bool originIsUserFile,
        int depth,
        InstructionImportPolicy policy,
        List<string> resolvedAllowedRoots,
        List<string> resolvedApprovedExternal,
        HashSet<string> activeStack,
        HashSet<string> included,
        ref int importedCount,
        AgentInstructionFileReader reader,
        Func<string, string> displayPathFormatter,
        List<InstructionDocumentDiagnostic> diagnostics,
        List<InstructionSourceReceipt> receipts)
    {
        var output = new StringBuilder(content.Length);
        var i = 0;
        var atLineStart = true;
        char? fenceChar = null;
        var fenceLen = 0;
        var inlineBackticks = 0;

        while (i < content.Length)
        {
            if (atLineStart && inlineBackticks == 0 && TryMatchFence(content, i, out var leadEnd, out var matchedChar, out var matchedCount, out var lineEnd))
            {
                if (fenceChar is null)
                {
                    fenceChar = matchedChar;
                    fenceLen = matchedCount;
                    output.Append(content, i, lineEnd - i);
                    i = lineEnd;
                    atLineStart = true;
                    continue;
                }

                if (fenceChar == matchedChar && matchedCount >= fenceLen && IsOnlyWhitespace(content, leadEnd + matchedCount, lineEnd))
                {
                    fenceChar = null;
                    fenceLen = 0;
                    output.Append(content, i, lineEnd - i);
                    i = lineEnd;
                    atLineStart = true;
                    continue;
                }
            }

            if (fenceChar is not null)
            {
                var ch = content[i++];
                output.Append(ch);
                atLineStart = ch == '\n';
                continue;
            }

            if (content[i] == '`')
            {
                var runStart = i;
                while (i < content.Length && content[i] == '`') i++;
                var runLen = i - runStart;
                if (inlineBackticks == 0) inlineBackticks = runLen;
                else if (inlineBackticks == runLen) inlineBackticks = 0;
                output.Append(content, runStart, runLen);
                atLineStart = false;
                continue;
            }

            if (inlineBackticks == 0 && content[i] == '@' && IsValidImportStart(content, i)
                && TryReadImportToken(content, i + 1, out var rawTarget, out var tokenEnd)
                && LooksLikeImportPath(rawTarget))
            {
                var expanded = TryResolveAndLoadImport(
                    currentFilePath,
                    rawTarget,
                    originIsUserFile,
                    depth,
                    policy,
                    resolvedAllowedRoots,
                    resolvedApprovedExternal,
                    activeStack,
                    included,
                    ref importedCount,
                    reader,
                    displayPathFormatter,
                    diagnostics,
                    receipts);

                if (expanded is not null)
                {
                    output.Append(expanded);
                }
                else
                {
                    // Preserve original token when skipped/blocked so diagnostics have clear context.
                    output.Append(content, i, tokenEnd - i);
                }

                atLineStart = false;
                i = tokenEnd;
                continue;
            }

            var current = content[i++];
            output.Append(current);
            atLineStart = current == '\n';
        }

        return output.ToString();
    }

    private static string? TryResolveAndLoadImport(
        string currentFilePath,
        string rawTarget,
        bool originIsUserFile,
        int depth,
        InstructionImportPolicy policy,
        List<string> resolvedAllowedRoots,
        List<string> resolvedApprovedExternal,
        HashSet<string> activeStack,
        HashSet<string> included,
        ref int importedCount,
        AgentInstructionFileReader reader,
        Func<string, string> displayPathFormatter,
        List<InstructionDocumentDiagnostic> diagnostics,
        List<InstructionSourceReceipt> receipts)
    {
        if (depth >= policy.MaxDepth)
        {
            diagnostics.Add(new("instruction_import_depth_exceeded",
                $"Skipped '@{rawTarget}' in '{displayPathFormatter(currentFilePath)}': maximum import depth ({policy.MaxDepth}) reached.",
                currentFilePath));
            receipts.Add(new(rawTarget, "import", "skipped", "max depth exceeded"));
            return null;
        }

        if (importedCount >= policy.MaxImportedFiles)
        {
            diagnostics.Add(new("instruction_import_limit_exceeded",
                $"Skipped '@{rawTarget}': maximum imported file limit ({policy.MaxImportedFiles}) reached.",
                currentFilePath));
            receipts.Add(new(rawTarget, "import", "skipped", "max file count exceeded"));
            return null;
        }

        if (IsNetworkOrDevicePath(rawTarget))
        {
            diagnostics.Add(new("instruction_import_network_path",
                $"Blocked '@{rawTarget}' in '{displayPathFormatter(currentFilePath)}': network and device paths are not permitted in instruction imports.",
                currentFilePath));
            receipts.Add(new(rawTarget, "import", "blocked", "network or device path"));
            return null;
        }

        string candidateFullPath;
        try
        {
            if (rawTarget == "~" || rawTarget.StartsWith("~/", StringComparison.Ordinal) || rawTarget.StartsWith("~\\", StringComparison.Ordinal))
            {
                if (!policy.ReadsUserHome || string.IsNullOrWhiteSpace(policy.UserProfileRoot))
                {
                    diagnostics.Add(new("external_instruction_import_blocked",
                        $"Blocked '@{rawTarget}' in '{displayPathFormatter(currentFilePath)}': user-home imports are disabled.",
                        currentFilePath));
                    receipts.Add(new(rawTarget, "import", "blocked", "user home disabled"));
                    return null;
                }

                var sub = rawTarget.Length > 1 ? rawTarget[2..].Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar) : string.Empty;
                candidateFullPath = Path.GetFullPath(Path.Combine(policy.UserProfileRoot, sub));
            }
            else
            {
                var normalized = rawTarget.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var baseDir = Path.GetDirectoryName(Path.GetFullPath(currentFilePath)) ?? Environment.CurrentDirectory;
                candidateFullPath = Path.GetFullPath(normalized, baseDir);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            receipts.Add(new(rawTarget, "import", "blocked", "invalid path"));
            return null;
        }

        if (IsNetworkOrDevicePath(candidateFullPath))
        {
            diagnostics.Add(new("instruction_import_network_path",
                $"Blocked '@{rawTarget}': resolved to a network or device path.",
                candidateFullPath));
            receipts.Add(new(rawTarget, "import", "blocked", "network or device path"));
            return null;
        }

        if (IsProtectedImportFile(candidateFullPath))
        {
            diagnostics.Add(new("instruction_import_protected_file",
                $"Blocked '@{rawTarget}' in '{displayPathFormatter(currentFilePath)}': sensitive/credential files cannot be imported into prompts.",
                candidateFullPath));
            receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "blocked", "protected sensitive file"));
            return null;
        }

        if (!TryResolvePhysical(candidateFullPath, out var physicalTarget))
        {
            diagnostics.Add(new("instruction_import_unresolvable",
                $"Blocked '@{rawTarget}': physical path could not be verified safely.",
                candidateFullPath));
            receipts.Add(new(rawTarget, "import", "blocked", "unresolvable physical path"));
            return null;
        }

        if (IsProtectedImportFile(physicalTarget))
        {
            diagnostics.Add(new("instruction_import_protected_file",
                $"Blocked '@{rawTarget}': symlink points to a protected sensitive file.",
                candidateFullPath));
            receipts.Add(new(rawTarget, "import", "blocked", "protected sensitive file"));
            return null;
        }

        // Containment check: repository-originated files cannot escape project roots unless explicitly approved at user level.
        if (!originIsUserFile)
        {
            var insideRepo = resolvedAllowedRoots.Any(root => IsPathInside(physicalTarget, root));
            var explicitlyApproved = !insideRepo && resolvedApprovedExternal.Any(approved =>
                string.Equals(physicalTarget, approved, PathComparison) || IsPathInside(physicalTarget, approved));
            if (!insideRepo && !explicitlyApproved)
            {
                diagnostics.Add(new("external_instruction_import_blocked",
                    $"Blocked external import '@{rawTarget}' from '{displayPathFormatter(currentFilePath)}': target resolves outside the project root. Approve it in user-level [instructions.approved_external_imports] if intended.",
                    candidateFullPath));
                receipts.Add(new(rawTarget, "import", "blocked", "outside project root"));
                return null;
            }
        }

        if (activeStack.Contains(physicalTarget))
        {
            diagnostics.Add(new("instruction_import_cycle",
                $"Skipped circular import '@{rawTarget}' in '{displayPathFormatter(currentFilePath)}'.",
                candidateFullPath));
            receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "skipped", "import cycle"));
            return null;
        }

        // Diamond dedup: already included via another route.
        if (included.Contains(physicalTarget))
        {
            receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "skipped", "already included"));
            return string.Empty;
        }

        var length = reader.GetLength(physicalTarget, required: false);
        if (length is null)
        {
            // Target file does not exist (or failed metadata probe, already reported by reader).
            return null;
        }

        if (length > policy.MaxFileBytes)
        {
            diagnostics.Add(new("instruction_import_too_large",
                $"Blocked '@{rawTarget}': file exceeds {policy.MaxFileBytes} bytes.",
                candidateFullPath));
            receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "blocked", $"exceeds {policy.MaxFileBytes} bytes"));
            return null;
        }

        var importedText = reader.ReadAllText(physicalTarget);
        if (importedText is null)
        {
            return null;
        }

        if (importedText.Contains('\0'))
        {
            diagnostics.Add(new("instruction_import_binary",
                $"Blocked '@{rawTarget}': binary files cannot be imported into instructions.",
                candidateFullPath));
            receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "blocked", "binary file"));
            return null;
        }

        if (policy.StripHtmlComments)
        {
            importedText = StripHtmlComments(importedText);
        }

        importedCount++;
        included.Add(physicalTarget);
        activeStack.Add(physicalTarget);
        try
        {
            // Trust is non-transitive: imports from repo files stay repo-originated even if the intermediate file was approved.
            importedText = ExpandRecursive(
                physicalTarget,
                importedText,
                originIsUserFile,
                depth + 1,
                policy,
                resolvedAllowedRoots,
                resolvedApprovedExternal,
                activeStack,
                included,
                ref importedCount,
                reader,
                displayPathFormatter,
                diagnostics,
                receipts);
        }
        finally
        {
            activeStack.Remove(physicalTarget);
        }

        var display = displayPathFormatter(candidateFullPath);
        var byteCount = Encoding.UTF8.GetByteCount(importedText);
        receipts.Add(new(display, "import", "imported", null, byteCount, ComputeSha256(importedText)));
        return importedText;
    }

    private static bool IsValidImportStart(string text, int atIndex)
    {
        if (atIndex == 0) return true;
        var prev = text[atIndex - 1];
        return char.IsWhiteSpace(prev) || prev is '(' or '[' or '{';
    }

    private static bool TryReadImportToken(string text, int start, out string path, out int end)
    {
        path = string.Empty;
        end = start;
        if (start >= text.Length) return false;
        // Quoted tokens are not imports.
        if (text[start] is '"' or '\'' or '`') return false;

        var builder = new StringBuilder();
        var i = start;
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch == '\\' && i + 1 < text.Length && text[i + 1] == ' ')
            {
                builder.Append(' ');
                i += 2;
                continue;
            }

            if (char.IsWhiteSpace(ch) || ch is ')' or ']' or '}' or '<' or '>' or '"' or '\'' or '`')
            {
                break;
            }

            builder.Append(ch);
            i++;
        }

        // Trim trailing sentence punctuation like `.`, `,`, `;`, `:` that are not part of a path.
        while (builder.Length > 0 && (builder[^1] is ',' or ';' or ':' or '!' or '?' ||
            (builder[^1] == '.' && builder.Length >= 2 && builder[^2] != '.')))
        {
            builder.Length--;
            i--;
        }

        if (builder.Length == 0) return false;
        path = builder.ToString();
        end = i;
        return true;
    }

    private static bool LooksLikeImportPath(string rawTarget)
    {
        if (rawTarget.Length == 0) return false;
        if (rawTarget.StartsWith("./", StringComparison.Ordinal) ||
            rawTarget.StartsWith("../", StringComparison.Ordinal) ||
            rawTarget.StartsWith("~/", StringComparison.Ordinal) ||
            rawTarget.StartsWith("~\\", StringComparison.Ordinal) ||
            rawTarget.StartsWith(".\\", StringComparison.Ordinal) ||
            rawTarget.StartsWith("..\\", StringComparison.Ordinal) ||
            rawTarget.StartsWith("\\\\", StringComparison.Ordinal) ||
            rawTarget.StartsWith("//", StringComparison.Ordinal) ||
            Path.IsPathRooted(rawTarget))
        {
            return true;
        }

        if (IsProtectedImportFile(rawTarget))
        {
            return true;
        }

        var ext = Path.GetExtension(rawTarget);
        return !string.IsNullOrEmpty(ext) && (KnownTextImportExtensions.Contains(ext) || ProtectedImportExtensions.Contains(ext));
    }

    private static bool IsNetworkOrDevicePath(string path)
        => path.StartsWith(@"\\", StringComparison.Ordinal) ||
           path.StartsWith("//", StringComparison.Ordinal);

    private static bool IsProtectedImportFile(string path)
    {
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName)) return false;
        if (ProtectedImportFileNames.Contains(fileName)) return true;
        if (fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
        var ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && ProtectedImportExtensions.Contains(ext);
    }

    private static List<string> ResolveRoots(IReadOnlyList<string> roots)
    {
        var result = new List<string>(roots.Count);
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (TryResolvePhysical(root, out var resolved))
            {
                result.Add(resolved);
            }
        }

        return result;
    }

    private static bool TryResolvePhysical(string path, out string resolved)
    {
        resolved = string.Empty;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            resolved = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(full));
            return resolved.Length > 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsPathInside(string candidate, string root)
    {
        if (string.Equals(candidate, root, PathComparison)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, PathComparison);
    }

    private static bool TryMatchFence(string text, int lineStart, out int fenceStart, out char fenceChar, out int fenceCount, out int lineEnd)
    {
        fenceStart = lineStart;
        fenceChar = '\0';
        fenceCount = 0;
        lineEnd = lineStart;

        var i = lineStart;
        var spaces = 0;
        while (i < text.Length && text[i] == ' ' && spaces < 3)
        {
            i++;
            spaces++;
        }

        if (i >= text.Length || text[i] is not ('`' or '~'))
        {
            return false;
        }

        var ch = text[i];
        fenceStart = i;
        while (i < text.Length && text[i] == ch) i++;
        var count = i - fenceStart;
        if (count < 3) return false;

        var end = i;
        while (end < text.Length && text[end] != '\n') end++;
        if (end < text.Length && text[end] == '\n') end++;

        // Backtick info strings cannot contain backticks in CommonMark.
        if (ch == '`' && text.AsSpan(i, end - i).Contains('`'))
        {
            return false;
        }

        fenceChar = ch;
        fenceCount = count;
        lineEnd = end;
        return true;
    }

    private static bool IsOnlyWhitespace(string text, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (!char.IsWhiteSpace(text[i])) return false;
        }

        return true;
    }
}
