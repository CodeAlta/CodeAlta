namespace CodeAlta.Catalog.Snippets;

/// <summary>The ownership scope of a prompt snippet. Precedence for shortcut resolution is <see cref="Project"/> &gt; <see cref="Space"/> &gt; <see cref="Global"/>.</summary>
public enum SnippetScope
{
    /// <summary>Stored under <c>~/.alta/snippets/global/</c> and available in every project and space.</summary>
    Global,

    /// <summary>Stored under <c>~/.alta/snippets/spaces/&lt;spaceId&gt;/</c> and available in sessions of that space.</summary>
    Space,

    /// <summary>Stored under <c>&lt;project&gt;/.alta/snippets/</c> and shared with the project checkout.</summary>
    Project,
}

/// <summary>How a snippet catalog mutation changed storage.</summary>
public enum SnippetChangeKind
{
    /// <summary>A snippet was created or updated.</summary>
    Saved,

    /// <summary>A snippet was deleted.</summary>
    Deleted,

    /// <summary>A snippet was moved from one scope to another.</summary>
    Moved,
}

/// <summary>Notification raised after a snippet mutation succeeds.</summary>
/// <param name="Kind">What changed.</param>
/// <param name="Scope">The target scope of the mutation.</param>
/// <param name="SpaceId">The space identifier when <paramref name="Scope"/> is <see cref="SnippetScope.Space"/>.</param>
/// <param name="ProjectPath">The project folder when <paramref name="Scope"/> is <see cref="SnippetScope.Project"/>.</param>
/// <param name="Id">The snippet identifier.</param>
public sealed record SnippetChangeEvent(
    SnippetChangeKind Kind,
    SnippetScope Scope,
    string? SpaceId,
    string? ProjectPath,
    string Id);

/// <summary>One prompt snippet stored as a Markdown file with YAML frontmatter.</summary>
/// <param name="Id">The file-stem slug unique within its scope.</param>
/// <param name="Scope">The scope where this snippet lives.</param>
/// <param name="SpaceId">The space id when <paramref name="Scope"/> is <see cref="SnippetScope.Space"/>; otherwise null.</param>
/// <param name="ProjectPath">The project root when <paramref name="Scope"/> is <see cref="SnippetScope.Project"/>; otherwise null.</param>
/// <param name="Title">Human-readable title shown in lists and tooltips.</param>
/// <param name="Body">Exact prompt text inserted at the cursor.</param>
/// <param name="Shortcut">Configured quick-recall slot (1–9 for Ctrl+1..Ctrl+9), or null when unassigned.</param>
/// <param name="Revision">Opaque file revision token used for optimistic concurrency checks.</param>
/// <param name="FilePath">Absolute path to the backing <c>.md</c> file.</param>
/// <param name="Created">UTC timestamp when the snippet was first created.</param>
/// <param name="Updated">UTC timestamp when the snippet was last written.</param>
public sealed record Snippet(
    string Id,
    SnippetScope Scope,
    string? SpaceId,
    string? ProjectPath,
    string Title,
    string Body,
    int? Shortcut,
    string Revision,
    string FilePath,
    DateTimeOffset Created,
    DateTimeOffset Updated)
{
    /// <summary>Gets the active shortcut slot after applying <c>project &gt; space &gt; global</c> precedence, or null when unassigned or overridden.</summary>
    public int? EffectiveShortcut { get; init; }

    /// <summary>Gets the higher-precedence scope that overrides <see cref="Shortcut"/>, or null when not overridden.</summary>
    public SnippetScope? OverriddenByScope { get; init; }
}

/// <summary>Parameters for creating or updating a snippet.</summary>
/// <param name="Scope">Target storage scope.</param>
/// <param name="SpaceId">Space id when <paramref name="Scope"/> is <see cref="SnippetScope.Space"/>.</param>
/// <param name="ProjectPath">Project root folder when <paramref name="Scope"/> is <see cref="SnippetScope.Project"/>.</param>
/// <param name="Id">Optional explicit slug; when omitted on create, one is derived from <paramref name="Title"/>.</param>
/// <param name="Title">Display title (1–80 characters).</param>
/// <param name="Body">Snippet body text (1–16384 characters).</param>
/// <param name="Shortcut">Optional quick-recall slot (1–9).</param>
/// <param name="ExpectedRevision">Revision token from the last read when updating; null to create a new snippet.</param>
/// <param name="ReplaceShortcut">When true, clears <paramref name="Shortcut"/> from any other snippet holding it in the same scope.</param>
public sealed record SnippetSaveRequest(
    SnippetScope Scope,
    string? SpaceId,
    string? ProjectPath,
    string? Id,
    string Title,
    string Body,
    int? Shortcut = null,
    string? ExpectedRevision = null,
    bool ReplaceShortcut = false);

/// <summary>Outcome status for saving or moving a snippet.</summary>
public enum SnippetSaveStatus
{
    /// <summary>The snippet was written.</summary>
    Ok,

    /// <summary>One or more inputs failed validation.</summary>
    Invalid,

    /// <summary>The file changed on disk since <see cref="SnippetSaveRequest.ExpectedRevision"/> was read.</summary>
    Conflict,

    /// <summary>A create request targeted an id that already exists in the scope.</summary>
    Exists,

    /// <summary>The requested shortcut slot is already held by another snippet in the same scope and replacement was not requested.</summary>
    ShortcutTaken,

    /// <summary>The target snippet to update or move was not found.</summary>
    NotFound,
}

/// <summary>Result of saving or moving a snippet.</summary>
/// <param name="Status">Outcome status.</param>
/// <param name="Snippet">The saved snippet when <paramref name="Status"/> is <see cref="SnippetSaveStatus.Ok"/>.</param>
/// <param name="Displaced">Another snippet in the same scope whose shortcut was cleared (on <see cref="SnippetSaveStatus.Ok"/>) or that blocked the save (on <see cref="SnippetSaveStatus.ShortcutTaken"/>).</param>
/// <param name="Message">Human-readable failure detail when <paramref name="Status"/> is not <see cref="SnippetSaveStatus.Ok"/>.</param>
public sealed record SnippetSaveResult(
    SnippetSaveStatus Status,
    Snippet? Snippet = null,
    Snippet? Displaced = null,
    string? Message = null);

/// <summary>The revision of a snippet to remove and, for quick-create, the shortcut holder to restore in the same scope.</summary>
public sealed record SnippetRemoval(string ExpectedRevision, string? RestoreId = null, string? RestoreRevision = null);

/// <summary>Edits to apply only in the destination of a move.</summary>
public sealed record SnippetEdit(string Title, string Body, int? Shortcut);

/// <summary>Outcome status for deleting a snippet.</summary>
public enum SnippetDeleteStatus
{
    /// <summary>The snippet was deleted.</summary>
    Ok,

    /// <summary>No snippet with that id existed in the scope.</summary>
    NotFound,

    /// <summary>The snippet or displaced shortcut changed.</summary>
    Conflict,
}

/// <summary>Result of deleting a snippet.</summary>
/// <param name="Status">Outcome status.</param>
/// <param name="Deleted">The deleted snippet snapshot when <paramref name="Status"/> is <see cref="SnippetDeleteStatus.Ok"/>.</param>
public sealed record SnippetDeleteResult(SnippetDeleteStatus Status, Snippet? Deleted = null);
