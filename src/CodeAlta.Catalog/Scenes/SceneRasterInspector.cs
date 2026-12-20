using System.Buffers.Binary;
using System.Text;

namespace CodeAlta.Catalog.Scenes;

/// <summary>The role of a scene asset file, which determines its byte and pixel dimension limits.</summary>
public enum SceneAssetRole
{
    /// <summary>Pre-rendered thumbnail (<c>preview.webp</c>, etc.): up to 512 KiB, 1280×720.</summary>
    Preview,

    /// <summary>Main backdrop image (<c>backdrop.*</c>): up to 8 MiB, 4096×4096, 12 MP.</summary>
    Image,

    /// <summary>Optional shader emission/effect mask (<c>mask.png</c>, etc.): up to 4 MiB, 2048×2048.</summary>
    Mask,

    /// <summary>Optional custom WebGL1 fragment shader (<c>shader.frag</c>): up to 16 KiB.</summary>
    Shader,
}

/// <summary>Inspects raster scene assets by header magic bytes, dimensions, and single-frame guarantees without native dependencies.</summary>
public static class SceneRasterInspector
{
    /// <summary>Maximum preview image file size in bytes (512 KiB).</summary>
    public const int MaximumPreviewBytes = 512 * 1024;

    /// <summary>Maximum backdrop image file size in bytes (8 MiB).</summary>
    public const int MaximumImageBytes = 8 * 1024 * 1024;

    /// <summary>Maximum mask image file size in bytes (4 MiB).</summary>
    public const int MaximumMaskBytes = 4 * 1024 * 1024;

    /// <summary>Maximum total decoded megapixels for a backdrop image (12 MP).</summary>
    public const long MaximumImagePixels = 12_000_000L;

    /// <summary>Returns the maximum byte limit for an asset role.</summary>
    public static int MaxBytesFor(SceneAssetRole role) => role switch
    {
        SceneAssetRole.Preview => MaximumPreviewBytes,
        SceneAssetRole.Image => MaximumImageBytes,
        SceneAssetRole.Mask => MaximumMaskBytes,
        SceneAssetRole.Shader => SceneShaderPrecheck.MaximumShaderBytes,
        _ => MaximumImageBytes,
    };

    /// <summary>Returns whether a file extension is allowed for the given role.</summary>
    public static bool IsAllowedExtension(SceneAssetRole role, string extension)
    {
        var ext = extension.ToLowerInvariant();
        return role switch
        {
            SceneAssetRole.Preview => ext is ".webp" or ".png" or ".jpg" or ".jpeg" or ".svg",
            SceneAssetRole.Image => ext is ".webp" or ".png" or ".jpg" or ".jpeg" or ".avif" or ".svg",
            SceneAssetRole.Mask => ext is ".webp" or ".png" or ".jpg" or ".jpeg",
            SceneAssetRole.Shader => ext is ".frag" or ".glsl",
            _ => false,
        };
    }

    /// <summary>
    /// Validates raster magic bytes, ensures the image is static (not APNG or animated WebP), and checks decoded
    /// width, height, and pixel count against the limits of <paramref name="role"/>.
    /// </summary>
    /// <param name="bytes">Raw image bytes.</param>
    /// <param name="extension">Declared file extension (e.g. <c>.webp</c>).</param>
    /// <param name="role">Asset role determining limits.</param>
    /// <param name="contentType">Detected MIME content type when valid.</param>
    /// <param name="width">Decoded image width in pixels when valid.</param>
    /// <param name="height">Decoded image height in pixels when valid.</param>
    /// <param name="error">Validation error when invalid.</param>
    /// <returns><see langword="true"/> when valid.</returns>
    public static bool TryInspect(
        ReadOnlySpan<byte> bytes,
        string extension,
        SceneAssetRole role,
        out string contentType,
        out int width,
        out int height,
        out string? error)
    {
        contentType = string.Empty;
        width = 0;
        height = 0;
        error = null;

        var maxBytes = MaxBytesFor(role);
        if (bytes.Length == 0)
        {
            error = "Image file is empty.";
            return false;
        }

        if (bytes.Length > maxBytes)
        {
            error = $"Image exceeds the {maxBytes / 1024} KiB limit for {role.ToString().ToLowerInvariant()}.";
            return false;
        }

        var ext = extension.ToLowerInvariant();
        bool ok;
        switch (ext)
        {
            case ".png":
                contentType = "image/png";
                ok = TryInspectPng(bytes, out width, out height, out error);
                break;
            case ".jpg":
            case ".jpeg":
                contentType = "image/jpeg";
                ok = TryInspectJpeg(bytes, out width, out height, out error);
                break;
            case ".webp":
                contentType = "image/webp";
                ok = TryInspectWebp(bytes, out width, out height, out error);
                break;
            case ".avif":
                contentType = "image/avif";
                ok = TryInspectAvif(bytes, out width, out height, out error);
                break;
            default:
                error = $"Unsupported raster image extension '{extension}'.";
                return false;
        }

        if (!ok) return false;

        var (maxW, maxH, maxPixels) = role switch
        {
            SceneAssetRole.Preview => (1280, 720, 1280L * 720L),
            SceneAssetRole.Mask => (2048, 2048, 2048L * 2048L),
            _ => (4096, 4096, MaximumImagePixels),
        };

        if (width <= 0 || height <= 0 || width > maxW || height > maxH || (long)width * height > maxPixels)
        {
            error = $"Image dimensions {width}x{height} exceed the {maxW}x{maxH} ({maxPixels:N0} px) limit for {role.ToString().ToLowerInvariant()}.";
            return false;
        }

        return true;
    }

    private static bool TryInspectPng(ReadOnlySpan<byte> bytes, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;
        error = null;
        ReadOnlySpan<byte> sig = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
        if (bytes.Length < 33 || !bytes[..8].SequenceEqual(sig))
        {
            error = "File does not have a valid PNG header.";
            return false;
        }

        if (bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            error = "PNG is missing a leading IHDR chunk.";
            return false;
        }

        var w = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        if (w is 0 or > int.MaxValue || h is 0 or > int.MaxValue)
        {
            error = "PNG dimensions are invalid.";
            return false;
        }

        // Scan top-level chunk headers (capped) to reject animated APNG (acTL).
        var pos = 8;
        var chunks = 0;
        while (pos + 12 <= bytes.Length && chunks++ < 256)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(pos, 4));
            var type = bytes.Slice(pos + 4, 4);
            if (type[0] == (byte)'a' && type[1] == (byte)'c' && type[2] == (byte)'T' && type[3] == (byte)'L')
            {
                error = "Animated PNG (APNG) files are not permitted as static scene images.";
                return false;
            }

            if (type[0] == (byte)'I' && type[1] == (byte)'E' && type[2] == (byte)'N' && type[3] == (byte)'D') break;
            if (length > (uint)(bytes.Length - pos - 12)) break;
            pos += 12 + (int)length;
        }

        width = (int)w;
        height = (int)h;
        return true;
    }

    private static bool TryInspectJpeg(ReadOnlySpan<byte> bytes, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;
        error = null;
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            error = "File does not have a valid JPEG header.";
            return false;
        }

        var pos = 2;
        while (pos + 4 <= bytes.Length)
        {
            while (pos < bytes.Length && bytes[pos] == 0xFF) pos++;
            if (pos >= bytes.Length) break;
            var marker = bytes[pos++];
            if (marker is 0xD8 or 0xD9 or 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
            if (pos + 2 > bytes.Length) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos, 2));
            if (length < 2 || pos + length > bytes.Length) break;

            // SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (length < 7)
                {
                    error = "JPEG frame header is truncated.";
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos + 5, 2));
                if (width <= 0 || height <= 0)
                {
                    error = "JPEG dimensions are invalid.";
                    return false;
                }

                return true;
            }

            pos += length;
        }

        error = "Could not locate JPEG SOF dimensions.";
        return false;
    }

    private static bool TryInspectWebp(ReadOnlySpan<byte> bytes, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;
        error = null;
        if (bytes.Length < 20
            || bytes[0] != (byte)'R' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F' || bytes[3] != (byte)'F'
            || bytes[8] != (byte)'W' || bytes[9] != (byte)'E' || bytes[10] != (byte)'B' || bytes[11] != (byte)'P')
        {
            error = "File does not have a valid WebP RIFF header.";
            return false;
        }

        var chunk = Encoding.ASCII.GetString(bytes.Slice(12, 4));
        switch (chunk)
        {
            case "VP8X":
            {
                if (bytes.Length < 30)
                {
                    error = "WebP VP8X chunk is truncated.";
                    return false;
                }

                var flags = bytes[20];
                if ((flags & 0x02) != 0)
                {
                    error = "Animated WebP files are not permitted as static scene images.";
                    return false;
                }

                width = 1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16));
                height = 1 + (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16));
                return true;
            }
            case "VP8 ":
            {
                if (bytes.Length < 30 || bytes[23] != 0x9D || bytes[24] != 0x01 || bytes[25] != 0x2A)
                {
                    error = "WebP VP8 keyframe header is invalid.";
                    return false;
                }

                width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }
            case "VP8L":
            {
                if (bytes.Length < 25 || bytes[20] != 0x2F)
                {
                    error = "WebP VP8L header is invalid.";
                    return false;
                }

                var bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(21, 4));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return true;
            }
            default:
                error = $"Unsupported WebP chunk '{chunk}'.";
                return false;
        }
    }

    private static bool TryInspectAvif(ReadOnlySpan<byte> bytes, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;
        error = null;
        if (bytes.Length < 24 || bytes[4] != (byte)'f' || bytes[5] != (byte)'t' || bytes[6] != (byte)'y' || bytes[7] != (byte)'p')
        {
            error = "File does not have a valid AVIF ISO BMFF header.";
            return false;
        }

        var ftypSize = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(0, 4));
        if (ftypSize < 16 || ftypSize > (uint)bytes.Length)
        {
            error = "AVIF ftyp box is invalid.";
            return false;
        }

        var ftypText = Encoding.ASCII.GetString(bytes.Slice(8, (int)Math.Min(ftypSize - 8, 64)));
        if (ftypText.Contains("avis", StringComparison.Ordinal))
        {
            error = "Animated AVIF (avis) files are not permitted as static scene images.";
            return false;
        }

        if (!ftypText.Contains("avif", StringComparison.Ordinal))
        {
            error = "File is not an AVIF image.";
            return false;
        }

        // Locate 'ispe' (Image Spatial Extents) property inside meta/iprp/ipco for width & height.
        for (var i = 12; i + 16 <= Math.Min(bytes.Length, 64 * 1024); i++)
        {
            if (bytes[i] == (byte)'i' && bytes[i + 1] == (byte)'s' && bytes[i + 2] == (byte)'p' && bytes[i + 3] == (byte)'e')
            {
                var w = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(i + 8, 4));
                var h = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(i + 12, 4));
                if (w is > 0 and <= 16_384 && h is > 0 and <= 16_384)
                {
                    width = (int)w;
                    height = (int)h;
                    return true;
                }
            }
        }

        error = "Could not locate AVIF image dimensions (ispe box).";
        return false;
    }
}
