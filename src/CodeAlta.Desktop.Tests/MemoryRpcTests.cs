using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class MemoryRpcTests
{
    private const string Epoch = "epoch-1";

    [TestMethod]
    public async Task GetDraftMode_ResolvesDefaultOverrideSandboxAndConfidentiality()
    {
        await using var f = await Fixture.CreateAsync();
        var project = await f.Host.ProjectCatalog.UpsertFromPathAsync(f.Host.CurrentProject!.ProjectPath);

        Assert.AreEqual("stale_epoch", (await f.Service.GetDraftModeAsync(
            new("other", null, project.Id, "acp:antigravity", "gemini-4-neon", null, null, false), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await f.Service.GetDraftModeAsync(
            new(Epoch, null, project.Id, "acp:antigravity", "gemini-4-neon", null, "bogus", false), CancellationToken.None)).Status);

        var defaultDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", null, null, false), CancellationToken.None);
        Assert.AreEqual("ok", defaultDraft.Status);
        Assert.AreEqual("read_write", defaultDraft.RequestedMode);
        Assert.AreEqual("read_write", defaultDraft.EffectiveMode);
        Assert.IsFalse(defaultDraft.IsConfidential);
        Assert.IsFalse(defaultDraft.IsSandboxed);
        Assert.IsFalse(defaultDraft.WritesPendingOnly);

        var readOnlyDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", null, "read_only", false), CancellationToken.None);
        Assert.AreEqual("ok", readOnlyDraft.Status);
        Assert.AreEqual("read_only", readOnlyDraft.RequestedMode);
        Assert.AreEqual("read_only", readOnlyDraft.EffectiveMode);

        var sandboxedDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", "workspace", "read_write", false), CancellationToken.None);
        Assert.AreEqual("ok", sandboxedDraft.Status);
        Assert.IsTrue(sandboxedDraft.IsSandboxed);
        Assert.IsTrue(sandboxedDraft.WritesPendingOnly);
        Assert.IsTrue(sandboxedDraft.ProjectScopeOnly);

        var confidentialDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", null, "read_write", true), CancellationToken.None);
        Assert.AreEqual("ok", confidentialDraft.Status);
        Assert.IsTrue(confidentialDraft.IsConfidential);
        Assert.AreEqual("read_write", confidentialDraft.RequestedMode);
        Assert.AreEqual("off", confidentialDraft.EffectiveMode);

        // When global memory is disabled, requested read_write narrows to effective off.
        var configStore = new CodeAltaConfigStore(f.Host.CatalogOptions);
        configStore.SaveGlobalMemorySettings(configStore.LoadGlobalMemorySettings() with { Enabled = false });
        var disabledDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", null, "read_write", false), CancellationToken.None);
        Assert.AreEqual("ok", disabledDraft.Status);
        Assert.AreEqual("read_write", disabledDraft.RequestedMode);
        Assert.AreEqual("off", disabledDraft.EffectiveMode);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root;

        private Fixture(string root, CodeAltaHost host, MemoryService service) => (_root, Host, Service) = (root, host, service);

        public CodeAltaHost Host { get; }

        public MemoryService Service { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-memory-rpc-" + Guid.NewGuid().ToString("N"))).FullName;
            var global = Directory.CreateDirectory(Path.Combine(root, "global")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions { GlobalRoot = global, CurrentProjectPath = project, IsHeadless = true, StartPlugins = false },
                CancellationToken.None);
            return new(root, host, new MemoryService(host, Epoch));
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }
}
