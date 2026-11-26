using System.Text;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactTrustTests
{
    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => Directory.CreateDirectory(_folder = Path.Combine(Path.GetTempPath(), "codealta-artifact-trust-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void APageAlone_NeedsNoTrust()
    {
        Write("index.html", "<p>Page</p>");
        Write("assets/app.js", "console.log(1)");

        var subject = ArtifactTrust.Describe(_folder, Manifest());

        Assert.IsFalse(subject.NeedsTrust);
        Assert.IsNull(subject.Hash);
        Assert.IsFalse(subject.CanBeTrusted);
    }

    [TestMethod]
    public void TheTrust_CoversThePluginAndWhatThePageAsks_AndNothingOfThePage()
    {
        Write("index.html", "<p>Page</p>");
        Write("plugin/plugin.cs", "#:package Humanizer@2.14.1\n#:include helpers/Text.cs\nclass P {}");
        Write("plugin/helpers/Text.cs", "#:include ../plugin.cs\nclass T {}");
        Write("plugin/editor.js", "export default 1");
        var manifest = Manifest(plugin: true, network: ["https://cdn.example.com"]);

        var subject = ArtifactTrust.Describe(_folder, manifest);

        Assert.IsTrue(subject.CanBeTrusted, string.Join("; ", subject.Problems));
        CollectionAssert.AreEqual(new[] { "plugin/editor.js", "plugin/helpers/Text.cs", "plugin/plugin.cs" }, subject.PluginFiles.ToArray(), "The chrome of the editor is code of the plugin too.");
        CollectionAssert.AreEqual(new[] { "Humanizer@2.14.1" }, subject.Packages.ToArray());
        var trusted = subject.Hash!;
        Assert.AreEqual(64, trusted.Length);

        // The page, its assets and its review change: the trust that was given still holds.
        Write("index.html", "<p>Another page</p>");
        Write("assets/logo.svg", "<svg/>");
        Write("review/comments.json", "{}");
        Assert.AreEqual(trusted, ArtifactTrust.Describe(_folder, manifest with { Card = new ArtifactCard { Title = "Renamed" } }).Hash);

        // Anything a trust covers changes: it is asked again.
        Assert.AreNotEqual(trusted, ArtifactTrust.Describe(_folder, manifest with { Capabilities = manifest.Capabilities! with { Network = ["https://cdn.example.com", "https://other.example.com"] } }).Hash);
        Assert.AreNotEqual(trusted, ArtifactTrust.Describe(_folder, manifest with { Capabilities = manifest.Capabilities! with { Sessions = true } }).Hash);
        Assert.AreNotEqual(trusted, ArtifactTrust.Describe(_folder, manifest with { Capabilities = manifest.Capabilities! with { Downloads = true } }).Hash);
        Assert.AreNotEqual(trusted, ArtifactTrust.Describe(_folder, manifest with { Plugin = new ArtifactPluginSettings { Entry = "plugin/helpers/Text.cs" } }).Hash, "Another entry is another program.");
        Write("plugin/editor.js", "export default 2");
        Assert.AreNotEqual(trusted, ArtifactTrust.Describe(_folder, manifest).Hash);
        Write("plugin/editor.js", "export default 1");
        Assert.AreEqual(trusted, ArtifactTrust.Describe(_folder, manifest).Hash, "The same bytes are the same trust.");
        File.Move(Path.Combine(_folder, "plugin", "editor.js"), Path.Combine(_folder, "plugin", "chrome.js"));
        Assert.AreNotEqual(trusted, ArtifactTrust.Describe(_folder, manifest).Hash, "A file under another name is another plugin.");
    }

    [TestMethod]
    public void ACapabilityAlone_NeedsTrustToo()
    {
        Write("index.html", "<p>Page</p>");

        Assert.IsTrue(ArtifactTrust.Describe(_folder, Manifest(network: ["https://cdn.example.com"])).CanBeTrusted);
        Assert.IsTrue(ArtifactTrust.Describe(_folder, Manifest() with { Capabilities = new ArtifactCapabilities { Sessions = true } }).CanBeTrusted);
        Assert.IsFalse(ArtifactTrust.Describe(_folder, Manifest() with { Capabilities = new ArtifactCapabilities { Storage = false } }).NeedsTrust, "Turning the storage of the page off asks for nothing.");
    }

    [TestMethod]
    [DataRow("#:include ../assets/outside.cs", "trust.include", DisplayName = "an include outside the plugin folder")]
    [DataRow("#:include /etc/passwd", "trust.include", DisplayName = "a rooted include")]
    [DataRow("#:include C:\\Windows\\x.cs", "trust.include", DisplayName = "a rooted include of Windows")]
    [DataRow("#:include ../../../outside.cs", "trust.include", DisplayName = "an include outside the artifact")]
    [DataRow("  #:INCLUDE \"..\\..\\outside.cs\"", "trust.include", DisplayName = "an include in another writing")]
    [DataRow("#:include\t../assets/outside.cs", "trust.include", DisplayName = "an include after a tab")]
    [DataRow("#:project\t../x.csproj", "trust.project", DisplayName = "a project after a tab")]
    [DataRow("#:package Humanizer", "trust.package", DisplayName = "a package without a version")]
    [DataRow("#:package Humanizer@*", "trust.package", DisplayName = "a floating version")]
    [DataRow("#:package Humanizer@[2.0,3.0)", "trust.package", DisplayName = "a range of versions")]
    [DataRow("#:sdk Some.Sdk", "trust.package", DisplayName = "an SDK without a version")]
    [DataRow("#:project ../../other/Other.csproj", "trust.project", DisplayName = "a project of somewhere else")]
    public void APluginThatBuildsMoreThanItsFolder_CannotBeTrusted(string directive, string code)
    {
        Write("index.html", "<p>Page</p>");
        Write("assets/outside.cs", "class Outside {}");
        Write("plugin/plugin.cs", directive + "\nclass P {}");

        var subject = ArtifactTrust.Describe(_folder, Manifest(plugin: true));

        Assert.IsTrue(subject.NeedsTrust);
        Assert.IsFalse(subject.CanBeTrusted);
        Assert.AreEqual(code, subject.Problems.Single().Code);
        Assert.AreEqual("plugin/plugin.cs", subject.Problems.Single().Path);
    }

    [TestMethod]
    public void AManifestThatNamesAPluginThatIsNotThere_OrAPluginWithAForbiddenFile_CannotBeTrusted()
    {
        Write("index.html", "<p>Page</p>");
        Assert.AreEqual("trust.entry", ArtifactTrust.Describe(_folder, Manifest(plugin: true)).Problems.Single().Code);

        Write("plugin/plugin.cs", "class P {}");
        Write("plugin/Directory.Build.props", "<Project/>");
        Write("docs/AGENTS.md", "outside the plugin: a matter for the pack, not for the trust");
        var subject = ArtifactTrust.Describe(_folder, Manifest(plugin: true));
        Assert.IsFalse(subject.CanBeTrusted);
        Assert.AreEqual("archive.forbidden", subject.Problems.Single().Code);
        Assert.AreEqual("plugin/Directory.Build.props", subject.Problems.Single().Path);
    }

    private static ArtifactManifest Manifest(bool plugin = false, string[]? network = null) => new()
    {
        Id = "019a2f7c-3e18-7b20-9a14-8d2f41c0e112",
        Type = "page",
        Card = new ArtifactCard { Title = "A page" },
        Plugin = plugin ? new ArtifactPluginSettings() : null,
        Capabilities = network is null ? null : new ArtifactCapabilities { Network = network },
    };

    private void Write(string path, string content)
    {
        var full = Path.Combine(_folder, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(false));
    }
}
