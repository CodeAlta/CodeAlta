using Tomlyn.Model;

namespace CodeAlta.Catalog;

/// <summary>
/// Copies configuration documents exactly as they are, with every table, dictionary and list: the copy shares nothing
/// that can be changed with the original, keeps the comparers of the dictionaries and the order of their keys, and
/// nothing is normalized, dropped or filled in.
/// </summary>
/// <remarks>
/// Each type of the document is copied property by property: a property added to one of them is added here as well.
/// <c>CodeAltaConfigDocumentCopyTests</c> fills every property of every type the document reaches and fails on one that
/// is not copied.
/// </remarks>
internal static class CodeAltaConfigDocumentCopy
{
    /// <summary>Copies a whole document.</summary>
    /// <param name="document">The document.</param>
    /// <returns>A document equal to <paramref name="document"/> that shares nothing with it but immutable values.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    internal static CodeAltaConfigDocument Copy(CodeAltaConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new CodeAltaConfigDocument
        {
            Chat = document.Chat is { } chat ? new CodeAltaChatSettingsDocument { DefaultProvider = chat.DefaultProvider } : null,
            Providers = Copy(document.Providers, Copy),
            // Records: immutable, only the list is new.
            UnsupportedProviders = [.. document.UnsupportedProviders],
            PluginSources = [.. document.PluginSources],
            Skills = document.Skills is { } skills ? new CodeAltaSkillSettingsDocument { Disabled = Copy(skills.Disabled), Folders = Copy(skills.Folders) } : null,
            Plugins = Copy(document.Plugins, static plugin => new CodeAltaPluginSettingsDocument { Enabled = plugin.Enabled, Required = plugin.Required }),
            Worktrees = document.Worktrees is { } worktrees
                ? new CodeAltaWorktreeSettingsDocument { Location = worktrees.Location, Folder = worktrees.Folder }
                : null,
            WorkItems = document.WorkItems is { } workItems
                ? new CodeAltaWorkItemSettingsDocument
                {
                    Propose = workItems.Propose,
                    Notify = workItems.Notify,
                    CompletedTasks = workItems.CompletedTasks,
                    DismissedTasks = workItems.DismissedTasks,
                    ClosedTaskDays = workItems.ClosedTaskDays,
                    CompletedPlans = workItems.CompletedPlans,
                    Start = workItems.Start,
                    PlansFolder = workItems.PlansFolder,
                }
                : null,
            Storage = document.Storage is { } storage
                ? new CodeAltaStorageSettingsDocument
                {
                    ClearScratchpadOnStartup = storage.ClearScratchpadOnStartup,
                    SessionRetention = storage.SessionRetention is { } retention
                        ? new CodeAltaSessionRetentionSettingsDocument { Enabled = retention.Enabled, Amount = retention.Amount, Unit = retention.Unit }
                        : null,
                }
                : null,
            Sessions = document.Sessions is { } sessions ? new CodeAltaSessionSettingsDocument
            {
                Title = sessions.Title, PromptSuggestions = sessions.PromptSuggestions, ClaudeCodeConversations = sessions.ClaudeCodeConversations,
                ArchivePolicies = sessions.ArchivePolicies?.Select(static policy => new CodeAltaSessionArchivePolicyDocument
                {
                    Labels = Copy(policy.Labels), Automations = Copy(policy.Automations), OlderThanDays = policy.OlderThanDays, KeepLast = policy.KeepLast,
                }).ToList(),
            } : null,
            Review = document.Review is { } review ? new CodeAltaReviewSettingsDocument { BeforeCommit = review.BeforeCommit } : null,
            Privacy = document.Privacy is { } privacy ? new CodeAltaPrivacySettingsDocument { Pseudonymize = privacy.Pseudonymize } : null,
            Commits = document.Commits is { } commits ? new CodeAltaCommitSettingsDocument { CoAuthor = commits.CoAuthor, CoAuthorTrailer = commits.CoAuthorTrailer } : null,
            ExternalWriting = document.ExternalWriting is { } external
                ? new CodeAltaExternalWritingSettingsDocument { Attribution = external.Attribution, Instruction = external.Instruction }
                : null,
            Instance = document.Instance is { } instance ? new CodeAltaInstanceSettingsDocument { Id = instance.Id } : null,
            Speech = document.Speech is { } speech
                ? new CodeAltaSpeechSettingsDocument { Enabled = speech.Enabled, Model = speech.Model, Send = speech.Send }
                : null,
            Search = document.Search is { } search
                ? new CodeAltaSearchSettingsDocument
                {
                    Enabled = search.Enabled,
                    Sessions = search.Sessions,
                    Semantic = search.Semantic,
                    Model = search.Model,
                    PromptCatalog = search.PromptCatalog,
                    PromptCatalogBudgetPercent = CopyValue(search.PromptCatalogBudgetPercent),
                    PromptCatalogMinChars = CopyValue(search.PromptCatalogMinChars),
                    PromptCatalogMaxChars = CopyValue(search.PromptCatalogMaxChars),
                    ExcludedProjects = Copy(search.ExcludedProjects),
                    ExcludedSpaces = Copy(search.ExcludedSpaces),
                    MeaningOffer = search.MeaningOffer,
                    Parallelism = search.Parallelism,
                }
                : null,
            Models = document.Models is { } models
                ? new CodeAltaModelSettingsDocument
                {
                    Tiers = models.Tiers is { } tiers
                        ? new CodeAltaModelTiersDocument { Complex = Copy(tiers.Complex), Standard = Copy(tiers.Standard), Quick = Copy(tiers.Quick) }
                        : null,
                    CustomTiers = models.CustomTiers?.Select(static tier => new CodeAltaModelCustomTierDocument
                    {
                        Name = tier.Name, Label = tier.Label, Description = tier.Description, Models = Copy(tier.Models),
                    }).ToList(),
                    Fallback = models.Fallback is { } fallback
                        ? new CodeAltaModelFallbackDocument { Enabled = fallback.Enabled, On = Copy(fallback.On), Resume = fallback.Resume, MaxResumes = fallback.MaxResumes }
                        : null,
                    Adaptive = models.Adaptive is { } adaptive
                        ? new CodeAltaModelAdaptiveDocument
                        {
                            Level = adaptive.Level,
                            Low = CopyLevel(adaptive.Low),
                            Medium = CopyLevel(adaptive.Medium),
                            High = CopyLevel(adaptive.High),
                            Max = CopyLevel(adaptive.Max),
                            Code = adaptive.Code,
                            Escalate = adaptive.Escalate,
                            Recheck = adaptive.Recheck,
                        }
                        : null,
                }
                : null,
            Tools = document.Tools is { } tools ? new CodeAltaToolSettingsDocument { Disabled = Copy(tools.Disabled) } : null,
            CodeMode = document.CodeMode is { } codeMode ? new CodeAltaCodeModeSettingsDocument { Mode = codeMode.Mode } : null,
            Sandbox = document.Sandbox is { } sandbox
                ? new CodeAltaSandboxSettingsDocument
                {
                    AllSessions = sandbox.AllSessions,
                    Profiles = Copy(sandbox.Profiles, static profile => new CodeAltaSandboxProfileDocument
                    {
                        Extends = profile.Extends,
                        Write = Copy(profile.Write),
                        Read = Copy(profile.Read),
                        Deny = Copy(profile.Deny),
                        Network = profile.Network,
                        Hosts = Copy(profile.Hosts),
                        LocalPorts = profile.LocalPorts is null ? null : [.. profile.LocalPorts],
                        Env = Copy(profile.Env),
                        McpServers = Copy(profile.McpServers),
                        Outside = profile.Outside,
                        Fleet = profile.Fleet,
                        Browser = profile.Browser,
                    }),
                }
                : null,
            Logging = document.Logging is { } logging
                ? new CodeAltaLoggingSettingsDocument { Level = logging.Level, Features = Copy(logging.Features, static level => level) }
                : null,
            Network = document.Network is { } network
                ? new CodeAltaNetworkSettingsDocument
                {
                    Proxy = network.Proxy is { } proxy
                        ? new CodeAltaProxySettingsDocument
                        {
                            Mode = proxy.Mode,
                            Url = proxy.Url,
                            NoProxy = Copy(proxy.NoProxy),
                            Authentication = proxy.Authentication,
                            User = proxy.User,
                            PasswordSecret = proxy.PasswordSecret,
                        }
                        : null,
                }
                : null,
            OtherTools = document.OtherTools is { } sources
                ? new OtherToolsDiscoveryDocument
                {
                    Claude = sources.Claude is { } claude ? claude with { } : null,
                    Copilot = sources.Copilot is { } copilot ? copilot with { } : null,
                    Shared = sources.Shared is { } shared ? shared with { } : null,
                }
                : null,
            Instructions = document.Instructions is { } instructions
                ? new CodeAltaInstructionSettingsDocument
                {
                    MaxBytes = instructions.MaxBytes,
                    StripHtmlComments = instructions.StripHtmlComments,
                    EnableImports = instructions.EnableImports,
                    IncludeClaudeUserFile = instructions.IncludeClaudeUserFile,
                    ApprovedExternalImports = Copy(instructions.ApprovedExternalImports, static list => list is null ? [] : [.. list]),
                }
                : null,
            Memory = document.Memory is { } memory
                ? new Memory.CodeAltaMemorySettingsDocument
                {
                    Enabled = memory.Enabled,
                    DefaultSessionMode = memory.DefaultSessionMode,
                    IndexMaxLines = memory.IndexMaxLines,
                    IndexMaxBytes = memory.IndexMaxBytes,
                    AutoRecall = memory.AutoRecall,
                    AutoRecallMaxItems = memory.AutoRecallMaxItems,
                    AutoExtract = memory.AutoExtract,
                    ExtractIdleMinutes = memory.ExtractIdleMinutes,
                    ExtractMinTurns = memory.ExtractMinTurns,
                    AutoConsolidate = memory.AutoConsolidate,
                    ConsolidateMinHours = memory.ConsolidateMinHours,
                    ConsolidateMinSessions = memory.ConsolidateMinSessions,
                    IgnoreExternalContext = memory.IgnoreExternalContext,
                    TrustedMcpServers = Copy(memory.TrustedMcpServers),
                    AllowCrossProviderBackground = memory.AllowCrossProviderBackground,
                    MaxBackgroundRunsPerDay = memory.MaxBackgroundRunsPerDay,
                }
                : null,
            Identity = Copy(document.Identity),
            Env = Copy(document.Env),
            Links = Copy(document.Links),
            Appearance = Copy(document.Appearance),
        };
    }

    /// <summary>Copies one provider definition as it is, unlike <see cref="CodeAltaConfigStore.CloneProviderDefinition"/>, which normalizes some tables.</summary>
    /// <param name="provider">The definition.</param>
    /// <returns>An equal definition that shares nothing that can be changed with <paramref name="provider"/>.</returns>
    internal static CodeAltaProviderDocument Copy(CodeAltaProviderDocument provider) => new()
    {
        ProviderKey = provider.ProviderKey,
        Enabled = provider.Enabled,
        DisplayName = provider.DisplayName,
        Icon = provider.Icon,
        Color = provider.Color,
        ProviderType = provider.ProviderType,
        Model = provider.Model,
        ReasoningEffort = provider.ReasoningEffort,
        ContextSize = provider.ContextSize,
        ApiKey = provider.ApiKey,
        ApiKeyEnv = provider.ApiKeyEnv,
        ApiKeySecret = provider.ApiKeySecret,
        ApiUrl = provider.ApiUrl,
        NetworkTimeoutSeconds = provider.NetworkTimeoutSeconds,
        Command = provider.Command,
        Arguments = Copy(provider.Arguments),
        PermissionMode = provider.PermissionMode,
        Sandbox = provider.Sandbox,
        CodeMode = provider.CodeMode,
        AnthropicApiKey = provider.AnthropicApiKey,
        DisableClaudeMds = provider.DisableClaudeMds,
        UseNativeMemory = provider.UseNativeMemory,
        NativeSubagents = provider.NativeSubagents,
        RefusalFallback = provider.RefusalFallback,
        PromptCacheTtl = provider.PromptCacheTtl,
        ConfigDir = provider.ConfigDir,
        Env = Copy(provider.Env, static value => value),
        CodexHome = provider.CodexHome,
        CodexCliProvider = provider.CodexCliProvider,
        GitHubEnterpriseUrl = provider.GitHubEnterpriseUrl,
        GitHubTokenEnv = provider.GitHubTokenEnv,
        CopilotTokenEnv = provider.CopilotTokenEnv,
        EnableModelPolicies = provider.EnableModelPolicies,
        IncludePreviewModels = provider.IncludePreviewModels,
        ProtocolTrace = provider.ProtocolTrace,
        AuthSource = provider.AuthSource,
        AccountId = provider.AccountId,
        MaxConcurrentRequests = provider.MaxConcurrentRequests,
        TextVerbosity = provider.TextVerbosity,
        Api = provider.Api,
        ServiceTier = provider.ServiceTier,
        WebSearch = provider.WebSearch,
        IncludeEncryptedReasoning = provider.IncludeEncryptedReasoning,
        ModelDiscovery = provider.ModelDiscovery,
        ResponseTransport = provider.ResponseTransport,
        SendResponsesBetaHeader = provider.SendResponsesBetaHeader,
        SendInstallationId = provider.SendInstallationId,
        InstallationIdSource = provider.InstallationIdSource,
        Experimental = provider.Experimental,
        OrganizationId = provider.OrganizationId,
        ProjectId = provider.ProjectId,
        Project = provider.Project,
        Location = provider.Location,
        ModelsDevProviderId = provider.ModelsDevProviderId,
        SingleModelId = provider.SingleModelId,
        Server = provider.Server,
        ModelsIncludeRegex = provider.ModelsIncludeRegex,
        SortModels = provider.SortModels,
        ModelsOrder = provider.ModelsOrder,
        ModelsHide = provider.ModelsHide is null ? null : [.. provider.ModelsHide],
        ModelsShow = provider.ModelsShow is null ? null : [.. provider.ModelsShow],
        ExtraBody = Copy(provider.ExtraBody),
        Request = provider.Request is { } request
            ? new CodeAltaProviderRequestDocument
            {
                Headers = Copy(request.Headers, static value => value),
                RemoveHeaders = Copy(request.RemoveHeaders),
                ExtraBody = Copy(request.ExtraBody),
                RemoveExtraBody = Copy(request.RemoveExtraBody),
            }
            : null,
        Profile = provider.Profile is { } profile
            ? new CodeAltaProviderProfileDocument
            {
                SupportsDeveloperRole = profile.SupportsDeveloperRole,
                SupportsStore = profile.SupportsStore,
                SupportsReasoningEffort = profile.SupportsReasoningEffort,
                SupportsParallelToolCalls = profile.SupportsParallelToolCalls,
                StreamsUsage = profile.StreamsUsage,
                SupportsThoughtSignatures = profile.SupportsThoughtSignatures,
                RequiresToolResultName = profile.RequiresToolResultName,
                RequiresAssistantAfterToolResult = profile.RequiresAssistantAfterToolResult,
                SupportsToolResultImages = profile.SupportsToolResultImages,
                SupportsCacheControl = profile.SupportsCacheControl,
                SupportsToolDeferral = profile.SupportsToolDeferral,
                SupportsStrictTools = profile.SupportsStrictTools,
                ThinkingFormat = profile.ThinkingFormat,
                MaxTokensFieldName = profile.MaxTokensFieldName,
                ReasoningFieldNames = Copy(profile.ReasoningFieldNames),
                ReasoningInputFieldName = profile.ReasoningInputFieldName,
            }
            : null,
        Compaction = provider.Compaction is { } compaction
            ? new CodeAltaProviderCompactionDocument
            {
                Enabled = compaction.Enabled,
                Ratio = compaction.Ratio,
                SummaryOutputRatio = compaction.SummaryOutputRatio,
                PostCompactionTargetRatio = compaction.PostCompactionTargetRatio,
                SummaryShareOfTarget = compaction.SummaryShareOfTarget,
                FileContextShareOfSummaryTarget = compaction.FileContextShareOfSummaryTarget,
                KeepLastUserMessage = compaction.KeepLastUserMessage,
                AllowSplitTurn = compaction.AllowSplitTurn,
            }
            : null,
        ModelOverrides = Copy(provider.ModelOverrides, static modelOverride => new CodeAltaProviderModelOverrideDocument
        {
            DisplayName = modelOverride.DisplayName,
            Description = modelOverride.Description,
            ContextWindow = modelOverride.ContextWindow,
            InputTokenLimit = modelOverride.InputTokenLimit,
            OutputTokenLimit = modelOverride.OutputTokenLimit,
            MaxTokens = modelOverride.MaxTokens,
            SupportsReasoning = modelOverride.SupportsReasoning,
            SupportsToolCall = modelOverride.SupportsToolCall,
            SupportsAttachments = modelOverride.SupportsAttachments,
            SupportsStructuredOutput = modelOverride.SupportsStructuredOutput,
            Sandbox = modelOverride.Sandbox,
            CodeMode = modelOverride.CodeMode,
        }),
        ModelRequest = Copy(provider.ModelRequest, static modelRequest => new CodeAltaProviderModelRequestDocument
        {
            Headers = Copy(modelRequest.Headers, static value => value),
            RemoveHeaders = Copy(modelRequest.RemoveHeaders),
            ExtraBody = Copy(modelRequest.ExtraBody),
            RemoveExtraBody = Copy(modelRequest.RemoveExtraBody),
        }),
    };

    private static List<string>? Copy(List<string>? list) => list is null ? null : [.. list];

    private static CodeAltaModelAdaptiveLevelDocument? CopyLevel(CodeAltaModelAdaptiveLevelDocument? level)
        => level is null ? null : new CodeAltaModelAdaptiveLevelDocument { Model = level.Model, Critics = Copy(level.Critics) };

    // The same comparer and the same order of the keys.
    private static Dictionary<string, TValue>? Copy<TValue>(Dictionary<string, TValue>? dictionary, Func<TValue, TValue> copy)
        where TValue : class
    {
        if (dictionary is null) return null;
        var result = new Dictionary<string, TValue>(dictionary.Count, dictionary.Comparer);
        foreach (var (key, value) in dictionary)
        {
            // A null value, which only a document built by hand holds, stays null.
            result.Add(key, value is null ? value! : copy(value));
        }

        return result;
    }

    private static TomlTable? Copy(TomlTable? table) => table is null ? null : CopyTable(table);

    // A table of TOML values: the tables and the arrays in it are copied, the other values (strings, numbers, booleans,
    // dates) are immutable. The kind of the table, its keys and their order, an empty table and a null value (which the
    // normalization of extra_body leaves for an empty table) stay as they are.
    private static TomlTable CopyTable(TomlTable table)
    {
        var result = new TomlTable(table.Kind == ObjectKind.InlineTable);
        foreach (var (key, value) in table)
        {
            result[key] = CopyValue(value)!;
        }

        return result;
    }

    private static object? CopyValue(object? value) => value switch
    {
        TomlTable table => CopyTable(table),
        TomlTableArray tables => CopyTables(tables),
        TomlArray array => CopyArray(array),
        _ => value,
    };

    private static TomlArray CopyArray(TomlArray array)
    {
        var result = new TomlArray(array.Count);
        foreach (var item in array)
        {
            result.Add(CopyValue(item));
        }

        return result;
    }

    private static TomlTableArray CopyTables(TomlTableArray tables)
    {
        var result = new TomlTableArray();
        foreach (var table in tables)
        {
            result.Add(CopyTable(table));
        }

        return result;
    }
}
