using CodeAlta.Agent;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>
/// Captures portable session execution policy from explicit, trusted catalog and preference inputs.
/// Performs no filesystem, provider, or discovery I/O. Callers must authorize renderer requests
/// before supplying descriptors or roots; this policy does not grant access or approve tools.
/// </summary>
public static class SessionExecutionPolicy
{
    /// <summary>Captures draft choices with an explicit project, or an unscoped global directory.</summary>
    /// <exception cref="ArgumentNullException">The roots are null.</exception>
    /// <exception cref="ArgumentException">The directory is empty, or roots lack an explicit project.</exception>
    public static SessionExecutionRequest CapturePreferred(
        ModelProviderId providerId, string workingDirectory, IReadOnlyList<string> projectRoots,
        ProjectDescriptor? project, string? model, AgentReasoningEffort? reasoningEffort, string? agentPromptId, string? sessionKind = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(projectRoots);
        if (project is null && projectRoots.Count != 0)
        {
            throw new ArgumentException("Project roots require an explicit project descriptor.", nameof(project));
        }

        return new SessionExecutionRequest(
            project is null ? SessionViewKind.GlobalSession : SessionViewKind.ProjectSession,
            null, project?.Id, workingDirectory, projectRoots, providerId, providerId.Value, model, reasoningEffort, agentPromptId) { SessionKind = sessionKind };
    }

    /// <summary>
    /// Captures an existing session using its own resolved project, never a selected-tab fallback.
    /// A missing project retains the stored working directory without project overlays.
    /// </summary>
    /// <exception cref="ArgumentNullException">The session is null.</exception>
    /// <exception cref="ArgumentException">The global root or fallback provider key is empty, or the resolved project does not match the session reference.</exception>
    public static SessionExecutionRequest CaptureSession(
        SessionViewDescriptor session, ProjectDescriptor? resolvedProject, string globalRoot,
        ModelProviderId providerOverride, string? model, AgentReasoningEffort? reasoningEffort, string? agentPromptOverride)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(globalRoot);
        if (resolvedProject is not null && !string.Equals(session.ProjectRef, resolvedProject.Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The resolved project must match the session's project reference.", nameof(resolvedProject));
        }

        var isGlobal = session.Kind == SessionViewKind.GlobalSession;
        var providerKey = providerOverride.IsEmpty ? session.ResolvedProviderKey : providerOverride.Value;
        var workingDirectory = session.Kind switch
        {
            SessionViewKind.GlobalSession => globalRoot,
            SessionViewKind.ProjectSession when resolvedProject is not null => resolvedProject.ProjectPath,
            _ => session.WorkingDirectory,
        };
        return new SessionExecutionRequest(
            session.Kind, session.SessionId, isGlobal ? null : session.ProjectRef, workingDirectory,
            !isGlobal && resolvedProject is not null ? [resolvedProject.ProjectPath] : [],
            new ModelProviderId(providerKey), providerKey, model, reasoningEffort, agentPromptOverride ?? session.AgentPromptId) { SessionKind = session.SessionKind };
    }

    /// <summary>Assembles options from captured policy and host-specific tools and interaction adapters.</summary>
    /// <exception cref="ArgumentNullException">The request or permission handler is null.</exception>
    public static SessionExecutionOptions BuildOptions(
        SessionExecutionRequest request, IReadOnlyList<AgentToolDefinition>? tools,
        AgentPermissionRequestHandler onPermissionRequest, AgentUserInputRequestHandler? onUserInputRequest)
        => BuildOptions(request, tools, onPermissionRequest, onUserInputRequest, permissionMode: null);

    /// <summary>Assembles options from captured policy and host-specific tools and interaction adapters, for a session created in a permission mode.</summary>
    /// <param name="request">The captured policy.</param>
    /// <param name="tools">The tools of the session.</param>
    /// <param name="onPermissionRequest">The permission request handler.</param>
    /// <param name="onUserInputRequest">The user-input request handler.</param>
    /// <param name="permissionMode">The mode a new session is created with (<see cref="SessionExecutionOptions.PermissionMode"/>); null for none.</param>
    /// <exception cref="ArgumentNullException">The request or permission handler is null.</exception>
    public static SessionExecutionOptions BuildOptions(
        SessionExecutionRequest request, IReadOnlyList<AgentToolDefinition>? tools,
        AgentPermissionRequestHandler onPermissionRequest, AgentUserInputRequestHandler? onUserInputRequest, string? permissionMode)
        => BuildOptions(request, tools, onPermissionRequest, onUserInputRequest, permissionMode, sessionOptions: null);

    /// <summary>Assembles options from captured policy and host-specific tools and interaction adapters, for a session created in a permission mode and with options.</summary>
    /// <param name="request">The captured policy.</param>
    /// <param name="tools">The tools of the session.</param>
    /// <param name="onPermissionRequest">The permission request handler.</param>
    /// <param name="onUserInputRequest">The user-input request handler.</param>
    /// <param name="permissionMode">The mode a new session is created with (<see cref="SessionExecutionOptions.PermissionMode"/>); null for none.</param>
    /// <param name="sessionOptions">The options a new session is created with (<see cref="SessionExecutionOptions.SessionOptions"/>); null for the defaults.</param>
    /// <exception cref="ArgumentNullException">The request or permission handler is null.</exception>
    public static SessionExecutionOptions BuildOptions(
        SessionExecutionRequest request, IReadOnlyList<AgentToolDefinition>? tools,
        AgentPermissionRequestHandler onPermissionRequest, AgentUserInputRequestHandler? onUserInputRequest, string? permissionMode, AgentSessionOptions? sessionOptions)
        => BuildOptions(request, tools, onPermissionRequest, onUserInputRequest, permissionMode, sessionOptions, memoryMode: null);

    /// <summary>Assembles options from captured policy and host-specific tools and interaction adapters, for a session created with permission mode, options, and memory mode.</summary>
    /// <param name="request">The captured policy.</param>
    /// <param name="tools">The tools of the session.</param>
    /// <param name="onPermissionRequest">The permission request handler.</param>
    /// <param name="onUserInputRequest">The user-input request handler.</param>
    /// <param name="permissionMode">The mode a new session is created with (<see cref="SessionExecutionOptions.PermissionMode"/>); null for none.</param>
    /// <param name="sessionOptions">The options a new session is created with (<see cref="SessionExecutionOptions.SessionOptions"/>); null for the defaults.</param>
    /// <param name="memoryMode">The memory mode a new session is created with (<see cref="SessionExecutionOptions.MemoryMode"/>); null for default.</param>
    /// <exception cref="ArgumentNullException">The request or permission handler is null.</exception>
    public static SessionExecutionOptions BuildOptions(
        SessionExecutionRequest request, IReadOnlyList<AgentToolDefinition>? tools,
        AgentPermissionRequestHandler onPermissionRequest, AgentUserInputRequestHandler? onUserInputRequest, string? permissionMode, AgentSessionOptions? sessionOptions, string? memoryMode)
        => BuildOptions(request, tools, onPermissionRequest, onUserInputRequest, permissionMode, sessionOptions, memoryMode, workspaceDirectory: null);

    /// <summary>Assembles options from captured policy and host-specific tools and interaction adapters, including an active workspace directory (such as a git worktree).</summary>
    /// <param name="request">The captured policy.</param>
    /// <param name="tools">The tools of the session.</param>
    /// <param name="onPermissionRequest">The permission request handler.</param>
    /// <param name="onUserInputRequest">The user-input request handler.</param>
    /// <param name="permissionMode">The mode a new session is created with (<see cref="SessionExecutionOptions.PermissionMode"/>); null for none.</param>
    /// <param name="sessionOptions">The options a new session is created with (<see cref="SessionExecutionOptions.SessionOptions"/>); null for the defaults.</param>
    /// <param name="memoryMode">The memory mode a new session is created with (<see cref="SessionExecutionOptions.MemoryMode"/>); null for default.</param>
    /// <param name="workspaceDirectory">The active execution workspace directory (such as an existing git worktree), or <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">The request or permission handler is null.</exception>
    public static SessionExecutionOptions BuildOptions(
        SessionExecutionRequest request, IReadOnlyList<AgentToolDefinition>? tools,
        AgentPermissionRequestHandler onPermissionRequest, AgentUserInputRequestHandler? onUserInputRequest, string? permissionMode, AgentSessionOptions? sessionOptions, string? memoryMode,
        string? workspaceDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onPermissionRequest);
        var isGlobal = request.Kind == SessionViewKind.GlobalSession;
        return new SessionExecutionOptions
        {
            SessionOptions = sessionOptions,
            ProviderId = request.ProviderId,
            ProviderKey = request.ProviderKey,
            WorkingDirectory = request.WorkingDirectory,
            WorkspaceDirectory = isGlobal ? null : (string.IsNullOrWhiteSpace(workspaceDirectory) ? null : workspaceDirectory),
            IsGlobalSession = isGlobal,
            ProjectRoots = request.ProjectRoots,
            Model = request.Model,
            ReasoningEffort = request.ReasoningEffort,
            PermissionMode = permissionMode,
            MemoryMode = memoryMode,
            AgentPromptId = request.AgentPromptId,
            SessionKind = request.SessionKind,
            Tools = tools is null ? null : Array.AsReadOnly(tools.ToArray()),
            OnPermissionRequest = onPermissionRequest,
            OnUserInputRequest = onUserInputRequest,
        };
    }
}
