using CodeAlta.Catalog.Secrets;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.SignInClients;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>
/// Brings the drives of the user as stores of artifacts: Google Drive and Microsoft 365. CodeAlta has no place of its
/// own: an artifact is kept where the user keeps files, in the part of a drive the user gave CodeAlta, and nowhere else
/// of it. The sign-in of each drive is kept on this computer, protected by the secret store of the machine.
/// </summary>
[Plugin(Id, DisplayName = "Artifact drives", Description = "Keeps artifacts in the drives of the user (Google Drive, Microsoft 365), in the part of a drive the user gave CodeAlta.",
    Frontends = PluginFrontends.All | PluginFrontends.Cli)]
public sealed class ArtifactDrivesPlugin : PluginBase
{
    /// <summary>The id of the plugin.</summary>
    public const string Id = "artifact-drives";

    private readonly Func<string?, string, ISecretProtector> _protection;
    private readonly Func<Uri, bool> _openBrowser;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly DriveAccount _google;
    private readonly DriveAccount _microsoft;
    private readonly ArtifactStoreContribution[] _stores;

    /// <summary>Creates the plugin.</summary>
    public ArtifactDrivesPlugin()
        : this(static (kind, folder) => kind is null ? LocalSecretStore.ForThisMachine(folder) : LocalSecretStore.ForKind(kind, folder), OpenInBrowser, handler: null, time: null)
    {
    }

    // For the tests: the protection of a folder, the browser of the user, the provider and the clock.
    internal ArtifactDrivesPlugin(Func<string?, string, ISecretProtector> protection, Func<Uri, bool> openBrowser, HttpMessageHandler? handler, TimeProvider? time, DriveOAuthClient? google = null,
        string? googlePickerApiKey = null, DriveOAuthClient? microsoft = null)
    {
        ArgumentNullException.ThrowIfNull(protection);
        ArgumentNullException.ThrowIfNull(openBrowser);
        (_protection, _openBrowser, _time) = (Shared(protection), openBrowser, time ?? TimeProvider.System);
        // No request of a drive follows a redirection to another host with the token of the user, and none keeps a cookie:
        // who is signed in is said by the token of each request.
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromMinutes(10);
        var oauth = new DriveOAuth(_http, _openBrowser, _time);
        var googleClient = google ?? GoogleDriveArtifactStore.Client();
        _google = new DriveAccount(googleClient, oauth, StateFolder, "google-drive.bin", _protection, _time);
        var pickerKey = googlePickerApiKey ?? RegisteredClients.GooglePickerApiKey;
        var picker = RegisteredClients.IsPlaceholder(pickerKey) ? null : new GooglePicker(pickerKey, googleClient.ClientId, _openBrowser, _time);
        _microsoft = new DriveAccount(microsoft ?? Microsoft365ArtifactStore.Client(), oauth, StateFolder, "microsoft-365.bin", _protection, _time);
        _stores =
        [
            new()
            {
                Id = Microsoft365ArtifactStore.StoreId,
                DisplayName = "Microsoft 365",
                Description = "Artifacts kept in the OneDrive of the user, personal or of a work account, in the folder of CodeAlta there (Apps/CodeAlta).",
                Handler = new Microsoft365ArtifactStore(new DriveHttp(_http, _microsoft)),
            },
            new()
            {
                Id = GoogleDriveArtifactStore.StoreId,
                DisplayName = "Google Drive",
                Description = "Artifacts kept in the Google Drive of the user: the files CodeAlta put there, and the folders the user gave it in the Picker of Google.",
                Handler = new GoogleDriveArtifactStore(new DriveHttp(_http, _google), picker),
            },
        ];
    }

    /// <inheritdoc />
    public override IEnumerable<ArtifactStoreContribution> GetArtifactStores() => _stores;

    /// <inheritdoc />
    public override ValueTask DisposeAsync()
    {
        _google.Dispose();
        _microsoft.Dispose();
        _http.Dispose();
        return base.DisposeAsync();
    }

    // The folder of the sign-ins of the drives, for the user of this computer: asked for when a store first needs it.
    // (What a store is doing when the plugin ends is given up with the account, which is told so.)
    private string StateFolder() => Services.State.GetDirectory(PluginStateScope.User);

    // One protection of a kind for the folder of the two accounts: the key of a protection is made once, by whichever
    // account first needs it, and never twice at the same moment. (What this machine gives a new file is asked each
    // time, since a key store that was locked may be there now.)
    private static Func<string?, string, ISecretProtector> Shared(Func<string?, string, ISecretProtector> protection)
    {
        var made = new Dictionary<(string Kind, string Folder), ISecretProtector>();
        return (kind, folder) =>
        {
            lock (made)
            {
                if (kind is not null && made.TryGetValue((kind, folder), out var known)) return known;
                var protector = protection(kind, folder);
                return made.TryGetValue((protector.Kind, folder), out known) ? known : made[(protector.Kind, folder)] = protector;
            }
        };
    }

    private static bool OpenInBrowser(Uri address)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = address.AbsoluteUri, UseShellExecute = true });
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
