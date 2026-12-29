using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Core.IO;
using CodeAlta.Core.Processes;
using ModelContextProtocol.Authentication;

namespace CodeAlta.Plugin.Mcp;

internal sealed record McpOAuthOptions
{
    public bool Enabled { get; init; } = true;

    public string? ClientId { get; init; }

    public string? ClientSecret { get; init; }

    public string? ClientMetadataDocumentUri { get; init; }

    public string? RedirectUri { get; init; }

    public IReadOnlyList<string> Scopes { get; init; } = [];

    public bool DynamicClientRegistration { get; init; } = true;
}

internal sealed record McpOAuthTokenStatus
{
    public required string Server { get; init; }

    public bool HasToken { get; init; }

    public string? TokenType { get; init; }

    public string? Scope { get; init; }

    public DateTimeOffset? ObtainedAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public string? Path { get; init; }
}

internal sealed partial class McpOAuthTokenCache : ITokenCache
{
    private readonly string _path;
    private readonly string? _expectedClientId;
    private readonly Lazy<LocalSecretStore> _secretStore;

    public McpOAuthTokenCache(string path)
        : this(path, expectedClientId: null, secretStore: null)
    {
    }

    public McpOAuthTokenCache(string path, string? expectedClientId, LocalSecretStore? secretStore = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _expectedClientId = string.IsNullOrWhiteSpace(expectedClientId) ? null : expectedClientId.Trim();
        _secretStore = new Lazy<LocalSecretStore>(() => secretStore ?? new LocalSecretStore(System.IO.Path.GetDirectoryName(_path)!));
    }

    public string Path => _path;

    public bool Exists => File.Exists(_path);

    public static string GetTokenPath(McpHome home, string serverKey, string? serverUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        var suffixSource = string.Concat(serverKey, "\n", serverUrl ?? string.Empty);
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(suffixSource)), 0, 4).ToLowerInvariant();
        return System.IO.Path.Combine(home.Root, "auth", "mcp", SanitizeFilePart(serverKey) + "-" + suffix + ".json");
    }

    // Centralizes OAuth token identity: definitions without workspace placeholders keep the exact URL-based path,
    // while workspace-dependent definitions scope their token cache by the resolved URL template and workspace folder
    // (without expanding env vars or secrets).
    public static string GetTokenPath(McpHome home, McpServerDefinition definition, string? workspaceDirectory)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var workspace = string.IsNullOrWhiteSpace(workspaceDirectory) ? null : System.IO.Path.GetFullPath(workspaceDirectory);
        if (!McpExternalVariables.UsesWorkspaceFolder(definition))
        {
            return GetTokenPath(home, definition.Key, definition.Url);
        }

        var resolved = McpExternalVariables.ResolveFolders(definition, workspace, McpExternalVariables.UserHomeOf(home), resolveWorkingDirectory: false);
        var (_, _, effectiveWorkspace) = McpExternalVariables.PrepareForExpansion(definition, workspace);
        return GetTokenPath(home, definition.Key, string.Concat(resolved.Url ?? string.Empty, "\n", effectiveWorkspace ?? string.Empty));
    }

    public async ValueTask StoreTokensAsync(TokenContainer token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var protectedClientSecret = string.IsNullOrEmpty(token.ClientSecret)
            ? null
            : _secretStore.Value.ProtectText(token.ClientSecret);
        var state = new McpOAuthTokenState
        {
            TokenType = token.TokenType,
            AccessToken = token.AccessToken,
            RefreshToken = token.RefreshToken,
            ExpiresIn = token.ExpiresIn,
            Scope = token.Scope,
            ObtainedAt = token.ObtainedAt,
            ClientId = token.ClientId,
            ProtectedClientSecret = protectedClientSecret,
            TokenEndpointAuthMethod = token.TokenEndpointAuthMethod,
            AuthorizationServer = token.AuthorizationServer,
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, McpOAuthJsonContext.Default.McpOAuthTokenState);
        await WriteOwnerOnlyAsync(_path, bytes, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
        => ReadTokensAsync(includeSecret: true, cancellationToken);

    public async Task<McpOAuthTokenStatus> GetStatusAsync(string serverKey, CancellationToken cancellationToken)
        => ToStatus(serverKey, await ReadTokensAsync(includeSecret: false, cancellationToken).ConfigureAwait(false));

    // The same status, read synchronously: for a caller that cannot await, which must not block on the asynchronous read.
    public McpOAuthTokenStatus GetStatus(string serverKey)
    {
        TokenContainer? token = null;
        try
        {
            using var stream = StagedFileReplacement.OpenReplacedFile(_path);
            if (stream is not null)
            {
                token = ToTokens(JsonSerializer.Deserialize(stream, McpOAuthJsonContext.Default.McpOAuthTokenState), includeSecret: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return ToStatus(serverKey, token);
    }

    private async ValueTask<TokenContainer?> ReadTokensAsync(bool includeSecret, CancellationToken cancellationToken)
    {
        try
        {
            // A refresh may replace the file while it is read: the read finds the previous token or the new one, never none.
            await using var stream = await StagedFileReplacement.OpenReplacedFileAsync(_path, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return null;
            }

            return ToTokens(await JsonSerializer.DeserializeAsync(stream, McpOAuthJsonContext.Default.McpOAuthTokenState, cancellationToken).ConfigureAwait(false), includeSecret);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private TokenContainer? ToTokens(McpOAuthTokenState? state, bool includeSecret)
    {
        if (state is null || string.IsNullOrWhiteSpace(state.AccessToken))
        {
            return null;
        }

        // Changing the configured client_id must not reuse an unexpired access token issued to a different client.
        if (_expectedClientId is not null &&
            !string.IsNullOrWhiteSpace(state.ClientId) &&
            !string.Equals(state.ClientId, _expectedClientId, StringComparison.Ordinal))
        {
            return null;
        }

        string? clientSecret = null;
        if (includeSecret && !string.IsNullOrEmpty(state.ProtectedClientSecret))
        {
            try
            {
                clientSecret = _secretStore.Value.UnprotectText(state.ProtectedClientSecret);
            }
            catch (Exception ex) when (ex is SecretStoreUnavailableException or FormatException or InvalidDataException)
            {
                return null;
            }
        }

        return new TokenContainer
        {
            TokenType = string.IsNullOrWhiteSpace(state.TokenType) ? "Bearer" : state.TokenType,
            AccessToken = state.AccessToken,
            RefreshToken = state.RefreshToken,
            ExpiresIn = state.ExpiresIn,
            Scope = state.Scope,
            ObtainedAt = state.ObtainedAt,
            ClientId = state.ClientId,
            ClientSecret = clientSecret,
            TokenEndpointAuthMethod = state.TokenEndpointAuthMethod,
            AuthorizationServer = state.AuthorizationServer,
        };
    }

    private McpOAuthTokenStatus ToStatus(string serverKey, TokenContainer? token)
        => new()
        {
            Server = serverKey,
            HasToken = token is not null,
            TokenType = token?.TokenType,
            Scope = token?.Scope,
            ObtainedAt = token?.ObtainedAt,
            ExpiresAt = ComputeExpiresAt(token),
            Path = _path,
        };

    private static DateTimeOffset? ComputeExpiresAt(TokenContainer? token)
    {
        if (token?.ExpiresIn is not { } seconds)
        {
            return null;
        }

        try
        {
            return token.ObtainedAt.AddSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public void Delete()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    private static string SanitizeFilePart(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        }

        return builder.Length == 0 ? "server" : builder.ToString();
    }

    private static async ValueTask WriteOwnerOnlyAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var staged = StagedFileReplacement.StagedPathOf(path);
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 1,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows())
            {
                // Restrict permissions at creation before the first credential byte is written.
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(staged, options))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await StagedFileReplacement.MoveOverAsync(staged, path).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(staged))
                {
                    File.Delete(staged);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed record McpOAuthTokenState
    {
        [JsonPropertyName("token_type")]
        public string? TokenType { get; init; }

        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; init; }

        [JsonPropertyName("expires_in")]
        public int? ExpiresIn { get; init; }

        [JsonPropertyName("scope")]
        public string? Scope { get; init; }

        [JsonPropertyName("obtained_at")]
        public DateTimeOffset ObtainedAt { get; init; }

        // The client the tokens were issued to: a new process refreshes them only with that same client, which the
        // SDK restores from these fields instead of registering a new one. A file without them still loads, and the
        // next sign-in writes them. Each field is written only when it has a value; confidential client secrets are
        // protected at rest through LocalSecretStore and never written in plaintext.
        [JsonPropertyName("client_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ClientId { get; init; }

        [JsonPropertyName("client_secret_protected")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ProtectedClientSecret { get; init; }

        [JsonPropertyName("token_endpoint_auth_method")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TokenEndpointAuthMethod { get; init; }

        [JsonPropertyName("authorization_server")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AuthorizationServer { get; init; }
    }

    [JsonSerializable(typeof(McpOAuthTokenState))]
    private sealed partial class McpOAuthJsonContext : JsonSerializerContext;
}

/// <summary>
/// The browser authorization an MCP OAuth login waits for: the address to open and when CodeAlta stops waiting
/// for the browser to come back to its loopback callback.
/// </summary>
/// <param name="AuthorizationUri">The authorization address to open in a browser.</param>
/// <param name="ExpiresAt">When CodeAlta stops listening for the browser's answer.</param>
/// <param name="Timeout">How long CodeAlta waits for the browser's answer from the moment the address is reported.</param>
public sealed record McpOAuthBrowserPrompt(Uri AuthorizationUri, DateTimeOffset ExpiresAt, TimeSpan Timeout);

/// <summary>The browser did not come back to the loopback callback before the authorization's time ran out.</summary>
internal sealed class McpOAuthBrowserTimeoutException(string message) : TimeoutException(message);

internal sealed class McpOAuthBrowserAuthorization
{
    /// <summary>How long a login waits for the browser by default: long enough to sign in, with a code sent by email for example.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private const string SuccessHtml = "<html><body><h1>CodeAlta MCP authorization complete</h1><p>You may close this browser tab and return to CodeAlta.</p></body></html>";
    private const string FailureHtml = "<html><body><h1>CodeAlta MCP authorization failed</h1><p>Return to CodeAlta for details.</p></body></html>";
    private readonly Action<string>? _reportStatus;
    private readonly Action<McpOAuthBrowserPrompt>? _reportPrompt;
    private readonly bool _openBrowser;
    private readonly TimeSpan _timeout;

    public McpOAuthBrowserAuthorization(Action<string>? reportStatus = null, bool openBrowser = true)
        : this(reportStatus, reportPrompt: null, openBrowser, DefaultTimeout)
    {
    }

    public McpOAuthBrowserAuthorization(Action<string>? reportStatus, Action<McpOAuthBrowserPrompt>? reportPrompt, bool openBrowser, TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        _reportStatus = reportStatus;
        _reportPrompt = reportPrompt;
        _openBrowser = openBrowser;
        _timeout = timeout;
    }

    /// <summary>The status text that asks to open the authorization address, with the time left to do it.</summary>
    public static string FormatPrompt(McpOAuthBrowserPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        // The address stays last: readers of the status text take it from the end.
        return $"Open MCP authorization in your browser within {FormatDuration(prompt.Timeout)}: {prompt.AuthorizationUri}";
    }

    /// <summary>A duration in words, such as <c>5 minutes</c> or <c>90 seconds</c>.</summary>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalSeconds >= 60 && duration.Ticks % TimeSpan.TicksPerMinute == 0)
        {
            var minutes = (long)duration.TotalMinutes;
            return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        }

        var seconds = Math.Max(1, (long)Math.Ceiling(duration.TotalSeconds));
        return seconds == 1 ? "1 second" : $"{seconds} seconds";
    }

    public async Task<AuthorizationResult?> AuthorizeAsync(AuthorizationCallbackContext authorization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        var authorizationUri = authorization.AuthorizationUri;
        var redirectUri = authorization.RedirectUri;
        ArgumentNullException.ThrowIfNull(authorizationUri);
        ArgumentNullException.ThrowIfNull(redirectUri);
        if (!redirectUri.IsLoopback || redirectUri.Scheme != Uri.UriSchemeHttp || redirectUri.Port <= 0 || redirectUri.IsDefaultPort)
        {
            _reportStatus?.Invoke("OAuth redirect URI must be an HTTP loopback URI with an explicit non-default port for browser authorization.");
            return null;
        }

        var expectedState = GetQueryParameter(authorizationUri, "state");
        using var listener = new HttpListener();
        var prefix = $"http://{redirectUri.Authority}/";
        listener.Prefixes.Add(prefix);
        listener.Start();
        // The browser has its own time limit, reported with the address, and the caller's cancellation still applies.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        var prompt = new McpOAuthBrowserPrompt(authorizationUri, DateTimeOffset.UtcNow + _timeout, _timeout);
        Task<HttpListenerContext>? pending = null;
        try
        {
            // A caller that takes the prompt itself gets it once, not also as status text.
            if (_reportPrompt is not null)
            {
                _reportPrompt(prompt);
            }
            else
            {
                _reportStatus?.Invoke(FormatPrompt(prompt));
            }
            if (_openBrowser)
            {
                TryOpenBrowser(authorizationUri);
            }

            while (true)
            {
                pending = listener.GetContextAsync();
                var context = await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
                pending = null;
                if (string.Equals(context.Request.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    WritePreflightResponse(context);
                    continue;
                }

                if (!string.Equals(context.Request.Url?.AbsolutePath, redirectUri.AbsolutePath, StringComparison.Ordinal))
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    continue;
                }

                var error = context.Request.QueryString["error"];
                var code = context.Request.QueryString["code"];
                var state = context.Request.QueryString["state"];
                var issuer = context.Request.QueryString["iss"];
                if (!string.IsNullOrWhiteSpace(error) || string.IsNullOrWhiteSpace(code))
                {
                    await WriteHtmlAsync(context.Response, FailureHtml, cancellationToken).ConfigureAwait(false);
                    _reportStatus?.Invoke("MCP authorization failed: " + McpRedactor.RedactValue(null, error ?? "authorization code was missing"));
                    return null;
                }

                if (!string.IsNullOrEmpty(expectedState) && !FixedTimeEquals(expectedState, state))
                {
                    await WriteHtmlAsync(context.Response, FailureHtml, cancellationToken).ConfigureAwait(false);
                    _reportStatus?.Invoke("MCP authorization failed: callback state did not match the authorization request.");
                    return null;
                }

                await WriteHtmlAsync(context.Response, SuccessHtml, cancellationToken).ConfigureAwait(false);
                return new AuthorizationResult
                {
                    Code = code,
                    State = state,
                    Iss = issuer,
                };
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var message = $"MCP authorization timed out: the browser did not return to CodeAlta within {FormatDuration(_timeout)}.";
            _reportStatus?.Invoke(message);
            throw new McpOAuthBrowserTimeoutException(message);
        }
        finally
        {
            // Stopping the listener faults the wait still pending on it, which nobody awaits any more.
            pending?.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            listener.Stop();
        }
    }

    private static void WritePreflightResponse(HttpListenerContext context)
    {
        ApplyCorsHeaders(context.Response, context.Request.Headers["Origin"]);
        context.Response.StatusCode = 204;
        context.Response.Close();
    }

    private static void ApplyCorsHeaders(HttpListenerResponse response, string? origin)
    {
        if (!string.IsNullOrWhiteSpace(origin))
        {
            response.Headers["Access-Control-Allow-Origin"] = origin;
            response.Headers["Vary"] = "Origin";
        }

        response.Headers["Access-Control-Allow-Methods"] = "GET, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
        response.Headers["Access-Control-Allow-Private-Network"] = "true";
    }

    private static async Task WriteHtmlAsync(HttpListenerResponse response, string html, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        response.Close();
    }

    private static string? GetQueryParameter(Uri uri, string parameterName)
    {
        var query = uri.Query;
        if (string.IsNullOrEmpty(query))
        {
            return null;
        }

        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            var key = separator < 0 ? part : part[..separator];
            if (!string.Equals(DecodeQueryComponent(key), parameterName, StringComparison.Ordinal))
            {
                continue;
            }

            return separator < 0 ? string.Empty : DecodeQueryComponent(part[(separator + 1)..]);
        }

        return null;
    }

    private static string DecodeQueryComponent(string value)
        => Uri.UnescapeDataString(value.Replace("+", " ", StringComparison.Ordinal));

    private static bool FixedTimeEquals(string expected, string? actual)
    {
        if (actual is null)
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static void TryOpenBrowser(Uri uri)
    {
        // The address comes from the metadata of the server: the system opens only a web page, never a file or a
        // program it names.
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }

        // Headless terminals can use the reported authorization URL instead.
        ProcessLauncher.TryOpen(uri.ToString());
    }
}
