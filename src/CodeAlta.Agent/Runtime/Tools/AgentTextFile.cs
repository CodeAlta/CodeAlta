using System.Text;

namespace CodeAlta.Agent.Runtime.Tools;

/// <summary>
/// The text of a file with what an edit keeps of how the file is written: its byte order mark, and the encoding that
/// mark says. A file with a mark is written again with it, a file without one is written without one, as UTF-8. What
/// <c>write_file</c>, <c>replace_in_file</c> and <c>apply_patch</c> share.
/// </summary>
/// <param name="Text">The text, without the byte order mark.</param>
/// <param name="Encoding">The encoding of the file: UTF-8 without a mark, or the one its mark says, which writes the mark again.</param>
internal sealed record AgentTextFile(string Text, Encoding Encoding)
{
    // The encodings a byte order mark says, the longest mark first (the one of UTF-32 starts as the one of UTF-16 does):
    // each as a file is written with it, and as it is read, which refuses bytes that are not text of that encoding.
    private static readonly (Encoding Written, Encoding Read)[] Marked =
    [
        (new UTF32Encoding(bigEndian: false, byteOrderMark: true), new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true)),
        (new UTF32Encoding(bigEndian: true, byteOrderMark: true), new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true)),
        (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true)),
        (new UnicodeEncoding(bigEndian: false, byteOrderMark: true), new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true)),
        (new UnicodeEncoding(bigEndian: true, byteOrderMark: true), new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true)),
    ];

    private static readonly Encoding UnmarkedRead = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Gets the encoding of a file without a byte order mark, and of a new file: UTF-8, without a mark.</summary>
    public static Encoding Unmarked { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Reads the bytes of a file as its text and its encoding. Bytes that are not text of that encoding are refused: read
    /// with a character in their place, they would be written back changed, also where an edit does not touch them.
    /// </summary>
    /// <param name="bytes">The bytes of the file.</param>
    /// <returns>The text and the encoding.</returns>
    /// <exception cref="InvalidDataException">The bytes are not text of the encoding the file is written with.</exception>
    public static AgentTextFile Decode(ReadOnlySpan<byte> bytes)
    {
        var (written, read) = EncodingsOf(bytes);
        try
        {
            return new(read.GetString(bytes[written.Preamble.Length..]), written);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException($"it is not valid {NameOf(written)} text, and an edit would change the bytes that are not");
        }
    }

    /// <summary>Reads a file as its text and its encoding.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The text and the encoding.</returns>
    /// <exception cref="InvalidDataException">The file is not text of the encoding it is written with.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public static AgentTextFile Read(string path) => Decode(File.ReadAllBytes(path));

    /// <summary>Reads a file as its text and its encoding.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The text and the encoding.</returns>
    /// <exception cref="InvalidDataException">The file is not text of the encoding it is written with.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public static async Task<AgentTextFile> ReadAsync(string path, CancellationToken cancellationToken)
        => Decode(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Tells the encoding an existing file is written again with, from its first bytes alone: the one its byte order
    /// mark says, or UTF-8 without a mark.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The encoding.</returns>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public static Encoding EncodingOfFile(string path)
    {
        Span<byte> start = stackalloc byte[4];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return EncodingsOf(start[..stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)]).Written;
    }

    /// <summary>
    /// Writes a text as the bytes of a file of an encoding, with the byte order mark of that encoding when it has one. A
    /// text that starts with the mark itself, as one read with it does, is not given a second one.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="encoding">The encoding.</param>
    /// <returns>The bytes of the file.</returns>
    public static byte[] Encode(string text, Encoding encoding)
    {
        var mark = encoding.Preamble;
        var written = mark.Length > 0 && text.StartsWith('﻿') ? text.AsSpan(1) : text.AsSpan();
        var bytes = new byte[mark.Length + encoding.GetByteCount(written)];
        mark.CopyTo(bytes);
        encoding.GetBytes(written, bytes.AsSpan(mark.Length));
        return bytes;
    }

    /// <summary>Writes another text as the bytes of the file: with its byte order mark when it had one, without one otherwise.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The bytes of the file.</returns>
    public byte[] Encode(string text) => Encode(text, Encoding);

    private static (Encoding Written, Encoding Read) EncodingsOf(ReadOnlySpan<byte> start)
    {
        foreach (var encodings in Marked)
        {
            if (start.StartsWith(encodings.Written.Preamble)) return encodings;
        }

        return (Unmarked, UnmarkedRead);
    }

    private static string NameOf(Encoding encoding) => encoding switch
    {
        UTF32Encoding => "UTF-32",
        UnicodeEncoding => "UTF-16",
        _ => "UTF-8",
    };
}
