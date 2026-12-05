using System.Text;

namespace CodeAlta.Agent.Runtime.Tools;

/// <summary>
/// The line endings of a text file that an edit keeps: a model and a script write their texts with <c>\n</c>, whatever
/// the file they change writes. What <c>write_file</c> and <c>replace_in_file</c> share.
/// </summary>
internal static class AgentLineEndings
{
    /// <summary>The line ending of Windows.</summary>
    public const string CrLf = "\r\n";

    /// <summary>The line ending of Unix.</summary>
    public const string Lf = "\n";

    /// <summary>
    /// Tells the line ending most lines of a text end with: <see cref="CrLf"/> or <see cref="Lf"/>, the first one found
    /// when both end as many lines.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The line ending, or <see langword="null"/> for a text that has none: it tells nothing of what a new line ends with.</returns>
    public static string? Of(string text)
    {
        var (crlf, lf, first) = Count(text);
        return first is null ? null : crlf > lf ? CrLf : lf > crlf ? Lf : first;
    }

    /// <summary>
    /// Tells the one line ending a text uses for every line; <see langword="null"/> for a text that has none, or both.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The line ending, or <see langword="null"/>.</returns>
    public static string? OnlyOneOf(string text)
    {
        var (crlf, lf, _) = Count(text);
        return crlf > 0 && lf == 0 ? CrLf : lf > 0 && crlf == 0 ? Lf : null;
    }

    /// <summary>Writes a text with one line ending for every line.</summary>
    /// <param name="text">The text.</param>
    /// <param name="ending">The line ending.</param>
    /// <returns>The text, each of its lines ended that way.</returns>
    public static string With(string text, string ending)
        => text.Replace(CrLf, Lf, StringComparison.Ordinal).Replace(Lf, ending, StringComparison.Ordinal);

    /// <summary>Tells whether two texts are the same lines, whatever ends them.</summary>
    /// <param name="left">A text.</param>
    /// <param name="right">Another one.</param>
    /// <returns><see langword="true"/> when they differ at most by their line endings.</returns>
    public static bool SameLines(string left, string right)
        => string.Equals(With(left, Lf), With(right, Lf), StringComparison.Ordinal);

    /// <summary>
    /// Finds a text in another one whatever the line endings of either, so that lines written with <c>\n</c> are found in a
    /// file that ends them with <c>\r\n</c>, with <c>\n</c>, or with both.
    /// </summary>
    /// <param name="text">The text searched.</param>
    /// <param name="value">The text to find, not empty.</param>
    /// <returns>Where it is found in <paramref name="text"/>, from the start, without overlap: each start and length.</returns>
    public static List<(int Start, int Length)> Find(string text, string value)
    {
        // The text with `\n` for every line ending, and where each of its characters is in the text as written: a `\r\n`
        // is at its `\r`, so that what is found starts and ends on a whole line ending.
        var lines = new StringBuilder(text.Length);
        var places = new int[text.Length + 1];
        for (var index = 0; index < text.Length; index++)
        {
            places[lines.Length] = index;
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
            lines.Append(text[index]);
        }

        places[lines.Length] = text.Length;
        var searched = lines.ToString();
        var wanted = With(value, Lf);
        var found = new List<(int Start, int Length)>();
        if (wanted.Length == 0) return found;
        for (var at = searched.IndexOf(wanted, StringComparison.Ordinal); at >= 0; at = searched.IndexOf(wanted, at + wanted.Length, StringComparison.Ordinal))
        {
            found.Add((places[at], places[at + wanted.Length] - places[at]));
        }

        return found;
    }

    /// <summary>
    /// Finds a text in another one as it is written, for an edit of line endings: never from the middle of a
    /// <c>\r\n</c> nor up to it, so that a <c>\n</c> to replace is one that ends a line alone.
    /// </summary>
    /// <param name="text">The text searched.</param>
    /// <param name="value">The text to find, not empty.</param>
    /// <returns>Where it is found in <paramref name="text"/>, from the start, without overlap: each start and length.</returns>
    public static List<(int Start, int Length)> FindAsWritten(string text, string value)
    {
        var found = new List<(int Start, int Length)>();
        if (value.Length == 0) return found;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;)
        {
            var end = index + value.Length;
            var cutsLineEnding = value[0] == '\n' && index > 0 && text[index - 1] == '\r' || value[^1] == '\r' && end < text.Length && text[end] == '\n';
            if (!cutsLineEnding) found.Add((index, value.Length));
            index = text.IndexOf(value, cutsLineEnding ? index + 1 : end, StringComparison.Ordinal);
        }

        return found;
    }

    // How many lines end with `\r\n`, how many with `\n` alone, and which comes first.
    private static (int CrLf, int Lf, string? First) Count(string text)
    {
        var (crlf, lf) = (0, 0);
        string? first = null;
        for (var index = text.IndexOf('\n'); index >= 0; index = text.IndexOf('\n', index + 1))
        {
            if (index > 0 && text[index - 1] == '\r')
            {
                crlf++;
                first ??= CrLf;
            }
            else
            {
                lf++;
                first ??= Lf;
            }
        }

        return (crlf, lf, first);
    }
}
