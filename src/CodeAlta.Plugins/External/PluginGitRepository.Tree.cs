using System.Buffers.Text;
using CodeAlta.Catalog;

namespace CodeAlta.Plugins;

internal sealed partial class PluginGitRepository
{
    private sealed record Entry(string Mode, string Id, string Path);

    private async Task<List<Entry>> ListAsync(string tree, bool recursive)
    {
        RequireId(tree);
        var args = recursive ? new[] { "ls-tree", "-z", "-r", "-t", tree } : ["ls-tree", "-z", tree];
        var bytes = (await CommandAsync(args, 4 * MiB).ConfigureAwait(false)).RequireSuccess();
        var entries = new List<Entry>();
        var rest = bytes.AsSpan();
        while (!rest.IsEmpty)
        {
            if (entries.Count >= 20000) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            var end = rest.IndexOf((byte)0);
            if (end < 0) throw Invalid();
            var record = rest[..end];
            rest = rest[(end + 1)..];
            var tab = record.IndexOf((byte)'\t');
            if (tab < 0 || tab > 64 || tab == record.Length - 1) throw Invalid();
            var header = PluginGitRefs.Decode(record[..tab]).Split(' ');
            if (header.Length != 3 || header[1] != (header[0] switch
                { "040000" => "tree", "160000" => "commit", _ => "blob" })) throw Invalid();
            RequireId(header[2]);
            var name = PluginGitRefs.Decode(record[(tab + 1)..]);
            if (name.Length > 4096 || name.Count(c => c == '/') > 32) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            entries.Add(new(header[0], header[2], name));
        }
        return entries;

        static ExternalPluginException Invalid() => new(ExternalPluginProblem.InvalidResponse);
    }

    internal async Task<string> SubtreeAsync(string tree, string directory)
    {
        if (directory.Length == 0) return tree;
        foreach (var segment in directory.Split('/'))
        {
            if (!PluginSourceSpec.IsPortableName(segment)) throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
            var entries = await ListAsync(tree, false).ConfigureAwait(false);
            var entry = entries.Find(item => item.Path == segment);
            if (entry is null) throw new ExternalPluginException(ExternalPluginProblem.MissingPath);
            if (entry.Mode != "040000") throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
            tree = entry.Id;
        }
        return tree;
    }

    internal async Task<ExternalPluginSnapshot> SnapshotAsync(string tree, string directory)
    {
        var subtree = await SubtreeAsync(tree, directory).ConfigureAwait(false);
        var entries = await ListAsync(subtree, true).ConfigureAwait(false);
        var names = new ExternalPluginSnapshot.PackageNames();
        var blobs = new List<Entry>();
        foreach (var entry in entries)
        {
            if (entry.Mode is not ("040000" or "100644" or "100755"))
                throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
            names.Add(entry.Path, entry.Mode == "040000");
            if (entry.Mode != "040000") blobs.Add(entry);
        }
        if (!blobs.Any(item => item.Path == "plugin.cs")) throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
        var input = string.Concat(blobs.Select(entry => entry.Id + "\n"));
        var result = await CommandAsync(["cat-file", "--batch"], ExternalPluginSnapshot.MaxBytes + blobs.Count * 64, input).ConfigureAwait(false);
        return new(subtree, ParseBlobs(result.RequireSuccess(), blobs));
    }

    private static SortedDictionary<string, byte[]> ParseBlobs(byte[] bytes, List<Entry> blobs)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var remaining = ExternalPluginSnapshot.MaxBytes;
        var rest = bytes.AsSpan();
        foreach (var blob in blobs)
        {
            var end = rest.IndexOf((byte)'\n');
            if (end is < 47 or > 62 || PluginGitRefs.Decode(rest[..40]) != blob.Id || !rest[40..46].SequenceEqual(" blob "u8)
                || !Utf8Parser.TryParse(rest[46..end], out long length, out var used) || used != end - 46 || length < 0)
                throw Invalid();
            if (length > remaining) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            rest = rest[(end + 1)..];
            if (rest.Length <= length || rest[(int)length] != '\n') throw Invalid();
            files.Add(blob.Path, rest[..(int)length].ToArray());
            remaining -= (int)length;
            rest = rest[((int)length + 1)..];
        }
        if (!rest.IsEmpty) throw Invalid();
        return files;

        static ExternalPluginException Invalid() => new(ExternalPluginProblem.InvalidResponse);
    }

    internal async Task<IReadOnlyList<ExternalPluginCandidate>> InspectAsync(string tree, PluginSourceSpec spec,
        PluginGitTarget target, bool discover)
    {
        var candidates = new List<ExternalPluginCandidate>();
        if (!discover || spec.Path.Length != 0)
        {
            Add(spec.Path, await SnapshotAsync(tree, spec.Path).ConfigureAwait(false));
            return candidates;
        }
        var entries = await ListAsync(tree, true).ConfigureAwait(false);
        var folders = entries.Where(item => item.Mode == "040000").ToDictionary(item => item.Path, item => item.Id, StringComparer.Ordinal);
        folders.Add("", tree);
        var count = 0;
        foreach (var entry in entries)
        {
            if (entry.Path != "plugin.cs" && !entry.Path.EndsWith("/plugin.cs", StringComparison.Ordinal)) continue;
            if (++count > 128) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            var directory = entry.Path[..^"plugin.cs".Length].TrimEnd('/');
            try
            {
                // A discovered candidate must also be expressible as a literal Catalog selection.
                _ = new PluginSourceSpec(spec.Git, directory);
                if (folders.TryGetValue(directory, out var subtree))
                    Add(directory, await SnapshotAsync(subtree, "").ConfigureAwait(false));
            }
            catch (ArgumentException) { }
            catch (ExternalPluginException ex) when (ex.Problem is ExternalPluginProblem.UnsafePath
                or ExternalPluginProblem.UnsafeDirective or ExternalPluginProblem.InvalidPackage) { }
        }
        return candidates;

        void Add(string directory, ExternalPluginSnapshot snapshot)
        {
            var basename = directory.Length == 0 ? spec.Git[(spec.Git.LastIndexOfAny(['/', ':']) + 1)..] : directory[(directory.LastIndexOf('/') + 1)..];
            if (directory.Length == 0 && basename.EndsWith(".git", StringComparison.Ordinal)) basename = basename[..^4];
            candidates.Add(new(target, directory, basename, snapshot.Tree, snapshot.Digest));
        }
    }
}
