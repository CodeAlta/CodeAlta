using System.Globalization;
using System.Text;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.LiveTool;

// `alta session delete`: deletes sessions by id through the tree deletion of the window (ISessionDeletion). The user, at
// the command line or in the window, deletes at once, and so does the phone, which asked on its own screen. An agent of a
// session deletes archived sessions only, after the user agrees on a card of its session that no permission mode answers,
// and only what the card showed. Any other caller has nobody to ask and deletes nothing.
internal sealed partial class BuiltInAltaCommandContributor
{
    // What the card shows of a title or a project name, at most.
    private const int MaximumDeletionCardText = 60;

    // What the card holds at most: the review shows no more of a request (SessionPermissionService.OwnedCommandLimit).
    private const int MaximumDeletionCardDetail = 4096;

    private static Command CreateSessionDeleteCommand(AltaCommandContext context)
    {
        var sessionIds = new List<string>();
        var withChildren = false;
        var dryRun = false;
        // An agent that loops over the sessions asks the user once per session: the descriptions a script reads say it.
        var command = Leaf("delete", "Delete sessions and their history for good; an agent deletes archived sessions, after the user agrees on a card of this session: name them all in one call, since each call shows a card of its own.");
        command.Add("<session-id>*", "CodeAlta session ids, all in one call (an array in a script): each call of an agent asks the user again.", value => { if (value is not null) sessionIds.Add(value); });
        command.Add("with-children", "Delete the sessions below them too. Without it, a session that has sessions below it is not deleted.", value => withChildren = value is not null);
        command.Add("dry-run", "List what would be deleted, the sessions below included, without asking or deleting.", value => dryRun = value is not null);
        command.Add(async (_, _) => await HandleSessionDeleteAsync(context, sessionIds, withChildren, dryRun).ConfigureAwait(false));
        AddHelpText(command,
            "Delete sessions only when the user asks for it: it cannot be undone. To put sessions aside and keep their history, use `alta session archive`.",
            "The sessions and the sessions below them must be idle: no run, no queued prompt, no question or permission waiting, no background work.",
            "An agent deletes only archived sessions of its own space and the sessions it created, never the session it runs in.",
            "One card names them all, the sessions below included; nothing is deleted until the user answers Delete there, and no permission mode answers it.",
            "A call whose sessions do not fit on one card is refused: name fewer sessions in each call.",
            "A session restored, or a session below added, since the card is not deleted.",
            "A client of the MCP server, the script of an automation, a reminder or a plugin other than the phone deletes no session: there is nobody to ask.",
            "A session with children on another machine must be deleted from the desktop.",
            "Examples:",
            "  `alta session delete <session-id> --with-children --dry-run`",
            "  `alta session delete <session-id> <session-id>`");
        return command;
    }

    private static async ValueTask<int> HandleSessionDeleteAsync(AltaCommandContext context, IReadOnlyList<string> sessionIds, bool withChildren, bool dryRun)
    {
        const string CommandPath = "alta session delete";
        var ids = sessionIds.Select(static id => id.Trim()).Where(static id => id.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) return UsageError(context, "usage.missingSession", "At least one session id is required.", CommandPath);
        foreach (var id in ids) context.ClaimSessionWork(id);
        if (!context.TryGetRequired<ISessionDeletion>(nameof(ISessionDeletion), out var deletion)) return AltaExitCodes.ServiceUnavailable;
        var mobile = IsMobileCaller(context);
        // An agent of a session asks the user on a card of that session; the phone asked on its own screen; the user, at
        // the command line or in the window, deletes at once. Another caller (a client of the MCP server, the script of an
        // automation, a reminder, a plugin) has no card to ask on, and is not the user.
        var agent = !mobile && IsAgentCaller(context) && context.Caller.SourceSessionId is { Length: > 0 };
        if (!mobile && !agent && !IsUserCaller(context))
            return PermissionDenied(context, "session.deleteNoUser",
                "Only the user, or an agent of a session after the user agrees on its card, deletes sessions. Ask the user to delete them in the CodeAlta window.");

        // What would be deleted: each tree once, and a session below another one named is deleted with it.
        var trees = new List<SessionTreeForDeletion>();
        foreach (var id in ids)
        {
            var info = await ResolveSessionInfoAsync(context, id).ConfigureAwait(false);
            if (info.ExitCode != AltaExitCodes.Success) return info.ExitCode;
            var session = info.Info!.Session;
            if (IsTargetingCallingAgentSession(context, session.SessionId))
                return DeleteRefused(context, "session_in_use", session.SessionId, session.SessionId);
            if (await RefuseSessionOfOtherSpaceAsync(context, session.SessionId, "deletes").ConfigureAwait(false) is { } otherSpace) return otherSpace;
            if (agent && await RefuseOtherSessionToSandboxAsync(context, session).ConfigureAwait(false) is { } sandboxed) return sandboxed;
            if (await deletion.ReadSessionTreeAsync(session.SessionId, context.CancellationToken).ConfigureAwait(false) is not { } tree)
                return NotFound(context, "session.notFound", $"Session '{id}' is not in the sessions of this computer: a session of another machine is deleted there.");
            trees.Add(tree);
        }

        trees = [.. trees.DistinctBy(static tree => tree.SessionId, StringComparer.OrdinalIgnoreCase)];
        trees.RemoveAll(tree => trees.Any(other => !ReferenceEquals(other, tree)
            && other.Members.Skip(1).Any(member => string.Equals(member.SessionId, tree.SessionId, StringComparison.OrdinalIgnoreCase))));

        foreach (var tree in trees)
        {
            if (agent)
            {
                foreach (var member in tree.Members.Skip(1))
                {
                    if (IsTargetingCallingAgentSession(context, member.SessionId)) return DeleteRefused(context, "session_in_use", tree.SessionId, member.SessionId);
                    if (await RefuseSessionOfOtherSpaceAsync(context, member.SessionId, "deletes").ConfigureAwait(false) is { } otherSpace) return otherSpace;
                }
            }

            if (!withChildren && tree.Members.Count > 1) return DeleteRefused(context, "has_children", tree.SessionId, tree.Members[1].SessionId);
            if (agent && tree.Members.FirstOrDefault(static member => !member.Archived) is { } live)
            {
                var which = live.SessionId == tree.SessionId ? $"Session '{live.SessionId}'" : $"Session '{live.SessionId}', below '{tree.SessionId}',";
                return Unsupported(context, "session.notArchived",
                    $"{which} is not archived: an agent deletes archived sessions only. Archive it first with `alta session archive {tree.SessionId} --with-children`.");
            }
        }

        // The user is not asked about what would not be deleted.
        if (agent)
        {
            var atWork = await deletion.ReadSessionsAtWorkAsync([.. trees.SelectMany(static tree => tree.Members).Select(static member => member.SessionId)]).ConfigureAwait(false);
            foreach (var tree in trees)
            {
                if (tree.Members.FirstOrDefault(member => atWork.Contains(member.SessionId)) is { } busy)
                    return DeleteRefused(context, "session_in_use", tree.SessionId, busy.SessionId);
            }
        }

        var projects = context.Services.Get<ProjectCatalog>() is { } catalog
            ? (await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false)).ToDictionary(static project => project.Id, StringComparer.Ordinal)
            : new Dictionary<string, ProjectDescriptor>(StringComparer.Ordinal);
        var bookmarks = context.Services.Get<CodeAlta.Catalog.Bookmarks.BookmarkService>() is { } bookmarkService
            ? (await bookmarkService.ListAsync(context.CancellationToken).ConfigureAwait(false)).GroupBy(static bookmark => bookmark.SessionId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var projectNames = projects.ToDictionary(static entry => entry.Key, static entry => entry.Value.DisplayName, StringComparer.Ordinal);
        var rows = trees.Select(tree => new DeletionRow(tree,
            tree.Members.ToDictionary(static member => member.SessionId, member => bookmarks.GetValueOrDefault(member.SessionId), StringComparer.OrdinalIgnoreCase))).ToArray();
        var count = trees.Sum(static tree => tree.Members.Count);
        // The card names every session it deletes: a call that does not fit on one is refused, also on a dry run.
        var detail = agent ? DeletionCardDetail(rows, projectNames) : null;
        if (agent && detail is null)
            return Unsupported(context, "session.deleteTooMany",
                $"One card cannot name all {count} sessions of this call, the sessions below included: name fewer sessions in each call, or ask the user to delete them in the CodeAlta window.");

        if (dryRun)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.session.deletePlan",
                version = 1,
                correlationId = context.CorrelationId,
                count,
                sessions = rows.Select(row => new
                {
                    sessionId = row.Tree.SessionId,
                    title = row.Tree.Title,
                    projectId = row.Tree.ProjectId,
                    project = row.Tree.ProjectId is { } projectId ? projectNames.GetValueOrDefault(projectId) : null,
                    updatedAt = row.Tree.Members[0].UpdatedAt,
                    below = row.Tree.Descendants,
                    bookmarks = row.Bookmarks.Values.Sum(),
                }).ToArray(),
            });
            return AltaExitCodes.Success;
        }

        if (agent && await AskSessionDeletionAsync(context, count, detail!).ConfigureAwait(false) is { } refused) return refused;

        var changed = false;
        foreach (var tree in trees)
        {
            var refusal = AltaExitCodes.Success;
            string? callingMember = null;
            Func<SessionViewDescriptor, ValueTask<bool>>? authorize = null;
            if (mobile || agent)
            {
                authorize = async member =>
                {
                    if (mobile)
                    {
                        if (string.Equals(member.SessionId, tree.SessionId, StringComparison.OrdinalIgnoreCase)
                            && member.Status == SessionViewStatus.Archived)
                        {
                            refusal = MobileArchivedRefused(context);
                            return false;
                        }
                        if (await MobileCanChangeSessionAsync(context, member).ConfigureAwait(false)) return true;
                        refusal = MobileSpaceRefused(context);
                        return false;
                    }
                    if (IsTargetingCallingAgentSession(context, member.SessionId))
                    {
                        callingMember = member.SessionId;
                        return false;
                    }
                    // What the card showed, as it is now: the tree is claimed, so nothing changes it any more.
                    if (agent && !tree.Members.Any(shown => string.Equals(shown.SessionId, member.SessionId, StringComparison.OrdinalIgnoreCase)))
                    {
                        refusal = Unsupported(context, "session.descendantsChanged",
                            $"Session '{member.SessionId}', below '{tree.SessionId}', was not on the card: nothing of it was deleted. Run the command again to show it to the user.");
                        return false;
                    }
                    if (agent && member.Status != SessionViewStatus.Archived)
                    {
                        refusal = Unsupported(context, "session.notArchived",
                            $"Session '{member.SessionId}' was restored while the card waited: nothing of '{tree.SessionId}' was deleted. Ask the user before archiving it again.");
                        return false;
                    }
                    refusal = await RefuseOtherSessionToSandboxAsync(context, member).ConfigureAwait(false)
                        ?? await RefuseSessionOfOtherSpaceAsync(context, member.SessionId, "deletes").ConfigureAwait(false)
                        ?? AltaExitCodes.Success;
                    return refusal == AltaExitCodes.Success;
                };
            }

            var result = await deletion.DeleteSessionAsync(tree.SessionId, withChildren, authorize).WaitAsync(context.CancellationToken).ConfigureAwait(false);
            changed |= result.Deleted.Count != 0 || result.Status == "delete_unconfirmed";
            if (result.Status == "ok")
            {
                AltaJsonlWriter.WriteRecord(context.Stdout, new
                {
                    type = "alta.session.deleted",
                    version = 1,
                    correlationId = context.CorrelationId,
                    sessionId = tree.SessionId,
                    withChildren,
                    deleted = result.Deleted,
                    by = CreateProvenance(context),
                });
                continue;
            }

            // What a partial deletion removed is gone: the window reads its lists again. The rest is not deleted.
            if (changed) NotifySpacesChanged(context);
            if (refusal != AltaExitCodes.Success) return refusal;
            if (callingMember is not null) return DeleteRefused(context, "session_in_use", tree.SessionId, callingMember);
            // A busy child can halt the deletion before all scopes have been checked. Do not name a hidden child.
            if (mobile && result.Status == "session_in_use")
                return Unsupported(context, "session.running", "This session or one of its children is in use. Wait for work to finish before deleting it.");
            return DeleteRefused(context, result.Status, tree.SessionId, result.BlockingSessionId ?? tree.SessionId);
        }

        NotifySpacesChanged(context);
        return AltaExitCodes.Success;
    }

    // The caller that is the user: the command line, or the window, which asks the user on its own.
    private static bool IsUserCaller(AltaCommandContext context)
        => string.Equals(context.Caller.Kind, AltaCallerIdentity.Cli.Kind, StringComparison.OrdinalIgnoreCase)
           || string.Equals(context.Caller.Kind, AltaCallerIdentity.Host.Kind, StringComparison.OrdinalIgnoreCase);

    // A tree of the card: the session with the sessions below it, and the bookmarks of each of them.
    internal sealed record DeletionRow(SessionTreeForDeletion Tree, IReadOnlyDictionary<string, int> Bookmarks);

    // The card of the session of the agent, which no permission mode answers: null when the user allowed it, else the exit code.
    private static async Task<int?> AskSessionDeletionAsync(AltaCommandContext context, int count, string detail)
    {
        if (context.Caller.SourceSessionId is not { Length: > 0 } sessionId || context.Services.Get<SessionRuntimeService>() is not { } runtime)
            return PermissionDenied(context, "session.deleteNoUser", "The card of this session cannot be shown: nothing was deleted. Ask the user to delete the sessions in the CodeAlta window.");
        var request = new AgentSessionDeletionPermissionRequest(new ModelProviderId("alta"), sessionId, DateTimeOffset.UtcNow, null, Guid.NewGuid().ToString("N"), count, detail);
        AgentPermissionDecision decision;
        using (context.PauseTimeLimit())
            decision = await runtime.Permissions.RequestForSessionAsync(sessionId, request, context.CancellationToken).ConfigureAwait(false);
        // A card taken back before the user answered (the run stopped) is not a refusal of the user.
        return decision.Kind is AgentPermissionDecisionKind.AllowOnce ? null
            : decision.Kind is AgentPermissionDecisionKind.Cancel
            ? PermissionDenied(context, "session.deleteNotAnswered", "The card was taken back before the user answered it, as the call stopped. Nothing was deleted.")
            : PermissionDenied(context, "session.deleteDenied", decision.DescribeDenial() + " Nothing was deleted.");
    }

    // What the card says of the sessions: one line per session it deletes, each session below under the one it is below,
    // with what the agent cannot choose (its own project or chat, as a session below can be elsewhere than the one above
    // it; when it changed; its bookmarks) and its title quoted, so that a title cannot pass for the rest of the card. Null
    // when they do not all fit: the user agrees only to sessions the card names. A project gone from the list is "project".
    internal static string? DeletionCardDetail(IReadOnlyList<DeletionRow> rows, IReadOnlyDictionary<string, string> projectNames)
    {
        var text = new StringBuilder();
        foreach (var row in rows)
        {
            var depths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in row.Tree.Members)
            {
                var depth = member.ParentSessionId is { } parent && depths.TryGetValue(parent, out var above) ? above + 1 : 0;
                depths[member.SessionId] = depth;
                if (text.Length != 0) text.Append('\n');
                if (depth != 0) text.Append(' ', 2 * depth).Append("↳ ");
                text.Append(Quote(Shorten(member.Title))).Append(" — ")
                    .Append(member.ProjectId is not { } projectId ? "chat" : projectNames.TryGetValue(projectId, out var project) ? $"project {Quote(Shorten(project))}" : "project")
                    .Append(", updated ").Append(member.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                var marks = row.Bookmarks.GetValueOrDefault(member.SessionId);
                if (marks != 0) text.Append(", ").Append(marks).Append(marks == 1 ? " bookmark" : " bookmarks");
                if (text.Length > MaximumDeletionCardDetail) return null;
            }
        }

        return text.ToString();

        // Never half of a character: the review shows no text that holds one (SessionPermissionService.ValidOwnedText).
        static string Shorten(string text)
        {
            if (text.Length <= MaximumDeletionCardText) return text;
            var kept = MaximumDeletionCardText - 1;
            if (char.IsHighSurrogate(text[kept - 1])) kept--;
            return string.Concat(text.AsSpan(0, kept), "…");
        }
    }

    private static bool IsMobileCaller(AltaCommandContext context)
        => context.Caller.Kind == "plugin" && context.Caller.PluginRuntimeKey == PluginPermissionServiceBridge.MobileRuntimeKey;

    // The spaces the Mobile plugin is assigned to, as the settings have them now; none when it is in every space.
    private static IReadOnlyCollection<string> MobileSpaces(AltaCommandContext context)
    {
        var config = context.Services.Get<CodeAltaConfigStore>()
            ?? new CodeAltaConfigStore(context.Services.Get<CatalogOptions>() ?? throw new InvalidOperationException("The catalog is unavailable."));
        return config.LoadGlobalSpaceAssignments().Of(SpaceResourceKind.Plugin, "mobile");
    }

    // Whether a project is one `alta project list --space` lists for a space of the Mobile plugin, read at the operation:
    // every project is in the default space, and in the other spaces it names.
    private static bool MobileReachesProject(AltaCommandContext context, ProjectDescriptor project)
    {
        var assigned = MobileSpaces(context);
        return assigned.Count == 0 || assigned.Any(space => string.Equals(space, SpaceDescriptor.DefaultId, StringComparison.OrdinalIgnoreCase)
            || project.Spaces.Contains(space, StringComparer.OrdinalIgnoreCase));
    }

    // Read the assignment at the operation, not from the earlier status response or from a phone-supplied argument.
    private static async ValueTask<bool> MobileCanChangeSessionAsync(AltaCommandContext context, SessionViewDescriptor session)
    {
        var assigned = MobileSpaces(context);
        if (assigned.Count == 0) return true;
        if (context.Services.Get<SpaceCatalog>() is not { } spaces) return false;
        var catalog = await spaces.LoadAsync(context.CancellationToken).ConfigureAwait(false);
        var project = string.IsNullOrWhiteSpace(session.SpaceId) && session.ProjectRef is { } id
            ? await spaces.Projects.GetByIdAsync(id, context.CancellationToken).ConfigureAwait(false)
            : null;
        return SpaceCatalog.SessionSpaces(session.SpaceId, project, catalog).Any(space => assigned.Contains(space, StringComparer.OrdinalIgnoreCase));
    }

    private static int MobileSpaceRefused(AltaCommandContext context)
        => Unsupported(context, "space.notAssignedToMobile", "The Mobile plugin cannot change sessions outside its assigned spaces. Nothing was changed.");

    private static int MobileArchivedRefused(AltaCommandContext context)
        => Unsupported(context, "session.archived", "Restore the archived session before changing it.");

    private static int DeleteRefused(AltaCommandContext context, string status, string sessionId, string blockingId)
    {
        var (exitCode, code, message) = DescribeDeleteRefusal(status, sessionId, blockingId);
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, exitCode, message);
        return exitCode;
    }

    // Why a session was not deleted, as the error of the command.
    internal static (int ExitCode, string Code, string Message) DescribeDeleteRefusal(string status, string sessionId, string blockingId)
    {
        var which = string.Equals(blockingId, sessionId, StringComparison.OrdinalIgnoreCase) ? $"Session '{sessionId}'" : $"Session '{blockingId}', below '{sessionId}',";
        return status switch
        {
            "session_missing" => (AltaExitCodes.NotFound, "session.notFound",
                $"Session '{sessionId}' was not found, or moved since it was read: it was not deleted. Check it with `alta session info {sessionId}`."),
            "has_children" => (AltaExitCodes.Unsupported, "session.hasChildren",
                $"Session '{sessionId}' has sessions below it (such as '{blockingId}'): delete them with it (`--with-children`), or delete them first."),
            "descendants_changed" => (AltaExitCodes.Unsupported, "session.descendantsChanged",
                $"The sessions below '{sessionId}' changed while it was being deleted: nothing was deleted. Check them, then run the command again."),
            "remote_children" => (AltaExitCodes.Unsupported, "session.remoteChildren",
                "This session has children on another machine. Use CodeAlta Desktop to review them; nothing was deleted."),
            "invalid_lineage" => (AltaExitCodes.Unsupported, "session.invalidLineage",
                "The session tree has conflicting parent links. Nothing was deleted."),
            "not_authorized" => (AltaExitCodes.Unsupported, "session.notAuthorized", "The full session tree could not be authorized. Nothing was deleted."),
            "session_in_use" => (AltaExitCodes.Unsupported, "session.running",
                $"{which} is at work: a session is deleted when it and the sessions below it are idle. Wait for its run to end, or stop it with `alta session abort {blockingId}`, then delete."),
            "queue_pending" => (AltaExitCodes.Unsupported, "session.queuePending",
                $"{which} has queued prompts. Wait until they are sent, or remove them, then delete."),
            "busy" => (AltaExitCodes.Unsupported, "session.busy",
                "Another change of sessions (a deletion, a move, an archive) is under way: run the command again once it has ended."),
            "closed" => (AltaExitCodes.ServiceUnavailable, "service.closed", "CodeAlta is closing: nothing was done."),
            "delete_partial" => (AltaExitCodes.Failure, "session.deletePartial",
                $"Some sessions were deleted, but deletion of session '{blockingId}' could not be confirmed. Check the remaining sessions before trying again."),
            _ => (AltaExitCodes.Failure, "session.deleteUnconfirmed",
                $"Session '{sessionId}' may not have been deleted: check it with `alta session info {sessionId}` before trying again."),
        };
    }
}
