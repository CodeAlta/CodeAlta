using System.Text;
using CodeAlta.Catalog;

namespace CodeAlta.Plugins;

internal sealed record PluginGitTarget(string Commit, string? Ref, string? DefaultBranch = null, bool TagMismatch = false);

internal sealed class PluginGitRefs
{
    private readonly Dictionary<string, string> _refs = new(StringComparer.Ordinal);

    internal string? DefaultBranch { get; private set; }
    internal IEnumerable<string> Tags => _refs.Keys.Where(static name => name.StartsWith("refs/tags/", StringComparison.Ordinal)
        && !name.EndsWith("^{}", StringComparison.Ordinal)).Select(static name => name["refs/tags/".Length..]);

    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new ExternalPluginException(ExternalPluginProblem.InvalidResponse); }
    }

    internal static bool IsId(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigitLower) && value.Any(c => c != '0');

    internal static PluginGitRefs Parse(byte[] bytes)
    {
        var refs = new PluginGitRefs();
        if (bytes.Length != 0 && bytes[^1] != '\n') throw Invalid();
        foreach (var raw in Decode(bytes).AsSpan().EnumerateLines())
        {
            if (raw.IsEmpty) continue;
            if (refs._refs.Count >= 20000 || raw.Length > 1024) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            var tab = raw.IndexOf('\t');
            if (tab < 1) throw Invalid();
            var value = raw[..tab].ToString();
            var name = raw[(tab + 1)..].ToString();
            const string symref = "ref: refs/heads/";
            if (name == "HEAD" && value.StartsWith(symref, StringComparison.Ordinal))
            {
                if (refs.DefaultBranch is not null) throw Invalid();
                refs.DefaultBranch = value[symref.Length..];
                try { _ = new PluginSourceSpec("https://host/repo", branch: refs.DefaultBranch); }
                catch (ArgumentException) { throw Invalid(); }
                continue;
            }
            if (value.Length == 64) throw new ExternalPluginException(ExternalPluginProblem.UnsupportedObjectFormat);
            if (!IsId(value) || name.Any(char.IsControl) || (name != "HEAD" && !name.StartsWith("refs/heads/", StringComparison.Ordinal)
                && !name.StartsWith("refs/tags/", StringComparison.Ordinal)) || !refs._refs.TryAdd(name, value)) throw Invalid();
        }
        foreach (var key in refs._refs.Keys)
        {
            if (key.EndsWith("^{}", StringComparison.Ordinal) && !refs._refs.ContainsKey(key[..^3])) throw Invalid();
        }
        if (refs.DefaultBranch is { } branch && refs._refs.TryGetValue("HEAD", out var head)
            && refs._refs.TryGetValue("refs/heads/" + branch, out var tip) && tip != head) throw Invalid();
        return refs;

        static ExternalPluginException Invalid() => new(ExternalPluginProblem.InvalidResponse);
    }

    internal PluginGitTarget? Channel(PluginSourceSpec spec)
    {
        var name = spec.Branch is { } branch ? "refs/heads/" + branch : spec.Tag is { } tag ? "refs/tags/" + tag : "HEAD";
        if (!_refs.TryGetValue(name, out var id)) return null;
        if (spec.Tag is not null) id = _refs.GetValueOrDefault(name + "^{}", id);
        return new(id, name, name == "HEAD" ? DefaultBranch : null);
    }

    internal PluginGitTarget Install(PluginSourceSpec spec)
    {
        var channel = Channel(spec);
        if (spec.Commit is not { } pin) return channel ?? throw new ExternalPluginException(ExternalPluginProblem.MissingRef);
        return new(pin, spec.Tag is null && spec.Branch is null ? null : channel?.Ref, TagMismatch: spec.Tag is not null && channel?.Commit != pin);
    }
}
