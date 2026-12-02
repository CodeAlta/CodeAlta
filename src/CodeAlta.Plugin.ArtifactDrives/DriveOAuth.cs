using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>The client of CodeAlta at the identity provider of a drive: a public client of an installed application.</summary>
/// <param name="Provider">The name of the provider, as a person reads it.</param>
/// <param name="ClientId">The id of the client.</param>
/// <param name="ClientSecret">What the provider asks an installed application to send with its id, which is no secret (Google); null for none.</param>
/// <param name="AuthorizationEndpoint">Where the user signs in.</param>
/// <param name="TokenEndpoint">Where a code, or a refresh token, is exchanged.</param>
/// <param name="Scopes">What CodeAlta asks for.</param>
internal sealed record DriveOAuthClient(string Provider, string ClientId, string? ClientSecret, Uri AuthorizationEndpoint, Uri TokenEndpoint, IReadOnlyList<string> Scopes)
{
    /// <summary>Gets the scopes without which the drive cannot be used: a user may leave one out when signing in, and is then not signed in to the drive.</summary>
    public IReadOnlyList<string> RequiredScopes { get; init; } = [];

    /// <summary>Gets whether a refresh names the scopes again: Microsoft takes them, Google does not.</summary>
    public bool SendScopeOnRefresh { get; init; }

    /// <summary>Gets what the sign-in page is asked besides: to give a refresh token, to let the user choose an account.</summary>
    public IReadOnlyDictionary<string, string> AuthorizationParameters { get; init; } = new Dictionary<string, string>();
}

/// <summary>What a sign-in or a refresh gave.</summary>
/// <param name="AccessToken">The token of the requests.</param>
/// <param name="ExpiresAt">When it stops being accepted.</param>
/// <param name="RefreshToken">What gets the next one; null when the provider gave none this time.</param>
/// <param name="IdToken">What the provider says of the account, as a signed token; null for none.</param>
/// <param name="Scope">The scopes the provider gave, separated by spaces; null when it does not say.</param>
internal sealed record DriveTokens(string AccessToken, DateTimeOffset ExpiresAt, string? RefreshToken, string? IdToken, string? Scope);

/// <summary>The provider no longer takes what kept the user signed in (a refresh token it took back, or that ended): the user signs in again.</summary>
internal sealed class DriveSignInExpiredException(string message) : UnauthorizedAccessException(message);

/// <summary>
/// The sign-in of the user at the identity provider of a drive, as an installed application does it: the browser of the
/// user opens the page of the provider, which sends it back to the loopback of this computer with a code, and the code
/// is exchanged for tokens with the proof that this application asked for it (PKCE). No password and no token goes
/// through the browser's address but the code, which is of no use without the proof.
/// </summary>
internal sealed class DriveOAuth
{
    /// <summary>The path the provider sends the browser back to.</summary>
    public const string CallbackPath = "/callback";

    // How long the provider has to answer a request for a token.
    private static readonly TimeSpan TokenTime = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Func<Uri, bool> _openBrowser;
    private readonly TimeProvider _time;

    /// <summary>Creates the sign-in.</summary>
    /// <param name="http">The client of the requests to the provider.</param>
    /// <param name="openBrowser">What opens an address in the browser of the user, and says whether it could.</param>
    /// <param name="time">The clock; the one of the system by default.</param>
    public DriveOAuth(HttpClient http, Func<Uri, bool> openBrowser, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(openBrowser);
        (_http, _openBrowser, _time) = (http, openBrowser, time ?? TimeProvider.System);
    }

    /// <summary>Signs the user in, in the browser.</summary>
    /// <param name="client">The client of CodeAlta at the provider.</param>
    /// <param name="timeout">How long the user has.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The tokens.</returns>
    /// <exception cref="IOException">No browser could be opened, the provider could not be reached, or nobody answered in time.</exception>
    /// <exception cref="UnauthorizedAccessException">The user did not sign in, or the provider refused.</exception>
    public async Task<DriveTokens> AuthorizeAsync(DriveOAuthClient client, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        var answer = new TaskCompletionSource<(string? Code, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackServer(request =>
        {
            if (request.Method != "GET" || request.Path != CallbackPath) return LoopbackResponse.NotFound;
            // An answer that is not the one of this sign-in is not one: a page that guesses the port learns nothing and ends nothing.
            if (!request.Query.TryGetValue("state", out var given) || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(state)))
                return LoopbackResponse.Page(Page("This is not the answer CodeAlta waits for.", "Start the sign-in again from CodeAlta."), 400);
            request.Query.TryGetValue("code", out var code);
            request.Query.TryGetValue("error", out var error);
            request.Query.TryGetValue("error_description", out var description);
            // The wait ends once the browser has its page: the server that gave it goes right after.
            return LoopbackResponse.Page(string.IsNullOrEmpty(code)
                ? Page("The sign-in did not finish.", "You can close this tab and start it again from CodeAlta.")
                : Page($"CodeAlta has the answer of {client.Provider}.", "You can close this tab.")) with
            {
                Sent = () => answer.TrySetResult((code, string.IsNullOrEmpty(code) ? description ?? error ?? "The provider gave no code." : null)),
            };
        });
        var redirect = new Uri(server.Address, CallbackPath[1..]).AbsoluteUri;
        var parameters = new Dictionary<string, string>(client.AuthorizationParameters, StringComparer.Ordinal)
        {
            ["response_type"] = "code",
            ["client_id"] = client.ClientId,
            ["redirect_uri"] = redirect,
            ["scope"] = string.Join(' ', client.Scopes),
            ["state"] = state,
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
        };
        var page = new Uri(client.AuthorizationEndpoint + "?" + Form(parameters));
        if (!_openBrowser(page)) throw new IOException($"No browser could be opened to sign in to {client.Provider}.");
        (string? Code, string? Error) given;
        try
        {
            given = await answer.Task.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new IOException($"Nobody signed in to {client.Provider} in the browser in time ({timeout.TotalMinutes:0.#} minutes): start again.");
        }

        if (given.Code is not { Length: > 0 } code) throw new UnauthorizedAccessException($"{client.Provider} did not sign CodeAlta in: {OneLine(given.Error)}");
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirect,
            ["client_id"] = client.ClientId,
            ["code_verifier"] = verifier,
        };
        return await TokenAsync(client, form, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets a new access token from a refresh token.</summary>
    /// <param name="client">The client of CodeAlta at the provider.</param>
    /// <param name="refreshToken">The refresh token.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The tokens; without a refresh token when the provider keeps the one it has.</returns>
    /// <exception cref="IOException">The provider could not be reached.</exception>
    /// <exception cref="UnauthorizedAccessException">The provider no longer takes the refresh token: the user signs in again.</exception>
    public Task<DriveTokens> RefreshAsync(DriveOAuthClient client, string refreshToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        var form = new Dictionary<string, string>(StringComparer.Ordinal) { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = client.ClientId };
        if (client.SendScopeOnRefresh) form["scope"] = string.Join(' ', client.Scopes);
        return TokenAsync(client, form, cancellationToken);
    }

    private async Task<DriveTokens> TokenAsync(DriveOAuthClient client, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        if (client.ClientSecret is { Length: > 0 } secret) form["client_secret"] = secret;
        // A token is a small answer: it has its own time, shorter than the one of a file.
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(TokenTime);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, client.TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
            using var response = await _http.SendAsync(request, time.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(time.Token).ConfigureAwait(false);
            using var json = Parse(body);
            var root = json?.RootElement;
            if (!response.IsSuccessStatusCode || root is not { ValueKind: JsonValueKind.Object } answer || Text(answer, "access_token") is not { Length: > 0 } access)
            {
                var code = root is { ValueKind: JsonValueKind.Object } failed ? Text(failed, "error") : null;
                var why = root is { ValueKind: JsonValueKind.Object } told ? Text(told, "error_description") ?? code : null;
                // What kept the user signed in is no longer taken (a refresh token the provider took back, a code used
                // twice), or the provider wants the user in front of it again (a second factor, a consent that ended): the user signs in again.
                if (code is "invalid_grant" or "interaction_required") throw new DriveSignInExpiredException($"{client.Provider} no longer takes the sign-in of this computer: {OneLine(why ?? "it gave no reason")}. Sign in again.");
                throw new IOException($"{client.Provider} could not be asked for a token ({(int)response.StatusCode}): {OneLine(why ?? "it gave no reason")}.");
            }

            var seconds = answer.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var number) && number > 0 ? number : 3600;
            return new(access, _time.GetUtcNow().AddSeconds(seconds), Text(answer, "refresh_token"), Text(answer, "id_token"), Text(answer, "scope"));
        }
        catch (HttpRequestException exception)
        {
            throw new IOException($"{client.Provider} could not be reached: {exception.Message}", exception);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"{client.Provider} did not answer in time.");
        }
    }

    /// <summary>Gives the account a provider says a sign-in is for, from its signed token: its e-mail address, else its name. It is shown, and proves nothing.</summary>
    /// <param name="idToken">The token; null for none.</param>
    /// <returns>The account, or <see langword="null"/> when the token says none.</returns>
    public static string? AccountOf(string? idToken)
        => Claims(idToken, static claims => Text(claims, "email") ?? Text(claims, "preferred_username") ?? Text(claims, "name"));

    /// <summary>
    /// Gives what a provider names the account of a sign-in by, from its signed token (<c>sub</c>): it never changes for
    /// an account, and two accounts never share one. It tells one sign-in of an account from one of another on this
    /// computer, and proves nothing.
    /// </summary>
    /// <param name="idToken">The token; null for none.</param>
    /// <returns>The subject, or <see langword="null"/> when the token says none.</returns>
    public static string? SubjectOf(string? idToken)
        => Claims(idToken, static claims => Text(claims, "sub") is { Length: > 0 and <= 512 } subject ? subject : null);

    private static string? Claims(string? idToken, Func<JsonElement, string?> read)
    {
        if (idToken?.Split('.') is not { Length: 3 } parts) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            using var json = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=')));
            return read(json.RootElement);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    private static JsonDocument? Parse(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Form(IEnumerable<KeyValuePair<string, string>> values) => string.Join('&', values.Select(static pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string OneLine(string? text)
    {
        var line = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    // A page of this computer, shown once: its text is CodeAlta's, never what a request brought.
    private static string Page(string title, string text)
        => $"<!doctype html><html><head><meta charset=\"utf-8\"><title>CodeAlta</title><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">"
            + "<style>body{font:16px system-ui,sans-serif;margin:15vh auto;max-width:32rem;padding:0 1rem;color:#1c2127}p{color:#5f6b7c}</style></head>"
            + $"<body><h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(text)}</p></body></html>";
}
