using System.Security;
using CodeAlta.Agent.Claude;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.Core.IO;
using CodeAlta.Core.Security;

namespace CodeAlta.Hosting;

/// <summary>Preview of importing existing Claude Code project memory files into CodeAlta Memory.</summary>
public sealed record ClaudeMemoryImportPreview(
    bool Found,
    string? SourceDirectory,
    int CandidateCount,
    int NewCount,
    int DuplicateCount,
    int RejectedCount,
    IReadOnlyList<string> RejectedReasons);

/// <summary>Result of importing Claude Code project memory files into CodeAlta Memory.</summary>
public sealed record ClaudeMemoryImportResult(
    bool Succeeded,
    string? SourceDirectory,
    int ImportedCount,
    int SkippedDuplicateCount,
    int RejectedCount,
    IReadOnlyList<string> RejectedReasons,
    string? ErrorMessage = null);

/// <summary>
/// Person-triggered, idempotent importer for local Claude Code project memory folders
/// (<c>~/.claude/projects/&lt;encoded&gt;/memory/*.md</c>). Lives in <c>CodeAlta.Hosting</c> where
/// <see cref="ClaudeCodeProjectFolders"/> is accessible without coupling <c>CodeAlta.Catalog</c> to Claude adapters.
/// </summary>
public static class ClaudeMemoryImporter
{
    /// <summary>Resolves the default Claude Code memory directory for a project path and optional provider <c>config_dir</c>.</summary>
    public static string? ResolveDefaultSourceDirectory(string projectPath, string? claudeConfigDir = null)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return null;
        try
        {
            var configRoot = !string.IsNullOrWhiteSpace(claudeConfigDir)
                ? ClaudeCodeProjectFolders.ExpandConfigDirectory(claudeConfigDir, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
                : ClaudeCodeProjectFolders.ResolveConfigRoot();
            if (string.IsNullOrWhiteSpace(configRoot)) return null;
            var projectFolder = ClaudeCodeProjectFolders.GetProjectFolder(configRoot, projectPath);
            var memoryDir = Path.Combine(projectFolder, "memory");
            return Directory.Exists(memoryDir) ? memoryDir : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Previews an import without modifying any files.</summary>
    public static async Task<ClaudeMemoryImportPreview> PreviewAsync(
        MemoryStore store,
        MemoryPrincipal principal,
        string sourceDirectory,
        Func<IReadOnlyCollection<string>>? readKnownSecrets = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(principal);
        if (!principal.IsPerson || string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return new(false, sourceDirectory, 0, 0, 0, 0, []);
        }

        var existing = await store.ListAsync(principal, MemoryScope.Project, bucket: MemoryBucket.Active, cancellationToken: cancellationToken).ConfigureAwait(false);
        var existingNames = existing.Items.Select(static i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = ScanSourceDirectory(sourceDirectory, readKnownSecrets, out var rejected);
        var duplicates = candidates.Count(c => existingNames.Contains(c.Name));
        return new(true, sourceDirectory, candidates.Count + rejected.Count, candidates.Count - duplicates, duplicates, rejected.Count, rejected);
    }

    /// <summary>Imports valid, non-duplicate, secret-free Claude Code memory topic files into the project scope.</summary>
    public static async Task<ClaudeMemoryImportResult> ImportAsync(
        MemoryStore store,
        MemoryPrincipal principal,
        string sourceDirectory,
        Func<IReadOnlyCollection<string>>? readKnownSecrets = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(principal);
        if (!principal.IsPerson)
        {
            return new(false, sourceDirectory, 0, 0, 0, [], "Only a person can import external memories.");
        }

        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return new(false, sourceDirectory, 0, 0, 0, [], "Source memory folder does not exist.");
        }

        var existing = await store.ListAsync(principal, MemoryScope.Project, bucket: MemoryBucket.Active, cancellationToken: cancellationToken).ConfigureAwait(false);
        var existingNames = existing.Items.Select(static i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = ScanSourceDirectory(sourceDirectory, readKnownSecrets, out var rejected);

        var imported = 0;
        var skipped = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (existingNames.Contains(candidate.Name))
            {
                skipped++;
                continue;
            }

            var result = await store.SaveAsync(
                principal,
                new MemorySaveRequest(MemoryScope.Project, principal.ProjectKey, candidate.Type, candidate.Name, candidate.Description, candidate.Body),
                internalOrigin: MemoryOrigin.Imported,
                cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                imported++;
                existingNames.Add(candidate.Name);
            }
            else
            {
                rejected.Add($"{candidate.FileName}: {result.ErrorMessage ?? result.ErrorCode}");
            }
        }

        return new(true, sourceDirectory, imported, skipped, rejected.Count, rejected);
    }

    private sealed record ImportCandidate(string FileName, MemoryType Type, string Name, string Description, string Body);

    private static List<ImportCandidate> ScanSourceDirectory(
        string sourceDirectory,
        Func<IReadOnlyCollection<string>>? readKnownSecrets,
        out List<string> rejected)
    {
        rejected = [];
        var candidates = new List<ImportCandidate>();
        IReadOnlyCollection<string> knownSecrets = [];
        if (readKnownSecrets is not null)
        {
            try { knownSecrets = readKnownSecrets(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                rejected.Add($"Secret store unavailable: {ex.Message}");
                return candidates;
            }
        }

        string physicalRoot;
        try
        {
            if (new DirectoryInfo(sourceDirectory).LinkTarget is not null)
            {
                rejected.Add("Source memory directory is a symbolic link and was refused.");
                return candidates;
            }

            physicalRoot = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(Path.GetFullPath(sourceDirectory)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            rejected.Add($"Could not verify source directory: {ex.Message}");
            return candidates;
        }

        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*.md", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(file);
            if (string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase)) continue;
            var safeLabel = SecretTextScanner.ScanName(fileName, knownSecrets).Count > 0
                || SecretTextScanner.ScanText(fileName, knownSecrets).Count > 0
                ? "[redacted-file]"
                : fileName;

            try
            {
                var info = new FileInfo(file);
                if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    rejected.Add($"{safeLabel}: symbolic links are skipped.");
                    continue;
                }

                // Single-open handle-verified bounded read: avoids TOCTOU between path validation and file read.
                byte[] bytes;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None))
                {
                    var handlePath = PhysicalPath.PathOf(stream.SafeFileHandle);
                    var prefix = physicalRoot + Path.DirectorySeparatorChar;
                    if (string.IsNullOrWhiteSpace(handlePath) ||
                        !handlePath.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        rejected.Add($"{safeLabel}: path escapes source directory.");
                        continue;
                    }

                    using var buffer = new MemoryStream();
                    var chunk = new byte[4096];
                    var total = 0;
                    var tooLarge = false;
                    int read;
                    while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        total += read;
                        if (total > MemoryStore.MaxFileBytes)
                        {
                            tooLarge = true;
                            break;
                        }

                        buffer.Write(chunk, 0, read);
                    }

                    if (tooLarge)
                    {
                        rejected.Add($"{safeLabel}: exceeds {MemoryStore.MaxFileBytes} byte limit.");
                        continue;
                    }

                    bytes = buffer.ToArray();
                }

                if (SecretTextScanner.ScanBytes(bytes, knownSecrets) is { Count: > 0 } findings)
                {
                    rejected.Add($"{safeLabel}: secret scanner matched rule '{findings[0].Rule}'.");
                    continue;
                }

                var text = System.Text.Encoding.UTF8.GetString(bytes);
                var (frontmatter, body) = PromptFileFormat.SplitFrontmatter(text);
                var name = frontmatter.TryGetValue("name", out var n) && !string.IsNullOrWhiteSpace(n)
                    ? n.Trim()
                    : Path.GetFileNameWithoutExtension(fileName);
                var description = frontmatter.TryGetValue("description", out var d) && !string.IsNullOrWhiteSpace(d)
                    ? d.Trim()
                    : FirstLineSummary(body, name);
                var type = frontmatter.TryGetValue("type", out var t) && MemoryTaxonomy.ParseType(t) is { } parsed
                    ? parsed
                    : MemoryType.Project;

                if (name.Length > MemoryStore.MaxNameLength) name = name[..MemoryStore.MaxNameLength].Trim();
                if (description.Length > MemoryStore.MaxDescriptionLength) description = description[..MemoryStore.MaxDescriptionLength].Trim();
                if (string.IsNullOrWhiteSpace(body))
                {
                    rejected.Add($"{safeLabel}: empty body.");
                    continue;
                }

                if (string.Equals(name, description, StringComparison.OrdinalIgnoreCase))
                {
                    description = $"Imported {MemoryTaxonomy.FormatType(type)} note: {name}";
                    if (description.Length > MemoryStore.MaxDescriptionLength) description = description[..MemoryStore.MaxDescriptionLength];
                }

                candidates.Add(new(fileName, type, name, description, body.Trim()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                rejected.Add($"{safeLabel}: could not be read.");
            }
        }

        return candidates;
    }

    private static string FirstLineSummary(string body, string fallbackName)
    {
        var first = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first)) return $"Imported note for {fallbackName}";
        first = first.TrimStart('#', '-', '*', ' ');
        return first.Length <= MemoryStore.MaxDescriptionLength ? first : first[..MemoryStore.MaxDescriptionLength].Trim();
    }
}
