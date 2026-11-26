using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>The states of a thread of the review of an artifact, as for the reviews of changes.</summary>
public static class ArtifactReviewStatuses
{
    /// <summary>Not answered yet; also a thread a person replied to after it was answered.</summary>
    public const string Open = "open";

    /// <summary>An agent says it did what the thread asks; a person still resolves it.</summary>
    public const string Addressed = "addressed";

    /// <summary>Closed by a person.</summary>
    public const string Resolved = "resolved";

    internal static bool IsKnown(string? status) => status is Open or Addressed or Resolved;
}

/// <summary>Who writes in the review of an artifact.</summary>
public static class ArtifactReviewAuthorKinds
{
    /// <summary>A person.</summary>
    public const string User = "user";

    /// <summary>An agent.</summary>
    public const string Agent = "agent";

    internal static bool IsKnown(string? kind) => kind is User or Agent;
}

/// <summary>What a thread of the review of an artifact is about.</summary>
public static class ArtifactReviewAnchorKinds
{
    /// <summary>An element of a page.</summary>
    public const string Element = "element";

    /// <summary>An area of a page.</summary>
    public const string Area = "area";

    /// <summary>The artifact as a whole.</summary>
    public const string Document = "document";

    /// <summary>Something only the type of the artifact knows: a slide, a token.</summary>
    public const string Type = "type";

    internal static bool IsKnown(string? kind) => kind is Element or Area or Document or Type;
}

/// <summary>The comments of the review of an artifact: the file <c>comments.json</c> of its review folder.</summary>
public sealed record ArtifactReviewComments
{
    /// <summary>The name of the file, in the review folder of the artifact.</summary>
    public const string FileName = "comments.json";

    /// <summary>The version of the file this CodeAlta writes.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The largest file that is read, in bytes.</summary>
    public const int MaximumBytes = 4 * 1024 * 1024;

    /// <summary>Gets the version of the file.</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Gets the threads, the oldest first.</summary>
    public IReadOnlyList<ArtifactReviewThread> Threads { get; set; } = [];

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>A thread of the review of an artifact.</summary>
public sealed record ArtifactReviewThread
{
    /// <summary>Gets the id of the thread, unique in the artifact.</summary>
    public string? Id { get; set; }

    /// <summary>Gets the revision of the artifact the thread was opened on: a commit, or a hash of its content.</summary>
    public string? Revision { get; set; }

    /// <summary>Gets the state of the thread: one of <see cref="ArtifactReviewStatuses"/>.</summary>
    public string? Status { get; set; } = ArtifactReviewStatuses.Open;

    /// <summary>Gets what the thread is about.</summary>
    public ArtifactReviewAnchor? Anchor { get; set; }

    /// <summary>Gets the comments of the thread, the first being the one that opened it.</summary>
    public IReadOnlyList<ArtifactReviewComment> Comments { get; set; } = [];

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>What a thread is about, written so that it is found again after the page changed.</summary>
public sealed record ArtifactReviewAnchor
{
    /// <summary>Gets the kind: one of <see cref="ArtifactReviewAnchorKinds"/>.</summary>
    public string? Kind { get; set; } = ArtifactReviewAnchorKinds.Document;

    /// <summary>Gets the page of the artifact, as a path relative to it.</summary>
    public string? Page { get; set; }

    /// <summary>Gets the selector of the element.</summary>
    public string? Selector { get; set; }

    /// <summary>Gets a few words of the element, to recognize it when its selector no longer matches.</summary>
    public string? TextSnippet { get; set; }

    /// <summary>Gets the area, in CSS pixels of the page.</summary>
    public ArtifactReviewRect? Rect { get; set; }

    /// <summary>Gets what the type of the artifact says of the place. The core keeps it as it is.</summary>
    public JsonElement? TypeAnchor { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>An area of a page.</summary>
/// <param name="X">The left edge.</param>
/// <param name="Y">The top edge.</param>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
public sealed record ArtifactReviewRect(double X, double Y, double Width, double Height);

/// <summary>A comment of a thread.</summary>
public sealed record ArtifactReviewComment
{
    /// <summary>Gets the id of the comment, unique in its thread.</summary>
    public string? Id { get; set; }

    /// <summary>Gets the name of its author, as the author chose to show it.</summary>
    public string? Author { get; set; }

    /// <summary>Gets whether a person or an agent wrote it: one of <see cref="ArtifactReviewAuthorKinds"/>.</summary>
    public string? AuthorKind { get; set; }

    /// <summary>Gets when it was written.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Gets its text, as Markdown.</summary>
    public string? Body { get; set; }

    /// <summary>Gets the files attached to it, as paths relative to the review folder.</summary>
    public IReadOnlyList<string>? Attachments { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>What reading the comments of a review gave.</summary>
/// <param name="Comments">The comments, or null when the file could not be read at all.</param>
/// <param name="State">What the file is for this version of CodeAlta.</param>
/// <param name="Problems">Why the file is invalid; empty otherwise.</param>
public sealed record ArtifactReviewReadResult(ArtifactReviewComments? Comments, ArtifactManifestState State, IReadOnlyList<ArtifactProblem> Problems)
{
    /// <summary>Gets a value indicating whether this version of CodeAlta may write the comments.</summary>
    public bool IsWritable => State is ArtifactManifestState.Current;
}

/// <summary>
/// The review record of an artifact, inside it: a brief, the decisions taken, and the comments. It is what lets
/// another person, another session or another model go on without the conversation the artifact was made in.
/// </summary>
public static class ArtifactReview
{
    /// <summary>The name of the brief: the problem, the audience, the constraints.</summary>
    public const string BriefFileName = "brief.md";

    /// <summary>The name of the decisions: the choices accepted, so that a later turn does not undo them.</summary>
    public const string DecisionsFileName = "decisions.md";

    /// <summary>Reads the comments of a review. A newer version is read for what is understood and is not written.</summary>
    /// <param name="utf8Json">The content of <c>comments.json</c>.</param>
    /// <returns>The comments, what the file is for this version, and why it is refused when it is.</returns>
    public static ArtifactReviewReadResult Read(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length > ArtifactReviewComments.MaximumBytes)
            return Invalid("review.size", $"The comments are larger than {ArtifactReviewComments.MaximumBytes / (1024 * 1024)} MiB.");
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(utf8Json, documentOptions: new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false }) as JsonObject;
        }
        catch (JsonException exception)
        {
            return Invalid("review.json", $"The comments are not valid JSON: {exception.Message}");
        }

        if (root?["schemaVersion"] is not JsonValue versionValue || !versionValue.TryGetValue<int>(out var version) || version < 1)
            return Invalid("review.schemaVersion", "The comments have no `schemaVersion`, or it is not a whole number of 1 or more.");
        var newer = version > ArtifactReviewComments.CurrentSchemaVersion;
        ArtifactReviewComments? comments;
        try
        {
            comments = root.Deserialize(ArtifactReviewJsonContext.Default.ArtifactReviewComments);
        }
        catch (JsonException exception)
        {
            return newer ? new(null, ArtifactManifestState.Newer, []) : Invalid("review.shape", $"A member of the comments has not the shape it must have: {exception.Message}");
        }

        if (comments is null) return Invalid("review.json", "The comments are not a JSON object.");
        if (newer) return new(comments, ArtifactManifestState.Newer, []);
        var problems = Validate(comments);
        return problems.Count == 0 ? new(comments, ArtifactManifestState.Current, []) : new(comments, ArtifactManifestState.Invalid, problems);
    }

    /// <summary>Writes the comments of a review as indented UTF-8 JSON that ends with a line feed.</summary>
    /// <param name="comments">The comments.</param>
    /// <returns>The content of <c>comments.json</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="comments"/> is null.</exception>
    /// <exception cref="ArgumentException">The comments are of another version than the one this CodeAlta writes.</exception>
    public static byte[] Write(ArtifactReviewComments comments)
    {
        ArgumentNullException.ThrowIfNull(comments);
        if (comments.SchemaVersion != ArtifactReviewComments.CurrentSchemaVersion)
            throw new ArgumentException($"Comments of version {comments.SchemaVersion} are not written by this version of CodeAlta.", nameof(comments));
        var json = JsonSerializer.SerializeToUtf8Bytes(comments, ArtifactReviewJsonContext.Default.ArtifactReviewComments);
        return [.. json, (byte)'\n'];
    }

    /// <summary>Opens a thread.</summary>
    /// <param name="comments">The comments of the review.</param>
    /// <param name="anchor">What the thread is about.</param>
    /// <param name="revision">The revision of the artifact it is opened on, if known.</param>
    /// <param name="author">The name of the author.</param>
    /// <param name="authorKind">Whether a person or an agent writes: one of <see cref="ArtifactReviewAuthorKinds"/>.</param>
    /// <param name="body">The text of the first comment.</param>
    /// <param name="now">The time of the comment.</param>
    /// <returns>The comments with the new thread, which is their last.</returns>
    /// <exception cref="ArgumentException">The author kind is not one of the two, the text is empty, or the anchor is not valid.</exception>
    public static ArtifactReviewComments Open(ArtifactReviewComments comments, ArtifactReviewAnchor anchor, string? revision, string author, string authorKind, string body, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(comments);
        ArgumentNullException.ThrowIfNull(anchor);
        if (!ArtifactReviewAnchorKinds.IsKnown(anchor.Kind) || (anchor.Page is not null && !ArtifactPath.IsSafe(anchor.Page)))
            throw new ArgumentException("The anchor of a thread has a kind of `element`, `area`, `document` or `type`, and a page inside the artifact.", nameof(anchor));
        var thread = new ArtifactReviewThread { Id = NewId(), Revision = revision, Anchor = anchor, Comments = [Comment(author, authorKind, body, now)] };
        return comments with { Threads = [.. comments.Threads, thread] };
    }

    /// <summary>
    /// Adds a comment to a thread. A person who replies to a thread that was answered or resolved opens it again; an
    /// agent that replies changes no state.
    /// </summary>
    /// <param name="comments">The comments of the review.</param>
    /// <param name="threadId">The id of the thread.</param>
    /// <param name="author">The name of the author.</param>
    /// <param name="authorKind">Whether a person or an agent writes.</param>
    /// <param name="body">The text of the comment.</param>
    /// <param name="now">The time of the comment.</param>
    /// <returns>The comments with the reply.</returns>
    /// <exception cref="ArgumentException">The author kind is not one of the two, or the text is empty.</exception>
    /// <exception cref="KeyNotFoundException">No thread has that id.</exception>
    public static ArtifactReviewComments Reply(ArtifactReviewComments comments, string threadId, string author, string authorKind, string body, DateTimeOffset now)
    {
        var comment = Comment(author, authorKind, body, now);
        return Change(comments, threadId, thread => thread with
        {
            Comments = [.. thread.Comments, comment],
            Status = authorKind == ArtifactReviewAuthorKinds.User ? ArtifactReviewStatuses.Open : thread.Status,
        });
    }

    /// <summary>Says that what an open thread asks was done. An agent does this; a person then resolves the thread.</summary>
    /// <param name="comments">The comments of the review.</param>
    /// <param name="threadId">The id of the thread.</param>
    /// <returns>The comments with the thread addressed; a resolved thread stays resolved.</returns>
    /// <exception cref="KeyNotFoundException">No thread has that id.</exception>
    public static ArtifactReviewComments Address(ArtifactReviewComments comments, string threadId)
        => Change(comments, threadId, static thread => thread.Status == ArtifactReviewStatuses.Resolved ? thread : thread with { Status = ArtifactReviewStatuses.Addressed });

    /// <summary>Resolves a thread. Only a person does this.</summary>
    /// <param name="comments">The comments of the review.</param>
    /// <param name="threadId">The id of the thread.</param>
    /// <param name="authorKind">Who asks: one of <see cref="ArtifactReviewAuthorKinds"/>.</param>
    /// <returns>The comments with the thread resolved.</returns>
    /// <exception cref="UnauthorizedAccessException">An agent asks.</exception>
    /// <exception cref="KeyNotFoundException">No thread has that id.</exception>
    public static ArtifactReviewComments Resolve(ArtifactReviewComments comments, string threadId, string authorKind)
    {
        if (authorKind != ArtifactReviewAuthorKinds.User) throw new UnauthorizedAccessException("Only a person resolves a thread of a review: an agent marks it addressed.");
        return Change(comments, threadId, static thread => thread with { Status = ArtifactReviewStatuses.Resolved });
    }

    /// <summary>Reads the comments of the review of an artifact folder; none when the file is not there.</summary>
    /// <param name="reviewFolder">The review folder of the artifact.</param>
    /// <returns>What reading gave.</returns>
    public static ArtifactReviewReadResult Load(string reviewFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(reviewFolder);
        var path = Path.Combine(reviewFolder, ArtifactReviewComments.FileName);
        // Measured before it is read: a file of any size is not brought into memory to be refused.
        if (new FileInfo(path) is { Exists: true, Length: > ArtifactReviewComments.MaximumBytes })
            return new(null, ArtifactManifestState.Invalid, [new("review.size", $"The comments are larger than {ArtifactReviewComments.MaximumBytes / (1024 * 1024)} MiB.")]);
        return SafeFile.ReadAllBytes(path) is { } content
            ? Read(content)
            : new(new ArtifactReviewComments(), ArtifactManifestState.Current, []);
    }

    /// <summary>Writes the comments of the review of an artifact folder, replacing the file whole.</summary>
    /// <param name="reviewFolder">The review folder of the artifact, created when it is not there.</param>
    /// <param name="comments">The comments.</param>
    public static void Save(string reviewFolder, ArtifactReviewComments comments)
    {
        ArgumentException.ThrowIfNullOrEmpty(reviewFolder);
        var content = Write(comments);
        Directory.CreateDirectory(reviewFolder);
        SafeFile.WriteAllBytes(Path.Combine(reviewFolder, ArtifactReviewComments.FileName), content);
    }

    private static List<ArtifactProblem> Validate(ArtifactReviewComments comments)
    {
        var problems = new List<ArtifactProblem>();
        // A list written as `null` is read as null, whatever its type says.
        if (comments.Threads is null) return [new("review.threads", "`threads` must be a list.")];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var thread in comments.Threads)
        {
            if (thread is null || string.IsNullOrWhiteSpace(thread.Id) || !ids.Add(thread.Id))
            {
                problems.Add(new("review.thread.id", "A thread must have an `id` that no other thread has."));
                continue;
            }

            if (!ArtifactReviewStatuses.IsKnown(thread.Status)) problems.Add(new("review.thread.status", "The `status` of a thread must be `open`, `addressed` or `resolved`.", thread.Id));
            if (thread.Anchor is null || !ArtifactReviewAnchorKinds.IsKnown(thread.Anchor.Kind) || (thread.Anchor.Page is not null && !ArtifactPath.IsSafe(thread.Anchor.Page)))
                problems.Add(new("review.thread.anchor", "A thread must have an `anchor` whose `kind` is `element`, `area`, `document` or `type`, and whose `page` is a path inside the artifact.", thread.Id));
            if (thread.Comments is not { Count: > 0 } || thread.Comments.Any(static comment => comment is null || string.IsNullOrWhiteSpace(comment.Id) || string.IsNullOrWhiteSpace(comment.Body) || !ArtifactReviewAuthorKinds.IsKnown(comment.AuthorKind))
                || thread.Comments.Select(static comment => comment.Id).Distinct(StringComparer.Ordinal).Count() != thread.Comments.Count)
                problems.Add(new("review.thread.comments", "A thread must have at least one comment, and each comment an `id` of its own, a `body` and an `authorKind` of `user` or `agent`.", thread.Id));
            // A file attached to a comment is a file of the review folder, named from it.
            else if (thread.Comments.Any(static comment => comment.Attachments is { } attachments && attachments.Any(static attachment => !ArtifactPath.IsSafe(attachment) || ArtifactPath.ForbiddenReason(attachment) is not null)))
                problems.Add(new("review.thread.attachments", "A file attached to a comment is named by its path inside the review folder.", thread.Id));
        }

        return problems;
    }

    private static ArtifactReviewComments Change(ArtifactReviewComments comments, string threadId, Func<ArtifactReviewThread, ArtifactReviewThread> change)
    {
        ArgumentNullException.ThrowIfNull(comments);
        ArgumentException.ThrowIfNullOrEmpty(threadId);
        var threads = comments.Threads.ToArray();
        var index = Array.FindIndex(threads, thread => thread.Id == threadId);
        if (index < 0) throw new KeyNotFoundException($"The review has no thread '{threadId}'.");
        threads[index] = change(threads[index]);
        return comments with { Threads = threads };
    }

    private static ArtifactReviewComment Comment(string author, string authorKind, string body, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(author);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        if (!ArtifactReviewAuthorKinds.IsKnown(authorKind)) throw new ArgumentException("The author kind must be `user` or `agent`.", nameof(authorKind));
        return new() { Id = NewId(), Author = author, AuthorKind = authorKind, CreatedAt = now, Body = body };
    }

    private static string NewId() => Guid.CreateVersion7().ToString("D");

    private static ArtifactReviewReadResult Invalid(string code, string message) => new(null, ArtifactManifestState.Invalid, [new(code, message)]);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(ArtifactReviewComments))]
internal sealed partial class ArtifactReviewJsonContext : JsonSerializerContext;
