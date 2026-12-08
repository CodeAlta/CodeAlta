namespace CodeAlta.Catalog.Memory;

/// <summary>Partition scope of a durable memory.</summary>
public enum MemoryScope
{
    /// <summary>Repository-scoped memory shared across worktrees and sub-projects of that repository.</summary>
    Project = 0,

    /// <summary>Space-private memory visible only to sessions inside that Space.</summary>
    Space = 1,

    /// <summary>User-global memory visible across all projects and Spaces.</summary>
    User = 2,
}

/// <summary>Strict taxonomy for durable memories.</summary>
public enum MemoryType
{
    /// <summary>User role, expertise, workflow, and communication preferences.</summary>
    User = 0,

    /// <summary>Corrections and confirmed approaches (what to do/avoid and why).</summary>
    Feedback = 1,

    /// <summary>Ongoing initiatives, deadlines, release constraints, and non-code decisions.</summary>
    Project = 2,

    /// <summary>Pointers to external systems (dashboards, trackers, docs, runbooks).</summary>
    Reference = 3,
}

/// <summary>Host-assigned provenance of a memory record. Callers may never self-attest <see cref="User"/>.</summary>
public enum MemoryOrigin
{
    /// <summary>Created, edited, or explicitly accepted by a person in the UI.</summary>
    User = 0,

    /// <summary>Saved directly by an interactive agent session via <c>alta memory save</c>.</summary>
    Agent = 1,

    /// <summary>Produced by background extraction from an eligible interactive session.</summary>
    Extracted = 2,

    /// <summary>Imported from an external local memory folder by a person.</summary>
    Imported = 3,
}

/// <summary>Storage bucket of a memory file within its scope folder.</summary>
public enum MemoryBucket
{
    /// <summary>Active memory included in prompt snapshots and search.</summary>
    Active = 0,

    /// <summary>Held in <c>pending/</c> awaiting explicit person acceptance before reaching prompts or search.</summary>
    Pending = 1,

    /// <summary>Soft-deleted in <c>.trash/</c> (reversible until purged).</summary>
    Trash = 2,
}

/// <summary>
/// Review triage classification for pending memories and hygiene proposals so users can batch-accept
/// low-risk items while inspecting sensitive, cross-project, or conflicting items individually.
/// </summary>
public enum MemoryReviewTier
{
    /// <summary>Low-risk additive or mechanical item eligible for one-click batch acceptance.</summary>
    Routine = 0,

    /// <summary>Higher-impact, tainted, cross-project, or conflicting item requiring individual validation.</summary>
    NeedsReview = 1,
}

/// <summary>Helper conversions for memory enums and scope keys.</summary>
public static class MemoryTaxonomy
{
    public static string FormatScope(MemoryScope scope) => scope switch
    {
        MemoryScope.Project => "project",
        MemoryScope.Space => "space",
        MemoryScope.User => "user",
        _ => "project",
    };

    public static MemoryScope? ParseScope(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "project" or "repo" => MemoryScope.Project,
        "space" => MemoryScope.Space,
        "user" or "global" => MemoryScope.User,
        _ => null,
    };

    public static string FormatType(MemoryType type) => type switch
    {
        MemoryType.User => "user",
        MemoryType.Feedback => "feedback",
        MemoryType.Project => "project",
        MemoryType.Reference => "reference",
        _ => "project",
    };

    public static MemoryType? ParseType(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "user" => MemoryType.User,
        "feedback" => MemoryType.Feedback,
        "project" => MemoryType.Project,
        "reference" => MemoryType.Reference,
        _ => null,
    };

    public static string FormatOrigin(MemoryOrigin origin) => origin switch
    {
        MemoryOrigin.User => "user",
        MemoryOrigin.Agent => "agent",
        MemoryOrigin.Extracted => "extracted",
        MemoryOrigin.Imported => "imported",
        _ => "agent",
    };

    public static MemoryOrigin ParseOrigin(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "user" => MemoryOrigin.User,
        "agent" => MemoryOrigin.Agent,
        "extracted" => MemoryOrigin.Extracted,
        "imported" => MemoryOrigin.Imported,
        _ => MemoryOrigin.Agent,
    };

    public static string FormatReviewTier(MemoryReviewTier tier) => tier switch
    {
        MemoryReviewTier.Routine => "routine",
        MemoryReviewTier.NeedsReview => "needs_review",
        _ => "needs_review",
    };

    public static bool TryParseReviewTier(string? value, out MemoryReviewTier tier)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "routine":
            case "low_risk":
            case "no_brainer":
                tier = MemoryReviewTier.Routine;
                return true;
            case "needs_review":
            case "needs-review":
            case "individual":
                tier = MemoryReviewTier.NeedsReview;
                return true;
            default:
                tier = MemoryReviewTier.NeedsReview;
                return false;
        }
    }

    /// <summary>Builds the canonical scope key used in search refs (<c>user</c>, <c>space:&lt;id&gt;</c>, <c>project:&lt;key&gt;</c>).</summary>
    public static string ScopeKey(MemoryScope scope, string? scopeIdentifier) => scope switch
    {
        MemoryScope.User => "user",
        MemoryScope.Space => string.IsNullOrWhiteSpace(scopeIdentifier) ? throw new ArgumentException("Space scope requires a space id.", nameof(scopeIdentifier)) : $"space:{scopeIdentifier.Trim()}",
        MemoryScope.Project => string.IsNullOrWhiteSpace(scopeIdentifier) ? throw new ArgumentException("Project scope requires a project key.", nameof(scopeIdentifier)) : $"project:{scopeIdentifier.Trim()}",
        _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };

    /// <summary>Builds the canonical search reference (<c>memory:&lt;scope-key&gt;/&lt;id&gt;</c>).</summary>
    public static string SearchRef(string scopeKey, string id) => $"memory:{scopeKey}/{id}";

    /// <summary>Extracts the scope key from a <c>memory:&lt;scope-key&gt;/&lt;id&gt;</c> ref, or null if malformed.</summary>
    public static string? TryExtractScopeKeyFromRef(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference) || !reference.StartsWith("memory:", StringComparison.Ordinal)) return null;
        var slash = reference.IndexOf('/', "memory:".Length);
        if (slash <= "memory:".Length) return null;
        return reference["memory:".Length..slash];
    }
}

/// <summary>
/// Caller authority context enforced at every memory store, search, RPC, and live-tool boundary.
/// </summary>
public sealed record MemoryPrincipal
{
    /// <summary>True only for direct person actions in Desktop UI/RPC; false for model sessions and background workers.</summary>
    public bool IsPerson { get; init; }

    /// <summary>Effective memory mode for the caller.</summary>
    public MemoryMode Mode { get; init; } = MemoryMode.ReadWrite;

    /// <summary>True when the session (or its lineage) is confidential/pseudonymized; denies all reads and writes.</summary>
    public bool IsConfidential { get; init; }

    /// <summary>True when the calling session runs inside a sandbox.</summary>
    public bool IsSandboxed { get; init; }

    /// <summary>True when the calling session has been tainted by untrusted external context.</summary>
    public bool IsTainted { get; init; }

    /// <summary>True when the calling session is a child/sub-agent or non-user-driven session (capped at ReadOnly).</summary>
    public bool IsChildSession { get; init; }

    /// <summary>True when the currently executing turn was submitted by a non-human actor (agent, automation, workflow, job, reminder).</summary>
    public bool IsNonHumanTurn { get; init; }

    /// <summary>True when the host is read-only (<c>ReadOnlyGlobalState</c>).</summary>
    public bool IsReadOnlyHost { get; init; }

    /// <summary>Optional calling session ID recorded as provenance.</summary>
    public string? SessionId { get; init; }

    /// <summary>Authorized project memory key for the caller's enrolled project; null when not in a project.</summary>
    public string? ProjectKey { get; init; }

    /// <summary>Authorized Space ID for the caller's session; null when unknown.</summary>
    public string? SpaceId { get; init; }

    /// <summary>Whether memory is enabled for the caller's Space and Project.</summary>
    public bool MemoryEnabled { get; init; } = true;

    /// <summary>Whether external-context tainting routes saves to pending.</summary>
    public bool IgnoreExternalContext { get; init; } = true;

    /// <summary>Gets the effective mode after applying confidentiality, enablement, and child-session ceilings.</summary>
    public MemoryMode EffectiveMode
    {
        get
        {
            if (IsConfidential || !MemoryEnabled) return MemoryMode.Off;
            if (IsPerson) return IsReadOnlyHost ? MemoryMode.ReadOnly : MemoryMode.ReadWrite;
            var mode = Mode;
            if (IsChildSession || IsNonHumanTurn) mode = MemoryModes.Cap(mode, MemoryMode.ReadOnly);
            if (IsReadOnlyHost) mode = MemoryModes.Cap(mode, MemoryMode.ReadOnly);
            return mode;
        }
    }

    /// <summary>Gets the exact set of authorized scope keys this principal may read.</summary>
    public IReadOnlySet<string> AuthorizedReadScopeKeys()
    {
        if (EffectiveMode == MemoryMode.Off) return System.Collections.Frozen.FrozenSet<string>.Empty;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(ProjectKey))
        {
            keys.Add(MemoryTaxonomy.ScopeKey(MemoryScope.Project, ProjectKey));
        }

        // Sandboxed sessions may read only their own project scope.
        if (!IsSandboxed)
        {
            if (!string.IsNullOrWhiteSpace(SpaceId))
            {
                keys.Add(MemoryTaxonomy.ScopeKey(MemoryScope.Space, SpaceId));
            }

            keys.Add(MemoryTaxonomy.ScopeKey(MemoryScope.User, null));
        }

        return keys;
    }

    /// <summary>Checks whether this principal may read the given scope.</summary>
    public bool CanReadScope(MemoryScope scope, string? scopeIdentifier)
    {
        if (EffectiveMode == MemoryMode.Off) return false;
        if (IsSandboxed && scope != MemoryScope.Project) return false;
        return scope switch
        {
            MemoryScope.User => true,
            MemoryScope.Space => !string.IsNullOrWhiteSpace(SpaceId) && string.Equals(SpaceId, scopeIdentifier, StringComparison.Ordinal),
            MemoryScope.Project => !string.IsNullOrWhiteSpace(ProjectKey) && string.Equals(ProjectKey, scopeIdentifier, StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>Checks whether a save is allowed and whether it must be routed to <c>pending/</c>.</summary>
    public (bool Allowed, bool MustBePending, MemoryOrigin AssignedOrigin, string? RefusalReason) AuthorizeSave(MemoryScope scope, string? scopeIdentifier, MemoryOrigin? requestedInternalOrigin = null)
    {
        if (IsConfidential) return (false, false, MemoryOrigin.Agent, "Confidential (pseudonymized) sessions cannot write memories.");
        if (IsReadOnlyHost) return (false, false, MemoryOrigin.Agent, "This host runs with read-only global state and cannot write memories.");
        if (!MemoryEnabled) return (false, false, MemoryOrigin.Agent, "Memory is disabled for this scope.");

        if (IsPerson)
        {
            if (!CanReadScope(scope, scopeIdentifier)) return (false, false, MemoryOrigin.User, $"Not authorized for scope '{MemoryTaxonomy.FormatScope(scope)}'.");
            var origin = requestedInternalOrigin is MemoryOrigin.Imported ? MemoryOrigin.Imported : MemoryOrigin.User;
            return (true, false, origin, null);
        }

        if (EffectiveMode != MemoryMode.ReadWrite)
        {
            if (IsChildSession || IsNonHumanTurn)
            {
                return (false, false, MemoryOrigin.Agent, "Only interactive user-driven sessions and turns may create or modify memories.");
            }

            return (false, false, MemoryOrigin.Agent, $"Memory mode is '{MemoryModes.Format(EffectiveMode)}'; saving is not permitted.");
        }

        if (IsSandboxed && scope != MemoryScope.Project)
        {
            return (false, false, MemoryOrigin.Agent, "Sandboxed sessions may only submit pending project-scoped memories.");
        }

        if (!CanReadScope(scope, scopeIdentifier))
        {
            return (false, false, MemoryOrigin.Agent, $"Not authorized for scope '{MemoryTaxonomy.FormatScope(scope)}'.");
        }

        // Host always assigns origin; never trust caller self-attestation.
        var assignedOrigin = requestedInternalOrigin is MemoryOrigin.Extracted ? MemoryOrigin.Extracted : MemoryOrigin.Agent;
        var crossScopeFromProject = !string.IsNullOrWhiteSpace(ProjectKey) && scope is MemoryScope.User or MemoryScope.Space;
        var tainted = IsTainted && IgnoreExternalContext;
        var mustBePending = IsSandboxed || tainted || crossScopeFromProject || assignedOrigin == MemoryOrigin.Extracted;
        return (true, mustBePending, assignedOrigin, null);
    }

    /// <summary>Checks whether a delete is allowed for a given existing record.</summary>
    public (bool Allowed, string? RefusalReason) AuthorizeDelete(MemoryRecord record)
    {
        if (IsConfidential) return (false, "Confidential (pseudonymized) sessions cannot delete memories.");
        if (IsReadOnlyHost) return (false, "This host runs with read-only global state.");
        if (!MemoryEnabled) return (false, "Memory is disabled for this scope.");

        if (IsPerson)
        {
            return CanReadScope(record.Scope, record.ScopeIdentifier) ? (true, null) : (false, "Not authorized for this memory scope.");
        }

        if (EffectiveMode != MemoryMode.ReadWrite)
        {
            if (IsChildSession || IsNonHumanTurn)
            {
                return (false, "Only interactive user-driven sessions and turns may create or modify memories.");
            }

            return (false, $"Memory mode is '{MemoryModes.Format(EffectiveMode)}'.");
        }
        if (IsSandboxed) return (false, "Sandboxed sessions cannot delete memories.");
        if (IsTainted && IgnoreExternalContext) return (false, "Sessions with untrusted external context cannot delete memories.");
        if (record.Scope != MemoryScope.Project || !CanReadScope(record.Scope, record.ScopeIdentifier))
        {
            return (false, "Agent sessions may only delete project-scoped memories of their own project.");
        }

        if (record.Origin == MemoryOrigin.User)
        {
            return (false, "Agent sessions cannot delete user-created memories; ask the user to remove it in Settings > Memory.");
        }

        return (true, null);
    }
}

/// <summary>A single parsed memory topic file on disk.</summary>
public sealed record MemoryRecord(
    string Id,
    MemoryScope Scope,
    string? ScopeIdentifier,
    MemoryBucket Bucket,
    MemoryType Type,
    MemoryOrigin Origin,
    string Name,
    string Description,
    string Body,
    DateTimeOffset Created,
    DateTimeOffset Modified,
    string Revision,
    string FilePath,
    IReadOnlyList<string> SourceSessions,
    string? PromotedTo = null,
    MemoryReviewTier ReviewTier = MemoryReviewTier.Routine,
    string? ReviewReason = null)
{
    /// <summary>Canonical scope key (<c>user</c>, <c>space:&lt;id&gt;</c>, or <c>project:&lt;key&gt;</c>).</summary>
    public string ScopeKey => MemoryTaxonomy.ScopeKey(Scope, ScopeIdentifier);

    /// <summary>Canonical search reference (<c>memory:&lt;scope-key&gt;/&lt;id&gt;</c>).</summary>
    public string SearchRef => MemoryTaxonomy.SearchRef(ScopeKey, Id);
}

/// <summary>Non-fatal diagnostic for malformed, oversized, or quarantined hand-edited memory files.</summary>
public sealed record MemoryDiagnostic(string Code, string Message, string? Path);

/// <summary>Input for saving or updating a memory record.</summary>
public sealed record MemorySaveRequest(
    MemoryScope Scope,
    string? ScopeIdentifier,
    MemoryType Type,
    string Name,
    string Description,
    string Body,
    string? Id = null,
    string? ExpectedRevision = null,
    string? PromotedTo = null,
    MemoryReviewTier? ProposedReviewTier = null,
    string? ProposedReviewReason = null);

/// <summary>Per-item error reported by a batch memory operation.</summary>
public sealed record MemoryBatchItemError(string Scope, string Id, string ErrorMessage);

/// <summary>Aggregate result of a batch memory operation (accept, reject, delete, restore).</summary>
public sealed record MemoryBatchActionResult(
    int SucceededCount,
    int FailedCount,
    IReadOnlyList<string> SucceededIds,
    IReadOnlyList<MemoryBatchItemError> Errors);

/// <summary>Result of a memory save operation.</summary>
public sealed record MemorySaveResult(
    bool Succeeded,
    MemoryRecord? Record,
    bool IsPending,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>Result of reading/listing memories across authorized scopes.</summary>
public sealed record MemoryListResult(
    IReadOnlyList<MemoryRecord> Items,
    IReadOnlyList<MemoryDiagnostic> Diagnostics);

/// <summary>Bounded prompt index projection captured as a per-session snapshot.</summary>
public sealed record MemoryIndexProjection(
    string Markdown,
    int IncludedCount,
    int TotalActiveCount,
    int LineCount,
    int Utf8Bytes,
    bool Truncated);

/// <summary>Supported repository promotion targets for a local memory.</summary>
public enum MemoryPromotionTarget
{
    AgentsMd = 0,
    ClaudeMd = 1,
    AltaRule = 2,
    ClaudeRule = 3,
}

/// <summary>Preview of promoting a local memory into a repository instruction or rule file.</summary>
public sealed record MemoryPromotionPreview(
    bool Succeeded,
    string? RelativeTargetPath,
    string? FullTargetPath,
    string? SourceRevision,
    string? TargetHashBefore,
    string? UnifiedDiff,
    string? ProposedFileContent,
    bool TargetExists,
    string? ErrorMessage = null);

/// <summary>Result of applying a person-confirmed promotion.</summary>
public sealed record MemoryPromotionResult(
    bool Succeeded,
    string? RelativeTargetPath,
    string? FullTargetPath,
    bool LocalMemoryMovedToTrash,
    string? ErrorMessage = null);
