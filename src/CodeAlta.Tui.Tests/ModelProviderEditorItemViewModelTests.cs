using CodeAlta.Catalog;
using CodeAlta.Tui.ViewModels;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ModelProviderEditorItemViewModelTests
{
    [TestMethod]
    public void SetSuccessfulResultAndEnable_EnablesDisabledProviderAndStoresSuccess()
    {
        var item = ModelProviderEditorItemViewModel.FromDocument(new CodeAltaProviderDocument
        {
            ProviderKey = "openai",
            ProviderType = "openai-responses",
            Enabled = false,
        });

        var changed = item.SetSuccessfulResultAndEnable("Connected successfully.");

        Assert.IsTrue(changed);
        Assert.IsTrue(item.Enabled);
        Assert.AreEqual(ModelProviderLastTestState.Success, item.LastTestState);
        Assert.AreEqual("Connected successfully.", item.LastTestMessage);
    }

    [TestMethod]
    public void SetSuccessfulResultAndEnable_PreservesAlreadyEnabledProviderAndStoresSuccess()
    {
        var item = ModelProviderEditorItemViewModel.FromDocument(new CodeAltaProviderDocument
        {
            ProviderKey = "copilot",
            ProviderType = "copilot",
            Enabled = true,
        });

        var changed = item.SetSuccessfulResultAndEnable("Login completed.");

        Assert.IsFalse(changed);
        Assert.IsTrue(item.Enabled);
        Assert.AreEqual(ModelProviderLastTestState.Success, item.LastTestState);
        Assert.AreEqual("Login completed.", item.LastTestMessage);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("default")]
    [DataRow("priority")]
    public void ToDocument_PreservesCodexServiceTier(string? tier)
    {
        var item = ModelProviderEditorItemViewModel.FromDocument(new CodeAltaProviderDocument
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ServiceTier = tier,
        });

        Assert.AreEqual(tier, item.ToDocument().ServiceTier);
    }

    [TestMethod]
    [DataRow(null, "claude-code")]
    [DataRow(false, "claude-code")]
    [DataRow(true, "claude-code")]
    [DataRow(null, "anthropic")]
    [DataRow(false, "anthropic")]
    [DataRow(true, "anthropic")]
    public void ToDocument_KeepsNativeSubagentsOnlyForClaudeCode(bool? nativeSubagents, string providerType)
    {
        var source = new CodeAltaProviderDocument
        {
            ProviderKey = "claude",
            ProviderType = "claude-code",
            Enabled = false,
            NativeSubagents = nativeSubagents,
        };
        var item = ModelProviderEditorItemViewModel.FromDocument(source);
        item.ProviderType = providerType;
        item.UseDefaultDisplayName = false;
        item.DisplayName = "Edited";

        var document = item.ToDocument();
        var expected = providerType == "claude-code" ? nativeSubagents : null;
        Assert.AreEqual(expected, document.NativeSubagents);
        Assert.AreEqual("Edited", document.DisplayName);
        Assert.AreEqual(nativeSubagents, source.NativeSubagents, "Editing a copy leaves the source unchanged.");

        using var temp = TestTempDirectory.Create();
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        store.SaveGlobalProviderDefinitions([document]);
        var reloaded = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();
        Assert.AreEqual(providerType, reloaded.ProviderType);
        Assert.AreEqual(expected, reloaded.NativeSubagents);
    }

    [TestMethod]
    public void ToDocument_KeepsTheRulesThatHideModels_WhichTheEditorDoesNotShow()
    {
        var item = ModelProviderEditorItemViewModel.FromDocument(new CodeAltaProviderDocument
        {
            ProviderKey = "cursor",
            ProviderType = "openai-chat",
            ModelsHide = ["regex:.*"],
            ModelsShow = ["gpt-5.4"],
        });

        var document = item.ToDocument();
        CollectionAssert.AreEqual(new[] { "regex:.*" }, document.ModelsHide);
        CollectionAssert.AreEqual(new[] { "gpt-5.4" }, document.ModelsShow);
    }

    [TestMethod]
    public void ToDocument_KeepsTheIconAndTheColorOfTheProvider_WhichTheEditorDoesNotShow()
    {
        var item = ModelProviderEditorItemViewModel.FromDocument(new CodeAltaProviderDocument
        {
            ProviderKey = "team",
            ProviderType = "openai-chat",
            Icon = "mistral",
            Color = "#FA520F",
        });
        item.UseDefaultModel = false;
        item.Model = "model-b";

        var definition = item.ToDocument();

        Assert.AreEqual(("mistral", "#FA520F", "model-b"), (definition.Icon, definition.Color, definition.Model));
    }

    [TestMethod]
    public void ToDocument_PreservesConfiguredModelSorting()
    {
        var item = ModelProviderEditorItemViewModel.FromDocument(new CodeAltaProviderDocument
        {
            ProviderKey = "openai",
            ProviderType = "openai-responses",
            SortModels = true,
        });

        var definition = item.ToDocument();

        Assert.IsTrue(item.SortModels);
        Assert.AreEqual(true, definition.SortModels);
    }
}
