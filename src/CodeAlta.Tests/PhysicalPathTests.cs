using CodeAlta.Core.IO;

namespace CodeAlta.Tests;

[TestClass]
public sealed class PhysicalPathTests
{
    [TestMethod]
    public void AsStored_ReturnsDiskSpellingAndPreservesMissingTail()
    {
        using var temp = TestTempDirectory.Create();
        var sub = Directory.CreateDirectory(Path.Combine(temp.Path, "MixedCaseDir")).FullName;
        var file = Path.Combine(sub, "PromptFile.md");
        File.WriteAllText(file, "content");

        var expectedDir = PhysicalPath.AsStored(sub);
        var expectedFile = PhysicalPath.AsStored(file);
        Assert.AreEqual("MixedCaseDir", Path.GetFileName(expectedDir));
        Assert.AreEqual("PromptFile.md", Path.GetFileName(expectedFile));

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            var upper = Path.Combine(temp.Path, "MIXEDCASEDIR", "PROMPTFILE.MD");
            Assert.AreEqual(expectedFile, PhysicalPath.AsStored(upper));
        }

        var missing = Path.Combine(sub, "DoesNotExist", "Leaf.md");
        var storedMissing = PhysicalPath.AsStored(missing);
        Assert.AreEqual(Path.Combine(expectedDir, "DoesNotExist", "Leaf.md"), storedMissing);
    }

    [TestMethod]
    public void ResolveChild_MatchesResolveForExistingMissingAndDirectoryEntries()
    {
        using var temp = TestTempDirectory.Create();
        var resolvedRoot = PhysicalPath.Resolve(temp.Path, out var rootIsDir);
        Assert.IsTrue(rootIsDir);

        var sub = Directory.CreateDirectory(Path.Combine(temp.Path, "agents")).FullName;
        var file = Path.Combine(sub, "agent-01.prompt.md");
        File.WriteAllText(file, "body");

        var resolvedSub = PhysicalPath.ResolveChild(resolvedRoot, "agents", out var subIsDir);
        Assert.IsTrue(subIsDir);
        Assert.AreEqual(PhysicalPath.Resolve(sub), resolvedSub);

        var resolvedFile = PhysicalPath.ResolveChild(resolvedSub, "agent-01.prompt.md", out var fileIsDir);
        Assert.IsFalse(fileIsDir);
        Assert.AreEqual(PhysicalPath.Resolve(file), resolvedFile);

        var resolvedMissing = PhysicalPath.ResolveChild(resolvedSub, "missing.prompt.md", out var missingIsDir);
        Assert.IsFalse(missingIsDir);
        Assert.AreEqual(PhysicalPath.Resolve(Path.Combine(sub, "missing.prompt.md")), resolvedMissing);
    }

    [TestMethod]
    public void ResolveAndPrivatePluginPaths_StillRejectLinkedFilesAmongAllowedSiblings()
    {
        using var temp = TestTempDirectory.Create();
        var profile = Directory.CreateDirectory(Path.Combine(temp.Path, "profile")).FullName;
        var prompts = Directory.CreateDirectory(Path.Combine(profile, "prompts", "agents")).FullName;
        var privateDir = Directory.CreateDirectory(Path.Combine(profile, "external-plugins", "packages")).FullName;
        var privateFile = Path.Combine(privateDir, "secret.prompt.md");
        File.WriteAllText(privateFile, "secret");

        var allowedSibling = Path.Combine(prompts, "normal.prompt.md");
        File.WriteAllText(allowedSibling, "normal");

        var linkedFile = Path.Combine(prompts, "linked.prompt.md");
        if (!TryCreateFileSymlink(linkedFile, privateFile))
        {
            Assert.Inconclusive("Creating symbolic links is not permitted in this environment.");
        }

        var paths = new PrivatePluginPaths([profile]);
        Assert.IsTrue(paths.Allows(prompts));
        Assert.IsTrue(paths.Allows(allowedSibling));
        Assert.IsFalse(paths.Allows(linkedFile), "A sibling symlink targeting a private plugin file must be rejected even when its parent directory is cached.");
        Assert.IsFalse(paths.Allows(privateFile));
    }

    [TestMethod]
    public void PrivatePluginPaths_StillRejectsRedirectedPrivateSubtree()
    {
        using var temp = TestTempDirectory.Create();
        var profile = Directory.CreateDirectory(Path.Combine(temp.Path, "profile")).FullName;
        var externalTarget = Directory.CreateDirectory(Path.Combine(temp.Path, "redirected-build")).FullName;
        var targetFile = Path.Combine(externalTarget, "artifact.md");
        File.WriteAllText(targetFile, "data");

        var cachePlugins = Directory.CreateDirectory(Path.Combine(profile, "cache", "plugins")).FullName;
        var buildLink = Path.Combine(cachePlugins, "build");
        if (!TryCreateDirectorySymlink(buildLink, externalTarget))
        {
            Assert.Inconclusive("Creating directory symbolic links is not permitted in this environment.");
        }

        var paths = new PrivatePluginPaths([profile]);
        Assert.IsFalse(paths.Allows(externalTarget), "The resolved target of a redirected private plugin subtree must be rejected.");
        Assert.IsFalse(paths.Allows(targetFile));
    }

    [TestMethod]
    public void Resolve_FollowsDanglingSymlinkAndStopsOnCycle()
    {
        using var temp = TestTempDirectory.Create();
        var resolvedRoot = PhysicalPath.Resolve(temp.Path);
        var missingTarget = Path.Combine(resolvedRoot, "target-does-not-exist");
        var danglingLink = Path.Combine(temp.Path, "dangling");
        if (!TryCreateFileSymlink(danglingLink, missingTarget))
        {
            Assert.Inconclusive("Creating symbolic links is not permitted in this environment.");
        }

        Assert.AreEqual(missingTarget, PhysicalPath.Resolve(danglingLink));
        Assert.AreEqual(missingTarget, PhysicalPath.ResolveChild(resolvedRoot, "dangling", out var isDir));
        Assert.IsFalse(isDir);

        var loopA = Path.Combine(temp.Path, "loop-a");
        var loopB = Path.Combine(temp.Path, "loop-b");
        if (!TryCreateFileSymlink(loopA, loopB) || !TryCreateFileSymlink(loopB, loopA))
        {
            Assert.Inconclusive("Creating cyclic symbolic links is not permitted in this environment.");
        }

        Assert.ThrowsExactly<IOException>(() => PhysicalPath.Resolve(loopA));
        Assert.ThrowsExactly<IOException>(() => PhysicalPath.ResolveChild(resolvedRoot, "loop-a", out _));
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
