using System.Security;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>Outcome of reading one image of a persisted user message or tool result.</summary>
public enum PromptImageReadStatus
{
    /// <summary>The image was read.</summary>
    Ok,

    /// <summary>No session has the asked identity.</summary>
    MissingSession,

    /// <summary>The offset is not the start of a persisted user message or tool result.</summary>
    MissingRecord,

    /// <summary>The message has no image at the asked index.</summary>
    MissingImage,

    /// <summary>The image file no longer exists.</summary>
    MissingFile,

    /// <summary>The recorded path is not a file of the session's prompt-image folder.</summary>
    OutsideStore,

    /// <summary>The file is not a PNG, JPEG, GIF, WebP or BMP image.</summary>
    UnsupportedType,

    /// <summary>The file is larger than the served maximum.</summary>
    TooLarge,

    /// <summary>The journal or the file could not be read.</summary>
    ReadFailed,

    /// <summary>The file is on the machine of a session of the fleet: this computer cannot open it.</summary>
    Remote,
}

/// <summary>One image of a persisted user message, or the reason it is not served.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="MediaType">The media type found in the file's own header; null unless read.</param>
/// <param name="Bytes">The file content; null unless read.</param>
public sealed record PromptImageReadResult(PromptImageReadStatus Status, string? MediaType = null, byte[]? Bytes = null);

/// <summary>
/// Reads the images a persisted user message or tool result refers to. The record names the path of each image
/// file; a frontend gets the images by index and never the paths.
/// </summary>
public static class PromptImageHistory
{
    /// <summary>Largest image file served, in bytes.</summary>
    public const int MaximumImageBytes = 8 * 1024 * 1024;

    /// <summary>Most attachments <see cref="ListAttachmentsAsync"/> lists for one session: the newest ones.</summary>
    public const int MaximumListedAttachments = 2000;

    /// <summary>Lists the attachments of a session in journal order, keeping only the newest entries during the scan.</summary>
    /// <param name="store">The session store that owns the journal.</param>
    /// <param name="sessionId">An existing session identifier.</param>
    /// <param name="cancellationToken">Cancels lookup, admission or scanning.</param>
    /// <returns>The newest attachments, including their original indexes within their records.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is null.</exception>
    /// <exception cref="ArgumentException">The session identifier is blank.</exception>
    /// <exception cref="IOException">The journal is missing or cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Journal access is denied.</exception>
    /// <exception cref="OperationCanceledException">The read is canceled.</exception>
    public static async Task<SessionAttachmentList> ListAttachmentsAsync(FileSystemAgentSessionStore store, string sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var attachments = new Queue<SessionAttachmentEntry>();
        var truncated = false;
        await store.ReadAttachmentRecordsAsync(sessionId, Visit, cancellationToken).ConfigureAwait(false);
        return new(attachments.ToArray(), truncated);

        void Visit(AgentSessionHistoryEntry record)
        {
            if (record.Event is not AgentContentCompletedEvent { Kind: AgentContentKind.User or AgentContentKind.ToolOutput } message) return;
            var fromUser = message.Kind == AgentContentKind.User;
            var tool = !fromUser && message.Details is { ValueKind: JsonValueKind.Object } details && Text(details, "toolName") is { } name
                ? Label(name) : null;
            Append(ReadImages(message.Details), SessionAttachmentKind.Image);
            if (fromUser) Append(ReadFiles(message.Details), SessionAttachmentKind.File);

            void Append(IReadOnlyList<PromptImageAttachmentReference> items, SessionAttachmentKind kind)
            {
                for (var index = 0; index < items.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (attachments.Count == MaximumListedAttachments)
                    {
                        attachments.Dequeue();
                        truncated = true;
                    }

                    var item = items[index];
                    var file = FileName(item.Path);
                    var mediaType = PromptImageAttachmentStore.ValidMediaType(item.MediaType) ? item.MediaType
                        : kind == SessionAttachmentKind.Image ? "image/*" : "application/octet-stream";
                    attachments.Enqueue(new(record.Offset, index, kind, Label(item.Title), mediaType, fromUser, tool, message.Timestamp,
                        file.Length <= 200 && !file.Any(char.IsControl) ? file : ""));
                }
            }
        }
    }

    // Display names sometimes repeat an absolute path. Keep only the name and bound retained text even
    // for the live tool, which does not go through the desktop's history projection.
    private static string Label(string text)
    {
        text = text.Trim();
        if (text.StartsWith('/') || text.StartsWith('\\') || text.Length > 1 && text[1] == ':' && char.IsAsciiLetter(text[0]))
            text = FileName(text);
        if (text.Length <= 256) return text;
        return text[..(char.IsHighSurrogate(text[255]) ? 255 : 256)];
    }

    /// <summary>
    /// Lists the images recorded in the details of a user message or of a tool result, in the order their
    /// indexes name them.
    /// </summary>
    /// <param name="details">The details of a completed user or tool-output content event.</param>
    /// <returns>
    /// The <c>localImage</c> input items, then the entries of a legacy <c>attachments</c> list, then the
    /// <c>localImage</c> items of a tool result. A missing title is the name of the file the tool read, when it read one
    /// alone (<c>readFiles</c>), else the name of the saved file; a missing media type is <c>image/*</c>.
    /// </returns>
    public static IReadOnlyList<PromptImageAttachmentReference> ReadImages(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } root) return [];
        var images = new List<PromptImageAttachmentReference>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
                if (IsLocalImage(item)) Add(images, Text(item, "path"), Text(item, "displayName"), Text(item, "mediaType"));
        }

        if (root.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (var attachment in attachments.EnumerateArray())
                if (attachment.ValueKind == JsonValueKind.Object)
                    Add(images, Text(attachment, "path"), Text(attachment, "title"), Text(attachment, "mediaType"));
        }

        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("items", out var resultItems) && resultItems.ValueKind == JsonValueKind.Array)
        {
            // A tool that read one picture (Claude Code's Read) names it by its file, not by the copy the session saved.
            var read = ReadFileName(root);
            foreach (var item in resultItems.EnumerateArray())
                if (IsLocalImage(item)) Add(images, Text(item, "path"), Text(item, "displayName") ?? read, Text(item, "mediaType"));
        }

        return images;
    }

    // The name of the one file a tool read, as its details record it; null when it read none or several.
    private static string? ReadFileName(JsonElement details)
    {
        if (!details.TryGetProperty("readFiles", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 1) return null;
        var file = files[0];
        if (file.ValueKind != JsonValueKind.String) return null;
        string? path;
        try { path = file.GetString(); }
        catch (InvalidOperationException) { return null; } // An escaped unpaired surrogate is not text.
        return string.IsNullOrWhiteSpace(path) || FileName(path) is not { Length: > 0 } name ? null : name;
    }

    /// <summary>Lists the files attached to a user message (its <c>localFile</c> input items), in their order.</summary>
    /// <param name="details">The details of a completed user content event.</param>
    /// <returns>The files; a missing title is the file name and a missing media type is <c>application/octet-stream</c>.</returns>
    public static IReadOnlyList<PromptImageAttachmentReference> ReadFiles(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        var files = new List<PromptImageAttachmentReference>();
        foreach (var item in items.EnumerateArray())
        {
            if (!IsLocalFile(item) || Text(item, "path") is not { Length: > 0 } path) continue;
            var title = Text(item, "displayName");
            var mediaType = Text(item, "mediaType");
            files.Add(new(string.IsNullOrWhiteSpace(title) ? FileName(path) : title, path, string.IsNullOrWhiteSpace(mediaType) ? "application/octet-stream" : mediaType));
        }

        return files;
    }

    /// <summary>Reads the identity the client gave the prompt of a user message (<see cref="CodeAlta.Agent.AgentInput.ClientRequestId"/>).</summary>
    /// <param name="details">The details of a completed user content event.</param>
    /// <returns>The identity, or null when the message has none or it is not a plain identity of at most 256 characters.</returns>
    public static string? ReadClientRequestId(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } root || Text(root, "clientRequestId") is not { Length: > 0 and <= 256 } value) return null;
        return value.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c) || char.IsSurrogate(c)) ? null : value;
    }

    /// <summary>Tells whether an item of a user message is a file the user attached.</summary>
    /// <param name="item">One element of an <c>items</c> list.</param>
    /// <returns>True for an object whose <c>$type</c> is <c>localFile</c>.</returns>
    public static bool IsLocalFile(JsonElement item)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("$type", out var type)
            && type.ValueKind == JsonValueKind.String && type.ValueEquals("localFile");

    /// <summary>Tells whether an item of a user message or of a tool result is a local image.</summary>
    /// <param name="item">One element of an <c>items</c> list.</param>
    /// <returns>True for an object whose <c>$type</c> is <c>localImage</c>.</returns>
    public static bool IsLocalImage(JsonElement item)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("$type", out var type)
            && type.ValueKind == JsonValueKind.String && type.ValueEquals("localImage");

    /// <summary>Removes from the text of a user message the lines that name its image files.</summary>
    /// <param name="content">The recorded text of the message.</param>
    /// <param name="images">The images of the message, from <see cref="ReadImages"/>.</param>
    /// <returns>
    /// The text without one <c>Local image (title): path</c> or <c>Local image: path</c> line per image, taken
    /// from the end; everything else, including what the user typed, is unchanged.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static string RemoveImageLines(string content, IReadOnlyList<PromptImageAttachmentReference> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        return RemoveLines(content, images.Select(static image => ($"Local image ({image.Title}): {image.Path}", $"Local image: {image.Path}")).ToArray());
    }

    /// <summary>Removes from the text of a user message the lines that name its attached files.</summary>
    /// <param name="content">The recorded text of the message.</param>
    /// <param name="files">The files of the message, from <see cref="ReadFiles"/>.</param>
    /// <returns>The text without one <c>Attached file (title): path</c> line per file, taken from the end.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static string RemoveFileLines(string content, IReadOnlyList<PromptImageAttachmentReference> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return RemoveLines(content, files.Select(static file => ($"Attached file ({file.Title}): {file.Path}", $"Attached file ({FileName(file.Path)}): {file.Path}")).ToArray());
    }

    /// <summary>Removes from the text of a user message the lines that name its images and its attached files.</summary>
    /// <param name="content">The recorded text of the message.</param>
    /// <param name="details">The details of the message.</param>
    /// <returns>The text without those lines.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> is null.</exception>
    public static string RemoveAttachmentLines(string content, JsonElement? details)
        => RemoveFileLines(RemoveImageLines(content, ReadImages(details)), ReadFiles(details));

    // Removes one line per entry, the last one that is either of its two forms.
    private static string RemoveLines(string content, IReadOnlyList<(string Titled, string Untitled)> entries)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (entries.Count == 0 || content.Length == 0) return content;
        var lines = content.Split('\n');
        var removed = new bool[lines.Length];
        var any = false;
        for (var image = entries.Count - 1; image >= 0; image--)
        {
            var (titled, untitled) = entries[image];
            for (var line = lines.Length - 1; line >= 0; line--)
            {
                if (removed[line]) continue;
                var text = lines[line].AsSpan().TrimEnd('\r');
                if (!text.SequenceEqual(titled) && !text.SequenceEqual(untitled)) continue;
                removed[line] = any = true;
                break;
            }
        }

        if (!any) return content;
        var result = new StringBuilder(content.Length);
        var first = true;
        for (var line = 0; line < lines.Length; line++)
        {
            if (removed[line]) continue;
            if (!first) result.Append('\n');
            result.Append(lines[line]);
            first = false;
        }

        // The separator before a removed last line goes with it.
        if (removed[^1] && result.Length > 0 && result[^1] == '\r') result.Length--;
        return result.ToString();
    }

    /// <summary>Reads an image file when it is a file of a session's prompt-image folder.</summary>
    /// <param name="directory">The session's prompt-image folder.</param>
    /// <param name="path">The path a user message recorded.</param>
    /// <param name="maximumBytes">Largest file read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The bytes and the media type found in the file's header, or the reason for the refusal.</returns>
    /// <remarks>
    /// The folder and every folder below it down to the file must be ordinary directories: a symbolic link or a
    /// junction is refused, like a path that leaves the folder. The read uses the checked file handle.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="directory"/> is blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumBytes"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException">The read is canceled.</exception>
    public static async Task<PromptImageReadResult> ReadFileAsync(string directory, string path, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumBytes, 0);
        static PromptImageReadResult Refused(PromptImageReadStatus status) => new(status);
        cancellationToken.ThrowIfCancellationRequested();
        var located = OpenFile(directory, path, out _, out var opened);
        if (located != PromptImageReadStatus.Ok) return Refused(located);
        try
        {
            await using var stream = opened!;
            var length = stream.Length;
            if (length > maximumBytes || length >= int.MaxValue) return Refused(PromptImageReadStatus.TooLarge);
            // One byte more than the length shows a file that grew past the maximum while it was read.
            var buffer = new byte[(int)length + 1];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }

            if (count > maximumBytes) return Refused(PromptImageReadStatus.TooLarge);
            var bytes = buffer.AsSpan(0, count).ToArray();
            return FindMediaType(bytes) is { } mediaType ? new(PromptImageReadStatus.Ok, mediaType, bytes) : Refused(PromptImageReadStatus.UnsupportedType);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Refused(PromptImageReadStatus.MissingFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return Refused(PromptImageReadStatus.ReadFailed);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return Refused(PromptImageReadStatus.OutsideStore); // Not a path this platform can name.
        }
    }

    /// <summary>Finds a file a record names when it is a file of a session's attachment folder.</summary>
    /// <param name="directory">The session's attachment folder.</param>
    /// <param name="path">The path a record names.</param>
    /// <param name="fullPath">The full path of the file; null unless <see cref="PromptImageReadStatus.Ok"/>.</param>
    /// <returns>
    /// <see cref="PromptImageReadStatus.Ok"/>; <see cref="PromptImageReadStatus.OutsideStore"/> for a path that leaves the
    /// folder, goes through a symbolic link or a junction, or is not one this platform can name;
    /// <see cref="PromptImageReadStatus.MissingFile"/> when the file is not there; or
    /// <see cref="PromptImageReadStatus.ReadFailed"/>.
    /// </returns>
    /// <remarks>The folder and every folder below it down to the file must be ordinary directories. The check is not atomic with what the caller does next.</remarks>
    /// <exception cref="ArgumentException"><paramref name="directory"/> is blank.</exception>
    public static PromptImageReadStatus LocateFile(string directory, string path, out string? fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var status = OpenFile(directory, path, out fullPath, out var opened);
        opened?.Dispose();
        return status;
    }

    private static PromptImageReadStatus OpenFile(string directory, string path, out string? fullPath, out FileStream? opened)
    {
        fullPath = null;
        opened = null;
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path)) return PromptImageReadStatus.OutsideStore;
        // Reject network and device paths before normalization can probe a share for a short name.
        if (OperatingSystem.IsWindows() && (path[1] != ':' || path.AsSpan(2).Contains(':'))) return PromptImageReadStatus.OutsideStore;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var full = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (full.Length <= root.Length + 1 || !full.StartsWith(root, comparison) || full[root.Length] != Path.DirectorySeparatorChar)
                return PromptImageReadStatus.OutsideStore;
            // Keep the session's own spelling of the root even on case-sensitive Windows directories.
            if (OperatingSystem.IsWindows()) full = string.Concat(root, full.AsSpan(root.Length));
            // Resolve links above the session's attachment folder (for example a relocated ~/.alta),
            // while checking the attachment folder itself and every segment below it without following links.
            var parent = Path.GetDirectoryName(root);
            var physicalRoot = parent is { Length: > 0 } ? Path.Combine(PhysicalPath.Resolve(parent), Path.GetFileName(root)) : root;
            var physicalFull = string.Concat(physicalRoot, full.AsSpan(root.Length));
            try
            {
                // Walk by handle from the attachment folder: no segment below it can redirect the read, and a hard link or a pipe is not a saved copy.
                opened = parent is { Length: > 0 }
                    ? RegularFileHandles.OpenGranted(physicalFull, physicalRoot, write: false)
                    : RegularFileHandles.OpenRegular(physicalFull, physicalRoot, write: false);
            }
            catch (UnauthorizedAccessException)
            {
                return ClassifyRejected(physicalRoot, physicalFull);
            }

            fullPath = physicalFull;
            return PromptImageReadStatus.Ok;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return PromptImageReadStatus.ReadFailed;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return PromptImageReadStatus.OutsideStore; // Not a path this platform can name.
        }
    }

    // OpenGranted/OpenRegular refuses absent entries, links, directories and hard links with the same exception.
    private static PromptImageReadStatus ClassifyRejected(string physicalRoot, string physicalFull)
    {
        var segments = physicalFull[(physicalRoot.Length + 1)..].Split(Path.DirectorySeparatorChar);
        var current = physicalRoot;
        for (var index = 0; index <= segments.Length; index++)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return PromptImageReadStatus.MissingFile;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                return PromptImageReadStatus.ReadFailed;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0) return PromptImageReadStatus.OutsideStore;
            if (((attributes & FileAttributes.Directory) != 0) == (index == segments.Length)) return PromptImageReadStatus.MissingFile;
            if (index < segments.Length) current = Path.Combine(current, segments[index]);
        }

        return PromptImageReadStatus.OutsideStore;
    }

    /// <summary>Names the image format a file starts with.</summary>
    /// <param name="bytes">The start of the file, or all of it.</param>
    /// <returns>The media type of a PNG, JPEG, GIF, WebP or BMP image; otherwise null.</returns>
    public static string? FindMediaType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return "image/png";
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff])) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        // A bitmap has a 14-byte file header and at least a 12-byte information header.
        if (bytes.Length >= 26 && bytes.StartsWith("BM"u8)) return "image/bmp";
        return null;
    }

    private static void Add(List<PromptImageAttachmentReference> images, string? path, string? title, string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        images.Add(new(string.IsNullOrWhiteSpace(title) ? FileName(path) : title, path, string.IsNullOrWhiteSpace(mediaType) ? "image/*" : mediaType));
    }

    // A recorded path may come from the other platform: both separators end the folder part.
    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; } // An escaped unpaired surrogate is not text.
    }
}

/// <summary>Where the saved copy of a file attached to a user message is, or why it is not found.</summary>
/// <param name="Status">The outcome, as <see cref="PromptImageHistory.LocateFile"/> says it.</param>
/// <param name="Path">The full path of the file; null unless <see cref="PromptImageReadStatus.Ok"/>.</param>
public sealed record AttachedFileLocation(PromptImageReadStatus Status, string? Path);

/// <summary>What an attachment of a session is.</summary>
public enum SessionAttachmentKind
{
    /// <summary>An image of a user message or of a tool result (<see cref="PromptImageHistory.ReadImages"/>).</summary>
    Image,

    /// <summary>A file attached to a user message (<see cref="PromptImageHistory.ReadFiles"/>).</summary>
    File,
}

/// <summary>One attachment a session keeps: where its record is in the journal, and what it is.</summary>
/// <param name="Offset">The journal offset of the user message or tool result that names the attachment.</param>
/// <param name="Index">The index of the attachment among those of its kind in the record.</param>
/// <param name="Kind">Whether it is an image or another file.</param>
/// <param name="Title">The title the record gives it, or the name of its file.</param>
/// <param name="MediaType">The media type the record gives it: <c>image/*</c> or <c>application/octet-stream</c> when it gives none.</param>
/// <param name="FromUser">Whether the user gave it in a message, rather than a tool in its result.</param>
/// <param name="ToolName">The name of the tool whose result holds it; null for an attachment of the user.</param>
/// <param name="Timestamp">When the record was written.</param>
/// <param name="FileName">The name of its saved copy in the folder of the session, never a path.</param>
public sealed record SessionAttachmentEntry(long Offset, int Index, SessionAttachmentKind Kind, string Title, string MediaType, bool FromUser, string? ToolName,
    DateTimeOffset Timestamp, string FileName);

/// <summary>The attachments a session keeps, in journal order.</summary>
/// <param name="Attachments">The attachments, at most <see cref="PromptImageHistory.MaximumListedAttachments"/> of the newest.</param>
/// <param name="Truncated">Whether the session has older attachments that are not listed.</param>
public sealed record SessionAttachmentList(IReadOnlyList<SessionAttachmentEntry> Attachments, bool Truncated);
