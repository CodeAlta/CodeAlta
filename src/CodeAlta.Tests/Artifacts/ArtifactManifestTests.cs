using System.Text;
using System.Text.Json.Nodes;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactManifestTests
{
    private const string Valid = """
        {
          "schemaVersion": 1,
          "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112",
          "type": "page",
          "typeVersion": 1,
          "bridgeVersion": "1.0",
          "entry": "index.html",
          "card": { "title": "API latency", "icon": "layout-dashboard", "color": "#2d72d2", "banner": "card/banner.webp", "badge": "new" },
          "capabilities": { "libraries": ["echarts@6"], "network": ["https://cdn.example.com"] },
          "typeData": { "slides": [1, 2, { "notes": "kept as written" }] },
          "addedByALaterCodeAlta": { "keep": true }
        }
        """;

    [TestMethod]
    public void AManifest_IsRead_AndWrittenBackWithTheMembersThisVersionDoesNotKnow()
    {
        var read = Read(Valid);

        Assert.AreEqual(ArtifactManifestState.Current, read.State);
        Assert.IsEmpty(read.Problems);
        Assert.IsTrue(read.IsWritable);
        Assert.AreEqual("page", read.Manifest!.Type);
        Assert.AreEqual("API latency", read.Manifest.Card!.Title);
        Assert.IsTrue(read.Manifest.Capabilities!.Storage, "The storage of the page is on unless the manifest turns it off.");
        Assert.IsFalse(read.Manifest.Capabilities.Sessions);

        var written = ArtifactManifestFile.Write(read.Manifest);
        Assert.AreEqual((byte)'\n', written[^1]);
        var root = JsonNode.Parse(written)!.AsObject();
        Assert.IsTrue(root["addedByALaterCodeAlta"]!["keep"]!.GetValue<bool>(), "A member this version does not know is written back.");
        Assert.AreEqual("new", root["card"]!["badge"]!.GetValue<string>(), "And so is one inside a member it knows.");
        Assert.AreEqual("kept as written", root["typeData"]!["slides"]![2]!["notes"]!.GetValue<string>(), "What the type owns is kept as it is.");

        var again = ArtifactManifestFile.Read(written);
        Assert.AreEqual(ArtifactManifestState.Current, again.State);
        CollectionAssert.AreEqual(written, ArtifactManifestFile.Write(again.Manifest!), "Reading and writing again changes nothing.");
    }

    [TestMethod]
    public void AManifestOfALaterTypeAndALaterBridge_IsRead_AndWrittenBackAsItNamesThem()
    {
        // The version of its type and the bridge its page was written for are not the format of the manifest: this
        // version reads it, and what it writes names them as they were. The plugin of the type refuses what is newer
        // than it writes, and a page of another bridge is told so when it starts.
        var read = Read(Valid.Replace("\"typeVersion\": 1", "\"typeVersion\": 9", StringComparison.Ordinal).Replace("\"bridgeVersion\": \"1.0\"", "\"bridgeVersion\": \"3.2\"", StringComparison.Ordinal));

        Assert.AreEqual((ArtifactManifestState.Current, 9, "3.2"), (read.State, read.Manifest!.TypeVersion, read.Manifest.BridgeVersion));
        Assert.IsEmpty(read.Problems);
        var root = JsonNode.Parse(ArtifactManifestFile.Write(read.Manifest with { Card = read.Manifest.Card! with { Title = "Renamed" } }))!.AsObject();
        Assert.AreEqual((9, "3.2", "Renamed"), (root["typeVersion"]!.GetValue<int>(), root["bridgeVersion"]!.GetValue<string>(), root["card"]!["title"]!.GetValue<string>()));
        Assert.IsTrue(root["addedByALaterCodeAlta"]!["keep"]!.GetValue<bool>());
    }

    [TestMethod]
    public void EveryProblemOfAManifest_IsReported_NotTheFirstOnly()
    {
        var read = Read("""
            {
              "schemaVersion": 1,
              "id": "019A2F7C-3E18-7B20-9A14-8D2F41C0E112",
              "type": "Page",
              "typeVersion": 0,
              "bridgeVersion": "1",
              "entry": "../index.html",
              "capabilities": { "network": ["http://cdn.example.com", "https://cdn.example.com/lib"], "libraries": ["echarts"] },
              "plugin": { "entry": "assets/plugin.cs" },
              "viewport": { "mode": "fixed", "width": 1280 },
              "tweaks": [{ "id": "accent", "label": "Accent", "kind": "color" }, { "id": "accent", "label": "Again", "kind": "color" }],
              "typeData": []
            }
            """);

        Assert.AreEqual(ArtifactManifestState.Invalid, read.State);
        Assert.IsFalse(read.IsWritable);
        CollectionAssert.AreEquivalent(
            new[]
            {
                "manifest.id", "manifest.type", "manifest.typeVersion", "manifest.bridgeVersion", "manifest.entry", "manifest.card",
                "manifest.capabilities.network", "manifest.capabilities.libraries", "manifest.plugin.entry", "manifest.viewport", "manifest.tweaks", "manifest.typeData",
            },
            read.Problems.Select(static problem => problem.Code).ToArray());
    }

    [TestMethod]
    [DataRow("card/banner.webp", DisplayName = "a file of the card")]
    [DataRow("plugin/index.html", DisplayName = "a file of the plugin")]
    [DataRow("vendor/echarts@6/index.html", DisplayName = "a vendored file")]
    [DataRow("_codealta/helper.html", DisplayName = "a path of the host")]
    [DataRow("artifact.json", DisplayName = "the manifest")]
    [DataRow("index.js", DisplayName = "not a page")]
    [DataRow("/index.html", DisplayName = "rooted")]
    [DataRow("pages\\index.html", DisplayName = "a backslash")]
    public void TheEntry_IsAPageOfTheType_NeverAFileTheCoreKeeps(string entry)
    {
        var read = Read(Valid.Replace("\"index.html\"", JsonValue.Create(entry).ToJsonString(), StringComparison.Ordinal));

        Assert.AreEqual(ArtifactManifestState.Invalid, read.State);
        Assert.AreEqual("manifest.entry", read.Problems.Single().Code);
    }

    [TestMethod]
    public void AManifestOfANewerVersion_IsReadForWhatIsUnderstood_AndIsNeverWritten()
    {
        // A newer CodeAlta may have changed the rules: nothing is checked, and nothing is written over it.
        var read = Read(Valid.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 7", StringComparison.Ordinal).Replace("\"page\"", "\"Some.New/Kind\"", StringComparison.Ordinal));

        Assert.AreEqual(ArtifactManifestState.Newer, read.State);
        Assert.IsFalse(read.IsWritable);
        Assert.IsEmpty(read.Problems);
        Assert.AreEqual("API latency", read.Manifest!.Card!.Title);
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactManifestFile.Write(read.Manifest));
    }

    [TestMethod]
    public void AMemberOfANewerVersionWhoseShapeChanged_IsLeftOut_AndTheRestIsStillRead()
    {
        // The viewport is a text now, a tweak has a minimum that is one: what the viewer understands is still there.
        var read = Read("""
            {
              "schemaVersion": 2, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "page", "entry": "index.html",
              "card": { "title": "Still shown", "color": 5 }, "viewport": "wide",
              "tweaks": [{ "id": "a", "label": "A", "kind": "number", "min": "low" }]
            }
            """);

        Assert.AreEqual(ArtifactManifestState.Newer, read.State);
        Assert.IsFalse(read.IsWritable);
        Assert.AreEqual("index.html", read.Manifest!.Entry);
        Assert.AreEqual("Still shown", read.Manifest.Card!.Title);
        Assert.IsNull(read.Manifest.Card.Color);
        Assert.IsNull(read.Manifest.Viewport);
        Assert.IsNull(read.Manifest.Tweaks);

        // A manifest whose card itself is something else has no card, and is still a manifest.
        var other = Read("""{ "schemaVersion": 2, "type": "page", "card": "now a string" }""");
        Assert.AreEqual(ArtifactManifestState.Newer, other.State);
        Assert.IsNull(other.Manifest!.Card);
        Assert.AreEqual("page", other.Manifest.Type);
    }

    [TestMethod]
    public void AManifestThatIsLargeWhenIndented_IsWrittenOnOneLine_AndIsStillRead()
    {
        // 100,000 zeroes in a member this version does not know: under the limit as they are, over it one per line.
        var zeroes = string.Join(",", Enumerable.Repeat("0", 100_000));
        var read = Read(Valid.Replace("\"addedByALaterCodeAlta\": { \"keep\": true }", $"\"addedByALaterCodeAlta\": [{zeroes}]", StringComparison.Ordinal));
        Assert.AreEqual(ArtifactManifestState.Current, read.State);

        var written = ArtifactManifestFile.Write(read.Manifest!);

        Assert.IsLessThanOrEqualTo(ArtifactManifest.MaximumBytes, written.Length);
        Assert.AreEqual(ArtifactManifestState.Current, ArtifactManifestFile.Read(written).State, "What is written is read again.");

        var tooLarge = read.Manifest! with { Card = read.Manifest.Card! with { Extra = new() { ["blob"] = System.Text.Json.JsonSerializer.SerializeToElement(new string('x', ArtifactManifest.MaximumBytes)) } } };
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactManifestFile.Write(tooLarge));
    }

    [TestMethod]
    public void AManifestOfAnOlderVersion_IsUpgradedInMemory_OneVersionAtATime()
    {
        var calls = new List<string>();
        var migrator = new ArtifactManifestMigrator(
        [
            root =>
            {
                calls.Add("1 to 2");
                // Version 1 of this test kept the title at the root.
                root["card"] = new JsonObject { ["title"] = root["title"]!.GetValue<string>() };
                root.Remove("title");
            },
            root =>
            {
                calls.Add("2 to 3");
                root["entry"] = root["page"]!.GetValue<string>();
                root.Remove("page");
            },
        ]);
        const string first = """{ "schemaVersion": 1, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "page", "title": "Old", "page": "index.md", "unknown": 1 }""";

        var read = ArtifactManifestFile.Read(Encoding.UTF8.GetBytes(first), migrator);

        Assert.AreEqual(ArtifactManifestState.NeedsUpgrade, read.State);
        Assert.IsEmpty(read.Problems);
        Assert.IsTrue(read.IsWritable);
        CollectionAssert.AreEqual(new[] { "1 to 2", "2 to 3" }, calls);
        Assert.AreEqual(3, read.Manifest!.SchemaVersion);
        Assert.AreEqual("Old", read.Manifest.Card!.Title);
        Assert.AreEqual("index.md", read.Manifest.Entry);
        Assert.IsTrue(read.Manifest.Extra!.ContainsKey("unknown"), "A step keeps what it does not know.");

        // A manifest in between takes the steps it misses only, and one of the current version takes none.
        calls.Clear();
        const string second = """{ "schemaVersion": 2, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "page", "card": { "title": "Old" }, "page": "index.md" }""";
        Assert.AreEqual(ArtifactManifestState.NeedsUpgrade, ArtifactManifestFile.Read(Encoding.UTF8.GetBytes(second), migrator).State);
        CollectionAssert.AreEqual(new[] { "2 to 3" }, calls);
        calls.Clear();
        const string third = """{ "schemaVersion": 3, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "page", "card": { "title": "Old" }, "entry": "index.md" }""";
        Assert.AreEqual(ArtifactManifestState.Current, ArtifactManifestFile.Read(Encoding.UTF8.GetBytes(third), migrator).State);
        Assert.IsEmpty(calls);
    }

    [TestMethod]
    public void AnUpgradeThatFails_RefusesTheManifest_AndSaysWhichStep()
    {
        var migrator = new ArtifactManifestMigrator([static root => _ = root["title"]!.GetValue<int>()]);

        var read = ArtifactManifestFile.Read("""{ "schemaVersion": 1, "title": "not a number" }"""u8, migrator);

        Assert.AreEqual(ArtifactManifestState.Invalid, read.State);
        Assert.IsNull(read.Manifest);
        Assert.AreEqual("manifest.upgrade", read.Problems.Single().Code);
        Assert.Contains("version 1", read.Problems.Single().Message);
    }

    [TestMethod]
    [DataRow("not json", "manifest.json")]
    [DataRow("[1, 2]", "manifest.json")]
    [DataRow("{ \"id\": \"x\" }", "manifest.schemaVersion")]
    [DataRow("{ \"schemaVersion\": \"1\" }", "manifest.schemaVersion")]
    [DataRow("{ \"schemaVersion\": 0 }", "manifest.schemaVersion")]
    [DataRow("{ \"schemaVersion\": 1, \"card\": 3 }", "manifest.shape")]
    [DataRow("{ \"schemaVersion\": 1, \"type\": \"page\", \"type\": \"other\" }", "manifest.json")]
    [DataRow("{ \"schemaVersion\": 1, \"card\": { \"title\": \"a\", \"title\": \"b\" } }", "manifest.json")]
    public void WhatIsNotAManifest_IsRefusedWithItsReason(string content, string code)
    {
        var read = Read(content);

        Assert.AreEqual(ArtifactManifestState.Invalid, read.State);
        Assert.IsNull(read.Manifest);
        Assert.AreEqual(code, read.Problems.Single().Code);
    }

    [TestMethod]
    public void AManifestLargerThanTheLimit_IsNotParsed()
    {
        var content = new byte[ArtifactManifest.MaximumBytes + 1];
        content.AsSpan().Fill((byte)' ');

        Assert.AreEqual("manifest.size", ArtifactManifestFile.Read(content).Problems.Single().Code);
    }

    [TestMethod]
    [DataRow("index.html")]
    [DataRow("assets/img/logo.png")]
    [DataRow("slides/01 intro.json")]
    [DataRow("vendor/echarts@6/echarts.min.js")]
    [DataRow(".hidden/file")]
    public void APathInsideAnArtifact_IsSafe(string path) => Assert.IsTrue(ArtifactPath.IsSafe(path));

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("/etc/passwd")]
    [DataRow("assets/")]
    [DataRow("../outside.txt")]
    [DataRow("assets/../../outside.txt")]
    [DataRow("assets/./logo.png")]
    [DataRow("assets//logo.png")]
    [DataRow("assets\\logo.png")]
    [DataRow("C:/Windows/win.ini")]
    [DataRow("assets/file.txt:stream")]
    [DataRow("assets/name.")]
    [DataRow("assets/name ")]
    [DataRow("assets/con")]
    [DataRow("NUL.txt")]
    [DataRow("assets/lpt1.html")]
    [DataRow("assets/a\u0000b")]
    [DataRow("assets/line\nbreak")]
    [DataRow("assets/a<b.txt")]
    [DataRow("assets/a>b.txt")]
    [DataRow("assets/what?.html")]
    [DataRow("assets/a*b")]
    [DataRow("assets/a|b")]
    [DataRow("assets/a\"b")]
    [DataRow("assets/CON .txt")]
    [DataRow("NUL   .html")]
    [DataRow("assets/conin$")]
    [DataRow("assets/COM\u00B9.txt")]
    [DataRow("assets/safe\u202Egpj.cs")]
    [DataRow("assets/zero\u200Bwidth.txt")]
    public void APathThatLeavesTheArtifactOrBreaksASystem_IsNotSafe(string? path) => Assert.IsFalse(ArtifactPath.IsSafe(path));

    [TestMethod]
    public void ANameLongerThanAFileSystemTakes_IsNotSafe()
    {
        Assert.IsTrue(ArtifactPath.IsSafe("assets/" + new string('a', 250) + ".html"));
        Assert.IsFalse(ArtifactPath.IsSafe("assets/" + new string('a', 251) + ".html"));
        Assert.IsFalse(ArtifactPath.IsSafe("assets/" + new string('\u00E9', 128)), "A name is measured in the bytes a file system stores.");
        Assert.IsFalse(ArtifactPath.IsSafe("assets/half" + '\uD83D' + ".txt"), "Half of a character is no name.");
        Assert.IsTrue(ArtifactPath.IsSafe("assets/whole\uD83D\uDE00.txt"));
    }

    [TestMethod]
    [DataRow(".github/copilot-instructions.md")]
    [DataRow(".github/instructions/all.instructions.md")]
    [DataRow(".github/workflows/build.yml")]
    [DataRow("docs/AGENTS.override.md")]
    [DataRow("CLAUDE.local.md")]
    [DataRow("gemini.md")]
    [DataRow(".cursorrules")]
    [DataRow("assets/.envrc")]
    [DataRow(".ssh/config")]
    [DataRow("keys/id_ed25519")]
    [DataRow("config/credentials")]
    [DataRow("store/app.keystore")]
    [DataRow("plugin/MSBuild.rsp")]
    [DataRow("plugin/Directory.Build.rsp")]
    [DataRow("plugin/extra.targets")]
    [DataRow("plugin/Plugin.csproj")]
    [DataRow("dotnet-tools.json")]
    [DataRow("lib/libx.so.1.2.3")]
    [DataRow("tools/setup.msi")]
    [DataRow("tools/run.command")]
    [DataRow("tools/install.psm1")]
    [DataRow("shortcut.lnk")]
    public void WhatAToolReadsAsSettingsOrRuns_IsNeverAFileOfAnArtifact(string path)
    {
        Assert.IsTrue(ArtifactPath.IsSafe(path), "The path itself is one a system takes.");
        Assert.IsNotNull(ArtifactPath.ForbiddenReason(path));
    }

    [TestMethod]
    public void TheFilesOfAPage_AreNotForbidden()
    {
        foreach (var path in new[] { "index.html", "assets/app.js", "assets/styles.css", "data/q4.json", "slides/01.md", "plugin/plugin.cs", "plugin/editor.js", "fonts/inter.woff2", "docs/agents.html", "sources/notes.txt" })
            Assert.IsNull(ArtifactPath.ForbiddenReason(path), path);
    }

    [TestMethod]
    public void TheVersionAManifestIsWrittenWith_IsTheOneItsUpgradeStepsLeadTo()
        => Assert.AreEqual(ArtifactManifest.CurrentSchemaVersion, ArtifactManifestMigrator.Default.CurrentVersion);

    [TestMethod]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \"index.html\", \"review\": { \"path\": \"plugin\" }", "manifest.review.path")]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \"index.html\", \"review\": { \"path\": \"meta/review\" }", "manifest.review.path")]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \"index.html\", \"uses\": [{ \"slot\": \"theme\", \"protocol\": \"invalid\", \"source\": { \"id\": \"019a2f7c-3e18-7b20-9a14-8d2f41c0e112\", \"name\": \"Acme\" }, \"policy\": \"pinned\", \"lock\": { \"digest\": \"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\", \"path\": \"inputs/theme\" } }]", "manifest.uses")]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \"index.html\", \"uses\": [{ \"slot\": \"theme\", \"protocol\": \"design.tokens/v1\", \"source\": { \"id\": \"019a2f7c-3e18-7b20-9a14-8d2f41c0e112\", \"name\": \"Acme\" }, \"policy\": \"pinned\", \"lock\": { \"digest\": \"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\", \"path\": \"outside/theme\" } }]", "manifest.uses")]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \"index.html\", \"uses\": [{ \"slot\": \"theme\", \"protocol\": \"design.tokens/v1\", \"source\": { \"id\": \"019a2f7c-3e18-7b20-9a14-8d2f41c0e112\", \"name\": \"Acme\" }, \"policy\": \"auto\", \"lock\": { \"digest\": \"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\", \"path\": \"inputs/theme\" } }]", "manifest.uses")]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \".github/index.html\"", "manifest.entry")]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \"index.html\", \"plugin\": { \"minHostApiVersion\": \"not-a-version\" }", "manifest.plugin.minHostApiVersion")]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \"index.html\", \"tweaks\": [{ \"id\": \"a\", \"label\": \"A\", \"kind\": \"number\", \"min\": 100, \"max\": 10 }]", "manifest.tweaks")]
    [DataRow("\"entry\": \"index.html\"", "\"entry\": \"index.html\", \"tweaks\": [{ \"id\": \"a\", \"label\": \"A\", \"kind\": \"number\", \"step\": 0 }]", "manifest.tweaks")]
    [DataRow("https://cdn.example.com", "https://cdn.example.com:0", "manifest.capabilities.network")]
    [DataRow("\"title\": \"API latency\"", "\"title\": \"API latency\", \"description\": \"bell\\u0007\"", "manifest.card.description")]
    public void AMemberThatWouldBreakWhatReadsIt_IsRefused(string from, string to, string code)
    {
        var read = Read(Valid.Replace(from, to, StringComparison.Ordinal));

        Assert.AreEqual(ArtifactManifestState.Invalid, read.State);
        Assert.AreEqual(code, read.Problems.Single().Code);
    }

    [TestMethod]
    public void TheListsOfAManifest_HaveAnEnd()
    {
        var labels = string.Join(",", Enumerable.Range(0, 33).Select(static index => $"\"l{index}\""));
        Assert.AreEqual("manifest.labels", Read(Valid.Replace("\"entry\": \"index.html\"", $"\"entry\": \"index.html\", \"labels\": [{labels}]", StringComparison.Ordinal)).Problems.Single().Code);
        var origins = string.Join(",", Enumerable.Range(0, 17).Select(static index => $"\"https://c{index}.example.com\""));
        Assert.AreEqual("manifest.capabilities.network", Read(Valid.Replace("\"https://cdn.example.com\"", origins, StringComparison.Ordinal)).Problems.Single().Code);
    }

    [TestMethod]
    public void OfANewerManifest_OnlyWhatReadsAsThisVersionReadsIt_IsGiven()
    {
        var read = Read("""
            {
              "schemaVersion": 5, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "page", "entry": "../../outside.html",
              "card": { "title": "Kept", "banner": "/etc/passwd", "icon": "layout-dashboard" },
              "capabilities": { "network": ["https://cdn.example.com", "https://evil.example.com; script-src *"], "sessions": true },
              "plugin": { "entry": "../outside.cs" }, "review": { "path": "plugin" }
            }
            """);

        Assert.AreEqual(ArtifactManifestState.Newer, read.State);
        var manifest = read.Manifest!;
        Assert.IsNull(manifest.Entry, "A path that leaves the artifact is not given to what shows it.");
        Assert.AreEqual("Kept", manifest.Card!.Title);
        Assert.IsNull(manifest.Card.Banner);
        Assert.AreEqual("layout-dashboard", manifest.Card.Icon);
        CollectionAssert.AreEqual(new[] { "https://cdn.example.com" }, manifest.Capabilities!.Network!.ToArray());
        Assert.IsTrue(manifest.Capabilities.Sessions, "What needs trust is still told.");
        Assert.IsNotNull(manifest.Plugin, "That the artifact has a plugin is still told.");
        Assert.IsNull(manifest.Plugin.Entry);
        Assert.IsNull(manifest.Review);
    }

    [TestMethod]
    public void AnUpgradeStepThatTripsOnAMissingMember_RefusesTheManifest()
    {
        var migrator = new ArtifactManifestMigrator([static root => root["card"] = new JsonObject { ["title"] = root["title"]!.GetValue<string>() }]);

        var read = ArtifactManifestFile.Read("""{ "schemaVersion": 1 }"""u8, migrator);

        Assert.AreEqual("manifest.upgrade", read.Problems.Single().Code);
    }

    [TestMethod]
    public void ThePathsTheCoreKeeps_AreReserved_AndEveryOtherIsTheTypes()
    {
        foreach (var path in new[] { "artifact.json", "Artifact.JSON", ".source.json", "card/icon.svg", "inputs/theme/tokens.css", "review/comments.json", "plugin/plugin.cs", "vendor/x@1/x.js", "_codealta/helper.js" })
            Assert.IsTrue(ArtifactPath.IsReserved(path), path);
        foreach (var path in new[] { "index.html", "slides.json", "DESIGN.md", "assets/logo.png", "cards/one.html", "card" })
            Assert.IsFalse(ArtifactPath.IsReserved(path), path);
        Assert.IsTrue(ArtifactPath.IsUnder("plugin/plugin.cs", "plugin"));
        Assert.IsFalse(ArtifactPath.IsUnder("plugins/plugin.cs", "plugin"));
        Assert.IsFalse(ArtifactPath.IsUnder("plugin", "plugin"));
    }

    [TestMethod]
    public void AManifestTooLongALine_IsStillOneTitle()
    {
        var read = Read(Valid.Replace("API latency", new string('t', ArtifactCard.MaximumTitleLength + 1), StringComparison.Ordinal));

        Assert.AreEqual("manifest.card.title", read.Problems.Single().Code);
    }

    private static ArtifactManifestReadResult Read(string json) => ArtifactManifestFile.Read(Encoding.UTF8.GetBytes(json));
}
