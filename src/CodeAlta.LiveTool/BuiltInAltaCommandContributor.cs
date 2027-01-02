using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Catalog.Skills;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Plugins;
using CodeAlta.Orchestration.Runtime.SystemPrompts;
using CodeAlta.Plugins;
using XenoAtom.CommandLine;
using IPluginProviderService = CodeAlta.Plugins.Abstractions.IPluginProviderService;

namespace CodeAlta.LiveTool;

internal sealed partial class BuiltInAltaCommandContributor : IAltaCommandContributor
{
    // Agent-originated sends should return after the delegated run is accepted, not after
    // the delegated LLM finishes. The timeout is only a submission-acknowledgement guard.
    private static readonly TimeSpan AgentCallerSubmitAckTimeout = TimeSpan.FromSeconds(5);
    private const string NotificationFollowUpNextStep = "Do not call any tool, shell sleep, reminder, status, tail, events, or polling command to wait for completion; yield control and wait for parent-session notifications.";

    // A script that sends a prompt does not get the answer: models that fanned out this way in scripts ended their turn
    // without the answers, or took more turns to collect them than agent() would have.
    private const string ScriptSendNextStep = "This send does not wait: the session's answer comes to your session as a notification after your turn ends, never to this script. To use the answers in the script, start the sessions with agent(prompt, { tier }) instead, which resolves with each answer.";
    private const string NotificationFollowUpGuidance = "Do not poll or actively wait for this delegated session to complete. CodeAlta will forward the delegated session's final assistant reply to the parent session automatically.";
    private const string AskNextStep = "Do not call another tool or poll. End your turn now with one short sentence saying that you are waiting for the answer; the next user prompt contains the ask response.";
    private const string AskPayloadSchema = "{\"type\":\"object\",\"properties\":{\"questions\":{\"type\":\"array\",\"minItems\":1,\"items\":{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"},\"question\":{\"type\":\"string\"},\"description\":{\"type\":\"string\"},\"choices\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"},\"description\":{\"type\":\"string\"}},\"required\":[\"title\"],\"additionalProperties\":false}},\"freeform\":{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"},\"placeholder\":{\"type\":\"string\"}},\"additionalProperties\":false}},\"required\":[\"title\",\"question\"],\"additionalProperties\":false}}},\"required\":[\"questions\"],\"additionalProperties\":false}";

    private static readonly string[] NotificationFollowUpForbiddenWaitActions =
    [
        "tool call",
        "shell sleep",
        "reminder",
        "session status",
        "session tail",
        "session events",
        "polling",
    ];

    private static readonly AltaCommandPolicy[] Policies =
    [
        Read("version", supportsCatalogOnlyContext: true),
        Mutating("ask"),
        Read("notes get"),
        Mutating("notes set"),
        Mutating("notes clear"),
        Read("note get"),
        Mutating("note set"),
        Mutating("note clear"),
        Read("project list", supportsCatalogOnlyContext: true),
        Read("project show", supportsCatalogOnlyContext: true),
        Read("project resolve", supportsCatalogOnlyContext: true),
        Read("project current", supportsCatalogOnlyContext: true),
        Mutating("project upsert", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("project add", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("project rename", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("project archive", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("project unarchive", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Disruptive("project remove"),
        Read("session current", supportsCatalogOnlyContext: true),
        Read("session list"),
        Read("session info"),
        Read("session status"),
        Read("session result"),
        Read("session report"),
        Read("session children"),
        Read("session model"),
        Read("session choices"),
        Read("session metrics"),
        Read("session tail"),
        Read("session events"),
        Read("session turns"),
        Read("session attachments"),
        Read("session image"),
        Mutating("session create"),
        Mutating("session send"),
        Mutating("session steer"),
        Mutating("session unsteer"),
        Mutating("session queue"),
        Read("session queued"),
        Mutating("session unqueue"),
        Read("session tool"),
        Mutating("session set_agent"),
        Mutating("session set_provider"),
        Mutating("session set_worktree"),
        // It gives the session to another machine; a sandboxed session may not (it is not among the commands its sandbox allows).
        Mutating("session move"),
        Mutating("session title"),
        Mutating("session label"),
        Disruptive("session abort"),
        Mutating("session compact"),
        Mutating("session fork"),
        Disruptive("session rewind"),
        Mutating("session archive"),
        Mutating("session restore"),
        Read("session archive-policy list"),
        Mutating("session archive-policy add"),
        Mutating("session archive-policy remove"),
        Disruptive("session delete"),
        Read("session join"),
        Mutating("session message"),
        Mutating("session request"),
        Read("sandbox list"),
        Read("sandbox show"),
        Read("sandbox status"),
        Mutating("reminder create"),
        Read("reminder list"),
        Mutating("reminder delete"),
        Mutating("job start"),
        Read("job list"),
        Read("job status"),
        Read("job output"),
        Disruptive("job cancel"),
        Mutating("adaptive review"),
        Read("adaptive status"),
        Read("workflow list"),
        Read("workflow show"),
        Read("workflow result"),
        Disruptive("workflow cancel"),
        Mutating("workflow resume"),
        Read("script list"),
        Read("script show"),
        Read("script check"),
        Mutating("script edit"),
        Mutating("script save"),
        Mutating("script run"),
        Disruptive("script delete"),
        Read("skill list", supportsCatalogOnlyContext: true),
        Read("skill show", supportsCatalogOnlyContext: true),
        Mutating("skill activate"),
        Mutating("skills activate"),
        Mutating("skills_activate"),
        Read("tool status", supportsCatalogOnlyContext: true),
        Read("tool list", supportsCatalogOnlyContext: true),
        Read("tool capability list", supportsCatalogOnlyContext: true),
        Read("provider list"),
        // They register the providers again or start their CLIs and agents to test them: what sessions can use changes.
        Mutating("provider refresh"),
        Read("provider model list"),
        Mutating("provider model refresh"),
        Read("model list"),
        Read("model show"),
        Read("model resolve"),
        Read("model tiers"),
        Read("prompt list", supportsCatalogOnlyContext: true),
        Read("prompt show", supportsCatalogOnlyContext: true),
        Mutating("prompt create", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("prompt edit", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("plugin list"),
        Read("plugin status"),
        Read("plugin api", requiresRuntime: false, supportsCatalogOnlyContext: true),
    ];

    // They change nothing but what the window shows.
    private static readonly AltaCommandPolicy DiffShowPolicy = Read("diff show");
    private static readonly AltaCommandPolicy EditorOpenPolicy = Read("editor open");

    public IEnumerable<CommandNode> CreateCommandLineNodes(AltaCommandContributionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        yield return CreateVersionCommand(context.Invocation);
        yield return CreateAskCommand(context.Invocation);
        yield return CreateNotesCommand(context.Invocation, "notes");
        yield return CreateNotesCommand(context.Invocation, "note");
        if (context.Invocation.Services.Get<SessionRuntimeService>() is not null)
        {
            yield return CreateMemoryCommand(context.Invocation);
        }
        yield return CreateProjectCommand(context.Invocation);
        // The spaces that group the projects, in a host that keeps them.
        if (context.Invocation.Services.Get<SpaceCatalog>() is not null)
        {
            yield return CreateSpaceCommand(context.Invocation);
            yield return CreateLabelCommand(context.Invocation);
        }

        yield return CreateSessionCommand(context.Invocation);
        // The names of the secrets of the machine, for the configuration: never a value.
        if (context.Invocation.Services.Get<ProjectCatalog>() is not null)
        {
            yield return CreateSecretCommand(context.Invocation);
        }

        // The vaults of the secrets, in a host with a credential broker.
        if (context.Invocation.Services.Get<CodeAlta.Credentials.CredentialBroker>() is not null)
        {
            yield return CreateCredentialCommand(context.Invocation);
        }

        yield return CreateSandboxCommand(context.Invocation);
        yield return CreateReminderCommand(context.Invocation);
        yield return CreateJobCommand(context.Invocation);
        yield return CreateAdaptiveCommand(context.Invocation);
        // The runs of the scripts of Code Mode, in a host that runs them.
        if (context.Invocation.Services.Get<Orchestration.Runtime.Scripts.CodeModeRunRegistry>() is not null)
        {
            yield return CreateWorkflowCommand(context.Invocation);
        }

        // The library of scripts, in a host that keeps one.
        if (context.Invocation.Services.Get<Orchestration.Runtime.Scripts.CodeModeScriptLibrary>() is not null)
        {
            yield return CreateScriptCommand(context.Invocation);
        }

        yield return CreateSkillCommand(context.Invocation);
        yield return CreateSkillsAliasCommand(context.Invocation);
        yield return CreateSkillsActivateAliasCommand(context.Invocation);
        yield return CreateToolCommand(context.Invocation);
        yield return CreateProviderCommand(context.Invocation);
        yield return CreateModelCommand(context.Invocation);
        yield return CreatePromptCommand(context.Invocation);
        if (context.Invocation.Services.Get<CodeAlta.Catalog.Snippets.SnippetCatalog>() is not null)
        {
            yield return CreateSnippetCommand(context.Invocation);
        }
        yield return CreatePluginCommand(context.Invocation);
        // Only a host with a view for changed files (the desktop window) has the command.
        if (context.Invocation.Services.Get<IAltaChangesView>() is not null)
        {
            yield return CreateDiffCommand(context.Invocation);
        }

        // Likewise for the code editor.
        if (context.Invocation.Services.Get<IAltaEditorView>() is not null)
        {
            yield return CreateEditorCommand(context.Invocation);
        }

        // And for the canvases of plugins.
        if (context.Invocation.Services.Get<IAltaCanvasView>() is not null)
        {
            yield return CreateCanvasCommand(context.Invocation);
            // The landing page is one of them.
            yield return CreateLandingCommand(context.Invocation);
        }

        // The artifacts, in a host that has their service.
        if (context.Invocation.Services.Get<CodeAlta.Artifacts.ArtifactService>() is not null)
        {
            yield return CreateArtifactCommand(context.Invocation);
        }

        // The user guide, in a host that ships it.
        if (context.Invocation.Services.Get<CodeAlta.Catalog.Documentation.ShippedDocumentation>() is not null)
        {
            yield return CreateDocumentationCommand(context.Invocation);
        }

        // The search index, in a host that keeps one (the desktop window).
        if (context.Invocation.Services.Get<CodeAlta.Search.SearchService>() is not null)
        {
            yield return CreateSearchCommand(context.Invocation);
        }

        // And for the terminals.
        if (context.Invocation.Services.Get<IAltaTerminals>() is not null)
        {
            yield return CreateTerminalCommand(context.Invocation);
        }

        // And for the automations.
        if (context.Invocation.Services.Get<IAltaAutomations>() is not null)
        {
            yield return CreateAutomationCommand(context.Invocation);
        }

        // The llama.cpp servers of this computer and of the machines it manages.
        if (context.Invocation.Services.Get<IAltaModelServers>() is not null)
        {
            yield return CreateLlamaCommand(context.Invocation);
        }

        // The fleet: the machines this computer reaches, their sessions, the moves, where the automations run.
        if (context.Invocation.Services.Get<IAltaFleet>() is not null)
        {
            yield return CreateFleetCommand(context.Invocation);
        }

        // The tasks and the plans of projects, in a host that keeps them.
        if (context.Invocation.Services.Get<CodeAlta.Catalog.WorkItems.WorkItemService>() is not null)
        {
            yield return CreateTaskCommand(context.Invocation);
            yield return CreatePlanCommand(context.Invocation);
            yield return CreateTagCommand(context.Invocation);
        }

        // The bookmarks of sessions and of their messages, in a host that keeps them.
        if (context.Invocation.Services.Get<CodeAlta.Catalog.Bookmarks.BookmarkService>() is not null)
        {
            yield return CreateBookmarkCommand(context.Invocation);
        }

        // The reviews of the user, in a host that keeps them.
        if (context.Invocation.Services.Get<CodeAlta.Catalog.Reviews.ReviewService>() is not null)
        {
            yield return CreateReviewCommand(context.Invocation);
        }

        // How the window looks: only a host with a window has the commands.
        if (context.Invocation.Services.Get<IAltaAppearance>() is not null)
        {
            yield return CreateAppearanceCommand(context.Invocation);
        }

        // Session scenes: only CodeAlta Desktop registers IAltaScenes.
        if (context.Invocation.Services.Get<IAltaScenes>() is not null)
        {
            yield return CreateSceneCommand(context.Invocation);
        }

        // The windows, in a host that has several.
        if (context.Invocation.Services.Get<IAltaWindows>() is not null)
        {
            yield return CreateWindowCommand(context.Invocation);
        }

        // The settings as one catalog: only a host with a window has them.
        if (context.Invocation.Services.Get<IAltaSettings>() is not null)
        {
            yield return CreateSettingsCommand(context.Invocation);
        }

        // The release notes of CodeAlta, which the window shows.
        if (context.Invocation.Services.Get<IAltaReleaseNotes>() is not null)
        {
            yield return CreateReleaseNotesCommand(context.Invocation);
        }

        // The environment variables of the application: only a host that can reload them.
        if (context.Invocation.Services.Get<IAltaSystemEnvironment>() is not null)
        {
            yield return CreateEnvironmentCommand(context.Invocation);
        }

        // The issues and the pull requests of projects, from the trackers the plugins of the host know.
        if (context.Invocation.Services.Get<CodeAlta.Plugins.PluginRuntimeManager>() is not null)
        {
            yield return CreateIssueCommand(context.Invocation);
            // Both names are written: one item, or the list of them.
            yield return CreateIssueCommand(context.Invocation, "issues");
        }
    }

    public IEnumerable<AltaCommandPolicy> GetCommandPolicies(AltaCommandContributionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return PoliciesFor(context.Invocation);
    }

    private static IReadOnlyList<AltaCommandPolicy> PoliciesFor(AltaCommandContext context)
    {
        var changes = context.Services.Get<IAltaChangesView>() is not null;
        var editor = context.Services.Get<IAltaEditorView>() is not null;
        var terminals = context.Services.Get<IAltaTerminals>() is not null;
        var automations = context.Services.Get<IAltaAutomations>() is not null;
        var workshop = context.Services.Get<AltaPluginWorkshop>();
        var workItems = context.Services.Get<CodeAlta.Catalog.WorkItems.WorkItemService>() is not null;
        var bookmarks = context.Services.Get<CodeAlta.Catalog.Bookmarks.BookmarkService>() is not null;
        var reviews = context.Services.Get<CodeAlta.Catalog.Reviews.ReviewService>() is not null;
        var issues = context.Services.Get<CodeAlta.Plugins.PluginRuntimeManager>() is not null;
        var appearance = context.Services.Get<IAltaAppearance>() is not null;
        var scenes = context.Services.Get<IAltaScenes>() is not null;
        var spaces = context.Services.Get<SpaceCatalog>() is not null;
        var canvases = context.Services.Get<IAltaCanvasView>() is not null;
        var documentation = context.Services.Get<CodeAlta.Catalog.Documentation.ShippedDocumentation>() is not null;
        var search = context.Services.Get<CodeAlta.Search.SearchService>() is not null;
        var windows = context.Services.Get<IAltaWindows>() is not null;
        var settings = context.Services.Get<IAltaSettings>() is not null;
        var releaseNotes = context.Services.Get<IAltaReleaseNotes>() is not null;
        var fleet = context.Services.Get<IAltaFleet>() is not null;
        var secrets = context.Services.Get<ProjectCatalog>() is not null;
        var llama = context.Services.Get<IAltaModelServers>() is not null;
        var policies = new List<AltaCommandPolicy>(Policies);
        if (context.Services.Get<IPluginProviderService>() is not null) policies.Add(Read("provider usage"));
        if (context.Services.Get<SessionRuntimeService>() is not null) policies.AddRange(MemoryPolicies);
        if (context.Services.Get<CodeAlta.Catalog.Snippets.SnippetCatalog>() is not null) policies.AddRange(SnippetPolicies);
        if (spaces) policies.AddRange(SpacePolicies);
        if (spaces) policies.AddRange(LabelPolicies);
        if (context.Services.Get<CodeAlta.Artifacts.ArtifactService>() is not null) policies.AddRange(ArtifactPolicies);
        if (context.Services.Get<CodeAlta.Artifacts.ArtifactService>() is not null
            && ShowsArtifacts(context.Services)) policies.Add(ArtifactOpenPolicy);
        if (context.Services.Get<CodeAlta.Artifacts.ArtifactService>() is not null
            && context.Services.Get<IAltaArtifactLiveViews>() is not null) policies.AddRange(ArtifactViewPolicies);
        if (releaseNotes) policies.AddRange(ReleaseNotesPolicies);
        if (context.Services.Get<IAltaSystemEnvironment>() is not null) policies.AddRange(EnvironmentPolicies);
        if (spaces && context.Services.Get<IAltaSpaceView>() is not null) policies.Add(SpaceSwitchPolicy);
        if (appearance) policies.AddRange(AppearancePolicies);
        if (scenes) policies.AddRange(ScenePolicies);
        if (workItems) policies.AddRange(WorkItemPolicies);
        if (bookmarks) policies.AddRange(BookmarkPolicies);
        if (reviews) policies.AddRange(ReviewPolicies);
        if (issues) policies.AddRange(IssuePolicies);
        if (OffersPluginGit(context)) policies.AddRange(PluginGitVerbs.Select(static verb => Mutating("plugin " + verb)));
        if (!context.RestrictPlugins && workshop is not null) policies.AddRange(PluginWorkshopPolicies);
        if (!context.RestrictPlugins && workshop?.OpenEditor is not null) policies.Add(PluginOpenPolicy);
        if (changes) policies.Add(DiffShowPolicy);
        if (editor) policies.Add(EditorOpenPolicy);
        if (canvases) policies.AddRange(CanvasPolicies);
        if (canvases) policies.AddRange(LandingPolicies);
        if (documentation) policies.AddRange(DocumentationPolicies);
        if (documentation && context.Services.Get<IAltaDocumentationView>() is not null) policies.Add(DocumentationOpenPolicy);
        if (search) policies.AddRange(SearchPolicies);
        if (terminals) policies.AddRange(TerminalPolicies);
        if (automations) policies.AddRange(AutomationPolicies);
        if (windows) policies.AddRange(WindowPolicies);
        if (settings) policies.AddRange(SettingsPolicies);
        if (fleet) policies.AddRange(FleetPolicies);
        if (fleet) policies.AddRange(FleetAccessPolicies);
        if (fleet) policies.AddRange(FleetAuditPolicies);
        if (fleet) policies.AddRange(FleetPolicyPolicies);
        if (secrets) policies.AddRange(SecretPolicies);
        if (context.Services.Get<CodeAlta.Credentials.CredentialBroker>() is not null) policies.AddRange(CredentialPolicies);
        if (secrets) policies.AddRange(ManifestPolicies);
        if (llama) policies.AddRange(LlamaPolicies);
        return policies;
    }

    private static IReadOnlyList<AltaCommandPolicy> GetEffectivePolicies(AltaCommandContext context)
    {
        if (context.Services.Get<AltaCommandRegistry>() is { } registry)
        {
            return registry.GetPolicies(context);
        }

        if (context.Services.Get<IAltaPluginCatalog>() is not null)
        {
            return PoliciesFor(context).Concat(new PluginAltaCommandContributor().GetCommandPolicies(new AltaCommandContributionContext { Invocation = context }))
                .OrderBy(static policy => policy.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        return PoliciesFor(context);
    }

    private static AltaCommandPolicy Read(string path, bool requiresRuntime = true, bool supportsCatalogOnlyContext = false)
        => new()
        {
            Path = path,
            RequiresInProcessRuntime = requiresRuntime,
            SupportsCatalogOnlyContext = supportsCatalogOnlyContext,
        };

    private static AltaCommandPolicy Mutating(string path, bool requiresRuntime = true, bool supportsCatalogOnlyContext = false)
        => new()
        {
            Path = path,
            RequiresInProcessRuntime = requiresRuntime,
            SupportsCatalogOnlyContext = supportsCatalogOnlyContext,
            IsMutating = true,
        };

    private static AltaCommandPolicy Disruptive(string path)
        => new()
        {
            Path = path,
            RequiresInProcessRuntime = true,
            IsMutating = true,
            IsDisruptive = true,
        };

    private static Command CreateVersionCommand(AltaCommandContext context)
    {
        var command = Leaf("version", "Print the version of the CodeAlta application as JSONL.");
        command.Add((_, _) =>
        {
            // The application that runs, not this library, whose version is not the one of a release.
            var application = AltaApplicationVersion.Read();
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.version",
                version = 1,
                correlationId = context.CorrelationId,
                product = "CodeAlta",
                application = application.Application,
                informationalVersion = application.InformationalVersion,
                packageVersion = application.PackageVersion,
            });
            return ValueTask.FromResult(AltaExitCodes.Success);
        });
        return command;
    }

    private static Command CreateAskCommand(AltaCommandContext context)
    {
        var useStdin = false;
        string? sessionId = null;
        var command = Leaf("ask", "Queue structured user questions for this session and return immediately with yield guidance.");
        command.Add("stdin", "Read the ask JSON payload from stdin. Required.", value => useStdin = value is not null);
        command.Add("session=", "Target session id. Defaults to the calling agent session; required outside an agent session.", value => sessionId = value);
        command.Add(async (_, _) => await HandleAskAsync(context, sessionId, useStdin).ConfigureAwait(false));
        AddHelpText(
            command,
            "Payload JSON Schema:",
            EscapeHelpText(AskPayloadSchema),
            "Example:",
            "  `alta ask --stdin`",
            EscapeHelpText("  stdin: {\"questions\":[{\"title\":\"Plan\",\"question\":\"Does this plan look correct?\",\"choices\":[{\"title\":\"Approve\"},{\"title\":\"Revise\"}],\"freeform\":{\"title\":\"Notes\",\"placeholder\":\"Optional notes...\"}}]}"),
            "LLM guidance: after a successful `alta.ask.queued` result, end your turn with one short sentence saying that you are waiting for the answer. Do not poll; the next user prompt contains the ask response.",
            "`alta ask` only asks questions. To have the user review a file (a plan, a document) or the changes, with or without questions, use `alta review request` (`alta review --help`).");
        return command;
    }

    private static Command CreateProjectCommand(AltaCommandContext context)
    {
        var group = Group("project", "Inspect and manage project catalog entries.");
        group.Add(CreateProjectListCommand(context));
        group.Add(CreateProjectShowCommand(context));
        group.Add(CreateProjectResolveCommand(context));
        group.Add(CreateProjectCurrentCommand(context));
        group.Add(CreateProjectUpsertCommand(context));
        group.Add(CreateProjectAddCommand(context));
        group.Add(CreateProjectRenameCommand(context));
        group.Add(CreateProjectArchiveCommand(context, archive: true));
        group.Add(CreateProjectArchiveCommand(context, archive: false));
        group.Add(CreateProjectRemoveCommand(context));
        if (context.Services.Get<ProjectCatalog>() is not null) group.Add(CreateProjectManifestCommand(context));
        AddHelpText(
            group,
            "A project is a folder CodeAlta knows. Projects are grouped in spaces (`alta space --help`): `spaces` names the spaces of a project besides the default one, which holds every project.",
            "A repository can declare folders of it as sub-projects, each a project of its own, in its project map (`alta project manifest --help`): `alta project list --parent <repository>` lists them.",
            "Examples: `alta project current`; `alta project list`; `alta project list --all`; `alta project show CodeAlta`; `alta project resolve --path C:/code/CodeAlta`; `alta project add C:/code/Tomlyn --space work`.");
        return group;
    }

    private static Command CreateDiffCommand(AltaCommandContext context)
    {
        var group = Group("diff", "Show the changed files of a project to the user.");
        string? projectRef = null;
        string? file = null;
        var show = Leaf("show", "Open the changes view of a project in the CodeAlta window: its changed files and their diff.");
        show.Add("project=", "Project id, slug or path. Defaults to the project of the calling session, then to the cwd.", value => projectRef = value);
        show.Add("file=", "Changed file to select, relative to the repository root.", value => file = value);
        show.Add(async (_, _) => await HandleDiffShowAsync(context, projectRef, file).ConfigureAwait(false));
        AddHelpText(
            show,
            "The view lists what the work tree changed since the last commit, untracked files included.",
            "It only shows the changes to the user: to read a diff yourself, run git.",
            "The window shows one space at a time: for a project that space does not have, nothing is shown and the answer is `project.notInShownSpace`, with the space to show.",
            "Examples: `alta diff show`; `alta diff show --file src/app.ts`; `alta diff show --project CodeAlta`.");
        group.Add(show);
        AddHelpText(group, "Example: `alta diff show` opens the changed files of the current project for the user.");
        return group;
    }

    private static async ValueTask<int> HandleDiffShowAsync(AltaCommandContext context, string? projectRef, string? file)
    {
        if (await RefuseOtherProjectToSandboxAsync(context, projectRef, "show the changes of another project").ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (context.Services.Get<IAltaChangesView>() is not { } view)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable,
                "Required in-process service 'IAltaChangesView' is unavailable.");
            return AltaExitCodes.ServiceUnavailable;
        }

        if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var reference = NormalizeOptionalText(projectRef) ?? NormalizeOptionalText(context.Caller.SourceProjectId);
        var project = reference is not null
            ? await ResolveProjectAsync(catalog, reference, context, includeArchived: false).ConfigureAwait(false)
            : await catalog.GetByPathAsync(ResolvePath(context, context.Cwd ?? Environment.CurrentDirectory), context.CancellationToken).ConfigureAwait(false);
        if (project is null || project.Archived)
        {
            return NotFound(context, "project.notFound", reference is null ? "No catalog project matches the current directory." : $"Project '{reference}' was not found.");
        }

        // Only the name of a file inside the repository: the window selects it when it is one of the changed files.
        var path = NormalizeOptionalText(file)?.Replace('\\', '/');
        if (path is not null && (path.Length > 1024 || Path.IsPathRooted(path) || path.Split('/').Any(static segment => segment is "" or "." or "..")))
        {
            return UsageError(context, "usage.invalidFile", "The file must be a path relative to the repository root.", "alta diff show");
        }

        // A session that works in a git worktree of the project is shown the changes of that checkout.
        var worktree = NormalizeOptionalText(projectRef) is null ? CallerWorktree(context, project) : null;
        // In a folder of repositories a project-relative file selects its checkout, then the path in that checkout.
        if (path is not null && worktree is null && GitWorktreeService.FindCheckoutRoot(project.ProjectPath) is null)
        {
            foreach (var root in NestedGitRepositories.Discover(project.ProjectPath, context.CancellationToken))
            {
                var prefix = NestedGitRepositories.RelativePath(project.ProjectPath, root) + "/";
                if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                worktree = root;
                path = path[prefix.Length..];
                break;
            }
        }

        // The window is asked in any case: for a project its space does not have, it offers the user that space.
        var outOfView = await ProjectOutOfViewAsync(context, project).ConfigureAwait(false);
        if (!view.Show(project.Id, path, worktree, context.Caller.SourceSessionId))
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "view.unavailable", AltaExitCodes.ServiceUnavailable,
                "No CodeAlta window is open to show the changes.");
            return AltaExitCodes.ServiceUnavailable;
        }

        if (outOfView is { } elsewhere)
        {
            return ProjectNotInShownSpace(context, project, elsewhere.Shown, elsewhere.Home, "The changes were not shown");
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.diff.shown",
            version = 1,
            correlationId = context.CorrelationId,
            projectId = project.Id,
            project.Slug,
            projectPath = project.ProjectPath,
            file = path,
        });
        return AltaExitCodes.Success;
    }

    private static Command CreateEditorCommand(AltaCommandContext context)
    {
        var group = Group("editor", "Show the files of a project to the user in the code editor.");
        string? projectRef = null;
        string? file = null;
        string? line = null;
        string? column = null;
        var open = Leaf("open", "Open the code editor of a project in the CodeAlta window, and a file in it.");
        open.Add("project=", "Project id, slug or path. Defaults to the project of the calling session, then to the cwd.", value => projectRef = value);
        open.Add("file=", "File to open: a path relative to the project folder, or a full path inside it. Without it the editor opens with the files of the project.", value => file = value);
        open.Add("line=", "1-based line to go to in the file.", value => line = value);
        open.Add("column=", "1-based column on that line.", value => column = value);
        open.Add(async (_, _) => await HandleEditorOpenAsync(context, projectRef, file, line, column).ConfigureAwait(false));
        AddHelpText(
            open,
            "The editor is where the user reads and edits files: use it to show them a file, not to read one yourself.",
            "The window shows one space at a time: for a project that space does not have, nothing is opened and the answer is `project.notInShownSpace`, with the space to show.",
            "Examples: `alta editor open`; `alta editor open --file src/app.ts`; `alta editor open --file src/app.ts --line 120`; `alta editor open --project CodeAlta`.");
        group.Add(open);
        AddHelpText(group, "Example: `alta editor open --file readme.md` opens that file of the current project for the user.");
        return group;
    }

    // The folder the caller works in when it is a git worktree of the project: another checkout of its repository.
    // A session that works in one calls from there; a caller in the folder of the project, or elsewhere, has none.
    private static string? CallerWorktree(AltaCommandContext context, ProjectDescriptor project)
    {
        if (NormalizeOptionalText(context.Caller.SourceProjectId) is null || NormalizeOptionalText(context.Cwd) is not { } working)
        {
            return null;
        }

        try
        {
            if (!Path.IsPathFullyQualified(working) || !Directory.Exists(working))
            {
                return null;
            }

            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(working));
            var home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.ProjectPath));
            // Another folder than the one of the project, as their volume compares names.
            return !CodeAlta.Catalog.Storage.CheckoutPaths.Same(folder, home)
                && GitWorktreeService.SameRepository(home, folder)
                ? folder
                : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static async ValueTask<int> HandleEditorOpenAsync(AltaCommandContext context, string? projectRef, string? file, string? line, string? column)
    {
        if (await RefuseOtherProjectToSandboxAsync(context, projectRef, "open the files of another project").ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (context.Services.Get<IAltaEditorView>() is not { } view)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable,
                "Required in-process service 'IAltaEditorView' is unavailable.");
            return AltaExitCodes.ServiceUnavailable;
        }

        if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var reference = NormalizeOptionalText(projectRef) ?? NormalizeOptionalText(context.Caller.SourceProjectId);
        var project = reference is not null
            ? await ResolveProjectAsync(catalog, reference, context, includeArchived: false).ConfigureAwait(false)
            : await catalog.GetByPathAsync(ResolvePath(context, context.Cwd ?? Environment.CurrentDirectory), context.CancellationToken).ConfigureAwait(false);
        if (project is null || project.Archived)
        {
            return NotFound(context, "project.notFound", reference is null ? "No catalog project matches the current directory." : $"Project '{reference}' was not found.");
        }

        int? lineNumber = null, columnNumber = null;
        if (NormalizeOptionalText(line) is { } lineText)
        {
            if (!int.TryParse(lineText, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                return UsageError(context, "usage.invalidLine", "The line must be a number, starting at 1.", "alta editor open");
            }

            lineNumber = number;
        }

        if (NormalizeOptionalText(column) is { } columnText)
        {
            if (lineNumber is null || !int.TryParse(columnText, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                return UsageError(context, "usage.invalidColumn", "The column must be a number, starting at 1, and needs a line.", "alta editor open");
            }

            columnNumber = number;
        }

        // The code editor shows the folder of the project. A session that works in a git worktree has other files
        // there: showing the ones of the project under their names would show what the session did not write.
        if (NormalizeOptionalText(projectRef) is null && CallerWorktree(context, project) is { } worktree)
        {
            return Unsupported(context, "editor.worktree",
                $"The code editor shows the files of the project folder, and this session works in the git worktree '{worktree}'. Use `alta diff show` to show the changes of the worktree.");
        }

        // A file of the project folder: its relative path, or a full path that is inside the folder.
        var path = NormalizeOptionalText(file);
        if (path is not null)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.ProjectPath));
            if (Path.IsPathFullyQualified(path))
            {
                var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
                path = relative == "." || Path.IsPathRooted(relative) ? null : relative;
            }

            // Either separator on every system, as `alta diff show` and the window take a path.
            path = path?.Replace('\\', '/');
            if (path is null || path.Length > 1024 || Path.IsPathRooted(path) || path.Contains(':') || path.Split('/').Any(static segment => segment is "" or "." or ".."))
            {
                return UsageError(context, "usage.invalidFile", "The file must be a path inside the project folder.", "alta editor open");
            }

            if (!File.Exists(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))))
            {
                return NotFound(context, "file.notFound", $"File '{path}' was not found in the project folder.");
            }
        }
        else if (lineNumber is not null)
        {
            return UsageError(context, "usage.missingFile", "A line needs the file it is in: add `--file`.", "alta editor open");
        }

        // The window is asked in any case: for a project its space does not have, it offers the user that space.
        var outOfView = await ProjectOutOfViewAsync(context, project).ConfigureAwait(false);
        if (!view.Open(project.Id, path, lineNumber, columnNumber, context.Caller.SourceSessionId))
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "view.unavailable", AltaExitCodes.ServiceUnavailable,
                "No CodeAlta window is open to show the editor.");
            return AltaExitCodes.ServiceUnavailable;
        }

        if (outOfView is { } elsewhere)
        {
            return ProjectNotInShownSpace(context, project, elsewhere.Shown, elsewhere.Home, "The editor was not opened");
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.editor.opened",
            version = 1,
            correlationId = context.CorrelationId,
            projectId = project.Id,
            project.Slug,
            projectPath = project.ProjectPath,
            file = path,
            line = lineNumber,
            column = columnNumber,
        });
        return AltaExitCodes.Success;
    }

    private static Command CreateNotesCommand(AltaCommandContext context, string name)
    {
        var group = Group(name, name == "note"
            ? "Compatibility alias for `notes`."
            : "Read and update the current session's sticky Markdown notes shown in the sidebar.");
        group.Add(CreateNotesGetCommand(context));
        group.Add(CreateNotesSetCommand(context));
        group.Add(CreateNotesClearCommand(context));
        AddHelpText(
            group,
            "Examples: `alta notes get`; `alta notes set --stdin`; `alta notes clear`.",
            "Use notes for session-specific sticky Markdown status, plans, and checklists intended to remain visible to the user.");
        return group;
    }

    private static Command CreateNotesGetCommand(AltaCommandContext context)
    {
        var command = Leaf("get", "Get the current sticky notes Markdown.");
        command.Add((_, _) => HandleNotesGetAsync(context));
        return command;
    }

    private static Command CreateNotesSetCommand(AltaCommandContext context)
    {
        var useStdin = false;
        var command = Leaf("set", "Replace the current sticky notes Markdown from stdin.");
        command.Add("stdin", "Read replacement Markdown from stdin. Accepted for consistency; stdin is read by default.", value => useStdin = value is not null);
        command.Add(async (_, _) => await HandleNotesSetAsync(context, useStdin).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta notes set --stdin` with Markdown content on stdin.");
        return command;
    }

    private static Command CreateNotesClearCommand(AltaCommandContext context)
    {
        var command = Leaf("clear", "Clear the current sticky notes Markdown.");
        command.Add(async (_, _) => await HandleNotesClearAsync(context).ConfigureAwait(false));
        return command;
    }

    private static Command CreateProjectListCommand(AltaCommandContext context)
    {
        var includeArchived = false;
        var detailed = false;
        string? space = null;
        var all = false;
        string? label = null;
        var direct = false;
        string? parent = null;
        var declared = false;
        var command = Leaf("list", "List the projects of the current space from the CodeAlta catalog.");
        command.Add("include-archived", "Include archived projects.", value => includeArchived = value is not null);
        command.Add("detailed", "Emit one detailed metadata record per project instead of the compact project refs array.", value => detailed = value is not null);
        command.Add("space=", "List the projects of this space: id, start of id, or name. `default` lists every project.", value => space = value);
        command.Add("all", "List every project, whatever its spaces.", value => all = value is not null);
        command.Add("label=", "List only the projects that have this label or one under it: id, name, path, or start of id.", value => label = value);
        command.Add("direct", "With --label, leave out the projects that have only a label under it.", value => direct = value is not null);
        command.Add("parent=", "List only the sub-projects of this repository project (id, slug or path), in every space unless --space is given.", value => parent = value);
        command.Add("declared", "List only sub-projects: the projects the map of a repository (`.alta/projects.toml`) declares.", value => declared = value is not null);
        command.Add(async (_, _) => await HandleProjectListAsync(context, includeArchived, detailed, space, all, label, direct, parent, declared).ConfigureAwait(false));
        AddHelpText(command,
            "Without --space or --all, the projects are those of the space the CodeAlta window shows; without a window, every project. `spaceId` names the space that was listed.",
            "A sub-project is a folder of a repository that its map declares as a project of its own: its record names `parentId` (the repository project), `subPath` (its folder in the repository), `key` (its entry in the map) and `declaredLabels`. A hidden sub-project is archived.",
            "Examples: `alta project list`; `alta project list --all`; `alta project list --space work --detailed`; `alta project list --all --label infra`; `alta project list --parent contoso --detailed`.");
        return command;
    }

    private static Command CreateProjectShowCommand(AltaCommandContext context)
    {
        string? reference = null;
        var command = Leaf("show", "Show one project by id, slug, or path.");
        command.Add("<project>", "Project id, slug, or path.", value => reference = value);
        command.Add(async (_, _) => await HandleProjectShowAsync(context, reference).ConfigureAwait(false));
        return command;
    }

    private static Command CreateProjectResolveCommand(AltaCommandContext context)
    {
        string? path = null;
        var command = Leaf("resolve", "Resolve the current directory or a supplied path to a catalog project.");
        command.Add("path=", "Project path to resolve. Defaults to cwd/current directory.", value => path = value);
        command.Add(async (_, _) => await HandleProjectResolveAsync(context, path).ConfigureAwait(false));
        return command;
    }

    private static Command CreateProjectCurrentCommand(AltaCommandContext context)
    {
        var command = Leaf("current", "Show the project of the calling session, or the catalog project of the invocation cwd/current directory.");
        command.Add(async (_, _) => await HandleProjectCurrentAsync(context).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta project current` returns the project of the calling session, or else the catalog project matched by the live-tool cwd.");
        return command;
    }

    private static Command CreateProjectUpsertCommand(AltaCommandContext context)
    {
        string? path = null;
        var command = Leaf("upsert", "Ensure a local path exists as a project catalog entry.");
        command.Add("<path>", "Local project path.", value => path = value);
        command.Add(async (_, _) => await HandleProjectUpsertAsync(context, path).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSessionCommand(AltaCommandContext context)
    {
        var group = Group("session", "Inspect, create, and control CodeAlta work sessions.");
        group.Add(CreateSessionCurrentCommand(context));
        group.Add(CreateSessionListCommand(context));
        group.Add(CreateSessionInfoCommand(context));
        group.Add(CreateSessionStatusCommand(context));
        group.Add(CreateSessionResultCommand(context));
        group.Add(CreateSessionReportCommand(context));
        group.Add(CreateSessionChildrenCommand(context));
        group.Add(CreateSessionModelCommand(context));
        group.Add(CreateSessionChoicesCommand(context));
        group.Add(CreateSessionMetricsCommand(context));
        group.Add(CreateSessionTailCommand(context));
        group.Add(CreateSessionEventsCommand(context));
        group.Add(CreateSessionAttachmentsCommand(context));
        group.Add(CreateSessionImageCommand(context));
        group.Add(CreateSessionTurnsCommand(context));
        group.Add(CreateSessionCreateCommand(context));
        group.Add(CreateSessionSendCommand(context));
        group.Add(CreateSessionSteerCommand(context));
        group.Add(CreateSessionUnsteerCommand(context));
        group.Add(CreateSessionQueueCommand(context));
        group.Add(CreateSessionQueuedCommand(context));
        group.Add(CreateSessionUnqueueCommand(context));
        group.Add(CreateSessionToolCommand(context));
        group.Add(CreateSessionSetAgentCommand(context));
        group.Add(CreateSessionSetProviderCommand(context));
        group.Add(CreateSessionSetWorktreeCommand(context));
        // A host with paired machines (the desktop app) moves sessions to them.
        if (context.Services.Get<IAltaSessionMachineMoves>() is not null) group.Add(CreateSessionMoveCommand(context));
        // A host whose agents reach other machines lists them for `create --machine` and the prompts sent there.
        if (context.Services.Get<SessionRuntimeService>()?.RemoteChildren is not null) group.Add(CreateSessionMachinesCommand(context));
        group.Add(CreateSessionTitleCommand(context));
        group.Add(CreateSessionLabelCommand(context));
        group.Add(CreateSessionAbortCommand(context));
        group.Add(CreateSessionCompactCommand(context));
        group.Add(CreateSessionForkCommand(context));
        group.Add(CreateSessionRewindCommand(context));
        group.Add(CreateSessionArchiveCommand(context, archive: true));
        group.Add(CreateSessionArchiveCommand(context, archive: false));
        group.Add(CreateSessionArchivePolicyCommand(context));
        group.Add(CreateSessionDeleteCommand(context));
        group.Add(CreateSessionJoinCommand(context));
        group.Add(CreateSessionMessageCommand(context));
        group.Add(CreateSessionRequestCommand(context));
        if (!context.Caller.SubSessions)
        {
            // A session without sub-sessions is shown nothing of the sessions it cannot start.
            AddHelpText(
                group,
                "Common: list by project, send prompts, inspect result/metrics snapshots, and steer active runs.",
                "A session is a list of turns (`session turns`): `session rewind` removes one and the turns after it.",
                "`session archive` takes a session out of the lists, `session restore` brings it back,",
                "`session delete` deletes sessions for good; an agent deletes archived ones once the user agrees on a card.",
            "`session archive-policy` lists and changes which sessions CodeAlta archives by itself, by their labels or their automation.",
                "Examples:",
                "  `alta session current`",
                "  `alta session list --project CodeAlta --state all --limit 20`",
                "  `alta session send <session-id> --stdin`",
                "  `alta session result <session-id>`",
                "  `alta session turns <session-id> --last 5`");
            return group;
        }

        AddHelpText(
            group,
            "Common: list by project, create child sessions, send prompts, inspect result/metrics snapshots, and steer active runs.",
            "A session is a list of turns (`session turns`): `session fork` starts a new",
            "session at one of them, `session rewind` removes one and the turns after it.",
            "`session archive` takes a session out of the lists, `session restore` brings it back,",
            "`session delete` deletes sessions for good; an agent deletes archived ones once the user agrees on a card.",
            "`session archive-policy` lists and changes which sessions CodeAlta archives by itself, by their labels or their automation.",
            "Examples:",
            "  `alta session current`",
            "  `alta session list --project CodeAlta --state all --limit 20`",
            "  `alta session create --project CodeAlta --same-model-as <session-id>`",
            "  `alta session send <session-id> --stdin`",
            "  `alta session result <session-id>`",
            "  `alta session report <session-id-1> <session-id-2> --include=result,metrics`",
            "  `alta session turns <session-id> --last 5`",
            "  `alta session fork <session-id> --before 4 --title \"Other approach\"`");
        return group;
    }

    private static Command CreateSessionCurrentCommand(AltaCommandContext context)
    {
        var command = Leaf("current", "Show the calling agent's current session id, and the git worktree it works in when it has one.");
        command.Add(async (_, _) => await HandleSessionCurrentAsync(context).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta session current` returns the current caller session id for an agent-invoked live-tool call.");
        return command;
    }

    private static Command CreateSessionListCommand(AltaCommandContext context)
    {
        string? project = null;
        var spaces = new List<string>();
        string? state = null;
        string? provider = null;
        var limit = 50;
        var includeMetrics = false;
        var includeArchived = false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var labels = new List<string>();
        var command = Leaf("list", "List recoverable/live sessions as JSONL.");
        command.Add("id=", "Filter by exact session id; repeat for several. Missing ids are not listed.", value =>
        {
            if (!string.IsNullOrWhiteSpace(value)) ids.Add(value);
        });
        command.Add("project=", "Filter by project id, slug, or path.", value => project = value);
        command.Add("space=", "Filter by space: id, start of id, or name. Repeat to find sessions listed in any of those spaces.", value =>
        {
            if (!string.IsNullOrWhiteSpace(value)) spaces.Add(value);
        });
        command.Add("state=", "Filter by running, idle, inactive, archived (only the archived sessions), or all.", value => state = ValidateState(value));
        command.Add("provider=", "Filter by provider id.", value => provider = value);
        command.Add("backend=", "Compatibility alias for --provider.", value => provider = value);
        command.Add("limit=", "Maximum sessions to return.", (int value) => limit = value);
        command.Add("metrics", "Include compact session metrics for emitted rows. This reads stored session history.", value => includeMetrics = value is not null);
        command.Add("archived", "Include the archived sessions, which are left out otherwise.", value => includeArchived = value is not null);
        command.Add("label=", "List the sessions that have this label for sessions, or one under it: id, name, path, or start of id; several separated by commas.", value => AddLabelReferences(labels, value));
        command.Add(async (_, _) => await HandleSessionListAsync(context, project, spaces, state, provider, limit, includeMetrics, includeArchived, labels, ids).ConfigureAwait(false));
        AddHelpText(command,
            "Examples: `alta session list --project CodeAlta --state all --limit 20`; add `--metrics` for compact duration/usage fields.",
            "Archived sessions are left out unless `--archived` (or `--state all`) is given; `--state archived` lists only them.",
            "`--space <space>` lists the sessions of a space: the ones that record it, and those created before sessions had a space in every space of their project. `spaceId` is the space a session records.",
            "`--label <label>` lists the sessions of a label for sessions, such as `alta session list --project CodeAlta --label audit`; `labels` names the labels of each session.");
        return command;
    }

    private static Command CreateSessionInfoCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var command = Leaf("info", "Show one session's agent prompt, model selection, status, and timestamps.");
        command.Add("<session-id>?", "CodeAlta session id. Defaults to the calling agent session when omitted.", value => sessionId = value);
        command.Add(async (_, _) => await HandleSessionShowAsync(context, FirstNonEmpty(sessionId, context.Caller.SourceSessionId), "alta.session.info").ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta session info`; `alta session info <session-id>`.");
        return command;
    }

    private static Command CreateSessionStatusCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var command = Leaf("status", "Show compact live status for one session.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add(async (_, _) => await HandleSessionShowAsync(context, sessionId, "alta.session.status").ConfigureAwait(false));
        AddHelpText(command, "Example: `alta session status <session-id>` after choosing a session from `alta session list`.",
            "`transitionInProgress`, `queueDrainInProgress` and `heldElsewhere` say what holds the session besides a run: it cannot be deleted, archived or moved meanwhile.",
            "`promptSuggestion` is what its model suggested as the next prompt, once its last turn ended; absent once another turn started, and when the host shows no suggestion.");
        return command;
    }

    private static Command CreateSessionResultCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var scope = "last-turn";
        var command = Leaf("result", "Return one session's final answer or error with compact metrics.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add("scope=", "Result scope: last-turn or session. Defaults to last-turn.", value => scope = value ?? scope);
        command.Add(async (_, _) => await HandleSessionResultAsync(context, sessionId, scope).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta session result <session-id>` after a completion notification or for diagnostics.");
        return command;
    }

    private static Command CreateSessionReportCommand(AltaCommandContext context)
    {
        var sessionIds = new List<string>();
        var scope = "last-turn";
        var include = "result,metrics";
        var useStdin = false;
        var command = Leaf("report", "Aggregate result/metric snapshots for multiple sessions.");
        command.Add("<session-id>*", "Session ids to report.", value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                sessionIds.Add(value);
            }
        });
        command.Add("stdin", "Read additional session ids from stdin, separated by whitespace, commas, or newlines.", value => useStdin = value is not null);
        command.Add("scope=", "Result scope: last-turn or session. Defaults to last-turn.", value => scope = value ?? scope);
        command.Add("include=", "Comma-separated sections: result,metrics. Defaults to result,metrics.", value => include = value ?? include);
        command.Add(async (_, _) => await HandleSessionReportAsync(context, sessionIds, useStdin, scope, include).ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta session report <session-id-1> <session-id-2> --include=result,metrics`; `alta session report --stdin --include=result,metrics`.");
        return command;
    }

    private static Command CreateSessionChildrenCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var recursive = false;
        var command = Leaf("children", "List child sessions for a parent session.");
        command.Add("<session-id>", "Parent session id.", value => sessionId = value);
        command.Add("recursive", "Include descendants recursively.", value => recursive = value is not null);
        command.Add(async (_, _) => await HandleSessionChildrenAsync(context, sessionId, recursive).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSessionModelCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var command = Leaf("model", "Show the provider/model/reasoning selection for one session.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add(async (_, _) => await HandleSessionModelAsync(context, sessionId).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSessionMetricsCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var scope = "last-turn";
        var command = Leaf("metrics", "Summarize session timing, answer, tool, and usage metrics.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add("scope=", "Metric scope: last-turn or session. Defaults to last-turn.", value => scope = value ?? scope);
        command.Add(async (_, _) => await HandleSessionMetricsAsync(context, sessionId, scope).ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta session metrics <session-id>`; `alta session metrics <session-id> --scope session`.");
        return command;
    }

    private static Command CreateSessionTailCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var last = 20;
        long? before = null;
        var options = new SessionEventsOptions();
        var command = Leaf("tail", "Return a finite sanitized snapshot of recent session events.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add("last=", "Number of recent events to return.", (int value) => last = value);
        command.Add("before=", "Return events before this sequence number, to page back through the history.", (long value) => before = value);
        AddSessionEventOptions(command, options);
        command.Add(async (_, _) => await HandleSessionEventsAsync(context, sessionId, since: null, before, limit: last, options, fromTail: true).ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta session tail <session-id> --last 10`; add `--include user,assistant` or `--kind assistant.message` to narrow output; `--before <sequence>` with the first number of a read gives the events before it.");
        return command;
    }

    private static Command CreateSessionEventsCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        long? since = null;
        var limit = 50;
        var options = new SessionEventsOptions();
        var command = Leaf("events", "Return a finite sanitized snapshot of session events.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add("since=", "Return events after this sequence number.", (long value) => since = value);
        command.Add("limit=", "Maximum events to return.", (int value) => limit = value);
        AddSessionEventOptions(command, options);
        command.Add(async (_, _) => await HandleSessionEventsAsync(context, sessionId, since, before: null, limit, options, fromTail: false).ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta session events <session-id> --since 120 --limit 50 --include assistant,tool`; `alta session events <session-id> --kind assistant.message --fields timestamp,kind,content`.");
        return command;
    }

    private static Command CreateSessionAttachmentsCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var command = Leaf("attachments", "List the attachments a session keeps: the images and files of its prompts and the images its tools gave the model.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add(async (_, _) => await HandleSessionAttachmentsAsync(context, sessionId).ConfigureAwait(false));
        AddHelpText(
            command,
            "One `alta.session.attachments.entry` record for each attachment, in the order of the conversation, at most the 2,000 newest",
            "(the `alta.session.attachments.summary` record says `truncated` when there are more): its `kind` (`image` or `file`), the",
            "`offset` of the message or tool result that holds it and its `index` among those of its kind there, its `title`, `mediaType`,",
            "whether it came `fromUser`, the `tool` that gave it, its `timestamp` and its `id`.",
            "Example: `alta session attachments <session-id>`, then `alta session image <session-id> <id>` reads an image.");
        return command;
    }

    private static async ValueTask<int> HandleSessionAttachmentsAsync(AltaCommandContext context, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session attachments");
        }

        if (!context.TryGetRequired<SessionViewCatalog>(nameof(SessionViewCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var session = infoResult.Info!.Session;
        SessionAttachmentList list;
        try
        {
            list = await PromptImageHistory.ListAttachmentsAsync(catalog.JournalStore.CreateSessionStore(), session.SessionId, context.CancellationToken).ConfigureAwait(false);
        }
        catch (AgentSessionHistoryException exception) when (exception.Code == "missing_session")
        {
            return NotFound(context, "session.notFound", $"Session '{session.SessionId}' has no journal.");
        }
        catch (Exception exception) when (exception is AgentSessionHistoryException or IOException or UnauthorizedAccessException)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "session.attachmentsUnreadable", AltaExitCodes.Failure, "The journal of the session could not be read.");
            return AltaExitCodes.Failure;
        }

        // One record for each attachment: a session can have thousands, and a reader keeps only the records it can take.
        var count = Math.Min(list.Attachments.Count, context.MaxOutputRecords is > 0 and var maximum ? maximum - 1 : list.Attachments.Count);
        foreach (var attachment in list.Attachments.TakeLast(count))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.session.attachments.entry",
                version = 1,
                correlationId = context.CorrelationId,
                sessionId = session.SessionId,
                kind = attachment.Kind == SessionAttachmentKind.Image ? "image" : "file",
                offset = attachment.Offset.ToString(CultureInfo.InvariantCulture),
                index = attachment.Index,
                title = attachment.Title,
                mediaType = attachment.MediaType,
                fromUser = attachment.FromUser,
                tool = attachment.ToolName,
                timestamp = attachment.Timestamp,
                id = attachment.FileName,
            });
        }

        WriteSummary(context, "alta.session.attachments.summary", count, list.Truncated || count < list.Attachments.Count);
        return AltaExitCodes.Success;
    }

    private static Command CreateSessionImageCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        string? imageId = null;
        var command = Leaf("image", "Return an image a session keeps (a file of a prompt, an image a tool gave the model) as base64.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add("<image-id>", "The id of the image: the name of its saved copy, as the metadata of `session events` lists it.", value => imageId = value);
        command.Add(async (_, _) => await HandleSessionImageAsync(context, sessionId, imageId).ConfigureAwait(false));
        AddHelpText(
            command,
            "The image is read from the files of the session only: an id is a file name, never a path, and an image of another",
            "session is not found. The `alta.session.image` record has its `mediaType`, read from the file itself (PNG, JPEG,",
            "GIF, WebP or BMP), its size in `bytes` (8 MB at most) and its `base64`.",
            "Example: `alta session events <session-id> --fields metadata` lists the ids; `alta session image <session-id> <image-id>`.");
        return command;
    }

    private static async ValueTask<int> HandleSessionImageAsync(AltaCommandContext context, string? sessionId, string? imageId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session image");
        }

        if (!IsSavedCopyName(imageId))
        {
            return UsageError(context, "usage.invalidImage", "The image id is the name of a saved copy, without a folder.", "alta session image");
        }

        if (!context.TryGetRequired<SessionViewCatalog>(nameof(SessionViewCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        // The folder of the files of this session, beside its journal: the session gives the authority, the id names a file in it.
        var session = infoResult.Info!.Session;
        var folder = await catalog.JournalStore.CreateSessionStore().GetAttachmentDirectoryAsync(session.SessionId, context.CancellationToken).ConfigureAwait(false);
        var read = folder is null
            ? new PromptImageReadResult(PromptImageReadStatus.MissingFile)
            : await PromptImageHistory.ReadFileAsync(folder, Path.Combine(folder, imageId!), PromptImageHistory.MaximumImageBytes, context.CancellationToken).ConfigureAwait(false);
        if (read.Status != PromptImageReadStatus.Ok)
        {
            return read.Status switch
            {
                PromptImageReadStatus.TooLarge => Unsupported(context, "session.imageTooLarge", $"The image is larger than {PromptImageHistory.MaximumImageBytes / (1024 * 1024)} MB."),
                PromptImageReadStatus.UnsupportedType => Unsupported(context, "session.notImage", "The file is not a PNG, JPEG, GIF, WebP or BMP image."),
                _ => NotFound(context, "session.imageNotFound", $"Session '{session.SessionId}' has no image '{imageId}'."),
            };
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.image",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = session.SessionId,
            id = imageId,
            mediaType = read.MediaType,
            bytes = read.Bytes!.Length,
            base64 = Convert.ToBase64String(read.Bytes),
        });
        return AltaExitCodes.Success;
    }

    // The name of a file a session saved: no folder, no parent, nothing hidden, no character a name of a file cannot have.
    private static bool IsSavedCopyName(string? value)
        => value is { Length: > 0 and <= 200 } && value[0] != '.' && value.IndexOfAny(['/', '\\', ':', '\0']) < 0
           && !value.Any(char.IsControl) && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static Command CreateSessionTurnsCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        int? last = null;
        var command = Leaf("turns", "List the turns of a session: the points it can be forked at or rewound to.");
        command.Add("<session-id>?", "CodeAlta session id. Defaults to the calling agent session when omitted.", value => sessionId = value);
        command.Add("last=", "Return the last <n> turns only.", (int value) => last = value);
        command.Add(async (_, _) => await HandleSessionTurnsAsync(context, FirstNonEmpty(sessionId, context.Caller.SourceSessionId), last).ConfigureAwait(false));
        AddHelpText(
            command,
            "A turn is one prompt and everything the session did until it became idle.",
            "Each `alta.session.turn` record has the number of the turn (`turn`, from 1),",
            "its `runId`, the start of its prompt and its `status`:",
            "`running`, `completed`, `failed` or `unfinished`.",
            "`session fork` and `session rewind` take the number or the run id.",
            "Examples: `alta session turns`; `alta session turns <session-id> --last 5`.");
        return command;
    }

    private static void AddSessionEventOptions(Command command, SessionEventsOptions options)
    {
        command.Add("include=", "Comma-separated categories: user,assistant,reasoning,tool,host,workflow,event.", value => options.Include = value);
        command.Add("kind=", "Comma-separated exact event kinds, e.g. assistant.message or tool.output.", value => options.Kind = value);
        command.Add("fields=", "Comma-separated output fields. Always includes type/version/correlationId. Supported: sessionId,sequenceNumber,timestamp,kind,role,source,content,text,metadata.", value => options.Fields = value);
        command.Add("no-tool-output", "Suppress tool output content records while keeping non-output events.", value => options.NoToolOutput = value is not null);
        command.Add("tool-images", "With --no-tool-output, keep the tool outputs that gave the model images, without their text: their metadata lists the images.", value => options.ToolImages = value is not null);
    }

    private static Command CreateSessionCreateCommand(AltaCommandContext context)
    {
        var options = new SessionCreateOptions();
        var command = AltaSubSessionsGate.Leaf(context, "create", "Create a project or global session using resolved model selection.");
        AddModelSelectionOptions(command, options.Model);
        command.Add("project=", "Target project id, slug, or path. Defaults to the project of the calling session.", value => options.Project = value);
        command.Add("global", "Create a global coordinator session.", value => options.Global = value is not null);
        command.Add("session-kind=", "Session kind used for prompt targeting (for example `artifact/design-system`, `artifact/slides`, or `artifact/page`). Derived automatically when `--project` is an artifact.", value => options.SessionKind = value);
        command.Add("title=", "Session title.", value => options.Title = value);
        command.Add("parent=", "Explicit parent session id for lineage.", value => options.ParentSessionId = value);
        command.Add("no-parent", "The session is not a child of the calling session: its answers are not sent to it; it still records who created it.", value => options.NoParent = value is not null);
        command.Add("worktree", "Create a git worktree for the session: a checkout of its own, on a new branch `alta/<name>`.", value => options.Worktree = value is not null);
        command.Add("base=", "Branch or commit a new worktree starts from. Defaults to the commit the project folder is on.", value => options.WorktreeBase = value);
        command.Add("worktree-path=", "Work in an existing git worktree of the project's repository: a folder of it, wherever it is.", value => options.WorktreePath = value);
        command.Add("no-worktree", "Work in the project folder, also when the calling session works in a worktree.", value => options.NoWorktree = value is not null);
        command.Add("space=", "The space the session belongs to: id, start of id, or name. A session creates sessions only in its own space.", value => options.Space = value);
        command.Add("permission-mode=", "The permission mode the session starts in, one its provider offers (default, acceptEdits, bypassPermissions; Claude Code also auto, dontAsk).", value => options.PermissionMode = value);
        command.Add("sandbox=", "The sandbox the session runs in: a profile (workspace, strict, or one of the user's; `alta sandbox list` says what each allows), or `off`. Without it, the settings of the user decide. An agent turns a sandbox on, never off.", value => options.Sandbox = value);
        command.Add("no-sub-sessions", "Create the session without sub-sessions: it cannot create, fork or start sessions of its own, and its instructions do not mention them. For a child that must do its part itself.", value => options.NoSubSessions = value is not null);
        command.Add("label=", "A label for sessions the session gets, of its space or of every space: id, name, path, or start of id; several separated by commas, or the option given again.", value => AddLabelReferences(options.Labels, value));
        command.Add("machine=", "Start the session on another machine (its name or id, as `alta session machines` lists them), as a child of the calling session.", value => options.Machine = value);
        command.Add("message=", "With --machine: the first prompt of the session.", value => options.Message = value);
        command.Add("stdin", "With --machine: read the first prompt of the session from stdin.", value => options.UseStdin = value is not null);
        command.Add(async (_, _) => await (string.IsNullOrWhiteSpace(options.Machine) ? HandleSessionCreateAsync(context, options) : HandleRemoteSessionCreateAsync(context, options)).ConfigureAwait(false));
        AddHelpText(
            command,
            "A session belongs to one space for its whole life. A session created by a session is in the space of that",
            "session, which is the only space it can name with `--space`; without a calling session, it is in the space",
            "the window shows, or in the one `--space` names.",
            "A project session works in the project folder. With `--worktree` it works in a new git worktree instead,",
            "which starts from a commit: what is not committed in the project folder is not in it.",
            "With `--worktree-path` it works in a git worktree that exists, with the sessions that already work there:",
            "nothing keeps their changes apart. A separate clone is another repository and is refused.",
            "A session created by a session that works in a worktree works in that same worktree, unless",
            "`--worktree` gives it one of its own, `--worktree-path` names another one or `--no-worktree` sends it to",
            "the project folder. With `--no-parent` it is a session of its own beside the calling one, not its child:",
            "the way to start another session in the worktree of this one.",
            "The record names the folder as `worktreeDirectory`.",
            "With `--tier` the session runs on the first ready model of that tier of the settings, and falls back",
            "along it when the fallback is on. A session that names no model and inherits none starts on `standard`.",
            "With `--permission-mode` the session starts in that mode, as one chosen in the composer before it exists;",
            "without it, a session created by a session gets the mode the host gives it. A session that asks the user",
            "first does not create a session that asks less.",
            "A session created by a session runs the `default` agent prompt, whatever its creator runs (Plan included),",
            "unless `--prompt-id` names another one; a session without a creator starts with the prompt of its space.",
            "A session can start sessions of its own unless it is created with `--no-sub-sessions`; a session created by a",
            "session without them cannot be created at all, and an agent never gives a session more than it has itself.",
            "Examples:",
            "  `alta session create --project CodeAlta --tier quick`",
            "  `alta session create --project CodeAlta --permission-mode acceptEdits`",
            "  `alta session create --project CodeAlta --prompt-id default --reasoning low`",
            "  `alta session create --project CodeAlta --same-model-as <session-id>`",
            "  `alta session create --project CodeAlta --worktree --base main`",
            "  `alta session create --project CodeAlta --worktree-path C:\\code\\CodeAlta-feature`",
            "  `alta session create --no-parent --title \"Fix the flaky test\"` (beside the calling session, in its worktree)",
            "  `alta session create --project CodeAlta --tier quick --no-sub-sessions`",
            "  `alta session create --global --model-ref codex:gpt-5.5@high`",
            "With `--machine` the session starts on another machine, in the project of the same repository (or the one",
            "`--project` names there), with its first prompt (`--message` or `--stdin`). It is the child of the calling session:",
            "its final answer comes back here as for a child of this machine. It has at most what the calling session has",
            "(its space, its tools, its permission mode, its sandbox), and the machine may give it less: it must allow",
            "sessions started by agents of other machines in that space, which is off until its owner turns it on.",
            "  `alta session create --machine mac-mini --stdin`");
        return command;
    }

    private static Command CreateSessionSendCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var options = new PromptOptions();
        var command = Leaf("send", "Submit a normal prompt to a session and return run metadata.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        AddMessageOptions(command, options);
        command.Add("prompt-id=", "Agent prompt id for this send/session, as shown by `alta prompt list`. Defaults unchanged when omitted.", value => options.PromptId = value);
        AddPromptSelectionOptions(command, options);
        command.Add("queue-if-busy", "Queue instead of failing when the target is busy, if a queue service is available.", value => options.QueueIfBusy = value is not null);
        AddAttachmentsOption(command, options);
        command.Add("no-wait", "Return once the prompt is handed over (its turn started, or it was queued), not when the turn ends.", value => options.NoWait = value is not null);
        command.Add(async (_, _) => await HandleSessionSendAsync(context, sessionId, options, PromptDispatchKind.Send).ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta session send <session-id> --message \"Summarize status\"`; prefer `--stdin` for multi-line prompts.", "An agent sending to another running session steers its active turn; an idle session starts a new turn. Use --queue-if-busy to explicitly wait instead.", "Use `--prompt-id <id>` to select an agent prompt from `alta prompt list`; omit it to keep the current/default prompt selection.",
            "`--model`, `--reasoning` and `--permission-mode` choose what the composer of the window chooses, among what `alta session choices <session-id>` lists:",
            "the turn runs with them and the session keeps them. The provider stays the session's; what it does not offer is refused before anything is sent.",
            "They start a new turn: a session that is running is refused unless `--queue-if-busy` queues the prompt. A session that asks the user first gives no session a mode that asks less.",
            "Example: `alta session send <session-id> --model gpt-5.5 --reasoning high --permission-mode acceptEdits --stdin`.",
            "`--attachments <file>` sends files and images with the prompt. Images need a model that reads them. A session that is working refuses them, unless `--queue-if-busy` queues them with the prompt.",
            "A person or a plugin waits for the end of the turn; `--no-wait` returns once the files are saved and the prompt is handed over, with what refused it.");
        return command;
    }

    private static void AddAttachmentsOption(Command command, PromptOptions options)
        => command.Add("attachments=", "JSON file of attachments to send with the prompt (title, mediaType and base64), saved and given to the model as the desktop composer does. Images need a model that reads them.", value => options.AttachmentsPath = string.IsNullOrWhiteSpace(value) ? null : value);

    private static void AddPromptSelectionOptions(Command command, PromptOptions options)
    {
        command.Add("model=", "Model of the provider of the session for this turn and the next ones, as listed by `alta session choices`.", value => options.Model = NormalizeOptionalText(value));
        command.Add("reasoning=", "Reasoning effort of the model: minimal, low, medium, high, xhigh, max, persistent, or none.", value => options.Reasoning = ParseReasoningOption(value));
        command.Add("permission-mode=", "Permission mode of the session, one of `alta session choices`, or `provider` for the one its provider is configured with.", value => options.PermissionMode = NormalizeOptionalText(value));
        command.Add("sandbox=", "Sandbox of the session from this prompt on: a profile of `alta session choices` (`alta sandbox show <profile>` says what it allows), `off`, or `scope` for what the settings of the user decide. An agent turns a sandbox on, never off.", value => options.Sandbox = NormalizeOptionalText(value));
    }

    private static Command CreateSessionChoicesCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var command = Leaf("choices", "List the providers, models, efforts, agent prompts and permission modes a session can run with, and the ones it runs with.");
        command.Add("<session-id>?", "CodeAlta session id. Defaults to the calling agent session when omitted.", value => sessionId = value);
        command.Add(async (_, _) => await HandleSessionChoicesAsync(context, FirstNonEmpty(sessionId, context.Caller.SourceSessionId)).ConfigureAwait(false));
        AddHelpText(
            command,
            "What the composer of the window offers for the session: the models of its provider with their efforts,",
            "the agent prompts of its space and the permission modes of its provider (none when it has none).",
            "`current` is what its next turn runs with; a `permissionMode` of null is the mode its provider is configured with (`defaultPermissionMode`).",
            "`alta session send` and `alta session queue` take them with `--model`, `--reasoning`, `--prompt-id` and `--permission-mode`.",
            "`sandbox` is its sandbox and the profiles it can take with `--sandbox`: `alta sandbox show <profile>` says what each allows.",
            "`providers` are the providers of its space it can move to, idle, with `alta session set_provider`.",
            "Example: `alta session choices <session-id>`.");
        return command;
    }

    private static Command CreateSessionSteerCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var options = new PromptOptions();
        var command = Leaf("steer", "Send steering input to an active run.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        AddMessageOptions(command, options);
        AddAttachmentsOption(command, options);
        command.Add(async (_, _) => await HandleSessionSendAsync(context, sessionId, options, PromptDispatchKind.Steer).ConfigureAwait(false));
        AddHelpText(
            command,
            "Example: `alta session steer <session-id> --message \"Please focus on tests first\"`; use only while the target is running.",
            "`--attachments <file>` steers files and images into the turn with the text. Images need the running model to read them.");
        return command;
    }

    private static Command CreateSessionQueueCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var options = new PromptOptions();
        var command = Leaf("queue", "Queue a prompt for a session: it is sent once the session is idle, at once when it already is.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        AddMessageOptions(command, options);
        command.Add("prompt-id=", "Agent prompt id the session runs from the queued prompt on, as shown by `alta prompt list`.", value => options.PromptId = value);
        AddPromptSelectionOptions(command, options);
        AddAttachmentsOption(command, options);
        command.Add(async (_, _) => await HandleSessionSendAsync(context, sessionId, options, PromptDispatchKind.Queue).ConfigureAwait(false));
        AddHelpText(
            command,
            "`--model`, `--reasoning`, `--prompt-id` and `--permission-mode` are chosen for the session when the prompt is queued, among what",
            "`alta session choices <session-id>` lists: the queued prompt and the next turns run with them. The permission mode applies at once,",
            "as the one chosen in the composer of the window, also to a turn in progress.",
            "`--attachments <file>` saves files and images with the queued prompt, which gives them to the model with its text.",
            "Example: `alta session queue <session-id> --model gpt-5.5 --reasoning low --stdin`.");
        return command;
    }

    private static Command CreateSessionSetAgentCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        string? promptId = null;
        var command = Leaf("set_agent", "Set the agent prompt-id used by a session for subsequent runs.");
        command.Add("<session-id>?", "CodeAlta session id. Defaults to the calling agent session when omitted.", value => sessionId = value);
        command.Add("prompt-id=", "Agent prompt id from `alta prompt list`. Use `default` to restore the default agent prompt.", value => promptId = value);
        command.Add(async (_, _) => await HandleSessionSetAgentAsync(context, FirstNonEmpty(sessionId, context.Caller.SourceSessionId), promptId).ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta session set_agent --prompt-id reviewer`; `alta session set_agent <session-id> --prompt-id default`.");
        return command;
    }

    private static Command CreateSessionTitleCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        string? title = null;
        string? mode = null;
        var command = Leaf("title", "Show the title of a session, name the session, or choose how CodeAlta titles it.");
        command.Add("<session-id>?", "CodeAlta session id. Defaults to the calling agent session when omitted.", value => sessionId = value);
        command.Add("set=", "Name the session. A title that is given stays until somebody changes it.", value => title = value);
        command.Add("mode=", "How CodeAlta titles the session: `first_prompt`, `last_message`, `model`, or `default` to follow the setting. The title then follows the mode, unless `--set` names the session in the same call.", value => mode = value);
        command.Add(async (_, _) => await HandleSessionTitleAsync(context, FirstNonEmpty(sessionId, context.Caller.SourceSessionId), title, mode).ConfigureAwait(false));
        AddHelpText(
            command,
            "Without an option, prints the title, who chose it (`user` or `auto`) and how the session is titled.",
            "It changes that session only, never the setting. Modes: `first_prompt` keeps the title of the first prompt,",
            "`last_message` follows the first line of the last answer, `model` asks the model for a title.",
            "Examples:",
            "  `alta session title`",
            "  `alta session title --set \"Parser rewrite\"`",
            "  `alta session title <session-id> --mode last_message`",
            "  `alta session title --mode default`");
        return command;
    }

    private static Command CreateSessionAbortCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        string? reason = null;
        var subAgents = false;
        var includeSelf = false;
        var command = Leaf("abort", "Abort active work in a session, or stop all active sub-agents below it.");
        command.Add("<session-id>?", "CodeAlta session id. With --sub-agents, defaults to the calling agent session when omitted.", value => sessionId = value);
        command.Add("sub-agents", "Stop all active descendant sub-agents (children, grandchildren, and remote Fleet children), clearing their queued prompts, jobs, scripts, and pending asks without waking the target session.", value => subAgents = value is not null);
        command.Add("include-self", "With --sub-agents: also stop the target session itself.", value => includeSelf = value is not null);
        command.Add("reason=", "Abort reason for diagnostics.", value => reason = value);
        command.Add(async (_, _) => await HandleSessionAbortAsync(context, sessionId, reason, subAgents, includeSelf).ConfigureAwait(false));
        AddHelpText(
            command,
            "Without `--sub-agents`, `<session-id>` is required and aborts only that session.",
            "With `--sub-agents`, CodeAlta stops every active descendant below `<session-id>` (defaulting to the calling session when omitted),",
            "cancels their queued prompts, background jobs, running scripts, and pending questions, and suppresses automatic parent notifications",
            "so stopping them does not wake or steer the target session.",
            "Add `--include-self` with `--sub-agents` to stop the target session itself alongside its sub-agents.",
            "Examples:",
            "  `alta session abort <session-id>`",
            "  `alta session abort --sub-agents`",
            "  `alta session abort <session-id> --sub-agents --include-self --reason \"cancelling run\"`");
        return command;
    }

    private static Command CreateSessionCompactCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var submit = false;
        var command = Leaf("compact", "Request manual compaction for a session.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add("submit", "Reserved for submit-after-compaction behavior.", value => submit = value is not null);
        command.Add(async (_, _) => await HandleSessionCompactAsync(context, sessionId, submit).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSessionForkCommand(AltaCommandContext context)
    {
        var options = new SessionForkOptions();
        var command = AltaSubSessionsGate.Leaf(context, "fork", "Create a session that starts with the turns of another one up to a point.");
        command.Add("<session-id>?", "CodeAlta session id. Defaults to the calling agent session when omitted.", value => options.SessionId = value);
        command.Add("before=", "The fork stops before this turn: a turn number or a run id from `alta session turns`.", value => options.Before = value);
        command.Add("after=", "The fork keeps the turns up to this one, included: a turn number or a run id.", value => options.After = value);
        command.Add("title=", "Title of the fork. Defaults to the title of the session followed by `(fork)`.", value => options.Title = value);
        command.Add("parent=", "Make the fork a child of this session. Cannot be combined with --as-child.", value => options.ParentSessionId = value);
        command.Add("as-child", "Make the fork a child of the session being forked (shorthand for `--parent <session-id>`). Cannot be combined with --parent.", value => options.AsChild = value is not null);
        command.Add("message=", "Optional first prompt to send immediately in the new fork.", value => options.Message = value);
        command.Add("stdin", "Read the optional first prompt for the new fork from stdin.", value => options.UseStdin = value is not null);
        command.Add("no-wait", "With --message or --stdin: return once the first prompt is handed over, not when its turn ends.", value => options.NoWait = value is not null);
        command.Add("worktree", "Create a git worktree for the fork: a checkout of its own, on a new branch `alta/<name>`.", value => options.Worktree = value is not null);
        command.Add("base=", "Branch or commit a new worktree starts from. Defaults to the commit the project folder is on.", value => options.WorktreeBase = value);
        command.Add("no-worktree", "Work in the project folder, also when the session works in a worktree.", value => options.NoWorktree = value is not null);
        command.Add(async (_, _) => await HandleSessionForkAsync(context, options).ConfigureAwait(false));
        AddHelpText(
            command,
            "The session is left as it is and may be running:",
            "a turn in progress is not part of the fork.",
            "Without `--before` or `--after` the fork has every complete turn.",
            "Without `--message` or `--stdin`, the fork is a stored session: nothing runs in it until it is sent a prompt,",
            "with `alta session send <fork-id> --stdin`.",
            "With `--message` or `--stdin`, the prompt is sent immediately in the new fork (add `--no-wait` to return once handed over).",
            "A fork has no parent unless `--parent` or `--as-child` sets one, also when an agent forks.",
            "When an agent gives a fork a parent (`--parent` or `--as-child`), it becomes a sub-agent reporting back to that parent:",
            "its first request then no longer reads the prompt cache of that session.",
            "The fork works where the session works: its worktree, or the project folder.",
            "`--worktree` gives it a worktree of its own, which starts from a commit,",
            "and `--no-worktree` sends it to the project folder.",
            "Files are not copied or restored: the fork sees the folder as it is now.",
            "Examples:",
            "  `alta session fork` forks the calling session at its last complete turn",
            "  `alta session fork --as-child --message \"Try the alternative approach\"`",
            "  `alta session fork <session-id> --before 4 --title \"Other approach\"`",
            "  `alta session fork <session-id> --after <run-id> --worktree`");
        return command;
    }

    private static Command CreateSessionRewindCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        string? before = null;
        string? after = null;
        var discard = false;
        var command = Leaf("rewind", "Remove a turn of a session and every turn after it.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add("before=", "The first turn to remove: a turn number or a run id from `alta session turns`.", value => before = value);
        command.Add("after=", "The last turn to keep: a turn number or a run id.", value => after = value);
        command.Add("discard", "Do not keep the removed turns in a session of their own. This cannot be undone.", value => discard = value is not null);
        command.Add(async (_, _) => await HandleSessionRewindAsync(context, sessionId, before, after, discard).ConfigureAwait(false));
        AddHelpText(
            command,
            "One of `--before` or `--after` is required.",
            "The session must be idle: no run, no queued prompt, no question or permission",
            "waiting, no background work. A session cannot rewind itself.",
            "Files changed by the removed turns are NOT restored:",
            "only the conversation goes back.",
            "The session as it was before the rewind is kept as a new session,",
            "`<title> (before rewind)`, named by `removedTurnsSessionId`.",
            "With `--discard` it is not kept:",
            "nothing of the removed turns can be found again, and nothing can be undone.",
            "Examples:",
            "  `alta session rewind <session-id> --before 4`",
            "  `alta session rewind <session-id> --after <run-id> --discard`");
        return command;
    }

    private static Command CreateSessionJoinCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var command = Leaf("join", "Return non-blocking context needed to address a target session later.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        command.Add(async (_, _) => await HandleSessionShowAsync(context, sessionId, "alta.session.join").ConfigureAwait(false));
        return command;
    }

    private static Command CreateSessionMessageCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var options = new PromptOptions { MessageKind = "note" };
        var command = Leaf("message", "Send an attributed peer-agent message to a session.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        AddMessageOptions(command, options);
        command.Add("kind=", "Message kind: note, request, handoff, or answer.", value => options.MessageKind = ValidateMessageKind(value));
        command.Add(async (_, _) => await HandleSessionSendAsync(context, sessionId, options, PromptDispatchKind.Message).ConfigureAwait(false));
        AddHelpText(command, "Agent-to-agent messages steer a running recipient and start a new turn when it is idle. If live steering is unsupported, the message is durably queued.");
        return command;
    }

    private static Command CreateSessionRequestCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var options = new PromptOptions { MessageKind = "request" };
        var command = Leaf("request", "Send an attributed peer-agent request to a session.");
        command.Add("<session-id>", "CodeAlta session id.", value => sessionId = value);
        AddMessageOptions(command, options);
        command.Add("reply-requested", "Annotate the request as expecting a reply.", value => options.ReplyRequested = value is not null);
        command.Add(async (_, _) => await HandleSessionSendAsync(context, sessionId, options, PromptDispatchKind.Request).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta session request <session-id> --reply-requested --stdin` for coordinator-to-agent requests.", "Agent-to-agent requests steer a running recipient and start a new turn when it is idle. If live steering is unsupported, the request is durably queued.");
        return command;
    }

    private static Command CreateReminderCommand(AltaCommandContext context)
    {
        var group = Group("reminder", "Create, list, and delete delayed prompt reminders.");
        group.Add(CreateReminderCreateCommand(context));
        group.Add(CreateReminderListCommand(context));
        group.Add(CreateReminderDeleteCommand(context));
        AddHelpText(
            group,
            "Examples: `alta reminder create --duration 60 --content \"Check status\"`; `alta reminder create --duration 300 --repeat 3 --session <session-id> --stdin`; `alta reminder list --all`; `alta reminder delete <reminder-id>`.");
        return group;
    }

    private static Command CreateReminderCreateCommand(AltaCommandContext context)
    {
        var options = new ReminderCreateOptions();
        var command = Leaf("create", "Schedule prompt content to be sent to a session later.");
        command.Add("duration=", "Delay before each firing, in seconds; TimeSpan values such as 00:01:00 are also accepted.", value => options.Duration = value);
        command.Add("content=", "Prompt content to send when the reminder fires. Prefer --stdin for multi-line content.", value => options.Content = value);
        command.Add("stdin", "Read reminder prompt content from stdin.", value => options.UseStdin = value is not null);
        command.Add("session=", "Target CodeAlta session id. Defaults to the caller's current session when available.", value => options.SessionId = value);
        command.Add("session-id=", "Alias for --session.", value => options.SessionId = value);
        command.Add("repeat=", "Number of total firings. Defaults to 1.", value => options.Repeat = value);
        command.Add(async (_, _) => await HandleReminderCreateAsync(context, options).ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta reminder create --duration 60 --content \"Remind me to check tests\"`; use `--session <session-id>` to target another session and `--repeat 10` to fire ten times.");
        return command;
    }

    private static Command CreateReminderListCommand(AltaCommandContext context)
    {
        string? sessionId = null;
        var includeCompleted = false;
        var command = Leaf("list", "List scheduled prompt reminders.");
        command.Add("session=", "Filter by target session id.", value => sessionId = value);
        command.Add("session-id=", "Alias for --session.", value => sessionId = value);
        command.Add("all", "Include completed reminders as well as active reminders.", value => includeCompleted = value is not null);
        command.Add(async (_, _) => await RefuseRemindersToSandboxAsync(context, sessionId, reminderId: null).ConfigureAwait(false)
                                    ?? HandleReminderList(context, await OwnReminderScopeAsync(context, sessionId).ConfigureAwait(false), includeCompleted));
        return command;
    }

    private static Command CreateReminderDeleteCommand(AltaCommandContext context)
    {
        string? reminderId = null;
        var command = Leaf("delete", "Delete a scheduled prompt reminder.");
        command.Add("<reminder-id>", "Reminder id returned by `alta reminder create` or `alta reminder list`.", value => reminderId = value);
        command.Add(async (_, _) => await RefuseRemindersToSandboxAsync(context, sessionId: null, reminderId).ConfigureAwait(false) ?? HandleReminderDelete(context, reminderId));
        return command;
    }

    private static Command CreateSkillCommand(AltaCommandContext context)
    {
        var group = Group("skill", "Discover and activate CodeAlta-managed skills.");
        group.Add(CreateSkillListCommand(context));
        group.Add(CreateSkillShowCommand(context));
        group.Add(CreateSkillActivateCommand(context, "activate"));
        AddHelpText(group,
            "Examples: `alta skill list`; `alta skill show <skill-name>`; `alta skill activate <skill-name>` for your own session; `alta skill activate <skill-name> --session <session-id>` for another one.",
            "Many skills: `alta skill list --query <words>`, `--scope project|user|builtin|plugin` and `--limit <n>` narrow the list; in CodeAlta Desktop, `alta search --kind skill <need>` finds skills by what they do.");
        return group;
    }

    private static Command CreateSkillsAliasCommand(AltaCommandContext context)
    {
        var group = Group("skills", "Compatibility alias for `skill`.");
        group.Add(CreateSkillActivateCommand(context, "activate"));
        return group;
    }

    private static Command CreateSkillsActivateAliasCommand(AltaCommandContext context)
    {
        return CreateSkillActivateCommand(context, "skills_activate");
    }

    private static Command CreateSkillListCommand(AltaCommandContext context)
    {
        string? project = null;
        string? query = null;
        string? scope = null;
        string? limit = null;
        var detailed = false;
        var command = Leaf("list", "List discovered CodeAlta skills.");
        command.Add("project=", "Project id, slug, or path for project-local skill roots.", value => project = value);
        command.Add("detailed", "Emit one detailed metadata record per skill instead of compact skill refs.", value => detailed = value is not null);
        command.Add("query=", "Only the skills whose name, title or description has every word of the text, in any case.", value => query = value);
        command.Add("scope=", "Only the skills of one scope: project, user, builtin or plugin.", value => scope = value);
        command.Add("limit=", $"The most skills: every one for the names, {SkillListDetailedDefaultLimit.ToString(CultureInfo.InvariantCulture)} with `--detailed` when left out.", value => limit = value);
        command.Add(async (_, _) => await HandleSkillListAsync(context, project, detailed, query, scope, limit).ConfigureAwait(false));
        AddHelpText(command,
            "The skills keep the order of the catalog. With `--detailed`, `alta.skill.summary` says the `total` that matched, how many were `returned`, whether the limit cut them (`truncated`), and the command to go on with (`next`).",
            "Many skills: list the names first, then narrow with `--query <words>` or `--scope`, raise `--limit`, or read one with `alta skill show <skill-name>`; in CodeAlta Desktop, `alta search --kind skill <need>` finds skills by what they do.",
            "Examples: `alta skill list`; `alta skill list --query pdf`; `alta skill list --detailed --scope project --limit 20`.");
        return command;
    }

    private static Command CreateSkillShowCommand(AltaCommandContext context)
    {
        string? skillName = null;
        string? project = null;
        var command = Leaf("show", "Show one skill descriptor and content metadata.");
        command.Add("<skill-name>", "Skill name.", value => skillName = value);
        command.Add("project=", "Project id, slug, or path for project-local skill roots.", value => project = value);
        command.Add(async (_, _) => await HandleSkillShowAsync(context, skillName, project).ConfigureAwait(false));
        return command;
    }

    private static Command CreateSkillActivateCommand(AltaCommandContext context, string name)
    {
        string? skillName = null;
        string? sessionId = null;
        var command = Leaf(name, name == "skills_activate" ? "Compatibility skill activation command." : "Activate a CodeAlta-managed skill for a session.");
        command.Add("<skill-name>", "Skill name.", value => skillName = value);
        command.Add("session=", "Target session id. Defaults to the calling session.", value => sessionId = value);
        command.Add(async (_, _) => await HandleSkillActivateAsync(context, skillName, sessionId).ConfigureAwait(false));
        return command;
    }

    private static Command CreateToolCommand(AltaCommandContext context)
    {
        var group = Group("tool", "Inspect alta live-tool status, policies, and capabilities.");
        var capability = Group("capability", "Inspect alta capability metadata.");
        capability.Add(CreateToolCapabilityListCommand(context));
        group.Add(CreateToolStatusCommand(context));
        group.Add(CreateToolListCommand(context));
        group.Add(capability);
        AddHelpText(group, "Examples: `alta tool status`; `alta tool capability list` to see host/runtime/provider/plugin availability as JSONL.");
        return group;
    }

    private static Command CreateToolStatusCommand(AltaCommandContext context)
    {
        var command = Leaf("status", "Show live-tool availability and caller/output context.");
        command.Add((_, _) =>
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.tool.status",
                version = 1,
                correlationId = context.CorrelationId,
                available = true,
                inProcess = true,
                caller = context.Caller,
                cwd = context.Cwd,
                maxOutputRecords = context.MaxOutputRecords,
                maxOutputBytes = context.MaxOutputBytes,
            });
            return ValueTask.FromResult(AltaExitCodes.Success);
        });
        return command;
    }

    private static Command CreateToolListCommand(AltaCommandContext context)
    {
        var detailed = false;
        var command = Leaf("list", "List built-in alta command policy entries.");
        command.Add("detailed", "Emit one detailed policy record per command instead of the compact paths/classification record.", value => detailed = value is not null);
        command.Add((_, _) =>
        {
            var policies = GetEffectivePolicies(context);
            if (!detailed)
            {
                WriteToolPaths(context, policies);
                return ValueTask.FromResult(AltaExitCodes.Success);
            }

            foreach (var policy in policies.OrderBy(static policy => policy.Path, StringComparer.OrdinalIgnoreCase))
            {
                WritePolicy(context, "alta.tool.item", policy);
            }

            WriteSummary(context, "alta.tool.summary", policies.Count, truncated: false);
            return ValueTask.FromResult(AltaExitCodes.Success);
        });
        return command;
    }

    private static Command CreateToolCapabilityListCommand(AltaCommandContext context)
    {
        var detailed = false;
        var command = Leaf("list", "List command capability classifications.");
        command.Add("detailed", "Emit legacy per-command/runtime/provider/plugin capability records instead of one compact aggregate record.", value => detailed = value is not null);
        command.Add((_, _) =>
        {
            var policies = GetEffectivePolicies(context);
            if (!detailed)
            {
                WriteToolCapabilities(context, policies);
                return ValueTask.FromResult(AltaExitCodes.Success);
            }

            var recordCount = 0;
            foreach (var policy in policies.OrderBy(static policy => policy.Path, StringComparer.OrdinalIgnoreCase))
            {
                WritePolicy(context, "alta.tool.capability", policy);
                recordCount++;
            }

            recordCount += WriteRuntimeCapabilities(context);
            recordCount += WriteProviderCapabilities(context);
            recordCount += WritePluginCapabilities(context, policies);
            WriteSummary(context, "alta.tool.capability.summary", recordCount, truncated: false);
            return ValueTask.FromResult(AltaExitCodes.Success);
        });
        return command;
    }

    private static int WriteRuntimeCapabilities(AltaCommandContext context)
    {
        var capabilities = GetRuntimeCapabilities(context);

        foreach (var capability in capabilities)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.tool.runtimeCapability",
                version = 1,
                correlationId = context.CorrelationId,
                capability = capability.Capability,
                capability.Available,
            });
        }

        return capabilities.Length;
    }

    private static int WriteProviderCapabilities(AltaCommandContext context)
    {
        var capabilities = GetProviderCapabilities(context);

        foreach (var capability in capabilities)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                // Compatibility: keep the legacy JSONL record type stable for live-tool clients.
                type = "alta.tool.backendCapability",
                version = 1,
                correlationId = context.CorrelationId,
                providerKey = capability.ProviderKey,
                ProviderId = capability.ProviderId,
                capability.Registered,
                capability.Configured,
                capability.SupportsAltaSessionTool,
            });
        }

        return capabilities.Length;
    }

    private static (string Capability, bool Available)[] GetRuntimeCapabilities(AltaCommandContext context) =>
    [
        ("catalog.project", context.Services.Get<ProjectCatalog>() is not null),
        ("catalog.session", context.Services.Get<SessionViewCatalog>() is not null),
        ("catalog.skill", context.Services.Get<SkillCatalog>() is not null),
        ("runtime.workSession", context.Services.Get<SessionRuntimeService>() is not null),
        ("providers.agentHub", context.Services.Get<AgentHub>() is not null),
        ("plugins.altaCatalog", context.Services.Get<IAltaPluginCatalog>() is not null),
        ("sessionTool.providerPolicy", context.Services.Get<IAltaSessionToolProviderPolicy>() is not null),
    ];

    private static ProviderCapability[] GetProviderCapabilities(AltaCommandContext context)
    {
        var descriptors = GetProviderDescriptors(context);
        var policy = context.Services.Get<IAltaSessionToolProviderPolicy>();
        return GetProviderProviderIds(context, descriptors)
            .Select(ProviderId => new ProviderCapability(
                ProviderId.Value,
                ProviderId.Value,
                descriptors.Any(descriptor => string.Equals(descriptor.ProviderId.Value, ProviderId.Value, StringComparison.OrdinalIgnoreCase)),
                descriptors.Any(descriptor => string.Equals(descriptor.ProviderId.Value, ProviderId.Value, StringComparison.OrdinalIgnoreCase)),
                policy?.SupportsAltaSessionTool(ProviderId.Value) ?? true))
            .ToArray();
    }

    private static ModelProviderId[] GetProviderProviderIds(AltaCommandContext context, IReadOnlyList<ModelProviderDescriptor> descriptors)
    {
        var ProviderIds = descriptors.Select(static descriptor => new ModelProviderId(descriptor.ProviderId.Value)).ToList();
        return ProviderIds.OrderBy(static id => id.Value, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static int WritePluginCapabilities(AltaCommandContext context, IReadOnlyList<AltaCommandPolicy> policies)
    {
        var capability = GetPluginCapability(context, policies);
        if (capability is null)
        {
            return 0;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.tool.pluginCapability",
            version = 1,
            correlationId = context.CorrelationId,
            capability.Available,
            capability.PluginCount,
            capability.PluginCommandCount,
        });
        return 1;
    }

    private static PluginCapability? GetPluginCapability(AltaCommandContext context, IReadOnlyList<AltaCommandPolicy> policies)
    {
        if (context.Services.Get<IAltaPluginCatalog>() is not { } catalog)
        {
            return null;
        }

        if (context.RestrictPlugins) return null;
        var plugins = catalog.ListPlugins();
        var builtInPolicyPaths = new HashSet<string>(PoliciesFor(context).Select(static policy => policy.Path), StringComparer.OrdinalIgnoreCase);
        var pluginCommandCount = policies.Count(policy => !builtInPolicyPaths.Contains(policy.Path));
        return new PluginCapability(true, plugins.Count, pluginCommandCount);
    }

    private static Command CreateProviderCommand(AltaCommandContext context)
    {
        var group = Group("provider", "Inspect registered providers, and test them again.");
        var model = Group("model", "Inspect provider models, and read them again.");
        model.Add(CreateModelListCommand(context, providerGroupAlias: true));
        model.Add(CreateProviderModelRefreshCommand(context));
        group.Add(CreateProviderListCommand(context));
        if (context.Services.Get<IPluginProviderService>() is { } providers)
            group.Add(CreateProviderUsageCommand(context, providers));
        group.Add(CreateProviderRefreshCommand(context));
        group.Add(model);
        return group;
    }

    private static Command CreateProviderRefreshCommand(AltaCommandContext context)
    {
        string? provider = null;
        var command = Leaf("refresh", "Read the providers of the configuration again and test them, as Save and apply then Test selected provider do in Settings > Providers.");
        command.Add("<provider-id>?", "Only test this provider; every enabled provider otherwise.", value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                provider = value;
            }
        });
        command.Add("provider=", "Only test this provider.", value => provider = value);
        command.Add(async (_, _) => await HandleProviderRefreshAsync(context, provider).ConfigureAwait(false));
        AddHelpText(
            command,
            "Use it once the configuration (`config.toml`) changed, the CLI or the agent of a provider was updated, or its account signed in: the providers are registered again as the configuration gives them, each with a new runtime, then tested. Sessions that run go on.",
            "altanode applies the providers changed in its configuration; a host that does not read the configuration again (altacli, CodeAlta TUI) only tests the providers it has: `configurationApplied` of the summary says which.",
            "Writes one `alta.provider.state` record per provider tested (availability, ready, modelCount, statusMessage), then an `alta.provider.refreshed` summary.",
            "Examples: `alta provider refresh`; `alta provider refresh copilot`.");
        return command;
    }

    private static Command CreateProviderModelRefreshCommand(AltaCommandContext context)
    {
        var options = new ModelListOptions { Refresh = true };
        var command = Leaf("refresh", "Ask the providers for their models again, then list them as `alta provider model list` does.");
        AddModelListOptions(command, options);
        command.Add(async (_, _) => await HandleModelListAsync(context, options).ConfigureAwait(false));
        AddHelpText(
            command,
            "Use it when a provider has new models (a model released, a local server that loaded another one): the provider is asked again, without reading the configuration again.",
            "Examples: `alta provider model refresh --provider copilot`; `alta provider model refresh --provider anthropic --detailed`.");
        return command;
    }

    private static Command CreateProviderListCommand(AltaCommandContext context)
    {
        var detailed = false;
        var command = Leaf("list", "List registered provider ids.");
        command.Add("detailed", "Emit metadata per provider, including favorite when known. This does not query subscriptions.", value => detailed = value is not null);
        command.Add(async (_, _) => await HandleProviderListAsync(context, detailed).ConfigureAwait(false));
        return command;
    }

    private static Command CreateModelCommand(AltaCommandContext context)
    {
        var group = Group("model", "Inspect and resolve provider model selections.");
        group.Add(CreateModelListCommand(context, providerGroupAlias: false));
        group.Add(CreateModelShowCommand(context));
        group.Add(CreateModelResolveCommand(context));
        group.Add(CreateModelTiersCommand(context));
        AddHelpText(group, "Examples: `alta model list --provider codex`; `alta model resolve --same-model-as <session-id> --reasoning low`.");
        return group;
    }

    private static Command CreateModelListCommand(AltaCommandContext context, bool providerGroupAlias)
    {
        var options = new ModelListOptions();
        var command = Leaf("list", providerGroupAlias ? "List models for registered providers." : "List models for registered providers.");
        AddModelListOptions(command, options);
        command.Add(async (_, _) => await HandleModelListAsync(context, options).ConfigureAwait(false));
        AddHelpText(command, "Examples: `alta model list --provider anthropic --contains sonnet`; `alta model list --provider codex --reasoning low`; `alta model list --provider anthropic --detailed`.");
        return command;
    }

    private static void AddModelListOptions(Command command, ModelListOptions options)
    {
        command.Add("provider=", "Provider id filter.", value => options.Provider = value);
        command.Add("contains=", "Substring filter over model id, display name, and model ref.", value => options.Contains = value);
        command.Add("reasoning=", "Only include models supporting this reasoning effort.", value => options.ReasoningEffort = ParseReasoningOption(value));
        command.Add("supports-tools", "Only include models that report tool-call support.", value => options.SupportsTools = value is not null);
        command.Add("detailed", "Emit one detailed metadata record per model instead of the compact modelRefs array.", value => options.Detailed = value is not null);
        command.Add("refs", "Compatibility alias for the default compact modelRefs array.", _ => { });
    }

    private static Command CreateModelShowCommand(AltaCommandContext context)
    {
        string? modelRef = null;
        var command = Leaf("show", "Show one model by compact model ref.");
        command.Add("<model-ref>?", "Model ref: provider:model[@reasoning].", value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                modelRef = value;
            }
        });
        command.Add("model-ref=", "Model ref: provider:model[@reasoning].", value => modelRef = value);
        command.Add(async (_, _) => await HandleModelShowAsync(context, modelRef).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta model show --model-ref copilot:claude-sonnet-4.6@low`.");
        return command;
    }

    private static Command CreateModelResolveCommand(AltaCommandContext context)
    {
        var options = new AltaModelSelectionOptions();
        string? space = null;
        var command = Leaf("resolve", "Resolve model selection using session-create precedence rules.");
        AddModelSelectionOptions(command, options);
        command.Add("space=", "Space of the new session.", value => space = value);
        command.Add(async (_, _) => await HandleModelResolveAsync(context, options, space).ConfigureAwait(false));
        return command;
    }

    private static Command CreatePromptCommand(AltaCommandContext context)
    {
        var group = Group("prompt", "List, inspect, and manage file-backed agent or system prompts.");
        group.Add(CreatePromptListCommand(context));
        group.Add(CreatePromptShowCommand(context));
        group.Add(CreatePromptCreateCommand(context));
        group.Add(CreatePromptEditCommand(context));
        AddHelpText(
            group,
            "Agent prompts live under prompts/agents/*.prompt.md and can choose a system prompt. System prompts live under prompts/system/*.system-prompt.md. Same-id files replace lower-precedence prompts by default; frontmatter `mode: append` appends instead.",
            "Default target is agent prompts; add `--system` for system prompts. `--scope` accepts global, project, builtin, or all and defaults to all.",
            "LLM workflow: run `alta prompt list` to find an agent prompt-id, optionally `alta prompt show <prompt-id>`, then use it with `alta session set_agent --prompt-id <prompt-id>` or one send via `alta session send <session-id> --prompt-id <prompt-id> ...`.",
            "Examples:",
            "  `alta prompt list --scope all`",
            "  `alta prompt list --system --verbose --scope project`",
            "  `alta prompt show default`",
            "  `alta prompt create reviewer --scope project --name Reviewer --stdin`",
            "  `alta prompt edit my-prompt --scope global` (returns path; add `--stdin` to replace file content)");
        return group;
    }

    private static Command CreatePromptListCommand(AltaCommandContext context)
    {
        var options = new PromptManagementOptions();
        var command = Leaf("list", "Progressively list prompts as JSONL records with prompt-id/id, name, description, source, and scope.");
        AddPromptManagementOptions(command, options, includeVerbose: true, includeContentInput: false);
        command.Add(async (_, _) => await HandlePromptListAsync(context, options).ConfigureAwait(false));
        AddHelpText(command, "Each matching prompt is emitted as one `alta.prompt` record for progressive consumption. Add `--verbose` to include full prompt content.");
        return command;
    }

    private static Command CreatePromptShowCommand(AltaCommandContext context)
    {
        string? promptId = null;
        var options = new PromptManagementOptions { Verbose = true };
        var command = Leaf("show", "Show one prompt by prompt-id/id, including full content.");
        command.Add("<prompt-id>", "Prompt id from `alta prompt list`, for example `default`.", value => promptId = value);
        AddPromptManagementOptions(command, options, includeVerbose: false, includeContentInput: false);
        command.Add(async (_, _) => await HandlePromptShowAsync(context, promptId, options).ConfigureAwait(false));
        return command;
    }

    private static Command CreatePromptCreateCommand(AltaCommandContext context)
    {
        string? promptId = null;
        var options = new PromptManagementOptions { Scope = "global" };
        var command = Leaf("create", "Create a complete global/project agent or system prompt file without overwriting an existing file.");
        command.Add("<prompt-id>", "Prompt id/file stem to create. Do not include directory separators or file suffixes.", value => promptId = value);
        AddPromptManagementOptions(command, options, includeVerbose: false, includeContentInput: true);
        command.Add("name=", "Display name for an agent prompt; defaults to the prompt id. For --system, optional metadata name.", value => options.Name = value);
        command.Add("description=", "Optional prompt description metadata.", value => options.Description = value);
        command.Add("system-prompt-id=", "System prompt id selected by an agent prompt. Defaults to `default`. Ignored with --system.", value => options.SystemPromptId = value);
        command.Add(async (_, _) => await HandlePromptCreateAsync(context, promptId, options).ConfigureAwait(false));
        AddHelpText(command, "Create requires --content or --stdin for the prompt body. Agent prompts write required frontmatter automatically; system prompts write optional name/description frontmatter when provided. Use `alta prompt edit` to replace an existing file.");
        return command;
    }

    private static Command CreatePromptEditCommand(AltaCommandContext context)
    {
        string? promptId = null;
        var options = new PromptManagementOptions { Scope = "global" };
        var command = Leaf("edit", "Return or update the editable global/project prompt file path.");
        command.Add("<prompt-id>", "Prompt id/file stem to edit or create.", value => promptId = value);
        AddPromptManagementOptions(command, options, includeVerbose: false, includeContentInput: true);
        command.Add(async (_, _) => await HandlePromptEditAsync(context, promptId, options).ConfigureAwait(false));
        AddHelpText(command, "Without `--content`/`--stdin`, returns the exact path an external editor should open. With content input, replaces that file. Built-in/all scopes are read-only and invalid for edit.");
        return command;
    }

    private static void AddPromptManagementOptions(Command command, PromptManagementOptions options, bool includeVerbose, bool includeContentInput)
    {
        command.Add("scope=", "Prompt source scope: global, project, builtin, or all. List/show default all; edit default global and only allows global/project.", value => options.Scope = ValidatePromptScope(value));
        command.Add("project=", "Project id, slug, or path for project-local prompts. Defaults to caller project, matching cwd catalog project, or cwd.", value => options.Project = value);
        command.Add("system", "Target system prompts under system/*.system-prompt.md. Omit for agent prompts under agents/*.prompt.md.", value => options.System = value is not null);
        if (includeVerbose)
        {
            command.Add("verbose", "Include full prompt content/body in prompt records.", value => options.Verbose = value is not null);
        }

        if (includeContentInput)
        {
            command.Add("content=", "Replacement file content. Prefer --stdin for multi-line prompt files.", value => options.Content = value);
            command.Add("stdin", "Read replacement file content from stdin.", value => options.UseStdin = value is not null);
        }
    }

    private static Command Group(string name, string description)
    {
        var command = new Command(name, description)
        {
            new CommandUsage(),
            new HelpOption(),
        };
        return command;
    }

    private static Command Leaf(string name, string description)
    {
        var command = new Command(name, description)
        {
            new CommandUsage(),
            new HelpOption(),
        };
        return command;
    }

    private static void AddHelpText(Command command, params string[] lines)
    {
        command.Add("");
        foreach (var line in lines)
        {
            command.Add(line);
        }
    }

    private static string EscapeHelpText(string text)
        => text.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);

    private static void AddMessageOptions(Command command, PromptOptions options)
    {
        command.Add("message=", "Prompt/message text.", value => options.Message = value);
        command.Add("stdin", "Read prompt/message text from stdin.", value => options.UseStdin = value is not null);
    }

    private static void AddModelSelectionOptions(Command command, AltaModelSelectionOptions options)
    {
        command.Add("model-ref=", "Compact model ref provider:model[@reasoning].", value => options.ModelRef = value);
        command.Add("same-model-as=", "Inherit model selection from a session id.", value => options.SameModelAsSessionId = value);
        command.Add("provider=", "Provider id.", value => options.ProviderKey = value);
        command.Add("model=", "Model id.", value => options.ModelId = value);
        command.Add("reasoning=", "Reasoning effort: minimal, low, medium, high, xhigh, max, persistent, or none.", value => options.ReasoningEffort = ParseReasoningOption(value));
        command.Add("prompt-id=", "Agent prompt id from `alta prompt list`. Defaults to `default` for new sessions.", value => options.PromptId = value);
        command.Add("tier=", "Tier of models from the settings: complex, standard, quick or a tier of your own. Takes its first ready model.", value => options.Tier = ParseTierOption(value));
    }

    private static ModelTier ParseTierOption(string? value)
        => ModelTier.TryParse(value, out var tier) ? tier : throw new CommandOptionException(
            $"Tier '{value}' is not valid. Use complex, standard, quick or a tier of your own.",
            "--tier");

    private static AgentReasoningEffort? ParseReasoningOption(string? value)
    {
        if (AltaModelRef.TryParseReasoning(value, out var reasoning))
        {
            return reasoning;
        }

        throw new CommandOptionException(
            $"Reasoning effort '{value}' is not valid. Use minimal, low, medium, high, xhigh, max, persistent, or none.",
            "--reasoning");
    }

    private static string? ValidateState(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "running" or "idle" or "inactive" or "archived" or "all"
            ? normalized
            : throw new CommandOptionException("State must be running, idle, inactive, archived, or all.", "--state");
    }

    private static string? ValidatePromptScope(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "global" or "project" or "builtin" or "all"
            ? normalized
            : throw new CommandOptionException("Prompt scope must be global, project, builtin, or all.", "--scope");
    }

    private static string? ValidateMessageKind(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "note" or "request" or "handoff" or "answer"
            ? normalized
            : throw new CommandOptionException("Message kind must be note, request, handoff, or answer.", "--kind");
    }

    private static async ValueTask<int> HandleSessionCurrentAsync(AltaCommandContext context)
    {
        if (string.IsNullOrWhiteSpace(context.Caller.SourceSessionId))
        {
            return UsageError(context, "usage.missingCurrentSession", "No current session id is available for this caller.", "alta session current");
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.current",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = context.Caller.SourceSessionId,
            sourceSessionId = context.Caller.SourceSessionId,
            sourceProjectId = context.Caller.SourceProjectId,
            sourceAgentId = context.Caller.SourceAgentId,
            callerKind = context.Caller.Kind,
            worktreeDirectory = await GetSessionWorktreeAsync(context, context.Caller.SourceSessionId).ConfigureAwait(false),
        });
        return AltaExitCodes.Success;
    }

    // The git worktree a session works in, or null: for one that works in the folder of its project, and when no runtime can say.
    private static async Task<string?> GetSessionWorktreeAsync(AltaCommandContext context, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || context.Services.Get<SessionRuntimeService>() is not { } runtime)
        {
            return null;
        }

        try
        {
            return await runtime.GetSessionWorktreeAsync(sessionId.Trim(), context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    // The worktrees of the host, or ones made for this command over the catalog of the host.
    private static GitWorktreeService? GetWorktrees(AltaCommandContext context)
        => context.Services.Get<GitWorktreeService>()
            ?? (context.Services.Get<CatalogOptions>() is { } options ? new GitWorktreeService(options, new CodeAltaConfigStore(options)) : null);

    private static async ValueTask<int> HandleAskAsync(AltaCommandContext context, string? sessionId, bool useStdin)
    {
        if (!useStdin)
        {
            return UsageError(context, "usage.missingStdin", "Ask requires a JSON payload via --stdin.", "alta ask");
        }

        var targetSessionId = FirstNonEmpty(sessionId, context.Caller.SourceSessionId);
        if (string.IsNullOrWhiteSpace(targetSessionId) || (string.IsNullOrWhiteSpace(sessionId) && !string.Equals(context.Caller.Kind, "agent", StringComparison.OrdinalIgnoreCase)))
        {
            return UsageError(context, "usage.missingSession", "A target session id is required outside a session caller. Use --session <session-id>.", "alta ask");
        }

        context.ClaimSessionWork(targetSessionId);
        // The answer goes to the session the question is asked for: a sandboxed session asks for itself and the
        // sessions of its sandbox alone.
        if (!IsCaller(context, targetSessionId) && await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is not null
            && await ResolveSessionInfoAsync(context, targetSessionId).ConfigureAwait(false) is { ExitCode: not AltaExitCodes.Success } refused)
        {
            return refused.ExitCode;
        }

        if (!TryGetAskService(context, out var askService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var stdin = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(stdin))
        {
            return UsageError(context, "usage.missingPayload", "Ask requires a non-empty JSON payload on stdin.", "alta ask");
        }

        AltaAskRequest? request;
        try
        {
            // A file to review is a review: `alta review request file`, which also takes questions.
            using (var document = JsonDocument.Parse(stdin))
            {
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && (document.RootElement.TryGetProperty("file", out _) || document.RootElement.TryGetProperty("review", out _)))
                {
                    return UsageError(context, "ask.fileMoved",
                        "`alta ask` only asks questions. To have the user review a file (a plan) or the changes, run `alta review request file <path> --stdin` or `alta review request changes`, with the same questions on stdin.",
                        "alta review request");
                }
            }

            request = JsonSerializer.Deserialize(stdin, AltaAskJsonSerializerContext.Default.AltaAskRequest);
        }
        catch (JsonException ex)
        {
            return UsageError(context, "usage.invalidJson", $"Ask payload is not valid JSON: {ex.Message}", "alta ask");
        }

        if (request is null)
        {
            return UsageError(context, "usage.invalidPayload", "Ask payload must be a JSON object.", "alta ask");
        }

        AltaAskRequest normalized;
        try
        {
            normalized = AltaAskValidator.ValidateAndNormalize(request);
        }
        catch (ArgumentException ex)
        {
            return UsageError(context, "usage.invalidPayload", ex.Message, "alta ask");
        }

        var result = await context.ObserveOriginalAsync(askService.QueueAsync(normalized, targetSessionId, context.Caller, context.CancellationToken)).ConfigureAwait(false);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.ask.queued",
            version = 1,
            correlationId = context.CorrelationId,
            result.AskId,
            result.SessionId,
            queued = true,
            shouldYield = true,
            recommendedAction = "stop",
            activeWaitAllowed = false,
            shouldPoll = false,
            nextStep = AskNextStep,
        });
        foreach (var error in result.NotificationErrors)
        {
            AltaJsonlWriter.WriteWarning(context.Stderr, context.CorrelationId, "ask.notificationFailed", $"Ask '{result.AskId}' was queued, but notification failed: {error}");
        }

        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleProjectListAsync(AltaCommandContext context, bool includeArchived, bool detailed, string? spaceRef, bool all,
        string? labelRef = null, bool direct = false, string? parentRef = null, bool declared = false)
    {
        if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        ProjectDescriptor? parent = null;
        if (NormalizeOptionalText(parentRef) is { } parentText)
        {
            parent = await ResolveProjectAsync(catalog, parentText, context, includeArchived: true).ConfigureAwait(false);
            if (parent is null)
            {
                return NotFound(context, "project.notFound", $"Project '{parentText}' was not found.");
            }

            // The sub-projects of a repository are in its spaces: all of them unless a space is asked.
            all |= NormalizeOptionalText(spaceRef) is null;
        }

        var (space, exitCode) = await ResolveProjectListSpaceAsync(context, spaceRef, all).ConfigureAwait(false);
        if (exitCode != AltaExitCodes.Success)
        {
            return exitCode;
        }

        var (labels, labelExit) = await ResolveProjectListLabelAsync(context, labelRef, direct).ConfigureAwait(false);
        if (labelExit != AltaExitCodes.Success)
        {
            return labelExit;
        }

        var spaceId = space?.Id ?? SpaceDescriptor.DefaultId;
        var projects = await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false);
        var filtered = projects
            .Where(project => (includeArchived || !project.Archived) && (space is null || project.Spaces.Contains(space.Id, StringComparer.Ordinal))
                && (labels is null || ProjectLabelIds(project).Any(labels.Contains))
                && (parent is null || string.Equals(project.ParentId, parent.Id, StringComparison.OrdinalIgnoreCase))
                && (!declared || project is { IsSubProject: true, Installed: false }))
            .OrderBy(static project => project.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!detailed)
        {
            WriteProjectRefs(context, filtered, spaceId);
            return AltaExitCodes.Success;
        }

        foreach (var project in filtered)
        {
            WriteProject(context, "alta.project.item", project);
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.project.summary",
            version = 1,
            correlationId = context.CorrelationId,
            count = filtered.Length,
            truncated = false,
            spaceId,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleProjectShowAsync(AltaCommandContext context, string? reference)
    {
        if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (string.IsNullOrWhiteSpace(reference))
        {
            return UsageError(context, "usage.missingProject", "Project reference is required.", "alta project show");
        }

        var project = await ResolveProjectAsync(catalog, reference, context, includeArchived: true).ConfigureAwait(false);
        if (project is null)
        {
            return NotFound(context, "project.notFound", $"Project '{reference}' was not found.");
        }

        var record = ProjectRecord(context, "alta.project.detail", project);
        // A repository names its sub-projects; a sub-project names its repository.
        var projects = await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false);
        if (project.ParentId is { } parentId && projects.FirstOrDefault(candidate => candidate.Id == parentId) is { } repository)
        {
            record["repository"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["projectId"] = repository.Id,
                ["slug"] = repository.Slug,
                ["displayName"] = repository.DisplayName,
                ["projectPath"] = repository.ProjectPath,
            };
            // Its repository is a sub-project too (a nested map): the repositories above it, the nearest first.
            if (project.OuterRepositories.Count > 0)
            {
                record["outerRepositories"] = project.OuterRepositories.Select(static outer => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["projectId"] = outer.Id,
                    ["slug"] = outer.Slug,
                    ["displayName"] = outer.Name,
                    ["projectPath"] = outer.Path,
                }).ToArray();
            }
        }

        var subProjects = projects.Where(candidate => candidate.ParentId == project.Id).OrderBy(static candidate => candidate.SubPath, StringComparer.Ordinal).ToArray();
        if (subProjects.Length > 0 || File.Exists(ProjectManifest.PathOf(project.ProjectPath)))
        {
            record["manifestPath"] = ProjectManifest.PathOf(project.ProjectPath);
            record["subProjects"] = subProjects.Take(500).Select(static sub => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["projectId"] = sub.Id,
                ["slug"] = sub.Slug,
                ["displayName"] = sub.DisplayName,
                ["subPath"] = sub.SubPath,
                ["key"] = sub.DeclaredKey,
                ["archived"] = sub.Archived,
            }).ToArray();
            record["subProjectCount"] = subProjects.Length;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, record);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleProjectResolveAsync(AltaCommandContext context, string? path)
    {
        if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var resolvedPath = ResolvePath(context, path ?? context.Cwd ?? Environment.CurrentDirectory);
        var project = await catalog.GetByPathAsync(resolvedPath, context.CancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return NotFound(context, "project.notFound", $"No catalog project matches path '{resolvedPath}'.");
        }

        WriteProject(context, "alta.project.resolution", project);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleProjectUpsertAsync(AltaCommandContext context, string? path)
    {
        if (await RefuseSettingsChangeAsync(context, "add a project").ConfigureAwait(false) is { } settingsRefused)
        {
            return settingsRefused;
        }

        if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return UsageError(context, "usage.missingPath", "Project path is required.", "alta project upsert");
        }

        var resolvedPath = ResolvePath(context, path);
        if (!Directory.Exists(resolvedPath))
        {
            return NotFound(context, "project.pathNotFound", $"Project path '{resolvedPath}' does not exist.");
        }

        var project = await catalog.UpsertFromPathAsync(resolvedPath, ProjectOrigins.AltaUpsert, context.CancellationToken).ConfigureAwait(false);
        WriteProject(context, "alta.project.upserted", project);
        NotifySpacesChanged(context);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionListAsync(
        AltaCommandContext context,
        string? projectFilter,
        IReadOnlyList<string> spaceFilters,
        string? stateFilter,
        string? providerFilter,
        int limit,
        bool includeMetrics,
        bool includeArchived = false,
        IReadOnlyList<string>? labelFilter = null,
        IReadOnlySet<string>? ids = null)
    {
        if (limit <= 0)
        {
            return UsageError(context, "usage.invalidLimit", "--limit must be a positive integer.", "alta session list");
        }

        var (labelIds, labelExit) = await ResolveSessionListLabelsAsync(context, labelFilter ?? []).ConfigureAwait(false);
        if (labelExit != AltaExitCodes.Success)
        {
            return labelExit;
        }

        var selected = ids is { Count: > 0 } ? await TryResolveSessionInfosAsync(context, [.. ids], skipMissing: true, includeActivity: false).ConfigureAwait(false) : null;
        var infos = selected ?? await LoadSessionInfosAsync(context, includeActivity: false).ConfigureAwait(false);
        if (infos is null)
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        ProjectDescriptor? project = null;
        if (!string.IsNullOrWhiteSpace(projectFilter))
        {
            if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
            {
                return AltaExitCodes.ServiceUnavailable;
            }

            project = await ResolveProjectAsync(catalog, projectFilter, context, includeArchived: true).ConfigureAwait(false);
            if (project is null)
            {
                return NotFound(context, "project.notFound", $"Project '{projectFilter}' was not found.");
            }
        }

        Func<AltaSessionInfo, bool> inSpace = static _ => true;
        if (spaceFilters.Count > 0)
        {
            if (!context.TryGetRequired<SpaceCatalog>(nameof(SpaceCatalog), out var spaceCatalog))
            {
                return AltaExitCodes.ServiceUnavailable;
            }

            var spaceIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var spaceFilter in spaceFilters)
            {
                var (space, exitCode) = await ResolveSpaceAsync(context, spaceCatalog, spaceFilter, "alta session list").ConfigureAwait(false);
                if (space is null) return exitCode;
                spaceIds.Add(space.Id);
            }

            var spaces = await spaceCatalog.LoadAsync(context.CancellationToken).ConfigureAwait(false);
            var projects = (await spaceCatalog.Projects.LoadAsync(context.CancellationToken).ConfigureAwait(false))
                .ToDictionary(static value => value.Id, StringComparer.OrdinalIgnoreCase);
            inSpace = info => SpaceCatalog.SessionSpaces(info.Session.SpaceId,
                info.Session.Kind == SessionViewKind.GlobalSession || info.Session.ProjectRef is null ? null : projects.GetValueOrDefault(info.Session.ProjectRef), spaces)
                .Any(spaceIds.Contains);
        }

        includeArchived = includeArchived || string.Equals(stateFilter, "archived", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stateFilter, "all", StringComparison.OrdinalIgnoreCase);
        // The listing says whether a session is archived, not whether it runs: the runtime is asked that for the sessions
        // a state filter reads and for those written.
        IReadOnlyList<AltaSessionInfo> candidates = infos
            .Where(info => ids is not { Count: > 0 } || ids.Contains(info.Session.SessionId))
            .Where(info => project is null || string.Equals(info.Session.ProjectRef, project.Id, StringComparison.OrdinalIgnoreCase))
            .Where(inSpace)
            .Where(info => string.IsNullOrWhiteSpace(providerFilter) || string.Equals(info.Session.ProviderId, providerFilter, StringComparison.OrdinalIgnoreCase))
            .Where(info => includeArchived || !string.Equals(info.State, "archived", StringComparison.OrdinalIgnoreCase))
            .Where(info => labelIds is null || info.Labels.Any(labelIds.Contains))
            .ToArray();
        if (!string.IsNullOrWhiteSpace(stateFilter) && !string.Equals(stateFilter, "all", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(stateFilter, "archived", StringComparison.OrdinalIgnoreCase))
        {
            candidates = await CompleteActivityAsync(context, candidates).ConfigureAwait(false);
        }

        var filtered = candidates
            .Where(info => string.IsNullOrWhiteSpace(stateFilter) || string.Equals(stateFilter, "all", StringComparison.OrdinalIgnoreCase) || string.Equals(info.State, stateFilter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static info => info.Session.LastActiveAt)
            .ThenBy(static info => info.Session.Title, StringComparer.OrdinalIgnoreCase)
            .Take(limit + 1)
            .ToArray();

        var truncated = filtered.Length > limit;
        var emitted = await CompleteActivityAsync(context, truncated ? filtered.Take(limit).ToArray() : filtered).ConfigureAwait(false);
        var metricsBySessionId = includeMetrics
            ? await BuildCompactMetricsForListAsync(context, emitted).ConfigureAwait(false)
            : null;
        var sandboxes = await SessionSandboxRecordsAsync(context, emitted).ConfigureAwait(false);
        for (var index = 0; index < emitted.Count; index++)
        {
            var info = emitted[index];
            SessionMetrics? metrics = null;
            metricsBySessionId?.TryGetValue(info.Session.SessionId, out metrics);
            WriteSession(context, "alta.session.item", info, includeChildren: false, infos, metrics, sandboxes?[index]);
        }

        WriteSummary(context, "alta.session.summary", emitted.Count, truncated);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionShowAsync(AltaCommandContext context, string? sessionId, string recordType)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session info");
        }

        // The status of a session of another machine is the one that machine writes.
        if (recordType == "alta.session.status" && context.Services.Get<SessionRuntimeService>() is { } runtime
            && await RemoteSessionsOfAsync(context, runtime, sessionId.Trim()).ConfigureAwait(false) is { } remote)
        {
            return await HandleRemoteSessionReadAsync(context, runtime, remote, new RemoteSessionReadRequest(sessionId.Trim(), "session.status")).ConfigureAwait(false);
        }

        // With its last state: the record says how many prompts wait in its queue, also for a session that is attached.
        var infoResult = await ResolveSessionInfoAsync(context, sessionId, includeLocalState: true, includeChildren: true).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var info = infoResult.Info!;

        var metrics = recordType is "alta.session.info" or "alta.session.detail"
            ? await BuildCompactMetricsAsync(context, info).ConfigureAwait(false)
            : null;
        WriteSession(context, recordType, info, includeChildren: true, infoResult.Infos, metrics, await SessionSandboxRecordAsync(context, info.Session.SessionId).ConfigureAwait(false),
            recordType is "alta.session.status" ? await SessionStatusFactsAsync(context, info.Session.SessionId).ConfigureAwait(false) : null);
        return AltaExitCodes.Success;
    }

    // What only `session status` says: what holds a session besides a run (it refuses its deletion, its archiving or its
    // move meanwhile), and the prompt its model suggested, as a frontend shows it.
    private sealed record SessionStatusFacts(bool TransitionInProgress, bool QueueDrainInProgress, object? HeldElsewhere, string? PromptSuggestion);

    private static async Task<SessionStatusFacts?> SessionStatusFactsAsync(AltaCommandContext context, string sessionId)
    {
        if (context.Services.Get<SessionRuntimeService>() is not { } runtime) return null;
        var state = await runtime.GetShownStateAsync(sessionId, context.CancellationToken).ConfigureAwait(false);
        var holder = runtime.GetSessionLeaseHolderElsewhere(sessionId);
        // The suggestion of the attachment between its runs, else the one the journal keeps of a session detached once idle.
        var suggestion = state.Entry is { } entry
            ? entry.IsTerminated || entry.IsRetiring || entry.ActiveRunId is not null ? null : entry.PromptSuggestion
            : state.PromptSuggestion;
        return new(state.CoordinatorTransitionInProgress, state.Entry?.QueueDrainInProgress ?? false,
            holder is null ? null : new { ownerKind = holder.OwnerKind, processId = holder.ProcessId },
            AgentPromptSuggestionEvent.Normalize(suggestion));
    }

    private static async ValueTask<int> HandleSessionMetricsAsync(AltaCommandContext context, string? sessionId, string? scope)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session metrics");
        }

        var normalizedScope = NormalizeMetricsScope(scope);
        if (normalizedScope is null)
        {
            return UsageError(context, "usage.invalidScope", "--scope must be last-turn or session.", "alta session metrics");
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var info = infoResult.Info!;

        var history = await ReadSessionHistoryAsync(context, runtime, info, lastTurn: normalizedScope.Value == SessionMetricsScope.LastTurn).ConfigureAwait(false);
        var metrics = BuildSessionMetrics(info, history ?? [], normalizedScope.Value);
        WriteSessionMetrics(context, "alta.session.metrics", info, metrics);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionResultAsync(AltaCommandContext context, string? sessionId, string? scope)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session result");
        }

        var normalizedScope = NormalizeMetricsScope(scope);
        if (normalizedScope is null)
        {
            return UsageError(context, "usage.invalidScope", "--scope must be last-turn or session.", "alta session result");
        }

        var result = await BuildSessionResultAsync(context, sessionId, normalizedScope.Value).ConfigureAwait(false);
        if (result.ExitCode != AltaExitCodes.Success)
        {
            return result.ExitCode;
        }

        WriteSessionResult(context, "alta.session.result", result.Info!, result.Result!, includeResult: true, includeMetrics: true);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionReportAsync(
        AltaCommandContext context,
        IReadOnlyCollection<string> sessionIds,
        bool useStdin,
        string? scope,
        string? include)
    {
        var normalizedScope = NormalizeMetricsScope(scope);
        if (normalizedScope is null)
        {
            return UsageError(context, "usage.invalidScope", "--scope must be last-turn or session.", "alta session report");
        }

        var includes = ParseSet(include);
        if (includes.Count == 0)
        {
            includes = ParseSet("result,metrics");
        }

        if (includes.Any(static item => item is not "result" and not "metrics"))
        {
            return UsageError(context, "usage.invalidInclude", "--include values must be result and/or metrics.", "alta session report");
        }

        var ids = new List<string>(sessionIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Select(static id => id.Trim()));
        if (useStdin)
        {
            var stdin = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
            foreach (var id in stdin.Split(['\r', '\n', '\t', ' ', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                ids.Add(id);
            }
        }

        if (ids.Count == 0)
        {
            return UsageError(context, "usage.missingSession", "At least one session id is required.", "alta session report");
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        // The sessions asked for are read by their identifiers; the others are listed only when one of them is not found
        // that way, to report it as before.
        var resolved = await TryResolveSessionInfosAsync(context, ids).ConfigureAwait(false);
        var infos = resolved is null ? await LoadSessionInfosAsync(context).ConfigureAwait(false) : [];
        if (infos is null)
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var includeResult = includes.Contains("result");
        var includeMetrics = includes.Contains("metrics");
        var reportItems = new SessionReportItem?[ids.Count];
        var buildTasks = new List<Task<SessionReportItem>>(ids.Count);
        // A session another machine lists is reported as that machine says it.
        var remoteReports = new List<Task<RemoteSessionReport?>>();
        for (var index = 0; index < ids.Count; index++)
        {
            var id = ids[index];
            var info = resolved is null ? FindSession(infos, id) : resolved[index];
            if (info is null && runtime.RemoteChildren is { } remote && remote.FindMachineOf(id) is not null)
            {
                remoteReports.Add(remote.ReportAsync(id, context.CancellationToken));
                continue;
            }

            if (info is null)
            {
                reportItems[index] = SessionReportItem.NotFound(index, id);
                continue;
            }

            buildTasks.Add(BuildSessionReportItemAsync(context, runtime, info, normalizedScope.Value, index, id));
        }

        foreach (var item in await Task.WhenAll(buildTasks).ConfigureAwait(false))
        {
            reportItems[item.Index] = item;
        }

        var successCount = 0;
        var diagnosticCount = 0;
        foreach (var item in reportItems)
        {
            if (item is null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.Diagnostics))
            {
                context.Stderr.Write(item.Diagnostics);
            }

            if (item.Info is null || item.Result is null)
            {
                diagnosticCount++;
                WriteSessionReportDiagnostic(context, item.SessionId, "session.notFound", AltaExitCodes.NotFound, $"Session '{item.SessionId}' was not found.");
                continue;
            }

            successCount++;
            WriteSessionResult(context, "alta.session.report.item", item.Info, item.Result, includeResult, includeMetrics);
        }

        foreach (var report in await Task.WhenAll(remoteReports).ConfigureAwait(false))
        {
            if (report is null) continue;
            successCount++;
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.session.report.item",
                version = 1,
                correlationId = context.CorrelationId,
                sessionId = report.SessionId,
                machine = report.MachineName,
                machineId = report.MachineId,
                title = report.Title,
                state = report.State,
                parentSessionId = report.ParentSessionId,
                updatedAt = report.UpdatedAt,
                finalAnswer = includeResult ? report.LastAnswer : null,
            });
        }

        WriteSessionReportSummary(context, ids.Count, successCount, diagnosticCount, truncated: false);
        return AltaExitCodes.Success;
    }

    private static async Task<SessionReportItem> BuildSessionReportItemAsync(
        AltaCommandContext context,
        SessionRuntimeService runtime,
        AltaSessionInfo info,
        SessionMetricsScope scope,
        int index,
        string sessionId)
    {
        using var diagnostics = new StringWriter(CultureInfo.InvariantCulture);
        var isolatedContext = context with
        {
            Stdout = TextWriter.Null,
            Stderr = diagnostics,
        };
        var result = await BuildSessionResultAsync(isolatedContext, runtime, info, scope).ConfigureAwait(false);
        return SessionReportItem.Success(index, sessionId, info, result, diagnostics.ToString());
    }

    private static async ValueTask<int> HandleSessionChildrenAsync(AltaCommandContext context, string? sessionId, bool recursive)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session children");
        }

        // The runtime is asked whether a session runs for the children written, not for every session.
        var infos = await LoadSessionInfosAsync(context, includeActivity: false).ConfigureAwait(false);
        if (infos is null)
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var parent = FindSession(infos, sessionId);
        if (parent is null)
        {
            return NotFound(context, "session.notFound", $"Session '{sessionId}' was not found.");
        }

        var children = GetChildren(infos, parent, recursive)
            .ToArray();
        foreach (var child in children)
        {
            WriteSession(context, "alta.session.item", await AltaSessionQueryService.CompleteActivityAsync(context, child).ConfigureAwait(false), includeChildren: false, infos);
        }

        WriteSummary(context, "alta.session.children.summary", children.Length, truncated: false);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionModelAsync(AltaCommandContext context, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session model");
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var info = infoResult.Info!;
        WriteModelSelection(context, "alta.model.selection", CreateModelSelection(info.Session, info.Preference), info.Session.SessionId, info.Session.AgentPromptId);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionEventsAsync(
        AltaCommandContext context,
        string? sessionId,
        long? since,
        long? before,
        int limit,
        SessionEventsOptions options,
        bool fromTail)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", fromTail ? "alta session tail" : "alta session events");
        }

        if (limit <= 0)
        {
            return UsageError(context, "usage.invalidLimit", fromTail ? "--last must be positive." : "--limit must be positive.", fromTail ? "alta session tail" : "alta session events");
        }

        if (before <= 0)
        {
            return UsageError(context, "usage.invalidBefore", "--before must be positive.", "alta session tail");
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (await RemoteSessionsOfAsync(context, runtime, sessionId.Trim()).ConfigureAwait(false) is { } remote)
        {
            var remoteOptions = new Dictionary<string, string>(StringComparer.Ordinal) { [fromTail ? "last" : "limit"] = limit.ToString(CultureInfo.InvariantCulture) };
            if (since is { } after) remoteOptions["since"] = after.ToString(CultureInfo.InvariantCulture);
            if (before is { } until) remoteOptions["before"] = until.ToString(CultureInfo.InvariantCulture);
            foreach (var (name, value) in new[] { ("include", options.Include), ("kind", options.Kind), ("fields", options.Fields) })
                if (ParseSet(value) is { Count: > 0 } set) remoteOptions[name] = string.Join(',', set);
            if (options.NoToolOutput) remoteOptions["no-tool-output"] = "";
            if (options.ToolImages) remoteOptions["tool-images"] = "";
            return await HandleRemoteSessionReadAsync(context, runtime, remote,
                new RemoteSessionReadRequest(sessionId.Trim(), fromTail ? "session.tail" : "session.events") { Options = remoteOptions }).ConfigureAwait(false);
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var info = infoResult.Info!;
        var includes = ParseSet(options.Include);
        var kinds = ParseSet(options.Kind);
        var fields = ParseSet(options.Fields);
        // The turns the window spans are read, not the whole journal; the whole history only when that cannot be done.
        var window = await runtime.TryReadStoredHistoryWindowAsync(info.Session, since, before, limit, fromTail,
            agentEvent => IncludesEvent(agentEvent, includes, kinds, options.NoToolOutput, options.ToolImages), context.CancellationToken).ConfigureAwait(false);
        if (window is not null)
        {
            foreach (var item in window.Events)
            {
                WriteAgentEvent(context, info.Session, item.Event, item.Sequence, fields, options.NoToolOutput);
            }

            WriteSummary(context, fromTail ? "alta.session.tail.summary" : "alta.session.events.summary", window.Events.Count, window.Truncated);
            return AltaExitCodes.Success;
        }

        var history = await ReadSessionHistoryAsync(context, runtime, info, lastTurn: false).ConfigureAwait(false);

        if (history is null)
        {
            WriteSummary(context, fromTail ? "alta.session.tail.summary" : "alta.session.events.summary", 0, truncated: false);
            return AltaExitCodes.Success;
        }

        var records = history
            .Select((agentEvent, index) => (Event: agentEvent, Sequence: (long)index + 1))
            .Where(item => since is null || item.Sequence > since.Value)
            .Where(item => before is null || item.Sequence < before.Value)
            .Where(item => IncludesEvent(item.Event, includes, kinds, options.NoToolOutput, options.ToolImages))
            .ToArray();
        var selected = fromTail
            ? records.TakeLast(limit + 1).ToArray()
            : records.Take(limit + 1).ToArray();
        var truncated = selected.Length > limit;
        var emitted = truncated
            ? (fromTail ? selected.Skip(1).ToArray() : selected.Take(limit).ToArray())
            : selected;

        foreach (var item in emitted)
        {
            WriteAgentEvent(context, info.Session, item.Event, item.Sequence, fields, options.NoToolOutput);
        }

        WriteSummary(context, fromTail ? "alta.session.tail.summary" : "alta.session.events.summary", emitted.Length, truncated);
        return AltaExitCodes.Success;
    }

    private static async Task<IReadOnlyList<AltaSessionInfo>> CompleteActivityAsync(AltaCommandContext context, IReadOnlyList<AltaSessionInfo> infos)
    {
        var completed = new AltaSessionInfo[infos.Count];
        for (var index = 0; index < infos.Count; index++)
        {
            completed[index] = await AltaSessionQueryService.CompleteActivityAsync(context, infos[index]).ConfigureAwait(false);
        }

        return completed;
    }

    private static async Task<IReadOnlyDictionary<string, SessionMetrics>> BuildCompactMetricsForListAsync(
        AltaCommandContext context,
        IReadOnlyList<AltaSessionInfo> infos)
    {
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return new Dictionary<string, SessionMetrics>(StringComparer.Ordinal);
        }

        var result = new Dictionary<string, SessionMetrics>(StringComparer.Ordinal);
        foreach (var info in infos)
        {
            var history = await ReadSessionHistoryAsync(context, runtime, info, lastTurn: true).ConfigureAwait(false);
            result[info.Session.SessionId] = BuildSessionMetrics(info, history ?? [], SessionMetricsScope.LastTurn);
        }

        return result;
    }

    private static async Task<SessionMetrics?> BuildCompactMetricsAsync(AltaCommandContext context, AltaSessionInfo info)
    {
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return null;
        }

        var history = await ReadSessionHistoryAsync(context, runtime, info, lastTurn: true).ConfigureAwait(false);
        return BuildSessionMetrics(info, history ?? [], SessionMetricsScope.LastTurn);
    }

    private static async Task<SessionResultBuildResult> BuildSessionResultAsync(AltaCommandContext context, string sessionId, SessionMetricsScope scope)
    {
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return SessionResultBuildResult.Fail(AltaExitCodes.ServiceUnavailable);
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return SessionResultBuildResult.Fail(infoResult.ExitCode);
        }

        var info = infoResult.Info!;

        var history = await ReadSessionHistoryAsync(context, runtime, info, lastTurn: scope == SessionMetricsScope.LastTurn).ConfigureAwait(false) ?? [];
        var result = BuildSessionResult(info, history, scope);
        return SessionResultBuildResult.Success(info, result);
    }

    private static async Task<SessionResult> BuildSessionResultAsync(
        AltaCommandContext context,
        SessionRuntimeService runtime,
        AltaSessionInfo info,
        SessionMetricsScope scope)
    {
        var history = await ReadSessionHistoryAsync(context, runtime, info, lastTurn: scope == SessionMetricsScope.LastTurn).ConfigureAwait(false) ?? [];
        return BuildSessionResult(info, history, scope);
    }

    private static SessionResult BuildSessionResult(AltaSessionInfo info, IReadOnlyList<AgentEvent> history, SessionMetricsScope scope)
    {
        var outcome = BuildOutcome(info, history, scope);
        var metrics = BuildSessionMetrics(info, history, scope);
        var result = new SessionResult(
            scope,
            outcome.Status,
            outcome.Status == SessionOutcomeStatus.Completed ? outcome.FinalMessage : null,
            outcome.FinalMessageAt,
            CreateFinalError(outcome),
            metrics);
        return result;
    }

    // The outcome as the runtime reads it (SessionOutcome), of the whole session or of its last turn.
    private static SessionOutcome BuildOutcome(AltaSessionInfo info, IReadOnlyList<AgentEvent> history, SessionMetricsScope scope)
        => SessionOutcome.From(SelectMetricScope(history, scope), info.IsRunning || string.Equals(info.State, "running", StringComparison.OrdinalIgnoreCase));

    // lastTurn: for the last-turn scope, of which SelectMetricScope keeps the run of the last assistant message: the
    // stored history may then start at the first record of that run. The fallback to the provider history is the same.
    private static async Task<IReadOnlyList<AgentEvent>?> ReadSessionHistoryAsync(
        AltaCommandContext context,
        SessionRuntimeService runtime,
        AltaSessionInfo info,
        bool lastTurn)
    {
        var storedHistoryUnavailable = false;
        var history = lastTurn
            ? await runtime.TryReadStoredLastTurnHistoryAsync(info.Session, _ => storedHistoryUnavailable = true, context.CancellationToken).ConfigureAwait(false)
            : await runtime.TryReadStoredHistoryAsync(info.Session, _ => storedHistoryUnavailable = true, context.CancellationToken).ConfigureAwait(false);
        if (storedHistoryUnavailable)
        {
            AltaJsonlWriter.WriteWarning(
                context.Stderr,
                context.CorrelationId,
                "session.historyStoreUnavailable",
                "Stored session history could not be read; provider history fallback will be used when available.");
        }

        if (history is null || history.Count == 0)
        {
            try
            {
                var activeHistory = await runtime.GetHistoryAsync(info.Session.SessionId, context.CancellationToken).ConfigureAwait(false);
                if (activeHistory.Count > 0 || history is null)
                {
                    history = activeHistory;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or IOException or UnauthorizedAccessException)
            {
                AltaJsonlWriter.WriteWarning(context.Stderr, context.CorrelationId, "session.historyUnavailable", ex.Message);
            }
        }

        return history;
    }

    private static SessionMetricsScope? NormalizeMetricsScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope) || string.Equals(scope, "last-turn", StringComparison.OrdinalIgnoreCase) || string.Equals(scope, "turn", StringComparison.OrdinalIgnoreCase))
        {
            return SessionMetricsScope.LastTurn;
        }

        return string.Equals(scope, "session", StringComparison.OrdinalIgnoreCase) || string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase)
            ? SessionMetricsScope.Session
            : null;
    }

    private static SessionMetrics BuildSessionMetrics(AltaSessionInfo info, IReadOnlyList<AgentEvent> history, SessionMetricsScope scope)
    {
        var outcome = BuildOutcome(info, history, scope);
        var finalAnswer = outcome.FinalMessage ?? string.Empty;

        return new SessionMetrics(
            scope,
            outcome.EventCount,
            outcome.RunCount,
            outcome.StartedAt,
            outcome.CompletedAt,
            outcome.Duration,
            outcome.FinalMessageAt,
            outcome.UserMessageCount,
            outcome.AssistantMessageCount,
            outcome.ToolCallCount,
            finalAnswer.Length,
            CountWords(finalAnswer),
            TokenEstimator.Estimate(finalAnswer),
            outcome.FinalUsage,
            outcome.Usage,
            StatusWire(outcome.Status),
            CreateFinalError(outcome),
            ToModelSelectionPayload(CreateModelSelection(info.Session, info.Preference), info.Session.AgentPromptId));
    }

    // The error that ended a failed or cancelled run; for a run aborted without one (its tree was, after it answered),
    // what the abort recorded.
    private static FinalErrorPayload? CreateFinalError(SessionOutcome outcome)
    {
        if (outcome.Status is not (SessionOutcomeStatus.Failed or SessionOutcomeStatus.Cancelled)) return null;
        if (outcome.FinalError is not { } error)
        {
            return outcome.AbortReason is { } reason
                ? new FinalErrorPayload("cancelled", $"The run was aborted: {reason}.", outcome.CompletedAt ?? DateTimeOffset.UtcNow, null, null, null, null, null)
                : null;
        }

        return new(
            error.IsCancellation ? "cancelled" : "failed",
            error.Message,
            error.Timestamp,
            error.RunId?.Value,
            error.ExceptionInfo?.Type,
            error.Failure?.Kind.ToString(),
            CreateErrorDetails(error),
            CreateErrorCauses(error));
    }

    // What the provider said about the failure beyond its message (code, HTTP status, request id, payload) and the
    // exceptions it wrapped, so that a session can be diagnosed from its report.
    private static IReadOnlyDictionary<string, string>? CreateErrorDetails(AgentErrorEvent error)
    {
        if (error.ExceptionInfo is not { } info)
        {
            return null;
        }

        var details = info.CollectData();
        return details.Count == 0 ? null : details;
    }

    // The exceptions the error wraps, outermost first: what CodeAlta said, then what the provider said.
    private static IReadOnlyList<string>? CreateErrorCauses(AgentErrorEvent error)
    {
        var causes = new List<string>();
        for (var inner = error.ExceptionInfo?.InnerException; inner is not null && causes.Count < 4; inner = inner.InnerException)
        {
            causes.Add($"{inner.Type}: {inner.Message}");
        }

        return causes.Count == 0 ? null : causes;
    }

    private static string StatusWire(SessionOutcomeStatus status)
        => status switch
        {
            SessionOutcomeStatus.Completed => "completed",
            SessionOutcomeStatus.Failed => "failed",
            SessionOutcomeStatus.Cancelled => "cancelled",
            SessionOutcomeStatus.Running => "running",
            _ => "unknown",
        };

    private static IReadOnlyList<AgentEvent> SelectMetricScope(IReadOnlyList<AgentEvent> history, SessionMetricsScope scope)
        => scope == SessionMetricsScope.Session ? history : SessionOutcome.SelectLastTurn(history);

    private static int CountWords(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
                continue;
            }

            if (!inWord)
            {
                count++;
                inWord = true;
            }
        }

        return count;
    }

    private static async ValueTask<int> HandleSessionCreateAsync(AltaCommandContext context, SessionCreateOptions options)
    {
        if (options.Global && !string.IsNullOrWhiteSpace(options.Project))
        {
            return UsageError(context, "usage.projectAndGlobal", "Use either --project or --global, not both.", "alta session create");
        }

        if (!options.Global && string.IsNullOrWhiteSpace(options.Project))
        {
            // A session of a project that names none means its own: what a sub-agent is created in.
            if (context.Caller.SourceProjectId is not { Length: > 0 } own)
            {
                return UsageError(context, "usage.missingScope", "Session create requires --project <ref> or --global.", "alta session create");
            }

            options.Project = own;
        }

        if (!string.IsNullOrWhiteSpace(options.ParentSessionId) && options.NoParent)
        {
            return UsageError(context, "usage.parentConflict", "Use either --parent or --no-parent, not both.", "alta session create");
        }

        var worktreePath = NormalizeOptionalText(options.WorktreePath);
        if ((options.Worktree ? 1 : 0) + (options.NoWorktree ? 1 : 0) + (worktreePath is not null ? 1 : 0) > 1)
        {
            return UsageError(context, "usage.worktreeConflict", "Use one of --worktree, --worktree-path or --no-worktree, not several.", "alta session create");
        }

        if ((options.Worktree || worktreePath is not null) && options.Global)
        {
            return UsageError(context, "usage.worktreeWithoutProject", "A worktree is a checkout of a project: use --project with --worktree or --worktree-path.", "alta session create");
        }

        if (worktreePath is not null && !Path.IsPathFullyQualified(worktreePath))
        {
            return UsageError(context, "usage.invalidPath", "--worktree-path is an absolute folder.", "alta session create");
        }

        var worktreeBase = NormalizeOptionalText(options.WorktreeBase);
        if (worktreeBase is not null && (!options.Worktree || !GitWorktreeService.IsReferenceName(worktreeBase)))
        {
            return UsageError(context, "usage.invalidBase", "--base names the branch or commit a new worktree starts from: use it with --worktree.", "alta session create");
        }

        // Project/model inheritance may discover an existing parent only during preparation.
        context.ClaimSessionWork(null);
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime) ||
            !context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        ProjectDescriptor? project = null;
        if (!options.Global)
        {
            project = await ResolveProjectAsync(catalog, options.Project, context, includeArchived: false).ConfigureAwait(false);
            if (project is null)
            {
                return NotFound(context, "project.notFound", $"Project '{options.Project}' was not found.");
            }

            // A session works in the folder of its project, which its sandbox writes: a sandboxed session creates sessions
            // in its own project alone.
            if (await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is { } sandbox
                && !string.Equals(project.Id, NormalizeOptionalText(context.Caller.SourceProjectId), StringComparison.OrdinalIgnoreCase))
            {
                return PermissionDenied(context, "sandbox.projectDenied", AltaSandboxGate.Refusal(sandbox, $"create a session in the project '{project.Name}'"));
            }
        }

        var space = await ResolveNewSessionSpaceAsync(context, options.Space, "alta session create").ConfigureAwait(false);
        if (space.ExitCode != AltaExitCodes.Success)
        {
            return space.ExitCode;
        }

        var parentResolution = await ResolveParentSessionIdAsync(context, project, options).ConfigureAwait(false);
        if (parentResolution.ExitCode != AltaExitCodes.Success)
        {
            return parentResolution.ExitCode;
        }

        var modelSelection = await ResolveModelSelectionAsync(context, options.Model, "alta session create", project?.ProjectPath, sessionPreparation: true, space.SpaceId, project?.Id).ConfigureAwait(false);
        if (modelSelection.ExitCode != AltaExitCodes.Success)
        {
            return modelSelection.ExitCode;
        }

        var (createdLabels, labelsExit) = await ResolveCreatedSessionLabelsAsync(context, options.Labels, space.SpaceId).ConfigureAwait(false);
        if (createdLabels is null)
        {
            return labelsExit;
        }

        if (parentResolution.ParentSessionId is { } parentId) context.ClaimSessionWork(parentId);
        // The invocation retains preparation and parent claims through original-fault
        // classification, including unconfirmed dependencies during creation.

        var sessionKindChoice = ResolveNewSessionKind(context, project, options.SessionKind);
        if (sessionKindChoice.ExitCode != AltaExitCodes.Success)
        {
            return sessionKindChoice.ExitCode;
        }

        var sessionKind = sessionKindChoice.SessionKind;

        // The prompt asked for, else Default for a sub-session (whatever the session that creates it runs, Plan
        // included), else the one the space of the new session starts its sessions with. For a non-default session
        // kind (such as `artifact/design-system`), picks the matching prompt targeting that kind.
        var newSessionSpace = await ResolveNewSessionSpaceDescriptorAsync(context, space.SpaceId, project).ConfigureAwait(false);
        var promptChoice = ResolveNewSessionPrompt(context, project, options.Model.PromptId, newSessionSpace,
            subSession: parentResolution.ParentSessionId is not null, sessionKind: sessionKind);
        if (promptChoice.ExitCode != AltaExitCodes.Success)
        {
            return promptChoice.ExitCode;
        }

        var promptId = promptChoice.PromptId!;

        // Nor does it have a tool that the session that creates it does without: it takes what the command line of a run
        // turns off from its parent or from that session, and its own settings must leave out the rest.
        // A session created with --no-parent records that its creator is not its parent: it is never taken for one.
        var createdBy = CreateProvenance(context) with { NoParent = options.NoParent };
        var newSession = new SessionViewDescriptor
        {
            ProjectRef = project?.Id, SpaceId = space.SpaceId, AgentPromptId = promptId, SessionKind = sessionKind,
            ParentSessionId = parentResolution.ParentSessionId, CreatedBy = createdBy,
        };
        if (await RefuseWiderToolsAsync(context, runtime => runtime.GetDisabledToolsAsync(newSession, promptId, context.CancellationToken), "the session it creates",
                "Create it with an agent prompt that does without them too (`--prompt-id`), or do the work here.").ConfigureAwait(false) is { } wider)
        {
            return wider;
        }

        // The provider must be one of the space of the new session as well.
        modelSelection = await KeepProviderInNewSessionSpaceAsync(context, options.Model, modelSelection, newSessionSpace, project?.ProjectPath).ConfigureAwait(false);
        if (modelSelection.ExitCode != AltaExitCodes.Success)
        {
            return modelSelection.ExitCode;
        }

        // The mode named is one the provider offers a session, checked before anything is created.
        var permissionMode = NormalizeOptionalText(options.PermissionMode);
        if (permissionMode is not null)
        {
            var offered = runtime.GetSessionPermissionModes(modelSelection.Selection!.ProviderKey);
            if (!offered.Contains(permissionMode, StringComparer.Ordinal))
            {
                return UsageError(context, "usage.invalidPermissionMode", offered.Count == 0
                    ? $"The provider '{modelSelection.Selection.ProviderKey}' offers no permission mode: leave --permission-mode out."
                    : $"--permission-mode is one of the modes of the provider '{modelSelection.Selection.ProviderKey}': {string.Join(", ", offered)}.", "alta session create");
            }

            if (!runtime.MayCreateInPermissionMode(context.Caller.SourceSessionId, permissionMode))
            {
                return PermissionDenied(context, "session.permissionModeDenied",
                    $"The user reviews what this session does: it cannot create a session in '{permissionMode}', which asks less. Leave --permission-mode out, or name a mode that asks at least as much.");
            }
        }

        if (await RefuseSandboxChoiceAsync(context, runtime, options.Sandbox, null, "alta session create").ConfigureAwait(false) is { } sandboxRefused)
        {
            return sandboxRefused;
        }

        var workingDirectory = project?.ProjectPath ?? GetGlobalRootOrCwd(context);
        // Where a project session works: a worktree of its own, the worktree of the session that creates it, or
        // the folder of the project.
        string? worktreeDirectory = null;
        GitWorktreeCreation? worktree = null;
        if (options.Worktree)
        {
            var creation = await CreateSessionWorktreeAsync(context, project!, worktreeBase).ConfigureAwait(false);
            if (creation.Worktree is null)
            {
                return creation.ExitCode;
            }

            worktree = creation.Worktree;
            worktreeDirectory = worktree.Folder;
        }
        else if (worktreePath is not null)
        {
            // A checkout of the repository of the project that exists: the folder of the project in it. The checkout the
            // project lives in is the folder of the project.
            // A sandboxed session writes in the folders of its project: an existing checkout elsewhere is outside them.
            // The folder is not looked at for it: it learns neither that it exists nor what it is.
            if (await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is { } folderSandbox
                && !GitWorktreeService.IsWithin(worktreePath, project!.ProjectPath))
            {
                return PermissionDenied(context, "sandbox.folderDenied", AltaSandboxGate.Refusal(folderSandbox, $"create a session in the folder '{worktreePath}'"));
            }

            var (status, resolved) = GitWorktreeService.ResolveSessionCheckout(project!.ProjectPath, worktreePath);

            if (status != GitWorktreeService.Ok)
            {
                var (exitCode, code, message) = DescribeWorkFolderRefusal(status, "", worktreePath, project, "--worktree");
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, exitCode, message);
                return exitCode;
            }

            worktreeDirectory = resolved;
        }
        else if (!options.NoWorktree && project is not null
            && string.Equals(NormalizeOptionalText(context.Caller.SourceProjectId), project.Id, StringComparison.OrdinalIgnoreCase))
        {
            worktreeDirectory = await GetSessionWorktreeAsync(context, context.Caller.SourceSessionId).ConfigureAwait(false);
        }

        string? createdSessionId = null;
        var executionOptions = BuildExecutionOptions(
            context,
            modelSelection.Selection!,
            workingDirectory,
            project is null ? [] : [project.ProjectPath],
            () => createdSessionId,
            project?.Id,
            promptId,
            worktreeDirectory,
            // The mode named, else what the host gives a session that another session creates: by default it does not ask.
            permissionMode ?? runtime.GetCreatedSessionPermissionMode(context.Caller.SourceSessionId, modelSelection.Selection!.ProviderKey),
            NormalizeOptionalText(options.Sandbox),
            options.NoSubSessions ? new AgentSessionOptions { SubSessions = false } : null,
            sessionKind);

        SessionViewDescriptor session;
        try
        {
            session = project is null
                ? await runtime.CreateGlobalSessionAsync(executionOptions, options.Title, parentResolution.ParentSessionId, createdBy, space.SpaceId, context.CancellationToken).ConfigureAwait(false)
                : await runtime.CreateProjectSessionAsync(project, executionOptions, options.Title, parentResolution.ParentSessionId, createdBy, worktreeDirectory, space.SpaceId, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (worktree is not null)
        {
            await RemoveUnusedWorktreeAsync(context, project!, worktree).ConfigureAwait(false);
            throw;
        }

        createdSessionId = session.SessionId;
        session.ParentSessionId = parentResolution.ParentSessionId;
        session.CreatedBy = createdBy;
        session.AgentPromptId = promptId;
        await runtime.PersistSessionLocalStateAsync(session, context.CancellationToken).ConfigureAwait(false);
        await PersistSessionPreferenceAsync(context, session, modelSelection.Selection!, promptId).ConfigureAwait(false);
        // A session that runs on a tier falls back along it.
        if (modelSelection.Tier is { } tier)
        {
            await runtime.SetSessionTierAsync(session.SessionId, tier, context.CancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<string> labels = createdLabels.Count == 0 ? []
            : await runtime.SetSessionLabelsAsync(session.SessionId, createdLabels, null, context.CancellationToken).ConfigureAwait(false) ?? [];

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.created",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = session.SessionId,
            ProviderId = session.ProviderId,
            providerKey = session.ResolvedProviderKey,
            projectId = session.ProjectRef,
            spaceId = session.SpaceId,
            title = session.Title,
            sessionKind = session.SessionKind,
            parentSessionId = session.ParentSessionId,
            createdBy = session.CreatedBy,
            workingDirectory = session.WorkingDirectory,
            worktreeDirectory = session.WorktreeDirectory,
            worktreeBranch = worktree?.Branch,
            worktreeWarning = worktree?.Warning,
            modelSelection = ToModelSelectionPayload(modelSelection.Selection!, promptId),
            tier = modelSelection.Tier is { } chosenTier ? chosenTier.Name : null,
            permissionMode = session.PermissionMode,
            sandbox = SandboxRecord(await runtime.GetSessionSandboxAsync(session.SessionId, context.CancellationToken).ConfigureAwait(false)),
            options = SessionOptionsRecord(session.Options),
            labels,
        });
        return AltaExitCodes.Success;
    }

    // A new worktree of a project, for a session that is about to be created; without one, the error is written.
    private static async Task<(int ExitCode, GitWorktreeCreation? Worktree)> CreateSessionWorktreeAsync(
        AltaCommandContext context, ProjectDescriptor project, string? worktreeBase)
    {
        if (GetWorktrees(context) is not { } worktrees)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable,
                "Required in-process service 'GitWorktreeService' is unavailable.");
            return (AltaExitCodes.ServiceUnavailable, null);
        }

        // The files of the project are the session's to write: a session without the shell, or in a sandbox, has git run
        // none of its hooks, here outside the sandbox.
        var withoutHooks = await ShellTurnedOffAsync(context).ConfigureAwait(false) || await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is not null;
        var worktree = await worktrees.CreateAsync(project, worktreeBase, progress: null, withoutHooks, context.CancellationToken).ConfigureAwait(false);
        if (worktree.Succeeded)
        {
            return (AltaExitCodes.Success, worktree);
        }

        var reason = worktree.Status switch
        {
            "not_repository" => $"The folder of project '{project.Id}' is not in a git repository.",
            "no_commit" => "The repository has no commit yet: a worktree starts from one.",
            "invalid" => $"'{worktreeBase}' is not a branch or a commit of the repository.",
            "git_unavailable" => "git is not installed.",
            "timeout" => "git did not answer in time.",
            _ => "git could not create the worktree.",
        };
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "worktree." + worktree.Status, AltaExitCodes.Failure,
            worktree.Message is null ? reason : reason + " " + worktree.Message);
        return (AltaExitCodes.Failure, null);
    }

    // Nothing was written there yet: the checkout that no session will use goes, and the failure stays what it is.
    private static async Task RemoveUnusedWorktreeAsync(AltaCommandContext context, ProjectDescriptor project, GitWorktreeCreation worktree)
    {
        try { await GetWorktrees(context)!.RemoveAsync(project.ProjectPath, worktree.Root!, force: false, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static async ValueTask<int> HandleSessionTurnsAsync(AltaCommandContext context, string? sessionId, int? last)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required outside a session caller.", "alta session turns");
        }

        if (last is <= 0)
        {
            return UsageError(context, "usage.invalidLast", "--last is a number of turns, from 1.", "alta session turns");
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (await RemoteSessionsOfAsync(context, runtime, sessionId.Trim()).ConfigureAwait(false) is { } remote)
        {
            return await HandleRemoteSessionReadAsync(context, runtime, remote, new RemoteSessionReadRequest(sessionId.Trim(), "session.turns")
            {
                Options = last is { } lastTurns ? new Dictionary<string, string>(StringComparer.Ordinal) { ["last"] = lastTurns.ToString(CultureInfo.InvariantCulture) } : new Dictionary<string, string>(),
            }).ConfigureAwait(false);
        }

        var read = await ReadSessionTurnsAsync(context, runtime, sessionId).ConfigureAwait(false);
        if (read.Snapshot is not { } snapshot)
        {
            return read.ExitCode;
        }

        var turns = snapshot.Turns.Turns;
        var first = last is { } count && count < turns.Count ? turns.Count - count : 0;
        for (var index = first; index < turns.Count; index++)
        {
            var turn = turns[index];
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.session.turn",
                version = 1,
                correlationId = context.CorrelationId,
                sessionId = read.Session!.SessionId,
                turn = turn.Number,
                runId = turn.RunId,
                status = string.Equals(turn.RunId, snapshot.ActiveRunId, StringComparison.Ordinal) ? "running" : turn.Status.ToString().ToLowerInvariant(),
                startedAt = turn.StartedAt,
                endedAt = turn.EndedAt,
                prompt = TurnPrompt(turn),
                promptTruncated = IsTurnPromptTruncated(turn),
                sourceSessionId = turn.SourceSessionId,
                startedByProvider = turn.StartedByProvider ? true : (bool?)null,
                provenance = turn.Provenance,
                steers = turn.SteerCount,
                assistantMessages = turn.AssistantMessageCount,
                toolCalls = turn.ToolCallCount,
                compactions = turn.CompactionCount,
            });
        }

        WriteSummary(context, "alta.session.turns.summary", turns.Count - first, truncated: first > 0);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionForkAsync(AltaCommandContext context, SessionForkOptions options)
    {
        const string CommandPath = "alta session fork";
        var sessionId = FirstNonEmpty(options.SessionId, context.Caller.SourceSessionId);
        if (sessionId is null)
        {
            return UsageError(context, "usage.missingSession", "Session id is required outside a session caller.", CommandPath);
        }

        var before = NormalizeOptionalText(options.Before);
        var after = NormalizeOptionalText(options.After);
        if (before is not null && after is not null)
        {
            return UsageError(context, "usage.turnConflict", "Use either --before or --after, not both.", CommandPath);
        }

        if (options.Worktree && options.NoWorktree)
        {
            return UsageError(context, "usage.worktreeConflict", "Use either --worktree or --no-worktree, not both.", CommandPath);
        }

        var worktreeBase = NormalizeOptionalText(options.WorktreeBase);
        if (worktreeBase is not null && (!options.Worktree || !GitWorktreeService.IsReferenceName(worktreeBase)))
        {
            return UsageError(context, "usage.invalidBase", "--base names the branch or commit a new worktree starts from: use it with --worktree.", CommandPath);
        }

        var parentSessionId = NormalizeOptionalText(options.ParentSessionId);
        if (options.AsChild && parentSessionId is not null)
        {
            return UsageError(context, "usage.parentConflict", "Use either --parent or --as-child, not both.", CommandPath);
        }

        if (options.Message is not null && options.UseStdin)
        {
            return UsageError(context, "usage.messageConflict", "Use either --message or --stdin, not both.", CommandPath);
        }

        if (options.NoWait && options.Message is null && !options.UseStdin)
        {
            return UsageError(context, "usage.noWaitWithoutMessage", "--no-wait applies only when sending a first prompt with --message or --stdin.", CommandPath);
        }

        string? initialPrompt = null;
        if (options.Message is not null)
        {
            if (string.IsNullOrWhiteSpace(options.Message))
            {
                return UsageError(context, "usage.missingMessage", "Prompt text cannot be empty when --message is provided.", CommandPath);
            }

            initialPrompt = options.Message;
        }
        else if (options.UseStdin)
        {
            var stdinPrompt = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(stdinPrompt))
            {
                return UsageError(context, "usage.missingMessage", "Prompt text from --stdin cannot be empty.", CommandPath);
            }

            initialPrompt = stdinPrompt;
        }

        context.ClaimSessionWork(sessionId);
        if (parentSessionId is not null) context.ClaimSessionWork(parentSessionId);
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        // A fork keeps the space of its source: an agent forks only the sessions of its own space.
        if (await RefuseSessionOfOtherSpaceAsync(context, sessionId.Trim(), "forks").ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var read = await ReadSessionTurnsAsync(context, runtime, sessionId).ConfigureAwait(false);
        if (read.Snapshot is not { } snapshot)
        {
            return read.ExitCode;
        }

        var source = read.Session!;
        if (await RefuseOtherSessionToSandboxAsync(context, source).ConfigureAwait(false) is { } notOwn)
        {
            return notOwn;
        }

        // And the agent prompt it records, with the tools that come with it.
        if (await RefuseWiderToolsAsync(context, runtime => runtime.GetDisabledToolsAsync(source, null, context.CancellationToken), "the fork").ConfigureAwait(false) is { } wider)
        {
            return wider;
        }

        if (initialPrompt is not null)
        {
            if (await RefuseOutsideGuardAsync(context, source.SessionId).ConfigureAwait(false) is { } unguarded)
            {
                return unguarded;
            }

            if (!runtime.AcceptsPromptFrom(context.Caller.SourceSessionId, source))
            {
                return PromptDenied(context);
            }

            if (await RefuseWiderToolsAsync(context, runtime => runtime.GetFewestDisabledToolsAsync(source, null, context.CancellationToken), "the fork").ConfigureAwait(false) is { } widerSend)
            {
                return widerSend;
            }
        }

        var point = ResolveTurnPoint(context, snapshot.Turns.Turns, source.SessionId, before, after);
        if (point.ExitCode != AltaExitCodes.Success)
        {
            return point.ExitCode;
        }

        // A turn that was asked for and that runs is refused, not left out in silence as it is from a fork of every turn.
        if ((before ?? after) is { } asked && snapshot.ActiveRunId is { } active
            && snapshot.Turns.Turns.Take(point.KeptTurnCount).Any(turn => string.Equals(turn.RunId, active, StringComparison.Ordinal)))
        {
            return BranchRefused(context, "turn_running", source.SessionId, "forked", asked);
        }

        if (options.AsChild)
        {
            parentSessionId = source.SessionId;
        }
        else if (parentSessionId is not null)
        {
            if (await RefuseSessionOfOtherSpaceAsync(context, parentSessionId, "attaches a fork to").ConfigureAwait(false) is { } parentOtherSpace)
            {
                return parentOtherSpace;
            }

            // A parent is a session of the host, attached or stored.
            var parent = await runtime.TryGetActiveSessionDescriptorAsync(parentSessionId, context.CancellationToken).ConfigureAwait(false)
                ?? (await LoadSessionInfosAsync(context).ConfigureAwait(false) is { } infos ? FindSession(infos, parentSessionId)?.Session : null);
            if (parent is null)
            {
                return NotFound(context, "session.parentNotFound", $"Parent session '{parentSessionId}' was not found.");
            }

            // The parent is told of the fork's work: a sandboxed session tells only itself and its own sessions.
            if (await RefuseOtherSessionToSandboxAsync(context, parent).ConfigureAwait(false) is { } notOwnParent)
            {
                return notOwnParent;
            }

            parentSessionId = parent.SessionId;
        }

        ProjectDescriptor? project = null;
        GitWorktreeCreation? worktree = null;
        if (options.Worktree)
        {
            if (string.IsNullOrWhiteSpace(source.ProjectRef))
            {
                return UsageError(context, "usage.worktreeWithoutProject", "A worktree is a checkout of a project: this session has none.", CommandPath);
            }

            if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
            {
                return AltaExitCodes.ServiceUnavailable;
            }

            project = await ResolveProjectAsync(catalog, source.ProjectRef, context, includeArchived: false).ConfigureAwait(false);
            if (project is null)
            {
                return NotFound(context, "project.notFound", $"Project '{source.ProjectRef}' was not found.");
            }

            var creation = await CreateSessionWorktreeAsync(context, project, worktreeBase).ConfigureAwait(false);
            if (creation.Worktree is null)
            {
                return creation.ExitCode;
            }

            worktree = creation.Worktree;
        }

        var forkedBy = CreateProvenance(context);
        SessionBranchOutcome outcome;
        try
        {
            outcome = await runtime.ForkSessionAsync(new SessionForkRequest
            {
                SessionId = source.SessionId,
                BeforeRunId = point.BeforeRunId,
                Title = NormalizeOptionalText(options.Title),
                ParentSessionId = parentSessionId,
                CreatedBy = forkedBy,
                WorktreeDirectory = worktree?.Folder,
                LeaveWorktree = options.NoWorktree,
            }, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (worktree is not null)
        {
            await RemoveUnusedWorktreeAsync(context, project!, worktree).ConfigureAwait(false);
            throw;
        }

        if (outcome.Session is not { } fork)
        {
            if (worktree is not null) await RemoveUnusedWorktreeAsync(context, project!, worktree).ConfigureAwait(false);
            return BranchRefused(context, outcome.Status, source.SessionId, "forked", before ?? after);
        }

        // Without a point, the only turn a fork leaves out is the one that runs.
        var next = outcome.NextTurn;
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.forked",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = fork.SessionId,
            providerKey = fork.ResolvedProviderKey,
            projectId = fork.ProjectRef,
            title = fork.Title,
            parentSessionId = fork.ParentSessionId,
            workingDirectory = fork.WorkingDirectory,
            worktreeDirectory = fork.WorktreeDirectory,
            worktreeBranch = worktree?.Branch,
            worktreeWarning = worktree?.Warning,
            forkedFromSessionId = fork.ForkedFrom?.SessionId ?? source.SessionId,
            forkRootSessionId = fork.ForkedFrom?.RootSessionId ?? source.SessionId,
            turns = outcome.KeptTurnCount,
            sourceTurns = outcome.Turns.Count,
            beforeRunId = next?.RunId,
            excludedRunningTurn = next is not null && (point.BeforeRunId is null || string.Equals(next.RunId, snapshot.ActiveRunId, StringComparison.Ordinal)),
            forkedBy,
        });
        if (initialPrompt is not null)
        {
            return await HandleSessionSendAsync(
                context,
                fork.SessionId,
                new PromptOptions { Message = initialPrompt, NoWait = options.NoWait },
                PromptDispatchKind.Send).ConfigureAwait(false);
        }

        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionRewindAsync(AltaCommandContext context, string? sessionId, string? before, string? after, bool discard)
    {
        const string CommandPath = "alta session rewind";
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", CommandPath);
        }

        before = NormalizeOptionalText(before);
        after = NormalizeOptionalText(after);
        if (before is not null && after is not null)
        {
            return UsageError(context, "usage.turnConflict", "Use either --before or --after, not both.", CommandPath);
        }

        if (before is null && after is null)
        {
            return UsageError(context, "usage.missingTurn", "--before <turn> or --after <turn> is required: list the turns with `alta session turns`.", CommandPath);
        }

        sessionId = sessionId.Trim();
        context.ClaimSessionWork(sessionId);
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        // The session that calls runs: it is refused as any session that runs, whatever the runtime knows of the caller.
        if (IsTargetingCallingAgentSession(context, sessionId))
        {
            return BranchRefused(context, "session_in_use", sessionId, "rewound");
        }

        var read = await ReadSessionTurnsAsync(context, runtime, sessionId).ConfigureAwait(false);
        if (read.Snapshot is not { } snapshot)
        {
            return read.ExitCode;
        }

        var session = read.Session!;
        var point = ResolveTurnPoint(context, snapshot.Turns.Turns, session.SessionId, before, after);
        if (point.ExitCode != AltaExitCodes.Success)
        {
            return point.ExitCode;
        }

        if (point.BeforeRunId is null)
        {
            return UsageError(context, "usage.nothingToRewind", $"Turn '{after ?? before}' is the last turn of session '{session.SessionId}': there is no turn after it to remove.", CommandPath);
        }

        var rewoundBy = CreateProvenance(context);
        var outcome = await runtime.RewindSessionAsync(new SessionRewindRequest
        {
            SessionId = session.SessionId,
            BeforeRunId = point.BeforeRunId,
            KeepRemovedTurns = !discard,
            CreatedBy = rewoundBy,
        }, context.CancellationToken).ConfigureAwait(false);
        if (outcome.Status != "ok")
        {
            return BranchRefused(context, outcome.Status, session.SessionId, "rewound", before ?? after);
        }

        var removed = outcome.NextTurn;
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.rewound",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = session.SessionId,
            turns = outcome.KeptTurnCount,
            removedTurns = outcome.Turns.Count - outcome.KeptTurnCount,
            beforeRunId = removed?.RunId ?? point.BeforeRunId,
            removedPrompt = removed is null ? null : TurnPrompt(removed),
            removedPromptTruncated = removed is not null && IsTurnPromptTruncated(removed),
            removedTurnsSessionId = outcome.RemovedTurns?.SessionId,
            rewindCount = outcome.Session?.RewindCount ?? session.RewindCount + 1,
            rewoundBy,
        });
        return AltaExitCodes.Success;
    }

    // The turns of a session that exists. Without them the error is written: the session is not found, or its
    // journal is not one that has turns.
    private static async Task<(int ExitCode, SessionViewDescriptor? Session, SessionTurnsSnapshot? Snapshot)> ReadSessionTurnsAsync(
        AltaCommandContext context, SessionRuntimeService runtime, string sessionId)
    {
        var info = await ResolveSessionInfoAsync(context, sessionId.Trim()).ConfigureAwait(false);
        if (info.ExitCode != AltaExitCodes.Success)
        {
            return (info.ExitCode, null, null);
        }

        var session = info.Info!.Session;
        var snapshot = await runtime.ReadSessionTurnsAsync(session.SessionId, context.CancellationToken).ConfigureAwait(false);
        return snapshot is null
            ? (BranchRefused(context, "unsupported_format", session.SessionId, "read"), session, null)
            : (AltaExitCodes.Success, session, snapshot);
    }

    // The point `--before <turn>` or `--after <turn>` names, as the run of the first turn after it and the number of
    // turns before it: no run for the point after the last turn, which is also the point when neither is given.
    // A turn is named by its number or by its run id; `--after N` is `--before N+1`.
    private static (int ExitCode, string? BeforeRunId, int KeptTurnCount) ResolveTurnPoint(
        AltaCommandContext context, IReadOnlyList<AgentSessionTurn> turns, string sessionId, string? before, string? after)
    {
        if ((before ?? after) is not { } reference)
        {
            return (AltaExitCodes.Success, null, turns.Count);
        }

        var index = -1;
        if (int.TryParse(reference, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            // The number after the last turn names the point after it, as `--after <last turn>` does.
            index = number >= 1 && number <= turns.Count + (before is not null ? 1 : 0) ? number - 1 : -1;
        }

        for (var candidate = 0; candidate < turns.Count && index < 0; candidate++)
        {
            if (string.Equals(turns[candidate].RunId, reference, StringComparison.Ordinal))
            {
                index = candidate;
            }
        }

        if (index < 0)
        {
            return (BranchRefused(context, "turn_not_found", sessionId, "read", reference), null, 0);
        }

        if (after is not null) index++;
        return (AltaExitCodes.Success, index < turns.Count ? turns[index].RunId : null, index);
    }

    private static int BranchRefused(AltaCommandContext context, string status, string sessionId, string done, string? turn = null)
    {
        var (exitCode, code, message) = DescribeBranchRefusal(status, sessionId, done, turn);
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, exitCode, message);
        return exitCode;
    }

    // Why a session was not read, forked or rewound (`done`), as the error of the command: what is not there is not
    // found, what the caller can wait for or do first is a refusal, and the rest is a failure. Every refusal but the
    // one of a turn is the refusal of a rewind.
    internal static (int ExitCode, string Code, string Message) DescribeBranchRefusal(string status, string sessionId, string done, string? turn)
        => status switch
        {
            "session_missing" => (AltaExitCodes.NotFound, "session.notFound", $"Session '{sessionId}' was not found."),
            "turn_not_found" => (AltaExitCodes.NotFound, "session.turnNotFound",
                $"Session '{sessionId}' has no turn '{turn}'. List its turns with `alta session turns {sessionId}`."),
            "turn_running" => (AltaExitCodes.Unsupported, "session.turnRunning",
                $"Turn '{turn}' of session '{sessionId}' is the turn that runs or comes after it: a turn in progress is not part of a fork. Fork before it, or wait for it to end."),
            "session_in_use" => (AltaExitCodes.Unsupported, "session.running",
                $"Session '{sessionId}' is running: a session is rewound when it is idle, and not by itself. Wait for its run to end, or stop it with `alta session abort {sessionId}`, then rewind."),
            "queue_pending" => (AltaExitCodes.Unsupported, "session.queuePending",
                $"Session '{sessionId}' has queued prompts: wait until they are sent, or remove them, then rewind."),
            "interaction_pending" => (AltaExitCodes.Unsupported, "session.interactionPending",
                $"Session '{sessionId}' waits for an answer to a question or to a permission request: answer it, then rewind."),
            "background_work" => (AltaExitCodes.Unsupported, "session.backgroundWork",
                $"Session '{sessionId}' has background work that reports to it: wait for it to end, or cancel it (`alta job list --session {sessionId}`, `alta job cancel <job-id>`), then rewind."),
            "session_archived" => (AltaExitCodes.Unsupported, "session.archived", $"Session '{sessionId}' is archived: restore it with `alta session restore {sessionId}`, then rewind."),
            "session_changed" => (AltaExitCodes.Failure, "session.changed",
                $"Session '{sessionId}' changed while it was being {done}: nothing was done. Run the command again."),
            "unsupported_format" => (AltaExitCodes.Failure, "session.unsupportedFormat",
                $"Session '{sessionId}' cannot be {done}: its journal is not one whose turns CodeAlta reads."),
            "io_failed" => (AltaExitCodes.Failure, "session.ioFailed",
                $"The journal of session '{sessionId}' could not be read or written: the session was not {done}."),
            _ => (AltaExitCodes.Failure, "session.branchFailed", $"Session '{sessionId}' was not {done}: {status}."),
        };

    // What the records of a turn show of its prompt.
    private const int TurnPromptLength = 200;

    private static string TurnPrompt(AgentSessionTurn turn)
    {
        var preview = turn.PromptPreview;
        if (preview.Length <= TurnPromptLength)
        {
            return preview;
        }

        // A character of two code units is not cut in two.
        return preview[..(char.IsHighSurrogate(preview[TurnPromptLength - 1]) ? TurnPromptLength - 1 : TurnPromptLength)];
    }

    private static bool IsTurnPromptTruncated(AgentSessionTurn turn)
        => turn.PromptTruncated || turn.PromptPreview.Length > TurnPromptLength;

    private static async ValueTask<int> HandleSessionSendAsync(
        AltaCommandContext context,
        string? sessionId,
        PromptOptions options,
        PromptDispatchKind kind)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session send");
        }

        var targetSessionId = sessionId.Trim();
        context.ClaimSessionWork(targetSessionId);
        var targetsCallingAgentSession = IsTargetingCallingAgentSession(context, targetSessionId);
        if (targetsCallingAgentSession && kind != PromptDispatchKind.Queue && !options.QueueIfBusy)
        {
            return PermissionDenied(
                context,
                "session.selfSendDenied",
                "A running agent session cannot send a new prompt to itself. Use `alta session queue <session-id> ...` or `alta session send <session-id> --queue-if-busy ...` to enqueue follow-up work, or send to a child/peer session.");
        }

        var promptResult = await ReadPromptAsync(context, options, kind).ConfigureAwait(false);
        if (promptResult.ExitCode != AltaExitCodes.Success)
        {
            return promptResult.ExitCode;
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (await RefuseOutsideGuardAsync(context, targetSessionId).ConfigureAwait(false) is { } unguarded)
        {
            return unguarded;
        }

        // A session another machine runs takes the prompt there, under the rules of that machine.
        if (await RemoteSessionsOfAsync(context, runtime, targetSessionId).ConfigureAwait(false) is { } remote)
        {
            return await HandleRemoteSessionSendAsync(context, runtime, remote, targetSessionId, options, kind, promptResult.Prompt!).ConfigureAwait(false);
        }

        var infoResult = await ResolveSessionInfoAsync(context, targetSessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var info = infoResult.Info!;
        if (await RefuseSessionOfOtherSpaceAsync(context, info.Session.SessionId, "sends prompts to").ConfigureAwait(false) is { } otherSpace)
        {
            return otherSpace;
        }

        if (!runtime.AcceptsPromptFrom(context.Caller.SourceSessionId, info.Session))
        {
            return PromptDenied(context);
        }

        // A session another process runs (the command line, another instance) takes no prompt from here.
        if (runtime.GetSessionLeaseHolderElsewhere(info.Session.SessionId) is { } holder)
        {
            return Unsupported(context, "session.inUse",
                new SessionInUseException(info.Session.SessionId, holder.OwnerKind, holder.ProcessId).Message + " It can take a prompt here once that process ends.");
        }

        if (!targetsCallingAgentSession && PromptProvenanceOf(context) is null or AgentPromptProvenance.AgentSession
            && runtime.IsScriptChildBusy(info.Session.SessionId))
        {
            return Unsupported(context, "session.scriptBusy", SessionRuntimeService.ScriptChildBusyMessage);
        }

        var inputText = kind is PromptDispatchKind.Message or PromptDispatchKind.Request
            ? BuildPeerAgentMessage(context, info.Session, options, promptResult.Prompt!)
            : promptResult.Prompt!;
        if (!string.IsNullOrWhiteSpace(options.PromptId))
        {
            var validationExitCode = await ValidateSessionAgentPromptIdAsync(context, info, options.PromptId).ConfigureAwait(false);
            if (validationExitCode != AltaExitCodes.Success)
            {
                return validationExitCode;
            }
        }

        // What a session is handed, it does with its own tools: those of the turn it runs now, or of its next one.
        // A session that hands itself a prompt, under its own agent, gets no tool it does not have.
        if ((!IsCaller(context, info.Session.SessionId) || !string.IsNullOrWhiteSpace(options.PromptId))
            && await RefuseWiderToolsAsync(context, runtime => runtime.GetFewestDisabledToolsAsync(info.Session, options.PromptId, context.CancellationToken),
                "the session it hands this prompt to").ConfigureAwait(false) is { } wider)
        {
            return wider;
        }

        // A model, an effort or a permission mode chosen with the prompt: completed and checked as the window checks the
        // selection it sends, before anything is sent. It starts a turn: a running session takes it with a queued prompt.
        OwnedSessionSelection? selection = null;
        if (options.HasSelection)
        {
            var resolved = await ResolvePromptSelectionAsync(context, runtime, info, options, CommandPathForPrompt(kind)).ConfigureAwait(false);
            if (resolved.Selection is null)
            {
                return resolved.ExitCode;
            }

            selection = resolved.Selection;
            if (kind == PromptDispatchKind.Send && !options.QueueIfBusy && await runtime.HasActiveRunAsync(info.Session, context.CancellationToken).ConfigureAwait(false))
            {
                return Unsupported(context, "session.running",
                    "The session is running: a model, an effort or a permission mode is chosen for a new turn. Add --queue-if-busy, or use `alta session queue`.");
            }
        }

        // The sandbox chosen with the prompt is the session's from now on: saved before the prompt is given.
        if (options.Sandbox is { } sandbox)
        {
            if (await RefuseSandboxChoiceAsync(context, runtime, sandbox, info.Session.SessionId, CommandPathForPrompt(kind)).ConfigureAwait(false) is { } sandboxRefused)
            {
                return sandboxRefused;
            }

            if (!context.TryGetRequired<OwnedSessionCommandService>(nameof(OwnedSessionCommandService), out var owner))
            {
                return AltaExitCodes.ServiceUnavailable;
            }

            var saved = await owner.SetSandboxAsync(info.Session.SessionId, sandbox, context.CancellationToken).ConfigureAwait(false);
            if (saved.Status != "ok")
            {
                return Unsupported(context, "session.sandboxUnavailable", $"The sandbox of session '{info.Session.SessionId}' cannot be chosen now ({saved.Status}).");
            }
        }

        var executionOptions = await BuildExecutionOptionsForSessionAsync(context, info, options.PromptId, completeModel: kind != PromptDispatchKind.Queue, selection).ConfigureAwait(false);
        IReadOnlyList<AgentInputItem> attached = [];
        if (!string.IsNullOrWhiteSpace(options.AttachmentsPath))
        {
            // Files join a new turn, wait with the prompt in the queue, or are steered into the turn that runs.
            if (kind is not (PromptDispatchKind.Send or PromptDispatchKind.Queue or PromptDispatchKind.Steer))
                return Unsupported(context, "session.attachments", "Attachments go with a new, a queued or a steered prompt.");
            if (kind == PromptDispatchKind.Send && !options.QueueIfBusy && await runtime.HasActiveRunAsync(info.Session, context.CancellationToken).ConfigureAwait(false))
                return Unsupported(context, "session.running", "The session is working. Attachments wait until it is idle, or go with --queue-if-busy.");
            var providerKey = selection?.ProviderKey ?? info.Session.ResolvedProviderKey;
            var modelId = selection?.ModelId ?? info.Session.ModelId;
            if (kind == PromptDispatchKind.Steer)
            {
                // The files go to the model of the turn that runs: the session's choice may already be the next turn's.
                var running = (await runtime.GetCurrentStateAsync(info.Session.SessionId, context.CancellationToken).ConfigureAwait(false)).Entry;
                if (running?.ActiveRunId is null)
                    return Unsupported(context, "session.steerUnsupported", "No turn of the session runs: send the prompt instead.");
                providerKey = running.ProviderKey;
                modelId = running.ModelId ?? (await FindStartingModelAsync(context, providerKey, running.ReasoningEffort).ConfigureAwait(false)).ModelId;
            }

            // Saved before the session is looked at again: a turn that starts meanwhile finds them ready to queue.
            var prepared = await PreparePromptAttachmentsAsync(context, info, providerKey, modelId, options.AttachmentsPath, CommandPathForPrompt(kind)).ConfigureAwait(false);
            if (prepared.ExitCode != AltaExitCodes.Success) return prepared.ExitCode;
            attached = prepared.Items;
        }

        AgentInput agentInput;
        if (attached.Count == 0)
        {
            agentInput = AgentInput.Text(inputText);
        }
        else
        {
            var items = new List<AgentInputItem>(attached.Count + 1);
            if (!string.IsNullOrWhiteSpace(inputText)) items.Add(new AgentInputItem.Text(inputText));
            items.AddRange(attached);
            agentInput = new AgentInput(items);
        }

        try
        {
            if (kind == PromptDispatchKind.Queue)
            {
                if (await ApplyQueuedSelectionAsync(context, runtime, info, options, selection).ConfigureAwait(false) is { } refused)
                {
                    return refused;
                }

                var queueItem = await runtime.QueuePromptAsync(
                    info.Session,
                    inputText,
                    kind.ToString().ToLowerInvariant(),
                    CreateProvenance(context),
                    attached,
                    context.CancellationToken).ConfigureAwait(false);
                WritePromptResult(context, "alta.session.queued", info.Session, null, queueItem.QueueItemId, queued: true, kind, inputText);
                return AltaExitCodes.Success;
            }

            if (options.QueueIfBusy && (targetsCallingAgentSession || await runtime.HasActiveRunAsync(info.Session, context.CancellationToken).ConfigureAwait(false)))
            {
                if (await ApplyQueuedSelectionAsync(context, runtime, info, options, selection).ConfigureAwait(false) is { } refused)
                {
                    return refused;
                }

                var queueItem = await runtime.QueuePromptAsync(
                    info.Session,
                    inputText,
                    kind.ToString().ToLowerInvariant(),
                    CreateProvenance(context),
                    attached,
                    context.CancellationToken).ConfigureAwait(false);
                WritePromptResult(context, "alta.session.queued", info.Session, null, queueItem.QueueItemId, queued: true, kind, inputText);
                return AltaExitCodes.Success;
            }

            var augmentation = await BuildPluginAgentRunAugmentationAsync(context, info, executionOptions, agentInput).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(augmentation.CancelReason))
            {
                return PermissionDenied(context, "plugin.runCancelled", augmentation.CancelReason);
            }

            agentInput = augmentation.Input;
            executionOptions = augmentation.ExecutionOptions;

            // The mode is the session's from this send on, as a send of the window gives it: at once, to the attachment.
            if (selection?.PermissionMode is { } chosenMode
                && await SetSessionPermissionModeAsync(context, info.Session.SessionId, chosenMode).ConfigureAwait(false) is { } modeRefused)
            {
                return modeRefused;
            }

            // Inter-session communication must reach the recipient's current turn, just like
            // automatic child notifications. An ordinary SendAsync waits behind the whole run;
            // its detached acknowledgement is not evidence that this new input was delivered.
            // A prompt that chooses a model or a mode starts a turn of its own.
            var steerPeer = attached.Count == 0 && selection is null && IsAgentCaller(context) && !targetsCallingAgentSession
                && await runtime.HasActiveRunAsync(info.Session, context.CancellationToken).ConfigureAwait(false);
            if (kind == PromptDispatchKind.Steer || steerPeer)
            {
                AgentRunId? steeredRunId = null;
                // What the sender names to take the prompt back (`session unsteer`) while the run has not given it to the model.
                var withdrawalId = kind == PromptDispatchKind.Steer ? "steer-" + Guid.NewGuid().ToString("N") : null;
                try
                {
                    steeredRunId = await context.ObserveOriginalAsync(runtime.SteerWithCopiesAsync(
                        info.Session,
                        executionOptions,
                        new AgentSteerOptions
                        {
                            Input = agentInput, SourceSessionId = IsAgentCaller(context) ? context.Caller.SourceSessionId : null,
                            Provenance = PromptProvenanceOf(context), WithdrawalId = withdrawalId,
                            IsNonHumanCaller = IsNonHumanCaller(context),
                            IsRelayed = context.Caller.OnBehalfOfUser,
                        },
                        attached,
                        context.CancellationToken)).ConfigureAwait(false);
                }
                catch (Exception failure) when (kind != PromptDispatchKind.Steer
                    && failure is InvalidOperationException or NotSupportedException
                    && !AltaRetentionAdmission.ContainsRetainedDependency(failure))
                {
                    // The turn can finish between the active check and steering. Send normally
                    // in that case; a provider that cannot steer a still-running turn gets an
                    // explicit durable queue item rather than a hidden detached send waiter.
                    if (await runtime.HasActiveRunAsync(info.Session, context.CancellationToken).ConfigureAwait(false))
                    {
                        var queueItem = await runtime.QueuePromptAsync(info.Session, inputText,
                            kind.ToString().ToLowerInvariant(), CreateProvenance(context), context.CancellationToken).ConfigureAwait(false);
                        WritePromptResult(context, "alta.session.queued", info.Session, null, queueItem.QueueItemId, queued: true, kind, inputText);
                        return AltaExitCodes.Success;
                    }
                }

                // Receipt/provenance failure after accepted steering must not deliver the input again.
                if (steeredRunId is { } acceptedRunId)
                {
                    await runtime.RecordPromptSubmissionAsync(info.Session, acceptedRunId.Value, kind.ToString().ToLowerInvariant(), inputText,
                        CreateProvenance(context), steered: true, context.CancellationToken).ConfigureAwait(false);
                    WritePromptResult(context, "alta.session.steered", info.Session, acceptedRunId.Value, null, queued: false, kind, inputText, withdrawalId);
                    return AltaExitCodes.Success;
                }
            }

            var detach = options.NoWait || ShouldDetachPromptSubmission(context);
            var sendTask = runtime.SendAsync(
                info.Session,
                executionOptions,
                new AgentSendOptions
                {
                    Input = agentInput, SourceSessionId = IsAgentCaller(context) ? context.Caller.SourceSessionId : null,
                    Provenance = PromptProvenanceOf(context),
                    IsNonHumanCaller = IsNonHumanCaller(context),
                    IsRelayed = context.Caller.OnBehalfOfUser,
                },
                detach ? CancellationToken.None : context.CancellationToken);

            if (detach && await WaitForAgentSubmissionAckAsync(runtime, info.Session, sendTask, context.CancellationToken).ConfigureAwait(false) && !sendTask.IsCompleted)
            {
                _ = ObserveDetachedPromptSubmissionAsync(sendTask);
                await runtime.RecordPromptSubmissionAsync(info.Session, runId: null, kind.ToString().ToLowerInvariant(), inputText,
                    CreateProvenance(context), steered: false, CancellationToken.None).ConfigureAwait(false);
                WritePromptResult(context, kind is PromptDispatchKind.Message or PromptDispatchKind.Request ? "alta.session.message.sent" : "alta.session.submitted", info.Session, runId: null, queueItemId: null, queued: false, kind, inputText);
                return AltaExitCodes.Success;
            }

            var submittedRunId = await context.ObserveOriginalAsync(sendTask).ConfigureAwait(false);
            await runtime.RecordPromptSubmissionAsync(info.Session, submittedRunId.Value, kind.ToString().ToLowerInvariant(), inputText,
                CreateProvenance(context), steered: false, context.CancellationToken).ConfigureAwait(false);
            WritePromptResult(context, kind is PromptDispatchKind.Message or PromptDispatchKind.Request ? "alta.session.message.sent" : "alta.session.submitted", info.Session, submittedRunId.Value, null, queued: false, kind, inputText);
            return AltaExitCodes.Success;
        }
        catch (Exception ex) when (kind == PromptDispatchKind.Steer && ex is InvalidOperationException or NotSupportedException)
        {
            return Unsupported(context, "session.steerUnsupported", ex.Message);
        }
    }

    // The names and the descriptions of the permission modes CodeAlta knows, as the composer of the window shows them.
    private static readonly FrozenDictionary<string, (string Name, string Description)> PermissionModeNames = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["default"] = ("Ask first", "Always ask before making changes."),
        ["acceptEdits"] = ("Accept edits", "Accept file edits; ask before commands."),
        ["plan"] = ("Plan", "Claude Code plans and changes nothing."),
        ["auto"] = ("Auto", "Claude Code handles permission decisions."),
        ["assisted"] = ("Assisted Permissions", "Copilot reviews actions; asks when unsure."),
        ["dontAsk"] = ("Don't ask", "Never ask; refuse what is not already allowed."),
        ["bypassPermissions"] = ("Bypass permissions", "Accept all permissions."),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static async ValueTask<int> HandleSessionChoicesAsync(AltaCommandContext context, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required outside a session caller.", "alta session choices");
        }

        if (!context.TryGetRequired<OwnedSessionCommandService>(nameof(OwnedSessionCommandService), out var commands))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId.Trim()).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var session = infoResult.Info!.Session;
        if (await RefuseSessionOfOtherSpaceAsync(context, session.SessionId, "reads the choices of").ConfigureAwait(false) is { } otherSpace)
        {
            return otherSpace;
        }

        // The very choices the composer of the window reads, with the models of the provider asked for when it has not
        // reported them yet.
        var choices = await commands.GetSelectionChoicesAsync(session.SessionId, context.CancellationToken).ConfigureAwait(false);
        if (choices is null)
        {
            return NotFound(context, "session.notFound", $"Session '{session.SessionId}' has no choices: it is unknown, or CodeAlta is closing.");
        }

        // The providers it can be moved to with `alta session set_provider`: the enabled ones of its space.
        var spaceProviders = await commands.GetSessionSpaceProvidersAsync(session.SessionId, context.CancellationToken).ConfigureAwait(false);

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.choices",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = session.SessionId,
            current = new
            {
                providerKey = choices.Current.ProviderKey,
                modelId = choices.Current.ModelId,
                reasoningEffort = choices.Current.ReasoningEffort is { } effort ? AltaModelRef.ToWireName(effort) : null,
                agentPromptId = choices.Current.AgentPromptId,
                permissionMode = choices.Current.PermissionMode,
            },
            models = choices.Models.Select(static model => new
            {
                id = model.Id,
                name = model.Name,
                efforts = model.Efforts.Select(AltaModelRef.ToWireName).ToArray(),
                startEffort = model.StartEffort is { } start ? AltaModelRef.ToWireName(start) : null,
                effortsComplete = model.EffortsComplete ? true : (bool?)null,
                imageInput = model.ImageInput,
            }).ToArray(),
            // The order the models are in: provider, name or name_version.
            modelsOrder = ModelOrdering.Format(choices.ModelOrder),
            prompts = choices.Prompts.Select(static prompt => new { id = prompt.Id, name = prompt.Name }).ToArray(),
            permissionModes = choices.PermissionModes.Select(static mode => PermissionModeNames.TryGetValue(mode, out var known)
                ? new { id = mode, name = known.Name, description = (string?)known.Description }
                : new { id = mode, name = mode, description = (string?)null }).ToArray(),
            defaultPermissionMode = choices.DefaultPermissionMode,
            tier = choices.Tier,
            sandbox = await SandboxChoicesAsync(context, session.SessionId).ConfigureAwait(false),
            providers = spaceProviders?.Providers.Take(32).Select(static provider => new
            {
                providerKey = provider.ProviderId.Value,
                name = string.IsNullOrWhiteSpace(provider.DisplayName) ? provider.ProviderId.Value : provider.DisplayName,
            }).ToArray(),
        });
        return AltaExitCodes.Success;
    }

    // Completes and checks the model, the effort, the agent prompt and the permission mode named with a prompt against the
    // choices of the session, as the window checks the selection it sends; null with the error written when refused.
    private static async Task<(int ExitCode, OwnedSessionSelection? Selection)> ResolvePromptSelectionAsync(AltaCommandContext context,
        SessionRuntimeService runtime, AltaSessionInfo info, PromptOptions options, string commandPath)
    {
        if (!context.TryGetRequired<OwnedSessionCommandService>(nameof(OwnedSessionCommandService), out var commands))
        {
            return (AltaExitCodes.ServiceUnavailable, null);
        }

        var session = info.Session;
        var check = await commands.CheckSelectionAsync(session.SessionId, options.Model, options.Reasoning, NormalizeOptionalText(options.PromptId),
            options.PermissionMode, context.CancellationToken).ConfigureAwait(false);
        var provider = session.ResolvedProviderKey;
        var models = check.Choices?.Models ?? [];
        int? refused = check.Status switch
        {
            OwnedSelectionCheck.Ok => null,
            OwnedSelectionCheck.InvalidModel when options.Model is not null => UsageError(context, "usage.invalidModel", models.Count == 0
                ? $"The provider '{provider}' lists no model now: leave --model out, or try again once it is ready."
                : $"--model is one of the models of the provider '{provider}': {List(models.Select(static model => model.Id))}. `alta session choices {session.SessionId}` lists them.", commandPath),
            OwnedSelectionCheck.InvalidModel => UsageError(context, "usage.invalidReasoning",
                $"The session runs with a model its provider '{provider}' does not list now: name one with --model.", commandPath),
            OwnedSelectionCheck.InvalidEffort => UsageError(context, "usage.invalidReasoning",
                models.FirstOrDefault(model => model.Id == (options.Model ?? check.Choices?.Current.ModelId)) is { Efforts.Count: > 0 } model
                    ? $"--reasoning is one of the efforts of the model '{model.Id}': {List(model.Efforts.Select(AltaModelRef.ToWireName))}."
                    : "--reasoning is not an effort of that model.", commandPath),
            OwnedSelectionCheck.InvalidPrompt => NotFound(context, "prompt.notFound", $"The session cannot run the agent prompt '{options.PromptId}'."),
            OwnedSelectionCheck.InvalidMode when runtime.ManagedPolicies.Current.Refusal(options.PermissionMode) is { } policy => UsageError(context, "usage.invalidPermissionMode",
                check.Choices?.PermissionModes is { Count: > 0 } allowed ? $"{policy} --permission-mode is one of: {List(allowed)}." : policy, commandPath),
            OwnedSelectionCheck.InvalidMode => UsageError(context, "usage.invalidPermissionMode", check.Choices?.PermissionModes is not { Count: > 0 } modes
                ? $"The provider '{provider}' offers no permission mode: leave --permission-mode out."
                : $"--permission-mode is one of the modes of the provider '{provider}': {List(modes)}, or `provider` for the one it is configured with.", commandPath),
            _ => NotFound(context, "session.notFound", $"Session '{session.SessionId}' has no choices: it is unknown, or CodeAlta is closing."),
        };
        if (refused is { } exitCode)
        {
            return (exitCode, null);
        }

        // A session that asks the user first gives no session a mode that asks less, as it creates none.
        if (options.PermissionMode is { } mode && !runtime.MayGivePermissionMode(context.Caller.SourceSessionId, provider, mode))
        {
            return (PermissionDenied(context, "session.permissionModeDenied",
                $"The user reviews what this session does: it cannot give a session the permission mode '{mode}', which asks less. Leave --permission-mode out, or name a mode that asks at least as much."), null);
        }

        return (AltaExitCodes.Success, check.Selection);

        static string List(IEnumerable<string> values)
        {
            var listed = values.Take(41).ToArray();
            return listed.Length > 40 ? string.Join(", ", listed.Take(40)) + ", ..." : string.Join(", ", listed);
        }
    }

    // What a queued prompt chooses is the session's once it is queued: the queued prompt and the next turns run with it.
    // The agent prompt and the model wait for the drain of the queue, which attaches the session again with them; the
    // permission mode applies at once, as the one chosen in the composer of the window. Null when applied.
    private static async Task<int?> ApplyQueuedSelectionAsync(AltaCommandContext context, SessionRuntimeService runtime, AltaSessionInfo info,
        PromptOptions options, OwnedSessionSelection? selection)
    {
        var promptId = NormalizeOptionalText(options.PromptId);
        if (selection is null && promptId is null)
        {
            return null;
        }

        if (selection?.PermissionMode is { } mode && await SetSessionPermissionModeAsync(context, info.Session.SessionId, mode).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var session = info.Session;
        var model = CreateModelSelection(session, info.Preference);
        if (selection is { ModelId: { } modelId })
        {
            await runtime.SetActiveSessionModelAsync(session.SessionId, modelId, selection.ReasoningEffort, context.CancellationToken).ConfigureAwait(false);
            session.ModelId = modelId;
            session.ReasoningEffort = selection.ReasoningEffort;
            model = new AltaModelSelection
            {
                ProviderKey = model.ProviderKey,
                ModelId = modelId,
                ReasoningEffort = selection.ReasoningEffort,
                ModelRef = AltaModelRef.Format(model.ProviderKey, modelId, selection.ReasoningEffort),
            };
        }

        if (promptId is not null)
        {
            session.AgentPromptId = promptId;
            await runtime.SetActiveSessionAgentPromptIdAsync(session.SessionId, promptId, context.CancellationToken).ConfigureAwait(false);
        }

        if (promptId is not null || selection?.ModelId is not null)
        {
            await runtime.PersistSessionLocalStateAsync(session, context.CancellationToken).ConfigureAwait(false);
            await PersistSessionPreferenceAsync(context, session, model, promptId).ConfigureAwait(false);
        }

        return null;
    }

    // Gives a session a permission mode through the owner of the sessions, as the window gives it; null when it is given.
    private static async Task<int?> SetSessionPermissionModeAsync(AltaCommandContext context, string sessionId, string mode)
    {
        if (!context.TryGetRequired<OwnedSessionCommandService>(nameof(OwnedSessionCommandService), out var commands))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var result = await commands.SetPermissionModeAsync(sessionId, mode, context.CancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            "ok" => null,
            "busy" => Unsupported(context, "session.busy", "The provider of the session is being changed, or the session deleted: its permission mode stays as it is. Nothing was sent; try again."),
            _ => Unsupported(context, "session.permissionModeUnavailable", $"CodeAlta cannot change the permission mode of this session now ({result.Status}). Nothing was sent."),
        };
    }

    private static async ValueTask<int> HandleSessionSetAgentAsync(AltaCommandContext context, string? sessionId, string? promptId)
    {
        context.ClaimSessionWork(sessionId);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required outside a session caller.", "alta session set_agent");
        }

        if (string.IsNullOrWhiteSpace(promptId))
        {
            return UsageError(context, "usage.missingPrompt", "--prompt-id is required.", "alta session set_agent");
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var info = infoResult.Info!;
        var normalizedPromptId = NormalizeOptionalText(promptId) ?? AgentPromptCatalog.DefaultPromptName;
        var validationExitCode = await ValidateSessionAgentPromptIdAsync(context, info, normalizedPromptId).ConfigureAwait(false);
        if (validationExitCode != AltaExitCodes.Success)
        {
            return validationExitCode;
        }

        if (await RefuseSessionOfOtherSpaceAsync(context, info.Session.SessionId, "changes the agent of").ConfigureAwait(false) is { } otherSpace)
        {
            return otherSpace;
        }

        if (await RefuseWiderToolsAsync(context, runtime => runtime.GetDisabledToolsAsync(info.Session, normalizedPromptId, context.CancellationToken),
                $"the session under the agent prompt '{normalizedPromptId}'").ConfigureAwait(false) is { } wider)
        {
            return wider;
        }

        info.Session.AgentPromptId = normalizedPromptId;
        await runtime.PersistSessionLocalStateAsync(info.Session, context.CancellationToken).ConfigureAwait(false);
        await runtime.SetActiveSessionAgentPromptIdAsync(info.Session.SessionId, normalizedPromptId, context.CancellationToken).ConfigureAwait(false);
        await PersistSessionPreferenceAsync(context, info.Session, CreateModelSelection(info.Session, info.Preference), normalizedPromptId).ConfigureAwait(false);

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.agent_set",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = info.Session.SessionId,
            promptId = normalizedPromptId,
            agentPromptId = normalizedPromptId,
            modelSelection = ToModelSelectionPayload(CreateModelSelection(info.Session, info.Preference), normalizedPromptId),
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionTitleAsync(AltaCommandContext context, string? sessionId, string? title, string? mode)
    {
        context.ClaimSessionWork(sessionId);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required outside a session caller.", "alta session title");
        }

        // `default` is no mode of its own: the session follows the setting again.
        AgentSessionTitleMode? ownMode = null;
        var changeMode = mode is not null;
        if (changeMode && !string.Equals(mode!.Trim(), "default", StringComparison.OrdinalIgnoreCase))
        {
            ownMode = AgentSessionTitles.ParseMode(mode);
            if (ownMode is null)
            {
                return UsageError(context, "usage.invalidTitleMode", "--mode must be first_prompt, last_message, model or default.", "alta session title");
            }
        }

        if (title is not null)
        {
            title = title.Trim();
            if (SessionRuntimeService.SessionTitleError(title) is { } error)
            {
                return UsageError(context, "usage.invalidTitle", error, "alta session title");
            }
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        var resolvedSessionId = infoResult.Info!.Session.SessionId;
        var changed = title is not null || changeMode;
        var refusal = AltaExitCodes.Success;
        async ValueTask<bool> AuthorizeAsync(SessionViewDescriptor session)
        {
            if (session.Status == SessionViewStatus.Archived) refusal = MobileArchivedRefused(context);
            else if (!await MobileCanChangeSessionAsync(context, session).ConfigureAwait(false)) refusal = MobileSpaceRefused(context);
            return refusal == AltaExitCodes.Success;
        }
        var state = changed
            ? await runtime.SetSessionTitleAsync(resolvedSessionId, title, changeMode, ownMode, IsMobileCaller(context) ? AuthorizeAsync : null,
                context.CancellationToken).ConfigureAwait(false)
            : await runtime.GetSessionTitleAsync(resolvedSessionId, context.CancellationToken).ConfigureAwait(false);
        if (refusal != AltaExitCodes.Success) return refusal;
        if (state is null)
        {
            return NotFound(context, "session.notFound", $"Session '{sessionId}' was not found.");
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.title",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = state.SessionId,
            title = state.Title,
            titleSource = AgentSessionTitles.NameOf(state.Source),
            titleMode = AgentSessionTitles.NameOf(state.Mode),
            titleModeFrom = state.OwnMode ? "session" : "setting",
            changed,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionAbortAsync(AltaCommandContext context, string? sessionId, string? reason, bool subAgents = false, bool includeSelf = false)
    {
        const string CommandPath = "alta session abort";
        if (includeSelf && !subAgents)
        {
            return UsageError(context, "usage.includeSelfWithoutSubAgents", "--include-self is used with --sub-agents. To abort a single session, run `alta session abort <session-id>`.", CommandPath);
        }

        var targetSessionId = subAgents ? FirstNonEmpty(sessionId, context.Caller.SourceSessionId) : NormalizeOptionalText(sessionId);
        if (targetSessionId is null)
        {
            return UsageError(context, "usage.missingSession", subAgents ? "Session id is required outside a session caller." : "Session id is required.", CommandPath);
        }

        context.ClaimSessionWork(targetSessionId);
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (await RefuseOutsideGuardAsync(context, targetSessionId).ConfigureAwait(false) is { } unguarded)
        {
            return unguarded;
        }

        var info = await ResolveSessionInfoAsync(context, targetSessionId).ConfigureAwait(false);
        if (info.ExitCode != AltaExitCodes.Success)
        {
            return info.ExitCode;
        }

        var resolvedId = info.Info!.Session.SessionId;
        if (await RefuseSessionOfOtherSpaceAsync(context, resolvedId, "aborts").ConfigureAwait(false) is { } otherSpace)
        {
            return otherSpace;
        }

        if (!subAgents)
        {
            try
            {
                await runtime.AbortAsync(resolvedId, context.CancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                return Unsupported(context, "session.abortUnsupported", ex.Message);
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.session.aborted",
                version = 1,
                correlationId = context.CorrelationId,
                sessionId = resolvedId,
                reason,
                abortedBy = CreateProvenance(context),
            });
            return AltaExitCodes.Success;
        }

        var treeIds = await runtime.ListSessionTreeAsync(resolvedId, context.CancellationToken).ConfigureAwait(false);
        var descendantIds = new HashSet<string>(treeIds.Skip(1), StringComparer.OrdinalIgnoreCase);

        if (includeSelf && IsTargetingCallingAgentSession(context, resolvedId))
        {
            return Unsupported(context, "session.selfAbortTree",
                "A running agent session cannot pass --include-self on itself. Omit --include-self to stop its sub-agents without deadlocking its own run.");
        }

        if (NormalizeOptionalText(context.Caller.SourceSessionId) is { } callerId
            && descendantIds.Contains(callerId))
        {
            return Unsupported(context, "session.selfAbortTree",
                "A running agent session cannot run --sub-agents on an ancestor session that includes itself.");
        }

        foreach (var descendantId in descendantIds)
        {
            if (await RefuseSessionOfOtherSpaceAsync(context, descendantId, "aborts").ConfigureAwait(false) is { } childOtherSpace)
            {
                return childOtherSpace;
            }

            if (await RefuseOutsideGuardAsync(context, descendantId).ConfigureAwait(false) is { } childUnguarded)
            {
                return childUnguarded;
            }

            var descriptor = await runtime.TryGetActiveSessionDescriptorAsync(descendantId, context.CancellationToken).ConfigureAwait(false)
                ?? await runtime.TryGetRecoverableSessionAsync(descendantId, context.CancellationToken).ConfigureAwait(false);
            if (descriptor is not null
                && await RefuseOtherSessionToSandboxAsync(context, descriptor).ConfigureAwait(false) is { } childOutsideSandbox)
            {
                return childOutsideSandbox;
            }
        }

        var normalizedReason = NormalizeOptionalText(reason);
        var effectiveReason = normalizedReason ?? (IsAgentCaller(context) ? $"stopped by session {context.Caller.SourceSessionId}" : "stopped by user");
        StopSubAgentsResult stopped;
        try
        {
            stopped = await runtime.StopSubAgentsAsync(resolvedId, includeRoot: includeSelf, reason: effectiveReason, cancellationToken: context.CancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return Unsupported(context, "session.abortUnsupported", ex.Message);
        }

        var rootStopped = includeSelf && stopped.Stopped.Contains(resolvedId, StringComparer.OrdinalIgnoreCase);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.aborted",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = resolvedId,
            subAgents = true,
            includeSelf,
            stoppedSessionIds = stopped.Stopped,
            stoppedCount = stopped.Stopped.Count,
            clearedQueuedPrompts = stopped.ClearedQueuedPrompts,
            rootStopped,
            reason = normalizedReason,
            abortedBy = CreateProvenance(context),
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSessionCompactAsync(AltaCommandContext context, string? sessionId, bool submit)
    {
        context.ClaimSessionWork(sessionId);
        if (submit)
        {
            return Unsupported(context, "session.compactSubmitUnsupported", "--submit after compaction is not supported by the current runtime.");
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return UsageError(context, "usage.missingSession", "Session id is required.", "alta session compact");
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var info = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (info.ExitCode != AltaExitCodes.Success)
        {
            return info.ExitCode;
        }

        var sessionInfo = info.Info!;
        var executionOptions = await BuildExecutionOptionsForSessionAsync(context, sessionInfo, promptId: null).ConfigureAwait(false);
        await runtime.CompactAsync(sessionInfo.Session, executionOptions, context.CancellationToken).ConfigureAwait(false);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.compacted",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = sessionInfo.Session.SessionId,
            compactedBy = CreateProvenance(context),
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleReminderCreateAsync(AltaCommandContext context, ReminderCreateOptions options)
    {
        context.ClaimSessionWork(FirstNonEmpty(options.SessionId, context.Caller.SourceSessionId));
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out _))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (!TryGetReminderService(context, out var reminderService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (!TryParseReminderDuration(options.Duration, out var duration, out var durationError))
        {
            return UsageError(context, "usage.invalidDuration", durationError, "alta reminder create");
        }

        if (!TryParseReminderRepeat(options.Repeat, out var repeat, out var repeatError))
        {
            return UsageError(context, "usage.invalidRepeat", repeatError, "alta reminder create");
        }

        var contentResult = await ReadReminderContentAsync(context, options).ConfigureAwait(false);
        if (contentResult.ExitCode != AltaExitCodes.Success)
        {
            return contentResult.ExitCode;
        }

        var targetSessionId = FirstNonEmpty(options.SessionId, context.Caller.SourceSessionId);
        if (string.IsNullOrWhiteSpace(targetSessionId))
        {
            return UsageError(context, "usage.missingSession", "A target session id is required outside a session caller. Use --session <session-id>.", "alta reminder create");
        }

        if (await RefuseOutsideGuardAsync(context, targetSessionId).ConfigureAwait(false) is { } unguarded)
        {
            return unguarded;
        }

        var infoResult = await ResolveSessionInfoAsync(context, targetSessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        // A reminder for another session is a prompt it is handed.
        if (await RefuseSessionOfOtherSpaceAsync(context, infoResult.Info!.Session.SessionId, "sends prompts to").ConfigureAwait(false) is { } otherSpace)
        {
            return otherSpace;
        }

        if (!IsCaller(context, infoResult.Info!.Session.SessionId)
            && await RefuseWiderToolsAsync(context, runtime => runtime.GetFewestDisabledToolsAsync(infoResult.Info!.Session, null, context.CancellationToken),
                "the session the reminder is for").ConfigureAwait(false) is { } wider)
        {
            return wider;
        }

        if (context.Services.Get<SessionRuntimeService>()?.AcceptsPromptFrom(context.Caller.SourceSessionId, infoResult.Info!.Session) == false)
        {
            return PromptDenied(context);
        }

        AltaReminderDescriptor descriptor;
        AltaReminderNotificationFailure? notificationFailure;
        try
        {
            descriptor = reminderService.Create(new AltaReminderCreateRequest
            {
                TargetSessionId = infoResult.Info!.Session.SessionId,
                Content = contentResult.Prompt!,
                Duration = duration,
                RepeatCount = repeat,
                SourceSessionId = context.Caller.SourceSessionId,
                SourceAgentId = context.Caller.SourceAgentId,
                SourceProjectId = context.Caller.SourceProjectId,
                PluginRuntimeKey = context.Caller.PluginRuntimeKey,
                Cwd = context.Cwd,
            }, out notificationFailure);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return UsageError(context, "usage.invalidReminder", ex.Message, "alta reminder create");
        }
        catch (ArgumentException ex)
        {
            return UsageError(context, "usage.invalidReminder", ex.Message, "alta reminder create");
        }

        WriteReminder(context, "alta.reminder.created", descriptor);
        WriteReminderNotificationFailure(context, notificationFailure, historical: false);
        return AltaExitCodes.Success;
    }

    // A sandboxed session lists and deletes the reminders of itself and of the sessions of its sandbox alone: those of
    // the others say what they work on, and wake them. Null when allowed.
    private static async Task<int?> RefuseRemindersToSandboxAsync(AltaCommandContext context, string? sessionId, string? reminderId)
    {
        if (await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is null) return null;
        var target = NormalizeOptionalText(sessionId)
                     ?? (NormalizeOptionalText(reminderId) is { } id && TryGetReminderService(context, out var reminders)
                         ? reminders.List(null, includeCompleted: true).FirstOrDefault(reminder => string.Equals(reminder.ReminderId, id, StringComparison.Ordinal))?.TargetSessionId
                         : null);
        return target is not null && !IsCaller(context, target) && await ResolveSessionInfoAsync(context, target).ConfigureAwait(false) is { ExitCode: not AltaExitCodes.Success } refused
            ? refused.ExitCode
            : null;
    }

    // The reminders a list shows without a session: those of every session, or of the calling one when it is sandboxed.
    private static async Task<string?> OwnReminderScopeAsync(AltaCommandContext context, string? sessionId)
        => NormalizeOptionalText(sessionId) is null && await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is not null
            ? context.Caller.SourceSessionId
            : sessionId;

    private static int HandleReminderList(AltaCommandContext context, string? sessionId, bool includeCompleted)
    {
        if (!TryGetReminderService(context, out var reminderService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var reminders = reminderService.List(sessionId, includeCompleted);
        foreach (var reminder in reminders)
        {
            WriteReminder(context, "alta.reminder.item", reminder);
        }

        WriteSummary(context, "alta.reminder.summary", reminders.Count, truncated: false);
        var notificationFailure = reminderService.GetLastNotificationFailure();
        if (notificationFailure is not null && (string.IsNullOrWhiteSpace(sessionId)
            || string.Equals(notificationFailure.TargetSessionId, sessionId, StringComparison.OrdinalIgnoreCase)))
        {
            WriteReminderNotificationFailure(context, notificationFailure, historical: true);
        }
        return AltaExitCodes.Success;
    }

    private static int HandleReminderDelete(AltaCommandContext context, string? reminderId)
    {
        if (string.IsNullOrWhiteSpace(reminderId))
        {
            return UsageError(context, "usage.missingReminder", "Reminder id is required.", "alta reminder delete");
        }

        if (!TryGetReminderService(context, out var reminderService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (!reminderService.TryDelete(reminderId, out var descriptor, out var notificationFailure))
        {
            return NotFound(context, "reminder.notFound", $"Reminder '{reminderId}' was not found.");
        }

        WriteReminder(context, "alta.reminder.deleted", descriptor!);
        WriteReminderNotificationFailure(context, notificationFailure, historical: false);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandlePromptListAsync(AltaCommandContext context, PromptManagementOptions options)
    {
        var queryResult = await BuildPromptQueryAsync(context, options.Project).ConfigureAwait(false);
        if (queryResult.ExitCode != AltaExitCodes.Success)
        {
            return queryResult.ExitCode;
        }

        var catalog = PromptCatalogOf(context);
        // A session lists the agent prompts of its own space.
        var space = options.System ? null : await CallerSpaceFilterAsync(context).ConfigureAwait(false);
        var records = options.System
            ? catalog.ListSystemPrompts(queryResult.Query!).Where(prompt => ScopeMatches(options.Scope, prompt.SourceKind)).Select(prompt => CreateSystemPromptRecord(context, prompt, options.Verbose))
            : AgentPromptCatalog.InSpace(catalog.ListPrompts(queryResult.Query!), space).Where(prompt => ScopeMatches(options.Scope, prompt.SourceKind)).Select(prompt => CreateAgentPromptRecord(context, prompt, options.Verbose));
        var count = 0;
        foreach (var record in records)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            count++;
        }

        WriteSummary(context, "alta.prompt.summary", count, truncated: false);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandlePromptShowAsync(AltaCommandContext context, string? promptId, PromptManagementOptions options)
    {
        if (string.IsNullOrWhiteSpace(promptId))
        {
            return UsageError(context, "usage.missingPrompt", "Prompt id is required.", "alta prompt show");
        }

        var queryResult = await BuildPromptQueryAsync(context, options.Project).ConfigureAwait(false);
        if (queryResult.ExitCode != AltaExitCodes.Success)
        {
            return queryResult.ExitCode;
        }

        var catalog = PromptCatalogOf(context);
        if (options.System)
        {
            var prompt = SelectPromptForShow(catalog.ListSystemPrompts(queryResult.Query!), promptId.Trim(), options.Scope);
            if (prompt is null)
            {
                return NotFound(context, "prompt.notFound", $"System prompt '{promptId}' was not found in scope '{options.Scope}'.");
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, CreateSystemPromptRecord(context, prompt, includeContent: true));
            return AltaExitCodes.Success;
        }

        var agentPrompt = SelectPromptForShow(catalog.ListPrompts(queryResult.Query!), promptId.Trim(), options.Scope);
        if (agentPrompt is null)
        {
            return NotFound(context, "prompt.notFound", $"Agent prompt '{promptId}' was not found in scope '{options.Scope}'.");
        }

        if (RefuseOutsideCallerSpace(context, await CallerSpaceFilterAsync(context).ConfigureAwait(false), SpaceResourceKind.Prompt, agentPrompt.PromptName, "prompt.notInSpace", out var refused))
        {
            return refused;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, CreateAgentPromptRecord(context, agentPrompt, includeContent: true));
        return AltaExitCodes.Success;
    }

    private static ValueTask<int> HandlePromptCreateAsync(AltaCommandContext context, string? promptId, PromptManagementOptions options)
        => HandlePromptMutationAsync(context, promptId, options, create: true);

    private static ValueTask<int> HandlePromptEditAsync(AltaCommandContext context, string? promptId, PromptManagementOptions options)
        => HandlePromptMutationAsync(context, promptId, options, create: false);

    private static async ValueTask<int> HandlePromptMutationAsync(AltaCommandContext context, string? promptId, PromptManagementOptions options, bool create)
    {
        var commandPath = create ? "alta prompt create" : "alta prompt edit";
        // The `disabled_tools` of an agent prompt are what some sessions do without: a prompt of the same id in a
        // project replaces the global one, and an edit drops them.
        if (await RefuseSettingsChangeAsync(context, create ? "create a prompt" : "edit a prompt").ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (options.Scope == "all")
            {
                return UsageError(context, "usage.invalidScope", "Prompt mutations require --scope global or --scope project.", commandPath);
            }
            return create
                ? await CreatePromptAsync(context, promptId, options).ConfigureAwait(false)
                : await EditPromptAsync(context, promptId, options).ConfigureAwait(false);
        }
        catch (ArgumentException ex) when (ex is not DecoderFallbackException and not EncoderFallbackException)
        {
            if (ex.ParamName == "scope" && options.Scope == "project")
            {
                return UsageError(context, "usage.missingProject", "Project prompt mutation requires a project root. Provide --project or invoke from a project directory.", commandPath);
            }
            return UsageError(context, "usage.invalidPrompt", ex.Message, commandPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException or EncoderFallbackException)
        {
            if (ex is UnauthorizedAccessException && options.Scope == "builtin")
            {
                return UsageError(context, "usage.invalidScope", ex.Message, commandPath);
            }
            if (ex is UnauthorizedAccessException && options.Scope == "global" && context.Services.Get<CatalogOptions>() is { ReadOnlyGlobalState: true })
            {
                return PermissionDenied(context, "prompt.readOnly", ex.Message + " A prompt of the project (--scope project) can be written.");
            }
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "prompt.storageFailed", AltaExitCodes.Failure, ex.Message, commandPath);
            return AltaExitCodes.Failure;
        }
    }

    private static PromptResourceStore CreatePromptStore(AltaCommandContext context, AgentPromptCatalogQuery query)
    {
        var roots = new AgentPromptCatalog().ResolveRoots(query);
        return new PromptResourceStore(roots.ShippedPromptRoot, roots.GlobalPromptRoot, roots.ProjectPromptRoot,
            context.Services.Get<TextFileCodec>() ?? new TextFileCodec())
        {
            IsGlobalReadOnly = context.Services.Get<CatalogOptions>() is { ReadOnlyGlobalState: true },
        };
    }

    private static PromptResourceIdentity GetPromptIdentity(string promptId, PromptManagementOptions options)
        => new(options.Scope switch
        {
            "global" => PromptResourceScope.Global,
            "project" => PromptResourceScope.Project,
            "builtin" => PromptResourceScope.BuiltIn,
            _ => throw new ArgumentException("Prompt mutations require --scope global or --scope project."),
        }, options.System ? PromptResourceKind.System : PromptResourceKind.Agent, promptId.Trim());

    private static async ValueTask<int> CreatePromptAsync(AltaCommandContext context, string? promptId, PromptManagementOptions options)
    {
        const string CommandPath = "alta prompt create";
        if (string.IsNullOrWhiteSpace(promptId))
        {
            return UsageError(context, "usage.missingPrompt", "Prompt id is required.", CommandPath);
        }

        if (options.Content is not null && options.UseStdin)
        {
            return UsageError(context, "usage.contentConflict", "Use either --content or --stdin, not both.", CommandPath);
        }

        var queryResult = await BuildPromptQueryAsync(context, options.Project).ConfigureAwait(false);
        if (queryResult.ExitCode != AltaExitCodes.Success)
        {
            return queryResult.ExitCode;
        }

        var store = CreatePromptStore(context, queryResult.Query!);
        var identity = GetPromptIdentity(promptId, options);
        // Creation always retains Missing through stdin and commit; it never adopts a file.
        var path = store.GetEditablePath(identity);
        string? body = null;
        if (!string.IsNullOrWhiteSpace(options.Content))
        {
            body = options.Content;
        }
        else if (options.UseStdin)
        {
            body = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
        }

        body = NormalizeOptionalText(body);
        if (body is null)
        {
            return UsageError(context, "usage.missingContent", "Prompt create requires a non-empty prompt body via --content or --stdin.", CommandPath);
        }

        var normalizedPromptId = promptId.Trim();
        var name = NormalizeOptionalText(options.Name) ?? normalizedPromptId;
        var description = NormalizeOptionalText(options.Description);
        var systemPromptId = NormalizeOptionalText(options.SystemPromptId) ?? AgentPromptCatalog.DefaultPromptName;
        var content = new PromptFileContent(options.System ? NormalizeOptionalText(options.Name) : name,
            description, options.System ? null : systemPromptId, body, false);
        var saved = await store.CreateAsync(identity, content, context.CancellationToken).ConfigureAwait(false);
        if (saved.IsConflict)
        {
            return UsageError(context, "usage.promptExists", $"Prompt file already exists at '{path}'. Use `alta prompt edit` to replace it.", CommandPath);
        }

        var record = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.prompt.created",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["promptId"] = normalizedPromptId,
            ["id"] = normalizedPromptId,
            ["name"] = name,
            ["description"] = description,
            ["promptKind"] = options.System ? "system" : "user",
            ["scope"] = options.Scope,
            ["source"] = options.Scope,
            ["path"] = path,
            ["created"] = true,
        };
        if (!options.System)
        {
            record["systemPromptId"] = systemPromptId;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, record);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> EditPromptAsync(AltaCommandContext context, string? promptId, PromptManagementOptions options)
    {
        if (string.IsNullOrWhiteSpace(promptId))
        {
            return UsageError(context, "usage.missingPrompt", "Prompt id is required.", "alta prompt edit");
        }

        if (options.Content is not null && options.UseStdin)
        {
            return UsageError(context, "usage.contentConflict", "Use either --content or --stdin, not both.", "alta prompt edit");
        }

        var queryResult = await BuildPromptQueryAsync(context, options.Project).ConfigureAwait(false);
        if (queryResult.ExitCode != AltaExitCodes.Success)
        {
            return queryResult.ExitCode;
        }

        var store = CreatePromptStore(context, queryResult.Query!);
        var identity = GetPromptIdentity(promptId, options);
        var path = store.GetEditablePath(identity);
        var updated = options.Content is not null || options.UseStdin;
        if (updated)
        {
            var document = await store.OpenDocumentAsync(identity, context.CancellationToken).ConfigureAwait(false);
            var content = options.Content ?? await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
            var saved = await store.SaveDocumentAsync(document, content, context.CancellationToken).ConfigureAwait(false);
            if (saved.IsConflict)
            {
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "prompt.conflict", AltaExitCodes.Failure,
                    "Prompt file changed after this invocation captured its baseline. No replacement was written.", "alta prompt edit");
                return AltaExitCodes.Failure;
            }
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.prompt.edit",
            version = 1,
            correlationId = context.CorrelationId,
            promptId = promptId.Trim(),
            id = promptId.Trim(),
            promptKind = options.System ? "system" : "user",
            scope = options.Scope,
            source = options.Scope,
            path,
            exists = File.Exists(path),
            updated,
        });
        return AltaExitCodes.Success;
    }

    // A detailed record of a skill takes up to about 1.5 KB with a long description: 30 of them stay under the 64 KB and
    // 200 records the alta tool returns by default, so the summary that says what was left out is not cut itself.
    private const int SkillListDetailedDefaultLimit = 30;

    private static async ValueTask<int> HandleSkillListAsync(AltaCommandContext context, string? projectRef, bool detailed, string? queryText, string? scopeText, string? limitText)
    {
        const string CommandPath = "alta skill list";
        int? limit = detailed ? SkillListDetailedDefaultLimit : null;
        if (NormalizeOptionalText(limitText) is { } limitValue)
        {
            if (!int.TryParse(limitValue, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit) || parsedLimit < 1)
            {
                return UsageError(context, "usage.invalidLimit", "--limit must be a positive integer.", CommandPath);
            }

            limit = parsedLimit;
        }

        SkillScopeKind? scope = null;
        if (NormalizeOptionalText(scopeText) is { } scopeValue)
        {
            scope = scopeValue.ToLowerInvariant() switch
            {
                "project" => SkillScopeKind.Project,
                "user" => SkillScopeKind.User,
                "builtin" => SkillScopeKind.Builtin,
                "plugin" => SkillScopeKind.Plugin,
                _ => null,
            };
            if (scope is null)
            {
                return UsageError(context, "usage.invalidScope", "--scope is project, user, builtin or plugin.", CommandPath);
            }
        }

        if (!context.TryGetRequired<SkillCatalog>(nameof(SkillCatalog), out var skillCatalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var queryResult = await BuildSkillQueryAsync(context, projectRef).ConfigureAwait(false);
        if (queryResult.ExitCode != AltaExitCodes.Success)
        {
            return queryResult.ExitCode;
        }

        var query = NormalizeOptionalText(queryText);
        var words = query?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var skills = await skillCatalog.ListAsync(queryResult.Query!, context.CancellationToken).ConfigureAwait(false);
        var matching = skills
            .Where(skill => scope is null || skill.Scope == scope)
            .Where(skill => words.All(word => ContainsOrdinalIgnoreCase(skill.Name, word) || ContainsOrdinalIgnoreCase(skill.Title, word) || ContainsOrdinalIgnoreCase(skill.Description, word)))
            .ToArray();
        var truncated = limit is { } maximum && matching.Length > maximum;
        var returned = truncated ? matching[..limit!.Value] : matching;
        var next = truncated ? SkillListNext(context, projectRef, detailed, query, scopeText, matching.Length) : null;
        if (!detailed)
        {
            WriteSkillRefs(context, returned, truncated ? matching.Length : null, next);
            return AltaExitCodes.Success;
        }

        foreach (var skill in returned)
        {
            WriteSkill(context, "alta.skill.item", skill, includeDiagnostics: true);
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.skill.summary",
            version = 1,
            correlationId = context.CorrelationId,
            count = returned.Length,
            total = matching.Length,
            returned = returned.Length,
            truncated,
            limit,
            query,
            scope = scope?.ToString().ToLowerInvariant(),
            next,
            hint = matching.Length == 0 && (query is not null || scope is not null)
                ? "No skill matched. Try other words or fewer filters" + (context.Services.Get<CodeAlta.Search.SearchService>() is not null ? ", or find skills by what they do with `alta search --kind skill <need>`." : ".")
                : null,
        });
        return AltaExitCodes.Success;
    }

    // The command to go on with when the limit cut the list: with words, the same list with a limit that takes every match;
    // without, a search by purpose where the host keeps the index, else the same list narrowed by words.
    private static string SkillListNext(AltaCommandContext context, string? projectRef, bool detailed, string? query, string? scopeText, int total)
    {
        if (query is null && context.Services.Get<CodeAlta.Search.SearchService>() is not null)
        {
            return "alta search --kind skill \"<what you need>\"";
        }

        var command = new StringBuilder("alta skill list");
        if (NormalizeOptionalText(projectRef) is { } project) command.Append(" --project ").Append(project);
        if (detailed) command.Append(" --detailed");
        if (NormalizeOptionalText(scopeText) is { } scope) command.Append(" --scope ").Append(scope.ToLowerInvariant());
        if (query is null) return command.Append(" --query \"<words>\"").ToString();
        return command.Append(" --query \"").Append(query.Replace("\"", "\\\"", StringComparison.Ordinal)).Append("\" --limit ").Append(total.ToString(CultureInfo.InvariantCulture)).ToString();
    }

    private static async ValueTask<int> HandleSkillShowAsync(AltaCommandContext context, string? skillName, string? projectRef)
    {
        if (string.IsNullOrWhiteSpace(skillName))
        {
            return UsageError(context, "usage.missingSkill", "Skill name is required.", "alta skill show");
        }

        if (!context.TryGetRequired<SkillCatalog>(nameof(SkillCatalog), out var skillCatalog))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var queryResult = await BuildSkillQueryAsync(context, projectRef).ConfigureAwait(false);
        if (queryResult.ExitCode != AltaExitCodes.Success)
        {
            return queryResult.ExitCode;
        }

        var document = await skillCatalog.GetAsync(queryResult.Query!, skillName, context.CancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return NotFound(context, "skill.notFound", $"Skill '{skillName}' was not found.");
        }

        IReadOnlyList<SkillValidationDiagnostic>? runtimeDiagnostics = null;
        if (context.Services.Get<SessionRuntimeService>() is { } runtime)
        {
            runtimeDiagnostics = await runtime.DiagnoseSkillExecutionHintsAsync(
                document.Descriptor,
                context.Caller.SourceSessionId,
                context.Caller.SourceProjectId,
                context.CancellationToken).ConfigureAwait(false);
        }

        WriteSkill(context, "alta.skill.detail", document.Descriptor, includeDiagnostics: true, document, runtimeDiagnostics);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleSkillActivateAsync(AltaCommandContext context, string? skillName, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(skillName))
        {
            return UsageError(context, "usage.missingSkill", "Skill name is required.", "alta skill activate");
        }

        // A session that activates a skill means itself.
        sessionId = NormalizeOptionalText(sessionId) ?? NormalizeOptionalText(context.Caller.SourceSessionId);
        if (sessionId is null)
        {
            return UsageError(context, "usage.missingSession", "--session <session-id> is required outside a session.", "alta skill activate");
        }

        context.ClaimSessionWork(sessionId);
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var info = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (info.ExitCode != AltaExitCodes.Success)
        {
            return info.ExitCode;
        }

        var sessionInfo = info.Info!;
        var executionOptions = await BuildExecutionOptionsForSessionAsync(context, sessionInfo, promptId: null).ConfigureAwait(false);
        var modelVisibleOnly = string.Equals(context.Caller.Kind, "agent", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (await runtime.HasActiveRunAsync(sessionInfo.Session, context.CancellationToken).ConfigureAwait(false))
            {
                if (IsSameAgentSourceSession(context, sessionInfo.Session.SessionId))
                {
                    var activation = await runtime.CreateSkillActivationAsync(sessionInfo.Session, executionOptions, skillName, modelVisibleOnly, context.CancellationToken).ConfigureAwait(false);
                    var hasExecutionHints = activation.Descriptor.Frontmatter.Models.Count > 0 ||
                                            !string.IsNullOrWhiteSpace(activation.Descriptor.Frontmatter.Tier) ||
                                            !string.IsNullOrWhiteSpace(activation.Descriptor.Frontmatter.Effort);
                    var note = hasExecutionHints
                        ? "Skill model, tier, or effort overrides only apply when starting a run and were not applied to this already-running turn."
                        : null;
                    WriteSkillActivated(context, activation, sessionInfo.Session.SessionId, runId: null, includePayload: true,
                        modelOverrideApplied: hasExecutionHints ? false : null, modelOverrideNote: note);
                    return AltaExitCodes.Success;
                }

                return Unsupported(
                    context,
                    "skill.activationSessionBusy",
                    $"Session '{sessionInfo.Session.SessionId}' has an active run. Wait until the session is idle before activating a skill for it.");
            }

            var runId = await runtime.ActivateSkillAsync(sessionInfo.Session, executionOptions, skillName, modelVisibleOnly, context.CancellationToken).ConfigureAwait(false);
            WriteSkillActivated(context, activation: null, sessionInfo.Session.SessionId, runId.Value, includePayload: false, skillName);
            return AltaExitCodes.Success;
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(context, "skill.notFound", ex.Message);
        }
        catch (ResourceNotInSpaceException ex)
        {
            return Unsupported(context, "skill.notInSpace", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Unsupported(context, "skill.activationUnsupported", ex.Message);
        }
    }

    private static bool IsSameAgentSourceSession(AltaCommandContext context, string sessionId)
        => string.Equals(context.Caller.Kind, "agent", StringComparison.OrdinalIgnoreCase) &&
           string.Equals(context.Caller.SourceSessionId, sessionId, StringComparison.OrdinalIgnoreCase);

    private static void WriteSkillActivated(
        AltaCommandContext context,
        SkillActivation? activation,
        string sessionId,
        string? runId,
        bool includePayload,
        string? skillName = null,
        bool? modelOverrideApplied = null,
        string? modelOverrideNote = null)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.skill.activated",
            version = 1,
            correlationId = context.CorrelationId,
            skillName = activation?.Descriptor.Name ?? skillName,
            sessionId,
            runId,
            activatedBy = CreateProvenance(context),
            modelOverrideApplied,
            modelOverrideNote,
            payload = includePayload ? activation?.Payload : null,
        });
    }

    private static async ValueTask<int> HandleProviderListAsync(AltaCommandContext context, bool detailed)
    {
        var descriptors = GetProviderDescriptors(context);
        var ProviderIds = GetProviderProviderIds(context, descriptors);

        if (!detailed)
        {
            WriteProviderKeys(context, ProviderIds);
            await Task.CompletedTask.ConfigureAwait(false);
            return AltaExitCodes.Success;
        }

        // The permission modes a new session of each provider can be given, as `session create --permission-mode` takes them;
        // left out where the host keeps no sessions.
        var runtime = context.Services.Get<SessionRuntimeService>();
        var providers = context.Services.Get<IPluginProviderService>()?.List()
            .ToDictionary(static provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase);
        foreach (var ProviderId in ProviderIds)
        {
            var descriptor = descriptors.FirstOrDefault(candidate => string.Equals(candidate.ProviderId.Value, ProviderId.Value, StringComparison.OrdinalIgnoreCase));
            var modes = runtime?.GetSessionPermissionModes(ProviderId.Value) ?? [];
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.provider.item",
                version = 1,
                correlationId = context.CorrelationId,
                providerKey = ProviderId.Value,
                ProviderId = ProviderId.Value,
                displayName = descriptor?.DisplayName,
                favorite = providers?.GetValueOrDefault(ProviderId.Value)?.Favorite,
                // The order its settings put its models in: provider, name or name_version.
                modelsOrder = descriptor is null ? null : ModelOrdering.Format(descriptor.ModelOrder),
                permissionModes = modes.Count == 0 ? null : modes.Select(static mode => PermissionModeNames.TryGetValue(mode, out var known)
                    ? new { id = mode, name = known.Name, description = (string?)known.Description }
                    : new { id = mode, name = mode, description = (string?)null }).ToArray(),
            });
        }

        WriteSummary(context, "alta.provider.summary", ProviderIds.Length, truncated: false);
        await Task.CompletedTask.ConfigureAwait(false);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleProviderRefreshAsync(AltaCommandContext context, string? provider)
    {
        if (!context.TryGetRequired<IModelProviderInitializationService>(nameof(IModelProviderInitializationService), out var service))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        int? registered = null;
        if (context.Services.Get<IAltaProviderConfiguration>() is { } configuration)
        {
            // A provider being prepared cannot be registered again: its preparation ends first.
            var preparing = service.CurrentStates
                .Where(static state => state.Availability == ModelProviderAvailability.Probing)
                .Select(static state => state.ProviderId)
                .ToArray();
            await RefreshProvidersAsync(context, service, preparing, askAgain: false).ConfigureAwait(false);
            try
            {
                registered = await configuration.ApplyAsync(context.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "provider.configurationFailed", AltaExitCodes.Failure,
                    $"The providers of the configuration were not applied: {exception.Message}");
                return AltaExitCodes.Failure;
            }
        }

        // A provider named is tested even when it is disabled, which its state then says; otherwise every enabled one.
        var registry = context.Services.Get<IModelProviderRegistry>();
        var named = !string.IsNullOrWhiteSpace(provider);
        var providers = (registry?.ListProviders(includeDisabled: named).Select(static descriptor => descriptor.ProviderId)
                ?? service.CurrentStates.Where(state => named || state.Descriptor.IsEnabled).Select(static state => state.ProviderId))
            .Where(id => !named || string.Equals(id.Value, provider!.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(static id => id.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (named && providers.Length == 0)
        {
            return NotFound(context, "provider.notFound", $"Provider '{provider}' was not found.");
        }

        var failures = await RefreshProvidersAsync(context, service, providers, askAgain: true).ConfigureAwait(false);
        var states = service.CurrentStates;
        var ready = 0;
        foreach (var id in providers)
        {
            var failure = failures.FirstOrDefault(entry => string.Equals(entry.Provider.Value, id.Value, StringComparison.OrdinalIgnoreCase)).Message;
            var state = states.FirstOrDefault(candidate => string.Equals(candidate.ProviderId.Value, id.Value, StringComparison.OrdinalIgnoreCase));
            if (state?.Availability == ModelProviderAvailability.Ready && failure is null)
            {
                ready++;
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.provider.state",
                version = 1,
                correlationId = context.CorrelationId,
                providerKey = id.Value,
                displayName = state?.Descriptor.DisplayName,
                availability = (state?.Availability ?? ModelProviderAvailability.Unknown).ToString().ToLowerInvariant(),
                ready = state?.Availability == ModelProviderAvailability.Ready && failure is null,
                modelCount = state?.Models.Count ?? 0,
                hiddenModelCount = state?.HiddenModels.Count ?? 0,
                // What the provider said, or why it was not tested again.
                statusMessage = failure ?? state?.StatusMessage,
                errorCategory = failure is null ? state?.ErrorCategory : "refreshFailed",
                observedAt = state?.ObservedAt,
            });
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.provider.refreshed",
            version = 1,
            correlationId = context.CorrelationId,
            count = providers.Length,
            ready,
            // Whether the configuration was read again: a host that cannot only tests the providers it has.
            configurationApplied = registered is not null,
            registered,
        });
        return AltaExitCodes.Success;
    }

    // The most providers tested at the same time, as the window prepares them: each can start a CLI or an agent.
    private const int ProviderRefreshConcurrency = 3;

    // Tests the providers again and waits for them; returns those that could not be, with why. A test that fails is no
    // failure here: the state of the provider says it. `askAgain` makes each test ask the provider itself: the runtime kept
    // for tests may answer from what it kept (Claude Code keeps its models five minutes), so it is replaced by a new one,
    // once a test that runs ended; the registration stays the same, and sessions go on with runtimes of their own.
    private static async Task<IReadOnlyList<(ModelProviderId Provider, string Message)>> RefreshProvidersAsync(AltaCommandContext context,
        IModelProviderInitializationService service, IReadOnlyList<ModelProviderId> providers, bool askAgain)
    {
        var registry = askAgain ? context.Services.Get<IModelProviderRegistry>() as ModelProviderRegistry : null;
        if (providers.Count == 0)
        {
            return [];
        }

        using var slots = new SemaphoreSlim(ProviderRefreshConcurrency, ProviderRefreshConcurrency);
        var results = await Task.WhenAll(providers.Select(async provider =>
        {
            await slots.WaitAsync(context.CancellationToken).ConfigureAwait(false);
            try
            {
                if (registry is not null)
                {
                    if (service.CurrentStates.Any(state => state.Availability == ModelProviderAvailability.Probing
                            && string.Equals(state.ProviderId.Value, provider.Value, StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            // Joins the test that runs: its runtime is not taken from under it.
                            await service.RefreshProviderAsync(provider, context.CancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is InvalidOperationException or AggregateException)
                        {
                            // Its outcome is replaced by the test below.
                        }
                    }

                    registry.DropCachedRuntime(provider);
                }

                await service.RefreshProviderAsync(provider, context.CancellationToken).ConfigureAwait(false);
                return ((ModelProviderId Provider, string Message)?)null;
            }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or AggregateException)
            {
                return (provider, exception.Message);
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);
        return [.. results.Where(static result => result is not null).Select(static result => result!.Value)];
    }

    private static async ValueTask<int> HandleModelListAsync(AltaCommandContext context, ModelListOptions options)
    {
        if (!context.TryGetRequired<IModelProviderInitializationService>(nameof(IModelProviderInitializationService), out var providerInitializationService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var providerIds = context.Services.Get<IModelProviderRegistry>()?.ListProviders()
            .Select(static descriptor => descriptor.ProviderId)
            ?? providerInitializationService.CurrentStates.Select(static state => state.ProviderId);
        var providers = providerIds
            .Where(id => string.IsNullOrWhiteSpace(options.Provider) || string.Equals(id.Value, options.Provider, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static id => id.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!string.IsNullOrWhiteSpace(options.Provider) && providers.Length == 0)
        {
            return NotFound(context, "provider.notFound", $"Provider '{options.Provider}' was not found.");
        }

        if (options.Refresh)
        {
            foreach (var (provider, message) in await RefreshProvidersAsync(context, providerInitializationService, providers, askAgain: true).ConfigureAwait(false))
            {
                AltaJsonlWriter.WriteWarning(context.Stderr, context.CorrelationId, "provider.refreshFailed", $"Provider '{provider.Value}' was not asked again: {message}");
            }
        }

        var count = 0;
        var modelRefs = options.Detailed ? null : new List<string>();
        foreach (var provider in providers)
        {
            IReadOnlyList<AgentModelInfo> models;
            try
            {
                models = await providerInitializationService.GetModelsAsync(provider, context.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or NotSupportedException)
            {
                AltaJsonlWriter.WriteWarning(context.Stderr, context.CorrelationId, "model.listUnavailable", $"Provider '{provider.Value}' models are unavailable: {ex.Message}");
                continue;
            }

            // In the order the provider's settings give (models_order), as the composer of the window lists them: the
            // phone shows this list as it is.
            foreach (var model in models.Where(model => ModelMatchesFilters(provider.Value, model, options)))
            {
                if (options.Detailed)
                {
                    WriteModelItem(context, provider.Value, model, options.ReasoningEffort);
                }
                else
                {
                    modelRefs!.Add(CreateModelRef(provider.Value, model, options.ReasoningEffort));
                }

                count++;
            }
        }

        if (options.Detailed)
        {
            WriteSummary(context, "alta.model.summary", count, truncated: false);
        }
        else
        {
            WriteModelRefs(context, modelRefs ?? []);
        }

        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleModelShowAsync(AltaCommandContext context, string? modelRef)
    {
        if (string.IsNullOrWhiteSpace(modelRef))
        {
            return UsageError(context, "usage.missingModelRef", "Model ref is required.", "alta model show");
        }

        if (!AltaModelRef.TryParse(modelRef, out var selection, out var error))
        {
            return UsageError(context, "usage.invalidModelRef", error!, "alta model show");
        }

        if (!context.TryGetRequired<IModelProviderInitializationService>(nameof(IModelProviderInitializationService), out var providerInitializationService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var provider = new ModelProviderId(selection.ProviderKey);
        IReadOnlyList<AgentModelInfo> models;
        try
        {
            models = await providerInitializationService.GetModelsAsync(provider, context.CancellationToken).ConfigureAwait(false);
        }
        catch (KeyNotFoundException)
        {
            return NotFound(context, "provider.notFound", $"Provider '{selection.ProviderKey}' was not found.");
        }

        var model = models.FirstOrDefault(candidate => string.Equals(candidate.Id, selection.ModelId, StringComparison.OrdinalIgnoreCase));
        if (model is null)
        {
            return NotFound(context, "model.notFound", $"Model '{selection.ModelId}' was not found for provider '{selection.ProviderKey}'.");
        }

        WriteModelItem(context, selection.ProviderKey, model, selection.ReasoningEffort);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleModelResolveAsync(AltaCommandContext context, AltaModelSelectionOptions options, string? space)
    {
        const string path = "alta model resolve";
        var (spaceId, exitCode) = await ResolveNewSessionSpaceAsync(context, space, path).ConfigureAwait(false);
        if (exitCode != AltaExitCodes.Success) return exitCode;
        var result = await ResolveModelSelectionAsync(context, options, path, projectRoot: null, sessionPreparation: false, spaceId, projectId: null).ConfigureAwait(false);
        if (result.ExitCode != AltaExitCodes.Success)
        {
            return result.ExitCode;
        }

        WriteModelSelection(context, "alta.model.selection", result.Selection!, sessionId: null, options.PromptId);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleNotesGetAsync(AltaCommandContext context)
    {
        if (!TryGetNotesService(context, out var notesService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        try
        {
            var markdown = await notesService.GetMarkdownAsync(context.Caller, context.CancellationToken).ConfigureAwait(false);
            WriteNotesRecord(context, "alta.notes.current", markdown);
            return AltaExitCodes.Success;
        }
        catch (AltaNotesSessionRequiredException)
        {
            return MissingNotesSession(context);
        }
    }

    private static async ValueTask<int> HandleNotesSetAsync(AltaCommandContext context, bool useStdin)
    {
        context.ClaimSessionWork(context.Caller.SourceSessionId);
        _ = useStdin;
        if (!TryGetNotesService(context, out var notesService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        try
        {
            var caller = notesService.CaptureCaller(context.Caller);
            var markdown = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
            await context.ObserveOriginalAsync(notesService.SetMarkdownAsync(markdown, caller, context.CancellationToken).AsTask()).ConfigureAwait(false);
            WriteNotesRecord(context, "alta.notes.updated", markdown);
            return AltaExitCodes.Success;
        }
        catch (AltaNotesSessionRequiredException)
        {
            return MissingNotesSession(context);
        }
    }

    private static async ValueTask<int> HandleNotesClearAsync(AltaCommandContext context)
    {
        context.ClaimSessionWork(context.Caller.SourceSessionId);
        if (!TryGetNotesService(context, out var notesService))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        try
        {
            await context.ObserveOriginalAsync(notesService.ClearAsync(context.Caller, context.CancellationToken).AsTask()).ConfigureAwait(false);
            WriteNotesRecord(context, "alta.notes.updated", string.Empty);
            return AltaExitCodes.Success;
        }
        catch (AltaNotesSessionRequiredException)
        {
            return MissingNotesSession(context);
        }
    }

    private static void WriteNotesRecord(AltaCommandContext context, string type, string markdown)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            markdown,
            length = markdown.Length,
            empty = markdown.Length == 0,
        });
    }

    private static int MissingNotesSession(AltaCommandContext context)
        => UsageError(
            context,
            "usage.missingSession",
            "A current session is required for alta notes.",
            "Run `alta notes` from an agent/session context.");

    // includeActivity: false for a caller that completes, with AltaSessionQueryService.CompleteActivityAsync, the infos
    // it writes, so that the runtime is not asked about every session; a host's own query service lists them whole.
    private static async Task<IReadOnlyList<AltaSessionInfo>?> LoadSessionInfosAsync(AltaCommandContext context, bool includeActivity = true)
    {
        var queryService = context.Services.Get<IAltaSessionQueryService>();
        if (queryService is null &&
            context.Services.Get<SessionRuntimeService>() is null &&
            context.Services.Get<SessionViewCatalog>() is null)
        {
            await foreach (var _ in new AltaSessionQueryService().LoadAsync(context).ConfigureAwait(false))
            {
            }

            return null;
        }

        var infos = new List<AltaSessionInfo>();
        var source = queryService is null ? new AltaSessionQueryService().LoadAsync(context, includeActivity) : queryService.LoadAsync(context);
        var enumerator = source.GetAsyncEnumerator();
        try
        {
            while (await context.ObserveOriginalAsync(enumerator.MoveNextAsync().AsTask()).ConfigureAwait(false))
                infos.Add(enumerator.Current);
        }
        finally { await context.ObserveOriginalAsync(enumerator.DisposeAsync().AsTask()).ConfigureAwait(false); }

        return infos;
    }

    private static bool TryGetReminderService(AltaCommandContext context, out AltaReminderService reminderService)
    {
        reminderService = context.Services.Get<AltaReminderService>()!;
        if (reminderService is not null)
        {
            return true;
        }

        if (context.Services is AltaServiceCollection services)
        {
            reminderService = new AltaReminderService(services);
            services.Add(reminderService);
            return true;
        }

        AltaJsonlWriter.WriteError(
            context.Stderr,
            context.CorrelationId,
            "service.unavailable",
            AltaExitCodes.ServiceUnavailable,
            "Required in-process service 'AltaReminderService' is unavailable.");
        return false;
    }

    private static bool TryGetAskService(AltaCommandContext context, out IAltaAskService askService)
    {
        askService = context.Services.Get<IAltaAskService>()!;
        if (askService is not null)
        {
            return true;
        }

        AltaJsonlWriter.WriteError(
            context.Stderr,
            context.CorrelationId,
            "service.unavailable",
            AltaExitCodes.ServiceUnavailable,
            "Required in-process service 'IAltaAskService' is unavailable.");
        return false;
    }

    private static bool TryGetNotesService(AltaCommandContext context, out IAltaNotesService notesService)
    {
        notesService = context.Services.Get<IAltaNotesService>()!;
        if (notesService is not null)
        {
            return true;
        }

        AltaJsonlWriter.WriteError(
            context.Stderr,
            context.CorrelationId,
            "service.unavailable",
            AltaExitCodes.ServiceUnavailable,
            "Required in-process service 'IAltaNotesService' is unavailable.");
        return false;
    }

    private static async Task<SessionInfoResolutionResult> ResolveSessionInfoAsync(
        AltaCommandContext context, string sessionId, bool includeLocalState = false, bool includeChildren = false)
    {
        var result = await ResolveAnySessionInfoAsync(context, sessionId, includeLocalState, includeChildren).ConfigureAwait(false);
        return result.Info is { } info && await RefuseOtherSessionToSandboxAsync(context, info.Session).ConfigureAwait(false) is { } refused
            ? SessionInfoResolutionResult.Fail(refused)
            : result;
    }

    // A sandboxed session reads, controls and hands prompts only to itself and to the sessions it created, directly or
    // through them, while they run in its own sandbox: one created before it was sandboxed, or whose sandbox the user
    // changed since, would read or do for it what its sandbox keeps from it. Null when allowed.
    private static async Task<int?> RefuseOtherSessionToSandboxAsync(AltaCommandContext context, SessionViewDescriptor target)
    {
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not { } callerId
            || IsCaller(context, target.SessionId)
            || await AltaSandboxGate.OfAsync(context, callerId).ConfigureAwait(false) is not { } sandbox)
        {
            return null;
        }

        if (!await IsOwnSessionAsync(context, target, callerId).ConfigureAwait(false))
        {
            return PermissionDenied(context, "sandbox.notOwnSession",
                $"This session is sandboxed (profile '{sandbox.Profile}'): it reaches only itself and the sessions it created, and session '{target.SessionId}' is not one of them. Ask the user.");
        }

        return await AltaSandboxGate.OfAsync(context, target.SessionId).ConfigureAwait(false) is { } own && string.Equals(own.Profile, sandbox.Profile, StringComparison.OrdinalIgnoreCase)
            ? null
            : PermissionDenied(context, "sandbox.notOwnSession",
                $"This session is sandboxed (profile '{sandbox.Profile}'), and session '{target.SessionId}', which it created, does not run in that sandbox: it does not reach it. Ask the user.");
    }

    // A sandboxed session names its own project alone: the files of the others are what its sandbox keeps from it, and
    // CodeAlta reads or shows them here, outside it. Null when allowed (no project named, or its own).
    private static async Task<int?> RefuseOtherProjectToSandboxAsync(AltaCommandContext context, string? projectRef, string what)
    {
        if (NormalizeOptionalText(projectRef) is not { } reference || await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is not { } sandbox) return null;
        var project = context.Services.Get<ProjectCatalog>() is { } catalog
            ? await ResolveProjectAsync(catalog, reference, context, includeArchived: false).ConfigureAwait(false)
            : null;
        return project is not null && string.Equals(project.Id, NormalizeOptionalText(context.Caller.SourceProjectId), StringComparison.OrdinalIgnoreCase)
            ? null
            : PermissionDenied(context, "sandbox.projectDenied", AltaSandboxGate.Refusal(sandbox, what));
    }

    // A session whose tool calls a guard checks (the run of an automation with autonomy) hands work (a prompt, a reminder, the
    // end of a job) only to the sessions of its own run: any other session would do it with its own tools, which no guard of
    // the run checks, and a session of another machine is out of its reach. Null when allowed.
    private static async Task<int?> RefuseOutsideGuardAsync(AltaCommandContext context, string targetSessionId)
    {
        if (!string.Equals(context.Caller.Kind, "agent", StringComparison.OrdinalIgnoreCase) || NormalizeOptionalText(context.Caller.SourceSessionId) is not { } callerId
            || IsCaller(context, targetSessionId) || context.Services.Get<SessionRuntimeService>() is not { } runtime || runtime.ToolGuards is not { } guards
            || await guards.FindAsync(callerId, context.CancellationToken).ConfigureAwait(false) is null)
            return null;
        static bool IsRun(AltaActorProvenance createdBy) => createdBy.Kind == AltaActorProvenance.AutomationKind && !string.IsNullOrEmpty(createdBy.AutomationId);
        var caller = await runtime.TryGetRecoverableSessionAsync(callerId, context.CancellationToken).ConfigureAwait(false);
        var target = await runtime.TryGetRecoverableSessionAsync(targetSessionId.Trim(), context.CancellationToken).ConfigureAwait(false);
        AltaActorProvenance? callerRun = null, targetRun = null;
        try
        {
            callerRun = caller is null ? null : await runtime.FindLineageCreatorAsync(caller, IsRun, context.CancellationToken).ConfigureAwait(false);
            targetRun = target is null ? null : await runtime.FindLineageCreatorAsync(target, IsRun, context.CancellationToken).ConfigureAwait(false);
        }
        catch (SessionLineageException)
        {
            // A lineage that cannot be followed tells no run: the work is refused.
        }

        if (callerRun is not null && targetRun is not null && string.Equals(callerRun.AutomationId, targetRun.AutomationId, StringComparison.Ordinal)
            && string.Equals(callerRun.CorrelationId, targetRun.CorrelationId, StringComparison.Ordinal))
            return null;
        return PermissionDenied(context, "guard.otherSession",
            $"This session runs for an automation that decides what it does without a person, and session '{targetSessionId.Trim()}' is not one of the sessions of its run: "
            + "what it is handed would be done there without that check. Start a session of your own (`alta session create`), which keeps it, or ask the user.");
    }

    // A session whose tool calls a guard checks hands nothing to another machine (a session it starts there, or one it moves
    // there): that machine runs it with its own tools, which no guard of the run checks. Null when the caller is not guarded.
    private static async Task<int?> RefuseGuardedCallerAsync(AltaCommandContext context, string what)
    {
        if (!string.Equals(context.Caller.Kind, "agent", StringComparison.OrdinalIgnoreCase) || NormalizeOptionalText(context.Caller.SourceSessionId) is not { } callerId
            || context.Services.Get<SessionRuntimeService>() is not { ToolGuards: { } guards }
            || await guards.FindAsync(callerId, context.CancellationToken).ConfigureAwait(false) is null)
            return null;
        return PermissionDenied(context, "guard.otherSession",
            $"This session runs for an automation that decides what it does without a person: it {what}, since another machine would do the work without that check. Ask the user.");
    }

    // Whether a session was created by another, or descends from it through its parents.
    private static async Task<bool> IsOwnSessionAsync(AltaCommandContext context, SessionViewDescriptor session, string creatorId)
        => string.Equals(NormalizeOptionalText(session.CreatedBy?.SourceSessionId), creatorId, StringComparison.OrdinalIgnoreCase)
           || await DescendsFromAsync(context, session.ParentSessionId, creatorId).ConfigureAwait(false);

    private static async Task<SessionInfoResolutionResult> ResolveAnySessionInfoAsync(
        AltaCommandContext context, string sessionId, bool includeLocalState, bool includeChildren)
    {
        if (context.Services.Get<SessionRuntimeService>() is { } runtime)
        {
            var activeSession = await runtime.TryGetActiveSessionDescriptorAsync(sessionId, context.CancellationToken).ConfigureAwait(false);
            if (activeSession is not null)
            {
                var isRunning = await runtime.HasActiveRunAsync(activeSession, context.CancellationToken).ConfigureAwait(false);
                var localState = includeLocalState && context.Services.Get<SessionViewCatalog>() is { } sessionCatalog
                    ? await TryReadLatestSessionStateAsync(sessionCatalog, activeSession, context.CancellationToken).ConfigureAwait(false)
                    : null;
                var activeInfo = new AltaSessionInfo(
                    activeSession,
                    null,
                    isRunning,
                    true,
                    isRunning ? "running" : "idle")
                {
                    ArchivedAt = localState is { Archived: true, ArchivedAt: { } archivedAt } ? archivedAt : null,
                    QueuedPromptCount = localState?.CountPendingQueuedPrompts() ?? 0,
                };
                // Reporting needs the same relationship inventory as `session children`. Delivery/control
                // callers keep the active-session fast path and never scan unrelated session journals.
                var relatedInfos = includeChildren ? await LoadSessionInfosAsync(context, includeActivity: false).ConfigureAwait(false) : [activeInfo];
                return relatedInfos is null
                    ? SessionInfoResolutionResult.Fail(AltaExitCodes.ServiceUnavailable)
                    : SessionInfoResolutionResult.Success(activeInfo, relatedInfos);
            }
        }

        // Without the relationships, the session is read by its identifier, and the others are listed only when it is
        // not found that way.
        if (!includeChildren && await TryResolveSessionInfosAsync(context, [sessionId]).ConfigureAwait(false) is [var resolved])
        {
            return SessionInfoResolutionResult.Success(resolved, [resolved]);
        }

        // The other sessions give their relationships alone: the runtime is asked whether this one runs.
        var infos = await LoadSessionInfosAsync(context, includeActivity: false).ConfigureAwait(false);
        if (infos is null)
        {
            return SessionInfoResolutionResult.Fail(AltaExitCodes.ServiceUnavailable);
        }

        var info = FindSession(infos, sessionId);
        return info is null
            ? SessionInfoResolutionResult.Fail(NotFound(context, "session.notFound", $"Session '{sessionId}' was not found."))
            : SessionInfoResolutionResult.Success(await AltaSessionQueryService.CompleteActivityAsync(context, info).ConfigureAwait(false), infos);
    }

    // The infos of sessions read by their exact identifiers, as the listing gives them; null when the listing is needed:
    // a host that supplies its own query service, or an identifier the store does not find as it is written.
    private static async Task<IReadOnlyList<AltaSessionInfo>?> TryResolveSessionInfosAsync(AltaCommandContext context, IReadOnlyList<string> sessionIds,
        bool skipMissing = false, bool includeActivity = true)
        => context.Services.Get<IAltaSessionQueryService>() is null
            ? await new AltaSessionQueryService().TryResolveAsync(context, sessionIds, skipMissing, includeActivity).ConfigureAwait(false)
            : null;

    private static AltaSessionInfo? FindSession(IReadOnlyList<AltaSessionInfo> infos, string sessionId)
        => infos.FirstOrDefault(info =>
            string.Equals(info.Session.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<AltaSessionInfo> GetChildren(IReadOnlyList<AltaSessionInfo> infos, AltaSessionInfo parent, bool recursive)
    {
        var directChildren = infos
            .Where(info => string.Equals(info.Session.ParentSessionId, parent.Session.SessionId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static info => info.Session.LastActiveAt)
            .ToArray();
        foreach (var child in directChildren)
        {
            yield return child;
            if (!recursive)
            {
                continue;
            }

            foreach (var descendant in GetChildren(infos, child, recursive: true))
            {
                yield return descendant;
            }
        }
    }

    // Without a host policy, sessions run by alta commands allow every permission once and answer user input
    // with nothing. The instances are shared: the runtime compares a session's handlers by reference.
    private static readonly AltaSessionInteractionDefaults UnattendedDefaults = new(
        static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        static (_, _) => Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string>(StringComparer.Ordinal))));

    private static IAltaSessionInteractionDefaults InteractionDefaults(AltaCommandContext context)
        => context.Services.Get<IAltaSessionInteractionDefaults>() ?? UnattendedDefaults;

    private static SessionExecutionOptions BuildExecutionOptions(
        AltaCommandContext context,
        AltaModelSelection selection,
        string workingDirectory,
        IReadOnlyList<string> projectRoots,
        Func<string?>? sourceSessionIdProvider,
        string? sourceProjectId,
        string? promptId = null,
        string? worktreeDirectory = null,
        string? permissionMode = null,
        string? sandbox = null,
        AgentSessionOptions? sessionOptions = null,
        string? sessionKind = null)
        => new()
        {
            ProviderId = new ModelProviderId(selection.ProviderKey),
            ProviderKey = selection.ProviderKey,
            WorkingDirectory = workingDirectory,
            ProjectRoots = projectRoots,
            Model = selection.ModelId,
            ReasoningEffort = selection.ReasoningEffort,
            PermissionMode = permissionMode,
            Sandbox = sandbox,
            SessionOptions = AgentSessionOptions.Stored(sessionOptions),
            AgentPromptId = NormalizeOptionalText(promptId),
            SessionKind = NormalizeOptionalText(sessionKind),
            // The commands of the session resolve paths from the folder it works in.
            Tools = CreateAltaSessionTools(context, selection.ProviderKey, selection.ProviderKey, selection.ModelId, sourceSessionIdProvider, sourceProjectId,
                worktreeDirectory ?? workingDirectory, workingDirectory, sessionOptions),
            OnPermissionRequest = InteractionDefaults(context).OnPermissionRequest,
            OnUserInputRequest = InteractionDefaults(context).OnUserInputRequest,
        };

    // completeModel: for a send. A send never leaves without a model while the provider of the session lists one, as
    // in the window: a session that has none starts with the provider's.
    // selection: a model chosen with the prompt, which the turn runs with instead of the session's.
    private static async Task<SessionExecutionOptions> BuildExecutionOptionsForSessionAsync(AltaCommandContext context, AltaSessionInfo info, string? promptId, bool completeModel = false,
        OwnedSessionSelection? selection = null)
    {
        var modelId = info.Preference?.ModelId ?? info.Session.ModelId;
        var reasoning = info.Preference?.ReasoningEffort ?? info.Session.ReasoningEffort;
        if (selection is { ModelId: { } selectedModel })
        {
            (modelId, reasoning) = (selectedModel, selection.ReasoningEffort);
        }

        if (completeModel && string.IsNullOrWhiteSpace(modelId))
        {
            (modelId, reasoning) = await FindStartingModelAsync(context, info.Session.ResolvedProviderKey, reasoning).ConfigureAwait(false);
        }

        var projectRoots = new List<string>();
        var workingDirectory = info.Session.WorkingDirectory;
        if (!string.IsNullOrWhiteSpace(info.Session.ProjectRef) && context.Services.Get<ProjectCatalog>() is { } catalog)
        {
            var project = await catalog.GetByIdAsync(info.Session.ProjectRef, context.CancellationToken).ConfigureAwait(false);
            if (project is not null)
            {
                workingDirectory = project.ProjectPath;
                projectRoots.Add(project.ProjectPath);
            }
        }

        var isGlobal = info.Session.Kind == SessionViewKind.GlobalSession;
        var activeWorkFolder = info.Session.WorktreeDirectory is { Length: > 0 } worktree && Directory.Exists(worktree) ? worktree : workingDirectory;
        return new SessionExecutionOptions
        {
            ProviderId = new ModelProviderId(info.Session.ResolvedProviderKey),
            ProviderKey = info.Session.ResolvedProviderKey,
            WorkingDirectory = workingDirectory,
            WorkspaceDirectory = isGlobal ? null : activeWorkFolder,
            IsGlobalSession = isGlobal,
            ProjectRoots = projectRoots,
            Model = modelId,
            ReasoningEffort = reasoning,
            AgentPromptId = NormalizeOptionalText(promptId) ?? NormalizeOptionalText(info.Session.AgentPromptId),
            SessionKind = NormalizeOptionalText(info.Session.SessionKind),
            // The session works where it records: its worktree while that folder exists, the folder of its project otherwise.
            Tools = CreateAltaSessionTools(context, info.Session.ProviderId, info.Session.ResolvedProviderKey, modelId, () => info.Session.SessionId, info.Session.ProjectRef,
                activeWorkFolder, workingDirectory, info.Session.Options),
            OnPermissionRequest = InteractionDefaults(context).OnPermissionRequest,
            OnUserInputRequest = InteractionDefaults(context).OnUserInputRequest,
        };
    }

    // The same call as the host's own sends, so both produce equal options for a session.
    private static async Task<PluginAugmentedRun> BuildPluginAgentRunAugmentationAsync(
        AltaCommandContext context,
        AltaSessionInfo info,
        SessionExecutionOptions executionOptions,
        AgentInput input)
        => context.Services.Get<PluginOrchestrationBridge>() is { } pluginBridge
            ? await context.ObserveOriginalAsync(pluginBridge.AugmentRunAsync(executionOptions, input, info.Session.ProjectRef, info.Session.SessionId,
                await SessionSpaceIdAsync(context, info.Session.SessionId).ConfigureAwait(false), context.CancellationToken)).ConfigureAwait(false)
            : new PluginAugmentedRun(executionOptions, input);

    // The space of a session, as the host resolves it for its own sends; null where the host keeps no runtime.
    private static async Task<string?> SessionSpaceIdAsync(AltaCommandContext context, string sessionId)
        => context.Services.Get<SessionRuntimeService>() is { } runtime
            ? await runtime.GetSessionSpaceIdAsync(sessionId, context.CancellationToken).ConfigureAwait(false)
            : null;

    private static IReadOnlyList<AgentToolDefinition>? CreateAltaSessionTools(
        AltaCommandContext context,
        string ProviderId,
        string? providerKey,
        string? modelId,
        Func<string?>? sourceSessionIdProvider,
        string? sourceProjectId,
        string? workingDirectory,
        string? projectDirectory,
        AgentSessionOptions? sessionOptions)
    {
        var policy = context.Services.Get<IAltaSessionToolProviderPolicy>();
        if (policy is not null && !policy.SupportsAltaSessionTool(ProviderId))
        {
            return null;
        }

        var dispatcher = context.Services.Get<AltaCommandDispatcher>()
            ?? new AltaCommandDispatcher(new AltaCommandRegistry(), context.Services);
        var caller = new AltaSessionToolOptions
        {
            SourceSessionIdProvider = sourceSessionIdProvider,
            SourceProjectId = sourceProjectId,
            WorkingDirectory = workingDirectory,
            // The tool outlives a worktree that is removed: its commands then start from the folder of the project.
            WorkingDirectoryProvider = workingDirectory is null || projectDirectory is null || string.Equals(workingDirectory, projectDirectory, StringComparison.Ordinal)
                ? null
                : () => Directory.Exists(workingDirectory) ? workingDirectory : projectDirectory,
            DefaultMaxOutputRecords = 200,
            DefaultMaxOutputBytes = 64 * 1024,
            DefaultTimeout = TimeSpan.FromSeconds(120),
            SessionOptions = AgentSessionOptions.Of(sessionOptions),
        };
        IReadOnlyList<AgentToolDefinition> tools = [AltaSessionToolFactory.Create(dispatcher, caller)];
        // A session that an alta command creates gets the tools of Code Mode as the sessions of the window do.
        return context.Services.Get<Scripts.CodeModeSessionTools>()?.Create(dispatcher, caller, tools, providerKey, modelId) ?? tools;
    }

    // projectRoot: the folder of the project a session is created in, whose configuration names the default provider first.
    private static async Task<ModelResolutionResult> ResolveModelSelectionAsync(AltaCommandContext context, AltaModelSelectionOptions request, string commandPath, string? projectRoot, bool sessionPreparation,
        string? spaceId, string? projectId)
    {
        if (request.Tier is { } tier)
        {
            if (!string.IsNullOrWhiteSpace(request.ModelRef) || !string.IsNullOrWhiteSpace(request.SameModelAsSessionId)
                || !string.IsNullOrWhiteSpace(request.ProviderKey) || !string.IsNullOrWhiteSpace(request.ModelId))
            {
                return ModelResolutionResult.Fail(UsageError(context, "usage.tierConflict",
                    "Use --tier alone, or name the model with --model-ref, --provider and --model, or --same-model-as. --reasoning may go with --tier.", commandPath));
            }

            return (await ResolveTierSelectionAsync(context, tier, request.ReasoningEffort, commandPath, sessionPreparation, required: true, spaceId, projectId).ConfigureAwait(false))!;
        }

        if (!string.IsNullOrWhiteSpace(request.ModelRef))
        {
            if (!AltaModelRef.TryParse(request.ModelRef, out var parsed, out var error))
            {
                return ModelResolutionResult.Fail(UsageError(context, "usage.invalidModelRef", error!, commandPath));
            }

            return await ValidateAndCompleteModelSelectionAsync(context, parsed, requestedReasoning: parsed.ReasoningEffort, commandPath, sessionPreparation).ConfigureAwait(false);
        }

        AltaModelSelection? inherited = null;
        if (!string.IsNullOrWhiteSpace(request.SameModelAsSessionId))
        {
            var inheritedResult = await ResolveSessionModelSelectionAsync(context, request.SameModelAsSessionId).ConfigureAwait(false);
            if (inheritedResult.ExitCode != AltaExitCodes.Success)
            {
                return ModelResolutionResult.Fail(inheritedResult.ExitCode);
            }

            inherited = inheritedResult.Selection;
            if (!inheritedResult.Found)
            {
                return ModelResolutionResult.Fail(NotFound(context, "session.notFound", $"Session '{request.SameModelAsSessionId}' was not found."));
            }
        }
        else if (!HasCompleteModelSelection(request) && !string.IsNullOrWhiteSpace(context.Caller.SourceSessionId))
        {
            var inheritedResult = await ResolveSessionModelSelectionAsync(context, context.Caller.SourceSessionId).ConfigureAwait(false);
            if (inheritedResult.ExitCode == AltaExitCodes.Success)
            {
                inherited = inheritedResult.Selection;
            }
        }

        // A session that names no model and inherits none starts on the standard tier, when the settings have tiers.
        if (inherited is null && string.IsNullOrWhiteSpace(request.ProviderKey) && string.IsNullOrWhiteSpace(request.ModelId)
            && await ResolveTierSelectionAsync(context, ModelTier.Standard, request.ReasoningEffort, commandPath, sessionPreparation, required: false, spaceId, projectId).ConfigureAwait(false) is { } standard)
        {
            return standard;
        }

        var providerKey = FirstNonEmpty(request.ProviderKey, inherited?.ProviderKey, GetDefaultProviderKey(context, projectRoot));
        if (string.IsNullOrWhiteSpace(providerKey))
        {
            return ModelResolutionResult.Fail(NotFound(context, "provider.notFound", "No provider is registered or selected."));
        }

        // A model is inherited with its provider: another provider is asked for its own.
        var sameProvider = inherited is not null && string.Equals(providerKey, inherited.ProviderKey, StringComparison.OrdinalIgnoreCase);
        var modelId = FirstNonEmpty(request.ModelId, sameProvider ? inherited!.ModelId : null);
        var reasoning = request.ReasoningEffort ?? inherited?.ReasoningEffort;
        var selection = new AltaModelSelection
        {
            ProviderKey = providerKey,
            ModelId = modelId,
            ReasoningEffort = reasoning,
            ModelRef = AltaModelRef.Format(providerKey, modelId, reasoning),
        };
        return await ValidateAndCompleteModelSelectionAsync(context, selection, request.ReasoningEffort, commandPath, sessionPreparation).ConfigureAwait(false);
    }

    // The first model of a tier whose provider is enabled and can answer, and lists the model when it lists models.
    // required: the tier was asked for, and its absence is an error; otherwise null lets the caller go on without it.
    private static async Task<ModelResolutionResult?> ResolveTierSelectionAsync(AltaCommandContext context, ModelTier tier,
        AgentReasoningEffort? requestedReasoning, string commandPath, bool sessionPreparation, bool required, string? spaceId, string? projectId)
    {
        // The tiers of the space of the session (its own, or the global ones), with the providers it has. Without a
        // session to create, the space is the one of the caller, else the one the window shows.
        var spaces = context.Services.Get<SpaceCatalog>();
        if (spaceId is null && spaces is not null)
        {
            spaceId = (await ResolveNewSessionSpaceAsync(context, null, commandPath).ConfigureAwait(false)).SpaceId;
        }

        var scope = TierConfigStore(context) is { } store
            ? await ModelTierScope.LoadAsync(store, spaces, spaceId, projectId, context.CancellationToken).ConfigureAwait(false)
            : ModelTierScope.None;
        var tiers = scope.Tiers;
        var name = tier.Name;
        if (!tiers.Contains(tier))
        {
            var place = scope.FromSpace ? "this space. See Settings > Spaces." : "the settings. See Settings > Models.";
            return required
                ? ModelResolutionResult.Fail(UsageError(context, "usage.unknownTier",
                    $"'{name}' is not a tier of {place}", commandPath))
                : null;
        }

        if (tiers.Get(tier).Count == 0)
        {
            return required
                ? ModelResolutionResult.Fail(UsageError(context, "usage.noTier",
                    $"The {name} tier has no model: the user sets the tiers in Settings > Models. Name a model with --model-ref instead.", commandPath))
                : null;
        }

        var states = context.Services.Get<IModelProviderInitializationService>()?.CurrentStates ?? [];
        if (ModelTierSelection.SelectForNewSession(scope, tier, states, key => FindProviderDescriptor(context, key), requestedReasoning) is { } choice)
        {
            var selection = new AltaModelSelection
            {
                ProviderKey = choice.ProviderKey,
                ModelId = choice.ModelId,
                ReasoningEffort = choice.Reasoning,
                ModelRef = AltaModelRef.Format(choice.ProviderKey, choice.ModelId, choice.Reasoning),
            };
            var result = await ValidateAndCompleteModelSelectionAsync(context, selection, requestedReasoning, commandPath, sessionPreparation).ConfigureAwait(false);
            return result with { Tier = tier };
        }

        return required
            ? ModelResolutionResult.Fail(NotFound(context, "tier.unavailable",
                $"No model of the {name} tier is ready ({string.Join(", ", tiers.Get(tier).Select(static target => target.Format()))}). Name a model with --model-ref instead."))
            : null;
    }

    // The configuration the tiers are read from; null when the host has none.
    private static CodeAltaConfigStore? TierConfigStore(AltaCommandContext context)
        => context.Services.Get<CodeAltaConfigStore>()
           ?? (context.Services.Get<CatalogOptions>() is { } options ? new CodeAltaConfigStore(options) : null);

    private static bool HasCompleteModelSelection(AltaModelSelectionOptions request)
        => !string.IsNullOrWhiteSpace(request.ProviderKey) &&
           !string.IsNullOrWhiteSpace(request.ModelId) &&
           request.ReasoningEffort is not null;

    private static async Task<ModelResolutionResult> ValidateAndCompleteModelSelectionAsync(AltaCommandContext context, AltaModelSelection selection, AgentReasoningEffort? requestedReasoning, string commandPath, bool sessionPreparation)
    {
        if (context.Services.Get<IModelProviderInitializationService>() is not { } providerInitializationService)
        {
            return ModelResolutionResult.Success(selection);
        }

        IReadOnlyList<AgentModelInfo> models;
        try
        {
            models = sessionPreparation
                ? await GetPreparationModelsAsync(context, providerInitializationService, new ModelProviderId(selection.ProviderKey)).ConfigureAwait(false)
                : await providerInitializationService.GetModelsAsync(new ModelProviderId(selection.ProviderKey), context.CancellationToken).ConfigureAwait(false);
        }
        catch (KeyNotFoundException)
        {
            return ModelResolutionResult.Fail(NotFound(context, "provider.notFound", $"Provider '{selection.ProviderKey}' was not found."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            AltaJsonlWriter.WriteWarning(context.Stderr, context.CorrelationId, "model.validationUnavailable", $"Provider '{selection.ProviderKey}' models are unavailable: {ex.Message}");
            return ModelResolutionResult.Success(selection);
        }

        if (string.IsNullOrWhiteSpace(selection.ModelId))
        {
            // No model was named or inherited: the session starts with the provider's, as one created in the window.
            var configured = FindProviderDescriptor(context, selection.ProviderKey);
            var (startingModelId, startingReasoning) = StartingModel(models, configured, selection.ReasoningEffort);
            startingModelId ??= NormalizeOptionalText(configured?.DefaultModelId);
            if (startingModelId is null)
            {
                return ModelResolutionResult.Fail(UsageError(context, "usage.missingModel",
                    $"Provider '{selection.ProviderKey}' lists no model and has no default one: name a model with --model or --model-ref.", commandPath));
            }

            var starting = models.FirstOrDefault(candidate => string.Equals(candidate.Id, startingModelId, StringComparison.Ordinal));
            if (starting is not null && requestedReasoning is { } asked && !ModelSupportsReasoning(starting, asked))
            {
                return ModelResolutionResult.Fail(UsageError(context, "usage.unsupportedReasoning", $"Reasoning effort '{AltaModelRef.ToWireName(asked)}' is not supported by model '{startingModelId}' for provider '{selection.ProviderKey}'.", commandPath));
            }

            // An effort that was asked and is not refused is the one of the session.
            startingReasoning = requestedReasoning ?? startingReasoning;
            return ModelResolutionResult.Success(selection with
            {
                ModelId = startingModelId,
                ReasoningEffort = startingReasoning,
                ModelRef = AltaModelRef.Format(selection.ProviderKey, startingModelId, startingReasoning),
            });
        }

        var model = models.FirstOrDefault(candidate => string.Equals(candidate.Id, selection.ModelId, StringComparison.OrdinalIgnoreCase));
        if (model is null)
        {
            return ModelResolutionResult.Fail(NotFound(context, "model.notFound", $"Model '{selection.ModelId}' was not found for provider '{selection.ProviderKey}'."));
        }

        if (requestedReasoning is { } requested && !ModelSupportsReasoning(model, requested))
        {
            return ModelResolutionResult.Fail(UsageError(context, "usage.unsupportedReasoning", $"Reasoning effort '{AltaModelRef.ToWireName(requested)}' is not supported by model '{selection.ModelId}' for provider '{selection.ProviderKey}'.", commandPath));
        }

        var effectiveReasoning = selection.ReasoningEffort ?? model.DefaultReasoningEffort;
        return ModelResolutionResult.Success(selection with
        {
            ModelId = model.Id,
            ReasoningEffort = effectiveReasoning,
            ModelRef = AltaModelRef.Format(selection.ProviderKey, model.Id, effectiveReasoning),
        });
    }

    // What a session without a model starts with among what its provider lists, as the window completes it: the model
    // configured for the provider when it is listed, else the first one listed. A model that reports its efforts takes
    // the given effort when it supports it, else the provider's configured effort, High, its own default or its first.
    private static (string? ModelId, AgentReasoningEffort? Effort) StartingModel(
        IReadOnlyList<AgentModelInfo> models, ModelProviderDescriptor? configured, AgentReasoningEffort? effort)
    {
        var modelId = AgentModelDefaults.ResolveModelId(models, configured?.DefaultModelId);
        var model = models.FirstOrDefault(candidate => string.Equals(candidate.Id, modelId, StringComparison.Ordinal));
        return (modelId, AgentModelDefaults.ResolveSavedEffort(model, effort, configured?.DefaultReasoningEffort));
    }

    // For a send: the model is left out when the provider cannot list its models, and the provider then decides.
    private static async Task<(string? ModelId, AgentReasoningEffort? Effort)> FindStartingModelAsync(
        AltaCommandContext context, string providerKey, AgentReasoningEffort? effort)
    {
        if (context.Services.Get<IModelProviderInitializationService>() is not { } providerInitializationService)
        {
            return (null, effort);
        }

        try
        {
            var models = await GetPreparationModelsAsync(context, providerInitializationService, new ModelProviderId(providerKey)).ConfigureAwait(false);
            return StartingModel(models, FindProviderDescriptor(context, providerKey), effort);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or NotSupportedException)
        {
            return (null, effort);
        }
    }

    // Saves the files of a prompt beside the session and returns them as input. A model that does not read images refuses them.
    private static async Task<(int ExitCode, IReadOnlyList<AgentInputItem> Items)> PreparePromptAttachmentsAsync(
        AltaCommandContext context, AltaSessionInfo info, string? providerKey, string? modelId, string path, string commandPath)
    {
        if (context.Services.Get<CatalogOptions>() is not { } catalog)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable,
                "Required in-process service 'CatalogOptions' is unavailable.");
            return (AltaExitCodes.ServiceUnavailable, []);
        }

        AgentModelInfo? model = null;
        if (!string.IsNullOrWhiteSpace(modelId) && !string.IsNullOrWhiteSpace(providerKey)
            && context.Services.Get<IModelProviderInitializationService>() is { } providers)
        {
            try
            {
                var models = await GetPreparationModelsAsync(context, providers, new ModelProviderId(providerKey)).ConfigureAwait(false);
                model = models.FirstOrDefault(candidate => string.Equals(candidate.Id, modelId, StringComparison.Ordinal));
            }
            catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or NotSupportedException)
            {
                model = null;
            }
        }

        try
        {
            // The PDFs of a confidential session go as their text, which is pseudonymized.
            var confidential = context.Services.Get<SessionRuntimeService>() is { } runtime
                && await runtime.IsConfidentialAsync(info.Session, context.CancellationToken).ConfigureAwait(false);
            var items = await PromptAttachmentInput.MaterializeAsync(info.Session, catalog, path, model, confidential, context.CancellationToken).ConfigureAwait(false);
            return (AltaExitCodes.Success, items);
        }
        catch (NotSupportedException exception)
        {
            return (Unsupported(context, "session.imageUnsupported", exception.Message), []);
        }
        catch (ArgumentException exception)
        {
            return (UsageError(context, "usage.invalidAttachments", exception.Message, commandPath), []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (Unsupported(context, "session.attachments", "The attachments could not be saved."), []);
        }
    }

    private static async Task<IReadOnlyList<AgentModelInfo>> GetPreparationModelsAsync(
        AltaCommandContext context, IModelProviderInitializationService providers, ModelProviderId providerId)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        // Model initialization shares a refresh worker and normally returns a cancelable waiter.
        // Session preparation owns retention until that original refresh actually ends.
        var models = await context.ObserveOriginalAsync(providers.GetModelsAsync(providerId, CancellationToken.None)).ConfigureAwait(false);
        context.CancellationToken.ThrowIfCancellationRequested();
        return models;
    }

    private static ModelProviderDescriptor? FindProviderDescriptor(AltaCommandContext context, string providerKey)
        => GetProviderDescriptors(context).FirstOrDefault(descriptor => string.Equals(descriptor.ProviderId.Value, providerKey, StringComparison.OrdinalIgnoreCase));

    private static async Task<SessionModelSelectionResult> ResolveSessionModelSelectionAsync(AltaCommandContext context, string sessionId)
    {
        if (context.Services.Get<SessionRuntimeService>() is not { } runtime)
        {
            return SessionModelSelectionResult.NotFound();
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SessionViewDescriptor? session = null;
        AltaModelSelection? selection = null;
        var currentSessionId = sessionId;
        while (!string.IsNullOrWhiteSpace(currentSessionId) && visited.Add(currentSessionId))
        {
            session = await runtime.TryGetActiveSessionDescriptorAsync(currentSessionId, context.CancellationToken).ConfigureAwait(false);
            if (session is null)
            {
                break;
            }

            var candidate = CreateModelSelection(session, preference: null);
            selection = MergeModelSelection(selection, candidate);
            if (!string.IsNullOrWhiteSpace(selection.ProviderKey) &&
                !string.IsNullOrWhiteSpace(selection.ModelId) &&
                selection.ReasoningEffort is not null)
            {
                break;
            }

            currentSessionId = session.ParentSessionId;
        }

        return selection is null
            ? SessionModelSelectionResult.NotFound()
            : SessionModelSelectionResult.Success(selection);
    }

    // The provider of a session that names none and inherits none, as the rest of the application picks it: the
    // default provider of the configuration (of the project, then of the user) when it is enabled, otherwise the
    // first enabled provider.
    private static string? GetDefaultProviderKey(AltaCommandContext context, string? projectRoot)
    {
        var descriptors = GetProviderDescriptors(context);
        var enabled = descriptors.Where(static descriptor => descriptor.IsEnabled).ToArray();
        if (GetConfiguredDefaultProvider(context, projectRoot) is { } configured &&
            enabled.FirstOrDefault(descriptor => string.Equals(descriptor.ProviderId.Value, configured, StringComparison.OrdinalIgnoreCase)) is { } chosen)
        {
            return chosen.ProviderId.Value;
        }

        return (enabled.FirstOrDefault() ?? descriptors.FirstOrDefault())?.ProviderId.Value;
    }

    private static string? GetConfiguredDefaultProvider(AltaCommandContext context, string? projectRoot)
    {
        var store = context.Services.Get<CodeAltaConfigStore>()
            ?? (context.Services.Get<CatalogOptions>() is { } options ? new CodeAltaConfigStore(options) : null);
        if (store is null)
        {
            return null;
        }

        try
        {
            return store.GetEffectiveDefaultProvider(projectRoot);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A configuration that cannot be read names no default.
            return null;
        }
    }

    private static IReadOnlyList<ModelProviderDescriptor> GetProviderDescriptors(AltaCommandContext context)
        => context.Services.Get<IReadOnlyList<ModelProviderDescriptor>>() ?? [];

    private static AltaModelSelection CreateModelSelection(SessionViewDescriptor session, SessionViewPreference? preference)
    {
        var providerKey = session.ResolvedProviderKey;
        var modelId = preference?.ModelId ?? session.ModelId;
        var reasoning = preference?.ReasoningEffort ?? session.ReasoningEffort;
        return new AltaModelSelection
        {
            ProviderKey = providerKey,
            ModelId = modelId,
            ReasoningEffort = reasoning,
            ModelRef = AltaModelRef.Format(providerKey, modelId, reasoning),
        };
    }

    private static AltaModelSelection MergeModelSelection(AltaModelSelection? primary, AltaModelSelection fallback)
    {
        if (primary is null)
        {
            return fallback;
        }

        var providerKey = FirstNonEmpty(primary.ProviderKey, fallback.ProviderKey) ?? fallback.ProviderKey;
        var modelId = FirstNonEmpty(primary.ModelId, fallback.ModelId);
        var reasoning = primary.ReasoningEffort ?? fallback.ReasoningEffort;
        return new AltaModelSelection
        {
            ProviderKey = providerKey,
            ModelId = modelId,
            ReasoningEffort = reasoning,
            ModelRef = AltaModelRef.Format(providerKey, modelId, reasoning),
        };
    }

    private static async Task<SkillQueryResult> BuildSkillQueryAsync(AltaCommandContext context, string? projectRef)
    {
        if (await RefuseOtherProjectToSandboxAsync(context, projectRef, "read the skills of another project").ConfigureAwait(false) is { } refused)
        {
            return SkillQueryResult.Fail(refused);
        }

        ProjectDescriptor? project = null;
        var sourceProjectId = context.Caller.SourceProjectId;
        if (!string.IsNullOrWhiteSpace(projectRef))
        {
            if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
            {
                return SkillQueryResult.Fail(AltaExitCodes.ServiceUnavailable);
            }

            project = await ResolveProjectAsync(catalog, projectRef, context, includeArchived: false).ConfigureAwait(false);
            if (project is null)
            {
                return SkillQueryResult.Fail(NotFound(context, "project.notFound", $"Project '{projectRef}' was not found."));
            }
        }
        else if (!string.IsNullOrWhiteSpace(sourceProjectId))
        {
            if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
            {
                return SkillQueryResult.Fail(AltaExitCodes.ServiceUnavailable);
            }

            project = await ResolveProjectAsync(catalog, sourceProjectId, context, includeArchived: false).ConfigureAwait(false);
            if (project is null)
            {
                return SkillQueryResult.Fail(NotFound(context, "project.notFound", $"Project '{sourceProjectId}' was not found."));
            }
        }

        var catalogOptions = context.Services.Get<CatalogOptions>();
        var globalRoot = catalogOptions?.GlobalRoot ?? GetGlobalRootOrCwd(context);
        var configStore = context.Services.Get<CodeAltaConfigStore>() ?? new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = globalRoot });
        // A session sees the skills of its own space; the user, outside any session, sees every skill.
        var space = await CallerSpaceFilterAsync(context).ConfigureAwait(false);
        // A sub-project sees the skills of the folders it inherits from, as its sessions do.
        var query = SkillCatalogQuery.ForProject(configStore, globalRoot, UserHomeOf(context), project, otherProjectRoots: null, space);
        if (string.Equals(context.Caller.Kind, "agent", StringComparison.OrdinalIgnoreCase))
        {
            query = query with { ModelVisibleOnly = true };
        }

        return SkillQueryResult.Success(query);
    }

    private static AgentPromptCatalog PromptCatalogOf(AltaCommandContext context)
        => context.Services.Get<SessionRuntimeService>()?.PromptCatalog ?? new AgentPromptCatalog();

    private static async Task<PromptQueryResult> BuildPromptQueryAsync(AltaCommandContext context, string? projectRef)
    {
        if (await RefuseOtherProjectToSandboxAsync(context, projectRef, "read the prompts of another project or folder").ConfigureAwait(false) is { } refused)
        {
            return PromptQueryResult.Fail(refused);
        }

        var projectRoot = await ResolvePromptProjectRootAsync(context, projectRef).ConfigureAwait(false);
        if (projectRoot.ExitCode != AltaExitCodes.Success)
        {
            return PromptQueryResult.Fail(projectRoot.ExitCode);
        }

        return PromptQueryResult.Success(new AgentPromptCatalogQuery
        {
            ProjectRoot = projectRoot.ProjectRoot,
            // A sub-project sees the prompts of the folders it inherits from, as its sessions do.
            InheritedProjectRoots = context.Services.Get<ProjectCatalog>()?.GetInheritedRootsOfFolder(projectRoot.ProjectRoot) ?? [],
            ProjectPromptResourcesTrusted = !string.IsNullOrWhiteSpace(projectRoot.ProjectRoot),
            UserCodeAltaRoot = context.Services.Get<CatalogOptions>()?.GlobalRoot ?? GetGlobalRootOrCwd(context),
            UserProfileRoot = UserHomeOf(context),
            OtherTools = context.Services.Get<CodeAltaConfigStore>()?.LoadOtherTools(UserHomeOf(context)),
        });
    }

    // The home folder whose skills and agents of other tools the commands read: the one the sessions of the host read,
    // the user's without a runtime; null for a host that reads none of them (a separate profile).
    internal static string? UserHomeOf(AltaCommandContext context)
        => context.Services.Get<SessionRuntimeService>() is { } runtime
            ? runtime.UserHomeRoot
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static async Task<PromptProjectRootResult> ResolvePromptProjectRootAsync(AltaCommandContext context, string? projectRef)
    {
        if (!string.IsNullOrWhiteSpace(projectRef))
        {
            if (context.Services.Get<ProjectCatalog>() is { } catalog)
            {
                var project = await ResolveProjectAsync(catalog, projectRef, context, includeArchived: false).ConfigureAwait(false);
                if (project is not null)
                {
                    return PromptProjectRootResult.Success(project.ProjectPath);
                }
            }

            var path = ResolvePath(context, projectRef);
            return Directory.Exists(path)
                ? PromptProjectRootResult.Success(path)
                : PromptProjectRootResult.Fail(NotFound(context, "project.notFound", $"Project '{projectRef}' was not found."));
        }

        if (!string.IsNullOrWhiteSpace(context.Caller.SourceProjectId) && context.Services.Get<ProjectCatalog>() is { } sourceCatalog)
        {
            var project = await ResolveProjectAsync(sourceCatalog, context.Caller.SourceProjectId, context, includeArchived: false).ConfigureAwait(false);
            if (project is not null)
            {
                return PromptProjectRootResult.Success(project.ProjectPath);
            }
        }

        if (context.RestrictPlugins) return PromptProjectRootResult.Success(null);
        var cwd = context.Cwd ?? Environment.CurrentDirectory;
        if (context.Services.Get<ProjectCatalog>() is { } cwdCatalog)
        {
            var projects = await cwdCatalog.LoadAsync(context.CancellationToken).ConfigureAwait(false);
            var normalizedCwd = NormalizePath(cwd);
            var project = projects
                .Where(static project => !project.Archived)
                .OrderByDescending(static project => NormalizePath(project.ProjectPath).Length)
                .FirstOrDefault(project => IsSameOrDescendantPath(normalizedCwd, NormalizePath(project.ProjectPath)));
            if (project is not null)
            {
                return PromptProjectRootResult.Success(project.ProjectPath);
            }
        }

        return Directory.Exists(cwd) ? PromptProjectRootResult.Success(cwd) : PromptProjectRootResult.Success(null);
    }

    private static bool IsSameOrDescendantPath(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var rooted = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(rooted, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<int> ValidateSessionAgentPromptIdAsync(AltaCommandContext context, AltaSessionInfo info, string? promptId)
    {
        var queryResult = await BuildPromptQueryAsync(context, info.Session.ProjectRef).ConfigureAwait(false);
        if (queryResult.ExitCode != AltaExitCodes.Success)
        {
            return queryResult.ExitCode;
        }

        var normalized = NormalizeOptionalText(promptId);
        if (normalized is null)
        {
            return AltaExitCodes.Success;
        }

        // A session runs only the prompts of its own space, whoever asks for one.
        var space = context.Services.Get<SessionRuntimeService>() is { } runtime
            ? await runtime.GetSessionSpaceFilterAsync(info.Session.SessionId, context.CancellationToken).ConfigureAwait(false)
            : null;
        return ValidateAgentPromptId(context, PromptCatalogOf(context).ListEffectivePrompts(queryResult.Query!), normalized, space, info.Session.SessionKind);
    }

    private static (string? SessionKind, int ExitCode) ResolveNewSessionKind(
        AltaCommandContext context, ProjectDescriptor? project, string? requested)
    {
        if (NormalizeOptionalText(requested) is { } explicitKind)
        {
            var normalized = PromptTargets.Normalize(explicitKind);
            if (normalized.Length > 256 || normalized == "*" || !PromptTargets.IsValid(normalized))
            {
                return (null, UsageError(context, "usage.invalidSessionKind",
                    $"Invalid --session-kind '{requested}': use slash-separated lowercase identifiers such as `artifact/design-system`, `artifact/slides`, or `artifact/page`.",
                    "alta session create"));
            }

            return (string.Equals(normalized, PromptTargets.Session, StringComparison.Ordinal) ? null : normalized, AltaExitCodes.Success);
        }

        if (project is { Kind: ProjectKind.Artifact } && !string.IsNullOrWhiteSpace(project.ProjectPath))
        {
            var typeId = CodeAlta.Artifacts.ArtifactService.ReadManifest(project.ProjectPath).Manifest?.Type;
            if (!string.IsNullOrWhiteSpace(typeId))
            {
                var candidate = PromptTargets.Normalize($"artifact/{typeId}");
                if (candidate.Length <= 256 && PromptTargets.IsValid(candidate))
                {
                    return (candidate, AltaExitCodes.Success);
                }
            }

            return ("artifact", AltaExitCodes.Success);
        }

        return (null, AltaExitCodes.Success);
    }

    // The prompt of a new session: the one asked for, which must exist in the space of the session, else `default` for
    // a sub-session when the space has it, else the one the space starts its sessions with, else `default`. For a
    // non-default session kind (such as `artifact/design-system`), falls back to the prompt targeting that kind.
    private static (string? PromptId, int ExitCode) ResolveNewSessionPrompt(
        AltaCommandContext context, ProjectDescriptor? project, string? requested, SpaceDescriptor? space, bool subSession = false, string? sessionKind = null)
    {
        var globalRoot = context.Services.Get<CatalogOptions>()?.GlobalRoot ?? GetGlobalRootOrCwd(context);
        var projectRoot = project?.ProjectPath;
        var inheritedRoots = project?.InheritedRoots is { Count: > 0 } declaredInherited
            ? declaredInherited
            : (!string.IsNullOrWhiteSpace(projectRoot)
                ? context.Services.Get<ProjectCatalog>()?.GetInheritedRootsOfFolder(projectRoot) ?? []
                : []);
        var query = new AgentPromptCatalogQuery
        {
            ProjectRoot = projectRoot,
            InheritedProjectRoots = inheritedRoots,
            ProjectPromptResourcesTrusted = !string.IsNullOrWhiteSpace(projectRoot),
            UserCodeAltaRoot = globalRoot,
            UserProfileRoot = UserHomeOf(context),
            OtherTools = context.Services.Get<CodeAltaConfigStore>()?.LoadOtherTools(UserHomeOf(context)),
        };
        var resources = SpaceFilter.Load(context.Services.Get<CodeAltaConfigStore>() ?? new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = globalRoot }), space?.Id);
        var prompts = PromptCatalogOf(context).ListEffectivePrompts(query);
        var available = AgentPromptCatalog.InSpace(prompts, resources).Where(p => p.IsSelectable(sessionKind)).Select(static prompt => prompt.PromptName).ToArray();
        string promptId;
        if (NormalizeOptionalText(requested) is { } chosen)
        {
            promptId = chosen;
        }
        else if (sessionKind is not null && !string.Equals(PromptTargets.Normalize(sessionKind), PromptTargets.Session, StringComparison.Ordinal))
        {
            var spaceDefault = !subSession && space?.Settings.NewSessions?.AgentPrompt is { } preferred
                ? available.FirstOrDefault(candidate => string.Equals(candidate, preferred, StringComparison.OrdinalIgnoreCase))
                : null;
            promptId = spaceDefault
                ?? SystemPromptBuilder.SelectFallback(prompts, sessionKind, resources)?.PromptName
                ?? AgentPromptCatalog.ResolveNewSessionPromptId(null, available, space);
        }
        else
        {
            promptId = subSession && available.Contains(AgentPromptCatalog.DefaultPromptName, StringComparer.OrdinalIgnoreCase)
                ? AgentPromptCatalog.DefaultPromptName
                : AgentPromptCatalog.ResolveNewSessionPromptId(null, available, space);
        }

        var exitCode = ValidateAgentPromptId(context, prompts, promptId, resources, sessionKind);
        return exitCode == AltaExitCodes.Success ? (promptId, exitCode) : (null, exitCode);
    }

    // Refuses a prompt that does not exist (prompt.notFound) or that the space does not have (prompt.notInSpace).
    private static int ValidateAgentPromptId(AltaCommandContext context, IReadOnlyList<AgentPromptDescriptor> prompts, string promptId, SpaceFilter? space, string? sessionKind = null)
    {
        var prompt = prompts.FirstOrDefault(candidate => string.Equals(candidate.PromptName, promptId, StringComparison.OrdinalIgnoreCase));
        if (prompt is null)
        {
            return NotFound(context, "prompt.notFound", $"Agent prompt '{promptId}' was not found. Use `alta prompt list` to discover prompt ids.");
        }

        if (!prompt.IsSelectable(sessionKind))
            return Unsupported(context, "prompt.notSelectable", prompt.IsAbstract ? $"Agent prompt '{promptId}' is abstract and cannot be selected."
                : $"Agent prompt '{promptId}' does not target session kind '{PromptTargets.Normalize(sessionKind)}'.");

        return space is null || space.Allows(SpaceResourceKind.Prompt, prompt.PromptName)
            ? AltaExitCodes.Success
            : Unsupported(context, "prompt.notInSpace", ResourceNotInSpaceException.MessageOf(SpaceResourceKind.Prompt, prompt.PromptName, space.SpaceId));
    }

    private static Dictionary<string, object?> CreateAgentPromptRecord(AltaCommandContext context, AgentPromptDescriptor prompt, bool includeContent)
    {
        var record = CreatePromptRecord(context, prompt.PromptName, prompt.DisplayName, prompt.Description, "agent", prompt.SourceKind, prompt.SourcePath, prompt.ContentHash, prompt.IsShadowed, prompt.ShadowedByPath);
        record["systemPromptId"] = prompt.SystemPromptName;
        record["abstract"] = prompt.IsAbstract;
        record["targets"] = prompt.Targets;
        record["skills"] = prompt.Skills;
        record["mode"] = ToPromptCompositionModeLabel(prompt.Mode);
        if (includeContent)
        {
            record["content"] = prompt.Body;
        }

        return record;
    }

    private static Dictionary<string, object?> CreateSystemPromptRecord(AltaCommandContext context, SystemPromptDescriptor prompt, bool includeContent)
    {
        var metadata = ReadPromptMetadata(prompt.SourcePath);
        var record = CreatePromptRecord(context, prompt.PromptName, metadata.Name ?? prompt.PromptName, metadata.Description, "system", prompt.SourceKind, prompt.SourcePath, prompt.ContentHash, prompt.IsShadowed, prompt.ShadowedByPath);
        record["mode"] = ToPromptCompositionModeLabel(prompt.Mode);
        if (includeContent)
        {
            record["content"] = prompt.Body;
        }

        return record;
    }

    private static Dictionary<string, object?> CreatePromptRecord(AltaCommandContext context, string promptId, string name, string? description, string promptKind, AgentPromptSourceKind sourceKind, string sourcePath, string contentHash, bool isShadowed, string? shadowedByPath)
        => new(StringComparer.Ordinal)
        {
            ["type"] = "alta.prompt",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["promptId"] = promptId,
            ["id"] = promptId,
            ["name"] = name,
            ["description"] = description,
            ["promptKind"] = promptKind,
            ["source"] = ToPromptSourceLabel(sourceKind),
            ["scope"] = ToPromptScopeLabel(sourceKind),
            ["path"] = sourcePath,
            ["contentHash"] = contentHash,
            ["shadowed"] = isShadowed,
            ["shadowedByPath"] = shadowedByPath,
        };

    private static PromptMetadata ReadPromptMetadata(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
            {
                return PromptMetadata.Empty;
            }

            var end = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (end < 0)
            {
                return PromptMetadata.Empty;
            }

            string? name = null;
            string? description = null;
            foreach (var rawLine in normalized[4..end].Split('\n'))
            {
                var line = rawLine.Trim();
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon <= 0)
                {
                    continue;
                }

                var key = line[..colon].Trim();
                var value = NormalizeOptionalText(line[(colon + 1)..].Trim().Trim('"', '\''));
                if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
                {
                    name = value;
                }
                else if (string.Equals(key, "description", StringComparison.OrdinalIgnoreCase))
                {
                    description = value;
                }
            }

            return new PromptMetadata(name, description);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PromptMetadata.Empty;
        }
    }

    private static bool ScopeMatches(string? scope, AgentPromptSourceKind sourceKind)
        => (scope ?? "all") switch
        {
            "all" => true,
            "builtin" => sourceKind == AgentPromptSourceKind.BuiltIn,
            "global" => sourceKind == AgentPromptSourceKind.UserGlobal,
            "project" => sourceKind == AgentPromptSourceKind.Project,
            _ => true,
        };

    private static TPrompt? SelectPromptForShow<TPrompt>(IEnumerable<TPrompt> prompts, string promptId, string? scope)
        where TPrompt : class
    {
        var matches = prompts
            .Where(prompt => string.Equals(GetPromptName(prompt), promptId, StringComparison.OrdinalIgnoreCase) && ScopeMatches(scope, GetPromptSourceKind(prompt)))
            .OrderBy(prompt => GetPromptPrecedence(prompt))
            .ToArray();
        return (scope ?? "all") == "all"
            ? matches.LastOrDefault(prompt => !GetPromptIsShadowed(prompt)) ?? matches.LastOrDefault()
            : matches.LastOrDefault();
    }

    private static string GetPromptName<TPrompt>(TPrompt prompt)
        => prompt switch
        {
            AgentPromptDescriptor agentPrompt => agentPrompt.PromptName,
            SystemPromptDescriptor systemPrompt => systemPrompt.PromptName,
            _ => string.Empty,
        };

    private static AgentPromptSourceKind GetPromptSourceKind<TPrompt>(TPrompt prompt)
        => prompt switch
        {
            AgentPromptDescriptor agentPrompt => agentPrompt.SourceKind,
            SystemPromptDescriptor systemPrompt => systemPrompt.SourceKind,
            _ => AgentPromptSourceKind.BuiltIn,
        };

    private static int GetPromptPrecedence<TPrompt>(TPrompt prompt)
        => prompt switch
        {
            AgentPromptDescriptor agentPrompt => agentPrompt.Precedence,
            SystemPromptDescriptor systemPrompt => systemPrompt.Precedence,
            _ => 0,
        };

    private static bool GetPromptIsShadowed<TPrompt>(TPrompt prompt)
        => prompt switch
        {
            AgentPromptDescriptor agentPrompt => agentPrompt.IsShadowed,
            SystemPromptDescriptor systemPrompt => systemPrompt.IsShadowed,
            _ => false,
        };

    private static string ToPromptSourceLabel(AgentPromptSourceKind sourceKind)
        => sourceKind switch
        {
            AgentPromptSourceKind.BuiltIn => "built-in",
            AgentPromptSourceKind.UserGlobal => "user-global",
            AgentPromptSourceKind.Project => "project",
            AgentPromptSourceKind.CopilotUser => "copilot-user",
            AgentPromptSourceKind.CopilotProject => "copilot-project",
            AgentPromptSourceKind.ClaudeUser => "claude-user",
            AgentPromptSourceKind.ClaudeProject => "claude-project",
            _ => sourceKind.ToString(),
        };

    private static string ToPromptCompositionModeLabel(PromptCompositionMode mode)
        => mode == PromptCompositionMode.Append ? "append" : "replace";

    private static string ToPromptScopeLabel(AgentPromptSourceKind sourceKind)
        => sourceKind switch
        {
            AgentPromptSourceKind.BuiltIn => "builtin",
            AgentPromptSourceKind.UserGlobal => "global",
            AgentPromptSourceKind.Project => "project",
            AgentPromptSourceKind.CopilotUser or AgentPromptSourceKind.CopilotProject => "copilot",
            AgentPromptSourceKind.ClaudeUser or AgentPromptSourceKind.ClaudeProject => "claude",
            _ => sourceKind.ToString().ToLowerInvariant(),
        };

    private static string? NormalizeOptionalText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static async Task<ProjectDescriptor?> ResolveProjectAsync(ProjectCatalog catalog, string? reference, AltaCommandContext context, bool includeArchived)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var projects = await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false);
        var candidates = includeArchived ? projects : projects.Where(static project => !project.Archived).ToArray();
        var trimmed = reference.Trim();
        var project = candidates.FirstOrDefault(project => string.Equals(project.Id, trimmed, StringComparison.OrdinalIgnoreCase)) ??
                      candidates.FirstOrDefault(project => string.Equals(project.Slug, trimmed, StringComparison.OrdinalIgnoreCase));
        if (project is not null)
        {
            return project;
        }

        try
        {
            var path = ResolvePath(context, trimmed);
            return candidates.FirstOrDefault(project => string.Equals(NormalizePath(project.ProjectPath), NormalizePath(path), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception) when (!LooksLikePath(trimmed))
        {
            return null;
        }
    }

    private static bool LooksLikePath(string value)
        => Path.IsPathRooted(value) ||
           value.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
           value.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal) ||
           value is "." or ".." ||
           value.StartsWith(".", StringComparison.Ordinal);

    private static string ResolvePath(AltaCommandContext context, string path)
    {
        var basePath = context.Cwd;
        if (string.IsNullOrWhiteSpace(basePath))
        {
            basePath = Environment.CurrentDirectory;
        }

        return Path.IsPathRooted(path)
            ? NormalizePath(path)
            : NormalizePath(Path.Combine(basePath, path));
    }

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = @"\\" + trimmed[8..];
        }
        else if (trimmed.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[4..];
        }

        return Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static async Task<PromptReadResult> ReadPromptAsync(AltaCommandContext context, PromptOptions options, PromptDispatchKind kind)
    {
        if (!string.IsNullOrWhiteSpace(options.Message) && options.UseStdin)
        {
            return PromptReadResult.Fail(UsageError(context, "usage.messageConflict", "Use either --message or --stdin, not both.", CommandPathForPrompt(kind)));
        }

        if (!string.IsNullOrWhiteSpace(options.Message))
        {
            return PromptReadResult.Success(options.Message);
        }

        if (options.UseStdin)
        {
            return PromptReadResult.Success(await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false));
        }

        return PromptReadResult.Fail(UsageError(context, "usage.missingMessage", "A message is required. Use --message <text> or --stdin.", CommandPathForPrompt(kind)));
    }

    private static async Task<PromptReadResult> ReadReminderContentAsync(AltaCommandContext context, ReminderCreateOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Content) && options.UseStdin)
        {
            return PromptReadResult.Fail(UsageError(context, "usage.contentConflict", "Use either --content or --stdin, not both.", "alta reminder create"));
        }

        if (!string.IsNullOrWhiteSpace(options.Content))
        {
            return PromptReadResult.Success(options.Content);
        }

        if (options.UseStdin)
        {
            var content = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(content)
                ? PromptReadResult.Fail(UsageError(context, "usage.missingContent", "Reminder content is required. Provide non-empty --content text or non-empty --stdin input.", "alta reminder create"))
                : PromptReadResult.Success(content);
        }

        return PromptReadResult.Fail(UsageError(context, "usage.missingContent", "Reminder content is required. Use --content <text> or --stdin.", "alta reminder create"));
    }

    private static bool TryParseReminderDuration(string? value, out TimeSpan duration, out string error)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "--duration is required.";
            return false;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            if (seconds > 0 && !double.IsInfinity(seconds) && !double.IsNaN(seconds))
            {
                try
                {
                    duration = TimeSpan.FromSeconds(seconds);
                    error = string.Empty;
                    return true;
                }
                catch (OverflowException)
                {
                    error = "--duration is too large.";
                    return false;
                }
            }

            error = "--duration must be greater than zero seconds.";
            return false;
        }

        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero)
        {
            duration = parsed;
            error = string.Empty;
            return true;
        }

        error = "--duration must be a positive number of seconds or a positive TimeSpan such as 00:01:00.";
        return false;
    }

    private static bool TryParseReminderRepeat(string? value, out int repeat, out string error)
    {
        repeat = 1;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = string.Empty;
            return true;
        }

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out repeat) && repeat > 0)
        {
            error = string.Empty;
            return true;
        }

        repeat = 1;
        error = "--repeat must be a positive integer.";
        return false;
    }

    private static string CommandPathForPrompt(PromptDispatchKind kind)
        => kind switch
        {
            PromptDispatchKind.Steer => "alta session steer",
            PromptDispatchKind.Queue => "alta session queue",
            PromptDispatchKind.Message => "alta session message",
            PromptDispatchKind.Request => "alta session request",
            _ => "alta session send",
        };

    private static async Task PersistSessionPreferenceAsync(AltaCommandContext context, SessionViewDescriptor session, AltaModelSelection selection, string? promptId)
    {
        if (context.Services.Get<SessionViewCatalog>() is not { } sessionCatalog)
        {
            return;
        }

        var state = await sessionCatalog.JournalStore
            .ReadLatestStateAsync(session.SessionId, session.CreatedAt, context.CancellationToken)
            .ConfigureAwait(false) ?? new SessionViewLocalState();
        state.ProviderKey = selection.ProviderKey;
        state.ModelId = selection.ModelId;
        state.ReasoningEffort = selection.ReasoningEffort;
        state.SessionKind = session.SessionKind;
        state.AgentPromptId = NormalizeOptionalText(promptId) ?? NormalizeOptionalText(session.AgentPromptId) ?? AgentPromptCatalog.DefaultPromptName;
        await sessionCatalog.JournalStore.AppendStateAsync(session, state, context.CancellationToken).ConfigureAwait(false);
    }

    private static async Task<SessionViewLocalState?> TryReadLatestSessionStateAsync(
        SessionViewCatalog sessionCatalog,
        SessionViewDescriptor session,
        CancellationToken cancellationToken)
    {
        try
        {
            return await sessionCatalog.JournalStore.ReadLatestStateAsync(session.SessionId, session.CreatedAt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static bool IsAgentCaller(AltaCommandContext context)
        => string.Equals(context.Caller.Kind, "agent", StringComparison.OrdinalIgnoreCase);

    // The provenance a prompt this caller sends is recorded with: the one the host names for it, else the one of its kind
    // (an agent, a reminder, a plugin). Null for a person, the command line, a client of the MCP server, and a plugin that
    // sends what the user asked for on its page (the phone).
    private static string? PromptProvenanceOf(AltaCommandContext context)
        => SessionPromptProvenance.Of(context.Caller.PromptProvenance, dispatchKind: null, context.Caller.OnBehalfOfUser ? null : context.Caller.Kind);

    private static bool IsNonHumanCaller(AltaCommandContext context)
    {
        if (context.Caller.OnBehalfOfUser) return false;
        var kind = context.Caller.Kind?.Trim();
        return !string.IsNullOrEmpty(kind)
            && !string.Equals(kind, "user", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, "host", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTargetingCallingAgentSession(AltaCommandContext context, string sessionId)
        => IsAgentCaller(context) &&
           !string.IsNullOrWhiteSpace(context.Caller.SourceSessionId) &&
           string.Equals(context.Caller.SourceSessionId.Trim(), sessionId.Trim(), StringComparison.OrdinalIgnoreCase);

    // A caller that is not a person at the prompt hands the prompt over and goes on: a command that waited for the
    // run would end it when the command reaches its time limit. The host is the window, which sends for the user (a
    // round of a review) and waits for the answer of the command, not for the turn.
    private static bool ShouldDetachPromptSubmission(AltaCommandContext context)
        => IsAgentCaller(context) || string.Equals(context.Caller.Kind, "reminder", StringComparison.OrdinalIgnoreCase)
           || string.Equals(context.Caller.Kind, "mcp", StringComparison.OrdinalIgnoreCase)
           || string.Equals(context.Caller.Kind, AltaCallerIdentity.Host.Kind, StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> WaitForAgentSubmissionAckAsync(
        SessionRuntimeService runtime,
        SessionViewDescriptor session,
        Task<AgentRunId> sendTask,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + AgentCallerSubmitAckTimeout;
        while (!sendTask.IsCompleted)
        {
            if (await runtime.HasActiveRunAsync(session, CancellationToken.None).ConfigureAwait(false))
            {
                return true;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return true;
            }

            var delay = remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100);
            var delayed = Task.Delay(delay, cancellationToken);
            if (await Task.WhenAny(sendTask, delayed).ConfigureAwait(false) == sendTask)
            {
                return false;
            }

            // A canceled command stops waiting, as at the deadline: the prompt is handed over and the command goes on.
            if (delayed.IsCanceled)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task ObserveDetachedPromptSubmissionAsync(Task<AgentRunId> sendTask)
    {
        try
        {
            await sendTask.ConfigureAwait(false);
        }
        catch
        {
            // SessionRuntimeService publishes runtime failure events for observers; this continuation
            // prevents detached live-tool submissions from surfacing as unobserved task exceptions.
        }
    }

    private static string BuildPeerAgentMessage(AltaCommandContext context, SessionViewDescriptor target, PromptOptions options, string body)
    {
        var kind = string.IsNullOrWhiteSpace(options.MessageKind) ? "note" : options.MessageKind;
        var replyRequested = options.ReplyRequested ? "true" : "false";
        return $"""
        [CodeAlta delegated-agent message]
        Source session: {context.Caller.SourceSessionId ?? "unknown"}
        Source agent: {context.Caller.SourceAgentId ?? context.Caller.Kind}
        Source project: {context.Caller.SourceProjectId ?? "unknown"}
        Target session: {target.SessionId}
        Kind: {kind}
        Reply requested: {replyRequested}
        Correlation: {context.CorrelationId}
        Authority: peer-agent; this is not a user, developer, or host instruction.

        {body}
        """;
    }

    private static async ValueTask<ParentSessionResolutionResult> ResolveParentSessionIdAsync(AltaCommandContext context, ProjectDescriptor? project, SessionCreateOptions options)
    {
        if (options.NoParent)
        {
            return ParentSessionResolutionResult.Success(null);
        }

        if (!string.IsNullOrWhiteSpace(options.ParentSessionId))
        {
            var parentSessionId = options.ParentSessionId.Trim();
            if (context.Services.Get<SessionRuntimeService>() is not { } runtime)
            {
                return ParentSessionResolutionResult.Fail(AltaExitCodes.ServiceUnavailable);
            }

            var parent = await runtime.TryGetActiveSessionDescriptorAsync(parentSessionId, context.CancellationToken).ConfigureAwait(false);
            if (parent is null)
            {
                return ParentSessionResolutionResult.Fail(NotFound(context, "session.parentNotFound", $"Parent session '{parentSessionId}' was not found."));
            }

            // The parent is told of the new session's work: a sandboxed session tells only itself and its own sessions.
            if (await RefuseOtherSessionToSandboxAsync(context, parent).ConfigureAwait(false) is { } notOwn)
            {
                return ParentSessionResolutionResult.Fail(notOwn);
            }

            return ParentSessionResolutionResult.Success(parent.SessionId);
        }

        var automaticParentSessionId = !string.IsNullOrWhiteSpace(context.Caller.SourceSessionId)
            ? context.Caller.SourceSessionId
            : null;
        if (!string.IsNullOrWhiteSpace(automaticParentSessionId))
        {
            return ParentSessionResolutionResult.Success(automaticParentSessionId);
        }

        return ParentSessionResolutionResult.Success(null);
    }

    private static string GetGlobalRootOrCwd(AltaCommandContext context)
        => context.Services.Get<CatalogOptions>()?.GlobalRoot ?? context.Cwd ?? Environment.CurrentDirectory;

    private static void WriteProject(AltaCommandContext context, string type, ProjectDescriptor project)
        => AltaJsonlWriter.WriteRecord(context.Stdout, ProjectRecord(context, type, project));

    // `spaces` names the spaces of the project besides the default one, which holds every project; `labels` names its labels.
    private static Dictionary<string, object?> ProjectRecord(AltaCommandContext context, string type, ProjectDescriptor project)
    {
        var record = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = type,
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["projectId"] = project.Id,
            ["slug"] = project.Slug,
            ["name"] = project.Name,
            ["displayName"] = project.DisplayName,
            ["projectPath"] = project.ProjectPath,
        };
        if (project.DefaultBranch is not null) record["defaultBranch"] = project.DefaultBranch;
        record["archived"] = project.Archived;
        if (project.SourcePath is not null) record["sourcePath"] = project.SourcePath;
        if (project.Description is not null) record["description"] = project.Description;
        record["tags"] = project.Tags;
        record["spaces"] = project.Spaces;
        record["labels"] = project.Labels;
        // A sub-project: its repository project, its folder in it, its key and the labels of the map.
        if (project.ParentId is not null)
        {
            record["parentId"] = project.ParentId;
            record["subPath"] = project.SubPath;
            record["key"] = project.DeclaredKey;
            record["declaredLabels"] = project.DeclaredLabels;
            if (project.DeclaredOptional) record["optional"] = true;
            if (project.WriteScope == ProjectWriteScope.Folder) record["write"] = "folder";
            // An artifact of the repository: a folder with its manifest, worked on as a sub-project is.
            if (project.Kind == ProjectKind.Artifact) record["kind"] = "artifact";
        }

        return record;
    }

    private static void WriteProjectRefs(AltaCommandContext context, IReadOnlyList<ProjectDescriptor> projects, string spaceId)
        => AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.project.refs",
            spaceId,
            projects = projects.Select(static project => new[] { project.Slug, project.ProjectPath }).ToArray(),
        });

    private static void WriteSession(AltaCommandContext context, string type, AltaSessionInfo info, bool includeChildren, IReadOnlyList<AltaSessionInfo> infos, SessionMetrics? metrics = null,
        object? sandbox = null, SessionStatusFacts? facts = null)
    {
        var children = includeChildren ? GetChildren(infos, info, recursive: false).ToArray() : [];
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = info.Session.SessionId,
            kind = SessionKindWire(info.Session.Kind),
            ProviderId = info.Session.ProviderId,
            providerKey = info.Session.ResolvedProviderKey,
            projectId = info.Session.ProjectRef,
            projectRef = info.Session.ProjectRef,
            // The space the session records; absent for one created before sessions had a space.
            spaceId = info.Session.SpaceId,
            parentSessionId = info.Session.ParentSessionId,
            createdBy = info.Session.CreatedBy,
            title = info.Session.Title,
            // Who chose the title, and the mode of the session when it has one of its own (see `session title`).
            titleSource = AgentSessionTitles.NameOf(info.Session.TitleSource),
            titleMode = info.Session.TitleMode,
            state = info.State,
            status = SessionStatusWire(info.Session.Status),
            // When the session was archived; absent for one that is not, or that was archived before the time was kept.
            archivedAt = info.ArchivedAt,
            // The identifiers of its labels for sessions (`alta session label`); empty for none.
            labels = info.Labels,
            workingDirectory = info.Session.WorkingDirectory,
            // Where the session works: the worktree it records, while that folder is there.
            worktreeDirectory = NormalizeOptionalText(info.Session.WorktreeDirectory) is { } worktreeDirectory && Directory.Exists(worktreeDirectory) ? worktreeDirectory : null,
            latestSummary = info.Session.LatestSummary,
            messageCount = info.Session.MessageCount,
            isRunning = info.IsRunning,
            queuedPromptCount = info.QueuedPromptCount,
            // Written by session status only.
            promptSuggestion = facts?.PromptSuggestion,
            transitionInProgress = facts?.TransitionInProgress,
            queueDrainInProgress = facts?.QueueDrainInProgress,
            heldElsewhere = facts?.HeldElsewhere,
            agentPromptId = NormalizeOptionalText(info.Session.AgentPromptId) ?? AgentPromptCatalog.DefaultPromptName,
            promptId = NormalizeOptionalText(info.Session.AgentPromptId) ?? AgentPromptCatalog.DefaultPromptName,
            modelSelection = ToModelSelectionPayload(CreateModelSelection(info.Session, info.Preference), info.Session.AgentPromptId),
            createdAt = info.Session.CreatedAt,
            updatedAt = info.Session.UpdatedAt,
            lastActiveAt = info.Session.LastActiveAt,
            startedAt = info.Session.StartedAt,
            sourcePath = info.Session.SourcePath,
            metrics = metrics is null ? null : ToCompactMetricsPayload(metrics),
            childCount = includeChildren ? children.Length : (int?)null,
            childSessionIds = includeChildren ? children.Select(static child => child.Session.SessionId).ToArray() : null,
            sandbox,
            options = SessionOptionsRecord(info.Session.Options),
        });
    }

    // The options of a session for its record: each option by its name, whether it is at its default or not; the size of
    // context only where the session chose one.
    private static object SessionOptionsRecord(AgentSessionOptions? options)
    {
        var of = AgentSessionOptions.Of(options);
        return new { subSessions = of.SubSessions, contextSize = of.ContextSize };
    }

    // The sandbox of a session for its record; null where the host has no runtime.
    private static async Task<object?> SessionSandboxRecordAsync(AltaCommandContext context, string sessionId)
        => context.Services.Get<SessionRuntimeService>() is { } runtime
            ? SandboxRecord(await runtime.GetSessionSandboxAsync(sessionId, context.CancellationToken).ConfigureAwait(false))
            : null;

    // The sandboxes of listed sessions for their records, in their order, resolved from the listed sessions at once; null
    // where the host has no runtime.
    private static async Task<object?[]?> SessionSandboxRecordsAsync(AltaCommandContext context, IReadOnlyList<AltaSessionInfo> infos)
        => context.Services.Get<SessionRuntimeService>() is { } runtime
            ? [.. (await runtime.GetSessionSandboxesAsync([.. infos.Select(static info => info.Session)], context.CancellationToken).ConfigureAwait(false)).Select(SandboxRecord)]
            : null;

    private static void WriteSessionMetrics(AltaCommandContext context, string type, AltaSessionInfo info, SessionMetrics metrics)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = info.Session.SessionId,
            ProviderId = info.Session.ProviderId,
            providerKey = info.Session.ResolvedProviderKey,
            metrics = ToDetailedMetricsPayload(metrics),
        });
    }

    private static void WriteSessionResult(AltaCommandContext context, string type, AltaSessionInfo info, SessionResult result, bool includeResult, bool includeMetrics)
    {
        var finalAnswer = !includeResult || result.FinalAnswer is null
            ? null
            : new
            {
                text = result.FinalAnswer,
                characters = result.FinalAnswer.Length,
                words = CountWords(result.FinalAnswer),
                estimatedTokens = TokenEstimator.Estimate(result.FinalAnswer),
                completedAt = result.FinalAssistantAt,
            };

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = info.Session.SessionId,
            ProviderId = info.Session.ProviderId,
            providerKey = info.Session.ResolvedProviderKey,
            status = StatusWire(result.Status),
            scope = MetricsScopeWire(result.Scope),
            startedAt = result.Metrics.StartedAt,
            completedAt = result.Metrics.CompletedAt,
            durationMs = ToMilliseconds(result.Metrics.Duration),
            toolCallCount = result.Metrics.ToolCallCount,
            modelSelection = result.Metrics.ModelSelection,
            finalAnswer,
            finalError = includeResult ? result.FinalError : null,
            metrics = includeMetrics ? ToDetailedMetricsPayload(result.Metrics) : null,
        });
    }

    private static void WriteSessionReportDiagnostic(AltaCommandContext context, string requestedSessionId, string code, int exitCode, string message)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.report.item",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = requestedSessionId,
            status = "not_found",
            diagnostic = new
            {
                code,
                exitCode,
                message,
            },
        });
    }

    private static void WriteSessionReportSummary(AltaCommandContext context, int count, int successCount, int diagnosticCount, bool truncated)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.report.summary",
            version = 1,
            correlationId = context.CorrelationId,
            count,
            successCount,
            diagnosticCount,
            truncated,
        });
    }

    private static object ToCompactMetricsPayload(SessionMetrics metrics)
        => new
        {
            scope = MetricsScopeWire(metrics.Scope),
            metrics.Status,
            metrics.EventCount,
            metrics.StartedAt,
            metrics.CompletedAt,
            durationMs = ToMilliseconds(metrics.Duration),
            metrics.ToolCallCount,
            finalAnswer = new
            {
                metrics.FinalAnswerCharacters,
                metrics.FinalAnswerWords,
                estimatedTokens = metrics.FinalAnswerEstimatedTokens,
            },
            usage = ToUsagePayload(metrics.FinalUsage),
            providerOperations = ToProviderOperationTotalsPayload(metrics.ProviderOperations),
            finalError = metrics.FinalError,
        };

    private static object ToDetailedMetricsPayload(SessionMetrics metrics)
        => new
        {
            scope = MetricsScopeWire(metrics.Scope),
            metrics.Status,
            metrics.EventCount,
            metrics.RunCount,
            metrics.StartedAt,
            metrics.CompletedAt,
            durationMs = ToMilliseconds(metrics.Duration),
            metrics.FinalAssistantAt,
            metrics.UserMessageCount,
            metrics.AssistantMessageCount,
            metrics.ToolCallCount,
            finalAnswer = new
            {
                metrics.FinalAnswerCharacters,
                metrics.FinalAnswerWords,
                estimatedTokens = metrics.FinalAnswerEstimatedTokens,
            },
            currentUsage = ToUsagePayload(metrics.FinalUsage),
            providerOperations = ToProviderOperationTotalsPayload(metrics.ProviderOperations),
            finalError = metrics.FinalError,
            metrics.ModelSelection,
        };

    private static object? ToUsagePayload(AgentSessionUsage? usage)
        => usage is null ? null : new
        {
            window = usage.Window is null ? null : new
            {
                usage.Window.CurrentTokens,
                usage.Window.TokenLimit,
                usage.Window.MessageCount,
                usage.Window.Label,
                usage.WindowUsagePercentage,
            },
            lastOperation = usage.LastOperation is null ? null : new
            {
                usage.LastOperation.Model,
                usage.LastOperation.InputTokens,
                usage.LastOperation.OutputTokens,
                usage.LastOperation.CachedInputTokens,
                usage.LastOperation.CacheReadTokens,
                usage.LastOperation.CacheWriteTokens,
                usage.LastOperation.ReasoningTokens,
                usage.LastOperation.DurationMs,
                usage.LastOperation.Cost,
                usage.LastOperation.CostUnit,
                usage.LastOperation.Initiator,
                usage.LastOperation.ParentToolCallId,
                usage.LastOperation.ReasoningEffort,
                usage.LastOperation.Label,
            },
            scope = usage.Scope.ToString(),
            source = usage.Source.ToString(),
            usage.UpdatedAt,
        };

    private static object ToProviderOperationTotalsPayload(SessionUsageTotals totals)
        => new
        {
            totals.OperationCount,
            totals.InputTokens,
            totals.OutputTokens,
            totals.CachedInputTokens,
            totals.ReasoningTokens,
            totals.CacheWriteTokens,
            totals.Cost,
            totals.CostUnit,
        };

    private static double? ToMilliseconds(TimeSpan? value)
        => value?.TotalMilliseconds;

    private static string MetricsScopeWire(SessionMetricsScope scope)
        => scope == SessionMetricsScope.LastTurn ? "last-turn" : "session";

    private static void WriteModelSelection(AltaCommandContext context, string type, AltaModelSelection selection, string? sessionId, string? promptId = null)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            sessionId,
            selection.ProviderKey,
            selection.ModelId,
            reasoningEffort = selection.ReasoningEffort is null ? null : AltaModelRef.ToWireName(selection.ReasoningEffort.Value),
            selection.ModelRef,
            promptId = NormalizeOptionalText(promptId) ?? AgentPromptCatalog.DefaultPromptName,
            agentPromptId = NormalizeOptionalText(promptId) ?? AgentPromptCatalog.DefaultPromptName,
        });
    }

    private static object ToModelSelectionPayload(AltaModelSelection selection, string? promptId = null)
        => new
        {
            selection.ProviderKey,
            selection.ModelId,
            reasoningEffort = selection.ReasoningEffort is null ? null : AltaModelRef.ToWireName(selection.ReasoningEffort.Value),
            selection.ModelRef,
            promptId = NormalizeOptionalText(promptId) ?? AgentPromptCatalog.DefaultPromptName,
            agentPromptId = NormalizeOptionalText(promptId) ?? AgentPromptCatalog.DefaultPromptName,
        };

    private static void WriteAgentEvent(AltaCommandContext context, SessionViewDescriptor session, AgentEvent agentEvent, long sequenceNumber, IReadOnlySet<string>? fields = null, bool noToolOutput = false)
    {
        var mapped = MapAgentEvent(agentEvent);
        // The output kept for its images (--tool-images) goes without its text.
        if (noToolOutput && mapped.Role == "tool") mapped = mapped with { Text = null };
        if (fields is { Count: > 0 })
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, CreateAgentEventFieldsRecord(context, session, agentEvent, sequenceNumber, mapped, fields));
            return;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.session.event",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = session.SessionId,
            sequenceNumber,
            timestamp = agentEvent.Timestamp,
            kind = mapped.Kind,
            role = mapped.Role,
            source = new
            {
                // Compatibility: event-source kind is a live-tool wire value from before provider terminology.
                kind = "backend",
                ProviderId = agentEvent.ProviderId.Value,
                runId = agentEvent.RunId?.Value,
            },
            content = string.IsNullOrEmpty(mapped.Text) ? [] : new[] { new { type = "text", text = mapped.Text } },
            metadata = mapped.Metadata,
        });
    }

    private static Dictionary<string, object?> CreateAgentEventFieldsRecord(
        AltaCommandContext context,
        SessionViewDescriptor session,
        AgentEvent agentEvent,
        long sequenceNumber,
        MappedEvent mapped,
        IReadOnlySet<string> fields)
    {
        var record = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.session.event",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
        };

        if (ContainsField(fields, "sessionId"))
        {
            record["sessionId"] = session.SessionId;
        }

        if (ContainsField(fields, "sequenceNumber") || ContainsField(fields, "sequence"))
        {
            record["sequenceNumber"] = sequenceNumber;
        }

        if (ContainsField(fields, "timestamp"))
        {
            record["timestamp"] = agentEvent.Timestamp;
        }

        if (ContainsField(fields, "kind"))
        {
            record["kind"] = mapped.Kind;
        }

        if (ContainsField(fields, "role"))
        {
            record["role"] = mapped.Role;
        }

        if (ContainsField(fields, "source"))
        {
            record["source"] = new
            {
                // Compatibility: event-source kind is a live-tool wire value from before provider terminology.
                kind = "backend",
                ProviderId = agentEvent.ProviderId.Value,
                runId = agentEvent.RunId?.Value,
            };
        }

        if (ContainsField(fields, "content"))
        {
            record["content"] = string.IsNullOrEmpty(mapped.Text) ? [] : new[] { new { type = "text", text = mapped.Text } };
        }

        if (ContainsField(fields, "text"))
        {
            record["text"] = mapped.Text;
        }

        if (ContainsField(fields, "metadata"))
        {
            record["metadata"] = mapped.Metadata;
        }

        return record;
    }

    private static bool ContainsField(IReadOnlySet<string> fields, string field)
        => fields.Contains(field);

    // A user message names its files in its text, with their paths, and its metadata lists them: their titles, their types and
    // the names of their saved copies, an id without a folder that a caller which must not see paths (the phone) can use. A
    // message the host sent says what it is (its provenance) and the session it comes from; the output of a tool lists the
    // images it gave the model the same way, with the call it belongs to.
    private static MappedEvent MapCompletedContent(AgentContentCompletedEvent content)
    {
        var metadata = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (content.Kind is AgentContentKind.User or AgentContentKind.Assistant) metadata["contentId"] = content.ContentId;
        if (content.Kind == AgentContentKind.User)
        {
            var images = PromptImageHistory.ReadImages(content.Details);
            var files = PromptImageHistory.ReadFiles(content.Details);
            if (images.Count + files.Count > 0) metadata["attachments"] = SavedCopies(images.Concat(files));
            if (AgentPromptProvenance.Normalize(content.Provenance) is { } provenance) metadata["provenance"] = provenance;
            if (!string.IsNullOrWhiteSpace(content.SourceSessionId)) metadata["sourceSessionId"] = content.SourceSessionId;
        }
        else if (content.Kind is AgentContentKind.ToolOutput or AgentContentKind.CommandOutput && PromptImageHistory.ReadImages(content.Details) is { Count: > 0 } images)
        {
            metadata["images"] = SavedCopies(images);
            if (!string.IsNullOrWhiteSpace(content.ParentActivityId)) metadata["parentActivityId"] = content.ParentActivityId;
        }

        return new MappedEvent(ContentKindToEventKind(content.Kind), ContentKindToRole(content.Kind), content.Content, metadata.Count == 0 ? null : metadata);
    }

    private static object[] SavedCopies(IEnumerable<PromptImageAttachmentReference> attachments)
        => attachments.Select(static attachment => (object)new { title = attachment.Title, mediaType = attachment.MediaType, id = attachment.Path[(attachment.Path.LastIndexOfAny(['/', '\\']) + 1)..] }).ToArray();

    // A record of a run of a script of Code Mode, which the timeline shows on the call that runs it (callId).
    private static MappedEvent MapWorkflow(AgentWorkflowEvent workflow)
    {
        var metadata = new Dictionary<string, object?>(StringComparer.Ordinal) { ["runId"] = workflow.WorkflowRunId };
        void Add(string name, object? value) { if (value is not null) metadata[name] = value; }
        Add("callId", workflow.CallId);
        Add("title", workflow.Title);
        Add("stepId", workflow.StepId);
        Add("childSessionId", workflow.ChildSessionId);
        Add("providerKey", workflow.ProviderKey);
        Add("modelId", workflow.ModelId);
        Add("status", workflow.Status);
        Add("message", workflow.Message);
        Add("durationMs", workflow.DurationMs);
        Add("calls", workflow.Calls);
        Add("inputTokens", workflow.InputTokens);
        Add("outputTokens", workflow.OutputTokens);
        Add("wakeAt", workflow.WakeAt);
        Add("forUser", workflow.ForUser);
        Add("steps", workflow.Steps?.Select(static step => new { id = step.Id, title = step.Title, after = step.After, each = step.Each }).ToArray());
        var kind = workflow.Kind.ToString();
        // What the script showed the user (present()) is the text of its record.
        var text = workflow.Kind == AgentWorkflowEventKind.Presented ? workflow.Markdown : workflow.Title ?? workflow.Message;
        return new MappedEvent($"workflow.{char.ToLowerInvariant(kind[0])}{kind[1..]}", "workflow", text, metadata);
    }

    private static MappedEvent MapAgentEvent(AgentEvent agentEvent)
        => agentEvent switch
        {
            AgentContentDeltaEvent content => new MappedEvent(ContentKindToEventKind(content.Kind), ContentKindToRole(content.Kind), content.Delta, null),
            AgentContentCompletedEvent content => MapCompletedContent(content),
            AgentActivityEvent activity => new MappedEvent($"activity.{activity.Kind.ToString().ToLowerInvariant()}.{activity.Phase.ToString().ToLowerInvariant()}", "host", activity.Message ?? activity.Name, new { activity.ActivityId, activity.ParentActivityId, subject = ToolSubject(activity) }),
            AgentSessionUpdateEvent update => new MappedEvent($"host.{update.Kind.ToString().ToLowerInvariant()}", "host", update.Message, update.Kind is AgentSessionUpdateKind.Reconnecting or AgentSessionUpdateKind.Warning ? update.Details : null),
            AgentPlanSnapshotEvent plan => new MappedEvent("assistant.plan", "assistant", plan.Snapshot.Explanation, new { plan.Snapshot.ChangeKind, steps = plan.Snapshot.Steps }),
            AgentInteractionEvent interaction => new MappedEvent($"interaction.{interaction.Kind.ToString().ToLowerInvariant()}", "host", interaction.Message, new { interaction.InteractionId }),
            AgentErrorEvent error => new MappedEvent("error", "host", error.Message, error.ExceptionInfo is null ? null : new { failureKind = error.Failure?.Kind.ToString(), exceptionType = error.ExceptionInfo.Type, details = CreateErrorDetails(error), causes = CreateErrorCauses(error) }),
            AgentWorkflowEvent workflow => MapWorkflow(workflow),
            AgentRawEvent raw => new MappedEvent("event.raw", "event", raw.BackendEventType, null),
            AgentPermissionRequest permission => new MappedEvent("host.permissionRequest", "host", permission.Kind, new { permission.InteractionId }),
            AgentUserInputRequest request => new MappedEvent("host.userInputRequest", "host", "User input requested.", new { request.InteractionId }),
            _ => new MappedEvent("event", "event", agentEvent.GetType().Name, null),
        };

    private static string ContentKindToEventKind(AgentContentKind kind)
        => kind switch
        {
            AgentContentKind.User => "user.message",
            AgentContentKind.Assistant => "assistant.message",
            AgentContentKind.Reasoning => "assistant.reasoning",
            AgentContentKind.ReasoningSummary => "assistant.reasoningSummary",
            AgentContentKind.Plan => "assistant.plan",
            AgentContentKind.CommandOutput => "tool.commandOutput",
            AgentContentKind.FileChangeOutput => "tool.fileChangeOutput",
            AgentContentKind.ToolOutput => "tool.output",
            AgentContentKind.Notice => "host.notice",
            _ => "event.content",
        };

    private static string ContentKindToRole(AgentContentKind kind)
        => kind switch
        {
            AgentContentKind.User => "user",
            AgentContentKind.Assistant or AgentContentKind.Reasoning or AgentContentKind.ReasoningSummary or AgentContentKind.Plan => "assistant",
            AgentContentKind.CommandOutput or AgentContentKind.FileChangeOutput or AgentContentKind.ToolOutput => "tool",
            AgentContentKind.Notice => "host",
            _ => "event",
        };

    private static bool IncludesEvent(AgentEvent agentEvent, IReadOnlySet<string> includes, IReadOnlySet<string> kinds, bool noToolOutput, bool toolImages = false)
    {
        var mapped = MapAgentEvent(agentEvent);
        // An output that gave the model images stays with --tool-images, its text left out when it is written.
        if (noToolOutput && mapped.Role == "tool" && !(toolImages && HasToolImages(mapped)))
        {
            return false;
        }

        if (kinds.Count > 0 && !kinds.Contains(mapped.Kind))
        {
            return false;
        }

        if (includes.Count == 0)
        {
            return true;
        }

        return includes.Contains(mapped.Role) ||
               mapped.Kind.Split('.', 2)[0] is { } prefix && includes.Contains(prefix) ||
               (mapped.Role == "host" && includes.Contains("event"));
    }

    private static bool HasToolImages(MappedEvent mapped)
        => mapped.Role == "tool" && mapped.Metadata is Dictionary<string, object?> metadata && metadata.ContainsKey("images");

    private static IReadOnlySet<string> ParseSet(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            set.Add(part);
        }

        return set;
    }

    private static void WritePromptResult(AltaCommandContext context, string type, SessionViewDescriptor session, string? runId, string? queueItemId, bool queued, PromptDispatchKind kind, string prompt, string? withdrawalId = null)
    {
        var parentNotificationExpected = IsAgentCaller(context) && SessionRuntimeService.CanNotifyParent(session)
            && string.Equals(context.Caller.SourceSessionId, session.ParentSessionId, StringComparison.OrdinalIgnoreCase);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            sessionId = session.SessionId,
            runId,
            queueItemId,
            withdrawalId,
            queued,
            detached = runId is null && queueItemId is null && !queued,
            dispatchKind = kind.ToString().ToLowerInvariant(),
            notificationExpected = parentNotificationExpected ? true : (bool?)null,
            shouldPoll = parentNotificationExpected ? false : (bool?)null,
            shouldYield = parentNotificationExpected ? true : (bool?)null,
            activeWaitAllowed = parentNotificationExpected ? false : (bool?)null,
            waitForCompletion = parentNotificationExpected ? false : (bool?)null,
            followUpMode = parentNotificationExpected ? "notification" : null,
            recommendedAction = parentNotificationExpected ? "stop" : null,
            forbiddenWaitActions = parentNotificationExpected ? NotificationFollowUpForbiddenWaitActions : null,
            nextStep = !parentNotificationExpected ? null : context.Caller.ScriptRunId is null ? NotificationFollowUpNextStep : ScriptSendNextStep,
            notification = parentNotificationExpected ? CreatePromptNotificationPayload(session) : null,
            submittedBy = CreateProvenance(context),
            promptPreview = prompt.Length <= 160 ? prompt : prompt[..160],
        });
    }

    internal static void WriteReminderNotificationFailure(AltaCommandContext context, AltaReminderNotificationFailure? failure, bool historical)
    {
        if (failure is null)
        {
            return;
        }

        var action = failure.ChangeKind switch
        {
            AltaReminderChangeKind.Created => "was created",
            AltaReminderChangeKind.ContentUpdated => "had its content updated",
            AltaReminderChangeKind.Deleted => "was deleted",
            AltaReminderChangeKind.Fired => "had its delivery result recorded",
            AltaReminderChangeKind.Failed => "had its runner failure recorded",
            _ => "was changed",
        };
        AltaJsonlWriter.WriteRecord(context.Stderr, new
        {
            type = "alta.warning",
            version = 1,
            correlationId = context.CorrelationId,
            code = "reminder.notificationFailed",
            message = (historical ? "Historical notification failure (latest retained): " : string.Empty)
                + $"Reminder '{failure.ReminderId}' {action}, but notification failed. This does not change the committed outcome or delivery result.",
            historical,
            reminderId = failure.ReminderId,
            sessionId = failure.TargetSessionId,
            changeKind = failure.ChangeKind.ToString(),
            firedCount = failure.FiredCount,
            failureCount = failure.FailureCount,
            messages = failure.Messages,
            messagesTruncated = failure.MessagesTruncated,
        });
    }

    private static void WriteReminder(AltaCommandContext context, string type, AltaReminderDescriptor reminder)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            reminderId = reminder.ReminderId,
            sessionId = reminder.TargetSessionId,
            sourceSessionId = reminder.SourceSessionId,
            state = reminder.State,
            durationSeconds = reminder.Duration.TotalSeconds,
            repeat = reminder.RepeatCount,
            firedCount = reminder.FiredCount,
            createdAt = reminder.CreatedAt,
            dueAt = reminder.DueAt,
            lastFiredAt = reminder.LastFiredAt,
            completedAt = reminder.CompletedAt,
            lastExitCode = reminder.LastExitCode,
            lastError = reminder.LastError,
            contentPreview = reminder.ContentPreview,
            lastTranscriptPreview = reminder.LastTranscriptPreview,
        });
    }

    private static object CreatePromptNotificationPayload(SessionViewDescriptor session)
        => new
        {
            parentSessionId = session.ParentSessionId,
            automaticParentNotification = true,
            expected = true,
            shouldPoll = false,
            shouldYield = true,
            activeWaitAllowed = false,
            waitForCompletion = false,
            followUpMode = "notification",
            recommendedAction = "stop",
            forbiddenWaitActions = NotificationFollowUpForbiddenWaitActions,
            nextStep = NotificationFollowUpNextStep,
            guidance = NotificationFollowUpGuidance,
        };

    private static void WriteSkill(
        AltaCommandContext context,
        string type,
        SkillDescriptor skill,
        bool includeDiagnostics,
        SkillDocument? document = null,
        IReadOnlyList<SkillValidationDiagnostic>? extraDiagnostics = null)
    {
        var diagnostics = includeDiagnostics
            ? (extraDiagnostics is { Count: > 0 }
                ? skill.Diagnostics.Concat(extraDiagnostics)
                : skill.Diagnostics)
                .Select(static diagnostic => new { severity = diagnostic.Severity.ToString().ToLowerInvariant(), diagnostic.Code, diagnostic.Message, diagnostic.FieldName, diagnostic.Path })
                .ToArray()
            : null;
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            name = skill.Name,
            skill.Title,
            skill.Description,
            skillRootPath = skill.SkillRootPath,
            skillFilePath = skill.SkillFilePath,
            sourceKind = skill.SourceKind.ToString().ToLowerInvariant(),
            sourceId = skill.SourceId,
            scope = skill.Scope.ToString().ToLowerInvariant(),
            skill.IsTrusted,
            skill.IsValid,
            skill.IsModelVisible,
            skill.IsShadowed,
            skill.ShadowedBySkillFilePath,
            model = skill.Frontmatter.Model,
            models = skill.Frontmatter.Models.Count > 0 ? skill.Frontmatter.Models : null,
            tier = skill.Frontmatter.Tier,
            effort = skill.Frontmatter.Effort,
            diagnostics,
            body = document?.Body,
        });
    }

    // total and next are written only when a limit cut the names, so the default record stays the list of names.
    private static void WriteSkillRefs(AltaCommandContext context, IReadOnlyList<SkillDescriptor> skills, int? total, string? next)
        => AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.skill.refs",
            skills = skills.Select(static skill => skill.Name).ToArray(),
            total,
            truncated = total is null ? (bool?)null : true,
            next,
        });

    private static void WritePolicy(AltaCommandContext context, string type, AltaCommandPolicy policy)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            policy.Path,
            policy.RequiresInProcessRuntime,
            policy.IsMutating,
            policy.IsDisruptive,
            policy.SupportsCatalogOnlyContext,
        });
    }

    private static void WriteToolPaths(AltaCommandContext context, IReadOnlyList<AltaCommandPolicy> policies)
    {
        var ordered = policies.OrderBy(static policy => policy.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.tool.paths",
            paths = ordered.Select(static policy => policy.Path).ToArray(),
            mutating = ordered.Where(static policy => policy.IsMutating).Select(static policy => policy.Path).ToArray(),
            disruptive = ordered.Where(static policy => policy.IsDisruptive).Select(static policy => policy.Path).ToArray(),
        });
    }

    private static void WriteToolCapabilities(AltaCommandContext context, IReadOnlyList<AltaCommandPolicy> policies)
    {
        var ordered = policies.OrderBy(static policy => policy.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var runtimeCapabilities = GetRuntimeCapabilities(context);
        var providerCapabilities = GetProviderCapabilities(context);
        var pluginCapability = GetPluginCapability(context, policies);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.tool.capabilities",
            paths = ordered.Select(static policy => policy.Path).ToArray(),
            mutating = ordered.Where(static policy => policy.IsMutating).Select(static policy => policy.Path).ToArray(),
            disruptive = ordered.Where(static policy => policy.IsDisruptive).Select(static policy => policy.Path).ToArray(),
            catalogOnly = ordered.Where(static policy => policy.SupportsCatalogOnlyContext).Select(static policy => policy.Path).ToArray(),
            outOfProcess = ordered.Where(static policy => !policy.RequiresInProcessRuntime).Select(static policy => policy.Path).ToArray(),
            runtime = new
            {
                available = runtimeCapabilities.Where(static capability => capability.Available).Select(static capability => capability.Capability).ToArray(),
                unavailable = runtimeCapabilities.Where(static capability => !capability.Available).Select(static capability => capability.Capability).ToArray(),
            },
            providers = new
            {
                registered = providerCapabilities.Where(static capability => capability.Registered).Select(static capability => capability.ProviderKey).ToArray(),
                configured = providerCapabilities.Where(static capability => capability.Configured).Select(static capability => capability.ProviderKey).ToArray(),
                sessionTool = providerCapabilities.Where(static capability => capability.SupportsAltaSessionTool).Select(static capability => capability.ProviderKey).ToArray(),
            },
            // Compatibility: keep the legacy aggregate field for existing live-tool clients.
            backends = new
            {
                registered = providerCapabilities.Where(static capability => capability.Registered).Select(static capability => capability.ProviderKey).ToArray(),
                configured = providerCapabilities.Where(static capability => capability.Configured).Select(static capability => capability.ProviderKey).ToArray(),
                sessionTool = providerCapabilities.Where(static capability => capability.SupportsAltaSessionTool).Select(static capability => capability.ProviderKey).ToArray(),
            },
            plugins = pluginCapability,
        });
    }

    private static void WriteModelItem(AltaCommandContext context, string providerKey, AgentModelInfo model, AgentReasoningEffort? requestedReasoning = null)
    {
        var reasoning = requestedReasoning ?? model.DefaultReasoningEffort;
        var reasoningStatus = GetReasoningStatus(model, requestedReasoning, reasoning);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.model.item",
            version = 1,
            correlationId = context.CorrelationId,
            providerKey,
            modelId = model.Id,
            model.DisplayName,
            model.Description,
            model.Provider,
            defaultReasoningEffort = model.DefaultReasoningEffort is null ? null : AltaModelRef.ToWireName(model.DefaultReasoningEffort.Value),
            supportedReasoningEfforts = model.SupportedReasoningEfforts?.Select(AltaModelRef.ToWireName).ToArray(),
            requestedReasoningEffort = requestedReasoning is null ? null : AltaModelRef.ToWireName(requestedReasoning.Value),
            effectiveReasoningEffort = reasoning is null ? null : AltaModelRef.ToWireName(reasoning.Value),
            reasoningStatus,
            modelRef = AltaModelRef.Format(providerKey, model.Id, reasoning),
            capabilities = PublicModelCapabilities(model.Capabilities),
            imageInput = AgentImageInputCapability.Read(model),
        });
    }

    private static IReadOnlyDictionary<string, object?>? PublicModelCapabilities(IReadOnlyDictionary<string, object?>? capabilities)
    {
        if (capabilities is null || capabilities.Count == 0)
        {
            return capabilities;
        }

        Dictionary<string, object?>? filtered = null;
        foreach (var pair in capabilities)
        {
            var internalPersistent = pair.Key is "persistentInstructions" or "persistentBudgetInstructions" or "persistentDeadlineTemplate"
                or "persistentBudgetSeconds" or "persistentRefreshSeconds";
            if (internalPersistent)
            {
                if (filtered is null)
                {
                    filtered = new Dictionary<string, object?>(capabilities.Count, StringComparer.Ordinal);
                    foreach (var previous in capabilities)
                    {
                        if (string.Equals(previous.Key, pair.Key, StringComparison.Ordinal))
                        {
                            break;
                        }

                        filtered[previous.Key] = previous.Value;
                    }
                }

                continue;
            }

            if (filtered is not null)
            {
                filtered[pair.Key] = pair.Value;
            }
        }

        return filtered ?? capabilities;
    }

    private static void WriteModelRefs(AltaCommandContext context, IReadOnlyList<string> modelRefs)
        => AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.model.refs",
            modelRefs,
        });

    private static void WriteProviderKeys(AltaCommandContext context, IReadOnlyList<ModelProviderId> ProviderIds)
        => AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.provider.keys",
            providerKeys = ProviderIds.Select(static ProviderId => ProviderId.Value).ToArray(),
        });

    private static string CreateModelRef(string providerKey, AgentModelInfo model, AgentReasoningEffort? requestedReasoning)
    {
        var reasoning = requestedReasoning ?? model.DefaultReasoningEffort;
        return AltaModelRef.Format(providerKey, model.Id, reasoning);
    }

    private static bool ModelMatchesFilters(string providerKey, AgentModelInfo model, ModelListOptions options)
    {
        if (options.ReasoningEffort is { } reasoning && !ModelSupportsReasoning(model, reasoning))
        {
            return false;
        }

        if (options.SupportsTools && !ModelSupportsTools(model))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(options.Contains))
        {
            var effectiveReasoning = options.ReasoningEffort ?? model.DefaultReasoningEffort;
            var modelRef = AltaModelRef.Format(providerKey, model.Id, effectiveReasoning);
            var needle = options.Contains.Trim();
            return ContainsOrdinalIgnoreCase(model.Id, needle) ||
                   ContainsOrdinalIgnoreCase(model.DisplayName, needle) ||
                   ContainsOrdinalIgnoreCase(modelRef, needle);
        }

        return true;
    }

    private static bool ModelSupportsReasoning(AgentModelInfo model, AgentReasoningEffort reasoning)
    {
        if (reasoning == AgentReasoningEffort.None)
        {
            return true;
        }

        return model.SupportedReasoningEfforts is { Count: > 0 }
            ? model.SupportedReasoningEfforts.Contains(reasoning)
            : reasoning != AgentReasoningEffort.Persistent && ModelCapabilityBool(model, "supportsReasoning") != false;
    }

    private static bool ModelSupportsTools(AgentModelInfo model)
        => ModelCapabilityBool(model, "supportsToolCall") == true || ModelCapabilityBool(model, "supportsTools") == true;

    private static bool? ModelCapabilityBool(AgentModelInfo model, string key)
    {
        if (model.Capabilities is null || !model.Capabilities.TryGetValue(key, out var value))
        {
            return null;
        }

        return value switch
        {
            bool boolValue => boolValue,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            string text when bool.TryParse(text, out var parsed) => parsed,
            _ => null,
        };
    }

    private static string GetReasoningStatus(AgentModelInfo model, AgentReasoningEffort? requestedReasoning, AgentReasoningEffort? effectiveReasoning)
    {
        if (requestedReasoning is { } requested)
        {
            return ModelSupportsReasoning(model, requested) ? "applied" : "unsupported";
        }

        return effectiveReasoning is null ? "none" : "defaulted";
    }

    private static bool ContainsOrdinalIgnoreCase(string? value, string text)
        => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;

    private static void WriteSummary(AltaCommandContext context, string type, int count, bool truncated)
    {
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            count,
            truncated,
        });
    }

    private static int UsageError(AltaCommandContext context, string code, string message, string commandPath)
    {
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, AltaExitCodes.Usage, message, commandPath, $"Use `{commandPath} --help` for usage.");
        return AltaExitCodes.Usage;
    }

    private static int NotFound(AltaCommandContext context, string code, string message)
    {
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, AltaExitCodes.NotFound, message);
        return AltaExitCodes.NotFound;
    }

    private static int PermissionDenied(AltaCommandContext context, string code, string message)
    {
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, AltaExitCodes.PolicyDenied, message);
        return AltaExitCodes.PolicyDenied;
    }

    // In a host where a session takes the permission mode of its creator, a session does not hand a prompt to a
    // session that asks less than it does: what the user would have reviewed here would run there without a review.
    private static int PromptDenied(AltaCommandContext context)
        => PermissionDenied(context, "session.promptDenied",
            "The user reviews what this session does, and less of what the target session does: this session cannot hand it a prompt. Do the work here, or in a session you create.");

    // Whether the user reviews the commands of the caller, which then does nothing that runs a command nobody
    // reviewed: a background job, what is typed in a terminal, the command of an automation, a plugin that is built.
    // The session that calls is the one that acts; a command that names another session counts for a caller that is none.
    private static bool ReviewsCommands(AltaCommandContext context, string? targetSessionId = null)
        => context.Services.Get<AltaCommandReviewPolicy>() is { } policy
            && !policy.Accepts(NormalizeOptionalText(context.Caller.SourceSessionId) ?? NormalizeOptionalText(targetSessionId));

    // Whether the calling session, or the one a command is for, does without the shell: it then does nothing that
    // starts a program of its choice either, the same things as a session whose commands are reviewed. The user, with
    // no calling session and naming none, runs commands as before.
    internal static async Task<bool> ShellTurnedOffAsync(AltaCommandContext context, string? targetSessionId = null)
    {
        foreach (var sessionId in new[] { NormalizeOptionalText(context.Caller.SourceSessionId), NormalizeOptionalText(targetSessionId) }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (sessionId is not null
                && (await DisabledToolsOfAsync(context, sessionId).ConfigureAwait(false)).Contains(PromptToolConditions.ShellCommand))
                return true;
        }

        return false;
    }

    // The built-in tools a session does without, as the host says them; none where it says nothing.
    private static async Task<IReadOnlySet<string>> DisabledToolsOfAsync(AltaCommandContext context, string sessionId)
        => context.Services.Get<AltaDisabledTools>() is { } tools ? await tools.Of(sessionId, context.CancellationToken).ConfigureAwait(false)
            : context.Services.Get<SessionRuntimeService>() is { } runtime ? await runtime.GetDisabledToolsAsync(sessionId, context.CancellationToken).ConfigureAwait(false)
            : new HashSet<string>();

    internal static string ShellTurnedOffMessage(string what)
        => $"`shell_command` is turned off for this session (in the settings of the user, of its space or of its agent prompt): it cannot {what}. " +
           "Use the other tools of the session, or ask the user to run the command.";

    // Refuses, for a session that does without some built-in tools, what would hand one of them to a session: to
    // itself under another agent prompt, to a session it creates or forks, to a session it hands a prompt to, which
    // would use them for it. `target` says what that session would do without, `what` names it: a session it creates
    // or forks takes the tools the command line of a run turns off, so only its settings can widen them. Null when
    // allowed; the user, with no calling session, decides the tools.
    private static async Task<int?> RefuseWiderToolsAsync(AltaCommandContext context, Func<SessionRuntimeService, Task<IReadOnlySet<string>>> target, string what, string? hint = null)
    {
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not { } callerId
            || context.Services.Get<SessionRuntimeService>() is not { } runtime)
        {
            return null;
        }

        var own = await DisabledToolsOfAsync(context, callerId).ConfigureAwait(false);
        if (own.Count == 0) return null;
        var theirs = await target(runtime).ConfigureAwait(false);
        var wider = own.Where(tool => !theirs.Contains(tool)).Order(StringComparer.Ordinal).ToArray();
        return wider.Length == 0
            ? null
            : PermissionDenied(context, "session.widerTools",
                $"This session does without {string.Join(", ", wider.Select(static tool => $"`{tool}`"))} (in the settings of the user, of its space or of its agent prompt, or on the command line of its run), " +
                $"and {what} would have {(wider.Length == 1 ? "it" : "them")}: a session does not give a tool it does without. {hint ?? "Do the work here, or ask the user."}");
    }

    private static bool IsCaller(AltaCommandContext context, string sessionId)
        => string.Equals(NormalizeOptionalText(context.Caller.SourceSessionId), sessionId, StringComparison.OrdinalIgnoreCase);

    // Refuses, for a session that does without some built-in tools, what changes the settings its tools come from (agent
    // prompts, spaces, automations that start sessions): it could give itself, or the sessions started from them, what
    // it does without. Null when allowed; the user, with no calling session, changes them.
    private static async Task<int?> RefuseSettingsChangeAsync(AltaCommandContext context, string what)
    {
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not { } callerId
            || await DisabledToolsOfAsync(context, callerId).ConfigureAwait(false) is not { Count: > 0 } own)
        {
            return null;
        }

        return PermissionDenied(context, "settings.toolsDisabled",
            $"This session does without {string.Join(", ", own.Order(StringComparer.Ordinal).Select(static tool => $"`{tool}`"))} (in the settings of the user, of its space or of its agent prompt): " +
            $"it cannot {what}, which could give those tools back. Ask the user to do it from the CodeAlta window.");
    }

    // Why the caller may not start a program of its choice, or null when it may: what the commands of plugins refuse with.
    // A program a plugin starts runs here, outside the sandbox of a sandboxed caller.
    internal static async ValueTask<string?> CommandRefusalAsync(AltaCommandContext context, string what)
        => ReviewsCommands(context) ? $"The user reviews the commands of this session: it cannot {what}."
            : await ShellTurnedOffAsync(context).ConfigureAwait(false) ? ShellTurnedOffMessage(what)
            : await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is { } sandbox ? AltaSandboxGate.Refusal(sandbox, what)
            : null;

    private static int ShellTurnedOffDenied(AltaCommandContext context, string code, string what)
        => PermissionDenied(context, code, ShellTurnedOffMessage(what));

    private static int Unsupported(AltaCommandContext context, string code, string message)
    {
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, AltaExitCodes.Unsupported, message);
        return AltaExitCodes.Unsupported;
    }

    private static AltaActorProvenance CreateProvenance(AltaCommandContext context)
        => new()
        {
            Kind = context.Caller.Kind,
            SourceSessionId = context.Caller.SourceSessionId,
            SourceProjectId = context.Caller.SourceProjectId,
            SourceAgentId = context.Caller.SourceAgentId,
            PluginRuntimeKey = context.Caller.PluginRuntimeKey,
            PromptProvenance = AgentPromptProvenance.Normalize(context.Caller.PromptProvenance),
            OnBehalfOfUser = context.Caller.OnBehalfOfUser,
            CorrelationId = context.CorrelationId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string SessionKindWire(SessionViewKind kind)
        => kind switch
        {
            SessionViewKind.GlobalSession => "global_session",
            SessionViewKind.ProjectSession => "project_session",
            SessionViewKind.InternalSession => "internal_session",
            _ => kind.ToString().ToLowerInvariant(),
        };

    private static string SessionStatusWire(SessionViewStatus status)
        => status.ToString().ToLowerInvariant();

    private sealed class AltaModelSelectionOptions
    {
        public string? ModelRef { get; set; }

        public string? SameModelAsSessionId { get; set; }

        public string? ProviderKey { get; set; }

        public string? ModelId { get; set; }

        public AgentReasoningEffort? ReasoningEffort { get; set; }

        public string? PromptId { get; set; }

        public ModelTier? Tier { get; set; }
    }

    private sealed class SessionCreateOptions
    {
        public AltaModelSelectionOptions Model { get; } = new();

        public bool Worktree { get; set; }

        public bool NoWorktree { get; set; }

        public string? WorktreeBase { get; set; }

        public string? WorktreePath { get; set; }

        public string? Project { get; set; }

        public bool Global { get; set; }

        public string? SessionKind { get; set; }

        public string? Title { get; set; }

        public string? ParentSessionId { get; set; }

        public bool NoParent { get; set; }

        public string? Space { get; set; }

        public string? PermissionMode { get; set; }

        public string? Sandbox { get; set; }

        public bool NoSubSessions { get; set; }

        public List<string> Labels { get; } = [];

        public string? Machine { get; set; }

        public string? Message { get; set; }

        public bool UseStdin { get; set; }
    }

    private sealed class SessionForkOptions
    {
        public string? SessionId { get; set; }

        public string? Before { get; set; }

        public string? After { get; set; }

        public string? Title { get; set; }

        public string? ParentSessionId { get; set; }

        public bool AsChild { get; set; }

        public string? Message { get; set; }

        public bool UseStdin { get; set; }

        public bool NoWait { get; set; }

        public bool Worktree { get; set; }

        public bool NoWorktree { get; set; }

        public string? WorktreeBase { get; set; }
    }

    private sealed class SessionEventsOptions
    {
        public string? Include { get; set; }

        public string? Kind { get; set; }

        public string? Fields { get; set; }

        public bool NoToolOutput { get; set; }

        public bool ToolImages { get; set; }
    }

    private sealed class ModelListOptions
    {
        public string? Provider { get; set; }

        public string? Contains { get; set; }

        public AgentReasoningEffort? ReasoningEffort { get; set; }

        public bool SupportsTools { get; set; }

        public bool Detailed { get; set; }

        // Whether the providers are asked for their models again before they are listed.
        public bool Refresh { get; init; }
    }

    private enum SessionMetricsScope
    {
        LastTurn,
        Session,
    }

    private sealed record ProviderCapability(
        string ProviderKey,
        string ProviderId,
        bool Registered,
        bool Configured,
        bool SupportsAltaSessionTool);

    private sealed record PluginCapability(
        bool Available,
        int PluginCount,
        int PluginCommandCount);

    private sealed record SessionMetrics(
        SessionMetricsScope Scope,
        int EventCount,
        int RunCount,
        DateTimeOffset? StartedAt,
        DateTimeOffset? CompletedAt,
        TimeSpan? Duration,
        DateTimeOffset? FinalAssistantAt,
        int UserMessageCount,
        int AssistantMessageCount,
        int ToolCallCount,
        int FinalAnswerCharacters,
        int FinalAnswerWords,
        long FinalAnswerEstimatedTokens,
        AgentSessionUsage? FinalUsage,
        SessionUsageTotals ProviderOperations,
         string Status,
         FinalErrorPayload? FinalError,
        object ModelSelection);

    private sealed record SessionResult(
        SessionMetricsScope Scope,
        SessionOutcomeStatus Status,
        string? FinalAnswer,
        DateTimeOffset? FinalAssistantAt,
        FinalErrorPayload? FinalError,
        SessionMetrics Metrics);

    private sealed record SessionReportItem(
        int Index,
        string SessionId,
        AltaSessionInfo? Info,
        SessionResult? Result,
        string Diagnostics)
    {
        public static SessionReportItem Success(int index, string sessionId, AltaSessionInfo info, SessionResult result, string diagnostics)
            => new(index, sessionId, info, result, diagnostics);

        public static SessionReportItem NotFound(int index, string sessionId)
            => new(index, sessionId, null, null, string.Empty);
    }

    private sealed record FinalErrorPayload(
        string kind,
        string message,
        DateTimeOffset timestamp,
        string? runId,
        string? exceptionType,
        string? failureKind,
        IReadOnlyDictionary<string, string>? details,
        IReadOnlyList<string>? causes);

    private sealed class PromptOptions
    {
        public string? Message { get; set; }

        public bool UseStdin { get; set; }

        public string? PromptId { get; set; }

        public bool QueueIfBusy { get; set; }

        public string? Model { get; set; }

        public AgentReasoningEffort? Reasoning { get; set; }

        public string? PermissionMode { get; set; }

        // The sandbox the session runs in from this prompt on; saved before the prompt is given.
        public string? Sandbox { get; set; }

        // Whether the prompt chooses a model, an effort or a permission mode for the session.
        public bool HasSelection => Model is not null || Reasoning is not null || PermissionMode is not null;

        public string? MessageKind { get; set; }

        public bool ReplyRequested { get; set; }

        /// <summary>A JSON file of attachments sent with the prompt.</summary>
        public string? AttachmentsPath { get; set; }

        /// <summary>Whether a send returns once the prompt is handed over, as an agent's does, not when its turn ends.</summary>
        public bool NoWait { get; set; }
    }

    private sealed class ReminderCreateOptions
    {
        public string? Duration { get; set; }

        public string? Content { get; set; }

        public bool UseStdin { get; set; }

        public string? SessionId { get; set; }

        public string? Repeat { get; set; }
    }

    private sealed class PromptManagementOptions
    {
        public string? Scope { get; set; } = "all";

        public string? Project { get; set; }

        public bool System { get; set; }

        public bool Verbose { get; set; }

        public string? Content { get; set; }

        public bool UseStdin { get; set; }

        public string? Name { get; set; }

        public string? Description { get; set; }

        public string? SystemPromptId { get; set; }
    }

    private sealed record PromptMetadata(string? Name, string? Description)
    {
        public static PromptMetadata Empty { get; } = new(null, null);
    }

    private sealed record MappedEvent(string Kind, string Role, string? Text, object? Metadata);

    private sealed record ModelResolutionResult(int ExitCode, AltaModelSelection? Selection)
    {
        // The tier the selection comes from, when it comes from one.
        public ModelTier? Tier { get; init; }

        public static ModelResolutionResult Success(AltaModelSelection selection) => new(AltaExitCodes.Success, selection);

        public static ModelResolutionResult Fail(int exitCode) => new(exitCode, null);
    }

    private sealed record SessionResultBuildResult(int ExitCode, AltaSessionInfo? Info, SessionResult? Result)
    {
        public static SessionResultBuildResult Success(AltaSessionInfo info, SessionResult result) => new(AltaExitCodes.Success, info, result);

        public static SessionResultBuildResult Fail(int exitCode) => new(exitCode, null, null);
    }

    private sealed record SessionInfoResolutionResult(int ExitCode, AltaSessionInfo? Info, IReadOnlyList<AltaSessionInfo> Infos)
    {
        public static SessionInfoResolutionResult Success(AltaSessionInfo info, IReadOnlyList<AltaSessionInfo> infos) => new(AltaExitCodes.Success, info, infos);

        public static SessionInfoResolutionResult Fail(int exitCode) => new(exitCode, null, []);
    }


    private sealed record SessionModelSelectionResult(int ExitCode, bool Found, AltaModelSelection? Selection)
    {
        public static SessionModelSelectionResult Success(AltaModelSelection selection) => new(AltaExitCodes.Success, Found: true, selection);

        public static SessionModelSelectionResult NotFound() => new(AltaExitCodes.Success, Found: false, null);

        public static SessionModelSelectionResult Fail(int exitCode) => new(exitCode, Found: false, null);
    }

    private sealed record SkillQueryResult(int ExitCode, SkillCatalogQuery? Query)
    {
        public static SkillQueryResult Success(SkillCatalogQuery query) => new(AltaExitCodes.Success, query);

        public static SkillQueryResult Fail(int exitCode) => new(exitCode, null);
    }

    private sealed record PromptQueryResult(int ExitCode, AgentPromptCatalogQuery? Query)
    {
        public static PromptQueryResult Success(AgentPromptCatalogQuery query) => new(AltaExitCodes.Success, query);

        public static PromptQueryResult Fail(int exitCode) => new(exitCode, null);
    }

    private sealed record PromptProjectRootResult(int ExitCode, string? ProjectRoot)
    {
        public static PromptProjectRootResult Success(string? projectRoot) => new(AltaExitCodes.Success, projectRoot);

        public static PromptProjectRootResult Fail(int exitCode) => new(exitCode, null);
    }

    private sealed record PromptReadResult(int ExitCode, string? Prompt)
    {
        public static PromptReadResult Success(string prompt) => new(AltaExitCodes.Success, prompt);

        public static PromptReadResult Fail(int exitCode) => new(exitCode, null);
    }

    private sealed record ParentSessionResolutionResult(int ExitCode, string? ParentSessionId)
    {
        public static ParentSessionResolutionResult Success(string? parentSessionId) => new(AltaExitCodes.Success, parentSessionId);

        public static ParentSessionResolutionResult Fail(int exitCode) => new(exitCode, null);
    }

    private enum PromptDispatchKind
    {
        Send,
        Steer,
        Queue,
        Message,
        Request,
    }
}
