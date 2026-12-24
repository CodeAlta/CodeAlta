using System.Security.Cryptography;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile;

internal sealed class OwnAddressNetwork(Func<string?> address, Func<HttpMessageHandler?>? handler = null) : IPrivateNetworkProvider
{
    internal const string ProviderId = "own-address";

    // @law: an address typed here can hold a password, so no message names it: the log keeps every status.
    internal const string Invalid = "Type the address phones open: https://, a name and a port if it has one, with no path, user name or password. An address of this computer alone, such as localhost, reaches no phone.";

    private const string NotHttps = "The address must start with https://: phones open the page over HTTPS only.";

    private const string Missing = "Phones open the page over HTTPS, so an HTTPS address is needed: type yours in Settings > Extensions > Mobile.";

    private volatile string? _checkedHost;

    // @law: made anew in each run, so another site or another CodeAlta at the address is not taken for this page.
    internal string PageId { get; } = RandomNumberGenerator.GetHexString(32);

    // @law: the server lets in the host of an address that is not served yet only while its check runs.
    internal string? CheckedHost => _checkedHost;

    public string Id => ProviderId;

    public string DisplayName => "My own HTTPS address";

    public PrivateNetworkCapabilities Capabilities => PrivateNetworkCapabilities.Publish;

    public IPrivateNetworkPublisher CreatePublisher(IPrivateNetworkHost host) => new Publisher(this, address);

    internal static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, Credentials = null, PreAuthenticate = false,
        ActivityHeadersPropagator = null,
    };

    // @law: phones name the punycode form of a host in their requests, and the server lets in only the host of this address.
    internal static string? Origin(string? typed)
        => Uri.TryCreate(typed, UriKind.Absolute, out var uri) && uri is { Scheme: "https", UserInfo: "", PathAndQuery: "/", Fragment: "", IsLoopback: false }
            ? "https://" + new UriBuilder(uri.Scheme, uri.IdnHost, uri.Port).Uri.Authority : null;

    // @law: an empty address is no refusal: the choice is kept, and the tab says what is needed with no code.
    internal static string? Refusal(string? typed)
        => string.IsNullOrWhiteSpace(typed) || Origin(typed) is not null ? null
            : typed.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? Invalid : NotHttps;

    // @law: what a failure says can name the address, so it is neither logged nor shown.
    private async Task<bool> ReachesAsync(string origin, CancellationToken cancellationToken)
    {
        _checkedHost = new Uri(origin).Authority;
        try
        {
            using var client = new HttpClient(handler?.Invoke() ?? CreateHandler()) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = PageId.Length };
            return await client.GetStringAsync(origin + MobileServer.ReachPath, cancellationToken).ConfigureAwait(false) == PageId;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            _checkedHost = null;
        }
    }

    private sealed class Publisher(OwnAddressNetwork network, Func<string?> address) : IPrivateNetworkPublisher
    {
        public async Task<PrivateNetworkStatus> PublishAsync(PrivateNetworkPublication publication, CancellationToken cancellationToken)
        {
            var typed = address();
            if (Refusal(typed) is { } refusal) return new("failed", null, refusal);
            if (Origin(typed) is not { } origin) return new("no-address", null, Missing);
            var page = $"http://127.0.0.1:{publication.LocalPort}";
            return await network.ReachesAsync(origin, cancellationToken).ConfigureAwait(false)
                ? new("serving", origin, $"Your address must forward to {page} on this computer.")
                : new("not-reached", null, $"Your address does not reach this page. This computer must be able to open it (connect it to your VPN), with a certificate it trusts, and a reverse proxy there must forward to {page} on this computer, keep the Host header, and ask for no sign-in of its own.");
        }

        public Task UnpublishAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
