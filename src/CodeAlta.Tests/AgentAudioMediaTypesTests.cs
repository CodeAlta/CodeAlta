using System.Buffers.Binary;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AgentAudioMediaTypesTests
{
    [TestMethod]
    public void RecordingsAreIdentifiedByContentAndStoredWithCanonicalExtensions()
    {
        Check(Wav(8_000), "voice.bin", "audio/wav", ".wav");
        Check([0xff, 0xfb, 0x90, 0x64], "voice", "audio/mpeg", ".mp3");
        Check([.. "ID3"u8, 4, 0, 0, 0, 0, 0, 2, 1, 2, 0xff, 0xf3, 0x80, 0], "tagged.mp3", "audio/mpeg", ".mp3");
        Check([0, 0, 0, 16, .. "ftypM4A "u8, 0, 0, 0, 0], "clip.M4A", "audio/mp4", ".m4a");
        foreach (var codec in new[] { "OpusHead", "\u0001vorbis", "\u007fFLAC" })
            Check([.. "OggS"u8, .. new byte[24], .. System.Text.Encoding.ASCII.GetBytes(codec)], "clip.ogg", "audio/ogg", ".ogg");
        Check([0x1a, 0x45, 0xdf, 0xa3, .. "A_OPUS"u8], "clip.webm", "audio/webm", ".webm");
        Check([0x1a, 0x45, 0xdf, 0xa3, .. "A_VORBIS"u8], "clip.WEBM", "audio/webm", ".webm");

        static void Check(byte[] bytes, string name, string expected, string extension)
        {
            Assert.AreEqual(expected, AgentAudioMediaTypes.TryDetect(bytes, name));
            Assert.AreEqual(expected, AgentAttachedFiles.FindMediaType(bytes, name));
            Assert.AreEqual(extension, AgentAttachedFiles.Extension(expected));
            Assert.IsTrue(AgentAudioMediaTypes.IsAudio(expected));
        }
    }

    [TestMethod]
    public void ImageVideoAndMalformedHeadersAreNotAudio()
    {
        var webp = "RIFF....WEBP"u8.ToArray();
        Assert.AreEqual("image/webp", AgentAttachedFiles.FindMediaType(webp, "clip.wav"));
        Reject(webp, "clip.wav");
        Reject("RIFF"u8.ToArray(), "clip.wav");
        Reject([0xff, 0xe0, 1, 2], "clip.mp3");
        Reject([0xff, 0xfb, 0xfc, 0], "clip.mp3");
        Reject([.. "ID3"u8, 4, 0, 0, 0, 0, 0, 8, 0xff, 0xfb, 0x90, 0], "clip.mp3");
        Reject([.. "ID3"u8, 4, 0, 0, 0, 0, 0, 0, .. "junk"u8], "clip.mp3");
        Reject("....ftypisom"u8.ToArray(), "movie.mp4");
        Reject("OggS....theora"u8.ToArray(), "clip.ogg");
        Reject([0x1a, 0x45, 0xdf, 0xa3, .. "V_VP9"u8], "movie.webm");
        Reject([0x1a, 0x45, 0xdf, 0xa3, .. "A_OPUS V_AV1"u8], "movie.webm");
        Reject([0x1a, 0x45, 0xdf, 0xa3, .. "A_OPUS"u8], "clip.mkv");
        foreach (var name in new[] { "voice.wav", "voice.mp3", "voice.m4a", "voice.webm", "voice.ogg" })
            Reject([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], name);

        static void Reject(byte[] bytes, string name)
        {
            Assert.IsNull(AgentAudioMediaTypes.TryDetect(bytes, name));
            Assert.IsFalse(AgentAudioMediaTypes.IsAudio(AgentAttachedFiles.FindMediaType(bytes, name)));
        }
    }

    [TestMethod]
    public void WavDurationCountsOnlyCompleteFramesPresentEvenWhenLengthIsUnknown()
    {
        var wav = Wav(12_000);
        Assert.IsTrue(AgentAudioMediaTypes.TryEstimateWavDurationSeconds(wav, out var seconds));
        Assert.AreEqual(1.5, seconds);
        wav.AsSpan(4, 4).Fill(0xff);
        wav.AsSpan(40, 4).Fill(0xff);
        Assert.IsTrue(AgentAudioMediaTypes.TryEstimateWavDurationSeconds(wav.AsSpan(0, wav.Length - 1), out seconds));
        Assert.AreEqual(11_999d / 8_000, seconds);
        Assert.IsFalse(AgentAudioMediaTypes.TryEstimateWavDurationSeconds(wav.AsSpan(0, 42), out _));
        wav.AsSpan(32, 2).Clear();
        Assert.IsFalse(AgentAudioMediaTypes.TryEstimateWavDurationSeconds(wav, out _));
        wav.AsSpan(16, 4).Fill(0xff);
        Assert.IsFalse(AgentAudioMediaTypes.TryEstimateWavDurationSeconds(wav, out _));
    }

    internal static byte[] Wav(int frames, int rate = 8_000)
    {
        var bytes = new byte[44 + 2 * frames];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), frames * 2);
        return bytes;
    }
}
