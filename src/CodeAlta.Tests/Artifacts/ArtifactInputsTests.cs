using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>Generic artifact composition: optional and required input slots, multi-slot mounting, upstream drift and disambiguation.</summary>
[TestClass]
public sealed class ArtifactInputsTests
{
    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-artifact-inputs-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task OptionalMultiSlotThemeBinding_IsolatesCss_IgnoresReviewComments_AndUpdatesAtomically()
    {
        var service = CreateService();
        var brandA = Path.Combine(_root, "repo-a", "artifacts", "brand-a");
        var brandB = Path.Combine(_root, "repo-a", "artifacts", "brand-b");
        var pageFolder = Path.Combine(_root, "repo-a", "artifacts", "report");

        await service.CreateAsync(new() { Folder = brandA, Type = "test.theme", Title = "Brand A", Input = Json("""{ "primary": "#112233" }""") }, CancellationToken.None);
        await service.CreateAsync(new() { Folder = brandB, Type = "test.theme", Title = "Brand B", Input = Json("""{ "primary": "#aa4400" }""") }, CancellationToken.None);

        // Create page with both theme (brand-a) and partner (brand-b) bound at creation time.
        var page = await service.CreateAsync(new()
        {
            Folder = pageFolder,
            Type = PageArtifactType.TypeId,
            Title = "Q4 Report",
            Inputs =
            [
                new() { Slot = "theme", ProviderFolder = brandA, ProviderProject = "repo-a", ProviderKey = "brand-a" },
                new() { Slot = "partner", ProviderFolder = brandB, ProviderProject = "repo-a", ProviderKey = "brand-b" },
            ],
        }, CancellationToken.None);

        Assert.AreEqual(2, page.Manifest.Manifest!.Uses!.Count);
        var themeCss = File.ReadAllText(Path.Combine(pageFolder, "inputs", "theme", "tokens.css"));
        var partnerCss = File.ReadAllText(Path.Combine(pageFolder, "inputs", "partner", "tokens.css"));
        Assert.Contains("--ds-color-primary: #112233;", themeCss);
        Assert.Contains("--ds-partner-color-primary: #aa4400;", partnerCss, "Secondary slot must namespace its variables without colliding with primary theme.");

        // Check starter HTML auto-linked both stylesheets.
        var indexHtml = File.ReadAllText(Path.Combine(pageFolder, "index.html"));
        Assert.Contains("inputs/theme/tokens.css", indexHtml);
        Assert.Contains("inputs/partner/tokens.css", indexHtml);

        var check = await service.CheckAsync(pageFolder, null, CancellationToken.None);
        Assert.IsTrue(check.IsValid, string.Join("; ", check.Problems));

        // Build reference service over repo-a.
        var refs = CreateReferenceService(service, [
            (brandA, "repo-a", "brand-a"),
            (brandB, "repo-a", "brand-b"),
            (pageFolder, "repo-a", "report"),
        ]);

        // Adding a review comment on brand-a must NOT trigger upstream drift.
        await service.ChangeReviewAsync(brandA, (comments, now) => ArtifactReview.Open(comments, new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Document }, "rev", "Alice", "user", "Looks great", now), CancellationToken.None);
        var afterCommentStatuses = await refs.GetInputStatusesAsync(pageFolder, Path.Combine(_root, "repo-a"), CancellationToken.None);
        var themeStatus = afterCommentStatuses.Single(static s => s.Slot == "theme").Bindings.Single();
        Assert.AreEqual(ArtifactInputBindingState.Pinned, themeStatus.State);
        Assert.IsFalse(themeStatus.HasUpstreamUpdate);

        // Editing brand-a's color triggers UpstreamChanged without mutating consumer on disk.
        await service.RunOperationAsync(brandA, "set-primary", Json("""{ "primary": "#0055ff" }"""), null, null, CancellationToken.None);
        Assert.Contains("#112233", File.ReadAllText(Path.Combine(pageFolder, "inputs", "theme", "tokens.css")), "Pinned consumer must not auto-mutate on upstream edit.");

        var driftedStatuses = await refs.GetInputStatusesAsync(pageFolder, Path.Combine(_root, "repo-a"), CancellationToken.None);
        var driftedTheme = driftedStatuses.Single(static s => s.Slot == "theme").Bindings.Single();
        Assert.AreEqual(ArtifactInputBindingState.UpstreamChanged, driftedTheme.State);
        Assert.IsTrue(driftedTheme.HasUpstreamUpdate);

        // Reverse-usage query reports page as a dependent of brand-a.
        var dependents = await refs.FindDependentsAsync(service.Open(brandA).Manifest.Manifest!.Id!, CancellationToken.None);
        Assert.AreEqual(1, dependents.Count);
        Assert.AreEqual("theme", dependents[0].Slot);

        // Update pin atomically refreshes inputs/theme/tokens.css while leaving inputs/partner/ untouched.
        var updated = await refs.UpdateInputAsync(pageFolder, "theme", null, page.Revision, Path.Combine(_root, "repo-a"), CancellationToken.None);
        Assert.IsTrue(updated.Preview.HasChanges);
        Assert.Contains("tokens.css", updated.Preview.Changed);
        Assert.Contains("#0055ff", File.ReadAllText(Path.Combine(pageFolder, "inputs", "theme", "tokens.css")));
        Assert.Contains("#aa4400", File.ReadAllText(Path.Combine(pageFolder, "inputs", "partner", "tokens.css")));

        // Detach optional partner slot removes inputs/partner/ cleanly.
        var (afterDetach, detached) = await service.DetachInputAsync(pageFolder, "partner", null, updated.Artifact.Revision, null, CancellationToken.None);
        Assert.AreEqual("partner", detached.Slot);
        Assert.IsFalse(Directory.Exists(Path.Combine(pageFolder, "inputs", "partner")));
        Assert.AreEqual(1, afterDetach.Manifest.Manifest!.Uses!.Count);
    }

    [TestMethod]
    public async Task RequiredInputSlot_NonDesignSystemProtocol_IsEnforcedOnCreateCheckAndDetach()
    {
        var service = CreateService();
        var data1 = Path.Combine(_root, "sales-2025");
        var data2 = Path.Combine(_root, "sales-2026");
        var chart = Path.Combine(_root, "revenue-chart");

        await service.CreateAsync(new() { Folder = data1, Type = "test.dataset", Title = "Sales 2025", Input = Json("""{ "csv": "q,rev\nQ1,100\n" }""") }, CancellationToken.None);
        await service.CreateAsync(new() { Folder = data2, Type = "test.dataset", Title = "Sales 2026", Input = Json("""{ "csv": "q,rev\nQ1,140\n" }""") }, CancellationToken.None);

        // Creating a consumer without its Required = true slot fails with inputRequired and leaves no folder behind.
        var missingEx = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () =>
            await service.CreateAsync(new() { Folder = chart, Type = "test.chart", Title = "Revenue Chart" }, CancellationToken.None));
        Assert.AreEqual("inputRequired", missingEx.Code);
        Assert.IsFalse(Directory.Exists(chart), "Failed creation must not leave an empty folder behind.");

        // Creating with the required data.table/v1 provider succeeds and materializes inputs/dataset/table.csv.
        var created = await service.CreateAsync(new()
        {
            Folder = chart,
            Type = "test.chart",
            Title = "Revenue Chart",
            Inputs = [new() { Slot = "dataset", ProviderFolder = data1, ProviderKey = "sales-2025" }],
        }, CancellationToken.None);
        Assert.IsTrue(File.Exists(Path.Combine(chart, "inputs", "dataset", "table.csv")));
        Assert.IsTrue((await service.CheckAsync(chart, null, CancellationToken.None)).IsValid);

        // Detaching a required slot is refused with inputRequired.
        var detachEx = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () =>
            await service.DetachInputAsync(chart, "dataset", null, created.Revision, null, CancellationToken.None));
        Assert.AreEqual("inputRequired", detachEx.Code);

        // Replacing a required slot via BindInputAsync succeeds.
        var replaced = await service.BindInputAsync(chart, new() { Slot = "dataset", ProviderFolder = data2, ProviderKey = "sales-2026" }, created.Revision, null, CancellationToken.None);
        Assert.Contains("Q1,140", File.ReadAllText(Path.Combine(chart, "inputs", "dataset", "table.csv")));

        // Removing inputs/dataset/ causes CheckAsync to fail with manifest.uses.missingMount.
        Directory.Delete(Path.Combine(chart, "inputs", "dataset"), recursive: true);
        var broken = await service.CheckAsync(chart, null, CancellationToken.None);
        Assert.IsFalse(broken.IsValid);
        Assert.IsTrue(broken.Problems.Any(static p => p.Code == "manifest.uses.missingMount"));
    }

    [TestMethod]
    public async Task SameProjectProvidersRankFirst_AndDuplicateUuidsDisambiguateByHints()
    {
        var service = CreateService();
        var repoA = Path.Combine(_root, "repo-a");
        var repoB = Path.Combine(_root, "repo-b");
        var dsA = Path.Combine(repoA, "artifacts", "ds-a");
        var dsB = Path.Combine(repoB, "artifacts", "ds-b");
        var dsBClone = Path.Combine(repoB, "artifacts", "ds-b-copy");

        var aSnap = await service.CreateAsync(new() { Folder = dsA, Type = "test.theme", Title = "Zebra Local", Input = Json("""{ "primary": "#111111" }""") }, CancellationToken.None);
        var bSnap = await service.CreateAsync(new() { Folder = dsB, Type = "test.theme", Title = "Alpha Remote", Input = Json("""{ "primary": "#222222" }""") }, CancellationToken.None);
        // Copy dsB with the exact same UUID into another folder to test duplicate-UUID disambiguation.
        Directory.CreateDirectory(dsBClone);
        foreach (var file in Directory.GetFiles(dsB)) File.Copy(file, Path.Combine(dsBClone, Path.GetFileName(file)));

        var refs = CreateReferenceService(service, [
            (dsA, "repo-a", "ds-a"),
            (dsB, "repo-b", "ds-b"),
            (dsBClone, "repo-b", "ds-b-copy"),
        ]);

        var providers = await refs.FindProvidersAsync(repoA, ["design.tokens/v1"], CancellationToken.None);
        Assert.AreEqual(3, providers.Count);
        Assert.AreEqual("ds-a", providers[0].Key, "Same-project provider must sort before remote providers alphabetically.");
        Assert.IsTrue(providers[0].SameProject);

        // Resolving duplicate UUID with project+key hint succeeds uniquely; without key hint reports Ambiguous.
        var disambiguated = await refs.ResolveProviderAsync(new ArtifactInputSource { Id = bSnap.Manifest.Manifest!.Id, Name = "Alpha Remote", Project = "repo-b", Key = "ds-b" }, repoA, CancellationToken.None);
        Assert.IsTrue(disambiguated.Resolved);
        Assert.AreEqual(dsB, disambiguated.Provider!.Folder);

        var ambiguous = await refs.ResolveProviderAsync(new ArtifactInputSource { Id = bSnap.Manifest.Manifest!.Id, Name = "Alpha Remote" }, repoA, CancellationToken.None);
        Assert.IsTrue(ambiguous.Ambiguous);
        Assert.AreEqual(2, ambiguous.AmbiguousCandidates.Count);

        // Explicit remote project hint MUST be respected even when a local duplicate UUID copy exists!
        var refsWithLocal = CreateReferenceService(service, [(dsA, "repo-a", "alpha"), (dsB, "repo-b", "alpha-remote")]);
        // Make dsA and dsB share the exact same UUID so local copy exists alongside remote!
        var sharedId = aSnap.Manifest.Manifest!.Id!;
        var bManifest = File.ReadAllText(Path.Combine(dsB, "artifact.json")).Replace(bSnap.Manifest.Manifest!.Id!, sharedId, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(dsB, "artifact.json"), bManifest);
        var explicitRemote = await refsWithLocal.ResolveProviderAsync(new ArtifactInputSource { Id = sharedId, Project = "repo-b", Key = "alpha-remote" }, repoA, CancellationToken.None);
        Assert.IsFalse(explicitRemote.Ambiguous);
        Assert.AreEqual(dsB, explicitRemote.Provider!.Folder, "Explicit remote project/key hint must win over a local duplicate UUID copy.");
    }

    private static ArtifactService CreateService() => new(new ArtifactServiceOptions
    {
        Types = static () =>
        [
            new(PageArtifactType.Contribution, "builtin.artifacts"),
            new(ThemeProviderType.Contribution, "test.plugin"),
            new(DatasetProviderType.Contribution, "test.plugin"),
            new(ChartConsumerType.Contribution, "test.plugin"),
        ],
    });

    private ArtifactReferenceService CreateReferenceService(ArtifactService service, (string Folder, string RepoSlug, string Key)[] items)
        => new(service, _ =>
        {
            var list = new List<ArtifactProviderCandidate>(items.Length);
            foreach (var (folder, slug, key) in items)
            {
                var snap = service.Open(folder);
                var manifest = snap.Manifest.Manifest!;
                list.Add(new(
                    Folder: folder,
                    Id: manifest.Id!,
                    Title: manifest.Card?.Title ?? key,
                    Description: manifest.Card?.Description,
                    Type: manifest.Type!,
                    Key: key,
                    ProjectId: slug,
                    ProjectSlug: slug,
                    ProjectName: slug,
                    ProjectPath: Path.Combine(_root, slug),
                    SameProject: false,
                    OfferedProtocols: snap.Type?.Contribution.OfferedProtocols.Select(static p => p.Protocol).ToArray() ?? []));
            }

            return ValueTask.FromResult<IReadOnlyList<ArtifactProviderCandidate>>(list);
        });

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private sealed class ThemeProviderType : IArtifactType
    {
        public static ArtifactTypeContribution Contribution { get; } = new()
        {
            Id = "test.theme",
            DisplayName = "Test Theme",
            Description = "Offers design.tokens/v1 for composition tests.",
            OfferedProtocols = [new() { Protocol = "design.tokens/v1", DisplayName = "Design Tokens", Description = "Tokens" }],
            Handler = new ThemeProviderType(),
        };

        public IReadOnlyList<ArtifactOperation> Operations { get; } =
        [
            new()
            {
                Name = "set-primary",
                Description = "Changes the primary color.",
                Handler = async (ctx, ct) =>
                {
                    var color = ctx.Input!.Value.GetProperty("primary").GetString()!;
                    await File.WriteAllTextAsync(Path.Combine(ctx.Folder, "primary.txt"), color, ct).ConfigureAwait(false);
                    return new() { Changed = ["primary.txt"] };
                },
            },
        ];

        public async ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
        {
            var color = context.Input?.GetProperty("primary").GetString() ?? "#2d72d2";
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "index.html"), "<h1>Theme</h1>", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "primary.txt"), color, cancellationToken).ConfigureAwait(false);
            return context.Manifest with { Entry = "index.html" };
        }

        public async ValueTask<ArtifactProjectionResult> ProjectAsync(ArtifactProjectContext context, CancellationToken cancellationToken)
        {
            var color = (await File.ReadAllTextAsync(Path.Combine(context.Folder, "primary.txt"), cancellationToken).ConfigureAwait(false)).Trim();
            var prefix = string.Equals(context.Slot, "theme", StringComparison.Ordinal) ? "--ds" : $"--ds-{context.Slot}";
            var css = $":root {{ {prefix}-color-primary: {color}; }}\n";
            return new() { Files = [new("tokens.css", Encoding.UTF8.GetBytes(css))] };
        }
    }

    private sealed class DatasetProviderType : IArtifactType
    {
        public static ArtifactTypeContribution Contribution { get; } = new()
        {
            Id = "test.dataset",
            DisplayName = "Test Dataset",
            Description = "Offers data.table/v1 for required-slot tests.",
            OfferedProtocols = [new() { Protocol = "data.table/v1", DisplayName = "Data Table", Description = "Tabular CSV dataset" }],
            Handler = new DatasetProviderType(),
        };

        public async ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
        {
            var csv = context.Input?.GetProperty("csv").GetString() ?? "a,b\n1,2\n";
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "index.html"), "<h1>Dataset</h1>", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "data.csv"), csv, cancellationToken).ConfigureAwait(false);
            return context.Manifest with { Entry = "index.html" };
        }

        public async ValueTask<ArtifactProjectionResult> ProjectAsync(ArtifactProjectContext context, CancellationToken cancellationToken)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(context.Folder, "data.csv"), cancellationToken).ConfigureAwait(false);
            return new() { Files = [new("table.csv", bytes)] };
        }
    }

    private sealed class ChartConsumerType : IArtifactType
    {
        public static ArtifactTypeContribution Contribution { get; } = new()
        {
            Id = "test.chart",
            DisplayName = "Test Chart",
            Description = "Requires a data.table/v1 dataset input.",
            InputSlots = [new() { Slot = "dataset", DisplayName = "Dataset", AcceptedProtocols = ["data.table/v1"], Required = true, MaxCount = 1 }],
            Handler = new ChartConsumerType(),
        };

        public async ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
        {
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "index.html"), "<h1>Chart</h1>", cancellationToken).ConfigureAwait(false);
            return context.Manifest with { Entry = "index.html" };
        }
    }
}
