using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Browser.Discovery;
using CodeAlta.Core.IO;
using CodeAlta.NativeEngines;

namespace CodeAlta.Plugin.Browser;

internal sealed record ChromeDownloadStatus(string Version, long Size, string? InstalledVersion, string? Stable, bool NewerStable);
internal sealed record ChromeDownloadProgress(long Received, bool Installing, string? Error = null);

/// <summary>Owned by the host. Only the settings canvas can request a download; discovery never contacts Google.</summary>
internal sealed class ChromeForTestingInstaller(string root, ChromeForTesting asset, HttpMessageHandler? handler = null)
{
    private volatile Version? _stable;

    public ChromeDownloadStatus Status
    {
        get
        {
            var stable = _stable;
            var pinned = Version.Parse(ChromeForTesting.Version);
            Version? installed = null;
            try { installed = asset.Installed(asset.DirectoryOf(root)) ? pinned : OlderVersions().Max(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            return new(ChromeForTesting.Version, asset.Size, installed?.ToString(), stable?.ToString(), stable > pinned);
        }
    }

    // Only the current pin runs. A copy left by an earlier release is offered for update or removal.
    private IEnumerable<Version> OlderVersions()
    {
        if (!Directory.Exists(root)) yield break;
        var pinned = Version.Parse(ChromeForTesting.Version);
        foreach (var directory in new DirectoryInfo(root).EnumerateDirectories())
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) == 0 && Version.TryParse(directory.Name, out var version)
                && version.Revision >= 0 && version < pinned && directory.Name == version.ToString()
                && asset.Installed(Path.Combine(directory.FullName, asset.Platform))) yield return version;
        }
    }

    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        using var downloads = new PinnedDownloader(handler, null);
        var bytes = await downloads.ReadAsync(ChromeForTesting.Manifest, 128 * 1024, cancellationToken).ConfigureAwait(false);
        _stable = ReadStable(bytes);
    }

    internal static Version ReadStable(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("channels", out var channels)
            && channels.ValueKind == JsonValueKind.Object && channels.TryGetProperty("Stable", out var stable)
            && stable.ValueKind == JsonValueKind.Object && stable.TryGetProperty("version", out var value)
            && value.ValueKind == JsonValueKind.String && Version.TryParse(value.GetString(), out var version) && version.Revision >= 0)
            return version;

        throw new InvalidDataException("The Stable version is missing.");
    }

    // A stream outlives the time limit of a single call. Closing it (Cancel, or closing Settings) stops the
    // producer too, leaving the verified zip or the resumable .part file for the next attempt.
    public async IAsyncEnumerable<ChromeDownloadProgress> DownloadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var updates = Channel.CreateBounded<ChromeDownloadProgress>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        var install = InstallAsync(updates.Writer, cancellation.Token);
        try
        {
            await foreach (var item in updates.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return item;
        }
        finally
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            await install.ConfigureAwait(false);
        }
    }

    private async Task InstallAsync(ChannelWriter<ChromeDownloadProgress> writer, CancellationToken token)
    {
        try
        {
            using var guard = LockCache();
            var target = asset.DirectoryOf(root);
            if (!asset.Installed(target))
            {
                // Invalidate a marker left behind when the executable was removed separately.
                if (Directory.Exists(target)) File.Delete(Path.Combine(target, ChromeForTesting.Marker));
                using var downloads = new PinnedDownloader(handler, null);
                var file = new PinnedFile(asset.Folder + ".zip", asset.Size, asset.Sha256);
                // PinnedDownloader trusts the length of a completed file left by a canceled extraction.
                // Recheck that zip before allowing it to supply a program.
                var cached = Path.Combine(target + ".partial", file.Name);
                if (File.Exists(cached) && !await PinnedDownloader.VerifyAsync(cached, file, token).ConfigureAwait(false))
                {
                    File.Delete(cached);
                    throw new PinnedDownloadException("checksum");
                }

                await downloads.InstallFolderAsync(target, ChromeForTesting.Marker, [(file, asset.Address)],
                    (directory, ct) => ExtractAsync(directory, file.Name, ct), Encoding.UTF8.GetBytes(asset.Sha256),
                    new Progress(writer, asset.Size), token).ConfigureAwait(false);
            }

            RemoveOlderVersions();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (PinnedDownloadException exception) { writer.TryWrite(new(0, false, exception.Code)); }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException) { writer.TryWrite(new(0, false, "network")); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException) { writer.TryWrite(new(0, false, "disk")); }
        finally { writer.TryComplete(); }
    }

    private async Task ExtractAsync(string directory, string name, CancellationToken token)
    {
        var path = Path.Combine(directory, name);
        var folder = Path.Combine(directory, asset.Folder);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        using (var zip = ZipFile.OpenRead(path))
        {
            // Extract to a clean tree. ZipFile rejects paths outside it and restores Unix permissions.
            if (zip.Entries.Any(entry => !entry.FullName.StartsWith(asset.Folder + "/", StringComparison.Ordinal)
                || entry.FullName.Contains('\\') || entry.FullName.Split('/').Contains(".."))) throw new InvalidDataException();
            await zip.ExtractToDirectoryAsync(directory, token).ConfigureAwait(false);

            // The framework of the macOS app has relative symlinks. ZipFile writes their targets as plain text.
            // Recreate them last, never extracting through a link.
            if (OperatingSystem.IsMacOS())
            {
                foreach (var entry in zip.Entries.Where(static entry => (entry.ExternalAttributes >>> 28) == 10))
                {
                    var link = Path.Combine(directory, entry.FullName);
                    var relative = await File.ReadAllTextAsync(link, token).ConfigureAwait(false);
                    if (Path.IsPathRooted(relative) || relative.Split('/').Contains("..")) throw new InvalidDataException();
                    File.Delete(link);
                    File.CreateSymbolicLink(link, relative);
                }
            }
        }

        if (!File.Exists(asset.Executable(directory))) throw new InvalidDataException();
        File.Delete(path);
    }

    public void Remove()
    {
        using var guard = LockCache();
        var target = asset.DirectoryOf(root);
        if (Directory.Exists(target)) Delete(target);
        if (Directory.Exists(target + ".partial")) Directory.Delete(target + ".partial", recursive: true);
        if (Directory.Exists(target + ".removing")) Directory.Delete(target + ".removing", recursive: true);
        RemoveOlderVersions();
    }

    private void RemoveOlderVersions()
    {
        foreach (var version in OlderVersions()) Delete(Path.Combine(root, version.ToString(), asset.Platform));
    }

    private static void Delete(string directory)
    {
        // Move it out of discovery before deleting any file. If Windows has the program open the move fails intact.
        var removing = directory + ".removing";
        if (Directory.Exists(removing)) Directory.Delete(removing, recursive: true);
        Directory.Move(directory, removing);
        Directory.Delete(removing, recursive: true);
    }

    private FileStream LockCache()
    {
        Directory.CreateDirectory(root);
        return LockFile.TryAcquire(Path.Combine(root, ".lock"), out var held) ? held : throw new PinnedDownloadException("busy_elsewhere");
    }

    private sealed class Progress(ChannelWriter<ChromeDownloadProgress> writer, long size) : IPinnedDownloadProgress
    {
        private long _received;
        private long _percent = -1;

        public void Received(long bytes)
        {
            _received += bytes;
            var percent = _received * 100 / size;
            if (percent == _percent) return;
            _percent = percent;
            writer.TryWrite(new(_received, false));
        }

        public void Checking(PinnedFile file) => writer.TryWrite(new(size, true));
    }
}
