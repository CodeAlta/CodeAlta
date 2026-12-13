using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using CodeAlta.Catalog.Worktrees;

namespace CodeAlta.Catalog;

/// <summary>A validated Git package selection. No network access or Git configuration is involved.</summary>
public sealed partial record PluginSourceSpec
{
    /// <summary>Validates a selection and normalizes its remote, root directory and commit.</summary>
    /// <exception cref="ArgumentNullException">The remote is null.</exception>
    /// <exception cref="ArgumentException">A field is invalid, or both a branch and a tag were given.</exception>
    public PluginSourceSpec(string git, string? path = null, string? branch = null, string? tag = null, string? commit = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        Git = NormalizeRemote(git) ?? throw new ArgumentException("git must be an HTTPS or SSH repository without credentials, options, queries or fragments.");
        Path = path ?? string.Empty;
        if (Path.Length > 0 && !IsDirectory(Path))
            throw new ArgumentException("path must be a literal relative POSIX directory, or empty for the repository root.");
        if (branch is not null && tag is not null)
            throw new ArgumentException("Use either branch or tag, not both.");
        if (branch is not null && !IsShortRef(branch))
            throw new ArgumentException("branch must be a short Git branch name.");
        if (tag is not null && !IsShortRef(tag))
            throw new ArgumentException("tag must be a short Git tag name.");
        if (commit is not null && (commit.Length != 40 || !commit.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("commit must be a full 40-digit hexadecimal Git commit ID.");

        Branch = branch;
        Tag = tag;
        Commit = commit?.ToLowerInvariant();
    }

    /// <summary>The canonical remote. A relative SSH path stays relative (scp syntax).</summary>
    public string Git { get; }

    /// <summary>The case-sensitive directory, empty for the root.</summary>
    public string Path { get; }

    /// <summary>The update branch, if selected.</summary>
    public string? Branch { get; }

    /// <summary>The update tag, if selected.</summary>
    public string? Tag { get; }

    /// <summary>The authoritative install revision in lowercase, or null for a floating selection.</summary>
    public string? Commit { get; }

    /// <summary>Whether the ID can name one package and its folder on every supported platform.</summary>
    public static bool IsValidPackageId(string? id)
        => id is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(id[0])
            && id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') && IsPortableName(id);

    /// <summary>Whether a single literal file or directory name is portable within a package.</summary>
    public static bool IsPortableName(string name)
    {
        if (string.IsNullOrEmpty(name) || name[^1] is ' ' or '.' || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || name.AsSpan().ContainsAny("/\\:*?\"<>|") || name.Any(char.IsControl) || !HasValidUnicode(name)
            || Encoding.UTF8.GetByteCount(name) > 255) return false;

        // Windows also recognizes devices before an extension, including the superscript port numbers.
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$")
            && !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is >= '0' and <= '9' or '¹' or '²' or '³');
    }

    private static bool HasValidUnicode(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (!char.IsSurrogate(text[index])) continue;
            if (!char.IsSurrogatePair(text, index)) return false;
            index++;
        }

        return true;
    }

    private static bool IsDirectory(string path)
        => path.Length <= 4096 && !path.AsSpan().ContainsAny("[]{}^~")
            && path.Split('/').All(static part => IsPortableName(part) && !part.Equals("plugin.cs", StringComparison.OrdinalIgnoreCase));

    // The part after refs/heads/ or refs/tags/. Do not expand shorthand, accept refspecs or normalize separators.
    private static bool IsShortRef(string name)
        => GitWorktreeService.IsReferenceName(name) && name[0] != '+' && name != "HEAD"
            && !name.StartsWith("refs/", StringComparison.Ordinal) && !name.Contains(".lock/", StringComparison.Ordinal)
            && !name.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c)) && HasValidUnicode(name);

    // Parse the original spelling, not a Uri that has already stripped controls or collapsed /../ and backslashes.
    // The allowlists also exclude percent escapes, shell syntax and passwords. Never echo a rejected remote.
    private const string User = @"(?<user>[a-zA-Z0-9_][a-zA-Z0-9_.-]*)@";
    private const string Host = @"(?<host>[a-zA-Z0-9.-]+|\[[0-9a-fA-F:.]+\])";
    private const string Repository = @"(?<repo>[a-zA-Z0-9_./+-]+)";

    [GeneratedRegex(@"\A(?:(?<scheme>https|ssh)://(?:" + User + ")?" + Host + @"(?::(?<port>[0-9]{1,5}))?/|" + User + Host + @":(?<absolute>/)?)" + Repository + @"\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Remote();

    private static string? NormalizeRemote(string git)
    {
        if (git.Length > 4096 || !git.All(char.IsAscii)) return null;
        var match = Remote().Match(git);
        if (!match.Success) return null;
        var scheme = match.Groups["scheme"].Value.ToLowerInvariant();
        var user = match.Groups["user"].Value;
        if (scheme == "https" && user.Length != 0) return null;
        var host = match.Groups["host"].Value.ToLowerInvariant();
        if (host.StartsWith('['))
        {
            if (!IPAddress.TryParse(host.AsSpan(1, host.Length - 2), out var address) || address.AddressFamily != AddressFamily.InterNetworkV6)
                return null;
            host = $"[{address}]";
        }
        else if (host.Length > 253 || host.Split('.').Any(static label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
            || (IPAddress.TryParse(host, out var ip) ? ip.ToString() != host : host.All(static c => c == '.' || char.IsAsciiDigit(c))))
        {
            return null;
        }

        var authority = user.Length == 0 ? host : $"{user}@{host}";
        if (match.Groups["port"] is { Success: true } port)
        {
            if (!ushort.TryParse(port.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0) return null;
            if (scheme != "https" || number != 443) authority += ":" + number.ToString(CultureInfo.InvariantCulture);
        }

        var repo = match.Groups["repo"].Value;
        if (repo.StartsWith('-') || repo.Split('/').Any(static part => part is "" or "." or "..")) return null;
        if (scheme.Length == 0 && !match.Groups["absolute"].Success) return $"{authority}:{repo}";
        return $"{(scheme == "https" ? "https" : "ssh")}://{authority}/{repo}";
    }
}
