using System.Collections.Frozen;
using System.Text.Json.Serialization;
using CodeAlta.Core.IO;

namespace CodeAlta.Catalog;

/// <summary>Represents the user's choices for project instruction discovery and processing (<c>[instructions]</c>).</summary>
public sealed class CodeAltaInstructionSettingsDocument
{
    /// <summary>
    /// Gets or sets the aggregate UTF-8 byte ceiling across emitted project instructions; 0 (when absent) warns at
    /// 128 KiB without truncating.
    /// </summary>
    [JsonPropertyName("max_bytes")]
    public int? MaxBytes { get; set; }

    /// <summary>Gets or sets whether HTML comments outside code blocks are stripped; true when absent.</summary>
    [JsonPropertyName("strip_html_comments")]
    public bool? StripHtmlComments { get; set; }

    /// <summary>Gets or sets whether <c>@path</c> imports inside instruction files are expanded; true when absent.</summary>
    [JsonPropertyName("enable_imports")]
    public bool? EnableImports { get; set; }

    /// <summary>
    /// Gets or sets whether <c>~/.claude/CLAUDE.md</c> is included when reading user-home instructions for providers
    /// that do not load it natively; true when absent.
    /// </summary>
    [JsonPropertyName("include_claude_user_file")]
    public bool? IncludeClaudeUserFile { get; set; }

    /// <summary>
    /// Gets or sets explicit user-approved external <c>@import</c> targets keyed by canonical project path or
    /// repository key. Read from the user's global configuration file only — never from a repository's config.
    /// </summary>
    [JsonPropertyName("approved_external_imports")]
    public Dictionary<string, List<string>>? ApprovedExternalImports { get; set; }
}

/// <summary>Resolved instruction processing settings.</summary>
/// <param name="MaxBytes">Aggregate UTF-8 byte cap; 0 means warn-only at 128 KiB.</param>
/// <param name="StripHtmlComments">Whether HTML comments outside code blocks are stripped.</param>
/// <param name="EnableImports">Whether safe <c>@path</c> imports are expanded.</param>
/// <param name="IncludeClaudeUserFile">Whether <c>~/.claude/CLAUDE.md</c> is loaded when user-home reads are enabled.</param>
/// <param name="ApprovedExternalImports">Explicit user-approved external import paths keyed by project identifier.</param>
public sealed record InstructionSettings(
    int MaxBytes,
    bool StripHtmlComments,
    bool EnableImports,
    bool IncludeClaudeUserFile,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ApprovedExternalImports)
{
    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> EmptyApprovals =
        FrozenDictionary<string, IReadOnlyList<string>>.Empty;

    /// <summary>Gets the default instruction settings.</summary>
    public static InstructionSettings Default { get; } = new(0, true, true, true, EmptyApprovals);

    /// <summary>Reads normalized settings from a configuration document.</summary>
    public static InstructionSettings FromDocument(CodeAltaInstructionSettingsDocument? document)
    {
        if (document is null) return Default;
        var maxBytes = document.MaxBytes is > 0 ? document.MaxBytes.Value : 0;
        var approvals = new Dictionary<string, IReadOnlyList<string>>(PathKeyComparer);
        if (document.ApprovedExternalImports is { Count: > 0 })
        {
            foreach (var (key, list) in document.ApprovedExternalImports)
            {
                if (string.IsNullOrWhiteSpace(key) || list is not { Count: > 0 }) continue;
                var cleaned = list.Where(static p => !string.IsNullOrWhiteSpace(p)).Select(static p => p.Trim()).Distinct(PathKeyComparer).ToArray();
                if (cleaned.Length == 0) continue;
                var trimmedKey = key.Trim();
                var normalizedKey = NormalizeApprovalKey(trimmedKey);
                approvals[normalizedKey] = cleaned;
            }
        }

        return new InstructionSettings(
            maxBytes,
            document.StripHtmlComments != false,
            document.EnableImports != false,
            document.IncludeClaudeUserFile != false,
            approvals.Count == 0 ? EmptyApprovals : approvals);
    }

    /// <summary>Gets the approved external import paths for a given project path or repository key.</summary>
    public IReadOnlyList<string> GetApprovedImportsForProject(string? projectPath, string? repositoryKey = null)
    {
        if (ApprovedExternalImports.Count == 0) return [];
        List<string>? matches = null;
        if (!string.IsNullOrWhiteSpace(repositoryKey) && ApprovedExternalImports.TryGetValue(repositoryKey.Trim(), out var byRepo))
        {
            (matches ??= []).AddRange(byRepo);
        }

        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var canonical = NormalizeApprovalKey(projectPath);
            if (ApprovedExternalImports.TryGetValue(canonical, out var byCanonical))
            {
                (matches ??= []).AddRange(byCanonical);
            }
            else
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
                if (ApprovedExternalImports.TryGetValue(full, out var byPath))
                {
                    (matches ??= []).AddRange(byPath);
                }
                else if (ApprovedExternalImports.TryGetValue(full.Replace('\\', '/'), out var bySlash))
                {
                    (matches ??= []).AddRange(bySlash);
                }
            }
        }

        return matches is null ? [] : [.. matches.Distinct(PathKeyComparer)];
    }

    private static string NormalizeApprovalKey(string rawKey)
    {
        if (!Path.IsPathRooted(rawKey)) return rawKey;
        try
        {
            return PhysicalPath.Canonical(rawKey);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return Path.TrimEndingDirectorySeparator(rawKey);
        }
    }
}
