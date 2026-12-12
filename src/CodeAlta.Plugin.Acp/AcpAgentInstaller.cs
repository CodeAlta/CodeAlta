using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Acp;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Acp;

/// <summary>What starts an agent installed from the registry.</summary>
/// <param name="Command">The executable: a full path, or a package runner on <c>PATH</c>.</param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="Environment">The environment variables the registry sets for it.</param>
/// <param name="Distribution">How it runs: <c>binary</c>, <c>npx</c> or <c>uvx</c>.</param>
internal sealed record AcpInstalledAgent(string Command, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, string Distribution);

/// <summary>The marker of a folder an agent was installed in: it is complete once the marker is written.</summary>
internal sealed class AcpInstallMarker
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("command")]
    public string Command { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }
}

/// <summary>
/// Installs the agents of the ACP registry: a binary is downloaded into the cache shared by the normal and the
/// developer instance (<c>~/.alta/cache/acp/agents/&lt;id&gt;/&lt;version&gt;/&lt;target&gt;</c>), and checked against
/// its release checksum when available; an agent that runs through <c>npx</c> or <c>uvx</c> needs nothing
/// installed, the runner fetches it at its first start.
/// </summary>
internal sealed class AcpAgentInstaller(string root, HttpClient httpClient, Logger? logger = null)
{
    private const string MarkerFile = "acp-install.json";

    /// <summary>Gets what an entry of the registry runs with on this computer, or why it cannot run here.</summary>
    public static (PluginProviderCatalogInstallKind Kind, string Distribution, string? Unavailable) Describe(AcpRegistryAgentManifest manifest)
    {
        string? target;
        try
        {
            target = AcpInstallResolver.GetCurrentTargetId();
        }
        catch (PlatformNotSupportedException)
        {
            target = null;
        }

        if (target is not null && manifest.Distribution.Binary?.ContainsKey(target) == true)
        {
            return (PluginProviderCatalogInstallKind.Download, "binary", null);
        }

        if (manifest.Distribution.Npx is not null)
        {
            return (PluginProviderCatalogInstallKind.PackageRunner, "npx",
                AcpCommandLocator.FindCommandPath("npx") is null ? "Needs npx: install Node.js." : null);
        }

        if (manifest.Distribution.Uvx is not null)
        {
            return (PluginProviderCatalogInstallKind.PackageRunner, "uvx",
                AcpCommandLocator.FindCommandPath("uvx") is null ? "Needs uvx: install uv." : null);
        }

        return (PluginProviderCatalogInstallKind.Download, "binary", "Not available for this system.");
    }

    /// <summary>Installs the release of an agent, or finds it installed, and returns what starts it.</summary>
    /// <exception cref="InvalidOperationException">The agent cannot be installed on this computer, the download failed, or it is not the one its release names.</exception>
    public async Task<AcpInstalledAgent> InstallAsync(AcpAgentRelease release, IProgress<PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(progress);
        var manifest = release.Manifest;
        var (kind, distribution, unavailable) = Describe(manifest);
        if (unavailable is not null)
        {
            throw new InvalidOperationException($"{manifest.Name} cannot be added: {unavailable}");
        }

        if (kind == PluginProviderCatalogInstallKind.PackageRunner)
        {
            var package = distribution == "npx" ? manifest.Distribution.Npx! : manifest.Distribution.Uvx!;
            List<string> arguments = distribution == "npx" ? ["--yes", package.Package] : [package.Package];
            arguments.AddRange(package.Arguments ?? []);
            progress.Report(new PluginProviderInstallProgress($"{manifest.Name} runs through {distribution}: it is fetched at its first start."));
            return new AcpInstalledAgent(distribution, arguments, package.EnvironmentVariables ?? new Dictionary<string, string>(), distribution);
        }

        var target = AcpInstallResolver.GetCurrentTargetId();
        var binary = manifest.Distribution.Binary![target];
        var folder = Path.Combine(root, Sanitize(manifest.Id), Sanitize(manifest.Version), target);
        var command = ResolveCommand(folder, binary.Command);
        if (await IsInstalledAsync(folder, command, manifest, binary, target, cancellationToken).ConfigureAwait(false))
        {
            return new AcpInstalledAgent(command, binary.Arguments ?? [], binary.EnvironmentVariables ?? new Dictionary<string, string>(), "binary");
        }

        var partial = folder + ".partial";
        Directory.CreateDirectory(partial);
        FileStream? lockFile;
        try
        {
            lockFile = new FileStream(Path.Combine(partial, "install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException($"{manifest.Name} is being installed by another instance of CodeAlta: try again once it is done.");
        }

        using (lockFile)
        {
            var archiveUri = new Uri(binary.Archive, UriKind.Absolute);
            var archive = Path.Combine(partial, Path.GetFileName(archiveUri.LocalPath) is { Length: > 0 } name ? name : "agent.download");
            if (release.Sha256 is null && binary.Sha256 is not null)
            {
                release = release with { Sha256 = binary.Sha256 };
            }

            if (MuseCodeReleases.Serves(manifest))
            {
                release = await new MuseCodeReleases(httpClient, logger).ResolveAsync(release, archiveUri, target, cancellationToken).ConfigureAwait(false);
            }

            await DownloadAsync(archiveUri, archive, release, progress, cancellationToken).ConfigureAwait(false);

            progress.Report(new PluginProviderInstallProgress($"Extracting {manifest.Name}…"));
            var content = Path.Combine(partial, "content");
            if (Directory.Exists(content))
            {
                Directory.Delete(content, recursive: true);
            }

            Directory.CreateDirectory(content);
            await ExtractAsync(archive, content, binary.Command, cancellationToken).ConfigureAwait(false);
            var extracted = ResolveCommand(content, binary.Command);
            if (!File.Exists(extracted))
            {
                throw new InvalidOperationException($"The archive of {manifest.Name} has no '{binary.Command}'.");
            }

            var marker = new AcpInstallMarker { Id = manifest.Id, Version = manifest.Version, Command = binary.Command };
            await using (var file = File.OpenRead(extracted))
            {
                if (!HasValidHeader(file, target, binary))
                {
                    throw new InvalidOperationException($"The download of {manifest.Name} does not contain a valid executable for {target}.");
                }

                marker.Size = file.Length;
                marker.Sha256 = await HashCommandAsync(file, cancellationToken).ConfigureAwait(false);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(extracted, File.GetUnixFileMode(extracted) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            // Publish the command and its marker together by moving the staged directory below.
            File.WriteAllBytes(Path.Combine(content, MarkerFile), JsonSerializer.SerializeToUtf8Bytes(marker, AcpPluginJsonContext.Default.AcpInstallMarker));
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
            Directory.Move(content, folder);
        }

        try
        {
            Directory.Delete(partial, recursive: true);
        }
        catch (IOException)
        {
            // Removed with the next installation.
        }

        return new AcpInstalledAgent(command, binary.Arguments ?? [], binary.EnvironmentVariables ?? new Dictionary<string, string>(), "binary");
    }

    private static async Task<bool> IsInstalledAsync(string folder, string command, AcpRegistryAgentManifest manifest,
        AcpRegistryBinaryPackage binary, string target, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await SafeFile.ReadAllBytesAsync(Path.Combine(folder, MarkerFile), cancellationToken).ConfigureAwait(false);
            if (bytes is null || JsonSerializer.Deserialize(bytes, AcpPluginJsonContext.Default.AcpInstallMarker) is not { } marker ||
                marker.Id != manifest.Id || marker.Version != manifest.Version || marker.Command != binary.Command)
            {
                return false;
            }

            await using var file = File.OpenRead(command);
            if ((marker.Size is { } size && size != file.Length) || !HasValidHeader(file, target, binary))
            {
                return false;
            }

            // Old markers have neither field. Never trust even those on existence alone.
            return marker.Sha256 is null ||
                string.Equals(marker.Sha256, await HashCommandAsync(file, cancellationToken).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static async Task<string> HashCommandAsync(FileStream file, CancellationToken cancellationToken)
    {
        file.Position = 0;
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
    }

    private static bool HasValidHeader(FileStream file, string target, AcpRegistryBinaryPackage binary)
    {
        Span<byte> header = stackalloc byte[512];
        header = header[..file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false)];
        // Some Windows packages (Cursor) ship a .cmd launcher inside a zip, not a PE executable.
        if (target.StartsWith("windows-", StringComparison.Ordinal) && binary.Command.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) &&
            new Uri(binary.Archive).LocalPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return !header.IsEmpty && !IsHtml(header);
        }

        return HasExecutableSignature(header, target, binary.Command);
    }

    internal static bool HasExecutableSignature(ReadOnlySpan<byte> header, string target, string command)
    {
        if (target.StartsWith("windows-", StringComparison.Ordinal) || command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return header.StartsWith("MZ"u8);
        }

        if (header.StartsWith("#!"u8))
        {
            return true;
        }

        if (target.StartsWith("linux-", StringComparison.Ordinal))
        {
            return header.StartsWith("\u007fELF"u8);
        }

        return target.StartsWith("darwin-", StringComparison.Ordinal) && header.Length >= 4 &&
            BinaryPrimitives.ReadUInt32BigEndian(header) is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;
    }

    private static bool IsHtml(ReadOnlySpan<byte> header)
    {
        var text = Encoding.UTF8.GetString(header).AsSpan().TrimStart('\uFEFF').TrimStart();
        return text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private async Task DownloadAsync(Uri uri, string path, AcpAgentRelease release, IProgress<PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
    {
        var name = release.Manifest.Name;
        try
        {
            using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"The download of {name} returned HTML instead of an agent.");
            }

            var total = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[81920];
            var read = await source.ReadAtLeastAsync(buffer.AsMemory(0, 512), 512, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (IsHtml(buffer.AsSpan(0, read)))
            {
                throw new InvalidOperationException($"The download of {name} returned HTML instead of an agent.");
            }

            if (mediaType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true && !buffer.AsSpan(0, read).StartsWith("#!"u8))
            {
                throw new InvalidOperationException($"The download of {name} returned {mediaType} instead of an agent.");
            }

            using var sha512 = release.Sha512 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            using var sha256 = release.Sha256 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var destination = File.Create(path);
            long received = 0;
            var reported = DateTimeOffset.MinValue;
            while (read > 0)
            {
                sha512?.AppendData(buffer, 0, read);
                sha256?.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                if (DateTimeOffset.UtcNow - reported > TimeSpan.FromMilliseconds(150))
                {
                    reported = DateTimeOffset.UtcNow;
                    progress.Report(new PluginProviderInstallProgress($"Downloading {name}…", received, total));
                }

                read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            if (total is { } length && received != length)
            {
                throw new InvalidOperationException($"The download of {name} received {received} bytes instead of the Content-Length of {length}.");
            }

            if (release.Size is { } size && received != size)
            {
                throw new InvalidOperationException($"The download of {name} differs from its release size ({received} instead of {size} bytes).");
            }

            Verify(sha512, release.Sha512, "SHA-512");
            Verify(sha256, release.Sha256, "SHA-256");
            progress.Report(new PluginProviderInstallProgress($"Downloading {name}…", received, total ?? received));
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException)
        {
            throw new InvalidOperationException($"{name} could not be downloaded: {ex.Message}", ex);
        }
        catch (InvalidOperationException)
        {
            File.Delete(path);
            throw;
        }

        void Verify(IncrementalHash? hash, string? expected, string algorithm)
        {
            if (hash is not null && !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"The download of {name} is not the one its release names (its {algorithm} differs): nothing was installed.");
            }
        }
    }

    private static async Task ExtractAsync(string archive, string destination, string command, CancellationToken cancellationToken)
    {
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archive, destination, overwriteFiles: true);
            return;
        }

        if (archive.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || archive.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            await using var file = File.OpenRead(archive);
            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gzip, destination, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (archive.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            await TarFile.ExtractToDirectoryAsync(archive, destination, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Not an archive: the download is the executable itself.
        var target = ResolveCommand(destination, command);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(archive, target);
    }

    private static string ResolveCommand(string folder, string command)
    {
        var relative = command.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        while (relative.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            relative = relative[2..];
        }

        var path = Path.GetFullPath(Path.Combine(folder, relative));
        if (!path.StartsWith(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"The command '{command}' of the registry is outside the folder of the agent.");
        }

        return path;
    }

    private static string Sanitize(string value)
        => new([.. value.Select(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_')]);
}
