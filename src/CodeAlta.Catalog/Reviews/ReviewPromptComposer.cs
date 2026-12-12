using System.Globalization;
using System.Text;

namespace CodeAlta.Catalog.Reviews;

/// <summary>Writes the prompt an agent receives for a round: the verdict, then every comment with its lines.</summary>
internal static class ReviewPromptComposer
{
    /// <summary>The longest prompt, in UTF-16 units: snippets are shortened, then comments listed by id only.</summary>
    internal const int MaximumLength = 32 * 1024;

    // The lines of a snippet kept when the prompt would be too long.
    private const int ShortSnippetLines = 6;

    /// <summary>A comment to write, with the lines it is about.</summary>
    /// <param name="Thread">The thread.</param>
    /// <param name="Snippet">The lines it is about, as they are now (its anchor when it is outdated).</param>
    /// <param name="Added">For a line of the new side of a diff: whether it is not in the old side, shown with <c>+</c>.</param>
    /// <param name="Earlier">Whether an earlier round sent it already.</param>
    internal sealed record Item(ReviewThread Thread, IReadOnlyList<string> Snippet, IReadOnlyList<bool>? Added, bool Earlier);

    /// <summary>Writes the prompt of a round.</summary>
    internal static string Compose(ReviewRound round, int number, IReadOnlyList<Item> items, string? repository)
    {
        var text = Write(round, number, items, repository, snippetLines: int.MaxValue, budget: int.MaxValue);
        if (text.Length <= MaximumLength)
        {
            return text;
        }

        text = Write(round, number, items, repository, ShortSnippetLines, int.MaxValue);
        return text.Length <= MaximumLength ? text : Write(round, number, items, repository, ShortSnippetLines, MaximumLength - 2048);
    }

    private static string Write(ReviewRound round, int number, IReadOnlyList<Item> items, string? repository, int snippetLines, int budget)
    {
        var diff = ReviewTargets.IsDiff(round.Target);
        var builder = new StringBuilder();
        var what = round.Target switch
        {
            ReviewTargets.Changes => "your changes",
            ReviewTargets.Branch => "the changes of your branch",
            _ => "`" + Code(round.Path ?? "") + "`",
        };
        var verdict = round.Verdict switch
        {
            ReviewVerdicts.Approved => "approved",
            ReviewVerdicts.ChangesRequested => "changes requested",
            _ => "comments",
        };
        builder.Append("# Review of ").Append(what).Append(": ").Line(verdict).Line();
        var current = items.Count(static item => !item.Earlier);
        builder.Append("Round ").Append(number.ToString(CultureInfo.InvariantCulture)).Append(" · ")
            .Append(Count(current, "comment"));
        if (items.Count > current)
        {
            builder.Append(", ").Append(Count(items.Count - current, "still open from earlier rounds", plural: false));
        }

        if (round.Snapshot is { Length: >= 7 } snapshot)
        {
            builder.Append(" · reviewed snapshot `").Append(snapshot[..7]).Append('`');
        }

        builder.Line().Line();
        var option = repository is null ? "" : " --repo \"" + Code(repository).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        if (repository is not null)
            builder.Append("Repository: `").Append(Code(repository)).Line("`. All paths below are relative to it.").Line();

        if (!string.IsNullOrWhiteSpace(round.Overall))
        {
            builder.Line(round.Overall.Trim()).Line();
        }

        var skipped = new List<string>();
        var newItems = items.Where(static item => !item.Earlier).ToArray();
        var earlierItems = items.Where(static item => item.Earlier).ToArray();
        WriteGroup(builder, newItems, diff, snippetLines, budget, skipped, heading: null);
        if (earlierItems.Length > 0)
        {
            WriteGroup(builder, earlierItems, diff, snippetLines, budget, skipped, heading: "Still open from earlier rounds");
        }

        if (skipped.Count > 0)
        {
            builder.Append("Also open, too long to list here: ").Append(string.Join(", ", skipped))
                .Append(". Read them with `alta review list").Append(option).Line("`.").Line();
        }

        builder.Line("---");
        builder.Line(Footer(round, diff, items.Count > 0, option));
        if (repository is not null && round.Verdict == ReviewVerdicts.Approved)
            builder.Line("This approval covers only that repository. Use `git -C <repository> commit` there and request a separate review for each other repository you changed.");
        return builder.ToString();
    }

    private static void WriteGroup(StringBuilder builder, IReadOnlyList<Item> items, bool diff, int snippetLines, int budget, List<string> skipped, string? heading)
    {
        if (heading is not null)
        {
            builder.Append("## ").Line(heading).Line();
        }

        foreach (var file in items.GroupBy(static item => item.Thread.Path).OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            var start = builder.Length;
            builder.Append(heading is null ? "## " : "### ").Line(file.Key).Line();
            var wrote = false;
            foreach (var item in file.OrderBy(static item => item.Thread.StartLine).ThenBy(static item => item.Thread.Id, StringComparer.Ordinal))
            {
                var before = builder.Length;
                WriteItem(builder, item, diff, snippetLines, heading is null ? "### " : "#### ");
                if (builder.Length > budget)
                {
                    builder.Length = before;
                    skipped.Add(item.Thread.Id);
                    continue;
                }

                wrote = true;
            }

            if (!wrote)
            {
                builder.Length = start;
            }
        }
    }

    private static void WriteItem(StringBuilder builder, Item item, bool diff, int snippetLines, string level)
    {
        var thread = item.Thread;
        builder.Append(level).Append(thread.Id).Append(" · ");
        if (thread.WholeFile)
        {
            builder.Append("whole file");
        }
        else if (thread.StartLine == thread.EndLine)
        {
            builder.Append("line ").Append(thread.StartLine.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            builder.Append("lines ").Append(thread.StartLine.ToString(CultureInfo.InvariantCulture)).Append('–').Append(thread.EndLine.ToString(CultureInfo.InvariantCulture));
        }

        if (diff && !thread.WholeFile)
        {
            builder.Append(" (").Append(thread.Side).Append(')');
        }

        if (thread.Suggestion is not null)
        {
            builder.Append(" · suggestion");
        }

        if (thread.Outdated)
        {
            builder.Append(" · outdated: these lines changed since the comment");
        }

        builder.Line();
        var snippet = item.Snippet;
        if (snippet.Count > 0)
        {
            var shown = Math.Min(snippet.Count, snippetLines);
            if (diff)
            {
                var fence = Fence(snippet);
                builder.Append(fence).Line("diff");
                for (var index = 0; index < shown; index++)
                {
                    var mark = thread.Side == ReviewSides.Old ? '-' : item.Added is { } added && index < added.Count && added[index] ? '+' : ' ';
                    builder.Append(mark).Line(snippet[index]);
                }

                if (shown < snippet.Count)
                {
                    builder.Append(' ').Append("… ").Append((snippet.Count - shown).ToString(CultureInfo.InvariantCulture)).Line(" more lines");
                }

                builder.Line(fence);
            }
            else
            {
                for (var index = 0; index < shown; index++)
                {
                    builder.Append("> ").Line(snippet[index]);
                }

                if (shown < snippet.Count)
                {
                    builder.Append("> … ").Append((snippet.Count - shown).ToString(CultureInfo.InvariantCulture)).Line(" more lines");
                }

                builder.Line();
            }
        }

        if (!string.IsNullOrWhiteSpace(thread.Body))
        {
            builder.Line(thread.Body.ReplaceLineEndings("\n").Trim());
        }

        if (thread.Suggestion is { } suggestion)
        {
            if (suggestion.Length == 0)
            {
                builder.Line("Suggestion: delete these lines.");
            }
            else
            {
                var lines = ReviewAnchoring.SplitLines(suggestion);
                var fence = Fence(lines);
                builder.Append("Suggestion, to replace these lines:").Line();
                builder.Append(fence).Line("suggestion");
                foreach (var line in lines)
                {
                    builder.Line(line);
                }

                builder.Line(fence);
            }
        }

        foreach (var reply in thread.Replies)
        {
            builder.Append("> ").Append(reply.Author == ReviewAuthors.Agent ? "Your earlier reply: " : "User's reply: ")
                .Line(reply.Body.ReplaceLineEndings(" ").Trim());
        }

        builder.Line();
    }

    private static string Footer(ReviewRound round, bool diff, bool comments, string option)
    {
        var reply = "answer them all in one call: `alta review reply" + option + " --stdin` with `[{\"id\":\"c1\",\"reply\":\"…\"}]`";
        return round.Verdict switch
        {
            ReviewVerdicts.Approved when diff => (comments ? "The comments above are notes, not blockers: " + reply + ". " : string.Empty)
                + "Commit the approved changes now, and only them: a change made after this approval needs a new review (`alta review request "
                + round.Target + option + "`) before it is committed.",
            ReviewVerdicts.Approved => (comments ? "Fold what the comments ask into the file, then " + reply + ". " : string.Empty)
                + "The user approved `" + Code(round.Path ?? "") + "`: go on with it.",
            ReviewVerdicts.ChangesRequested when diff => "Address each comment, then " + reply
                + ". When you are done and the changes are verified, request the next review with `alta review request " + round.Target + option
                + "` and end your turn. Do not commit before a review approves the changes.",
            ReviewVerdicts.ChangesRequested => "Revise the file for each comment, then " + reply
                + ". When you are done, request the next review with `alta review request file " + Code(round.Path ?? "") + "` and end your turn.",
            _ => comments ? "Answer each comment, then " + reply + ". There is no verdict yet." : "There is no verdict yet.",
        };
    }

    // A fence longer than any run of backticks in the lines it holds.
    private static string Fence(IEnumerable<string> lines)
    {
        var longest = 0;
        foreach (var line in lines)
        {
            var run = 0;
            foreach (var character in line)
            {
                run = character == '`' ? run + 1 : 0;
                longest = Math.Max(longest, run);
            }
        }

        return new string('`', Math.Max(3, longest + 1));
    }

    private static string Count(int count, string what, bool plural = true)
        => count.ToString(CultureInfo.InvariantCulture) + " " + what + (plural && count != 1 ? "s" : string.Empty);

    private static string Code(string text) => text.Replace("`", "ˋ", StringComparison.Ordinal);

    // A line of the prompt: it ends with "\n" on every system, as the bodies of the comments do, not with
    // Environment.NewLine, which would mix CRLF and LF in one prompt on Windows.
    private static StringBuilder Line(this StringBuilder builder, string? text = null) => builder.Append(text).Append('\n');
}
