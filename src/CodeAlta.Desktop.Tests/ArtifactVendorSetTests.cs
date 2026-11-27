using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;

namespace CodeAlta.Desktop.Tests;

/// <summary>The libraries CodeAlta gives the pages of artifacts, as the build of the page makes them.</summary>
[TestClass]
public sealed partial class ArtifactVendorSetTests
{
    private static string Frontend => Path.Combine(DesktopArchitectureTests.SourceRoot, "CodeAlta", "frontend");

    private static string Set => Path.Combine(Frontend, "artifact-vendor");

    [TestMethod]
    public void TheSet_IsTheOneThatIsPinned_FileForFile()
    {
        var manifest = File.ReadAllText(Path.Combine(Set, ArtifactLibraries.ManifestFileName));
        Assert.AreEqual(File.ReadAllText(Path.Combine(Frontend, "artifact-vendor.lock.json")).ReplaceLineEndings("\n"), manifest, "Run `npm run artifact-vendor -- --update` after looking at what changed.");

        var named = new HashSet<string>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(manifest);
        foreach (var library in document.RootElement.GetProperty("libraries").EnumerateObject())
        {
            // A library is served by its name and its major version, and says under which license it is given.
            Assert.IsTrue(LibraryFolder().IsMatch(library.Name), library.Name);
            StringAssert.StartsWith(library.Value.GetProperty("version").GetString(), library.Name[(library.Name.LastIndexOf('@') + 1)..] + ".");
            Assert.IsFalse(string.IsNullOrEmpty(library.Value.GetProperty("license").GetString()), library.Name);
            Assert.IsTrue(library.Value.GetProperty("files").TryGetProperty("LICENSE", out _), $"{library.Name} ships its license.");
            foreach (var file in library.Value.GetProperty("files").EnumerateObject())
            {
                var path = Path.Combine(Set, library.Name, file.Name.Replace('/', Path.DirectorySeparatorChar));
                Assert.AreEqual(file.Value.GetString(), Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), $"{library.Name}/{file.Name}");
                named.Add($"{library.Name}/{file.Name}");
            }
        }

        // Nothing is in the set that its manifest does not name.
        var found = Directory.EnumerateFiles(Set, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(Set, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(static file => file != ArtifactLibraries.ManifestFileName).ToHashSet(StringComparer.Ordinal);
        Assert.IsTrue(found.SetEquals(named), string.Join(", ", found.Except(named).Concat(named.Except(found))));
    }

    [TestMethod]
    public void ThePageOfAMarkdownFile_NamesOnlyWhatTheSetHolds_AndAViewServesIt()
    {
        const string libraries = "/v/0123/_codealta/lib/";
        var page = Encoding.UTF8.GetString(ArtifactMarkdownPage.Build("# T"u8, "T", libraries));
        var asked = Regex.Matches(page, "(?:src|href)=\"" + Regex.Escape(libraries) + "([^\"]+)\"").Select(static match => match.Groups[1].Value).ToArray();

        Assert.IsTrue(asked.Length >= 6, "The page names its libraries.");
        using var temp = new TemporaryFolder();
        foreach (var path in asked)
        {
            Assert.IsNotNull(ArtifactContent.ResolveLibrary(temp.Path, path, Set), path);
        }

        // The fonts the style sheet of the formulas names first are in the set.
        var fonts = Regex.Matches(File.ReadAllText(Path.Combine(Set, "katex@0", "katex.min.css")), @"url\((fonts/[^)]+\.woff2)\)").Select(static match => match.Groups[1].Value).Distinct().ToArray();
        Assert.IsTrue(fonts.Length > 10);
        foreach (var font in fonts) Assert.IsNotNull(ArtifactContent.ResolveLibrary(temp.Path, "katex@0/" + font, Set), font);
    }

    [TestMethod]
    public void TheSet_IsReadByTheHost_AndHoldsNothingThatLooksLikeASecret()
    {
        var set = ArtifactLibrarySet.Load(Set);

        Assert.IsNotNull(set, "The manifest of the set is one the host reads.");
        CollectionAssert.IsSubsetOf(new[] { "markdown-it@15", "dompurify@3", "katex@0", "highlight.js@11", "echarts@6", "vega@6", "vega-lite@6" }, set.Libraries.Keys.ToArray());
        // An artifact that leaves is scanned with the libraries it carries: a library that looked like a secret would keep every such artifact from leaving.
        foreach (var library in set.Libraries.Values)
        {
            foreach (var file in library.Files.Keys)
            {
                var findings = ArtifactSecretScanner.Scan($"vendor/{library.Id}/{file}", File.ReadAllBytes(Path.Combine(Set, library.Id, file.Replace('/', Path.DirectorySeparatorChar))), []);
                Assert.AreEqual(0, findings.Count, $"{library.Id}/{file}: {string.Join(", ", findings.Select(static finding => $"{finding.Rule} at line {finding.Line}"))}");
            }
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}@[0-9]{1,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex LibraryFolder();

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-artifact-vendor-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
