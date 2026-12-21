namespace CodeAlta.Plugins.Abstractions;

/// <summary>Read-only access to the providers of CodeAlta Desktop.</summary>
public interface IPluginProviderService
{
    /// <summary>Lists enabled providers without contacting them. Empty before the host is ready or when unavailable.</summary>
    IReadOnlyList<PluginProviderInfo> List();

    /// <summary>
    /// Reads one subscription using the same cache as Settings. Set <paramref name="refresh"/> to ask again
    /// after the minimum interval of five seconds. A read can start the provider's CLI.
    /// </summary>
    /// <exception cref="ArgumentException">The provider key is blank.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled the read.</exception>
    Task<ProviderUsageResponse> ReadUsageAsync(string providerKey, bool refresh = false, CancellationToken cancellationToken = default);
}

/// <summary>A registered provider. Favorite is unknown until the window reports its preferences.</summary>
public sealed record PluginProviderInfo(string ProviderKey, string DisplayName, bool? Favorite);

/// <summary>
/// The usage of a subscription. <c>Supported</c> is false with status <c>ok</c> for a provider without
/// subscription metering. Other statuses include <c>signed_out</c>, <c>tool_missing</c>, <c>tool_signed_out</c>,
/// <c>not_available</c>, <c>failed</c> and <c>unavailable</c>. A companion CLI account is identified by
/// <c>SourceProviderKey</c> when known. <c>ObservedAt</c> is the time of the reading, including on cache hits.
/// </summary>
public sealed record ProviderUsageResponse(string Status, string? Key, bool Supported, string? Plan,
    IReadOnlyList<ProviderUsageLimit> Limits, DateTimeOffset? ObservedAt, string? Tool = null, string? SourceProviderKey = null);

/// <summary>
/// One limit, with the fields the provider reports. A window lasts <c>WindowMinutes</c> and resets at <c>ResetsAt</c>.
/// Amounts are counts in <c>Unit</c> or money in the ISO 4217 <c>Currency</c>. A missing amount is unknown.
/// </summary>
public sealed record ProviderUsageLimit(string Id, string? Name, int? UsedPercent, DateTimeOffset? ResetsAt, int? WindowMinutes,
    decimal? Used, decimal? Total, string? Unit, bool Unlimited, decimal? Remaining, string? Currency = null);

/// <summary>The provider service for a host without subscription readings.</summary>
public sealed class NoopPluginProviderService : IPluginProviderService
{
    /// <summary>Gets the shared service.</summary>
    public static NoopPluginProviderService Instance { get; } = new();

    private NoopPluginProviderService() { }

    /// <inheritdoc />
    public IReadOnlyList<PluginProviderInfo> List() => [];

    /// <inheritdoc />
    public Task<ProviderUsageResponse> ReadUsageAsync(string providerKey, bool refresh = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ProviderUsageResponse("unavailable", providerKey, false, null, [], null));
    }
}
