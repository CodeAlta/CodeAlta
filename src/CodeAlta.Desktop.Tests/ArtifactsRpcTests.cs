using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Rpc;
using NeoAstra;

namespace CodeAlta.Desktop.Tests;

/// <summary>The views of artifacts the window asks its host for.</summary>
[TestClass]
public sealed class ArtifactsRpcTests
{
    private const string Epoch = "epoch-1";
    private static readonly byte[] Secret = [.. Enumerable.Range(1, ArtifactOriginSecret.Length).Select(static value => (byte)value)];
    private string _root = null!;
    private ProjectDescriptor _contoso = null!;
    private ArtifactTrustStore _trust = null!;
    private DesktopArtifactViews _views = null!;
    private ArtifactsService _service = null!;

    [TestInitialize]
    public async Task CreateHost()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifacts-rpc-" + Guid.NewGuid().ToString("N"))).FullName;
        var options = new CatalogOptions { GlobalRoot = Path.Combine(_root, "home") };
        var projects = new ProjectCatalog(options);
        _contoso = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(_root, "code", "contoso")).FullName);
        _trust = new ArtifactTrustStore(ArtifactTrustStore.PathOf(options.GlobalRoot));
        _views = new DesktopArtifactViews(static () => Secret);
        _service = new ArtifactsService(new ArtifactService(new ArtifactServiceOptions { Types = static () => [], Trust = _trust }), new ArtifactPlaces(projects, options), _views, Epoch);
    }

    [TestCleanup]
    public void DeleteHost() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task AView_IsOpenedForTheFolderOfAnArtifact_AndSaysWhatItIsTrustedWith()
    {
        var report = Artifact(Path.Combine(_contoso.ProjectPath, "artifacts", "report"), "Report", entry: "pages/start.html", network: "https://cdn.example.com", code: true);

        var opened = await _service.OpenAsync(new(Epoch, report), CancellationToken.None);

        Assert.AreEqual("ok", opened.Status);
        var view = opened.View!;
        Assert.AreEqual((report, "Report", "page", "project", true, "repo", _contoso.Id), (view.Folder, view.Title, view.TypeId, view.Trust, view.HasCode, view.Scope, view.ProjectId));
        Assert.AreEqual(view.Prefix + "pages/start.html", view.Url);
        StringAssert.StartsWith(view.Prefix, "artifact://");
        CollectionAssert.AreEqual(new[] { "https://cdn.example.com" }, view.Network.ToArray(), "A folder of a project is trusted with what it asks for.");
        // What the frame is given is served, with the network of the view in its policy.
        var document = _views.GetResponse(Request(view.Url))!;
        Assert.AreEqual(200, document.StatusCode);
        StringAssert.Contains(document.Headers["Content-Security-Policy"], "connect-src 'self' https://cdn.example.com;");

        // The same artifact as a copy from outside: its page is shown, and it reaches no network until a person trusted it.
        var installed = Artifact(Path.Combine(_contoso.ProjectPath, ".alta", "artifacts", "report"), "Report", entry: "pages/start.html", network: "https://cdn.example.com", code: true);
        var outside = (await _service.OpenAsync(new(Epoch, installed), CancellationToken.None)).View!;
        Assert.AreEqual(("untrusted", true, "installed", 0), (outside.Trust, outside.HasCode, outside.Scope, outside.Network.Count));
        StringAssert.Contains(_views.GetResponse(Request(outside.Url))!.Headers["Content-Security-Policy"], "connect-src 'self';");
        Assert.AreNotEqual(new Uri(view.Url).Host, new Uri(outside.Url).Host, "Two copies never share an origin.");

        // A person trusts it; a reload reads the artifact again, under a new token, and the page of the token before gets nothing.
        var manifest = ArtifactService.ReadManifest(installed).Manifest!;
        await _trust.TrustAsync(installed, ArtifactTrust.Describe(installed, manifest), manifest.Id);
        var reloaded = await _service.ReloadAsync(new(Epoch, outside.Token), CancellationToken.None);
        Assert.AreEqual(("ok", "trusted", 1), (reloaded.Status, reloaded.View!.Trust, reloaded.View.Network.Count));
        Assert.AreNotEqual(outside.Token, reloaded.View.Token);
        Assert.AreEqual(new Uri(outside.Url).Host, new Uri(reloaded.View.Url).Host, "The same copy keeps its origin.");
        Assert.AreEqual(404, _views.GetResponse(Request(outside.Url))!.StatusCode);
        Assert.AreEqual("closed", (await _service.ReloadAsync(new(Epoch, outside.Token), CancellationToken.None)).Status);

        Assert.AreEqual("ok", _service.Close(new(Epoch, reloaded.View.Token)).Status);
        Assert.AreEqual("closed", _service.Close(new(Epoch, reloaded.View.Token)).Status);
        Assert.AreEqual(404, _views.GetResponse(Request(reloaded.View.Url))!.StatusCode);
    }

    [TestMethod]
    public async Task WhatIsNoArtifact_OrARequestOfAnotherHost_OpensNoView()
    {
        var report = Artifact(Path.Combine(_contoso.ProjectPath, "artifacts", "report"), "Report");
        var broken = Path.Combine(_contoso.ProjectPath, "artifacts", "broken");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "artifact.json"), "{ not a manifest");

        Assert.AreEqual("stale_epoch", (await _service.OpenAsync(new("epoch-0", report), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await _service.OpenAsync(new(Epoch, "artifacts/report"), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await _service.OpenAsync(new(Epoch, string.Empty), CancellationToken.None)).Status);
        Assert.AreEqual("not_found", (await _service.OpenAsync(new(Epoch, Path.Combine(_contoso.ProjectPath, "artifacts")), CancellationToken.None)).Status);
        Assert.AreEqual("invalid_artifact", (await _service.OpenAsync(new(Epoch, broken), CancellationToken.None)).Status);
        Assert.AreEqual("stale_epoch", (await _service.ReloadAsync(new("epoch-0", "t"), CancellationToken.None)).Status);
        Assert.AreEqual("stale_epoch", _service.Close(new("epoch-0", "t")).Status);
        Assert.AreEqual(0, _views.Count);

        // Before the host has started, nothing is available.
        var unavailable = new ArtifactsService();
        Assert.AreEqual("unavailable", (await unavailable.OpenAsync(new(Epoch, report), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", (await unavailable.ReloadAsync(new(Epoch, "t"), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", unavailable.Close(new(Epoch, "t")).Status);
    }

    private static string Artifact(string folder, string title, string entry = "index.html", string? network = null, bool code = false)
    {
        Directory.CreateDirectory(Path.Combine(folder, Path.GetDirectoryName(entry) ?? string.Empty));
        var capabilities = network is null ? string.Empty : $$""", "capabilities": { "network": ["{{network}}"] }""";
        File.WriteAllText(Path.Combine(folder, "artifact.json"),
            $$"""{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "entry": "{{entry}}", "card": { "title": "{{title}}" }{{capabilities}} }""");
        File.WriteAllText(Path.Combine(folder, entry.Replace('/', Path.DirectorySeparatorChar)), "<h1>Page</h1>");
        if (code)
        {
            Directory.CreateDirectory(Path.Combine(folder, "plugin"));
            File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// code");
        }

        return folder;
    }

    private static NeoResourceRequest Request(string url)
        => new(new Uri(url), "GET", new Dictionary<string, string>(), null, NeoResourceKind.Document, false, ReadOnlyMemory<byte>.Empty);
}
