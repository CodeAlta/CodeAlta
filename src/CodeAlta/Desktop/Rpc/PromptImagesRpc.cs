using System.Globalization;
using CodeAlta.Agent.Runtime;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Orchestration.Runtime;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Serves the images of a persisted user message to the desktop window's timeline, one image per request, and lists
/// every image of a session for its images window.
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
    private readonly Func<string, CancellationToken, Task<SessionImageList>>? _list;
    private readonly string? _epoch;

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
        : this((sessionId, offset, index, token) => hosts.Resolve(sessionId).ReadPromptImageAsync(sessionId, offset, index, token),
            (sessionId, token) => hosts.Resolve(sessionId).ReadSessionImagesAsync(sessionId, token), epoch)
    {
        ArgumentNullException.ThrowIfNull(hosts);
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

    /// <summary>Creates the service over a literal image read and a literal list of the images of a session.</summary>
    /// <param name="read">Reads the image at (session, record offset, image index).</param>
    /// <param name="list">Lists the images of a session.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="read"/> or <paramref name="list"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal PromptImagesService(Func<string, long, int, CancellationToken, Task<PromptImageReadResult>> read,
        Func<string, CancellationToken, Task<SessionImageList>> list, string epoch)
        : this(read, epoch)
    {
        ArgumentNullException.ThrowIfNull(list);
        _list = list;
    }

    /// <summary>Lists the images of a session, in the order of its conversation, without their paths.</summary>
    [NeoRpcMethod("list")]
    public async Task<PromptImageListResponse> ListAsync(PromptImageListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_list is null) return Unlisted("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Unlisted("stale_epoch");
        if (!Identity(request.SessionId)) return Unlisted("invalid");
        cancellationToken.ThrowIfCancellationRequested();
        Task<SessionImageList> listing;
        // Only the synchronous shared gate refusal is capacity; an admitted read reports its failure when awaited.
        try { listing = _list(request.SessionId, cancellationToken); }
        catch (ObjectDisposedException) { return Unlisted("closed"); }
        catch (InvalidOperationException) { return Unlisted("capacity"); }
        SessionImageList list;
        try { list = await listing.ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OwnedWorkspaceBusyException) { return Unlisted("capacity"); }
        catch (ObjectDisposedException) { return Unlisted("closed"); }
        catch (AgentSessionHistoryException exception) when (exception.Code == "missing_session") { return Unlisted("missing_session"); }
        catch (Exception) { return Unlisted("read_failed"); } // Never serialize exception details: they name absolute paths.
        var images = new PromptImageListEntry[list.Images.Count];
        for (var index = 0; index < images.Length; index++)
        {
            var image = list.Images[index];
            images[index] = new(image.Offset.ToString(CultureInfo.InvariantCulture), image.Index, HistoryImageProjection.Title(image.Title, "image"),
                HistoryImageProjection.MediaType(image.MediaType), image.FromUser,
                image.ToolName is { } tool ? HistoryImageProjection.Title(tool, "tool") : null, image.Timestamp);
        }

        return new("ok", images, list.Truncated);
    }

    private static PromptImageListResponse Unlisted(string status) => new(status, null, false);

    /// <summary>Returns one image of a persisted user message as base64.</summary>
    [NeoRpcMethod("read")]
    public async Task<PromptImageResponse> ReadAsync(PromptImageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_read is null) return Refused("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Refused("stale_epoch");
        if (!Identity(request.SessionId) || request.Index < 0 || request.Offset is not { Length: >= 1 and <= 19 } text
            || text.Any(static character => character is < '0' or > '9')
            || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var offset)) return Refused("invalid");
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

/// <summary>Asks for the list of the images of a session.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="SessionId">The session.</param>
internal sealed record PromptImageListRequest(string ExpectedEpoch, string SessionId);

/// <summary>The images of a session, or the reason they are not listed.</summary>
/// <param name="Status">
/// <c>ok</c>, or <c>unavailable</c>, <c>stale_epoch</c>, <c>invalid</c>, <c>capacity</c>, <c>closed</c>,
/// <c>missing_session</c> or <c>read_failed</c>.
/// </param>
/// <param name="Images">The images in the order of the conversation, newest last; null unless <c>ok</c>.</param>
/// <param name="Truncated">Whether the session has older images that are not listed.</param>
internal sealed record PromptImageListResponse(string Status, IReadOnlyList<PromptImageListEntry>? Images, bool Truncated);

/// <summary>One image of a session: where the page reads it (<see cref="PromptImagesService.ReadAsync"/>), and what it is.</summary>
/// <param name="Offset">The journal offset of the user message or tool result that holds it.</param>
/// <param name="Index">Its index among the images of that record.</param>
/// <param name="Title">Its title, without control characters.</param>
/// <param name="MediaType">Its recorded media type, or null when it is not one of an image.</param>
/// <param name="FromUser">Whether the user gave it in a message, rather than a tool in its result.</param>
/// <param name="Tool">The tool whose result holds it; null for an image of the user.</param>
/// <param name="Timestamp">When its record was written.</param>
internal sealed record PromptImageListEntry(string Offset, int Index, string Title, string? MediaType, bool FromUser, string? Tool, DateTimeOffset Timestamp);
