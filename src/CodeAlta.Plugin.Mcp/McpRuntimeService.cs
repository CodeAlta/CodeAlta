using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Catalog.Secrets;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Mcp;

internal sealed record McpRuntimeRequest
{
    public string? ProjectDirectory { get; init; }

    // Effective execution workspace (such as an active git worktree) used for ${workspaceFolder} and
    // ${workspaceFolderBasename} when it differs from ProjectDirectory; null defaults to ProjectDirectory.
    public string? WorkspaceDirectory { get; init; }

    internal string? EffectiveWorkspaceDirectory
        => !string.IsNullOrWhiteSpace(WorkspaceDirectory) ? Path.GetFullPath(WorkspaceDirectory)
            : !string.IsNullOrWhiteSpace(ProjectDirectory) ? Path.GetFullPath(ProjectDirectory)
            : null;

    public string? UserHomeDirectory { get; init; }

    // The CodeAlta root in place of <home>/.alta (McpHome.CodeAltaRoot).
    public string? CodeAltaRoot { get; init; }

    public McpHome Home
    {
        get => new(UserHomeDirectory, CodeAltaRoot) { ResolveCopilotFolder = _resolveCopilotFolder };
        init => (UserHomeDirectory, CodeAltaRoot, _resolveCopilotFolder) = (value.UserHomeDirectory, value.CodeAltaRoot, value.ResolveCopilotFolder);
    }

    private readonly Func<string?>? _resolveCopilotFolder;

    // The space of the session the request is for; null applies none (the user, outside any session). A server the
    // space does not have is refused whatever defines it and whatever its policy says.
    public string? SpaceId { get; init; }

    // The variables of the session a stdio server is started for (the Git and GitHub identity of its space), under
    // the variables the server's own definition gives; null for none. A server is never shared between two of them.
    public CodeAlta.Agent.AgentProcessEnvironment? Environment { get; init; }

    public bool AllowOAuthBrowserLogin { get; init; }

    public bool ForceOAuth { get; init; }

    public bool OpenOAuthBrowser { get; init; } = true;

    public Action<string>? OAuthStatus { get; init; }

    /// <summary>Receives the address to open and the deadline of a browser login, beside the status text.</summary>
    public Action<McpOAuthBrowserPrompt>? OAuthPrompt { get; init; }

    /// <summary>How long a browser login waits for the browser; the connection's startup budget is extended by as much.</summary>
    public TimeSpan OAuthBrowserTimeout { get; init; } = McpOAuthBrowserAuthorization.DefaultTimeout;

    /// <summary>
    /// The browser of another computer (a desktop that signs a node in), in place of the browser and the listener of this one:
    /// it is given the page to open and the loopback address its browser comes back to, and returns the callback it caught.
    /// The code verifier stays here, where the code is exchanged and the tokens kept. Null for this computer's browser.
    /// </summary>
    public McpOAuthForwardedAuthorize? OAuthForwarded { get; init; }
}

internal sealed record McpRuntimeDiagnostic
{
    public required string Code { get; init; }

    public required string Message { get; init; }

    public string? Server { get; init; }

    public string? Tool { get; init; }

    public string? Transport { get; init; }
}

internal sealed record McpRuntimeTool
{
    public required string Server { get; init; }

    public required string Name { get; init; }

    public required string Alias { get; init; }

    public string? Title { get; init; }

    public string? Description { get; init; }

    public required JsonElement InputSchema { get; init; }

    public JsonElement? OutputSchema { get; init; }
    public bool ReadOnly { get; init; }

    public bool Enabled { get; init; } = true;

    public string? DisabledReason { get; init; }

    // The `ui://` resource of the view its server shows for its calls (MCP Apps), or null.
    public string? UiResourceUri { get; init; }

    // Who may call it, `model`, `app` or both (McpApps); null when the server does not say, which is both.
    public IReadOnlyList<string>? Visibility { get; init; }

    // The version its server gives of itself, which an automation pins an allowed tool to; null when it gives none.
    public string? ServerVersion { get; init; }
}

internal sealed record McpRuntimeToolSearchResult
{
    public IReadOnlyList<McpRuntimeTool> Tools { get; init; } = [];

    public IReadOnlyList<McpRuntimeDiagnostic> Diagnostics { get; init; } = [];

    // The instructions of the servers that gave some, by server (McpServerInstructions).
    public IReadOnlyDictionary<string, string> Instructions { get; init; } = McpServerInstructions.None;
}

internal enum McpCachedServerStatus
{
    Uncached,
    CachedEmpty,
    Cached,
}

internal sealed record McpCachedServer(string ServerKey, McpCachedServerStatus Status)
{
    public IReadOnlyList<McpRuntimeTool> Loaded { get; init; } = [];
    public IReadOnlyList<McpRuntimeTool> Deferred { get; init; } = [];
    public int EligibleToolCount => Loaded.Count + Deferred.Count;
    public IReadOnlyList<string> RepresentativeToolNames { get; init; } = [];
    public bool HasUiTools { get; init; }
    public string? ServerTitle { get; init; }
    public string? ServerDescription { get; init; }
    public string? Instructions { get; init; }
}

// Retain activations against ConfiguredServerKeys, not VisibleServers: a sandbox grant can be temporary.
internal sealed record McpCachedCatalog(
    IReadOnlyList<string> ConfiguredServerKeys,
    IReadOnlyList<McpCachedServer> VisibleServers,
    McpPolicyOptions Policy,
    IReadOnlySet<string> AutoActivatedServers);

// The tools of the servers as CodeAlta last listed them, for a provider that defers tools: those the policy keeps loaded and
// those that are deferred.
internal sealed record McpCachedToolsResult(IReadOnlyList<McpRuntimeTool> Loaded, IReadOnlyList<McpRuntimeTool> Deferred)
{
    // The instructions the servers of these tools gave when they were listed for the project and the identity of the
    // request, by server; none when the policy keeps the servers out of the prompt (discover_in_prompt).
    public IReadOnlyDictionary<string, string> Instructions { get; init; } = McpServerInstructions.None;
}

internal sealed record McpRuntimeServerTestResult
{
    public required string Server { get; init; }

    public IReadOnlyList<McpRuntimeTool> Tools { get; init; } = [];

    public IReadOnlyList<McpRuntimeDiagnostic> Diagnostics { get; init; } = [];
}

internal sealed record McpRuntimeToolCallResult
{
    public required string Server { get; init; }

    public required string Name { get; init; }

    public required string Alias { get; init; }

    public bool IsError { get; init; }

    public IReadOnlyList<McpRuntimeContentBlock> Content { get; init; } = [];

    public string? ContentText { get; init; }

    public JsonElement? StructuredContent { get; init; }

    public bool Truncated { get; init; }

    // For a tool with a view: what the view is given, as the server sent it (not redacted), within its own budget.
    [System.Text.Json.Serialization.JsonIgnore]
    public McpRuntimeAppResult? App { get; init; }
}

// What the view of a tool call receives: its server and resource, and the structured content, the `_meta` and the
// content blocks of the result as the server sent them; each is null when it is absent or over the budget of a view.
internal sealed record McpRuntimeAppResult(string ResourceUri, JsonElement? StructuredContent, JsonElement? Meta, JsonElement? Content = null);

// The view of a tool, read from its server: its HTML and what it declares of its needs.
internal sealed record McpRuntimeAppResource(string Html, McpAppResourceMeta Meta);

internal sealed record McpRuntimeContentBlock
{
    public required string Type { get; init; }

    public string? Text { get; init; }

    public string? MimeType { get; init; }

    public string? Summary { get; init; }

    /// <summary>The bytes of an image block, in base64: what a direct tool attaches to its result.</summary>
    /// <remarks>Never written to a command's output, which names the image by its <see cref="Summary"/>.</remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ImageBase64 { get; init; }
}

internal sealed partial class McpRuntimeService : IAsyncDisposable
{
    private const int FailedTransportReadDrainDelayMilliseconds = 50;

    // Largest image of a tool result kept for the model; a session then makes it fit what a model accepts.
    private const int MaximumImageBytes = 32 * 1024 * 1024;

    // Largest structured content or `_meta` of a result kept for its view, and largest HTML of a view (MCP Apps).
    internal const int MaximumAppResultChars = 1024 * 1024;
    internal const int MaximumAppResourceBytes = 2 * 1024 * 1024;

    private readonly McpConfigDiscovery _discovery = new();
    private readonly McpPolicyLoader _policyLoader = new();
    private readonly Lock _serversGate = new();
    private readonly Dictionary<string, ServerRuntimeState> _servers = new(StringComparer.Ordinal);
    private bool _disposed;
    private readonly McpHome _home;
    private readonly McpConfigCache? _configCache;

    // Requests without their own home read global configuration, policy and OAuth tokens under this one.
    public McpRuntimeService(McpHome home = default)
        : this(home, configCache: null)
    {
    }

    // With the cache of a plugin, the configuration and the policy are read again only when one of their files changed.
    public McpRuntimeService(McpHome home, McpConfigCache? configCache)
        : this(home, configCache, advertiseApps: false)
    {
    }

    // A host that shows the views of MCP Apps tells the servers it starts, which may then list other tools.
    public McpRuntimeService(McpHome home, McpConfigCache? configCache, bool advertiseApps)
        : this(home, configCache, advertiseApps, loadsSkills: false)
    {
    }

    // A host that loads the skills of MCP servers tells the servers it starts, and lists their skills when they publish some.
    public McpRuntimeService(McpHome home, McpConfigCache? configCache, bool advertiseApps, bool loadsSkills)
    {
        _home = home;
        _configCache = configCache;
        AdvertiseApps = advertiseApps;
        LoadsSkills = loadsSkills;
    }

    // Whether the servers are told that this host shows the views of MCP Apps (McpApps.ExtensionId).
    public bool AdvertiseApps { get; }

    // Whether the servers are told that this host loads their skills (McpSkills.ExtensionId), and their skills are listed.
    public bool LoadsSkills { get; }

    /// <summary>Maximum time to wait for a single MCP client to close during disposal before moving on.</summary>
    internal TimeSpan ClientDisposeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public async ValueTask DisposeAsync()
    {
        (string ServerKey, McpClient Client)[] clients;
        lock (_serversGate)
        {
            if (_disposed) return;
            _disposed = true;
            clients = _servers.Values
                .Where(static state => state.Client is not null)
                .Select(static state => (state.ServerKey, Client: state.Client!))
                .ToArray();
            _servers.Clear();
        }

        if (clients.Length == 0) return;
        if (clients.Length == 1)
        {
            await DisposeClientAsync(clients[0].ServerKey, clients[0].Client, ClientDisposeTimeout).ConfigureAwait(false);
            return;
        }

        await Task.WhenAll(clients.Select(item => DisposeClientAsync(item.ServerKey, item.Client, ClientDisposeTimeout))).ConfigureAwait(false);
    }

    internal static Task DisposeClientAsync(string serverKey, IAsyncDisposable client, TimeSpan timeout)
        => DisposeClientAsync(serverKey, client, timeout, LogDisposeWarning);

    internal static async Task DisposeClientAsync(string serverKey, IAsyncDisposable client, TimeSpan timeout, Action<string> logWarning)
    {
        var disposeTask = client.DisposeAsync().AsTask();
        try
        {
            await disposeTask.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = disposeTask.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            logWarning($"Closing MCP server '{serverKey}' timed out after {timeout.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} s.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Log only the logical server key and exception type so URLs, tokens or headers in free-form error text never leak.
            logWarning($"Closing MCP server '{serverKey}' failed ({exception.GetType().Name}).");
        }
    }

    private static void LogDisposeWarning(string message)
    {
        if (!LogManager.IsInitialized) return;
        try { LogManager.GetLogger("CodeAlta.Plugin.Mcp").Warn(message); }
        catch (InvalidOperationException) { }
    }

    public async Task<McpRuntimeToolSearchResult> SearchToolsAsync(
        McpRuntimeRequest request,
        string? serverFilter,
        string? query,
        CancellationToken cancellationToken,
        bool useCache = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        var context = LoadContext(request);
        var diagnostics = new List<McpRuntimeDiagnostic>();
        var tools = new List<McpRuntimeTool>();
        Dictionary<string, string>? instructions = null;
        var matchedServer = false;
        foreach (var server in context.Config.EffectiveServers)
        {
            if (!MatchesServer(server.Definition.Key, serverFilter))
            {
                continue;
            }

            matchedServer = true;
            // The tools CodeAlta listed less than a day ago are searched without starting the server.
            var listing = useCache ? CachedTools(context, server) : null;
            if (listing is null)
            {
                var state = await GetServerStateAsync(context, server, cancellationToken).ConfigureAwait(false);
                if (state.Diagnostic is not null)
                {
                    diagnostics.Add(state.Diagnostic);
                    continue;
                }

                listing = (state.Tools, state.Instructions);
            }

            var listed = tools.Count;
            tools.AddRange(listing.Value.Tools.Where(static tool => tool.Enabled && McpApps.IsVisibleToModel(tool.Visibility)));
            if (listing.Value.Instructions is { } text && tools.Count > listed)
            {
                (instructions ??= new Dictionary<string, string>(StringComparer.Ordinal))[server.Definition.Key] = text;
            }
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            tools = [.. FilterByQuery(tools, query)];
        }

        if (!matchedServer && !string.IsNullOrWhiteSpace(serverFilter))
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "server_not_found",
                Server = serverFilter.Trim(),
                Message = $"MCP server '{serverFilter.Trim()}' is not configured in the effective MCP configuration.",
            });
        }

        return new McpRuntimeToolSearchResult
        {
            Tools = tools
                .OrderBy(static tool => tool.Server, StringComparer.Ordinal)
                .ThenBy(static tool => tool.Name, StringComparer.Ordinal)
                .ToArray(),
            Diagnostics = diagnostics,
            Instructions = instructions ?? McpServerInstructions.None,
        };
    }

    public async Task<McpRuntimeToolSearchResult> ListDirectToolsAsync(
        McpRuntimeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var context = LoadContext(request);
        var diagnostics = new List<McpRuntimeDiagnostic>();
        var candidates = new List<DirectToolCandidate>();
        foreach (var server in context.Config.EffectiveServers)
        {
            context.Policy.Servers.TryGetValue(server.Definition.Key, out var serverPolicy);
            var state = await GetServerStateAsync(context, server, cancellationToken).ConfigureAwait(false);
            if (state.Diagnostic is not null)
            {
                diagnostics.Add(state.Diagnostic);
                continue;
            }

            foreach (var tool in state.Tools)
            {
                if (tool.Enabled && McpApps.IsVisibleToModel(tool.Visibility))
                {
                    candidates.Add(new DirectToolCandidate(tool, serverPolicy));
                }
            }
        }

        var enabledToolCount = candidates.Count;
        return new McpRuntimeToolSearchResult
        {
            Tools = candidates
                .Where(candidate => ShouldExposeDirectTool(context.Policy, candidate.ServerPolicy, candidate.Tool, enabledToolCount))
                .Select(static candidate => candidate.Tool)
                .OrderBy(static tool => tool.Server, StringComparer.Ordinal)
                .ThenBy(static tool => tool.Name, StringComparer.Ordinal)
                .ToArray(),
            Diagnostics = diagnostics,
        };
    }

    public async Task<McpRuntimeToolSearchResult> ListToolsForServersAsync(
        McpRuntimeRequest request,
        IReadOnlyCollection<string> serverKeys,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(serverKeys);
        if (serverKeys.Count == 0)
        {
            return new McpRuntimeToolSearchResult();
        }

        var requestedServers = serverKeys
            .Where(static key => !string.IsNullOrWhiteSpace(key))
            .Select(static key => key.Trim())
            .ToHashSet(StringComparer.Ordinal);
        if (requestedServers.Count == 0)
        {
            return new McpRuntimeToolSearchResult();
        }

        var context = LoadContext(request);
        var diagnostics = new List<McpRuntimeDiagnostic>();
        var tools = new List<McpRuntimeTool>();
        Dictionary<string, string>? instructions = null;
        foreach (var server in context.Config.EffectiveServers)
        {
            if (!requestedServers.Remove(server.Definition.Key))
            {
                continue;
            }

            await ReviseKeptStateAsync(context, server).ConfigureAwait(false);
            var state = await GetServerStateAsync(context, server, cancellationToken).ConfigureAwait(false);
            if (state.Diagnostic is not null)
            {
                diagnostics.Add(state.Diagnostic);
                continue;
            }

            var listed = tools.Count;
            tools.AddRange(state.Tools.Where(static tool => tool.Enabled && McpApps.IsVisibleToModel(tool.Visibility)));
            // A server that gives the model no tool has nothing to say of them.
            if (state.Instructions is { } text && tools.Count > listed)
            {
                (instructions ??= new Dictionary<string, string>(StringComparer.Ordinal))[server.Definition.Key] = text;
            }
        }

        foreach (var missing in requestedServers.OrderBy(static key => key, StringComparer.Ordinal))
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "server_not_found",
                Server = missing,
                Message = $"MCP server '{missing}' is not configured in the effective MCP configuration.",
            });
        }

        return new McpRuntimeToolSearchResult
        {
            Tools = tools
                .OrderBy(static tool => tool.Server, StringComparer.Ordinal)
                .ThenBy(static tool => tool.Name, StringComparer.Ordinal)
                .ToArray(),
            Diagnostics = diagnostics,
            Instructions = instructions ?? McpServerInstructions.None,
        };
    }

    public async Task<McpRuntimeServerTestResult> TestServerAsync(
        McpRuntimeRequest request,
        string serverKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        var key = serverKey.Trim();
        var context = LoadContext(request);
        var effective = context.Config.EffectiveServers.SingleOrDefault(server => string.Equals(server.Definition.Key, key, StringComparison.Ordinal));
        if (effective is null)
        {
            return new McpRuntimeServerTestResult
            {
                Server = key,
                Diagnostics =
                [
                    new McpRuntimeDiagnostic
                    {
                        Code = "server_not_found",
                        Server = key,
                        Message = $"MCP server '{key}' is not configured in the effective MCP configuration.",
                    },
                ],
            };
        }

        var state = await GetServerStateAsync(context, effective, cancellationToken).ConfigureAwait(false);
        if (state.Diagnostic is not null)
        {
            return new McpRuntimeServerTestResult
            {
                Server = key,
                Diagnostics = [state.Diagnostic],
            };
        }

        return new McpRuntimeServerTestResult
        {
            Server = key,
            Tools = state.Tools
                .OrderBy(static tool => tool.Name, StringComparer.Ordinal)
                .ToArray(),
        };
    }

    public async Task<McpRuntimeTool?> DescribeToolAsync(
        McpRuntimeRequest request, string serverKey, string toolName, IList<McpRuntimeDiagnostic> diagnostics, CancellationToken cancellationToken)
        => (await DescribeToolWithInstructionsAsync(request, serverKey, toolName, diagnostics, cancellationToken).ConfigureAwait(false)).Tool;

    internal async Task<(McpRuntimeTool? Tool, string? Instructions)> DescribeToolWithInstructionsAsync(
        McpRuntimeRequest request,
        string serverKey,
        string toolName,
        IList<McpRuntimeDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var context = LoadContext(request);
        var state = await ResolveToolStateAsync(context, serverKey.Trim(), toolName.Trim(), diagnostics, cancellationToken).ConfigureAwait(false);
        return (state?.Tool, state?.State.Instructions);
    }

    public async Task<McpRuntimeToolCallResult?> CallToolAsync(
        McpRuntimeRequest request,
        string serverKey,
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        IList<McpRuntimeDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var context = LoadContext(request);
        var resolved = await ResolveToolStateAsync(context, serverKey.Trim(), toolName.Trim(), diagnostics, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
        {
            return null;
        }

        // A tool only the view of its server calls (MCP Apps) is refused to the model, which is not offered it.
        if (!McpApps.IsVisibleToModel(resolved.Tool.Visibility))
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "tool_app_only",
                Server = serverKey.Trim(),
                Tool = toolName.Trim(),
                Message = $"MCP tool '{toolName.Trim()}' on server '{serverKey.Trim()}' is called by the view of its server only.",
            });
            return null;
        }

        var result = await CallResolvedToolAsync(context, resolved, arguments, diagnostics, cancellationToken).ConfigureAwait(false);
        return result is null ? null : ConvertToolResult(resolved.Tool, result, context.Policy.MaxToolOutputChars);
    }

    /// <summary>
    /// Calls a tool for the view of its server (MCP Apps): only a tool whose audience has <c>app</c>, with the checks of a
    /// call of the model (space, policy, timeout). The result is the server's, not redacted: it goes to the view only.
    /// </summary>
    public async Task<CallToolResult?> CallToolForViewAsync(
        McpRuntimeRequest request,
        string serverKey,
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        IList<McpRuntimeDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var context = LoadContext(request);
        var resolved = await ResolveToolStateAsync(context, serverKey.Trim(), toolName.Trim(), diagnostics, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
        {
            return null;
        }

        if (!McpApps.IsVisibleToApp(resolved.Tool.Visibility))
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "tool_not_for_app",
                Server = serverKey.Trim(),
                Tool = toolName.Trim(),
                Message = $"MCP tool '{toolName.Trim()}' on server '{serverKey.Trim()}' is not callable by a view.",
            });
            return null;
        }

        return await CallResolvedToolAsync(context, resolved, arguments, diagnostics, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the view of a tool (MCP Apps): a <c>ui://</c> resource of the server whose content is HTML of the MIME type
    /// of a view, within <see cref="MaximumAppResourceBytes"/>. What it declares of its needs is read on its content, else
    /// on its entry in the server's list of resources.
    /// </summary>
    public async Task<McpRuntimeAppResource?> ReadAppResourceAsync(
        McpRuntimeRequest request,
        string serverKey,
        string uri,
        IList<McpRuntimeDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var key = serverKey.Trim();
        if (!McpApps.IsResourceUri(uri))
        {
            diagnostics.Add(new McpRuntimeDiagnostic { Code = "resource_not_a_view", Server = key, Message = $"'{uri}' is not the ui:// resource of a view." });
            return null;
        }

        if (await ReadResourceAsync(request, key, uri, diagnostics, cancellationToken).ConfigureAwait(false) is not { } result)
        {
            return null;
        }

        var content = result.Result.Contents.FirstOrDefault(static item => McpApps.IsHtmlMimeType(item.MimeType));
        string? html = null;
        if (content is TextResourceContents text)
        {
            html = Encoding.UTF8.GetByteCount(text.Text) <= MaximumAppResourceBytes ? text.Text : null;
        }
        else if (content is BlobResourceContents blob)
        {
            var bytes = blob.DecodedData;
            html = bytes.Length <= MaximumAppResourceBytes ? Encoding.UTF8.GetString(bytes.Span) : null;
        }

        if (html is null)
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = content is null ? "resource_not_a_view" : "resource_too_large",
                Server = key,
                Message = content is null
                    ? $"The resource '{uri}' of MCP server '{key}' has no content of type {McpApps.HtmlMimeType}."
                    : $"The view '{uri}' of MCP server '{key}' is larger than {MaximumAppResourceBytes} bytes.",
            });
            return null;
        }

        var ui = content!.Meta?["ui"] as System.Text.Json.Nodes.JsonObject;
        if (ui is null)
        {
            ui = await ReadListedResourceUiAsync(result.State.Client!, uri, cancellationToken).ConfigureAwait(false);
        }

        return new McpRuntimeAppResource(html, McpApps.ReadResourceMeta(ui));
    }

    /// <summary>Reads a resource of a server for the view of one of its tools (MCP Apps): the server's answer, as it sent it.</summary>
    public async Task<ReadResourceResult?> ReadResourceForViewAsync(
        McpRuntimeRequest request,
        string serverKey,
        string uri,
        IList<McpRuntimeDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        ArgumentNullException.ThrowIfNull(diagnostics);
        return (await ReadResourceAsync(request, serverKey.Trim(), uri, diagnostics, cancellationToken).ConfigureAwait(false))?.Result;
    }

    // The `_meta.ui` of a resource in the list of the server, read when its content has none.
    private static async Task<System.Text.Json.Nodes.JsonObject?> ReadListedResourceUiAsync(McpClient client, string uri, CancellationToken cancellationToken)
    {
        if (client.ServerCapabilities.Resources is null) return null;
        try
        {
            var resources = await client.ListResourcesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return resources.FirstOrDefault(resource => string.Equals(resource.Uri, uri, StringComparison.Ordinal))?.ProtocolResource.Meta?["ui"] as System.Text.Json.Nodes.JsonObject;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsRuntimeException(ex))
        {
            return null;
        }
    }

    private async Task<(ServerRuntimeState State, ReadResourceResult Result)?> ReadResourceAsync(
        McpRuntimeRequest request, string key, string uri, IList<McpRuntimeDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var context = LoadContext(request);
        var effective = context.Config.EffectiveServers.SingleOrDefault(server => string.Equals(server.Definition.Key, key, StringComparison.Ordinal));
        if (effective is null)
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "server_not_found",
                Server = key,
                Message = $"MCP server '{key}' is not configured in the effective MCP configuration.",
            });
            return null;
        }

        var state = await GetServerStateAsync(context, effective, cancellationToken).ConfigureAwait(false);
        if (state.Diagnostic is not null)
        {
            diagnostics.Add(state.Diagnostic);
            return null;
        }

        context.Policy.Servers.TryGetValue(key, out var serverPolicy);
        var timeoutMs = NormalizeTimeout(serverPolicy?.ToolTimeoutMs ?? context.Policy.ToolTimeoutMs, 60000);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        try
        {
            var result = await state.Client!.ReadResourceAsync(uri, cancellationToken: timeout.Token).ConfigureAwait(false);
            return (state, result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "resource_timeout",
                Server = key,
                Message = $"The resource '{uri}' of MCP server '{key}' was not read within {timeoutMs} ms.",
            });
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsRuntimeException(ex))
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "resource_read_failed",
                Server = key,
                Message = McpRedactor.RedactValue(null, state.Redact(ex.GetBaseException().Message)),
            });
            return null;
        }
    }

    private static async Task<CallToolResult?> CallResolvedToolAsync(
        RuntimeContext context,
        ResolvedToolState resolved,
        IReadOnlyDictionary<string, object?> arguments,
        IList<McpRuntimeDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var serverKey = resolved.Tool.Server;
        var toolName = resolved.Tool.Name;
        var timeoutMs = NormalizeTimeout(resolved.ServerPolicy?.ToolTimeoutMs ?? context.Policy.ToolTimeoutMs, 60000);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        try
        {
            return await resolved.State.Client!.CallToolAsync(toolName, arguments, cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "tool_timeout",
                Server = serverKey,
                Tool = toolName,
                Message = $"MCP tool '{toolName}' on server '{serverKey}' did not finish within {timeoutMs} ms.",
            });
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsRuntimeException(ex))
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "tool_call_failed",
                Server = serverKey,
                Tool = toolName,
                Message = McpRedactor.RedactValue(null, resolved.State.Redact(ex.GetBaseException().Message)),
            });
            return null;
        }
    }

    // The refusal of a server that the space of the session does not have.
    internal static McpRuntimeDiagnostic NotInSpace(string key, string spaceId) => new()
    {
        Code = "server_not_in_space",
        Server = key,
        Message = NotInSpaceMessage(key, spaceId),
    };

    internal static string NotInSpaceMessage(string key, string spaceId)
        => $"The MCP server '{key}' is not available in the space '{spaceId}' of this session. Only the user assigns resources to spaces, " +
           "in Settings of the CodeAlta window: tell the user if this session needs it.";

    private RuntimeContext LoadContext(McpRuntimeRequest request)
    {
        if (request.Home.IsUnspecified && !_home.IsUnspecified)
        {
            request = request with { Home = _home };
        }

        var projectDirectory = string.IsNullOrWhiteSpace(request.ProjectDirectory) ? null : Path.GetFullPath(request.ProjectDirectory);
        // The runtime never writes the files: it reads them whole, and does not probe whether they can be written.
        var config = _configCache is { } cache
            ? cache.Discover(projectDirectory, request.Home)
            : _discovery.Discover(new McpConfigPathOptions
            {
                ProjectDirectory = projectDirectory,
                Home = request.Home,
                ProbeWritability = false,
                BoundedRead = false,
            });
        var policy = _configCache?.LoadProjectPolicy(request.Home, projectDirectory)
            ?? _policyLoader.Load(McpPolicyWriter.GetGlobalPolicyPath(request.Home), projectDirectory is null ? null : McpPolicyWriter.GetProjectPolicyPath(projectDirectory));
        return new RuntimeContext(request, config, policy, CreateServerAliasPartMap(config.EffectiveServers));
    }

    /// <summary>The tools of the cached directory for a provider that defers tools, with the instructions allowed in the prompt.</summary>
    public McpCachedToolsResult ListCachedTools(McpRuntimeRequest request) => ListCachedTools(request, null);

    internal McpCachedToolsResult ListCachedTools(McpRuntimeRequest request, IReadOnlyCollection<string>? sandboxMcpServers)
    {
        var catalog = GetCachedCatalog(request, sandboxMcpServers);
        var loaded = new List<McpRuntimeTool>();
        var deferred = new List<McpRuntimeTool>();
        Dictionary<string, string>? instructions = null;
        foreach (var server in catalog.VisibleServers)
        {
            loaded.AddRange(server.Loaded);
            deferred.AddRange(server.Deferred);
            if (catalog.Policy.DiscoverInPrompt && server.Instructions is { } text)
            {
                (instructions ??= new Dictionary<string, string>(StringComparer.Ordinal))[server.ServerKey] = text;
            }
        }

        return new McpCachedToolsResult(loaded, deferred) { Instructions = instructions ?? McpServerInstructions.None };
    }

    /// <summary>
    /// The enabled servers of the space and the tools visible to this run, without starting a server. A null sandbox
    /// list permits every server, an empty one none. Only visible tools share the budget for staying loaded.
    /// </summary>
    internal McpCachedCatalog GetCachedCatalog(McpRuntimeRequest request, IReadOnlyCollection<string>? sandboxMcpServers = null,
        IReadOnlyCollection<string>? hostActivations = null)
    {
        const int RepresentativeToolLimit = 6;
        ArgumentNullException.ThrowIfNull(request);
        var context = LoadContext(request);
        var policy = context.Policy;
        var configured = new List<string>();
        var visible = new List<McpCachedServer>();
        var automatic = new HashSet<string>(StringComparer.Ordinal);
        var cache = new McpToolListCache(McpToolListCache.FolderOf(context.Request.Home));
        var remaining = Math.Max(0, policy.DirectToolThreshold);
        var workspaceDirectory = WorkspaceOf(context);
        foreach (var effective in context.Config.EffectiveServers.OrderBy(static server => server.Definition.Key, StringComparer.Ordinal))
        {
            var key = effective.Definition.Key;
            if (!policy.IsServerInSpace(key, context.Request.SpaceId) || !IsServerEnabled(policy, key, out var serverPolicy)) continue;
            configured.Add(key);
            if (sandboxMcpServers is not null && !sandboxMcpServers.Contains(key, StringComparer.Ordinal)) continue;

            // A whole server loaded on its own connection never spends the budget for other cached tools.
            var activate = serverPolicy?.Activate == true || hostActivations?.Contains(key, StringComparer.Ordinal) == true;
            if (activate) automatic.Add(key);

            // A workspace-dependent server without an active workspace cannot reuse any cached listing.
            if (workspaceDirectory is null && McpExternalVariables.UsesWorkspaceFolder(effective.Definition))
            {
                visible.Add(new McpCachedServer(key, McpCachedServerStatus.Uncached));
                continue;
            }

            // Unlike a search, the directory cannot refresh a list. An unchanged list keeps its original ListedAt.
            if (cache.Read(key, McpToolListCache.Fingerprint(effective.Definition, workspaceDirectory, context.Request.Home)) is not { } list)
            {
                visible.Add(new McpCachedServer(key, McpCachedServerStatus.Uncached));
                continue;
            }

            var loaded = new List<McpRuntimeTool>();
            var deferred = new List<McpRuntimeTool>();
            var eligibleNames = new List<string>();
            var hasUiTools = false;
            foreach (var tool in list.Tools.OrderBy(static tool => tool.Name, StringComparer.Ordinal))
            {
                if (tool.InputSchema is not { } schema || !tool.IsVisibleToModel || GetToolDisabledReason(key, tool.Name, serverPolicy) is not null) continue;
                eligibleNames.Add(tool.Name);
                hasUiTools |= tool.UiResourceUri is not null;
                var runtimeTool = HydrateCachedTool(list, tool, schema, disabledReason: null);
                if (activate || remaining > 0 && StaysLoaded(policy, serverPolicy, tool.Name))
                {
                    loaded.Add(runtimeTool);
                    if (!activate) remaining--;
                }
                else deferred.Add(runtimeTool);
            }

            // A matching fingerprint alone does not mean the instructions belong to this project and identity.
            var status = loaded.Count + deferred.Count == 0 ? McpCachedServerStatus.CachedEmpty : McpCachedServerStatus.Cached;
            var scoped = status == McpCachedServerStatus.Cached && MatchesInstructionsScope(list, effective.Definition, context);
            visible.Add(new McpCachedServer(key, status)
            {
                Loaded = loaded,
                Deferred = deferred,
                RepresentativeToolNames = SampleRepresentativeNames(eligibleNames, RepresentativeToolLimit),
                HasUiTools = hasUiTools,
                ServerTitle = scoped ? ServerText(list.ServerTitle, 128) : null,
                ServerDescription = scoped ? ServerText(list.ServerDescription, 300) : null,
                Instructions = scoped ? McpServerInstructions.Normalize(list.Instructions) : null,
            });
        }

        return new McpCachedCatalog(configured, visible, policy, automatic);
    }

    // Spread representative names deterministically across the sorted catalog so a large server does not show only its first alphabetically prefixed tools.
    private static IReadOnlyList<string> SampleRepresentativeNames(List<string> sortedNames, int limit)
    {
        if (sortedNames.Count <= limit)
        {
            return sortedNames;
        }

        var sampled = new string[limit];
        for (var i = 0; i < limit; i++)
        {
            sampled[i] = sortedNames[i * (sortedNames.Count - 1) / (limit - 1)];
        }

        return sampled;
    }

    private static bool StaysLoaded(McpPolicyOptions policy, McpServerPolicyOptions? serverPolicy, string toolName)
        => NormalizeDirectExposure(serverPolicy?.DirectExposure ?? policy.DirectExposure) switch
        {
            "none" => false,
            "all" => true,
            _ => IsExplicitDirectTool(serverPolicy, toolName),
        };

    /// <summary>How long a list of tools kept by <see cref="McpToolListCache"/> answers a search of tools without starting its server.</summary>
    internal static readonly TimeSpan CachedToolsLifetime = TimeSpan.FromDays(1);

    // The tools of a server as CodeAlta last listed them, when the list is recent, made with this definition and has the
    // schemas; null when the server must be asked. What the space and the policy say now is applied, not what they said then.
    private (IReadOnlyList<McpRuntimeTool> Tools, string? Instructions)? CachedTools(RuntimeContext context, McpEffectiveServer effective)
    {
        var key = effective.Definition.Key;
        if (!context.Policy.IsServerInSpace(key, context.Request.SpaceId) || !IsServerEnabled(context.Policy, key, out var serverPolicy)) return null;
        var workspaceDirectory = WorkspaceOf(context);
        if (workspaceDirectory is null && McpExternalVariables.UsesWorkspaceFolder(effective.Definition)) return null;
        var userHome = McpExternalVariables.UserHomeOf(context.Request.Home);
        // The list answers only for a start with the same values: the same variables and headers, the same session variables.
        if (!TryExpandConnectionFields(effective.Definition, workspaceDirectory, userHome, ReaderOf(context.Request, effective.Definition), out var definition, out _)) return null;
        var serverAliasPart = context.ServerAliasParts.TryGetValue(key, out var aliasPart) ? aliasPart : SanitizeAliasPart(key);
        var variant = VariantOf(effective.Definition, definition, workspaceDirectory, userHome, serverAliasPart, context.Request.Environment);
        var list = new McpToolListCache(McpToolListCache.FolderOf(context.Request.Home)).Read(key, McpToolListCache.Fingerprint(effective.Definition, workspaceDirectory, context.Request.Home));
        if (list is null || list.Variant != variant || DateTimeOffset.UtcNow - list.ListedAt > CachedToolsLifetime || list.Tools.Any(static tool => tool.InputSchema is null)) return null;
        var instructions = MatchesInstructionsScope(list, effective.Definition, context) ? McpServerInstructions.Normalize(list.Instructions) : null;
        return ([.. list.Tools.Select(tool => HydrateCachedTool(list, tool, tool.InputSchema!.Value, GetToolDisabledReason(key, tool.Name, serverPolicy)))], instructions);
    }

    private static McpRuntimeTool HydrateCachedTool(McpCachedToolList list, McpCachedTool tool, JsonElement schema, string? disabledReason)
        => new()
        {
            Server = list.Server, Name = tool.Name, Alias = tool.Alias, Title = tool.Title, Description = tool.Description,
            InputSchema = schema.Clone(), OutputSchema = tool.OutputSchema?.Clone(), ReadOnly = tool.ReadOnly ?? false,
            Enabled = disabledReason is null, DisabledReason = disabledReason,
            UiResourceUri = tool.UiResourceUri, Visibility = tool.Visibility, ServerVersion = list.ServerVersion,
        };

    // The variant of a start: a server told that the host shows views may list other tools, so its list is another one.
    private string VariantOf(
        McpServerDefinition rawDefinition,
        McpServerDefinition expandedDefinition,
        string? workspaceDirectory,
        string userHome,
        string serverAliasPart,
        CodeAlta.Agent.AgentProcessEnvironment? environment)
    {
        var (_, resolveFolders, effectiveWorkspace) = McpExternalVariables.PrepareForExpansion(rawDefinition, workspaceDirectory);
        var keyed = resolveFolders && (expandedDefinition.Env.Count > 0 || expandedDefinition.Headers.Count > 0)
            ? expandedDefinition with
            {
                Env = McpExternalVariables.ResolveFolderValues(expandedDefinition.Env, resolveFolders: true, effectiveWorkspace, userHome),
                Headers = McpExternalVariables.ResolveFolderValues(expandedDefinition.Headers, resolveFolders: true, effectiveWorkspace, userHome),
            }
            : expandedDefinition;
        var startKey = CreateServerCacheKey(keyed, serverAliasPart, environment, WorkspaceScopeKey(rawDefinition, effectiveWorkspace));
        if (AdvertiseApps) startKey += "\0" + McpApps.ExtensionId;
        if (LoadsSkills) startKey += "\0" + McpSkills.ExtensionId;
        return McpToolListCache.VariantOf(startKey);
    }

    // Forgets the servers that could not be started, so that the next request tries them again; the connections stay.
    internal void ForgetFailedServers()
    {
        lock (_serversGate)
        {
            List<string>? failed = null;
            foreach (var (cacheKey, state) in _servers)
            {
                if (state.Client is null)
                {
                    (failed ??= []).Add(cacheKey);
                }
            }

            if (failed is null)
            {
                return;
            }

            foreach (var cacheKey in failed)
            {
                _servers.Remove(cacheKey);
            }
        }
    }

    // A connection kept from an earlier request answers a listing as a new start would: with the tools the policy gives
    // now, and not at all once it closed or once the policy turned its server off (it is closed then). A start that
    // failed is tried again. What the server listed when it connected stays its list of tools.
    private async ValueTask ReviseKeptStateAsync(RuntimeContext context, McpEffectiveServer effective)
    {
        var key = effective.Definition.Key;
        // A server out of the space is refused before the connections, which it does not change.
        if (!context.Policy.IsServerInSpace(key, context.Request.SpaceId))
        {
            return;
        }

        var cacheKey = CacheKeyOf(context, effective, out _);
        ServerRuntimeState? kept;
        lock (_serversGate)
        {
            if (_disposed || !_servers.TryGetValue(cacheKey, out kept))
            {
                return;
            }
        }

        if (kept.Client is { } client && !client.Completion.IsCompleted && IsServerEnabled(context.Policy, key, out var serverPolicy))
        {
            var tools = new McpRuntimeTool[kept.Tools.Count];
            var changed = false;
            for (var index = 0; index < tools.Length; index++)
            {
                var tool = kept.Tools[index];
                var (enabled, disabledReason) = GetToolPolicy(key, tool.Name, context.Policy, serverPolicy);
                changed |= tool.Enabled != enabled || !string.Equals(tool.DisabledReason, disabledReason, StringComparison.Ordinal);
                tools[index] = tool with { Enabled = enabled, DisabledReason = disabledReason };
            }

            if (changed)
            {
                var updated = false;
                lock (_serversGate)
                {
                    if (!_disposed && _servers.TryGetValue(cacheKey, out var current) && ReferenceEquals(current.Client, client))
                    {
                        _servers[cacheKey] = ServerRuntimeState.Connected(key, client, tools, kept.Variant, kept.Skills, kept.Instructions, kept.Redact);
                        updated = true;
                    }
                }

                if (updated)
                {
                    WriteToolList(context, effective.Definition, tools, kept.Variant, kept.Instructions, client);
                }
            }

            return;
        }

        McpClient? closing = null;
        lock (_serversGate)
        {
            if (!_disposed && _servers.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, kept))
            {
                _servers.Remove(cacheKey);
                closing = kept.Client;
            }
        }

        if (closing is not null)
        {
            await CloseClientAsync(closing).ConfigureAwait(false);
        }
    }

    private static async ValueTask CloseClientAsync(McpClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRuntimeException(ex))
        {
            // A connection that does not close cleanly is closed all the same: nobody uses it any more.
        }
    }

    // Every listing is kept, so that search finds the tools of the server without starting it.
    private static void WriteToolList(RuntimeContext context, McpServerDefinition definition, IReadOnlyList<McpRuntimeTool> tools, string? variant, string? instructions, McpClient client)
    {
        try
        {
            var workspaceDirectory = WorkspaceOf(context);
            var fingerprint = McpToolListCache.Fingerprint(definition, workspaceDirectory, context.Request.Home);
            new McpToolListCache(McpToolListCache.FolderOf(context.Request.Home)).Write(definition.Key, fingerprint, tools, variant, instructions,
                InstructionsScopeOf(definition, context.Request.Environment, workspaceDirectory), ServerText(client.ServerInfo?.Title, 128), ServerText(client.ServerInfo?.Description, 300));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The cache is written at the next listing. */ }
    }

    private static string? ServerText(string? value, int maximum)
        => value is not null && McpPlugin.OneLine(value, maximum) is { Length: > 0 } text ? text : null;

    private static bool MatchesInstructionsScope(McpCachedToolList list, McpServerDefinition definition, RuntimeContext context)
        => list.InstructionsScope is not null && list.InstructionsScope == InstructionsScopeOf(definition, context.Request.Environment, WorkspaceOf(context));

    // What the instructions kept with a list answer for: the file that defines the server, for a server CodeAlta starts
    // the identity it is started with, and for a definition referencing workspace placeholders the resolved workspace folder.
    // The key and the fingerprint of a list leave out the values of the variables and the headers, so two projects may share
    // a list; what a server says to one is not said to the other. No secret is read for it.
    internal static string InstructionsScopeOf(McpServerDefinition definition, CodeAlta.Agent.AgentProcessEnvironment? environment)
        => InstructionsScopeOf(definition, environment, projectDirectory: null);

    internal static string InstructionsScopeOf(McpServerDefinition definition, CodeAlta.Agent.AgentProcessEnvironment? environment, string? projectDirectory)
    {
        var envKey = definition.Transport == McpTransportKind.Stdio ? EnvironmentKey(environment) : string.Empty;
        var (_, _, effectiveWorkspace) = McpExternalVariables.PrepareForExpansion(definition, string.IsNullOrWhiteSpace(projectDirectory) ? null : Path.GetFullPath(projectDirectory));
        if (McpExternalVariables.UsesWorkspaceFolder(definition) && effectiveWorkspace is not null)
        {
            return McpToolListCache.VariantOf(string.Join('\0', definition.SourcePath, envKey, effectiveWorkspace));
        }

        return McpToolListCache.VariantOf(string.Join('\0', definition.SourcePath, envKey));
    }

    private static string? WorkspaceScopeKey(McpServerDefinition definition, string? effectiveWorkspace)
        => McpExternalVariables.UsesWorkspaceFolder(definition) && effectiveWorkspace is not null ? effectiveWorkspace : null;

    private static string CacheKeyOf(RuntimeContext context, McpEffectiveServer effective, out string serverAliasPart)
    {
        var key = effective.Definition.Key;
        serverAliasPart = context.ServerAliasParts.TryGetValue(key, out var aliasPart) ? aliasPart : SanitizeAliasPart(key);
        var workspaceDirectory = WorkspaceOf(context);
        var (_, _, effectiveWorkspace) = McpExternalVariables.PrepareForExpansion(effective.Definition, workspaceDirectory);
        var resolved = McpExternalVariables.ResolveFolders(effective.Definition, workspaceDirectory, McpExternalVariables.UserHomeOf(context.Request.Home));
        return CreateServerCacheKey(resolved, serverAliasPart, context.Request.Environment, WorkspaceScopeKey(effective.Definition, effectiveWorkspace));
    }

    private async Task<ServerRuntimeState> GetServerStateAsync(RuntimeContext context, McpEffectiveServer effective, CancellationToken cancellationToken)
    {
        var key = effective.Definition.Key;
        var cacheKey = CacheKeyOf(context, effective, out var serverAliasPart);
        // The space first, and never cached: a connection made for one space is not reached from another.
        if (!context.Policy.IsServerInSpace(key, context.Request.SpaceId))
        {
            return ServerRuntimeState.Failed(NotInSpace(key, context.Request.SpaceId!));
        }

        lock (_serversGate)
        {
            if (_disposed)
            {
                return ServerRuntimeState.Failed(new McpRuntimeDiagnostic
                {
                    Code = "unavailable",
                    Server = key,
                    Message = "The MCP plugin was stopped.",
                });
            }

            if (_servers.TryGetValue(cacheKey, out var existing))
            {
                return existing;
            }
        }

        if (!IsServerEnabled(context.Policy, key, out var serverPolicy))
        {
            return Cache(cacheKey, ServerRuntimeState.Failed(new McpRuntimeDiagnostic
            {
                Code = "server_disabled",
                Server = key,
                Message = $"MCP server '{key}' is disabled by policy.",
            }));
        }

        // The tokens of a server are kept under its address as the file writes it (and scoped by workspace when it
        // references workspace placeholders), also when an environment variable is part of it.
        var workspaceDirectory = WorkspaceOf(context);
        var userHome = McpExternalVariables.UserHomeOf(context.Request.Home);
        var (_, resolveFolders, effectiveWorkspace) = McpExternalVariables.PrepareForExpansion(effective.Definition, workspaceDirectory);
        // One reading of the secrets for the validation and the start: a secret given for each use is taken once.
        var secrets = ReaderOf(context.Request, effective.Definition);
        if (!TryExpandConnectionFields(effective.Definition, workspaceDirectory, userHome, secrets, out var definition, out var missing))
        {
            // Not kept: a secret kept in a vault that is locked, or that waits for a confirmation, is read again at the next request.
            return ServerRuntimeState.Failed(missing);
        }

        var validation = ValidateRuntimeDefinition(definition, resolveFolders, effectiveWorkspace, userHome, secrets.Read);
        if (validation is not null)
        {
            // What is wrong is said of the definition as it was given to the server: without the values it was given.
            validation = validation with { Message = secrets.Redact(validation.Message) };
            // A secret or a variable of the store that gave nothing (not set, locked in its vault, waiting for a confirmation),
            // or a missing workspace folder, is evaluated again at the next request; a definition that is wrong stays failed.
            return secrets.StoreValueMissing || validation.Code == "workspace_folder_required"
                ? ServerRuntimeState.Failed(validation)
                : Cache(cacheKey, ServerRuntimeState.Failed(validation));
        }

        var timeoutMs = NormalizeTimeout(serverPolicy?.StartupTimeoutMs ?? context.Policy.StartupTimeoutMs, 30000);
        // A browser login happens inside the first request of the connection: its wait comes on top of the startup budget.
        var browserLogin = context.Request.AllowOAuthBrowserLogin && definition.Transport == McpTransportKind.Http;
        var budget = TimeSpan.FromMilliseconds(timeoutMs) + (browserLogin ? context.Request.OAuthBrowserTimeout : TimeSpan.Zero);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget);
        IClientTransport? transport = null;
        McpClient? client = null;
        try
        {
            transport = CreateTransport(effective.Definition, definition, resolveFolders, effectiveWorkspace, userHome, context.Request, timeoutMs, secrets);
            client = await McpClient.CreateAsync(transport, CreateClientOptions(browserLogin, budget, AdvertiseApps, LoadsSkills), NullLoggerFactory.Instance, timeout.Token).ConfigureAwait(false);
            transport = null;
            var listedTools = await client.ListToolsAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
            var serverVersion = string.IsNullOrWhiteSpace(client.ServerInfo?.Version) ? null : client.ServerInfo.Version;
            IReadOnlyList<McpRuntimeTool> tools = [.. ConvertTools(key, serverAliasPart, listedTools.ToArray(), context.Policy, serverPolicy)
                .Select(tool => tool with { ServerVersion = serverVersion })];
            var variant = VariantOf(effective.Definition, definition, workspaceDirectory, userHome, serverAliasPart, context.Request.Environment);
            // What the server says of its tools to the model: kept with them, for the agent of a session that uses the server.
            var instructions = McpServerInstructions.Normalize(client.ServerInstructions);
            WriteToolList(context, effective.Definition, tools, variant, instructions, client);
            // The skills are listed with the tools, never a file of them: a file is read only when a skill is loaded.
            var skills = LoadsSkills ? await ListServerSkillsAsync(context, effective.Definition, client, variant, secrets.Redact, timeout.Token, cancellationToken).ConfigureAwait(false) : null;
            var connectedClient = client;
            client = null;
            return Cache(cacheKey, ServerRuntimeState.Connected(key, connectedClient, tools, variant, skills, instructions, secrets.Redact));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Cache(cacheKey, ServerRuntimeState.Failed(new McpRuntimeDiagnostic
            {
                Code = "server_startup_timeout",
                Server = key,
                Transport = FormatTransport(effective.Definition.Transport),
                Message = $"MCP {FormatTransport(effective.Definition.Transport)} server '{key}' did not finish startup/tool discovery within {(long)budget.TotalMilliseconds} ms.",
            }));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && FindBrowserTimeout(ex) is { } browserTimeout)
        {
            return Cache(cacheKey, ServerRuntimeState.Failed(new McpRuntimeDiagnostic
            {
                Code = "oauth_login_timeout",
                Server = key,
                Transport = FormatTransport(effective.Definition.Transport),
                Message = browserTimeout.Message,
            }));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsRuntimeException(ex))
        {
            return Cache(cacheKey, ServerRuntimeState.Failed(CreateUnavailableDiagnostic(effective.Definition, ex, secrets.Redact)));
        }
        finally
        {
            // Guarantee any client or transport that was never transferred to Cache() is disposed regardless of exception type or cancellation state.
            if (client is not null || transport is not null)
            {
                await DisposeFailedStartupAsync(client, transport).ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask DisposeFailedStartupAsync(McpClient? client, IClientTransport? transport)
    {
        if (client is not null)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRuntimeException(ex) || ex is OperationCanceledException)
            {
                // A failed HTTP/SSE handshake can leave SDK receive/close tasks faulted; disposal is best-effort here
                // because the user-facing startup failure is reported separately as a redacted diagnostic.
            }

            return;
        }

        if (transport is IAsyncDisposable asyncDisposable)
        {
            try
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRuntimeException(ex) || ex is OperationCanceledException)
            {
                // Best-effort cleanup for partially connected transports.
            }
        }
    }

    private IClientTransport CreateTransport(
        McpServerDefinition rawDefinition,
        McpServerDefinition definition,
        bool resolveFolders,
        string? workspaceDirectory,
        string userHome,
        McpRuntimeRequest request,
        int timeoutMs,
        ServerSecrets secrets)
    {
        if (definition.Transport == McpTransportKind.Stdio)
        {
            var options = new StdioClientTransportOptions
            {
                Name = definition.Key,
                Command = definition.Command!,
                Arguments = definition.Args.ToArray(),
                WorkingDirectory = definition.Cwd,
                EnvironmentVariables = StdioEnvironment(definition, request.Environment, resolveFolders, workspaceDirectory, userHome, secrets.Read),
                ShutdownTimeout = CreateStdioShutdownTimeout(timeoutMs),
            };
            return new ObservingClientTransport(new StdioClientTransport(options, NullLoggerFactory.Instance));
        }

        var headers = ExpandDictionary(definition.Headers, resolveFolders, workspaceDirectory, userHome, secrets.Read).ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        var httpOptions = new HttpClientTransportOptions
        {
            Name = definition.Key,
            Endpoint = new Uri(definition.Url!, UriKind.Absolute),
            TransportMode = HttpTransportMode.AutoDetect,
            ConnectionTimeout = TimeSpan.FromMilliseconds(timeoutMs),
            AdditionalHeaders = headers,
        };
        var oauth = CreateOAuthOptions(rawDefinition, definition, workspaceDirectory, request);
        if (oauth is not null)
        {
            httpOptions.OAuth = oauth;
        }

        return new ObservingClientTransport(new HttpClientTransport(httpOptions, NullLoggerFactory.Instance));
    }

    private sealed class ObservingClientTransport : IClientTransport, IAsyncDisposable
    {
        private readonly IClientTransport _inner;

        public ObservingClientTransport(IClientTransport inner)
        {
            ArgumentNullException.ThrowIfNull(inner);
            _inner = inner;
        }

        public string Name => _inner.Name;

        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var transport = await _inner.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return new ObservingTransport(transport);
        }

        public ValueTask DisposeAsync()
            => _inner is IAsyncDisposable disposable ? disposable.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class ObservingTransport : ITransport
    {
        private readonly ITransport _inner;
        private readonly ChannelReader<JsonRpcMessage> _messageReader;

        public ObservingTransport(ITransport inner)
        {
            ArgumentNullException.ThrowIfNull(inner);
            _inner = inner;
            _messageReader = new ObservingChannelReader(inner.MessageReader);
        }

        public string? SessionId => _inner.SessionId;

        public ChannelReader<JsonRpcMessage> MessageReader => _messageReader;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
            => _inner.SendMessageAsync(message, cancellationToken);

        public ValueTask DisposeAsync()
            => _inner.DisposeAsync();
    }

    private sealed class ObservingChannelReader : ChannelReader<JsonRpcMessage>
    {
        private readonly ChannelReader<JsonRpcMessage> _inner;
        private readonly Task _completion;

        public ObservingChannelReader(ChannelReader<JsonRpcMessage> inner)
        {
            ArgumentNullException.ThrowIfNull(inner);
            _inner = inner;
            _completion = ObserveCompletionAsync(inner.Completion);
        }

        public override Task Completion => _completion;

        public override bool CanCount => _inner.CanCount;

        public override bool CanPeek => _inner.CanPeek;

        public override int Count => _inner.Count;

        public override ValueTask<JsonRpcMessage> ReadAsync(CancellationToken cancellationToken = default)
            => _inner.ReadAsync(cancellationToken);

        public override bool TryPeek([MaybeNullWhen(false)] out JsonRpcMessage item)
            => _inner.TryPeek(out item);

        public override bool TryRead([MaybeNullWhen(false)] out JsonRpcMessage item)
            => _inner.TryRead(out item);

        public override async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return await _inner.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRuntimeException(ex))
            {
                // ModelContextProtocol 1.4.0 starts its message pump before startup completes. HTTP/SSE startup
                // failures can close the reader while the initialize send is still unwinding, which lets the SDK
                // fault an internal pending-response task that callers cannot observe. Briefly let the failed send
                // propagate and then complete the reader cleanly so startup reports the original transport error.
                await Task.Delay(FailedTransportReadDrainDelayMilliseconds, CancellationToken.None).ConfigureAwait(false);
                return false;
            }
        }

        private static async Task ObserveCompletionAsync(Task completion)
        {
            try
            {
                await completion.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRuntimeException(ex))
            {
            }
        }
    }

    private static ClientOAuthOptions? CreateOAuthOptions(McpServerDefinition rawDefinition, McpServerDefinition definition, string? workspaceDirectory, McpRuntimeRequest request)
    {
        if (definition.Transport != McpTransportKind.Http || string.IsNullOrWhiteSpace(definition.Url))
        {
            return null;
        }

        if (definition.OAuth is { Enabled: false })
        {
            return null;
        }

        var configured = definition.OAuth is { Enabled: true } ? definition.OAuth : null;
        var tokenPath = McpOAuthTokenCache.GetTokenPath(request.Home, rawDefinition, workspaceDirectory);
        if (!request.ForceOAuth && configured is null && !File.Exists(tokenPath))
        {
            return null;
        }

        var oauth = configured ?? new McpOAuthOptions();
        var redirectUri = !string.IsNullOrWhiteSpace(oauth.RedirectUri) && Uri.TryCreate(oauth.RedirectUri, UriKind.Absolute, out var configuredRedirectUri)
            ? configuredRedirectUri
            : CreateDefaultOAuthRedirectUri();
        var configuredClientId = string.IsNullOrWhiteSpace(oauth.ClientId) ? null : oauth.ClientId;
        var options = new ClientOAuthOptions
        {
            RedirectUri = redirectUri,
            ClientId = configuredClientId,
            ClientSecret = string.IsNullOrWhiteSpace(oauth.ClientSecret) ? null : oauth.ClientSecret,
            ClientMetadataDocumentUri = !string.IsNullOrWhiteSpace(oauth.ClientMetadataDocumentUri) && Uri.TryCreate(oauth.ClientMetadataDocumentUri, UriKind.Absolute, out var metadataUri) ? metadataUri : null,
            Scopes = oauth.Scopes.Count == 0 ? null : oauth.Scopes,
            TokenCache = new McpOAuthTokenCache(tokenPath, configuredClientId, new LocalSecretStore(request.Home.Root)),
            DynamicClientRegistration = oauth.DynamicClientRegistration
                ? new DynamicClientRegistrationOptions
                {
                    ClientName = "CodeAlta",
                    ClientUri = new Uri("https://github.com/xoofx/CodeAlta", UriKind.Absolute),
                }
                : null,
        };
        if (request.AllowOAuthBrowserLogin && request.OAuthForwarded is { } forwarded)
        {
            options.AuthorizationCallbackHandler = (authorization, cancellationToken) => McpOAuthForwarding.AuthorizeAsync(authorization, forwarded, request.OAuthStatus, cancellationToken);
        }
        else if (request.AllowOAuthBrowserLogin)
        {
            var browser = new McpOAuthBrowserAuthorization(request.OAuthStatus, request.OAuthPrompt, request.OpenOAuthBrowser, request.OAuthBrowserTimeout);
            options.AuthorizationCallbackHandler = browser.AuthorizeAsync;
        }
        else
        {
            options.AuthorizationCallbackHandler = static (_, _) => Task.FromResult<AuthorizationResult?>(null);
        }

        return options;
    }

    // The SDK's defaults, except during a browser login: its first request (the server/discover probe, 5 seconds
    // by default) carries the whole authorization, so neither the probe nor the initialization may end before the
    // browser's wait does. An HTTP server answers an unknown method at once, so the probe needs no shorter bound.
    // A host that shows views tells it in the `extensions` capability (MCP Apps), and a host that loads skills too (MCP Skills).
    private static McpClientOptions? CreateClientOptions(bool browserLogin, TimeSpan budget, bool advertiseApps, bool loadsSkills)
    {
        if (!browserLogin && !advertiseApps && !loadsSkills) return null;
        var options = browserLogin ? new McpClientOptions { InitializationTimeout = budget, DiscoverProbeTimeout = budget } : new McpClientOptions();
        if (advertiseApps || loadsSkills)
        {
            var extensions = new Dictionary<string, object>();
            if (advertiseApps) extensions[McpApps.ExtensionId] = McpApps.CreateCapability();
            if (loadsSkills) extensions[McpSkills.ExtensionId] = McpSkills.CreateClientCapability();
            options.Capabilities = new ClientCapabilities { Extensions = extensions };
        }

        return options;
    }

    private static McpOAuthBrowserTimeoutException? FindBrowserTimeout(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is McpOAuthBrowserTimeoutException timeout)
            {
                return timeout;
            }

            if (current is AggregateException aggregate)
            {
                return aggregate.InnerExceptions.Select(FindBrowserTimeout).FirstOrDefault(static found => found is not null);
            }
        }

        return null;
    }

    private static Uri CreateDefaultOAuthRedirectUri()
    {
        // Pick a random free port below all OS ephemeral port ranges (Linux >= 32768, macOS/Windows >= 49152)
        // so concurrent outbound connections or ephemeral bind(0)+close() calls do not reclaim the port
        // between OAuth discovery and HttpListener.Start().
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var candidate = Random.Shared.Next(20000, 32000);
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, candidate);
                probe.Start();
                return new Uri($"http://127.0.0.1:{candidate}/mcp/oauth/callback", UriKind.Absolute);
            }
            catch (SocketException)
            {
            }
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return new Uri($"http://127.0.0.1:{port}/mcp/oauth/callback", UriKind.Absolute);
    }

    private async Task<ResolvedToolState?> ResolveToolStateAsync(RuntimeContext context, string serverKey, string toolName, IList<McpRuntimeDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var effective = context.Config.EffectiveServers.SingleOrDefault(server => string.Equals(server.Definition.Key, serverKey, StringComparison.Ordinal));
        if (effective is null)
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "server_not_found",
                Server = serverKey,
                Message = $"MCP server '{serverKey}' is not configured in the effective MCP configuration.",
            });
            return null;
        }

        context.Policy.Servers.TryGetValue(serverKey, out var serverPolicy);
        var state = await GetServerStateAsync(context, effective, cancellationToken).ConfigureAwait(false);
        if (state.Diagnostic is not null)
        {
            diagnostics.Add(state.Diagnostic);
            return null;
        }

        var tool = state.Tools.SingleOrDefault(candidate => string.Equals(candidate.Name, toolName, StringComparison.Ordinal));
        if (tool is null)
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "tool_not_found",
                Server = serverKey,
                Tool = toolName,
                Message = $"MCP tool '{toolName}' is not available on server '{serverKey}'.",
            });
            return null;
        }

        if (!tool.Enabled)
        {
            diagnostics.Add(new McpRuntimeDiagnostic
            {
                Code = "tool_disabled",
                Server = serverKey,
                Tool = toolName,
                Message = tool.DisabledReason ?? $"MCP tool '{toolName}' on server '{serverKey}' is disabled by policy.",
            });
            return null;
        }

        return new ResolvedToolState(state, tool, serverPolicy);
    }

    private ServerRuntimeState Cache(string key, ServerRuntimeState state)
    {
        McpClient? orphaned = null;
        lock (_serversGate)
        {
            if (_disposed)
            {
                orphaned = state.Client;
            }
            else
            {
                _servers[key] = state;
                return state;
            }
        }

        if (orphaned is not null)
        {
            // Runtime disposed while this connection was starting: dispose the late client so it never leaks.
            _ = DisposeClientAsync(state.ServerKey, orphaned, ClientDisposeTimeout);
        }

        return ServerRuntimeState.Failed(new McpRuntimeDiagnostic
        {
            Code = "unavailable",
            Server = state.ServerKey,
            Message = "The MCP plugin was stopped.",
        });
    }

    // The variables of a stdio server: those of the session first, then those its definition names, which win.
    private static Dictionary<string, string?> StdioEnvironment(
        McpServerDefinition definition,
        CodeAlta.Agent.AgentProcessEnvironment? session,
        bool resolveFolders,
        string? projectDirectory,
        string userHome,
        Func<string, string?> read)
    {
        var variables = new Dictionary<string, string?>(StringComparer.Ordinal);
        session?.ApplyTo(variables);
        foreach (var (name, value) in ExpandDictionary(definition.Env, resolveFolders, projectDirectory, userHome, read)) variables[name] = value;
        return variables;
    }

    /// <summary>Writes the variables of an environment as a part of a key: the same variables give the same text.</summary>
    internal static string EnvironmentKey(CodeAlta.Agent.AgentProcessEnvironment? environment)
        => environment is null || environment.IsEmpty ? string.Empty
            : string.Join('\0', environment.Variables.Select(static variable => string.Concat(variable.Key, "\0", variable.Value)));

    // A stdio server is started with the variables of its session: two sessions of two identities never share one.
    // An HTTP server is not started by CodeAlta, so its connection does not depend on them.
    private static string CreateServerCacheKey(McpServerDefinition definition, string serverAliasPart, CodeAlta.Agent.AgentProcessEnvironment? environment, string? workspaceScope = null)
    {
        var key = string.Join(
            '\0',
            definition.Transport == McpTransportKind.Stdio ? EnvironmentKey(environment) : string.Empty,
            definition.Key,
            serverAliasPart,
            definition.SourcePath,
            definition.Transport.ToString(),
            definition.Command ?? string.Empty,
            definition.Url ?? string.Empty,
            string.Join('\0', definition.Args),
            definition.Cwd ?? string.Empty,
            JoinDictionary(definition.Env),
            JoinDictionary(definition.Headers),
            FormatOAuthCachePart(definition.OAuth));
        return workspaceScope is null ? key : string.Concat(key, "\0", workspaceScope);
    }

    private static string JoinDictionary(IReadOnlyDictionary<string, string> values)
        => string.Join(
            '\0',
            values
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => string.Concat(pair.Key, "\0", pair.Value)));

    private static McpRuntimeDiagnostic? ValidateRuntimeDefinition(
        McpServerDefinition definition,
        bool resolveFolders,
        string? projectDirectory,
        string userHome,
        Func<string, string?> read)
    {
        if (definition.Transport == McpTransportKind.Stdio)
        {
            if (string.IsNullOrWhiteSpace(definition.Command))
            {
                return InvalidTransport(definition, "A stdio MCP server must define a non-empty command.");
            }

            if (!string.IsNullOrWhiteSpace(definition.Url) || definition.Headers.Count > 0)
            {
                return InvalidTransport(definition, "Stdio MCP servers cannot include URL or header fields.");
            }

            if (definition.OAuth is not null)
            {
                return InvalidTransport(definition, "Stdio MCP servers cannot include OAuth authorization settings.");
            }

            if (TryCreateVariableDiagnostic(definition, definition.Env, "environment variable", resolveFolders, projectDirectory, userHome, read, out var variableDiagnostic))
            {
                return variableDiagnostic;
            }

            return null;
        }

        if (!string.IsNullOrWhiteSpace(definition.Command) || definition.Args.Count > 0 || !string.IsNullOrWhiteSpace(definition.Cwd) || definition.Env.Count > 0)
        {
            return InvalidTransport(definition, "HTTP/SSE MCP servers cannot include stdio command, args, cwd, or env fields.");
        }

        if (string.IsNullOrWhiteSpace(definition.Url))
        {
            return InvalidTransport(definition, "HTTP/SSE MCP servers must define a non-empty URL.");
        }

        if (definition.OAuth is { } oauth)
        {
            var oauthDiagnostic = ValidateOAuthOptions(definition, oauth);
            if (oauthDiagnostic is not null)
            {
                return oauthDiagnostic;
            }
        }

        if (!Uri.TryCreate(definition.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new McpRuntimeDiagnostic
            {
                Code = "invalid_http_url",
                Server = definition.Key,
                Transport = "http",
                Message = $"Invalid MCP server '{definition.Key}': HTTP/SSE URL must be an absolute http or https URL ({McpRedactor.RedactUrl(definition.Url)}).",
            };
        }

        foreach (var (name, value) in definition.Headers)
        {
            if (!IsValidHttpHeaderName(name))
            {
                return new McpRuntimeDiagnostic
                {
                    Code = "invalid_http_header",
                    Server = definition.Key,
                    Transport = "http",
                    Message = $"Invalid MCP server '{definition.Key}': HTTP header name '{McpRedactor.RedactValue("header", name)}' is not valid.",
                };
            }

            if (TryExpandValue(value, resolveFolders, projectDirectory, userHome, read, out var expandedValue, out var missingVariable, out var missingWorkspaceVariable))
            {
                if (missingWorkspaceVariable is not null)
                {
                    return WorkspaceFolderRequired(definition, "HTTP header", name, missingWorkspaceVariable);
                }

                if (missingVariable is not null)
                {
                    return MissingEnvironmentVariable(definition, "HTTP header", name, missingVariable);
                }
            }

            if (expandedValue.Any(static c => c is '\r' or '\n'))
            {
                return new McpRuntimeDiagnostic
                {
                    Code = "invalid_http_header",
                    Server = definition.Key,
                    Transport = "http",
                    Message = $"Invalid MCP server '{definition.Key}': HTTP header '{McpRedactor.RedactValue("header", name)}' contains an invalid value.",
                };
            }
        }

        return null;
    }

    private static string FormatOAuthCachePart(McpOAuthOptions? oauth)
        => oauth is null
            ? string.Empty
            : string.Join(
                '\0',
                oauth.Enabled.ToString(System.Globalization.CultureInfo.InvariantCulture),
                oauth.ClientId ?? string.Empty,
                oauth.ClientSecret ?? string.Empty,
                oauth.ClientMetadataDocumentUri ?? string.Empty,
                oauth.RedirectUri ?? string.Empty,
                string.Join('\0', oauth.Scopes),
                oauth.DynamicClientRegistration.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static McpRuntimeDiagnostic? ValidateOAuthOptions(McpServerDefinition definition, McpOAuthOptions oauth)
    {
        if (!oauth.Enabled)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(oauth.RedirectUri) &&
            (!Uri.TryCreate(oauth.RedirectUri, UriKind.Absolute, out var redirectUri) ||
             redirectUri.Scheme != Uri.UriSchemeHttp ||
             !redirectUri.IsLoopback ||
             redirectUri.IsDefaultPort))
        {
            return new McpRuntimeDiagnostic
            {
                Code = "invalid_oauth_redirect_uri",
                Server = definition.Key,
                Transport = "http",
                Message = $"Invalid MCP server '{definition.Key}': OAuth redirect_uri must be an absolute HTTP loopback URL with an explicit non-default port.",
            };
        }

        if (!string.IsNullOrWhiteSpace(oauth.ClientMetadataDocumentUri) &&
            (!Uri.TryCreate(oauth.ClientMetadataDocumentUri, UriKind.Absolute, out var metadataUri) || metadataUri.Scheme != Uri.UriSchemeHttps))
        {
            return new McpRuntimeDiagnostic
            {
                Code = "invalid_oauth_client_metadata_document_uri",
                Server = definition.Key,
                Transport = "http",
                Message = $"Invalid MCP server '{definition.Key}': OAuth client_metadata_document_uri must be an absolute HTTPS URL.",
            };
        }

        return null;
    }

    private static bool TryCreateVariableDiagnostic(
        McpServerDefinition definition,
        IReadOnlyDictionary<string, string> values,
        string fieldKind,
        bool resolveFolders,
        string? projectDirectory,
        string userHome,
        Func<string, string?> read,
        out McpRuntimeDiagnostic? diagnostic)
    {
        foreach (var (name, value) in values)
        {
            if (TryExpandValue(value, resolveFolders, projectDirectory, userHome, read, out _, out var missingVariable, out var missingWorkspaceVariable))
            {
                if (missingWorkspaceVariable is not null)
                {
                    diagnostic = WorkspaceFolderRequired(definition, fieldKind, name, missingWorkspaceVariable);
                    return true;
                }

                if (missingVariable is not null)
                {
                    diagnostic = MissingEnvironmentVariable(definition, fieldKind, name, missingVariable);
                    return true;
                }
            }
        }

        diagnostic = null;
        return false;
    }

    private static McpRuntimeDiagnostic WorkspaceFolderRequired(McpServerDefinition definition, string field, string placeholder)
        => new()
        {
            Code = "workspace_folder_required",
            Server = definition.Key,
            Transport = FormatTransport(definition.Transport),
            Message = $"MCP server '{definition.Key}' cannot start without a project folder: '{field}' references '${{{placeholder}}}'.",
        };

    private static McpRuntimeDiagnostic WorkspaceFolderRequired(McpServerDefinition definition, string fieldKind, string fieldName, string placeholder)
        => new()
        {
            Code = "workspace_folder_required",
            Server = definition.Key,
            Transport = FormatTransport(definition.Transport),
            Message = $"MCP server '{definition.Key}' cannot start without a project folder: {fieldKind} '{McpRedactor.RedactValue(fieldKind, fieldName)}' references '${{{placeholder}}}'.",
        };

    private static McpRuntimeDiagnostic MissingEnvironmentVariable(McpServerDefinition definition, string fieldKind, string fieldName, string variableName)
        => new()
        {
            Code = "environment_variable_not_found",
            Server = definition.Key,
            Transport = FormatTransport(definition.Transport),
            Message = SecretReferences.TryParseLone("${" + variableName + "}", out var reference) && reference.Kind != SecretReferenceKind.Environment
                ? $"Invalid MCP server '{definition.Key}': {fieldKind} '{McpRedactor.RedactValue(fieldKind, fieldName)}' references {reference}: {SecretReferences.MissingMessage(reference)}"
                : $"Invalid MCP server '{definition.Key}': {fieldKind} '{McpRedactor.RedactValue(fieldKind, fieldName)}' references environment variable '{variableName}', but it is not set.",
        };

    // Reads a variable of the environment by its name (or env:NAME), and a secret or a variable of the store of the
    // profile by secret:NAME or var:NAME: ${secret:NAME} and ${var:NAME} are resolved as ${NAME} is.
    // Each secret read is told to the masking of the host (SecretIssued) before the server gets it.
    // A secret kept in a vault is given from what the host holds, for the use of this server, which a secret that asks before use names.
    // One reader is one use: what validates a start and what starts it read the same values, so that a confirmation of each use
    // is taken once, by the start.
    private ServerSecrets ReaderOf(McpRuntimeRequest request, McpServerDefinition definition)
        => new(SecretReferenceResolver.ForMachine(request.Home.Root, SecretIssued, BoundSecrets?.Invoke(), UseOf(request, definition)), request.Home.Root);

    /// <summary>
    /// Gets the use a server is given its secrets for, as a secret that asks before use names it: the server, the file that
    /// defines it (its project for the file of a project), and the space of the session, so that a confirmation given for one
    /// server never lets another server of the same name have the secret.
    /// </summary>
    internal static string UseOf(McpRuntimeRequest request, McpServerDefinition definition)
    {
        var workspace = request.EffectiveWorkspaceDirectory;
        var (_, _, effectiveWorkspace) = McpExternalVariables.PrepareForExpansion(definition, workspace);
        string origin;
        if (definition.SourcePath == McpConfigDiscovery.SessionServersPath)
        {
            origin = $"a session ({(string.IsNullOrWhiteSpace(definition.Command) ? McpRedactor.RedactUrl(definition.Url) : definition.Command)}){(effectiveWorkspace is null ? string.Empty : $" in {effectiveWorkspace}")}";
        }
        else if (McpExternalVariables.UsesWorkspaceFolder(definition) && effectiveWorkspace is not null)
        {
            origin = $"{definition.SourcePath} in {effectiveWorkspace}";
        }
        else
        {
            origin = definition.SourcePath;
        }

        return $"MCP server {definition.Key} of {origin}{(string.IsNullOrWhiteSpace(request.SpaceId) ? string.Empty : $" in the space {request.SpaceId}")}";
    }

    // The values of the references of a server for one start: each reference is read once, and a reference to a secret or a
    // variable of the store that gives nothing (not set, kept in a vault that is locked, waiting for a confirmation) is noted,
    // so that the failure it causes is not kept: the next request reads it again.
    private sealed class ServerSecrets(SecretReferenceResolver resolver, string root)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);
        private SecretBindings? _bindings;

        public bool StoreValueMissing { get; private set; }

        public string? Read(string key)
        {
            lock (_gate)
            {
                if (_values.TryGetValue(key, out var value)) return value;
                value = resolver.Read(key);
                _values[key] = value;
                if (value is null && (key.StartsWith("secret:", StringComparison.Ordinal) || key.StartsWith("var:", StringComparison.Ordinal))) StoreValueMissing = true;
                return value;
            }
        }

        // What a failure says, with the reference back in the place of each value this start was given (McpRedactor.RestoreReferences).
        public string Redact(string text)
        {
            KeyValuePair<string, string?>[] given;
            lock (_gate) given = [.. _values];
            return McpRedactor.RestoreReferences(text, given);
        }

        // Whether a key names a secret kept in a vault; a file of bindings that cannot be read says yes, so that nothing is given.
        public bool IsKeptInVault(string key)
        {
            if (!key.StartsWith("secret:", StringComparison.Ordinal)) return false;
            try
            {
                return (_bindings ??= new LocalSecretStore(root).Bindings).TryGet(key["secret:".Length..], out _);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
    }

    /// <summary>Gets or sets what gives the secrets kept in vaults the host holds; null for a host without them.</summary>
    internal Func<CodeAlta.Agent.Runtime.IBoundSecretSource?>? BoundSecrets { get; set; }

    /// <summary>Gets or sets what is told each value of a secret given to a server before it gets it (the masking of the host); null tells nothing.</summary>
    internal Action<string>? SecretIssued { get; set; }

    // The effective execution workspace of a request (its git worktree when active, else its project folder); null without one.
    private static string? WorkspaceOf(RuntimeContext context)
        => context.Request.EffectiveWorkspaceDirectory;

    // Resolves folder placeholders (${workspaceFolder}, ${workspaceFolderBasename}, ${userHome}, ${pathSeparator}, ${/})
    // and ${NAME}/${NAME:-default}/${secret:NAME}/${var:NAME} in one pass over command, args, cwd and url so values
    // substituted from a folder path are never re-scanned as variable references. The values of environment variables and
    // headers are resolved in one pass where they are validated and used, so diagnostics name the failing entry and cached
    // tool-list checks never consume vault confirmations for env/headers.
    // A secret kept in a vault is never put in the command line of a server, which other programs of this computer can read: it
    // is refused before it is read, and a secret of this computer stays allowed there, as configurations already use it.
    private static bool TryExpandConnectionFields(
        McpServerDefinition definition,
        string? workspaceDirectory,
        string userHome,
        ServerSecrets secrets,
        out McpServerDefinition expanded,
        [NotNullWhen(false)] out McpRuntimeDiagnostic? diagnostic)
    {
        var (source, resolveFolders, effectiveWorkspace) = McpExternalVariables.PrepareForExpansion(definition, workspaceDirectory);
        string? missing = null;
        string? missingWorkspace = null;
        string? field = null;
        string? inVault = null;
        string? ReadArgument(string key)
        {
            if (!secrets.IsKeptInVault(key)) return secrets.Read(key);
            inVault ??= key["secret:".Length..];
            return string.Empty;
        }

        string? Expand(string? value, string fieldName, Func<string, string?> read)
        {
            if (value is null || missing is not null || missingWorkspace is not null
                || !TryExpandValue(value, resolveFolders, effectiveWorkspace, userHome, read, out var result, out var variable, out var workspaceVariable))
            {
                return value;
            }

            if (workspaceVariable is not null)
            {
                missingWorkspace = workspaceVariable;
                field = fieldName;
                return value;
            }

            if (variable is not null)
            {
                missing = variable;
                field = fieldName;
                return value;
            }

            return result;
        }

        var command = Expand(source.Command, "command", ReadArgument);
        var args = source.Args.Count == 0 ? source.Args : source.Args.Select(arg => Expand(arg, "args", ReadArgument)!).ToArray();
        if (inVault is not null)
        {
            expanded = source;
            diagnostic = new McpRuntimeDiagnostic
            {
                Code = "vault_secret_in_arguments",
                Server = source.Key,
                Transport = FormatTransport(source.Transport),
                Message = $"Invalid MCP server '{source.Key}': its command line references ${{secret:{inVault}}}, which is kept in a vault: such a secret is never given in the arguments of a server. Give it in 'env' (or in 'headers' for an HTTP server).",
            };
            return false;
        }

        var cwd = Expand(source.Cwd, "cwd", secrets.Read);
        var url = Expand(source.Url, "url", secrets.Read);
        if (missingWorkspace is not null)
        {
            expanded = source;
            diagnostic = WorkspaceFolderRequired(source, field!, missingWorkspace);
            return false;
        }

        if (missing is not null)
        {
            expanded = source;
            diagnostic = new McpRuntimeDiagnostic
            {
                Code = "environment_variable_not_found",
                Server = source.Key,
                Transport = FormatTransport(source.Transport),
                Message = $"Invalid MCP server '{source.Key}': '{field}' references environment variable '{missing}', but it is not set.",
            };
            return false;
        }

        // A server of a project starts in the active workspace folder, and a relative cwd (written or from a variable) is taken from it.
        if (effectiveWorkspace is not null && source is { Transport: McpTransportKind.Stdio, SourceScope: McpConfigScope.Project }
            && source.SourcePath != McpConfigDiscovery.SessionServersPath)
        {
            if (string.IsNullOrWhiteSpace(cwd))
            {
                cwd = effectiveWorkspace;
            }
            else if (!Path.IsPathRooted(cwd))
            {
                cwd = Path.GetFullPath(Path.Combine(effectiveWorkspace, cwd));
            }
        }

        expanded = source with { Command = command, Args = args, Cwd = cwd, Url = url };
        diagnostic = null;
        return true;
    }

    private static Dictionary<string, string> ExpandDictionary(
        IReadOnlyDictionary<string, string> values,
        bool resolveFolders,
        string? projectDirectory,
        string userHome,
        Func<string, string?> read)
    {
        var expanded = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            _ = TryExpandValue(value, resolveFolders, projectDirectory, userHome, read, out var expandedValue, out _, out _);
            expanded[key] = expandedValue;
        }

        return expanded;
    }

    private static bool TryExpandValue(
        string value,
        bool resolveFolders,
        string? projectDirectory,
        string userHome,
        Func<string, string?> read,
        out string expanded,
        out string? missingVariable,
        out string? missingWorkspaceVariable)
    {
        var start = value.IndexOf("${", StringComparison.Ordinal);
        if (start < 0)
        {
            expanded = value;
            missingVariable = null;
            missingWorkspaceVariable = null;
            return false;
        }

        var builder = new StringBuilder(value.Length);
        var offset = 0;
        do
        {
            builder.Append(value, offset, start - offset);
            var end = value.IndexOf('}', start + 2);
            if (end < 0)
            {
                builder.Append(value, start, value.Length - start);
                expanded = builder.ToString();
                missingVariable = null;
                missingWorkspaceVariable = null;
                return true;
            }

            var token = value.AsSpan(start + 2, end - start - 2);
            var requiresWorkspace = false;
            if (token.Length == 0)
            {
                builder.Append(value, start, end - start + 1);
            }
            else if (resolveFolders && McpExternalVariables.TryResolveFolderPlaceholder(token, projectDirectory, userHome, out var folderValue, out requiresWorkspace))
            {
                builder.Append(folderValue);
            }
            else if (requiresWorkspace || (projectDirectory is null && McpExternalVariables.IsWorkspacePlaceholder(token)))
            {
                expanded = value;
                missingVariable = null;
                missingWorkspaceVariable = token.ToString();
                return true;
            }
            else
            {
                var variableName = token.ToString();
                // ${NAME:-default}: the default stands for a variable that is not set.
                var defaultIndex = variableName.IndexOf(":-", StringComparison.Ordinal);
                var defaultValue = defaultIndex > 0 ? variableName[(defaultIndex + 2)..] : null;
                variableName = defaultIndex > 0 ? variableName[..defaultIndex] : variableName;
                var variableValue = read(variableName) ?? defaultValue;
                if (variableValue is null)
                {
                    expanded = value;
                    missingVariable = variableName;
                    missingWorkspaceVariable = null;
                    return true;
                }

                builder.Append(variableValue);
            }

            offset = end + 1;
            start = value.IndexOf("${", offset, StringComparison.Ordinal);
        }
        while (start >= 0);

        builder.Append(value, offset, value.Length - offset);
        expanded = builder.ToString();
        missingVariable = null;
        missingWorkspaceVariable = null;
        return true;
    }

    private static bool IsValidHttpHeaderName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (c <= 32 || c >= 127 || c is '(' or ')' or '<' or '>' or '@' or ',' or ';' or ':' or '\\' or '"' or '/' or '[' or ']' or '?' or '=' or '{' or '}')
            {
                return false;
            }
        }

        return true;
    }

    private static McpRuntimeDiagnostic InvalidTransport(McpServerDefinition definition, string message)
        => new()
        {
            Code = "invalid_transport_fields",
            Server = definition.Key,
            Transport = definition.Transport == McpTransportKind.Stdio ? "stdio" : "http",
            Message = $"Invalid MCP server '{definition.Key}': {message}",
        };

    private static bool IsServerEnabled(McpPolicyOptions policy, string serverKey, out McpServerPolicyOptions? serverPolicy)
    {
        policy.Servers.TryGetValue(serverKey, out serverPolicy);
        return policy.Enabled && (serverPolicy?.Enabled ?? true);
    }

    private static bool ShouldExposeDirectTool(McpPolicyOptions policy, McpServerPolicyOptions? serverPolicy, McpRuntimeTool tool, int enabledToolCount)
    {
        var mode = NormalizeDirectExposure(serverPolicy?.DirectExposure ?? policy.DirectExposure);
        return mode switch
        {
            "none" => false,
            "all" => true,
            "allowlist" => IsExplicitDirectTool(serverPolicy, tool.Name),
            _ => IsExplicitDirectTool(serverPolicy, tool.Name) || enabledToolCount <= Math.Max(0, policy.DirectToolThreshold),
        };
    }

    private static string NormalizeDirectExposure(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "auto";
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized is "none" or "allowlist" or "auto" or "all" ? normalized : "auto";
    }

    private static bool IsExplicitDirectTool(McpServerPolicyOptions? serverPolicy, string toolName)
    {
        if (serverPolicy is null)
        {
            return false;
        }

        if (serverPolicy.DirectTools.Count > 0)
        {
            return serverPolicy.DirectTools.Contains(toolName, StringComparer.Ordinal);
        }

        return serverPolicy.AllowedTools.Count > 0 && serverPolicy.AllowedTools.Contains(toolName, StringComparer.Ordinal);
    }

    private static IReadOnlyList<McpRuntimeTool> ConvertTools(string serverKey, string serverAliasPart, IReadOnlyList<McpClientTool> tools, McpPolicyOptions policy, McpServerPolicyOptions? serverPolicy)
    {
        var toolAliasParts = CreateToolAliasPartMap(tools);
        return tools.Select(tool => ConvertTool(serverKey, serverAliasPart, toolAliasParts, tool, policy, serverPolicy)).ToArray();
    }

    private static McpRuntimeTool ConvertTool(
        string serverKey,
        string serverAliasPart,
        IReadOnlyDictionary<string, string> toolAliasParts,
        McpClientTool tool,
        McpPolicyOptions policy,
        McpServerPolicyOptions? serverPolicy)
    {
        var (enabled, disabledReason) = GetToolPolicy(serverKey, tool.Name, policy, serverPolicy);
        var toolAliasPart = toolAliasParts.TryGetValue(tool.Name, out var aliasPart) ? aliasPart : SanitizeAliasPart(tool.Name);
        var (uiResourceUri, visibility) = McpApps.ReadToolMeta(tool.ProtocolTool.Meta);
        return new McpRuntimeTool
        {
            Server = serverKey,
            Name = tool.Name,
            Alias = CreateAlias(serverAliasPart, toolAliasPart),
            Title = string.IsNullOrWhiteSpace(tool.Title) ? null : tool.Title,
            Description = string.IsNullOrWhiteSpace(tool.Description) ? null : tool.Description,
            InputSchema = tool.JsonSchema.Clone(),
            OutputSchema = tool.ReturnJsonSchema?.Clone(),
            ReadOnly = tool.ProtocolTool.Annotations?.ReadOnlyHint == true,
            Enabled = enabled,
            DisabledReason = disabledReason,
            UiResourceUri = uiResourceUri,
            Visibility = visibility,
        };
    }

    // Whether the policy lets a session call a tool of a server, and why not.
    private static (bool Enabled, string? DisabledReason) GetToolPolicy(string serverKey, string toolName, McpPolicyOptions policy, McpServerPolicyOptions? serverPolicy)
    {
        var disabledReason = GetToolDisabledReason(serverKey, toolName, serverPolicy);
        return (disabledReason is null && policy.Enabled, disabledReason);
    }

    private static string? GetToolDisabledReason(string serverKey, string toolName, McpServerPolicyOptions? serverPolicy)
    {
        if (serverPolicy is null)
        {
            return null;
        }

        if (serverPolicy.AllowedTools.Count > 0 && !serverPolicy.AllowedTools.Contains(toolName, StringComparer.Ordinal))
        {
            return $"MCP tool '{toolName}' on server '{serverKey}' is not in the policy allowed_tools list.";
        }

        if (serverPolicy.DisabledTools.Contains(toolName, StringComparer.Ordinal))
        {
            return $"MCP tool '{toolName}' on server '{serverKey}' is disabled by policy.";
        }

        return null;
    }

    private static McpRuntimeToolCallResult ConvertToolResult(McpRuntimeTool tool, CallToolResult result, int maxToolOutputChars)
    {
        var limit = NormalizeTimeout(maxToolOutputChars, 120000);
        var remaining = limit;
        var truncated = false;
        var blocks = new List<McpRuntimeContentBlock>();
        var textBuilder = new StringBuilder();
        foreach (var block in result.Content)
        {
            var converted = ConvertContentBlock(block, ref remaining, ref truncated);
            blocks.Add(converted);
            if (!string.IsNullOrEmpty(converted.Text))
            {
                if (textBuilder.Length > 0)
                {
                    textBuilder.AppendLine();
                }

                textBuilder.Append(converted.Text);
            }
        }

        JsonElement? structuredContent = result.StructuredContent is { } structured
            ? RedactJsonElement(structured, propertyName: null)
            : null;
        if (structuredContent is not null)
        {
            var serialized = JsonSerializer.Serialize(structuredContent.Value);
            if (serialized.Length > remaining)
            {
                structuredContent = null;
                truncated = true;
            }
            else
            {
                remaining -= serialized.Length;
            }
        }

        return new McpRuntimeToolCallResult
        {
            Server = tool.Server,
            Name = tool.Name,
            Alias = tool.Alias,
            IsError = result.IsError == true,
            Content = blocks,
            ContentText = textBuilder.Length == 0 ? null : textBuilder.ToString(),
            StructuredContent = structuredContent,
            Truncated = truncated,
            App = tool.UiResourceUri is { } resourceUri
                ? new McpRuntimeAppResult(resourceUri, WithinAppBudget(result.StructuredContent), WithinAppBudget(McpApps.AsElement(result.Meta)),
                    WithinAppBudget(JsonSerializer.SerializeToElement(result.Content, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IList<ContentBlock>)))))
                : null,
        };
    }

    // A value of a result for its view, as the server sent it: the redaction of the model's copy would change its data.
    private static JsonElement? WithinAppBudget(JsonElement? value)
        => value is { } element && element.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && element.GetRawText().Length <= MaximumAppResultChars
            ? element.Clone()
            : null;

    private static McpRuntimeContentBlock ConvertContentBlock(ContentBlock block, ref int remaining, ref bool truncated)
    {
        var type = string.IsNullOrWhiteSpace(block.Type) ? "unknown" : block.Type;
        if (block is TextContentBlock text)
        {
            return new McpRuntimeContentBlock
            {
                Type = type,
                Text = AppendWithinLimit(McpRedactor.RedactValue(null, text.Text), ref remaining, ref truncated),
            };
        }

        if (block is ImageContentBlock image)
        {
            var bytes = image.DecodedData;
            return bytes.Length is > 0 and <= MaximumImageBytes
                ? new McpRuntimeContentBlock { Type = type, MimeType = image.MimeType, Summary = $"image ({image.MimeType}, {bytes.Length} bytes)", ImageBase64 = Convert.ToBase64String(bytes.Span) }
                : new McpRuntimeContentBlock { Type = type, MimeType = image.MimeType, Summary = $"image content omitted ({bytes.Length} bytes)" };
        }

        if (block is AudioContentBlock audio)
        {
            return new McpRuntimeContentBlock { Type = type, MimeType = audio.MimeType, Summary = $"audio content omitted ({audio.DecodedData.Length} bytes)" };
        }

        if (block is EmbeddedResourceBlock resource)
        {
            return new McpRuntimeContentBlock { Type = type, MimeType = resource.Resource.MimeType, Summary = $"embedded resource omitted ({resource.Resource.Uri})" };
        }

        if (block is ResourceLinkBlock link)
        {
            return new McpRuntimeContentBlock { Type = type, MimeType = link.MimeType, Summary = $"resource link: {link.Uri}" };
        }

        return new McpRuntimeContentBlock { Type = type, Summary = "non-text MCP content omitted" };
    }

    private static JsonElement RedactJsonElement(JsonElement element, string? propertyName)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(RedactJsonValue(element, propertyName)));
        return document.RootElement.Clone();
    }

    private static object? RedactJsonValue(JsonElement element, string? propertyName)
        => element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().ToDictionary(
                static property => property.Name,
                property => RedactJsonValue(property.Value, property.Name),
                StringComparer.Ordinal),
            JsonValueKind.Array => element.EnumerateArray().Select(item => RedactJsonValue(item, propertyName)).ToArray(),
            JsonValueKind.String => McpRedactor.RedactValue(propertyName, element.GetString()),
            JsonValueKind.Number => element.Clone(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => element.Clone(),
        };

    private static string AppendWithinLimit(string value, ref int remaining, ref bool truncated)
    {
        if (remaining <= 0)
        {
            truncated = true;
            return string.Empty;
        }

        if (value.Length <= remaining)
        {
            remaining -= value.Length;
            return value;
        }

        truncated = true;
        var slice = value[..remaining];
        remaining = 0;
        return slice;
    }

    private static bool MatchesServer(string server, string? serverFilter)
        => string.IsNullOrWhiteSpace(serverFilter) || string.Equals(server, serverFilter.Trim(), StringComparison.Ordinal);

    internal static IReadOnlyList<McpRuntimeTool> FilterByQuery(IReadOnlyList<McpRuntimeTool> tools, string? query)
    {
        if (string.IsNullOrWhiteSpace(query) || tools.Count == 0)
        {
            return tools;
        }

        var strict = tools.Where(tool => MatchesQuery(tool, query)).ToArray();
        if (strict.Length > 0)
        {
            return strict;
        }

        // For compound natural-language queries (e.g. "find callers and compiler diagnostics") where no single
        // tool matches every term, fall back to tools matching any meaningful term, ranked by matched term count.
        var tokens = QueryTokens(query);
        if (tokens.Length < 2)
        {
            return [];
        }

        return tools
            .Select(tool => (Tool: tool, Hits: CountTokenHits(tool, tokens)))
            .Where(static entry => entry.Hits > 0)
            .OrderByDescending(static entry => entry.Hits)
            .ThenBy(static entry => entry.Tool.Server, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Tool.Name, StringComparer.Ordinal)
            .Select(static entry => entry.Tool)
            .ToArray();
    }

    internal static bool MatchesQuery(McpRuntimeTool tool, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var value = query.Trim();
        if (ContainsQueryText(tool, value))
        {
            return true;
        }

        var tokens = QueryTokens(value);
        return tokens.Length >= 2 && CountTokenHits(tool, tokens) == tokens.Length;
    }

    private static int CountTokenHits(McpRuntimeTool tool, string[] tokens)
    {
        var hits = 0;
        foreach (var token in tokens)
        {
            if (ContainsQueryText(tool, token))
            {
                hits++;
            }
        }

        return hits;
    }

    private static bool ContainsQueryText(McpRuntimeTool tool, string value)
        => tool.Name.Contains(value, StringComparison.OrdinalIgnoreCase) ||
           (tool.Title?.Contains(value, StringComparison.OrdinalIgnoreCase) ?? false) ||
           (tool.Description?.Contains(value, StringComparison.OrdinalIgnoreCase) ?? false) ||
           tool.Server.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static string[] QueryTokens(string query)
    {
        var raw = query.Split([' ', '\t', '\r', '\n', ',', ';', ':', '/', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tokens = new List<string>(raw.Length);
        foreach (var part in raw)
        {
            var token = part.ToLowerInvariant();
            if (token.Length < 2 || token is "and" or "or" or "the" or "for" or "of" or "to" or "in" or "on" or "with" or "by")
            {
                continue;
            }

            if (!tokens.Contains(token, StringComparer.Ordinal))
            {
                tokens.Add(token);
            }
        }

        return tokens.ToArray();
    }

    internal static IReadOnlyDictionary<string, string> CreateServerAliasPartMap(IReadOnlyList<McpEffectiveServer> servers)
    {
        var result = new Dictionary<string, string>(servers.Count, StringComparer.Ordinal);
        foreach (var group in servers.GroupBy(static server => SanitizeAliasPart(server.Definition.Key), StringComparer.Ordinal))
        {
            var items = group.OrderBy(static server => server.Definition.Key, StringComparer.Ordinal).ToArray();
            foreach (var item in items)
            {
                result[item.Definition.Key] = items.Length == 1
                    ? group.Key
                    : AppendAliasSuffix(group.Key, item.Definition.Key);
            }
        }

        return result;
    }

    private static IReadOnlyDictionary<string, string> CreateToolAliasPartMap(IReadOnlyList<McpClientTool> tools)
    {
        var result = new Dictionary<string, string>(tools.Count, StringComparer.Ordinal);
        foreach (var group in tools.GroupBy(static tool => SanitizeAliasPart(tool.Name), StringComparer.Ordinal))
        {
            var items = group.OrderBy(static tool => tool.Name, StringComparer.Ordinal).ToArray();
            foreach (var item in items)
            {
                result[item.Name] = items.Length == 1
                    ? group.Key
                    : AppendAliasSuffix(group.Key, item.Name);
            }
        }

        return result;
    }

    private static string CreateAlias(string serverAliasPart, string toolAliasPart)
        => $"mcp__{serverAliasPart}__{toolAliasPart}";

    private static string AppendAliasSuffix(string aliasPart, string rawValue)
        => $"{aliasPart}_h{CreateStableHashSuffix(rawValue)}";

    private static string CreateStableHashSuffix(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    internal static string SanitizeAliasPart(string value)
    {
        var builder = new StringBuilder(value.Length + 1);
        foreach (var c in value)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        }

        if (builder.Length == 0 || char.IsAsciiDigit(builder[0]))
        {
            builder.Insert(0, '_');
        }

        return builder.ToString();
    }

    private static int NormalizeTimeout(int value, int fallback)
        => value > 0 ? value : fallback;

    private static TimeSpan CreateStdioShutdownTimeout(int startupTimeoutMs)
        => TimeSpan.FromMilliseconds(Math.Clamp(startupTimeoutMs, 1, 500));

    private static bool IsRuntimeException(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            return aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsRuntimeException);
        }

        return exception is McpException or IOException or InvalidOperationException or Win32Exception or JsonException or TimeoutException or OperationCanceledException or HttpRequestException;
    }

    private static string FormatTransport(McpTransportKind transport)
        => transport == McpTransportKind.Stdio ? "stdio" : "http";

    private static McpRuntimeDiagnostic CreateUnavailableDiagnostic(McpServerDefinition definition, Exception exception, Func<string, string> redact)
    {
        var httpException = FindAuthenticationFailure(exception);
        if (definition.Transport == McpTransportKind.Http && httpException?.StatusCode is { } statusCode)
        {
            return new McpRuntimeDiagnostic
            {
                Code = "server_authentication_failed",
                Server = definition.Key,
                Transport = "http",
                Message = $"MCP HTTP/SSE server '{definition.Key}' rejected the connection with HTTP {(int)statusCode}; use the MCP Servers dialog Authorize/Login action or `alta mcp auth login {definition.Key}` for browser OAuth, or configure static headers in MCP JSON when appropriate.",
            };
        }

        return new McpRuntimeDiagnostic
        {
            Code = "server_unavailable",
            Server = definition.Key,
            Transport = FormatTransport(definition.Transport),
            // The connection was made with the values of the references: what refused it may quote them.
            Message = $"MCP {FormatTransport(definition.Transport)} server '{definition.Key}' is unavailable: {RedactRuntimeMessage(definition, redact(exception.GetBaseException().Message))}",
        };
    }

    private static string RedactRuntimeMessage(McpServerDefinition definition, string message)
    {
        var redacted = message;
        if (!string.IsNullOrWhiteSpace(definition.Url) && redacted.Contains(definition.Url, StringComparison.Ordinal))
        {
            redacted = redacted.Replace(definition.Url, McpRedactor.RedactUrl(definition.Url) ?? string.Empty, StringComparison.Ordinal);
        }

        foreach (var value in definition.Headers.Values)
        {
            if (!string.IsNullOrEmpty(value) && redacted.Contains(value, StringComparison.Ordinal))
            {
                redacted = redacted.Replace(value, "[redacted]", StringComparison.Ordinal);
            }
        }

        return McpRedactor.RedactValue(null, redacted);
    }

    // A refusal of the credentials anywhere in the chain: the MCP SDK (2.3) can surface another status first, such as the
    // 404 of a fallback, with the 401 of the server as its inner exception.
    private static HttpRequestException? FindAuthenticationFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            if (current is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } httpException)
            {
                return httpException;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (FindAuthenticationFailure(inner) is { } aggregateHttpException)
                    {
                        return aggregateHttpException;
                    }
                }
            }
        }

        return null;
    }

    private sealed record RuntimeContext(McpRuntimeRequest Request, McpConfigSnapshot Config, McpPolicyOptions Policy, IReadOnlyDictionary<string, string> ServerAliasParts);

    private sealed record DirectToolCandidate(McpRuntimeTool Tool, McpServerPolicyOptions? ServerPolicy);

    private sealed record ResolvedToolState(ServerRuntimeState State, McpRuntimeTool Tool, McpServerPolicyOptions? ServerPolicy);

    private sealed class ServerRuntimeState
    {
        private ServerRuntimeState(string serverKey, McpClient? client, IReadOnlyList<McpRuntimeTool> tools, McpRuntimeDiagnostic? diagnostic, string? variant, McpCachedSkillList? skills, string? instructions,
            Func<string, string>? redact = null)
        {
            ServerKey = serverKey;
            Redact = redact ?? (static text => text);
            Client = client;
            Tools = tools;
            Diagnostic = diagnostic;
            Variant = variant;
            Skills = skills;
            Instructions = instructions;
        }

        public string ServerKey { get; }

        public McpClient? Client { get; }

        // Puts back, in what a failure of the connection says, the references in the place of the values the server was started with.
        public Func<string, string> Redact { get; }

        public IReadOnlyList<McpRuntimeTool> Tools { get; }

        public McpRuntimeDiagnostic? Diagnostic { get; }

        // The variant of the start (McpToolListCache.VariantOf), under which its listing is kept.
        public string? Variant { get; }

        // The skills the server listed at the connection, for a host that loads skills and a server that publishes some.
        public McpCachedSkillList? Skills { get; }

        // What the server said of its tools to the model at the connection (McpServerInstructions); null when it said nothing.
        public string? Instructions { get; }

        public static ServerRuntimeState Connected(string serverKey, McpClient client, IReadOnlyList<McpRuntimeTool> tools, string? variant, McpCachedSkillList? skills = null, string? instructions = null,
            Func<string, string>? redact = null)
            => new(serverKey, client, tools, null, variant, skills, instructions, redact);

        public static ServerRuntimeState Failed(McpRuntimeDiagnostic diagnostic)
            => new(diagnostic.Server ?? string.Empty, null, [], diagnostic, null, null, null);
    }
}
