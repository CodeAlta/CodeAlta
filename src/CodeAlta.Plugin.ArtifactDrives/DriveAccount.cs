using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>What CodeAlta keeps of the account of a drive: what gets the next token, who it is, and the places the user connected.</summary>
internal sealed record DriveState
{
    /// <summary>Gets the refresh token; null when nobody is signed in.</summary>
    public string? RefreshToken { get; set; }

    /// <summary>Gets the account, as the provider shows it.</summary>
    public string? Account { get; set; }

    /// <summary>Gets the places of the drive the user connected.</summary>
    public List<DriveLocation> Locations { get; set; } = [];

    /// <summary>Gets what a newer CodeAlta wrote, kept when the state is written again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>A place of a drive the user connected.</summary>
internal sealed record DriveLocation
{
    /// <summary>Gets the id of the place, as the drive names it.</summary>
    public string? Id { get; set; }

    /// <summary>Gets its name, as the user knows it.</summary>
    public string? Name { get; set; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DriveState))]
internal sealed partial class DriveStateJsonContext : JsonSerializerContext;

/// <summary>
/// The account of the user at one drive, on this computer: the state kept for it in a file the secret store of the
/// machine protects (the Keychain, DPAPI, libsecret, else a key only the user reads), and the access token of the
/// moment, which is kept in memory alone. One request at a time signs in or refreshes; the others wait for its answer.
/// </summary>
internal sealed class DriveAccount : IDisposable
{
    /// <summary>How long the user has to sign in.</summary>
    public static readonly TimeSpan SignInTime = TimeSpan.FromMinutes(5);

    // A token that ends within this time is not used for a request that may last.
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(2);

    private readonly DriveOAuthClient _client;
    private readonly DriveOAuth _oauth;
    private readonly Func<string> _folder;
    private readonly string _file;
    private readonly Func<string, ISecretProtector> _protection;
    private readonly TimeProvider _time;
    private (string Path, ISecretProtector Protector)? _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DriveState? _state;
    private DriveTokens? _tokens;

    /// <summary>Creates the account.</summary>
    /// <param name="client">The client of CodeAlta at the provider.</param>
    /// <param name="oauth">The sign-in.</param>
    /// <param name="folder">Gives the folder of the state, asked for when the state is first read.</param>
    /// <param name="file">The name of the file of the state in that folder.</param>
    /// <param name="protection">Makes what protects the files of a folder.</param>
    /// <param name="time">The clock; the one of the system by default.</param>
    public DriveAccount(DriveOAuthClient client, DriveOAuth oauth, Func<string> folder, string file, Func<string, ISecretProtector> protection, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(oauth);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentException.ThrowIfNullOrEmpty(file);
        ArgumentNullException.ThrowIfNull(protection);
        (_client, _oauth, _folder, _file, _protection, _time) = (client, oauth, folder, file, protection, time ?? TimeProvider.System);
    }

    // The file of the state and what protects it, found out when the state is first needed: a host gives a plugin its folder once it runs.
    private (string Path, ISecretProtector Protector) Store()
    {
        if (_store is { } store) return store;
        var folder = Path.GetFullPath(_folder());
        return (_store = (Path.Combine(folder, _file), _protection(folder))).Value;
    }

    /// <summary>Gets the client of CodeAlta at the provider.</summary>
    public DriveOAuthClient Client => _client;

    /// <summary>Gets whether this build of CodeAlta has a client at the provider: one without it cannot sign anybody in.</summary>
    public bool IsRegistered => !CodeAlta.SignInClients.RegisteredClients.IsPlaceholder(_client.ClientId);

    /// <summary>Gets whether a user is signed in on this computer.</summary>
    public bool IsSignedIn => State().RefreshToken is { Length: > 0 };

    /// <summary>Gets the account that is signed in, as the provider shows it; null for none.</summary>
    public string? Account => State().Account;

    /// <summary>Gets the places of the drive the user connected.</summary>
    public IReadOnlyList<ArtifactStoreLocation> Locations => [.. State().Locations.Where(static location => location is { Id.Length: > 0 }).Select(static location => new ArtifactStoreLocation(location.Id!, location.Name ?? location.Id!))];

    /// <summary>Gives a token for a request to the drive, signing the user in when nobody is and a person can answer.</summary>
    /// <param name="interactive">Whether the browser of the user may be opened to sign in.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The access token.</returns>
    /// <exception cref="UnauthorizedAccessException">Nobody is signed in and no person can answer, or the provider refused.</exception>
    /// <exception cref="IOException">The provider could not be reached, or no browser could be opened.</exception>
    public async Task<string> GetAccessTokenAsync(bool interactive, CancellationToken cancellationToken)
    {
        if (!IsRegistered) throw new UnauthorizedAccessException($"This build of CodeAlta is not registered at {_client.Provider}: its drive cannot be used.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_tokens is { } current && current.ExpiresAt - _time.GetUtcNow() > Margin) return current.AccessToken;
            var state = State();
            DriveTokens tokens;
            if (state.RefreshToken is { Length: > 0 } refresh)
            {
                try
                {
                    tokens = await _oauth.RefreshAsync(_client, refresh, cancellationToken).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException) when (interactive)
                {
                    // The provider took the sign-in back: the user signs in again.
                    tokens = await _oauth.AuthorizeAsync(_client, SignInTime, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (interactive)
            {
                tokens = await _oauth.AuthorizeAsync(_client, SignInTime, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                throw new UnauthorizedAccessException($"Nobody is signed in to {_client.Provider} on this computer: the user connects it first (`alta artifact store connect`).");
            }

            // A provider that gives no new refresh token keeps the one it has.
            if (tokens.RefreshToken is { Length: > 0 } renewed && renewed != state.RefreshToken || DriveOAuth.AccountOf(tokens.IdToken) is { } account && account != state.Account)
            {
                Save(state with { RefreshToken = tokens.RefreshToken is { Length: > 0 } ? tokens.RefreshToken : state.RefreshToken, Account = DriveOAuth.AccountOf(tokens.IdToken) ?? state.Account });
            }

            _tokens = tokens;
            return tokens.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets the token of the moment: the drive refused it, and the next request asks for another.</summary>
    public void Invalidate() => _tokens = null;

    /// <summary>Records a place of the drive the user connected. A place that is one already keeps its place.</summary>
    /// <param name="location">The place.</param>
    public void Connect(ArtifactStoreLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        var state = State();
        if (state.Locations.Exists(existing => existing.Id == location.Id)) return;
        Save(state with { Locations = [.. state.Locations, new() { Id = location.Id, Name = location.DisplayName }] });
    }

    /// <summary>Forgets a connected place. Nothing in the drive changes.</summary>
    /// <param name="locationId">The id of the place.</param>
    public void Disconnect(string locationId)
    {
        var state = State();
        Save(state with { Locations = [.. state.Locations.Where(existing => existing.Id != locationId)] });
    }

    /// <summary>Signs the user out on this computer: the state is removed, with the places. Nothing in the drive changes.</summary>
    public void SignOut()
    {
        _tokens = null;
        _state = new();
        try
        {
            File.Delete(Store().Path);
        }
        catch (DirectoryNotFoundException)
        {
            // There was no state.
        }
    }

    // The state as the file has it, read once. A file that is not a state holds no sign-in. One that cannot be opened
    // now (the key store of the system is locked) holds none for now, and is read again the next time.
    private DriveState State()
    {
        if (_state is { } state) return state;
        try
        {
            var (path, protector) = Store();
            return _state = SafeFile.ReadAllBytes(path) is { } content ? JsonSerializer.Deserialize(protector.Unprotect(content), DriveStateJsonContext.Default.DriveState) ?? new() : new();
        }
        catch (JsonException)
        {
            return _state = new();
        }
        catch (Exception exception) when (exception is SecretStoreUnavailableException or IOException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    private void Save(DriveState state)
    {
        var (path, protector) = Store();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SafeFile.WriteAllBytes(path, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(state, DriveStateJsonContext.Default.DriveState)));
        }
        catch (SecretStoreUnavailableException exception)
        {
            throw new IOException($"The sign-in to {_client.Provider} cannot be kept: the key store of the system cannot be used now. Unlock it and connect the store again.", exception);
        }

        _state = state;
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();
}
