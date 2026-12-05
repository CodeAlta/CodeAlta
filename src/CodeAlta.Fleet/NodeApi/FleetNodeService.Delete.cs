using CodeAlta.Catalog;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Fleet.NodeApi;

public sealed partial class FleetNodeService
{
    // Deletes a session as the window of this machine would: the title the caller showed must still be the listed one, the
    // session must be idle and without children, and the runtime holds the rest (a run, a queue, another process).
    // A retry of the same key gets the first answer, so a reply lost on the way never reads as a session already gone.
    private Task<FleetDeleteSessionResult> DeleteSessionAsync(FleetNodeCall call, FleetDeleteSessionParams parameters, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(parameters.ConfirmedTitle) || parameters.ConfirmedTitle.Length > MaxTitleLength)
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "The title shown when asking to delete is required.");
        return Once(call, FleetNodeJsonContext.Default.FleetDeleteSessionResult, () => DeleteSessionCoreAsync(parameters, CancellationToken.None));
    }

    private async Task<FleetDeleteSessionResult> DeleteSessionCoreAsync(FleetDeleteSessionParams parameters, CancellationToken cancellationToken)
    {
        var id = await RequireRemoteSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        OwnedWorkspaceSnapshot snapshot;
        try
        {
            snapshot = await _host.WorkspaceReads.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OwnedWorkspaceBusyException)
        {
            throw new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, "The node is busy reading its sessions.");
        }

        var session = snapshot.Sessions.FirstOrDefault(value => value.SessionId == id);
        if (session is null) return new("session_missing");
        var (kind, project, _) = Scope(session, snapshot);
        if (kind is null) return new("session_missing");
        if (project is { Archived: true }) return new("scope_missing");
        var title = SessionRuntimeService.ListedTitle(session, kind, project);
        if (!string.Equals(title, parameters.ConfirmedTitle, StringComparison.Ordinal)) return new("session_missing");

        // Seat and budget queues live outside the owned runtime. Check them under its deletion claim, as their writer
        // takes a work claim before promising to send a prompt later.
        var status = await _host.Commands.DeleteCatalogSessionAsync(id, project?.Id, project?.ProjectPath ?? _host.CatalogOptions.GlobalRoot, title,
            requireRemoteAccess: true, hasQueuedSend: sessionId => HeldSends.HasSendFor(sessionId)).ConfigureAwait(false);
        return new(status);
    }
}
