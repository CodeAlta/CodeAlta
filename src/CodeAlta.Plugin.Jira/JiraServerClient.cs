using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Jira;

/// <summary>One use of a Server/Data Center account. Only the HTTP connection pool is shared between accounts.</summary>
internal sealed class JiraServerClient(HttpClient http, string site, string token) : JiraIssueClient
{
    internal const int MaximumResponseBytes = 8 * 1024 * 1024;

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(static s => (JsonNode?)s)]);

    internal Task<JiraResult<JiraAccount>> MyselfAsync(CancellationToken cancellationToken)
        => SendAsync<JiraAccount>(HttpMethod.Get, "myself", null, root => Text(root, "name") is { } name
            ? new JiraAccount(true, site, Text(root, "emailAddress") ?? name, "pat", name)
            : JiraResult<JiraAccount>.Failed("Jira did not return the signed-in user."), cancellationToken);

    public override async Task<JiraResult<IReadOnlyList<TrackedItem>>> SearchAsync(JiraSettings settings, string jql, int limit, CancellationToken cancellationToken)
    {
        var items = new List<TrackedItem>();
        var start = 0;
        while (start < limit)
        {
            var previous = start;
            var body = new JsonObject { ["jql"] = jql, ["maxResults"] = limit - start, ["startAt"] = start, ["fields"] = Strings((ListFields + ",created,updated").Split(',')) };
            var page = await SendAsync<int>(HttpMethod.Post, "search", body, root =>
            {
                var issues = root.GetProperty("issues");
                foreach (var issue in issues.EnumerateArray().Take(limit - start))
                    if (Item(issue, settings) is { } item) items.Add(item);
                start += issues.GetArrayLength();
                return root.TryGetProperty("total", out var total) ? total.GetInt32() : start;
            }, cancellationToken).ConfigureAwait(false);
            if (page.Problem is not null) return JiraResult<IReadOnlyList<TrackedItem>>.Failed(page.Problem, page.NeedsSignIn);
            if (start >= page.Value || start == previous) break;
        }
        return new(items, null);
    }

    public override Task<JiraResult<TrackedItemDetail>> ViewAsync(JiraSettings settings, string key, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Get, Issue(key) + "?fields=" + ViewFields, null, root => Detail(root, settings, wikiText: true), cancellationToken);

    public override Task<JiraResult<string>> CreateAsync(string project, string type, string summary, string? description, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var fields = new JsonObject { ["project"] = new JsonObject { ["key"] = project }, ["issuetype"] = new JsonObject { ["name"] = type }, ["summary"] = summary };
        if (!string.IsNullOrWhiteSpace(description)) fields["description"] = description;
        if (labels.Count > 0) fields["labels"] = Strings(labels);
        return SendAsync<string>(HttpMethod.Post, "issue", new JsonObject { ["fields"] = fields }, static root => Text(root, "key") is { } key ? key
            : JiraResult<string>.Failed("Jira created the issue but did not say its key."), cancellationToken);
    }

    public override Task<string?> CommentAsync(string key, string body, CancellationToken cancellationToken)
        => ChangeAsync(HttpMethod.Post, Issue(key) + "/comment", new JsonObject { ["body"] = body }, cancellationToken);

    public override async Task<string?> TransitionAsync(string key, string status, CancellationToken cancellationToken)
    {
        var path = Issue(key) + "/transitions";
        var transition = await SendAsync<string>(HttpMethod.Get, path, null, root =>
        {
            var matches = root.GetProperty("transitions").EnumerateArray().Where(t => string.Equals(Text(t, "to", "name"), status, StringComparison.OrdinalIgnoreCase)).ToArray();
            return matches.Length == 1 && Text(matches[0], "id") is { } id ? id : JiraResult<string>.Failed(matches.Length > 1
                ? $"Several transitions lead to {status}; choose the transition in Jira." : $"No available transition leads to {status}.");
        }, cancellationToken).ConfigureAwait(false);
        return transition.Value is not { } id ? transition.Problem : await ChangeAsync(HttpMethod.Post, path,
            new JsonObject { ["transition"] = new JsonObject { ["id"] = id } }, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<string?> AssignAsync(string key, string assignee, CancellationToken cancellationToken)
    {
        var name = assignee;
        if (assignee == "@me")
        {
            var myself = await MyselfAsync(cancellationToken).ConfigureAwait(false);
            if (myself.Value?.Username is not { } username) return myself.Problem;
            name = username;
        }
        else if (assignee.Contains('@'))
        {
            var user = await SendAsync<string>(HttpMethod.Get, "user/assignable/search?issueKey=" + Uri.EscapeDataString(key) + "&username=" + Uri.EscapeDataString(assignee), null, users =>
            {
                var matches = users.EnumerateArray().Where(u => string.Equals(Text(u, "emailAddress"), assignee, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Text(u, "name"), assignee, StringComparison.OrdinalIgnoreCase)).ToArray();
                return matches.Length == 1 && Text(matches[0], "name") is { } username ? username : JiraResult<string>.Failed("No unique assignable user matches this email. Use the Jira username instead.");
            }, cancellationToken).ConfigureAwait(false);
            if (user.Value is not { } username) return user.Problem;
            name = username;
        }
        return await ChangeAsync(HttpMethod.Put, Issue(key) + "/assignee", new JsonObject { ["name"] = name }, cancellationToken).ConfigureAwait(false);
    }

    private static string Issue(string key) => "issue/" + Uri.EscapeDataString(key);

    private async Task<string?> ChangeAsync(HttpMethod method, string path, JsonObject body, CancellationToken cancellationToken)
        => (await SendAsync<bool>(method, path, body, static _ => true, cancellationToken).ConfigureAwait(false)).Problem;

    private async Task<JiraResult<T>> SendAsync<T>(HttpMethod method, string path, JsonObject? body, Func<JsonElement, JiraResult<T>> read, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"https://{site}/rest/api/2/{path}");
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl)) return JiraResult<T>.Failed("The Jira personal access token is missing or malformed.", true);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                if (response.StatusCode == HttpStatusCode.Unauthorized) return JiraResult<T>.Failed($"Jira refused the personal access token (HTTP 401). Check that the PAT for {site} has not expired or been revoked.", true);
                if (response.StatusCode == HttpStatusCode.Forbidden) return JiraResult<T>.Failed("Jira denied access (HTTP 403). Check the PAT and the account's project permissions.", true);
                if (response.StatusCode == HttpStatusCode.NotFound) return JiraResult<T>.Failed($"Jira could not find this resource (HTTP 404). Check the base URL of {site} and your access to the issue.");
                if (status is >= 300 and < 400) return JiraResult<T>.Failed("Jira redirected the API request. Check the HTTPS base URL and that the server permits PAT authentication.");
                var detail = await ErrorDetailAsync(response, cancellationToken).ConfigureAwait(false);
                return JiraResult<T>.Failed($"Jira answered HTTP {status}{(detail is null ? "." : ": " + detail)}");
            }
            if (response.StatusCode == HttpStatusCode.NoContent) return read(default);
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return read(document.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return JiraResult<T>.Failed($"Could not reach Jira at {site}. Check the URL, network and TLS certificate.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return JiraResult<T>.Failed("Jira gave an answer that could not be read. Check the REST API base URL.");
        }
    }

    private async Task<string?> ErrorDetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = json.RootElement;
            var error = root.TryGetProperty("errorMessages", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().FirstOrDefault() : default;
            if (error.ValueKind != JsonValueKind.String && root.TryGetProperty("errors", out var fields) && fields.ValueKind == JsonValueKind.Object) error = fields.EnumerateObject().FirstOrDefault().Value;
            if (error.ValueKind != JsonValueKind.String) return null;
            var message = error.GetString()!.Replace(token, "[redacted]", StringComparison.Ordinal);
            return message[..Math.Min(message.Length, 400)];
        }
        catch (JsonException) { return null; }
    }
}
