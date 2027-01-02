using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using CodeAlta.Fleet.Channels;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Fleet.Client;

/// <summary>
/// The client of the node API of one node, over a session channel: typed calls for its sessions, and the live display of
/// the sessions it watches. Side-effecting calls take a retry key: the same key again is the same command (a retry after
/// a lost reply gets the first receipt), so a caller that retries passes the key it used.
/// </summary>
public sealed partial class FleetNodeClient : IAsyncDisposable, IFleetSessionAccess
{
    private static readonly TimeSpan AddressTimeout = TimeSpan.FromSeconds(5);
    private readonly FleetChannel _channel;
    private readonly ConcurrentDictionary<string, FleetSessionWatch> _watches = new(StringComparer.Ordinal);

    private FleetNodeClient(FleetChannel channel, Action<FleetConnection>? serve = null, Server.FleetChannelPath path = Server.FleetChannelPath.Direct)
    {
        _channel = channel;
        Path = path;
        channel.Connection.SetEventHandler(OnEventAsync);
        serve?.Invoke(channel.Connection);
        channel.Connection.Start();
    }

    /// <summary>
    /// Connects to a paired machine, trying its addresses in order, and serves methods of this device back on the channel
    /// (the methods of a target, for a node that gives this device a session: <see cref="Moves.FleetMoveRoutes.Register"/>).
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="identity">The key of this device.</param>
    /// <param name="serve">Registers the methods this device serves on the channel, before it starts; null for none.</param>
    /// <param name="cancellationToken">Cancels the connection.</param>
    /// <returns>The connected client.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="machine"/> or <paramref name="identity"/> is null.</exception>
    /// <exception cref="IOException">No address of the machine answered.</exception>
    /// <exception cref="DeviceAuthenticationException">The machine presented another key, or refused this device (not paired, revoked).</exception>
    /// <exception cref="FleetHandshakeException">The machine refused the handshake.</exception>
    public static async Task<FleetNodeClient> ConnectAsync(PairedMachine machine, DeviceIdentity identity, Action<FleetConnection>? serve,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(identity);
        var (stream, _) = await FleetDirectConnector.ConnectAsync(machine.Addresses, AddressTimeout, cancellationToken).ConfigureAwait(false);
        var channel = await FleetChannelStack.ConnectAsync(stream, new FleetChannelClientOptions { Identity = identity, NodeFingerprint = machine.Fingerprint },
            cancellationToken).ConfigureAwait(false);
        return new FleetNodeClient(channel, serve);
    }

    /// <summary>
    /// Connects to a node of the organization of a server through its relay: the server asks the node, then splices the
    /// two sides; inside, TLS goes from this device to the node, pinned to the node's key as the signed device list names
    /// it (verified here, never taken from the server's table), so the server pipes ciphertext only.
    /// </summary>
    /// <param name="connector">The control connection to the server, which opens the relay and verifies the device list.</param>
    /// <param name="nodeDeviceId">The device of the node.</param>
    /// <param name="identity">The key of this device.</param>
    /// <param name="serve">Registers the methods this device serves on the channel, before it starts; null for none.</param>
    /// <param name="cancellationToken">Cancels the connection.</param>
    /// <returns>The connected client, whose <see cref="Path"/> is <see cref="Server.FleetChannelPath.Relayed"/>.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DeviceAuthenticationException">The node is not a member of the signed device list, presented another key, or refused this device.</exception>
    /// <exception cref="FleetDeviceListException">The device list of the server does not verify, or does not start with the entry pinned for the server.</exception>
    /// <exception cref="FleetException">The server refused the relay, or the connection to it is not open.</exception>
    /// <exception cref="FleetHandshakeException">The node refused the handshake.</exception>
    /// <exception cref="System.Net.WebSockets.WebSocketException">The relay did not open.</exception>
    public static Task<FleetNodeClient> ConnectRelayedAsync(Server.FleetConnector connector, string nodeDeviceId, DeviceIdentity identity, Action<FleetConnection>? serve,
        CancellationToken cancellationToken) => ConnectRelayedAsync(connector, nodeDeviceId, identity, serve, default, cancellationToken);

    /// <summary>
    /// Connects to a node through the relay of a server (see the other overload), for a machine this device also paired
    /// with: the key the signed device list names must be the one pinned at pairing.
    /// </summary>
    /// <param name="connector">The control connection to the server, which opens the relay and verifies the device list.</param>
    /// <param name="nodeDeviceId">The device of the node.</param>
    /// <param name="identity">The key of this device.</param>
    /// <param name="serve">Registers the methods this device serves on the channel, before it starts; null for none.</param>
    /// <param name="pinned">The key pinned at pairing; the default value for a machine never paired.</param>
    /// <param name="cancellationToken">Cancels the connection.</param>
    /// <returns>The connected client, whose <see cref="Path"/> is <see cref="Server.FleetChannelPath.Relayed"/>.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DeviceAuthenticationException">The node is not a member of the signed device list, its key there is not the pinned one, it presented another key, or it refused this device.</exception>
    /// <exception cref="FleetDeviceListException">The device list of the server does not verify, or does not start with the entry pinned for the server.</exception>
    /// <exception cref="FleetException">The server refused the relay, or the connection to it is not open.</exception>
    /// <exception cref="FleetHandshakeException">The node refused the handshake.</exception>
    /// <exception cref="System.Net.WebSockets.WebSocketException">The relay did not open.</exception>
    public static async Task<FleetNodeClient> ConnectRelayedAsync(Server.FleetConnector connector, string nodeDeviceId, DeviceIdentity identity, Action<FleetConnection>? serve,
        DeviceFingerprint pinned, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(nodeDeviceId);
        ArgumentNullException.ThrowIfNull(identity);
        // The list is read again at each connection: a node removed since the last one is not reached.
        var list = await connector.Devices.RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (!list.Members.TryGetValue(nodeDeviceId, out var node))
            throw new DeviceAuthenticationException(DeviceAuthenticationFailure.ServerNotTrusted, "The machine is not a member of the signed device list of the organization.");
        var nodeFingerprint = Server.FleetDeviceListMembers.Fingerprint(node);
        if (!pinned.IsEmpty && pinned != nodeFingerprint)
            throw new DeviceAuthenticationException(DeviceAuthenticationFailure.ServerKeyMismatch, "The signed device list names another key for the machine than the one paired with it.");
        var stream = await connector.OpenRelayAsync(nodeDeviceId, cancellationToken).ConfigureAwait(false);
        var channel = await FleetChannelStack.ConnectAsync(stream, new FleetChannelClientOptions { Identity = identity, NodeFingerprint = nodeFingerprint },
            cancellationToken).ConfigureAwait(false);
        return new FleetNodeClient(channel, serve, Server.FleetChannelPath.Relayed);
    }

    /// <summary>Gets where the channel goes: straight to the node, or through the relay of a server.</summary>
    public Server.FleetChannelPath Path { get; }

    /// <summary>Gets the target of a move on this node, as a source on this device talks to it (<see cref="Moves.FleetMoveSender"/>).</summary>
    /// <returns>The target.</returns>
    public Moves.IFleetMoveTarget AsMoveTarget() => new Moves.FleetMoveTargetClient(_channel.Connection);

    /// <summary>
    /// Asks the node to give one of its sessions to this device, or through it to another machine
    /// (<see cref="FleetMoveStartParams.Via"/>): the node calls the methods of the target back on this channel, which
    /// this device serves (<see cref="ConnectAsync(PairedMachine, DeviceIdentity, Action{FleetConnection}?, CancellationToken)"/>).
    /// The same move id again resumes the move; a probe only says what would move.
    /// </summary>
    /// <param name="parameters">The session, the move and the target.</param>
    /// <param name="timeout">How long to wait for the end of the move; null for an hour.</param>
    /// <param name="cancellationToken">Stops waiting; the move goes on on the node and stays recoverable.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="FleetException">The node refused (<see cref="FleetErrorCodes.Forbidden"/> without the move permission).</exception>
    /// <exception cref="FleetConnectionClosedException">The channel closed.</exception>
    /// <exception cref="TimeoutException">The move did not end in time.</exception>
    public async Task<FleetMoveResult> StartMoveAsync(FleetMoveStartParams parameters, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var result = await _channel.Connection.SendRequestAsync(FleetNodeMethods.MovesStart,
            JsonSerializer.SerializeToElement(parameters, FleetNodeJsonContext.Default.FleetMoveStartParams),
            new FleetRequestOptions { Timeout = timeout ?? TimeSpan.FromHours(1) }, cancellationToken).ConfigureAwait(false);
        return Read(result, FleetNodeJsonContext.Default.FleetMoveResult);
    }

    /// <summary>Lists the records of the moves of the node.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The records, the latest first.</returns>
    /// <exception cref="FleetException">The node refused.</exception>
    /// <exception cref="FleetConnectionClosedException">The channel closed.</exception>
    public Task<FleetMoveList> ListMovesAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.MovesList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetMoveList, null,
            cancellationToken);

    /// <summary>Gets the device id of the node.</summary>
    public string NodeDeviceId => _channel.RemoteDeviceId;

    /// <summary>Gets a task that completes, never faulted, with how the channel closed.</summary>
    public Task<FleetConnectionCloseInfo> Completion => _channel.Connection.Completion;

    /// <summary>Connects to a paired machine, trying its addresses in order.</summary>
    /// <param name="machine">The machine.</param>
    /// <param name="identity">The key of this device.</param>
    /// <param name="cancellationToken">Cancels the connection.</param>
    /// <returns>The connected client.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="IOException">No address of the machine answered.</exception>
    /// <exception cref="DeviceAuthenticationException">The machine presented another key, or refused this device (not paired, revoked).</exception>
    /// <exception cref="FleetHandshakeException">The machine refused the handshake.</exception>
    public static async Task<FleetNodeClient> ConnectAsync(PairedMachine machine, DeviceIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(identity);
        var (stream, _) = await FleetDirectConnector.ConnectAsync(machine.Addresses, AddressTimeout, cancellationToken).ConfigureAwait(false);
        return await ConnectAsync(stream, machine.Fingerprint, identity, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Connects to a node over a stream that is already open (a TCP connection, later a relayed stream).</summary>
    /// <param name="stream">The stream to the node; the client owns it.</param>
    /// <param name="nodeFingerprint">The pinned key of the node.</param>
    /// <param name="identity">The key of this device.</param>
    /// <param name="cancellationToken">Cancels the connection.</param>
    /// <returns>The connected client.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DeviceAuthenticationException">The node presented another key, or refused this device.</exception>
    /// <exception cref="FleetHandshakeException">The node refused the handshake.</exception>
    public static async Task<FleetNodeClient> ConnectAsync(Stream stream, DeviceFingerprint nodeFingerprint, DeviceIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(identity);
        var channel = await FleetChannelStack.ConnectAsync(stream, new FleetChannelClientOptions { Identity = identity, NodeFingerprint = nodeFingerprint },
            cancellationToken).ConfigureAwait(false);
        return new FleetNodeClient(channel);
    }

    /// <summary>
    /// Connects to the node this process runs beside, with the node's own key: the owner's local control, which manages
    /// the pairing and the devices of the node (<c>altanode pair</c>, <c>status</c>, <c>devices</c>, <c>revoke</c>, <c>permissions</c>).
    /// </summary>
    /// <param name="addresses">The addresses the node listens on.</param>
    /// <param name="nodeIdentity">The key of the node, read from its profile.</param>
    /// <param name="cancellationToken">Cancels the connection.</param>
    /// <returns>The connected client.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="IOException">The node did not answer.</exception>
    public static async Task<FleetNodeClient> ConnectAsOwnerAsync(IReadOnlyList<string> addresses, DeviceIdentity nodeIdentity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(nodeIdentity);
        var (stream, _) = await FleetDirectConnector.ConnectAsync(addresses, AddressTimeout, cancellationToken).ConfigureAwait(false);
        var channel = await FleetChannelStack.ConnectAsync(stream, new FleetChannelClientOptions
        {
            Identity = nodeIdentity,
            NodeFingerprint = nodeIdentity.Fingerprint,
            Client = new FleetClientInfo(FleetChannelProtocol.ControlClientKind, "1", FleetChannelProtocol.OperatingSystemName),
        }, cancellationToken).ConfigureAwait(false);
        return new FleetNodeClient(channel);
    }

    /// <summary>
    /// Pairs this device with a node from its pairing code: connects to the node it names (pinned to its key), redeems the
    /// secret, and records the machine in <paramref name="store"/>.
    /// </summary>
    /// <param name="offer">The pairing code of the node.</param>
    /// <param name="identity">The key of this device.</param>
    /// <param name="name">The name this device gives itself on the node.</param>
    /// <param name="store">Where the machine is recorded; null to record it nowhere.</param>
    /// <param name="cancellationToken">Cancels the pairing.</param>
    /// <returns>The paired machine.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="IOException">No address of the node answered.</exception>
    /// <exception cref="DeviceAuthenticationException">The node presented another key than its code names, or refused the connection.</exception>
    /// <exception cref="FleetException">The node refused the secret (<see cref="FleetNodeErrorCodes.PairingRefused"/>).</exception>
    public static async Task<PairedMachine> PairAsync(PairingPayload offer, DeviceIdentity identity, string name, PairedMachineStore? store, CancellationToken cancellationToken)
        => (await PairAsync(offer, identity, name, store, null, cancellationToken).ConfigureAwait(false)).Machine;

    /// <summary>
    /// Pairs this device with a node from its pairing code, as <see cref="PairAsync(PairingPayload, DeviceIdentity, string, PairedMachineStore?, CancellationToken)"/>
    /// does, and both ways when <paramref name="pairBack"/> is given and the code says the node reaches the devices that pair
    /// (<see cref="PairingPayload.BothWays"/>): this device trusts the node over the channel pinned to the key of the code, then
    /// asks the node to record it as a machine; the trust is taken back when the node refuses the secret or pairs one way only.
    /// </summary>
    /// <param name="offer">The pairing code of the node.</param>
    /// <param name="identity">The key of this device.</param>
    /// <param name="name">The name this device gives itself on the node.</param>
    /// <param name="store">Where the machine is recorded; null to record it nowhere.</param>
    /// <param name="pairBack">How the node reaches this device too; null to pair one way only.</param>
    /// <param name="cancellationToken">Cancels the pairing.</param>
    /// <returns>The paired machine, and whether it reaches this device too.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="IOException">No address of the node answered.</exception>
    /// <exception cref="DeviceAuthenticationException">The node presented another key than its code names, or refused the connection.</exception>
    /// <exception cref="FleetException">The node refused the secret (<see cref="FleetNodeErrorCodes.PairingRefused"/>).</exception>
    public static async Task<FleetPairingResult> PairAsync(PairingPayload offer, DeviceIdentity identity, string name, PairedMachineStore? store, FleetPairBackOffer? pairBack,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(name);
        var (stream, address) = await FleetDirectConnector.ConnectAsync(offer.Addresses, AddressTimeout, cancellationToken).ConfigureAwait(false);
        await using var client = await ConnectAsync(stream, offer.Fingerprint, identity, cancellationToken).ConfigureAwait(false);
        var parameters = new FleetPairRedeemParams(Base64Url.EncodeToString(offer.Secret), name);
        // Trusted before the node records this device, so that the first connection of the node is accepted.
        var trust = pairBack is not null && offer.BothWays ? pairBack.Trust(offer.DeviceName, offer.Fingerprint) : null;
        if (trust is not null) parameters = parameters with { BothWays = true, Addresses = pairBack!.Addresses, Permissions = trust.Permissions };
        FleetPairRedeemResult redeemed;
        try
        {
            redeemed = await client.CallAsync(FleetNodeMethods.PairRedeem, parameters, FleetNodeJsonContext.Default.FleetPairRedeemParams,
                FleetNodeJsonContext.Default.FleetPairRedeemResult, null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            trust?.Withdraw();
            throw;
        }

        if (trust is not null && !redeemed.BothWays) trust.Withdraw();
        // The address that answered comes first next time.
        var addresses = new List<string> { address };
        addresses.AddRange(offer.Addresses.Where(other => !string.Equals(other, address, StringComparison.OrdinalIgnoreCase)));
        var machine = new PairedMachine(offer.DeviceName, offer.DeviceId, offer.Fingerprint, addresses, DateTimeOffset.UtcNow, redeemed.Permissions);
        store?.Save(machine);
        await client.CloseAsync(cancellationToken).ConfigureAwait(false);
        return new FleetPairingResult(machine, trust is not null && redeemed.BothWays);
    }

    /// <summary>
    /// Redeems a pairing secret on this channel (see <see cref="PairAsync(PairingPayload, DeviceIdentity, string, PairedMachineStore?, CancellationToken)"/>,
    /// which also connects and records the machine).
    /// </summary>
    /// <param name="secret">The secret of the offer, base64url.</param>
    /// <param name="name">The name this device gives itself.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The node and what this device may do on it.</returns>
    /// <exception cref="FleetException">The node refused the secret.</exception>
    public Task<FleetPairRedeemResult> RedeemAsync(string secret, string name, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.PairRedeem, new FleetPairRedeemParams(secret, name), FleetNodeJsonContext.Default.FleetPairRedeemParams,
            FleetNodeJsonContext.Default.FleetPairRedeemResult, null, cancellationToken);

    /// <summary>Reads what the node is.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Its name, system, version, spaces and projects.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetNodeInfo> GetInfoAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.NodeInfo, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetNodeInfo, null, cancellationToken);

    /// <summary>Lists the sessions of the node.</summary>
    /// <param name="parameters">The limit and the filters; null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The sessions, the latest activity first.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetSessionListResult> ListSessionsAsync(FleetSessionListParams? parameters = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsList, parameters ?? new FleetSessionListParams(), FleetNodeJsonContext.Default.FleetSessionListParams,
            FleetNodeJsonContext.Default.FleetSessionListResult, null, cancellationToken);

    /// <summary>Reads the runtime identities of a session, which steer and stop are bound to.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetSessionState> GetSessionStateAsync(string sessionId, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsState, new FleetSessionRef(sessionId), FleetNodeJsonContext.Default.FleetSessionRef,
            FleetNodeJsonContext.Default.FleetSessionState, null, cancellationToken);

    /// <summary>Reads the ready providers an idle session on the node can switch to, with the identities the switch is bound to.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The provider selection context, or why the session cannot switch providers now.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is empty.</exception>
    /// <exception cref="FleetException">The node refused the call (for example <see cref="FleetErrorCodes.MethodNotFound"/> on an older node).</exception>
    public Task<FleetSessionProviderChoices> GetSessionProviderChoicesAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return CallAsync(FleetNodeMethods.SessionsProviderChoices, new FleetSessionRef(sessionId), FleetNodeJsonContext.Default.FleetSessionRef,
            FleetNodeJsonContext.Default.FleetSessionProviderChoices, null, cancellationToken);
    }

    /// <summary>Switches an idle session on the node to another ready provider, bound to the identities <see cref="GetSessionProviderChoicesAsync"/> gave.</summary>
    /// <param name="parameters">The session, observed runtime/revision identities, and target provider.</param>
    /// <param name="retryKey">The idempotency key of the switch; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The outcome of the switch.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parameters"/> is null.</exception>
    /// <exception cref="FleetException">The node refused the call (for example <see cref="FleetErrorCodes.MethodNotFound"/> on an older node or <see cref="FleetNodeErrorCodes.PolicyRefused"/>).</exception>
    public Task<FleetSelectProviderResult> SelectSessionProviderAsync(FleetSelectProviderParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return CallAsync(FleetNodeMethods.SessionsProviderSelect, parameters, FleetNodeJsonContext.Default.FleetSelectProviderParams,
            FleetNodeJsonContext.Default.FleetSelectProviderResult, retryKey ?? NewRetryKey(), cancellationToken);
    }

    /// <summary>Reads a window of the timeline of a session.</summary>
    /// <param name="parameters">The session, the cursor and the direction.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The window and the cursor of the next one.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.SessionNotFound"/>, a stale cursor).</exception>
    public Task<FleetHistoryResult> ReadHistoryAsync(FleetHistoryParams parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsHistory, parameters, FleetNodeJsonContext.Default.FleetHistoryParams,
            FleetNodeJsonContext.Default.FleetHistoryResult, null, cancellationToken);

    /// <summary>Watches the live display of a session until the watch is disposed, the node ends it, or the channel closes.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The watch, whose <see cref="FleetSessionWatch.Updates"/> gives the replacements.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public async Task<FleetSessionWatch> WatchAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var watch = new FleetSessionWatch(Guid.NewGuid().ToString("N"), sessionId, this);
        _watches[watch.WatchId] = watch;
        try
        {
            await CallAsync(FleetNodeMethods.SessionsWatch, new FleetWatchParams(sessionId, watch.WatchId), FleetNodeJsonContext.Default.FleetWatchParams,
                FleetNodeJsonContext.Default.FleetWatchResult, null, cancellationToken).ConfigureAwait(false);
            return watch;
        }
        catch
        {
            _watches.TryRemove(watch.WatchId, out _);
            watch.Complete();
            throw;
        }
    }

    internal async Task UnwatchAsync(FleetSessionWatch watch)
    {
        if (!_watches.TryRemove(watch.WatchId, out _)) return;
        watch.Complete();
        if (_channel.Connection.State != FleetConnectionState.Open) return;
        try
        {
            await CallAsync(FleetNodeMethods.SessionsUnwatch, new FleetUnwatchParams(watch.WatchId), FleetNodeJsonContext.Default.FleetUnwatchParams,
                FleetNodeJsonContext.Default.FleetEmpty, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FleetException or TimeoutException)
        {
            // The node ends the watch with the channel anyway.
        }
    }

    /// <summary>Creates a session on the node, with its first prompt when one is given.</summary>
    /// <param name="parameters">The project, space, title, prompt and model.</param>
    /// <param name="retryKey">The key of the creation: the same key again returns the same session; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The new session and the admission of its prompt.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetCreateSessionResult> CreateSessionAsync(FleetCreateSessionParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsCreate, parameters, FleetNodeJsonContext.Default.FleetCreateSessionParams,
            FleetNodeJsonContext.Default.FleetCreateSessionResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Sends a prompt that starts a turn of a session.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="text">The prompt.</param>
    /// <param name="selection">The model of the turn; null keeps the session's.</param>
    /// <param name="retryKey">The retry key of the command; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call; the node may still have admitted the send.</param>
    /// <returns>The admission.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetCommandResult> SendAsync(string sessionId, string text, FleetModelSelection? selection = null, string? retryKey = null,
        CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsSend, new FleetSendParams(sessionId, text, selection), FleetNodeJsonContext.Default.FleetSendParams,
            FleetNodeJsonContext.Default.FleetCommandResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <inheritdoc />
    public async Task<bool> SupportsAttachmentsAsync(CancellationToken cancellationToken)
        => (await GetInfoAsync(cancellationToken).ConfigureAwait(false)).Features.Contains(FleetUploadParams.Feature);

    /// <inheritdoc />
    public Task<FleetUploadResult> UploadAsync(FleetUploadParams parameters, string retryKey, CancellationToken cancellationToken)
        => CallAsync(FleetNodeMethods.SessionsUpload, parameters, FleetNodeJsonContext.Default.FleetUploadParams,
            FleetNodeJsonContext.Default.FleetUploadResult, retryKey, cancellationToken);

    /// <summary>Sends a prompt that starts a turn of a session, the prompt of an agent included (<see cref="FleetSendParams.Agent"/>).</summary>
    /// <param name="parameters">The session, the prompt, and what goes with it.</param>
    /// <param name="retryKey">The retry key of the command; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call; the node may still have admitted the send.</param>
    /// <returns>The admission.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetCommandResult> SendAsync(FleetSendParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsSend, parameters, FleetNodeJsonContext.Default.FleetSendParams,
            FleetNodeJsonContext.Default.FleetCommandResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>
    /// Queues a prompt of a session, the prompt of an agent included (<see cref="FleetQueueParams.Agent"/>): it is sent once the session
    /// has no turn at work, at once for a session that is idle.
    /// </summary>
    /// <param name="parameters">The session and the prompt.</param>
    /// <param name="retryKey">The key of the call; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The queued prompt.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetQueueResult> QueueAsync(FleetQueueParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsQueue, parameters, FleetNodeJsonContext.Default.FleetQueueParams,
            FleetNodeJsonContext.Default.FleetQueueResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Takes what the sessions agents of this device started on the node said to their parents; they stay until acknowledged.</summary>
    /// <param name="limit">The most to take; null for 50.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The deliveries, oldest first.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetAgentDeliveryList> TakeAgentDeliveriesAsync(int? limit = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.AgentsDeliveriesTake, new FleetAgentDeliveryTakeParams(limit), FleetNodeJsonContext.Default.FleetAgentDeliveryTakeParams,
            FleetNodeJsonContext.Default.FleetAgentDeliveryList, null, cancellationToken);

    /// <summary>Acknowledges deliveries this device took and delivered: the node forgets them.</summary>
    /// <param name="ids">The deliveries.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes once the node forgot them.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task AcknowledgeAgentDeliveriesAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.AgentsDeliveriesAck, new FleetAgentDeliveryAckParams(ids), FleetNodeJsonContext.Default.FleetAgentDeliveryAckParams,
            FleetNodeJsonContext.Default.FleetEmpty, null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the node: the people the machine names, and who asks to be let in.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The people and the requests.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetNodePeopleInfo> GetPeopleAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlPeopleGet, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetNodePeopleInfo,
            null, cancellationToken);

    /// <summary>The owner's local control, or a device paired to manage the node: lets a person in, takes them out, or refuses their request.</summary>
    /// <param name="change">The change.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The people and the requests, as the node holds them now.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="change"/> is null.</exception>
    /// <exception cref="FleetException">The node refused it.</exception>
    public Task<FleetNodePeopleInfo> SetPeopleAsync(FleetNodePeopleChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        return CallAsync(FleetNodeMethods.ControlPeopleSet, change, FleetNodeJsonContext.Default.FleetNodePeopleChange, FleetNodeJsonContext.Default.FleetNodePeopleInfo,
            null, cancellationToken);
    }

    /// <summary>The owner's local control, or a device that manages the node: the policy of the node for the agents of other machines.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The policy.</returns>
    /// <exception cref="FleetException">The node refused it.</exception>
    public Task<FleetAgentPolicyInfo> GetAgentPolicyAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlAgentsGet, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetAgentPolicyInfo,
            null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the node: changes that policy.</summary>
    /// <param name="policy">The policy.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The policy as the node keeps it.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetAgentPolicyInfo> SetAgentPolicyAsync(FleetAgentPolicyInfo policy, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlAgentsSet, policy, FleetNodeJsonContext.Default.FleetAgentPolicyInfo, FleetNodeJsonContext.Default.FleetAgentPolicyInfo,
            null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the node: what its sessions run with when nothing else chooses it.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The defaults.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetSessionDefaultsInfo> GetSessionDefaultsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSessionDefaultsGet, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetSessionDefaultsInfo,
            null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the node: changes what its sessions run with by default.</summary>
    /// <param name="defaults">The defaults.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The defaults as the node keeps them.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="defaults"/> is null.</exception>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetSessionDefaultsInfo> SetSessionDefaultsAsync(FleetSessionDefaultsInfo defaults, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        return CallAsync(FleetNodeMethods.ControlSessionDefaultsSet, defaults, FleetNodeJsonContext.Default.FleetSessionDefaultsInfo,
            FleetNodeJsonContext.Default.FleetSessionDefaultsInfo, null, cancellationToken);
    }

    /// <summary>The owner's local control, or a device that manages the node: the labels of the machine.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The labels.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetMachineLabelsInfo> GetLabelsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlLabelsGet, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetMachineLabelsInfo,
            null, cancellationToken);

    /// <summary>
    /// Reads a session or the machine the way its person reads it there, or does a small action that starts no work: a read or
    /// an action of the list of <see cref="FleetSessionReads"/>, sent by <c>sessions.read</c> or <c>sessions.act</c> as it is one or the other.
    /// </summary>
    /// <param name="parameters">The read or the action, and its values.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The records the machine wrote.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parameters"/> is null.</exception>
    /// <exception cref="FleetException">The node refused the call: the session is not this device's to see, a value is not of its kind, or the node is an older one.</exception>
    public Task<FleetSessionReadResult> ReadSessionAsync(FleetSessionReadParams parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var acts = FleetSessionReads.IsAction(parameters);
        // An older node must refuse an agent call, not ignore its scope and run it as the person.
        var method = parameters.AgentScope is not null
            ? (acts ? FleetNodeMethods.SessionsAgentAct : FleetNodeMethods.SessionsAgentRead)
            : (acts ? FleetNodeMethods.SessionsAct : FleetNodeMethods.SessionsRead);
        return CallAsync(method, parameters, FleetNodeJsonContext.Default.FleetSessionReadParams, FleetNodeJsonContext.Default.FleetSessionReadResult,
            acts ? parameters.ActionId ?? NewRetryKey() : null, cancellationToken);
    }

    /// <summary>The owner's local control, or a paired device that manages the node: whether the node serves the page of the phones.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state of the page.</returns>
    /// <exception cref="FleetException">The node refused the call, or serves no page.</exception>
    public Task<FleetMobileState> GetMobileAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlMobileState, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetMobileState,
            null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the node: turns the page of the phones on or off.</summary>
    /// <param name="enabled">Whether it is on.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state of the page after the change.</returns>
    /// <exception cref="FleetException">The node refused the call: it lets other people in, or serves no page.</exception>
    public Task<FleetMobileState> EnableMobileAsync(bool enabled, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlMobileEnable, new FleetMobileEnableParams(enabled), FleetNodeJsonContext.Default.FleetMobileEnableParams,
            FleetNodeJsonContext.Default.FleetMobileState, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the node: one call of the Mobile tab or of its settings page.</summary>
    /// <param name="method">The call, one of <see cref="FleetMobileInvokeParams.Methods"/>.</param>
    /// <param name="payload">The JSON of its parameters, or null.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The JSON of the answer.</returns>
    /// <exception cref="ArgumentException"><paramref name="method"/> is empty.</exception>
    /// <exception cref="FleetException">The node refused the call, or its page is turned off.</exception>
    public async Task<string> InvokeMobileAsync(string method, string? payload = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        return (await CallAsync(FleetNodeMethods.ControlMobileInvoke, new FleetMobileInvokeParams(method, payload), FleetNodeJsonContext.Default.FleetMobileInvokeParams,
            FleetNodeJsonContext.Default.FleetMobileInvokeResult, null, cancellationToken).ConfigureAwait(false)).Json;
    }

    /// <summary>The longest a plugin build, reload or refresh call is waited for.</summary>
    public static readonly TimeSpan PluginBuildTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The owner's local control, or a device that manages the node: lists its plugins, their state and diagnostics.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The plugins list.</returns>
    /// <exception cref="FleetException">The node refused the call, or does not expose plugin management.</exception>
    public Task<FleetPluginList> ListPluginsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlPluginsList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetPluginList,
            null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the node: enables or disables a plugin in global config and applies it.</summary>
    /// <param name="id">The plugin id.</param>
    /// <param name="enabled">Whether the plugin is turned on.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The change outcome and resulting plugin state.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty.</exception>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public async Task<FleetPluginChangeResult> SetPluginEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var result = await _channel.Connection.SendRequestAsync(FleetNodeMethods.ControlPluginsEnable,
            JsonSerializer.SerializeToElement(new FleetPluginEnableParams(id, enabled), FleetNodeJsonContext.Default.FleetPluginEnableParams),
            new FleetRequestOptions { Timeout = PluginBuildTimeout }, cancellationToken).ConfigureAwait(false);
        return Read(result, FleetNodeJsonContext.Default.FleetPluginChangeResult);
    }

    /// <summary>The owner's local control, or a paired device that manages the node: compiles a local source plugin without replacing the running version.</summary>
    /// <param name="id">The plugin id.</param>
    /// <param name="force">Whether to rebuild even when unchanged.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The build outcome and diagnostics.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty.</exception>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public async Task<FleetPluginChangeResult> BuildPluginAsync(string id, bool force = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var result = await _channel.Connection.SendRequestAsync(FleetNodeMethods.ControlPluginsBuild,
            JsonSerializer.SerializeToElement(new FleetPluginBuildParams(id, force), FleetNodeJsonContext.Default.FleetPluginBuildParams),
            new FleetRequestOptions { Timeout = PluginBuildTimeout }, cancellationToken).ConfigureAwait(false);
        return Read(result, FleetNodeJsonContext.Default.FleetPluginChangeResult);
    }

    /// <summary>The owner's local control, or a paired device that manages the node: builds and reloads (or starts) a local source plugin.</summary>
    /// <param name="id">The plugin id.</param>
    /// <param name="force">Whether to rebuild even when unchanged.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The reload outcome and resulting plugin state.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty.</exception>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public async Task<FleetPluginChangeResult> ReloadPluginAsync(string id, bool force = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var result = await _channel.Connection.SendRequestAsync(FleetNodeMethods.ControlPluginsReload,
            JsonSerializer.SerializeToElement(new FleetPluginBuildParams(id, force), FleetNodeJsonContext.Default.FleetPluginBuildParams),
            new FleetRequestOptions { Timeout = PluginBuildTimeout }, cancellationToken).ConfigureAwait(false);
        return Read(result, FleetNodeJsonContext.Default.FleetPluginChangeResult);
    }

    /// <summary>The owner's local control, or a paired device that manages the node: applies plugin changes on disk and in config without restarting.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The plugins that changed or failed and how many were unchanged.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public async Task<FleetPluginRefreshResult> RefreshPluginsAsync(CancellationToken cancellationToken = default)
    {
        var result = await _channel.Connection.SendRequestAsync(FleetNodeMethods.ControlPluginsRefresh,
            JsonSerializer.SerializeToElement(new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty),
            new FleetRequestOptions { Timeout = PluginBuildTimeout }, cancellationToken).ConfigureAwait(false);
        return Read(result, FleetNodeJsonContext.Default.FleetPluginRefreshResult);
    }

    /// <summary>The owner's local control, or a device that manages the node: sets the labels of the machine, which it publishes.</summary>
    /// <param name="labels">The labels.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The labels as the node keeps them.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="labels"/> is null.</exception>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetMachineLabelsInfo> SetLabelsAsync(IReadOnlyList<string> labels, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(labels);
        return CallAsync(FleetNodeMethods.ControlLabelsSet, new FleetMachineLabelsInfo(labels), FleetNodeJsonContext.Default.FleetMachineLabelsInfo,
            FleetNodeJsonContext.Default.FleetMachineLabelsInfo, null, cancellationToken);
    }

    /// <summary>The owner's local control, or a device that manages the node: the limits of the machine.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many sessions work there at once.</returns>
    public Task<FleetMachineLimitsInfo> GetLimitsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlLimitsGet, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetMachineLimitsInfo,
            null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the node: sets how many sessions work there at once.</summary>
    /// <param name="sessions">The limit; null for none.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The limits as the node keeps them.</returns>
    public Task<FleetMachineLimitsInfo> SetLimitsAsync(int? sessions, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlLimitsSet, new FleetMachineLimitsInfo(sessions), FleetNodeJsonContext.Default.FleetMachineLimitsInfo,
            FleetNodeJsonContext.Default.FleetMachineLimitsInfo, null, cancellationToken);

    /// <summary>The seats of the machine: its limit, the seats taken and the runs that wait for one.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The seats.</returns>
    public Task<FleetSeatsSnapshot> ListSeatsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SeatsList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetSeatsSnapshot,
            null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the node: starts a run that waits for a seat now, past the limit.</summary>
    /// <param name="id">The run (<see cref="FleetSeatQueueItem.Id"/>).</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><c>ok</c>, or <c>not_found</c> when it no longer waits.</returns>
    public Task<FleetSeatResult> StartSeatAsync(string id, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SeatsStart, new FleetSeatRef(id), FleetNodeJsonContext.Default.FleetSeatRef, FleetNodeJsonContext.Default.FleetSeatResult,
            null, cancellationToken);

    /// <summary>Takes a run that waits for a seat out of the queue: it does not start.</summary>
    /// <param name="id">The run (<see cref="FleetSeatQueueItem.Id"/>).</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><c>ok</c>, or <c>not_found</c> when it no longer waits.</returns>
    public Task<FleetSeatResult> CancelSeatAsync(string id, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SeatsCancel, new FleetSeatRef(id), FleetNodeJsonContext.Default.FleetSeatRef, FleetNodeJsonContext.Default.FleetSeatResult,
            null, cancellationToken);

    /// <summary>Queues a prompt of a session: it is sent once the session has no turn at work, at once for a session that is idle.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="text">The prompt.</param>
    /// <param name="retryKey">The key of the call; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The queued prompt.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetQueueResult> QueueAsync(string sessionId, string text, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsQueue, new FleetQueueParams(sessionId, text), FleetNodeJsonContext.Default.FleetQueueParams,
            FleetNodeJsonContext.Default.FleetQueueResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Steers the exact running turn of a session.</summary>
    /// <param name="parameters">The session, the text and the identities of the run (<see cref="GetSessionStateAsync"/>).</param>
    /// <param name="retryKey">The retry key of the command; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The admission.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetCommandResult> SteerAsync(FleetSteerParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsSteer, parameters, FleetNodeJsonContext.Default.FleetSteerParams,
            FleetNodeJsonContext.Default.FleetCommandResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Stops a send, or the exact run of a session.</summary>
    /// <param name="parameters">The session and the send or the run.</param>
    /// <param name="retryKey">The retry key of the command; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The admission.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetCommandResult> AbortAsync(FleetAbortParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsAbort, parameters, FleetNodeJsonContext.Default.FleetAbortParams,
            FleetNodeJsonContext.Default.FleetCommandResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Stops one thing a session does in the background.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="taskId">The task, as <see cref="FleetSessionState.BackgroundTasks"/> names it.</param>
    /// <param name="cancellationToken">Cancels the call; the node may still stop the task.</param>
    /// <returns><c>ok</c>, <c>unavailable</c> when nothing of that id goes on, or <c>closed</c>.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetCommandResult> StopBackgroundTaskAsync(string sessionId, string taskId, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsTaskStop, new FleetStopTaskParams(sessionId, taskId), FleetNodeJsonContext.Default.FleetStopTaskParams,
            FleetNodeJsonContext.Default.FleetCommandResult, null, cancellationToken);

    /// <summary>Deletes an idle session of the node with its history; never its project or files.</summary>
    /// <param name="parameters">The session and the title the caller showed.</param>
    /// <param name="retryKey">The retry key of the command; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What the node did; see <see cref="FleetDeleteSessionResult"/>.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetDeleteSessionResult> DeleteSessionAsync(FleetDeleteSessionParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsDelete, parameters, FleetNodeJsonContext.Default.FleetDeleteSessionParams,
            FleetNodeJsonContext.Default.FleetDeleteSessionResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Lists the permission requests of a session that wait for a person.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The requests.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetPermissionList> ListPermissionsAsync(string sessionId, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsPermissionsList, new FleetSessionRef(sessionId), FleetNodeJsonContext.Default.FleetSessionRef,
            FleetNodeJsonContext.Default.FleetPermissionList, null, cancellationToken);

    /// <summary>Answers a permission request.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="requestId">The request.</param>
    /// <param name="decision"><c>allow_once</c>, <c>allow_always</c>, <c>deny</c> or <c>cancel</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Whether the request was resolved.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetAnswerResult> AnswerPermissionAsync(string sessionId, Guid requestId, string decision, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsPermissionsAnswer, new FleetPermissionAnswerParams(sessionId, requestId, decision),
            FleetNodeJsonContext.Default.FleetPermissionAnswerParams, FleetNodeJsonContext.Default.FleetAnswerResult, null, cancellationToken);

    /// <summary>Reads the question of a session that waits for a person.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The question, if any.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetAskList> ListAsksAsync(string sessionId, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsAsksList, new FleetSessionRef(sessionId), FleetNodeJsonContext.Default.FleetSessionRef,
            FleetNodeJsonContext.Default.FleetAskList, null, cancellationToken);

    /// <summary>Answers or cancels the question of a session.</summary>
    /// <param name="parameters">The session, the question and the answers.</param>
    /// <param name="retryKey">The key of the answer; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What became of the answer.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetAnswerResult> AnswerAskAsync(FleetAskAnswerParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.SessionsAsksAnswer, parameters, FleetNodeJsonContext.Default.FleetAskAnswerParams,
            FleetNodeJsonContext.Default.FleetAnswerResult, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>The owner's local control: creates a pairing offer on the node.</summary>
    /// <param name="lifetime">How long the offer stays open; null for 10 minutes.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The offer.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetPairingOffer> CreatePairingOfferAsync(TimeSpan? lifetime = null, CancellationToken cancellationToken = default)
        => CreatePairingOfferAsync(lifetime, manage: false, cancellationToken);

    /// <summary>The owner's local control: creates a pairing offer whose device may also manage the node.</summary>
    /// <param name="lifetime">How long the offer stays open; null for 10 minutes.</param>
    /// <param name="manage">Whether the device that redeems it manages the node.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The offer.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetPairingOffer> CreatePairingOfferAsync(TimeSpan? lifetime, bool manage, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlPairingCreate, new FleetPairingCreateParams(lifetime is { } value ? (int)value.TotalSeconds : null, manage),
            FleetNodeJsonContext.Default.FleetPairingCreateParams, FleetNodeJsonContext.Default.FleetPairingOffer, null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the node: reads the end of its log.</summary>
    /// <param name="lines">How many of the last lines; null for 200.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The end of the log.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.Unavailable"/> for a node without a log).</exception>
    public Task<FleetNodeLog> ReadLogAsync(int? lines = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlLog, new FleetNodeLogParams(lines), FleetNodeJsonContext.Default.FleetNodeLogParams,
            FleetNodeJsonContext.Default.FleetNodeLog, null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the node: enrolls the node in a server, as <c>altanode join</c> does.</summary>
    /// <param name="parameters">The server, the one-time enrollment token, and the name of the node there.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The device of the node at the server, which waits for its approval.</returns>
    /// <exception cref="FleetException">The node refused the call, or the server refused the enrollment (<see cref="FleetNodeErrorCodes.ServerRefused"/>).</exception>
    public Task<FleetServerJoinResult> JoinServerAsync(FleetServerJoinParams parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlServersJoin, parameters, FleetNodeJsonContext.Default.FleetServerJoinParams, FleetNodeJsonContext.Default.FleetServerJoinResult,
            null, cancellationToken);

    /// <summary>The longest an update of <see cref="UpdateNodeAsync"/> (a check, or a download) is waited for.</summary>
    public static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The owner's local control, or a device that manages the node: checks its feed for an update, or installs one.</summary>
    /// <param name="parameters">Whether to check only, the version, and whether to switch now.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Where the update stands.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public async Task<FleetNodeUpdateResult> UpdateNodeAsync(FleetNodeUpdateParams parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var result = await _channel.Connection.SendRequestAsync(FleetNodeMethods.ControlUpdate,
            JsonSerializer.SerializeToElement(parameters, FleetNodeJsonContext.Default.FleetNodeUpdateParams), new FleetRequestOptions { Timeout = UpdateTimeout },
            cancellationToken).ConfigureAwait(false);
        return Read(result, FleetNodeJsonContext.Default.FleetNodeUpdateResult);
    }

    /// <summary>The owner's local control: waits until the open offer is redeemed, expires or is replaced.</summary>
    /// <param name="timeout">How long to wait at most.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    /// <exception cref="TimeoutException">Nothing happened within <paramref name="timeout"/>.</exception>
    public async Task<FleetPairingOutcome> WaitPairingAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var result = await _channel.Connection.SendRequestAsync(FleetNodeMethods.ControlPairingWait, null, new FleetRequestOptions { Timeout = timeout }, cancellationToken)
            .ConfigureAwait(false);
        return Read(result, FleetNodeJsonContext.Default.FleetPairingOutcome);
    }

    /// <summary>The owner's local control: reads what the node does now.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The sessions at work, the open channels and the paired devices.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetNodeStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlStatus, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetNodeStatus, null,
            cancellationToken);

    /// <summary>The owner's local control: asks the node to stop gracefully; the channel closes as it stops.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes once the node accepted.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.Unavailable"/>).</exception>
    public Task StopNodeAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlStop, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetEmpty, null, cancellationToken);

    /// <summary>The owner's local control: lists the paired devices, the revoked ones included.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The devices.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetDeviceList> ListDevicesAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlDevicesList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetDeviceList, null,
            cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: lists the secrets of the machine by name, and its variables.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The secrets and the variables.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetSecretList> ListSecretsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSecretsList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetSecretList, null,
            cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: sets a secret or a variable of the machine, or rotates a secret that is set.</summary>
    /// <param name="parameters">The name, the value, and whether it is a variable.</param>
    /// <param name="rotate">Whether the secret must be set already.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What is known of it now.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.SecretNotFound"/> for a rotation of a missing secret).</exception>
    public Task<FleetSecretChange> SetSecretAsync(FleetSecretSetParams parameters, bool rotate = false, CancellationToken cancellationToken = default)
        => CallAsync(rotate ? FleetNodeMethods.ControlSecretsRotate : FleetNodeMethods.ControlSecretsSet, parameters, FleetNodeJsonContext.Default.FleetSecretSetParams,
            FleetNodeJsonContext.Default.FleetSecretChange, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: deletes a secret or a variable of the machine.</summary>
    /// <param name="parameters">The name, and whether it is a variable.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Whether it was set.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetSecretChange> DeleteSecretAsync(FleetSecretRef parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSecretsDelete, parameters, FleetNodeJsonContext.Default.FleetSecretRef, FleetNodeJsonContext.Default.FleetSecretChange, null,
            cancellationToken);

    /// <summary>The owner's local control, or a device that manages the machine: lists its providers and how each stands.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The providers, and the types a provider can be given.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetProviderList> ListProvidersAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProvidersList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetProviderList, null,
            cancellationToken);

    /// <summary>
    /// The owner's local control, or a paired device that manages the machine: adds or changes a provider; its key, when given,
    /// goes over this end-to-end channel into the secrets store of the machine.
    /// </summary>
    /// <param name="parameters">The provider.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The provider as it stands now.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetProviderStatus> SetProviderAsync(FleetProviderSetParams parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProvidersSet, parameters, FleetNodeJsonContext.Default.FleetProviderSetParams, FleetNodeJsonContext.Default.FleetProviderStatus, null,
            cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: starts the device-code sign-in of a provider on the node.</summary>
    /// <param name="key">The provider.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The page and the code the person enters there.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.ProviderSignInUnsupported"/>, <see cref="FleetNodeErrorCodes.ProviderNotFound"/>).</exception>
    public Task<FleetProviderSignInPrompt> StartProviderSignInAsync(string key, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProvidersSignIn, new FleetProviderRef(key), FleetNodeJsonContext.Default.FleetProviderRef,
            FleetNodeJsonContext.Default.FleetProviderSignInPrompt, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: waits a while for the sign-in of a provider to end.</summary>
    /// <param name="key">The provider.</param>
    /// <param name="waitSeconds">How long the node waits before it answers <c>waiting</c>: 0 to 25.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Where the sign-in stands.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetProviderSignInState> WaitProviderSignInAsync(string key, int waitSeconds, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProvidersSignInWait, new FleetProviderSignInWaitParams(key, waitSeconds), FleetNodeJsonContext.Default.FleetProviderSignInWaitParams,
            FleetNodeJsonContext.Default.FleetProviderSignInState, null, cancellationToken);

    /// <summary>The owner's local control, or a device that manages the machine: the providers it can add, and the program each runs there.</summary>
    /// <param name="refresh">Whether to fetch the catalogs of its plugins again.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The offers.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetProviderOfferList> ListProviderOffersAsync(bool refresh, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProvidersOffers, new FleetProviderOffersParams(refresh), FleetNodeJsonContext.Default.FleetProviderOffersParams,
            FleetNodeJsonContext.Default.FleetProviderOfferList, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: adds a provider it offers, installing its program first.</summary>
    /// <param name="parameters">The offer.</param>
    /// <param name="cancellationToken">Cancels the call; the addition goes on.</param>
    /// <returns>Where the addition stands.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetProviderOperationState> AddProviderAsync(FleetProviderAddParams parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProvidersAdd, parameters, FleetNodeJsonContext.Default.FleetProviderAddParams, FleetNodeJsonContext.Default.FleetProviderOperationState, null,
            cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: updates the program a provider runs.</summary>
    /// <param name="key">The provider.</param>
    /// <param name="cancellationToken">Cancels the call; the update goes on.</param>
    /// <returns>Where the update stands.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetProviderOperationState> UpdateProviderAsync(string key, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProvidersUpdate, new FleetProviderRef(key), FleetNodeJsonContext.Default.FleetProviderRef,
            FleetNodeJsonContext.Default.FleetProviderOperationState, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: waits a while for an addition or an update of a provider.</summary>
    /// <param name="id">The operation.</param>
    /// <param name="waitSeconds">How long the node waits before it answers <c>running</c>: 0 to 25.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Where it stands.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetProviderOperationState> WaitProviderOperationAsync(string id, int waitSeconds, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProvidersOperationWait, new FleetProviderOperationWaitParams(id, waitSeconds), FleetNodeJsonContext.Default.FleetProviderOperationWaitParams,
            FleetNodeJsonContext.Default.FleetProviderOperationState, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: what the machine signs in and how each stands.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Its providers, MCP servers and tools.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetMachineSignInList> ListSignInsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSignInsList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetMachineSignInList, null,
            cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: starts a sign-in the machine keeps.</summary>
    /// <param name="parameters">What to sign in, and how.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What this computer does: open a page and catch its redirect, show a code, or ask for a pasted code.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.SignInUnsupported"/>, <see cref="FleetNodeErrorCodes.SignInTargetNotFound"/>).</exception>
    public Task<FleetMachineSignInPrompt> StartSignInAsync(FleetMachineSignInStartParams parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSignInsStart, parameters, FleetNodeJsonContext.Default.FleetMachineSignInStartParams,
            FleetNodeJsonContext.Default.FleetMachineSignInPrompt, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: gives a sign-in the callback of the browser or a pasted code.</summary>
    /// <param name="parameters">The attempt, and what it is given.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Where the sign-in stands.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetMachineSignInState> CompleteSignInAsync(FleetMachineSignInCompleteParams parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSignInsComplete, parameters, FleetNodeJsonContext.Default.FleetMachineSignInCompleteParams,
            FleetNodeJsonContext.Default.FleetMachineSignInState, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: waits a while for a sign-in to end.</summary>
    /// <param name="attemptId">The attempt.</param>
    /// <param name="waitSeconds">How long the node waits before it answers <c>waiting</c>: 0 to 25.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Where the sign-in stands.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetMachineSignInState> WaitSignInAsync(string attemptId, int waitSeconds, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSignInsWait, new FleetMachineSignInWaitParams(attemptId, waitSeconds), FleetNodeJsonContext.Default.FleetMachineSignInWaitParams,
            FleetNodeJsonContext.Default.FleetMachineSignInState, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: ends a sign-in that waits.</summary>
    /// <param name="attemptId">The attempt.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Where the sign-in stands.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetMachineSignInState> CancelSignInAsync(string attemptId, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSignInsCancel, new FleetMachineSignInAttemptRef(attemptId), FleetNodeJsonContext.Default.FleetMachineSignInAttemptRef,
            FleetNodeJsonContext.Default.FleetMachineSignInState, null, cancellationToken);

    /// <summary>The owner's local control, or a paired device that manages the machine: signs a provider, an MCP server or a tool out on the machine.</summary>
    /// <param name="target">What to sign out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>It as it stands now.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetMachineSignInItem> SignOutAsync(FleetMachineSignInTarget target, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlSignInsSignOut, target, FleetNodeJsonContext.Default.FleetMachineSignInTarget,
            FleetNodeJsonContext.Default.FleetMachineSignInItem, null, cancellationToken);

    /// <summary>The owner's local control: revokes a device and closes its channels.</summary>
    /// <param name="device">The device: its id, its name, or the start of its id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The device as it is now.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.DeviceNotFound"/>, an ambiguous name).</exception>
    public Task<FleetDeviceChange> RevokeDeviceAsync(string device, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlDevicesRevoke, new FleetDeviceRef(device), FleetNodeJsonContext.Default.FleetDeviceRef,
            FleetNodeJsonContext.Default.FleetDeviceChange, null, cancellationToken);

    /// <summary>The owner's local control: changes what a device may do.</summary>
    /// <param name="parameters">The device, the permissions to add and those to remove.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The device as it is now.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetDeviceChange> SetDevicePermissionsAsync(FleetDevicePermissionsParams parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlDevicesPermissions, parameters, FleetNodeJsonContext.Default.FleetDevicePermissionsParams,
            FleetNodeJsonContext.Default.FleetDeviceChange, null, cancellationToken);

    /// <summary>The longest a clone of <see cref="CloneProjectAsync"/> is waited for.</summary>
    public static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(15);

    /// <summary>The owner's local control: lists the projects of the node, archived ones included.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The projects, and the project files the node cannot read.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetProjectList> ListProjectsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProjectsList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty, FleetNodeJsonContext.Default.FleetProjectList,
            null, cancellationToken);

    /// <summary>The owner's local control: adds a folder of the node to its catalog, and to a space.</summary>
    /// <param name="parameters">The folder, an absolute path of the node, and the space.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The project.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetErrorCodes.InvalidParams"/>: no such folder or space).</exception>
    public Task<FleetProjectChange> AddProjectAsync(FleetProjectAddParams parameters, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProjectsAdd, parameters, FleetNodeJsonContext.Default.FleetProjectAddParams, FleetNodeJsonContext.Default.FleetProjectChange,
            null, cancellationToken);

    /// <summary>The owner's local control: clones a repository into the node's clone root and adds it, waited for up to <see cref="CloneTimeout"/>.</summary>
    /// <param name="parameters">The URL and the space.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The project.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.CloneFailed"/>, an invalid URL or space).</exception>
    public async Task<FleetProjectChange> CloneProjectAsync(FleetProjectCloneParams parameters, CancellationToken cancellationToken = default)
    {
        var result = await _channel.Connection.SendRequestAsync(FleetNodeMethods.ControlProjectsClone,
            JsonSerializer.SerializeToElement(parameters, FleetNodeJsonContext.Default.FleetProjectCloneParams),
            new FleetRequestOptions { Timeout = CloneTimeout }, cancellationToken).ConfigureAwait(false);
        return Read(result, FleetNodeJsonContext.Default.FleetProjectChange);
    }

    /// <summary>The owner's local control: removes a project from the node's catalog; its files stay.</summary>
    /// <param name="project">The project: its id, its slug or its name.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The project as it was.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.ProjectNotFound"/>, <see cref="FleetNodeErrorCodes.ProjectHasSessions"/>).</exception>
    public Task<FleetProjectChange> RemoveProjectAsync(string project, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.ControlProjectsRemove, new FleetProjectRef(project), FleetNodeJsonContext.Default.FleetProjectRef,
            FleetNodeJsonContext.Default.FleetProjectChange, null, cancellationToken);

    /// <summary>Copies an automation to the node, or replaces its copy: the node runs it by its triggers from now on.</summary>
    /// <param name="parameters">The automation, as one table of a configuration file, and the repository of its project.</param>
    /// <param name="retryKey">The key of the call; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The automation as the node keeps it.</returns>
    /// <exception cref="FleetException">The node refused it (<see cref="FleetErrorCodes.Forbidden"/> without the <c>automate</c> permission,
    /// <see cref="FleetNodeErrorCodes.AutomationInvalid"/>, <see cref="FleetNodeErrorCodes.ProjectNotFound"/>).</exception>
    public Task<FleetAutomationInfo> PutAutomationAsync(FleetAutomationPutParams parameters, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.AutomationsPut, parameters, FleetNodeJsonContext.Default.FleetAutomationPutParams,
            FleetNodeJsonContext.Default.FleetAutomationInfo, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Removes an automation this device's owner assigned to the node; its runs stay.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="retryKey">The key of the call; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Whether the node had it.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetAutomationRemoved> RemoveAutomationAsync(string id, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.AutomationsRemove, new FleetAutomationRef(id), FleetNodeJsonContext.Default.FleetAutomationRef,
            FleetNodeJsonContext.Default.FleetAutomationRemoved, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Lists the automations devices assigned to the node.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The automations.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetAutomationList> ListAutomationsAsync(CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.AutomationsList, new FleetEmpty(), FleetNodeJsonContext.Default.FleetEmpty,
            FleetNodeJsonContext.Default.FleetAutomationList, null, cancellationToken);

    /// <summary>Runs an assigned automation now on the node.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="retryKey">The key of the call, so that a retry starts no second run; null for a new key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The run, once its session exists or it failed to start.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.AutomationNotFound"/>).</exception>
    public Task<FleetAutomationRunInfo> RunAutomationAsync(string id, string? retryKey = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.AutomationsRun, new FleetAutomationRef(id), FleetNodeJsonContext.Default.FleetAutomationRef,
            FleetNodeJsonContext.Default.FleetAutomationRunInfo, retryKey ?? NewRetryKey(), cancellationToken);

    /// <summary>Tries an assigned automation now on the node: a dry run, whose tools it calls by itself record their calls on the run instead of making them.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The run, once its session exists or it failed to start.</returns>
    /// <exception cref="FleetException">The node refused the call (<see cref="FleetNodeErrorCodes.AutomationNotFound"/>), or does not know tries
    /// (<see cref="FleetErrorCodes.MethodNotFound"/>): nothing ran then.</exception>
    public async Task<FleetAutomationRunInfo> TryAutomationAsync(string id, CancellationToken cancellationToken = default)
    {
        try
        {
            return await CallAsync(FleetNodeMethods.AutomationsTry, new FleetAutomationRef(id), FleetNodeJsonContext.Default.FleetAutomationRef,
                FleetNodeJsonContext.Default.FleetAutomationRunInfo, NewRetryKey(), cancellationToken).ConfigureAwait(false);
        }
        catch (FleetException exception) when (exception.Error.Code == FleetErrorCodes.MethodNotFound)
        {
            throw new FleetException(FleetErrorCodes.MethodNotFound, null, "This machine runs a version of CodeAlta that cannot try an automation: nothing ran. Update it, then try again.");
        }
    }

    /// <summary>Lists the runs of the automations assigned to the node, newest first.</summary>
    /// <param name="id">The automation; null for all the assigned ones.</param>
    /// <param name="limit">The most runs; null for the node's default.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The runs.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetAutomationRunList> ListAutomationRunsAsync(string? id = null, int? limit = null, CancellationToken cancellationToken = default)
        => CallAsync(FleetNodeMethods.AutomationsRuns, new FleetAutomationRunsParams(id, limit), FleetNodeJsonContext.Default.FleetAutomationRunsParams,
            FleetNodeJsonContext.Default.FleetAutomationRunList, null, cancellationToken);

    /// <summary>Closes the channel.</summary>
    /// <param name="cancellationToken">Cancels the wait for the close.</param>
    /// <returns>A task that completes once the channel is closed.</returns>
    public Task CloseAsync(CancellationToken cancellationToken = default) => _channel.Connection.CloseAsync(null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var watch in _watches.Values) watch.Complete();
        _watches.Clear();
        await _channel.DisposeAsync().ConfigureAwait(false);
    }

    private static string NewRetryKey() => Guid.NewGuid().ToString("N");

    private async Task<TResult> CallAsync<TParams, TResult>(string method, TParams parameters, JsonTypeInfo<TParams> parametersType, JsonTypeInfo<TResult> resultType,
        string? retryKey, CancellationToken cancellationToken)
    {
        var result = await _channel.Connection.SendRequestAsync(method, JsonSerializer.SerializeToElement(parameters, parametersType),
            retryKey is null ? null : new FleetRequestOptions { IdempotencyKey = retryKey }, cancellationToken).ConfigureAwait(false);
        return Read(result, resultType);
    }

    private static TResult Read<TResult>(JsonElement? result, JsonTypeInfo<TResult> resultType)
        => (result is { } element ? element.Deserialize(resultType) : default)
           ?? throw new FleetException(FleetErrorCodes.ProtocolError, null, "The node answered without a result.");

    private ValueTask OnEventAsync(FleetEvent fleetEvent, CancellationToken cancellationToken)
    {
        try
        {
            switch (fleetEvent.Event)
            {
                case FleetNodeMethods.SessionDisplayEvent when fleetEvent.Payload?.Deserialize(FleetNodeJsonContext.Default.FleetSessionDisplay) is { } display:
                    if (_watches.TryGetValue(display.WatchId, out var watch)) watch.Post(display);
                    break;
                case FleetNodeMethods.SessionWatchEndedEvent when fleetEvent.Payload?.Deserialize(FleetNodeJsonContext.Default.FleetWatchEnded) is { } ended:
                    if (_watches.TryRemove(ended.WatchId, out var finished)) finished.Complete(ended.Reason);
                    break;
                default:
                    if (!OnPreviewEvent(fleetEvent)) OnModelServersEvent(fleetEvent);
                    break;
            }
        }
        catch (JsonException)
        {
            // An event this client does not read is dropped: events are display data, never commands.
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The live display of a session a <see cref="FleetNodeClient"/> watches: full replacements, the latest ones kept when the
/// reader is slow (each says with <see cref="FleetSessionDisplay.HasGap"/> whether revisions were dropped before it).
/// </summary>
public sealed class FleetSessionWatch : IAsyncDisposable
{
    /// <summary>How many replacements wait for a slow reader; older ones are dropped.</summary>
    public const int Capacity = 8;

    private readonly Channel<FleetSessionDisplay> _updates = Channel.CreateBounded<FleetSessionDisplay>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
    });

    private readonly FleetNodeClient _client;

    internal FleetSessionWatch(string watchId, string sessionId, FleetNodeClient client)
    {
        WatchId = watchId;
        SessionId = sessionId;
        _client = client;
    }

    /// <summary>Gets the id of the watch.</summary>
    public string WatchId { get; }

    /// <summary>Gets the session.</summary>
    public string SessionId { get; }

    /// <summary>Gets why the node ended the watch (<c>closed</c>, <c>failed</c>, <c>private</c>, <c>forbidden</c>), or null while it runs or when it was disposed.</summary>
    public string? EndReason { get; private set; }

    /// <summary>Gets the replacements, until the watch ends.</summary>
    public ChannelReader<FleetSessionDisplay> Updates => _updates.Reader;

    internal void Post(FleetSessionDisplay display) => _updates.Writer.TryWrite(display);

    internal void Complete(string? reason = null)
    {
        EndReason ??= reason;
        _updates.Writer.TryComplete();
    }

    /// <summary>Stops the watch on the node.</summary>
    /// <returns>A task that completes once the node was told.</returns>
    public ValueTask DisposeAsync() => new(_client.UnwatchAsync(this));
}
