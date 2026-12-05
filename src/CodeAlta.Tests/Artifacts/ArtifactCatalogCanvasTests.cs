using System.Text.Json;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The catalog of artifacts: the commands its canvas runs for the person.</summary>
[TestClass]
public sealed class ArtifactCatalogCanvasTests
{
    [TestMethod]
    public void TheCatalog_RunsTheCommandsAnAgentRuns_WithWhatTheCanvasGives()
    {
        CollectionAssert.AreEqual(new[] { "artifact", "types" }, ArtifactsPlugin.TypesArguments(new()).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "types", "--project", "contoso" }, ArtifactsPlugin.TypesArguments(new() { ProjectId = "contoso" }).ToArray());

        // The artifacts of one project, or of all of them; a search and a type narrow either.
        CollectionAssert.AreEqual(new[] { "artifact", "list", "--all" }, ArtifactsPlugin.ListArguments(new()).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "list", "--project", "contoso", "--type", "page", "--label", "finance", "--query", "quarter metrics" },
            ArtifactsPlugin.ListArguments(new() { ProjectId = "contoso", Type = "page", Label = "finance", Query = " quarter metrics " }).ToArray());
        // Where an artifact came from, the store that keeps it and the space of its project narrow the list too.
        CollectionAssert.AreEqual(new[] { "artifact", "list", "--all", "--origin", "outside", "--store", "zip", "--space", "work" },
            ArtifactsPlugin.ListArguments(new() { Origin = "outside", Store = "zip", Space = "work" }).ToArray());
        CollectionAssert.AreEqual(new[] { "space", "list" }, ArtifactsPlugin.SpacesArguments.ToArray());

        CollectionAssert.AreEqual(new[] { "artifact", "create", "q4-metrics", "--type", "page", "--project", "contoso", "--title", "Q4 metrics", "--description", "Numbers." },
            ArtifactsPlugin.CreateArguments(new() { Name = "q4-metrics", Type = "page", ProjectId = "contoso", Title = "Q4 metrics", Description = "Numbers." }).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "create", "q4-metrics", "--type", "page", "--project", "contoso", "--path", "docs/reports", "--title", "Q4 metrics" },
            ArtifactsPlugin.CreateArguments(new() { Name = "q4-metrics", Type = "page", ProjectId = "contoso", Path = "docs/reports", Title = "Q4 metrics" }).ToArray());
        // (A full path of the system the test runs on.)
        var folder = OperatingSystem.IsWindows() ? @"C:\code\contoso\artifacts\q4-metrics" : "/code/contoso/artifacts/q4-metrics";
        CollectionAssert.AreEqual(new[] { "artifact", "open", folder }, ArtifactsPlugin.OpenArguments(new() { Folder = folder }).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "update", folder, "--title", "Q4 renamed", "--description", "Updated." },
            ArtifactsPlugin.RenameArguments(new() { Folder = folder, Title = "Q4 renamed", Description = "Updated." }).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "delete", folder },
            ArtifactsPlugin.DeleteArguments(new() { Folder = folder }).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "delete", folder, "--delete-files" },
            ArtifactsPlugin.DeleteArguments(new() { Folder = folder, DeleteFiles = true }).ToArray());
        // A copy somebody gave the person is installed from its zip, in a project.
        var zip = OperatingSystem.IsWindows() ? @"C:\Users\me\Downloads\Vendor deck\vendor-deck.alta-artifact.zip" : "/Users/me/Downloads/Vendor deck/vendor-deck.alta-artifact.zip";
        // (Its file may be named anything: the copy gets a name made from it.)
        CollectionAssert.AreEqual(new[] { "artifact", "unpack", zip, "--project", "contoso" }, ArtifactsPlugin.InstallArguments(new() { Zip = $" {zip} ", ProjectId = "contoso" }).ToArray());
        Assert.AreEqual(5, ArtifactsPlugin.InstallArguments(new() { Zip = zip.Replace("vendor-deck", "Vendor Deck (2)", StringComparison.Ordinal), ProjectId = "contoso" }).Count);
    }

    [TestMethod]
    public void WhatTheCanvasGives_IsNeverReadAsAnOption_AndACallThatNamesNothingRunsNothing()
    {
        // A value that starts as an option (also after spaces), holds a line break or is too long refuses the whole
        // call: it never widens what is listed, and the command is never given part of it.
        foreach (var bad in new ArtifactCatalogCall[]
        {
            new() { ProjectId = "--all" }, new() { ProjectId = "contoso", Type = "-x" }, new() { Label = "a\nb" }, new() { Query = new string('q', 1025) }, new() { Query = "  --all" },
            new() { Origin = "anywhere" }, new() { Store = "--all" }, new() { Space = "a\nb" },
        })
        {
            Assert.AreEqual(0, ArtifactsPlugin.ListArguments(bad).Count);
        }

        Assert.AreEqual(0, ArtifactsPlugin.TypesArguments(new() { ProjectId = " -x" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.OpenArguments(new() { Folder = "--browser" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.OpenArguments(new()).Count);
        // An artifact is created with a name, a type and a project, or not at all.
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "page" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "--scratch", Type = "page", ProjectId = "contoso" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "page", ProjectId = "contoso", Title = "--path=/etc" }).Count);
        CollectionAssert.AreEqual(new[] { "project", "list", "--detailed", "--all" }, ArtifactsPlugin.ProjectsArguments.ToArray());
        // A name and a type are those the host takes, and the folder to open is a full path.
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "Q4 metrics", Type = "page", ProjectId = "contoso" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "nul", Type = "page", ProjectId = "contoso" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "Page!", ProjectId = "contoso" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.OpenArguments(new() { Folder = "artifacts/q4" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "page", ProjectId = "contoso", Path = "--all" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.RenameArguments(new() { Folder = "artifacts/q4", Title = "Renamed" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.RenameArguments(new() { Folder = OperatingSystem.IsWindows() ? @"C:\code\a" : "/code/a", Title = "--help" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.RenameArguments(new() { Folder = OperatingSystem.IsWindows() ? @"C:\code\a" : "/code/a", Title = " " }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.DeleteArguments(new() { Folder = "artifacts/q4" }).Count);
        // What is installed is the zip of an artifact, named by its full path, in a project: nothing else is given to the command.
        var downloads = OperatingSystem.IsWindows() ? @"C:\Users\me\Downloads\" : "/Users/me/Downloads/";
        foreach (var bad in new ArtifactCatalogCall[]
        {
            new() { Zip = downloads + "deck.alta-artifact.zip" }, new() { Zip = "deck.alta-artifact.zip", ProjectId = "contoso" }, new() { Zip = downloads + "deck.zip", ProjectId = "contoso" },
            new() { Zip = downloads + ".alta-artifact.zip", ProjectId = "contoso" }, new() { Zip = "--global", ProjectId = "contoso" },
            new() { Zip = downloads + "deck.alta-artifact.zip", ProjectId = "--global" }, new() { Zip = downloads + "a\nb.alta-artifact.zip", ProjectId = "contoso" }, new() { ProjectId = "contoso" },
        })
        {
            Assert.AreEqual(0, ArtifactsPlugin.InstallArguments(bad).Count, bad.Zip);
        }
    }

    [TestMethod]
    public void ATabOfTheCatalog_CreatesOnlyInAProjectItListed_AndOpensOnlyAnArtifactItListedOrMade()
    {
        var listed = new ArtifactsPlugin.CatalogListed();
        Assert.IsFalse(listed.HoldsProject("contoso") || listed.HoldsArtifact("/code/contoso/artifacts/q4"));

        // The projects as `alta project list --detailed` writes them: one of its own, not archived, holds a new artifact.
        listed.Projects(new(0, string.Join('\n',
            """{"type":"alta.result","exitCode":0}""",
            """{"type":"alta.project.item","projectId":"contoso","projectPath":"/code/contoso","archived":false}""",
            """{"type":"alta.project.item","projectId":"old","projectPath":"/code/old","archived":true}""",
            """{"type":"alta.project.item","projectId":"billing","projectPath":"/code/contoso/services/billing","parentId":"contoso","archived":false}""",
            "not json", """{"type":"alta.project.refs","projects":[{"slug":"fabrikam"}]}""")));
        Assert.IsTrue(listed.HoldsProject("contoso") && listed.HoldsProject(" contoso "));
        Assert.IsFalse(listed.HoldsProject("old") || listed.HoldsProject("billing") || listed.HoldsProject("fabrikam") || listed.HoldsProject(null));

        listed.Artifacts(new(0, """{"type":"alta.artifact.item","path":"/code/contoso/artifacts/q4"}""" + "\n" + """{"type":"alta.artifact.summary","path":"/elsewhere"}"""));
        listed.Artifacts(new(0, """{"type":"alta.artifact.created","path":"/code/contoso/artifacts/new"}"""));
        listed.Artifacts(new(0, """{"type":"alta.artifact.unpacked","path":"/code/contoso/.alta/artifacts/deck"}"""));
        Assert.IsTrue(listed.HoldsArtifact("/code/contoso/artifacts/q4") && listed.HoldsArtifact("/code/contoso/artifacts/new") && listed.HoldsArtifact("/code/contoso/.alta/artifacts/deck"));
        Assert.IsFalse(listed.HoldsArtifact("/elsewhere") || listed.HoldsArtifact("/code/contoso") || listed.HoldsArtifact(null));
        // The projects listed again take the place of those before.
        listed.Projects(new(0, """{"type":"alta.project.item","projectId":"fabrikam","archived":false}"""));
        Assert.IsTrue(listed.HoldsProject("fabrikam") && !listed.HoldsProject("contoso"));
    }

    [TestMethod]
    public void ATabOfTheCatalog_ConnectsAStoreItListed_AndForgetsOnlyAPlaceThePersonConnected()
    {
        var listed = new ArtifactsPlugin.CatalogListed();
        Assert.AreEqual(ArtifactsPlugin.CatalogStoreKind.None, listed.HoldsStore("zip"));
        CollectionAssert.AreEqual(new[] { "artifact", "stores" }, ArtifactsPlugin.StoresArguments.ToArray());

        // The stores as `alta artifact stores` writes them: one of this computer has no plugin, and a place a store
        // has of itself is not one to forget.
        listed.Stores(new(0, string.Join('\n',
            """{"type":"alta.result","exitCode":0}""",
            """{"type":"alta.artifact.store","id":"zip","plugin":null,"ready":true,"locations":[{"id":"/Users/me/Drive/Artifacts","name":"Artifacts","permanent":false}]}""",
            """{"type":"alta.artifact.store","id":"google-drive","plugin":"artifact-drives","ready":true,"account":"me@example.com","locations":[{"id":"root","name":"My Drive","permanent":true},{"id":"-folder_1","name":"Team"}]}""",
            """{"type":"alta.artifact.stores.summary","id":"summary","count":2}""")));
        Assert.AreEqual((ArtifactsPlugin.CatalogStoreKind.Local, ArtifactsPlugin.CatalogStoreKind.Drive, ArtifactsPlugin.CatalogStoreKind.None),
            (listed.HoldsStore("zip"), listed.HoldsStore(" google-drive "), listed.HoldsStore("summary")));
        Assert.IsTrue(listed.HoldsPlace("zip", "/Users/me/Drive/Artifacts") && listed.HoldsPlace("google-drive", "-folder_1"));
        Assert.IsFalse(listed.HoldsPlace("google-drive", "root") || listed.HoldsPlace("zip", "-folder_1") || listed.HoldsPlace("zip", "/Users/me") || listed.HoldsPlace("zip", null));

        // A store of this computer is given a folder by its full path; a drive is given no place: the person chooses there.
        var folder = OperatingSystem.IsWindows() ? @"C:\Drive\Shared artifacts" : "/Users/me/Drive/Shared artifacts";
        CollectionAssert.AreEqual(new[] { "artifact", "store", "connect", "zip", "--location=" + folder },
            ArtifactsPlugin.StoreConnectArguments(new() { Store = "zip", Location = folder }, ArtifactsPlugin.CatalogStoreKind.Local).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "store", "connect", "google-drive" },
            ArtifactsPlugin.StoreConnectArguments(new() { Store = "google-drive" }, ArtifactsPlugin.CatalogStoreKind.Drive).ToArray());
        foreach (var (call, kind) in new (ArtifactCatalogCall, ArtifactsPlugin.CatalogStoreKind)[]
        {
            (new() { Store = "zip", Location = folder }, ArtifactsPlugin.CatalogStoreKind.None),
            (new() { Store = "zip" }, ArtifactsPlugin.CatalogStoreKind.Local),
            (new() { Store = "zip", Location = "Drive/Artifacts" }, ArtifactsPlugin.CatalogStoreKind.Local),
            (new() { Store = "zip", Location = folder + "\n--all" }, ArtifactsPlugin.CatalogStoreKind.Local),
            (new() { Store = "--help", Location = folder }, ArtifactsPlugin.CatalogStoreKind.Local),
            (new() { Store = "google-drive", Location = "root" }, ArtifactsPlugin.CatalogStoreKind.Drive),
            (new() { Location = folder }, ArtifactsPlugin.CatalogStoreKind.Local),
        })
        {
            Assert.AreEqual(0, ArtifactsPlugin.StoreConnectArguments(call, kind).Count, $"{call.Store} {call.Location} {kind}");
        }

        // The place to forget is the value of its option, whatever its first character: it is never read as an option.
        CollectionAssert.AreEqual(new[] { "artifact", "store", "disconnect", "google-drive", "--location=-folder_1" },
            ArtifactsPlugin.StoreDisconnectArguments(new() { Store = "google-drive", Location = "-folder_1" }).ToArray());
        Assert.AreEqual(0, ArtifactsPlugin.StoreDisconnectArguments(new() { Store = "google-drive" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.StoreDisconnectArguments(new() { Store = "-x", Location = "root" }).Count);
        CollectionAssert.AreEqual(new[] { "artifact", "store", "signout", "google-drive" }, ArtifactsPlugin.StoreSignOutArguments(new() { Store = "google-drive" }).ToArray());
        Assert.AreEqual(0, ArtifactsPlugin.StoreSignOutArguments(new()).Count);

        // The stores listed again take the place of those before.
        listed.Stores(new(0, """{"type":"alta.artifact.store","id":"folder","locations":[]}"""));
        Assert.AreEqual((ArtifactsPlugin.CatalogStoreKind.Local, ArtifactsPlugin.CatalogStoreKind.None), (listed.HoldsStore("folder"), listed.HoldsStore("zip")));
        Assert.IsFalse(listed.HoldsPlace("zip", "/Users/me/Drive/Artifacts"));
    }

    [TestMethod]
    public async Task TheCanvas_OpensWithCallsTheWindowTakes_AndItsStoreCallsRunTheCommandsOfTheUser()
    {
        // The plugin as the window attaches it, over commands the test answers.
        var alta = new PlayedAlta();
        var plugin = new ArtifactsPlugin();
        var services = new Services(alta);
        plugin.AttachRuntimeContext(new PluginRuntimeContext
        {
            Plugin = PluginDescriptorFactory.FromType(typeof(ArtifactsPlugin)),
            Host = new PluginHostInfo { ApplicationName = "CodeAlta", Version = "test", HostApiVersion = "1", UserDataDirectory = Path.GetTempPath(), Frontend = PluginFrontends.Desktop, HasInteractiveUi = true },
            Logger = services.Logger,
            Services = services,
            PackageDirectory = Path.GetTempPath(),
        });
        await plugin.InitializeAsync();
        Assert.AreEqual(ArtifactsPlugin.CatalogCanvasId, plugin.GetCanvases().Single().Id);

        // Every call is registered under a name the window takes (the registry of the window refuses any other), once.
        var rpc = new StrictRpc();
        var view = await plugin.OpenCatalogAsync(new Canvas(rpc), CancellationToken.None);
        Assert.IsNotNull(view.Script);
        CollectionAssert.AreEquivalent(
            new[] { "artifacts.context", "artifacts.projects", "artifacts.types", "artifacts.spaces", "artifacts.list", "artifacts.create", "artifacts.install", "artifacts.open", "artifacts.rename", "artifacts.delete", "artifacts.stores", "artifacts.store-connect", "artifacts.store-disconnect", "artifacts.store-signout" },
            rpc.Names.ToArray());

        // Nothing of a store is changed before the tab listed it: a connection is answered as a command that failed, and nothing ran.
        var folder = OperatingSystem.IsWindows() ? @"C:\Drive\Artifacts" : "/Users/me/Drive/Artifacts";
        var refused = await rpc.StreamAsync("artifacts.store-connect", new() { Store = "zip", Location = folder });
        Assert.AreNotEqual(0, refused.Single().ExitCode);
        await Assert.ThrowsExactlyAsync<PluginRpcException>(async () => await rpc.InvokeAsync("artifacts.store-signout", new() { Store = "acme-drive" }));
        Assert.AreEqual(0, alta.Calls.Count);

        alta.Answer = string.Join('\n',
            """{"type":"alta.artifact.store","id":"zip","plugin":null,"locations":[{"id":"/old","name":"old","permanent":false}]}""",
            """{"type":"alta.artifact.store","id":"acme-drive","plugin":"acme","account":"me@example.com","locations":[{"id":"root","name":"My Drive","permanent":true}]}""");
        Assert.AreEqual(alta.Answer, (await rpc.InvokeAsync("artifacts.stores", new())).Records);

        // Each is the command of the user, run for the person; a connection is given the time a sign-in takes.
        Assert.AreEqual(0, (await rpc.StreamAsync("artifacts.store-connect", new() { Store = "zip", Location = folder })).Single().ExitCode);
        Assert.AreEqual(0, (await rpc.StreamAsync("artifacts.store-connect", new() { Store = "acme-drive" })).Single().ExitCode);
        await rpc.InvokeAsync("artifacts.store-disconnect", new() { Store = "zip", Location = "/old" });
        await rpc.InvokeAsync("artifacts.store-signout", new() { Store = "acme-drive" });
        CollectionAssert.AreEqual(new[]
        {
            "artifact stores", $"artifact store connect zip --location={folder}", "artifact store connect acme-drive", "artifact store disconnect zip --location=/old", "artifact store signout acme-drive",
        }, alta.Calls.Select(static call => string.Join(' ', call.Arguments)).ToArray());
        Assert.IsTrue(alta.Calls.All(static call => call.Options is { OnBehalfOfUser: true, SourceSessionId: null }));
        CollectionAssert.AreEqual(new TimeSpan?[] { null, ArtifactsPlugin.StoreConnectPatience, ArtifactsPlugin.StoreConnectPatience, null, null },
            alta.Calls.Select(static call => call.Options.Timeout).ToArray());

        // The place a store has of itself is not forgotten, a store of this computer is not signed out of, and neither runs anything.
        await Assert.ThrowsExactlyAsync<PluginRpcException>(async () => await rpc.InvokeAsync("artifacts.store-disconnect", new() { Store = "acme-drive", Location = "root" }));
        await Assert.ThrowsExactlyAsync<PluginRpcException>(async () => await rpc.InvokeAsync("artifacts.store-signout", new() { Store = "zip" }));
        Assert.AreEqual(5, alta.Calls.Count);
    }

    // The commands of the application, as the test answers them.
    private sealed class PlayedAlta : IPluginAltaService
    {
        public List<(IReadOnlyList<string> Arguments, PluginAltaInvocationOptions Options)> Calls { get; } = [];

        public string Answer { get; set; } = string.Empty;

        public ValueTask<PluginAltaCommandResult> InvokeAsync(IReadOnlyList<string> args, string? stdin = null, PluginAltaInvocationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((args, options ?? new()));
            return new(new PluginAltaCommandResult { ExitCode = 0, TranscriptJsonl = Answer });
        }
    }

    private sealed class Services(IPluginAltaService alta) : IPluginServices
    {
        private readonly IPluginServices _inner = NoopPluginServices.Create();

        public XenoAtom.Logging.Logger Logger => _inner.Logger;

        public IPluginUiService Ui => _inner.Ui;

        public IPluginStateStore State => _inner.State;

        public IPluginDatabase Database => _inner.Database;

        public IPluginWorkspaceService Workspace => _inner.Workspace;

        public IPluginSessionService Sessions => _inner.Sessions;

        public IPluginPromptService Prompts => _inner.Prompts;

        public IPluginAgentService Agents => _inner.Agents;

        public IPluginTaskService Tasks => _inner.Tasks;

        public IPluginAltaService Alta { get; } = alta;
    }

    // The registry of the calls of a canvas, with the two rules of the one of the window: a name it takes, registered once.
    private sealed class StrictRpc : IPluginCanvasRpc
    {
        private readonly Dictionary<string, Delegate> _handlers = new(StringComparer.Ordinal);

        public IReadOnlyCollection<string> Names => _handlers.Keys;

        public bool IsAvailable => true;

        public JsonSerializerOptions JsonOptions { get; set; } = new(JsonSerializerDefaults.Web);

        public void Handle<TRequest, TResult>(string name, PluginRpcHandler<TRequest, TResult> handler) => Add(name, handler);

        public void Handle<TRequest>(string name, PluginRpcVoidHandler<TRequest> handler) => Add(name, handler);

        public void Stream<TRequest, TItem>(string name, PluginRpcStreamHandler<TRequest, TItem> handler) => Add(name, handler);

        public ValueTask PublishAsync<T>(string name, T value, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<ArtifactCatalogAnswer> InvokeAsync(string name, ArtifactCatalogCall call)
            => ((PluginRpcHandler<ArtifactCatalogCall, ArtifactCatalogAnswer>)_handlers[name])(Sent(call), CancellationToken.None);

        public async Task<List<ArtifactCatalogAnswer>> StreamAsync(string name, ArtifactCatalogCall call)
        {
            var items = new List<ArtifactCatalogAnswer>();
            await foreach (var item in ((PluginRpcStreamHandler<ArtifactCatalogCall, ArtifactCatalogAnswer>)_handlers[name])(Sent(call), CancellationToken.None)) items.Add(item);
            return items;
        }

        // A call as the window reads it: from the JSON the page sent, with the options the plugin set.
        private ArtifactCatalogCall Sent(ArtifactCatalogCall call)
        {
            var info = JsonOptions.GetTypeInfo(typeof(ArtifactCatalogCall));
            return (ArtifactCatalogCall)JsonSerializer.Deserialize(JsonSerializer.Serialize(call, info), info)!;
        }

        private void Add(string name, Delegate handler)
        {
            if (!PluginRpc.IsValidName(name)) throw new ArgumentException($"'{name}' is no name of a call.", nameof(name));
            if (!_handlers.TryAdd(name, handler)) throw new ArgumentException($"'{name}' is registered twice.", nameof(name));
        }
    }

    private sealed class Canvas(IPluginCanvasRpc rpc) : PluginCanvasContext
    {
        public override string InstanceId => "instance";

        public override string CanvasId => ArtifactsPlugin.CatalogCanvasId;

        public override string? SpaceId => null;

        public override string? ProjectId => null;

        public override string? SessionId => null;

        public override string? Key => null;

        public override JsonElement? Input => null;

        public override bool IsVisible => true;

        public override bool IsOpen => true;

        public override CancellationToken Closed => CancellationToken.None;

        public override event Action<bool>? VisibilityChanged { add { } remove { } }

        public override IPluginCanvasRpc Rpc { get; } = rpc;

        public override ValueTask SetTitleAsync(string? title, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask SetStatusAsync(string? status, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask UpdateAsync(string html, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask InvalidateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
