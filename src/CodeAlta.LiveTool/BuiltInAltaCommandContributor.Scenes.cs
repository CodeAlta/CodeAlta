using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Scenes;
using CodeAlta.Core.IO;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.LiveTool;

/// <summary>
/// The <c>alta scene</c> commands: inspect, validate, author, preview, capture, apply, and skill-export customizable
/// session scenes in CodeAlta Desktop.
/// </summary>
internal sealed partial class BuiltInAltaCommandContributor
{
    private static readonly AltaCommandPolicy[] ScenePolicies =
    [
        Read("scene list"),
        Read("scene show"),
        Read("scene current"),
        Read("scene validate"),
        Mutating("scene create"),
        Mutating("scene update"),
        Mutating("scene asset set"),
        Mutating("scene capture"),
        Disruptive("scene delete"),
        Mutating("scene preview"),
        Mutating("scene apply"),
        Mutating("scene motion"),
        Mutating("scene export"),
        Mutating("scene import"),
    ];

    private static Command CreateSceneCommand(AltaCommandContext context)
    {
        var group = Group("scene", "Inspect, author, preview, capture, and share customizable session scenes (Desktop only).");

        // alta scene list
        string? listScope = null, listSpace = null, listProject = null, listCategory = null;
        var listAnimated = false;
        var listDetailed = false;
        var list = Leaf("list", "List available session scenes across built-in, global, space, project, and skill scopes.");
        list.Add("scope=", "Filter scope: all, builtin, global, space, project, or skill.", v => listScope = v);
        list.Add("space=", "Space id. Defaults to the calling session's space.", v => listSpace = v);
        list.Add("project=", "Project id, slug, or path. Defaults to the calling session's project.", v => listProject = v);
        list.Add("category=", "Filter category: scenic, illustrated, shader, minimal, or custom.", v => listCategory = v);
        list.Add("animated", "Show only scenes with an animated shader layer.", _ => listAnimated = true);
        list.Add("detailed", "Return one record per scene instead of compact refs.", _ => listDetailed = true);
        list.Add((_, _) => HandleSceneListAsync(context, listScope, listSpace, listProject, listCategory, listAnimated, listDetailed));
        group.Add(list);

        // alta scene show <ref>
        string? showRef = null, showSpace = null, showProject = null;
        var includeFiles = false;
        var show = Leaf("show", "Show the full descriptor, assets, and trust state of a scene.");
        show.Add("<ref>", "Qualified scene reference (e.g. builtin:sky-lanterns) or scene id.", v => showRef = v);
        show.Add("space=", "Space id.", v => showSpace = v);
        show.Add("project=", "Project id, slug, or path.", v => showProject = v);
        show.Add("include-files", "Include resolved asset file paths and sizes (for studying built-in or user samples).", _ => includeFiles = true);
        show.Add((_, _) => HandleSceneShowAsync(context, showRef, showSpace, showProject, includeFiles));
        group.Add(show);

        // alta scene current
        string? curSession = null, curSpace = null, curProject = null;
        var current = Leaf("current", "Show the effective resolved scene, theme, surface opacity, and motion state.");
        current.Add("session=", "Session id. Defaults to the calling session.", v => curSession = v);
        current.Add("space=", "Space id.", v => curSpace = v);
        current.Add("project=", "Project id, slug, or path.", v => curProject = v);
        current.Add((_, _) => HandleSceneCurrentAsync(context, curSession, curSpace, curProject));
        group.Add(current);

        // alta scene validate <ref>
        string? valRef = null, valSpace = null, valProject = null;
        var validate = Leaf("validate", "Validate a scene's descriptor, assets, SVG allowlist, and GLSL static pre-check.");
        validate.Add("<ref>", "Scene reference to validate.", v => valRef = v);
        validate.Add("space=", "Space id.", v => valSpace = v);
        validate.Add("project=", "Project id, slug, or path.", v => valProject = v);
        validate.Add((_, _) => HandleSceneValidateAsync(context, valRef, valSpace, valProject));
        group.Add(validate);

        // alta scene create <id>
        string? createId = null, createScope = null, createSpace = null, createProject = null, createFrom = null;
        var createStdin = false;
        var create = Leaf("create", "Create a new staged scene folder in global, space, or project scope.");
        create.Add("<id>", "Lowercase scene id (1-64 ASCII letters, digits, dots, hyphens, underscores).", v => createId = v);
        create.Add("scope=", "Target scope: global, space, or project.", v => createScope = v);
        create.Add("space=", "Space id (for space scope).", v => createSpace = v);
        create.Add("project=", "Project id, slug, or path (for project scope).", v => createProject = v);
        create.Add("from=", "Optional scene reference to clone as a starting point (e.g. builtin:northern-lights).", v => createFrom = v);
        create.Add("stdin", "Read the initial scene.json descriptor from stdin.", _ => createStdin = true);
        create.Add((_, _) => HandleSceneCreateAsync(context, createId, createScope, createSpace, createProject, createFrom, createStdin));
        group.Add(create);

        // alta scene update <ref> --stdin
        string? updRef = null, updSpace = null, updProject = null;
        var updStdin = false;
        var update = Leaf("update", "Replace and validate scene.json for an editable scene.");
        update.Add("<ref>", "Editable scene reference.", v => updRef = v);
        update.Add("space=", "Space id.", v => updSpace = v);
        update.Add("project=", "Project id, slug, or path.", v => updProject = v);
        update.Add("stdin", "Read the updated scene.json JSON from stdin.", _ => updStdin = true);
        update.Add((_, _) => HandleSceneUpdateAsync(context, updRef, updSpace, updProject, updStdin));
        group.Add(update);

        // alta scene asset set <ref>
        var assetGroup = Group("asset", "Manage validated assets inside an editable scene folder.");
        string? assetRef = null, assetRole = null, assetFrom = null, assetName = null, assetSpace = null, assetProject = null;
        var assetStdin = false;
        var assetSet = Leaf("set", "Validate and copy an image, mask, shader, or preview asset into an editable scene.");
        assetSet.Add("<ref>", "Editable scene reference.", v => assetRef = v);
        assetSet.Add("role=", "Asset role: image, mask, shader, or preview.", v => assetRole = v);
        assetSet.Add("from=", "Path to a local file to ingest (checked against workspace bounds).", v => assetFrom = v);
        assetSet.Add("name=", "Relative file name inside the scene folder (e.g. backdrop.svg or shader.frag).", v => assetName = v);
        assetSet.Add("space=", "Space id.", v => assetSpace = v);
        assetSet.Add("project=", "Project id, slug, or path.", v => assetProject = v);
        assetSet.Add("stdin", "Read UTF-8 text asset (.svg, .frag, .glsl) from stdin.", _ => assetStdin = true);
        assetSet.Add((_, _) => HandleSceneAssetSetAsync(context, assetRef, assetRole, assetFrom, assetName, assetSpace, assetProject, assetStdin));
        assetGroup.Add(assetSet);
        group.Add(assetGroup);

        // alta scene capture <ref>
        string? capRef = null, capTime = null, capWidth = null, capHeight = null, capSpace = null, capProject = null;
        var capture = Leaf("capture", "Render a deterministic preview.webp thumbnail for an editable scene.");
        capture.Add("<ref>", "Editable scene reference.", v => capRef = v);
        capture.Add("time=", "Shader u_time in seconds (defaults to scene stillTime).", v => capTime = v);
        capture.Add("width=", "Thumbnail width in pixels (160-1280, default 480).", v => capWidth = v);
        capture.Add("height=", "Thumbnail height in pixels (90-720, default 270).", v => capHeight = v);
        capture.Add("space=", "Space id.", v => capSpace = v);
        capture.Add("project=", "Project id, slug, or path.", v => capProject = v);
        capture.Add((_, _) => HandleSceneCaptureAsync(context, capRef, capTime, capWidth, capHeight, capSpace, capProject));
        group.Add(capture);

        // alta scene delete <ref>
        string? delRef = null, delSpace = null, delProject = null;
        var delete = Leaf("delete", "Delete an editable scene folder (global, space, or project).");
        delete.Add("<ref>", "Editable scene reference.", v => delRef = v);
        delete.Add("space=", "Space id.", v => delSpace = v);
        delete.Add("project=", "Project id, slug, or path.", v => delProject = v);
        delete.Add((_, _) => HandleSceneDeleteAsync(context, delRef, delSpace, delProject));
        group.Add(delete);

        // alta scene preview <ref|none>
        string? prevRef = null, prevSession = null, prevSpace = null, prevProject = null;
        var preview = Leaf("preview", "Preview a trusted scene ephemerally in one session tab without changing saved settings.");
        preview.Add("<ref>", "Qualified scene ref, 'none' to clear preview, or 'default' to clear preview.", v => prevRef = v);
        preview.Add("session=", "Session id. Defaults to the calling session.", v => prevSession = v);
        preview.Add("space=", "Space id.", v => prevSpace = v);
        preview.Add("project=", "Project id, slug, or path.", v => prevProject = v);
        preview.Add((_, _) => HandleScenePreviewAsync(context, prevRef, prevSession, prevSpace, prevProject));
        group.Add(preview);

        // alta scene apply <ref|none|inherit>
        string? appRef = null, appScope = null, appSpace = null, appProject = null;
        string? appMatchTheme = null, appTimelineOpacity = null, appPromptOpacity = null;
        var appRepo = false;
        var apply = Leaf("apply", "Persist a scene selection for global, space, or project scope. Only when the user asks for it.");
        apply.Add("<ref>", "Scene reference, 'none' to disable, or 'inherit' to clear a space/project override.", v => appRef = v);
        apply.Add("scope=", "Target scope: global, space, or project.", v => appScope = v);
        apply.Add("space=", "Space id (for space scope).", v => appSpace = v);
        apply.Add("project=", "Project id, slug, or path (for project scope).", v => appProject = v);
        apply.Add("match-theme=", "Match scene's preferred theme: true or false.", v => appMatchTheme = v);
        apply.Add("timeline-opacity=", "Timeline opacity 30-100, or 'scene' to use scene defaults.", v => appTimelineOpacity = v);
        apply.Add("prompt-opacity=", "Prompt opacity 45-100, or 'scene' to use scene defaults.", v => appPromptOpacity = v);
        apply.Add("repo", "For project scope: save to .alta/config.toml instead of personal project preferences.", _ => appRepo = true);
        apply.Add((_, _) => HandleSceneApplyAsync(context, appRef, appScope, appSpace, appProject, appMatchTheme, appTimelineOpacity, appPromptOpacity, appRepo));
        group.Add(apply);

        // alta scene motion <auto|on|off>
        string? motionVal = null;
        var motion = Leaf("motion", "Set global scene animation mode (auto, on, or off). Only when the user asks for it.");
        motion.Add("<mode>", "Motion mode: auto (follow OS reduced motion), on (always animate), or off (paused).", v => motionVal = v);
        motion.Add((_, _) => HandleSceneMotionAsync(context, motionVal));
        group.Add(motion);

        // alta scene export <ref> --to-skill <name>
        string? expRef = null, expSkill = null, expScope = null, expSpace = null, expProject = null;
        var export = Leaf("export", "Package a scene into a shareable CodeAlta skill folder (<skills>/<name>/scenes/<id>/).");
        export.Add("<ref>", "Scene reference to export.", v => expRef = v);
        export.Add("to-skill=", "Target skill folder name.", v => expSkill = v);
        export.Add("scope=", "Where to place the skill: global (default) or project.", v => expScope = v);
        export.Add("space=", "Space id.", v => expSpace = v);
        export.Add("project=", "Project id, slug, or path.", v => expProject = v);
        export.Add((_, _) => HandleSceneExportAsync(context, expRef, expSkill, expScope, expSpace, expProject));
        group.Add(export);

        // alta scene import <source-ref> --scope ...
        string? impRef = null, impScope = null, impId = null, impSpace = null, impProject = null;
        var import = Leaf("import", "Copy a scene (from a skill or built-in) into an editable global, space, or project scope.");
        import.Add("<ref>", "Source scene reference (e.g. skill:my-pack/rain or builtin:sky-lanterns).", v => impRef = v);
        import.Add("scope=", "Target scope: global, space, or project.", v => impScope = v);
        import.Add("id=", "Optional new scene id in the target scope.", v => impId = v);
        import.Add("space=", "Space id.", v => impSpace = v);
        import.Add("project=", "Project id, slug, or path.", v => impProject = v);
        import.Add((_, _) => HandleSceneImportAsync(context, impRef, impScope, impId, impSpace, impProject));
        group.Add(import);

        AddHelpText(
            group,
            "Use `alta scene preview` to demonstrate a newly created scene in your own session tab without modifying user settings. Use `alta scene apply` and `alta scene motion` only when the user asks.",
            "Built-in scenes are discoverable live with `alta scene list --scope builtin` and `alta scene show builtin:<id> --include-files`.",
            "Examples: `alta scene list --scope builtin`; `alta scene show builtin:northern-lights --include-files`; `alta scene create dusk --scope project --from builtin:mountain-sunset`.");

        return group;
    }

    private static bool TryGetScenes(AltaCommandContext context, out IAltaScenes scenes)
    {
        scenes = context.Services.Get<IAltaScenes>()!;
        if (scenes is not null) return true;
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable,
            "Scene commands require CodeAlta Desktop.");
        return false;
    }

    private static async ValueTask<(string? SpaceId, string? ProjectId, int? ErrorCode)> ResolveSceneScopeContextAsync(
        AltaCommandContext context,
        string? explicitSpace,
        string? explicitProject)
    {
        var callerSpace = await ResolveCallerSpaceIdAsync(context).ConfigureAwait(false);
        var spaceId = NormalizeOptionalText(explicitSpace) ?? callerSpace;
        if (callerSpace is not null && !string.Equals(spaceId, callerSpace, StringComparison.OrdinalIgnoreCase))
        {
            return (null, null, PermissionDenied(context, "space.notOwnSpace",
                $"This session belongs to space '{callerSpace}' and cannot access space '{spaceId}'."));
        }

        string? projectId = null;
        var projectRef = NormalizeOptionalText(explicitProject);
        if (projectRef is not null)
        {
            if (context.Services.Get<ProjectCatalog>() is { } projects)
            {
                var all = await projects.LoadAsync(context.CancellationToken).ConfigureAwait(false);
                var match = all.FirstOrDefault(p =>
                    string.Equals(p.Id, projectRef, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Slug, projectRef, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Name, projectRef, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFullPath(p.ProjectPath), TryFullPath(projectRef),
                        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                if (match is null)
                {
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "project.notFound", AltaExitCodes.NotFound,
                        $"No project matched '{projectRef}'.");
                    return (null, null, AltaExitCodes.NotFound);
                }

                if (callerSpace is not null && !string.Equals(callerSpace, SpaceDescriptor.DefaultId, StringComparison.Ordinal)
                    && !match.Spaces.Contains(callerSpace, StringComparer.OrdinalIgnoreCase))
                {
                    return (null, null, PermissionDenied(context, "space.notOwnSpace",
                        $"Project '{match.DisplayName}' is not in this session's space '{callerSpace}'."));
                }

                projectId = match.Id;
            }
            else
            {
                projectId = projectRef;
            }
        }
        else
        {
            projectId = NormalizeOptionalText(context.Caller.SourceProjectId);
        }

        return (spaceId, projectId, null);
    }

    private static async ValueTask<string?> ResolveCallerSpaceIdAsync(AltaCommandContext context)
    {
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not { } callerSessionId) return null;
        if (context.Services.Get<Orchestration.Runtime.SessionRuntimeService>() is not { } runtime) return null;
        return await runtime.GetSessionSpaceIdAsync(callerSessionId, context.CancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<int> HandleSceneListAsync(
        AltaCommandContext context, string? scopeFilter, string? spaceArg, string? projectArg, string? category, bool animatedOnly, bool detailed)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;

        SceneScope? parsedScope = null;
        if (NormalizeOptionalText(scopeFilter) is { } sf && !sf.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (!SceneRef.TryParseScope(sf, out var sc))
                return UsageError(context, "usage.invalidScope", "--scope must be all, builtin, global, space, project, or skill.", "alta scene list");
            parsedScope = sc;
        }

        var cat = NormalizeOptionalText(category)?.ToLowerInvariant();
        if (cat is not null && !SceneCategories.All.Contains(cat))
            return UsageError(context, "usage.invalidCategory", $"--category must be one of: {string.Join(", ", SceneCategories.All.Order(StringComparer.Ordinal))}.", "alta scene list");

        var listing = await scenes.ListAsync(spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        var filtered = listing.Scenes.Where(s =>
            (!parsedScope.HasValue || s.Scope == parsedScope.Value)
            && (cat is null || string.Equals(s.Descriptor.Category, cat, StringComparison.Ordinal))
            && (!animatedOnly || s.Descriptor.IsAnimated)).ToArray();

        if (!detailed)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.scene.refs",
                version = 1,
                correlationId = context.CorrelationId,
                count = filtered.Length,
                sceneRefs = filtered.Select(static s => s.Ref.Canonical).ToArray(),
                scenes = filtered.Select(static s => new
                {
                    @ref = s.Ref.Canonical,
                    name = s.Descriptor.Name,
                    scope = SceneRef.ScopeName(s.Scope),
                    category = s.Descriptor.Category,
                    animated = s.Descriptor.IsAnimated,
                    preferredTheme = s.Descriptor.Appearance.PreferredTheme,
                    preferredColorScheme = s.Descriptor.Appearance.PreferredColorScheme,
                    trust = s.TrustStatus == SceneTrustStatus.Trusted ? "trusted" : "approval_required",
                }).ToArray(),
                problemCount = listing.Problems.Count,
            });
        }
        else
        {
            foreach (var s in filtered)
            {
                WriteSceneRecord(context, s, includeFiles: false);
            }
        }

        foreach (var p in listing.Problems)
        {
            AltaJsonlWriter.WriteWarning(context.Stderr, context.CorrelationId, "scene.invalidFolder",
                $"[{SceneRef.ScopeName(p.Scope)}] {p.SceneId}: {p.Message}");
        }

        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSceneShowAsync(
        AltaCommandContext context, string? reference, string? spaceArg, string? projectArg, bool includeFiles)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var refText = NormalizeOptionalText(reference);
        if (refText is null) return UsageError(context, "usage.missingRef", "Provide a scene reference (e.g. builtin:sky-lanterns).", "alta scene show");
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;

        var entry = await scenes.ResolveAsync(refText, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "scene.notFound", AltaExitCodes.NotFound,
                $"No scene matched '{refText}'.");
            return AltaExitCodes.NotFound;
        }

        WriteSceneRecord(context, entry, includeFiles);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSceneCurrentAsync(AltaCommandContext context, string? sessionArg, string? spaceArg, string? projectArg)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var sessionId = AppearanceSession(context, sessionArg);
        if (sessionId is not null
            && await RefuseSessionOfOtherSpaceAsync(context, sessionId, "inspect another space's session scene").ConfigureAwait(false) is { } crossSpace)
            return crossSpace;

        var (targetSpace, targetProject) = await ResolveTargetSessionContextAsync(context, sessionId, spaceArg, projectArg).ConfigureAwait(false);
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, targetSpace, targetProject).ConfigureAwait(false);
        if (err is { } code) return code;
        var snap = await scenes.GetCurrentAsync(sessionId, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.scene.current",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = snap.SessionId,
            spaceId = snap.SpaceId,
            projectId = snap.ProjectId,
            sceneRef = snap.SceneRef,
            sceneName = snap.SceneName,
            sceneSource = snap.SceneSource,
            unresolvedSceneRef = snap.UnresolvedSceneRef,
            unresolvedReason = snap.UnresolvedReason,
            matchSceneTheme = snap.MatchSceneTheme,
            theme = snap.Theme,
            darker = snap.Darker,
            colorScheme = snap.ColorScheme,
            motion = snap.Motion,
            customOpacity = snap.CustomOpacity,
            timelineOpacity = snap.TimelineOpacity,
            promptOpacity = snap.PromptOpacity,
            stateSource = snap.StateSource,
            viewLabel = snap.ViewLabel,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSceneValidateAsync(AltaCommandContext context, string? reference, string? spaceArg, string? projectArg)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var refText = NormalizeOptionalText(reference);
        if (refText is null) return UsageError(context, "usage.missingRef", "Provide a scene reference to validate.", "alta scene validate");
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;

        var entry = await scenes.ResolveAsync(refText, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            // Check if it appeared in Problems so we can report the exact validation errors!
            var listing = await scenes.ListAsync(spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
            var prob = listing.Problems.FirstOrDefault(p =>
                string.Equals(p.SceneId, refText, StringComparison.OrdinalIgnoreCase)
                || string.Equals($"{SceneRef.ScopeName(p.Scope)}:{p.SceneId}", refText, StringComparison.OrdinalIgnoreCase));
            if (prob is not null)
            {
                AltaJsonlWriter.WriteRecord(context.Stdout, new
                {
                    type = "alta.scene.validation",
                    version = 1,
                    correlationId = context.CorrelationId,
                    @ref = refText,
                    valid = false,
                    errors = new[] { prob.Message },
                    warnings = Array.Empty<string>(),
                });
                return AltaExitCodes.Failure;
            }

            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "scene.notFound", AltaExitCodes.NotFound,
                $"No scene matched '{refText}'.");
            return AltaExitCodes.NotFound;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.scene.validation",
            version = 1,
            correlationId = context.CorrelationId,
            @ref = entry.Ref.Canonical,
            valid = true,
            trust = entry.TrustStatus == SceneTrustStatus.Trusted ? "trusted" : "approval_required",
            customShaderSha256 = entry.CustomShaderSha256,
            errors = Array.Empty<string>(),
            warnings = entry.Warnings,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSceneCreateAsync(
        AltaCommandContext context, string? id, string? scopeArg, string? spaceArg, string? projectArg, string? fromRef, bool readStdin)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var normId = NormalizeOptionalText(id)?.ToLowerInvariant();
        if (normId is null || SceneRef.IdProblem(normId) is not null)
            return UsageError(context, "usage.invalidId", SceneRef.IdProblem(normId) ?? "Provide a valid scene id.", "alta scene create");
        if (!SceneRef.TryParseScope(scopeArg, out var scope) || scope is not (SceneScope.Global or SceneScope.Space or SceneScope.Project))
            return UsageError(context, "usage.invalidScope", "--scope must be global, space, or project.", "alta scene create");
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;

        SceneDescriptor? descriptor = null;
        if (readStdin)
        {
            var stdinText = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(stdinText))
                return UsageError(context, "usage.emptyStdin", "Provide a JSON scene descriptor on stdin.", "alta scene create");
            if (!SceneDescriptor.TryParse(Encoding.UTF8.GetBytes(stdinText), out descriptor, out var parseErrors))
                return UsageError(context, "scene.invalidDescriptor", string.Join("; ", parseErrors), "alta scene create");
        }

        var res = await scenes.CreateAsync(scope, normId, descriptor, NormalizeOptionalText(fromRef), spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        return WriteOperationResult(context, res, "alta.scene.created");
    }

    private static async ValueTask<int> HandleSceneUpdateAsync(
        AltaCommandContext context, string? reference, string? spaceArg, string? projectArg, bool readStdin)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var refText = NormalizeOptionalText(reference);
        if (refText is null) return UsageError(context, "usage.missingRef", "Provide a scene reference.", "alta scene update");
        if (!readStdin)
            return UsageError(context, "usage.missingStdin", "Pass --stdin with the updated scene.json JSON.", "alta scene update");
        var stdinText = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(stdinText))
            return UsageError(context, "usage.missingStdin", "Pass --stdin with the updated scene.json JSON.", "alta scene update");
        if (!SceneDescriptor.TryParse(Encoding.UTF8.GetBytes(stdinText), out var descriptor, out var parseErrors) || descriptor is null)
            return UsageError(context, "scene.invalidDescriptor", string.Join("; ", parseErrors), "alta scene update");

        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;
        var res = await scenes.UpdateAsync(refText, descriptor, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        return WriteOperationResult(context, res, "alta.scene.updated");
    }

    private static async ValueTask<int> HandleSceneAssetSetAsync(
        AltaCommandContext context, string? reference, string? roleArg, string? fromPath, string? fileName, string? spaceArg, string? projectArg, bool readStdin)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var refText = NormalizeOptionalText(reference);
        if (refText is null) return UsageError(context, "usage.missingRef", "Provide an editable scene reference.", "alta scene asset set");

        SceneAssetRole role;
        switch (NormalizeOptionalText(roleArg)?.ToLowerInvariant())
        {
            case "image": role = SceneAssetRole.Image; break;
            case "mask": role = SceneAssetRole.Mask; break;
            case "shader": role = SceneAssetRole.Shader; break;
            case "preview": role = SceneAssetRole.Preview; break;
            default: return UsageError(context, "usage.invalidRole", "--role must be image, mask, shader, or preview.", "alta scene asset set");
        }

        // Validate caller scope BEFORE touching the filesystem.
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;

        byte[] bytes;
        string targetName;
        if (readStdin)
        {
            var stdinText = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(stdinText))
                return UsageError(context, "usage.emptyStdin", "Provide asset text on stdin.", "alta scene asset set");
            targetName = NormalizeOptionalText(fileName) ?? (role == SceneAssetRole.Shader ? "shader.frag" : "backdrop.svg");
            bytes = Encoding.UTF8.GetBytes(stdinText);
        }
        else if (NormalizeOptionalText(fromPath) is { } src)
        {
            var workspaceRoot = await AltaSandboxGate.FolderOfCallerAsync(context).ConfigureAwait(false)
                ?? (projectId is not null && context.Services.Get<ProjectCatalog>() is { } projectCatalog
                    ? (await projectCatalog.GetByIdAsync(projectId, context.CancellationToken).ConfigureAwait(false))?.ProjectPath
                    : null)
                ?? context.Cwd;
            if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
                return PermissionDenied(context, "scene.workspaceRequired", "A valid workspace directory is required to ingest a local file.");

            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
            var resolved = Path.IsPathFullyQualified(src) ? Path.GetFullPath(src)
                : Path.GetFullPath(Path.Combine(fullRoot, src));
            var pathCmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
            if (!resolved.StartsWith(rootPrefix, pathCmp))
                return PermissionDenied(context, "scene.assetOutsideWorkspace", $"Source asset '{src}' must reside inside the workspace folder '{fullRoot}'.");

            try
            {
                LinkFreePath.Check(fullRoot, resolved);
            }
            catch (UnauthorizedAccessException ex)
            {
                return PermissionDenied(context, "scene.assetUnsafePath", ex.Message);
            }

            if (!File.Exists(resolved))
            {
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "scene.assetNotFound", AltaExitCodes.NotFound,
                    $"Source asset file '{src}' does not exist.");
                return AltaExitCodes.NotFound;
            }

            var max = SceneRasterInspector.MaxBytesFor(role);
            await using var fs = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length > max)
                return UsageError(context, "scene.assetTooLarge", $"File exceeds the {max / 1024} KiB limit for {role}.", "alta scene asset set");

            using var ms = new MemoryStream((int)Math.Min(fs.Length, max));
            var buffer = new byte[16 * 1024];
            long total = 0;
            while (true)
            {
                var read = await fs.ReadAsync(buffer, context.CancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > max)
                    return UsageError(context, "scene.assetTooLarge", $"File exceeds the {max / 1024} KiB limit for {role}.", "alta scene asset set");
                ms.Write(buffer, 0, read);
            }

            bytes = ms.ToArray();
            targetName = NormalizeOptionalText(fileName) ?? Path.GetFileName(resolved);
        }
        else
        {
            return UsageError(context, "usage.missingSource", "Provide --from <file> or --stdin.", "alta scene asset set");
        }

        var res = await scenes.SetAssetAsync(refText, role, targetName, bytes, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        return WriteOperationResult(context, res, "alta.scene.assetUpdated");
    }

    private static async ValueTask<int> HandleSceneCaptureAsync(
        AltaCommandContext context, string? reference, string? timeArg, string? widthArg, string? heightArg, string? spaceArg, string? projectArg)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        if (await CommandRefusalAsync(context, "capture scene previews with the host browser").ConfigureAwait(false) is { } refusal)
            return PermissionDenied(context, "scene.captureDenied", refusal);

        var refText = NormalizeOptionalText(reference);
        if (refText is null) return UsageError(context, "usage.missingRef", "Provide an editable scene reference.", "alta scene capture");

        double? time = null;
        if (NormalizeOptionalText(timeArg) is { } t)
        {
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedT) || parsedT is < 0 or > 600)
                return UsageError(context, "usage.invalidTime", "--time must be between 0 and 600 seconds.", "alta scene capture");
            time = parsedT;
        }

        var width = 480;
        if (NormalizeOptionalText(widthArg) is { } w)
        {
            if (!int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out width) || width is < 160 or > 1280)
                return UsageError(context, "usage.invalidWidth", "--width must be between 160 and 1280.", "alta scene capture");
        }

        var height = 270;
        if (NormalizeOptionalText(heightArg) is { } h)
        {
            if (!int.TryParse(h, NumberStyles.None, CultureInfo.InvariantCulture, out height) || height is < 90 or > 720)
                return UsageError(context, "usage.invalidHeight", "--height must be between 90 and 720.", "alta scene capture");
        }

        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;
        var res = await scenes.CapturePreviewAsync(refText, time, width, height, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        return WriteOperationResult(context, res, "alta.scene.captured");
    }

    private static async ValueTask<int> HandleSceneDeleteAsync(AltaCommandContext context, string? reference, string? spaceArg, string? projectArg)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var refText = NormalizeOptionalText(reference);
        if (refText is null) return UsageError(context, "usage.missingRef", "Provide an editable scene reference.", "alta scene delete");
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;
        var res = await scenes.DeleteAsync(refText, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        return WriteOperationResult(context, res, "alta.scene.deleted");
    }

    private static async ValueTask<int> HandleScenePreviewAsync(
        AltaCommandContext context, string? reference, string? sessionArg, string? spaceArg, string? projectArg)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var sessionId = AppearanceSession(context, sessionArg);
        if (sessionId is null)
            return UsageError(context, "usage.missingSession", "Name the session to preview with --session <id>.", "alta scene preview");
        if (await RefuseSessionOfOtherSpaceAsync(context, sessionId, "preview a scene in another space's session").ConfigureAwait(false) is { } crossSpace)
            return crossSpace;
        var refText = NormalizeOptionalText(reference);
        if (refText is null) return UsageError(context, "usage.missingRef", "Provide a scene ref, 'none', or 'default'.", "alta scene preview");

        var (targetSpace, targetProject) = await ResolveTargetSessionContextAsync(context, sessionId, spaceArg, projectArg).ConfigureAwait(false);
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, targetSpace, targetProject).ConfigureAwait(false);
        if (err is { } code) return code;
        var clear = refText.Equals("default", StringComparison.OrdinalIgnoreCase) || refText.Equals("reset", StringComparison.OrdinalIgnoreCase);
        var res = await scenes.PreviewSessionAsync(sessionId, clear ? null : refText, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        return WriteOperationResult(context, res, "alta.scene.previewed");
    }

    private static async ValueTask<(string? SpaceId, string? ProjectId)> ResolveTargetSessionContextAsync(
        AltaCommandContext context, string? sessionId, string? explicitSpace, string? explicitProject)
    {
        var space = NormalizeOptionalText(explicitSpace);
        var project = NormalizeOptionalText(explicitProject);
        if (sessionId is null || (space is not null && project is not null))
            return (space, project);

        if (context.Services.Get<CodeAlta.Orchestration.Runtime.SessionRuntimeService>() is { } runtime)
        {
            if (space is null)
                space = (await runtime.GetSessionSpaceAsync(sessionId, context.CancellationToken).ConfigureAwait(false))?.SpaceId;
            if (project is null)
            {
                var active = await runtime.TryGetActiveSessionDescriptorAsync(sessionId, context.CancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(active?.ProjectRef)) project = active.ProjectRef;
            }
        }

        return (space, project);
    }

    private static async ValueTask<int> HandleSceneApplyAsync(
        AltaCommandContext context, string? reference, string? scopeArg, string? spaceArg, string? projectArg,
        string? matchThemeArg, string? tlOpacityArg, string? prOpacityArg, bool repoConfig)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        if (!SceneRef.TryParseScope(scopeArg, out var scope) || scope is not (SceneScope.Global or SceneScope.Space or SceneScope.Project))
            return UsageError(context, "usage.invalidScope", "--scope must be global, space, or project.", "alta scene apply");
        var refText = NormalizeOptionalText(reference);
        if (refText is null)
            return UsageError(context, "usage.missingRef", "Provide a scene ref, 'none', or 'inherit'.", "alta scene apply");

        bool? matchTheme = null;
        if (NormalizeOptionalText(matchThemeArg) is { } mt)
        {
            if (!bool.TryParse(mt, out var b)) return UsageError(context, "usage.invalidBool", "--match-theme must be true or false.", "alta scene apply");
            matchTheme = b;
        }

        int? tlOpacity = null;
        var clearTlOpacity = false;
        if (NormalizeOptionalText(tlOpacityArg) is { } tl)
        {
            if (tl.Equals("scene", StringComparison.OrdinalIgnoreCase) || tl.Equals("default", StringComparison.OrdinalIgnoreCase))
                clearTlOpacity = true;
            else if (int.TryParse(tl, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                && n is >= ScopedAppearance.MinimumTimelineOpacity and <= ScopedAppearance.MaximumOpacity)
                tlOpacity = n;
            else
                return UsageError(context, "usage.invalidOpacity", $"--timeline-opacity must be {ScopedAppearance.MinimumTimelineOpacity}-{ScopedAppearance.MaximumOpacity} or 'scene'.", "alta scene apply");
        }

        int? prOpacity = null;
        var clearPrOpacity = false;
        if (NormalizeOptionalText(prOpacityArg) is { } pr)
        {
            if (pr.Equals("scene", StringComparison.OrdinalIgnoreCase) || pr.Equals("default", StringComparison.OrdinalIgnoreCase))
                clearPrOpacity = true;
            else if (int.TryParse(pr, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                && n is >= ScopedAppearance.MinimumPromptOpacity and <= ScopedAppearance.MaximumOpacity)
                prOpacity = n;
            else
                return UsageError(context, "usage.invalidOpacity", $"--prompt-opacity must be {ScopedAppearance.MinimumPromptOpacity}-{ScopedAppearance.MaximumOpacity} or 'scene'.", "alta scene apply");
        }

        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;

        // Global mutations route exclusively through IAltaSettings so they follow the single Undo-announced global policy.
        if (scope == SceneScope.Global)
        {
            if (context.Services.Get<IAltaSettings>() is not { } settings)
                return AltaExitCodes.ServiceUnavailable;
            if (refText.Equals("inherit", StringComparison.OrdinalIgnoreCase))
                return UsageError(context, "usage.invalidRef", "'inherit' is only valid for space or project scope; use 'none' for global.", "alta scene apply");

            string canonical;
            if (refText.Equals(ScopedAppearance.SceneNone, StringComparison.OrdinalIgnoreCase))
            {
                canonical = ScopedAppearance.SceneNone;
            }
            else
            {
                var resolved = await scenes.ResolveAsync(refText, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
                if (resolved is null)
                {
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "scene.notFound", AltaExitCodes.NotFound, $"No scene matched '{refText}'.");
                    return AltaExitCodes.NotFound;
                }

                if (resolved.TrustStatus == SceneTrustStatus.ApprovalRequired)
                    return PermissionDenied(context, "scene.approvalRequired", "This scene has an unapproved custom shader; approve it in Settings > Appearance > Scene first.");
                canonical = resolved.Ref.Canonical;
            }

            var origin = SettingsOrigin(context);
            var writes = new List<(string Id, JsonElement Value)>
            {
                ("appearance.scene", JsonSerializer.SerializeToElement(canonical)),
            };
            if (matchTheme.HasValue)
                writes.Add(("appearance.scene_match_theme", JsonSerializer.SerializeToElement(matchTheme.Value)));
            if ((clearTlOpacity || clearPrOpacity) && !tlOpacity.HasValue && !prOpacity.HasValue)
                writes.Add(("appearance.scene_custom_opacity", JsonSerializer.SerializeToElement(false)));
            if (tlOpacity.HasValue || prOpacity.HasValue)
                writes.Add(("appearance.scene_custom_opacity", JsonSerializer.SerializeToElement(true)));
            if (tlOpacity.HasValue)
                writes.Add(("appearance.scene_timeline_opacity", JsonSerializer.SerializeToElement(tlOpacity.Value)));
            if (prOpacity.HasValue)
                writes.Add(("appearance.scene_prompt_opacity", JsonSerializer.SerializeToElement(prOpacity.Value)));

            foreach (var (settingId, value) in writes)
            {
                var write = await settings.SetAsync(settingId, value, null, origin, context.CancellationToken).ConfigureAwait(false);
                if (write.Status != AltaSettingStatus.Ok)
                    return SettingsWriteFailure(context, write);
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.scene.applied",
                version = 1,
                correlationId = context.CorrelationId,
                scope = "global",
                sceneRef = canonical,
            });
            return AltaExitCodes.Success;
        }

        var clearToInherit = refText.Equals("inherit", StringComparison.OrdinalIgnoreCase);
        var res = await scenes.ApplyScopeAsync(scope, clearToInherit ? null : refText, clearToInherit, matchTheme, tlOpacity, prOpacity,
            clearTlOpacity, clearPrOpacity, spaceId, projectId, repoConfig, context.CancellationToken).ConfigureAwait(false);
        return WriteOperationResult(context, res, "alta.scene.applied");
    }

    private static async ValueTask<int> HandleSceneMotionAsync(AltaCommandContext context, string? modeArg)
    {
        if (context.Services.Get<IAltaSettings>() is not { } settings) return AltaExitCodes.ServiceUnavailable;
        var mode = NormalizeOptionalText(modeArg)?.ToLowerInvariant();
        if (mode is not ("auto" or "on" or "off"))
            return UsageError(context, "usage.invalidMotion", "Motion mode must be auto, on, or off.", "alta scene motion");

        var write = await settings.SetAsync("appearance.scene_motion", JsonSerializer.SerializeToElement(mode), null, SettingsOrigin(context), context.CancellationToken).ConfigureAwait(false);
        if (write.Status != AltaSettingStatus.Ok) return SettingsWriteFailure(context, write);

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.scene.motion",
            version = 1,
            correlationId = context.CorrelationId,
            motion = mode,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSceneExportAsync(
        AltaCommandContext context, string? reference, string? skillName, string? scopeArg, string? spaceArg, string? projectArg)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var refText = NormalizeOptionalText(reference);
        var skill = NormalizeOptionalText(skillName);
        if (refText is null) return UsageError(context, "usage.missingRef", "Provide a scene reference to export.", "alta scene export");
        if (skill is null || !SceneRef.IsValidOwner(skill))
            return UsageError(context, "usage.invalidSkill", "Provide a valid --to-skill <skill-name>.", "alta scene export");

        var projectScope = string.Equals(NormalizeOptionalText(scopeArg), "project", StringComparison.OrdinalIgnoreCase);
        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;

        var res = await scenes.ExportToSkillAsync(refText, skill, projectScope, spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, res.ErrorCode ?? "scene.exportFailed", AltaExitCodes.Failure,
                res.Message ?? "Failed to export scene to skill.");
            return AltaExitCodes.Failure;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.scene.exported",
            version = 1,
            correlationId = context.CorrelationId,
            skillName = res.SkillName,
            skillFolder = res.SkillFolder,
            sceneFolder = res.SceneFolder,
            skillSceneRef = res.SkillSceneRef,
            createdSkillDoc = res.CreatedSkillDoc,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSceneImportAsync(
        AltaCommandContext context, string? sourceRef, string? scopeArg, string? targetId, string? spaceArg, string? projectArg)
    {
        if (!TryGetScenes(context, out var scenes)) return AltaExitCodes.ServiceUnavailable;
        var src = NormalizeOptionalText(sourceRef);
        if (src is null) return UsageError(context, "usage.missingRef", "Provide a source scene reference to import.", "alta scene import");
        if (!SceneRef.TryParseScope(scopeArg, out var scope) || scope is not (SceneScope.Global or SceneScope.Space or SceneScope.Project))
            return UsageError(context, "usage.invalidScope", "--scope must be global, space, or project.", "alta scene import");

        var (spaceId, projectId, err) = await ResolveSceneScopeContextAsync(context, spaceArg, projectArg).ConfigureAwait(false);
        if (err is { } code) return code;
        var res = await scenes.ImportAsync(src, scope, NormalizeOptionalText(targetId), spaceId, projectId, context.CancellationToken).ConfigureAwait(false);
        return WriteOperationResult(context, res, "alta.scene.imported");
    }

    private static void WriteSceneRecord(AltaCommandContext context, SceneCatalogEntry s, bool includeFiles)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.scene",
            version = 1,
            correlationId = context.CorrelationId,
            @ref = s.Ref.Canonical,
            id = s.Id,
            scope = SceneRef.ScopeName(s.Scope),
            scopeOwner = s.ScopeOwner,
            editable = s.IsEditable,
            inherited = s.IsInherited,
            trust = s.TrustStatus == SceneTrustStatus.Trusted ? "trusted" : "approval_required",
            contentStamp = s.ContentStamp,
            customShaderSha256 = s.CustomShaderSha256,
            name = s.Descriptor.Name,
            description = s.Descriptor.Description,
            author = s.Descriptor.Author,
            category = s.Descriptor.Category,
            tags = s.Descriptor.Tags,
            preview = s.Descriptor.Preview,
            fill = s.Descriptor.Fill,
            appearance = s.Descriptor.Appearance,
            surface = s.Descriptor.Surface,
            image = s.Descriptor.Image,
            shader = s.Descriptor.Shader,
            warnings = s.Warnings.Count > 0 ? s.Warnings : null,
            folderPath = includeFiles ? s.FolderPath : null,
            files = includeFiles ? s.Assets.Values.Select(static a => new
            {
                role = a.Role.ToString().ToLowerInvariant(),
                relativePath = a.RelativePath,
                fullPath = a.FullPath,
                contentType = a.ContentType,
                bytes = a.Length,
                sha256 = a.Sha256,
            }).ToArray() : null,
        });
    }

    private static int WriteOperationResult(AltaCommandContext context, AltaSceneOperationResult res, string recordType)
    {
        if (!res.Succeeded)
        {
            var exit = res.ExitCode ?? (res.ErrorCode?.EndsWith("notFound", StringComparison.OrdinalIgnoreCase) == true
                ? AltaExitCodes.NotFound
                : res.ErrorCode?.EndsWith("Denied", StringComparison.OrdinalIgnoreCase) == true || res.ErrorCode == "scene.approvalRequired"
                    ? AltaExitCodes.PolicyDenied
                    : AltaExitCodes.Failure);
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, res.ErrorCode ?? "scene.failed", exit,
                res.Message ?? "Scene operation failed.");
            return exit;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = recordType,
            version = 1,
            correlationId = context.CorrelationId,
            @ref = res.Entry?.Ref.Canonical,
            name = res.Entry?.Descriptor.Name,
            trust = res.Entry is null ? null : res.Entry.TrustStatus == SceneTrustStatus.Trusted ? "trusted" : "approval_required",
            detail = res.Detail,
        });
        return AltaExitCodes.Success;
    }

    private static AltaSettingOrigin SettingsOrigin(AltaCommandContext context)
        => new(context.Caller.Kind.ToString().ToLowerInvariant(), context.Caller.SourceSessionId, context.Caller.SourceAgentId);

    private static int SettingsWriteFailure(AltaCommandContext context, AltaSettingWrite write)
    {
        var exit = write.Status switch
        {
            AltaSettingStatus.ReadOnly => AltaExitCodes.PolicyDenied,
            AltaSettingStatus.NotFound => AltaExitCodes.NotFound,
            AltaSettingStatus.Unavailable => AltaExitCodes.ServiceUnavailable,
            _ => AltaExitCodes.Failure,
        };
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, $"settings.{write.Status.ToString().ToLowerInvariant()}", exit,
            write.Message ?? "Setting update was refused.");
        return exit;
    }

    private static string? TryFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return null; }
    }
}
