using System.Collections.Frozen;

namespace CodeAlta.LiveTool.Scripts;

/// <summary>The session and project whose MCP directory a run can see.</summary>
/// <param name="SessionId">The session that called exec.</param>
/// <param name="ProjectDirectory">The project folder, or the working folder when no project root was found.</param>
/// <param name="SpaceId">The space of the session, when known.</param>
public sealed record CodeModeMcpMetadataRequest(string SessionId, string? ProjectDirectory, string? SpaceId);

/// <summary>Information shared by the tools of one MCP server, not part of their schemas.</summary>
/// <param name="ServerKey">The configured server key, before conversion to a script identifier.</param>
/// <param name="Summary">A short description of the server's capabilities.</param>
/// <param name="Instructions">Server instructions applicable to this session, for help and declarations on this server.</param>
/// <param name="UiToolNames">The server's own names of tools that can show a rendered view.</param>
public sealed record CodeModeMcpServerMetadata(string ServerKey, string? Summary = null, string? Instructions = null, IReadOnlySet<string>? UiToolNames = null)
{
    /// <summary>Gets the server's display title, if supplied.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the server's description of its capabilities, if supplied.</summary>
    public string? Description { get; init; }
}

/// <summary>The MCP directory visible to a single run, filtered by the host for the session's space and sandbox.</summary>
/// <param name="Servers">Cached server information by configured server key.</param>
/// <param name="UncachedServers">Configured server keys that have not yet been indexed.</param>
public sealed record CodeModeMcpMetadata(IReadOnlyDictionary<string, CodeModeMcpServerMetadata> Servers, IReadOnlyList<string> UncachedServers)
{
    /// <summary>Gets the directory for a host without MCP metadata.</summary>
    public static CodeModeMcpMetadata Empty { get; } = new(FrozenDictionary<string, CodeModeMcpServerMetadata>.Empty, []);
}
