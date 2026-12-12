using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Acp;
using CodeAlta.Plugin.Acp;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

/// <summary>
/// What the ACP registry installs and how downloads and cached commands are verified.
/// </summary>
[TestClass]
public sealed class AcpRegistryCatalogTests
{
    private const string RegistryUrl = "https://registry.test/registry.json";
    private const string RegistryArchiveUrl = "https://registry.test/antigravity/agy_acp_server.bin";
    private const string MuseChannel = "https://api.meta.ai/muse-code/channels/muse-stable";
    private const string MuseManifest = "https://downloads.test/muse/manifest.json";
    private const string MuseDownload = "https://downloads.test/muse/?version=1.2.3-R1&file=muse";
    private const string ManifestRoot = "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests/";

    private static readonly byte[] CliBytes = OperatingSystem.IsWindows() ? "MZcli"u8.ToArray() : "#!/bin/sh\n"u8.ToArray();
    private static readonly byte[] ServerBytes = "MZserver"u8.ToArray();

    private string _root = string.Empty;

    [TestInitialize]
    public void CreateRoot()
    {
        _root = Path.Combine(Path.GetTempPath(), "codealta-acp-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void DeleteRoot()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [TestMethod]
    public async Task AddingAntigravity_InstallsTheCliOfItsVendor_AndRunsItsAcpServer()
    {
        using var handler = new Handler();
        handler.AddRegistry();
        handler.AddCli("1.5.14", CliBytes);
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));

        var listed = await catalog.ListAsync(refresh: false, CancellationToken.None);
        var result = await catalog.InstallAsync("antigravity-acp", new Progress(), CancellationToken.None);

        Assert.AreEqual("1.5.14", listed.Entries.Single(static entry => entry.Id == "antigravity-acp").Version, "the version that is installed, not the one of the registry");
        Assert.AreEqual("1.2.0", listed.Entries.Single(static entry => entry.Id == "other-agent").Version, "the other agents are the ones of the registry");
        var command = (string)result.Values[AcpAgentSettings.CommandKey]!;
        Assert.AreEqual(OperatingSystem.IsWindows() ? "agy.exe" : "antigravity", Path.GetFileName(command));
        CollectionAssert.AreEqual(CliBytes, await File.ReadAllBytesAsync(command));
        CollectionAssert.AreEqual(new object?[] { "acp" }, (object?[])result.Values[AcpAgentSettings.ArgumentsKey]!);
        Assert.AreEqual("antigravity-acp", result.Values[AcpAgentSettings.AgentKey]);
        Assert.AreEqual("1.5.14", result.Values[AcpAgentSettings.AgentVersionKey]);
        Assert.IsFalse(handler.Requested.Contains(RegistryArchiveUrl), "the server of the registry is not downloaded");

        var agent = new AcpAgentSettings(command, ["acp"], new Dictionary<string, string>(), "antigravity-acp", "1.5.14");
        Assert.IsInstanceOfType<AntigravityCliQuirks>(AcpAgentQuirks.For(agent));
    }

    [TestMethod]
    public async Task ADownloadThatIsNotTheRelease_IsNotInstalled()
    {
        using var handler = new Handler();
        handler.AddRegistry();
        handler.AddCli("1.5.14", CliBytes, sha512: new string('0', 128));
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => catalog.InstallAsync("antigravity-acp", new Progress(), CancellationToken.None));

        StringAssert.Contains(error.Message, "SHA-512");
        Assert.IsFalse(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Any(static file => Path.GetFileName(file) is "agy.exe" or "antigravity"));
    }

    [TestMethod]
    public async Task WithoutTheReleaseOfItsVendor_AntigravityIsAddedFromTheRegistry()
    {
        using var handler = new Handler();
        handler.AddRegistry();
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));

        var result = await catalog.InstallAsync("antigravity-acp", new Progress(), CancellationToken.None);

        var command = (string)result.Values[AcpAgentSettings.CommandKey]!;
        Assert.AreEqual("agy_acp_server", Path.GetFileNameWithoutExtension(command));
        Assert.AreEqual("1.5.0", result.Values[AcpAgentSettings.AgentVersionKey]);
        Assert.IsInstanceOfType<AntigravityAcpQuirks>(
            AcpAgentQuirks.For(new AcpAgentSettings(command, [], new Dictionary<string, string>(), "antigravity-acp", "1.5.0")));
    }

    [TestMethod]
    public async Task AProviderThatRunsTheServerOfTheRegistry_IsUpdatedToTheCli()
    {
        using var handler = new Handler();
        handler.AddRegistry();
        handler.AddCli("1.5.14", CliBytes);
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));
        var settings = new PluginProviderSettings("antigravity-acp", AcpAgentSettings.ProviderType, new Dictionary<string, object?>
        {
            [AcpAgentSettings.AgentKey] = "antigravity-acp",
            [AcpAgentSettings.AgentVersionKey] = "1.5.0",
            [AcpAgentSettings.CommandKey] = Path.Combine(_root, "agy_acp_server.exe"),
        });

        var update = await catalog.GetUpdateAsync(settings, CancellationToken.None);
        var values = await catalog.UpdateAsync(settings, new Progress(), CancellationToken.None);

        Assert.AreEqual("1.5.14", update);
        Assert.AreEqual("1.5.14", values[AcpAgentSettings.AgentVersionKey]);
        Assert.AreEqual(OperatingSystem.IsWindows() ? "agy.exe" : "antigravity", Path.GetFileName((string)values[AcpAgentSettings.CommandKey]!));
        CollectionAssert.AreEqual(new object?[] { "acp" }, (object?[])values[AcpAgentSettings.ArgumentsKey]!);
    }

    [TestMethod]
    public async Task TheCli_IsNotUpdatedToTheServerOfTheRegistry_WhenItsReleaseCannotBeRead()
    {
        using var handler = new Handler();
        handler.AddRegistry(antigravityVersion: "9.0.0");
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));
        var settings = new PluginProviderSettings("antigravity-acp", AcpAgentSettings.ProviderType, new Dictionary<string, object?>
        {
            [AcpAgentSettings.AgentKey] = "antigravity-acp",
            [AcpAgentSettings.AgentVersionKey] = "1.5.14",
            [AcpAgentSettings.CommandKey] = Path.Combine(_root, "agy.exe"),
        });

        Assert.IsNull(await catalog.GetUpdateAsync(settings, CancellationToken.None), "the registry has another program, with versions of its own");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => catalog.UpdateAsync(settings, new Progress(), CancellationToken.None));
        Assert.IsFalse(handler.Requested.Contains(RegistryArchiveUrl));
    }

    [TestMethod]
    public async Task PluginIdentifiesItselfToTheDownloadServer()
    {
        using var client = new HttpClient();
        await using var plugin = new AcpPlugin(client, new Uri(RegistryUrl));
        Assert.AreEqual("CodeAlta", client.DefaultRequestHeaders.UserAgent.First().Product?.Name);
    }

    [TestMethod]
    [DataRow("text/html; charset=utf-8", 0, "HTML")]
    [DataRow("application/xhtml+xml", 0, "HTML")]
    [DataRow("text/plain", 0, "text/plain")]
    [DataRow("application/octet-stream", 1, "Content-Length")]
    [DataRow("application/octet-stream", -1, "Content-Length")]
    public async Task MisreportedDownload_IsRejectedBeforeWritingAMarker(string mediaType, int extraLength, string reason)
    {
        using var handler = new Handler();
        handler.AddRegistry();
        handler.AddDownload(RegistryArchiveUrl, ServerBytes, mediaType, ServerBytes.Length + extraLength);
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => catalog.InstallAsync("antigravity-acp", new Progress(), CancellationToken.None));

        StringAssert.Contains(error.Message, reason);
        AssertNoMarker();
    }

    [TestMethod]
    [DataRow(RegistryArchiveUrl, "\uFEFF \n<!DOCTYPE html><html>Unsupported browser", "HTML")]
    [DataRow("https://downloads.test/agent.zip", "  <HtMl>error", "HTML")]
    [DataRow("https://downloads.test/agent.tar.gz", "<!doctype html>", "HTML")]
    [DataRow("https://downloads.test/agent", "not an agent", "executable")]
    public async Task InvalidPayload_IsRejectedBeforePromotion(string url, string body, string reason)
    {
        using var handler = new Handler();
        handler.AddRegistry(archive: url);
        handler.AddDownload(url, Encoding.UTF8.GetBytes(body));
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => catalog.InstallAsync("antigravity-acp", new Progress(), CancellationToken.None));

        StringAssert.Contains(error.Message, reason);
        AssertNoMarker();
    }

    [TestMethod]
    [DataRow("windows-x86_64", "4D5A", true)]
    [DataRow("windows-x86_64", "4D", false)]
    [DataRow("windows-x86_64", "2321", false)]
    [DataRow("windows-aarch64", "7F454C46", false)]
    [DataRow("linux-x86_64", "7F454C46", true)]
    [DataRow("linux-x86_64", "7F454C", false)]
    [DataRow("linux-aarch64", "2321", true)]
    [DataRow("linux-aarch64", "4D5A", false)]
    [DataRow("darwin-x86_64", "FEEDFACE", true)]
    [DataRow("darwin-aarch64", "FEEDFACF", true)]
    [DataRow("darwin-x86_64", "CEFAEDFE", true)]
    [DataRow("darwin-aarch64", "CFFAEDFE", true)]
    [DataRow("darwin-x86_64", "CAFEBABE", true)]
    [DataRow("darwin-aarch64", "BEBAFECA", true)]
    [DataRow("darwin-aarch64", "2321", true)]
    [DataRow("darwin-aarch64", "7F454C46", false)]
    [DataRow("darwin-aarch64", "3C68746D6C", false)]
    public void ExecutableSignatures_ArePlatformSpecific(string target, string header, bool valid)
        => Assert.AreEqual(valid, AcpAgentInstaller.HasExecutableSignature(Convert.FromHexString(header), target, "agent"));

    [TestMethod]
    [DataRow("size")]
    [DataRow("SHA-256")]
    public async Task MuseCode_RequiresTheSizeAndChecksumOfItsRelease(string reason)
    {
        using var handler = new Handler();
        handler.AddMuseRegistry();
        handler.AddMuseRelease(reason == "size" ? CliBytes.Length + 1 : CliBytes.Length,
            reason == "SHA-256" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(CliBytes)));
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => catalog.InstallAsync("muse-code", new Progress(), CancellationToken.None));

        StringAssert.Contains(error.Message, reason);
        AssertNoMarker();
    }

    [TestMethod]
    public async Task MuseCode_InstallsTheVerifiedCommandAndKeepsTheRegistrySettings()
    {
        using var handler = new Handler();
        handler.AddMuseRegistry();
        var executable = new byte[100_000];
        CliBytes.CopyTo(executable, 0);
        handler.AddDownload(MuseDownload, executable, OperatingSystem.IsWindows() ? "application/octet-stream" : "text/plain", executable.Length);
        handler.AddMuseRelease(executable.Length, Convert.ToHexStringLower(SHA256.HashData(executable)));
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));

        var result = await catalog.InstallAsync("muse-code", new Progress(), CancellationToken.None);
        var command = (string)result.Values[AcpAgentSettings.CommandKey]!;
        CollectionAssert.AreEqual(executable, await File.ReadAllBytesAsync(command));
        CollectionAssert.AreEqual(new object?[] { "acp" }, (object?[])result.Values[AcpAgentSettings.ArgumentsKey]!);
        Assert.AreEqual("on", ((Dictionary<string, object?>)result.Values[AcpAgentSettings.EnvironmentKey]!)["MUSE_EXPERIMENTAL_ACP"]);
        await catalog.InstallAsync("muse-code", new Progress(), CancellationToken.None);
        CollectionAssert.AreEqual(new[] { RegistryUrl, MuseChannel, MuseManifest, MuseDownload }, handler.Requested);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MuseCode_WhenTheChannelIsUnavailable_UsesOnlyAPinnedRegistryDownload(bool pinned)
    {
        using var handler = new Handler();
        handler.AddMuseRegistry(pinned ? Convert.ToHexString(SHA256.HashData(CliBytes)) : null);
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));
        var listed = await catalog.ListAsync(refresh: false, CancellationToken.None);
        Assert.AreEqual("muse-code", listed.Entries.Single().Id);
        if (pinned)
        {
            await catalog.InstallAsync("muse-code", new Progress(), CancellationToken.None);
            Assert.IsTrue(handler.Requested.Contains(MuseDownload));
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => catalog.InstallAsync("muse-code", new Progress(), CancellationToken.None));
            Assert.IsFalse(handler.Requested.Contains(MuseDownload));
            AssertNoMarker();
        }
    }

    [TestMethod]
    [DataRow("malformed")]
    [DataRow("conflict")]
    [DataRow("registry-hash")]
    public async Task MuseCode_DoesNotInstallAnUnverifiedDownload(string failure)
    {
        using var handler = new Handler();
        handler.AddMuseRegistry(failure == "malformed" ? null : new string('0', 64));
        if (failure != "registry-hash")
        {
            handler.AddMuseRelease(CliBytes.Length, Convert.ToHexString(SHA256.HashData(CliBytes)));
            if (failure == "malformed")
            {
                handler.AddDownload(MuseManifest, "<html>unsupported browser"u8.ToArray());
            }
        }

        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => catalog.InstallAsync("muse-code", new Progress(), CancellationToken.None));
        Assert.AreEqual(failure == "registry-hash", handler.Requested.Contains(MuseDownload));
        AssertNoMarker();
    }

    [TestMethod]
    [DataRow("hash")]
    [DataRow("size")]
    [DataRow("legacy-html")]
    [DataRow("legacy-valid")]
    [DataRow("malformed")]
    public async Task CachedCommand_IsReinstalledOnlyWhenInvalid(string corruption)
    {
        using var handler = new Handler();
        handler.AddRegistry();
        using var client = new HttpClient(handler);
        var catalog = new AcpRegistryCatalog(_root, client, new Uri(RegistryUrl));
        var result = await catalog.InstallAsync("antigravity-acp", new Progress(), CancellationToken.None);
        var command = (string)result.Values[AcpAgentSettings.CommandKey]!;
        var path = Path.Combine(Path.GetDirectoryName(command)!, "acp-install.json");
        var marker = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(path), AcpPluginJsonContext.Default.AcpInstallMarker)!;
        Assert.AreEqual(ServerBytes.LongLength, marker.Size);
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(ServerBytes)), marker.Sha256);
        switch (corruption)
        {
            case "hash":
                await File.WriteAllBytesAsync(command, "MZbroken"u8.ToArray());
                break;
            case "size":
                marker.Size++;
                await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(marker, AcpPluginJsonContext.Default.AcpInstallMarker));
                break;
            case "legacy-html":
            case "legacy-valid":
                await File.WriteAllTextAsync(path, """{"id":"antigravity-acp","version":"1.5.0","command":"./agy_acp_server.exe"}""");
                if (corruption == "legacy-html")
                {
                    await File.WriteAllTextAsync(command, "<html>Unsupported browser");
                }
                break;
            case "malformed":
                await File.WriteAllTextAsync(path, "{");
                break;
        }

        await catalog.InstallAsync("antigravity-acp", new Progress(), CancellationToken.None);
        Assert.AreEqual(corruption == "legacy-valid" ? 1 : 2, handler.Requested.Count(url => url == RegistryArchiveUrl));
        CollectionAssert.AreEqual(ServerBytes, await File.ReadAllBytesAsync(command));
    }

    private void AssertNoMarker() => Assert.IsFalse(Directory.EnumerateFiles(_root, "acp-install.json", SearchOption.AllDirectories).Any());

    private sealed class Progress : IProgress<PluginProviderInstallProgress>
    {
        public void Report(PluginProviderInstallProgress value)
        {
        }
    }

    /// <summary>Answers the registry, the release manifest of the CLI and their downloads.</summary>
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _responses = new(StringComparer.Ordinal);
        private (string Url, string MediaType, long? Length)? _headers;

        public List<string> Requested { get; } = [];

        public void AddRegistry(string antigravityVersion = "1.5.0", string archive = RegistryArchiveUrl)
        {
            var target = AcpInstallResolver.GetCurrentTargetId();
            _responses[RegistryUrl] = Encoding.UTF8.GetBytes($$"""
                {
                  "version": "1.0.0",
                  "agents": [
                    {
                      "id": "antigravity-acp", "name": "Google Antigravity", "version": "{{antigravityVersion}}", "description": "Antigravity",
                      "distribution": { "binary": { "{{target}}": { "archive": "{{archive}}", "cmd": "./agy_acp_server.exe" } } }
                    },
                    {
                      "id": "other-agent", "name": "Other agent", "version": "1.2.0", "description": "Another agent",
                      "distribution": { "npx": { "package": "other-agent@1.2.0" } }
                    }
                  ]
                }
                """);
            _responses[archive] = ServerBytes;
        }

        public void AddDownload(string url, byte[] bytes, string? mediaType = null, long? contentLength = null)
        {
            _responses[url] = bytes;
            if (mediaType is not null)
            {
                _headers = (url, mediaType, contentLength);
            }
        }

        public void AddMuseRegistry(string? sha256 = null)
        {
            var target = AcpInstallResolver.GetCurrentTargetId();
            _responses[RegistryUrl] = Encoding.UTF8.GetBytes($$"""
                { "version": "1.0.0", "agents": [
                    { "id": "muse-code", "name": "Muse Code", "version": "1.2.3",
                      "distribution": { "binary": { "{{target}}": {
                        "archive": "{{MuseDownload}}", "cmd": "./muse", "args": ["acp"], "env": { "MUSE_EXPERIMENTAL_ACP": "on" },
                        "sha256": {{(sha256 is null ? "null" : JsonSerializer.Serialize(sha256, AcpPluginJsonContext.Default.String))}}
                      } } }
                    }
                ] }
                """);
            _responses[MuseDownload] = CliBytes;
        }

        public void AddMuseRelease(long size, string checksum)
        {
            var platform = MuseCodeReleases.GetPlatform(AcpInstallResolver.GetCurrentTargetId());
            _responses[MuseChannel] = Encoding.UTF8.GetBytes($$"""{ "version": "1.2.3-R1", "manifest_url": "{{MuseManifest}}" }""");
            _responses[MuseManifest] = Encoding.UTF8.GetBytes($$"""
                { "version": "1.2.3-R1", "checksum_algorithm": "sha256", "artifacts": {
                    "{{platform}}": { "url": "{{MuseDownload}}", "checksum": "{{checksum}}", "size": {{size}} }
                } }
                """);
        }

        public void AddCli(string version, byte[] executable, string? sha512 = null)
        {
            // As Google releases it: the executable itself on Windows, an archive that holds `antigravity` elsewhere.
            var download = OperatingSystem.IsWindows() ? executable : Archive(executable);
            var url = OperatingSystem.IsWindows() ? "https://downloads.test/cli/cli_windows_x64.exe" : "https://downloads.test/cli/cli.tar.gz";
            _responses[url] = download;
            _responses[ManifestRoot + AntigravityCliReleases.GetPlatform() + ".json"] = Encoding.UTF8.GetBytes(
                $$"""{ "version": "{{version}}", "url": "{{url}}", "sha512": "{{sha512 ?? Convert.ToHexStringLower(SHA512.HashData(download))}}" }""");
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Requested)
            {
                Requested.Add(url);
            }

            if (!_responses.TryGetValue(url, out var body))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var content = new ByteArrayContent(body);
            if (_headers is { } headers && url == headers.Url)
            {
                content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(headers.MediaType);
                content.Headers.ContentLength = headers.Length;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private static byte[] Archive(byte[] executable)
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "antigravity") { DataStream = new MemoryStream(executable) });
            }

            return buffer.ToArray();
        }
    }
}
