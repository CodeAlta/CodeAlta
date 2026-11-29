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
    [DataRow("#:project\t../x.csproj", "trust.directive", DisplayName = "a project after a tab")]
    [DataRow("#:package Humanizer", "trust.package", DisplayName = "a package without a version")]
    [DataRow("#:package Humanizer@*", "trust.package", DisplayName = "a floating version")]
    [DataRow("#:package Humanizer@[2.0,3.0)", "trust.package", DisplayName = "a range of versions")]
    [DataRow("#:sdk Some.Sdk@1.0.0", "trust.directive", DisplayName = "an SDK")]
    [DataRow("#:project ../../other/Other.csproj", "trust.directive", DisplayName = "a project of somewhere else")]
    [DataRow("#:property CustomBeforeMicrosoftCommonTargets=../assets/extra.targets", "trust.directive", DisplayName = "a property of the build")]
    [DataRow("#:property PreBuildEvent=echo", "trust.directive", DisplayName = "a command of the build")]
    [DataRow("#:somethingnew value", "trust.directive", DisplayName = "a directive no one knows yet")]
    [DataRow("#: project ../x.csproj", "trust.directive", DisplayName = "a space after the mark")]
    [DataRow("\uFEFF #:project ../x.csproj", "trust.directive", DisplayName = "a byte order mark, then a space")]
    [DataRow("// ok\r#:project ../x.csproj\rclass X {}", "trust.directive", DisplayName = "lines that end with a carriage return alone")]
    [DataRow("// ok\u2028#:project ../x.csproj", "trust.directive", DisplayName = "a line separator")]
    [DataRow("#:include helper.inc", "trust.include", DisplayName = "an include that is no C# source")]
    [DataRow("#:include missing.cs", "trust.include", DisplayName = "an include that is not there")]
    [DataRow("#:include \"../assets/*.cs\"", "trust.include", DisplayName = "a glob outside the plugin folder")]
    [DataRow("#:include \"$(MSBuildProjectName).*.cs\"", "trust.include", DisplayName = "an include using an MSBuild property")]
    [DataRow("#:include helpers/*.cs;../../outside.cs", "trust.include", DisplayName = "an include using an MSBuild item-list separator")]
    [DataRow("#:include helpers/%2e%2e/outside.cs", "trust.include", DisplayName = "an include using MSBuild percent escaping")]
    [DataRow("#:include %(Identity).cs", "trust.include", DisplayName = "an include using MSBuild metadata")]
    [DataRow("#:include \"helpers\\\\*.cs\"", "trust.include", DisplayName = "a quoted include with backslashes")]
    [DataRow("#:include ../plugin/plugin.cs", "trust.include", DisplayName = "an include that climbs out of plugin and back in")]
    [DataRow("#:include helpers/a**b.cs", "trust.include", DisplayName = "an include with an ambiguous double-star segment")]
    [DataRow("#:exclude \"../assets/outside.cs\"", "trust.include", DisplayName = "an exclude outside the plugin folder")]
    [DataRow("#:ref \"../assets/outside.cs\"", "trust.directive", DisplayName = "a ref directive")]
    public void APluginThatBuildsMoreThanItsFolder_CannotBeTrusted(string directive, string code)
    {
        Write("index.html", "<p>Page</p>");
        Write("assets/outside.cs", "class Outside {}");
        Write("plugin/helper.inc", "class Helper {}");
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

    [TestMethod]
    public void TheSourceThatIsBuilt_IsACSharpSource_InAFolderNamedPluginExactly()
    {
        Write("index.html", "<p>Page</p>");
        Write("plugin/plugin.cs", "class P {}");
        Write("plugin/notes.txt", "#:project ../../other.csproj");
        Assert.AreEqual("plugin/plugin.cs", ArtifactTrust.EntryOf(Manifest(plugin: true)));
        Assert.IsTrue(ArtifactTrust.Describe(_folder, Manifest(plugin: true)).CanBeTrusted);

        // A source that is not C# would be built with directives nobody read.
        var named = Manifest(plugin: true) with { Plugin = new ArtifactPluginSettings { Entry = "plugin/notes.txt" } };
        Assert.AreEqual("plugin/notes.txt", ArtifactTrust.EntryOf(named));
        var subject = ArtifactTrust.Describe(_folder, named);
        Assert.IsFalse(subject.CanBeTrusted);
        Assert.AreEqual(("trust.entry", "plugin/notes.txt"), (subject.Problems.Single().Code, subject.Problems.Single().Path));

        // `Plugin/` is the folder of the code on one system and another folder on the next: it is refused on all.
        Directory.Move(Path.Combine(_folder, "plugin"), Path.Combine(_folder, "plugin-moved"));
        Directory.Move(Path.Combine(_folder, "plugin-moved"), Path.Combine(_folder, "Plugin"));
        var misnamed = ArtifactTrust.Describe(_folder, Manifest());
        Assert.IsTrue(misnamed.NeedsTrust);
        Assert.IsFalse(misnamed.CanBeTrusted);
        CollectionAssert.Contains(misnamed.Problems.Select(static problem => problem.Code).ToArray(), "trust.folder");
    }

    [TestMethod]
    public void ASourceThatIsNotUtf8_CannotBeTrusted_SinceItsDirectivesWouldNotBeRead()
    {
        Write("index.html", "<p>Page</p>");
        Directory.CreateDirectory(Path.Combine(_folder, "plugin"));
        File.WriteAllBytes(Path.Combine(_folder, "plugin", "plugin.cs"), [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("#:project ../x.csproj\nclass P {}")]);

        var subject = ArtifactTrust.Describe(_folder, Manifest(plugin: true));

        Assert.IsFalse(subject.CanBeTrusted);
        Assert.AreEqual("trust.encoding", subject.Problems.Single().Code);
    }

    [TestMethod]
    public void EveryFileOnTheDiskUnderThePluginFolder_IsCoveredByTheTrust_OrKeepsItFromBeingGiven()
    {
        Write("index.html", "<p>Page</p>");
        Write("plugin/plugin.cs", "#:include .DS_Store\nclass P {}");
        // A file a system adds by itself is no file of an artifact: here it holds code, and a source names it.
        Write("plugin/.DS_Store", "class Hidden {}");

        var subject = ArtifactTrust.Describe(_folder, Manifest(plugin: true));

        Assert.IsFalse(subject.CanBeTrusted);
        CollectionAssert.AreEquivalent(new[] { "trust.include plugin/plugin.cs", "trust.unlisted plugin/.DS_Store" }, subject.Problems.Select(static problem => problem.Code + " " + problem.Path).ToArray());
    }

    [TestMethod]
    public void APluginFolderThatIsALink_CannotBeTrusted()
    {
        if (!TestLinks.CanCreateSymbolicLinks) Assert.Inconclusive("This process cannot create symbolic links.");
        var outside = Directory.CreateDirectory(_folder + "-outside").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "plugin.cs"), "class P {}");
            Write("index.html", "<p>Page</p>");
            Directory.CreateSymbolicLink(Path.Combine(_folder, "plugin"), outside);

            var subject = ArtifactTrust.Describe(_folder, Manifest(plugin: true));

            Assert.IsFalse(subject.CanBeTrusted);
            Assert.IsTrue(subject.Problems.Any(static problem => problem is { Code: "archive.link", Path: "plugin" }), string.Join("; ", subject.Problems));
        }
        finally
        {
            Directory.Delete(Path.Combine(_folder, "plugin"));
            Directory.Delete(outside, recursive: true);
        }
    }

    [TestMethod]
    public void NoPluginMember_AndAnEmptyOne_AreTwoTrusts()
    {
        Write("index.html", "<p>Page</p>");
        Write("plugin/plugin.cs", "class P {}");
        var without = ArtifactTrust.Describe(_folder, Manifest() with { Capabilities = new ArtifactCapabilities { Network = ["https://b.example.com", "https://a.example.com", "https://a.example.com"] } });
        var with = ArtifactTrust.Describe(_folder, Manifest() with { Plugin = new ArtifactPluginSettings { Entry = "" }, Capabilities = new ArtifactCapabilities { Network = ["https://a.example.com", "https://b.example.com"] } });

        Assert.AreNotEqual(without.Hash, with.Hash);
        CollectionAssert.AreEqual(new[] { "https://a.example.com", "https://b.example.com" }, without.Network.ToArray(), "An origin written twice is one origin.");
    }

    [TestMethod]
    public void InFolderIncludeGlobsAndExcludes_AreTrusted()
    {
        Write("index.html", "<p>Page</p>");
        Write("plugin/plugin.cs", "#:include \"helpers/**/*.cs\"\n#:exclude \"helpers/Draft.cs\"\nclass P {}");
        Write("plugin/helpers/Text.cs", "class T {}");
        Write("plugin/helpers/Draft.cs", "class Draft {}");

        var subject = ArtifactTrust.Describe(_folder, Manifest(plugin: true));

        Assert.IsTrue(subject.CanBeTrusted, string.Join("; ", subject.Problems));

        // Pathological repeated `**` globs must evaluate in bounded time without exponential backtracking.
        Write("plugin/a/b/c/d/e/f/g/h/i/j/k/l/m/n/o/p/q/r/s/t/Leaf.cs", "class Leaf {}");
        Write("plugin/plugin.cs", "#:include **/**/**/**/**/**/**/**/**/**/missing.cs\nclass P {}");
        var repeated = ArtifactTrust.Describe(_folder, Manifest(plugin: true));
        Assert.IsTrue(repeated.CanBeTrusted, string.Join("; ", repeated.Problems));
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
