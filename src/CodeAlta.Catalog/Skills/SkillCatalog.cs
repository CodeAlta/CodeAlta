using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using System.Text.Unicode;
using CodeAlta.Core.IO;
using SharpYaml;
using XenoAtom.Glob.Git;
using XenoAtom.Glob.IO;
using XenoAtom.Glob.Ignore;

namespace CodeAlta.Catalog.Skills;

/// <summary>
/// Discovers and reads skills stored on disk.
/// </summary>
public sealed class SkillCatalog
{
    /// <summary>Profile roots kept private even when a caller supplies its own skill folders.</summary>
    public IReadOnlyList<string> ProfileRoots { get; init; } = [];

    private PrivatePluginPaths PrivatePaths(SkillCatalogQuery query)
        => new([.. ProfileRoots, query.Discovery.UserCodeAltaRoot,
            query.Discovery.UserProfileRoot is { Length: > 0 } home ? Path.Combine(home, ".alta") : null]);

    private static readonly IgnoreRuleSet FixedExclusionRules = IgnoreRuleSet.ParseGitIgnore(
        """
        .git/
        .hg/
        .svn/
        .jj/
        .sl/
        .trash/
        .staging/
        """);

    // Claude Code reserves `~/.claude/skills/synced/` as its multi-account claude.ai synced-skills cache
    // (excluded by Claude Code's own user-skills scanner). Anchored to the walk root when outside a git repo;
    // `IsIgnoredClaudeInternalSkill` enforces the same exclusion (plus dot-folders under Claude roots) relative to
    // `root.RootPath` regardless of whether the root sits inside a git repository.
    private static readonly IgnoreRuleSet ClaudeUserSyncedExclusionRules = IgnoreRuleSet.ParseGitIgnore(
        """
        /synced/
        """);

    // The fields of the Agent Skills format, then what skill tools such as `npx skills`, GitHub Copilot and Claude Code
    // write beside them. Those are accepted in every folder.
    private static readonly FrozenSet<string> AllowedTopLevelFields = new[]
    {
        "name",
        "description",
        "license",
        "compatibility",
        "metadata",
        "allowed-tools",
        "disallowed-tools",
        "argument-hint",
        "arguments",
        "when_to_use",
        "user-invocable",
        "disable-model-invocation",
        "context",
        "agent",
        "background",
        "model",
        "tier",
        "effort",
        "reasoning-effort",
        "reasoning_effort",
        "hooks",
        "paths",
        "shell",
        "triggers",
        "version",
    }.ToFrozenSet(StringComparer.Ordinal);

    // Beyond this number of roots the cache starts again empty, so that roots no longer asked about do not stay forever.
    private const int MaxCachedRoots = 256;

    private readonly FileTreeWalker _walker = new();
    private readonly IReadOnlyList<ISkillRootProvider> _rootProviders;

    // What was read and parsed of each SKILL.md, per root: replaced as a whole after each scan of the root.
    private readonly ConcurrentDictionary<SkillRootRegistration, IReadOnlyDictionary<string, CachedSkillFile>> _parsedSkillFiles = new();
    private long _skillFileReadCount;

    // How long before a walk what it read must have last changed for the walk to be taken again: a change made while the
    // walk ran, or within the precision of the file times, could be missing from it.
    private static readonly TimeSpan RootWalkSettleTime = TimeSpan.FromSeconds(5);

    // What the last walk of each root found, with what it read to find it.
    private readonly ConcurrentDictionary<(string RootPath, SkillSourceKind SourceKind), RootWalk> _rootWalks = new();
    private long _rootWalkCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="SkillCatalog"/> class.
    /// </summary>
    /// <param name="rootProviders">Optional root providers. Built-in providers are used when omitted.</param>
    public SkillCatalog(IReadOnlyList<ISkillRootProvider>? rootProviders = null)
    {
        _rootProviders = rootProviders is { Count: > 0 }
            ? rootProviders
            : [new ProjectCodeAltaSkillRootProvider(), new ProjectCommonSkillRootProvider(), new ProjectClaudeSkillRootProvider(), new ProjectCopilotSkillRootProvider(), new UserCodeAltaSkillRootProvider(), new UserCommonSkillRootProvider(), new UserClaudeSkillRootProvider(), new UserCopilotSkillRootProvider(), new BuiltInCodeAltaSkillRootProvider()];
    }

    /// <summary>
    /// Lists discovered skills under the provided root directories using the legacy metadata shape.
    /// </summary>
    /// <param name="roots">Root directories that contain skill folders (each with a <c>SKILL.md</c> file).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Discovered visible skills.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="roots"/> is <see langword="null"/>.</exception>
    public async Task<IReadOnlyList<SkillInfo>> ListAsync(
        IReadOnlyList<string> roots,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var descriptors = await ListAsync(
                CreateLegacyQuery(roots, includeShadowed: false, includeInvalid: false),
                cancellationToken)
            .ConfigureAwait(false);

        return descriptors
            .Select(static descriptor => new SkillInfo
            {
                Name = descriptor.Name,
                Title = descriptor.Title,
                Description = descriptor.Description,
                Path = descriptor.SkillRootPath,
            })
            .ToArray();
    }

    /// <summary>
    /// Lists discovered skills with metadata, provenance, and diagnostics.
    /// </summary>
    /// <param name="query">Discovery query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Discovered skill descriptors.</returns>
    public async Task<IReadOnlyList<SkillDescriptor>> ListAsync(
        SkillCatalogQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var roots = await ResolveRootsAsync(query.Discovery, cancellationToken).ConfigureAwait(false);
        var paths = PrivatePaths(query);
        var discovered = new List<SkillDescriptor>();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (query.Scopes is { } scopes && !scopes.Contains(root.Scope))
            {
                continue;
            }

            if (!paths.Allows(root.RootPath)) continue;
            discovered.AddRange(await ScanRootAsync(root, paths, cancellationToken).ConfigureAwait(false));
        }

        var annotated = ApplyEnablement(ApplyShadowing(discovered), query);
        return ApplyQuery(annotated, query);
    }

    /// <summary>
    /// Validates skills for the provided query and returns their descriptors and diagnostics.
    /// </summary>
    /// <param name="query">Discovery query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Validated descriptors.</returns>
    public Task<IReadOnlyList<SkillDescriptor>> ValidateAsync(
        SkillCatalogQuery query,
        CancellationToken cancellationToken = default)
        => ListAsync(query, cancellationToken);

    /// <summary>
    /// Reads the <c>SKILL.md</c> contents for a discovered skill using the legacy roots overload.
    /// </summary>
    /// <param name="roots">Roots used for discovery.</param>
    /// <param name="skillName">Skill name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The skill document when found; otherwise <see langword="null"/>.</returns>
    public Task<SkillDocument?> GetAsync(
        IReadOnlyList<string> roots,
        string skillName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        return GetAsync(
            CreateLegacyQuery(roots, includeShadowed: true, includeInvalid: true) with { SkillName = skillName },
            skillName,
            cancellationToken);
    }

    /// <summary>
    /// Reads the <c>SKILL.md</c> contents for a discovered skill.
    /// </summary>
    /// <param name="query">Discovery query.</param>
    /// <param name="skillName">Skill name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The skill document when found; otherwise <see langword="null"/>.</returns>
    public async Task<SkillDocument?> GetAsync(
        SkillCatalogQuery query,
        string skillName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(skillName))
        {
            throw new ArgumentException("Skill name is required.", nameof(skillName));
        }

        var descriptor = await ResolveDescriptorAsync(query, skillName, cancellationToken).ConfigureAwait(false);
        if (descriptor is null)
        {
            return null;
        }

        return PrivatePaths(query).Allows(descriptor.SkillFilePath)
            ? await LoadDocumentAsync(descriptor, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// Safely resolves and reads a resource file under a discovered skill root.
    /// </summary>
    /// <param name="query">Discovery query.</param>
    /// <param name="skillName">Skill name.</param>
    /// <param name="relativePath">Relative resource path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The resolved resource.</returns>
    public async Task<SkillResource> ReadResourceAsync(
        SkillCatalogQuery query,
        string skillName,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(skillName))
        {
            throw new ArgumentException("Skill name is required.", nameof(skillName));
        }

        var descriptor = await ResolveDescriptorAsync(query, skillName, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Skill '{skillName}' was not found.");
        var resolvedPath = ResolveResourcePath(descriptor.SkillRootPath, relativePath);
        if (!PrivatePaths(query).Allows(resolvedPath) || !File.Exists(resolvedPath))
        {
            throw new FileNotFoundException("Skill resource was not found.", resolvedPath);
        }

        return new SkillResource
        {
            Descriptor = descriptor,
            RelativePath = NormalizeRelativePath(relativePath),
            FullPath = resolvedPath,
            Content = await File.ReadAllBytesAsync(resolvedPath, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// Lists non-ignored resource files under a discovered skill root.
    /// </summary>
    /// <param name="descriptor">Skill descriptor whose root should be scanned.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Relative file paths under the skill root, excluding <c>SKILL.md</c>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="descriptor"/> is <see langword="null"/>.</exception>
    public IReadOnlyList<string> ListFiles(
        SkillDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return EnumerateSkillFiles(descriptor.SkillRootPath, new PrivatePluginPaths(ProfileRoots), maxCount: 256, cancellationToken);
    }

    /// <summary>
    /// Reads a resource file under a discovered skill directory.
    /// </summary>
    /// <param name="roots">Roots used for discovery.</param>
    /// <param name="skillName">Skill name.</param>
    /// <param name="relativePath">Relative path under the skill directory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>File bytes.</returns>
    public async Task<byte[]> GetResourceAsync(
        IReadOnlyList<string> roots,
        string skillName,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var resource = await ReadResourceAsync(
                CreateLegacyQuery(roots, includeShadowed: true, includeInvalid: true),
                skillName,
                relativePath,
                cancellationToken)
            .ConfigureAwait(false);
        return resource.Content;
    }

    /// <summary>
    /// Activates a skill and produces the canonical payload described by the skills spec.
    /// </summary>
    /// <param name="query">Discovery query.</param>
    /// <param name="skillName">Skill name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The activation payload when found; otherwise <see langword="null"/>.</returns>
    public async Task<SkillActivation?> ActivateAsync(
        SkillCatalogQuery query,
        string skillName,
        CancellationToken cancellationToken = default)
    {
        var document = await GetAsync(query, skillName, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        if (!document.Descriptor.IsEnabled || (query.ModelVisibleOnly && !document.Descriptor.IsModelVisible))
        {
            return null;
        }

        var files = EnumerateSkillFiles(document.Descriptor.SkillRootPath, PrivatePaths(query), maxCount: 64, cancellationToken);
        var baseDirectoryUri = new Uri(AppendDirectorySeparator(document.Descriptor.SkillRootPath)).AbsoluteUri;
        var projectDirectory = !string.IsNullOrWhiteSpace(query.ExecutionProjectRoot)
            ? query.ExecutionProjectRoot
            : query.Discovery.ProjectRoots.FirstOrDefault(static path => !string.IsNullOrWhiteSpace(path));
        var payload = BuildActivationPayload(document, document.Descriptor, baseDirectoryUri, files, projectDirectory);
        return new SkillActivation
        {
            Descriptor = document.Descriptor,
            Document = document,
            BaseDirectoryUri = baseDirectoryUri,
            Files = files,
            Payload = payload,
        };
    }

    /// <summary>Gets the number of <c>SKILL.md</c> files read and parsed by this catalog, for tests of its cache.</summary>
    internal long SkillFileReadCount => Interlocked.Read(ref _skillFileReadCount);

    /// <summary>Gets the number of walks of skill roots made by this catalog, for tests of its cache.</summary>
    internal long RootWalkCount => Interlocked.Read(ref _rootWalkCount);

    private async Task<IReadOnlyList<SkillRootRegistration>> ResolveRootsAsync(
        SkillDiscoveryContext discovery,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(discovery);

        var roots = new List<SkillRootRegistration>();
        if (discovery.UseBuiltInRoots)
        {
            foreach (var provider in _rootProviders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                roots.AddRange(await provider.GetRootsAsync(discovery, cancellationToken).ConfigureAwait(false));
            }
        }

        roots.AddRange(discovery.AdditionalRoots);
        return roots
            .Where(static root => !string.IsNullOrWhiteSpace(root.RootPath))
            .Select(static root => root with { RootPath = Path.GetFullPath(root.RootPath) })
            .GroupBy(static root => root.RootPath, AddedSkillFolders.PathComparer)
            .Select(static group => group.OrderBy(static root => root.Precedence).First())
            .OrderBy(static root => root.Precedence)
            .ThenBy(static root => root.RootPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<IReadOnlyList<SkillDescriptor>> ScanRootAsync(
        SkillRootRegistration root,
        PrivatePluginPaths paths,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root.RootPath))
        {
            _parsedSkillFiles.TryRemove(root, out _);
            return [];
        }

        var extraExclusions = GetExtraExclusionRules(root.SourceKind);
        IReadOnlyList<string> skillFilePaths;
        try
        {
            skillFilePaths = DiscoverSkillFilesOnce(root, extraExclusions, paths, cancellationToken);
        }
        catch (Exception exception) when (root.SourceKind.IsAddedFolder() && exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // A folder the user added that cannot be read brings no skill, and the others are read: the page that lists
            // the folders says which one cannot be read.
            _parsedSkillFiles.TryRemove(root, out _);
            return [];
        }

        _parsedSkillFiles.TryGetValue(root, out var previous);
        var current = new Dictionary<string, CachedSkillFile>(skillFilePaths.Count, StringComparer.Ordinal);
        var descriptors = new List<SkillDescriptor>(skillFilePaths.Count);
        foreach (var skillFilePath in skillFilePaths)
        {
            // A descriptor depends only on its root and on the SKILL.md file: it is read again when the file changes, or
            // the file it links to.
            if (!paths.Allows(skillFilePath)) continue;
            var stamp = PathStamp.Read(skillFilePath, isDirectory: false);
            if (previous is null ||
                !previous.TryGetValue(skillFilePath, out var cached) ||
                cached.Stamp != stamp)
            {
                cached = new CachedSkillFile(stamp, await BuildDescriptorAsync(root, skillFilePath, cancellationToken).ConfigureAwait(false));
            }

            // A file that could not be read is tried again next time: a change of its permissions leaves its time as it was.
            if (!cached.Descriptor.Diagnostics.Any(static diagnostic => diagnostic.Code == "skill-unreadable"))
            {
                current[skillFilePath] = cached;
            }

            descriptors.Add(cached.Descriptor);
        }

        if (_parsedSkillFiles.Count >= MaxCachedRoots && !_parsedSkillFiles.ContainsKey(root))
        {
            _parsedSkillFiles.Clear();
        }

        // The files no longer listed under the root are dropped with the previous dictionary.
        _parsedSkillFiles[root] = current;
        return descriptors;
    }

    private static IgnoreRuleSet? GetExtraExclusionRules(SkillSourceKind sourceKind)
        => sourceKind == SkillSourceKind.UserClaude ? ClaudeUserSyncedExclusionRules : null;

    // The SKILL.md files of a root, as its last walk found them while nothing that walk read changed since: the folders
    // it went through (a folder changes when an entry is added, removed or renamed in it), the ignore files that
    // applied, and the repository the root is in. A walk that read something changed a moment before it may have
    // missed that change: it is not taken again, the next one is.
    private IReadOnlyList<string> DiscoverSkillFilesOnce(SkillRootRegistration root, IgnoreRuleSet? extraExclusions, PrivatePluginPaths paths, CancellationToken cancellationToken)
    {
        var normalizedRoot = Path.GetFullPath(root.RootPath);
        var walkKey = (normalizedRoot, root.SourceKind);
        var repository = RepositoryDiscovery.TryDiscover(normalizedRoot, out var repositoryContext) ? repositoryContext : null;
        var repositoryKey = RepositoryKey.Of(repository);
        if (_rootWalks.TryGetValue(walkKey, out var cached) && cached.Repository == repositoryKey && cached.IsCurrent())
        {
            return cached.SkillFiles;
        }

        var startedUtc = DateTime.UtcNow;
        var directories = new List<string>();
        var skillFiles = DiscoverSkillFiles(root, normalizedRoot, repository, extraExclusions, directories, paths, cancellationToken);
        Interlocked.Increment(ref _rootWalkCount);
        var walk = RootWalk.TryCreate(normalizedRoot, repository, repositoryKey, directories, skillFiles);
        if (walk is not null && walk.SettledBefore(startedUtc - RootWalkSettleTime))
        {
            if (_rootWalks.Count >= MaxCachedRoots && !_rootWalks.ContainsKey(walkKey))
            {
                _rootWalks.Clear();
            }

            _rootWalks[walkKey] = walk;
        }
        else
        {
            _rootWalks.TryRemove(walkKey, out _);
        }

        return skillFiles;
    }

    private IReadOnlyList<string> DiscoverSkillFiles(
        SkillRootRegistration root,
        string normalizedRoot,
        RepositoryContext? repository,
        IgnoreRuleSet? extraExclusions,
        List<string> directories,
        PrivatePluginPaths paths,
        CancellationToken cancellationToken)
    {
        var discovered = new List<string>();
        var walkOptions = CreateWalkOptions(normalizedRoot, repository, extraExclusions, paths, includeDirectories: true, cancellationToken);

        directories.Add(normalizedRoot);
        foreach (var entry in _walker.Enumerate(normalizedRoot, walkOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsDirectory)
            {
                directories.Add(entry.FullPath);
                continue;
            }

            if (!string.Equals(entry.Name, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(entry.FullPath);
            // Exclude ignored Claude internal paths BEFORE outermost-root selection so an ignored
            // `<project>/.claude/skills/synced/SKILL.md` cannot suppress a nested `<project>/.claude/skills/synced/team/SKILL.md`.
            if (IsIgnoredClaudeInternalSkill(root, fullPath))
            {
                continue;
            }

            discovered.Add(fullPath);
        }

        discovered.Sort(static (left, right) =>
        {
            var depthComparison = GetPathDepth(left).CompareTo(GetPathDepth(right));
            return depthComparison != 0
                ? depthComparison
                : StringComparer.OrdinalIgnoreCase.Compare(left, right);
        });

        var selected = new List<string>(discovered.Count);
        var selectedRoots = new HashSet<string>(discovered.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var skillFile in discovered)
        {
            var skillRoot = Path.GetDirectoryName(skillFile)
                ?? throw new InvalidOperationException($"Skill file '{skillFile}' did not resolve to a directory.");
            if (IsUnderAnyRoot(skillRoot, selectedRoots))
            {
                continue;
            }

            selected.Add(skillFile);
            selectedRoots.Add(skillRoot);
        }

        return selected;
    }

    private FileTreeWalkOptions CreateWalkOptions(string rootPath, PrivatePluginPaths paths, CancellationToken cancellationToken)
        => CreateWalkOptions(
            rootPath,
            RepositoryDiscovery.TryDiscover(rootPath, out var repositoryContext) ? repositoryContext : null,
            extraExclusions: null,
            paths,
            includeDirectories: false,
            cancellationToken);

    private FileTreeWalkOptions CreateWalkOptions(
        string rootPath,
        RepositoryContext? repository,
        IgnoreRuleSet? extraExclusions,
        PrivatePluginPaths paths,
        bool includeDirectories,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<IgnoreRuleSet> ruleSets = repository is not null
            ? [FixedExclusionRules]
            : BuildNonGitRuleSets(rootPath, extraExclusions, paths, cancellationToken);
        // The walk that finds the skills also tells the folders it went through: the cache of that walk checks them.
        // Links are followed, so that a library of skills shared with other tools can be linked into a root: the walker
        // skips broken links and does not go again into a folder it is already in, so a cycle of links ends.
        return includeDirectories
            ? new FileTreeWalkOptions
            {
                CancellationToken = cancellationToken,
                RepositoryContext = repository,
                AdditionalRuleSets = ruleSets,
                IncludeDirectories = true,
                FollowSymbolicLinks = true,
            }
            : new FileTreeWalkOptions
            {
                CancellationToken = cancellationToken,
                RepositoryContext = repository,
                AdditionalRuleSets = ruleSets,
                FollowSymbolicLinks = true,
            };
    }

    private IReadOnlyList<IgnoreRuleSet> BuildNonGitRuleSets(string rootPath, IgnoreRuleSet? extraExclusions, PrivatePluginPaths paths, CancellationToken cancellationToken)
    {
        var baseRules = extraExclusions is null
            ? new IgnoreRuleSet[] { FixedExclusionRules }
            : new IgnoreRuleSet[] { FixedExclusionRules, extraExclusions };
        var ruleSets = new List<IgnoreRuleSet>(baseRules);
        var discoveryOptions = new FileTreeWalkOptions
        {
            CancellationToken = cancellationToken,
            AdditionalRuleSets = baseRules,
            FollowSymbolicLinks = true,
        };

        foreach (var entry in _walker.Enumerate(rootPath, discoveryOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsDirectory || !string.Equals(entry.Name, ".gitignore", StringComparison.Ordinal) || !paths.Allows(entry.FullPath))
            {
                continue;
            }

            var baseDirectory = Path.GetDirectoryName(entry.RelativePath)?.Replace('\\', '/') ?? string.Empty;
            ruleSets.Add(IgnoreRuleSet.ParseGitIgnore(File.ReadAllText(entry.FullPath), baseDirectory: baseDirectory, sourcePath: entry.FullPath));
        }

        return ruleSets;
    }

    private async Task<SkillDescriptor> BuildDescriptorAsync(
        SkillRootRegistration root,
        string skillFilePath,
        CancellationToken cancellationToken)
    {
        var skillRootPath = Path.GetDirectoryName(skillFilePath)
            ?? throw new InvalidOperationException($"Skill file '{skillFilePath}' did not resolve to a directory.");
        var diagnostics = new List<SkillValidationDiagnostic>();
        string rawContent;
        Interlocked.Increment(ref _skillFileReadCount);
        try
        {
            rawContent = await File.ReadAllTextAsync(skillFilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "skill-unreadable", $"Unable to read '{skillFilePath}': {ex.Message}", path: skillFilePath));
            return CreateDescriptor(
                root,
                skillRootPath,
                skillFilePath,
                Path.GetFileName(skillRootPath),
                Path.GetFileName(skillRootPath),
                description: string.Empty,
                frontmatter: new SkillFrontmatter(),
                diagnostics,
                isTrusted: root.IsTrusted);
        }

        var claude = root.SourceKind.IsClaude();
        var external = root.SourceKind.IsExternal();
        var rawFrontmatter = string.Empty;
        var body = rawContent;
        var frontmatter = new SkillFrontmatter();
        Dictionary<string, object?>? frontmatterMap = null;

        if (!TrySplitFrontmatter(rawContent, out rawFrontmatter, out body))
        {
            // Claude Code treats a SKILL.md without frontmatter as plain instructions using the directory name and first line.
            if (!claude)
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "frontmatter-missing", "SKILL.md must start with YAML frontmatter.", path: skillFilePath));
            }
        }
        else
        {
            try
            {
                frontmatterMap = YamlSerializer.Deserialize<Dictionary<string, object?>>(rawFrontmatter)
                    ?? new Dictionary<string, object?>(StringComparer.Ordinal);
                frontmatter = ParseFrontmatter(frontmatterMap, diagnostics, skillFilePath, external);
            }
            catch (Exception ex)
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "frontmatter-invalid", $"SKILL.md frontmatter could not be parsed: {ex.Message}", path: skillFilePath));
            }
        }

        var rawDeclaredName = frontmatterMap is not null && frontmatterMap.TryGetValue("name", out var rawNameObj) && rawNameObj is string rawNameText
            ? rawNameText
            : frontmatter.Name;
        var declaredName = Normalize(rawDeclaredName);
        var directoryName = Normalize(Path.GetFileName(skillRootPath));
        // In Claude Code, frontmatter `name` is optional and defaults to the directory name.
        var name = claude ? (declaredName ?? directoryName) : declaredName;
        var normalizedName = string.IsNullOrWhiteSpace(name) ? directoryName : name;
        // In Claude Code, frontmatter `description` falls back to the first non-empty line of the markdown body.
        var description = Normalize(frontmatter.Description) ?? (claude ? ParseFallbackDescription(body) : null) ?? string.Empty;
        var title = ParseTitle(body) ?? normalizedName;

        ValidateName(name, skillRootPath, diagnostics, skillFilePath, claude, rawDeclaredName);
        ValidateDescription(description, diagnostics, skillFilePath);
        ValidateCompatibility(frontmatter.Compatibility, diagnostics, skillFilePath);
        ValidateUnknownFields(frontmatter.UnknownTopLevelFields, diagnostics, skillFilePath);
        ValidateExecutionHints(frontmatter, diagnostics, skillFilePath);
        ValidateSkillSize(rawContent, diagnostics, skillFilePath);

        return CreateDescriptor(
            root,
            skillRootPath,
            skillFilePath,
            name ?? string.Empty,
            title ?? normalizedName ?? name ?? string.Empty,
            description,
            frontmatter,
            diagnostics,
            root.IsTrusted,
            normalizedName);
    }

    private static SkillDescriptor CreateDescriptor(
        SkillRootRegistration root,
        string skillRootPath,
        string skillFilePath,
        string name,
        string title,
        string description,
        SkillFrontmatter frontmatter,
        IReadOnlyList<SkillValidationDiagnostic> diagnostics,
        bool isTrusted,
        string? normalizedName = null,
        bool isShadowed = false,
        string? shadowedBySkillFilePath = null)
    {
        var effectiveNormalizedName = Normalize(name) ?? normalizedName ?? string.Empty;
        var hasErrors = diagnostics.Any(static diagnostic => diagnostic.Severity == SkillValidationSeverity.Error);
        return new SkillDescriptor
        {
            Name = name,
            NormalizedName = effectiveNormalizedName,
            Title = string.IsNullOrWhiteSpace(title) ? name : title,
            Description = description,
            SkillRootPath = skillRootPath,
            SkillFilePath = skillFilePath,
            SourceKind = root.SourceKind,
            SourceId = root.SourceId,
            MovedSkillsFolder = root.MovedSkillsFolder,
            Scope = root.Scope,
            Precedence = root.Precedence,
            Frontmatter = frontmatter,
            Diagnostics = diagnostics,
            IsShadowed = isShadowed,
            ShadowedBySkillFilePath = shadowedBySkillFilePath,
            IsTrusted = isTrusted,
            IsValid = !hasErrors && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(description),
            IsEnabled = true,
            IsModelVisible = !hasErrors && !isShadowed && isTrusted && !frontmatter.DisableModelInvocation && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(description),
        };
    }

    private static SkillFrontmatter ParseFrontmatter(
        IReadOnlyDictionary<string, object?> frontmatterMap,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath,
        bool external = false)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string> unknownFields = [];
        string? GetString(string key)
        {
            if (!frontmatterMap.TryGetValue(key, out var value) || value is null)
            {
                return null;
            }

            if (value is string text)
            {
                return Normalize(text);
            }

            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "frontmatter-type", $"Frontmatter field '{key}' must be a string.", key, skillFilePath));
            return null;
        }

        string? GetOptionalText(string key)
        {
            if (!frontmatterMap.TryGetValue(key, out var value) || value is null)
            {
                return null;
            }

            return value is string text ? Normalize(text) : Normalize(Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        IReadOnlyList<string> GetStringList(string key, char[] separators)
        {
            if (!frontmatterMap.TryGetValue(key, out var value) || value is null)
            {
                return [];
            }

            if (value is string text)
            {
                return text.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }

            if (value is System.Collections.IEnumerable items)
            {
                var list = new List<string>();
                foreach (var item in items)
                {
                    if (item is string s && !string.IsNullOrWhiteSpace(s))
                    {
                        list.Add(s.Trim());
                    }
                }

                return list;
            }

            return [];
        }

        foreach (var key in frontmatterMap.Keys)
        {
            // A skill of a folder of Copilot or Claude Code is read as that tool reads it: a field CodeAlta does not know is no error.
            if (!AllowedTopLevelFields.Contains(key) && !external)
            {
                unknownFields.Add(key);
            }
        }

        // The tools a skill may use: one text, or a list of them (as Copilot and Claude Code also write it).
        string? GetTools()
        {
            if (frontmatterMap.TryGetValue("allowed-tools", out var value) && value is System.Collections.IEnumerable items and not string)
            {
                var names = items.Cast<object?>().Select(static item => item as string).ToArray();
                if (names.All(static name => !string.IsNullOrWhiteSpace(name))) return Normalize(string.Join(", ", names.Select(static name => name!.Trim())));
            }

            return GetString("allowed-tools");
        }

        var hidden = frontmatterMap.TryGetValue("disable-model-invocation", out var disabled)
            && TryParseFrontmatterBool(disabled, out var disabledValue)
            && disabledValue;
        var userInvocable = !(frontmatterMap.TryGetValue("user-invocable", out var invocable)
            && TryParseFrontmatterBool(invocable, out var invocableValue)
            && !invocableValue);

        if (frontmatterMap.TryGetValue("metadata", out var metadataValue) && metadataValue is not null)
        {
            // A map of any shape is accepted: the entries that are text are kept, the others (a nested map, a list, a
            // number) are dropped with a warning, as the skill does not depend on them.
            var skipped = false;
            if (metadataValue is Dictionary<object, object> yamlDictionary)
            {
                foreach (var entry in yamlDictionary)
                {
                    if (entry.Key is string metadataKey && entry.Value is string metadataText)
                    {
                        metadata[metadataKey] = metadataText;
                    }
                    else
                    {
                        skipped = true;
                    }
                }
            }
            else if (metadataValue is Dictionary<string, object?> objectDictionary)
            {
                foreach (var entry in objectDictionary)
                {
                    if (entry.Value is string metadataText)
                    {
                        metadata[entry.Key] = metadataText;
                    }
                    else
                    {
                        skipped = true;
                    }
                }
            }
            else
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "metadata-invalid", "metadata must be a map.", "metadata", skillFilePath));
            }

            if (skipped)
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Warning, "metadata-entries-ignored", "metadata entries whose value is not text were ignored.", "metadata", skillFilePath));
            }
        }

        var models = ParseModelList(frontmatterMap, diagnostics, skillFilePath);
        var modelSummary = models.Count == 0 ? null : string.Join(", ", models);
        var effort = ParseEffort(frontmatterMap, diagnostics, skillFilePath);

        return new SkillFrontmatter
        {
            Name = GetString("name"),
            Description = GetString("description"),
            License = GetString("license"),
            Compatibility = GetString("compatibility"),
            Metadata = metadata,
            AllowedTools = GetTools(),
            UnknownTopLevelFields = unknownFields,
            DisableModelInvocation = hidden,
            UserInvocable = userInvocable,
            WhenToUse = GetOptionalText("when_to_use"),
            ArgumentHint = GetOptionalText("argument-hint"),
            Arguments = GetStringList("arguments", [' ', '\t']),
            Paths = GetStringList("paths", [',']),
            Context = GetOptionalText("context"),
            Agent = GetOptionalText("agent"),
            Model = modelSummary,
            Models = models,
            Tier = GetOptionalText("tier"),
            Effort = effort,
            Shell = GetOptionalText("shell"),
        };
    }

    private static IReadOnlyList<string> ParseModelList(
        IReadOnlyDictionary<string, object?> frontmatterMap,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath)
    {
        if (!frontmatterMap.TryGetValue("model", out var value) || value is null)
        {
            return [];
        }

        if (value is string text)
        {
            return Normalize(text) is { } normalized ? [normalized] : [];
        }

        if (value is System.Collections.IEnumerable items and not System.Collections.IDictionary)
        {
            var results = new List<string>();
            var invalidEntries = false;
            foreach (var item in items)
            {
                if (item is string itemText && Normalize(itemText) is { } normalized)
                {
                    results.Add(normalized);
                }
                else
                {
                    invalidEntries = true;
                }
            }

            if (invalidEntries)
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Warning, "model-invalid", "model list entries that were empty or not text were ignored.", "model", skillFilePath));
            }

            return results;
        }

        diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Warning, "model-invalid", "model must be a string or list of model references.", "model", skillFilePath));
        return [];
    }

    private static string? ParseEffort(
        IReadOnlyDictionary<string, object?> frontmatterMap,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath)
    {
        string? Read(string key)
        {
            if (!frontmatterMap.TryGetValue(key, out var value) || value is null)
            {
                return null;
            }

            return value is string text ? Normalize(text) : Normalize(Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        var canonical = Read("effort");
        var hyphen = Read("reasoning-effort");
        var snake = Read("reasoning_effort");
        var chosen = canonical ?? hyphen ?? snake;
        if (chosen is null)
        {
            return null;
        }

        var distinct = new[] { canonical, hyphen, snake }
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Select(static item => item!.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (distinct > 1)
        {
            diagnostics.Add(CreateDiagnostic(
                SkillValidationSeverity.Warning,
                "effort-conflict",
                $"Multiple effort fields were declared; using '{chosen}'.",
                "effort",
                skillFilePath));
        }

        return chosen;
    }

    private static bool TryParseFrontmatterBool(object? value, out bool parsed)
    {
        switch (value)
        {
            case bool b:
                parsed = b;
                return true;
            case int i when i is 0 or 1:
                parsed = i == 1;
                return true;
            case long l when l is 0 or 1:
                parsed = l == 1;
                return true;
            case string text:
                switch (text.Trim().ToLowerInvariant())
                {
                    case "true" or "yes" or "on" or "1":
                        parsed = true;
                        return true;
                    case "false" or "no" or "off" or "0":
                        parsed = false;
                        return true;
                }
                break;
        }

        parsed = false;
        return false;
    }

    private static IReadOnlyList<SkillDescriptor> ApplyShadowing(IReadOnlyList<SkillDescriptor> descriptors)
    {
        var ordered = descriptors
            .OrderBy(static descriptor => descriptor.Precedence)
            .ThenBy(static descriptor => descriptor.SkillFilePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var winners = new Dictionary<string, SkillDescriptor>(StringComparer.OrdinalIgnoreCase);
        var results = new List<SkillDescriptor>(ordered.Length);
        foreach (var descriptor in ordered)
        {
            if (string.IsNullOrWhiteSpace(descriptor.NormalizedName))
            {
                results.Add(descriptor);
                continue;
            }

            if (!winners.TryGetValue(descriptor.NormalizedName, out var winner))
            {
                winners.Add(descriptor.NormalizedName, descriptor);
                results.Add(descriptor);
                continue;
            }

            var diagnostics = descriptor.Diagnostics.Concat(
            [
                CreateDiagnostic(
                    SkillValidationSeverity.Error,
                    "skill-shadowed",
                    $"Skill '{descriptor.Name}' is shadowed by higher-precedence skill '{winner.Name}'.",
                    path: descriptor.SkillFilePath),
            ]).ToArray();
            results.Add(descriptor with
            {
                Diagnostics = diagnostics,
                IsShadowed = true,
                ShadowedBySkillFilePath = winner.SkillFilePath,
                IsValid = false,
                IsModelVisible = false,
            });
        }

        return results
            .OrderBy(static descriptor => descriptor.Precedence)
            .ThenBy(static descriptor => descriptor.NormalizedName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static descriptor => descriptor.SkillFilePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<SkillDescriptor> ApplyEnablement(
        IReadOnlyList<SkillDescriptor> descriptors,
        SkillCatalogQuery query)
    {
        var globallyDisabled = CreateDisabledSet(query.GlobalDisabledSkillNames);
        var projectDisabled = CreateDisabledSet(query.ProjectDisabledSkillNames);
        if (globallyDisabled.Count == 0 && projectDisabled.Count == 0 && query.Space is null)
        {
            return descriptors;
        }

        return descriptors
            .Select(descriptor =>
            {
                var key = Normalize(descriptor.NormalizedName) ?? Normalize(descriptor.Name) ?? string.Empty;
                // The space comes first: a skill of the same name in a project folder is the same skill to the space.
                var outsideSpace = query.Space is { } space && key.Length > 0 && !space.Allows(SpaceResourceKind.Skill, key);
                var disabledGlobally = globallyDisabled.Contains(key);
                var disabledForProject = projectDisabled.Contains(key);
                var isEnabled = !outsideSpace && !disabledGlobally && !disabledForProject;
                return descriptor with
                {
                    IsOutsideSpace = outsideSpace,
                    IsDisabledGlobally = disabledGlobally,
                    IsDisabledForProject = disabledForProject,
                    IsEnabled = isEnabled,
                    IsModelVisible = descriptor.IsModelVisible && isEnabled,
                };
            })
            .ToArray();
    }

    private static HashSet<string> CreateDisabledSet(IReadOnlyCollection<string>? names)
        => names is null || names.Count == 0
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : names
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Select(static name => name.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<SkillDescriptor> ApplyQuery(
        IReadOnlyList<SkillDescriptor> descriptors,
        SkillCatalogQuery query)
    {
        IEnumerable<SkillDescriptor> filtered = descriptors;
        if (!string.IsNullOrWhiteSpace(query.SkillName))
        {
            filtered = filtered.Where(descriptor =>
                string.Equals(descriptor.Name, query.SkillName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(descriptor.NormalizedName, query.SkillName, StringComparison.OrdinalIgnoreCase));
        }

        if (!query.IncludeDisabled)
        {
            filtered = filtered.Where(static descriptor => descriptor.IsEnabled);
        }

        if (query.ModelVisibleOnly)
        {
            filtered = filtered.Where(static descriptor => descriptor.IsModelVisible);
        }
        else
        {
            if (!query.IncludeInvalid)
            {
                filtered = filtered.Where(static descriptor => descriptor.IsValid);
            }

            if (!query.IncludeShadowed)
            {
                filtered = filtered.Where(static descriptor => !descriptor.IsShadowed);
            }

            if (!query.IncludeUntrusted)
            {
                filtered = filtered.Where(static descriptor => descriptor.IsTrusted);
            }
        }

        return filtered.ToArray();
    }

    private async Task<SkillDescriptor?> ResolveDescriptorAsync(
        SkillCatalogQuery query,
        string skillName,
        CancellationToken cancellationToken)
    {
        var descriptors = await ListAsync(
                query with
                {
                    SkillName = skillName,
                    IncludeInvalid = true,
                    IncludeShadowed = true,
                    IncludeUntrusted = true,
                },
                cancellationToken)
            .ConfigureAwait(false);

        return descriptors.FirstOrDefault(descriptor =>
            string.Equals(descriptor.Name, skillName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(descriptor.NormalizedName, skillName, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<SkillDocument> LoadDocumentAsync(
        SkillDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var rawContent = await File.ReadAllTextAsync(descriptor.SkillFilePath, cancellationToken).ConfigureAwait(false);
        var rawFrontmatter = string.Empty;
        var body = rawContent;
        _ = TrySplitFrontmatter(rawContent, out rawFrontmatter, out body);
        return new SkillDocument
        {
            Descriptor = descriptor,
            Frontmatter = descriptor.Frontmatter,
            RawFrontmatter = rawFrontmatter,
            RawContent = rawContent,
            Body = body,
        };
    }

    private static string ResolveResourcePath(string skillRootPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Relative path is required.", nameof(relativePath));
        }

        if (Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException("Relative path must not be rooted.", nameof(relativePath));
        }

        var normalizedRelativePath = NormalizeRelativePath(relativePath);
        var combinedPath = Path.GetFullPath(Path.Combine(skillRootPath, normalizedRelativePath));
        var expectedRoot = AppendDirectorySeparator(Path.GetFullPath(skillRootPath));
        if (!combinedPath.StartsWith(expectedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Relative path must not escape the skill directory.", nameof(relativePath));
        }

        return combinedPath;
    }

    private IReadOnlyList<string> EnumerateSkillFiles(
        string skillRootPath,
        PrivatePluginPaths paths,
        int maxCount,
        CancellationToken cancellationToken)
    {
        if (!paths.Allows(skillRootPath) || !Directory.Exists(skillRootPath))
        {
            return [];
        }

        var normalizedRoot = Path.GetFullPath(skillRootPath);
        var walkOptions = CreateWalkOptions(normalizedRoot, paths, cancellationToken);
        var files = new List<string>();
        foreach (var entry in _walker.Enumerate(normalizedRoot, walkOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsDirectory ||
                string.Equals(entry.Name, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!paths.Allows(entry.FullPath)) continue;
            files.Add(Path.GetRelativePath(normalizedRoot, entry.FullPath).Replace('\\', '/'));
        }

        return files
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToArray();
    }

    private static string BuildActivationPayload(
        SkillDocument document,
        SkillDescriptor descriptor,
        string baseDirectoryUri,
        IReadOnlyList<string> files,
        string? projectDirectory)
    {
        var body = document.Body.Trim();
        if (body.Contains("${CLAUDE_SKILL_DIR}", StringComparison.Ordinal))
        {
            body = body.Replace("${CLAUDE_SKILL_DIR}", descriptor.SkillRootPath, StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(projectDirectory) && body.Contains("${CLAUDE_PROJECT_DIR}", StringComparison.Ordinal))
        {
            body = body.Replace("${CLAUDE_PROJECT_DIR}", Path.GetFullPath(projectDirectory), StringComparison.Ordinal);
        }

        var builder = new StringBuilder();
        builder.Append("<skill_content name=\"")
            .Append(EscapeXml(descriptor.Name))
            .Append("\" source=\"")
            .Append(EscapeXml(ToSourceLabel(descriptor.SourceKind)))
            .Append("\" source_kind=\"")
            .Append(EscapeXml(descriptor.SourceKind.ToString()))
            .Append("\" source_id=\"")
            .Append(EscapeXml(descriptor.SourceId))
            .Append("\" path=\"")
            .Append(EscapeXml(descriptor.SkillFilePath))
            .Append("\" root=\"")
            .Append(EscapeXml(descriptor.SkillRootPath))
            .Append("\" base_directory=\"")
            .Append(EscapeXml(baseDirectoryUri))
            .AppendLine("\">");
        builder.Append("# Skill: ")
            .AppendLine(descriptor.Name)
            .AppendLine();
        builder.AppendLine(body);
        builder.AppendLine();
        builder.Append("Base directory: ").AppendLine(baseDirectoryUri);
        builder.AppendLine("Relative paths in this skill resolve against this directory.");
        builder.AppendLine();
        builder.AppendLine("<skill_files>");
        foreach (var file in files)
        {
            builder.Append("  <file>").Append(EscapeXml(file)).AppendLine("</file>");
        }

        builder.AppendLine("</skill_files>");
        builder.Append("</skill_content>");
        return builder.ToString();
    }

    private static string ToSourceLabel(SkillSourceKind sourceKind)
    {
        return sourceKind switch
        {
            SkillSourceKind.ProjectAlta or SkillSourceKind.ProjectCommon or SkillSourceKind.ProjectClaude or SkillSourceKind.ProjectCopilot or SkillSourceKind.ProjectFolder => "project",
            SkillSourceKind.UserAlta or SkillSourceKind.UserCommon or SkillSourceKind.UserClaude or SkillSourceKind.UserCopilot or SkillSourceKind.UserFolder or SkillSourceKind.SpaceFolder => "user",
            SkillSourceKind.Plugin => "plugin",
            SkillSourceKind.Builtin => "builtin",
            _ => "temporary",
        };
    }

    private static string EscapeXml(string value)
        => value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private static bool TrySplitFrontmatter(string contents, out string frontmatter, out string body)
        => SkillFrontmatterReader.TrySplit(contents, out frontmatter, out body);

    private static string? ParseTitle(string markdown)
    {
        foreach (var line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                return trimmed[2..].Trim();
            }
        }

        return null;
    }

    private static bool IsIgnoredClaudeInternalSkill(SkillRootRegistration root, string skillFilePath)
    {
        if (!root.SourceKind.IsClaude())
        {
            return false;
        }

        var skillRoot = Path.GetDirectoryName(skillFilePath);
        if (string.IsNullOrEmpty(skillRoot))
        {
            return false;
        }

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.RootPath));
        var relativeDir = Path.GetRelativePath(normalizedRoot, skillRoot);
        if (string.IsNullOrEmpty(relativeDir) || relativeDir == "." || Path.IsPathRooted(relativeDir))
        {
            return false;
        }

        var segments = relativeDir.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || string.Equals(segments[0], "..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.StartsWith('.'))
            {
                return true;
            }
        }

        if (segments.Length > 0 && string.Equals(segments[0], "synced", StringComparison.OrdinalIgnoreCase))
        {
            // `~/.claude/skills/synced/` is Claude Code's private multi-account claude.ai sync cache
            // (`synced/<org>_<account>/<skill>/` plus `.staging/`), excluded by Claude Code's own user-skills scanner.
            // In project roots, only a top-level `<root>/synced/SKILL.md` is skipped.
            return root.SourceKind == SkillSourceKind.UserClaude || segments.Length == 1;
        }

        return false;
    }

    private static bool IsReservedClaudeSkillName(string name)
        => string.Equals(name, "anthropic-skills", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("anthropic-skills:", StringComparison.OrdinalIgnoreCase);

    private static string? ParseFallbackDescription(string markdown)
    {
        foreach (var line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = line.Trim().TrimStart('#').Trim();
            if (trimmed.Length > 0)
            {
                return trimmed.Length <= 1024 ? trimmed : trimmed[..1024];
            }
        }

        return null;
    }

    private static void ValidateName(
        string? name,
        string skillRootPath,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath,
        bool claude = false,
        string? rawDeclaredName = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-missing", "Skill frontmatter must declare a non-empty 'name'.", "name", skillFilePath));
            return;
        }

        if (name.Length > 64)
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-too-long", "Skill name must be 64 characters or fewer.", "name", skillFilePath));
        }

        if (claude)
        {
            if (rawDeclaredName is not null && !string.Equals(rawDeclaredName, rawDeclaredName.Trim(), StringComparison.Ordinal))
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-format", "Skill name may not have leading or trailing whitespace.", "name", skillFilePath));
                return;
            }

            var folderName = Path.GetFileName(skillRootPath);
            if (IsReservedClaudeSkillName(name) || (!string.IsNullOrEmpty(folderName) && IsReservedClaudeSkillName(folderName)))
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-reserved", "Skill name 'anthropic-skills' is reserved by Claude Code.", "name", skillFilePath));
                return;
            }

            foreach (var rune in name.EnumerateRunes())
            {
                if (rune.Value is '<' or '>')
                {
                    diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-format", "Skill name may not contain '<' or '>'.", "name", skillFilePath));
                    return;
                }

                var category = Rune.GetUnicodeCategory(rune);
                if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                    || Rune.IsWhiteSpace(rune))
                {
                    diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-format", "Skill name contains whitespace or characters refused by Claude Code.", "name", skillFilePath));
                    return;
                }
            }

            return;
        }

        if (name.StartsWith("-", StringComparison.Ordinal) ||
            name.EndsWith("-", StringComparison.Ordinal) ||
            name.Contains("--", StringComparison.Ordinal))
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-format", "Skill name may not start or end with '-' and may not contain consecutive hyphens.", "name", skillFilePath));
        }

        foreach (var rune in name.EnumerateRunes())
        {
            if (rune.Value == '-')
            {
                continue;
            }

            if (!Rune.IsLetterOrDigit(rune))
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-format", "Skill name must contain only lowercase Unicode alphanumeric characters and hyphens.", "name", skillFilePath));
                break;
            }

            if (Rune.IsLetter(rune) && Rune.ToLowerInvariant(rune) != rune)
            {
                diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-format", "Skill name must use lowercase characters.", "name", skillFilePath));
                break;
            }
        }

        var directoryName = Path.GetFileName(skillRootPath);
        if (!string.Equals(directoryName, name, StringComparison.Ordinal))
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "name-directory-mismatch", $"Skill directory '{directoryName}' must match declared name '{name}'.", "name", skillFilePath));
        }
    }

    private static void ValidateDescription(
        string? description,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "description-missing", "Skill frontmatter must declare a non-empty 'description'.", "description", skillFilePath));
            return;
        }

        if (description.Length > 1024)
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "description-too-long", "Skill description must be 1024 characters or fewer.", "description", skillFilePath));
        }
    }

    private static void ValidateCompatibility(
        string? compatibility,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath)
    {
        if (!string.IsNullOrWhiteSpace(compatibility) && compatibility.Length > 500)
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "compatibility-too-long", "compatibility must be 500 characters or fewer.", "compatibility", skillFilePath));
        }
    }

    private static void ValidateUnknownFields(
        IReadOnlyList<string> unknownFields,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath)
    {
        foreach (var unknownField in unknownFields)
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Error, "unknown-frontmatter-field", $"Unknown top-level frontmatter field '{unknownField}'.", unknownField, skillFilePath));
        }
    }

    private static void ValidateExecutionHints(
        SkillFrontmatter frontmatter,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath)
    {
        if (!string.IsNullOrWhiteSpace(frontmatter.Effort) &&
            !SkillExecutionHintSyntax.TryParseEffort(frontmatter.Effort, out _, out _))
        {
            diagnostics.Add(CreateDiagnostic(
                SkillValidationSeverity.Warning,
                "effort-invalid",
                $"Effort '{frontmatter.Effort}' is not recognized. Use none, minimal, low, medium, high, xhigh, max, persistent, or inherit.",
                "effort",
                skillFilePath));
        }

        if (!string.IsNullOrWhiteSpace(frontmatter.Tier) &&
            !SkillExecutionHintSyntax.TryParseTier(frontmatter.Tier, out _, out _))
        {
            diagnostics.Add(CreateDiagnostic(
                SkillValidationSeverity.Warning,
                "tier-invalid",
                $"Tier '{frontmatter.Tier}' is not recognized. Use complex, standard, quick, a tier of your own or inherit.",
                "tier",
                skillFilePath));
        }

        foreach (var entry in frontmatter.Models)
        {
            if (!SkillExecutionHintSyntax.TryParseModelCandidate(entry, out _, out var error))
            {
                diagnostics.Add(CreateDiagnostic(
                    SkillValidationSeverity.Warning,
                    "model-invalid",
                    error ?? $"Model entry '{entry}' is not valid.",
                    "model",
                    skillFilePath));
            }
        }
    }

    private static void ValidateSkillSize(
        string rawContent,
        List<SkillValidationDiagnostic> diagnostics,
        string skillFilePath)
    {
        var lineCount = rawContent.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Length;
        if (lineCount > 500 || rawContent.Length > 20_000)
        {
            diagnostics.Add(CreateDiagnostic(SkillValidationSeverity.Warning, "skill-large", "SKILL.md is unusually large relative to progressive-disclosure guidance.", path: skillFilePath));
        }
    }

    private static SkillValidationDiagnostic CreateDiagnostic(
        SkillValidationSeverity severity,
        string code,
        string message,
        string? fieldName = null,
        string? path = null)
        => new()
        {
            Severity = severity,
            Code = code,
            Message = message,
            FieldName = fieldName,
            Path = path,
        };

    private static SkillCatalogQuery CreateLegacyQuery(
        IReadOnlyList<string> roots,
        bool includeShadowed,
        bool includeInvalid)
    {
        return new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext
            {
                UseBuiltInRoots = false,
                AdditionalRoots = roots
                    .Where(static root => !string.IsNullOrWhiteSpace(root))
                    .Select(static root => new SkillRootRegistration
                    {
                        RootPath = root,
                        SourceKind = SkillSourceKind.Temporary,
                        SourceId = $"temporary:{Path.GetFullPath(root)}",
                        Scope = SkillScopeKind.Temporary,
                        Precedence = 0,
                    })
                    .ToArray(),
            },
            IncludeShadowed = includeShadowed,
            IncludeInvalid = includeInvalid,
            IncludeUntrusted = true,
        };
    }

    // The folder itself or one of its parents is a selected skill root: one lookup per level, not one per skill.
    private static bool IsUnderAnyRoot(string candidatePath, HashSet<string> roots)
    {
        for (var path = candidatePath; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
        {
            if (roots.Contains(Path.TrimEndingDirectorySeparator(path)))
            {
                return true;
            }
        }

        return false;
    }

    private static int GetPathDepth(string path)
        => path.Count(static character => character is '\\' or '/');

    private static string NormalizeRelativePath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').Trim();
        if (normalized.StartsWith("/", StringComparison.Ordinal))
        {
            throw new ArgumentException("Relative path must not be rooted.", nameof(relativePath));
        }

        if (normalized.Split('/').Any(static segment => string.Equals(segment, "..", StringComparison.Ordinal)))
        {
            throw new ArgumentException("Relative path must not escape the skill directory.", nameof(relativePath));
        }

        return normalized;
    }

    private static string AppendDirectorySeparator(string path)
        => (path.Length > 0 && (path[^1] == Path.DirectorySeparatorChar || path[^1] == Path.AltDirectorySeparatorChar))
            ? path
            : path + Path.DirectorySeparatorChar;

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record CachedSkillFile(PathStamp Stamp, SkillDescriptor Descriptor);

    // The repository a root is in, as the walk of the root uses it: a walk is taken again only within the same one.
    private readonly record struct RepositoryKey(string? WorkingTreeRoot, string? GitDirectory, string? GlobalExcludePath, string? InfoExcludePath)
    {
        public static RepositoryKey Of(RepositoryContext? repository)
            => repository is null
                ? default
                : new RepositoryKey(repository.WorkingTreeRoot, repository.GitDirectory, repository.GlobalExcludePath, repository.InfoExcludePath);
    }

    // A folder or a file as a walk read it: its time and, for a file, its length; a missing one has neither. The time
    // of a link is that of the link itself, which a change in the folder or the file it leads to does not touch: a link
    // is stamped with the final target it leads to, and the time and length of that target.
    private readonly record struct PathStamp(string Path, PathStampKind Kind, string? Target, long Length, DateTime LastWriteTimeUtc)
    {
        public static PathStamp Read(string path, bool isDirectory)
        {
            var kind = isDirectory ? PathStampKind.Directory : PathStampKind.File;
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                // A reparse point that is not a link (a cloud file placeholder) has no target: it is stamped as it is.
                if (ResolveFinalTarget(info) is { } target)
                {
                    return Stamp(path, kind, target.FullName, target);
                }
            }

            return Stamp(path, kind, target: null, info);
        }

        // An entry the walk did not report, a link that may be broken or lead to a file or a folder: what it leads to.
        public static PathStamp ReadLink(string path)
        {
            var target = ResolveFinalTarget(new FileInfo(path));
            if (target is null)
            {
                return new PathStamp(path, PathStampKind.Link, null, -1, DateTime.MinValue);
            }

            return target.Exists
                ? Stamp(path, PathStampKind.Link, target.FullName, target)
                : Stamp(path, PathStampKind.Link, target.FullName, new DirectoryInfo(target.FullName));
        }

        public bool IsCurrent() => (Kind == PathStampKind.Link ? ReadLink(Path) : Read(Path, Kind == PathStampKind.Directory)) == this;

        private static PathStamp Stamp(string path, PathStampKind kind, string? target, FileSystemInfo info)
            => !info.Exists
                ? new PathStamp(path, kind, target, -1, DateTime.MinValue)
                : new PathStamp(path, kind, target, info is FileInfo file ? file.Length : 0, info.LastWriteTimeUtc);

        private static FileSystemInfo? ResolveFinalTarget(FileSystemInfo info)
        {
            try
            {
                return info.ResolveLinkTarget(returnFinalTarget: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Too many levels of links, a cycle among them, a link that cannot be read: it is stamped as it is.
                return null;
            }
        }
    }

    private enum PathStampKind
    {
        Directory,
        File,
        Link,
    }

    // What the walk of a root found, and the folders and ignore files it read: the walk holds while none changed.
    private sealed class RootWalk(RepositoryKey repository, IReadOnlyList<string> skillFiles, PathStamp[] stamps)
    {
        public RepositoryKey Repository { get; } = repository;

        public IReadOnlyList<string> SkillFiles { get; } = skillFiles;

        // The walk with what it read, or null when that cannot be read: such a walk is not taken again.
        public static RootWalk? TryCreate(
            string root,
            RepositoryContext? repository,
            RepositoryKey repositoryKey,
            IReadOnlyList<string> directories,
            IReadOnlyList<string> skillFiles)
        {
            try
            {
                return Create(root, repository, repositoryKey, directories, skillFiles);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        private static RootWalk Create(
            string root,
            RepositoryContext? repository,
            RepositoryKey repositoryKey,
            IReadOnlyList<string> directories,
            IReadOnlyList<string> skillFiles)
        {
            var stamps = new List<PathStamp>(directories.Count * 2 + 8);
            foreach (var directory in directories)
            {
                stamps.Add(PathStamp.Read(directory, isDirectory: true));
                stamps.Add(PathStamp.Read(System.IO.Path.Combine(directory, ".gitignore"), isDirectory: false));
                AddLinkStamps(directory, stamps);
            }

            if (repository is not null)
            {
                // The ignore files of the repository that apply to the root from outside it: those of all the folders
                // above it, which costs a few more checks than finding where its working tree starts.
                for (var parent = System.IO.Path.GetDirectoryName(root); parent is not null; parent = System.IO.Path.GetDirectoryName(parent))
                {
                    stamps.Add(PathStamp.Read(System.IO.Path.Combine(parent, ".gitignore"), isDirectory: false));
                }

                if (repository.InfoExcludePath is { Length: > 0 } infoExclude)
                {
                    stamps.Add(PathStamp.Read(infoExclude, isDirectory: false));
                }

                if (repository.GlobalExcludePath is { Length: > 0 } globalExclude)
                {
                    stamps.Add(PathStamp.Read(globalExclude, isDirectory: false));
                }
            }

            return new RootWalk(repositoryKey, skillFiles, [.. stamps]);
        }

        // The links in a folder, broken ones included, which the walk skips without telling: a folder or a file that
        // appears where one leads, or one that leads elsewhere, leaves the folder of the link as it was.
        private static void AddLinkStamps(string directory, List<PathStamp> stamps)
        {
            var links = new FileSystemEnumerable<string>(
                directory,
                static (ref FileSystemEntry entry) => entry.ToFullPath(),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, RecurseSubdirectories = false })
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0,
            };
            foreach (var link in links)
            {
                stamps.Add(PathStamp.ReadLink(link));
            }
        }

        // Whether all it read last changed before that time: what changed later may have changed while it was read.
        public bool SettledBefore(DateTime timeUtc)
        {
            foreach (var stamp in stamps)
            {
                if (stamp.LastWriteTimeUtc >= timeUtc) return false;
            }

            return true;
        }

        public bool IsCurrent()
        {
            try
            {
                foreach (var stamp in stamps)
                {
                    if (!stamp.IsCurrent()) return false;
                }

                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
    }
}


