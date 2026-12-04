using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Plugin.Slides.Compile;
using NeoAstra;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class SlidesAudienceIsolationTests
{
    private const string NotesSentinel = "AUDIENCE_ROUTE_SECRET_SPEAKER_NOTE_5512";
    private const string SkippedSentinel = "AUDIENCE_ROUTE_SKIPPED_SLIDE_BODY_9914";
    private const string ReviewSentinel = "AUDIENCE_ROUTE_REVIEW_COMMENT_3308";
    private const string UnusedAssetSentinel = "AUDIENCE_ROUTE_UNUSED_ASSET_6642";
    private static readonly byte[] PixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    [TestMethod]
    public void FrozenAudienceSnapshot_IsolatesNotesSourceReviewUnusedAssetsHelperAndPostStartEdits()
    {
        var tempDir = Directory.CreateTempSubdirectory("codealta-audience-iso-");
        try
        {
            var folder = tempDir.FullName;
            Directory.CreateDirectory(Path.Combine(folder, "assets"));
            Directory.CreateDirectory(Path.Combine(folder, "slides"));
            Directory.CreateDirectory(Path.Combine(folder, "review"));

            File.WriteAllText(Path.Combine(folder, "artifact.json"),
                """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "slides", "entry": "index.html", "card": { "title": "Audience Isolation Test" } }""",
                new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(folder, "assets", "pixel.png"), PixelPng);
            File.WriteAllText(Path.Combine(folder, "assets", "unused-secret.txt"), UnusedAssetSentinel);
            File.WriteAllText(Path.Combine(folder, "review", "comments.json"), $$"""{"threads":[{"body":"{{ReviewSentinel}}"}]}""");
            File.WriteAllText(Path.Combine(folder, "slides", "intro.md"),
                $"<!-- slide id=\"intro\" -->\n# Frozen Public Title\n\n![Pixel](assets/pixel.png)\n\n::: notes\n{NotesSentinel}\n:::\n",
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(folder, "deck.md"),
                $"---\nslides: 1\ntitle: Audience Isolation Test\n---\n\n<!-- include src=\"slides/intro.md\" -->\n\n---\n\n" +
                $"<!-- slide id=\"hidden\" skip=\"true\" -->\n# Hidden Appendix\n\n{SkippedSentinel}\n",
                new UTF8Encoding(false));

            SlidesCompiler.Compile(folder, writeOutputs: true);
            // Tampering with index.html on disk before Start MUST NOT leak into the frozen show because Start compiles in memory.
            File.WriteAllText(Path.Combine(folder, "index.html"), "<html><body>TAMPERED_INDEX_ON_DISK</body></html>", new UTF8Encoding(false));

            var secret = new byte[32];
            var fakeHelper = Encoding.UTF8.GetBytes("/* DESKTOP_HELPER_BRIDGE_INJECTED */");
            var views = new DesktopArtifactViews(() => secret, fakeHelper);
            var view = views.Open(folder, [], ofProject: true, shownHash: null);
            var controller = new PresentationShowController(views);

            var show = controller.Start(view, "rev-initial");
            Assert.AreEqual(1, show.SlideCount, "Skipped slide must not be counted as visible.");
            var audiencePrefix = show.AudienceUrl[..^"index.html".Length];

            // Navigation gate allows audience URL in an iframe only while open, and never on main frame.
            Assert.AreEqual(NeoDecisionAction.Allow, DesktopApplication.DecideNavigation(new NeoNavigationRequest(new Uri(show.AudienceUrl), false), views).Action);
            Assert.AreEqual(NeoDecisionAction.Cancel, DesktopApplication.DecideNavigation(new NeoNavigationRequest(new Uri(show.AudienceUrl), true), views).Action);

            // 1. Audience index.html and referenced asset return 200 OK with ZERO helper injection and ZERO leaks.
            var indexResp = views.GetResponse(Req(show.AudienceUrl, NeoResourceKind.Document));
            Assert.IsNotNull(indexResp);
            Assert.AreEqual(200, indexResp!.StatusCode);
            var indexBody = Text(indexResp);
            StringAssert.Contains(indexBody, "Frozen Public Title");
            Assert.IsFalse(indexBody.Contains("TAMPERED_INDEX_ON_DISK", StringComparison.Ordinal), "Start must compile audience HTML in memory, never trusting disk index.html.");
            Assert.IsFalse(indexBody.Contains("DESKTOP_HELPER_BRIDGE_INJECTED", StringComparison.Ordinal), "Audience HTML must NEVER receive Desktop helper script.");
            Assert.IsFalse(indexBody.Contains("helper.js", StringComparison.Ordinal), "Audience HTML must NEVER reference helper.js.");
            Assert.IsFalse(indexBody.Contains(NotesSentinel, StringComparison.Ordinal), "Speaker notes must NEVER appear in audience HTML.");
            Assert.IsFalse(indexBody.Contains(SkippedSentinel, StringComparison.Ordinal), "Skipped slide must NEVER appear in audience HTML.");
            Assert.IsFalse(indexBody.Contains(ReviewSentinel, StringComparison.Ordinal), "Review comments must NEVER appear in audience HTML.");

            var assetResp = views.GetResponse(Req(audiencePrefix + "assets/pixel.png", NeoResourceKind.Image));
            Assert.IsNotNull(assetResp);
            Assert.AreEqual(200, assetResp!.StatusCode);

            // 2. Source Markdown, review, unused assets, and Desktop helper path MUST all return 404 on the audience route.
            foreach (var blocked in new[] { "deck.md", "slides/intro.md", "review/comments.json", "assets/unused-secret.txt", "_codealta/helper.js", "__codealta/helper.js", "generated/deck.json" })
            {
                var blockedResp = views.GetResponse(Req(audiencePrefix + blocked, NeoResourceKind.Fetch));
                Assert.AreEqual(404, blockedResp!.StatusCode, $"Audience route MUST refuse `{blocked}` with 404.");
            }

            // 3. Mutating deck.md and recompiling on disk AFTER starting the show does NOT alter the frozen audience snapshot.
            File.WriteAllText(Path.Combine(folder, "slides", "intro.md"), "<!-- slide id=\"intro\" -->\n# MUTATED_AFTER_START\n", new UTF8Encoding(false));
            SlidesCompiler.Compile(folder, writeOutputs: true);
            var frozenAgain = views.GetResponse(Req(show.AudienceUrl, NeoResourceKind.Document));
            var frozenBody = Text(frozenAgain!);
            StringAssert.Contains(frozenBody, "Frozen Public Title");
            Assert.IsFalse(frozenBody.Contains("MUTATED_AFTER_START", StringComparison.Ordinal), "Frozen audience route must ignore background disk edits.");

            // 4. Stopping the show immediately revokes the audience URL (404) and closes the navigation gate.
            Assert.IsTrue(controller.Stop(show.ShowId));
            var afterStop = views.GetResponse(Req(show.AudienceUrl, NeoResourceKind.Document));
            Assert.AreEqual(404, afterStop!.StatusCode, "Audience route must return 404 immediately after Stop.");
            Assert.AreEqual(NeoDecisionAction.Cancel, DesktopApplication.DecideNavigation(new NeoNavigationRequest(new Uri(show.AudienceUrl), false), views).Action);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static NeoResourceRequest Req(string url, NeoResourceKind kind)
        => new(new Uri(url), "GET", new Dictionary<string, string>(), null, kind, false, ReadOnlyMemory<byte>.Empty);

    private static string Text(NeoResourceResponse response) => Encoding.UTF8.GetString(response.Bytes.Span);
}
