namespace CodeAlta.LiveTool;

/// <summary>
/// Says which sessions are sandboxed, for a host that does not give the commands the runtime of its sessions. Where
/// neither is given, commands cannot establish eligibility for external contributions.
/// </summary>
/// <param name="Of">Gives the sandbox of a session. Return null only for a known unrestricted session;
/// return a sandbox with no servers when the session is unknown.</param>
public sealed record AltaSandboxedSessions(Func<string, CancellationToken, Task<AltaSessionSandbox?>> Of);

/// <summary>The sandbox of a session, as the commands of <c>alta</c> see it.</summary>
/// <param name="Profile">The name of its profile, or of the profile that could not be used.</param>
/// <param name="McpServers">The MCP servers it may use.</param>
public sealed record AltaSessionSandbox(string Profile, IReadOnlyList<string> McpServers)
{
    /// <summary>The effective filesystem reach for a host without a session runtime. Without one it cannot show files outside the container.</summary>
    public CodeAlta.Orchestration.Runtime.SessionSandboxReach? Reach { get; init; }
}
