namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class SubProjectCatalogTests
{
    private const string Map = """
        [labels.backend]
        name = "Backend"
        [labels.payments]
        name = "Payments"
        parent = "backend"

        [projects.billing]
        path = "services/billing"
        name = "Billing"
        description = "Invoices."
        labels = ["payments"]

        [projects.web]
        path = "apps/web"

        [projects.core]
        path = "services/billing/core"

        [projects.reports]
        path = "tools/reports"
        optional = true
        """;

    [TestMethod]
    public async Task TheSubProjectsOfAMap_AreListedWithoutAFile_AndKeepTheirIdentifierOnceUsed()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map, spaces: ["work"]);

        var projects = await fixture.Projects.LoadAsync();
        CollectionAssert.AreEquivalent(new[] { "contoso", "Billing", "web", "core" }, projects.Select(static project => project.DisplayName).ToArray(),
            "An optional entry is listed only for those who add it.");
        Assert.AreEqual(1, Directory.GetFiles(fixture.Options.ProjectsRoot).Length, "Nothing is written for a sub-project nobody used.");
        var billing = projects.Single(static project => project.DisplayName == "Billing");
        Assert.AreEqual(ProjectCatalog.DeriveSubProjectId(repository.Id, "billing"), billing.Id);
        Assert.AreEqual((repository.Id, "services/billing", "billing"), (billing.ParentId, billing.SubPath, billing.DeclaredKey));
        Assert.AreEqual("contoso-billing", billing.Slug);
        Assert.AreEqual(("contoso", repository.Slug, repository.ProjectPath), (billing.RepositoryName, billing.RepositorySlug, billing.RepositoryPath));
        Assert.AreEqual("Invoices.", billing.Description);
        CollectionAssert.AreEqual(new[] { "work" }, billing.Spaces, "A sub-project is in the spaces of its repository.");
        CollectionAssert.AreEqual(new[] { "contoso.payments" }, billing.DeclaredLabels);
        CollectionAssert.AreEqual(new[] { repository.ProjectPath }, billing.InheritedRoots);
        var core = projects.Single(static project => project.DeclaredKey == "core");
        CollectionAssert.AreEqual(new[] { billing.ProjectPath, repository.ProjectPath }, core.InheritedRoots, "The nearest declared folder first.");
        CollectionAssert.AreEqual(core.InheritedRoots, fixture.Projects.GetInheritedRoots(core.Id).ToList(), "As the last load found them, for a reader without the descriptor.");
        Assert.AreEqual(0, fixture.Projects.GetInheritedRoots(repository.Id).Count);
        CollectionAssert.AreEqual(core.InheritedRoots, fixture.Projects.GetInheritedRootsOfFolder(core.ProjectPath + Path.DirectorySeparatorChar).ToList(), "By its folder too.");
        Assert.AreEqual(0, fixture.Projects.GetInheritedRootsOfFolder(repository.ProjectPath).Count);
        Assert.AreEqual(billing.Id, (await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "billing").Id, "Every load gives the same identifier.");

        var used = await fixture.Projects.EnsurePersistedAsync(billing.Copy());
        Assert.AreEqual(billing.Id, used.Id);
        Assert.AreEqual(2, Directory.GetFiles(fixture.Options.ProjectsRoot).Length);
        var file = await File.ReadAllTextAsync(used.SourcePath!);
        Assert.IsFalse(file.Contains("spaces:", StringComparison.Ordinal), "The spaces of the repository are not copied into the file.");
        Assert.IsFalse(file.Contains("Invoices", StringComparison.Ordinal), "What the map says stays in the map.");
        var reloaded = (await fixture.Projects.LoadAsync()).Single(project => project.Id == used.Id);
        Assert.AreEqual(("Billing", "Invoices.", repository.Id), (reloaded.DisplayName, reloaded.Description, reloaded.ParentId));
        CollectionAssert.AreEqual(new[] { "work" }, reloaded.Spaces);
    }

    [TestMethod]
    public async Task AnArtifactOfAMap_IsASubProjectOfItsRepository_ThatSaysWhatItIs()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map + """

            [artifacts.onboarding]
            path = "docs/designs/onboarding"
            labels = ["payments"]
            """, spaces: ["work"]);
        Directory.CreateDirectory(Path.Combine(repository.ProjectPath, "docs", "designs", "onboarding"));

        var projects = await fixture.Projects.LoadAsync();

        var artifact = projects.Single(static project => project.DeclaredKey == "onboarding");
        Assert.AreEqual(ProjectKind.Artifact, artifact.Kind);
        Assert.IsTrue(projects.Where(static project => project.DeclaredKey != "onboarding").All(static project => project.Kind == ProjectKind.Project));
        Assert.AreEqual((repository.Id, "docs/designs/onboarding", ProjectWriteScope.Folder), (artifact.ParentId, artifact.SubPath, artifact.WriteScope),
            "The sessions of an artifact keep to its folder.");
        CollectionAssert.AreEqual(new[] { "work" }, artifact.Spaces, "An artifact is in the spaces of its repository, as a sub-project is.");
        CollectionAssert.AreEqual(new[] { "contoso.payments" }, artifact.DeclaredLabels);
        CollectionAssert.AreEqual(new[] { repository.ProjectPath }, artifact.InheritedRoots);

        // Used by a session, it gets a file as any sub-project does; what the map says stays in the map.
        var used = await fixture.Projects.EnsurePersistedAsync(artifact.Copy());
        var file = await File.ReadAllTextAsync(used.SourcePath!);
        Assert.IsFalse(file.Contains("artifact", StringComparison.OrdinalIgnoreCase), "What the map says stays in the map.");
        Assert.AreEqual(ProjectKind.Artifact, (await fixture.Projects.LoadAsync()).Single(project => project.Id == used.Id).Kind);
    }

    [TestMethod]
    public async Task AFolderAddedByHand_IsRecognized_AndKeepsItsFileAndIdentifier()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        var web = await fixture.Projects.UpsertFromPathAsync(Path.Combine(repository.ProjectPath, "apps", "web"));
        Assert.AreEqual(ProjectSpacesStatus.Unsupported, await fixture.Projects.UpdateSpacesAsync(web.Id, _ => ["other"]), "A sub-project follows the spaces of its repository.");

        var listed = (await fixture.Projects.LoadAsync()).Single(project => project.ProjectPath == web.ProjectPath);
        Assert.AreEqual(web.Id, listed.Id, "Nothing is migrated.");
        Assert.AreEqual((repository.Id, "web"), (listed.ParentId, listed.DeclaredKey));
        Assert.AreEqual(1, (await fixture.Projects.LoadAsync()).Count(project => project.ProjectPath == web.ProjectPath));
    }

    [TestMethod]
    public async Task AnEntryThatLeavesTheMap_Disappears_UnlessItWasUsed()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        var billing = (await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "billing");
        await fixture.Projects.EnsurePersistedAsync(billing);

        await fixture.WriteMapAsync(repository, "[projects.other]\npath = \"apps/other\"\n");
        var projects = await fixture.Projects.LoadAsync();
        Assert.IsFalse(projects.Any(static project => project.DisplayName == "web"), "A sub-project nobody used goes with its entry.");
        var plain = projects.Single(project => project.Id == billing.Id);
        Assert.IsNull(plain.ParentId, "A used one stays, a plain project in a subfolder.");
        Assert.AreEqual("billing", plain.DisplayName);
    }

    [TestMethod]
    public async Task AFolderThatMoves_KeepsItsProject_ByItsKey()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        var billing = await fixture.Projects.EnsurePersistedAsync((await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "billing"));

        var moved = Directory.CreateDirectory(Path.Combine(repository.ProjectPath, "domains", "billing")).FullName;
        Directory.Delete(billing.ProjectPath, recursive: true);
        await fixture.WriteMapAsync(repository, Map.Replace("path = \"services/billing\"", "path = \"domains/billing\"", StringComparison.Ordinal));
        var projects = await fixture.Projects.LoadAsync();
        var found = projects.Single(project => project.Id == billing.Id);
        Assert.AreEqual((moved, "domains/billing"), (found.ProjectPath, found.SubPath));
        Assert.AreEqual(1, projects.Count(project => project.Id == billing.Id));

        // The first edit that needs its file tells it the new folder, and the edit then works.
        Assert.AreEqual(SubProjectShowStatus.Updated, (await fixture.Projects.SetSubProjectShownAsync(repository.Id, "billing", shown: false)).Status);
        StringAssert.Contains(await File.ReadAllTextAsync(billing.SourcePath!), "domains", "The file names the new folder.");
        Assert.IsTrue((await fixture.Projects.LoadAsync()).Single(project => project.Id == billing.Id).Archived);
    }

    [TestMethod]
    public async Task AFolderThatMoves_WhileItsOldFolderStays_NeverMakesTwoProjectsOfOneIdentity()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        var billing = await fixture.Projects.EnsurePersistedAsync((await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "billing"));
        Directory.CreateDirectory(Path.Combine(repository.ProjectPath, "domains", "billing"));
        await fixture.WriteMapAsync(repository, Map.Replace("path = \"services/billing\"", "path = \"domains/billing\"", StringComparison.Ordinal));

        var projects = await fixture.Projects.LoadAsync();
        Assert.AreEqual(1, projects.Count(project => project.Id == billing.Id));
        Assert.AreEqual(billing.ProjectPath, projects.Single(project => project.Id == billing.Id).ProjectPath, "The file keeps its folder.");
        Assert.AreEqual(projects.Count, projects.Select(static project => project.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.AreEqual(SubProjectShowStatus.Conflict, (await fixture.Projects.SetSubProjectShownAsync(repository.Id, "billing", shown: true)).Status,
            "Showing it would write a second file of the same identity.");
        Assert.AreEqual(1, Directory.GetFiles(fixture.Options.ProjectsRoot).Count(file => File.ReadAllText(file).Contains(billing.Id, StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task OptionalAndHiddenSubProjects_AreChosenByTheUser()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        var map = (await fixture.Projects.ReadRepositoryMapAsync(repository.Id))!;
        Assert.IsNull(map.Entries.Single(static entry => entry.Entry.Key == "reports").Project);
        Assert.AreEqual(0, map.Problems.Count);

        var (added, reports) = await fixture.Projects.SetSubProjectShownAsync(repository.Id, "reports", shown: true);
        Assert.AreEqual(SubProjectShowStatus.Updated, added);
        Assert.IsNotNull(reports!.SourcePath);
        Assert.IsTrue((await fixture.Projects.LoadAsync()).Any(static project => project.DeclaredKey == "reports" && !project.Archived));

        Assert.AreEqual(SubProjectShowStatus.Updated, (await fixture.Projects.SetSubProjectShownAsync(repository.Id, "web", shown: false)).Status);
        var web = (await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "web");
        Assert.IsTrue(web.Archived, "Hidden is archived, in a file of the user.");
        Assert.AreEqual(SubProjectShowStatus.Updated, (await fixture.Projects.SetSubProjectShownAsync(repository.Id, "web", shown: true)).Status);
        Assert.IsFalse((await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "web").Archived);
        Assert.AreEqual(SubProjectShowStatus.NotFound, (await fixture.Projects.SetSubProjectShownAsync(repository.Id, "missing", shown: true)).Status);
    }

    [TestMethod]
    public async Task TheSetupOfTheUser_FallsBackToTheRepository()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        Assert.AreEqual(ProjectSpacesStatus.Updated, await fixture.Projects.UpdateSandboxAsync(repository.Id, "strict"));
        Assert.AreEqual(ProjectSpacesStatus.Updated, await fixture.Projects.UpdateSkillFoldersAsync(repository.Id, _ => ["~/skills"]));
        var web = (await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "web");
        Assert.AreEqual(("strict", null), (web.EffectiveSandbox, web.Sandbox));
        CollectionAssert.AreEqual(new[] { "~/skills" }, web.EffectiveSkillFolders.ToArray());

        Assert.AreEqual(ProjectSpacesStatus.Updated, await fixture.Projects.UpdateSandboxAsync(web.Id, "off"), "An edit of a sub-project nobody used writes its file first.");
        web = (await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "web");
        Assert.AreEqual(("off", web.Id), (web.EffectiveSandbox, ProjectCatalog.DeriveSubProjectId(repository.Id, "web")));
    }

    [TestMethod]
    public async Task AMapOfADeclaredFolderIsReadToo_AndTheNearerRepositoryWins()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        // A declared folder with a map of its own: a nested map, read one level deeper.
        await fixture.WriteMapAsync(Path.Combine(repository.ProjectPath, "services", "billing"), "[projects.inner]\npath = \"inner\"\n");
        Directory.CreateDirectory(Path.Combine(repository.ProjectPath, "services", "billing", "inner"));
        // A project of the repository that no entry declares, with a map that declares a folder the root declares too.
        var tools = await fixture.Projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(repository.ProjectPath, "tools")).FullName);
        await fixture.WriteMapAsync(tools.ProjectPath, "[projects.reports]\npath = \"reports\"\n");

        var projects = await fixture.Projects.LoadAsync();
        var billing = projects.Single(static project => project.DeclaredKey == "billing");
        Assert.AreEqual(billing.Id, projects.Single(static project => project.DeclaredKey == "inner").ParentId);
        var reports = projects.Single(static project => project.DeclaredKey == "reports");
        Assert.AreEqual(tools.Id, reports.ParentId, "The folder belongs to the nearer repository.");
        Assert.IsNull(projects.Single(project => project.Id == tools.Id).ParentId);
    }

    [TestMethod]
    public async Task AnArchivedRepository_HidesItsSubProjects_AndAReadOnlyCatalogWritesNothing()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        repository.Archived = true;
        await fixture.Projects.SaveAsync(repository);
        Assert.IsTrue((await fixture.Projects.LoadAsync()).Where(static project => project.IsSubProject).All(static project => project.Archived));

        var readOnly = new ProjectCatalog(fixture.Options) { IsReadOnly = true };
        var web = (await readOnly.LoadAsync()).Single(static project => project.DeclaredKey == "web");
        var kept = await readOnly.EnsurePersistedAsync(web);
        Assert.AreEqual(web.Id, kept.Id);
        Assert.IsNull(kept.SourcePath);
        Assert.AreEqual(1, Directory.GetFiles(fixture.Options.ProjectsRoot).Length);
    }

    [TestMethod]
    public async Task TheLabelsOfAMap_AreServedReadOnly_BesideThoseOfTheUser()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        var labels = new SpaceCatalog(fixture.Projects).Labels;
        var own = (await labels.CreateAsync("Infra")).Label!;

        var all = await labels.LoadAsync();
        CollectionAssert.AreEqual(new[] { "infra", "contoso.backend", "contoso.payments" }, all.Select(static label => label.Id).ToArray());
        var payments = all.Single(static label => label.DeclaredKey == "payments");
        Assert.AreEqual((repository.Id, "contoso.backend", null), (payments.Repository, payments.Parent, payments.Space));
        Assert.AreEqual("Backend › Payments", LabelCatalog.PathOf(payments, all));
        var members = await labels.LoadMembersAsync();
        CollectionAssert.AreEqual(new[] { ProjectCatalog.DeriveSubProjectId(repository.Id, "billing") },
            members.Single(static member => member.Label.Id == "contoso.payments").ProjectIds.ToArray());

        Assert.AreEqual(LabelChangeStatus.Refused, (await labels.UpdateAsync("contoso.payments", new LabelEdit(Name: "Pay"))).Status);
        Assert.AreEqual(LabelChangeStatus.Refused, (await labels.DeleteAsync("contoso.backend")).Status);
        Assert.AreEqual(LabelChangeStatus.Refused, (await labels.MoveAsync("infra", "contoso.backend", 0)).Status);
        Assert.AreEqual(LabelChangeStatus.Refused, (await labels.CreateAsync("Under", parent: "contoso.backend")).Status);
        var web = ProjectCatalog.DeriveSubProjectId(repository.Id, "web");
        Assert.AreEqual(LabelChangeStatus.Refused, (await labels.AssignAsync(web, ["contoso.payments"], null)).Status, "The map gives its labels.");
        Assert.AreEqual(LabelChangeStatus.Ok, (await labels.AssignAsync(web, [own.Id], null)).Status, "The user gives their own, to a sub-project too.");
        var project = (await fixture.Projects.LoadAsync()).Single(project => project.Id == web);
        CollectionAssert.AreEqual(new[] { "infra" }, project.Labels);
        Assert.IsNotNull(project.SourcePath, "Its file was written for the label of the user.");
    }

    [TestMethod]
    public async Task AFolderAddedByHandThatMoves_KeepsItsProject_ByTheEntryItsFileNames()
    {
        using var fixture = new Fixture();
        var root = Directory.CreateDirectory(Path.Combine(fixture.Root, "code", "contoso")).FullName;
        var webFolder = Directory.CreateDirectory(Path.Combine(root, "apps", "web")).FullName;
        var repository = await fixture.Projects.UpsertFromPathAsync(root);
        var web = await fixture.Projects.UpsertFromPathAsync(webFolder);
        await fixture.WriteMapAsync(root, "[projects.web]\npath = \"apps/web\"\n");
        var linked = (await fixture.Projects.LoadAsync()).Single(project => project.Id == web.Id);
        Assert.AreEqual(repository.Id, linked.ParentId);
        Assert.AreNotEqual(ProjectCatalog.DeriveSubProjectId(repository.Id, "web"), web.Id, "It keeps the identifier it had.");

        // Its next session writes which entry it is in its file.
        await fixture.Projects.EnsurePersistedAsync(linked);
        StringAssert.Contains(await File.ReadAllTextAsync(web.SourcePath!), $"declared_as: \"{repository.Id}/web\"");

        var moved = Directory.CreateDirectory(Path.Combine(root, "frontend", "web")).FullName;
        Directory.Delete(webFolder, recursive: true);
        await fixture.WriteMapAsync(root, "[projects.web]\npath = \"frontend/web\"\n");
        var projects = await fixture.Projects.LoadAsync();
        var found = projects.Single(project => project.DeclaredKey == "web");
        Assert.AreEqual((web.Id, moved), (found.Id, found.ProjectPath), "The move keeps the project, and so its sessions.");
        Assert.AreEqual(projects.Count, projects.Select(static project => project.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [TestMethod]
    public void AWorktreeSessionOfASubProject_WritesItsRepositoryInThatCheckout_AndASubmoduleItsOwnCheckout()
    {
        using var fixture = new Fixture();
        var repository = Path.Combine(fixture.Root, "code", "contoso");
        var worktree = Directory.CreateDirectory(Path.Combine(fixture.Root, "worktrees", "quiet-heron")).FullName;
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: x\n");
        var billingInWorktree = Directory.CreateDirectory(Path.Combine(worktree, "services", "billing")).FullName;
        var billing = new ProjectDescriptor { ProjectPath = Path.Combine(repository, "services", "billing"), ParentId = "r", SubPath = "services/billing",
            InheritedRoots = [repository] };
        CollectionAssert.AreEqual(new[] { worktree }, ProjectResourceRoots.WorktreeWriteRoots(billing, billingInWorktree).ToArray());
        billing.WriteScope = ProjectWriteScope.Folder;
        Assert.AreEqual(0, ProjectResourceRoots.WorktreeWriteRoots(billing, billingInWorktree).Count, "`write = folder` keeps it to its folder");

        // A submodule has worktrees of its own repository: their root is the folder of the sub-project.
        var submodule = Directory.CreateDirectory(Path.Combine(fixture.Root, "worktrees", "lib-tree")).FullName;
        File.WriteAllText(Path.Combine(submodule, ".git"), "gitdir: y\n");
        var lib = new ProjectDescriptor { ProjectPath = Path.Combine(repository, "vendor", "lib"), ParentId = "r", SubPath = "vendor/lib", InheritedRoots = [repository] };
        Assert.AreEqual(0, ProjectResourceRoots.WorktreeWriteRoots(lib, submodule).Count, "Never above the checkout of its worktree.");
    }

    [TestMethod]
    public void LongSlugsAndKeys_StayValid_AndTellRepositoriesApart()
    {
        var slug = new string('a', 64);
        var key = new string('k', 48);
        var first = ProjectCatalog.DeclaredLabelId(slug, key);
        var second = ProjectCatalog.DeclaredLabelId(slug[..60] + "bbbb", key);
        Assert.IsTrue(CatalogSlugValidator.IsValid(first), first);
        Assert.AreNotEqual(first, second, "Two repositories that start alike keep labels of their own.");
        Assert.AreEqual("contoso.backend", ProjectCatalog.DeclaredLabelId("contoso", "backend"));
    }

    [TestMethod]
    public async Task ARepositoryOfALongSlug_GivesItsSubProjectsSlugsThatCanBeWritten()
    {
        using var fixture = new Fixture();
        var root = Directory.CreateDirectory(Path.Combine(fixture.Root, "code", new string('r', 70))).FullName;
        Directory.CreateDirectory(Path.Combine(root, "apps", "web"));
        var repository = await fixture.Projects.UpsertFromPathAsync(root);
        Assert.AreEqual(64, repository.Slug.Length);
        await fixture.WriteMapAsync(root, "[projects.web]\npath = \"apps/web\"\n");
        var web = (await fixture.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "web");
        StringAssert.EndsWith(web.Slug, "-web");
        Assert.AreEqual(web.Id, (await fixture.Projects.EnsurePersistedAsync(web)).Id, "Its file can be written.");
    }

    [TestMethod]
    public async Task AMapLargerThanAMapCanBe_IsNotRead()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync("# " + new string('x', ProjectManifest.MaximumBytes + 100) + "\n[projects.web]\npath = \"apps/web\"\n");
        Assert.AreEqual("file.tooLarge", (await fixture.Projects.ReadManifestAsync(repository.ProjectPath)).Problems.Single().Code);
        Assert.IsFalse((await fixture.Projects.LoadAsync()).Any(static project => project.IsSubProject));
    }

    [TestMethod]
    public async Task AMapThatCannotBeRead_ListsNoSubProject_AndTheOthersStay()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync("[projects.a\n");
        var projects = await fixture.Projects.LoadAsync();
        Assert.AreEqual(1, projects.Count);
        var map = (await fixture.Projects.ReadRepositoryMapAsync(repository.Id))!;
        Assert.AreEqual("file.invalid", map.Problems.Single().Code);
    }

    [TestMethod]
    public async Task AnArtifactInstalledInAProject_IsASubProjectOfIt_ThatNoMapDeclares()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map, spaces: ["work"]);
        var installed = Directory.CreateDirectory(Path.Combine(repository.ProjectPath, ".alta", "artifacts")).FullName;
        var report = Directory.CreateDirectory(Path.Combine(installed, "billing")).FullName;
        await File.WriteAllTextAsync(Path.Combine(report, "artifact.json"), "{}");
        // What is no artifact is no project: a folder without a manifest, a file, what an installation left unfinished.
        Directory.CreateDirectory(Path.Combine(installed, "leftover"));
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(installed, ".installing-1a2b3c4d")).FullName, "artifact.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(installed, "Not A Name")).FullName, "artifact.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(installed, ".gitignore"), "*");

        var projects = await fixture.Projects.LoadAsync();
        var artifact = projects.Single(static project => project.Installed);
        Assert.AreEqual((ProjectKind.Artifact, repository.Id, ".alta/artifacts/billing", (string?)null, ProjectWriteScope.Folder),
            (artifact.Kind, artifact.ParentId, artifact.SubPath, artifact.DeclaredKey, artifact.WriteScope));
        Assert.AreEqual(Path.GetFullPath(report), Path.GetFullPath(artifact.ProjectPath));
        // Its name is the one of a sub-project the map declares: they are two projects, with two identifiers.
        Assert.AreEqual(ProjectCatalog.DeriveInstalledArtifactId(repository.Id, "billing"), artifact.Id);
        Assert.AreNotEqual(projects.Single(static project => project.DeclaredKey == "billing").Id, artifact.Id);
        Assert.AreEqual(projects.Count, projects.Select(static project => project.Slug).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        // It is set up as its project is, and a session attached to it writes its folder only, but not its code nor where it came from.
        CollectionAssert.AreEqual(new[] { "work" }, artifact.Spaces);
        CollectionAssert.AreEqual(new[] { repository.ProjectPath }, artifact.InheritedRoots);
        Assert.AreEqual(0, ProjectResourceRoots.WriteRoots(artifact).Count);
        CollectionAssert.AreEqual(new[] { Path.Combine(artifact.ProjectPath, "plugin"), Path.Combine(artifact.ProjectPath, ".source.json") }, ProjectResourceRoots.Protected(artifact).ToArray());
        Assert.AreEqual(0, ProjectResourceRoots.Protected(repository).Count + ProjectResourceRoots.Protected(projects.Single(static project => project.DeclaredKey == "billing")).Count);
        // What is kept from a session is told by where its folder is, whatever the catalog knows: a manifest that is gone changes nothing.
        CollectionAssert.AreEqual(ProjectResourceRoots.Protected(artifact).ToArray(), ProjectResourceRoots.ProtectedIn(artifact.ProjectPath + Path.DirectorySeparatorChar).ToArray());
        Assert.AreEqual(2, ProjectResourceRoots.ProtectedIn(Path.Combine(installed, "leftover")).Count);
        Assert.AreEqual(0, ProjectResourceRoots.ProtectedIn(installed).Count + ProjectResourceRoots.ProtectedIn(Path.Combine(report, "assets")).Count
            + ProjectResourceRoots.ProtectedIn(Path.Combine(repository.ProjectPath, "artifacts", "report")).Count + ProjectResourceRoots.ProtectedIn(null).Count);
        Assert.AreEqual(artifact.Id, (await fixture.Projects.LoadAsync()).Single(static project => project.Installed).Id, "Every load gives the same identifier.");
        // The map does not list it, and nothing of a map shows or hides it.
        Assert.IsFalse((await fixture.Projects.ReadRepositoryMapAsync(repository.Id))!.Entries.Any(entry => entry.Project?.Installed == true));

        // A session attached to it gives it a project file: it is the installed artifact all the same, with its identifier.
        var used = await fixture.Projects.EnsurePersistedAsync(artifact.Copy());
        Assert.IsNotNull(used.SourcePath);
        var kept = (await fixture.Projects.LoadAsync()).Single(static project => project.Installed);
        Assert.AreEqual((artifact.Id, ProjectKind.Artifact, repository.Id, (string?)null, ProjectWriteScope.Folder), (kept.Id, kept.Kind, kept.ParentId, kept.DeclaredKey, kept.WriteScope));
        Assert.AreEqual(2, ProjectResourceRoots.Protected(kept).Count);
        Assert.AreEqual(1, (await fixture.Projects.LoadAsync()).Count(project => string.Equals(project.ProjectPath, artifact.ProjectPath, StringComparison.OrdinalIgnoreCase)));
        // Its manifest gone (the session removed it), the folder a project file names is still the installed artifact:
        // never a project of its own, whose map would be read and which would be trusted as one.
        File.Move(Path.Combine(report, "artifact.json"), Path.Combine(report, "artifact.kept"));
        Directory.CreateDirectory(Path.Combine(report, ".alta"));
        await File.WriteAllTextAsync(Path.Combine(report, ".alta", "projects.toml"), "[projects.inner]\npath = \"assets\"\n");
        Directory.CreateDirectory(Path.Combine(report, "assets"));
        var orphan = (await fixture.Projects.LoadAsync()).Single(project => string.Equals(project.ProjectPath, artifact.ProjectPath, StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual((true, ProjectKind.Artifact, ProjectWriteScope.Folder), (orphan.Installed, orphan.Kind, orphan.WriteScope));
        Assert.IsFalse((await fixture.Projects.LoadAsync()).Any(static project => project.DeclaredKey == "inner"), "It declares nothing.");
        File.Move(Path.Combine(report, "artifact.kept"), Path.Combine(report, "artifact.json"));
        File.Delete(used.SourcePath!);

        // No worktree is made of one: git does not follow its files.
        Assert.AreEqual("not_repository", (await new Worktrees.GitWorktreeService(fixture.Options, new CodeAltaConfigStore(fixture.Options)).CreateAsync(kept)).Status);

        // Another one is found once it is there, and one that is gone is listed no more.
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(installed, "notes")).FullName, "artifact.json"), "{}");
        Directory.Delete(report, recursive: true);
        CollectionAssert.AreEqual(new[] { "notes" }, (await fixture.Projects.LoadAsync()).Where(static project => project.Installed).Select(static project => Path.GetFileName(project.ProjectPath)).ToArray());
    }

    [TestMethod]
    public async Task AnInstalledArtifact_IsHiddenAndShownForTheUser_ByItsIdentifier_AndNothingOfItChanges()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        var folder = Directory.CreateDirectory(Path.Combine(repository.ProjectPath, ".alta", "artifacts", "deck")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "artifact.json"), "{}");
        var artifact = (await fixture.Projects.LoadAsync()).Single(static project => project.Installed);
        Assert.IsFalse(artifact.Archived);
        string[] Files() => [.. Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(static path => Path.GetFileName(path)!).Order(StringComparer.Ordinal)];
        var before = Files();

        // Shown as it came: nothing is written for it.
        Assert.AreEqual(SubProjectShowStatus.Updated, (await fixture.Projects.SetInstalledArtifactShownAsync(repository.Id, artifact.Id, shown: true)).Status);
        Assert.IsNull((await fixture.Projects.LoadAsync()).Single(static project => project.Installed).SourcePath);

        // Hidden: it is still the installed artifact, with its identifier, and every load says it is hidden.
        Assert.AreEqual(SubProjectShowStatus.Updated, (await fixture.Projects.SetInstalledArtifactShownAsync(repository.Id, artifact.Id, shown: false)).Status);
        var hidden = (await fixture.Projects.LoadAsync()).Single(static project => project.Installed);
        Assert.AreEqual((artifact.Id, true, ProjectKind.Artifact, repository.Id, (string?)null), (hidden.Id, hidden.Archived, hidden.Kind, hidden.ParentId, hidden.DeclaredKey));
        Assert.AreEqual(SubProjectShowStatus.Updated, (await fixture.Projects.SetInstalledArtifactShownAsync(repository.Id, artifact.Id, shown: false)).Status);

        // Shown again.
        Assert.AreEqual(SubProjectShowStatus.Updated, (await fixture.Projects.SetInstalledArtifactShownAsync(repository.Id, artifact.Id, shown: true)).Status);
        var shown = (await fixture.Projects.LoadAsync()).Single(static project => project.Installed);
        Assert.AreEqual((artifact.Id, false), (shown.Id, shown.Archived));
        CollectionAssert.AreEqual(before, Files(), "Nothing is written in the artifact.");

        // Only an installed artifact of that project is named this way: not a sub-project of the map, not the project itself.
        var declared = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey is not null);
        Assert.AreEqual(SubProjectShowStatus.NotFound, (await fixture.Projects.SetInstalledArtifactShownAsync(repository.Id, declared.Id, shown: false)).Status);
        Assert.AreEqual(SubProjectShowStatus.NotFound, (await fixture.Projects.SetInstalledArtifactShownAsync(repository.Id, repository.Id, shown: false)).Status);
        Assert.AreEqual(SubProjectShowStatus.NotFound, (await fixture.Projects.SetInstalledArtifactShownAsync(declared.Id, artifact.Id, shown: false)).Status);
        Assert.IsFalse((await fixture.Projects.LoadAsync()).Any(static project => project.Archived));
    }

    [TestMethod]
    public async Task ASubProjectGetsItsFile_OnlyWhenNoOtherWindowGaveItOneMeanwhile()
    {
        using var fixture = new Fixture();
        var repository = await fixture.RepositoryAsync(Map);
        var there = new ProjectCatalog(fixture.Options);
        // Each case: this window listed the sub-project while it had no file, and holds it that way; the other window
        // then hides it and describes it, which writes its file. What this window does next is done from what it holds.
        async Task<(ProjectDescriptor Held, string Path, string Written)> OtherWindowWritesAsync(string key)
        {
            var held = (await fixture.Projects.LoadAsync()).First(project => project.DeclaredKey == key);
            Assert.IsNull(held.SourcePath);
            var theirs = (await there.LoadAsync()).First(project => project.DeclaredKey == key);
            theirs.Archived = true;
            theirs.FileDescription = "Hidden by the other window.";
            await there.SaveAsync(theirs, ProjectOrigins.Window);
            return (held, theirs.SourcePath!, await File.ReadAllTextAsync(theirs.SourcePath!));
        }

        // Giving it its file: not written over the one that is there, and nothing is left beside it.
        var (billing, path, written) = await OtherWindowWritesAsync("billing");
        Assert.IsFalse(await fixture.Projects.TryCreateFileAsync(billing, null));
        Assert.AreEqual(written, await File.ReadAllTextAsync(path));
        Assert.IsNull(billing.SourcePath);
        CollectionAssert.AreEqual(new[] { Path.GetFileName(path) }, Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName).Where(name => name!.Contains("billing", StringComparison.Ordinal)).ToArray());
        // What the window then asks is done to the file that is there: shown again, it keeps what the other window wrote.
        Assert.AreEqual(SubProjectShowStatus.Updated, (await fixture.Projects.SetSubProjectShownAsync(repository.Id, "billing", shown: true)).Status);
        var after = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "billing");
        Assert.AreEqual((false, "Hidden by the other window."), (after.Archived, after.Description));

        // Hiding it from what this window holds: the file of the other window is not written over, and the window is
        // told that the projects changed.
        var (web, webPath, webWritten) = await OtherWindowWritesAsync("web");
        var hidden = await fixture.Projects.SetShownAsync(web, shown: false, CancellationToken.None);
        Assert.AreEqual((SubProjectShowStatus.Conflict, false, (string?)null), (hidden.Status, web.Archived, web.SourcePath));
        Assert.AreEqual(webWritten, await File.ReadAllTextAsync(webPath));

        // An edit of its file (its spaces, its name) from what this window holds: the project is read again from the
        // file that is there, and that is what is edited.
        var (core, corePath, coreWritten) = await OtherWindowWritesAsync("core");
        var editable = await fixture.Projects.GetEditableAsync(core, CancellationToken.None);
        Assert.AreEqual((corePath, true, "Hidden by the other window."), (editable!.SourcePath, editable.Archived, editable.Description));
        Assert.AreEqual(coreWritten, await File.ReadAllTextAsync(corePath));
    }

    [TestMethod]
    public async Task ASubProjectThatIsUsed_AfterAnotherWindowGaveItItsFile_IsThatOne_ShownAgain()
    {
        using var fixture = new Fixture();
        await fixture.RepositoryAsync(Map);
        var changes = new List<(ProjectCatalogChangeKind Kind, string? Origin, string? Description)>();
        fixture.Projects.Changed += change => changes.Add((change.Kind, change.Origin, change.Project.Description));
        // This window listed the sub-project without a file; the other one hides it and describes it, which writes its file.
        var held = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "billing");
        var there = new ProjectCatalog(fixture.Options);
        async Task<string> HiddenThereAsync(string key)
        {
            var theirs = (await there.LoadAsync()).First(project => project.DeclaredKey == key);
            theirs.Archived = true;
            theirs.FileDescription = "Hidden by the other window.";
            await there.SaveAsync(theirs, ProjectOrigins.Window);
            // (Something this CodeAlta does not write, in the part of the file a save writes anew: a rewrite loses it.)
            var written = await File.ReadAllTextAsync(theirs.SourcePath!);
            StringAssert.StartsWith(written, "---\n");
            await File.WriteAllTextAsync(theirs.SourcePath!, "---\nkept_by_somebody_else: yes\n" + written[4..]);
            return theirs.SourcePath!;
        }

        // A session starts in it from what this window holds: the project is the one of the file that is there, shown
        // again by an edit of that one field. What the other window and anybody else kept in the file stays, and
        // whoever follows the catalog is told once, with what asked.
        var path = await HiddenThereAsync("billing");
        var used = await fixture.Projects.UseExistingAsync(held, ProjectOrigins.Window, CancellationToken.None);
        Assert.AreEqual((path, false, "Hidden by the other window."), (used.SourcePath, used.Archived, used.Description));
        var text = await File.ReadAllTextAsync(path);
        StringAssert.Contains(text, "kept_by_somebody_else: yes");
        StringAssert.Contains(text, "Hidden by the other window.");
        // (Told as its file has it now, with what the other window wrote since this one listed it.)
        CollectionAssert.AreEqual(new[] { (ProjectCatalogChangeKind.Saved, (string?)ProjectOrigins.Window, (string?)"Hidden by the other window.") }, changes);
        var read = (await new ProjectCatalog(fixture.Options).LoadAsync()).First(static project => project.DeclaredKey == "billing");
        Assert.AreEqual((false, "Hidden by the other window."), (read.Archived, read.Description));

        // The same through what a session calls, for a project that has its file and was hidden since it was listed.
        var webHeld = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "web");
        var webPath = await HiddenThereAsync("web");
        var web = await fixture.Projects.EnsurePersistedAsync(webHeld, ProjectOrigins.Window);
        Assert.AreEqual((webPath, false), (web.SourcePath, web.Archived));
        StringAssert.Contains(await File.ReadAllTextAsync(webPath), "kept_by_somebody_else: yes");

        // One that has no file gets it when it is used.
        var core = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "core");
        Assert.IsTrue(File.Exists((await fixture.Projects.UseExistingAsync(core, null, CancellationToken.None)).SourcePath));
    }

    [TestMethod]
    public async Task AProjectWhoseFileIsNoLongerItsOwn_IsNotWrittenOverWhatTookItsPlace()
    {
        using var fixture = new Fixture();
        await fixture.RepositoryAsync(Map);
        // The sub-project has its file, and is hidden: this window lists it that way.
        var billing = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "billing");
        billing.Archived = true;
        await fixture.Projects.SaveAsync(billing, ProjectOrigins.Window);
        var held = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "billing");
        Assert.AreEqual((true, true), (held.Archived, held.SourcePath is not null));
        // Since then the file under that name is another project's (somebody removed the one and added the other).
        var theirs = (await File.ReadAllTextAsync(held.SourcePath!)).Replace(held.Id, "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", StringComparison.OrdinalIgnoreCase);
        Assert.IsFalse(theirs.Contains(held.Id, StringComparison.OrdinalIgnoreCase));
        await File.WriteAllTextAsync(held.SourcePath!, theirs);
        var changes = 0;
        fixture.Projects.Changed += _ => changes++;

        // Used from what this window holds: the project is not shown again by writing it over the other one.
        await Assert.ThrowsExactlyAsync<IOException>(async () => await fixture.Projects.UseExistingAsync(held, ProjectOrigins.Window, CancellationToken.None));
        Assert.AreEqual((theirs, 0), (await File.ReadAllTextAsync(held.SourcePath!), changes));
    }

    [TestMethod]
    public async Task ASubProjectWhoseNameInTheCatalogIsTaken_IsNotSaidToHaveItsFile()
    {
        using var fixture = new Fixture();
        await fixture.RepositoryAsync(Map);
        var held = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "billing");
        // Something that is no project has the name its file would have, and keeps it: the catalog lists no project
        // for it, so the name is tried again and again.
        var taken = Path.Combine(fixture.Options.ProjectsRoot, held.Slug + ".md");
        Directory.CreateDirectory(taken);
        await Assert.ThrowsExactlyAsync<IOException>(async () => await fixture.Projects.UseExistingAsync(held, null, CancellationToken.None));
        Assert.IsTrue(Directory.Exists(taken), "Nothing is written over what has the name.");
        Assert.IsNull((await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "billing").SourcePath);
    }

    [TestMethod]
    public async Task OfTwoWindowsThatGiveASubProjectItsFileAtOnce_OneDoes_AndItsFileStays()
    {
        for (var round = 0; round < 12; round++)
        {
            using var fixture = new Fixture();
            await fixture.RepositoryAsync(Map);
            var there = new ProjectCatalog(fixture.Options);
            var here = (await fixture.Projects.LoadAsync()).First(static project => project.DeclaredKey == "billing");
            var theirs = (await there.LoadAsync()).First(static project => project.DeclaredKey == "billing");
            (here.FileDescription, theirs.FileDescription) = ("Written here.", "Written there.");
            using var start = new ManualResetEventSlim();
            var first = Task.Run(async () => { start.Wait(); return await fixture.Projects.TryCreateFileAsync(here, null); });
            var second = Task.Run(async () => { start.Wait(); return await there.TryCreateFileAsync(theirs, null); });
            start.Set();
            var created = await Task.WhenAll(first, second);
            Assert.AreEqual(1, created.Count(static made => made), $"Round {round}: one of the two creates the file.");
            var winner = created[0] ? here : theirs;
            var read = (await new ProjectCatalog(fixture.Options).LoadAsync()).First(static project => project.DeclaredKey == "billing");
            Assert.AreEqual((winner.SourcePath, winner.FileDescription), (read.SourcePath, read.Description), $"Round {round}: the file is the one of the window that created it.");
            Assert.AreEqual(0, Directory.GetFiles(Path.GetDirectoryName(read.SourcePath!)!, "*.tmp").Length, "Nothing is left of the one that did not.");
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "codealta-subprojects-" + Guid.NewGuid().ToString("N"));
        public CatalogOptions Options { get; }
        public ProjectCatalog Projects { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Options = new CatalogOptions { GlobalRoot = Path.Combine(Root, "global") };
            Projects = new ProjectCatalog(Options);
        }

        // The repository contoso, with the folders of the map and the map itself.
        public async Task<ProjectDescriptor> RepositoryAsync(string map, IReadOnlyList<string>? spaces = null)
        {
            var root = Directory.CreateDirectory(Path.Combine(Root, "code", "contoso")).FullName;
            foreach (var folder in new[] { "services/billing/core", "apps/web", "tools/reports" })
                Directory.CreateDirectory(Path.Combine(root, folder));
            var project = await Projects.UpsertFromPathAsync(root);
            if (spaces is not null)
            {
                project.Spaces = [.. spaces];
                await Projects.SaveAsync(project);
            }

            await WriteMapAsync(root, map);
            return project;
        }

        public Task WriteMapAsync(ProjectDescriptor repository, string map) => WriteMapAsync(repository.ProjectPath, map);

        public async Task WriteMapAsync(string root, string map)
        {
            var path = ProjectManifest.PathOf(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, map);
            // A stamp the cache cannot take for the one of the text before.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-10 - Random.Shared.Next(1000))); // not a limit
        }

        public void Dispose() => Directory.Delete(Root, true);
    }
}
