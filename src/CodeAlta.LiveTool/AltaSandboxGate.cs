using System.Collections.Frozen;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.LiveTool;

/// <summary>
/// What a sandboxed session may do with <c>alta</c>. Its commands run in CodeAlta, with the rights of the user, outside
/// its sandbox: it runs only the commands listed here, which read what it may read, or act on itself and on the
/// sessions it created, and every other command is refused, those of plugins included.
/// </summary>
internal static class AltaSandboxGate
{
    // Paths of commands under `alta`; a path allows the commands under it. What is not here is refused: a command that
    // starts a program (terminals, plugin builds, automations, MCP servers), changes what runs outside the sandbox
    // (prompts, spaces, labels, projects, settings), drives the window, or uses the accounts of the user to change something.
    private static readonly FrozenSet<string> Allowed = new[]
    {
        // The providers are read; testing them again starts their programs, outside the sandbox.
        "version", "ask", "notes", "note", "memory list", "memory read", "memory search", "memory save", "skill", "skills", "skills_activate", "tool", "provider list", "provider model list", "model", "documentation",
        "task", "plan", "tag", "review", "reminder", "job", "adaptive", "workflow", "script list", "script show", "script check", "script edit", "diff", "editor", "search", "sandbox list", "sandbox show", "sandbox status",
        "prompt list", "prompt show", "plugin list", "plugin status", "plugin api", "settings list", "settings get", "settings open", "release-notes",
        "project list", "project show", "project resolve", "project current", "project manifest show", "project manifest scan", "space list", "space show", "space current", "label list", "label show",
        // Scene metadata reads only; authoring, browser capture, exports and persistent mutations stay outside the sandbox.
        "scene list", "scene show", "scene current", "scene validate",
        "issue trackers", "issue list", "issue filters", "issue views", "issue show",
        "issues trackers", "issues list", "issues filters", "issues views", "issues show",
        "mcp activate", "mcp list", "mcp status", "mcp tool", "mcp skill",
        // No artifact commands: even a plain preview runs scripts in a browser outside the sandbox.
        // The browser of a sandboxed session keeps to its sandbox: the isolated profile, the network of its profile through
        // a proxy, its folders.
        "browser list", "browser activate", "browser status", "browser close", "browser deactivate",
        "session current", "session create", "session fork", "session send", "session queue", "session queued", "session unqueue", "session steer", "session unsteer", "session request",
        "session message", "session tail", "session events", "session tool", "session result", "session info", "session status", "session choices",
        "session abort", "session compact", "session title", "session label", "session metrics", "session archive-policy list",
        // The machines its sessions elsewhere run on: what it starts or drives there carries its sandbox as a floor, and a
        // profile without the fleet refuses them in the commands (`SessionRuntimeService.GetFleetFloorAsync`).
        "session machines",
        // To a new worktree, or the folder of its project: an existing checkout elsewhere is refused by the command itself.
        "session set_worktree",
        // The fleet is read; what starts or changes work on another machine is refused (doc/fleet/security-and-privacy.md, rule 8).
        "fleet machine", "fleet move status", "fleet automation list", "fleet automation runs", "fleet statistics", "fleet update status", "fleet health",
        // People and access are read; a proposal is not made from a sandbox.
        "fleet access show", "fleet access people", "fleet access teams", "fleet access grants", "fleet access owners", "fleet access transfers", "fleet access review",
        "fleet access proposals", "fleet access identities", "fleet access document",
        // The audit log is read, as access is: it holds no content, and the command writes no file.
        "fleet audit list", "fleet audit verify",
        // The policy is read, as access is.
        "fleet policy show",
        // The model servers are read; what downloads, starts or changes them is refused.
        "llama machine list", "llama status", "llama build list", "llama hub search", "llama hub show", "llama model list", "llama download list",
        "llama server list", "llama server show", "llama server log",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the sandbox of a session, or null when it is not sandboxed.</summary>
    // A caller outside the session catalog retains ordinary command semantics, but never proves
    // eligibility for external contributions. A resolved sandbox with an empty server list is still a sandbox.
    public static async Task<(AltaSessionSandbox? Sandbox, bool Unrestricted)> ResolveAsync(AltaCommandContext context, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return default;
        if (context.Services.Get<AltaSandboxedSessions>() is { } sessions)
        {
            var resolved = await sessions.Of(sessionId.Trim(), context.CancellationToken).ConfigureAwait(false);
            return (resolved, resolved is null);
        }
        if (context.Services.Get<SessionRuntimeService>() is not { } runtime) return default;
        var sandbox = await runtime.TryGetSessionSandboxAsync(sessionId.Trim(), context.CancellationToken).ConfigureAwait(false);
        if (sandbox is null) return default;
        return sandbox.IsSandboxed
            ? (new AltaSessionSandbox(sandbox.Profile?.Name ?? sandbox.Choice.Profile ?? "?", sandbox.Profile?.McpServers ?? []), false)
            : (null, true);
    }

    public static async Task<AltaSessionSandbox?> OfAsync(AltaCommandContext context, string sessionId)
        => (await ResolveAsync(context, sessionId).ConfigureAwait(false)).Sandbox;

    /// <summary>Gets the sandbox of the calling session, or null when it is not sandboxed or no session calls.</summary>
    public static async Task<AltaSessionSandbox?> OfCallerAsync(AltaCommandContext context)
        => context.Caller.SourceSessionId?.Trim() is { Length: > 0 } callerId ? await OfAsync(context, callerId).ConfigureAwait(false) : null;

    /// <summary>Gets the folder the calling session works in, as CodeAlta knows it: its worktree, else its working directory; null when unknown.</summary>
    public static async Task<string?> FolderOfCallerAsync(AltaCommandContext context)
    {
        if (context.Caller.SourceSessionId?.Trim() is not { Length: > 0 } callerId || context.Services.Get<SessionRuntimeService>() is not { } runtime) return null;
        // A session that calls runs: it is attached.
        var session = await runtime.TryGetActiveSessionDescriptorAsync(callerId, context.CancellationToken).ConfigureAwait(false);
        return session is null ? null : session.WorktreeDirectory ?? session.WorkingDirectory;
    }

    /// <summary>Gets whether a sandboxed session may run a command.</summary>
    /// <param name="commandPath">The path of the command, as the parser resolves it (<c>alta session send</c>).</param>
    public static bool Allows(string commandPath)
    {
        var words = commandPath.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // The path starts with the name of the application.
        for (var count = words.Length; count > 1; count--)
        {
            if (Allowed.Contains(string.Join(' ', words, 1, count - 1)))
                return !string.Equals(words[1], "plugin", StringComparison.OrdinalIgnoreCase) || words.Length == 3;
        }

        return false;
    }

    /// <summary>The refusal of a command to a sandboxed session.</summary>
    public static string Refusal(AltaSessionSandbox sandbox, string what)
        => $"This session is sandboxed (profile '{sandbox.Profile}'): it cannot {what}, which would run outside its sandbox. Do the work with the tools of the session, or ask the user.";
}
