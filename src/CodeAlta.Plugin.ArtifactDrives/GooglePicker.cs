using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>What the user chose in a drive.</summary>
/// <param name="Id">Its id, as the drive names it.</param>
/// <param name="Name">Its name.</param>
internal sealed record PickedDriveItem(string Id, string Name);

/// <summary>
/// Lets the user choose a file or a folder of Google Drive in the Picker of Google. With the scope <c>drive.file</c>,
/// what the user chooses there is what CodeAlta is given, and nothing else: the choice is the grant. The Picker is a
/// page of Google that runs in the browser of the user; it is loaded by a page this computer serves on its loopback for
/// the time of one choice, at an address nobody can guess, which holds the token of the user for the Picker alone. The
/// page is given once: whoever learns its address afterwards gets nothing. The choice comes back from that page alone,
/// with a word only the page was given.
/// </summary>
internal sealed class GooglePicker
{
    /// <summary>How long the user has to choose.</summary>
    public static readonly TimeSpan PickTime = TimeSpan.FromMinutes(5);

    private readonly string _apiKey;
    private readonly string _appId;
    private readonly Func<Uri, bool> _openBrowser;
    private readonly TimeProvider _time;

    /// <summary>Creates the Picker of a Google Cloud project.</summary>
    /// <param name="apiKey">The API key of the Picker in that project.</param>
    /// <param name="clientId">The OAuth client id of that project: its number is what starts the id.</param>
    /// <param name="openBrowser">What opens an address in the browser of the user, and says whether it could.</param>
    /// <param name="time">The clock; the one of the system by default.</param>
    public GooglePicker(string apiKey, string clientId, Func<Uri, bool> openBrowser, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(apiKey);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentNullException.ThrowIfNull(openBrowser);
        _apiKey = apiKey;
        // `<project number>-<letters>.apps.googleusercontent.com`
        _appId = clientId.IndexOf('-') is var dash and > 0 ? clientId[..dash] : clientId;
        _openBrowser = openBrowser;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Lets the user choose.</summary>
    /// <param name="accessToken">The token of the user, which the Picker lists the drive with.</param>
    /// <param name="folders">Whether a folder is chosen; a zip of an artifact otherwise.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>What was chosen, or <see langword="null"/> when the user chose nothing, or did not answer in time.</returns>
    /// <exception cref="IOException">No browser could be opened.</exception>
    public async Task<PickedDriveItem?> PickAsync(string accessToken, bool folders, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var word = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var choice = new TaskCompletionSource<PickedDriveItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var given = false;
        // The origin of the page, known once the server listens; no request is answered before.
        string? origin = null;
        await using var server = new LoopbackServer(request =>
        {
            if (request is { Method: "GET" } && request.Path == $"/{secret}/picker")
            {
                // Once: the page holds the token of the user.
                if (given) return LoopbackResponse.NotFound;
                given = true;
                return LoopbackResponse.Page(Page(accessToken, folders, word));
            }

            if (request is not { Method: "POST" } || request.Path != $"/{secret}/picked") return LoopbackResponse.NotFound;
            // The choice comes with the word of the page that was given once, and not from another page: nothing else ends the wait, or chooses.
            if ((request.Origin is not null && request.Origin != Volatile.Read(ref origin)) || Chosen(request.Body, word) is not { } answer) return new(400, "text/plain; charset=utf-8", "Not the choice CodeAlta waits for.");
            // The wait ends once the page has its answer.
            return new LoopbackResponse(200, "text/plain; charset=utf-8", "ok") { Sent = () => choice.TrySetResult(answer.Item) };
        });
        Volatile.Write(ref origin, server.Address.GetLeftPart(UriPartial.Authority));
        if (!_openBrowser(new Uri(server.Address, $"{secret}/picker"))) throw new IOException("No browser could be opened to choose in Google Drive.");
        try
        {
            return await choice.Task.WaitAsync(PickTime, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    // What the page sent back, when it carries the word of the page: `{ "word": "...", "id": "...", "name": "..." }` for
    // a choice, the word alone for none. Null for what is not an answer of the page.
    private static (PickedDriveItem? Item, bool Answered)? Chosen(string body, string word)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            // Compared in the same time whatever it holds: a page that guesses learns nothing from how long the answer takes.
            if (DriveHttp.Text(json.RootElement, "word") is not { } said || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(said), Encoding.UTF8.GetBytes(word))) return null;
            return (DriveHttp.Text(json.RootElement, "id") is { Length: > 0 } id ? new(id, DriveHttp.Text(json.RootElement, "name") ?? id) : null, true);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The page that loads the Picker. What it is given is JSON in an element that is no script: nothing of it is markup.
    private string Page(string accessToken, bool folders, string word)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("token", accessToken);
            writer.WriteString("word", word);
            writer.WriteString("key", _apiKey);
            writer.WriteString("app", _appId);
            writer.WriteBoolean("folders", folders);
            writer.WriteEndObject();
        }

        // (The writer escapes `<`, `>` and `&`: the JSON cannot end the element it is in.)
        var config = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        // What the Picker loads from Google is allowed, and nothing else. Which addresses the Picker of the day needs is
        // Google's to say: these are the ones its documentation and its script name.
        return """
            <!doctype html><html><head><meta charset="utf-8"><title>CodeAlta: choose in Google Drive</title>
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline' https://apis.google.com https://www.gstatic.com; frame-src https://docs.google.com https://drive.google.com https://accounts.google.com https://apis.google.com; connect-src 'self' https://apis.google.com https://www.googleapis.com https://content.googleapis.com; style-src 'unsafe-inline' https://fonts.googleapis.com https://www.gstatic.com; img-src https: data:; font-src https://fonts.gstatic.com">
            <style>body{font:16px system-ui,sans-serif;margin:15vh auto;max-width:32rem;padding:0 1rem;color:#1c2127}</style></head>
            <body><p id="status">Choose in Google Drive what CodeAlta may use.</p>
            <script type="application/json" id="config">
            """ + config + """
            </script>
            <script>
            const config = JSON.parse(document.getElementById("config").textContent);
            const status = document.getElementById("status");
            let sent = false;
            function done(value, closing, said) {
              if (sent) return;
              sent = true;
              const body = JSON.stringify({ word: config.word, ...value });
              // A tab that closes still says that nothing was chosen: CodeAlta does not wait for it.
              if (closing) { navigator.sendBeacon("picked", new Blob([body], { type: "text/plain" })); return; }
              status.textContent = said || (value.id ? "CodeAlta has your choice. You can close this tab." : "Nothing was chosen. You can close this tab.");
              fetch("picked", { method: "POST", headers: { "Content-Type": "text/plain" }, body }).then(answer => { if (!answer.ok) throw new Error(); })
                .catch(() => { status.textContent = "CodeAlta did not get the choice: start again from CodeAlta."; });
            }
            function failed() { done({}, false, "The Picker of Google could not be loaded. Start again from CodeAlta."); }
            function start() {
              gapi.load("picker", { callback: () => {
                const view = new google.picker.DocsView(config.folders ? google.picker.ViewId.FOLDERS : google.picker.ViewId.DOCS)
                  .setIncludeFolders(true).setSelectFolderEnabled(config.folders).setMode(google.picker.DocsViewMode.LIST);
                new google.picker.PickerBuilder().setOAuthToken(config.token).setDeveloperKey(config.key).setAppId(config.app)
                  .enableFeature(google.picker.Feature.SUPPORT_DRIVES).addView(view)
                  .setCallback(data => {
                    if (data.action === google.picker.Action.PICKED && data.docs && data.docs[0]) done({ id: data.docs[0].id, name: data.docs[0].name });
                    else if (data.action === google.picker.Action.CANCEL) done({});
                  })
                  .build().setVisible(true);
              }, onerror: failed, timeout: 20000, ontimeout: failed });
            }
            addEventListener("pagehide", () => done({}, true));
            </script>
            <script src="https://apis.google.com/js/api.js" onload="start()" onerror="failed()"></script></body></html>
            """;
    }
}
