using CodeAlta.Artifacts;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>
/// The picture of what a comment is about: the part of the window around the element or the area the person pointed
/// at, taken when they point, and kept with the review once they wrote their comment.
/// </content>
internal sealed partial class ArtifactsService
{
    /// <summary>The largest side of a picture, in the pixels of the window's page.</summary>
    internal const int MaximumPictureSide = 4096;

    // The pictures that wait for their comment: a few, the newest kept.
    private const int MaximumWaitingPictures = 4;

    // The bytes a PNG file starts with.
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly List<(string Id, string Token, byte[] Bytes)> _waitingPictures = [];

    /// <summary>
    /// Gets what takes a picture of a part of the page of a window, as a PNG: given the label of the window and the
    /// rectangle, in the pixels of that page, it gives the bytes, or null when the window cannot be drawn now. Null for
    /// a host that takes none.
    /// </summary>
    internal Func<string?, int, int, int, int, CancellationToken, Task<byte[]?>>? CapturePicture { get; init; }

    /// <summary>
    /// Takes a picture of a part of the window for a view: what the person points at in the page of the artifact. The
    /// picture waits here for the comment they write (<see cref="CommentAsync"/> is given its id), and is kept nowhere
    /// when they write none.
    /// </summary>
    [NeoRpcMethod("capture", TimeoutMilliseconds = 15_000)]
    public Task<ArtifactCaptureResponse> CaptureAsync(ArtifactCaptureRequest request, NeoRpcContext context, CancellationToken cancellationToken)
        => CaptureAsync(request, context.ViewLabel, cancellationToken);

    // (The label of the window that asks: the picture is of its page.)
    internal async Task<ArtifactCaptureResponse> CaptureAsync(ArtifactCaptureRequest request, string? label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (CapturePicture is not { } capture) return new("unavailable");
        if (!IsPageRect(request.X, request.Y, request.Width, request.Height) || request.X < 0 || request.Y < 0 || request.Width < 8 || request.Height < 8
            || request.Width > MaximumPictureSide || request.Height > MaximumPictureSide || request.X > 100_000 || request.Y > 100_000)
        {
            return new("invalid");
        }

        try
        {
            // A window that is not drawn may never answer: the wait is bounded.
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(TimeSpan.FromSeconds(8));
            var bytes = await capture(label, (int)Math.Floor(request.X), (int)Math.Floor(request.Y), (int)Math.Ceiling(request.Width), (int)Math.Ceiling(request.Height), bounded.Token).ConfigureAwait(false);
            if (bytes is null) return new("unavailable");
            if (bytes.Length > ArtifactService.MaximumReviewAttachmentBytes) return new("too_large");
            if (!bytes.AsSpan().StartsWith(PngSignature)) return new("failed");
            var id = Guid.NewGuid().ToString("N");
            lock (_waitingPictures)
            {
                // (A view has one picture that waits: the person points again, and the picture before is of nothing.)
                _waitingPictures.RemoveAll(waiting => waiting.Token == view.Token || _views!.Find(waiting.Token) is null);
                if (_waitingPictures.Count >= MaximumWaitingPictures) _waitingPictures.RemoveAt(0);
                _waitingPictures.Add((id, view.Token, bytes));
            }

            return new("ok", id);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new("unavailable");
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or ArgumentException or IOException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A picture of what a comment is about could not be taken.");
            return new("unavailable");
        }
    }

    // The picture that waits under an id for a view, taken from those that wait; null when there is none (it was
    // replaced, or its view is gone): the comment is then written without a picture.
    private byte[]? TakePicture(string? id, string token)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_waitingPictures)
        {
            var at = _waitingPictures.FindIndex(waiting => waiting.Id == id && waiting.Token == token);
            if (at < 0) return null;
            var bytes = _waitingPictures[at].Bytes;
            _waitingPictures.RemoveAt(at);
            return bytes;
        }
    }

    // The path, inside the review folder, of the picture of a thread: the one its first comment names, when it is one.
    internal static string? PictureOf(ArtifactReviewThread? thread)
        => thread?.Comments.FirstOrDefault()?.Attachments?.FirstOrDefault(static path => path is not null && path.StartsWith(PicturesFolder + "/", StringComparison.Ordinal)
            && path.EndsWith(".png", StringComparison.Ordinal) && ArtifactPath.IsSafe(path));

    // The folder of the pictures, inside the review folder.
    internal const string PicturesFolder = "pictures";

    /// <summary>Gives the picture of what a thread is about, for the panel of the comments: its bytes in base64.</summary>
    [NeoRpcMethod("picture")]
    public async Task<ArtifactPictureResponse> PictureAsync(ArtifactCommentThreadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (string.IsNullOrEmpty(request.Thread)) return new("invalid");
        try
        {
            if (_artifacts!.ReadReview(view.Folder) is not { State: not ArtifactManifestState.Invalid, Comments: { } comments }) return new("invalid_review");
            if (PictureOf(comments.Threads.FirstOrDefault(thread => thread?.Id == request.Thread)) is not { } path) return new("not_found");
            var file = new FileInfo(ArtifactPath.Combine(ArtifactService.GetReviewFolder(view.Folder), path));
            // (A link is not followed, and a file that is no picture of this size is none.)
            if (!file.Exists || file.LinkTarget is not null || file.Length is 0 or > ArtifactService.MaximumReviewAttachmentBytes) return new("not_found");
            var bytes = await File.ReadAllBytesAsync(file.FullName, cancellationToken).ConfigureAwait(false);
            return bytes.AsSpan().StartsWith(PngSignature) ? new("ok", Convert.ToBase64String(bytes)) : new("not_found");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The picture of a comment could not be read.");
            return new("failed");
        }
    }
}

/// <summary>A part of the page of the window to take a picture of, for a view.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="X">The left of the part, in the pixels of the page of the window.</param>
/// <param name="Y">Its top.</param>
/// <param name="Width">Its width.</param>
/// <param name="Height">Its height.</param>
internal sealed record ArtifactCaptureRequest(string ExpectedEpoch, string Token, double X, double Y, double Width, double Height);

/// <summary>A picture that waits for its comment.</summary>
/// <param name="Status"><c>ok</c>; <c>unavailable</c> (no picture can be taken now); <c>too_large</c>; <c>invalid</c>; <c>failed</c>; or why the view is not there.</param>
/// <param name="Id">What names the picture for the comment; null unless the status is <c>ok</c>.</param>
internal sealed record ArtifactCaptureResponse(string Status, string? Id = null);

/// <summary>The picture of what a thread is about.</summary>
/// <param name="Status"><c>ok</c>; <c>not_found</c> (the thread has none); <c>invalid</c>; <c>invalid_review</c>; <c>failed</c>; or why the view is not there.</param>
/// <param name="Png">The bytes of the PNG, in base64; null unless the status is <c>ok</c>.</param>
internal sealed record ArtifactPictureResponse(string Status, string? Png = null);
