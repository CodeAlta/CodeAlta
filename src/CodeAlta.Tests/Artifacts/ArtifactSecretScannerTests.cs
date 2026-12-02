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
    [DataRow("HTTPS://admin:p:w@example.com", "url-credentials")]
    [DataRow("-----BEGIN PGP PRIVATE KEY BLOCK-----", "private-key")]
    [DataRow("xoxb-123456789012-abcdefghijkl", "slack-token")]
    [DataRow("sk_live_0123456789abcdefABCDEF", "api-key")]
    [DataRow("npm_0123456789abcdefghijABCDEFGHIJ012345", "package-token")]
    [DataRow("glpat-0123456789abcdefghij", "gitlab-token")]
    [DataRow("MY_AKIAIOSFODNN7EXAMPLE", "aws-access-key")]
    [DataRow("Endpoint=sb://x;sharedaccesskey=abcdefghijklmnopqrstuvwxyz0123456789=", "storage-account-key")]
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
        // As a page writes it with JSON.stringify, which escapes the quote and nothing else: written by hand, not by the encoder the scanner uses.
        const string stringified = "\"p4ss/w\\\"rd&for+tests\"";
        var lower = Uri.EscapeDataString(MachineSecret).ToLowerInvariant();
        var findings = Scan(
            $"plain: {MachineSecret}\njson: {json}\nurl: https://example.com/?key={Uri.EscapeDataString(MachineSecret)}\nnothing here\njs: {stringified}\nhtml: p4ss/w&quot;rd&amp;for+tests\nlower: {lower}\n",
            MachineSecret);

        CollectionAssert.AreEqual(new[] { 1, 2, 3, 5, 6, 7 }, findings.Select(static finding => finding.Line).ToArray());
        Assert.IsTrue(findings.All(static finding => finding.Rule == "known-secret"));
        Assert.IsTrue(findings.All(static finding => finding.Preview.StartsWith('(')), "Of a secret of this computer, the length only: a part of a short password is a large part of it.");
    }

    [TestMethod]
    public void OrdinaryPages_AShortSecret_AndFilesThatAreNotText_GiveNothing()
    {
        Assert.IsEmpty(Scan("<a href=\"https://example.com/docs?id=42\">Docs</a>\n<p>The skeleton key of the plan, sk-1, eyJ in a sentence, and user@example.com.</p>"));
        Assert.IsEmpty(Scan("the word secret appears: abc123", "abc123"), "A secret too short to tell from ordinary text is not looked for.");
        Assert.IsEmpty(ArtifactSecretScanner.Scan("empty.txt", [], []));
    }

    [TestMethod]
    public void AFileThatIsNotPlainText_IsScannedAllTheSame()
    {
        // In a picture, after bytes that are no text.
        Assert.AreEqual("aws-access-key", ArtifactSecretScanner.Scan("assets/logo.png", [0x89, 0x50, 0x4E, 0x47, 0, 0, .. "AKIAIOSFODNN7EXAMPLE"u8], []).Single().Rule);
        // In a page that starts with a zero byte.
        Assert.AreEqual("known-secret", ArtifactSecretScanner.Scan("index.html", [.. "<!-- \0 -->\n"u8, .. Encoding.UTF8.GetBytes(MachineSecret)], [MachineSecret]).Single().Rule);
        // In a file written as UTF-16, with its mark and without it.
        var wide = Encoding.Unicode.GetBytes("<p>page</p>\nconst key = 'AKIAIOSFODNN7EXAMPLE';\n" + MachineSecret);
        foreach (var content in new byte[][] { [0xFF, 0xFE, .. wide], wide, [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("\n\n" + MachineSecret + " and more text to read as words")] })
            Assert.IsTrue(ArtifactSecretScanner.Scan("page.html", content, [MachineSecret]).Any(static finding => finding.Rule == "known-secret"));
        Assert.AreEqual(2, ArtifactSecretScanner.Scan("page.html", [0xFF, 0xFE, .. wide], []).Single().Line);
    }

    [TestMethod]
    public void AFileOfManySecrets_OrOfTextMadeToBeSlow_IsScannedInBoundedTime()
    {
        var many = string.Concat(Enumerable.Repeat("AKIAIOSFODNN7EXAMPLE\n", 5000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var findings = Scan(many);
        Assert.AreEqual(ArtifactSecretScanner.MaximumFindingsPerFile + 1, findings.Count);
        Assert.AreEqual("scan-incomplete", findings[^1].Rule, "A file with more findings than are listed says so.");
        Assert.AreEqual(ArtifactSecretScanner.MaximumFindingsPerFile, findings[^2].Line, "The lines are counted once, not from the start for each finding.");

        // Long runs of what could start a token and never ends as one.
        Assert.IsEmpty(Scan(string.Concat(Enumerable.Repeat("a.", 200_000)) + "://"));
        Assert.IsEmpty(Scan(new string('e', 300_000) + string.Concat(Enumerable.Repeat("eyJ", 100_000))));
        Assert.IsLessThan(TestTime.Limit(TimeSpan.FromSeconds(20)), watch.Elapsed);
    }

    [TestMethod]
    public void AZipThatHoldsMoreThanAnArtifactMay_IsNotReadIntoMemory()
    {
        using var stream = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("assets/zeros.bin", System.IO.Compression.CompressionLevel.Optimal).Open();
            entry.Write(new byte[4 * 1024 * 1024]);
        }

        stream.Position = 0;
        Assert.ThrowsExactly<InvalidDataException>(() => ArtifactSecretScanner.ScanArchive(stream, [], new ArtifactArchiveLimits { MaximumFileBytes = 1024 * 1024 }));
        stream.Position = 0;
        Assert.ThrowsExactly<InvalidDataException>(() => ArtifactSecretScanner.ScanArchive(stream, [], new ArtifactArchiveLimits { MaximumEntries = 0 }));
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
