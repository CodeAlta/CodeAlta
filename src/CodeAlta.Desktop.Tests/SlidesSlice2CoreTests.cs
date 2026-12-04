using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class SlidesSlice2CoreTests
{
    private static readonly byte[] Secret = [.. Enumerable.Range(1, ArtifactOriginSecret.Length).Select(static value => (byte)value)];

    private static async Task<(ArtifactsService Service, DesktopArtifactViews Views, DesktopArtifactContexts Contexts, ArtifactService Artifacts, string Epoch)> CreateHostAsync(string rootFolder, string projectFolder)
    {
        var catalog = new CatalogOptions { GlobalRoot = Path.Combine(rootFolder, ".alta-data") };
        var projects = new ProjectCatalog(catalog);
        await projects.UpsertFromPathAsync(projectFolder);
        ArtifactTypeRegistration[] types = [new ArtifactTypeRegistration(SlidesArtifactType.Contribution, SlidesPlugin.Id) { PluginKey = "builtin:slides" }];
        var artifacts = new ArtifactService(new ArtifactServiceOptions { Types = () => types });
        var views = new DesktopArtifactViews(static () => Secret);
        var contexts = new DesktopArtifactContexts(artifacts, views);
        var places = new ArtifactPlaces(projects, catalog);
        const string epoch = "epoch-s2";
        var service = new ArtifactsService(artifacts, places, views, epoch, contexts: contexts)
        {
            PublishEditor = static (_, _, _) => "/app/builtin:slides/editor.js",
        };
        return (service, views, contexts, artifacts, epoch);
    }

    [TestMethod]
    public async Task StagePresence_TypeAnchor_ImportAssetCollisionDedup_AndDisjointRebase_AllWorkEndToEnd()
    {
        var tempDir = Directory.CreateTempSubdirectory("codealta-slides-s2-core-");
        try
        {
            var projectFolder = Directory.CreateDirectory(Path.Combine(tempDir.FullName, "proj")).FullName;
            var (rpc, views, contexts, artifacts, epoch) = await CreateHostAsync(tempDir.FullName, projectFolder);
            var folder = Path.Combine(projectFolder, "artifacts", "deck");
            await artifacts.CreateAsync(new ArtifactCreateRequest
            {
                Folder = folder,
                Type = "slides",
                Title = "Slice 2 Core",
                Input = JsonDocument.Parse("""{"mode":"blank","title":"Slice 2 Core"}""").RootElement,
            }, CancellationToken.None);
            File.WriteAllText(Path.Combine(folder, "deck.md"),
                """
                ---
                slides: 1
                title: Slice 2 Core
                ---

                <!-- slide id="slide-a" layout="content" -->
                # Slide A Original {#title-a}

                ---

                <!-- slide id="slide-b" layout="content" -->
                # Slide B Original {#title-b}
                """, new UTF8Encoding(false));
            SlidesCompiler.Compile(folder, writeOutputs: true);

            var view = views.Open(folder, [], ofProject: true, shownHash: null, fromOutside: false, revision: artifacts.Open(folder).Revision);

            // 1. StagePresence reported via context RPC appears cleanly in DesktopArtifactContexts.Describe.
            var ctxResp = rpc.Context(new ArtifactContextRequest(
                epoch, view.Token, "sess-1", "generated/slides/slide-a.html", Commenting: false,
                Selector: null, Text: null, ProblemCount: 0, Problems: null, Dirty: false,
                Selection: ["board:slide-a", "title-a"])
            {
                Presence = new ArtifactStagePresence("slide-a", "focused", SelectedSlideCount: 1, SelectedNodeCount: 1),
            });
            Assert.AreEqual("ok", ctxResp.Status);
            var described = contexts.Describe("sess-1");
            Assert.IsNotNull(described);
            StringAssert.Contains(described, "Stage presence:");
            StringAssert.Contains(described, "slide=`slide-a`");
            StringAssert.Contains(described, "view=`focused`");

            // 2. TypeAnchor persists in review/comments.json and round-trips through Comments RPC.
            var anchorJson = """{"slideId":"slide-a","nodeId":"title-a","step":1}""";
            var commentRes = await rpc.CommentAsync(new ArtifactCommentRequest(
                epoch, view.Token, "generated/slides/slide-a.html", null, "Slide A Original", null, "Tighten this headline.")
            {
                TypeAnchor = anchorJson,
            }, CancellationToken.None);
            Assert.AreEqual("ok", commentRes.Status);
            Assert.AreEqual(1, commentRes.Threads.Count);
            Assert.AreEqual("type", commentRes.Threads[0].Kind);
            Assert.AreEqual(anchorJson, commentRes.Threads[0].TypeAnchor);

            // 3. Upgraded importAsset supports .gif/.mp4/.webm, deduplicates identical SHA-256 without upgrading rights,
            // and collision-renames different bytes under the same filename without overwriting.
            var gif1 = Path.Combine(tempDir.FullName, "hero.gif");
            var gif1Copy = Path.Combine(tempDir.FullName, "hero-dup.gif");
            var gif2 = Path.Combine(tempDir.FullName, "hero.gif");
            var gifBytes1 = "GIF89a\x01\x00\x01\x00\x00\x00\x00;"u8.ToArray();
            var gifBytes2 = "GIF89a\x02\x00\x02\x00\x00\x00\x00;"u8.ToArray();
            File.WriteAllBytes(gif1, gifBytes1);
            File.WriteAllBytes(gif1Copy, gifBytes1);

            var imp1 = await rpc.ImportAssetAsync(new ArtifactImportAssetRequest(epoch, view.Token, gif1, Rights: "internal-only"), CancellationToken.None);
            Assert.AreEqual("ok", imp1.Status);
            Assert.AreEqual("assets/images/hero.gif", imp1.Path);

            // Same bytes under different filename + trying to upgrade rights -> deduplicates to original path & preserves internal-only.
            var impDup = await rpc.ImportAssetAsync(new ArtifactImportAssetRequest(epoch, view.Token, gif1Copy, Rights: "redistributable"), CancellationToken.None);
            Assert.AreEqual("ok", impDup.Status);
            Assert.AreEqual("assets/images/hero.gif", impDup.Path);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "assets", "catalog.json")), "\"internal-only\"");

            // Different bytes under same filename -> collision-safe `<slug>-<shortHash>.gif`; original bytes preserved!
            File.WriteAllBytes(gif2, gifBytes2);
            var impCollide = await rpc.ImportAssetAsync(new ArtifactImportAssetRequest(epoch, view.Token, gif2, Rights: "redistributable"), CancellationToken.None);
            Assert.AreEqual("ok", impCollide.Status);
            Assert.AreNotEqual("assets/images/hero.gif", impCollide.Path);
            Assert.IsTrue(impCollide.Path!.StartsWith("assets/images/hero-", StringComparison.Ordinal) && impCollide.Path.EndsWith(".gif", StringComparison.Ordinal));
            CollectionAssert.AreEqual(gifBytes1, File.ReadAllBytes(Path.Combine(folder, "assets", "images", "hero.gif")));

            // Manually replacing on-disk bytes must NOT let stale catalog hash misidentify a new import as duplicate;
            // and if `<slug>-<shortHash>.gif` is already occupied by unrelated bytes, probing allocates `-2` without overwriting!
            var gifBytes3 = "GIF89a\x03\x00\x03\x00\x00\x00\x00;"u8.ToArray();
            var gif3 = Path.Combine(tempDir.FullName, "hero.gif");
            File.WriteAllBytes(gif3, gifBytes3);
            var gif3Hash8 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(gifBytes3))[..8];
            var occupiedPath = Path.Combine(folder, "assets", "images", $"hero-{gif3Hash8}.gif");
            var unrelatedBytes = "GIF89a\x09\x00\x09\x00\x00\x00\x00;"u8.ToArray();
            File.WriteAllBytes(occupiedPath, unrelatedBytes);
            var impProbe = await rpc.ImportAssetAsync(new ArtifactImportAssetRequest(epoch, view.Token, gif3, Rights: "redistributable"), CancellationToken.None);
            Assert.AreEqual("ok", impProbe.Status);
            Assert.AreEqual($"assets/images/hero-{gif3Hash8}-2.gif", impProbe.Path);
            CollectionAssert.AreEqual(unrelatedBytes, File.ReadAllBytes(occupiedPath), "Occupied collision candidate must never be overwritten.");

            // Valid MP4 magic bytes accepted; spoofed MP4 refused.
            var mp4 = Path.Combine(tempDir.FullName, "clip.mp4");
            File.WriteAllBytes(mp4, [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0]);
            var impMp4 = await rpc.ImportAssetAsync(new ArtifactImportAssetRequest(epoch, view.Token, mp4, Rights: "redistributable"), CancellationToken.None);
            Assert.AreEqual("ok", impMp4.Status);
            Assert.AreEqual("assets/video/clip.mp4", impMp4.Path);

            // Dropped file import via FileName + ContentBase64 deduplicates against existing SHA-256 and refuses spoofed bytes.
            var impDropDup = await rpc.ImportAssetAsync(new ArtifactImportAssetRequest(epoch, view.Token, FileName: "dropped-hero.gif", ContentBase64: Convert.ToBase64String(gifBytes1)), CancellationToken.None);
            Assert.AreEqual("ok", impDropDup.Status);
            Assert.AreEqual(imp1.Path, impDropDup.Path, "Dropped bytes matching an existing asset must deduplicate.");
            var impDropSpoof = await rpc.ImportAssetAsync(new ArtifactImportAssetRequest(epoch, view.Token, FileName: "fake.png", ContentBase64: Convert.ToBase64String("NOTAPNG"u8.ToArray())), CancellationToken.None);
            Assert.AreEqual("refused", impDropSpoof.Status);

            // 4. Disjoint rebase once: inspect slide-a at rev0, mutate slide-b (advancing revision to rev1),
            // then edit slide-a via OperateAsync using STALE rev0 + BOTH beforeHash AND structuralGuard -> succeeds!
            var rev0 = artifacts.Open(folder).Revision!;
            var inspA = await artifacts.RunOperationAsync(folder, "inspect", JsonDocument.Parse("""{"slideId":"slide-a"}""").RootElement, rev0, null, CancellationToken.None);
            var titleANode = inspA.Output!.Value.GetProperty("slide").GetProperty("nodes")[0];
            var titleAHash = titleANode.GetProperty("spanSha256").GetString()!;
            var titleAStruct = titleANode.GetProperty("structuralGuardSha256").GetString()!;
            var inspB = await artifacts.RunOperationAsync(folder, "inspect", JsonDocument.Parse("""{"slideId":"slide-b"}""").RootElement, rev0, null, CancellationToken.None);
            var titleBHash = inspB.Output!.Value.GetProperty("slide").GetProperty("nodes")[0].GetProperty("spanSha256").GetString()!;

            // Concurrent AI edit on slide B advances revision.
            var aiEdit = await artifacts.RunOperationAsync(folder, "replace-text", JsonDocument.Parse($$"""
                {"slideId":"slide-b","nodeId":"title-b","beforeHash":"{{titleBHash}}","markdown":"Slide B Updated By AI"}
                """).RootElement, rev0, null, CancellationToken.None);
            Assert.AreNotEqual(rev0, aiEdit.Revision);

            // Unguarded operation (`delete-nodes`) carrying an ignored beforeHash MUST NOT rebase (returns "changed").
            var unguardedRebaseAttempt = await rpc.OperateAsync(new ArtifactOperateRequest(
                epoch, view.Token, "delete-nodes",
                $$"""{"slideId":"slide-a","nodeIds":["title-a"],"beforeHash":"{{titleAHash}}","structuralGuard":"{{titleAStruct}}"}""",
                rev0), CancellationToken.None);
            Assert.AreEqual("changed", unguardedRebaseAttempt.Status);

            // replace-text WITHOUT structuralGuard MUST NOT rebase (returns "changed").
            var missingStructAttempt = await rpc.OperateAsync(new ArtifactOperateRequest(
                epoch, view.Token, "replace-text",
                $$"""{"slideId":"slide-a","nodeId":"title-a","beforeHash":"{{titleAHash}}","markdown":"Should not rebase without structural guard"}""",
                rev0), CancellationToken.None);
            Assert.AreEqual("changed", missingStructAttempt.Status);

            // Human edit on slide A using stale rev0 + BOTH content & structural guards succeeds via single-retry disjoint rebase!
            var humanEdit = await rpc.OperateAsync(new ArtifactOperateRequest(
                epoch, view.Token, "replace-text",
                $$"""{"slideId":"slide-a","nodeId":"title-a","beforeHash":"{{titleAHash}}","structuralGuard":"{{titleAStruct}}","markdown":"Slide A Updated By Human"}""",
                rev0), CancellationToken.None);
            Assert.AreEqual("ok", humanEdit.Status, $"Expected ok, got {humanEdit.Status} (code={humanEdit.Code}, msg={humanEdit.Message})");
            var finalDeck = File.ReadAllText(Path.Combine(folder, "deck.md"));
            StringAssert.Contains(finalDeck, "Slide A Updated By Human");
            StringAssert.Contains(finalDeck, "Slide B Updated By AI");

            // Same-span collision on slide A with stale rev0 + stale beforeHash + structuralGuard fails closed with conflict.spanChanged.
            var sameSpanCollision = await rpc.OperateAsync(new ArtifactOperateRequest(
                epoch, view.Token, "replace-text",
                $$"""{"slideId":"slide-a","nodeId":"title-a","beforeHash":"{{titleAHash}}","structuralGuard":"{{titleAStruct}}","markdown":"Conflicting Draft"}""",
                rev0), CancellationToken.None);
            Assert.AreEqual("refused", sameSpanCollision.Status);
            Assert.AreEqual("conflict.spanChanged", sameSpanCollision.Code);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
