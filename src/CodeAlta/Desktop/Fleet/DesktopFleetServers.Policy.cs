using CodeAlta.Fleet.Server;

namespace CodeAlta.Desktop.Fleet;

// The signed policy of a server and its kill switch (doc/fleet/security-and-privacy.md, policies and the kill switch): read and
// verified as this computer verifies it, and signed with its key when its person is a signer and says so.
internal sealed partial class DesktopFleetServers
{
    /// <summary>Gets the policy of a server as this computer verifies it: the one of the connector of the link while it runs.</summary>
    /// <param name="linkId">The link.</param>
    /// <returns>The anchored policy of the link.</returns>
    /// <exception cref="KeyNotFoundException">No such link.</exception>
    public FleetOrganizationPolicy PolicyOf(string linkId)
    {
        var link = _store.List().FirstOrDefault(candidate => candidate.Id == linkId) ?? throw new KeyNotFoundException($"No server link has the id '{linkId}'.");
        if (Volatile.Read(ref _connections)?.Find(linkId)?.Connector is { } running && running.ServerAddress == link.Address && Handler is null) return running.Policy;
        return new FleetOrganizationPolicy(AccessOf(linkId), Path.Combine(_store.LinkFolder(link.Id), FleetOrganizationPolicy.PinFileName));
    }

    /// <summary>
    /// Returns the server whose verified organization policy disables external <c>codealta://</c> deep links, or null.
    /// Checks live connectors first, and falls back to persisted <c>policy.json</c> files on disk during cold start
    /// before connectors have connected (without creating a device identity on local-only profiles).
    /// </summary>
    public string? DeepLinksBlockedBy()
    {
        try
        {
            var connections = Volatile.Read(ref _connections)?.ReadConnections()
                ?? _store.List().Select(static link => new FleetServerConnection(link, null));
            return DeepLinksBlockedBy(connections, _store.LinkFolder);
        }
        catch (Exception exception) when (exception is FleetServerLinksException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return "Fleet";
        }
    }

    internal static string? DeepLinksBlockedBy(IEnumerable<FleetServerConnection> connections, Func<string, string> linkFolder)
    {
        foreach (var (link, connector) in connections)
        {
            if (link.State == FleetServerLinkStates.Revoked) continue;
            // Another link may already be live while this one has no connector yet.
            if (connector is not null && connector.ServerAddress == link.Address && connector.Policy is { } live)
            {
                if (live.KeptPolicyUnreadable || live.Current?.Rules.DeepLinks == false) return link.Url;
                if (live.Current is not null) continue;
            }
            if (FleetOrganizationPolicy.IsKeptDeepLinksBlocked(Path.Combine(linkFolder(link.Id), FleetOrganizationPolicy.PinFileName))) return link.Url;
        }
        return null;
    }
}
