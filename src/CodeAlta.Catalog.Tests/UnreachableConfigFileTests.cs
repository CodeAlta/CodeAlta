using CodeAlta.Tests;

namespace CodeAlta.Catalog.Tests;

/// <summary>
/// A configuration file whose presence cannot be established is not an absent one: what reads it gets the error, and
/// what decides whether a session sends as it is does not take it for a project that says nothing.
/// </summary>
[TestClass]
public sealed class UnreachableConfigFileTests
{
    private string _root = null!;

    [TestInitialize]
    public void Initialize() => _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-unreachable-config-" + Guid.NewGuid().ToString("N"))).FullName;

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
    }

    private static string Config(string folder, string toml)
    {
        Directory.CreateDirectory(Path.Combine(folder, ".alta"));
        var path = Path.Combine(folder, ".alta", "config.toml");
        File.WriteAllText(path, toml);
        return path;
    }

    [TestMethod]
    public void AProjectWhoseFileCannotBeReached_IsNotTakenForOneThatSaysNothing()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.Combine(_root, "alta") });

        // An absent file, and an absent folder, say nothing.
        Assert.AreEqual(false, store.ReadProjectPseudonymized(project, out var nothing));
        Assert.IsNull(nothing);
        Assert.IsNull(store.LoadProject(project).Privacy);

        var path = Config(project, "[privacy]\npseudonymize = true\n");
        using (var unreachable = UnreachableFile.TryMake(path))
        {
            if (unreachable is null)
            {
                Assert.Inconclusive("This user reaches the file whatever its rights say.");
                return;
            }

            Assert.IsNull(store.ReadProjectPseudonymized(project, out var cause), "The project may be pseudonymized.");
            StringAssert.Contains(cause, Path.Combine(project, ".alta"), "The cause names the file.");
            Assert.IsFalse(store.IsProjectPseudonymized(project));
            try
            {
                _ = store.LoadProject(project);
                Assert.Fail("The file is not read as an empty configuration.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        Assert.AreEqual(true, store.ReadProjectPseudonymized(project), "Reached again, the file is read.");
    }

    [TestMethod]
    public void ASubProjectWhoseRepositoryFileCannotBeReached_IsNotTakenForOneThatSaysNothing()
    {
        var repository = Path.Combine(_root, "contoso");
        var billing = Directory.CreateDirectory(Path.Combine(repository, "services", "billing")).FullName;
        var path = Config(repository, "[privacy]\npseudonymize = true\n");
        var options = new CatalogOptions { GlobalRoot = Path.Combine(_root, "alta") };
        options.InheritedProjectRoots = folder => string.Equals(folder, billing, StringComparison.OrdinalIgnoreCase) ? [repository] : [];
        var store = new CodeAltaConfigStore(options);
        Assert.AreEqual(true, store.ReadProjectPseudonymized(billing));

        using (var unreachable = UnreachableFile.TryMake(path))
        {
            if (unreachable is null)
            {
                Assert.Inconclusive("This user reaches the file whatever its rights say.");
                return;
            }

            Assert.IsNull(store.ReadProjectPseudonymized(billing, out var cause), "The repository may pseudonymize its sub-projects.");
            StringAssert.Contains(cause, Path.Combine(repository, ".alta"), "The cause names the file of the repository.");

            // What inspects the configuration is told of the file, and goes on without its values.
            var reported = new List<string>();
            _ = store.LoadProject(billing, [repository], (file, _) => reported.Add(file));
            CollectionAssert.AreEqual(new[] { path }, reported);
        }

        Assert.AreEqual(true, store.ReadProjectPseudonymized(billing));
    }
}
