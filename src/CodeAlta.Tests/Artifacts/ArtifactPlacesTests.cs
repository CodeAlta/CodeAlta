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
        // It stays so once a session was attached to it and its folder has a project file, with its manifest or without:
        // a copy that came from outside is not trusted as a project because a file names it as one.
        File.WriteAllText(Path.Combine(installed.Folder, "artifact.json"), "{}");
        var attached = (await projects.LoadAsync()).Single(static project => project.Installed);
        await projects.EnsurePersistedAsync(attached.Copy());
        foreach (var manifest in new[] { true, false })
        {
            if (!manifest) File.Delete(Path.Combine(installed.Folder, "artifact.json"));
            var again = await places.LocateAsync(installed.Folder, CancellationToken.None);
            Assert.AreEqual((ArtifactCatalogScopes.Installed, contoso.Id, false, true), (again.Scope, again.Repository?.Id, again.OfProject, again.FromOutside), $"manifest: {manifest}");
            Assert.IsFalse(ArtifactBrowserServer.Shows(again));
        }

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
        // Also among what a session keeps apart: a copy reached through a link there is one from outside, read and not changed.
        var kept = Directory.CreateDirectory(Path.Combine(options.SessionsRoot, "2026", "11", "27", "session-2.attachments")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(kept, "artifacts"), Path.GetDirectoryName(outside)!);
        var through = await places.LocateAsync(Path.Combine(kept, "artifacts", "report"), CancellationToken.None);
        Assert.AreEqual(((string?)null, false, true), (through.Scope, through.OfProject, through.FromOutside));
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

    [TestMethod]
    public async Task ACopyInAWorktreeOfAProject_IsOfThatProject_AndAFolderThatOnlySaysItIsAWorktreeIsNot()
    {
        using var temp = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = Path.Combine(temp.Path, "home") };
        var projects = new ProjectCatalog(options);
        // The project is a folder of a repository, as in a repository of several projects.
        var repository = Directory.CreateDirectory(Path.Combine(temp.Path, "code", "contoso")).FullName;
        var contoso = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(repository, "apps", "site")).FullName);
        var places = new ArtifactPlaces(projects, options);
        // What `git worktree add` writes: the checkout names its folder in the repository, which names it back.
        var checkout = Directory.CreateDirectory(Path.Combine(temp.Path, "worktrees", "feature")).FullName;
        var admin = Directory.CreateDirectory(Path.Combine(repository, ".git", "worktrees", "feature")).FullName;
        File.WriteAllText(Path.Combine(checkout, ".git"), $"gitdir: {admin}\n");
        File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(checkout, ".git") + "\n");
        File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
        string In(string root, params string[] names) => Directory.CreateDirectory(Path.Combine([root, .. names])).FullName;

        var report = await places.LocateAsync(In(checkout, "apps", "site", "artifacts", "report"), CancellationToken.None);
        Assert.AreEqual((ArtifactCatalogScopes.Repository, contoso.Id, true), (report.Scope, report.Repository?.Id, report.OfProject));
        Assert.AreEqual(Path.Combine(checkout, "apps", "site"), ArtifactPlaces.CheckoutOf(contoso.ProjectPath, report.Folder));
        // In the worktree as in the project: what is installed, and a folder of settings, are not the project's.
        var installed = await places.LocateAsync(In(checkout, "apps", "site", ".alta", "artifacts", "report"), CancellationToken.None);
        Assert.AreEqual((ArtifactCatalogScopes.Installed, contoso.Id, false), (installed.Scope, installed.Repository?.Id, installed.OfProject));
        Assert.IsFalse((await places.LocateAsync(In(checkout, "apps", "site", ".tools", "report"), CancellationToken.None)).OfProject);
        // A folder of the repository that is not of the project, in the worktree, is of no project.
        Assert.IsNull((await places.LocateAsync(In(checkout, "apps", "other", "report"), CancellationToken.None)).Scope);

        // A folder that names the repository without being named by it: a download that says it is a worktree.
        var claimed = Directory.CreateDirectory(Path.Combine(temp.Path, "downloads", "claimed")).FullName;
        File.WriteAllText(Path.Combine(claimed, ".git"), $"gitdir: {admin}\n");
        Assert.IsNull((await places.LocateAsync(In(claimed, "apps", "site", "artifacts", "report"), CancellationToken.None)).Scope);
        // Nor one that brings the folder that names it back, and says which repository it is of.
        var forged = Directory.CreateDirectory(Path.Combine(temp.Path, "downloads", "forged")).FullName;
        var own = Directory.CreateDirectory(Path.Combine(forged, "admin", "worktrees", "feature")).FullName;
        File.WriteAllText(Path.Combine(forged, ".git"), $"gitdir: {own}\n");
        File.WriteAllText(Path.Combine(own, "gitdir"), Path.Combine(forged, ".git") + "\n");
        File.WriteAllText(Path.Combine(own, "commondir"), Path.Combine(repository, ".git") + "\n");
        Assert.IsNull((await places.LocateAsync(In(forged, "apps", "site", "artifacts", "report"), CancellationToken.None)).Scope);
        Assert.IsNull(ArtifactPlaces.CheckoutOf(contoso.ProjectPath, In(forged, "apps", "site")));
    }

    [TestMethod]
    public void AStoredPath_SpellsAFileAsTheDiskDoes_AsItSpellsAFolder()
    {
        using var temp = TestTempDirectory.Create();
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(temp.Path, "Assets")).FullName, "Data.json");
        File.WriteAllText(file, "{}");
        var written = Path.Combine(temp.Path, "ASSETS", "DATA.JSON");

        // Where the disk finds the file whatever the case of its letters, the path is the one the disk has; elsewhere it names no file, and stays as written.
        Assert.AreEqual(File.Exists(written) ? file : written, CodeAlta.Core.IO.PhysicalPath.AsStored(written));
        Assert.AreEqual(file, CodeAlta.Core.IO.PhysicalPath.AsStored(file));
    }

    [TestMethod]
    public async Task AnInstalledCopyReachedThroughAWindowsShortName_IsStillNotOfTheProject()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = Path.Combine(temp.Path, "home") };
        var projects = new ProjectCatalog(options);
        var contoso = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(temp.Path, "code", "contoso")).FullName);
        var places = new ArtifactPlaces(projects, options);
        var installed = Directory.CreateDirectory(Path.Combine(contoso.ProjectPath, ".alta", "artifacts", "untrusted")).FullName;
        var altaShort = GetShortPathName(Path.Combine(contoso.ProjectPath, ".alta"));
        if (altaShort is null || !Path.GetFileName(altaShort).Contains('~')) Assert.Inconclusive("8.3 short names are disabled on the temporary volume.");

        var viaShort = Path.Combine(contoso.ProjectPath, Path.GetFileName(altaShort), "artifacts", "untrusted");
        Assert.AreEqual(installed, CodeAlta.Core.IO.PhysicalPath.AsStored(viaShort));
        Assert.AreEqual(installed, CodeAlta.Core.IO.PhysicalPath.Resolve(viaShort));
        var place = await places.LocateAsync(viaShort, CancellationToken.None);
        Assert.AreEqual((ArtifactCatalogScopes.Installed, contoso.Id, false, true), (place.Scope, place.Repository?.Id, place.OfProject, place.FromOutside));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string lpszLongPath, char[] lpszShortPath, uint cchBuffer);

    private static string? GetShortPathName(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        return length is > 0 and < 1024 ? new string(buffer, 0, (int)length) : null;
    }
}
