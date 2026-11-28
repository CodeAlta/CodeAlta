using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>
/// The requests of a store to its drive: each carries the token of the user, a request the drive refuses for its token
/// is sent once more with a new one, and what the drive answers when it fails becomes the failure a store gives, with a
/// message a person can act on.
/// </summary>
internal sealed class DriveHttp
{
    // How long a drive may send nothing of a body before the read is given up.
    private static readonly TimeSpan StallTime = TimeSpan.FromSeconds(60);

    // How long the reason of an answer that failed is waited for, and the most bytes of an answer that are read as JSON.
    private static readonly TimeSpan FailureTime = TimeSpan.FromSeconds(10);
    private const int MaximumAnswerBytes = 1024 * 1024;

    private readonly HttpClient _http;
    private readonly DriveAccount _account;
    // The operation of a store that runs here, with the sign-in its requests are made under.
    private readonly AsyncLocal<Pinned?> _operation = new();

    /// <summary>Creates the requests of an account.</summary>
    /// <param name="http">The client.</param>
    /// <param name="account">The account of the user at the drive.</param>
    public DriveHttp(HttpClient http, DriveAccount account)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(account);
        (_http, _account) = (http, account);
    }

    /// <summary>Gets the account.</summary>
    public DriveAccount Account => _account;

    /// <summary>
    /// Gets what names the sign-in the operation that runs is made under: what a store keeps of the drive of one
    /// sign-in is kept under it, and is never taken for the drive of another. Outside an operation, and in one that made
    /// no request yet while nobody is signed in, it is the sign-in the file holds now.
    /// </summary>
    public string SignIn => _operation.Value is { } pinned ? Settled(pinned) ?? pinned.Older ?? _account.SignIn : _account.SignIn;

    /// <summary>Gets the places of the drive the user connected, for the sign-in of the operation that runs.</summary>
    /// <exception cref="IOException">The sign-in changed since the operation started.</exception>
    public IReadOnlyList<ArtifactStoreLocation> Locations => _account.LocationsOf(_operation.Value is { } pinned ? Settled(pinned) ?? pinned.Older : null);

    /// <summary>
    /// Starts an operation of a store, which may make several requests: all of them are made under the sign-in of the
    /// first one. Another CodeAlta that signs the user in as somebody else in the middle of it ends it, so that what
    /// was looked at in the drive of one account is never written in the drive of another.
    /// </summary>
    /// <returns>What ends the operation.</returns>
    public IDisposable Operation()
    {
        if (_operation.Value is not null) return Nested.Instance;
        _operation.Value = new Pinned();
        return new Scope(this);
    }

    /// <summary>
    /// Holds the operation that runs to the sign-in its caller saw (<see cref="DriveLook.Key"/>), before its first
    /// request: every request of the operation is then made under that sign-in, or fails.
    /// </summary>
    /// <param name="key">What named the sign-in; null from a caller that looked at none, which holds the operation to nothing.</param>
    /// <exception cref="ArtifactStoreAccountChangedException">The file holds another sign-in, or none.</exception>
    /// <exception cref="InvalidOperationException">No operation runs.</exception>
    public void Expect(string? key)
    {
        if (key is null) return;
        var pinned = _operation.Value ?? throw new InvalidOperationException("A sign-in is expected of an operation that runs.");
        if ((Settled(pinned) ?? pinned.Older) is not { } held || !_account.Names(key, held)) throw Changed();
    }

    /// <summary>Sends a request, and gives its answer whatever its status.</summary>
    /// <param name="make">Makes the request: it is made again when it is sent again.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <param name="interactive">Whether the browser of the user may be opened to sign in.</param>
    /// <param name="headersOnly">Whether the answer is given as soon as its headers are read: its body is then read by the caller.</param>
    /// <returns>The answer, which the caller disposes.</returns>
    /// <exception cref="IOException">The drive could not be reached.</exception>
    /// <exception cref="UnauthorizedAccessException">Nobody is signed in, or the provider refused.</exception>
    public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, CancellationToken cancellationToken, bool interactive = false, bool headersOnly = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(interactive, cancellationToken).ConfigureAwait(false);
            using var request = make();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception)
            {
                throw new IOException($"{_account.Client.Provider} could not be reached: {exception.Message}", exception);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The time of the client ran out: nobody gave up.
                throw new IOException($"{_account.Client.Provider} did not answer in time.");
            }

            // A token the drive no longer takes is asked again, once.
            if (response.StatusCode != HttpStatusCode.Unauthorized || attempt > 0) return response;
            response.Dispose();
            _account.Invalidate(token);
        }
    }

    /// <summary>
    /// Gives a token for what is not a request of this class (the page where the user chooses in the drive), as part
    /// of the operation that runs: what follows is made under the same sign-in, or fails.
    /// </summary>
    /// <param name="interactive">Whether the browser of the user may be opened to sign in.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The access token.</returns>
    /// <exception cref="IOException">The sign-in changed since the operation started, or the provider could not be reached.</exception>
    /// <exception cref="UnauthorizedAccessException">Nobody is signed in and no person can answer, or the provider refused.</exception>
    public async Task<string> TokenAsync(bool interactive, CancellationToken cancellationToken)
    {
        var (token, signIn) = await _account.GetTokenAsync(interactive, cancellationToken).ConfigureAwait(false);
        if (_operation.Value is { } pinned)
        {
            // The first that looks at the account makes the sign-in of the operation, which nothing replaces: not a
            // request that signs the user in either.
            var held = Settled(pinned);
            if (held is null)
            {
                if (pinned.Older is { } older && signIn != older && !_account.Continues(older, signIn)) throw Changed();
                pinned.SignIn = signIn;
            }
            else if (held != signIn)
            {
                throw Changed();
            }
        }

        return token;
    }

    // The sign-in of an operation, taken from the file when the operation first looks at the account and somebody is
    // signed in. A state an older build wrote has no id of its own until its first request: the operation holds what
    // names it meanwhile (its places are those of that state), and goes on only under the id that very state is given.
    private string? Settled(Pinned pinned)
    {
        if (pinned.SignIn is not null) return pinned.SignIn;
        if (_account.SettledSignIn is { } settled)
        {
            if (pinned.Older is { } older && !_account.Continues(older, settled)) throw Changed();
            return pinned.SignIn = settled;
        }

        pinned.Older ??= _account.SignIn is { Length: > 0 } kept ? kept : null;
        return null;
    }

    private ArtifactStoreAccountChangedException Changed() => new($"The sign-in to {_account.Client.Provider} changed while it was used: run it again.");

    /// <summary>
    /// Sends a request to an address the drive gave for the bytes of one file, which is good for a short time and
    /// needs no token: the token of the user is not sent there. Only an address of HTTPS is asked.
    /// </summary>
    /// <param name="make">Makes the request.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <param name="headersOnly">Whether the answer is given as soon as its headers are read.</param>
    /// <returns>The answer, which the caller disposes.</returns>
    /// <exception cref="IOException">The address is not one of HTTPS, or could not be reached.</exception>
    public async Task<HttpResponseMessage> PlainAsync(Func<HttpRequestMessage> make, CancellationToken cancellationToken, bool headersOnly = false)
    {
        using var request = make();
        if (request.RequestUri is not { IsAbsoluteUri: true, Scheme: "https" }) throw new IOException($"{_account.Client.Provider} gave an address for the bytes of a file that is not one of HTTPS.");
        try
        {
            return await _http.SendAsync(request, headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new IOException($"{_account.Client.Provider} could not be reached: {exception.Message}", exception);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"{_account.Client.Provider} did not answer in time.");
        }
    }

    /// <summary>Copies the body of an answer whose headers were read, and fails when the drive stops sending for too long.</summary>
    /// <param name="response">The answer.</param>
    /// <param name="output">Where the bytes go. It is left open.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>A task that ends when the body is copied.</returns>
    /// <exception cref="IOException">The drive stopped sending.</exception>
    public async Task CopyBodyAsync(HttpResponseMessage response, Stream output, CancellationToken cancellationToken)
    {
        // The time of the client covers an answer up to its headers; a body is watched part by part.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            var buffer = new byte[81920];
            while (true)
            {
                stall.CancelAfter(StallTime);
                var read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (read == 0) return;
                await output.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"{_account.Client.Provider} stopped sending the file.");
        }
        catch (HttpRequestException exception)
        {
            throw new IOException($"{_account.Client.Provider} stopped sending the file: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Reads the body of an answer as JSON, within a time and a size of its own: the body of an answer whose headers
    /// were read is not waited for without end, and is not kept whatever its length.
    /// </summary>
    /// <param name="response">The answer.</param>
    /// <param name="time">How long the body is waited for.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The JSON, which the caller disposes; null when the body did not come in time, is too long, or is no JSON.</returns>
    public async Task<JsonDocument?> TryReadJsonAsync(HttpResponseMessage response, TimeSpan time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(time);
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var kept = new MemoryStream();
            var buffer = new byte[16384];
            while (await body.ReadAsync(buffer, limit.Token).ConfigureAwait(false) is > 0 and var read)
            {
                if (kept.Length + read > MaximumAnswerBytes) return null;
                kept.Write(buffer, 0, read);
            }

            return JsonDocument.Parse(kept.GetBuffer().AsMemory(0, (int)kept.Length));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException)
        {
            return null;
        }
    }

    /// <summary>Sends a request that answers with JSON, and gives the JSON of an answer that succeeded.</summary>
    /// <param name="make">Makes the request.</param>
    /// <param name="what">What the request is for, in a few words, for the message of a failure.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <param name="interactive">Whether the browser of the user may be opened to sign in.</param>
    /// <returns>The JSON, which the caller disposes.</returns>
    /// <exception cref="FileNotFoundException">The drive has no such thing, for this user.</exception>
    /// <exception cref="UnauthorizedAccessException">The drive refuses this user, or this application, that thing.</exception>
    /// <exception cref="IOException">The drive failed, or could not be reached.</exception>
    public async Task<JsonDocument> JsonAsync(Func<HttpRequestMessage> make, string what, CancellationToken cancellationToken, bool interactive = false)
    {
        using var response = await SendAsync(make, cancellationToken, interactive).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw await FailureAsync(response, what, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (JsonException exception)
        {
            throw new IOException($"{_account.Client.Provider} gave an answer that is not what it gives ({what}).", exception);
        }
    }

    /// <summary>Makes the failure of an answer that did not succeed.</summary>
    /// <param name="response">The answer.</param>
    /// <param name="what">What the request was for, in a few words.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <param name="plain">Whether the request was one without the token of the user, at an address the drive gave for the bytes of a file: its refusal says nothing of the sign-in.</param>
    /// <returns>The failure, to throw.</returns>
    public async Task<Exception> FailureAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken, bool plain = false)
    {
        var (said, code) = await ReasonAsync(response, cancellationToken).ConfigureAwait(false);
        return FailureOf(response, what, said, code, plain);
    }

    /// <summary>Makes the failure of an answer that did not succeed, from what the answer says (<see cref="ReasonAsync"/>).</summary>
    /// <param name="response">The answer.</param>
    /// <param name="what">What the request was for, in a few words.</param>
    /// <param name="said">The message of the answer; null for none.</param>
    /// <param name="code">The word the provider has for its reason; null for none.</param>
    /// <param name="plain">Whether the request was one without the token of the user.</param>
    /// <returns>The failure, to throw.</returns>
    public Exception FailureOf(HttpResponseMessage response, string what, string? said, string? code, bool plain = false)
    {
        var provider = _account.Client.Provider;

        said = string.Join(' ', (said ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var reason = said.Length == 0 ? $"status {(int)response.StatusCode}" : said.Length > 200 ? said[..200] + "…" : said;
        // A drive that is full, or that asks to wait, refuses nobody: it says what to do.
        if (response.StatusCode == HttpStatusCode.InsufficientStorage || code is "storageQuotaExceeded" or "teamDriveFileLimitExceeded" or "quotaLimitReached")
            return new IOException($"{provider} has no room left for this account ({what}): free some space there, then run it again.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests || code is "userRateLimitExceeded" or "rateLimitExceeded" or "dailyLimitExceeded" or "activityLimitReached")
            return new IOException($"{provider} asks to wait before the next request ({what}): run it again in a moment.");
        // An address for the bytes of a file is good for a short time: one that is refused is asked for again by the next request.
        if (plain && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return new IOException($"{provider} no longer takes the address it gave for the bytes of the file ({what}): run it again.");
        return response.StatusCode switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new FileNotFoundException($"{provider} has no such thing for this account, or CodeAlta was not given it ({what})."),
            HttpStatusCode.Unauthorized => new UnauthorizedAccessException($"{provider} no longer takes the sign-in of this computer ({what}): connect the store again."),
            HttpStatusCode.Forbidden => new UnauthorizedAccessException($"{provider} refuses it ({what}): {reason}. CodeAlta reaches only what the user gave it there."),
            _ => new IOException($"{provider} failed ({what}): {reason}."),
        };
    }

    /// <summary>Reads what an answer that did not succeed says: its message, and the word the provider has for its reason.</summary>
    /// <param name="response">The answer.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The message and the reason; null for what the answer does not say.</returns>
    public async Task<(string? Message, string? Reason)> ReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var json = await TryReadJsonAsync(response, FailureTime, cancellationToken).ConfigureAwait(false);
        // { "error": { "message": "...", "code": "..." (Microsoft), "errors": [ { "reason": "..." } ] (Google) } }
        if (json is null || json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return (null, null);
        return (Text(error, "message"), error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0 ? Text(errors[0], "reason") : Text(error, "code"));
    }

    private sealed class Pinned
    {
        public string? SignIn { get; set; }

        // What named the state an older build wrote, which the operation started on before that state had an id.
        public string? Older { get; set; }
    }

    private sealed class Scope(DriveHttp owner) : IDisposable
    {
        public void Dispose() => owner._operation.Value = null;
    }

    // An operation inside another is part of it.
    private sealed class Nested : IDisposable
    {
        public static Nested Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    /// <summary>Gives the text of a member of a JSON object; null when it has none.</summary>
    public static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
