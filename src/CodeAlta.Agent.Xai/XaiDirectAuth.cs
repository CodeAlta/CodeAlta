using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Agent.Runtime;
using CodeAlta.Core.IO;
using XenoAtom.Logging;

namespace CodeAlta.Agent.Xai;

internal sealed class XaiDirectAuthManager
{
    private static readonly Logger Logger = LogManager.GetLogger("CodeAlta.Agent.Xai");
    private readonly XaiProviderOptions _provider;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly XaiDirectCredentialStore _credentialStore;
    private readonly XaiOAuthClient _oauthClient;
    private XaiDirectCredential? _credential;
    private bool _forceRefresh;

    public XaiDirectAuthManager(XaiProviderOptions provider, HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(httpClient);
        _provider = provider;
        _httpClient = httpClient;
        _credentialStore = new XaiDirectCredentialStore(provider.StateRootPath, provider.ProviderKey);
        _oauthClient = new XaiOAuthClient(httpClient);
    }

    public async ValueTask<XaiDirectCredential> GetCredentialAsync(CancellationToken cancellationToken)
    {
        if (!_forceRefresh && _credential is { } current && !current.ShouldRefresh(_provider.Auth.TokenRefreshSkew))
        {
            return current;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_forceRefresh && _credential is { } refreshed && !refreshed.ShouldRefresh(_provider.Auth.TokenRefreshSkew))
            {
                return refreshed;
            }

            _credential = await ResolveCredentialCoreAsync(_forceRefresh, cancellationToken).ConfigureAwait(false);
            _forceRefresh = false;
            return _credential;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async ValueTask ForceRefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _credential = null;
            _forceRefresh = true;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async ValueTask<XaiDirectCredential> ResolveCredentialCoreAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var auth = _provider.Auth;
        return auth.AuthSource switch
        {
            XaiAuthSources.XaiBrowserOAuth or XaiAuthSources.XaiDeviceFlow
                => await LoadOrRefreshCachedCredentialAsync(forceRefresh, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unsupported xAI direct auth source '{auth.AuthSource}'."),
        };
    }

    private async ValueTask<XaiDirectCredential> LoadOrRefreshCachedCredentialAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var cache = await _credentialStore.ReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"xAI login is required before this provider can be used (provider={_provider.ProviderKey}).");
        var baseUri = _provider.BaseUri ?? XaiDefaults.DefaultApiBaseUri;
        var cached = cache.ToCredential(baseUri, _provider.Auth.TokenRefreshSkew);
        if (!forceRefresh && cached is not null)
        {
            return cached;
        }

        await using var refreshLock = await _credentialStore.AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        // Another process, or the login, may have refreshed the credential meanwhile: it is read again under the lock,
        // and a token other than the one this refresh was for is used as it is.
        var current = await _credentialStore.ReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"xAI login is required before this provider can be used (provider={_provider.ProviderKey}).");
        if (current.ToCredential(baseUri, _provider.Auth.TokenRefreshSkew) is { } currentCredential &&
            (!forceRefresh || !string.Equals(current.AccessToken, cache.AccessToken, StringComparison.Ordinal)))
        {
            return currentCredential;
        }

        cache = current;
        if (string.IsNullOrWhiteSpace(cache.RefreshToken))
        {
            throw new InvalidOperationException(
                $"xAI cached access token expired and no refresh token is available (provider={_provider.ProviderKey}). Re-run login.");
        }

        try
        {
            var refreshed = await _oauthClient.RefreshAsync(cache.RefreshToken, cancellationToken).ConfigureAwait(false);
            var newCache = new XaiDirectCredentialCache
            {
                AccessToken = refreshed.AccessToken,
                RefreshToken = refreshed.RefreshToken ?? cache.RefreshToken,
                ExpiresAtUnixSeconds = refreshed.ExpiresAtUnixSeconds,
                Scope = refreshed.Scope ?? cache.Scope,
            };
            await _credentialStore.WriteAsync(newCache, cancellationToken).ConfigureAwait(false);
            Logger.Info($"Refreshed xAI direct credential provider={_provider.ProviderKey}");
            return newCache.ToCredential(baseUri, _provider.Auth.TokenRefreshSkew)
                ?? new XaiDirectCredential(refreshed.AccessToken, null, baseUri, refreshed.RefreshToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            await _credentialStore.DeleteAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"xAI token refresh failed (provider={_provider.ProviderKey}); re-authentication is required.",
                ex);
        }
    }

}

internal sealed record XaiDirectCredential(string Token, DateTimeOffset? ExpiresAt, Uri BaseUri, string? RefreshToken)
{
    public bool ShouldRefresh(TimeSpan skew)
        => ExpiresAt is { } expiresAt && DateTimeOffset.UtcNow >= expiresAt.Subtract(skew);
}

internal sealed class XaiDirectCredentialStore
{
    private readonly string _path;

    public XaiDirectCredentialStore(string? stateRootPath, string providerKey)
    {
        var root = string.IsNullOrWhiteSpace(stateRootPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodeAlta")
            : stateRootPath.Trim();
        _path = Path.Combine(root, "auth", XaiDirectModelProviderRuntime.ProtocolFamily, SanitizeFileName(providerKey) + ".json");
    }

    public async ValueTask<XaiDirectCredentialCache?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            // A refresh may replace the file while it is read: the read finds the previous credential or the new one,
            // never none, and keeps the content it opened.
            await using var stream = await StagedFileReplacement.OpenReplacedFileAsync(_path, cancellationToken).ConfigureAwait(false);
            return stream is null
                ? null
                : await JsonSerializer.DeserializeAsync(stream, XaiDirectJsonContext.Default.XaiDirectCredentialCache, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogManager.GetLogger("CodeAlta.Agent.Xai").Warn(ex, "Unable to read xAI direct credential cache.");
            return null;
        }
    }

    public ValueTask WriteAsync(XaiDirectCredentialCache cache, CancellationToken cancellationToken)
        => SafeFile.WritePrivateAsync(
            _path,
            async (stream, ct) => await JsonSerializer.SerializeAsync(stream, cache, XaiDirectJsonContext.Default.XaiDirectCredentialCache, ct).ConfigureAwait(false),
            hideOnWindows: true,
            cancellationToken);

    // Serializes the refreshes of the credential across the processes and the registrations that share it: a refresh
    // token is used once, and a refresh with one another used already would fail and sign the user out.
    public async ValueTask<IAsyncDisposable> AcquireLockAsync(CancellationToken cancellationToken)
    {
        var path = _path + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return await LockFile.AcquireAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DeleteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (DirectoryNotFoundException)
        {
        }

        return ValueTask.CompletedTask;
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(value.Select(ch => invalid.Contains(ch) ? '_' : ch));
    }
}

internal sealed class XaiDirectCredentialCache
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_at")]
    public long? ExpiresAtUnixSeconds { get; set; }

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }

    public XaiDirectCredential? ToCredential(Uri baseUri, TimeSpan skew)
    {
        if (string.IsNullOrWhiteSpace(AccessToken))
        {
            return null;
        }

        var expiresAt = ExpiresAtUnixSeconds is > 0
            ? DateTimeOffset.FromUnixTimeSeconds(ExpiresAtUnixSeconds.Value)
            : (DateTimeOffset?)null;
        var credential = new XaiDirectCredential(AccessToken, expiresAt, baseUri, RefreshToken);
        return credential.ShouldRefresh(skew) ? null : credential;
    }
}
