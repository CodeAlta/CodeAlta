using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>
/// The requests of a store to its drive: each carries the token of the user, a request the drive refuses for its token
/// is sent once more with a new one, and what the drive answers when it fails becomes the failure a store gives, with a
/// message a person can act on.
/// </summary>
internal sealed class DriveHttp
{
    private readonly HttpClient _http;
    private readonly DriveAccount _account;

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
            var token = await _account.GetAccessTokenAsync(interactive, cancellationToken).ConfigureAwait(false);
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

            // A token the drive no longer takes is asked again, once.
            if (response.StatusCode != HttpStatusCode.Unauthorized || attempt > 0) return response;
            response.Dispose();
            _account.Invalidate();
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
    /// <returns>The failure, to throw.</returns>
    public async Task<Exception> FailureAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        var provider = _account.Client.Provider;
        string? said = null;
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            // { "error": { "message": "..." } } at Google and at Microsoft.
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                said = message.GetString();
            }
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException)
        {
            // An answer without a reason.
        }

        said = string.Join(' ', (said ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var reason = said.Length == 0 ? $"status {(int)response.StatusCode}" : said.Length > 200 ? said[..200] + "…" : said;
        return response.StatusCode switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new FileNotFoundException($"{provider} has no such thing for this account, or CodeAlta was not given it ({what})."),
            HttpStatusCode.Unauthorized => new UnauthorizedAccessException($"{provider} no longer takes the sign-in of this computer ({what}): connect the store again."),
            HttpStatusCode.Forbidden => new UnauthorizedAccessException($"{provider} refuses it ({what}): {reason}. CodeAlta reaches only what the user gave it there."),
            _ => new IOException($"{provider} failed ({what}): {reason}."),
        };
    }

    /// <summary>Gives the text of a member of a JSON object; null when it has none.</summary>
    public static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
