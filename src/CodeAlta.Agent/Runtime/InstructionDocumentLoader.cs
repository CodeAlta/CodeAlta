using System.Collections.Frozen;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.IO;
using CodeAlta.Core.Security;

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

/// <summary>Outcome of opening, validating, and reading an instruction or import file from a single file handle.</summary>
internal enum SafeFileReadStatus
{
    Ok,
    NotFound,
    NetworkOrDevice,
    ProtectedFile,
    OutsideRoot,
    TooLarge,
    Binary,
    Unresolvable,
    IoError,
}

/// <summary>Result of a handle-verified bounded text file read.</summary>
internal sealed record SafeFileReadResult(
    SafeFileReadStatus Status,
    string? Text = null,
    string? PhysicalPath = null,
    int RawBytes = 0,
    Exception? Error = null);

/// <summary>Shared mutable state carried across all <c>@import</c> expansions in one prompt build.</summary>
internal sealed class InstructionImportState
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>Canonical physical paths already included in this prompt build (diamond deduplication).</summary>
    public HashSet<string> IncludedPhysicalPaths { get; } = new(PathComparer);

    /// <summary>Total imported files expanded across all instruction sources in this prompt build.</summary>
    public int ImportedCount { get; set; }
}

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

    /// <summary>Gets the other tools' sources selected by the user's global settings.</summary>
    public CodeAlta.Agent.OtherToolFolders? OtherTools { get; init; }

    /// <summary>Gets the user CodeAlta root (e.g. <c>~/.alta</c>), guarded by <see cref="SensitivePathPolicy"/>.</summary>
    public string? UserCodeAltaRoot { get; init; }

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
/// unified recursive rule discovery, handle-verified bounded file reads, and UTF-8 line-boundary budgeting.
/// </summary>
public static class InstructionDocumentLoader
{
    /// <summary>Maximum scoped or eager rules loaded per prompt.</summary>
    public const int MaximumRules = 50;

    /// <summary>Maximum filesystem entries visited during rule tree traversal before stopping.</summary>
    public const int MaximumVisitedRuleEntries = 2048;

    /// <summary>Maximum raw size of a single rule file (256 KiB).</summary>
    public const int MaximumRuleFileBytes = 256 * 1024;

    /// <summary>Maximum raw size of a single top-level instruction file (2 MiB).</summary>
    public const int MaximumTopLevelInstructionBytes = 2 * 1024 * 1024;

    /// <summary>Warning threshold when aggregate instruction bytes exceed this value with no hard cap.</summary>
    public const int AggregateWarningBytes = 128 * 1024;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly FrozenSet<string> KnownTextImportExtensions = new[]
    {
        ".md", ".markdown", ".mdx", ".txt", ".rst", ".adoc",
        ".json", ".jsonc", ".yaml", ".yml", ".toml", ".xml", ".csv", ".ini", ".cfg",
        ".cs", ".fs", ".vb", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
        ".py", ".rb", ".go", ".rs", ".java", ".kt", ".swift", ".c", ".cc", ".cpp", ".h", ".hpp",
        ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".cmd", ".bat", ".sql", ".graphql", ".proto",
        ".css", ".scss", ".less", ".html", ".htm", ".svg",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Strips HTML comments (<c>&lt;!-- ... --&gt;</c>) outside fenced code blocks and matched inline backtick spans.
    /// Unclosed comments and unmatched backticks are left untouched so trailing instructions are never poisoned.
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

        while (i < text.Length)
        {
            if (atLineStart && TryMatchFence(text, i, out var leadEnd, out var matchedChar, out var matchedCount, out var lineEnd))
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

            // Backslash escape outside code spans: emit literally so `\` followed by `` ` `` does not open a code span.
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == '`')
            {
                result.Append(text, i, 2);
                i += 2;
                atLineStart = false;
                continue;
            }

            if (text[i] == '`')
            {
                var runStart = i;
                while (i < text.Length && text[i] == '`') i++;
                var runLen = i - runStart;
                if (TryFindMatchingInlineCodeClose(text, i, runLen, out var closeEnd))
                {
                    result.Append(text, runStart, closeEnd - runStart);
                    atLineStart = text[closeEnd - 1] == '\n';
                    i = closeEnd;
                }
                else
                {
                    // Unmatched backtick run: emit literally without entering code-span mode.
                    result.Append(text, runStart, runLen);
                    atLineStart = false;
                }

                continue;
            }

            if (i + 3 < text.Length && text[i] == '<' && text[i + 1] == '!' && text[i + 2] == '-' && text[i + 3] == '-')
            {
                var close = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (close >= 0)
                {
                    var afterClose = close + 3;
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
    /// Opens <paramref name="logicalPath"/> once, validates the kernel-resolved physical path of the opened handle
    /// against containment and <see cref="SensitivePathPolicy"/>, enforces <paramref name="maxBytes"/> while
    /// streaming from that same handle, rejects binary files, and decodes UTF-8 text.
    /// </summary>
    internal static SafeFileReadResult TryReadSafeTextFile(
        string logicalPath,
        IReadOnlyList<string>? resolvedAllowedRoots,
        IReadOnlyList<string>? resolvedApprovedRoots,
        bool requireContainment,
        int maxBytes,
        string? userCodeAltaRoot,
        bool checkProtectedPolicy = true,
        IReadOnlyList<string>? blockedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(logicalPath))
        {
            return new SafeFileReadResult(SafeFileReadStatus.NotFound);
        }

        if (IsNetworkOrDevicePath(logicalPath))
        {
            return new SafeFileReadResult(SafeFileReadStatus.NetworkOrDevice);
        }

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(logicalPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new SafeFileReadResult(SafeFileReadStatus.Unresolvable, Error: ex);
        }

        if (IsNetworkOrDevicePath(fullPath))
        {
            return new SafeFileReadResult(SafeFileReadStatus.NetworkOrDevice);
        }

        if (checkProtectedPolicy && SensitivePathPolicy.IsProtectedInstructionPath(fullPath, userCodeAltaRoot))
        {
            return new SafeFileReadResult(SafeFileReadStatus.ProtectedFile);
        }

        // Pre-open physical resolution: never even open a symlink pointing to a network/device/protected/outside file.
        if (!TryResolvePhysical(fullPath, out var prePhysical))
        {
            return new SafeFileReadResult(SafeFileReadStatus.Unresolvable);
        }

        if (IsNetworkOrDevicePath(prePhysical))
        {
            return new SafeFileReadResult(SafeFileReadStatus.NetworkOrDevice, PhysicalPath: prePhysical);
        }

        if (checkProtectedPolicy && SensitivePathPolicy.IsProtectedInstructionPath(prePhysical, userCodeAltaRoot))
        {
            return new SafeFileReadResult(SafeFileReadStatus.ProtectedFile, PhysicalPath: prePhysical);
        }

        if (blockedRoots?.Any(root => IsPathInside(prePhysical, root)) == true ||
            requireContainment && !IsAllowedByRoots(prePhysical, resolvedAllowedRoots, resolvedApprovedRoots))
        {
            return new SafeFileReadResult(SafeFileReadStatus.OutsideRoot, PhysicalPath: prePhysical);
        }

        FileStream stream;
        try
        {
            stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new SafeFileReadResult(SafeFileReadStatus.NotFound, PhysicalPath: prePhysical);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return new SafeFileReadResult(SafeFileReadStatus.IoError, PhysicalPath: prePhysical, Error: ex);
        }

        using (stream)
        {
            // Validate the exact file opened by the OS kernel handle to prevent symlink-swap TOCTOU.
            // On supported platforms (Windows/Linux/macOS), fail closed when handle path cannot be resolved.
            string openedPhysical;
            try
            {
                var handlePath = PhysicalPath.PathOf(stream.SafeFileHandle);
                if (string.IsNullOrWhiteSpace(handlePath))
                {
                    if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                    {
                        return new SafeFileReadResult(SafeFileReadStatus.Unresolvable);
                    }

                    openedPhysical = prePhysical;
                }
                else
                {
                    openedPhysical = Path.TrimEndingDirectorySeparator(handlePath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SafeFileReadResult(SafeFileReadStatus.Unresolvable, Error: ex);
            }

            if (IsNetworkOrDevicePath(openedPhysical))
            {
                return new SafeFileReadResult(SafeFileReadStatus.NetworkOrDevice, PhysicalPath: openedPhysical);
            }

            if (checkProtectedPolicy && SensitivePathPolicy.IsProtectedInstructionPath(openedPhysical, userCodeAltaRoot))
            {
                return new SafeFileReadResult(SafeFileReadStatus.ProtectedFile, PhysicalPath: openedPhysical);
            }

            if (blockedRoots?.Any(root => IsPathInside(openedPhysical, root)) == true ||
                requireContainment && !IsAllowedByRoots(openedPhysical, resolvedAllowedRoots, resolvedApprovedRoots))
            {
                return new SafeFileReadResult(SafeFileReadStatus.OutsideRoot, PhysicalPath: openedPhysical);
            }

            try
            {
                if (stream.CanSeek && stream.Length > maxBytes)
                {
                    return new SafeFileReadResult(SafeFileReadStatus.TooLarge, PhysicalPath: openedPhysical, RawBytes: (int)Math.Min(stream.Length, int.MaxValue));
                }

                using var ms = new MemoryStream();
                var buffer = new byte[Math.Min(8192, Math.Max(1024, maxBytes + 1))];
                var totalRead = 0;
                while (true)
                {
                    var remainingAllowance = (maxBytes + 1) - totalRead;
                    if (remainingAllowance <= 0)
                    {
                        return new SafeFileReadResult(SafeFileReadStatus.TooLarge, PhysicalPath: openedPhysical, RawBytes: totalRead);
                    }

                    var read = stream.Read(buffer, 0, Math.Min(buffer.Length, remainingAllowance));
                    if (read == 0) break;

                    // Reject binary files immediately on NUL byte detection.
                    if (buffer.AsSpan(0, read).Contains((byte)0))
                    {
                        return new SafeFileReadResult(SafeFileReadStatus.Binary, PhysicalPath: openedPhysical, RawBytes: totalRead + read);
                    }

                    totalRead += read;
                    if (totalRead > maxBytes)
                    {
                        return new SafeFileReadResult(SafeFileReadStatus.TooLarge, PhysicalPath: openedPhysical, RawBytes: totalRead);
                    }

                    ms.Write(buffer, 0, read);
                }

                var bytes = ms.ToArray();
                var text = DecodeUtf8StripBom(bytes);
                return new SafeFileReadResult(SafeFileReadStatus.Ok, Text: text, PhysicalPath: openedPhysical, RawBytes: bytes.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return new SafeFileReadResult(SafeFileReadStatus.IoError, PhysicalPath: openedPhysical, Error: ex);
            }
        }
    }

    /// <summary>
    /// Expands safe <c>@path</c> directives inside <paramref name="content"/> while enforcing recursion depth,
    /// cycle detection, physical-path containment, protected-file denylist, and prompt-wide file-count caps.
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
        InstructionImportState? state = null,
        string? verifiedPhysicalPath = null)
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
        var resolvedUserConfigRoots = ResolveUserConfigRoots(policy);
        var activeStack = new HashSet<string>(PathComparer);
        var importState = state ?? new InstructionImportState();
        string? rootPhysical = verifiedPhysicalPath;
        if (rootPhysical is null && TryResolvePhysical(filePath, out var resolved))
        {
            rootPhysical = resolved;
        }

        if (rootPhysical is not null)
        {
            activeStack.Add(rootPhysical);
            importState.IncludedPhysicalPaths.Add(rootPhysical);
        }

        // Derive top-level user-file trust from physical provenance (matching recursive imports) so a symlinked
        // user file pointing into a repo or external path does not grant user-origin import privileges.
        var effectiveOriginIsUserOwned = originIsUserFile
            && (rootPhysical is null
                || (!resolvedAllowedRoots.Any(root => IsPathInside(rootPhysical, root))
                    && (resolvedUserConfigRoots.Count == 0 || resolvedUserConfigRoots.Any(userRoot => IsPathInside(rootPhysical, userRoot)))));

        return ExpandRecursive(
            filePath,
            content,
            declaringFileIsUserOwned: effectiveOriginIsUserOwned,
            depth: 0,
            policy,
            resolvedAllowedRoots,
            resolvedApprovedExternal,
            resolvedUserConfigRoots,
            activeStack,
            importState,
            reader,
            displayPathFormatter,
            diagnostics,
            receipts);
    }

    /// <summary>
    /// Discovers rules across <c>.alta/rules</c>, <c>.claude/rules</c>, and <c>.github/instructions</c> using a bounded
    /// iterative directory walk that rejects symlinked/junctioned directories before descending and enforces
    /// handle-verified physical containment, size, exclusion, and glob validation guards uniformly.
    /// </summary>
    internal static DiscoveredRuleSet DiscoverRules(
        IReadOnlyList<string> roots,
        bool excludeClaudeFiles,
        Func<string, (Dictionary<string, string> Frontmatter, string Body)> parseFrontmatter,
        AgentInstructionFileReader reader,
        Func<string, string> displayPathFormatter,
        List<InstructionSourceReceipt> receipts,
        string? userCodeAltaRoot = null,
        string? userClaudeRoot = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(parseFrontmatter);
        ArgumentNullException.ThrowIfNull(reader);

        var eager = new List<DiscoveredEagerRule>();
        var scoped = new List<DiscoveredScopedRule>();
        var seenPhysical = new HashSet<string>(PathComparer);

        var specs = excludeClaudeFiles
            ? new (string Subdir, string Suffix, string Label, bool AllowEager)[]
            {
                (Path.Combine(".alta", "rules"), ".md", ".alta/rules", true),
                (Path.Combine(".github", "instructions"), ".instructions.md", ".github/instructions", false),
            }
            : new (string Subdir, string Suffix, string Label, bool AllowEager)[]
            {
                (Path.Combine(".alta", "rules"), ".md", ".alta/rules", true),
                (Path.Combine(".claude", "rules"), ".md", ".claude/rules", true),
                (Path.Combine(".github", "instructions"), ".instructions.md", ".github/instructions", false),
            };

        // Keep the user's rules separate: a user folder is not a project or a repository import root.
        if (!excludeClaudeFiles && userClaudeRoot is not null)
        {
            ReadRules(userClaudeRoot, [("rules", ".md", "Claude Code rules", true)]);
        }

        foreach (var project in roots) ReadRules(project, specs);

        void ReadRules(string root, (string Subdir, string Suffix, string Label, bool AllowEager)[] folders)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            if (!TryResolvePhysical(root, out var physicalRoot)) return;

            if (excludeClaudeFiles)
            {
                RecordDelegatedClaudeRules(root, physicalRoot, displayPathFormatter, receipts);
            }

            var rootAllowed = new[] { physicalRoot };
            foreach (var (subdir, suffix, label, allowEager) in folders)
            {
                var folder = Path.Combine(root, subdir);
                if (!Directory.Exists(folder)) continue;

                var candidates = EnumerateSafeFilesBounded(
                    folder,
                    physicalRoot,
                    suffix,
                    MaximumVisitedRuleEntries,
                    MaximumRules * 2,
                    reader,
                    displayPathFormatter,
                    receipts,
                    recordBlockedReceipts: true);

                foreach (var file in candidates)
                {
                    if (scoped.Count >= MaximumRules && eager.Count >= MaximumRules) break;
                    var info = new FileInfo(file);
                    if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        receipts.Add(new(displayPathFormatter(file), "rule", "blocked", "symlink rejected"));
                        continue;
                    }

                    var readResult = TryReadSafeTextFile(
                        file,
                        resolvedAllowedRoots: rootAllowed,
                        resolvedApprovedRoots: null,
                        requireContainment: true,
                        maxBytes: MaximumRuleFileBytes,
                        userCodeAltaRoot: userCodeAltaRoot,
                        checkProtectedPolicy: true);

                    switch (readResult.Status)
                    {
                        case SafeFileReadStatus.Ok:
                            break;
                        case SafeFileReadStatus.TooLarge:
                            receipts.Add(new(displayPathFormatter(file), "rule", "skipped", $"exceeds {MaximumRuleFileBytes} byte limit"));
                            continue;
                        case SafeFileReadStatus.OutsideRoot:
                            receipts.Add(new(displayPathFormatter(file), "rule", "blocked", "path escapes project root"));
                            continue;
                        case SafeFileReadStatus.ProtectedFile:
                            receipts.Add(new(displayPathFormatter(file), "rule", "blocked", "protected sensitive file"));
                            continue;
                        case SafeFileReadStatus.Binary:
                            receipts.Add(new(displayPathFormatter(file), "rule", "blocked", "binary file"));
                            continue;
                        case SafeFileReadStatus.IoError:
                            if (readResult.Error is not null) reader.ReportFailure(file, "read", readResult.Error);
                            continue;
                        default:
                            continue;
                    }

                    if (readResult.PhysicalPath is not null && !seenPhysical.Add(readResult.PhysicalPath)) continue;

                    var (frontmatter, body) = parseFrontmatter(readResult.Text ?? string.Empty);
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

    /// <summary>Resolves a list of roots to canonical physical paths.</summary>
    internal static List<string> ResolveRoots(IReadOnlyList<string> roots)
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

    /// <summary>Resolves <paramref name="path"/> to its physical target without throwing.</summary>
    internal static bool TryResolvePhysical(string path, out string resolved)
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

    private static List<string> EnumerateSafeFilesBounded(
        string rootFolder,
        string physicalProjectRoot,
        string requiredSuffix,
        int maxVisitedEntries,
        int maxMatchedFiles,
        AgentInstructionFileReader? reader,
        Func<string, string> displayPathFormatter,
        List<InstructionSourceReceipt> receipts,
        bool recordBlockedReceipts)
    {
        var matched = new List<string>();
        try
        {
            var rootInfo = new DirectoryInfo(rootFolder);
            if (!rootInfo.Exists) return matched;
            if (rootInfo.LinkTarget is not null || rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                !TryResolvePhysical(rootFolder, out var physicalFolder) ||
                !IsPathInside(physicalFolder, physicalProjectRoot))
            {
                if (recordBlockedReceipts)
                {
                    receipts.Add(new(displayPathFormatter(rootFolder), "rule", "blocked", "symlink escapes project root"));
                }

                return matched;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            reader?.ReportFailure(rootFolder, "inspected", exception);
            return matched;
        }

        var stack = new Stack<string>();
        stack.Push(rootFolder);
        var visited = 0;

        while (stack.Count > 0 && visited < maxVisitedEntries && matched.Count < maxMatchedFiles)
        {
            var current = stack.Pop();
            List<string> files;
            List<string> subdirs;
            try
            {
                var budget = Math.Max(0, maxVisitedEntries - visited);
                files = Directory.EnumerateFiles(current).Take(budget).ToList();
                subdirs = Directory.EnumerateDirectories(current).Take(budget).ToList();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                reader?.ReportFailure(current, "inspected", exception);
                continue;
            }

            files.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                if (++visited > maxVisitedEntries || matched.Count >= maxMatchedFiles) break;
                if (file.EndsWith(requiredSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(file);
                }
            }

            // Push in reverse sorted order so stack pops alphabetically.
            subdirs.Sort(StringComparer.OrdinalIgnoreCase);
            for (var i = subdirs.Count - 1; i >= 0; i--)
            {
                if (visited >= maxVisitedEntries) break;
                var dir = subdirs[i];
                visited++;
                try
                {
                    var dirInfo = new DirectoryInfo(dir);
                    if (dirInfo.LinkTarget is not null || dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        if (recordBlockedReceipts)
                        {
                            receipts.Add(new(displayPathFormatter(dir), "rule", "blocked", "symlinked rule directory rejected"));
                        }

                        continue;
                    }

                    if (!TryResolvePhysical(dir, out var physDir) || !IsPathInside(physDir, physicalProjectRoot))
                    {
                        if (recordBlockedReceipts)
                        {
                            receipts.Add(new(displayPathFormatter(dir), "rule", "blocked", "rule directory escapes project root"));
                        }

                        continue;
                    }

                    stack.Push(dir);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
                {
                    reader?.ReportFailure(dir, "inspected", exception);
                }
            }
        }

        matched.Sort(StringComparer.OrdinalIgnoreCase);
        return matched;
    }

    private static void RecordDelegatedClaudeRules(
        string root,
        string physicalRoot,
        Func<string, string> displayPathFormatter,
        List<InstructionSourceReceipt> receipts)
    {
        var folder = Path.Combine(root, ".claude", "rules");
        if (!Directory.Exists(folder)) return;
        var files = EnumerateSafeFilesBounded(
            folder,
            physicalRoot,
            ".md",
            MaximumVisitedRuleEntries,
            MaximumRules,
            reader: null,
            displayPathFormatter,
            receipts,
            recordBlockedReceipts: false);
        foreach (var file in files)
        {
            receipts.Add(new(displayPathFormatter(file), "rule", "delegated", "native Claude Code loader"));
        }
    }

    private static string ExpandRecursive(
        string currentFilePath,
        string content,
        bool declaringFileIsUserOwned,
        int depth,
        InstructionImportPolicy policy,
        List<string> resolvedAllowedRoots,
        List<string> resolvedApprovedExternal,
        List<string> resolvedUserConfigRoots,
        HashSet<string> activeStack,
        InstructionImportState importState,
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

        while (i < content.Length)
        {
            if (atLineStart && TryMatchFence(content, i, out var leadEnd, out var matchedChar, out var matchedCount, out var lineEnd))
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

            if (content[i] == '\\' && i + 1 < content.Length && content[i + 1] == '`')
            {
                output.Append(content, i, 2);
                i += 2;
                atLineStart = false;
                continue;
            }

            if (content[i] == '`')
            {
                var runStart = i;
                while (i < content.Length && content[i] == '`') i++;
                var runLen = i - runStart;
                if (TryFindMatchingInlineCodeClose(content, i, runLen, out var closeEnd))
                {
                    output.Append(content, runStart, closeEnd - runStart);
                    atLineStart = content[closeEnd - 1] == '\n';
                    i = closeEnd;
                }
                else
                {
                    output.Append(content, runStart, runLen);
                    atLineStart = false;
                }

                continue;
            }

            if (content[i] == '@' && IsValidImportStart(content, i)
                && TryReadImportToken(content, i + 1, out var rawTarget, out var tokenEnd)
                && LooksLikeImportPath(rawTarget))
            {
                var expanded = TryResolveAndLoadImport(
                    currentFilePath,
                    rawTarget,
                    declaringFileIsUserOwned,
                    depth,
                    policy,
                    resolvedAllowedRoots,
                    resolvedApprovedExternal,
                    resolvedUserConfigRoots,
                    activeStack,
                    importState,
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
        bool declaringFileIsUserOwned,
        int depth,
        InstructionImportPolicy policy,
        List<string> resolvedAllowedRoots,
        List<string> resolvedApprovedExternal,
        List<string> resolvedUserConfigRoots,
        HashSet<string> activeStack,
        InstructionImportState importState,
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

        if (importState.ImportedCount >= policy.MaxImportedFiles)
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

        // Pre-check cycle / diamond dedup on pre-resolved path before opening.
        if (TryResolvePhysical(candidateFullPath, out var prePhysical))
        {
            if (activeStack.Contains(prePhysical))
            {
                diagnostics.Add(new("instruction_import_cycle",
                    $"Skipped circular import '@{rawTarget}' in '{displayPathFormatter(currentFilePath)}'.",
                    candidateFullPath));
                receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "skipped", "import cycle"));
                return null;
            }

            if (importState.IncludedPhysicalPaths.Contains(prePhysical))
            {
                receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "skipped", "already included"));
                return string.Empty;
            }
        }

        var read = TryReadSafeTextFile(
            candidateFullPath,
            resolvedAllowedRoots,
            resolvedApprovedExternal,
            requireContainment: !declaringFileIsUserOwned,
            maxBytes: policy.MaxFileBytes,
            userCodeAltaRoot: policy.UserCodeAltaRoot,
            checkProtectedPolicy: true,
            blockedRoots: BlockedInstructionRoots(policy));

        switch (read.Status)
        {
            case SafeFileReadStatus.Ok:
                break;
            case SafeFileReadStatus.NotFound:
                return null;
            case SafeFileReadStatus.NetworkOrDevice:
                diagnostics.Add(new("instruction_import_network_path",
                    $"Blocked '@{rawTarget}': resolved to a network or device path.",
                    candidateFullPath));
                receipts.Add(new(rawTarget, "import", "blocked", "network or device path"));
                return null;
            case SafeFileReadStatus.ProtectedFile:
                diagnostics.Add(new("instruction_import_protected_file",
                    $"Blocked '@{rawTarget}' in '{displayPathFormatter(currentFilePath)}': sensitive/credential files cannot be imported into prompts.",
                    candidateFullPath));
                receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "blocked", "protected sensitive file"));
                return null;
            case SafeFileReadStatus.OutsideRoot:
                diagnostics.Add(new("external_instruction_import_blocked",
                    $"Blocked external import '@{rawTarget}' from '{displayPathFormatter(currentFilePath)}': target resolves outside the project root. Approve it in user-level [instructions.approved_external_imports] if intended.",
                    candidateFullPath));
                receipts.Add(new(rawTarget, "import", "blocked", "outside project root"));
                return null;
            case SafeFileReadStatus.TooLarge:
                diagnostics.Add(new("instruction_import_too_large",
                    $"Blocked '@{rawTarget}': file exceeds {policy.MaxFileBytes} bytes.",
                    candidateFullPath));
                receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "blocked", $"exceeds {policy.MaxFileBytes} bytes"));
                return null;
            case SafeFileReadStatus.Binary:
                diagnostics.Add(new("instruction_import_binary",
                    $"Blocked '@{rawTarget}': binary files cannot be imported into instructions.",
                    candidateFullPath));
                receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "blocked", "binary file"));
                return null;
            case SafeFileReadStatus.Unresolvable:
                diagnostics.Add(new("instruction_import_unresolvable",
                    $"Blocked '@{rawTarget}': physical path could not be verified safely.",
                    candidateFullPath));
                receipts.Add(new(rawTarget, "import", "blocked", "unresolvable physical path"));
                return null;
            case SafeFileReadStatus.IoError:
                if (read.Error is not null) reader.ReportFailure(candidateFullPath, "read", read.Error);
                return null;
        }

        var physicalTarget = read.PhysicalPath ?? candidateFullPath;
        if (activeStack.Contains(physicalTarget))
        {
            diagnostics.Add(new("instruction_import_cycle",
                $"Skipped circular import '@{rawTarget}' in '{displayPathFormatter(currentFilePath)}'.",
                candidateFullPath));
            receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "skipped", "import cycle"));
            return null;
        }

        if (importState.IncludedPhysicalPaths.Contains(physicalTarget))
        {
            receipts.Add(new(displayPathFormatter(candidateFullPath), "import", "skipped", "already included"));
            return string.Empty;
        }

        var importedText = read.Text ?? string.Empty;
        if (policy.StripHtmlComments)
        {
            importedText = StripHtmlComments(importedText);
        }

        // Determine child trust strictly from the imported file's own physical provenance — NEVER propagate user trust
        // into repository documents or arbitrary external files.
        var insideAnyRepo = resolvedAllowedRoots.Any(root => IsPathInside(physicalTarget, root));
        var childIsUserOwned = !insideAnyRepo && resolvedUserConfigRoots.Any(userRoot => IsPathInside(physicalTarget, userRoot));

        importState.ImportedCount++;
        importState.IncludedPhysicalPaths.Add(physicalTarget);
        activeStack.Add(physicalTarget);
        try
        {
            importedText = ExpandRecursive(
                physicalTarget,
                importedText,
                childIsUserOwned,
                depth + 1,
                policy,
                resolvedAllowedRoots,
                resolvedApprovedExternal,
                resolvedUserConfigRoots,
                activeStack,
                importState,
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

    // A user-owned file can normally import outside the project. Disabled sources are off limits even to it.
    private static List<string> BlockedInstructionRoots(InstructionImportPolicy policy)
    {
        var roots = new List<string>();
        if (policy.OtherTools is { } tools)
        {
            Exclude(tools.Claude, ".claude");
            Exclude(tools.Copilot, ".copilot");
        }

        return roots;

        void Exclude(OtherToolFolder tool, string name)
        {
            if (policy.UserProfileRoot is not { } home) return;
            if (tool.InstructionsRoot is null || !tool.IsDefaultFolder)
            {
                if (TryResolvePhysical(Path.Combine(home, name), out var old)) roots.Add(old);
            }

            if (!tool.Instructions && tool.Error is null && tool.Folder is { } folder && TryResolvePhysical(folder, out var disabled)) roots.Add(disabled);
        }
    }

    private static List<string> ResolveUserConfigRoots(InstructionImportPolicy policy)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(policy.UserCodeAltaRoot) && TryResolvePhysical(policy.UserCodeAltaRoot, out var alta))
        {
            roots.Add(alta);
        }

        if (policy.ReadsUserHome && !string.IsNullOrWhiteSpace(policy.UserProfileRoot))
        {
            var tools = policy.OtherTools ?? OtherToolFolders.Resolve(policy.UserProfileRoot);
            if (tools.Claude.InstructionsRoot is { } first && TryResolvePhysical(first, out var claude)) roots.Add(claude);
            if (tools.Copilot.InstructionsRoot is { } second && TryResolvePhysical(second, out var copilot)) roots.Add(copilot);
        }

        return roots;
    }

    private static bool IsAllowedByRoots(
        string physicalTarget,
        IReadOnlyList<string>? resolvedAllowedRoots,
        IReadOnlyList<string>? resolvedApprovedRoots)
    {
        if (resolvedAllowedRoots is { Count: > 0 } && resolvedAllowedRoots.Any(root => IsPathInside(physicalTarget, root)))
        {
            return true;
        }

        if (resolvedApprovedRoots is { Count: > 0 } && resolvedApprovedRoots.Any(approved =>
            string.Equals(physicalTarget, approved, PathComparison) || IsPathInside(physicalTarget, approved)))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Searches forward from <paramref name="afterOpenRun"/> for a closing backtick run of exact length
    /// <paramref name="backtickCount"/> within the current paragraph (before a blank line).
    /// </summary>
    private static bool TryFindMatchingInlineCodeClose(string text, int afterOpenRun, int backtickCount, out int closeEnd)
    {
        closeEnd = afterOpenRun;
        var i = afterOpenRun;
        while (i < text.Length)
        {
            // CommonMark inline code spans cannot cross a blank line (including whitespace-only blank lines).
            if (text[i] == '\n')
            {
                var next = i + 1;
                while (next < text.Length && text[next] is ' ' or '\t' or '\r') next++;
                if (next < text.Length && text[next] == '\n')
                {
                    return false;
                }

                i++;
                continue;
            }

            if (text[i] == '`')
            {
                var runStart = i;
                while (i < text.Length && text[i] == '`') i++;
                if (i - runStart == backtickCount)
                {
                    closeEnd = i;
                    return true;
                }

                continue;
            }

            i++;
        }

        return false;
    }

    private static string DecodeUtf8StripBom(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        return Encoding.UTF8.GetString(bytes);
    }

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

        if (SensitivePathPolicy.IsProtectedInstructionPath(rawTarget))
        {
            return true;
        }

        var ext = Path.GetExtension(rawTarget);
        return !string.IsNullOrEmpty(ext) && (KnownTextImportExtensions.Contains(ext) || SensitivePathPolicy.SecretExtensions.Contains(ext));
    }

    private static bool IsNetworkOrDevicePath(string path)
        => path.StartsWith(@"\\", StringComparison.Ordinal) ||
           path.StartsWith("//", StringComparison.Ordinal);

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
