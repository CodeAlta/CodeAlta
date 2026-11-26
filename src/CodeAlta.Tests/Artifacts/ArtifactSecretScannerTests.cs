using System.Text;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactSecretScannerTests
{
    // Made for these tests: none is a secret of anything.
    private const string MachineSecret = "p4ss/w\"rd&for+tests";

    [TestMethod]
    [DataRow("-----BEGIN RSA PRIVATE KEY-----\nMIIEow\n-----END RSA PRIVATE KEY-----", "private-key")]
    [DataRow("-----BEGIN PRIVATE KEY-----", "private-key")]
    [DataRow("token: eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJlLXBhcnQ", "json-web-token")]
    [DataRow("ghp_0123456789abcdefghijABCDEFGHIJ012345", "github-token")]
    [DataRow("github_pat_11ABCDEFG0123456789_abcdefghij", "github-token")]
    [DataRow("const key = 'sk-proj-0123456789abcdefghijklmn';", "api-key")]
    [DataRow("AKIAIOSFODNN7EXAMPLE", "aws-access-key")]
    [DataRow("AIzaSyA0123456789abcdefghijklmnopqrstuv", "google-api-key")]
    [DataRow("DefaultEndpointsProtocol=https;AccountName=a;AccountKey=abcdefghijklmnopqrstuvwxyz0123456789==", "storage-account-key")]
    [DataRow("fetch('https://admin:hunter2secret@example.com/api')", "url-credentials")]
    public void WhatHasTheShapeOfAKeyOrOfAToken_IsFound_AndNeverShownWhole(string content, string rule)
    {
        var findings = Scan("<html>\n<!-- " + content + " -->\n</html>");

        var finding = findings.Single();
        Assert.AreEqual(rule, finding.Rule);
        Assert.AreEqual("index.html", finding.Path);
        Assert.AreEqual(2, finding.Line, "A comment of the page is read like the rest.");
        Assert.IsLessThanOrEqualTo(4, finding.Preview.IndexOf('…'), finding.Preview);
    }

    [TestMethod]
    public void ASecretOfThisComputer_IsFoundHoweverItIsWritten()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(MachineSecret);
        var findings = Scan($"plain: {MachineSecret}\njson: {json}\nurl: https://example.com/?key={Uri.EscapeDataString(MachineSecret)}\nnothing here\n", MachineSecret);

        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, findings.Select(static finding => finding.Line).ToArray());
        Assert.IsTrue(findings.All(static finding => finding.Rule == "known-secret"));
        Assert.IsFalse(findings.Any(static finding => finding.Preview.Contains("w\"rd", StringComparison.Ordinal)), "The preview shows the start and the length only.");
    }

    [TestMethod]
    public void OrdinaryPages_AShortSecret_AndFilesThatAreNotText_GiveNothing()
    {
        Assert.IsEmpty(Scan("<a href=\"https://example.com/docs?id=42\">Docs</a>\n<p>The skeleton key of the plan, sk-1, eyJ in a sentence, and user@example.com.</p>"));
        Assert.IsEmpty(Scan("the word secret appears: abc123", "abc123"), "A secret too short to tell from ordinary text is not looked for.");
        Assert.IsEmpty(ArtifactSecretScanner.Scan("assets/logo.png", [0x89, 0x50, 0x4E, 0x47, 0, 0, .. "AKIAIOSFODNN7EXAMPLE"u8], []));
        Assert.IsEmpty(ArtifactSecretScanner.Scan("empty.txt", [], []));
    }

    [TestMethod]
    public void TwoRulesOnTheSamePlace_GiveOneFinding()
    {
        // The token is also a secret of this computer.
        const string token = "ghp_0123456789abcdefghijABCDEFGHIJ012345";
        Assert.HasCount(1, Scan("a " + token + " b", token));
        Assert.HasCount(2, Scan(token + "\n" + token));
    }

    [TestMethod]
    public void TheZipThatLeaves_IsWhatIsScanned_SoTheReviewCountsOnlyWhenItTravels()
    {
        var folder = Path.Combine(Path.GetTempPath(), "codealta-artifact-scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "assets"));
            Directory.CreateDirectory(Path.Combine(folder, "review"));
            File.WriteAllText(Path.Combine(folder, "artifact.json"), """{ "schemaVersion": 1, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "page", "card": { "title": "A page" } }""");
            File.WriteAllText(Path.Combine(folder, "index.html"), "<p>Nothing here</p>");
            File.WriteAllText(Path.Combine(folder, "assets", "config.js"), "// build\nconst key = 'AKIAIOSFODNN7EXAMPLE';\n");
            File.WriteAllText(Path.Combine(folder, "review", "brief.md"), "The staging password is " + MachineSecret);

            using var forOthers = new MemoryStream();
            Assert.IsTrue(ArtifactArchive.Pack(folder, forOthers, includeReview: false).Succeeded);
            forOthers.Position = 0;
            var finding = ArtifactSecretScanner.ScanArchive(forOthers, [MachineSecret]).Single();
            Assert.AreEqual("assets/config.js", finding.Path);
            Assert.AreEqual(2, finding.Line);

            using var forAStore = new MemoryStream();
            Assert.IsTrue(ArtifactArchive.Pack(folder, forAStore, includeReview: true).Succeeded);
            forAStore.Position = 0;
            CollectionAssert.AreEqual(new[] { "assets/config.js", "review/brief.md" }, ArtifactSecretScanner.ScanArchive(forAStore, [MachineSecret]).Select(static found => found.Path).ToArray());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static IReadOnlyList<ArtifactSecretFinding> Scan(string content, params string[] knownSecrets)
        => ArtifactSecretScanner.Scan("index.html", Encoding.UTF8.GetBytes(content), knownSecrets);
}
