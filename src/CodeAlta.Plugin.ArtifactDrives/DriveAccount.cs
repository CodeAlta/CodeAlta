using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.SignInClients;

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

/// <summary>The file of the state of an account: what protected the state, and the state as that protection wrote it.</summary>
internal sealed record DriveStateFile
{
    /// <summary>Gets the version of the file.</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Gets the protection the state was written with (<see cref="ISecretProtector.Kind"/>): the file is opened with it, whatever this machine would choose now.</summary>
    public string? Protection { get; set; }

    /// <summary>Gets the protected state, in base 64.</summary>
    public string? State { get; set; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DriveState))]
[JsonSerializable(typeof(DriveStateFile))]
internal sealed partial class DriveStateJsonContext : JsonSerializerContext;

/// <summary>
/// The account of the user at one drive, on this computer: the state kept for it in a file the secret store of the
/// machine protects (the Keychain, DPAPI, libsecret, else a key only the user reads), and the access token of the
/// moment, which is kept in memory alone. The file is shared by every CodeAlta of the user: it is read again when it
/// changed, and changed under a lock, from what it holds then. A file that cannot be read now (the key store is
/// locked, or the file was protected another way) is neither "nobody signed in" nor written over: it is said, and
/// only a sign-out removes it.
/// </summary>
internal sealed class DriveAccount : IDisposable
{
    /// <summary>How long the user has to sign in.</summary>
    public static readonly TimeSpan SignInTime = TimeSpan.FromMinutes(5);

    // A token that ends within this time is not used for a request that may last.
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly DriveOAuthClient _client;
    private readonly DriveOAuth _oauth;
    private readonly Func<string> _folder;
    private readonly string _file;
    private readonly Func<string?, string, ISecretProtector> _protection;
    private readonly TimeProvider _time;
    private readonly Lock _sync = new();
    // One refresh at a time, and one sign-in in the browser at a time: a caller that cannot ask the user waits for neither sign-in.
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private readonly SemaphoreSlim _signingIn = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private string? _path;
    private ISecretProtector? _protector;
    private (long Length, DateTime Written, DriveState State, string? Unreadable)? _read;
    private DriveTokens? _tokens;
    private int _generation;

    /// <summary>Creates the account.</summary>
    /// <param name="client">The client of CodeAlta at the provider.</param>
    /// <param name="oauth">The sign-in.</param>
    /// <param name="folder">Gives the folder of the state, asked for when the state is first read: a host gives a plugin its folder once it runs.</param>
    /// <param name="file">The name of the file of the state in that folder.</param>
    /// <param name="protection">Makes what protects the files of a folder: the protection a file says it was written with, or, for no kind, the one this machine gives a new file.</param>
    /// <param name="time">The clock; the one of the system by default.</param>
    public DriveAccount(DriveOAuthClient client, DriveOAuth oauth, Func<string> folder, string file, Func<string?, string, ISecretProtector> protection, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(oauth);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentException.ThrowIfNullOrEmpty(file);
        ArgumentNullException.ThrowIfNull(protection);
        (_client, _oauth, _folder, _file, _protection, _time) = (client, oauth, folder, file, protection, time ?? TimeProvider.System);
    }

    /// <summary>Gets the client of CodeAlta at the provider.</summary>
    public DriveOAuthClient Client => _client;

    /// <summary>Gets whether this build of CodeAlta has a client at the provider: one without it cannot sign anybody in.</summary>
    public bool IsRegistered => !RegisteredClients.IsPlaceholder(_client.ClientId);

    /// <summary>Gets whether a user is signed in on this computer.</summary>
    public bool IsSignedIn => Read().State.RefreshToken is { Length: > 0 };

    /// <summary>Gets why the sign-in kept on this computer cannot be read now, in a sentence a person can act on; null when it can, or when there is none.</summary>
    public string? Unreadable => Read().Unreadable;

    /// <summary>Gets the account that is signed in, as the provider shows it; null for none.</summary>
    public string? Account => Read().State.Account;

    /// <summary>Gets the places of the drive the user connected.</summary>
    public IReadOnlyList<ArtifactStoreLocation> Locations
        => [.. Read().State.Locations.Where(static location => location is { Id.Length: > 0 }).Select(static location => new ArtifactStoreLocation(location.Id!, location.Name ?? location.Id!))];

    /// <summary>Gives a token for a request to the drive, signing the user in when nobody is and a person can answer.</summary>
    /// <param name="interactive">Whether the browser of the user may be opened to sign in.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The access token.</returns>
    /// <exception cref="UnauthorizedAccessException">Nobody is signed in and no person can answer, or the provider refused.</exception>
    /// <exception cref="IOException">The provider could not be reached, no browser could be opened, or the sign-in kept on this computer cannot be read.</exception>
    public async Task<string> GetAccessTokenAsync(bool interactive, CancellationToken cancellationToken)
    {
        if (!IsRegistered) throw new UnauthorizedAccessException($"This build of CodeAlta is not registered at {_client.Provider}: its drive cannot be used.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        if (Valid() is { } current) return current;
        var (state, unreadable) = Read();
        if (unreadable is not null) throw new IOException(unreadable);
        if (state.RefreshToken is { Length: > 0 } refresh)
        {
            await _refreshing.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Whoever waited before this caller may have asked already.
                if (Valid() is { } asked) return asked;
                var generation = Volatile.Read(ref _generation);
                try
                {
                    return await PublishAsync(await _oauth.RefreshAsync(_client, refresh, token).ConfigureAwait(false), generation, fresh: false, token).ConfigureAwait(false);
                }
                catch (DriveSignInExpiredException) when (interactive)
                {
                    // The provider took the sign-in back: the user signs in again, below.
                }
            }
            finally
            {
                _refreshing.Release();
            }
        }
        else if (!interactive)
        {
            throw new UnauthorizedAccessException($"Nobody is signed in to {_client.Provider} on this computer: the user connects it first (`alta artifact store connect`).");
        }

        await _signingIn.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var generation = Volatile.Read(ref _generation);
            return await PublishAsync(await _oauth.AuthorizeAsync(_client, SignInTime, token).ConfigureAwait(false), generation, fresh: true, token).ConfigureAwait(false);
        }
        finally
        {
            _signingIn.Release();
        }
    }

    /// <summary>Forgets a token the drive refused: the next request asks for another. A token that was replaced meanwhile is left.</summary>
    /// <param name="accessToken">The token that was refused.</param>
    public void Invalidate(string accessToken)
    {
        lock (_sync)
        {
            if (_tokens?.AccessToken == accessToken) _tokens = null;
        }
    }

    /// <summary>Records a place of the drive the user connected. A place that is one already keeps its place.</summary>
    /// <param name="location">The place.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>A task that ends when the place is recorded.</returns>
    public Task ConnectAsync(ArtifactStoreLocation location, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(location);
        return ChangeAsync(state => state.Locations.Exists(existing => existing.Id == location.Id)
            ? state
            : state with { Locations = [.. state.Locations, new() { Id = location.Id, Name = location.DisplayName }] }, cancellationToken);
    }

    /// <summary>Forgets a connected place. Nothing in the drive changes.</summary>
    /// <param name="locationId">The id of the place.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>A task that ends when the place is forgotten.</returns>
    public Task DisconnectAsync(string locationId, CancellationToken cancellationToken)
        => ChangeAsync(state => state with { Locations = [.. state.Locations.Where(existing => existing.Id != locationId)] }, cancellationToken);

    /// <summary>
    /// Signs the user out on this computer: the file of the state is removed, with the places, and a sign-in or a
    /// refresh that is under way gives nothing. Nothing in the drive changes.
    /// </summary>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>A task that ends when the user is signed out.</returns>
    /// <exception cref="IOException">The file could not be removed: the user is still signed in.</exception>
    public async Task SignOutAsync(CancellationToken cancellationToken)
    {
        var path = StatePath();
        if (!Directory.Exists(Path.GetDirectoryName(path)))
        {
            Forget();
            return;
        }

        await using var held = await LockFile.AcquireAsync(path + ".lock", LockTimeout, cancellationToken).ConfigureAwait(false);
        // The file first: when it cannot be removed, the user is told, and is still signed in.
        File.Delete(path);
        Forget();

        void Forget()
        {
            lock (_sync)
            {
                _generation++;
                _tokens = null;
                _read = null;
            }
        }
    }

    // The token of the moment, when it lasts long enough for a request.
    private string? Valid()
    {
        lock (_sync) return _tokens is { } tokens && tokens.ExpiresAt - _time.GetUtcNow() > Margin ? tokens.AccessToken : null;
    }

    // Keeps what a sign-in or a refresh gave, when the user did not sign out meanwhile and the provider gave what CodeAlta asked for.
    private async Task<string> PublishAsync(DriveTokens tokens, int generation, bool fresh, CancellationToken cancellationToken)
    {
        // A user who leaves a permission out is not signed in to what CodeAlta needs it for.
        // (A provider names a permission by its short name, or by the address of that name.)
        if (tokens.Scope is { } granted && _client.RequiredScopes.FirstOrDefault(required => !granted.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(given => given.Equals(required, StringComparison.OrdinalIgnoreCase) || given.EndsWith("/" + required, StringComparison.OrdinalIgnoreCase))) is { } missing)
            throw new UnauthorizedAccessException($"{_client.Provider} did not give CodeAlta the permission it needs for the files ({missing}): sign in again and leave it on.");
        // A sign-in is kept by what gets the next token: without it, the user would be asked again in an hour.
        if (fresh && tokens.RefreshToken is not { Length: > 0 }) throw new UnauthorizedAccessException($"{_client.Provider} gave no way to stay signed in: sign in again.");
        var account = DriveOAuth.AccountOf(tokens.IdToken);
        await ChangeAsync(state =>
        {
            if (Volatile.Read(ref _generation) != generation) throw new UnauthorizedAccessException($"The user signed out of {_client.Provider} meanwhile.");
            // A provider that gives no new refresh token keeps the one it has. Another account has none of the places of the one before.
            var same = state.Account is null || account is null || string.Equals(state.Account, account, StringComparison.OrdinalIgnoreCase);
            return state with
            {
                RefreshToken = tokens.RefreshToken is { Length: > 0 } ? tokens.RefreshToken : state.RefreshToken,
                Account = account ?? state.Account,
                Locations = same ? state.Locations : [],
            };
        }, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            if (_generation != generation) throw new UnauthorizedAccessException($"The user signed out of {_client.Provider} meanwhile.");
            _tokens = tokens;
        }

        return tokens.AccessToken;
    }

    private string StatePath()
    {
        lock (_sync) return _path ??= Path.Combine(Path.GetFullPath(_folder()), _file);
    }

    // The state as the file has it now: read again when the file changed, by whoever of this user changed it.
    private (DriveState State, string? Unreadable) Read()
    {
        var path = StatePath();
        var file = new FileInfo(path);
        var (length, written) = file.Exists ? (file.Length, file.LastWriteTimeUtc) : (-1, default);
        lock (_sync)
        {
            if (_read is { } read && read.Length == length && read.Written == written) return (read.State, read.Unreadable);
        }

        var (state, unreadable) = length < 0 ? (new DriveState(), null) : Open(path);
        lock (_sync) _read = (length, written, state, unreadable);
        return (state, unreadable);
    }

    // Opens the file with the protection it says it was written with. What cannot be opened is told apart from what is not there.
    private (DriveState State, string? Unreadable) Open(string path)
    {
        var how = $"sign out (`alta artifact store signout`) and connect {_client.Provider} again";
        try
        {
            if (SafeFile.ReadAllBytes(path) is not { } content) return (new(), null);
            if (JsonSerializer.Deserialize(content, DriveStateJsonContext.Default.DriveStateFile) is not { SchemaVersion: 1, Protection: { Length: > 0 } kind, State: { Length: > 0 } text })
                return (new(), $"The sign-in to {_client.Provider} kept on this computer is not one this CodeAlta reads: update CodeAlta, or {how}.");
            var protector = ProtectorOf(kind, Path.GetDirectoryName(path)!);
            var state = JsonSerializer.Deserialize(protector.Unprotect(Convert.FromBase64String(text)), DriveStateJsonContext.Default.DriveState) ?? new();
            return (state, null);
        }
        catch (SecretStoreUnavailableException exception)
        {
            return (new(), $"The sign-in to {_client.Provider} kept on this computer cannot be read now: {exception.Message} Unlock the key store of the system, or {how}.");
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return (new(), $"The sign-in to {_client.Provider} kept on this computer is damaged: {how}.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (new(), $"The sign-in to {_client.Provider} kept on this computer cannot be read now: {exception.Message}");
        }
    }

    // What protects the file: the protection it was written with, made once.
    private ISecretProtector ProtectorOf(string? kind, string folder)
    {
        lock (_sync)
        {
            if (_protector is { } known && (kind is null || known.Kind == kind)) return known;
        }

        var protector = _protection(kind, folder);
        if (kind is not null && protector.Kind != kind)
            throw new SecretStoreUnavailableException($"It was protected by another protection of this system ({kind}), which cannot be used now.");
        lock (_sync) _protector = protector;
        return protector;
    }

    // Changes the state from what the file holds now, under the lock of the file: two CodeAlta of the user lose nothing of each other.
    private async Task ChangeAsync(Func<DriveState, DriveState> change, CancellationToken cancellationToken)
    {
        var path = StatePath();
        var folder = Path.GetDirectoryName(path)!;
        // A folder, and a file, that the user alone opens.
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var held = await LockFile.AcquireAsync(path + ".lock", LockTimeout, cancellationToken).ConfigureAwait(false);
        var existed = File.Exists(path);
        var (state, unreadable) = existed ? Open(path) : (new DriveState(), null);
        // What cannot be read is not written over: it may be the sign-in of the user, behind a key store that is locked.
        if (unreadable is not null) throw new IOException(unreadable);
        var changed = change(state);
        if (ReferenceEquals(changed, state)) return;
        try
        {
            var protector = ProtectorOf(existed ? ReadKind(path) : null, folder);
            var file = new DriveStateFile { Protection = protector.Kind, State = Convert.ToBase64String(protector.Protect(JsonSerializer.SerializeToUtf8Bytes(changed, DriveStateJsonContext.Default.DriveState))) };
            await SafeFile.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(file, DriveStateJsonContext.Default.DriveStateFile), cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (SecretStoreUnavailableException exception)
        {
            throw new IOException($"The sign-in to {_client.Provider} cannot be kept: {exception.Message} Unlock the key store of the system and connect the store again.", exception);
        }

        lock (_sync) _read = null;
    }

    private static string? ReadKind(string path)
        => SafeFile.ReadAllBytes(path) is { } content ? JsonSerializer.Deserialize(content, DriveStateJsonContext.Default.DriveStateFile)?.Protection : null;

    /// <inheritdoc />
    public void Dispose()
    {
        // What waits for the user, or for the provider, ends; the locks are left to who still holds them.
        _lifetime.Cancel();
    }
}
