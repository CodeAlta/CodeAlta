using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using CodeAlta.Core.Processes;
using NuGet.Versioning;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>
/// A newer version downloaded from NuGet and installed locally into the .NET tool staging folder,
/// ready to be wired in and launched as soon as the running application exits.
/// </summary>
internal sealed record StagedDesktopUpdate(
    string Version,
    string StageRoot,
    string StagedVersionDirectory,
    string StagedLauncherPath,
    string TargetVersionDirectory,
    string? PreviousVersionDirectory,
    string LauncherPath)
{
    /// <summary>Gets whether the staged files are still present on disk and ready to be swapped in.</summary>
    internal bool ExistsOnDisk()
        => Directory.Exists(StagedVersionDirectory)
            && File.Exists(Path.Combine(StagedVersionDirectory, "project.assets.json"))
            && (File.Exists(StagedLauncherPath) || new FileInfo(StagedLauncherPath).LinkTarget is not null);
}

/// <summary>Live progress reported while downloading and locally installing an update.</summary>
/// <param name="Phase"><c>downloading</c> or <c>installing</c>.</param>
/// <param name="ReceivedBytes">Bytes downloaded so far.</param>
/// <param name="TotalBytes">Total bytes expected for the download; 0 while unknown.</param>
internal readonly record struct UpdateStageProgress(string Phase, long ReceivedBytes, long TotalBytes);

/// <summary>
/// Downloads the NuGet packages of a CodeAlta release directly (with streaming byte progress and
/// SHA-512 verification) and runs <c>dotnet tool install</c> against those local packages into the
/// SDK's <c>.store/.stage/</c> folder while the application keeps running.
/// </summary>
internal sealed class DesktopUpdateStager
{
    /// <summary>Default NuGet v3 service index for published CodeAlta packages.</summary>
    internal static readonly Uri NuGetOrgServiceIndex = new("https://api.nuget.org/v3/index.json");

    /// <summary>Maximum accepted size of a single package (1 GiB).</summary>
    internal const long MaxPackageBytes = 1024L * 1024 * 1024;

    private static readonly string[] PublishedRuntimes = ["win-x64", "win-arm64", "osx-x64", "osx-arm64", "linux-x64", "linux-arm64"];

    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResponseHeadersTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadStallTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(50);
    private const long ProgressByteStride = 128 * 1024;

    private readonly string _packageId;
    private readonly string _dataRoot;
    private readonly string _launcherPath;
    private readonly string _dotnetPath;
    private readonly string? _runningVersionDirectory;
    private readonly string _runtimeIdentifier;
    private readonly HttpClient? _httpClient;
    private readonly Uri _serviceIndexUri;
    private readonly Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<ProcessRunResult>> _runProcess;
    private readonly bool _requireFeedHash;

    /// <summary>Initializes a stager for an installed global CodeAlta tool.</summary>
    internal DesktopUpdateStager(
        string packageId,
        string dataRoot,
        string launcherPath,
        string dotnetPath,
        string? runningVersionDirectory,
        string? runtimeIdentifier = null,
        HttpClient? httpClient = null,
        Uri? serviceIndexUri = null,
        Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<ProcessRunResult>>? runProcess = null,
        bool requireFeedHash = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(launcherPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dotnetPath);

        _packageId = packageId;
        _dataRoot = dataRoot;
        _launcherPath = launcherPath;
        _dotnetPath = dotnetPath;
        _runningVersionDirectory = runningVersionDirectory;
        _runtimeIdentifier = runtimeIdentifier ?? CurrentRuntime() ?? RuntimeInformation.RuntimeIdentifier;
        _httpClient = httpClient;
        _serviceIndexUri = serviceIndexUri ?? NuGetOrgServiceIndex;
        _runProcess = runProcess ?? ProcessRunner.RunAsync;
        _requireFeedHash = requireFeedHash;
    }

    /// <summary>
    /// Gets the portable runtime identifier matching the packages published by <c>CodeAlta.csproj</c>,
    /// or null on an unsupported OS or architecture.
    /// </summary>
    internal static string? CurrentRuntime()
    {
        if (PublishedRuntimes.Contains(RuntimeInformation.RuntimeIdentifier, StringComparer.Ordinal))
            return RuntimeInformation.RuntimeIdentifier;
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        if (architecture is null) return null;
        if (OperatingSystem.IsWindows()) return "win-" + architecture;
        if (OperatingSystem.IsMacOS()) return "osx-" + architecture;
        if (OperatingSystem.IsLinux()) return "linux-" + architecture;
        return null;
    }

    /// <summary>
    /// Extracts the running tool's version directory (<c>&lt;tools&gt;/.store/&lt;packageId&gt;/&lt;version&gt;</c>)
    /// from <paramref name="baseDirectory"/>; null when not running from a global tool store.
    /// </summary>
    internal static string? InstalledVersionDirectory(string baseDirectory, string packageId, bool windows)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        var separator = windows ? '\\' : '/';
        var normalized = windows ? baseDirectory.Replace('/', '\\') : baseDirectory;
        var marker = $"{separator}.store{separator}{packageId.ToLowerInvariant()}{separator}";
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var index = normalized.IndexOf(marker, comparison);
        if (index <= 0) return null;
        var versionStart = index + marker.Length;
        var versionEnd = normalized.IndexOf(separator, versionStart);
        var versionSegment = versionEnd < 0 ? normalized[versionStart..] : normalized[versionStart..versionEnd];
        return versionSegment.Length == 0 ? null : normalized[..(versionStart + versionSegment.Length)];
    }

    /// <summary>
    /// Reads <c>DotnetToolSettings.xml</c> from a tool package to determine whether it declares
    /// runtime-specific packages and which package id matches <paramref name="runtimeIdentifier"/>.
    /// </summary>
    internal static (bool HasRuntimePackages, string? RuntimePackageId) ReadRuntimePackageId(string nupkgPath, string runtimeIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nupkgPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        using var archive = ZipFile.OpenRead(nupkgPath);
        var settingsEntry = archive.Entries.FirstOrDefault(static entry =>
            entry.FullName.Replace('\\', '/').EndsWith("/DotnetToolSettings.xml", StringComparison.OrdinalIgnoreCase)
            || entry.FullName.Equals("DotnetToolSettings.xml", StringComparison.OrdinalIgnoreCase));
        if (settingsEntry is null) return (false, null);

        using var stream = settingsEntry.Open();
        var document = XDocument.Load(stream);
        var ridPackages = document.Root?.Element("RuntimeIdentifierPackages")?.Elements("RuntimeIdentifierPackage").ToArray();
        if (ridPackages is null || ridPackages.Length == 0) return (false, null);

        foreach (var element in ridPackages)
        {
            var rid = element.Attribute("RuntimeIdentifier")?.Value;
            var id = element.Attribute("Id")?.Value;
            if (!string.IsNullOrWhiteSpace(rid) && !string.IsNullOrWhiteSpace(id)
                && rid.Equals(runtimeIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                return (true, id.Trim());
            }
        }

        return (true, null);
    }

    /// <summary>Writes a standalone <c>nuget.config</c> restricted strictly to <paramref name="packagesDirectory"/>.</summary>
    internal static void WriteIsolatedNuGetConfig(string configPath, string packagesDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagesDirectory);
        var escaped = SecurityElement.Escape(packagesDirectory);
        var content = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="codealta-update" value="{escaped}" />
              </packageSources>
              <packageSourceMapping>
                <clear />
              </packageSourceMapping>
            </configuration>

            """;
        File.WriteAllText(configPath, content, new UTF8Encoding(false));
    }

    /// <summary>
    /// Downloads the packages for <paramref name="version"/>, verifies their hashes, and installs them
    /// locally into the tool store's staging folder.
    /// </summary>
    internal async Task<StagedDesktopUpdate> StageAsync(string version, Action<UpdateStageProgress> onProgress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(onProgress);
        if (!NuGetVersion.TryParse(version, out var parsedVersion))
            throw new InvalidOperationException($"'{version}' is not a valid package version.");

        var normalizedVersion = parsedVersion.ToNormalizedString();
        var versionLower = normalizedVersion.ToLowerInvariant();
        var packageIdLower = _packageId.ToLowerInvariant();
        var toolsDir = Path.GetDirectoryName(_launcherPath)
            ?? throw new InvalidOperationException("Could not locate the .NET tools folder.");
        var storeDir = Path.Combine(toolsDir, ".store");
        var packageStoreDir = Path.Combine(storeDir, packageIdLower);
        var stageRoot = Path.Combine(storeDir, ".stage", $"{packageIdLower}-{versionLower}");
        var downloadWorkDir = Path.Combine(_dataRoot, "update", "staged", versionLower);
        var packagesDir = Path.Combine(downloadWorkDir, "packages");
        var nugetConfigPath = Path.Combine(downloadWorkDir, "nuget.config");
        var stageLogPath = Path.Combine(_dataRoot, "update", "stage.log");

        SafeDeleteDirectory(stageRoot);
        SafeDeleteDirectory(downloadWorkDir);
        Directory.CreateDirectory(packagesDir);
        Directory.CreateDirectory(stageRoot);

        var ownedClient = _httpClient is null ? CreateDefaultHttpClient() : null;
        var http = _httpClient ?? ownedClient!;
        var succeeded = false;
        try
        {
            onProgress(new("downloading", 0, 0));

            var (packageBase, registrations) = await DiscoverEndpointsAsync(http, cancellationToken).ConfigureAwait(false);

            // 1. Download the small tool pointer package first so we can inspect DotnetToolSettings.xml.
            var toolPackagePath = Path.Combine(packagesDir, $"{_packageId}.{normalizedVersion}.nupkg");
            var toolBytes = await DownloadAndVerifyPackageAsync(
                http, packageBase, registrations, _packageId, versionLower, toolPackagePath,
                onChunk: null, cancellationToken).ConfigureAwait(false);

            var (hasRuntimePackages, runtimePackageId) = ReadRuntimePackageId(toolPackagePath, _runtimeIdentifier);
            long totalBytes = toolBytes;
            if (hasRuntimePackages)
            {
                if (runtimePackageId is null)
                    throw new InvalidOperationException($"No CodeAlta package is published for this platform ({_runtimeIdentifier}).");

                var runtimePackagePath = Path.Combine(packagesDir, $"{runtimePackageId}.{normalizedVersion}.nupkg");
                var stopwatch = Stopwatch.StartNew();
                long lastReportedBytes = -1;
                long lastReportedMs = -1000;

                var runtimeBytes = await DownloadAndVerifyPackageAsync(
                    http, packageBase, registrations, runtimePackageId, versionLower, runtimePackagePath,
                    onChunk: (received, contentLength) =>
                    {
                        var total = contentLength > 0 ? toolBytes + contentLength : 0;
                        var combined = toolBytes + received;
                        var now = stopwatch.ElapsedMilliseconds;
                        var complete = contentLength > 0 && received >= contentLength;
                        if (lastReportedBytes < 0 || complete || combined - lastReportedBytes >= ProgressByteStride || now - lastReportedMs >= ProgressInterval.TotalMilliseconds)
                        {
                            lastReportedBytes = combined;
                            lastReportedMs = now;
                            onProgress(new("downloading", combined, total));
                        }
                    },
                    cancellationToken).ConfigureAwait(false);

                totalBytes = toolBytes + runtimeBytes;
                onProgress(new("downloading", totalBytes, totalBytes));
            }
            else
            {
                onProgress(new("downloading", toolBytes, toolBytes));
            }

            // 2. Run `dotnet tool install` locally against the downloaded packages into the staging folder.
            onProgress(new("installing", totalBytes, totalBytes));
            WriteIsolatedNuGetConfig(nugetConfigPath, packagesDir);

            var start = new ProcessStartInfo
            {
                FileName = _dotnetPath,
                WorkingDirectory = downloadWorkDir,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("tool");
            start.ArgumentList.Add("install");
            start.ArgumentList.Add("--tool-path");
            start.ArgumentList.Add(stageRoot);
            start.ArgumentList.Add(_packageId);
            start.ArgumentList.Add("--version");
            start.ArgumentList.Add(normalizedVersion);
            start.ArgumentList.Add("--configfile");
            start.ArgumentList.Add(nugetConfigPath);
            start.ArgumentList.Add("--no-http-cache");
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";

            var run = await _runProcess(start, InstallTimeout, cancellationToken).ConfigureAwait(false);
            TryWriteLog(stageLogPath, run);
            if (!run.Succeeded)
            {
                var detail = FirstUsefulLine(run.StandardError) ?? FirstUsefulLine(run.StandardOutput) ?? run.StartFailure;
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
                    ? $"dotnet tool install failed (exit code {run.ExitCode})."
                    : $"dotnet tool install failed: {detail}");
            }

            // 3. Locate and validate the staged store version folder and launcher.
            var stagedVersionDir = FindStagedVersionDirectory(stageRoot, packageIdLower, versionLower)
                ?? throw new InvalidOperationException($"The staged tool folder for {_packageId} {normalizedVersion} was not created.");
            var versionFolderName = Path.GetFileName(stagedVersionDir);
            var targetVersionDir = Path.Combine(packageStoreDir, versionFolderName);
            var stagedLauncherPath = Path.Combine(stageRoot, Path.GetFileName(_launcherPath));
            var previousVersionDir = !string.IsNullOrWhiteSpace(_runningVersionDirectory)
                && !PathsEqual(_runningVersionDirectory, targetVersionDir)
                    ? _runningVersionDirectory
                    : null;

            var staged = new StagedDesktopUpdate(
                normalizedVersion,
                stageRoot,
                stagedVersionDir,
                stagedLauncherPath,
                targetVersionDir,
                previousVersionDir,
                _launcherPath);

            if (!staged.ExistsOnDisk())
                throw new InvalidOperationException($"The staged installation of {_packageId} {normalizedVersion} is incomplete.");

            // Downloaded .nupkg archives are no longer needed once unpacked into stageRoot.
            SafeDeleteDirectory(downloadWorkDir);
            succeeded = true;
            return staged;
        }
        finally
        {
            ownedClient?.Dispose();
            if (!succeeded)
            {
                SafeDeleteDirectory(downloadWorkDir);
                SafeDeleteDirectory(stageRoot);
            }
        }
    }

    private async Task<(Uri PackageBase, Uri? Registrations)> DiscoverEndpointsAsync(HttpClient http, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(http, _serviceIndexUri, allowMissing: false, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The NuGet service index could not be read.");

        Uri? packageBase = null;
        Uri? registrations = null;
        var registrationRank = int.MaxValue;
        string[] registrationTypes = ["RegistrationsBaseUrl/3.6.0", "RegistrationsBaseUrl/3.4.0", "RegistrationsBaseUrl/3.0.0-rc", "RegistrationsBaseUrl"];

        if (document.RootElement.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
        {
            foreach (var resource in resources.EnumerateArray())
            {
                if (!resource.TryGetProperty("@type", out var typeElement) || !resource.TryGetProperty("@id", out var idElement)) continue;
                if (!Uri.TryCreate(idElement.GetString()?.TrimEnd('/') + "/", UriKind.Absolute, out var address)) continue;
                var type = typeElement.GetString();
                if (type == "PackageBaseAddress/3.0.0") packageBase ??= address;
                var rank = Array.IndexOf(registrationTypes, type);
                if (rank >= 0 && rank < registrationRank)
                {
                    registrations = address;
                    registrationRank = rank;
                }
            }
        }

        if (packageBase is null)
            throw new InvalidOperationException("The NuGet service index does not expose PackageBaseAddress/3.0.0.");

        return (packageBase, registrations);
    }

    private async Task<long> DownloadAndVerifyPackageAsync(
        HttpClient http,
        Uri packageBase,
        Uri? registrations,
        string packageId,
        string versionLower,
        string destinationPath,
        Action<long, long>? onChunk,
        CancellationToken cancellationToken)
    {
        var idLower = packageId.ToLowerInvariant();
        var packageUri = new Uri(packageBase, $"{idLower}/{versionLower}/{idLower}.{versionLower}.nupkg");

        byte[] actualHash;
        long totalRead = 0;

        HttpResponseMessage response;
        using (var headersTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            headersTimeout.CancelAfter(ResponseHeadersTimeout);
            try
            {
                response = await http.GetAsync(packageUri, HttpCompletionOption.ResponseHeadersRead, headersTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Downloading {packageId} {versionLower} timed out.");
            }
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException($"Package {packageId} {versionLower} was not found on NuGet.");
            response.EnsureSuccessStatusCode();

            var contentLength = response.Content.Headers.ContentLength ?? 0;
            if (contentLength > MaxPackageBytes)
                throw new InvalidOperationException($"Package {packageId} {versionLower} exceeds the maximum allowed size.");

            onChunk?.Invoke(0, contentLength);

            await using var rawStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var contentStream = DecodeStream(rawStream, response.Content.Headers.ContentEncoding);
            await using var file = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            var buffer = new byte[81920];

            while (true)
            {
                int read;
                using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    readTimeout.CancelAfter(ReadStallTimeout);
                    try
                    {
                        read = await contentStream.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException($"Downloading {packageId} {versionLower} timed out.");
                    }
                }

                if (read <= 0) break;
                totalRead += read;
                if (totalRead > MaxPackageBytes)
                    throw new InvalidOperationException($"Package {packageId} {versionLower} exceeds the maximum allowed size.");

                hasher.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                onChunk?.Invoke(totalRead, contentLength);
            }

            actualHash = hasher.GetHashAndReset();
        }

        // Verify the downloaded file is a readable ZIP archive.
        try
        {
            using var archive = ZipFile.OpenRead(destinationPath);
            _ = archive.Entries.Count;
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidOperationException($"Downloaded package {packageId} {versionLower} is corrupt.", exception);
        }

        // Verify SHA-512 against the NuGet registration catalog when available.
        var expectedHash = registrations is null
            ? null
            : await ReadExpectedSha512Async(http, registrations, idLower, versionLower, cancellationToken).ConfigureAwait(false);

        if (expectedHash is not null)
        {
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
                throw new InvalidOperationException($"Package {packageId} {versionLower} failed SHA-512 integrity verification.");
        }
        else if (_requireFeedHash)
        {
            throw new InvalidOperationException($"Could not verify the SHA-512 integrity hash of {packageId} {versionLower}.");
        }

        return totalRead;
    }

    private static async Task<byte[]?> ReadExpectedSha512Async(
        HttpClient http, Uri registrations, string idLower, string versionLower, CancellationToken cancellationToken)
    {
        var leafUri = new Uri(registrations, $"{idLower}/{versionLower}.json");
        using var leaf = await GetJsonAsync(http, leafUri, allowMissing: true, cancellationToken).ConfigureAwait(false);
        if (leaf is null || !leaf.RootElement.TryGetProperty("catalogEntry", out var entry)) return null;

        JsonDocument? catalog = null;
        try
        {
            var element = entry;
            if (entry.ValueKind == JsonValueKind.String)
            {
                if (!Uri.TryCreate(entry.GetString(), UriKind.Absolute, out var catalogUri)) return null;
                catalog = await GetJsonAsync(http, catalogUri, allowMissing: true, cancellationToken).ConfigureAwait(false);
                if (catalog is null) return null;
                element = catalog.RootElement;
            }

            if (!element.TryGetProperty("packageHash", out var hashElement) || hashElement.ValueKind != JsonValueKind.String)
                return null;
            if (element.TryGetProperty("packageHashAlgorithm", out var algorithmElement)
                && !string.Equals(algorithmElement.GetString(), "SHA512", StringComparison.OrdinalIgnoreCase))
                return null;

            var base64 = hashElement.GetString();
            if (string.IsNullOrWhiteSpace(base64)) return null;
            try
            {
                var decoded = Convert.FromBase64String(base64.Trim());
                return decoded.Length == 64 ? decoded : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
        finally
        {
            catalog?.Dispose();
        }
    }

    private static async Task<JsonDocument?> GetJsonAsync(HttpClient http, Uri address, bool allowMissing, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MetadataTimeout);
        using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var decoded = DecodeStream(stream, response.Content.Headers.ContentEncoding);
        return await JsonDocument.ParseAsync(decoded, cancellationToken: timeout.Token).ConfigureAwait(false);
    }

    private static Stream DecodeStream(Stream stream, ICollection<string> contentEncodings)
    {
        var decoded = stream;
        foreach (var encoding in contentEncodings.Reverse())
        {
            decoded = encoding.ToLowerInvariant() switch
            {
                "gzip" or "x-gzip" => new GZipStream(decoded, CompressionMode.Decompress),
                "deflate" => new ZLibStream(decoded, CompressionMode.Decompress),
                "br" => new BrotliStream(decoded, CompressionMode.Decompress),
                "identity" => decoded,
                _ => throw new InvalidOperationException($"Unsupported NuGet content encoding '{encoding}'."),
            };
        }

        return decoded;
    }

    private static string? FindStagedVersionDirectory(string stageRoot, string packageIdLower, string versionLower)
    {
        var packageDir = Path.Combine(stageRoot, ".store", packageIdLower);
        if (!Directory.Exists(packageDir)) return null;
        var exact = Path.Combine(packageDir, versionLower);
        if (Directory.Exists(exact)) return exact;
        foreach (var candidate in Directory.EnumerateDirectories(packageDir))
        {
            if (Path.GetFileName(candidate).Equals(versionLower, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        return null;
    }

    private static HttpClient CreateDefaultHttpClient() => new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }

    private static string? FirstUsefulLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed.Length > 180 ? trimmed[..180] : trimmed;
        }

        return null;
    }

    private static void TryWriteLog(string path, ProcessRunResult run)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var builder = new StringBuilder();
            builder.Append("Status: ").Append(run.Status).Append(" ExitCode: ").Append(run.ExitCode).AppendLine();
            if (!string.IsNullOrWhiteSpace(run.StartFailure)) builder.Append("StartFailure: ").AppendLine(run.StartFailure);
            if (!string.IsNullOrWhiteSpace(run.StandardOutput)) builder.AppendLine("--- stdout ---").AppendLine(run.StandardOutput);
            if (!string.IsNullOrWhiteSpace(run.StandardError)) builder.AppendLine("--- stderr ---").AppendLine(run.StandardError);
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Warn($"Could not write update stage log: {exception.Message}");
        }
    }

    internal static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of staging directories.
        }
    }
}
