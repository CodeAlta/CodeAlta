using System.Globalization;
using System.Text;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.LiveTool;

// `alta session delete`: deletes sessions by id through the tree deletion of the window (ISessionDeletion). The user, from
// no session, deletes at once, and so does the phone, which asked on its own screen. An agent deletes archived sessions
// only, after the user agrees on a card of its session that no permission mode answers, and only what the card showed.
internal sealed partial class BuiltInAltaCommandContributor
{
    // The sessions the card names one by one; the others are counted.
    internal const int MaximumDeletionCardRows = 20;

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
            "One card lists them all; nothing is deleted until the user answers Delete there, and no permission mode answers it.",
            "A session restored, or a session below added, since the card is not deleted.",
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
        // An agent asks the user on a card of its session; the phone asked on its own screen.
        var agent = !mobile && context.Caller.SourceSessionId is not null;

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
        var rows = trees.Select(tree => new DeletionRow(tree, tree.ProjectId is { } projectId && projects.TryGetValue(projectId, out var project) ? project.DisplayName : null,
            tree.Members.Sum(member => bookmarks.GetValueOrDefault(member.SessionId)))).ToArray();
        var count = trees.Sum(static tree => tree.Members.Count);

        if (dryRun)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.session.deletePlan",
                version = 1,
                correlationId = context.CorrelationId,
                count,
                sessions = rows.Select(static row => new
                {
                    sessionId = row.Tree.SessionId,
                    title = row.Tree.Title,
                    projectId = row.Tree.ProjectId,
                    project = row.Project,
                    updatedAt = row.Tree.Members[0].UpdatedAt,
                    below = row.Tree.Descendants,
                    bookmarks = row.Bookmarks,
                }).ToArray(),
            });
            return AltaExitCodes.Success;
        }

        if (agent && await AskSessionDeletionAsync(context, count, DeletionCardDetail(rows)).ConfigureAwait(false) is { } refused) return refused;

        var changed = false;
        foreach (var tree in trees)
        {
            var refusal = AltaExitCodes.Success;
            string? callingMember = null;
            Func<SessionViewDescriptor, ValueTask<bool>>? authorize = null;
            if (mobile || context.Caller.SourceSessionId is not null)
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

    // A tree of the card: the session, the name of its project (null for a chat or a project that is gone), and the
    // bookmarks of its sessions.
    internal sealed record DeletionRow(SessionTreeForDeletion Tree, string? Project, int Bookmarks);

    // The card of the session of the agent, which no permission mode answers: null when the user allowed it, else the exit code.
    private static async Task<int?> AskSessionDeletionAsync(AltaCommandContext context, int count, string detail)
    {
        if (context.Caller.Kind != "agent" || context.Caller.SourceSessionId is not { Length: > 0 } sessionId
            || context.Services.Get<SessionRuntimeService>() is not { } runtime)
            return PermissionDenied(context, "session.deleteNoUser", "Only an agent of a session deletes sessions with this command, after the user agrees on its card. Delete them in the CodeAlta window.");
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

    // What the card says of the sessions: one line per session named, with what the agent cannot choose (where it is,
    // when it changed, what goes with it) and its title quoted, so that a title cannot pass for the rest of the card.
    internal static string DeletionCardDetail(IReadOnlyList<DeletionRow> rows)
    {
        var lines = rows.Select(static row =>
        {
            var line = new StringBuilder(Quote(Shorten(row.Tree.Title)));
            line.Append(" — ").Append(row.Tree.ProjectId is null ? "chat" : row.Project is { } project ? $"project {Quote(Shorten(project))}" : "project")
                .Append(", updated ").Append(row.Tree.Members[0].UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var below = row.Tree.Members.Count - 1;
            if (below != 0) line.Append(", ").Append(below).Append(below == 1 ? " session below" : " sessions below");
            if (row.Bookmarks != 0) line.Append(", ").Append(row.Bookmarks).Append(row.Bookmarks == 1 ? " bookmark" : " bookmarks");
            return line.ToString();
        }).ToList();

        // A card shows what it holds in full: the rows that do not fit are counted, never cut.
        var shown = Math.Min(lines.Count, MaximumDeletionCardRows);
        while (true)
        {
            var more = lines.Count - shown;
            var text = string.Join('\n', lines.Take(shown)) + (more == 0 ? string.Empty : $"\nand {more} more");
            if (text.Length <= MaximumDeletionCardDetail || shown == 0) return text;
            shown--;
        }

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
