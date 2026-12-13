using CodeAlta.Catalog;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodeAltaConfigValidationTests
{
    [TestMethod]
    public void ValidateGlobalConfigContent_ValidConfig_ReturnsValid()
    {
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"
            api_url = "https://api.openai.com/v1"
            """,
            "config.toml");

        Assert.IsTrue(result.IsValid);
        Assert.IsNull(result.Message);
        Assert.IsNull(result.Line);
        Assert.IsNull(result.Column);
    }

    [TestMethod]
    public void InvalidPluginSource_IsLocalToItsEntryUnlessStrict()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var options = new CatalogOptions { GlobalRoot = root.FullName };
            const string text = """
                [plugin_sources."audit.log"]
                git = "https://invalid:secret@example.org/log"
                [plugin_sources.good]
                git = "https://example.org/good"
                [plugins.good]
                required = true
                source = "plugin-owned"
                [plugins.good.policy]
                enabled = false
                """;
            File.WriteAllText(options.ConfigPath, text);
            var normal = new CodeAltaConfigStore(options);
            Assert.IsTrue(CodeAltaConfigStore.ValidateGlobalConfigContent(text).IsValid);
            Assert.IsTrue(normal.ValidateEffectiveGlobalConfig().IsValid);
            var document = normal.LoadGlobal();
            Assert.IsNotNull(document.PluginSources.Single(entry => entry.PackageId == "good").Spec);
            Assert.IsNull(document.PluginSources.Single(entry => entry.PackageId == "audit.log").Spec);
            Assert.IsTrue(document.Plugins!["good"].Required);

            options.Config = new() { Strict = true };
            var strict = new CodeAltaConfigStore(options);
            var result = strict.ValidateEffectiveGlobalConfig();
            Assert.IsFalse(result.IsValid);
            Assert.Contains(options.ConfigPath, result.Message!);
            Assert.Contains("plugin_sources.\"audit.log\"", result.Message!);
            Assert.DoesNotContain("secret", result.Message!);
            Assert.ThrowsExactly<InvalidDataException>(() => strict.LoadGlobal());
            File.WriteAllText(options.ConfigPath, text.Replace("invalid:secret@", "", StringComparison.Ordinal));
            Assert.IsTrue(strict.ValidateEffectiveGlobalConfig().IsValid);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void ValidateGlobalConfigContent_SyntaxError_ReturnsDiagnosticLocation()
    {
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """
            [providers.openai]
            type = "openai-chat"
            api_url = "https://api.openai.com/v1
            """,
            "config.toml");

        Assert.IsFalse(result.IsValid);
        Assert.IsNotNull(result.Message);
        Assert.IsNotNull(result.Line);
        Assert.IsNotNull(result.Column);
    }

    [TestMethod]
    public void ValidateGlobalConfigContent_LegacyConfig_ReturnsMarkerLocation()
    {
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """
            [chat]
            default_provider = "openai"

            [backends.openai]
            provider = "openai"
            """,
            "config.toml");

        Assert.IsFalse(result.IsValid);
        StringAssert.Contains(result.Message, "Legacy CodeAlta config keys");
        Assert.AreEqual(4, result.Line);
        Assert.AreEqual(1, result.Column);
    }

    [TestMethod]
    public void ValidateGlobalConfigContent_LegacyKeyNamedInAString_IsNotALegacyConfig()
    {
        // The prompt of an automation is free text: naming an old key in it does not make the file an old one.
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """"
            [providers.openai]
            type = "openai-chat"
            api_url = "https://api.openai.com/v1"
            display_name = 'is_default = "true"'

            [automations.0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d77]
            name = "Check \"wire_api = x\" lines"
            prompt = '''
            [backends.openai]
            provider = "openai"
            base_uri = "https://example.invalid"
            '''
            notes = """
            provider = "it's quoted"
            """
            """",
            "config.toml");

        Assert.IsTrue(result.IsValid, result.Message);
    }

    [TestMethod]
    public void ValidateGlobalConfigContent_LegacyKeyAfterAString_IsStillReported()
    {
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """"
            [chat]
            note = "it's a # sign, not a comment"
            description = """
            two lines
            """
            wire_api = "responses"
            """",
            "config.toml");

        Assert.IsFalse(result.IsValid);
        StringAssert.Contains(result.Message, "Legacy CodeAlta config keys");
        Assert.AreEqual(6, result.Line);
        Assert.AreEqual(1, result.Column);
    }

    [TestMethod]
    public void ValidateGlobalConfigContent_InvalidProvider_ReturnsInvalidWithoutStartingProviders()
    {
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """
            [providers.custom]
            model = "some-model"
            """,
            "config.toml");

        Assert.IsFalse(result.IsValid);
        StringAssert.Contains(result.Message, "providers.custom type must be one of");
    }

    [TestMethod]
    public void ValidateGlobalConfigContent_ProviderTypeOfAnotherVersion_IsValidAndSaysSo()
    {
        // A type a newer version added, or a mistyped one: the provider is left out, and the file is not refused.
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """
            [providers.custom]
            type = "unknown"

            [providers.other]
            type = "newer"
            """,
            "config.toml");

        Assert.IsTrue(result.IsValid);
        Assert.IsNull(result.Message);
        StringAssert.Contains(result.Warning, "providers.custom");
        StringAssert.Contains(result.Warning, "\"unknown\"");
        StringAssert.Contains(result.Warning, "providers.other");
        Assert.IsNull(CodeAltaConfigStore.ValidateGlobalConfigContent("[providers.codex]\ntype = \"codex\"\n", "config.toml").Warning);
    }
}
