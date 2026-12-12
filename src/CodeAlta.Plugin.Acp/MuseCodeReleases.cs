using System.Text.Json;
using CodeAlta.Acp;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Acp;

/// <summary>Looks up the size and digest of the Muse Code binary named by the registry.</summary>
internal sealed class MuseCodeReleases(HttpClient httpClient, Logger? logger)
{
    private static readonly Uri StableChannel = new("https://api.meta.ai/muse-code/channels/muse-stable");

    public static bool Serves(AcpRegistryAgentManifest entry) => string.Equals(entry.Id, "muse-code", StringComparison.OrdinalIgnoreCase);

    // Unlike Antigravity, the registry already names the right program. Keep its version, arguments and environment,
    // and never apply the checksum of a newer stable build to a different download.
    public async Task<AcpAgentRelease> ResolveAsync(AcpAgentRelease release, Uri download, string target, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var channel = await ReadAsync(StableChannel, timeout.Token).ConfigureAwait(false);
            if (AcpJson.GetString(channel.RootElement, "version") is { Length: > 0 } version &&
                Uri.TryCreate(AcpJson.GetString(channel.RootElement, "manifest_url"), UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps)
            {
                using var manifest = await ReadAsync(address, timeout.Token).ConfigureAwait(false);
                var root = manifest.RootElement;
                if (AcpJson.GetString(root, "version") == version &&
                    string.Equals(AcpJson.GetString(root, "checksum_algorithm"), "sha256", StringComparison.OrdinalIgnoreCase) &&
                    AcpJson.TryGetObject(root, "artifacts", out var artifacts) &&
                    AcpJson.TryGetObject(artifacts, GetPlatform(target), out var artifact) &&
                    Uri.TryCreate(AcpJson.GetString(artifact, "url"), UriKind.Absolute, out var url) && url == download &&
                    AcpJson.GetString(artifact, "checksum") is { Length: 64 } checksum && checksum.All(char.IsAsciiHexDigit) &&
                    AcpJson.GetInt64(artifact, "size") is > 0 and var size)
                {
                    if (release.Sha256 is not null && !string.Equals(release.Sha256, checksum, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The Muse Code release and the ACP registry disagree on the SHA-256 of the download.");
                    }

                    return release with { Sha256 = checksum, Size = size };
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger?.Info($"The Muse Code release manifest could not be read: {ex.Message}");
        }

        // The channel may be ahead of the registry or unavailable. Only fall back to a pinned registry download.
        return release.Sha256 is not null ? release : throw new InvalidOperationException(
            "The Muse Code release could not be verified and the ACP registry has no checksum. Refresh the registry and try again.");
    }

    internal static string GetPlatform(string target) => target switch
    {
        "windows-x86_64" => "x86_windows",
        "windows-aarch64" => "aarch64_windows",
        "darwin-x86_64" => "x86_macos",
        "darwin-aarch64" => "aarch64_macos",
        "linux-x86_64" => "x86_linux",
        "linux-aarch64" => "aarch64_linux",
        _ => throw new PlatformNotSupportedException($"Muse Code does not support '{target}'."),
    };

    private async Task<JsonDocument> ReadAsync(Uri uri, CancellationToken cancellationToken)
    {
        await using var stream = await httpClient.GetStreamAsync(uri, cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
