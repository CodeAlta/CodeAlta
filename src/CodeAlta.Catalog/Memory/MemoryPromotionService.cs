using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.IO;

namespace CodeAlta.Catalog.Memory;

/// <summary>
/// Prepares hash-checked unified diff previews and applies person-confirmed promotions of local memories into
/// repository instruction or rule files (<c>AGENTS.md</c>, <c>CLAUDE.md</c>, <c>.alta/rules/</c>, <c>.claude/rules/</c>).
/// Never auto-commits; edits land cleanly in the active worktree for standard Changes / Review inspection.
/// </summary>
public sealed class MemoryPromotionService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly MemoryStore _store;

    public MemoryPromotionService(MemoryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>Computes a unified diff preview for promoting a memory into a repository file.</summary>
    public async Task<MemoryPromotionPreview> PreviewAsync(
        MemoryPrincipal principal,
        string memoryId,
        MemoryScope? scopeHint,
        string targetCheckoutRoot,
        MemoryPromotionTarget target,
        string? rulePaths = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (string.IsNullOrWhiteSpace(targetCheckoutRoot) || !Directory.Exists(targetCheckoutRoot))
        {
            return FailPreview("Target repository folder does not exist.");
        }

        var record = await _store.ReadAsync(principal, memoryId, scopeHint, MemoryBucket.Active, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return FailPreview($"Memory '{memoryId}' was not found in authorized scopes.");
        }

        if (!TryResolveTargetFile(targetCheckoutRoot, target, record.Id, out var relativePath, out var fullPath, out var pathError))
        {
            return FailPreview(pathError!);
        }

        string beforeContent = string.Empty;
        var exists = File.Exists(fullPath);
        if (exists)
        {
            if (new FileInfo(fullPath).LinkTarget is not null)
            {
                return FailPreview($"Target file '{relativePath}' is a symbolic link and cannot be promoted into.");
            }

            beforeContent = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }

        var targetHashBefore = ComputeHash(beforeContent);
        var proposedContent = BuildProposedContent(beforeContent, exists, record, target, rulePaths);
        var diff = BuildUnifiedDiff(relativePath, beforeContent, proposedContent);

        return new MemoryPromotionPreview(
            Succeeded: true,
            RelativeTargetPath: relativePath,
            FullTargetPath: fullPath,
            SourceRevision: record.Revision,
            TargetHashBefore: targetHashBefore,
            UnifiedDiff: diff,
            ProposedFileContent: proposedContent,
            TargetExists: exists);
    }

    /// <summary>
    /// Applies a person-confirmed promotion after verifying both source revision and destination file hash match
    /// the preview. Never callable by an agent session directly.
    /// </summary>
    public async Task<MemoryPromotionResult> ApplyAsync(
        MemoryPrincipal principal,
        string memoryId,
        MemoryScope? scopeHint,
        string targetCheckoutRoot,
        MemoryPromotionTarget target,
        string expectedSourceRevision,
        string expectedTargetHashBefore,
        string? rulePaths = null,
        bool moveLocalToTrash = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (!principal.IsPerson)
        {
            return new(false, null, null, false, "Only a person can apply a memory promotion to repository files.");
        }

        var preview = await PreviewAsync(principal, memoryId, scopeHint, targetCheckoutRoot, target, rulePaths, cancellationToken).ConfigureAwait(false);
        if (!preview.Succeeded || preview.FullTargetPath is null || preview.ProposedFileContent is null || preview.RelativeTargetPath is null)
        {
            return new(false, preview.RelativeTargetPath, preview.FullTargetPath, false, preview.ErrorMessage ?? "Could not prepare promotion preview.");
        }

        if (!string.Equals(preview.SourceRevision, expectedSourceRevision, StringComparison.Ordinal))
        {
            return new(false, preview.RelativeTargetPath, preview.FullTargetPath, false, "Memory changed since the preview was generated; re-preview before applying.");
        }

        if (!string.Equals(preview.TargetHashBefore, expectedTargetHashBefore, StringComparison.Ordinal))
        {
            return new(false, preview.RelativeTargetPath, preview.FullTargetPath, false, $"Target file '{preview.RelativeTargetPath}' changed since the preview was generated; re-preview before applying.");
        }

        var parentDir = Path.GetDirectoryName(preview.FullTargetPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        await SafeFile.WriteAllBytesAsync(preview.FullTargetPath, Utf8NoBom.GetBytes(preview.ProposedFileContent), cancellationToken).ConfigureAwait(false);

        var movedToTrash = false;
        if (moveLocalToTrash)
        {
            var (deleted, _) = await _store.DeleteAsync(principal, memoryId, scopeHint, cancellationToken).ConfigureAwait(false);
            movedToTrash = deleted;
        }

        return new MemoryPromotionResult(true, preview.RelativeTargetPath, preview.FullTargetPath, movedToTrash);
    }

    private static bool TryResolveTargetFile(
        string checkoutRoot,
        MemoryPromotionTarget target,
        string memoryId,
        out string relativePath,
        out string fullPath,
        out string? error)
    {
        relativePath = string.Empty;
        fullPath = string.Empty;
        error = null;

        if (!MemoryStore.IsValidId(memoryId))
        {
            error = "Invalid memory id for rule filename.";
            return false;
        }

        relativePath = target switch
        {
            MemoryPromotionTarget.AgentsMd => "AGENTS.md",
            MemoryPromotionTarget.ClaudeMd => "CLAUDE.md",
            MemoryPromotionTarget.AltaRule => $".alta/rules/{memoryId}.md",
            MemoryPromotionTarget.ClaudeRule => $".claude/rules/{memoryId}.md",
            _ => string.Empty,
        };

        if (relativePath.Length == 0)
        {
            error = "Unsupported promotion target.";
            return false;
        }

        try
        {
            var physicalRoot = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(Path.GetFullPath(checkoutRoot)));
            fullPath = Path.GetFullPath(Path.Combine(physicalRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            var physicalTarget = PhysicalPath.Resolve(fullPath);
            var prefix = physicalRoot.EndsWith(Path.DirectorySeparatorChar) ? physicalRoot : physicalRoot + Path.DirectorySeparatorChar;
            if (!physicalTarget.StartsWith(prefix, PathComparison))
            {
                error = "Target file resolved outside the active repository checkout.";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = $"Could not resolve target path: {ex.Message}";
            return false;
        }
    }

    private static string BuildProposedContent(
        string before,
        bool exists,
        MemoryRecord record,
        MemoryPromotionTarget target,
        string? rulePaths)
    {
        var newline = before.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        if (target is MemoryPromotionTarget.AltaRule or MemoryPromotionTarget.ClaudeRule)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(rulePaths))
            {
                var cleaned = rulePaths.Trim().Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
                sb.Append("---").Append(newline);
                sb.Append("paths: \"").Append(cleaned.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"').Append(newline);
                sb.Append("---").Append(newline).Append(newline);
            }

            sb.Append("# ").Append(record.Name).Append(newline).Append(newline);
            sb.Append(NormalizeNewlines(record.Body, newline)).Append(newline);
            return sb.ToString();
        }

        var entry = $"## {record.Name}{newline}{newline}{NormalizeNewlines(record.Body, newline)}{newline}";
        if (!exists || string.IsNullOrWhiteSpace(before))
        {
            return entry;
        }

        var trimmed = before.TrimEnd();
        return $"{trimmed}{newline}{newline}{entry}";
    }

    private static string BuildUnifiedDiff(string relativePath, string before, string after)
    {
        var beforeLines = SplitLines(before);
        var afterLines = SplitLines(after);
        var sb = new StringBuilder();
        sb.AppendLine($"--- a/{relativePath}");
        sb.AppendLine($"+++ b/{relativePath}");

        var commonPrefix = 0;
        while (commonPrefix < beforeLines.Length && commonPrefix < afterLines.Length &&
               string.Equals(beforeLines[commonPrefix], afterLines[commonPrefix], StringComparison.Ordinal))
        {
            commonPrefix++;
        }

        var contextStart = Math.Max(0, commonPrefix - 3);
        var oldCount = beforeLines.Length - contextStart;
        var newCount = afterLines.Length - contextStart;
        sb.AppendLine($"@@ -{contextStart + 1},{oldCount} +{contextStart + 1},{newCount} @@");

        for (var i = contextStart; i < commonPrefix; i++)
        {
            sb.Append(' ').AppendLine(beforeLines[i]);
        }

        for (var i = commonPrefix; i < beforeLines.Length; i++)
        {
            sb.Append('-').AppendLine(beforeLines[i]);
        }

        for (var i = commonPrefix; i < afterLines.Length; i++)
        {
            sb.Append('+').AppendLine(afterLines[i]);
        }

        return sb.ToString();
    }

    private static string[] SplitLines(string text)
        => string.IsNullOrEmpty(text) ? [] : text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');

    private static string NormalizeNewlines(string text, string newline)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);

    private static string ComputeHash(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Utf8NoBom.GetBytes(text)));

    private static MemoryPromotionPreview FailPreview(string message)
        => new(false, null, null, null, null, null, null, false, message);
}
