using System.Text;
using System.Xml.Linq;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Scenes;

namespace CodeAlta.Desktop.Tests.Scenes;

/// <summary>The scenes that ship with CodeAlta Desktop: each one is a valid, trusted package within its budgets.</summary>
[TestClass]
public sealed class BuiltInScenesValidationTests
{
    private const long MaximumTotalBytes = 3L * 1024 * 1024;
    private const int MaximumSvgBytes = 128 * 1024;
    private const int MaximumPictureBytes = 250 * 1024;
    private const int MaximumPreviewBytes = 35 * 1024;

    private static string ScenesRoot => Path.Combine(DesktopArchitectureTests.SourceRoot, "CodeAlta", "BuiltinScenes");

    private static string[] SceneFolders => Directory.GetDirectories(ScenesRoot).Order(StringComparer.Ordinal).ToArray();

    [TestMethod]
    public void BuiltInScenes_AreTheOnesTheScenesSkillLists()
    {
        var skill = File.ReadAllText(Path.Combine(DesktopArchitectureTests.SourceRoot, "CodeAlta", "BuiltinSkills", "codealta-scenes", "SKILL.md"));
        var listed = ListedBuiltInIds(skill);
        var shipped = SceneFolders.Select(folder => Path.GetFileName(folder)!).ToArray();

        Assert.HasCount(24, shipped, "CodeAlta Desktop ships twenty-four built-in scenes.");
        CollectionAssert.AreEquivalent(listed, shipped, "The scenes skill lists exactly the scenes that ship.");
        foreach (var id in shipped)
            Assert.IsTrue(SceneRef.IsValidId(id), $"'{id}' is a valid scene id.");
    }

    [TestMethod]
    public async Task BuiltInScenes_ValidateWithoutAnyDiagnostic_AndAreTrusted()
    {
        var profile = Path.Combine(Path.GetTempPath(), "CodeAlta.BuiltInScenesValidationTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        try
        {
            var catalog = new SceneCatalog(new CatalogOptions { GlobalRoot = profile }, builtInScenesRoot: ScenesRoot);
            foreach (var folder in SceneFolders)
            {
                var id = Path.GetFileName(folder);
                var result = catalog.ValidateFolder(folder, ScenesRoot, requirePreview: true);
                Assert.IsEmpty(result.Errors, $"{id}: {string.Join(" | ", result.Errors)}");
                Assert.IsEmpty(result.Warnings, $"{id}: {string.Join(" | ", result.Warnings)}");
                Assert.IsTrue(result.IsValid, id);
                Assert.IsTrue(result.Assets.ContainsKey(SceneAssetRole.Preview), $"{id} has a thumbnail.");
            }

            var listing = await catalog.ListAsync();
            Assert.IsEmpty(listing.Problems, string.Join(" | ", listing.Problems.Select(problem => $"{problem.SceneId}: {problem.Message}")));
            var builtIn = listing.Scenes.Where(scene => scene.Scope == SceneScope.BuiltIn).ToArray();
            CollectionAssert.AreEquivalent(SceneFolders.Select(folder => $"builtin:{Path.GetFileName(folder)}").ToArray(), builtIn.Select(scene => scene.Ref.Canonical).ToArray());
            foreach (var scene in builtIn)
            {
                Assert.AreEqual(SceneTrustStatus.Trusted, scene.TrustStatus, scene.Id);
                Assert.IsFalse(scene.IsEditable, $"{scene.Id} cannot be edited in place.");
                Assert.IsEmpty(scene.Warnings, $"{scene.Id}: {string.Join(" | ", scene.Warnings)}");
            }
        }
        finally
        {
            Directory.Delete(profile, recursive: true);
        }
    }

    [TestMethod]
    public void BuiltInScenes_KeepEveryFileInItsFormatAndUnderItsCap()
    {
        var profile = Path.Combine(Path.GetTempPath(), "CodeAlta.BuiltInScenesValidationTests", Guid.NewGuid().ToString("N"));
        var catalog = new SceneCatalog(new CatalogOptions { GlobalRoot = profile }, builtInScenesRoot: ScenesRoot);
        foreach (var folder in SceneFolders)
        {
            var id = Path.GetFileName(folder);
            var result = catalog.ValidateFolder(folder, ScenesRoot, requirePreview: true);
            Assert.IsNotNull(result.Descriptor, id);
            var descriptor = result.Descriptor;

            // A package holds its descriptor and the files the descriptor names, nothing else.
            var declared = result.Assets.Values.Select(asset => asset.RelativePath).Append("scene.json").ToArray();
            var present = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/')).ToArray();
            CollectionAssert.AreEquivalent(declared, present, $"{id} holds only the files its descriptor names.");

            var preview = result.Assets[SceneAssetRole.Preview];
            Assert.AreEqual(".webp", Path.GetExtension(preview.RelativePath), $"{id}: the thumbnail is a WebP.");
            AssertRaster(id, preview, SceneAssetRole.Preview, "image/webp", MaximumPreviewBytes, out var previewWidth, out var previewHeight);
            Assert.AreEqual((480, 270), (previewWidth, previewHeight), $"{id}: the thumbnail is 480×270.");

            if (result.Assets.TryGetValue(SceneAssetRole.Image, out var image))
            {
                if (Path.GetExtension(image.RelativePath) == ".svg")
                {
                    var bytes = File.ReadAllBytes(image.FullPath);
                    Assert.IsLessThanOrEqualTo(MaximumSvgBytes, bytes.Length, $"{id}: {image.RelativePath} is {bytes.Length} bytes.");
                    Assert.IsTrue(SceneSvgSanitizer.TrySanitize(bytes, out var sanitized, out var error), $"{id}: {error}");
                    // Nothing has to be taken out of a built-in picture: what ships is what the window gets.
                    Assert.AreEqual(Elements(bytes), Elements(sanitized!), $"{id}: the sanitizer keeps every element of {image.RelativePath}.");
                    Assert.AreEqual("0 0 1600 900", XDocument.Parse(Encoding.UTF8.GetString(bytes)).Root!.Attribute("viewBox")?.Value, $"{id}: the picture is drawn for 1600×900.");
                }
                else
                {
                    Assert.AreEqual(".webp", Path.GetExtension(image.RelativePath), $"{id}: a painted picture is a WebP.");
                    AssertRaster(id, image, SceneAssetRole.Image, "image/webp", MaximumPictureBytes, out var width, out var height);
                    Assert.AreEqual((1600, 900), (width, height), $"{id}: the picture is 1600×900.");
                }
            }
            else
            {
                Assert.IsNotNull(descriptor.Shader, $"{id} has a picture or a shader.");
            }

            if (result.Assets.TryGetValue(SceneAssetRole.Mask, out var mask))
            {
                Assert.IsTrue(descriptor.Shader is { IsCustom: true }, $"{id}: only a custom shader reads a mask.");
                AssertRaster(id, mask, SceneAssetRole.Mask, "image/png", MaximumPictureBytes, out var width, out var height);
                Assert.AreEqual(width * 9, height * 16, $"{id}: the mask has the shape of its picture, 16:9.");
            }

            Assert.AreEqual(descriptor.Shader is { IsCustom: true }, result.Assets.ContainsKey(SceneAssetRole.Shader), $"{id}: a shader file comes with a custom shader only.");
            if (result.Assets.TryGetValue(SceneAssetRole.Shader, out var shader))
            {
                var bytes = File.ReadAllBytes(shader.FullPath);
                Assert.IsLessThanOrEqualTo(SceneShaderPrecheck.MaximumShaderBytes, bytes.Length, $"{id}: {shader.RelativePath} is {bytes.Length} bytes.");
                Assert.IsTrue(SceneShaderPrecheck.TryValidate(Encoding.UTF8.GetString(bytes), out var errors), $"{id}: {string.Join(" | ", errors)}");
                Assert.IsNotNull(result.CustomShaderSha256, $"{id}: the custom shader has a digest.");
            }
        }
    }

    [TestMethod]
    public void BuiltInScenes_FitTheirTotalBudget()
    {
        var total = Directory.GetFiles(ScenesRoot, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
        Assert.IsLessThanOrEqualTo(MaximumTotalBytes, total, $"The built-in scenes take {total} bytes.");
    }

    /// <summary>The ids of the <c>builtin:&lt;id&gt;</c> references a text gives in code spans.</summary>
    private static string[] ListedBuiltInIds(string text)
    {
        const string marker = "`builtin:";
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        for (var at = text.IndexOf(marker, StringComparison.Ordinal); at >= 0; at = text.IndexOf(marker, at + marker.Length, StringComparison.Ordinal))
        {
            var start = at + marker.Length;
            var end = text.IndexOf('`', start);
            if (end < 0) break;
            var id = text[start..end];
            // `builtin:<id>` in a command is the placeholder of a reference, not a scene.
            if (SceneRef.IsValidId(id)) ids.Add(id);
        }

        return [.. ids];
    }

    private static void AssertRaster(string id, SceneAssetInfo asset, SceneAssetRole role, string contentType, int maximumBytes, out int width, out int height)
    {
        var bytes = File.ReadAllBytes(asset.FullPath);
        Assert.IsLessThanOrEqualTo(maximumBytes, bytes.Length, $"{id}: {asset.RelativePath} is {bytes.Length} bytes.");
        Assert.IsTrue(SceneRasterInspector.TryInspect(bytes, Path.GetExtension(asset.RelativePath), role, out var detected, out width, out height, out var error), $"{id}: {asset.RelativePath}: {error}");
        Assert.AreEqual(contentType, detected, $"{id}: {asset.RelativePath}");
    }

    private static int Elements(byte[] svg) => XDocument.Parse(Encoding.UTF8.GetString(svg)).Descendants().Count();
}
