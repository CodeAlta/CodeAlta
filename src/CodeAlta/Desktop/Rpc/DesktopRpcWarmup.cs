using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Pre-warms <see cref="DesktopJsonContext.Default"/> across background threads while the window and host start.
/// Generated <c>Add*Service</c> registrations eagerly initialize <c>JsonTypeInfo&lt;T&gt;</c> metadata for every RPC
/// request and response DTO; partitioning that one-time metadata work across background threads overlaps it with
/// WebView2 and host startup so registering the real services on the UI thread takes a few milliseconds.
/// </summary>
internal static class DesktopRpcWarmup
{
    private static int _started;

    /// <summary>Starts the one-time parallel metadata warmup on the thread pool.</summary>
    internal static Task Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return Task.CompletedTask;
        return WarmCoreAsync();
    }

    // Exposed for tests so concurrent metadata warmup can be verified directly.
    internal static Task WarmCoreAsync()
        => Task.WhenAll(
            Task.Run(WarmPartition0),
            Task.Run(WarmPartition1),
            Task.Run(WarmPartition2),
            Task.Run(WarmPartition3),
            Task.Run(WarmPartition4),
            Task.Run(WarmPartition5),
            Task.Run(WarmPartition6),
            Task.Run(WarmPartition7));

    private static NeoRpcBuilder CreateBuilder() => new();

    private static void WarmPartition0()
    {
        var builder = CreateBuilder();
        builder.AddAgentPromptsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddApplicationLogsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddAppUpdateService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddArtifactsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddAutomationsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddBookmarksService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddBootService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddBrowserService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddCanvasesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddClaudeCliService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
    }

    private static void WarmPartition1()
    {
        var builder = CreateBuilder();
        builder.AddCloudSessionsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddColorSchemesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddComposerStatusService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddConfigurationService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddConversationHeldService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddDesktopShellService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddDiskUsageService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddDocumentationService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddExternalEditorsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
    }

    private static void WarmPartition2()
    {
        var builder = CreateBuilder();
        builder.AddFleetServerService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddGitIssuesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddGlobalConfigService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddIssuesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddLabelsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddLocalSearchService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddMachinesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddManagedPolicyService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddMarkdownLinksService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddMcpAppsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddMemoryService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
    }

    private static void WarmPartition3()
    {
        var builder = CreateBuilder();
        builder.AddMcpHostService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddMcpServersService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddModelCatalogService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddModelServersService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddNetworkService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddPluginsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddPluginUiService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddProjectFilesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddProjectGitService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
    }

    private static void WarmPartition4()
    {
        var builder = CreateBuilder();
        builder.AddPromptImagesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddProviderLoginService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddProviderUsageService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddPseudonymizerService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddPullRequestPromptsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddReleaseNotesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddReminderService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddReviewsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSandboxSettingsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSecretsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
    }

    private static void WarmPartition5()
    {
        var builder = CreateBuilder();
        builder.AddSessionAsksService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSessionDisplayService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSessionNotesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSessionOperationsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSessionPermissionsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSessionPluginEventsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSessionRetentionProtectionService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSessionRuntimeStateService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSessionUsageService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
    }

    private static void WarmPartition6()
    {
        var builder = CreateBuilder();
        builder.AddSessionUserInputService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSettingsFilesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSettingsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddShellCommandsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSideQuestionService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSkillsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSnippetsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddScenesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSpaceIdentityService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSpaceLinksService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSpacesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSpeechService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
    }

    private static void WarmPartition7()
    {
        var builder = CreateBuilder();
        builder.AddStartPromptsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddStorageService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddSubProjectsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddTerminalsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddToolCallsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddWindowsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddWorkflowsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddWorkItemsService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddWorkspaceService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
        builder.AddWorktreesService(static _ => null!, NeoRpcServiceLifetime.ApplicationSingleton);
    }
}
