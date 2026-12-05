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

        var info = await ResolveSessionInfoAsync(context, sessionId, includeChildren: withChildren).ConfigureAwait(false);
        if (info.ExitCode != AltaExitCodes.Success)
        {
            return info.ExitCode;
        }

        // A session that runs is not deleted under its own agent, whether it is the target or below it.
        var session = info.Info!;
        IEnumerable<AltaSessionInfo> members = withChildren ? [session, .. GetChildren(info.Infos, session, recursive: true)] : [session];
        foreach (var member in members)
        {
            if (IsTargetingCallingAgentSession(context, member.Session.SessionId))
            {
                return DeleteRefused(context, "session_in_use", session.Session.SessionId, member.Session.SessionId);
            }

            if (await RefuseSessionOfOtherSpaceAsync(context, member.Session.SessionId, "deletes").ConfigureAwait(false) is { } otherSpace)
            {
                return otherSpace;
            }
        }

        var result = await owner.DeleteSessionAsync(session.Session.SessionId, withChildren).WaitAsync(context.CancellationToken).ConfigureAwait(false);
        if (result.Status != "ok")
        {
            // What a partial deletion removed is gone: the window reads its lists again.
            if (result.Deleted.Count != 0) NotifySpacesChanged(context);
            return DeleteRefused(context, result.Status, session.Session.SessionId, result.BlockingSessionId ?? session.Session.SessionId);
        }

        NotifySpacesChanged(context);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.deleted",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = session.Session.SessionId,
            withChildren,
            deleted = result.Deleted,
            by = CreateProvenance(context),
        });
        return AltaExitCodes.Success;
    }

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
            "session_in_use" => (AltaExitCodes.Unsupported, "session.running",
                $"{which} is at work: a session is deleted when it and the sessions below it are idle. Wait for its run to end, or stop it with `alta session abort {blockingId}`, then delete."),
            "busy" => (AltaExitCodes.Unsupported, "session.busy",
                "Another change of sessions (a deletion, a move, an archive) is under way: run the command again once it has ended."),
            "closed" => (AltaExitCodes.ServiceUnavailable, "service.closed", "CodeAlta is closing: nothing was done."),
            "delete_partial" => (AltaExitCodes.Failure, "session.deletePartial",
                $"Only some sessions were deleted: session '{blockingId}' was not. Check them with `alta session list`, then run the command again."),
            _ => (AltaExitCodes.Failure, "session.deleteUnconfirmed",
                $"Session '{sessionId}' may not have been deleted: check it with `alta session info {sessionId}` before trying again."),
        };
    }
}
