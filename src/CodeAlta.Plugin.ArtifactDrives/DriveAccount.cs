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

    /// <summary>
    /// Gets the id of the sign-in the refresh token came from, drawn when the user signed in. A token kept in memory is
    /// used only while the file holds the sign-in it was given for: another CodeAlta that signs the user out, or in
    /// again, ends it here too. Null in a file an older build wrote.
    /// </summary>
    public string? SignIn { get; set; }

    /// <summary>Gets the account, as the provider shows it.</summary>
    public string? Account { get; set; }

    /// <summary>
    /// Gets what the provider names the account by, which never changes for an account and is shown nowhere: who signs in
    /// again is the same account by it, whatever the account is called. Null when the provider told none.
    /// </summary>
    public string? Subject { get; set; }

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

/// <summary>What the file of an account holds at one moment.</summary>
/// <param name="Unreadable">Why the sign-in kept on this computer cannot be read now; null when it can, or when there is none.</param>
/// <param name="SignedIn">Whether a user is signed in.</param>
/// <param name="Account">The account that is signed in, as the provider shows it; null for none.</param>
/// <param name="Locations">The places of the drive that user connected.</param>
/// <param name="Key">What names the sign-in for whoever is outside this plugin, and shows nothing of it; null when nobody is signed in.</param>
internal sealed record DriveLook(string? Unreadable, bool SignedIn, string? Account, IReadOnlyList<ArtifactStoreLocation> Locations, string? Key);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DriveState))]
[JsonSerializable(typeof(DriveStateFile))]
internal sealed partial class DriveStateJsonContext : JsonSerializerContext;

/// <summary>
/// The account of the user at one drive, on this computer: the state kept for it in a file the secret store of the
/// machine protects (the Keychain, DPAPI, libsecret, else a key only the user reads), and the access token of the
/// moment, which is kept in memory alone. The file is shared by every CodeAlta of the user and says who is signed in:
/// it is read before a token is given, a token kept in memory is one of the sign-in the file holds or is not used,
/// and the file is changed under a lock, from what it holds then and only when it still holds what the change was
/// made for. A file that cannot be read now (the key store is locked, or the file was protected another way) is
/// neither "nobody signed in" nor written over: it is said, tried again a moment later, and only a sign-out removes it.
/// </summary>
internal sealed class DriveAccount : IDisposable
{
    /// <summary>How long the user has to sign in.</summary>
    public static readonly TimeSpan SignInTime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a file that could not be opened is not opened again: what lists the stores asks the key store of the
    /// system once, and a key store the user unlocked is found by the next request.
    /// </summary>
    public static readonly TimeSpan UnreadableFor = TimeSpan.FromSeconds(5);

    // A token that ends within this time is not used for a request that may last.
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    // How many times a token is looked for when the file changed under the request: another CodeAlta asked for one, or
    // the user signed in or out.
    private const int Attempts = 3;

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
    // The bytes of the file that were opened last, and what they gave.
    private (byte[] Content, DriveState State, string? Unreadable, DateTimeOffset At)? _read;
    // The token of the moment, with the sign-in it was given for.
    private (DriveTokens Tokens, string SignIn)? _tokens;
    // The id this CodeAlta gave a state an older build wrote, with what named that state before (see Continues).
    private (string Older, string SignIn)? _upgraded;
    // The sign-outs of this process: a sign-in in the browser that one of them crossed gives nothing.
    private int _signOuts;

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

    /// <summary>
    /// Gets what names the sign-in the file holds now, empty when nobody is signed in: what a store keeps of a drive
    /// for one sign-in is asked again for another, whatever the two accounts are called.
    /// </summary>
    public string SignIn => IdOf(Read().State);

    /// <summary>
    /// Gets what names the sign-in the file holds now when it is one a request will not change: null when nobody is
    /// signed in, and for a file an older build wrote, whose sign-in gets its id from its first request.
    /// </summary>
    public string? SettledSignIn => Read().State is { SignIn.Length: > 0, RefreshToken.Length: > 0 } state ? IdOf(state) : null;

    /// <summary>Gets the places of the drive the user connected.</summary>
    public IReadOnlyList<ArtifactStoreLocation> Locations => LocationsOf(null);

    /// <summary>
    /// Says what the file holds now, read once: whether it can be read, whether somebody is signed in, as whom, and the
    /// places they connected. What a store tells of itself is of one sign-in, never the name of one and the places of another.
    /// </summary>
    /// <returns>What the file holds.</returns>
    public DriveLook Look()
    {
        var (state, unreadable) = Read();
        return new(unreadable, state.RefreshToken is { Length: > 0 }, state.Account, PlacesOf(state), state.RefreshToken is { Length: > 0 } ? KeyOf(IdOf(state)) : null);
    }

    /// <summary>
    /// Says whether a sign-in is the one a key names (<see cref="DriveLook.Key"/>): that very sign-in, or the one a state
    /// an older build wrote, which the key named, was given when it was first used.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="signIn">The sign-in (<see cref="SignIn"/>).</param>
    /// <returns>Whether the key names it.</returns>
    public bool Names(string key, string signIn)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (signIn is not { Length: > 0 }) return false;
        if (KeyOf(signIn) == key) return true;
        var state = Read().State;
        if (IdOf(state) != signIn || state.RefreshToken is not { Length: > 0 } kept) return false;
        lock (_sync) return KeyOf("r:" + kept) == key || (_upgraded is (var older, var now) && now == signIn && KeyOf(older) == key);
    }

    // What names a sign-in for whoever is outside this plugin, while this CodeAlta runs: made with a key that is drawn
    // when it starts and kept nowhere, so that nothing of the sign-in (for a state an older build wrote, what refreshes
    // it) can be read back from it or tried against it, and so that it names nothing for another process.
    private string KeyOf(string signIn)
        => Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(_keyOfKeys, System.Text.Encoding.UTF8.GetBytes(signIn)))[..32];

    private readonly byte[] _keyOfKeys = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Says whether a sign-in is the one a state an older build wrote was given when it was first used: the file holds
    /// that sign-in, with what the older state kept. An operation that started on such a state goes on under its id,
    /// and under no other.
    /// </summary>
    /// <param name="older">What named the older state (<see cref="SignIn"/>).</param>
    /// <param name="signIn">The sign-in.</param>
    /// <returns>Whether the one became the other.</returns>
    public bool Continues(string older, string signIn)
    {
        var state = Read().State;
        if (IdOf(state) != signIn || state.RefreshToken is not { Length: > 0 } kept) return false;
        // (A provider that gives a new refresh token with each one it is asked replaced what the older state kept when
        // this CodeAlta gave that state its id: the step is the one this CodeAlta made.)
        lock (_sync) return "r:" + kept == older || _upgraded == (older, signIn);
    }

    /// <summary>Gives the places of the drive the user connected, for the sign-in an operation is made under.</summary>
    /// <param name="signIn">The sign-in the places are asked for (<see cref="SignIn"/>); null for whichever the file holds.</param>
    /// <returns>The places.</returns>
    /// <exception cref="IOException">The file holds another sign-in: its places are not those of the one asked for.</exception>
    public IReadOnlyList<ArtifactStoreLocation> LocationsOf(string? signIn)
    {
        var state = Read().State;
        if (signIn is not null && IdOf(state) != signIn) throw StateChanged(_client.Provider);
        return PlacesOf(state);
    }

    private static IReadOnlyList<ArtifactStoreLocation> PlacesOf(DriveState state)
        => [.. state.Locations.Where(static location => location is { Id.Length: > 0 }).Select(static location => new ArtifactStoreLocation(location.Id!, location.Name ?? location.Id!))];

    /// <summary>Gives a token for a request to the drive, signing the user in when nobody is and a person can answer.</summary>
    /// <param name="interactive">Whether the browser of the user may be opened to sign in.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The access token.</returns>
    /// <exception cref="UnauthorizedAccessException">Nobody is signed in and no person can answer, or the provider refused.</exception>
    /// <exception cref="IOException">The provider could not be reached, no browser could be opened, the sign-in kept on this computer cannot be read, or it kept changing while it was used.</exception>
    public async Task<string> GetAccessTokenAsync(bool interactive, CancellationToken cancellationToken)
        => (await GetTokenAsync(interactive, cancellationToken).ConfigureAwait(false)).Token;

    /// <summary>Gives a token as <see cref="GetAccessTokenAsync"/> does, with what names the sign-in it is of (<see cref="SignIn"/>).</summary>
    /// <param name="interactive">Whether the browser of the user may be opened to sign in.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>The access token, and the sign-in it was given for.</returns>
    /// <exception cref="UnauthorizedAccessException">Nobody is signed in and no person can answer, or the provider refused.</exception>
    /// <exception cref="IOException">The provider could not be reached, no browser could be opened, the sign-in kept on this computer cannot be read, or it kept changing while it was used.</exception>
    public async Task<(string Token, string SignIn)> GetTokenAsync(bool interactive, CancellationToken cancellationToken)
    {
        if (!IsRegistered) throw new UnauthorizedAccessException($"This build of CodeAlta is not registered at {_client.Provider}: its drive cannot be used.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        for (var attempt = 1; ; attempt++)
        {
            // Before a token that is kept is given: a caller that gave up, or an account that ended, gets none.
            token.ThrowIfCancellationRequested();
            var state = Readable();
            if (Valid(state) is { } current) return (current, IdOf(state));
            if (state.RefreshToken is { Length: > 0 })
            {
                await _refreshing.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    // The state as it is now that this caller has its turn: whoever waited before may have asked
                    // already, and the user may have signed out, or in again, meanwhile.
                    state = Readable();
                    if (Valid(state) is { } asked) return (asked, IdOf(state));
                    if (state.RefreshToken is { Length: > 0 } refresh)
                    {
                        var signOuts = Volatile.Read(ref _signOuts);
                        try
                        {
                            return await PublishAsync(await _oauth.RefreshAsync(_client, refresh, token).ConfigureAwait(false), state, fresh: false, signOuts).ConfigureAwait(false);
                        }
                        catch (DriveSignInExpiredException)
                        {
                            // The provider no longer takes what was sent. Another CodeAlta may have replaced it while
                            // it was asked (a provider that gives a new refresh token may end the one before): what
                            // the file holds now is tried. Else the user signs in again, below, when a person can answer.
                            if (attempt < Attempts && !SameSignIn(Readable(), state)) continue;
                            if (!interactive) throw;
                        }
                        catch (ArtifactStoreAccountChangedException) when (attempt < Attempts)
                        {
                            // Another CodeAlta changed the sign-in while the provider was asked: look again.
                            continue;
                        }
                    }
                }
                finally
                {
                    _refreshing.Release();
                }
            }

            if (!interactive) throw new UnauthorizedAccessException($"Nobody is signed in to {_client.Provider} on this computer: the user connects it first (`alta artifact store connect`).");
            await _signingIn.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Whoever waited before this caller may have signed in: the browser is not opened a second time.
                var now = Readable();
                if (Valid(now) is { } signed) return (signed, IdOf(now));
                if (attempt < Attempts && now.RefreshToken is { Length: > 0 } && !SameSignIn(now, state)) continue;
                var signOuts = Volatile.Read(ref _signOuts);
                return await PublishAsync(await _oauth.AuthorizeAsync(_client, SignInTime, token).ConfigureAwait(false), now, fresh: true, signOuts).ConfigureAwait(false);
            }
            finally
            {
                _signingIn.Release();
            }
        }
    }

    /// <summary>Forgets a token the drive refused: the next request asks for another. A token that was replaced meanwhile is left.</summary>
    /// <param name="accessToken">The token that was refused.</param>
    public void Invalidate(string accessToken)
    {
        lock (_sync)
        {
            if (_tokens?.Tokens.AccessToken == accessToken) _tokens = null;
        }
    }

    /// <summary>
    /// Records a place of the drive the user connected, for the sign-in it was chosen and looked at under. A place that
    /// is one already keeps its place.
    /// </summary>
    /// <param name="location">The place.</param>
    /// <param name="signIn">The sign-in the place was chosen under (<see cref="SignIn"/>).</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>A task that ends when the place is recorded.</returns>
    /// <exception cref="IOException">
    /// The file no longer holds that sign-in: the user signed out, or in as somebody else, here or in another CodeAlta.
    /// A place of the drive of one account is never recorded for another.
    /// </exception>
    public Task ConnectAsync(ArtifactStoreLocation location, string signIn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentException.ThrowIfNullOrEmpty(signIn);
        return ChangeAsync(state =>
        {
            if (state.RefreshToken is not { Length: > 0 } || IdOf(state) != signIn) throw StateChanged(_client.Provider);
            return state.Locations.Exists(existing => existing.Id == location.Id)
                ? state
                : state with { Locations = [.. state.Locations, new() { Id = location.Id, Name = location.DisplayName }] };
        }, cancellationToken);
    }

    /// <summary>Forgets a connected place. Nothing in the drive changes.</summary>
    /// <param name="locationId">The id of the place.</param>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>A task that ends when the place is forgotten.</returns>
    public Task DisconnectAsync(string locationId, CancellationToken cancellationToken)
        // (Where nothing is kept there is nothing to forget, and no folder is made for it.)
        => !File.Exists(StatePath()) ? Task.CompletedTask : ChangeAsync(state => state.Locations.Exists(existing => existing.Id == locationId)
            ? state with { Locations = [.. state.Locations.Where(existing => existing.Id != locationId)] }
            : state, cancellationToken);

    /// <summary>
    /// Signs the user out on this computer: the file of the state is removed, with the places, and a sign-in or a
    /// refresh that is under way gives nothing, in this CodeAlta and in the others of the user. Nothing in the drive changes.
    /// </summary>
    /// <param name="cancellationToken">A token to give up.</param>
    /// <returns>A task that ends when the user is signed out.</returns>
    /// <exception cref="IOException">The file could not be removed: the user is still signed in.</exception>
    public async Task SignOutAsync(CancellationToken cancellationToken)
    {
        var path = StatePath();
        if (!Directory.Exists(Path.GetDirectoryName(path)))
        {
            // Nothing is kept. A sign-in of this CodeAlta that is about to keep something finds the sign-out counted
            // and keeps nothing; one that kept it just before made the folder, which is looked at again.
            Forget();
            if (!Directory.Exists(Path.GetDirectoryName(path))) return;
        }

        await using var held = await LockAsync(path, cancellationToken).ConfigureAwait(false);
        // The file first: when it cannot be removed, the user is told, and is still signed in.
        File.Delete(path);
        // Under the lock of the file: what a sign-in of this CodeAlta writes after it finds the sign-out counted.
        Forget();

        void Forget()
        {
            lock (_sync)
            {
                _signOuts++;
                _tokens = null;
                _upgraded = null;
                _read = null;
                // What protects the next sign-in is chosen again: the key store of the system may be there now.
                _protector = null;
            }
        }
    }

    private DriveState Readable()
    {
        var (state, unreadable) = Read();
        return unreadable is null ? state : throw new IOException(unreadable);
    }

    // The token of the moment, when it is one of the sign-in the file holds and lasts long enough for a request.
    private string? Valid(DriveState state)
    {
        if (state.RefreshToken is not { Length: > 0 }) return null;
        lock (_sync) return _tokens is { } kept && kept.SignIn == IdOf(state) && kept.Tokens.ExpiresAt - _time.GetUtcNow() > Margin ? kept.Tokens.AccessToken : null;
    }

    // What names a sign-in: the id drawn for it, or, for a file an older build wrote without one, what it kept.
    private static string IdOf(DriveState state)
        => state.SignIn is { Length: > 0 } id ? "s:" + id : state.RefreshToken is { Length: > 0 } kept ? "r:" + kept : string.Empty;

    private static bool SameSignIn(DriveState left, DriveState right)
        => string.Equals(left.RefreshToken ?? string.Empty, right.RefreshToken ?? string.Empty, StringComparison.Ordinal) && IdOf(left) == IdOf(right);

    // Keeps what a sign-in or a refresh gave, when the file still holds what it was asked for and the provider gave what CodeAlta asked for.
    private async Task<(string Token, string SignIn)> PublishAsync(DriveTokens tokens, DriveState basis, bool fresh, int signOuts)
    {
        // A user who leaves a permission out is not signed in to what CodeAlta needs it for. (At Google the page that
        // asks shows each permission beside the sign-in as a box to tick, which is not ticked when the page opens.)
        // (A provider names a permission by its short name, or by the address of that name.)
        if (tokens.Scope is { } granted && _client.RequiredScopes.FirstOrDefault(required => !granted.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(given => given.Equals(required, StringComparison.OrdinalIgnoreCase) || given.EndsWith("/" + required, StringComparison.OrdinalIgnoreCase))) is { } missing)
            throw new UnauthorizedAccessException($"{_client.Provider} did not give CodeAlta the permission it needs for the files ({missing}): sign in again and, on the page of {_client.Provider}, allow it. Where that page lists it with a box, tick the box.");
        // A sign-in is kept by what gets the next token: without it, the user would be asked again in an hour.
        if (fresh && tokens.RefreshToken is not { Length: > 0 }) throw new UnauthorizedAccessException($"{_client.Provider} gave no way to stay signed in: sign in again.");
        var account = DriveOAuth.AccountOf(tokens.IdToken);
        var subject = DriveOAuth.SubjectOf(tokens.IdToken);
        var written = basis;
        await ChangeAsync(state =>
        {
            // The file is the one this was asked for, or nothing is kept: a user who signed out, here or in another
            // CodeAlta, is not signed in again by an answer that was on its way, and a refresh token another
            // CodeAlta replaced is not put back.
            if (Volatile.Read(ref _signOuts) != signOuts || !SameSignIn(state, basis)) throw StateChanged(_client.Provider);
            // A provider that gives no new refresh token keeps the one it has. What a refresh gives is for the account
            // that was signed in, whatever it is called now: its places stay. Who signs in anew keeps the places of the
            // sign-in before only as the same account, told by what the provider names an account by for good: never
            // by the name it shows, which two accounts may share and one may change. Another account, one the provider
            // tells nothing of, a file an older build wrote without that name, and a file that held no sign-in have
            // none of them.
            var known = state.RefreshToken is { Length: > 0 } && state.Subject is { Length: > 0 } before && string.Equals(before, subject, StringComparison.Ordinal);
            var same = !fresh || known;
            var refresh = tokens.RefreshToken is { Length: > 0 } ? tokens.RefreshToken : state.RefreshToken;
            var name = fresh ? account : account ?? state.Account;
            var who = fresh ? subject : subject ?? state.Subject;
            if (!fresh && state.SignIn is { Length: > 0 } && refresh == state.RefreshToken && name == state.Account && who == state.Subject) return written = state;
            return written = state with
            {
                RefreshToken = refresh,
                // A sign-in has an id of its own; a state an older build wrote gets one the first time it is used.
                SignIn = fresh || state.SignIn is not { Length: > 0 } ? Guid.NewGuid().ToString("N") : state.SignIn,
                Account = name,
                Subject = who,
                Locations = same ? state.Locations : [],
            };
            // Not given up: what the provider gave may be a refresh token that took the place of the one before, and is kept nowhere else.
        }, CancellationToken.None).ConfigureAwait(false);
        lock (_sync)
        {
            if (_signOuts != signOuts) throw StateChanged(_client.Provider);
            _tokens = (tokens, IdOf(written));
            // A state an older build wrote got its id here: what named it, and what names it now.
            _upgraded = !fresh && IdOf(basis) is { Length: > 0 } before && before != IdOf(written) ? (before, IdOf(written)) : fresh ? null : _upgraded;
        }

        return (tokens.AccessToken, IdOf(written));
    }

    private string StatePath()
    {
        lock (_sync) return _path ??= Path.Combine(Path.GetFullPath(_folder()), _file);
    }

    // The state as the file has it now. The file is small: its bytes are read each time, and opened only when they are
    // not the bytes that were opened last (a date and a length would miss a file replaced within the same moment).
    private (DriveState State, string? Unreadable) Read()
    {
        var path = StatePath();
        byte[]? content;
        try
        {
            content = SafeFile.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (new(), $"The sign-in to {_client.Provider} kept on this computer cannot be read now: {exception.Message}");
        }

        var now = _time.GetUtcNow();
        lock (_sync)
        {
            if (content is null)
            {
                _read = null;
                return (new(), null);
            }

            // What could not be opened is opened again after a moment: the key store of the system may be unlocked by then.
            if (_read is { } read && read.Content.AsSpan().SequenceEqual(content) && (read.Unreadable is null || (now - read.At).Duration() < UnreadableFor)) return (read.State, read.Unreadable);
        }

        var (state, unreadable, _) = Open(content, Path.GetDirectoryName(path)!);
        lock (_sync) _read = (content, state, unreadable, now);
        return (state, unreadable);
    }

    // Opens the file with the protection it says it was written with. What cannot be opened is told apart from what is not there.
    private (DriveState State, string? Unreadable, string? Kind) Open(byte[] content, string folder)
    {
        var how = $"sign out (`alta artifact store signout`) and connect {_client.Provider} again";
        string? kind = null;
        try
        {
            if (JsonSerializer.Deserialize(content, DriveStateJsonContext.Default.DriveStateFile) is not { SchemaVersion: 1, Protection: { Length: > 0 } written, State: { Length: > 0 } text })
                return (new(), $"The sign-in to {_client.Provider} kept on this computer is not one this CodeAlta reads: update CodeAlta, or {how}.", null);
            kind = written;
            var protector = ProtectorOf(kind, folder);
            var state = JsonSerializer.Deserialize(protector.Unprotect(Convert.FromBase64String(text)), DriveStateJsonContext.Default.DriveState) ?? new();
            return (state, null, kind);
        }
        catch (SecretStoreUnavailableException exception)
        {
            return (new(), $"The sign-in to {_client.Provider} kept on this computer cannot be read now: {exception.Message} Unlock the key store of the system, or {how}.", kind);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return (new(), $"The sign-in to {_client.Provider} kept on this computer is damaged: {how}.", kind);
        }
    }

    // What protects the file: the protection it was written with, made once for a sign-in.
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
        // A folder that the user alone opens, also when it was there.
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await using var held = await LockAsync(path, cancellationToken).ConfigureAwait(false);
        var content = SafeFile.ReadAllBytes(path);
        var (state, unreadable, kind) = content is null ? (new DriveState(), null, null) : Open(content, folder);
        // What cannot be read is not written over: it may be the sign-in of the user, behind a key store that is locked.
        if (unreadable is not null) throw new IOException(unreadable);
        var changed = change(state);
        if (ReferenceEquals(changed, state)) return;
        try
        {
            var protector = ProtectorOf(kind, folder);
            var file = new DriveStateFile { Protection = protector.Kind, State = Convert.ToBase64String(protector.Protect(JsonSerializer.SerializeToUtf8Bytes(changed, DriveStateJsonContext.Default.DriveState))) };
            await WritePrivateAsync(path, JsonSerializer.SerializeToUtf8Bytes(file, DriveStateJsonContext.Default.DriveStateFile), cancellationToken).ConfigureAwait(false);
        }
        catch (SecretStoreUnavailableException exception)
        {
            throw new IOException($"The sign-in to {_client.Provider} cannot be kept: {exception.Message} Unlock the key store of the system and connect the store again.", exception);
        }

        lock (_sync) _read = null;
    }

    // The lock of the file of the state, which another CodeAlta of the user may hold for a moment.
    private async ValueTask<FileStream> LockAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await LockFile.AcquireAsync(path + ".lock", LockTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new IOException($"Another CodeAlta is changing the sign-in to {_client.Provider} kept on this computer: try again.", exception);
        }
    }

    // Writes the file beside its place, as a file the user alone opens from its first byte, then moves it over the one before.
    private static async Task WritePrivateAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        var staged = StagedFileReplacement.StagedPathOf(path);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(staged, options))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await StagedFileReplacement.MoveOverAsync(staged, path).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(staged);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // What is left beside the file holds nothing the file does not, and is the user's alone.
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // What waits for the user, or for the provider, ends; the locks are left to who still holds them.
        _lifetime.Cancel();
    }

    // The file of the state is not the one a refresh or a sign-in was made for.
    // The file holds another sign-in than the one that was used: what the store was doing is not done under it.
    private static ArtifactStoreAccountChangedException StateChanged(string provider) => new($"The sign-in to {provider} kept on this computer changed while it was used: try again.");
}
