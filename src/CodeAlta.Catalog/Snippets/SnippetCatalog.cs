using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CodeAlta.Catalog.StartPrompts;
using CodeAlta.Core.IO;
using SharpYaml;
using SharpYaml.Serialization;

namespace CodeAlta.Catalog.Snippets;

/// <summary>
/// File-backed catalog for reusable prompt snippets across <see cref="SnippetScope.Global"/>
/// (<c>~/.alta/snippets/global/</c>), <see cref="SnippetScope.Space"/> (<c>~/.alta/snippets/spaces/&lt;spaceId&gt;/</c>),
/// and <see cref="SnippetScope.Project"/> (<c>&lt;project&gt;/.alta/snippets/</c>).
/// </summary>
public sealed partial class SnippetCatalog
{
    /// <summary>File extension for snippet files.</summary>
    public const string Extension = ".md";

    /// <summary>Maximum character count for a snippet title.</summary>
    public const int MaximumTitleLength = 80;

    /// <summary>Maximum character count for a snippet body.</summary>
    public const int MaximumContent = StartPromptCatalog.MaximumContent;

    /// <summary>Maximum raw file size in bytes read from disk (64 KiB).</summary>
    public const int MaximumFileBytes = 64 * 1024;

    /// <summary>Maximum number of snippet files listed per scope.</summary>
    public const int MaximumFilesPerScope = 200;

    /// <summary>Maximum length of a snippet identifier slug.</summary>
    public const int MaximumIdLength = 48;

    private const string ScopeLockFileName = ".scope.lock";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);
    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly FrozenSet<string> ReservedDeviceNames = new[]
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly string _profileRoot;
    private readonly string _snippetsRoot;
    private readonly FilePathLocks _locks = new();
    private readonly Action<string>? _logWarning;

    /// <summary>Raised after any snippet is saved, deleted, or moved.</summary>
    public event Action<SnippetChangeEvent>? Changed;

    /// <summary>Creates a snippet catalog for the given catalog options.</summary>
    /// <param name="options">Catalog root options.</param>
    /// <param name="logWarning">Optional callback invoked when a corrupt or oversized snippet file is skipped.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public SnippetCatalog(CatalogOptions options, Action<string>? logWarning = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _profileRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.GlobalRoot));
        _snippetsRoot = Path.Combine(_profileRoot, "snippets");
        _logWarning = logWarning;
    }

    /// <summary>Gets the root folder for global and space snippets (<c>~/.alta/snippets</c>).</summary>
    public string SnippetsRoot => _snippetsRoot;

    /// <summary>Gets the folder for global snippets (<c>~/.alta/snippets/global</c>).</summary>
    public string GlobalFolder => Path.Combine(_snippetsRoot, "global");

    /// <summary>Gets the folder for a space's snippets (<c>~/.alta/snippets/spaces/&lt;spaceId&gt;</c>).</summary>
    /// <param name="spaceId">The validated space identifier.</param>
    /// <returns>The space snippet folder path.</returns>
    /// <exception cref="ArgumentException"><paramref name="spaceId"/> is not a valid space identifier.</exception>
    public string SpaceFolder(string spaceId)
        => Path.Combine(_snippetsRoot, "spaces", ValidateScopeSegment(spaceId, nameof(spaceId)));

    /// <summary>Gets the folder for a project's snippets (<c>&lt;project&gt;/.alta/snippets</c>).</summary>
    /// <param name="projectPath">The project root folder.</param>
    /// <returns>The project snippet folder path.</returns>
    /// <exception cref="ArgumentException"><paramref name="projectPath"/> is blank.</exception>
    public static string ProjectFolder(string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        return Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath)), ".alta", "snippets");
    }

    /// <summary>Parses a scope string (<c>global</c>, <c>space</c>, <c>project</c>).</summary>
    public static bool TryParseScope(string? value, out SnippetScope scope)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "global":
                scope = SnippetScope.Global;
                return true;
            case "space":
                scope = SnippetScope.Space;
                return true;
            case "project":
                scope = SnippetScope.Project;
                return true;
            default:
                scope = default;
                return false;
        }
    }

    /// <summary>Formats a <see cref="SnippetScope"/> as a lowercase wire string.</summary>
    public static string FormatScope(SnippetScope scope) => scope switch
    {
        SnippetScope.Global => "global",
        SnippetScope.Space => "space",
        SnippetScope.Project => "project",
        _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };

    /// <summary>Validates whether <paramref name="id"/> is a legal snippet identifier slug.</summary>
    public static bool IsValidId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var trimmed = id.Trim();
        return trimmed.Length <= MaximumIdLength
            && IdRegex().IsMatch(trimmed)
            && !ReservedDeviceNames.Contains(trimmed);
    }

    /// <summary>Validates whether <paramref name="segment"/> is a legal space identifier path segment.</summary>
    public static bool IsValidSpaceId(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        var trimmed = segment.Trim();
        return trimmed.Length <= 64
            && !trimmed.EndsWith('.')
            && SpaceSegmentRegex().IsMatch(trimmed)
            && !ReservedDeviceNames.Contains(trimmed.Split('.', 2)[0]);
    }

    /// <summary>Derives a clean lowercase slug from a snippet title.</summary>
    /// <param name="title">Human-readable title.</param>
    /// <returns>A valid slug of 1–48 characters.</returns>
    public static string Slugify(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "snippet";
        var sb = new StringBuilder(Math.Min(title.Length, MaximumIdLength));
        var lastDash = false;
        foreach (var ch in title.Trim())
        {
            if (sb.Length >= MaximumIdLength) break;
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastDash = false;
            }
            else if (sb.Length > 0 && !lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        while (sb.Length > 0 && sb[^1] == '-') sb.Length--;
        var candidate = sb.ToString();
        if (candidate.Length == 0 || ReservedDeviceNames.Contains(candidate))
        {
            return "snippet";
        }

        return candidate;
    }

    /// <summary>
    /// Resolves effective shortcut slots across scopes using <c>project &gt; space &gt; global</c> precedence.
    /// Returns a new list with <see cref="Snippet.EffectiveShortcut"/> and <see cref="Snippet.OverriddenByScope"/> set.
    /// </summary>
    /// <param name="snippets">Input snippets from any combination of scopes.</param>
    /// <returns>Snippets annotated with effective shortcut resolution.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snippets"/> is null.</exception>
    public static IReadOnlyList<Snippet> ResolveEffectiveShortcuts(IReadOnlyList<Snippet> snippets)
    {
        ArgumentNullException.ThrowIfNull(snippets);
        if (snippets.Count == 0) return [];

        var winners = new Snippet?[10];
        foreach (var snippet in snippets)
        {
            if (snippet.Shortcut is not (>= 1 and <= 9 and var slot)) continue;
            var current = winners[slot];
            if (current is null || CompareShortcutWinner(snippet, current) < 0)
            {
                winners[slot] = snippet;
            }
        }

        var resolved = new Snippet[snippets.Count];
        for (var i = 0; i < snippets.Count; i++)
        {
            var item = snippets[i];
            if (item.Shortcut is not (>= 1 and <= 9 and var slot))
            {
                resolved[i] = item with { EffectiveShortcut = null, OverriddenByScope = null };
                continue;
            }

            var winner = winners[slot]!;
            if (ReferenceEquals(winner, item))
            {
                resolved[i] = item with { EffectiveShortcut = slot, OverriddenByScope = null };
            }
            else
            {
                resolved[i] = item with { EffectiveShortcut = null, OverriddenByScope = winner.Scope };
            }
        }

        return resolved;
    }

    /// <summary>
    /// Lists snippets across global, space (if specified), and project (if specified) scopes with effective shortcut resolution.
    /// </summary>
    /// <param name="projectPath">Active project root path; null when no project is selected.</param>
    /// <param name="spaceId">Active space identifier; null to omit space snippets.</param>
    /// <param name="inheritedProjectPaths">Optional parent monorepo roots read after <paramref name="projectPath"/>.</param>
    /// <returns>All visible snippets ordered deterministically with effective shortcuts resolved.</returns>
    public IReadOnlyList<Snippet> List(
        string? projectPath,
        string? spaceId,
        IReadOnlyList<string>? inheritedProjectPaths = null)
    {
        var items = new List<Snippet>();
        items.AddRange(ReadScopeFolder(SnippetScope.Global, null, null, _profileRoot, GlobalFolder));

        if (IsValidSpaceId(spaceId))
        {
            var normalizedSpace = spaceId!.Trim();
            items.AddRange(ReadScopeFolder(SnippetScope.Space, normalizedSpace, null, _profileRoot, SpaceFolder(normalizedSpace)));
        }

        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var seenProjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var canonicalProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
            foreach (var item in ReadScopeFolder(SnippetScope.Project, null, canonicalProject, canonicalProject, ProjectFolder(canonicalProject)))
            {
                if (seenProjectIds.Add(item.Id)) items.Add(item);
            }

            if (inheritedProjectPaths is { Count: > 0 })
            {
                foreach (var inherited in inheritedProjectPaths)
                {
                    if (string.IsNullOrWhiteSpace(inherited)) continue;
                    var canonicalInherited = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inherited));
                    if (PathsEqual(canonicalInherited, canonicalProject)) continue;
                    foreach (var item in ReadScopeFolder(SnippetScope.Project, null, canonicalInherited, canonicalInherited, ProjectFolder(canonicalInherited)))
                    {
                        if (seenProjectIds.Add(item.Id)) items.Add(item);
                    }
                }
            }
        }

        var resolved = ResolveEffectiveShortcuts(items);
        return OrderDeterministically(resolved);
    }

    /// <summary>Lists snippets from a single scope without cross-scope resolution.</summary>
    public IReadOnlyList<Snippet> ListScope(SnippetScope scope, string? spaceId = null, string? projectPath = null)
    {
        var (root, folder, normSpace, normProject) = ResolveScopeFolder(scope, spaceId, projectPath);
        var items = ReadScopeFolder(scope, normSpace, normProject, root, folder);
        return OrderDeterministically(ResolveEffectiveShortcuts(items));
    }

    /// <summary>Reads a single snippet by identifier and scope, or returns null when absent or unreadable.</summary>
    public Snippet? Get(SnippetScope scope, string id, string? spaceId = null, string? projectPath = null)
    {
        if (!IsValidId(id)) return null;
        var (root, folder, normSpace, normProject) = ResolveScopeFolder(scope, spaceId, projectPath);
        var filePath = Path.Combine(folder, id.Trim() + Extension);
        return TryReadSnippetFile(filePath, root, scope, normSpace, normProject);
    }

    /// <summary>
    /// Finds a snippet by id across project, space, and global scopes (nearest scope wins), or in a specific scope when <paramref name="scopeFilter"/> is given.
    /// </summary>
    public Snippet? Find(string id, SnippetScope? scopeFilter, string? projectPath, string? spaceId, IReadOnlyList<string>? inheritedProjectPaths = null)
    {
        if (!IsValidId(id)) return null;
        var all = List(projectPath, spaceId, inheritedProjectPaths);
        if (scopeFilter is { } filter)
        {
            return all.FirstOrDefault(s => s.Scope == filter && string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        return all
            .Where(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static s => ScopeRank(s.Scope))
            .FirstOrDefault();
    }

    /// <summary>Lists space ids that have snippet folders on disk but are not present in <paramref name="knownSpaceIds"/>.</summary>
    public IReadOnlyList<string> ListOrphanSpaceIds(IReadOnlySet<string> knownSpaceIds)
    {
        ArgumentNullException.ThrowIfNull(knownSpaceIds);
        var spacesDir = Path.Combine(_snippetsRoot, "spaces");
        if (!Directory.Exists(spacesDir)) return [];
        try
        {
            LinkFreePath.Check(_profileRoot, spacesDir, "Snippet spaces folder must not be a link.");
            var orphans = new List<string>();
            foreach (var dir in Directory.EnumerateDirectories(spacesDir))
            {
                var name = Path.GetFileName(dir);
                if (!IsValidSpaceId(name) || knownSpaceIds.Contains(name)) continue;
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0 && Directory.EnumerateFiles(dir, "*" + Extension).Any())
                {
                    orphans.Add(name);
                }
            }

            orphans.Sort(StringComparer.OrdinalIgnoreCase);
            return orphans;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Creates or updates a snippet atomically under the scope lock.</summary>
    public async Task<SnippetSaveResult> SaveAsync(SnippetSaveRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationError = ValidateSaveInputs(request, out var title, out var body, out var explicitId);
        if (validationError is not null)
        {
            return new(SnippetSaveStatus.Invalid, Message: validationError);
        }

        string root, folder;
        string? normSpace, normProject;
        try
        {
            (root, folder, normSpace, normProject) = ResolveScopeFolder(request.Scope, request.SpaceId, request.ProjectPath);
        }
        catch (ArgumentException ex)
        {
            return new(SnippetSaveStatus.Invalid, Message: ex.Message.Split(" (Parameter", 2)[0]);
        }

        LinkFreePath.Check(root, folder, "A snippet folder is not read or written through a link.");
        Directory.CreateDirectory(folder);
        LinkFreePath.Check(root, folder, "A snippet folder is not read or written through a link.");

        var lockPath = CheckedLockPath(root, folder);
        SnippetChangeEvent? changeEvent = null;
        SnippetSaveResult result;

        using (await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false))
        await using (await LockFile.AcquireAsync(lockPath, LockTimeout, cancellationToken).ConfigureAwait(false))
        {
            var existingInScope = ReadScopeFolder(request.Scope, normSpace, normProject, root, folder, forWrite: true);
            var isUpdate = !string.IsNullOrWhiteSpace(request.ExpectedRevision);

            string targetId;
            Snippet? existingTarget = null;
            if (explicitId is not null)
            {
                targetId = explicitId;
                existingTarget = existingInScope.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase));
                if (isUpdate)
                {
                    if (existingTarget is null)
                    {
                        return new(SnippetSaveStatus.NotFound, Message: $"Snippet '{targetId}' was not found.");
                    }

                    if (!string.Equals(existingTarget.Revision, request.ExpectedRevision, StringComparison.Ordinal))
                    {
                        return new(SnippetSaveStatus.Conflict, Message: "The snippet changed since it was last read.");
                    }
                }
                else if (existingTarget is not null || Path.Exists(Path.Combine(folder, targetId + Extension)))
                {
                    return new(SnippetSaveStatus.Exists, Message: $"A snippet with id '{targetId}' already exists in this scope.");
                }
            }
            else
            {
                if (isUpdate)
                {
                    return new(SnippetSaveStatus.Invalid, Message: "An id is required when updating a snippet.");
                }

                targetId = AllocateUniqueSlug(title, folder);
            }

            if (existingTarget is null && existingInScope.Count >= MaximumFilesPerScope) return FullScope();

            // Check same-scope shortcut conflict.
            Snippet? holder = null;
            if (request.Shortcut is { } slot && existingTarget?.Shortcut != slot)
            {
                if (existingInScope.Count(item => item.Shortcut == slot) > 1) return AmbiguousShortcut();
                holder = existingInScope.FirstOrDefault(s => s.Shortcut == slot);
                if (holder is not null && !request.ReplaceShortcut)
                {
                    return new(
                        SnippetSaveStatus.ShortcutTaken,
                        Displaced: holder,
                        Message: $"Ctrl+{slot.ToString(CultureInfo.InvariantCulture)} is already assigned to '{holder.Title}'.");
                }
            }

            var now = DateTimeOffset.UtcNow;
            var targetPath = Path.Combine(folder, targetId + Extension);
            var created = existingTarget?.Created ?? now;
            var toWrite = new Snippet(
                targetId,
                request.Scope,
                normSpace,
                normProject,
                title,
                body,
                request.Shortcut,
                string.Empty,
                targetPath,
                created,
                now);
            using var writes = new FileChanges();
            var displaced = Displace(writes, root, holder, now);
            var saved = WriteAndRead(writes, root, toWrite, creating: existingTarget is null);
            writes.Commit();

            changeEvent = new(SnippetChangeKind.Saved, request.Scope, normSpace, normProject, targetId);
            result = new(SnippetSaveStatus.Ok, Snippet: saved, Displaced: displaced);
        }

        if (changeEvent is not null) Changed?.Invoke(changeEvent);
        return result;
    }

    /// <summary>Deletes a snippet from the given scope.</summary>
    public async Task<SnippetDeleteResult> DeleteAsync(
        SnippetScope scope,
        string id,
        string? spaceId = null,
        string? projectPath = null,
        CancellationToken cancellationToken = default,
        SnippetRemoval? removal = null)
    {
        if (!IsValidId(id)) return new(SnippetDeleteStatus.NotFound);

        var (root, folder, normSpace, normProject) = ResolveScopeFolder(scope, spaceId, projectPath);
        if (!Directory.Exists(folder)) return new(SnippetDeleteStatus.NotFound);

        LinkFreePath.Check(root, folder, "A snippet folder is not read or written through a link.");
        var lockPath = CheckedLockPath(root, folder);
        SnippetChangeEvent? changeEvent = null;
        SnippetDeleteResult result;

        using (await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false))
        await using (await LockFile.AcquireAsync(lockPath, LockTimeout, cancellationToken).ConfigureAwait(false))
        {
            var normalizedId = id.Trim();
            var targetPath = Path.Combine(folder, normalizedId + Extension);
            if (!File.Exists(targetPath))
            {
                return new(SnippetDeleteStatus.NotFound);
            }

            LinkFreePath.Check(root, targetPath, "A snippet file is not deleted through a link.");
            var snapshot = TryReadSnippetFile(targetPath, root, scope, normSpace, normProject);
            if (snapshot is null) return new(SnippetDeleteStatus.NotFound);
            using var writes = new FileChanges();
            if (!PrepareRemoval(writes, root, snapshot, removal)) return new(SnippetDeleteStatus.Conflict);
            File.Delete(targetPath);
            writes.Commit();
            changeEvent = new(SnippetChangeKind.Deleted, scope, normSpace, normProject, normalizedId);
            result = new(SnippetDeleteStatus.Ok, snapshot);
        }

        if (changeEvent is not null) Changed?.Invoke(changeEvent);
        return result;
    }

    /// <summary>
    /// Moves a snippet from one scope to another. Writes the target file first and deletes the source only after the target write succeeds.
    /// </summary>
    public async Task<SnippetSaveResult> MoveAsync(
        SnippetScope sourceScope,
        string id,
        SnippetScope targetScope,
        string? sourceSpaceId = null,
        string? sourceProjectPath = null,
        string? targetSpaceId = null,
        string? targetProjectPath = null,
        bool replaceShortcut = false,
        CancellationToken cancellationToken = default,
        SnippetRemoval? removal = null,
        SnippetEdit? edits = null)
    {
        if (!IsValidId(id))
        {
            return new(SnippetSaveStatus.Invalid, Message: "The snippet id is not valid.");
        }

        string srcRoot, srcFolder, dstRoot, dstFolder;
        string? srcSpace, srcProject, dstSpace, dstProject;
        try
        {
            (srcRoot, srcFolder, srcSpace, srcProject) = ResolveScopeFolder(sourceScope, sourceSpaceId, sourceProjectPath);
            (dstRoot, dstFolder, dstSpace, dstProject) = ResolveScopeFolder(targetScope, targetSpaceId, targetProjectPath);
        }
        catch (ArgumentException ex)
        {
            return new(SnippetSaveStatus.Invalid, Message: ex.Message.Split(" (Parameter", 2)[0]);
        }

        if (PathsEqual(srcFolder, dstFolder))
        {
            if (edits is not null || removal?.RestoreId is not null) return new(SnippetSaveStatus.Invalid);
            var existing = Get(sourceScope, id, sourceSpaceId, sourceProjectPath);
            if (existing is not null && removal is not null && existing.Revision != removal.ExpectedRevision) return Conflict();
            return existing is null
                ? new(SnippetSaveStatus.NotFound, Message: $"Snippet '{id}' was not found.")
                : new(SnippetSaveStatus.Ok, Snippet: existing);
        }

        if (!Directory.Exists(srcFolder))
        {
            return new(SnippetSaveStatus.NotFound, Message: $"Snippet '{id}' was not found.");
        }

        LinkFreePath.Check(srcRoot, srcFolder, "A snippet folder is not read or written through a link.");
        LinkFreePath.Check(dstRoot, dstFolder, "A snippet folder is not read or written through a link.");
        Directory.CreateDirectory(dstFolder);
        LinkFreePath.Check(dstRoot, dstFolder, "A snippet folder is not read or written through a link.");

        var srcLock = CheckedLockPath(srcRoot, srcFolder);
        var dstLock = CheckedLockPath(dstRoot, dstFolder);
        var firstLock = string.Compare(srcLock, dstLock, PathComparison) <= 0 ? srcLock : dstLock;
        var secondLock = ReferenceEquals(firstLock, srcLock) ? dstLock : srcLock;

        SnippetChangeEvent? changeEvent = null;
        SnippetSaveResult result;

        using (await _locks.AcquireAsync(firstLock, cancellationToken).ConfigureAwait(false))
        using (await _locks.AcquireAsync(secondLock, cancellationToken).ConfigureAwait(false))
        await using (await LockFile.AcquireAsync(firstLock, LockTimeout, cancellationToken).ConfigureAwait(false))
        await using (await LockFile.AcquireAsync(secondLock, LockTimeout, cancellationToken).ConfigureAwait(false))
        {
            var normalizedId = id.Trim();
            var sourcePath = Path.Combine(srcFolder, normalizedId + Extension);
            if (!File.Exists(sourcePath))
            {
                return new(SnippetSaveStatus.NotFound, Message: $"Snippet '{normalizedId}' was not found.");
            }

            LinkFreePath.Check(srcRoot, sourcePath, "A snippet file is not read through a link.");
            var source = TryReadSnippetFile(sourcePath, srcRoot, sourceScope, srcSpace, srcProject);
            if (source is null)
            {
                return new(SnippetSaveStatus.NotFound, Message: $"Snippet '{normalizedId}' could not be read.");
            }

            if (removal is not null && source.Revision != removal.ExpectedRevision) return Conflict();
            var destination = source;
            if (edits is not null)
            {
                var request = new SnippetSaveRequest(targetScope, dstSpace, dstProject, null, edits.Title, edits.Body, edits.Shortcut);
                var error = ValidateSaveInputs(request, out var title, out var body, out _);
                if (error is not null) return new(SnippetSaveStatus.Invalid, Message: error);
                destination = source with { Title = title, Body = body, Shortcut = edits.Shortcut };
            }

            var targetSnippets = ReadScopeFolder(targetScope, dstSpace, dstProject, dstRoot, dstFolder, forWrite: true);
            if (targetSnippets.Count >= MaximumFilesPerScope) return FullScope();
            var targetId = Path.Exists(Path.Combine(dstFolder, normalizedId + Extension))
                ? AllocateUniqueSlug(destination.Title, dstFolder)
                : normalizedId;

            Snippet? holder = null;
            if (destination.Shortcut is { } slot)
            {
                if (targetSnippets.Count(item => item.Shortcut == slot) > 1) return AmbiguousShortcut();
                holder = targetSnippets.FirstOrDefault(s => s.Shortcut == slot);
                if (holder is not null && !replaceShortcut)
                {
                    return new(
                        SnippetSaveStatus.ShortcutTaken,
                        Displaced: holder,
                        Message: $"Ctrl+{slot.ToString(CultureInfo.InvariantCulture)} is already assigned to '{holder.Title}' in the target scope.");
                }
            }

            var now = DateTimeOffset.UtcNow;
            using var writes = new FileChanges();
            var displacedResult = Displace(writes, dstRoot, holder, now);
            var moved = destination with
            {
                Id = targetId,
                Scope = targetScope,
                SpaceId = dstSpace,
                ProjectPath = dstProject,
                FilePath = Path.Combine(dstFolder, targetId + Extension),
                Updated = now,
            };
            var saved = WriteAndRead(writes, dstRoot, moved, creating: true);
            if (!PrepareRemoval(writes, srcRoot, source, removal)) return Conflict();
            File.Delete(sourcePath);
            writes.Commit();
            changeEvent = new(SnippetChangeKind.Moved, targetScope, dstSpace, dstProject, targetId);
            result = new(SnippetSaveStatus.Ok, Snippet: saved, Displaced: displacedResult);
        }

        if (changeEvent is not null) Changed?.Invoke(changeEvent);
        return result;
    }

    private (string Root, string Folder, string? SpaceId, string? ProjectPath) ResolveScopeFolder(
        SnippetScope scope,
        string? spaceId,
        string? projectPath)
    {
        return scope switch
        {
            SnippetScope.Global => (_profileRoot, GlobalFolder, null, null),
            SnippetScope.Space => (_profileRoot, SpaceFolder(spaceId ?? string.Empty), ValidateScopeSegment(spaceId, nameof(spaceId)), null),
            SnippetScope.Project => ResolveProjectFolder(projectPath),
            _ => throw new ArgumentOutOfRangeException(nameof(scope)),
        };
    }

    private static (string Root, string Folder, string? SpaceId, string? ProjectPath) ResolveProjectFolder(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            throw new ArgumentException("A project path is required for project-scoped snippets.", nameof(projectPath));
        }

        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        return (canonical, ProjectFolder(canonical), null, canonical);
    }

    private static string ValidateScopeSegment(string? segment, string paramName)
    {
        if (!IsValidSpaceId(segment))
        {
            throw new ArgumentException("Invalid space identifier.", paramName);
        }

        return segment!.Trim();
    }

    private static string? ValidateSaveInputs(
        SnippetSaveRequest request,
        out string title,
        out string body,
        out string? explicitId)
    {
        title = (request.Title ?? string.Empty).ReplaceLineEndings(" ").Trim();
        body = (request.Body ?? string.Empty).ReplaceLineEndings("\n");
        explicitId = string.IsNullOrWhiteSpace(request.Id) ? null : request.Id.Trim().ToLowerInvariant();

        if (title.Length is 0 or > MaximumTitleLength)
        {
            return $"Title must be between 1 and {MaximumTitleLength.ToString(CultureInfo.InvariantCulture)} characters.";
        }

        if (body.Length is 0 or > MaximumContent || string.IsNullOrWhiteSpace(body))
        {
            return $"Snippet text must be between 1 and {MaximumContent.ToString(CultureInfo.InvariantCulture)} characters.";
        }

        if (request.Shortcut is { } slot && slot is < 1 or > 9)
        {
            return "Shortcut must be between 1 and 9.";
        }

        if (explicitId is not null && !IsValidId(explicitId))
        {
            return $"Id must contain 1–{MaximumIdLength.ToString(CultureInfo.InvariantCulture)} lowercase letters, digits, or hyphens.";
        }

        return null;
    }

    private static string AllocateUniqueSlug(string title, string folder)
    {
        var baseSlug = Slugify(title);
        if (!Path.Exists(Path.Combine(folder, baseSlug + Extension))) return baseSlug;

        for (var suffix = 2; suffix < 10_000; suffix++)
        {
            var suffixText = "-" + suffix.ToString(CultureInfo.InvariantCulture);
            var trimmedBase = baseSlug.Length + suffixText.Length <= MaximumIdLength
                ? baseSlug
                : baseSlug[..(MaximumIdLength - suffixText.Length)].TrimEnd('-');
            if (trimmedBase.Length == 0) trimmedBase = "s";
            var candidate = trimmedBase + suffixText;
            if (!Path.Exists(Path.Combine(folder, candidate + Extension))) return candidate;
        }

        return "s-" + Guid.NewGuid().ToString("N")[..12];
    }

    private List<Snippet> ReadScopeFolder(
        SnippetScope scope,
        string? spaceId,
        string? projectPath,
        string root,
        string folder,
        bool forWrite = false)
    {
        var results = new List<Snippet>();
        if (!Directory.Exists(folder)) return results;

        try
        {
            LinkFreePath.Check(root, folder, "A snippet folder is not read through a link.");
            foreach (var filePath in Directory.EnumerateFiles(folder, "*" + Extension).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (results.Count >= MaximumFilesPerScope) break;
                var stem = Path.GetFileNameWithoutExtension(filePath);
                if (stem.Trim() != stem || !IsValidId(stem)) continue;
                var snippet = TryReadSnippetFile(filePath, root, scope, spaceId, projectPath);
                if (snippet is not null) results.Add(snippet);
            }
        }
        catch (Exception ex) when (!forWrite && ex is IOException or UnauthorizedAccessException)
        {
            _logWarning?.Invoke($"Could not read snippets folder '{folder}': {ex.Message}");
        }

        return results;
    }

    private Snippet? TryReadSnippetFile(
        string filePath,
        string root,
        SnippetScope scope,
        string? spaceId,
        string? projectPath)
    {
        try
        {
            LinkFreePath.Check(root, filePath, "A snippet file is not read through a link.");
            using var stream = SharedTextFile.OpenRead(filePath);
            if (stream is null) return null;
            var length = stream.Length;
            if (length > MaximumFileBytes)
            {
                _logWarning?.Invoke($"Skipping snippet '{filePath}': exceeds {MaximumFileBytes} bytes.");
                return null;
            }

            // Hash the same bounded snapshot that we parse, not a later file at this path.
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            var revision = Convert.ToHexString(SHA256.HashData(bytes));
            var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            using var reader = new StreamReader(new MemoryStream(bytes), Utf8WithoutBom, detectEncodingFromByteOrderMarks: true);
            var raw = reader.ReadToEnd();
            var id = Path.GetFileNameWithoutExtension(filePath);

            if (!TryParseDocument(raw, modified, out var title, out var body, out var shortcut, out var created, out var updated))
            {
                _logWarning?.Invoke($"Skipping snippet '{filePath}': invalid frontmatter or empty content.");
                return null;
            }

            return new Snippet(id, scope, spaceId, projectPath, title, body, shortcut, revision, filePath, created, updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logWarning?.Invoke($"Skipping snippet '{filePath}': {ex.Message}");
            return null;
        }
    }

    private static SnippetSaveResult AmbiguousShortcut() =>
        new(SnippetSaveStatus.ShortcutTaken, Message: "Several snippets use that shortcut. Clear the duplicate shortcuts first.");

    private static SnippetSaveResult FullScope() =>
        new(SnippetSaveStatus.Invalid, Message: $"A scope can hold at most {MaximumFilesPerScope} snippets.");

    private static SnippetSaveResult Conflict() =>
        new(SnippetSaveStatus.Conflict, Message: "The snippet or its displaced shortcut changed since it was last read.");

    private static string CheckedLockPath(string root, string folder)
    {
        var path = Path.Combine(folder, ScopeLockFileName);
        LinkFreePath.Check(root, path, "A snippet lock must not be a link.");
        return path;
    }

    private Snippet? Displace(FileChanges writes, string root, Snippet? holder, DateTimeOffset now)
        => holder is null ? null : WriteAndRead(writes, root, holder with { Shortcut = null, Updated = now }, creating: false);

    // Releasing a quick-created slot (Undo or a move) also restores the previous holder under the source lock.
    // Never use stale text from the caller or displace a third snippet that has since claimed the slot.
    private bool PrepareRemoval(FileChanges writes, string root, Snippet source, SnippetRemoval? removal)
    {
        if (removal is null) return true;
        if (source.Revision != removal.ExpectedRevision) return false;
        if (removal.RestoreId is not { } id) return removal.RestoreRevision is null;
        if (!IsValidId(id) || source.Shortcut is not { } slot) return false;
        var items = ListScope(source.Scope, source.SpaceId, source.ProjectPath);
        var previous = items.FirstOrDefault(item => item.Id == id);
        if (previous is null || previous.Revision != removal.RestoreRevision || previous.Shortcut is not null
            || items.Any(item => item.Shortcut == slot && item.Id != source.Id)) return false;
        WriteAndRead(writes, root, previous with { Shortcut = slot, Updated = DateTimeOffset.UtcNow }, creating: false);
        return true;
    }

    private Snippet WriteAndRead(FileChanges writes, string root, Snippet snippet, bool creating)
    {
        writes.Write(root, snippet.FilePath, FormatDocument(snippet), creating);
        return TryReadSnippetFile(snippet.FilePath, root, snippet.Scope, snippet.SpaceId, snippet.ProjectPath)
            ?? throw new IOException($"Snippet file '{snippet.FilePath}' could not be read back after save.");
    }

    // Replacements are atomic per file. Roll back earlier replacements on a later I/O failure
    // (notably a refused source delete) before releasing either scope lock.
    private sealed class FileChanges : IDisposable
    {
        private readonly Stack<Action> _undo = new();

        public void Write(string root, string path, string content, bool creating)
        {
            LinkFreePath.Check(root, path, "A snippet file is not written through a link.");
            if (creating)
            {
                var staged = StagedFileReplacement.StagedPathOf(path);
                try
                {
                    using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        stream.Write(Utf8WithoutBom.GetBytes(content));
                    File.Move(staged, path); // Create only: never replace an unlisted or concurrently created file.
                }
                finally
                {
                    try { File.Delete(staged); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }

                _undo.Push(() => { LinkFreePath.Check(root, path); File.Delete(path); });
                return;
            }

            var original = SharedTextFile.TryReadAllText(path, out var encoding) ?? throw new FileNotFoundException(null, path);
            SharedTextFile.WriteUnlinked(path, content, Utf8WithoutBom);
            _undo.Push(() => { LinkFreePath.Check(root, path); SharedTextFile.WriteUnlinked(path, original, encoding); });
        }

        public void Commit() => _undo.Clear();

        public void Dispose()
        {
            Exception? failure = null;
            while (_undo.TryPop(out var restore))
            {
                try { restore(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failure ??= ex; }
            }
            if (failure is not null) throw new IOException("Could not roll back snippet changes.", failure);
        }
    }

    internal static string FormatDocument(Snippet snippet)
    {
        var header = new SnippetFrontMatter
        {
            Title = snippet.Title,
            Shortcut = snippet.Shortcut?.ToString(CultureInfo.InvariantCulture),
            Created = snippet.Created.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            Updated = snippet.Updated.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        };
        var yaml = YamlSerializer.Serialize(header, SnippetYamlContext.Default.Header).TrimEnd();
        return $"---\n{yaml}\n---\n{snippet.Body}\n";
    }

    internal static bool TryParseDocument(
        string raw,
        DateTime fallbackUtc,
        out string title,
        out string body,
        out int? shortcut,
        out DateTimeOffset created,
        out DateTimeOffset updated)
    {
        title = string.Empty;
        body = string.Empty;
        shortcut = null;
        var fallback = new DateTimeOffset(DateTime.SpecifyKind(fallbackUtc, DateTimeKind.Utc));
        created = fallback;
        updated = fallback;

        if (string.IsNullOrEmpty(raw)) return false;
        var normalized = raw.ReplaceLineEndings("\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal)) return false;

        var closingIndex = normalized.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        if (closingIndex < 4) return false;
        SnippetFrontMatter? header;
        try
        {
            header = YamlSerializer.Deserialize(normalized[4..closingIndex], SnippetYamlContext.Default.Header);
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException or FormatException or System.Text.Json.JsonException or ArgumentException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(header?.Title)) return false;
        title = header.Title.ReplaceLineEndings(" ").Trim();
        if (title.Length > MaximumTitleLength) return false;
        if (!string.IsNullOrEmpty(header.Shortcut))
        {
            if (!int.TryParse(header.Shortcut, NumberStyles.None, CultureInfo.InvariantCulture, out var slot) || slot is < 1 or > 9) return false;
            shortcut = slot;
        }

        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (DateTimeOffset.TryParse(header.Created, CultureInfo.InvariantCulture, styles, out var c)) created = c;
        updated = DateTimeOffset.TryParse(header.Updated, CultureInfo.InvariantCulture, styles, out var u) ? u : created;
        body = normalized[(closingIndex + 5)..];
        if (body.EndsWith('\n')) body = body[..^1];
        // Never silently truncate a file that a later move or shortcut reassignment will rewrite.
        return body.Length <= MaximumContent && !string.IsNullOrWhiteSpace(body);
    }

    private static int ScopeRank(SnippetScope scope) => scope switch
    {
        SnippetScope.Project => 3,
        SnippetScope.Space => 2,
        SnippetScope.Global => 1,
        _ => 0,
    };

    private static int CompareShortcutWinner(Snippet left, Snippet right)
    {
        var rankDiff = ScopeRank(right.Scope).CompareTo(ScopeRank(left.Scope));
        if (rankDiff != 0) return rankDiff;
        // Project roots are visited nearest first. Alphabetical order only breaks ties within a folder.
        if (left.Scope == SnippetScope.Project && left.ProjectPath != right.ProjectPath) return 0;
        return StringComparer.OrdinalIgnoreCase.Compare(left.Id, right.Id);
    }

    private static IReadOnlyList<Snippet> OrderDeterministically(IReadOnlyList<Snippet> snippets)
    {
        if (snippets.Count <= 1) return snippets;
        return [.. snippets
            .OrderBy(static s => s.EffectiveShortcut.HasValue ? 0 : s.Shortcut.HasValue ? 1 : 2)
            .ThenBy(static s => s.EffectiveShortcut ?? s.Shortcut ?? int.MaxValue)
            .ThenByDescending(static s => ScopeRank(s.Scope))
            .ThenBy(static s => s.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static s => s.Id, StringComparer.Ordinal)];
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static bool PathsEqual(string left, string right) => string.Equals(left, right, PathComparison);

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,47})$", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SpaceSegmentRegex();
}

[YamlSourceGenerationOptions(DefaultIgnoreCondition = YamlIgnoreCondition.WhenWritingNull)]
[YamlSerializable(typeof(SnippetFrontMatter), TypeInfoPropertyName = "Header")]
internal partial class SnippetYamlContext : YamlSerializerContext
{
}

internal sealed class SnippetFrontMatter
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("shortcut")]
    public string? Shortcut { get; set; }
    [JsonPropertyName("created")]
    public string? Created { get; set; }
    [JsonPropertyName("updated")]
    public string? Updated { get; set; }
}