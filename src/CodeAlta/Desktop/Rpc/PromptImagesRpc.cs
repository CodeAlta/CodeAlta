using System.Globalization;
using CodeAlta.Agent.Runtime;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Orchestration.Runtime;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Serves the images of a persisted user message to the desktop window's timeline, one image per request, lists every
/// attachment of a session for its attachments window, and shows an attached file in the file manager.
/// </summary>
/// <remarks>
/// A request names a session, the journal offset of a user message and the index of one of its images
/// (<see cref="HistoryImage.Index"/>). The path is taken from the journal record, never from the request, and
/// the file is served only from the session's prompt-image folder, as a PNG, JPEG, GIF, WebP or BMP image of
/// at most <see cref="PromptImageHistory.MaximumImageBytes"/>. Reading is not tied to a project: the images
/// of an archived project's sessions are served like any other. The host of the session reads the file: the
/// images of a session of another machine come from that machine.
/// </remarks>
[NeoRpcService("promptImages", Version = 1)]
internal sealed class PromptImagesService
{
    private readonly Func<string, long, int, CancellationToken, Task<PromptImageReadResult>>? _read;
    private readonly Func<string, CancellationToken, Task<SessionAttachmentList>>? _list;
    private readonly Func<string, long, int, CancellationToken, Task<AttachedFileLocation>>? _locate;
    private readonly SessionHostRegistry? _hosts;
    private readonly string? _epoch;

    /// <summary>Shows a file in the file manager, its folder open and the file selected; the one of the system by default.</summary>
    internal Func<string, bool> RevealFile { get; init; } = DesktopFileReveal.Show;

    /// <summary>Creates an unavailable service for launches without an owned host.</summary>
    internal PromptImagesService()
    {
    }

    /// <summary>Creates the service for an owned host.</summary>
    /// <param name="hosts">The hosts of the sessions: an image is read from the files of the machine that owns its session.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="hosts"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal PromptImagesService(SessionHostRegistry hosts, string epoch)
        : this((sessionId, offset, index, token) => hosts.Resolve(sessionId).ReadPromptImageAsync(sessionId, offset, index, token), epoch)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        _hosts = hosts;
    }

    /// <summary>Creates the service over a literal image read.</summary>
    /// <param name="read">Reads the image at (session, record offset, image index).</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="read"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal PromptImagesService(Func<string, long, int, CancellationToken, Task<PromptImageReadResult>> read, string epoch)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        _read = read;
        _epoch = epoch;
    }

    /// <summary>Creates the service over a literal image read, list of the attachments of a session and lookup of an attached file.</summary>
    /// <param name="read">Reads the image at (session, record offset, image index).</param>
    /// <param name="list">Lists the attachments of a session.</param>
    /// <param name="locate">Finds the file at (session, record offset, file index) on this computer.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="read"/>, <paramref name="list"/> or <paramref name="locate"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal PromptImagesService(Func<string, long, int, CancellationToken, Task<PromptImageReadResult>> read,
        Func<string, CancellationToken, Task<SessionAttachmentList>> list, Func<string, long, int, CancellationToken, Task<AttachedFileLocation>> locate, string epoch)
        : this(read, epoch)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(locate);
        _list = list;
        _locate = locate;
    }

    /// <summary>Lists the attachments of a session, images and files, in the order of its conversation, without their paths.</summary>
    [NeoRpcMethod("list")]
    public async Task<PromptAttachmentListResponse> ListAsync(PromptAttachmentListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_hosts is null && _list is null) return Unlisted("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Unlisted("stale_epoch");
        if (!Identity(request.SessionId)) return Unlisted("invalid");
        cancellationToken.ThrowIfCancellationRequested();
        Task<SessionAttachmentList> listing;
        // Only the synchronous shared gate refusal is capacity; an admitted read reports its failure when awaited.
        // Use the host that actually supplied the list, even if fleet membership changes during the read.
        var host = _hosts?.Resolve(request.SessionId);
        try { listing = host is null ? _list!(request.SessionId, cancellationToken) : host.ReadSessionAttachmentsAsync(request.SessionId, cancellationToken); }
        catch (ObjectDisposedException) { return Unlisted("closed"); }
        catch (InvalidOperationException) { return Unlisted("capacity"); }
        SessionAttachmentList list;
        try { list = await listing.ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OwnedWorkspaceBusyException) { return Unlisted("capacity"); }
        catch (ObjectDisposedException) { return Unlisted("closed"); }
        catch (AgentSessionHistoryException exception) when (exception.Code == "missing_session") { return Unlisted("missing_session"); }
        catch (Exception) { return Unlisted("read_failed"); } // Never serialize exception details: they name absolute paths.
        cancellationToken.ThrowIfCancellationRequested();
        if (list.Attachments.Count > PromptImageHistory.MaximumListedAttachments) return Unlisted("read_failed");
        var attachments = new PromptAttachmentListEntry[list.Attachments.Count];
        for (var index = 0; index < attachments.Length; index++)
        {
            var attachment = list.Attachments[index];
            var image = attachment.Kind == SessionAttachmentKind.Image;
            attachments[index] = new(image ? "image" : "file", attachment.Offset.ToString(CultureInfo.InvariantCulture), attachment.Index,
                HistoryImageProjection.Title(attachment.Title, image ? "image" : "file"),
                image ? HistoryImageProjection.MediaType(attachment.MediaType) : HistoryImageProjection.FileMediaType(attachment.MediaType), attachment.FromUser,
                attachment.ToolName is { } tool ? HistoryImageProjection.Title(tool, "tool") : null, attachment.Timestamp);
        }

        return new("ok", attachments, list.Truncated, DesktopFileReveal.Available && host?.MachineId is null);
    }

    private static PromptAttachmentListResponse Unlisted(string status) => new(status, null, false, false);

    /// <summary>Shows the saved copy of a file attached to a persisted user message in the file manager of this computer.</summary>
    /// <remarks>The path is taken from the journal record, never from the request, and only a file of the session's attachment folder is shown.</remarks>
    [NeoRpcMethod("revealFile")]
    public async Task<PromptFileRevealResponse> RevealFileAsync(PromptFileRevealRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if ((_hosts is null && _locate is null) || !DesktopFileReveal.Available) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (!Identity(request.SessionId) || request.Index < 0 || !Offset(request.Offset, out var offset)) return new("invalid");
        cancellationToken.ThrowIfCancellationRequested();
        Task<AttachedFileLocation> locating;
        var host = _hosts?.Resolve(request.SessionId);
        if (host?.MachineId is not null) return new("remote");
        try { locating = host is null ? _locate!(request.SessionId, offset, request.Index, cancellationToken)
            : host.LocateAttachedFileAsync(request.SessionId, offset, request.Index, cancellationToken); }
        catch (ObjectDisposedException) { return new("closed"); }
        catch (InvalidOperationException) { return new("capacity"); }
        AttachedFileLocation located;
        try { located = await locating.ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OwnedWorkspaceBusyException) { return new("capacity"); }
        catch (ObjectDisposedException) { return new("closed"); }
        catch (Exception) { return new("read_failed"); } // Never serialize exception details: they name absolute paths.
        cancellationToken.ThrowIfCancellationRequested();
        return located.Status switch
        {
            PromptImageReadStatus.Ok when located.Path is { } path => new(RevealFile(path) ? "ok" : "failed"),
            PromptImageReadStatus.MissingSession => new("missing_session"),
            PromptImageReadStatus.MissingRecord => new("missing_record"),
            PromptImageReadStatus.MissingImage or PromptImageReadStatus.MissingFile => new("missing_file"),
            PromptImageReadStatus.OutsideStore => new("outside_store"),
            PromptImageReadStatus.Remote => new("remote"),
            _ => new("read_failed"),
        };
    }

    /// <summary>Returns one image of a persisted user message as base64.</summary>
    [NeoRpcMethod("read")]
    public async Task<PromptImageResponse> ReadAsync(PromptImageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_read is null) return Refused("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Refused("stale_epoch");
        if (!Identity(request.SessionId) || request.Index < 0 || !Offset(request.Offset, out var offset)) return Refused("invalid");
        cancellationToken.ThrowIfCancellationRequested();
        Task<PromptImageReadResult> reading;
        // Only the synchronous shared gate refusal is capacity; an admitted read reports its failure when awaited.
        try { reading = _read(request.SessionId, offset, request.Index, cancellationToken); }
        catch (ObjectDisposedException) { return Refused("closed"); }
        catch (InvalidOperationException) { return Refused("capacity"); }
        PromptImageReadResult result;
        try { result = await reading.ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OwnedWorkspaceBusyException) { return Refused("capacity"); }
        catch (ObjectDisposedException) { return Refused("closed"); }
        catch (Exception) { return Refused("read_failed"); } // Never serialize exception details: they name absolute paths.
        return result.Status switch
        {
            PromptImageReadStatus.Ok when result is { MediaType: { } mediaType, Bytes: { } bytes } => new("ok", mediaType, Convert.ToBase64String(bytes)),
            PromptImageReadStatus.MissingSession => Refused("missing_session"),
            PromptImageReadStatus.MissingRecord => Refused("missing_record"),
            PromptImageReadStatus.MissingImage => Refused("missing_image"),
            PromptImageReadStatus.MissingFile => Refused("missing_file"),
            PromptImageReadStatus.OutsideStore => Refused("outside_store"),
            PromptImageReadStatus.UnsupportedType => Refused("unsupported_type"),
            PromptImageReadStatus.TooLarge => Refused("too_large"),
            _ => Refused("read_failed"),
        };
    }

    private static PromptImageResponse Refused(string status) => new(status, null, null);

    // A journal offset as a history row or the list of attachments gives it: canonical decimal digits.
    private static bool Offset(string? text, out long offset)
    {
        offset = 0;
        return text is { Length: >= 1 and <= 19 } && !text.Any(static character => character is < '0' or > '9')
            && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out offset);
    }

    private static bool Identity(string? value)
        => value is { Length: >= 1 and <= 256 } && !string.IsNullOrWhiteSpace(value) && value == value.Trim() && !value.Any(char.IsControl);
}

/// <summary>Asks for one image of a persisted user message.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="SessionId">The selected session.</param>
/// <param name="Offset">The journal offset of the user message, as its history row reported it.</param>
/// <param name="Index">The index of the image among those of the message.</param>
internal sealed record PromptImageRequest(string ExpectedEpoch, string SessionId, string Offset, int Index);

/// <summary>One image, or the reason it is not served.</summary>
/// <param name="Status">
/// <c>ok</c>, or <c>unavailable</c>, <c>stale_epoch</c>, <c>invalid</c>, <c>capacity</c>, <c>closed</c>,
/// <c>missing_session</c>, <c>missing_record</c>, <c>missing_image</c>, <c>missing_file</c>, <c>outside_store</c>,
/// <c>unsupported_type</c>, <c>too_large</c> or <c>read_failed</c>.
/// </param>
/// <param name="MediaType">The media type found in the file's header; null unless <c>ok</c>.</param>
/// <param name="Base64">The file content; null unless <c>ok</c>.</param>
internal sealed record PromptImageResponse(string Status, string? MediaType, string? Base64);

/// <summary>Asks for the list of the attachments of a session.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="SessionId">The session.</param>
internal sealed record PromptAttachmentListRequest(string ExpectedEpoch, string SessionId);

/// <summary>The attachments of a session, or the reason they are not listed.</summary>
/// <param name="Status">
/// <c>ok</c>, or <c>unavailable</c>, <c>stale_epoch</c>, <c>invalid</c>, <c>capacity</c>, <c>closed</c>,
/// <c>missing_session</c> or <c>read_failed</c>.
/// </param>
/// <param name="Attachments">The attachments in the order of the conversation, newest last; null unless <c>ok</c>.</param>
/// <param name="Truncated">Whether the session has older attachments that are not listed.</param>
/// <param name="CanReveal">Whether this computer can show a file in its file manager (<see cref="PromptImagesService.RevealFileAsync"/>).</param>
internal sealed record PromptAttachmentListResponse(string Status, IReadOnlyList<PromptAttachmentListEntry>? Attachments, bool Truncated, bool CanReveal);

/// <summary>
/// One attachment of a session: where the page reads an image (<see cref="PromptImagesService.ReadAsync"/>) or shows a file
/// (<see cref="PromptImagesService.RevealFileAsync"/>), and what it is.
/// </summary>
/// <param name="Kind"><c>image</c> or <c>file</c>.</param>
/// <param name="Offset">The journal offset of the user message or tool result that holds it.</param>
/// <param name="Index">Its index among the attachments of its kind in that record.</param>
/// <param name="Title">Its title, without control characters.</param>
/// <param name="MediaType">Its recorded media type; null for an image whose type is not one of an image, <c>application/octet-stream</c> for a file of unknown type.</param>
/// <param name="FromUser">Whether the user gave it in a message, rather than a tool in its result.</param>
/// <param name="Tool">The tool whose result holds it; null for an attachment of the user.</param>
/// <param name="Timestamp">When its record was written.</param>
internal sealed record PromptAttachmentListEntry(string Kind, string Offset, int Index, string Title, string? MediaType, bool FromUser, string? Tool, DateTimeOffset Timestamp);

/// <summary>Asks to show a file attached to a user message in the file manager of this computer.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="SessionId">The session.</param>
/// <param name="Offset">The journal offset of the user message, as the list of attachments gave it.</param>
/// <param name="Index">The index of the file among the files of the message.</param>
internal sealed record PromptFileRevealRequest(string ExpectedEpoch, string SessionId, string Offset, int Index);

/// <summary>Whether the file was shown.</summary>
/// <param name="Status">
/// <c>ok</c>, or <c>unavailable</c>, <c>stale_epoch</c>, <c>invalid</c>, <c>capacity</c>, <c>closed</c>, <c>missing_session</c>,
/// <c>missing_record</c>, <c>missing_file</c>, <c>outside_store</c>, <c>remote</c> (the file is on another machine of the fleet),
/// <c>read_failed</c> or <c>failed</c> (the file manager did not open).
/// </param>
internal sealed record PromptFileRevealResponse(string Status);
