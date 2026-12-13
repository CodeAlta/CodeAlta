using System.Text;
using CodeAlta.Core.IO;
using CodeAlta.Testing;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class ExternalPluginSnapshotTests
{
    private static readonly string Tree = new('1', 40);

    [TestMethod]
    public void NamesRejectNonPortableComponentsCollisionsAndBuildContext()
    {
        foreach (var name in new[] { "", ".", "..", ".Git", "/root", "dir//name", @"a\b", "C:foo", "a:stream", "aux.bmp", "COM1.cs",
                     "LPT².log", "con .foo", "nul", "x?", "a<b>", "a|b", "bad\0", "\u0001x", "tail ", "tail.", "\ud800", new string('a', 256),
                     "Plugin.cs", "directory.build.props", "Directory.Build.targets", "DIRECTORY.PACKAGES.PROPS", "global.json" })
        {
            var names = new ExternalPluginSnapshot.PackageNames();
            Assert.ThrowsExactly<ExternalPluginException>(() => names.Add(name, false), name);
        }
        foreach (var (first, next) in new[] { ("alpha", "Alpha"), ("é", "e\u0301"), ("a", "a") })
        {
            var names = new ExternalPluginSnapshot.PackageNames();
            names.Add(first, true);
            Assert.ThrowsExactly<ExternalPluginException>(() => names.Add(next, false));
        }
        var nested = new ExternalPluginSnapshot.PackageNames();
        nested.Add("tools", true);
        nested.Add("tools/build.sln", false);
        Assert.ThrowsExactly<ExternalPluginException>(() => nested.Add("tools/plugin.cs", false));
        Assert.ThrowsExactly<ExternalPluginException>(() => nested.Add("tools/global.json", false));
        Assert.ThrowsExactly<ExternalPluginException>(() => nested.Add("tools/build.sln/file", false));
        Assert.ThrowsExactly<ExternalPluginException>(() => PluginGitRefs.Decode([0xc3, 0x28]));
    }

    [TestMethod]
    public void PackageLimitsApplyBeforeReadingLargeFiles()
    {
        var names = new ExternalPluginSnapshot.PackageNames();
        for (var i = 0; i < 512; i++) names.Add($"file{i}", false);
        Assert.AreEqual(ExternalPluginProblem.Limit,
            Assert.ThrowsExactly<ExternalPluginException>(() => names.Add("overflow", false)).Problem);
        Assert.AreEqual(ExternalPluginProblem.Limit,
            Assert.ThrowsExactly<ExternalPluginException>(() => names.Add(string.Concat(Enumerable.Repeat("x/", 12)) + "a", true)).Problem);
        using var temp = new TestTempDirectory();
        var directory = PhysicalPath.Resolve(temp.Path);
        File.WriteAllText(Path.Combine(directory, "plugin.cs"), "");
        using (var stream = File.Create(Path.Combine(directory, "huge"))) stream.SetLength(32 * 1024 * 1024 + 1);
        Assert.AreEqual(ExternalPluginProblem.Limit,
            Assert.ThrowsExactly<ExternalPluginException>(() => ExternalPluginSnapshot.ReadDisk(directory, Tree, default)).Problem);
    }

    [TestMethod]
    public void RejectsIndirectEscapesAmbiguousDirectivesNonUtf8AndLfs()
    {
        foreach (var text in new[] { "#:include ../shared.cs", "#:exclude C:/file.cs", "#:include **/../../shared.cs",
                     "#:include ../*.cs", "#:include $(SomeDir)/x.cs", "#:include a.cs;other.cs", "#:include @(Files)",
                     "#:include %2e%2e/x.cs", "#:ref \"../../secret.cs\"", "#:ref /abs.cs", "#:project ../repo.csproj",
                     "#:property DirectoryBuildPropsPath=../outside", "#:ref a.csproj", "#:include missing.cs",
                     "#:include \"a.cs\" ../b.cs", " \uFEFF  #:include x/../../shared.cs", "//anything\u2028#:include /root.cs", "#:include \0" })
        {
            var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["plugin.cs"] = "#:include lib/*.cs"u8.ToArray(),
                ["lib/second.cs"] = Encoding.UTF8.GetBytes(text),
            };
            Assert.AreEqual(ExternalPluginProblem.UnsafeDirective,
                Assert.ThrowsExactly<ExternalPluginException>(() => new ExternalPluginSnapshot(Tree, files), text).Problem);
        }
        Assert.ThrowsExactly<ExternalPluginException>(() => new ExternalPluginSnapshot(Tree, new(StringComparer.Ordinal) { ["plugin.cs"] = [255, 254] }));
        Assert.ThrowsExactly<ExternalPluginException>(() => new ExternalPluginSnapshot(Tree, new(StringComparer.Ordinal)
        {
            ["plugin.cs"] = [],
            ["image"] = "version https://git-lfs.github.com/spec/v1\noid sha256:000\nsize 100"u8.ToArray(),
        }));
    }

    [TestMethod]
    public void DigestCoversEveryByteAndNameAndRefusesExistingDestination()
    {
        using var temp = new TestTempDirectory();
        var folder = Path.Combine(PhysicalPath.Resolve(temp.Path), "out");
        var snapshot = Sample();
        snapshot.Materialize(folder, default);
        Assert.ThrowsExactly<ExternalPluginException>(() => snapshot.Materialize(folder, default));
        var js = Path.Combine(folder, "ui", "module.js");
        var extra = Path.Combine(folder, "extra");
        File.WriteAllText(extra, "a");
        Assert.AreNotEqual(snapshot.Digest, Read().Digest);
        File.Delete(extra);
        File.WriteAllText(js, "b");
        Assert.AreNotEqual(snapshot.Digest, Read().Digest);
        File.Delete(js);
        Directory.Delete(Path.GetDirectoryName(js)!);
        Assert.AreNotEqual(snapshot.Digest, Read().Digest);
        File.WriteAllText(Path.Combine(folder, "renamed"), "a");
        Assert.AreNotEqual(snapshot.Digest, Read().Digest);
        Assert.AreEqual(1, Read().Compare(snapshot).Removed);
        Assert.AreEqual(1, Read().Compare(snapshot).Added);

        ExternalPluginSnapshot Read() => ExternalPluginSnapshot.ReadDisk(folder, Tree, default);
    }

    [TestMethod]
    public void RejectsAlternateStreamsAddedAfterMaterialization()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TestTempDirectory();
        var folder = Path.Combine(PhysicalPath.Resolve(temp.Path), "out");
        Sample().Materialize(folder, default);
        File.WriteAllText(Path.Combine(folder, "plugin.cs") + ":extra", "unapproved");
        Assert.ThrowsExactly<ExternalPluginException>(() => ExternalPluginSnapshot.ReadDisk(folder, Tree, default));
    }

    [TestMethod]
    public void RejectsLinkedFilesParentsAndStatePaths()
    {
        TestLinks.RequireSymbolicLinks();
        using var temp = new TestTempDirectory();
        var root = PhysicalPath.Resolve(temp.Path);
        var folder = Path.Combine(root, "out");
        var alias = Path.Combine(root, "alias");
        var snapshot = Sample();
        snapshot.Materialize(folder, default);
        Directory.CreateSymbolicLink(alias, folder);
        Assert.ThrowsExactly<ExternalPluginException>(() => snapshot.Materialize(Path.Combine(alias, "new"), default));
        Assert.IsFalse(Directory.Exists(Path.Combine(folder, "new")));
        Assert.ThrowsExactly<ExternalPluginException>(() => ExternalPluginSnapshot.ReadDisk(alias, Tree, default));
        var link = Path.Combine(folder, "plugin.cs");
        File.Delete(link);
        File.CreateSymbolicLink(link, Path.Combine(folder, "ui", "module.js"));
        Assert.ThrowsExactly<ExternalPluginException>(() => ExternalPluginSnapshot.ReadDisk(folder, Tree, default));
        Directory.CreateSymbolicLink(Path.Combine(root, "external-plugins"), folder);
        Assert.ThrowsExactly<ExternalPluginException>(() => new ExternalPluginApprovalStore(root).Read());
    }

    private static ExternalPluginSnapshot Sample() => new(Tree, new(StringComparer.Ordinal)
    {
        ["plugin.cs"] = "// root"u8.ToArray(), ["ui/module.js"] = "a"u8.ToArray(),
    });
}
