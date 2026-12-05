using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.CommandLine;

namespace CodeAlta.LiveTool;

internal sealed partial class BuiltInAltaCommandContributor
{
    private static Command CreateSessionDeleteCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var withChildren = false;
        var command = Leaf("delete", "Delete a session and its history for good. Its project, its folder and its files are never touched.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add("with-children", "Delete the sessions below it too. Without it, a session that has sessions below it is not deleted.", value => withChildren = value is not null);
        command.Add(async (_, _) => await HandleSessionDeleteAsync(context, sessionId, withChildren).ConfigureAwait(false));
        AddHelpText(command,
            "Delete a session only when the user asks for it: it cannot be undone. To put a session aside and keep its history, use `alta session archive <session-id>`.",
            "The session and the sessions below it must be idle: no run, no queued prompt, no question or permission waiting, no background work.",
            "An agent deletes only sessions of its own space and the sessions it created, never the session it runs in.",
            "A session with children on another machine must be deleted from the desktop.",
            "Examples:",
            "  `alta session delete <session-id>`",
            "  `alta session delete <session-id> --with-children`");
        return command;
    }

    private static async ValueTask<int> HandleSessionDeleteAsync(AltaCommandContext context, string? sessionId, bool withChildren)
    {
        const string commandPath = "alta session delete";
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", commandPath);
        }

        sessionId = sessionId.Trim();
        context.ClaimSessionWork(sessionId);
        if (!context.TryGetRequired<ISessionDeletion>(nameof(ISessionDeletion), out var owner))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var info = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (info.ExitCode != AltaExitCodes.Success)
        {
            return info.ExitCode;
        }

        var session = info.Info!;
        var resolvedId = session.Session.SessionId;
        if (IsTargetingCallingAgentSession(context, resolvedId))
            return DeleteRefused(context, "session_in_use", resolvedId, resolvedId);
        if (await RefuseSessionOfOtherSpaceAsync(context, resolvedId, "deletes").ConfigureAwait(false) is { } otherSpace)
            return otherSpace;

        var mobile = IsMobileCaller(context);
        Func<SessionViewDescriptor, ValueTask<bool>>? authorize = null;
        var refusal = AltaExitCodes.Success;
        string? callingMember = null;
        if (mobile || context.Caller.SourceSessionId is not null)
        {
            authorize = async member =>
            {
                if (mobile)
                {
                    if (string.Equals(member.SessionId, resolvedId, StringComparison.OrdinalIgnoreCase)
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
                refusal = await RefuseOtherSessionToSandboxAsync(context, member).ConfigureAwait(false)
                    ?? await RefuseSessionOfOtherSpaceAsync(context, member.SessionId, "deletes").ConfigureAwait(false)
                    ?? AltaExitCodes.Success;
                return refusal == AltaExitCodes.Success;
            };
        }

        var result = await owner.DeleteSessionAsync(resolvedId, withChildren, authorize).WaitAsync(context.CancellationToken).ConfigureAwait(false);
        if (refusal != AltaExitCodes.Success) return refusal;
        if (callingMember is not null) return DeleteRefused(context, "session_in_use", resolvedId, callingMember);
        if (result.Status != "ok")
        {
            // What a partial deletion removed is gone: the window reads its lists again.
            if (result.Deleted.Count != 0 || result.Status == "delete_unconfirmed") NotifySpacesChanged(context);
            // A busy child can halt the deletion before all scopes have been checked. Do not name a hidden child.
            if (mobile && result.Status == "session_in_use")
                return Unsupported(context, "session.running", "This session or one of its children is in use. Wait for work to finish before deleting it.");
            return DeleteRefused(context, result.Status, resolvedId, result.BlockingSessionId ?? resolvedId);
        }

        NotifySpacesChanged(context);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.deleted",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = resolvedId,
            withChildren,
            deleted = result.Deleted,
            by = CreateProvenance(context),
        });
        return AltaExitCodes.Success;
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
            "session_missing" => (AltaExitCodes.NotFound, "session.notFound", $"Session '{sessionId}' was not found."),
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
