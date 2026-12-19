using CodeAlta.Artifacts;
using CodeAlta.Browser.Tools;
using CodeAlta.Core.IO;
using CodeAlta.LiveTool;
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

    // Serialize live and off-screen captures of the same artifact, not unrelated cards.
    private readonly FilePathLocks _bannerLocks = new();

    private readonly List<(string Id, string Token, byte[] Bytes)> _waitingPictures = [];

    /// <summary>
    /// Gets what takes a picture of a part of the page of a window, as a PNG: given the label of the window, the
    /// rectangle in CSS pixels, and the window's CSS viewport size, it gives the bytes, or null when the window cannot
    /// be drawn now. Null for a host that takes none.
    /// </summary>
    internal Func<string?, int, int, int, int, double, double, CancellationToken, Task<byte[]?>>? CapturePicture { get; init; }

    /// <summary>
    /// Gets what takes a JPEG preview thumbnail of an artifact view's visible region for its catalog card.
    /// </summary>
    internal Func<string?, int, int, int, int, double, double, CancellationToken, Task<byte[]?>>? CaptureBannerPicture { get; init; }

    /// <summary>
    /// Gets an optional test override for headless banner rendering (defaults to <see cref="ArtifactBannerRenderer.RenderAsync"/>).
    /// </summary>
    internal Func<string, ArtifactManifest, CancellationToken, Task<byte[]>>? RenderHeadlessBanner { get; init; }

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
            || request.Width > MaximumPictureSide || request.Height > MaximumPictureSide || request.X > 100_000 || request.Y > 100_000
            || !double.IsFinite(request.ViewportWidth) || !double.IsFinite(request.ViewportHeight) || request.ViewportWidth < 0 || request.ViewportHeight < 0)
        {
            return new("invalid");
        }

        try
        {
            // A window that is not drawn may never answer: the wait is bounded.
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(TimeSpan.FromSeconds(8));
            var bytes = await capture(label, (int)Math.Floor(request.X), (int)Math.Floor(request.Y), (int)Math.Ceiling(request.Width), (int)Math.Ceiling(request.Height), request.ViewportWidth, request.ViewportHeight, bounded.Token).ConfigureAwait(false);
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
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or ArgumentException or IOException or NeoAstra.NeoAstraException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A picture of what a comment is about could not be taken.");
            return new("unavailable");
        }
    }

    /// <summary>
    /// Captures a JPEG preview thumbnail of the artifact view and saves it to <c>card/banner.jpg</c> unless the
    /// manifest declares a different custom banner image.
    /// </summary>
    [NeoRpcMethod("captureBanner", TimeoutMilliseconds = 15_000)]
    public Task<ArtifactBannerCaptureResponse> CaptureBannerAsync(ArtifactCaptureRequest request, NeoRpcContext context, CancellationToken cancellationToken)
        => CaptureBannerAsync(request, context.ViewLabel, cancellationToken);

    internal async Task<ArtifactBannerCaptureResponse> CaptureBannerAsync(ArtifactCaptureRequest request, string? label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (view.FromOutside || view.Document is not null) return new("read_only");
        if (CaptureBannerPicture is not { } capture) return new("unavailable");
        if (!IsPageRect(request.X, request.Y, request.Width, request.Height) || request.X < 0 || request.Y < 0 || request.Width < 32 || request.Height < 32
            || request.Width > MaximumPictureSide || request.Height > MaximumPictureSide || request.X > 100_000 || request.Y > 100_000
            || !double.IsFinite(request.ViewportWidth) || !double.IsFinite(request.ViewportHeight) || request.ViewportWidth < 0 || request.ViewportHeight < 0)
        {
            return new("invalid");
        }

        try
        {
            if ((await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false)).FromOutside) return new("read_only");
            if (BannerBlocker(view.Folder, request.Force, out var manifest) is { } blocked) return new(blocked);

            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(TimeSpan.FromSeconds(8));
            var bytes = await capture(label, (int)Math.Floor(request.X), (int)Math.Floor(request.Y), (int)Math.Ceiling(request.Width), (int)Math.Ceiling(request.Height), request.ViewportWidth, request.ViewportHeight, bounded.Token).ConfigureAwait(false);
            bounded.Token.ThrowIfCancellationRequested();
            if (bytes is null) return new("unavailable");
            // Do not queue a window screenshot behind a slow Chromium render: the region may no longer be on screen.
            using var held = await _bannerLocks.AcquireAsync(view.Folder, bounded.Token).ConfigureAwait(false);
            if (ArtifactOf(request.ExpectedEpoch, request.Token, out status) is null) return new(status);
            return new(await SaveBannerAsync(view.Folder, manifest!.Id, bytes, request.Force, bounded.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new("unavailable");
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or ArgumentException or IOException or UnauthorizedAccessException or NeoAstra.NeoAstraException or TimeoutException or InvalidDataException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A preview banner of an artifact could not be captured.");
            return new("unavailable");
        }
    }

    private static string? BannerBlocker(string folder, bool force, out ArtifactManifest? manifest)
    {
        var read = ArtifactService.ReadManifest(folder);
        manifest = read.Manifest;
        if (manifest is null || read.State == ArtifactManifestState.Invalid) return "invalid_artifact";
        if (!read.IsWritable) return "read_only";
        if (ArtifactBannerRenderer.HasCustomBanner(manifest)) return "custom";
        if (!ArtifactBannerRenderer.CanWriteBanner(folder)) return "refused";
        if (!force && ArtifactBannerRenderer.HasValidBanner(folder, manifest)) return "exists";
        return null;
    }

    private async Task<string> SaveBannerAsync(string folder, string? id, byte[] bytes, bool force, CancellationToken cancellationToken)
    {
        if (bytes.Length > ArtifactBannerRenderer.MaximumBannerBytes) return "too_large";
        if (!ArtifactBannerRenderer.IsValidImage(bytes, "image/jpeg")) return "failed";
        // An external writer, another window or a generation step may have replaced the artifact or its banner.
        if ((await _places!.LocateAsync(folder, cancellationToken).ConfigureAwait(false)).FromOutside) return "read_only";
        // If the file was missing at the final check, never clobber one created during the disk flush.
        var overwrite = force || File.Exists(Path.Combine(folder, ArtifactService.AutoBannerPath));
        if (BannerBlocker(folder, force, out var current) is { } blocked) return blocked;
        if (current!.Id != id) return "invalid_artifact";
        await ArtifactBannerRenderer.WriteBannerAtomicallyAsync(folder, bytes, overwrite, cancellationToken).ConfigureAwait(false);
        return "ok";
    }

    /// <summary>
    /// Force-renders an artifact's preview banner (<c>card/banner.jpg</c>) off-screen in a sealed Chromium browser
    /// from its primary surface (first slide, primary artboard, or entry page). Works from both an open artifact tab
    /// and the Artifacts catalog without requiring an open view.
    /// </summary>
    [NeoRpcMethod("refreshBanner", TimeoutMilliseconds = 75_000)]
    public async Task<ArtifactBannerRefreshResponse> RefreshBannerAsync(ArtifactBannerRefreshRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || _places is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (request.Folder is not { Length: > 0 and <= MaximumPathUnits } folder || !Path.IsPathFullyQualified(folder)) return new("invalid");

        try
        {
            using var held = await _bannerLocks.AcquireAsync(folder, cancellationToken).ConfigureAwait(false);
            var place = await _places.LocateAsync(folder, cancellationToken).ConfigureAwait(false);
            if (place.FromOutside) return new("read_only");
            if (!File.Exists(Path.Combine(place.Folder, ArtifactManifest.FileName))) return new("not_found");
            if (BannerBlocker(place.Folder, true, out var manifest) is { } blocked) return new(blocked);
            if (RenderHeadlessBanner is null && !ArtifactBannerRenderer.IsBrowserAvailable)
                return new("chromium_unavailable");

            await _artifacts.EnsureGeneratedAsync(place.Folder, place.Repository?.ProjectPath, cancellationToken).ConfigureAwait(false);
            if (BannerBlocker(place.Folder, true, out var current) is { } changed) return new(changed);
            if (current!.Id != manifest!.Id) return new("invalid_artifact");

            var bytes = RenderHeadlessBanner is not null
                ? await RenderHeadlessBanner(place.Folder, current, cancellationToken).ConfigureAwait(false)
                : (await ArtifactBannerRenderer.RenderAsync(place.Folder, current, ArtifactLibraries.ShippedFolder(),
                    requestedTarget: null, requestedWidth: null, requestedHeight: null, cancellationToken).ConfigureAwait(false)).Bytes;
            return new(await SaveBannerAsync(place.Folder, current.Id, bytes, true, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new("unavailable");
        }
        catch (FileNotFoundException)
        {
            return new("not_found");
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException or TimeoutException or PagePrintException or System.Text.Json.JsonException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A preview banner of an artifact could not be refreshed.");
            return new("failed", exception.Message);
        }
    }

    // The picture that waits under an id for a view; null when there is none (it was replaced, or its view is gone):
    // the comment is then written without a picture. It waits on until its comment is written (`Forget`), so that a
    // comment that could not be written is written again with it.
    private byte[]? WaitingPicture(string? id, string token)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_waitingPictures)
        {
            var at = _waitingPictures.FindIndex(waiting => waiting.Id == id && waiting.Token == token);
            return at < 0 ? null : _waitingPictures[at].Bytes;
        }
    }

    // The picture of a comment that was written is one that waits no more.
    private void Forget(string? id)
    {
        lock (_waitingPictures) _waitingPictures.RemoveAll(waiting => waiting.Id == id);
    }

    // The path, inside the review folder, of the picture of a thread: the one its first comment names, when it is one.
    internal static string? PictureOf(ArtifactReviewThread? thread)
        => thread?.Comments.FirstOrDefault()?.Attachments?.FirstOrDefault(static path => path is not null && path.StartsWith(PicturesFolder + "/", StringComparison.Ordinal)
            && path.EndsWith(".png", StringComparison.Ordinal) && ArtifactPath.IsSafe(path));

    // The folder of the pictures, inside the review folder.
    internal const string PicturesFolder = "pictures";

    // The file of the picture of a thread, when it is one: a file of the review folder itself (no link, and in no
    // folder that is a link), of the size of a picture, that starts as a PNG does. The one check for whoever shows the
    // picture or tells a session where it is: a file put under its name later is given to neither.
    internal static FileInfo? PictureFileOf(string reviewFolder, ArtifactReviewThread? thread)
    {
        if (PictureOf(thread) is not { } path) return null;
        try
        {
            var file = new FileInfo(ArtifactPath.Combine(reviewFolder, path));
            if (!file.Exists || file.LinkTarget is not null || file.Directory is not { LinkTarget: null } || file.Length is 0 or > ArtifactService.MaximumReviewAttachmentBytes) return null;
            Span<byte> start = stackalloc byte[8];
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && start.SequenceEqual(PngSignature) ? file : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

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
            if (PictureFileOf(ArtifactService.GetReviewFolder(view.Folder), comments.Threads.FirstOrDefault(thread => thread?.Id == request.Thread)) is not { } file) return new("not_found");
            var bytes = await File.ReadAllBytesAsync(file.FullName, cancellationToken).ConfigureAwait(false);
            return bytes.Length <= ArtifactService.MaximumReviewAttachmentBytes && bytes.AsSpan().StartsWith(PngSignature) ? new("ok", Convert.ToBase64String(bytes)) : new("not_found");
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
/// <param name="X">The left of the part, in CSS pixels of the window.</param>
/// <param name="Y">Its top, in CSS pixels of the window.</param>
/// <param name="Width">Its width, in CSS pixels of the window.</param>
/// <param name="Height">Its height, in CSS pixels of the window.</param>
/// <param name="ViewportWidth">The visible width of the window in CSS pixels, used to scale into the captured viewport bitmap; 0 falls back to 1:1 pixels.</param>
/// <param name="ViewportHeight">The visible height of the window in CSS pixels, used to scale into the captured viewport bitmap; 0 falls back to 1:1 pixels.</param>
/// <param name="Force">True when explicitly requested by the user to replace an existing automatic preview banner.</param>
internal sealed record ArtifactCaptureRequest(string ExpectedEpoch, string Token, double X, double Y, double Width, double Height, double ViewportWidth = 0, double ViewportHeight = 0, bool Force = false);

/// <summary>A picture that waits for its comment.</summary>
/// <param name="Status"><c>ok</c>; <c>unavailable</c> (no picture can be taken now); <c>too_large</c>; <c>invalid</c>; <c>failed</c>; or why the view is not there.</param>
/// <param name="Id">What names the picture for the comment; null unless the status is <c>ok</c>.</param>
internal sealed record ArtifactCaptureResponse(string Status, string? Id = null);

/// <summary>Outcome of capturing an automatic preview banner thumbnail for an artifact view.</summary>
/// <param name="Status"><c>ok</c>; <c>exists</c> (a valid banner already exists and <c>Force</c> was false); <c>custom</c> (manifest specifies a custom banner); <c>read_only</c>; <c>unavailable</c>; <c>too_large</c>; <c>invalid</c>; <c>refused</c>; <c>failed</c>; or why the view is not there.</param>
internal sealed record ArtifactBannerCaptureResponse(string Status);

/// <summary>Request to force-render an artifact's preview banner (<c>card/banner.jpg</c>) off-screen.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Folder">The full path of the artifact folder.</param>
internal sealed record ArtifactBannerRefreshRequest(string ExpectedEpoch, string Folder);

/// <summary>Outcome of force-rendering an artifact's preview banner.</summary>
/// <param name="Status"><c>ok</c>; <c>custom</c>; <c>read_only</c>; <c>chromium_unavailable</c>; <c>not_found</c>; <c>invalid_artifact</c>; <c>invalid</c>; <c>refused</c>; <c>unavailable</c>; <c>stale_epoch</c>; or <c>failed</c>.</param>
/// <param name="Error">Optional diagnostic message when the banner could not be refreshed.</param>
internal sealed record ArtifactBannerRefreshResponse(string Status, string? Error = null);

/// <summary>The picture of what a thread is about.</summary>
/// <param name="Status"><c>ok</c>; <c>not_found</c> (the thread has none); <c>invalid</c>; <c>invalid_review</c>; <c>failed</c>; or why the view is not there.</param>
/// <param name="Png">The bytes of the PNG, in base64; null unless the status is <c>ok</c>.</param>
internal sealed record ArtifactPictureResponse(string Status, string? Png = null);
