using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile;

internal sealed class OwnAddressNetwork(Func<string?> address) : IPrivateNetworkProvider
{
    internal const string ProviderId = "own-address";

    // @law: an address typed here can hold a password, so no message names it: the log keeps every status.
    internal const string Invalid = "Type the address phones open: https://, a name and a port if it has one, with no path, user name or password. An address of this computer alone, such as localhost, reaches no phone.";

    public string Id => ProviderId;

    public string DisplayName => "My own HTTPS address";

    public PrivateNetworkCapabilities Capabilities => PrivateNetworkCapabilities.Publish;

    public IPrivateNetworkPublisher CreatePublisher(IPrivateNetworkHost host) => new Publisher(address);

    // @law: phones name the punycode form of a host in their requests, and the server lets in only the host of this address.
    internal static string? Origin(string? typed)
        => Uri.TryCreate(typed, UriKind.Absolute, out var uri) && uri is { Scheme: "https", UserInfo: "", PathAndQuery: "/", Fragment: "", IsLoopback: false }
            ? "https://" + new UriBuilder(uri.Scheme, uri.IdnHost, uri.Port).Uri.Authority : null;

    private sealed class Publisher(Func<string?> address) : IPrivateNetworkPublisher
    {
        public Task<PrivateNetworkStatus> PublishAsync(PrivateNetworkPublication publication, CancellationToken cancellationToken)
            => Task.FromResult(Origin(address()) is { } origin
                ? new PrivateNetworkStatus("serving", origin, $"Your address must forward to http://127.0.0.1:{publication.LocalPort} on this computer.")
                : new PrivateNetworkStatus("failed", null, Invalid));

        public Task UnpublishAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
