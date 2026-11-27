using CodeAlta.Artifacts;
using CodeAlta.Catalog;

namespace CodeAlta.Tests.Artifacts;

/// <summary>Where a copy of an artifact is, and whether it is a folder of a project.</summary>
[TestClass]
public sealed class ArtifactPlacesTests
{
    [TestMethod]
    public async Task ACopy_IsOfAProject_OnlyInAFolderOfAProject_ThatIsNoFolderOfSettingsAndNoLink()
    {
        using var temp = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = Path.Combine(temp.Path, "home") };
        var projects = new ProjectCatalog(options);
        var contoso = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(temp.Path, "code", "contoso")).FullName);
        var places = new ArtifactPlaces(projects, options);
        string Folder(params string[] names) => Directory.CreateDirectory(Path.Combine([contoso.ProjectPath, .. names])).FullName;

        // A folder of the project, whatever a map says of it.
        var report = await places.LocateAsync(Folder("artifacts", "report"), CancellationToken.None);
        Assert.AreEqual((ArtifactCatalogScopes.Repository, contoso.Id, true), (report.Scope, report.Repository?.Id, report.OfProject));
        // What came from outside is installed in the project, and is not the project's.
        var installed = await places.LocateAsync(Folder(".alta", "artifacts", "report"), CancellationToken.None);
        Assert.AreEqual((ArtifactCatalogScopes.Installed, contoso.Id, false), (installed.Scope, installed.Repository?.Id, installed.OfProject));
        Assert.AreEqual(Path.Combine(contoso.ProjectPath, ".alta", "artifacts"), ArtifactPlaces.InstalledRoot(contoso.ProjectPath));
        // Nor is anything else under a folder of settings.
        Assert.IsFalse((await places.LocateAsync(Folder(".tools", "report"), CancellationToken.None)).OfProject);
        Assert.AreEqual(".tools", ArtifactPlaces.SettingsFolderBelow(contoso.ProjectPath, Folder(".tools", "report")));
        // What the user installed for themselves, what a session keeps apart, and a folder of no project.
        Assert.AreEqual((ArtifactCatalogScopes.Global, false), Of(await places.LocateAsync(Path.Combine(options.GlobalRoot, "artifacts", "report"), CancellationToken.None)));
        Assert.AreEqual((ArtifactCatalogScopes.Scratch, false),
            Of(await places.LocateAsync(Path.Combine(options.SessionsRoot, "2026", "11", "26", "session-1.attachments", "artifacts", "draft"), CancellationToken.None)));
        Assert.AreEqual(((string?)null, false), Of(await places.LocateAsync(Path.Combine(temp.Path, "elsewhere", "report"), CancellationToken.None)));

        // A link leads where the path does not say.
        var outside = Directory.CreateDirectory(Path.Combine(temp.Path, "outside", "report")).FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(contoso.ProjectPath, "linked"), Path.GetDirectoryName(outside)!);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        var linked = await places.LocateAsync(Path.Combine(contoso.ProjectPath, "linked", "report"), CancellationToken.None);
        Assert.AreEqual((ArtifactCatalogScopes.Repository, false), Of(linked));
        Assert.AreEqual(Path.Combine(contoso.ProjectPath, "linked"), ArtifactPlaces.LinkedFolderBelow(contoso.ProjectPath, Path.Combine(contoso.ProjectPath, "linked", "report")));
        Assert.IsTrue(ArtifactPlaces.IsProjectFolder(contoso.ProjectPath, report.Folder));
        // A path written in another case is this folder where the disk says so, and another folder, or none, where it
        // tells the case of letters apart: it is never taken for the project's on the word of a comparison.
        var written = Path.Combine(Path.GetDirectoryName(contoso.ProjectPath)!, "CONTOSO", "artifacts", "report");
        Assert.AreEqual(Directory.Exists(written), ArtifactPlaces.IsInside(written, contoso.ProjectPath));
        Assert.AreEqual(Directory.Exists(written), (await places.LocateAsync(written, CancellationToken.None)).OfProject);
        Assert.IsFalse(ArtifactPlaces.IsInside(contoso.ProjectPath + "-other", contoso.ProjectPath), "A folder whose name starts as the project's is not in it.");
        Assert.IsFalse(ArtifactPlaces.IsProjectFolder(contoso.ProjectPath, outside), "A folder outside the project is not its own.");

        static (string? Scope, bool OfProject) Of(ArtifactPlace place) => (place.Scope, place.OfProject);
    }
}
