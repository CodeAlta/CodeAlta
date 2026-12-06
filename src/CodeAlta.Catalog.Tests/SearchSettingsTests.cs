using CodeAlta.Catalog.Search;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class SearchSettingsTests
{
    [TestMethod]
    public void Defaults_IndexOn_SessionsOn_MeaningOff()
    {
        var settings = SearchSettings.Read(null);
        Assert.IsTrue(settings.Enabled);
        Assert.IsTrue(settings.Sessions);
        Assert.IsFalse(settings.Semantic);
        Assert.AreEqual(SearchSettings.DefaultModel, settings.Model);
        Assert.AreEqual(SearchSettings.PromptCatalogAuto, settings.PromptCatalog);
        Assert.IsEmpty(settings.ExcludedProjects);
        Assert.AreEqual(2, settings.Parallelism);
    }

    [TestMethod]
    public void PromptCatalogBudgetUsesTheContextWindowWithinBounds()
    {
        var settings = SearchSettings.Read(null);
        Assert.AreEqual(8000, settings.PromptCatalogBudget(null));
        Assert.AreEqual(8000, settings.PromptCatalogBudget(4096));
        Assert.AreEqual(16000, settings.PromptCatalogBudget(200_000));
        Assert.AreEqual(24000, settings.PromptCatalogBudget(long.MaxValue));
        foreach (var percent in new[] { -1, 0, 100.1, double.NaN, double.PositiveInfinity })
            Assert.AreEqual(settings.PromptCatalogBudgetPercent, SearchSettings.Read(new() { PromptCatalogBudgetPercent = percent }).PromptCatalogBudgetPercent);
    }

    [TestMethod]
    [DataRow("prompt_catalog_budget_percent = 101", 2.0, 8000, 24000)]
    [DataRow("prompt_catalog_budget_percent = 'invalid'\nprompt_catalog_min_chars = 2048", 2.0, 2048, 24000)]
    [DataRow("prompt_catalog_min_chars = -1\nprompt_catalog_budget_percent = 1", 1.0, 8000, 24000)]
    [DataRow("prompt_catalog_max_chars = 5000000000", 2.0, 8000, 24000)]
    [DataRow("prompt_catalog_min_chars = 3000\nprompt_catalog_max_chars = 2999", 2.0, 3000, 24000)]
    [DataRow("prompt_catalog_min_chars = 25000", 2.0, 8000, 24000)]
    public void InvalidBudgetOnDiskDoesNotDiscardSearchPrivacy(string budget, double percent, int min, int max)
    {
        var root = Directory.CreateTempSubdirectory("codealta-search-budget-");
        try
        {
            var options = new CatalogOptions { GlobalRoot = root.FullName };
            var config = "[search]\nenabled = false\nexcluded_projects = ['private']\nexcluded_spaces = ['work']\n" + budget;
            File.WriteAllText(options.ConfigPath, config);
            var settings = new CodeAltaConfigStore(options).LoadGlobalSearchSettings();
            Assert.IsFalse(settings.Enabled);
            Assert.IsTrue(settings.IsExcluded("private", null));
            Assert.IsTrue(settings.IsExcluded(null, "work"));
            Assert.AreEqual((percent, min, max), (settings.PromptCatalogBudgetPercent, settings.PromptCatalogMinChars, settings.PromptCatalogMaxChars));
            Assert.IsFalse(CodeAltaConfigStore.ValidateGlobalConfigContent(config).IsValid, "Explicit validation must still diagnose the override.");
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void Parallelism_IsKeptAsWritten_AndRunsWithinOneAndHalfTheCores()
    {
        Assert.AreEqual(5, SearchSettings.Read(new CodeAltaSearchSettingsDocument { Parallelism = 5 }).Parallelism);
        Assert.AreEqual(5, (SearchSettings.Default with { Parallelism = 5 }).EffectiveParallelism(14));
        Assert.AreEqual(7, (SearchSettings.Default with { Parallelism = 12 }).EffectiveParallelism(14), "half of the cores at most");
        Assert.AreEqual(1, SearchSettings.Default.EffectiveParallelism(1), "one core still embeds");
        Assert.AreEqual(2, SearchSettings.Default.EffectiveParallelism(4));
        Assert.Throws<InvalidDataException>(() => SearchSettings.Read(new CodeAltaSearchSettingsDocument { Parallelism = 0 }));
        Assert.Throws<InvalidDataException>(() => SearchSettings.Read(new CodeAltaSearchSettingsDocument { Parallelism = 65 }));
    }

    [TestMethod]
    public void MeaningIsOffered_UntilItIsRefusedOrTurnedOff_AndAgainAMonthAfterNotNow()
    {
        var today = new DateOnly(2026, 10, 17);
        Assert.IsTrue(SearchSettings.Default.MayOfferMeaning(today));
        Assert.IsFalse((SearchSettings.Default with { Semantic = true }).MayOfferMeaning(today), "not while it is on");
        Assert.IsFalse((SearchSettings.Default with { Enabled = false }).MayOfferMeaning(today), "not without an index");
        Assert.IsFalse((SearchSettings.Default with { MeaningOffer = SearchSettings.MeaningOfferNever }).MayOfferMeaning(today));
        Assert.IsFalse((SearchSettings.Default with { MeaningOffer = SearchSettings.MeaningOfferTurnedOff }).MayOfferMeaning(today));
        Assert.IsFalse((SearchSettings.Default with { MeaningOffer = "later:2026-10-01" }).MayOfferMeaning(today));
        Assert.IsTrue((SearchSettings.Default with { MeaningOffer = "later:2026-09-17" }).MayOfferMeaning(today));
        Assert.AreEqual("later:2026-10-01", SearchSettings.Read(new CodeAltaSearchSettingsDocument { MeaningOffer = " later:2026-10-01 " }).MeaningOffer);
    }

    [TestMethod]
    public void Read_RefusesAnUnknownModeOrModel()
    {
        Assert.Throws<InvalidDataException>(() => SearchSettings.Read(new CodeAltaSearchSettingsDocument { PromptCatalog = "some" }));
        Assert.Throws<InvalidDataException>(() => SearchSettings.Read(new CodeAltaSearchSettingsDocument { Model = "Not A Model" }));
    }

    [TestMethod]
    public void Save_WritesOnlyWhatDiffersFromTheDefaults_AndRoundTrips()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-search-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = root });
            store.SaveGlobalSearchSettings(SearchSettings.Default);
            var config = Path.Combine(root, "config.toml");
            Assert.IsFalse(File.Exists(config) && File.ReadAllText(config).Contains("[search]"), "the defaults are not written");

            File.WriteAllText(config, "[search]\nprompt_catalog_budget_percent = 1.5\nprompt_catalog_min_chars = 2048\nprompt_catalog_max_chars = 10000\n");
            var custom = store.LoadGlobalSearchSettings();
            Assert.AreEqual(6000, custom.PromptCatalogBudget(100_000));
            var changed = custom with { Semantic = true, Model = "granite-97m-multilingual-r2", ExcludedProjects = ["p1", "P1", " p2 "], ExcludedSpaces = ["work"], Parallelism = 3 };
            store.SaveGlobalSearchSettings(changed);
            var text = File.ReadAllText(config);
            StringAssert.Contains(text, "[search]");
            StringAssert.Contains(text, "semantic = true");
            Assert.DoesNotContain("enabled", text, "only what differs is written");

            var read = store.LoadGlobalSearchSettings();
            Assert.IsTrue(read.Semantic);
            Assert.AreEqual("granite-97m-multilingual-r2", read.Model);
            CollectionAssert.AreEqual(new[] { "p1", "p2" }, read.ExcludedProjects.ToArray());
            Assert.IsTrue(read.IsExcluded("P2", null));
            Assert.IsTrue(read.IsExcluded(null, "WORK"));
            Assert.IsFalse(read.IsExcluded("p3", "default"));
            Assert.AreEqual((1.5, 2048, 10000), (read.PromptCatalogBudgetPercent, read.PromptCatalogMinChars, read.PromptCatalogMaxChars));
            Assert.Throws<InvalidDataException>(() => store.SaveGlobalSearchSettings(read with { PromptCatalogMaxChars = 1 }));
            Assert.AreEqual(3, read.Parallelism);
            StringAssert.Contains(text, "parallelism = 3");
            Assert.Throws<InvalidDataException>(() => store.SaveGlobalSearchSettings(SearchSettings.Default with { Parallelism = 0 }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void AProjectFile_CanKeepItsProjectOutOfSearch()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-search-project-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(Path.Combine(project, ".alta"));
        try
        {
            var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.Combine(root, "global") });
            Assert.IsFalse(store.IsProjectExcludedFromSearch(project));
            File.WriteAllText(Path.Combine(project, ".alta", "config.toml"), "[search]\nenabled = false\n");
            Assert.IsTrue(store.IsProjectExcludedFromSearch(project));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void TheIndexIsInTheStateRoot_AndTheModelsInTheSharedCache()
    {
        var options = new CatalogOptions { GlobalRoot = Path.Combine(Path.GetTempPath(), "alta-root") };
        Assert.AreEqual(Path.Combine(options.StateRoot, "data", "search.sqlite3"), options.SearchDatabasePath);
        Assert.AreEqual(Path.Combine(options.GlobalRoot, "cache", "search"), options.SearchCacheRoot);
        Assert.AreEqual(Path.Combine(options.GlobalRoot, "cache", "runtime"), options.RuntimeRoot);
    }
}
