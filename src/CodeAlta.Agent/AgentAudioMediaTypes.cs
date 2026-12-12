using System.Buffers.Binary;

namespace CodeAlta.Agent;

/// <summary>Media types and container signatures for audio recordings attached to a prompt.</summary>
public static class AgentAudioMediaTypes
{
    /// <summary>Returns the canonical media type, or null for an unsupported format.</summary>
    public static string? Normalize(string? mediaType) => mediaType?.Trim().ToLowerInvariant() switch
    {
        "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave" => "audio/wav",
        "audio/mpeg" or "audio/mp3" => "audio/mpeg",
        "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "audio/mp4",
        "audio/webm" => "audio/webm",
        "audio/ogg" => "audio/ogg",
        _ => null,
    };

    /// <summary>Whether the media type names a supported recording format.</summary>
    public static bool IsAudio(string? mediaType) => Normalize(mediaType) is not null;

    /// <summary>Returns the file extension including the dot, or null for an unsupported format.</summary>
    public static string? Extension(string? mediaType) => Normalize(mediaType) switch
    {
        "audio/wav" => ".wav",
        "audio/mpeg" => ".mp3",
        "audio/mp4" => ".m4a",
        "audio/webm" => ".webm",
        "audio/ogg" => ".ogg",
        _ => null,
    };

    internal static string? FromFileName(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".wav" => "audio/wav",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".webm" => "audio/webm",
        ".ogg" => "audio/ogg",
        _ => null,
    };

    /// <summary>Identifies a supported audio container from its bytes, requiring a matching name for ambiguous containers.</summary>
    public static string? TryDetect(ReadOnlySpan<byte> content, string? fileName)
    {
        if (IsWav(content)) return "audio/wav";
        if (IsMp3(content)) return "audio/mpeg";
        var extension = Path.GetExtension(fileName.AsSpan());
        if (content.Length >= 12 && content[4..8].SequenceEqual("ftyp"u8) &&
            extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase)) return "audio/mp4";

        if (content.StartsWith("OggS"u8))
        {
            var header = content[..Math.Min(content.Length, 512)];
            if (header.IndexOf("OpusHead"u8) >= 0 || header.IndexOf("\u0001vorbis"u8) >= 0 || header.IndexOf("\u007fFLAC"u8) >= 0) return "audio/ogg";
        }

        if (content.StartsWith((ReadOnlySpan<byte>)[0x1a, 0x45, 0xdf, 0xa3]) && extension.Equals(".webm", StringComparison.OrdinalIgnoreCase))
        {
            // Track codec IDs precede the first Cluster. Do not mistake compressed samples for a video track.
            var header = content[..Math.Min(content.Length, 64 * 1024)];
            var cluster = header.IndexOf((ReadOnlySpan<byte>)[0x1f, 0x43, 0xb6, 0x75]);
            if (cluster >= 0) header = header[..cluster];
            if (header.IndexOf("V_"u8) < 0 && (header.IndexOf("A_OPUS"u8) >= 0 || header.IndexOf("A_VORBIS"u8) >= 0)) return "audio/webm";
        }

        return null;
    }

    private static bool IsMp3(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("ID3"u8))
        {
            // ID3v2 uses a synchsafe tag size (seven bits per byte), excluding the header and optional v2.4 footer.
            if (bytes.Length < 10 || bytes[3] is < 2 or > 4 || bytes[4] == 0xff ||
                (bytes[5] & (0xff >> bytes[3])) != 0 || bytes[6..10].ContainsAnyInRange((byte)128, byte.MaxValue)) return false;
            var size = bytes[6] << 21 | bytes[7] << 14 | bytes[8] << 7 | bytes[9];
            var start = 10 + size + ((bytes[5] & 0x10) != 0 ? 10 : 0);
            if (start > bytes.Length) return false;
            bytes = bytes[start..];
        }

        // MPEG audio sync, non-reserved version, Layer III, valid bitrate, sample rate and emphasis.
        return bytes.Length >= 4 && bytes[0] == 0xff && (bytes[1] & 0xe6) == 0xe2 && (bytes[1] & 0x18) != 8 &&
               (bytes[2] >> 4) is > 0 and < 15 && (bytes[2] & 12) != 12 && (bytes[3] & 3) != 2;
    }

    private static bool IsWav(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WAVE"u8);

    /// <summary>Measures complete PCM or IEEE float frames present, including streamed WAVs with unknown data length.</summary>
    public static bool TryEstimateWavDurationSeconds(ReadOnlySpan<byte> content, out double seconds)
        => TryEstimateWavDurationSeconds(content, content.Length, out seconds);

    // A token estimate needs only a bounded prefix through the data header, not the samples.
    internal static bool TryEstimateWavDurationSeconds(ReadOnlySpan<byte> header, long length, out double seconds)
    {
        seconds = 0;
        if (!IsWav(header)) return false;
        uint rate = 0;
        ushort stride = 0;
        var offset = 12;
        while (header.Length - offset >= 8)
        {
            var id = header.Slice(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header[(offset + 4)..]);
            offset += 8;
            if (id.SequenceEqual("data"u8))
            {
                if (rate == 0 || stride == 0 || length < offset) return false;
                var frames = Math.Min(size, length - offset) / stride;
                seconds = (double)frames / rate;
                return true;
            }

            var padded = (long)size + (size & 1);
            if (padded > header.Length - offset) return false;
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16) return false;
                var format = header.Slice(offset, (int)size);
                var encoding = BinaryPrimitives.ReadUInt16LittleEndian(format);
                if (encoding == 0xfffe)
                {
                    // WAVE_FORMAT_EXTENSIBLE stores the encoding in a subtype GUID.
                    if (size < 40 || !format[26..40].SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71])) return false;
                    encoding = BinaryPrimitives.ReadUInt16LittleEndian(format[24..]);
                }

                if (encoding is not (1 or 3)) return false;
                rate = BinaryPrimitives.ReadUInt32LittleEndian(format[4..]);
                stride = BinaryPrimitives.ReadUInt16LittleEndian(format[12..]);
            }

            offset += (int)padded;
        }

        return false;
    }
}
