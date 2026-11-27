using System.Text;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Writes the images of an artifact that a page of Markdown names into its text, as data, and leaves no other image in
/// it: what makes a document of the page then has no address of an image to follow, on a disk or on a network. An image
/// is named by <c>![text](address)</c>, or by <c>![text][label]</c> with <c>[label]: address</c> on a line of its own.
/// An image that is not written in (one of the web, one the artifact does not hold) becomes the text that stands for
/// it. What a block or a span of code holds is left as it is written.
/// </summary>
internal static class MarkdownImages
{
    /// <summary>Gives the Markdown with the images of the artifact in it.</summary>
    /// <param name="markdown">The text of the page.</param>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="entry">The page, as a path inside the artifact: an address is read from its folder.</param>
    /// <param name="budget">The most characters of images written in.</param>
    /// <param name="lost">Told of each image that is not written in: one of the web, one the artifact does not hold, one too many.</param>
    /// <param name="cancellationToken">A token to stop.</param>
    /// <returns>The text.</returns>
    internal static string Embed(string markdown, string folder, string entry, long budget, Action<ArtifactProblem> lost, CancellationToken cancellationToken = default)
    {
        var work = new Work(folder, SingleHtmlDocument.DirectoryOf(entry), budget, lost);
        // A mark at the start of a file is no text of the page.
        if (markdown.StartsWith('\uFEFF')) markdown = markdown[1..];
        // The labels of the page, read first: an image may name one that is defined after it.
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (line, code) in Lines(markdown))
        {
            if (!code && Definition(line.AsSpan().TrimEnd("\r\n"), out var label, out var at, out var count)) labels.TryAdd(label, line.Substring(at, count));
        }

        var output = new StringBuilder(markdown.Length + 256);
        foreach (var (line, code) in Lines(markdown))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Code is left as it is written, and so is a line that defines a label: an image is written where it shows.
            if (code) output.Append(Unfollowable(line));
            else if (Definition(line.AsSpan().TrimEnd("\r\n"), out _, out _, out _)) output.Append(line);
            else Inline(line, output, work, labels);
        }

        return output.ToString();
    }

    // The lines of a text, each with the end of line it has, and whether it is code: a fence, or inside one.
    private static IEnumerable<(string Line, bool Code)> Lines(string text)
    {
        char fence = '\0';
        var fenceLength = 0;
        foreach (var line in Split(text))
        {
            var content = line.AsSpan().TrimEnd("\r\n");
            var indent = content.Length - content.TrimStart(' ').Length;
            var start = content[Math.Min(indent, content.Length)..];
            var fenced = false;
            // A block of code between two fences of the same character, the closing one at least as long.
            if (indent <= 3 && start.Length >= 3 && start[0] is '`' or '~')
            {
                var run = start.Length - start.TrimStart(start[0]).Length;
                if (run >= 3)
                {
                    if (fence == '\0')
                    {
                        // What follows a fence of backticks on its line holds no backtick: else the line is text, with a span of code.
                        if (start[0] != '`' || !start[run..].Contains('`')) (fence, fenceLength, fenced) = (start[0], run, true);
                    }
                    else if (start[0] == fence && run >= fenceLength && start[run..].Trim().IsEmpty)
                    {
                        fence = '\0';
                        fenced = true;
                    }
                }
            }

            // (A line indented as code may as well be the text of an item of a list: its images are written like any other.)
            yield return (line, fenced || fence != '\0');
        }
    }

    // A line of code that shows an image of another computer or of a disk (`![x](\\\\host\\share)`, `![x](file:...)`): should
    // what reads the text next not take the line for code, it must find no such image to follow. The line then gets a
    // mark that cannot be seen between the `!` and the `[`, which makes it no image for anybody.
    private static string Unfollowable(string line)
    {
        if (!line.Contains("![", StringComparison.Ordinal)) return line;
        foreach (var start in (string[])["](\\\\", "](<\\\\", "](//", "](<//", "](file:", "](<file:"])
        {
            if (line.Contains(start, StringComparison.OrdinalIgnoreCase)) return line.Replace("![", "!\u200B[", StringComparison.Ordinal);
        }

        return line;
    }

    private static IEnumerable<string> Split(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            end = end < 0 ? text.Length : end + 1;
            yield return text[start..end];
            start = end;
        }
    }

    // `[label]: address` at the start of a line (three spaces at most before it): its label, and where its address is.
    private static bool Definition(ReadOnlySpan<char> line, out string label, out int start, out int length)
    {
        (label, start, length) = (string.Empty, 0, 0);
        var index = 0;
        while (index < line.Length && index < 3 && line[index] == ' ') index++;
        if (index >= line.Length || line[index] != '[') return false;
        var close = line[index..].IndexOf(']');
        if (close < 2 || index + close + 1 >= line.Length || line[index + close + 1] != ':') return false;
        label = line.Slice(index + 1, close - 1).Trim().ToString();
        index += close + 2;
        while (index < line.Length && line[index] is ' ' or '\t') index++;
        var wrapped = index < line.Length && line[index] == '<';
        if (wrapped) index++;
        start = index;
        while (index < line.Length && (wrapped ? line[index] != '>' : !char.IsWhiteSpace(line[index]))) index++;
        length = index - start;
        return length > 0;
    }

    // A line of text: its images get the data of their file, or become their text, outside its spans of code.
    private static void Inline(string line, StringBuilder output, Work work, Dictionary<string, string> labels)
    {
        var index = 0;
        while (index < line.Length)
        {
            var character = line[index];
            if (character == '\\' && index + 1 < line.Length)
            {
                output.Append(line, index, 2);
                index += 2;
                continue;
            }

            if (character == '`')
            {
                // A span of code: from a run of backticks to the next run of the same length; without one, the backticks are text.
                var run = 1;
                while (index + run < line.Length && line[index + run] == '`') run++;
                var close = ClosingRun(line, index + run, run);
                var end = close < 0 ? index + run : close + run;
                output.Append(line, index, end - index);
                index = end;
                continue;
            }

            if (character == '!' && index + 1 < line.Length && line[index + 1] == '[')
            {
                var label = line.IndexOf(']', index + 2);
                if (label > 0)
                {
                    var text = line[(index + 2)..label];
                    if (label + 1 < line.Length && line[label + 1] == '(')
                    {
                        // `![text](address "title")`
                        var from = label + 2;
                        while (from < line.Length && line[from] is ' ' or '\t') from++;
                        var wrapped = from < line.Length && line[from] == '<';
                        if (wrapped) from++;
                        var to = from;
                        while (to < line.Length && (wrapped ? line[to] != '>' : line[to] != ')' && !char.IsWhiteSpace(line[to]))) to++;
                        var close = line.IndexOf(')', Math.Min(to, line.Length));
                        if (to > from && close > 0)
                        {
                            var address = line[from..to];
                            if (address.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) output.Append(line, index, close + 1 - index);
                            else if (work.Image(address) is { } data) Picture(output, line, text, data);
                            else output.Append(text);
                            index = close + 1;
                            continue;
                        }
                    }
                    else
                    {
                        // `![text][label]`, `![text][]` and `![text]`: an image when the page defines the label.
                        var end = label + 1;
                        var name = text;
                        if (end < line.Length && line[end] == '[' && line.IndexOf(']', end + 1) is var named and > 0)
                        {
                            if (named > end + 1) name = line[(end + 1)..named];
                            end = named + 1;
                        }

                        if (labels.TryGetValue(name.Trim(), out var address))
                        {
                            if (address.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) output.Append("![").Append(text).Append("](").Append(address).Append(')');
                            else if (work.Image(address) is { } data) Picture(output, line, text, data);
                            else output.Append(text);
                            index = end;
                            continue;
                        }
                    }
                }
            }

            output.Append(character);
            index++;
        }
    }

    // An image with its data, on lines of its own: the converter keeps an image that stands alone, and drops the text
    // that shares its line. In a row of a table it stays where it is, since a row is one line.
    private static void Picture(StringBuilder output, string line, string text, string data)
    {
        var indent = line.Length - line.TrimStart(' ', '\t').Length;
        if (line.AsSpan(indent).StartsWith("|"))
        {
            output.Append("![").Append(text).Append("](").Append(data).Append(')');
            return;
        }

        output.Append("\n\n").Append(line, 0, indent).Append("![").Append(text).Append("](").Append(data).Append(")\n\n").Append(line, 0, indent);
    }

    private static int ClosingRun(string line, int from, int length)
    {
        for (var index = from; index < line.Length; index++)
        {
            if (line[index] != '`') continue;
            var run = 1;
            while (index + run < line.Length && line[index + run] == '`') run++;
            if (run == length) return index;
            index += run - 1;
        }

        return -1;
    }

    private sealed class Work(string folder, string directory, long budget, Action<ArtifactProblem> lost)
    {
        private long _written;

        // The data of the image an address names; null, and said, for what is no image of the artifact.
        public string? Image(string address)
        {
            var shown = address.Length > 200 ? address[..200] : address;
            // An address with a scheme, a host or a root is one of the web or of a computer: never one of the artifact.
            if (address.Contains(':', StringComparison.Ordinal) || address.StartsWith("//", StringComparison.Ordinal) || address.StartsWith('\\'))
            {
                lost(new("export.external", "An image that is not a file of the artifact is not written into the document.", shown));
                return null;
            }

            if (SingleHtmlDocument.Combine(directory, address) is not { } path || !ArtifactContent.ContentTypeOf(path).StartsWith("image/", StringComparison.Ordinal))
            {
                lost(new("export.missing", "An image the page names is not an image of the artifact.", shown));
                return null;
            }

            // What cannot fit is not read at all.
            if (ArtifactContent.Resolve(folder, path) is not { } file || !string.Equals(file.Path, path, StringComparison.Ordinal) || new FileInfo(file.FullPath) is not { Exists: true, Length: var length })
            {
                lost(new("export.missing", "An image the page names is not an image of the artifact.", shown));
                return null;
            }

            var written = ((length + 2) / 3 * 4) + 32;
            if (_written + written > budget || ArtifactContent.Read(folder, file) is not { } bytes)
            {
                lost(new("export.tooLarge", "The images of the page are more than a document holds: this one is left out.", shown));
                return null;
            }

            _written += written;
            return $"data:{ArtifactContent.ContentTypeOf(path).Replace(" ", string.Empty, StringComparison.Ordinal)};base64,{Convert.ToBase64String(bytes)}";
        }
    }
}
