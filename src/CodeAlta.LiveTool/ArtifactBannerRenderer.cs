using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Browser.Tools;
using SkiaSharp;

namespace CodeAlta.LiveTool;

/// <summary>Resolved target document and viewport for capturing an artifact's catalog card banner.</summary>
/// <param name="TargetPath">Artifact-relative path to render (for example <c>generated/slides/intro.html</c>, <c>generated/boards/overview.html</c>, or <c>index.html</c>).</param>
/// <param name="ViewportWidth">Viewport width in CSS pixels.</param>
/// <param name="ViewportHeight">Viewport height in CSS pixels.</param>
internal sealed record ArtifactBannerTarget(string TargetPath, int ViewportWidth, int ViewportHeight);

/// <summary>Result of rendering and saving an artifact's catalog card banner.</summary>
/// <param name="BannerPath">Artifact-relative path of the written banner (<c>card/banner.jpg</c>).</param>
/// <param name="TargetPath">Artifact-relative document that was rendered.</param>
/// <param name="Width">Output image width in pixels.</param>
/// <param name="Height">Output image height in pixels.</param>
/// <param name="Bytes">Encoded JPEG size in bytes.</param>
internal sealed record ArtifactBannerResult(string BannerPath, string TargetPath, int Width, int Height, int Bytes);

/// <summary>
/// Renders an artifact's own primary visual surface (first slide, primary artboard, or entry page) in a sealed
/// offline headless Chromium browser and saves a crisp JPEG thumbnail to <c>card/banner.jpg</c>.
/// </summary>
internal static class ArtifactBannerRenderer
{
    /// <summary>Default viewport width for plain HTML/Markdown pages.</summary>
    internal const int DefaultPageViewportWidth = 1280;

    /// <summary>Default viewport height for plain HTML/Markdown pages (16:9).</summary>
    internal const int DefaultPageViewportHeight = 720;

    /// <summary>Maximum encoded banner width in pixels.</summary>
    internal const int MaximumBannerWidth = 960;

    /// <summary>Maximum encoded banner file size in bytes (1 MiB, matching card preview limit).</summary>
    internal const int MaximumBannerBytes = 1024 * 1024;

    private const int MinimumViewportWidth = 320;
    private const int MaximumViewportWidth = 3840;
    private const int MinimumViewportHeight = 200;
    private const int MaximumViewportHeight = 2160;

    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> RiffSignature => "RIFF"u8;
    private static ReadOnlySpan<byte> WebpSignature => "WEBP"u8;

    /// <summary>Gets whether a local Chromium browser is available for headless banner rendering.</summary>
    internal static bool IsBrowserAvailable => PagePrinter.IsAvailable;

    /// <summary>Gets whether <paramref name="manifest"/> declares a custom card banner other than the automatic <c>card/banner.jpg</c>.</summary>
    internal static bool HasCustomBanner(ArtifactManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Card?.Banner is { Length: > 0 } declared
            && !string.Equals(declared.Replace('\\', '/'), ArtifactService.AutoBannerPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets whether <paramref name="folder"/> already has a custom banner declared in <paramref name="manifest"/> or a
    /// non-empty, valid raster image file at one of the automatic <c>card/banner.*</c> paths.
    /// </summary>
    internal static bool HasValidBanner(string folder, ArtifactManifest manifest)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(manifest);
        if (HasCustomBanner(manifest)) return true;

        var declared = manifest.Card?.Banner?.Replace('\\', '/');
        if (!string.IsNullOrEmpty(declared))
            return IsValidBannerFile(folder, declared);

        return IsValidBannerFile(folder, ArtifactService.AutoBannerPath)
            || IsValidBannerFile(folder, "card/banner.png")
            || IsValidBannerFile(folder, "card/banner.webp");
    }

    /// <summary>Checks whether <paramref name="bytes"/> start with a recognized raster image header matching <paramref name="contentType"/>.</summary>
    internal static bool HasValidImageSignature(ReadOnlySpan<byte> bytes, string contentType)
    {
        if (string.Equals(contentType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
            return bytes.Length >= JpegSignature.Length && bytes.StartsWith(JpegSignature);
        if (string.Equals(contentType, "image/png", StringComparison.OrdinalIgnoreCase))
            return bytes.Length >= PngSignature.Length && bytes.StartsWith(PngSignature);
        if (string.Equals(contentType, "image/webp", StringComparison.OrdinalIgnoreCase))
            return bytes.Length >= 12 && bytes[..4].SequenceEqual(RiffSignature) && bytes.Slice(8, 4).SequenceEqual(WebpSignature);
        return bytes.Length > 0;
    }

    private static bool IsValidBannerFile(string folder, string relativePath)
    {
        if (!ArtifactPath.IsSafe(relativePath)) return false;
        try
        {
            if (ArtifactContent.Resolve(folder, relativePath, plain: false) is not { } resolved) return false;
            var info = new FileInfo(resolved.FullPath);
            if (!info.Exists || info.Length is <= 0 or > MaximumBannerBytes) return false;
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            if (info.Directory is { } dir && (dir.LinkTarget is not null || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))) return false;
            Span<byte> header = stackalloc byte[12];
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            return HasValidImageSignature(header[..read], resolved.ContentType);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Chooses which document and viewport inside <paramref name="folder"/> should be rendered for the card banner.
    /// Prefers the first artboard declared in <c>generated/board.json</c> (Slide 1 for Slides, System Overview for
    /// Design System), falling back to the manifest's entry document.
    /// </summary>
    internal static ArtifactBannerTarget ResolveTarget(
        string folder,
        ArtifactManifest manifest,
        string? requestedTarget = null,
        int? requestedWidth = null,
        int? requestedHeight = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(manifest);

        var artboards = TryReadBoardArtboards(folder);
        string? targetPath = null;
        var defaultWidth = DefaultPageViewportWidth;
        var defaultHeight = DefaultPageViewportHeight;

        if (!string.IsNullOrWhiteSpace(requestedTarget))
        {
            var trimmed = requestedTarget.Trim();
            var matchedBoard = artboards.FirstOrDefault(b => string.Equals(b.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (matchedBoard is not null)
            {
                targetPath = matchedBoard.File;
                defaultWidth = matchedBoard.Width;
                defaultHeight = matchedBoard.Height;
            }
            else
            {
                var normalized = trimmed.Replace('\\', '/').TrimStart('/');
                if (!ArtifactPath.IsSafe(normalized))
                    throw new ArgumentException($"The target `{requestedTarget}` is not a valid artboard id or artifact-relative path.", nameof(requestedTarget));
                targetPath = normalized;
            }
        }
        else if (artboards.Count > 0)
        {
            var primary = artboards[0];
            targetPath = primary.File;
            defaultWidth = primary.Width;
            defaultHeight = primary.Height;
        }
        else
        {
            targetPath = manifest.Entry ?? ArtifactContent.IndexDocument;
        }

        if (ArtifactContent.Resolve(folder, targetPath, plain: false) is not { } resolved || !File.Exists(resolved.FullPath))
            throw new FileNotFoundException($"The artifact document `{targetPath}` does not exist.");

        if (!IsRenderableDocument(resolved.Path))
            throw new ArgumentException($"The target `{targetPath}` is not an HTML or Markdown document.", nameof(requestedTarget));

        var width = Math.Clamp(requestedWidth ?? defaultWidth, MinimumViewportWidth, MaximumViewportWidth);
        var height = Math.Clamp(requestedHeight ?? defaultHeight, MinimumViewportHeight, MaximumViewportHeight);
        return new ArtifactBannerTarget(resolved.Path, width, height);
    }

    /// <summary>
    /// Captures the resolved target of <paramref name="folder"/> in a sealed offline browser, scales and encodes it as
    /// JPEG, and writes it atomically to <c>card/banner.jpg</c>.
    /// </summary>
    internal static async Task<ArtifactBannerResult> CaptureAsync(
        string folder,
        ArtifactManifest manifest,
        string? hostLibraries,
        string? requestedTarget,
        int? requestedWidth,
        int? requestedHeight,
        CancellationToken cancellationToken)
    {
        var target = ResolveTarget(folder, manifest, requestedTarget, requestedWidth, requestedHeight);
        var encodedPath = string.Join('/', target.TargetPath.Split('/').Select(Uri.EscapeDataString));

        var pngBytes = await PagePrinter.CaptureSealedSiteAsync(
            (viewPrefix, relativePath, accept) =>
            {
                var file = ArtifactBrowserPages.FileOf(folder, document: null, hostLibraries, viewPrefix, head: false, relativePath, accept);
                return new SealedSiteResponse(file.Status, file.ContentType, file.Body);
            },
            encodedPath,
            target.ViewportWidth,
            target.ViewportHeight,
            PagePrinter.DefaultTimeout,
            cancellationToken).ConfigureAwait(false);

        var (jpegBytes, outWidth, outHeight) = ScaleAndEncodeJpeg(pngBytes, MaximumBannerWidth);
        await WriteBannerAtomicallyAsync(folder, jpegBytes, cancellationToken).ConfigureAwait(false);
        return new ArtifactBannerResult(ArtifactService.AutoBannerPath, target.TargetPath, outWidth, outHeight, jpegBytes.Length);
    }

    /// <summary>Scales a captured PNG down to at most <paramref name="maxWidth"/> and encodes it as an opaque JPEG within <see cref="MaximumBannerBytes"/>.</summary>
    internal static (byte[] JpegBytes, int Width, int Height) ScaleAndEncodeJpeg(ReadOnlySpan<byte> pngBytes, int maxWidth)
    {
        using var source = SKBitmap.Decode(pngBytes)
            ?? throw new InvalidDataException("The captured screenshot could not be decoded.");
        if (source.Width <= 0 || source.Height <= 0)
            throw new InvalidDataException("The captured screenshot is empty.");

        var outWidth = source.Width;
        var outHeight = source.Height;
        if (maxWidth > 0 && outWidth > maxWidth)
        {
            outHeight = Math.Max(1, (int)Math.Round(source.Height * (maxWidth / (double)source.Width)));
            outWidth = maxWidth;
        }

        var info = new SKImageInfo(outWidth, outHeight, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var target = new SKBitmap(info);
        using (var canvas = new SKCanvas(target))
        {
            canvas.Clear(SKColors.Black);
            var sampling = outWidth == source.Width && outHeight == source.Height
                ? SKSamplingOptions.Default
                : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
            canvas.DrawBitmap(source, new SKRect(0, 0, source.Width, source.Height), new SKRect(0, 0, outWidth, outHeight), sampling);
        }

        using var image = SKImage.FromBitmap(target);
        foreach (var quality in new[] { 84, 72, 60, 48 })
        {
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, quality);
            var bytes = encoded?.ToArray();
            if (bytes is { Length: > 0 and <= MaximumBannerBytes })
                return (bytes, outWidth, outHeight);
        }

        throw new InvalidDataException("The rendered banner image exceeds the 1 MiB card preview limit.");
    }

    internal static async Task WriteBannerAtomicallyAsync(string folder, byte[] jpegBytes, CancellationToken cancellationToken)
    {
        var targetPath = ArtifactPath.Combine(folder, ArtifactService.AutoBannerPath);
        var cardDirPath = Path.GetDirectoryName(targetPath)!;
        var cardDir = new DirectoryInfo(cardDirPath);
        if (cardDir.Exists && (cardDir.LinkTarget is not null || cardDir.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("The `card/` folder cannot be a symbolic link or junction.");
        if (!cardDir.Exists) Directory.CreateDirectory(cardDirPath);

        var targetInfo = new FileInfo(targetPath);
        if (targetInfo.Exists && (targetInfo.LinkTarget is not null || targetInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("The banner file `card/banner.jpg` cannot be a symbolic link.");

        var tempPath = Path.Combine(cardDirPath, $".banner-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(jpegBytes, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            throw;
        }
    }

    private static bool IsRenderableDocument(string path)
        => path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)
           || ArtifactMarkdownPage.IsMarkdown(path);

    private sealed record BoardArtboardEntry(string Id, string File, int Width, int Height);

    private static List<BoardArtboardEntry> TryReadBoardArtboards(string folder)
    {
        var result = new List<BoardArtboardEntry>();
        var boardPath = Path.Combine(folder, "generated", "board.json");
        if (!File.Exists(boardPath)) return result;
        try
        {
            using var stream = File.OpenRead(boardPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("artboards", out var artboards)
                || artboards.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var item in artboards.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                var file = item.TryGetProperty("file", out var fileEl) && fileEl.ValueKind == JsonValueKind.String ? fileEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(file)) continue;
                var normalizedFile = file.Replace('\\', '/').TrimStart('/');
                if (!ArtifactPath.IsSafe(normalizedFile)) continue;
                var width = item.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w) && w > 0 ? w : DefaultPageViewportWidth;
                var height = item.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h) && h > 0 ? h : DefaultPageViewportHeight;
                result.Add(new BoardArtboardEntry(id, normalizedFile, width, height));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Fall back to manifest entry if board.json is unreadable.
        }

        return result;
    }
}
