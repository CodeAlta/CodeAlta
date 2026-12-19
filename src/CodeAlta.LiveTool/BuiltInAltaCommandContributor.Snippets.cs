using System.Globalization;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Snippets;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.CommandLine;

namespace CodeAlta.LiveTool;

internal sealed partial class BuiltInAltaCommandContributor
{
    private static readonly AltaCommandPolicy[] SnippetPolicies =
    [
        Read("snippet list", supportsCatalogOnlyContext: true),
        Read("snippet show", supportsCatalogOnlyContext: true),
        Mutating("snippet create", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("snippet update", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("snippet move", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Disruptive("snippet delete"),
    ];

    private static Command CreateSnippetCommand(AltaCommandContext context)
    {
        var group = Group("snippet", "List, inspect, create, update, move, and delete reusable prompt snippets across project, space, and global scopes.");
        group.Add(CreateSnippetListCommand(context));
        group.Add(CreateSnippetShowCommand(context));
        group.Add(CreateSnippetCreateCommand(context));
        group.Add(CreateSnippetUpdateCommand(context));
        group.Add(CreateSnippetMoveCommand(context));
        group.Add(CreateSnippetDeleteCommand(context));
        AddHelpText(
            group,
            "Snippets are Markdown files with YAML frontmatter in `<project>/.alta/snippets/`, `~/.alta/snippets/spaces/<spaceId>/`, and `~/.alta/snippets/global/`.",
            "Shortcut slots 1-9 (`Ctrl+1`..`Ctrl+9`) resolve with precedence `project > space > global`.",
            "Examples: `alta snippet list`, `alta snippet show review`, `alta snippet create --title \"Review diff\" --shortcut 1 --stdin`, `alta snippet move review --to global`.");
        return group;
    }

    private static Command CreateSnippetListCommand(AltaCommandContext context)
    {
        string? scopeText = null, projectRef = null, spaceId = null;
        var includeBody = false;
        var command = Leaf("list", "List prompt snippets with effective shortcut resolution (`project > space > global`).");
        command.Add("scope=", "Optional scope filter: `project`, `space`, or `global`.", value => scopeText = value);
        command.Add("project=", "Optional project id, name, or registered folder.", value => projectRef = value);
        command.Add("space=", "Optional space id.", value => spaceId = value);
        command.Add("body", "Include full snippet body text on each record.", _ => includeBody = true);
        command.Add(async (_, _) => await HandleSnippetListAsync(context, scopeText, projectRef, spaceId, includeBody).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSnippetShowCommand(AltaCommandContext context)
    {
        string? id = null, scopeText = null, projectRef = null, spaceId = null;
        var command = Leaf("show", "Show the full metadata and body of a prompt snippet by id.");
        command.Add("<id>", "Snippet id (slug without `.md`).", value => id = value);
        command.Add("scope=", "Optional scope hint: `project`, `space`, or `global`. Nearest scope wins when omitted.", value => scopeText = value);
        command.Add("project=", "Optional project id, name, or registered folder.", value => projectRef = value);
        command.Add("space=", "Optional space id.", value => spaceId = value);
        command.Add(async (_, _) => await HandleSnippetShowAsync(context, id, scopeText, projectRef, spaceId).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSnippetCreateCommand(AltaCommandContext context)
    {
        string? title = null, scopeText = null, id = null, shortcutText = null, projectRef = null, spaceId = null, text = null;
        var replaceShortcut = false;
        var useStdin = false;
        var command = Leaf("create", "Create a new prompt snippet.");
        command.Add("title=", "Short snippet title (1-80 characters).", value => title = value);
        command.Add("scope=", "Target scope: `project` (default when in a project), `space`, or `global`.", value => scopeText = value);
        command.Add("id=", "Optional explicit slug id (lowercase letters, digits, hyphens).", value => id = value);
        command.Add("shortcut=", "Optional shortcut slot `1`-`9` (Ctrl+1..Ctrl+9).", value => shortcutText = value);
        command.Add("replace-shortcut", "Clear the shortcut from another snippet in the same scope if already taken.", _ => replaceShortcut = true);
        command.Add("project=", "Optional project id, name, or registered folder.", value => projectRef = value);
        command.Add("space=", "Optional space id.", value => spaceId = value);
        command.Add("text=", "Snippet body text (mutually exclusive with `--stdin`).", value => text = value);
        command.Add("stdin", "Read snippet body text from stdin.", _ => useStdin = true);
        command.Add(async (_, _) => await HandleSnippetCreateAsync(context, title, scopeText, id, shortcutText, replaceShortcut, projectRef, spaceId, text, useStdin).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSnippetUpdateCommand(AltaCommandContext context)
    {
        string? id = null, scopeText = null, title = null, shortcutText = null, projectRef = null, spaceId = null, text = null;
        var replaceShortcut = false;
        var useStdin = false;
        var command = Leaf("update", "Update an existing prompt snippet (partial update keeps omitted fields).");
        command.Add("<id>", "Snippet id to update.", value => id = value);
        command.Add("scope=", "Optional scope hint: `project`, `space`, or `global`. Nearest scope wins when omitted.", value => scopeText = value);
        command.Add("title=", "Updated title (1-80 characters).", value => title = value);
        command.Add("shortcut=", "Updated shortcut slot `1`-`9`, or `none` to clear it.", value => shortcutText = value);
        command.Add("replace-shortcut", "Clear the shortcut from another snippet in the same scope if already taken.", _ => replaceShortcut = true);
        command.Add("project=", "Optional project id, name, or registered folder.", value => projectRef = value);
        command.Add("space=", "Optional space id.", value => spaceId = value);
        command.Add("text=", "Updated body text (mutually exclusive with `--stdin`).", value => text = value);
        command.Add("stdin", "Read updated body text from stdin.", _ => useStdin = true);
        command.Add(async (_, _) => await HandleSnippetUpdateAsync(context, id, scopeText, title, shortcutText, replaceShortcut, projectRef, spaceId, text, useStdin).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSnippetMoveCommand(AltaCommandContext context)
    {
        string? id = null, toText = null, fromText = null, projectRef = null, spaceId = null;
        var replaceShortcut = false;
        var command = Leaf("move", "Move a prompt snippet to another scope (`project`, `space`, or `global`).");
        command.Add("<id>", "Snippet id to move.", value => id = value);
        command.Add("to=", "Destination scope: `project`, `space`, or `global`.", value => toText = value);
        command.Add("from=", "Optional source scope hint: `project`, `space`, or `global`.", value => fromText = value);
        command.Add("replace-shortcut", "Clear the shortcut from another snippet in the target scope if already taken.", _ => replaceShortcut = true);
        command.Add("project=", "Optional project id, name, or registered folder.", value => projectRef = value);
        command.Add("space=", "Optional space id.", value => spaceId = value);
        command.Add(async (_, _) => await HandleSnippetMoveAsync(context, id, toText, fromText, replaceShortcut, projectRef, spaceId).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSnippetDeleteCommand(AltaCommandContext context)
    {
        string? id = null, scopeText = null, projectRef = null, spaceId = null;
        var command = Leaf("delete", "Delete a prompt snippet.");
        command.Add("<id>", "Snippet id to delete.", value => id = value);
        command.Add("scope=", "Optional scope hint: `project`, `space`, or `global`. Nearest scope wins when omitted.", value => scopeText = value);
        command.Add("project=", "Optional project id, name, or registered folder.", value => projectRef = value);
        command.Add("space=", "Optional space id.", value => spaceId = value);
        command.Add(async (_, _) => await HandleSnippetDeleteAsync(context, id, scopeText, projectRef, spaceId).ConfigureAwait(false));
        return command;
    }

    private static async Task<int> HandleSnippetListAsync(
        AltaCommandContext context,
        string? scopeText,
        string? projectRef,
        string? spaceIdArg,
        bool includeBody)
    {
        const string CommandPath = "alta snippet list";
        if (!TryGetSnippetCatalog(context, out var catalog)) return AltaExitCodes.ServiceUnavailable;
        if (!TryParseOptionalSnippetScope(scopeText, out var scopeFilter))
        {
            return UsageError(context, "usage.invalidScope", "--scope must be `project`, `space`, or `global`.", CommandPath);
        }

        var (ok, projectPath, inheritedPaths, spaceId, errorCode) = await ResolveSnippetContextAsync(context, projectRef, spaceIdArg).ConfigureAwait(false);
        if (!ok) return errorCode;

        var items = catalog.List(projectPath, spaceId, inheritedPaths);
        if (scopeFilter is { } filter)
        {
            items = [.. items.Where(s => s.Scope == filter)];
        }

        foreach (var item in items)
        {
            WriteSnippetRecord(context, item, includeBody);
        }

        return AltaExitCodes.Success;
    }

    private static async Task<int> HandleSnippetShowAsync(
        AltaCommandContext context,
        string? id,
        string? scopeText,
        string? projectRef,
        string? spaceIdArg)
    {
        const string CommandPath = "alta snippet show";
        if (!TryGetSnippetCatalog(context, out var catalog)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(id) is not { } normalizedId)
        {
            return UsageError(context, "usage.missingId", "Provide the snippet id to show.", CommandPath);
        }

        if (!TryParseOptionalSnippetScope(scopeText, out var scopeFilter))
        {
            return UsageError(context, "usage.invalidScope", "--scope must be `project`, `space`, or `global`.", CommandPath);
        }

        var (ok, projectPath, inheritedPaths, spaceId, errorCode) = await ResolveSnippetContextAsync(context, projectRef, spaceIdArg).ConfigureAwait(false);
        if (!ok) return errorCode;

        var found = catalog.Find(normalizedId, scopeFilter, projectPath, spaceId, inheritedPaths);
        if (found is null)
        {
            return NotFound(context, "snippet.notFound", $"Snippet '{normalizedId}' was not found.");
        }

        WriteSnippetRecord(context, found, includeBody: true);
        return AltaExitCodes.Success;
    }

    private static async Task<int> HandleSnippetCreateAsync(
        AltaCommandContext context,
        string? title,
        string? scopeText,
        string? id,
        string? shortcutText,
        bool replaceShortcut,
        string? projectRef,
        string? spaceIdArg,
        string? text,
        bool useStdin)
    {
        const string CommandPath = "alta snippet create";
        if (!TryGetSnippetCatalog(context, out var catalog)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(title) is not { } normalizedTitle)
        {
            return UsageError(context, "usage.missingTitle", "Provide `--title` for the snippet.", CommandPath);
        }

        if (!TryParseOptionalSnippetScope(scopeText, out var explicitScope))
        {
            return UsageError(context, "usage.invalidScope", "--scope must be `project`, `space`, or `global`.", CommandPath);
        }

        if (!TryParseShortcutArg(shortcutText, allowNone: false, out var shortcutSpecified, out var shortcut))
        {
            return UsageError(context, "usage.invalidShortcut", "--shortcut must be an integer from 1 to 9.", CommandPath);
        }

        if (useStdin && text is not null)
        {
            return UsageError(context, "usage.conflictingInput", "Use either `--text` or `--stdin`, not both.", CommandPath);
        }

        var body = useStdin ? await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false) : text;
        if (string.IsNullOrWhiteSpace(body))
        {
            return UsageError(context, "usage.missingBody", "Provide snippet text with `--text` or `--stdin`.", CommandPath);
        }

        var (ok, projectPath, inheritedPaths, spaceId, errorCode) = await ResolveSnippetContextAsync(context, projectRef, spaceIdArg).ConfigureAwait(false);
        if (!ok) return errorCode;

        SnippetScope targetScope;
        if (explicitScope is { } chosen)
        {
            targetScope = chosen;
        }
        else if (projectPath is not null)
        {
            targetScope = SnippetScope.Project;
        }
        else
        {
            return UsageError(context, "usage.missingScope", "No project is active; specify `--scope global`, `--scope space`, or `--project <project>`.", CommandPath);
        }

        if (targetScope == SnippetScope.Project && projectPath is null)
        {
            return UsageError(context, "usage.noProject", "Cannot save a project snippet without an active or specified project.", CommandPath);
        }

        if (targetScope == SnippetScope.Space && string.IsNullOrWhiteSpace(spaceId))
        {
            return UsageError(context, "usage.noSpace", "Cannot save a space snippet without a resolved space.", CommandPath);
        }

        var saveResult = await catalog.SaveAsync(
            new SnippetSaveRequest(
                targetScope,
                targetScope == SnippetScope.Space ? spaceId : null,
                targetScope == SnippetScope.Project ? projectPath : null,
                id,
                normalizedTitle,
                body,
                shortcutSpecified ? shortcut : null,
                ExpectedRevision: null,
                ReplaceShortcut: replaceShortcut),
            context.CancellationToken).ConfigureAwait(false);

        if (saveResult.Status != SnippetSaveStatus.Ok || saveResult.Snippet is null)
        {
            return WriteSnippetSaveError(context, saveResult);
        }

        var resolved = catalog.Find(saveResult.Snippet.Id, targetScope, projectPath, spaceId, inheritedPaths) ?? saveResult.Snippet;
        WriteSnippetRecord(context, resolved, includeBody: true, displaced: saveResult.Displaced);
        return AltaExitCodes.Success;
    }

    private static async Task<int> HandleSnippetUpdateAsync(
        AltaCommandContext context,
        string? id,
        string? scopeText,
        string? title,
        string? shortcutText,
        bool replaceShortcut,
        string? projectRef,
        string? spaceIdArg,
        string? text,
        bool useStdin)
    {
        const string CommandPath = "alta snippet update";
        if (!TryGetSnippetCatalog(context, out var catalog)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(id) is not { } normalizedId)
        {
            return UsageError(context, "usage.missingId", "Provide the snippet id to update.", CommandPath);
        }

        if (!TryParseOptionalSnippetScope(scopeText, out var scopeFilter))
        {
            return UsageError(context, "usage.invalidScope", "--scope must be `project`, `space`, or `global`.", CommandPath);
        }

        if (!TryParseShortcutArg(shortcutText, allowNone: true, out var shortcutSpecified, out var shortcut))
        {
            return UsageError(context, "usage.invalidShortcut", "--shortcut must be `1`-`9` or `none`.", CommandPath);
        }

        if (useStdin && text is not null)
        {
            return UsageError(context, "usage.conflictingInput", "Use either `--text` or `--stdin`, not both.", CommandPath);
        }

        var (ok, projectPath, inheritedPaths, spaceId, errorCode) = await ResolveSnippetContextAsync(context, projectRef, spaceIdArg).ConfigureAwait(false);
        if (!ok) return errorCode;

        var existing = catalog.Find(normalizedId, scopeFilter, projectPath, spaceId, inheritedPaths);
        if (existing?.ProjectPath is { } owner && !string.Equals(owner, projectPath, StringComparison.Ordinal))
        {
            return PermissionDenied(context, "snippet.inherited", "Change an inherited snippet in the project that owns it.");
        }

        if (existing is null)
        {
            return NotFound(context, "snippet.notFound", $"Snippet '{normalizedId}' was not found.");
        }

        var nextTitle = title ?? existing.Title;
        var nextBody = useStdin ? await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false) : (text ?? existing.Body);
        var nextShortcut = shortcutSpecified ? shortcut : existing.Shortcut;

        var saveResult = await catalog.SaveAsync(
            new SnippetSaveRequest(
                existing.Scope,
                existing.SpaceId,
                existing.ProjectPath,
                existing.Id,
                nextTitle,
                nextBody,
                nextShortcut,
                ExpectedRevision: existing.Revision,
                ReplaceShortcut: replaceShortcut),
            context.CancellationToken).ConfigureAwait(false);

        if (saveResult.Status != SnippetSaveStatus.Ok || saveResult.Snippet is null)
        {
            return WriteSnippetSaveError(context, saveResult);
        }

        var resolved = catalog.Find(saveResult.Snippet.Id, existing.Scope, projectPath, spaceId, inheritedPaths) ?? saveResult.Snippet;
        WriteSnippetRecord(context, resolved, includeBody: true, displaced: saveResult.Displaced);
        return AltaExitCodes.Success;
    }

    private static async Task<int> HandleSnippetMoveAsync(
        AltaCommandContext context,
        string? id,
        string? toText,
        string? fromText,
        bool replaceShortcut,
        string? projectRef,
        string? spaceIdArg)
    {
        const string CommandPath = "alta snippet move";
        if (!TryGetSnippetCatalog(context, out var catalog)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(id) is not { } normalizedId)
        {
            return UsageError(context, "usage.missingId", "Provide the snippet id to move.", CommandPath);
        }

        if (!SnippetCatalog.TryParseScope(toText, out var targetScope))
        {
            return UsageError(context, "usage.invalidScope", "--to must be `project`, `space`, or `global`.", CommandPath);
        }

        if (!TryParseOptionalSnippetScope(fromText, out var sourceFilter))
        {
            return UsageError(context, "usage.invalidScope", "--from must be `project`, `space`, or `global`.", CommandPath);
        }

        var (ok, projectPath, inheritedPaths, spaceId, errorCode) = await ResolveSnippetContextAsync(context, projectRef, spaceIdArg).ConfigureAwait(false);
        if (!ok) return errorCode;

        var existing = catalog.Find(normalizedId, sourceFilter, projectPath, spaceId, inheritedPaths);
        if (existing?.ProjectPath is { } owner && !string.Equals(owner, projectPath, StringComparison.Ordinal))
        {
            return PermissionDenied(context, "snippet.inherited", "Change an inherited snippet in the project that owns it.");
        }

        if (existing is null)
        {
            return NotFound(context, "snippet.notFound", $"Snippet '{normalizedId}' was not found.");
        }

        if (targetScope == SnippetScope.Project && projectPath is null)
        {
            return UsageError(context, "usage.noProject", "Cannot move a snippet to project scope without an active or specified project.", CommandPath);
        }

        if (targetScope == SnippetScope.Space && string.IsNullOrWhiteSpace(spaceId))
        {
            return UsageError(context, "usage.noSpace", "Cannot move a snippet to space scope without a resolved space.", CommandPath);
        }

        var moveResult = await catalog.MoveAsync(
            existing.Scope,
            existing.Id,
            targetScope,
            existing.SpaceId,
            existing.ProjectPath,
            targetScope == SnippetScope.Space ? spaceId : null,
            targetScope == SnippetScope.Project ? projectPath : null,
            replaceShortcut,
            context.CancellationToken,
            new SnippetRemoval(existing.Revision)).ConfigureAwait(false);

        if (moveResult.Status != SnippetSaveStatus.Ok || moveResult.Snippet is null)
        {
            return WriteSnippetSaveError(context, moveResult);
        }

        WriteCanvasRecord(context, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.snippet.moved",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["id"] = moveResult.Snippet.Id,
            ["fromScope"] = SnippetCatalog.FormatScope(existing.Scope),
            ["toScope"] = SnippetCatalog.FormatScope(moveResult.Snippet.Scope),
            ["spaceId"] = moveResult.Snippet.SpaceId,
            ["title"] = moveResult.Snippet.Title,
            ["shortcut"] = moveResult.Snippet.Shortcut,
            ["revision"] = moveResult.Snippet.Revision,
            ["file"] = moveResult.Snippet.FilePath,
            ["displacedId"] = moveResult.Displaced?.Id,
        });
        return AltaExitCodes.Success;
    }

    private static async Task<int> HandleSnippetDeleteAsync(
        AltaCommandContext context,
        string? id,
        string? scopeText,
        string? projectRef,
        string? spaceIdArg)
    {
        const string CommandPath = "alta snippet delete";
        if (!TryGetSnippetCatalog(context, out var catalog)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(id) is not { } normalizedId)
        {
            return UsageError(context, "usage.missingId", "Provide the snippet id to delete.", CommandPath);
        }

        if (!TryParseOptionalSnippetScope(scopeText, out var scopeFilter))
        {
            return UsageError(context, "usage.invalidScope", "--scope must be `project`, `space`, or `global`.", CommandPath);
        }

        var (ok, projectPath, inheritedPaths, spaceId, errorCode) = await ResolveSnippetContextAsync(context, projectRef, spaceIdArg).ConfigureAwait(false);
        if (!ok) return errorCode;

        var existing = catalog.Find(normalizedId, scopeFilter, projectPath, spaceId, inheritedPaths);
        if (existing?.ProjectPath is { } owner && !string.Equals(owner, projectPath, StringComparison.Ordinal))
        {
            return PermissionDenied(context, "snippet.inherited", "Change an inherited snippet in the project that owns it.");
        }

        if (existing is null)
        {
            return NotFound(context, "snippet.notFound", $"Snippet '{normalizedId}' was not found.");
        }

        var deleted = await catalog.DeleteAsync(existing.Scope, existing.Id, existing.SpaceId, existing.ProjectPath, context.CancellationToken, new SnippetRemoval(existing.Revision)).ConfigureAwait(false);
        if (deleted.Status == SnippetDeleteStatus.Conflict) return WriteSnippetSaveError(context, new(SnippetSaveStatus.Conflict, Message: "The snippet changed since it was read."));
        if (deleted.Status != SnippetDeleteStatus.Ok)
        {
            return NotFound(context, "snippet.notFound", $"Snippet '{normalizedId}' was not found.");
        }

        WriteCanvasRecord(context, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.snippet.deleted",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["id"] = existing.Id,
            ["scope"] = SnippetCatalog.FormatScope(existing.Scope),
            ["spaceId"] = existing.SpaceId,
            ["title"] = existing.Title,
        });
        return AltaExitCodes.Success;
    }

    private static async Task<(bool Ok, string? ProjectPath, IReadOnlyList<string>? InheritedPaths, string? SpaceId, int ErrorCode)> ResolveSnippetContextAsync(
        AltaCommandContext context,
        string? projectRef,
        string? spaceIdArg)
    {
        string? projectPath = null;
        IReadOnlyList<string>? inherited = null;
        string? spaceId = null;

        var projectCatalog = context.Services.Get<ProjectCatalog>();
        var runtime = context.Services.Get<SessionRuntimeService>();

        var callerSessionId = NormalizeOptionalText(context.Caller.SourceSessionId);
        var projectId = NormalizeOptionalText(context.Caller.SourceProjectId);
        if (callerSessionId is not null)
        {
            SessionViewDescriptor? session = null;
            if (runtime is not null)
            {
                session = await runtime.TryGetResumableSessionAsync(callerSessionId, context.CancellationToken).ConfigureAwait(false)
                    ?? await runtime.TryGetActiveSessionDescriptorAsync(callerSessionId, context.CancellationToken).ConfigureAwait(false);
            }
            else if (context.Services.Get<IAltaSessionQueryService>() is { } queryService)
            {
                await foreach (var info in queryService.LoadAsync(context).WithCancellation(context.CancellationToken).ConfigureAwait(false))
                {
                    if (info.Session.SessionId != callerSessionId) continue;
                    session = info.Session;
                    break;
                }
            }

            if (session is null)
                return (false, null, null, null, PermissionDenied(context, "snippet.unauthorizedCaller", "The calling session could not be resolved."));

            // A working directory is neither the project of a global chat nor the main checkout of a worktree.
            projectId = NormalizeOptionalText(session.ProjectRef);
            spaceId = NormalizeOptionalText(session.SpaceId) ?? SpaceDescriptor.DefaultId;
        }
        else
        {
            var callerKind = context.Caller.Kind?.Trim();
            if (callerKind?.ToLowerInvariant() is not ("host" or "cli" or "user"))
                return (false, null, null, null, PermissionDenied(context, "snippet.unauthorizedCaller",
                    $"Caller kind '{callerKind ?? "unknown"}' without a bound session cannot access snippets."));
            spaceId = SpaceDescriptor.DefaultId;
        }

        var explicitProject = NormalizeOptionalText(projectRef);
        if ((explicitProject ?? projectId) is { } reference)
        {
            ProjectDescriptor? project = null;
            if (projectCatalog is not null)
            {
                if (explicitProject is null)
                {
                    project = await projectCatalog.GetByIdAsync(reference, context.CancellationToken).ConfigureAwait(false);
                }
                else
                {
                    project = await ResolveProjectAsync(projectCatalog, reference, context, includeArchived: false).ConfigureAwait(false);
                    if (project is null)
                    {
                        var projects = await projectCatalog.LoadAsync(context.CancellationToken).ConfigureAwait(false);
                        var matches = projects.Where(p => !p.Archived && string.Equals(p.Name, reference, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                        if (matches.Length == 1) project = matches[0];
                    }
                }
            }

            if (project is { Archived: false } && Directory.Exists(project.ProjectPath))
            {
                projectPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.ProjectPath));
                inherited = ProjectResourceRoots.Inherited(project);
            }
            else if (callerSessionId is null && explicitProject is not null && Directory.Exists(ResolvePath(context, reference)))
            {
                projectPath = ResolvePath(context, reference);
            }
            else
            {
                return (false, null, null, null, NotFound(context, "project.notFound", $"Project '{reference}' was not found."));
            }
        }

        if (NormalizeOptionalText(spaceIdArg) is { } explicitSpace)
        {
            if (!SnippetCatalog.IsValidSpaceId(explicitSpace))
            {
                return (false, null, null, null, UsageError(context, "usage.invalidSpace", "Invalid space id.", "alta snippet"));
            }

            spaceId = explicitSpace;
        }

        return (true, projectPath, inherited, spaceId, AltaExitCodes.Success);
    }

    private static bool TryGetSnippetCatalog(AltaCommandContext context, out SnippetCatalog catalog)
    {
        catalog = context.Services.Get<SnippetCatalog>()!;
        if (catalog is not null) return true;
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable, "Snippets are unavailable in this host.");
        return false;
    }

    private static bool TryParseOptionalSnippetScope(string? text, out SnippetScope? scope)
    {
        scope = null;
        if (NormalizeOptionalText(text) is not { } value) return true;
        if (!SnippetCatalog.TryParseScope(value, out var parsed)) return false;
        scope = parsed;
        return true;
    }

    private static bool TryParseShortcutArg(string? text, bool allowNone, out bool specified, out int? shortcut)
    {
        specified = false;
        shortcut = null;
        if (NormalizeOptionalText(text) is not { } value) return true;
        specified = true;
        if (allowNone && string.Equals(value, "none", StringComparison.OrdinalIgnoreCase))
        {
            shortcut = null;
            return true;
        }

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var slot) && slot is >= 1 and <= 9)
        {
            shortcut = slot;
            return true;
        }

        return false;
    }

    private static void WriteSnippetRecord(AltaCommandContext context, Snippet item, bool includeBody, Snippet? displaced = null)
    {
        var record = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.snippet",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["id"] = item.Id,
            ["scope"] = SnippetCatalog.FormatScope(item.Scope),
            ["spaceId"] = item.SpaceId,
            ["title"] = item.Title,
            ["shortcut"] = item.Shortcut,
            ["effectiveShortcut"] = item.EffectiveShortcut,
            ["overriddenBy"] = item.OverriddenByScope is { } by ? SnippetCatalog.FormatScope(by) : null,
            ["revision"] = item.Revision,
            ["file"] = item.FilePath,
            ["updated"] = item.Updated.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        if (includeBody)
        {
            record["body"] = item.Body;
        }

        if (displaced is not null)
        {
            record["displacedId"] = displaced.Id;
            record["displacedTitle"] = displaced.Title;
        }

        WriteCanvasRecord(context, record);
    }

    private static int WriteSnippetSaveError(AltaCommandContext context, SnippetSaveResult result)
    {
        var (code, exitCode) = result.Status switch
        {
            SnippetSaveStatus.Invalid => ("snippet.invalid", AltaExitCodes.Usage),
            SnippetSaveStatus.Conflict => ("snippet.conflict", AltaExitCodes.Failure),
            SnippetSaveStatus.Exists => ("snippet.exists", AltaExitCodes.Failure),
            SnippetSaveStatus.ShortcutTaken => ("snippet.shortcutTaken", AltaExitCodes.Failure),
            SnippetSaveStatus.NotFound => ("snippet.notFound", AltaExitCodes.NotFound),
            _ => ("snippet.writeFailed", AltaExitCodes.Failure),
        };
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, exitCode, result.Message ?? "The snippet could not be saved.");
        return exitCode;
    }
}
