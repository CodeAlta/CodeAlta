using CodeAlta.Catalog.Scenes;

namespace CodeAlta.LiveTool;

/// <summary>Snapshot of the effective scene and appearance state for a session/space/project context.</summary>
public sealed record AltaSceneCurrentSnapshot(
    string? SessionId,
    string? SpaceId,
    string? ProjectId,
    string? SceneRef,
    string? SceneName,
    string SceneSource,
    string? UnresolvedSceneRef,
    string? UnresolvedReason,
    bool MatchSceneTheme,
    string Theme,
    bool Darker,
    string ColorScheme,
    string Motion,
    bool CustomOpacity,
    int TimelineOpacity,
    int PromptOpacity,
    string StateSource,
    string? ViewLabel);

/// <summary>Outcome of a mutating <see cref="IAltaScenes"/> operation.</summary>
public sealed record AltaSceneOperationResult(
    bool Succeeded,
    string? ErrorCode = null,
    string? Message = null,
    SceneCatalogEntry? Entry = null,
    string? Detail = null,
    int? ExitCode = null);

/// <summary>Outcome of exporting a scene to a shareable CodeAlta skill.</summary>
public sealed record AltaSceneExportResult(
    bool Succeeded,
    string? ErrorCode = null,
    string? Message = null,
    string? SkillName = null,
    string? SkillFolder = null,
    string? SceneFolder = null,
    string? SkillSceneRef = null,
    bool CreatedSkillDoc = false);

/// <summary>
/// Host surface for <c>alta scene</c> live commands. Registered only by CodeAlta Desktop; absent in TUI, CLI, and Node.
/// </summary>
public interface IAltaScenes
{
    /// <summary>Lists scenes visible for the requested space and project.</summary>
    Task<SceneCatalogListing> ListAsync(string? spaceId, string? projectId, CancellationToken cancellationToken = default);

    /// <summary>Resolves a qualified or unqualified scene reference in the requested context.</summary>
    Task<SceneCatalogEntry?> ResolveAsync(string reference, string? spaceId, string? projectId, CancellationToken cancellationToken = default);

    /// <summary>Computes the effective resolved scene and appearance for the given context.</summary>
    Task<AltaSceneCurrentSnapshot> GetCurrentAsync(string? sessionId, string? spaceId, string? projectId, CancellationToken cancellationToken = default);

    /// <summary>Creates a new editable scene folder (optionally cloned from <paramref name="fromRef"/>).</summary>
    Task<AltaSceneOperationResult> CreateAsync(
        SceneScope scope,
        string id,
        SceneDescriptor? descriptor,
        string? fromRef,
        string? spaceId,
        string? projectId,
        CancellationToken cancellationToken = default);

    /// <summary>Updates <c>scene.json</c> for an editable scene.</summary>
    Task<AltaSceneOperationResult> UpdateAsync(
        string reference,
        SceneDescriptor descriptor,
        string? spaceId,
        string? projectId,
        CancellationToken cancellationToken = default);

    /// <summary>Ingests a validated asset into an editable scene folder.</summary>
    Task<AltaSceneOperationResult> SetAssetAsync(
        string reference,
        SceneAssetRole role,
        string relativeFileName,
        byte[] bytes,
        string? spaceId,
        string? projectId,
        CancellationToken cancellationToken = default);

    /// <summary>Renders a deterministic <c>preview.webp</c> thumbnail for an editable scene.</summary>
    Task<AltaSceneOperationResult> CapturePreviewAsync(
        string reference,
        double? timeSeconds,
        int width,
        int height,
        string? spaceId,
        string? projectId,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes an editable scene folder.</summary>
    Task<AltaSceneOperationResult> DeleteAsync(
        string reference,
        string? spaceId,
        string? projectId,
        CancellationToken cancellationToken = default);

    /// <summary>Applies an ephemeral scene preview to a single session tab.</summary>
    Task<AltaSceneOperationResult> PreviewSessionAsync(
        string sessionId,
        string? reference,
        string? spaceId,
        string? projectId,
        CancellationToken cancellationToken = default);

    /// <summary>Persists scene and optional surface/theme selection for Space or Project scope (Global routes via <see cref="IAltaSettings"/>).</summary>
    Task<AltaSceneOperationResult> ApplyScopeAsync(
        SceneScope scope,
        string? reference,
        bool clearToInherit,
        bool? matchSceneTheme,
        int? timelineOpacity,
        int? promptOpacity,
        bool clearTimelineOpacity,
        bool clearPromptOpacity,
        string? spaceId,
        string? projectId,
        bool writeToRepoConfig,
        CancellationToken cancellationToken = default);

    /// <summary>Exports a scene into a shareable CodeAlta skill folder.</summary>
    Task<AltaSceneExportResult> ExportToSkillAsync(
        string reference,
        string skillName,
        bool projectScope,
        string? spaceId,
        string? projectId,
        CancellationToken cancellationToken = default);

    /// <summary>Imports/duplicates a scene into an editable target scope.</summary>
    Task<AltaSceneOperationResult> ImportAsync(
        string sourceReference,
        SceneScope targetScope,
        string? targetId,
        string? spaceId,
        string? projectId,
        CancellationToken cancellationToken = default);
}
