namespace CodeAlta.Agent.Runtime.Tools;

/// <summary>
/// Checks a shell command of an agent before it runs, whatever the permission mode of the session: for example a
/// <c>git commit</c> while the user reviews the changes before they are committed. It is read at each command, so
/// what it checks may change during a run.
/// </summary>
/// <param name="command">The command line, as the agent wrote it.</param>
/// <param name="workingDirectory">The folder it runs in.</param>
/// <param name="cancellationToken">Stops the check.</param>
/// <returns>Why the command is refused, which the agent reads; null to let it run.</returns>
public delegate ValueTask<string?> AgentCommandGuard(string command, string workingDirectory, CancellationToken cancellationToken);

/// <summary>Recognizes git commands in a shell command line.</summary>
public static class AgentGitCommands
{
    // The options of git that take the next word as their value.
    private static readonly string[] OptionsWithValue = ["-C", "-c", "--git-dir", "--work-tree", "--namespace", "--exec-path", "--config-env"];

    /// <summary>
    /// Answers whether a command line runs <c>git commit</c>: in any of its commands joined by <c>;</c>, <c>&amp;&amp;</c>,
    /// <c>||</c>, <c>|</c> or lines, with git options before the subcommand (<c>git -C dir commit</c>). Aliases,
    /// scripts and commands built at run time are not seen: this is a guardrail, not a sandbox.
    /// </summary>
    /// <param name="command">The command line.</param>
    /// <returns>True when one of its commands is a <c>git commit</c>.</returns>
    public static bool IsCommit(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        // A quoted path can contain a separator. Keep the conservative segment check too: a shell
        // substitution inside a quoted string can itself contain a commit.
        if (command.AsSpan().ContainsAny('"', '\''))
        {
            foreach (var segment in Commands(command, strict: false))
                if (HasCommit(Words(segment))) return true;
        }

        foreach (var segment in command.Split([';', '&', '|', '\n', '\r', '(', ')', '{', '}', '`'], StringSplitOptions.RemoveEmptyEntries))
            if (HasCommit(Words(segment))) return true;
        return false;

        static bool HasCommit(List<string> words)
        {
            for (var index = 0; index < words.Count; index++)
                if (CommitIndex(words, index) >= 0) return true;
            return false;
        }
    }

    // Keep a quoted folder or message together. An operator inside it is not another command.
    private static IEnumerable<string> Commands(string command, bool strict)
    {
        var start = 0;
        char? quote = null;
        for (var index = 0; index < command.Length; index++)
        {
            var c = command[index];
            if (quote is not null)
            {
                if (c == quote) quote = null;
                continue;
            }

            if (c is '\'' or '"') quote = c;
            else if (c is ';' or '\n' or '\r' or '&' or '|' or '(' or ')' or '{' or '}' or '`')
            {
                var chained = c == '&' && index + 1 < command.Length && command[index + 1] == '&';
                if (strict && !chained && c is not (';' or '\n' or '\r')) throw new ArgumentException("Not a simple command.");
                if (index > start) yield return command[start..index];
                if (chained) index++;
                start = index + 1;
            }
        }

        if (start < command.Length) yield return command[start..];
    }

    private static int CommitIndex(List<string> words, int index)
    {
        if (!IsGit(words[index])) return -1;
        for (var next = index + 1; next < words.Count; next++)
        {
            var word = words[next];
            if (!word.StartsWith('-')) return word == "commit" ? next : -1;
            if (OptionsWithValue.Contains(word, StringComparer.Ordinal)) next++;
        }

        return -1;
    }

    /// <summary>
    /// Resolves the literal directory of a single commit, including a preceding <c>cd … &amp;&amp;</c>, git's
    /// successive <c>-C</c> options and an explicit <c>--git-dir</c>. Returns null rather than guessing which
    /// approval to use for a script, a dynamic path, conflicting roots or multiple commits.
    /// </summary>
    public static string? CommitDirectory(string command, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        try
        {
            if (!Path.IsPathFullyQualified(workingDirectory) || command.Contains('`') || command.Contains("$(", StringComparison.Ordinal)) return null;
            var folder = workingDirectory;
            string? result = null;
            foreach (var segment in Commands(command, strict: true))
            {
                var words = Words(segment);
                if (words.Count == 0) continue;
                if (words.Count == 2 && (words[0].Equals("cd", StringComparison.OrdinalIgnoreCase) || words[0].Equals("Set-Location", StringComparison.OrdinalIgnoreCase)))
                {
                    folder = LiteralPath(words[1], folder);
                    continue;
                }

                if (!IsGit(words[0])) return null;
                var commit = CommitIndex(words, 0);
                if (commit < 0) continue;
                if (result is not null) return null;
                var directory = folder;
                string? git = null, tree = null;
                for (var i = 1; i < commit; i++)
                {
                    var word = words[i];
                    if (word.StartsWith("-C", StringComparison.Ordinal)) directory = LiteralPath(word == "-C" ? words[++i] : word[2..], directory);
                    else if (word == "--git-dir") git = words[++i];
                    else if (word.StartsWith("--git-dir=", StringComparison.Ordinal)) git = word[10..];
                    else if (word == "--work-tree") tree = words[++i];
                    else if (word.StartsWith("--work-tree=", StringComparison.Ordinal)) tree = word[12..];
                    else if (word == "-c")
                    {
                        if (words[++i].StartsWith("core.worktree=", StringComparison.OrdinalIgnoreCase)) return null;
                    }
                    else if (word is not ("--no-pager" or "--no-optional-locks" or "--literal-pathspecs" or "-p")) return null;
                }

                if (git is not null)
                {
                    var marker = Path.TrimEndingDirectorySeparator(LiteralPath(git, directory));
                    if (Path.GetFileName(marker) != ".git" || Path.GetDirectoryName(marker) is not { } root) return null;
                    result = root;
                }
                else result = directory;
                if (tree is not null && Path.TrimEndingDirectorySeparator(LiteralPath(tree, directory)) != Path.TrimEndingDirectorySeparator(result)) return null;
            }

            return result;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        static string LiteralPath(string path, string folder)
        {
            if (path.Length == 0 || path[0] == '~' || path.IndexOfAny(['$', '%', '*', '?', '[', ']']) >= 0) throw new ArgumentException("Not a literal folder.");
            return Path.GetFullPath(path, folder);
        }
    }

    private static bool IsGit(string word)
    {
        var name = word.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        return name is "git" or "git.exe" or "git.cmd";
    }

    // The words of a command, with the quotes of the shell removed.
    private static List<string> Words(string segment)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        char? quote = null;
        var quoted = false;
        foreach (var character in segment)
        {
            if (quote is { } open)
            {
                if (character == open) quote = null;
                else current.Append(character);
            }
            else if (character is '"' or '\'')
            {
                quote = character;
                quoted = true;
            }
            else if (char.IsWhiteSpace(character))
            {
                if (current.Length > 0 || quoted)
                {
                    quoted = false;
                    words.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(character);
            }
        }

        if (current.Length > 0 || quoted)
        {
            words.Add(current.ToString());
        }

        return words;
    }
}
