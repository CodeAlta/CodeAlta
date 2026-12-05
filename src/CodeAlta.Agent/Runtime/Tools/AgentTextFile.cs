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
    // The marks, the longest first: the one of UTF-32 starts as the one of UTF-16 does.
    private static readonly Encoding[] Marked =
    [
        new UTF32Encoding(bigEndian: false, byteOrderMark: true),
        new UTF32Encoding(bigEndian: true, byteOrderMark: true),
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
        new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
        new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
    ];

    /// <summary>Gets the encoding of a file without a byte order mark, and of a new file: UTF-8, without a mark.</summary>
    public static Encoding Unmarked { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Gets whether the file starts with a byte order mark.</summary>
    public bool HasByteOrderMark => Encoding.Preamble.Length > 0;

    /// <summary>Reads the bytes of a file as its text and its encoding.</summary>
    /// <param name="bytes">The bytes of the file.</param>
    /// <returns>The text and the encoding.</returns>
    public static AgentTextFile Decode(ReadOnlySpan<byte> bytes)
    {
        var encoding = EncodingOf(bytes);
        return new(encoding.GetString(bytes[encoding.Preamble.Length..]), encoding);
    }

    /// <summary>Reads a file as its text and its encoding.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The text and the encoding.</returns>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public static AgentTextFile Read(string path) => Decode(File.ReadAllBytes(path));

    /// <summary>Reads a file as its text and its encoding.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The text and the encoding.</returns>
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
        return EncodingOf(start[..stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)]);
    }

    /// <summary>Writes a text as the bytes of a file of an encoding, with the byte order mark of that encoding when it has one.</summary>
    /// <param name="text">The text.</param>
    /// <param name="encoding">The encoding.</param>
    /// <returns>The bytes of the file.</returns>
    public static byte[] Encode(string text, Encoding encoding)
    {
        var mark = encoding.Preamble;
        var bytes = new byte[mark.Length + encoding.GetByteCount(text)];
        mark.CopyTo(bytes);
        encoding.GetBytes(text, bytes.AsSpan(mark.Length));
        return bytes;
    }

    /// <summary>Writes another text as the bytes of the file: with its byte order mark when it had one, without one otherwise.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The bytes of the file.</returns>
    public byte[] Encode(string text) => Encode(text, Encoding);

    private static Encoding EncodingOf(ReadOnlySpan<byte> start)
    {
        foreach (var encoding in Marked)
        {
            if (start.StartsWith(encoding.Preamble)) return encoding;
        }

        return Unmarked;
    }
}
