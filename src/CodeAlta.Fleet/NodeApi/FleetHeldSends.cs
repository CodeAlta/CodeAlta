using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.IO;

namespace CodeAlta.Fleet.NodeApi;

/// <summary>A send of the node API that a budget holds until its owner continues it: what is sent then, kept across restarts.</summary>
/// <param name="RunId">The retry key of the send, which the runtime knows it by.</param>
/// <param name="SessionId">The session.</param>
/// <param name="Text">The prompt.</param>
/// <param name="Title">What the run is, for the owner on this machine.</param>
/// <param name="Nonce">The nonce of the hold the server records, asked again with the same run after a restart.</param>
/// <param name="ProviderKey">The provider of the selection of the send; null for none.</param>
/// <param name="AgentPromptId">The agent prompt of the selection; null for none.</param>
/// <param name="ModelId">The model of the selection; null for the session's.</param>
/// <param name="ReasoningEffort">The reasoning effort of the selection; null for the session's.</param>
/// <param name="HeldAt">When it was held.</param>
internal sealed record FleetHeldSend(string RunId, string SessionId, string Text, string? Title, string Nonce, string? ProviderKey, string? AgentPromptId, string? ModelId,
    string? ReasoningEffort, DateTimeOffset HeldAt)
{
    /// <summary>Session copies kept through a seat or budget wait.</summary>
    public FleetStoredAttachment[]? Attachments { get; init; }

    /// <summary>Gets the run the budgets admit when it is not the retry key: the session, for the first prompt of a new session.</summary>
    public string? BudgetRunId { get; init; }

    /// <summary>Gets the script operation that waits for this first prompt to settle, including while it waits for a seat.</summary>
    public Guid? ScriptOperationId { get; init; }

    /// <summary>Gets the permission mode chosen for this prompt; null keeps the session's mode.</summary>
    public string? PermissionMode { get; init; }

    /// <summary>
    /// Gets why it waits: null for a budget that holds it until its owner continues it (its session waits for a person), or
    /// <see cref="QueueReason"/> for a seat of the machine (its session waits for its turn, for nobody).
    /// </summary>
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>The reason of a send that waits for a seat of the machine (<see cref="FleetSessionSeats"/>).</summary>
    public const string QueueReason = "queue";

    /// <summary>Gets whether it waits for a seat of the machine, not for a person.</summary>
    [JsonIgnore]
    public bool IsQueued => Reason == QueueReason;

    /// <summary>Gets the run the hold is bound to, asked again with the same nonce after a restart.</summary>
    [JsonIgnore]
    public string HoldId => ScriptOperationId?.ToString("N") ?? BudgetRunId ?? RunId;
}

/// <summary>
/// The sends a budget holds (<c>doc/fleet/observability.md</c>, budgets and alerts), kept in the fleet folder of the node before
/// the node answers that a send waits: a restart takes them again, and their sessions wait for a person meanwhile (they do not
/// move). One writer: the node service. A prompt may hold the value of a secret a person pasted: its text and its title are kept
/// protected as the secrets of the machine are (<see cref="CodeAlta.Catalog.Secrets.LocalSecretStore.ProtectText"/>), never in clear.
/// </summary>
internal sealed class FleetHeldSends
{
    /// <summary>The most sends held at once: one more is refused before the node answers that it waits.</summary>
    internal const int MaximumKept = 512;

    private readonly string _path;
    private readonly CodeAlta.Catalog.Secrets.LocalSecretStore _protection;
    private readonly Lock _gate = new();
    private ImmutableDictionary<string, FleetHeldSend>? _sends;
    // The sends as the file keeps them, their text and title protected: each one is protected once, when it is added.
    private ImmutableDictionary<string, FleetHeldSend> _written = ImmutableDictionary.Create<string, FleetHeldSend>(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="FleetHeldSends"/> class.</summary>
    /// <param name="path">The file of the sends.</param>
    /// <param name="protection">The store of the machine, whose protection the texts of the sends are kept with.</param>
    public FleetHeldSends(string path, CodeAlta.Catalog.Secrets.LocalSecretStore protection)
    {
        _path = path;
        _protection = protection;
    }

    /// <summary>
    /// Gets how many sends are held that this machine cannot open now (its protected store is away, or holds another key): they stay
    /// in the file as they were written, their sessions wait, and each listing tries to open them again. Counting them opens none:
    /// one that opens now is given by the next listing, to the reader that takes it.
    /// </summary>
    public int Blocked
    {
        get
        {
            lock (_gate)
            {
                var opened = _sends ?? Load();
                return _written.Keys.Count(holdId => !opened.ContainsKey(holdId));
            }
        }
    }

    /// <summary>
    /// Gets the sessions whose send waits for a person (a budget holds it), those of the sends this machine cannot open now
    /// included; a send that waits for a seat of the machine waits for nobody, and is not counted.
    /// </summary>
    public IReadOnlyCollection<string> SessionIds
    {
        get
        {
            lock (_gate)
            {
                // Those of an earlier file not protected yet too: held all the same.
                var opened = Load();
                return [.. _written.Values.Concat(opened.Values).Where(static send => !send.IsQueued).Select(static send => send.SessionId).Distinct(StringComparer.OrdinalIgnoreCase)];
            }
        }
    }

    /// <summary>Lists the sends that wait.</summary>
    public IReadOnlyList<FleetHeldSend> List()
    {
        lock (_gate) return [.. Load().Values.OrderBy(static send => send.HeldAt)];
    }

    /// <summary>
    /// Reads, at one time, the sends that wait and open now, and the runs of every send held, those this machine cannot open now
    /// included: a send another reader opens after it is among the runs held, never taken for one that is not there.
    /// </summary>
    public FleetHeldSendsSnapshot Snapshot()
    {
        lock (_gate)
        {
            var opened = Load();
            return new FleetHeldSendsSnapshot([.. opened.Values.OrderBy(static send => send.HeldAt)], [.. _written.Keys.Union(opened.Keys, StringComparer.Ordinal)]);
        }
    }

    /// <summary>Keeps a send that waits, written before the node says it waits.</summary>
    /// <exception cref="IOException">It could not be written.</exception>
    /// <exception cref="CodeAlta.Catalog.Secrets.SecretStoreUnavailableException">The protected store of the machine cannot protect it.</exception>
    /// <exception cref="FleetHeldSendsFullException">The node holds <see cref="MaximumKept"/> sends already: none is evicted for it.</exception>
    public void Add(FleetHeldSend send)
    {
        lock (_gate)
        {
            var known = Load();
            // Every send held counts, those this machine cannot open now and those of an earlier file not protected yet too.
            var held = _written.Keys.Union(known.Keys, StringComparer.Ordinal).Count();
            if (!_written.ContainsKey(send.HoldId) && !known.ContainsKey(send.HoldId) && held >= MaximumKept) throw new FleetHeldSendsFullException(held);
            Save(known.SetItem(send.HoldId, send), _written.SetItem(send.HoldId, Protect(send)));
        }
    }

    // A send the machine cannot open still belongs to the session. Called with new work for it excluded by the runtime.
    internal bool HasSendFor(string sessionId)
    {
        lock (_gate)
        {
            var opened = Load();
            return _written.Values.Concat(opened.Values).Any(send => string.Equals(send.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Forgets a send by the run its hold is bound to (<see cref="FleetHeldSend.HoldId"/>): sent, stopped, or of a session that is gone.</summary>
    public void Remove(string holdId)
    {
        lock (_gate)
        {
            var sends = Load();
            if (!sends.ContainsKey(holdId) && !_written.ContainsKey(holdId)) return;
            try { Save(sends.Remove(holdId), _written.Remove(holdId)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Taken again at the next start, where its retry key makes it a replay of what was sent.
            }
        }
    }

    private ImmutableDictionary<string, FleetHeldSend> Load()
    {
        if (_sends is { } known)
        {
            if (_written.Count == known.Count && known.Keys.All(_written.ContainsKey)) return known;
            known = _sends = OpenBlocked(known);
            // Sends of an earlier file not protected yet (the store was away): protected, and the file in clear replaced, once they can be.
            if (known.Keys.Any(holdId => !_written.ContainsKey(holdId)))
            {
                try
                {
                    Save(known, _written);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
                    or CodeAlta.Catalog.Secrets.SecretStoreUnavailableException)
                {
                    // Still not: they stay held, as read, and are protected at a next reading.
                }
            }

            return _sends;
        }
        var sends = ImmutableDictionary.CreateBuilder<string, FleetHeldSend>(StringComparer.Ordinal);
        var written = ImmutableDictionary.CreateBuilder<string, FleetHeldSend>(StringComparer.Ordinal);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(_path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            _written = written.ToImmutable();
            return _sends = sends.ToImmutable();
        }

        try
        {
            if (IsList(bytes))
            {
                // The file of an earlier version: its sends in clear. They are still held, protected now, and the file in clear is
                // replaced; a machine that cannot protect them yet keeps them held, and the file as it is, until it can.
                var legacy = JsonSerializer.Deserialize(bytes, FleetHeldSendsJsonContext.Default.ListFleetHeldSend) ?? [];
                foreach (var send in legacy.Where(static send => send is { RunId.Length: > 0, SessionId.Length: > 0, Text.Length: > 0, Nonce.Length: > 0 }))
                    sends[send.HoldId] = send;
                try
                {
                    foreach (var send in sends.Values) written[send.HoldId] = Protect(send);
                    Save(sends.ToImmutable(), written.ToImmutable());
                    return _sends!;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
                    or CodeAlta.Catalog.Secrets.SecretStoreUnavailableException)
                {
                    _written = ImmutableDictionary.Create<string, FleetHeldSend>(StringComparer.Ordinal);
                    return _sends = sends.ToImmutable();
                }
            }

            var read = JsonSerializer.Deserialize(bytes, FleetHeldSendsJsonContext.Default.FleetHeldSendsDocument)?.Sends ?? [];
            foreach (var send in read.Where(static send => send is { RunId.Length: > 0, SessionId.Length: > 0, Text.Length: > 0, Nonce.Length: > 0 }))
            {
                // Kept in the file whether this machine opens it or not: a send it cannot open now (its protected store is away) is
                // not sent, and not lost either.
                written[send.HoldId] = send;
                try
                {
                    sends[send.HoldId] = send with { Text = _protection.UnprotectText(send.Text), Title = send.Title is { } title ? _protection.UnprotectText(title) : null };
                }
                catch (Exception exception) when (exception is FormatException or InvalidDataException or CodeAlta.Catalog.Secrets.SecretStoreUnavailableException)
                {
                    // What cannot be read is not sent, and cannot leak.
                }
            }
        }
        catch (JsonException)
        {
            // A file that does not read is kept aside for the owner of the machine, never overwritten by the next send held.
            try { File.Move(_path, _path + ".unreadable-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), overwrite: false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Left where it is: nothing is written over it until it can be moved.
                throw new IOException($"The sends held in '{_path}' do not read and could not be kept aside.", exception);
            }

            sends.Clear();
            written.Clear();
        }

        _written = written.ToImmutable();
        return _sends = sends.ToImmutable();
    }

    // Tries again to open the sends this machine could not open: those that open now are held as the others.
    private ImmutableDictionary<string, FleetHeldSend> OpenBlocked(ImmutableDictionary<string, FleetHeldSend> opened)
    {
        foreach (var (holdId, send) in _written)
        {
            if (opened.ContainsKey(holdId)) continue;
            try
            {
                opened = opened.SetItem(holdId, send with { Text = _protection.UnprotectText(send.Text), Title = send.Title is { } title ? _protection.UnprotectText(title) : null });
            }
            catch (Exception exception) when (exception is FormatException or InvalidDataException or CodeAlta.Catalog.Secrets.SecretStoreUnavailableException)
            {
                // Still blocked: tried again at the next reading.
            }
        }

        return opened;
    }

    // The protected form of a send, as the file keeps it.
    private FleetHeldSend Protect(FleetHeldSend send)
        => send with { Text = _protection.ProtectText(send.Text), Title = send.Title is { } title ? _protection.ProtectText(title) : null };

    // Whether a file is the list an earlier version wrote, not the document of this one.
    private static bool IsList(ReadOnlySpan<byte> bytes)
    {
        var text = bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes[3..] : bytes;
        foreach (var b in text)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
            return b == (byte)'[';
        }

        return false;
    }

    private void Save(ImmutableDictionary<string, FleetHeldSend> sends, ImmutableDictionary<string, FleetHeldSend> written)
    {
        // A send held but not protected yet (taken from the file of an earlier version while the protected store was away) is
        // protected now: none is dropped from the file.
        foreach (var (holdId, send) in sends)
        {
            if (!written.ContainsKey(holdId)) written = written.SetItem(holdId, Protect(send));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        SafeFile.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(new FleetHeldSendsDocument { Sends = [.. written.Values] },
            FleetHeldSendsJsonContext.Default.FleetHeldSendsDocument));
        _sends = sends;
        _written = written;
    }
}

/// <summary>The sends held at one time (<see cref="FleetHeldSends.Snapshot"/>).</summary>
/// <param name="Opened">The sends that wait and open now, the oldest first.</param>
/// <param name="HoldIds">The runs of every send held (<see cref="FleetHeldSend.HoldId"/>), those that do not open now included.</param>
internal sealed record FleetHeldSendsSnapshot(IReadOnlyList<FleetHeldSend> Opened, IReadOnlyCollection<string> HoldIds);

/// <summary>Thrown when the node holds as many sends as it keeps: the send is refused, none already held is evicted.</summary>
internal sealed class FleetHeldSendsFullException : InvalidOperationException
{
    public FleetHeldSendsFullException(int count)
        : base($"The node already holds {count} sends for their budgets: no more is held until one is continued or stopped.")
    {
    }
}

// The file of the sends: their text and title protected.
internal sealed class FleetHeldSendsDocument
{
    [JsonPropertyName("format")]
    public int Format { get; set; } = 2;

    [JsonPropertyName("sends")]
    public List<FleetHeldSend> Sends { get; set; } = [];
}

[JsonSerializable(typeof(FleetHeldSendsDocument))]
[JsonSerializable(typeof(List<FleetHeldSend>))]
internal sealed partial class FleetHeldSendsJsonContext : JsonSerializerContext;
