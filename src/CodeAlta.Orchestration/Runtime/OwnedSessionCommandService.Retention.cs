using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class OwnedSessionCommandService
{
    // Retirement reserves the exclusive slot for one inactive session only: commands for every other session go on.
    internal Task<string> RetireCatalogSessionAsync(AgentSessionMetadata candidate,
        DateTimeOffset cutoff, SessionRetentionProtection protection, ISessionStatisticsRetirementArchive? archive,
        SessionRetentionPass? pass, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_closed || _retained) return Task.FromResult("closed");
            if (IsSessionHeld(candidate.SessionId) || Asks.List(candidate.SessionId).Head is not null)
                return Task.FromResult("busy");
            return ReserveCatalogWork(
                () => _runtime.RetireOwnedCatalogSessionAsync(candidate, cutoff, protection, archive, pass, cancellationToken),
                static exception => exception is OperationCanceledException ? "canceled" : "retirement_unconfirmed",
                retiringSessionId: candidate.SessionId);
        }
    }

    // Called under the gate. A deletion or a provider change holds every session; a retirement holds only its own.
    private bool Reserved(string sessionId)
        => _deleteWork is not null && (_retiringSessionId is null || Retiring(sessionId));

    // Called under the gate. Steering or stopping the run of a session changes no
    // catalog: an archive, a deletion, a move or a provider change refuses a session at work, and the runtime checks the
    // exact target on the actor of the session. So only the retirement of that very session holds them, not a
    // reservation for the others (an archive retires the attachments of its sessions one after the other, and they
    // waited all that time).
    private bool Retiring(string sessionId)
        => _deleteWork is not null && string.Equals(_retiringSessionId, sessionId, StringComparison.OrdinalIgnoreCase);
}
