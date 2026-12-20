using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Catalog.Skills;
using CodeAlta.Core.IO;

namespace CodeAlta.Catalog.Scenes;

/// <summary>Trust status of a discovered scene with respect to custom shader execution.</summary>
public enum SceneTrustStatus
{
    /// <summary>Safe to render (built-in, static image/fill, audited built-in preset, or explicitly SHA-256 approved custom shader).</summary>
    Trusted,

    /// <summary>Scene declares a non-built-in custom GLSL shader whose SHA-256 has not been explicitly approved by the user.</summary>
    ApprovalRequired,
}

/// <summary>Diagnostic describing why a scene folder or asset could not be admitted.</summary>
/// <param name="Scope">Scope where the folder was found.</param>
/// <param name="SceneId">Folder name or scene id.</param>
/// <param name="Path">Relative or display path for diagnostics.</param>
/// <param name="Message">Human-readable validation problem.</param>
public sealed record SceneValidationProblem(SceneScope Scope, string SceneId, string Path, string Message);

/// <summary>One validated asset belonging to a discovered scene.</summary>
/// <param name="Role">The role of the asset.</param>
/// <param name="RelativePath">Relative path declared in <c>scene.json</c>.</param>
/// <param name="FullPath">Canonical full path on disk.</param>
/// <param name="ContentType">MIME type of the asset.</param>
/// <param name="Length">File size in bytes.</param>
/// <param name="Sha256">Lowercase hex SHA-256 digest of the raw (or sanitized SVG) bytes.</param>
public sealed record SceneAssetInfo(
    SceneAssetRole Role,
    string RelativePath,
    string FullPath,
    string ContentType,
    long Length,
    string Sha256);

/// <summary>A discovered, validated scene entry from any scope.</summary>
public sealed record SceneCatalogEntry(
    SceneRef Ref,
    SceneScope Scope,
    string Id,
    string? ScopeOwner,
    string FolderPath,
    string TrustedScopeRoot,
    bool IsEditable,
    bool IsInherited,
    SceneDescriptor Descriptor,
    SceneTrustStatus TrustStatus,
    string ContentStamp,
    string? CustomShaderSha256,
    IReadOnlyDictionary<SceneAssetRole, SceneAssetInfo> Assets,
    IReadOnlyList<string> Warnings);

/// <summary>Result of listing scenes for a workspace context.</summary>
public sealed record SceneCatalogListing(
    IReadOnlyList<SceneCatalogEntry> Scenes,
    IReadOnlyList<SceneValidationProblem> Problems);

/// <summary>Result of validating a single scene folder.</summary>
public sealed record SceneValidationResult(
    bool IsValid,
    SceneDescriptor? Descriptor,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    string? CustomShaderSha256,
    IReadOnlyDictionary<SceneAssetRole, SceneAssetInfo> Assets);

/// <summary>Context used to discover scenes visible to a given space and project.</summary>
public sealed record SceneDiscoveryContext(
    string? SpaceId = null,
    ProjectDescriptor? Project = null,
    SpaceFilter? SpaceFilter = null,
    string? UserProfileRoot = null,
    IReadOnlyDictionary<string, string>? ProjectIdsByPath = null);

/// <summary>
/// Discovers, validates, resolves, creates, edits, duplicates, deletes, and skill-exports session scenes across all
/// five scopes: Project (own + inherited monorepo ancestors), Space, Global, Skill, and Built-in.
/// </summary>
public sealed class SceneCatalog
{
    /// <summary>Maximum number of scenes admitted per individual scope root.</summary>
    public const int MaximumScenesPerScope = 128;

    /// <summary>Maximum total byte budget across all editable scenes in a single user/space/project scope root (64 MiB).</summary>
    public const long MaximumScopeBytes = 64L * 1024 * 1024;

    private const string SkillScenesSubfolder = "scenes";

    private readonly CatalogOptions _options;
    private readonly CodeAltaConfigStore? _configStore;
    private readonly SkillCatalog? _skillCatalog;
    private readonly SceneTrustStore _trustStore;
    private readonly string? _builtInScenesRoot;
    private readonly FilePathLocks _locks = new();

    /// <summary>Creates a scene catalog over the given profile options.</summary>
    /// <param name="options">Catalog root options.</param>
    /// <param name="configStore">Optional config store used for skill discovery.</param>
    /// <param name="skillCatalog">Optional skill catalog used to discover skill-bundled scenes.</param>
    /// <param name="trustStore">Optional trust store; defaults to <see cref="CatalogOptions.SceneTrustPath"/>.</param>
    /// <param name="builtInScenesRoot">Optional built-in scenes folder (Desktop passes <c>content/scenes</c>; TUI/CLI pass <see langword="null"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public SceneCatalog(
        CatalogOptions options,
        CodeAltaConfigStore? configStore = null,
        SkillCatalog? skillCatalog = null,
        SceneTrustStore? trustStore = null,
        string? builtInScenesRoot = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _configStore = configStore;
        _skillCatalog = skillCatalog;
        _trustStore = trustStore ?? new SceneTrustStore(options.SceneTrustPath);
        _builtInScenesRoot = string.IsNullOrWhiteSpace(builtInScenesRoot) ? null : Path.GetFullPath(builtInScenesRoot);
    }

    /// <summary>Gets the profile-local trust store for repository appearance and custom shader approvals.</summary>
    public SceneTrustStore TrustStore => _trustStore;

    /// <summary>Gets the built-in scenes root folder, or <see langword="null"/> on hosts without built-in scenes.</summary>
    public string? BuiltInScenesRoot => _builtInScenesRoot;

    /// <summary>Counts scene subdirectories containing a <c>scene.json</c> inside <paramref name="folder"/> without throwing on I/O errors.</summary>
    public static int CountScenesInFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        try
        {
            var count = 0;
            foreach (var dir in Directory.EnumerateDirectories(folder))
            {
                if (File.Exists(Path.Combine(dir, SceneDescriptor.FileName)))
                {
                    count++;
                    if (count >= MaximumScenesPerScope) break;
                }
            }

            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return 0;
        }
    }

    /// <summary>Lists all valid scenes and validation problems visible in <paramref name="context"/>.</summary>
    public async Task<SceneCatalogListing> ListAsync(SceneDiscoveryContext? context = null, CancellationToken cancellationToken = default)
    {
        context ??= new SceneDiscoveryContext();
        var scenes = new List<SceneCatalogEntry>();
        var problems = new List<SceneValidationProblem>();

        // 1. Project scope (own project first, then inherited monorepo ancestors nearest-first).
        if (context.Project is { } project && !string.IsNullOrWhiteSpace(project.ProjectPath))
        {
            var seenProjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var roots = ProjectResourceRoots.Of(project);
            var remainingProjectBudget = MaximumScenesPerScope;
            for (var index = 0; index < roots.Count && remainingProjectBudget > 0; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var projectRoot = roots[index];
                var scenesDir = Path.Combine(projectRoot, ".alta", "scenes");
                var inherited = index > 0;
                var ownerId = inherited && context.ProjectIdsByPath is not null
                    && context.ProjectIdsByPath.TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)), out var ancestorId)
                    ? ancestorId
                    : project.Id;
                var before = scenes.Count;
                ScanScopeRoot(
                    scenesDir,
                    trustedParent: projectRoot,
                    SceneScope.Project,
                    owner: ownerId,
                    isEditable: !inherited && !project.Archived,
                    isInherited: inherited,
                    scenes,
                    problems,
                    seenProjectIds,
                    maxCount: remainingProjectBudget);
                remainingProjectBudget = Math.Max(0, remainingProjectBudget - (scenes.Count - before));
            }
        }

        // 2. Space scope (~/.alta/spaces/<space-id>/scenes/).
        if (!string.IsNullOrWhiteSpace(context.SpaceId) && SpaceDescriptor.IsValidId(context.SpaceId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var spaceScenesDir = _options.SpaceScenesRoot(context.SpaceId);
            ScanScopeRoot(
                spaceScenesDir,
                trustedParent: _options.SpacesRoot,
                SceneScope.Space,
                owner: context.SpaceId,
                isEditable: !_options.ReadOnlyGlobalState,
                isInherited: false,
                scenes,
                problems);
        }

        // 3. Global scope (~/.alta/scenes/).
        if (!string.IsNullOrWhiteSpace(_options.GlobalRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanScopeRoot(
                _options.ScenesRoot,
                trustedParent: _options.GlobalRoot,
                SceneScope.Global,
                owner: null,
                isEditable: !_options.ReadOnlyGlobalState,
                isInherited: false,
                scenes,
                problems);
        }

        // 4. Skill-bundled scenes from enabled, valid, non-shadowed skills in this space/project.
        if (_skillCatalog is not null)
        {
            await DiscoverSkillScenesAsync(context, scenes, problems, cancellationToken).ConfigureAwait(false);
        }

        // 5. Built-in scenes (Desktop only).
        if (_builtInScenesRoot is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanScopeRoot(
                _builtInScenesRoot,
                trustedParent: _builtInScenesRoot,
                SceneScope.BuiltIn,
                owner: null,
                isEditable: false,
                isInherited: false,
                scenes,
                problems);
        }

        return new SceneCatalogListing(scenes, problems);
    }

    /// <summary>
    /// Resolves a qualified <see cref="SceneRef"/> or unqualified scene id within <paramref name="context"/>.
    /// Unqualified ids resolve in precedence order: Project → Space → Global → Skill → BuiltIn.
    /// </summary>
    public async Task<SceneCatalogEntry?> ResolveAsync(string? reference, SceneDiscoveryContext? context = null, CancellationToken cancellationToken = default)
    {
        if (!SceneRef.TryParse(reference, allowUnqualified: true, out var parsed)) return null;
        var listing = await ListAsync(context, cancellationToken).ConfigureAwait(false);
        return MatchReference(parsed, listing.Scenes, context?.Project?.Id);
    }

    /// <summary>Matches a parsed reference against an already-listed scene catalog.</summary>
    public static SceneCatalogEntry? MatchReference(SceneRef parsed, IReadOnlyList<SceneCatalogEntry> scenes, string? activeProjectId = null)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(scenes);

        if (!parsed.IsQualified)
        {
            // Strict precedence: Project -> Space -> Global -> Skill -> BuiltIn (ListAsync already emits in this order).
            return scenes.FirstOrDefault(entry => string.Equals(entry.Id, parsed.Id, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var entry in scenes)
        {
            if (entry.Scope != parsed.Scope) continue;
            if (!string.Equals(entry.Id, parsed.Id, StringComparison.OrdinalIgnoreCase)) continue;
            if (parsed.Scope == SceneScope.Project)
            {
                if (parsed.Owner is null || string.Equals(entry.ScopeOwner, parsed.Owner, StringComparison.OrdinalIgnoreCase)
                    || (activeProjectId is not null && string.Equals(parsed.Owner, activeProjectId, StringComparison.OrdinalIgnoreCase)))
                    return entry;
            }
            else if (parsed.Owner is null || string.Equals(entry.ScopeOwner, parsed.Owner, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>Validates a scene folder on disk against every schema, path, SVG, raster, and shader pre-check rule.</summary>
    public SceneValidationResult ValidateFolder(string folderPath, string trustedScopeRoot, bool requirePreview = false)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var assets = new Dictionary<SceneAssetRole, SceneAssetInfo>();

        try
        {
            LinkFreePath.Check(trustedScopeRoot, folderPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add(ex.Message);
            return new SceneValidationResult(false, null, errors, warnings, null, assets);
        }

        if (!Directory.Exists(folderPath))
        {
            errors.Add("Scene folder does not exist.");
            return new SceneValidationResult(false, null, errors, warnings, null, assets);
        }

        var descriptorPath = Path.Combine(folderPath, SceneDescriptor.FileName);
        try
        {
            LinkFreePath.Check(folderPath, descriptorPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add(ex.Message);
            return new SceneValidationResult(false, null, errors, warnings, null, assets);
        }

        if (!File.Exists(descriptorPath))
        {
            errors.Add($"Missing {SceneDescriptor.FileName}.");
            return new SceneValidationResult(false, null, errors, warnings, null, assets);
        }

        byte[] descriptorBytes;
        try
        {
            var info = new FileInfo(descriptorPath);
            if (info.Length > SceneDescriptor.MaximumDescriptorBytes)
            {
                errors.Add($"scene.json exceeds the {SceneDescriptor.MaximumDescriptorBytes / 1024} KiB limit.");
                return new SceneValidationResult(false, null, errors, warnings, null, assets);
            }

            descriptorBytes = File.ReadAllBytes(descriptorPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Could not read scene.json: {ex.Message}");
            return new SceneValidationResult(false, null, errors, warnings, null, assets);
        }

        if (!SceneDescriptor.TryParse(descriptorBytes, out var descriptor, out var parseErrors) || descriptor is null)
        {
            errors.AddRange(parseErrors);
            return new SceneValidationResult(false, null, errors, warnings, null, assets);
        }

        if (descriptor.Preview is { } previewRel)
        {
            ValidateAssetFile(folderPath, SceneAssetRole.Preview, previewRel, assets, errors);
        }
        else if (requirePreview)
        {
            errors.Add("Published/built-in scenes must include a preview thumbnail.");
        }
        else
        {
            warnings.Add("No preview thumbnail set yet; run 'alta scene capture' or 'alta scene asset set --role preview' to add one.");
        }

        if (descriptor.Image is { } image)
        {
            ValidateAssetFile(folderPath, SceneAssetRole.Image, image.Src, assets, errors);
        }

        string? customShaderSha = null;
        if (descriptor.Shader is { } shader)
        {
            if (shader.Mask is { } maskRel)
            {
                ValidateAssetFile(folderPath, SceneAssetRole.Mask, maskRel, assets, errors);
            }

            if (shader.IsCustom && shader.Src is { } shaderRel)
            {
                if (ValidateAssetFile(folderPath, SceneAssetRole.Shader, shaderRel, assets, errors)
                    && assets.TryGetValue(SceneAssetRole.Shader, out var shaderInfo))
                {
                    customShaderSha = shaderInfo.Sha256;
                }
            }
        }

        // Readability warnings (non-blocking).
        if (descriptor.Surface.TimelineOpacity is < 65)
            warnings.Add($"surface.timelineOpacity ({descriptor.Surface.TimelineOpacity}%) may reduce text contrast.");
        if (string.Equals(descriptor.Appearance.PreferredTheme, "light", StringComparison.Ordinal)
            && descriptor.Surface.TimelineOpacity is < 82)
            warnings.Add($"surface.timelineOpacity ({descriptor.Surface.TimelineOpacity}%) is below the recommended 82% floor for light themes.");

        return new SceneValidationResult(errors.Count == 0, descriptor, errors, warnings, customShaderSha, assets);
    }

    /// <summary>Creates a new staged scene folder in Global, Space, or Project scope, optionally cloning an existing scene.</summary>
    public async Task<SceneCatalogEntry> CreateAsync(
        SceneScope scope,
        string id,
        SceneDescriptor descriptor,
        string? spaceId = null,
        ProjectDescriptor? project = null,
        SceneCatalogEntry? cloneFrom = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var normalizedId = id?.Trim().ToLowerInvariant() ?? string.Empty;
        if (SceneRef.IdProblem(normalizedId) is { } idErr) throw new ArgumentException(idErr, nameof(id));

        var (scopeRoot, trustedParent, owner) = ResolveWritableScopeRoot(scope, spaceId, project);
        var folder = Path.Combine(scopeRoot, normalizedId);
        LinkFreePath.Check(trustedParent, folder);

        using var scopeLock = _locks.Acquire(scopeRoot);
        if (Directory.Exists(folder))
            throw new InvalidOperationException($"A scene named '{normalizedId}' already exists in {SceneRef.ScopeName(scope)} scope.");

        long incomingBytes = descriptor.ToUtf8Bytes().Length;
        if (cloneFrom is not null)
        {
            foreach (var asset in cloneFrom.Assets.Values) incomingBytes += asset.Length;
        }

        EnforceScopeQuotas(scopeRoot, incomingBytes: incomingBytes);

        Directory.CreateDirectory(folder);
        try
        {
            if (cloneFrom is not null)
            {
                foreach (var asset in cloneFrom.Assets.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dst = Path.Combine(folder, asset.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    LinkFreePath.Check(folder, dst);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    var bytes = await File.ReadAllBytesAsync(asset.FullPath, cancellationToken).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(dst, bytes, cancellationToken).ConfigureAwait(false);
                }
            }

            WriteDescriptorAtomic(folder, descriptor);
            var validation = ValidateFolder(folder, trustedParent);
            if (!validation.IsValid || validation.Descriptor is null)
                throw new InvalidDataException("Created scene failed validation: " + string.Join("; ", validation.Errors));

            return BuildEntry(scope, owner, normalizedId, folder, trustedParent, isEditable: true, isInherited: false, validation);
        }
        catch
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch { /* best-effort cleanup */ }
            throw;
        }
    }

    /// <summary>Atomically updates <c>scene.json</c> for an editable scene after validating the updated folder.</summary>
    public SceneCatalogEntry UpdateDescriptor(SceneCatalogEntry entry, SceneDescriptor updated)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(updated);
        if (!entry.IsEditable) throw new InvalidOperationException($"Scene '{entry.Ref}' is read-only and cannot be modified.");

        LinkFreePath.Check(entry.TrustedScopeRoot, entry.FolderPath);
        var scopeRoot = Path.GetDirectoryName(entry.FolderPath)!;
        using var scopeLock = _locks.Acquire(scopeRoot);
        var descriptorPath = Path.Combine(entry.FolderPath, SceneDescriptor.FileName);
        var backup = File.Exists(descriptorPath) ? File.ReadAllBytes(descriptorPath) : null;
        try
        {
            var nextBytes = updated.ToUtf8Bytes();
            var delta = Math.Max(0L, nextBytes.Length - (backup?.Length ?? 0L));
            EnforceScopeQuotas(scopeRoot, delta, countNewScene: false);
            WriteDescriptorAtomic(entry.FolderPath, updated);
            var validation = ValidateFolder(entry.FolderPath, entry.TrustedScopeRoot);
            if (!validation.IsValid || validation.Descriptor is null)
            {
                if (backup is not null) WriteBytesAtomic(descriptorPath, backup);
                throw new InvalidDataException("Updated scene descriptor is invalid: " + string.Join("; ", validation.Errors));
            }

            return BuildEntry(entry.Scope, entry.ScopeOwner, entry.Id, entry.FolderPath, entry.TrustedScopeRoot, true, false, validation);
        }
        catch
        {
            if (backup is not null)
            {
                try { WriteBytesAtomic(descriptorPath, backup); } catch { /* best-effort restore */ }
            }

            throw;
        }
    }

    /// <summary>
    /// Validates and atomically ingests an asset file into an editable scene folder, updating <c>scene.json</c>
    /// to reference it. Enforces byte, pixel, SVG allowlist, and GLSL pre-check rules before touching disk.
    /// </summary>
    public async Task<SceneCatalogEntry> SetAssetAsync(
        SceneCatalogEntry entry,
        SceneAssetRole role,
        string relativeFileName,
        byte[] bytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(bytes);
        if (!entry.IsEditable) throw new InvalidOperationException($"Scene '{entry.Ref}' is read-only.");
        if (!SceneDescriptor.IsSafeRelativePath(relativeFileName, out var relPath))
            throw new ArgumentException($"'{relativeFileName}' is not a safe relative asset path.", nameof(relativeFileName));

        var ext = Path.GetExtension(relPath);
        if (!SceneRasterInspector.IsAllowedExtension(role, ext))
            throw new ArgumentException($"Extension '{ext}' is not allowed for {role.ToString().ToLowerInvariant()} assets.", nameof(relativeFileName));

        byte[] bytesToWrite;
        if (role == SceneAssetRole.Shader)
        {
            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            if (!SceneShaderPrecheck.TryValidate(text, out var shaderErrors))
                throw new InvalidDataException("Shader validation failed: " + string.Join("; ", shaderErrors));
            bytesToWrite = bytes;
        }
        else if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase))
        {
            if (!SceneSvgSanitizer.TrySanitize(bytes, out var cleanSvg, out var svgErr) || cleanSvg is null)
                throw new InvalidDataException($"SVG validation failed: {svgErr}");
            bytesToWrite = cleanSvg;
        }
        else
        {
            if (!SceneRasterInspector.TryInspect(bytes, ext, role, out _, out _, out _, out var imgErr))
                throw new InvalidDataException($"Image validation failed: {imgErr}");
            bytesToWrite = bytes;
        }

        var scopeRoot = Path.GetDirectoryName(entry.FolderPath)!;
        LinkFreePath.Check(entry.TrustedScopeRoot, entry.FolderPath);
        var targetPath = Path.Combine(entry.FolderPath, relPath.Replace('/', Path.DirectorySeparatorChar));
        LinkFreePath.Check(entry.FolderPath, targetPath);

        using var scopeLock = _locks.Acquire(scopeRoot);
        cancellationToken.ThrowIfCancellationRequested();

        // Re-read the latest descriptor under the lock so concurrent edits/captures never clobber newer changes.
        var descriptorPath = Path.Combine(entry.FolderPath, SceneDescriptor.FileName);
        var descriptorBackup = File.Exists(descriptorPath) ? await File.ReadAllBytesAsync(descriptorPath, cancellationToken).ConfigureAwait(false) : null;
        var baseDescriptor = entry.Descriptor;
        if (descriptorBackup is not null && SceneDescriptor.TryParse(descriptorBackup, out var latestDescriptor, out _) && latestDescriptor is not null)
        {
            baseDescriptor = latestDescriptor;
        }

        var hadPreviousTarget = File.Exists(targetPath);
        var targetBackup = hadPreviousTarget ? await File.ReadAllBytesAsync(targetPath, cancellationToken).ConfigureAwait(false) : null;
        var byteDelta = Math.Max(0L, bytesToWrite.Length - (targetBackup?.Length ?? 0L));
        EnforceScopeQuotas(scopeRoot, byteDelta, countNewScene: false);

        var updatedDescriptor = role switch
        {
            SceneAssetRole.Preview => baseDescriptor with { Preview = relPath },
            SceneAssetRole.Image => baseDescriptor with
            {
                Image = baseDescriptor.Image is { } img ? img with { Src = relPath } : new SceneImageLayer(relPath),
            },
            SceneAssetRole.Mask => baseDescriptor with
            {
                Shader = baseDescriptor.Shader is { } sh ? sh with { Mask = relPath } : new SceneShaderLayer("glow-mask", Mask: relPath),
            },
            SceneAssetRole.Shader => baseDescriptor with
            {
                Shader = baseDescriptor.Shader is { } sh
                    ? sh with { Preset = SceneShaderPresets.Custom, Src = relPath }
                    : new SceneShaderLayer(SceneShaderPresets.Custom, Mode: "composite", Src: relPath),
            },
            _ => baseDescriptor,
        };

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            WriteBytesAtomic(targetPath, bytesToWrite);
            WriteDescriptorAtomic(entry.FolderPath, updatedDescriptor);
            var validation = ValidateFolder(entry.FolderPath, entry.TrustedScopeRoot);
            if (!validation.IsValid || validation.Descriptor is null)
                throw new InvalidDataException("Scene failed validation after asset update: " + string.Join("; ", validation.Errors));

            return BuildEntry(entry.Scope, entry.ScopeOwner, entry.Id, entry.FolderPath, entry.TrustedScopeRoot, true, false, validation);
        }
        catch
        {
            try
            {
                if (descriptorBackup is not null) WriteBytesAtomic(descriptorPath, descriptorBackup);
                if (hadPreviousTarget && targetBackup is not null) WriteBytesAtomic(targetPath, targetBackup);
                else if (!hadPreviousTarget && File.Exists(targetPath)) File.Delete(targetPath);
            }
            catch
            {
                // Best-effort rollback of failed staged update.
            }

            throw;
        }
    }

    /// <summary>Deletes an editable scene folder after verifying link-free containment.</summary>
    public void Delete(SceneCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.IsEditable) throw new InvalidOperationException($"Scene '{entry.Ref}' is read-only and cannot be deleted.");
        LinkFreePath.Check(entry.TrustedScopeRoot, entry.FolderPath);
        var scopeRoot = Path.GetDirectoryName(entry.FolderPath)!;
        using var scopeLock = _locks.Acquire(scopeRoot);
        if (Directory.Exists(entry.FolderPath)) Directory.Delete(entry.FolderPath, recursive: true);
    }

    /// <summary>Duplicates any readable scene (built-in, skill, or user) into an editable target scope.</summary>
    public Task<SceneCatalogEntry> DuplicateAsync(
        SceneCatalogEntry source,
        SceneScope targetScope,
        string targetId,
        string? targetSpaceId = null,
        ProjectDescriptor? targetProject = null,
        string? newName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var descriptor = string.IsNullOrWhiteSpace(newName) ? source.Descriptor : source.Descriptor with { Name = newName.Trim() };
        return CreateAsync(targetScope, targetId, descriptor, targetSpaceId, targetProject, cloneFrom: source, cancellationToken);
    }

    /// <summary>
    /// Exports a scene into <c>&lt;skillsRoot&gt;/&lt;skillName&gt;/scenes/&lt;id&gt;/</c> for sharing via CodeAlta skills.
    /// Generates a starter <c>SKILL.md</c> only when none exists; never overwrites an existing authored <c>SKILL.md</c>.
    /// </summary>
    public async Task<(string SkillFolder, string SceneFolder, bool CreatedSkillDoc)> ExportToSkillAsync(
        SceneCatalogEntry source,
        string skillsRoot,
        string skillName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsRoot);
        if (!IsValidSkillExportName(skillName))
            throw new ArgumentException($"'{skillName}' is not a valid CodeAlta skill name (1-64 lowercase letters, digits, or single hyphens).", nameof(skillName));

        var skillDir = Path.Combine(Path.GetFullPath(skillsRoot), skillName);
        var sceneDir = Path.Combine(skillDir, SkillScenesSubfolder, source.Id);
        LinkFreePath.Check(skillsRoot, sceneDir);

        using var pathLock = _locks.Acquire(skillDir);
        Directory.CreateDirectory(sceneDir);
        foreach (var asset in source.Assets.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dst = Path.Combine(sceneDir, asset.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            LinkFreePath.Check(sceneDir, dst);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            var bytes = await File.ReadAllBytesAsync(asset.FullPath, cancellationToken).ConfigureAwait(false);
            WriteBytesAtomic(dst, bytes);
        }

        WriteDescriptorAtomic(sceneDir, source.Descriptor);

        var skillMdPath = Path.Combine(skillDir, "SKILL.md");
        var createdDoc = false;
        if (!File.Exists(skillMdPath))
        {
            LinkFreePath.Check(skillDir, skillMdPath);
            var safeDescription = $"Session scene pack containing {source.Descriptor.Name}.".Replace("'", "''", StringComparison.Ordinal);
            var doc = $"""
                ---
                name: {skillName}
                description: '{safeDescription}'
                ---

                # {skillName}

                This CodeAlta skill bundles session scenes under `scenes/`.

                ## Included scenes

                - `{source.Id}` — **{source.Descriptor.Name}** (`skill:{skillName}/{source.Id}`){(source.Descriptor.Description is { } d ? $": {d}" : "")}

                Select any bundled scene from **Settings > Appearance > Scene** (under **Skills**) or apply it with `alta scene preview skill:{skillName}/{source.Id}`.
                """;
            WriteBytesAtomic(skillMdPath, Encoding.UTF8.GetBytes(doc + "\n"));
            createdDoc = true;
        }

        return (skillDir, sceneDir, createdDoc);
    }

    /// <summary>
    /// Preserves user-authored scenes of a deleted space by moving them into Global scope
    /// (<c>~/.alta/scenes/&lt;spaceId&gt;-&lt;sceneId&gt;/</c>), or deletes them when <paramref name="deleteScenes"/> is true.
    /// </summary>
    public IReadOnlyList<string> HandleSpaceDeletion(string spaceId, bool deleteScenes = false)
    {
        var preserved = new List<string>();
        if (!SpaceDescriptor.IsValidId(spaceId) || string.IsNullOrWhiteSpace(_options.GlobalRoot)) return preserved;
        var spaceScenesDir = _options.SpaceScenesRoot(spaceId);
        if (!Directory.Exists(spaceScenesDir)) return preserved;
        LinkFreePath.Check(_options.SpacesRoot, spaceScenesDir);

        if (deleteScenes)
        {
            Directory.Delete(spaceScenesDir, recursive: true);
            TryRemoveEmptyDirectory(Path.GetDirectoryName(spaceScenesDir)!);
            return preserved;
        }

        Directory.CreateDirectory(_options.ScenesRoot);
        foreach (var child in Directory.EnumerateDirectories(spaceScenesDir))
        {
            var id = Path.GetFileName(child);
            if (!SceneRef.IsValidId(id)) continue;
            var baseTarget = $"{spaceId}-{id}";
            if (baseTarget.Length > SceneRef.MaximumIdLength) baseTarget = baseTarget[..SceneRef.MaximumIdLength].TrimEnd('-');
            if (!SceneRef.IsValidId(baseTarget)) baseTarget = id;

            var candidate = baseTarget;
            for (var n = 2; Directory.Exists(Path.Combine(_options.ScenesRoot, candidate)) && n <= 99; n++)
            {
                var suffix = $"-{n}";
                var prefix = baseTarget.Length + suffix.Length <= SceneRef.MaximumIdLength
                    ? baseTarget
                    : baseTarget[..(SceneRef.MaximumIdLength - suffix.Length)].TrimEnd('-');
                candidate = prefix + suffix;
            }

            var destination = Path.Combine(_options.ScenesRoot, candidate);
            if (Directory.Exists(destination)) continue;
            LinkFreePath.Check(_options.GlobalRoot, destination);
            Directory.Move(child, destination);
            preserved.Add(SceneRef.Global(candidate).Canonical);
        }

        TryRemoveEmptyDirectory(spaceScenesDir);
        TryRemoveEmptyDirectory(Path.GetDirectoryName(spaceScenesDir)!);
        return preserved;
    }

    /// <summary>Counts how many scene folders currently exist in a space.</summary>
    public int CountSpaceScenes(string spaceId)
    {
        if (!SpaceDescriptor.IsValidId(spaceId) || string.IsNullOrWhiteSpace(_options.GlobalRoot)) return 0;
        var dir = _options.SpaceScenesRoot(spaceId);
        if (!Directory.Exists(dir)) return 0;
        try
        {
            LinkFreePath.Check(_options.SpacesRoot, dir);
            return Directory.EnumerateDirectories(dir).Count(static d => SceneRef.IsValidId(Path.GetFileName(d)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private async Task DiscoverSkillScenesAsync(
        SceneDiscoveryContext context,
        List<SceneCatalogEntry> scenes,
        List<SceneValidationProblem> problems,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SkillDescriptor> skills;
        try
        {
            var query = SkillCatalogQuery.ForProject(
                _configStore,
                _options.GlobalRoot,
                context.UserProfileRoot,
                context.Project,
                otherProjectRoots: null,
                context.SpaceFilter);
            skills = await _skillCatalog!.ListAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return;
        }

        var remainingSkillBudget = MaximumScenesPerScope;
        foreach (var skill in skills)
        {
            if (remainingSkillBudget <= 0) break;
            cancellationToken.ThrowIfCancellationRequested();
            if (!skill.IsValid || !skill.IsEnabled || skill.IsShadowed || skill.IsOutsideSpace) continue;
            if (string.IsNullOrWhiteSpace(skill.SkillRootPath)) continue;
            var skillScenesDir = Path.Combine(skill.SkillRootPath, SkillScenesSubfolder);
            if (!Directory.Exists(skillScenesDir)) continue;
            if (!SceneRef.IsValidOwner(skill.Name)) continue;

            var before = scenes.Count;
            ScanScopeRoot(
                skillScenesDir,
                trustedParent: skill.SkillRootPath,
                SceneScope.Skill,
                owner: skill.Name,
                isEditable: false,
                isInherited: false,
                scenes,
                problems,
                maxCount: remainingSkillBudget);
            remainingSkillBudget = Math.Max(0, remainingSkillBudget - (scenes.Count - before));
        }
    }

    private static bool IsValidSkillExportName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64) return false;
        if (name.StartsWith('-') || name.EndsWith('-') || name.Contains("--", StringComparison.Ordinal)) return false;
        foreach (var c in name)
        {
            if (!(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')) return false;
        }

        return true;
    }

    private void ScanScopeRoot(
        string scenesRoot,
        string trustedParent,
        SceneScope scope,
        string? owner,
        bool isEditable,
        bool isInherited,
        List<SceneCatalogEntry> scenes,
        List<SceneValidationProblem> problems,
        HashSet<string>? deduplicateIds = null,
        int maxCount = MaximumScenesPerScope)
    {
        if (!Directory.Exists(scenesRoot)) return;
        try
        {
            LinkFreePath.Check(trustedParent, scenesRoot);
        }
        catch (UnauthorizedAccessException ex)
        {
            problems.Add(new SceneValidationProblem(scope, string.Empty, scenesRoot, ex.Message));
            return;
        }

        string[] dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(scenesRoot)
                .OrderBy(static p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add(new SceneValidationProblem(scope, string.Empty, scenesRoot, ex.Message));
            return;
        }

        var countInScope = 0;
        foreach (var dir in dirs)
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith('.')) continue;

            if (countInScope >= maxCount)
            {
                problems.Add(new SceneValidationProblem(scope, name, name, $"More than {maxCount} scenes in this scope; remaining folders skipped."));
                break;
            }

            var normalizedId = name.ToLowerInvariant();
            if (SceneRef.IdProblem(normalizedId) is { } idProblem)
            {
                problems.Add(new SceneValidationProblem(scope, name, name, idProblem));
                continue;
            }

            if (deduplicateIds is not null && !deduplicateIds.Add(normalizedId)) continue;

            var validation = ValidateFolder(dir, trustedParent, requirePreview: scope == SceneScope.BuiltIn);
            if (!validation.IsValid || validation.Descriptor is null)
            {
                problems.Add(new SceneValidationProblem(scope, normalizedId, name, string.Join("; ", validation.Errors)));
                continue;
            }

            scenes.Add(BuildEntry(scope, owner, normalizedId, dir, trustedParent, isEditable, isInherited, validation));
            countInScope++;
        }
    }

    private SceneCatalogEntry BuildEntry(
        SceneScope scope,
        string? owner,
        string id,
        string folderPath,
        string trustedScopeRoot,
        bool isEditable,
        bool isInherited,
        SceneValidationResult validation)
    {
        var sceneRef = scope switch
        {
            SceneScope.BuiltIn => SceneRef.BuiltIn(id),
            SceneScope.Global => SceneRef.Global(id),
            SceneScope.Space => SceneRef.Space(owner!, id),
            SceneScope.Project => SceneRef.Project(id, owner),
            SceneScope.Skill => SceneRef.Skill(owner!, id),
            _ => throw new ArgumentOutOfRangeException(nameof(scope)),
        };

        var trust = SceneTrustStatus.Trusted;
        if (scope != SceneScope.BuiltIn
            && validation.Descriptor!.Shader is { IsCustom: true }
            && validation.Assets.TryGetValue(SceneAssetRole.Shader, out var shaderAsset))
        {
            trust = _trustStore.IsShaderApproved(sceneRef.Canonical, shaderAsset.FullPath, shaderAsset.Sha256)
                ? SceneTrustStatus.Trusted
                : SceneTrustStatus.ApprovalRequired;
        }

        var stamp = ComputeContentStamp(validation.Descriptor!, validation.Assets);
        return new SceneCatalogEntry(
            sceneRef,
            scope,
            id,
            owner,
            Path.GetFullPath(folderPath),
            Path.GetFullPath(trustedScopeRoot),
            isEditable,
            isInherited,
            validation.Descriptor!,
            trust,
            stamp,
            validation.CustomShaderSha256,
            validation.Assets,
            validation.Warnings);
    }

    private static bool ValidateAssetFile(
        string folderPath,
        SceneAssetRole role,
        string relativePath,
        Dictionary<SceneAssetRole, SceneAssetInfo> assets,
        List<string> errors)
    {
        var ext = Path.GetExtension(relativePath);
        if (!SceneRasterInspector.IsAllowedExtension(role, ext))
        {
            errors.Add($"{role} asset '{relativePath}' uses unsupported extension '{ext}'.");
            return false;
        }

        var fullPath = Path.Combine(folderPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            LinkFreePath.Check(folderPath, fullPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add($"{role} asset '{relativePath}': {ex.Message}");
            return false;
        }

        if (!File.Exists(fullPath))
        {
            errors.Add($"Missing {role.ToString().ToLowerInvariant()} asset '{relativePath}'.");
            return false;
        }

        var maxBytes = SceneRasterInspector.MaxBytesFor(role);
        byte[] bytes;
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > maxBytes)
            {
                errors.Add($"{role} asset '{relativePath}' exceeds {maxBytes / 1024} KiB limit.");
                return false;
            }

            bytes = File.ReadAllBytes(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Could not read {role.ToString().ToLowerInvariant()} asset '{relativePath}': {ex.Message}");
            return false;
        }

        string contentType;
        string sha;
        if (role == SceneAssetRole.Shader)
        {
            string text;
            try
            {
                text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                errors.Add($"Shader '{relativePath}' is not valid UTF-8.");
                return false;
            }

            if (!SceneShaderPrecheck.TryValidate(text, out var shaderErrors))
            {
                errors.AddRange(shaderErrors.Select(err => $"Shader '{relativePath}': {err}"));
                return false;
            }

            contentType = "text/plain; charset=utf-8";
            sha = SceneShaderPrecheck.ComputeSha256(text);
        }
        else if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase))
        {
            if (!SceneSvgSanitizer.TrySanitize(bytes, out var sanitized, out var svgErr) || sanitized is null)
            {
                errors.Add($"{role} SVG '{relativePath}': {svgErr}");
                return false;
            }

            contentType = "image/svg+xml; charset=utf-8";
            sha = Convert.ToHexStringLower(SHA256.HashData(sanitized));
        }
        else
        {
            if (!SceneRasterInspector.TryInspect(bytes, ext, role, out contentType, out _, out _, out var imgErr))
            {
                errors.Add($"{role} image '{relativePath}': {imgErr}");
                return false;
            }

            sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        assets[role] = new SceneAssetInfo(role, relativePath, Path.GetFullPath(fullPath), contentType, bytes.LongLength, sha);
        return true;
    }

    private (string ScopeRoot, string TrustedParent, string? Owner) ResolveWritableScopeRoot(
        SceneScope scope,
        string? spaceId,
        ProjectDescriptor? project)
    {
        switch (scope)
        {
            case SceneScope.Global:
                if (_options.ReadOnlyGlobalState) throw new InvalidOperationException("Global profile storage is read-only.");
                if (string.IsNullOrWhiteSpace(_options.GlobalRoot)) throw new InvalidOperationException("Global root is unavailable.");
                return (_options.ScenesRoot, _options.GlobalRoot, null);

            case SceneScope.Space:
                if (_options.ReadOnlyGlobalState) throw new InvalidOperationException("Global profile storage is read-only.");
                if (string.IsNullOrWhiteSpace(spaceId) || !SpaceDescriptor.IsValidId(spaceId))
                    throw new ArgumentException("A valid space id is required for space-scoped scenes.", nameof(spaceId));
                return (_options.SpaceScenesRoot(spaceId), _options.SpacesRoot, spaceId);

            case SceneScope.Project:
                if (project is null || string.IsNullOrWhiteSpace(project.ProjectPath))
                    throw new ArgumentException("A project is required for project-scoped scenes.", nameof(project));
                if (project.Archived)
                    throw new InvalidOperationException($"Project '{project.DisplayName}' is archived and read-only.");
                return (Path.Combine(project.ProjectPath, ".alta", "scenes"), project.ProjectPath, project.Id);

            default:
                throw new InvalidOperationException($"Scope '{SceneRef.ScopeName(scope)}' is read-only.");
        }
    }

    private static void EnforceScopeQuotas(string scopeRoot, long incomingBytes, bool countNewScene = true)
    {
        if (!Directory.Exists(scopeRoot)) return;
        var dirs = Directory.EnumerateDirectories(scopeRoot).Count(static d => !Path.GetFileName(d).StartsWith('.'));
        if (countNewScene && dirs >= MaximumScenesPerScope)
            throw new InvalidOperationException($"This scope already contains the maximum of {MaximumScenesPerScope} scenes.");

        long total = incomingBytes;
        foreach (var file in Directory.EnumerateFiles(scopeRoot, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
                if (total > MaximumScopeBytes)
                    throw new InvalidOperationException($"Scene storage for this scope would exceed the {MaximumScopeBytes / (1024 * 1024)} MiB limit.");
            }
            catch (IOException)
            {
            }
        }
    }

    private static void WriteDescriptorAtomic(string folder, SceneDescriptor descriptor)
        => WriteBytesAtomic(Path.Combine(folder, SceneDescriptor.FileName), descriptor.ToUtf8Bytes());

    private static void WriteBytesAtomic(string targetPath, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        var name = Path.GetFileName(targetPath);
        var staging = Path.Combine(dir, $".{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(staging, bytes);
            StagedFileReplacement.MoveOver(staging, targetPath);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private static string ComputeContentStamp(SceneDescriptor descriptor, IReadOnlyDictionary<SceneAssetRole, SceneAssetInfo> assets)
    {
        var sb = new StringBuilder();
        sb.Append(Convert.ToHexStringLower(SHA256.HashData(descriptor.ToUtf8Bytes())));
        foreach (var role in assets.Keys.OrderBy(static r => r))
        {
            sb.Append('|').Append((int)role).Append(':').Append(assets[role].Sha256);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    private static void TryRemoveEmptyDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
