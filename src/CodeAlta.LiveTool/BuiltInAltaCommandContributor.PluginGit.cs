using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.LiveTool;

// Only the Desktop host can resolve these requests. A caller never receives an approval token.
internal sealed record PluginGitRequest(string Verb, string Session, string? Project, bool Global,
    string[] Ids, PluginSourceSpec? Source, bool Discover, Func<Task<bool>> StillAllowed);
internal sealed record PluginGitReply(string Status, bool ReviewRequested = false,
    IReadOnlyList<ExternalPluginCandidate>? Candidates = null, IReadOnlyList<ExternalPluginResult>? Results = null,
    string? Reason = null);

internal sealed partial class BuiltInAltaCommandContributor
{
    internal static readonly IReadOnlyList<string> PluginGitVerbs = ["inspect", "check-updates", "add", "upgrade", "remove"];

    private static bool OffersPluginGit(AltaCommandContext context)
        => context.PluginGitAllowed && !context.RestrictPlugins
            && context.Services.Get<AltaPluginWorkshop>() is { RequestReview: not null } workshop
            && ExternalPluginManager.CanManage(workshop.Runtime);

    internal static async Task<bool> CanManageGitAsync(AltaCommandContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        return context is { UnrestrictedSession: true, Caller: { Kind: "agent", SourceSessionId: { Length: > 0 } id,
                   PluginRuntimeKey: null, OnBehalfOfUser: false, PromptProvenance: null, RunTools.Interactive: true } }
            && !ReviewsCommands(context) && !await ShellTurnedOffAsync(context).ConfigureAwait(false)
            && (await AltaSandboxGate.ResolveAsync(context, id).ConfigureAwait(false)).Unrestricted;
    }

    private sealed record PluginCaller(PluginProjectContext? Project, SpaceFilter Filter, bool Worktree);

    // No Cwd fallback. It is an argument of the tool and is not evidence of project ownership.
    private static async Task<PluginCaller?> ResolvePluginCallerAsync(AltaCommandContext context)
    {
        var token = context.CancellationToken;
        if (context.Caller.SourceSessionId is not { } id || context.Services.Get<SessionRuntimeService>() is not { } sessions
            || await sessions.GetSessionSpaceAsync(id, token).ConfigureAwait(false) is not { } session
            || await sessions.TryGetActiveSessionDescriptorAsync(id, token).ConfigureAwait(false) is not { } active
            || context.Caller.SourceProjectId is { } claimed && claimed != session.ProjectId) return null;
        ProjectDescriptor? project = null;
        if (session.ProjectId is { } projectId)
        {
            if (context.Services.Get<ProjectCatalog>() is not { } projects) return null;
            project = await projects.GetByIdAsync(projectId, token).ConfigureAwait(false);
            if (project is null || project.Archived || project.Id != projectId || !Directory.Exists(project.ProjectPath)) return null;
        }
        var filter = await sessions.GetSpaceFilterAsync(session.SpaceId, project, token).ConfigureAwait(false);
        return new(project is null ? null : new PluginProjectContext
        {
            ProjectId = project.Id, ProjectPath = project.ProjectPath, InheritedRoots = ProjectResourceRoots.Inherited(project),
        }, filter, active.WorktreeDirectory is not null);
    }

    private static async Task<bool> WorkshopRestrictedAsync(AltaCommandContext context, SourcePluginPackage? package, bool refresh = false)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (context.RestrictPlugins || ReviewsCommands(context) || await ShellTurnedOffAsync(context).ConfigureAwait(false)
            || await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is not null) return true;
        if (context.Caller.SourceSessionId is null || context.Services.Get<SessionRuntimeService>() is null) return false;
        if (await ResolvePluginCallerAsync(context).ConfigureAwait(false) is not { } caller) return true;
        if (package is not null && !caller.Filter.Allows(SpaceResourceKind.Plugin, package.PackageId)) return true;
        if (!refresh && package?.Root.Scope != PluginScope.Project) return false;
        var startup = PluginRuntime(context)?.StartOptions?.ProjectContext;
        return startup is not null && (caller.Worktree || caller.Project is null || caller.Project.ProjectId != startup.ProjectId
            || !SameDirectory(caller.Project.ProjectPath, startup.ProjectPath));
    }

    private static Command CreatePluginGitCommand(AltaCommandContext context, string verb)
    {
        var command = Leaf(verb, verb switch
        {
            "inspect" => "Ask Desktop to contact one Git repository and list its plugin folders, without building.",
            "check-updates" => "Contact approved Git origins to check for updates. Never installs or enables a plugin.",
            "add" => "Request Desktop review of one Git folder. Specify --id and --global or --project.",
            "upgrade" => "Request Desktop review of exact checked upgrades, in one scope.",
            _ => "Request Desktop review of the removal of one Git source, in one scope.",
        });
        string? repository = null, path = null, tag = null, branch = null, commit = null;
        var ids = new List<string>();
        var global = false;
        var project = false;
        var duplicate = false;
        void Set(ref string? field, string? text) { duplicate |= field is not null; field = text; }
        if (verb is "inspect" or "add")
        {
            command.Add("<repo>", "HTTPS or SSH repository.", value => repository = value);
            command.Add("path=", "Literal package directory; empty for the root.", value => Set(ref path, value));
            command.Add("branch=", "Short branch name.", value => Set(ref branch, value));
            command.Add("tag=", "Short tag name.", value => Set(ref tag, value));
            command.Add("commit=", "Full Git commit ID.", value => Set(ref commit, value));
            if (verb == "add") command.Add("id=", "Exact new package ID.", value => { if (value is not null) ids.Add(value); });
        }
        else command.Add(verb == "upgrade" ? "<id>*" : verb == "check-updates" ? "<id>?" : "<id>", "Exact package ID.",
            value => { if (value is not null) ids.Add(value); });
        if (verb != "inspect")
        {
            command.Add("global", "User scope.", value => global = value is not null);
            command.Add("project", "Calling project.", value => project = value is not null);
        }
        command.Add(async (_, _) =>
        {
            var token = context.CancellationToken;
            int Denied() => PermissionDenied(context, "plugin.denied", "Use Settings > Plugins in an unrestricted Desktop context.");
            int Invalid() => UsageError(context, "plugin.selection", "Specify an exact selection, one selector, and a single scope for changes (up to 16 IDs).", "alta plugin " + verb);
            if (!OffersPluginGit(context) || !await CanManageGitAsync(context).ConfigureAwait(false)
                || await ResolvePluginCallerAsync(context).ConfigureAwait(false) is not { } caller
                || context.Services.Get<AltaPluginWorkshop>() is not { RequestReview: { } review } workshop) return Denied();
            if (global && project || project && caller.Project is null || project && caller.Worktree) return Denied();
            if (duplicate || (branch is not null ? 1 : 0) + (tag is not null ? 1 : 0) + (commit is not null ? 1 : 0) > 1
                || ids.Count > 16 || ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count || !ids.All(PluginSourceSpec.IsValidPackageId)
                || verb is "add" or "upgrade" or "remove" && (global == project || ids.Count == 0 || verb != "upgrade" && ids.Count != 1)) return Invalid();
            var selected = ids.ToArray();
            bool Allowed(PluginCaller current) => selected.All(id => current.Filter.Allows(SpaceResourceKind.Plugin, id));
            if (!Allowed(caller)) return Denied();
            async Task<bool> Current()
            {
                if (!OffersPluginGit(context) || !await CanManageGitAsync(context).ConfigureAwait(false)
                    || await ResolvePluginCallerAsync(context).ConfigureAwait(false) is not { } now) return false;
                return now.Project?.ProjectId == caller.Project?.ProjectId && now.Project?.ProjectPath == caller.Project?.ProjectPath
                    && (now.Project?.InheritedRoots ?? []).SequenceEqual(caller.Project?.InheritedRoots ?? [])
                    && now.Filter.SpaceId == caller.Filter.SpaceId && now.Worktree == caller.Worktree && Allowed(now);
            }
            try
            {
                if (verb == "check-updates")
                {
                    bool Visible(PluginInventoryEntry entry) => PluginSourceSpec.IsValidPackageId(entry.PackageId)
                        && (entry.Root.Scope == PluginScope.Global ? !project : !global && !caller.Worktree)
                        && caller.Filter.Allows(SpaceResourceKind.Plugin, entry.PackageId)
                        && (selected.Length == 0 || selected.Contains(entry.PackageId, StringComparer.OrdinalIgnoreCase));
                    using var manager = new ExternalPluginManager(workshop.Runtime, static () => 0, () => !token.IsCancellationRequested)
                    {
                        StillAllowed = Current,
                    };
                    var matches = manager.ReadCached(caller.Project, Visible);
                    if (matches.Count > 256 || selected.Length > 0 && matches.Count != 1) return Invalid();
                    selected = [.. matches.Select(row => row.Entry.PackageId)];
                    if (!await Current().ConfigureAwait(false)) return Denied();
                    var rows = await manager.CheckUpdatesAsync(caller.Project, entry => Visible(entry) && matches.Any(row =>
                        row.Entry.Declaration == entry.Declaration && row.Entry.Origin == entry.Origin), token).ConfigureAwait(false);
                    if (!await Current().ConfigureAwait(false) || rows.Count != matches.Count) return Denied();
                    var failed = 0;
                    foreach (var row in rows)
                    {
                        if (row.Result?.Status is PluginUpdateStatus.Incomplete or PluginUpdateStatus.Invalid or PluginUpdateStatus.InvalidPackage
                            or PluginUpdateStatus.MissingPath or PluginUpdateStatus.MissingRef) failed++;
                        AltaJsonlWriter.WriteRecord(context.Stdout, new { type = "alta.plugin.check", id = row.Entry.PackageId,
                            scope = PluginScopeName(row.Entry.Root.Scope), oldCommit = row.Approval?.Commit, targetCommit = row.Result?.Target,
                            status = row.Update, reason = row.Reason ?? row.Update, checkedAt = row.CheckedAt });
                    }
                    AltaJsonlWriter.WriteRecord(context.Stdout, new { type = "alta.plugin.check.summary", count = rows.Count, failed,
                        checkedCount = rows.Count(row => row.CheckedAt is not null), available = rows.Count(row => row.CanUpgrade),
                        status = failed == 0 ? "ok" : failed == rows.Count ? "failed" : "partial" });
                    return failed == 0 ? AltaExitCodes.Success : AltaExitCodes.Failure;
                }
                var source = verb is "inspect" or "add" ? new PluginSourceSpec(repository!, path, branch, tag, commit) : null;
                var reply = await review(new(verb, context.Caller.SourceSessionId!, caller.Project?.ProjectId, global,
                    selected, source, path is null, Current), token).ConfigureAwait(false);
                if (!await Current().ConfigureAwait(false)) return Denied();
                AltaJsonlWriter.WriteRecord(context.Stdout, new { type = "alta.plugin." + verb, reply.ReviewRequested, reply.Status,
                    reason = reply.Reason,
                    candidates = reply.Candidates?.Select(c => new { c.Path, c.SuggestedId, c.Target.Commit }).ToArray(),
                    results = reply.Results?.Select(r => new { r.Id, outcome = r.Outcome.ToString() }).ToArray() });
                return reply.Status is "applied" or "ok" ? AltaExitCodes.Success : AltaExitCodes.Failure;
            }
            catch (ArgumentException) { return Invalid(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
            {
                return PluginFailure(context, "plugin.failed", "Could not complete the request. Refresh Settings > Plugins.");
            }
        });
        return command;
    }
}
