using NeoAstra;
using SkiaSharp;

namespace CodeAlta.Desktop.Artifacts;

/// <summary>
/// Captures a rectangular region of a live desktop window view without triggering a visual flash.
/// </summary>
/// <remarks>
/// On Windows WebView2, passing <see cref="NeoCaptureOptions.Region"/> invokes CDP <c>Page.captureScreenshot</c>
/// with a <c>clip</c> rectangle, which makes Chromium temporarily override the live visual viewport to move the
/// clipped region to <c>(0, 0)</c> for one compositor frame, flashing the artifact pane over the left side of the
/// window. Capturing the full visible viewport without <c>Region</c> reads the live compositor surface directly
/// with no viewport override, and we crop (and optionally scale/re-encode) the requested rectangle in memory with
/// SkiaSharp. Once NeoAstra crops from a non-clipped viewport capture on Windows, callers can return to
/// <see cref="NeoCaptureOptions.Region"/>.
/// </remarks>
internal static class ArtifactRegionCapture
{
    /// <summary>Maximum width in pixels of an automatic catalog banner preview.</summary>
    internal const int MaximumBannerWidth = 960;

    /// <summary>
    /// Captures the full visible viewport of <paramref name="label"/> on the UI dispatcher and crops the requested
    /// CSS-pixel rectangle in memory.
    /// </summary>
    internal static async Task<byte[]?> CaptureAsync(
        NeoApplication application,
        string? label,
        int x,
        int y,
        int width,
        int height,
        double viewportWidth,
        double viewportHeight,
        SKEncodedImageFormat format,
        int quality,
        int maxWidth,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(application);
        if (label is null) return null;

        var capturing = await application.Dispatcher.InvokeAsync(
            () => application.TryGetView(label, out var shown) && shown is not null
                ? shown.CaptureAsync(new NeoCaptureOptions { Format = NeoCaptureFormat.Png }, cancellationToken).AsTask()
                : null,
            cancellationToken).ConfigureAwait(false);
        if (capturing is null) return null;

        var full = await capturing.ConfigureAwait(false);
        return CropAndEncode(full.Data.Span, x, y, width, height, viewportWidth, viewportHeight, format, quality, maxWidth);
    }

    /// <summary>
    /// Crops a CSS-pixel rectangle from a full-viewport screenshot and encodes it in the requested format.
    /// </summary>
    internal static byte[]? CropAndEncode(
        ReadOnlySpan<byte> fullViewportImage,
        double x,
        double y,
        double width,
        double height,
        double viewportWidth,
        double viewportHeight,
        SKEncodedImageFormat format,
        int quality,
        int maxWidth = 0)
    {
        if (fullViewportImage.IsEmpty || width <= 0 || height <= 0) return null;

        using var source = SKBitmap.Decode(fullViewportImage);
        if (source is null || source.Width <= 0 || source.Height <= 0) return null;

        var scaleX = viewportWidth > 0 && double.IsFinite(viewportWidth) ? source.Width / viewportWidth : 1.0;
        var scaleY = viewportHeight > 0 && double.IsFinite(viewportHeight) ? source.Height / viewportHeight : 1.0;

        var left = Math.Clamp((int)Math.Floor(x * scaleX), 0, source.Width - 1);
        var top = Math.Clamp((int)Math.Floor(y * scaleY), 0, source.Height - 1);
        var right = Math.Clamp((int)Math.Ceiling((x + width) * scaleX), left + 1, source.Width);
        var bottom = Math.Clamp((int)Math.Ceiling((y + height) * scaleY), top + 1, source.Height);

        var cropWidth = right - left;
        var cropHeight = bottom - top;
        if (cropWidth < 1 || cropHeight < 1) return null;

        var outWidth = cropWidth;
        var outHeight = cropHeight;
        if (maxWidth > 0 && outWidth > maxWidth)
        {
            outHeight = Math.Max(1, (int)Math.Round(cropHeight * (maxWidth / (double)cropWidth)));
            outWidth = maxWidth;
        }

        var info = format == SKEncodedImageFormat.Jpeg
            ? new SKImageInfo(outWidth, outHeight, SKColorType.Rgba8888, SKAlphaType.Opaque)
            : new SKImageInfo(outWidth, outHeight, source.ColorType, source.AlphaType);

        using var target = new SKBitmap(info);
        using (var canvas = new SKCanvas(target))
        {
            canvas.Clear(format == SKEncodedImageFormat.Jpeg ? SKColors.Black : SKColors.Transparent);
            var sampling = outWidth == cropWidth && outHeight == cropHeight
                ? SKSamplingOptions.Default
                : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
            canvas.DrawBitmap(source, new SKRect(left, top, right, bottom), new SKRect(0, 0, outWidth, outHeight), sampling);
        }

        using var image = SKImage.FromBitmap(target);
        using var encoded = image.Encode(format, quality);
        return encoded?.ToArray();
    }
}
