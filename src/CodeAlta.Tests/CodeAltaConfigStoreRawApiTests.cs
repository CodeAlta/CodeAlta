using CodeAlta.Catalog;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodeAltaConfigStoreRawApiTests
{
    [TestMethod]
    public void LoadDefaultProviderDefinitions_ReturnsTheNormalizedTemplateEntries()
    {
        var definitions = CodeAltaConfigStore.LoadDefaultProviderDefinitions();

        var codex = definitions.Single(static definition => definition.ProviderKey == "codex");
        Assert.AreEqual("codex", codex.ProviderType);
        Assert.IsNull(codex.DisplayName, "A written value equal to the type default is left unset, as in a loaded configuration.");
        Assert.IsFalse(string.IsNullOrWhiteSpace(codex.Model));
        Assert.IsNull(codex.ApiUrl, "Type defaults are not filled in.");
        Assert.AreEqual(false, codex.Enabled);
        var anthropic = definitions.Single(static definition => definition.ProviderKey == "anthropic");
        Assert.AreEqual("Anthropic", anthropic.DisplayName);
        Assert.AreEqual("CODEALTA_ANTHROPIC_API_KEY", anthropic.ApiKeyEnv);
        Assert.AreNotSame(codex, CodeAltaConfigStore.LoadDefaultProviderDefinitions().Single(static definition => definition.ProviderKey == "codex"));
    }

    [TestMethod]
    public void CreateProviderTypeDefaults_CompletesOnlyWhatTheTypeFillsIn()
    {
        var codex = CodeAltaConfigStore.CreateProviderTypeDefaults(" Codex ");
        Assert.AreEqual("codex", codex.ProviderType);
        Assert.AreEqual("Codex", codex.DisplayName);
        Assert.AreEqual("https://api.openai.com/v1", codex.ApiUrl);
        Assert.IsNull(codex.Model);
        Assert.AreEqual(false, codex.Enabled);
        Assert.AreEqual("Copilot", CodeAltaConfigStore.CreateProviderTypeDefaults("copilot").DisplayName);
        Assert.AreEqual("xAI Grok", CodeAltaConfigStore.CreateProviderTypeDefaults("xai").DisplayName);

        foreach (var type in new[] { "openai-chat", "openai-responses", "azure-openai", "anthropic", "google-genai", "vertex-ai", "mistral" })
        {
            var defaults = CodeAltaConfigStore.CreateProviderTypeDefaults(type);
            Assert.AreEqual(type, defaults.ProviderType);
            Assert.IsNull(defaults.DisplayName, type);
            Assert.IsNull(defaults.ApiUrl, type);
            Assert.IsNull(defaults.ApiKeyEnv, type);
        }

        Assert.ThrowsExactly<ArgumentException>(() => CodeAltaConfigStore.CreateProviderTypeDefaults(" "));
        Assert.ThrowsExactly<InvalidOperationException>(() => CodeAltaConfigStore.CreateProviderTypeDefaults("unknown-type"));
    }

    [TestMethod]
    public void TheIconAndTheColorOfAProvider_AreReadAsWritten_AndKeptByASave()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.team]
            type = "openai-chat"
            api_url = "http://127.0.0.1:9999/v1"
            api_key_env = "TEAM_KEY"
            icon = " Mistral "
            color = " #FA520F "

            [providers.plain]
            type = "openai-chat"
            api_url = "http://127.0.0.1:9998/v1"
            api_key_env = "PLAIN_KEY"
            # Not the name of an icon this version draws, and not a color: the file is read all the same.
            icon = "an icon of a later version"
            color = "tomato"
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var definitions = store.LoadGlobalProviderDefinitions(includeDisabled: true);
        var team = definitions.Single(static definition => definition.ProviderKey == "team");
        Assert.AreEqual(("mistral", "#FA520F"), (team.Icon, team.Color));
        var plain = definitions.Single(static definition => definition.ProviderKey == "plain");
        Assert.AreEqual(("an icon of a later version", "tomato"), (plain.Icon, plain.Color));

        // A save of the definitions, as either frontend does after an edit of something else, keeps both.
        team.Model = "model-b";
        store.SaveGlobalProviderDefinitions(definitions);
        var reloaded = store.LoadGlobalProviderDefinitions(includeDisabled: true);
        Assert.AreEqual(("mistral", "#FA520F", "model-b"), (reloaded.Single(static definition => definition.ProviderKey == "team").Icon, reloaded.Single(static definition => definition.ProviderKey == "team").Color, reloaded.Single(static definition => definition.ProviderKey == "team").Model));
        Assert.AreEqual("tomato", reloaded.Single(static definition => definition.ProviderKey == "plain").Color);

        // The shipped providers name none: the frontend finds their icons by their keys.
        Assert.IsTrue(CodeAltaConfigStore.LoadDefaultProviderDefinitions().All(static definition => definition.Icon is null && definition.Color is null));
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_NormalizesProviderFirstProviders()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [chat]
            default_provider = " OpenRouter "

            [providers.OpenRouter]
            display_name = " OpenRouter "
            type = " openai "
            model = " gpt-5 "
            reasoning_effort = " high "
            api_key_env = " OPENROUTER_API_KEY "
            api_url = " https://openrouter.ai/api/v1 "
            network_timeout_seconds = 100
            protocol_trace = true
            models_dev_provider_id = " OpenRouter "
            single_model_id = " gpt-5 "
            models_include_regex = " ^gpt-(5|4o) "
            sort_models = true

            [providers.OpenRouter.extra_body]
            custom_boolean = true
            custom_threshold = 0.75

            [providers.OpenRouter.request]
            remove_headers = [" X-Default ", "Authorization"]
            remove_extra_body = [" inherited_flag "]

            [providers.OpenRouter.request.headers]
            X-Provider-Feature = " enabled "

            [providers.OpenRouter.request.extra_body]
            request_boolean = true

            [providers.OpenRouter.profile]
            supports_developer_role = false
            supports_store = false
            supports_parallel_tool_calls = false
            max_tokens_field_name = " max_tokens "
            reasoning_field_names = [" reasoning_content ", "", "reasoning"]
            reasoning_input_field_name = " reasoning_content "

            [providers.OpenRouter.compaction]
            ratio = 0.95
            summary_output_ratio = 0.10
            post_compaction_target_ratio = 0.08
            summary_share_of_target = 0.35
            file_context_share_of_summary_target = 0.20
            keep_last_user_message = false
            allow_split_turn = false

            [providers.OpenRouter.model_overrides." gpt-5 "]
            display_name = " GPT-5 "
            description = " flagship "
            context_window = 400000
            output_token_limit = 128000

            [providers.OpenRouter.model_request." gpt-5 "]
            remove_headers = [" X-Provider-Feature "]
            remove_extra_body = [" request_boolean "]

            [providers.OpenRouter.model_request." gpt-5 ".headers]
            X-Model-Feature = "enabled"

            [providers.OpenRouter.model_request." gpt-5 ".extra_body]
            model_boolean = true

            [providers.responses]
            display_name = "OpenAI (Responses)"
            type = "responses"
            api_key_env = "CODEALTA_OPENAI_API_KEY"
            api_url = "https://api.openai.com/v1"

            [providers.azure]
            display_name = "Azure OpenAI"
            type = "aoai"
            model = " my-gpt-4o-mini-deployment "
            api_key_env = " AZURE_OPENAI_API_KEY "
            api_url = " https://example.openai.azure.com "
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var providers = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .ToDictionary(static provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase);

        Assert.AreEqual("openrouter", store.GetEffectiveDefaultProvider());

        var openRouter = providers["openrouter"];
        Assert.AreEqual("OpenRouter", openRouter.DisplayName);
        Assert.AreEqual("openai-chat", openRouter.ProviderType);
        Assert.AreEqual("gpt-5", openRouter.Model);
        Assert.AreEqual("high", openRouter.ReasoningEffort);
        Assert.AreEqual("OPENROUTER_API_KEY", openRouter.ApiKeyEnv);
        Assert.AreEqual("https://openrouter.ai/api/v1", openRouter.ApiUrl);
        Assert.AreEqual(100, openRouter.NetworkTimeoutSeconds);
        Assert.IsTrue(openRouter.ProtocolTrace);
        Assert.AreEqual("openrouter", openRouter.ModelsDevProviderId);
        Assert.AreEqual("gpt-5", openRouter.SingleModelId);
        Assert.AreEqual("^gpt-(5|4o)", openRouter.ModelsIncludeRegex);
        Assert.AreEqual(true, openRouter.SortModels);
        Assert.IsNotNull(openRouter.ExtraBody);
        Assert.AreEqual(true, openRouter.ExtraBody!["custom_boolean"]);
        Assert.AreEqual(0.75d, Convert.ToDouble(openRouter.ExtraBody["custom_threshold"]));
        Assert.IsNotNull(openRouter.Request);
        CollectionAssert.AreEqual(
            new[] { "X-Default", "Authorization" },
            openRouter.Request!.RemoveHeaders);
        CollectionAssert.AreEqual(
            new[] { "inherited_flag" },
            openRouter.Request.RemoveExtraBody);
        Assert.AreEqual(" enabled ", openRouter.Request.Headers!["X-Provider-Feature"]);
        Assert.AreEqual(true, openRouter.Request.ExtraBody!["request_boolean"]);
        Assert.IsNotNull(openRouter.Profile);
        Assert.IsFalse(openRouter.Profile!.SupportsDeveloperRole);
        Assert.IsFalse(openRouter.Profile.SupportsStore);
        Assert.IsFalse(openRouter.Profile.SupportsParallelToolCalls);
        Assert.AreEqual("max_tokens", openRouter.Profile.MaxTokensFieldName);
        CollectionAssert.AreEqual(
            new[] { "reasoning_content", "reasoning" },
            openRouter.Profile.ReasoningFieldNames);
        Assert.AreEqual("reasoning_content", openRouter.Profile.ReasoningInputFieldName);
        Assert.IsNotNull(openRouter.Compaction);
        Assert.AreEqual(0.95d, openRouter.Compaction!.Ratio!.Value, 0.0001d);
        Assert.AreEqual(0.10d, openRouter.Compaction.SummaryOutputRatio!.Value, 0.0001d);
        Assert.AreEqual(0.08d, openRouter.Compaction.PostCompactionTargetRatio!.Value, 0.0001d);
        Assert.AreEqual(0.35d, openRouter.Compaction.SummaryShareOfTarget!.Value, 0.0001d);
        Assert.AreEqual(0.20d, openRouter.Compaction.FileContextShareOfSummaryTarget!.Value, 0.0001d);
        Assert.IsFalse(openRouter.Compaction.KeepLastUserMessage!.Value);
        Assert.IsFalse(openRouter.Compaction.AllowSplitTurn!.Value);
        Assert.IsNotNull(openRouter.ModelOverrides);
        Assert.IsTrue(openRouter.ModelOverrides!.TryGetValue("gpt-5", out var modelOverride));
        Assert.IsNotNull(modelOverride);
        Assert.AreEqual("GPT-5", modelOverride.DisplayName);
        Assert.AreEqual("flagship", modelOverride.Description);
        Assert.AreEqual(400000L, modelOverride.ContextWindow);
        Assert.AreEqual(128000L, modelOverride.OutputTokenLimit);
        Assert.IsNotNull(openRouter.ModelRequest);
        Assert.IsTrue(openRouter.ModelRequest!.TryGetValue("gpt-5", out var modelRequest));
        Assert.IsNotNull(modelRequest);
        CollectionAssert.AreEqual(new[] { "X-Provider-Feature" }, modelRequest.RemoveHeaders);
        CollectionAssert.AreEqual(new[] { "request_boolean" }, modelRequest.RemoveExtraBody);
        Assert.AreEqual("enabled", modelRequest.Headers!["X-Model-Feature"]);
        Assert.AreEqual(true, modelRequest.ExtraBody!["model_boolean"]);

        var responses = providers["responses"];
        Assert.AreEqual("openai-responses", responses.ProviderType);
        Assert.AreEqual("OpenAI (Responses)", responses.DisplayName);

        var azure = providers["azure"];
        Assert.AreEqual("azure-openai", azure.ProviderType);
        Assert.AreEqual("Azure OpenAI", azure.DisplayName);
        Assert.AreEqual("my-gpt-4o-mini-deployment", azure.Model);
        Assert.AreEqual("AZURE_OPENAI_API_KEY", azure.ApiKeyEnv);
        Assert.AreEqual("https://example.openai.azure.com", azure.ApiUrl);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_InvalidModelsIncludeRegex_Throws()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.openai]
            type = "openai-chat"
            enabled = false
            api_key_env = "OPENAI_API_KEY"
            models_include_regex = "("
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "models_include_regex");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_ReadsModelsOrder_AndRefusesAnUnknownOne()
    {
        using var temp = TempDirectory.Create();
        var config = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(config, """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"
            models_order = " Name_Version "
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        Assert.AreEqual("name_version", store.LoadGlobalProviderDefinitions(includeDisabled: true).Single(static provider => provider.ProviderKey == "openai").ModelsOrder);

        File.WriteAllText(config, """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"
            models_order = "newest"
            """);
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path }).LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "models_order must be one of: provider, name, name_version");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_ReadsTheRulesOfTheModels_AndRefusesOneThatDoesNotRead()
    {
        using var temp = TempDirectory.Create();
        var config = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(config, """
            [providers.cursor]
            type = "openai-chat"
            api_key_env = "CURSOR_API_KEY"
            models_hide = ["regex:.*", " "]
            models_show = [" exact:gpt-5.4 ", "regex:^claude-"]
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single(static provider => provider.ProviderKey == "cursor");
        CollectionAssert.AreEqual(new[] { "regex:.*" }, provider.ModelsHide);
        CollectionAssert.AreEqual(new[] { "exact:gpt-5.4", "regex:^claude-" }, provider.ModelsShow);

        File.WriteAllText(config, """
            [providers.cursor]
            type = "openai-chat"
            api_key_env = "CURSOR_API_KEY"
            models_hide = ["regex:("]
            """);
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path }).LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "providers.cursor models_hide and models_show must hold valid rules");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_InvalidNetworkTimeout_Throws()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"
            network_timeout_seconds = 0
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "network_timeout_seconds");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_RejectsNetworkTimeoutForUnsupportedProvider()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.anthropic]
            type = "anthropic"
            api_key_env = "ANTHROPIC_API_KEY"
            network_timeout_seconds = 100
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "network_timeout_seconds");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_InvalidCompactionRatio_Throws()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"

            [providers.openai.compaction]
            ratio = 1.5
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_InvalidCompactionSummaryOutputRatio_Throws()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"

            [providers.openai.compaction]
            summary_output_ratio = 0.60
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_UsesUpdatedCompactionDefaults()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var providers = store.LoadGlobalProviderDefinitions();
        var openAi = providers.Single(static provider => string.Equals(provider.ProviderKey, "openai", StringComparison.OrdinalIgnoreCase));
        var compaction = openAi.Compaction;
        Assert.IsNotNull(compaction);
        Assert.AreEqual(0.95d, compaction!.Ratio!.Value, 0.0001d);
        Assert.AreEqual(0.10d, compaction.SummaryOutputRatio!.Value, 0.0001d);
        Assert.AreEqual(0.10d, compaction.PostCompactionTargetRatio!.Value, 0.0001d);
        Assert.AreEqual(0.40d, compaction.SummaryShareOfTarget!.Value, 0.0001d);
        Assert.AreEqual(0.15d, compaction.FileContextShareOfSummaryTarget!.Value, 0.0001d);
        Assert.IsTrue(compaction.KeepLastUserMessage!.Value);
        Assert.IsTrue(compaction.AllowSplitTurn!.Value);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_InvalidPostCompactionTargetRatio_Throws()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"

            [providers.openai.compaction]
            post_compaction_target_ratio = 0
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_InvalidCompactionShare_Throws()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.openai]
            type = "openai-chat"
            api_key_env = "OPENAI_API_KEY"

            [providers.openai.compaction]
            summary_share_of_target = 1.5
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_AnthropicAndVertexHonorDisabledFiltering()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.Anthropic]
            display_name = " Anthropic "
            type = " anthropic "
            api_key_env = " ANTHROPIC_API_KEY "
            single_model_id = " MiniMax-M2.7 "

            [providers.VertexWest]
            enabled = false
            type = " vertex-ai "
            project = " sample-project "
            location = " europe-west4 "
            single_model_id = " gemini-2.5-pro "
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var enabledProviders = store.LoadGlobalProviderDefinitions();
        Assert.IsTrue(enabledProviders.Any(static provider => provider.ProviderKey == "anthropic"));
        Assert.IsFalse(enabledProviders.Any(static provider => provider.ProviderKey == "vertexwest"));

        var allProviders = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .ToDictionary(static provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase);
        Assert.AreEqual("Anthropic", allProviders["anthropic"].DisplayName);
        Assert.AreEqual("ANTHROPIC_API_KEY", allProviders["anthropic"].ApiKeyEnv);
        Assert.AreEqual("MiniMax-M2.7", allProviders["anthropic"].SingleModelId);
        Assert.AreEqual("vertex-ai", allProviders["vertexwest"].ProviderType);
        Assert.AreEqual("sample-project", allProviders["vertexwest"].Project);
        Assert.AreEqual("europe-west4", allProviders["vertexwest"].Location);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_AcceptsMistralProvider()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.Mistral]
            display_name = " Mistral "
            type = " mistral-chat "
            api_key_env = " CODEALTA_MISTRAL_API_KEY "
            model = " mistral-small-latest "
            models_dev_provider_id = " mistral "
            single_model_id = " mistral-small-latest "
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var providers = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .ToDictionary(static provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase);

        var provider = providers["mistral"];
        Assert.AreEqual("mistral", provider.ProviderType);
        Assert.AreEqual("Mistral", provider.DisplayName);
        Assert.AreEqual("CODEALTA_MISTRAL_API_KEY", provider.ApiKeyEnv);
        Assert.AreEqual("mistral-small-latest", provider.Model);
        Assert.AreEqual("mistral", provider.ModelsDevProviderId);
        Assert.AreEqual("mistral-small-latest", provider.SingleModelId);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_AcceptsClaudeCodeProvider()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.Claude]
            type = " Claude_Code "
            model = " sonnet "
            reasoning_effort = "high"
            command = " ~/.local/bin/claude "
            args = ["--add-dir", "/data"]
            permission_mode = " acceptEdits "
            anthropic_api_key = " ignore "
            config_dir = " ~/.claude-business "
            models_include_regex = "sonnet|opus"
            env = { CLAUDE_CODE_OAUTH_TOKEN = "sk-ant-oat01-test", " SPACED " = "a=b" }
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();

        Assert.AreEqual("claude", provider.ProviderKey);
        Assert.AreEqual("claude-code", provider.ProviderType);
        Assert.AreEqual("Claude Code", provider.DisplayName);
        Assert.AreEqual("sonnet", provider.Model);
        Assert.AreEqual("~/.local/bin/claude", provider.Command);
        CollectionAssert.AreEqual(new[] { "--add-dir", "/data" }, provider.Arguments);
        Assert.AreEqual("acceptEdits", provider.PermissionMode);
        Assert.AreEqual("ignore", provider.AnthropicApiKey);
        Assert.AreEqual("~/.claude-business", provider.ConfigDir);
        Assert.AreEqual("sk-ant-oat01-test", provider.Env?["CLAUDE_CODE_OAUTH_TOKEN"]);
        Assert.AreEqual("a=b", provider.Env?["SPACED"], "a name is trimmed, a value kept as written");
        Assert.AreEqual("Claude Code", CodeAltaConfigStore.CreateProviderTypeDefaults("claude-code").DisplayName);

        // The settings of the CLI are written back, and the default display name is not.
        store.SaveGlobalProviderDefinitions([provider]);
        var saved = File.ReadAllText(Path.Combine(temp.Path, "config.toml"));
        StringAssert.Contains(saved, "command = \"~/.local/bin/claude\"");
        StringAssert.Contains(saved, "permission_mode = \"acceptEdits\"");
        StringAssert.Contains(saved, "anthropic_api_key = \"ignore\"");
        StringAssert.Contains(saved, "config_dir = \"~/.claude-business\"");
        StringAssert.Contains(saved, "args = [");
        Assert.IsFalse(saved.Contains("display_name", StringComparison.Ordinal));
        var reloaded = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();
        CollectionAssert.AreEqual(new[] { "--add-dir", "/data" }, reloaded.Arguments);
        Assert.AreEqual("sk-ant-oat01-test", reloaded.Env?["CLAUDE_CODE_OAUTH_TOKEN"], "the variables are written back");
        Assert.AreEqual("a=b", reloaded.Env?["SPACED"]);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_RefusesAVariableOfClaudeCodeThatIsNotAName()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), """
            [providers.claude]
            type = "claude-code"
            env = { "NOT A NAME" = "x" }
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));

        StringAssert.Contains(failure.InnerException?.Message, "'NOT A NAME' is not the name of a variable");
    }

    [TestMethod]
    [DataRow("claude-code")]
    [DataRow("anthropic")]
    public void LoadGlobalProviderDefinitions_IgnoresThePromptSuggestionsOfAnOlderVersion(string type)
    {
        // The setting of the Claude Code provider gave way to [sessions] prompt_suggestions: a file an older version
        // wrote still loads, and a save leaves the line as it is, like any setting this version does not know.
        using var temp = TempDirectory.Create();
        var path = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(
            path,
            $"""
            [providers.claude]
            type = "{type}"
            model = "sonnet"
            prompt_suggestions = true
            {(type == "anthropic" ? "api_key_env = \"CODEALTA_ANTHROPIC_API_KEY\"" : string.Empty)}
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();

        Assert.AreEqual(type, provider.ProviderType);
        Assert.AreEqual("sonnet", provider.Model);
        Assert.IsTrue(store.LoadGlobalPromptSuggestions(), "The setting of a provider is not the one of CodeAlta.");
        provider.Model = "opus";
        store.SaveGlobalProviderDefinitions([provider]);
        var saved = File.ReadAllText(path);
        StringAssert.Contains(saved, "model = \"opus\"");
        StringAssert.Contains(saved, "prompt_suggestions = true");
        Assert.AreEqual("opus", store.LoadGlobalProviderDefinitions(includeDisabled: true).Single().Model);
    }

    [TestMethod]
    [DataRow("api_key = \"secret\"", "api_key")]
    [DataRow("api_key_env = \"ANTHROPIC_API_KEY\"", "api_key_env")]
    [DataRow("api_url = \"https://api.anthropic.com\"", "api_url")]
    [DataRow("permission_mode = \"everything\"", "permission_mode")]
    [DataRow("anthropic_api_key = \"ask\"", "anthropic_api_key")]
    [DataRow("args = [\"\"]", "args")]
    public void LoadGlobalProviderDefinitions_ClaudeCodeRejectsCredentialsAndUnknownModes(string setting, string field)
    {
        // The CLI signs in by itself: CodeAlta holds no credential and names no endpoint for it.
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            $"""
            [providers.claude-code]
            type = "claude-code"
            {setting}
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));

        StringAssert.Contains(failure.InnerException?.Message, field);
    }

    [TestMethod]
    [DataRow("command = \"claude\"", "command")]
    [DataRow("args = [\"--verbose\"]", "args")]
    [DataRow("permission_mode = \"plan\"", "permission_mode")]
    [DataRow("anthropic_api_key = \"use\"", "anthropic_api_key")]
    [DataRow("config_dir = \"~/.claude-work\"", "config_dir")]
    [DataRow("native_subagents = true", "native_subagents")]
    [DataRow("codex_home = \"~/.codex-work\"", "codex_home")]
    [DataRow("codex_cli_provider = \"codex-cli\"", "codex_cli_provider")]
    [DataRow("env = { CLAUDE_CODE_OAUTH_TOKEN = \"x\" }", "env")]
    public void LoadGlobalProviderDefinitions_RejectsCliSettingsForApiProviders(string setting, string field)
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            $"""
            [providers.anthropic]
            type = "anthropic"
            api_key_env = "CODEALTA_ANTHROPIC_API_KEY"
            {setting}
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));

        StringAssert.Contains(failure.InnerException?.Message, $"'{field}'");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_AnthropicReadsRefusalFallback_AndOtherTypesRejectIt()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.anthropic]
            type = "anthropic"
            api_key_env = "CODEALTA_ANTHROPIC_API_KEY"
            refusal_fallback = false

            [providers.anthropic-default]
            type = "anthropic"
            api_key_env = "CODEALTA_ANTHROPIC_API_KEY"
            refusal_fallback = true
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var providers = store.LoadGlobalProviderDefinitions(includeDisabled: true).ToDictionary(static provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase);

        Assert.AreEqual(false, providers["anthropic"].RefusalFallback);
        // On is the absence of the setting.
        Assert.IsNull(providers["anthropic-default"].RefusalFallback);

        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.openai]
            type = "openai-responses"
            api_key_env = "OPENAI_API_KEY"
            refusal_fallback = false
            """);
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path }).LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(failure.InnerException?.Message, "'refusal_fallback'");
    }

    [TestMethod]
    [DataRow("prompt_cache_ttl = \"1h\"", "1h")]
    [DataRow("prompt_cache_ttl = \" 5m \"", null)]
    [DataRow("", null)]
    public void LoadGlobalProviderDefinitions_AnthropicReadsPromptCacheTtl(string setting, string? expected)
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            $"""
            [providers.anthropic]
            type = "anthropic"
            api_key_env = "CODEALTA_ANTHROPIC_API_KEY"
            {setting}
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();

        // Five minutes is the absence of the setting.
        Assert.AreEqual(expected, provider.PromptCacheTtl);
    }

    [TestMethod]
    [DataRow("anthropic", "prompt_cache_ttl = \"30m\"")]
    [DataRow("openai-responses", "prompt_cache_ttl = \"1h\"")]
    public void LoadGlobalProviderDefinitions_RejectsAPromptCacheTtlTheProviderCannotTake(string type, string setting)
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            $"""
            [providers.test]
            type = "{type}"
            api_key_env = "TEST_API_KEY"
            {setting}
            """);

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path }).LoadGlobalProviderDefinitions(includeDisabled: true));

        StringAssert.Contains(failure.InnerException?.Message, "prompt_cache_ttl");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionAppliesDefaults()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex]
            type = "codex"
            model = " gpt-5.3-codex "
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var providers = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .ToDictionary(static provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase);

        var provider = providers["codex"];
        Assert.AreEqual("codex", provider.ProviderType);
        Assert.AreEqual("Codex", provider.DisplayName);
        Assert.AreEqual("gpt-5.3-codex", provider.Model);
        Assert.AreEqual("https://api.openai.com/v1", provider.ApiUrl);
        Assert.AreEqual("codealta_oauth", provider.AuthSource);
        Assert.AreEqual(16, provider.MaxConcurrentRequests);
        // Not set: each model gets its own default verbosity.
        Assert.IsNull(provider.TextVerbosity);
        Assert.IsNull(provider.ServiceTier);
        Assert.IsTrue(provider.IncludeEncryptedReasoning);
        Assert.AreEqual("codex_endpoint_with_static_fallback", provider.ModelDiscovery);
        Assert.AreEqual("http", provider.ResponseTransport);
        Assert.IsFalse(provider.SendResponsesBetaHeader);
        Assert.IsFalse(provider.SendInstallationId);
        Assert.AreEqual("codealta_state", provider.InstallationIdSource);
        Assert.IsFalse(provider.Experimental);
        Assert.IsNull(provider.CodexHome);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexTakesAFolderOfItsOwn()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), """
            [providers.codex-work]
            type = "codex"
            codex_home = " ~/.codex-work "
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single(static provider => provider.ProviderKey == "codex-work");

        Assert.AreEqual("~/.codex-work", provider.CodexHome);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexNormalizesAndValidatesCodexCliProvider()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), """
            [providers.codex-work]
            type = "codex"
            codex_cli_provider = " Codex-CLI-Business "
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single(static provider => provider.ProviderKey == "codex-work");
        Assert.AreEqual("codex-cli-business", provider.CodexCliProvider);

        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), """
            [providers.codex-work]
            type = "codex"
            codex_cli_provider = "bad key!"
            """);
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(failure.InnerException?.Message, "codex_cli_provider");
    }

    [TestMethod]
    [DataRow("https://chatgpt.com/backend-api/codex")]
    [DataRow("https://chatgpt.com/backend-api/codex/")]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionMigratesFormerDefaultEndpoint(string endpoint)
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), $$"""
            [providers.codex]
            type = "codex"
            api_url = "{{endpoint}}"
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single(static provider => provider.ProviderKey == "codex");

        Assert.AreEqual("https://api.openai.com/v1", provider.ApiUrl);
        Assert.AreEqual("http", provider.ResponseTransport);
        StringAssert.Contains(File.ReadAllText(Path.Combine(temp.Path, "config.toml")), endpoint);
    }

    [TestMethod]
    [DataRow("codex_auth_import")]
    [DataRow("codex_auth_file_readonly")]
    [DataRow("external_token_command")]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionRejectsLegacyAuthSources(string authSource)
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), $$"""
            [providers.codex]
            type = "codex"
            auth_source = "{{authSource}}"
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));

        StringAssert.Contains(exception.InnerException?.Message, "Continue with ChatGPT");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionNormalizesExplicitFields()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex]
            enabled = true
            display_name = " Codex Sub "
            type = "codex"
            model = " gpt-5.4 "
            api_url = " http://localhost:5111/backend-api/codex "
            auth_source = " CODEALTA_OAUTH "
            account_id = " acct_123 "
            max_concurrent_requests = 2
            text_verbosity = " HIGH "
            include_encrypted_reasoning = false
            model_discovery = " STATIC "
            response_transport = " HTTP "
            send_responses_beta_header = false
            send_installation_id = true
            installation_id_source = " CODEX_HOME_READONLY "
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .Single(static provider => provider.ProviderKey == "codex");

        Assert.AreEqual("Codex Sub", provider.DisplayName);
        Assert.AreEqual("http://localhost:5111/backend-api/codex", provider.ApiUrl);
        Assert.AreEqual("codealta_oauth", provider.AuthSource);
        Assert.AreEqual("acct_123", provider.AccountId);
        Assert.AreEqual(2, provider.MaxConcurrentRequests);
        Assert.AreEqual("high", provider.TextVerbosity);
        Assert.IsFalse(provider.IncludeEncryptedReasoning);
        Assert.AreEqual("static", provider.ModelDiscovery);
        Assert.AreEqual("http", provider.ResponseTransport);
        Assert.IsFalse(provider.SendResponsesBetaHeader);
        Assert.IsTrue(provider.SendInstallationId);
        Assert.AreEqual("codex_home_readonly", provider.InstallationIdSource);
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("default", null)]
    [DataRow("priority", "priority")]
    [DataRow(" FAST ", "priority")]
    public void CodexSubscriptionServiceTier_NormalizesAndRoundTrips(string? configured, string? expected)
    {
        using var temp = TempDirectory.Create();
        var path = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(path, "[providers.codex]\ntype = \"codex\"\n" +
            (configured is null ? "" : $"service_tier = \"{configured}\"\n"));
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();
        Assert.AreEqual(expected, provider.ServiceTier);

        store.SaveGlobalProviderDefinitions([provider]);

        Assert.AreEqual(expected,
            store.LoadGlobalProviderDefinitions(includeDisabled: true).Single().ServiceTier);
        var saved = File.ReadAllText(path);
        if (expected == "priority")
        {
            StringAssert.Contains(saved, "service_tier = \"priority\"");
        }
        else
        {
            Assert.IsFalse(saved.Contains("service_tier", StringComparison.Ordinal));
        }
        Assert.AreEqual(expected, provider.ServiceTier, "Saving must not mutate the caller's document.");
    }

    [TestMethod]
    [DataRow("codex", null, null)]
    [DataRow("codex", "medium", "medium")]
    [DataRow("codex", " LOW ", "low")]
    [DataRow("openai-responses", null, null)]
    [DataRow("openai-responses", " High ", "high")]
    [DataRow("openai-responses", "medium", "medium")]
    public void TextVerbosity_NormalizesAndRoundTrips(string type, string? configured, string? expected)
    {
        using var temp = TempDirectory.Create();
        var path = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(path, $"[providers.p]\ntype = \"{type}\"\n" +
            (type == "codex" ? "" : "api_key_env = \"OPENAI_API_KEY\"\n") +
            (configured is null ? "" : $"text_verbosity = \"{configured}\"\n"));
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();
        Assert.AreEqual(expected, provider.TextVerbosity);

        store.SaveGlobalProviderDefinitions([provider]);

        // A medium the user chose is kept: unset, the model's own default is sent instead.
        Assert.AreEqual(expected, store.LoadGlobalProviderDefinitions(includeDisabled: true).Single().TextVerbosity);
        Assert.AreEqual(expected is not null, File.ReadAllText(path).Contains("text_verbosity", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("chat", null)]
    [DataRow(" Responses ", "responses")]
    public void LlamaCpp_NeedsNoKey_HasItsDefaults_AndKeepsItsApi(string? configured, string? expected)
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(path, "[providers.llama]\ntype = \"llama.cpp\"\n" + (configured is null ? "" : $"api = \"{configured}\"\n"));
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();
        Assert.AreEqual(("llama-cpp", "llama.cpp", "http://127.0.0.1:9931/v1", expected), (provider.ProviderType, provider.DisplayName, provider.ApiUrl, provider.Api));
        Assert.AreNotEqual(false, provider.Enabled);

        // Saved without a key: a local server needs none.
        store.SaveGlobalProviderDefinitions([provider]);
        Assert.AreEqual(expected, store.LoadGlobalProviderDefinitions(includeDisabled: true).Single().Api);
        Assert.AreEqual(expected is not null, File.ReadAllText(path).Contains("api =", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("mistral", null, null)]
    [DataRow("mistral", "chat", null)]
    [DataRow("mistral", " Responses ", "responses")]
    [DataRow("vibe", "responses", "responses")]
    public void Mistral_KeepsItsApi(string type, string? configured, string? expected)
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "config.toml");
        var key = type == "mistral" ? "api_key_env = \"MISTRAL_KEY\"\n" : "";
        File.WriteAllText(path, $"[providers.m]\ntype = \"{type}\"\n{key}" + (configured is null ? "" : $"api = \"{configured}\"\n"));
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();
        Assert.AreEqual(expected, provider.Api);
        store.SaveGlobalProviderDefinitions([provider]);
        Assert.AreEqual(expected, store.LoadGlobalProviderDefinitions(includeDisabled: true).Single().Api);
        Assert.AreEqual(expected is not null, File.ReadAllText(path).Contains("api =", StringComparison.Ordinal));
    }

    [TestMethod]
    public void MistralVibe_SignsIn_NeedsNoKey_AndHasItsName()
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(path, "[providers.vibe]\ntype = \"mistral-vibe\"\nenabled = true\n");
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();
        Assert.AreEqual(("mistral-vibe", "Mistral Vibe"), (provider.ProviderType, provider.DisplayName));

        // Saved enabled without a key, and without the name it has by default.
        store.SaveGlobalProviderDefinitions([provider]);
        Assert.IsFalse(File.ReadAllText(path).Contains("display_name", StringComparison.Ordinal));
        Assert.AreEqual("Mistral Vibe", store.LoadGlobalProviderDefinitions(includeDisabled: true).Single().DisplayName);
    }

    [TestMethod]
    [DataRow("api_key = \"key\"")]
    [DataRow("api_key_env = \"MISTRAL_KEY\"")]
    public void MistralVibe_RefusesAKey(string setting)
    {
        using var temp = TestTempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), $"[providers.vibe]\ntype = \"mistral-vibe\"\n{setting}\n");

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "api_key");
    }

    [TestMethod]
    [DataRow("openai-chat", "responses")]
    [DataRow("openai-responses", "chat")]
    [DataRow("llama-cpp", "completions")]
    [DataRow("mistral", "completions")]
    [DataRow("google-genai", "responses")]
    public void Api_IsRejectedWhereNotSupported(string type, string value)
    {
        using var temp = TestTempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            $"[providers.p]\ntype = \"{type}\"\napi_key = \"key\"\napi = \"{value}\"\n");

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "api");
    }

    [TestMethod]
    [DataRow("openai-responses", "verbose")]
    [DataRow("openai-chat", "low")]
    [DataRow("anthropic", "low")]
    public void TextVerbosity_IsRejectedWhereNotSupported(string type, string value)
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            $"[providers.p]\ntype = \"{type}\"\ntext_verbosity = \"{value}\"\n");

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "text_verbosity");
    }

    [TestMethod]
    [DataRow("codex", "prioroty")]
    [DataRow("codex", "flex")]
    [DataRow("openai-responses", "priority")]
    [DataRow("openai-chat", "default")]
    [DataRow("copilot", "priority")]
    [DataRow("xai", "priority")]
    [DataRow("anthropic", "priority")]
    public void LoadGlobalProviderDefinitions_RejectsUnsupportedServiceTier(string providerType, string tier)
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), $$"""
            [providers.test]
            type = "{{providerType}}"
            service_tier = "{{tier}}"
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var exception = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(exception.InnerException?.Message, "providers.test");
        StringAssert.Contains(exception.InnerException?.Message, "service_tier");
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("cached", null)]
    [DataRow(" Live ", "live")]
    [DataRow("disabled", "disabled")]
    public void CodexSubscriptionWebSearch_NormalizesAndRoundTrips(string? configured, string? expected)
    {
        using var temp = TempDirectory.Create();
        var path = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(path, "[providers.codex]\ntype = \"codex\"\n" +
            (configured is null ? "" : $"web_search = \"{configured}\"\n"));
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true).Single();
        Assert.AreEqual(expected, provider.WebSearch);

        store.SaveGlobalProviderDefinitions([provider]);

        // The default, cached, is not written.
        var saved = File.ReadAllText(path);
        if (expected is null)
        {
            Assert.IsFalse(saved.Contains("web_search", StringComparison.Ordinal));
        }
        else
        {
            StringAssert.Contains(saved, $"web_search = \"{expected}\"");
        }

        Assert.AreEqual(expected, store.LoadGlobalProviderDefinitions(includeDisabled: true).Single().WebSearch);
    }

    [TestMethod]
    [DataRow("codex", "on")]
    [DataRow("openai-responses", "live")]
    [DataRow("copilot", "cached")]
    [DataRow("xai", "live")]
    public void LoadGlobalProviderDefinitions_RejectsUnsupportedWebSearch(string providerType, string webSearch)
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.toml"), $$"""
            [providers.test]
            type = "{{providerType}}"
            web_search = "{{webSearch}}"
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var exception = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(exception.InnerException?.Message, "providers.test");
        StringAssert.Contains(exception.InnerException?.Message, "web_search");
    }

    [TestMethod]
    public void SaveGlobalProviderDefinitions_CodexSubscriptionPreservesExplicitLegacyBetaOptIn()
    {
        using var temp = TempDirectory.Create();
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        store.SaveGlobalProviderDefinitions(
        [
            new CodeAltaProviderDocument
            {
                ProviderKey = "codex",
                ProviderType = "codex",
                SendResponsesBetaHeader = true,
            },
        ]);

        var content = File.ReadAllText(Path.Combine(temp.Path, "config.toml"));
        StringAssert.Contains(content, "send_responses_beta_header = true");
        Assert.IsTrue(store.LoadGlobalProviderDefinitions(includeDisabled: true).Single().SendResponsesBetaHeader);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionRejectsApiKeyFields()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex]
            type = "codex"
            model = "gpt-5.3-codex"
            api_key_env = "OPENAI_API_KEY"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "uses ChatGPT OAuth");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionRejectsExtraBody()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex]
            type = "codex"
            model = "gpt-5.3-codex"

            [providers.codex.extra_body]
            service_tier = "priority"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "extra_body");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionAllowsMissingModel()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex]
            type = "codex"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var provider = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .Single(static provider => provider.ProviderKey == "codex");

        Assert.IsNull(provider.Model);
        Assert.AreEqual("codex_endpoint_with_static_fallback", provider.ModelDiscovery);
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionRejectsNonHttpsNonLocalEndpoint()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex]
            type = "codex"
            model = "gpt-5.3-codex"
            api_url = "http://example.com/backend-api/codex"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "HTTPS");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionRejectsInvalidEnums()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex]
            type = "codex"
            model = "gpt-5.3-codex"
            text_verbosity = "verbose"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "text_verbosity");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_CodexSubscriptionRejectsInvalidResponseTransport()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex]
            type = "codex"
            model = "gpt-5.3-codex"
            response_transport = "socket"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
        StringAssert.Contains(ex.InnerException?.Message, "response_transport");
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_MigratesDirectProviderAliases()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [providers.codex_subscription]
            type = "openai-codex-subscription"

            [providers.github-copilot-direct]
            type = "github-copilot-direct"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var providers = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .ToDictionary(static provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase);

        Assert.AreEqual("codex", providers["codex"].ProviderType);
        Assert.AreEqual("copilot", providers["copilot"].ProviderType);
    }

    [TestMethod]
    public void EnsureGlobalConfigExists_WritesDisabledBundledProviderTemplate()
    {
        using var temp = TempDirectory.Create();
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        Assert.IsTrue(store.EnsureGlobalConfigExists());
        Assert.IsFalse(store.EnsureGlobalConfigExists());

        var content = File.ReadAllText(Path.Combine(temp.Path, "config.toml"));
        StringAssert.Contains(content, "[providers.alibaba]");
        StringAssert.Contains(content, "api_key_env = \"CODEALTA_ALIBABA_API_KEY\"");
        StringAssert.Contains(content, "[providers.mistral]");
        StringAssert.Contains(content, "type = \"mistral\"");
        StringAssert.Contains(content, "api_key_env = \"CODEALTA_MISTRAL_API_KEY\"");
        StringAssert.Contains(content, "type = \"codex\"");
        StringAssert.Contains(content, "type = \"copilot\"");
        Assert.IsFalse(content.Contains("pc-ai", StringComparison.OrdinalIgnoreCase));

        var providers = store.LoadGlobalProviderDefinitions(includeDisabled: true);
        Assert.IsTrue(providers.Count > 4);
        Assert.IsTrue(providers.All(static provider => provider.Enabled == false));
    }

    [TestMethod]
    public void SaveGlobalProviderDefinitions_PersistsEnabledProviders()
    {
        using var temp = TempDirectory.Create();
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        store.SaveGlobalProviderDefinitions(
        [
            new CodeAltaProviderDocument
            {
                ProviderKey = "codex",
                Enabled = true,
                ProviderType = "codex",
            },
            new CodeAltaProviderDocument
            {
                ProviderKey = "openrouter",
                Enabled = true,
                ProviderType = "openai-chat",
                ApiKeyEnv = "OPENROUTER_API_KEY",
                ApiUrl = "https://openrouter.ai/api/v1",
                NetworkTimeoutSeconds = 100,
                ProtocolTrace = true,
                Compaction = new CodeAltaProviderCompactionDocument
                {
                    PostCompactionTargetRatio = 0.08,
                    SummaryShareOfTarget = 0.35,
                    FileContextShareOfSummaryTarget = 0.20,
                    KeepLastUserMessage = false,
                    AllowSplitTurn = false,
                },
            },
        ]);

        var providers = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .ToDictionary(static provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase);

        Assert.IsTrue(providers["codex"].Enabled);
        Assert.IsTrue(providers["openrouter"].Enabled);
        Assert.AreEqual(100, providers["openrouter"].NetworkTimeoutSeconds);
        Assert.IsTrue(providers["openrouter"].ProtocolTrace);
        Assert.IsNotNull(providers["openrouter"].Compaction);
        var compaction = providers["openrouter"].Compaction!;
        Assert.AreEqual(0.08d, compaction.PostCompactionTargetRatio!.Value, 0.0001d);
        Assert.AreEqual(0.35d, compaction.SummaryShareOfTarget!.Value, 0.0001d);
        Assert.AreEqual(0.20d, compaction.FileContextShareOfSummaryTarget!.Value, 0.0001d);
        Assert.IsFalse(compaction.KeepLastUserMessage!.Value);
        Assert.IsFalse(compaction.AllowSplitTurn!.Value);
    }

    [TestMethod]
    public void SaveGlobalProviderDefinitions_InvalidEnabledProvider_Throws()
    {
        using var temp = TempDirectory.Create();
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });

        Assert.ThrowsExactly<InvalidOperationException>(
            () => store.SaveGlobalProviderDefinitions(
            [
                new CodeAltaProviderDocument
                {
                    ProviderKey = "sample",
                    Enabled = true,
                    ProviderType = "openai-chat",
                },
            ]));
    }

    [TestMethod]
    public void LoadGlobalProviderDefinitions_LegacySchemaIsRejected()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(
            Path.Combine(temp.Path, "config.toml"),
            """
            [backends.codex]
            model = "gpt-5.4"

            [providers.openai]
            provider = "openai"
            wire_api = "chat"
            base_uri = "https://api.openai.com/v1"
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalProviderDefinitions(includeDisabled: true));
    }

    [TestMethod]
    public void SaveGlobalProviderDefinitions_DoesNotEmitEmptyIntermediateSuperTables()
    {
        using var temp = TempDirectory.Create();
        var configPath = Path.Combine(temp.Path, "config.toml");
        File.WriteAllText(
            configPath,
            """
            [providers.neuralwatt]
            display_name = "Neuralwatt"
            type = "openai-chat"
            api_key_env = "NEURALWATT_API_KEY"
            api_url = "https://api.neuralwatt.example/v1"

            [providers.neuralwatt.model_request."kimi-k3.1-pro".extra_body]
            thinking = true
            """);

        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = temp.Path });
        var loaded = store.LoadGlobalProviderDefinitions(includeDisabled: true);
        var updated = loaded
            .Select(provider => string.Equals(provider.ProviderKey, "neuralwatt", StringComparison.OrdinalIgnoreCase)
                ? new CodeAltaProviderDocument
                {
                    ProviderKey = provider.ProviderKey,
                    Enabled = provider.Enabled,
                    DisplayName = "Neuralwatt Updated",
                    ProviderType = provider.ProviderType,
                    ApiKeyEnv = provider.ApiKeyEnv,
                    ApiUrl = provider.ApiUrl,
                    ModelRequest = provider.ModelRequest,
                }
                : provider)
            .ToArray();

        store.SaveGlobalProviderDefinitions(updated);

        var saved = File.ReadAllText(configPath);
        StringAssert.Contains(saved, "[providers.neuralwatt]", saved);
        StringAssert.Contains(saved, "[providers.neuralwatt.model_request.\"kimi-k3.1-pro\".extra_body]", saved);
        StringAssert.Contains(saved, "thinking = true", saved);
        Assert.DoesNotContain("[providers]\r", saved, saved);
        Assert.DoesNotContain("[providers]\n", saved, saved);
        Assert.DoesNotContain("[providers.neuralwatt.model_request]\r", saved, saved);
        Assert.DoesNotContain("[providers.neuralwatt.model_request]\n", saved, saved);
        Assert.DoesNotContain("[providers.neuralwatt.model_request.\"kimi-k3.1-pro\"]\r", saved, saved);
        Assert.DoesNotContain("[providers.neuralwatt.model_request.\"kimi-k3.1-pro\"]\n", saved, saved);

        var reloaded = store.LoadGlobalProviderDefinitions(includeDisabled: true)
            .Single(static provider => string.Equals(provider.ProviderKey, "neuralwatt", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual("Neuralwatt Updated", reloaded.DisplayName);
        Assert.IsNotNull(reloaded.ModelRequest);
        Assert.IsTrue((bool)reloaded.ModelRequest!["kimi-k3.1-pro"].ExtraBody!["thinking"]!);
    }

    private sealed class TempDirectory(string path) : IDisposable
    {
        public string Path { get; } = path;

        public static TempDirectory Create()
        {
            var path = System.IO.Path.Combine(
                AppContext.BaseDirectory,
                "config-store-provider-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
