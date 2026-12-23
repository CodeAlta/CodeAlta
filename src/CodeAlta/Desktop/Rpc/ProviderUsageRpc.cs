using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Hosting;
using CodeAlta.Plugins.Abstractions;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Reads the usage of the subscription behind a configured provider (Codex, Copilot, Claude Code, Antigravity) for the Providers
/// page of Settings and for the context usage of a session: the limits of the plan, how much of each is used and
/// when each starts over.
/// </summary>
/// <remarks>
/// The provider is asked when the page asks, never on a timer, and an answer is kept for a minute so that a window
/// that is opened again does not ask again. Failures cross as status codes, never as the text of an exception.
/// </remarks>
[NeoRpcService("providerUsage", Version = 1)]
internal sealed class ProviderUsageService : IPluginProviderService, IDisposable
{
    /// <summary>How long an answer is given again without asking the provider.</summary>
    internal static readonly TimeSpan Freshness = TimeSpan.FromSeconds(60);

    /// <summary>Passive gauges across tabs and windows share this interval, including after a failed read.</summary>
    internal static readonly TimeSpan MeterFreshness = TimeSpan.FromSeconds(150);

    /// <summary>How long a failure, or an answer that was asked to be read again, is given again.</summary>
    internal static readonly TimeSpan ShortestInterval = TimeSpan.FromSeconds(5);

    /// <summary>Most limits sent for one provider.</summary>
    internal const int MaximumLimits = 16;

    private const int MaximumTextLength = 64;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan InstallReadTimeout = TimeSpan.FromMinutes(10);
    private readonly ProviderUsageOperations? _operations;
    private readonly string? _epoch;
    private readonly HttpClient? _http;
    private readonly ConfiguredProviderUsageReader? _reader;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private FrozenSet<string>? _favorites;

    internal Func<IReadOnlyList<ModelProviderDescriptor>> RegisteredProviders { get; init; } = static () => [];

    /// <summary>Receives the main window's saved preferences on connection and when the selection changes.</summary>
    [NeoRpcMethod("reportFavorites")]
    public Task<ProviderFavoritesResponse> ReportFavoritesAsync(ProviderFavoritesRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_epoch is null || request?.ExpectedEpoch != _epoch || request.Keys is not { Count: <= 256 }
            || request.Keys.Any(static key => string.IsNullOrWhiteSpace(key) || key.Length > 256))
            return Task.FromResult(new ProviderFavoritesResponse(false));

        Volatile.Write(ref _favorites, request.Keys.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
        return Task.FromResult(new ProviderFavoritesResponse(true));
    }

    /// <inheritdoc />
    public IReadOnlyList<PluginProviderInfo> List()
    {
        var favorites = Volatile.Read(ref _favorites);
        return [.. RegisteredProviders().Where(static provider => provider.IsEnabled)
            .Select(provider => new PluginProviderInfo(provider.ProviderId.Value, provider.DisplayName, favorites?.Contains(provider.ProviderId.Value)))];
    }

    /// <inheritdoc />
    public Task<ProviderUsageResponse> ReadUsageAsync(string providerKey, bool refresh = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        cancellationToken.ThrowIfCancellationRequested();
        return ReadAsync(new(_epoch, providerKey, refresh), cancellationToken);
    }

    /// <summary>Creates an unavailable service for launches without an owned host.</summary>
    internal ProviderUsageService()
    {
    }

    /// <summary>Creates the service over literal operations.</summary>
    /// <param name="operations">The configuration and reading operations.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="operations"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal ProviderUsageService(ProviderUsageOperations operations, string epoch)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        _operations = operations;
        _epoch = epoch;
    }

    /// <summary>Creates the service for an owned host.</summary>
    /// <param name="store">The configuration store of the owned global root.</param>
    /// <param name="stateRoot">The global root that holds provider credentials.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stateRoot"/> or <paramref name="epoch"/> is blank.</exception>
    internal ProviderUsageService(
        CodeAltaConfigStore store,
        string stateRoot,
        string epoch,
        Action<string>? secretIssued = null,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        var http = _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var reader = _reader = new ConfiguredProviderUsageReader(stateRoot);
        _operations = new(
            // Keep the key even when a plugin provider has no meter (for example, an ACP agent other than Antigravity).
            () => [.. store.LoadGlobalProviderDefinitions(includeDisabled: true),
                .. store.LoadGlobalExternalProviders().Select(static provider => ConfiguredProviderUsage.DescribePluginProvider(provider)
                    ?? new CodeAltaProviderDocument { ProviderKey = provider.ProviderKey })],
            (definition, cancellationToken) => reader.ReadAsync(definition, http, secretIssued, boundSecrets, cancellationToken))
        {
            ReadWithContext = (definition, definitions, cancellationToken) => reader.ReadWithSourceAsync(definition, definitions, http, secretIssued, boundSecrets, cancellationToken),
            MayInstallTool = reader.MayInstallTool,
            MayInstallToolWithContext = reader.MayInstallTool,
        };
        _epoch = epoch;
    }

    /// <summary>Reads the usage of the subscription of one configured provider.</summary>
    [NeoRpcMethod("read")]
    public async Task<ProviderUsageResponse> ReadAsync(ProviderUsageRequest request, CancellationToken cancellationToken)
    {
        var (code, key, definition, allDefinitions) = Resolve(request?.ExpectedEpoch, request?.Key);
        if (definition is null) return Empty(code, key, supported: false);
        if (!ConfiguredProviderUsage.Supports(definition.ProviderType)) return Empty("ok", key, supported: false);

        var configKey = (definition.ProviderType, definition.CodexCliProvider, definition.CodexHome);
        var entry = _entries.GetOrAdd(key!, static _ => new Entry());
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _operations!.Now();
            if (entry.Response is { } kept && entry.ConfigKey == configKey)
            {
                var age = now - entry.At;
                var lifetime = request?.Passive == true ? MeterFreshness
                    : kept.Status == "ok" && request?.Refresh != true ? Freshness : ShortestInterval;
                if (age >= TimeSpan.Zero && age < lifetime) return kept;
            }

            ProviderUsageResponse response;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                var mayInstall = _operations.MayInstallToolWithContext?.Invoke(definition, allDefinitions)
                                 ?? _operations.MayInstallTool?.Invoke(definition) == true;
                // Showing the toolbar alone must not download a provider tool. A later explicit read can still install it.
                if (mayInstall && request?.Passive == true) return Empty("unavailable", key, supported: true);
                timeout.CancelAfter(mayInstall ? InstallReadTimeout : ReadTimeout);
                var result = _operations.ReadWithContext is { } readWithContext
                    ? await readWithContext(definition, allDefinitions, timeout.Token).ConfigureAwait(false)
                    : new ConfiguredProviderUsageResult(await _operations.Read(definition, timeout.Token).ConfigureAwait(false));
                response = Project(key!, result.Reading, ToolOf(definition.ProviderType), result.SourceProviderKey);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // An unreachable service, an answer of another shape, a CLI that did not answer in time.
                response = Empty("failed", key, supported: true);
            }

            (entry.Response, entry.At, entry.ConfigKey) = (response, _operations.Now(), configKey);
            return response;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _reader?.Dispose();
        _http?.Dispose();
    }

    internal static ProviderUsageResponse Project(string key, AgentSubscriptionUsageReading reading, string? tool = null, string? sourceProviderKey = null)
    {
        ArgumentNullException.ThrowIfNull(reading);
        var source = Bound(sourceProviderKey);
        if (reading.Status != AgentSubscriptionUsageReading.Ok || reading.Usage is not { } usage)
        {
            return reading.Status switch
            {
                AgentSubscriptionUsageReading.SignedOut => Empty("signed_out", key, supported: true),
                // The page names the tool that is missing, or that has to be signed in.
                AgentSubscriptionUsageReading.ToolMissing when tool is not null => Empty("tool_missing", key, supported: true) with { Tool = tool, SourceProviderKey = source },
                AgentSubscriptionUsageReading.ToolSignedOut when tool is not null => Empty("tool_signed_out", key, supported: true) with { Tool = tool, SourceProviderKey = source },
                _ => Empty("not_available", key, supported: true) with { SourceProviderKey = source },
            };
        }

        var limits = usage.Limits
            .Where(static limit => Bound(limit.Id) is not null)
            .Take(MaximumLimits)
            .Select(static limit =>
            {
                var currency = Currency(limit.Currency);
                return new ProviderUsageLimit(
                    Bound(limit.Id)!, Bound(limit.Name), Number(limit.UsedPercent, 999), limit.ResetsAt,
                    limit.WindowMinutes is > 0 and <= 60L * 24 * 366 and var minutes ? (int)minutes : null,
                    Amount(limit.Used, currency), Amount(limit.Total, currency), Bound(limit.Unit), limit.Unlimited, Amount(limit.Remaining, currency), currency);
            })
            .ToArray();
        return limits.Length == 0
            ? Empty("not_available", key, supported: true) with { SourceProviderKey = source }
            : new("ok", key, true, Bound(usage.Plan), Array.AsReadOnly(limits), usage.ObservedAt, SourceProviderKey: source);
    }

    private (string Code, string? Key, CodeAltaProviderDocument? Definition, IReadOnlyList<CodeAltaProviderDocument> AllDefinitions) Resolve(string? expectedEpoch, string? requestedKey)
    {
        if (_operations is null) return ("unavailable", null, null, []);
        if (!string.Equals(expectedEpoch, _epoch, StringComparison.Ordinal)) return ("stale_epoch", null, null, []);
        var key = requestedKey?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(key) || key.Length > 64 || !key.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            return ("invalid", null, null, []);
        try
        {
            var definitions = _operations.LoadDefinitions();
            var definition = definitions.FirstOrDefault(value => string.Equals(value.ProviderKey, key, StringComparison.OrdinalIgnoreCase));
            return definition is null ? ("unknown_provider", key, null, definitions) : ("ok", key, definition, definitions);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            return ("config_invalid", key, null, []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ("read_failed", key, null, []);
        }
    }

    private static ProviderUsageResponse Empty(string status, string? key, bool supported) => new(status, key, supported, null, [], null);

    // The tool a provider type is asked through: its own command-line program.
    private static string? ToolOf(string? providerType) => providerType switch
    {
        "codex" or "codex-cli" => "Codex CLI",
        "claude-code" => "Claude Code",
        "acp" => "Antigravity CLI",
        _ => null,
    };

    // A name of a plan or of a limit is short text without control characters; anything else is left out.
    private static string? Bound(string? value)
        => string.IsNullOrWhiteSpace(value) || value.Length > MaximumTextLength || value.Any(char.IsControl) ? null : value.Trim();

    // Whole numbers cross to the page: a percentage and a count of requests or credits need no fraction.
    private static int? Number(double? value, int maximum)
        => value is { } number && double.IsFinite(number) && number >= 0 ? (int)Math.Min(Math.Round(number), maximum) : null;

    // An amount of money keeps the fraction of its currency; a count is a whole number.
    // Parse from invariant text so .NET 11's full-precision double-to-decimal conversion preserves midpoint rounding and clean decimals.
    private static decimal? Amount(double? value, string? currency)
    {
        if (value is not { } number || !double.IsFinite(number) || number < 0)
            return null;
        var clamped = Math.Min(number, int.MaxValue);
        var exact = decimal.TryParse(clamped.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : (decimal)clamped;
        return currency is null ? Math.Round(exact, 0) : Math.Round(exact, 3) / 1.000m;
    }

    // A currency is the three letters of its ISO 4217 code; anything else is left out, and its amounts are counts.
    private static string? Currency(string? value)
        => value is { Length: 3 } && value.All(char.IsAsciiLetter) ? value.ToUpperInvariant() : null;

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ProviderUsageResponse? Response { get; set; }
        public DateTimeOffset At { get; set; }
        public (string? ProviderType, string? CodexCliProvider, string? CodexHome) ConfigKey { get; set; }
    }
}

/// <summary>The operations behind <see cref="ProviderUsageService"/>; tests supply literal callbacks.</summary>
/// <param name="LoadDefinitions">Loads the type-completed provider definitions, including disabled ones.</param>
/// <param name="Read">Asks the provider of a definition for the usage of its subscription.</param>
internal sealed record ProviderUsageOperations(
    Func<IReadOnlyList<CodeAltaProviderDocument>> LoadDefinitions,
    Func<CodeAltaProviderDocument, CancellationToken, Task<AgentSubscriptionUsageReading>> Read)
{
    /// <summary>Gets the clock that ages the answers that are kept.</summary>
    public Func<DateTimeOffset> Now { get; init; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Gets whether reading a provider's usage may need to download its pinned CLI first.</summary>
    public Func<CodeAltaProviderDocument, bool>? MayInstallTool { get; init; }

    /// <summary>Gets whether reading a provider's usage may need to download its pinned CLI first, given all configured providers.</summary>
    public Func<CodeAltaProviderDocument, IReadOnlyList<CodeAltaProviderDocument>, bool>? MayInstallToolWithContext { get; init; }

    /// <summary>Asks the provider of a definition for the usage of its subscription, given all configured providers.</summary>
    public Func<CodeAltaProviderDocument, IReadOnlyList<CodeAltaProviderDocument>, CancellationToken, Task<ConfiguredProviderUsageResult>>? ReadWithContext { get; init; }
}

/// <summary>Asks for the usage of one provider. <c>Refresh</c> asks the provider again instead of giving the answer of the last minute.</summary>
internal sealed record ProviderUsageRequest(string? ExpectedEpoch, string? Key, bool Refresh)
{
    /// <summary>A toolbar meter may use a cached answer or an installed tool, but never start an installation.</summary>
    public bool Passive { get; init; }
}

internal sealed record ProviderFavoritesRequest(string? ExpectedEpoch, IReadOnlyList<string> Keys);
internal sealed record ProviderFavoritesResponse(bool Accepted);
