using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins;

internal sealed record PluginFileDelta(int Added, int Removed, int Changed, string[] Paths);

// This is the entire build input below the package, not just the set the compiler happens
// to read. A snapshot is constructed the same way from Git and when verifying an installation.
internal sealed class ExternalPluginSnapshot
{
    internal const int MaxFiles = 512;
    internal const int MaxBytes = 32 * 1024 * 1024;
    internal const int MaxDepth = 12;
    private readonly SortedDictionary<string, byte[]> _files;

    internal ExternalPluginSnapshot(string tree, SortedDictionary<string, byte[]> files)
    {
        if (!files.ContainsKey("plugin.cs")) throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
        Tree = tree;
        _files = files;
        var directives = new List<string>();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("codealta-plugin-v1\0"u8);
        Span<byte> length = stackalloc byte[4];
        foreach (var (name, bytes) in files)
        {
            if (bytes.AsSpan().StartsWith("version https://git-lfs.github.com/spec/v1"u8)
                || bytes.AsSpan().StartsWith("version https://hawser.github.com/spec/v1"u8))
                throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
            if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) ReadDirectives(name, bytes, directives);
            var path = Encoding.UTF8.GetBytes(name);
            BinaryPrimitives.WriteInt32BigEndian(length, path.Length);
            hash.AppendData(length);
            hash.AppendData(path);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        Digest = "v1:" + Convert.ToHexStringLower(hash.GetHashAndReset());
        Directives = directives;
    }

    internal string Tree { get; }
    internal string Digest { get; }
    internal IReadOnlyList<string> Directives { get; }
    internal IEnumerable<string> Names => _files.Keys;
    internal ReadOnlyMemory<byte> Content(string name) => _files[name];

    internal PluginFileDelta Compare(ExternalPluginSnapshot? installed, int maxPaths = 32)
    {
        var added = 0;
        var removed = 0;
        var changed = 0;
        var paths = new List<string>();
        foreach (var name in Names.Union(installed?.Names ?? [], StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!_files.TryGetValue(name, out var current)) removed++;
            else if (installed is null || !installed._files.TryGetValue(name, out var previous)) added++;
            else if (!current.AsSpan().SequenceEqual(previous)) changed++;
            else continue;
            if (paths.Count < maxPaths) paths.Add(name);
        }
        return new(added, removed, changed, [.. paths]);
    }

    // Validate every source independently, including sources reached transitively by a glob or
    // #:ref. A project, property expansion or alternate encoding cannot be proved self-contained.
    private void ReadDirectives(string name, byte[] bytes, List<string> directives)
    {
        string text;
        try { text = PluginGitRefs.Decode(bytes); }
        catch (ExternalPluginException) { throw Unsafe(); }
        if (text.Contains('\0')) throw Unsafe();
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.TrimStart('\uFEFF').Trim().TrimStart('\uFEFF').TrimStart();
            if (!line.StartsWith("#:", StringComparison.Ordinal)) continue;
            if (line.Length > 1024 || directives.Count >= 512) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            var directive = line[2..].TrimStart();
            var separator = directive.IndexOfAny(' ', '\t');
            if (separator <= 0) throw Unsafe();
            var kind = directive[..separator].ToString().ToLowerInvariant();
            var value = directive[separator..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            else if (value.ContainsAny(' ', '\t')) throw Unsafe();
            if (value.IsEmpty || value.ContainsAny(";\"'%$:<>=|") || value.ToString().Any(char.IsControl)) throw Unsafe();
            if (kind == "package")
            {
                if (value.ContainsAny("/\\") || value.Contains("@(", StringComparison.Ordinal)) throw Unsafe();
            }
            else
            {
                if (kind is not ("include" or "exclude" or "ref") || value.Contains('@')
                    || !value.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) throw Unsafe();
                var folder = name[..(name.LastIndexOf('/') + 1)];
                var relative = value.ToString().Replace('\\', '/');
                if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
                foreach (var part in relative.Split('/'))
                {
                    if (!PluginSourceSpec.IsPortableName(part.Replace('*', '_').Replace('?', '_'))) throw Unsafe();
                }
                var glob = relative.AsSpan().ContainsAny('*', '?');
                if (glob ? kind == "ref" : kind != "exclude" && !_files.ContainsKey(folder + relative)) throw Unsafe();
            }
            directives.Add($"{name}: {line}");
        }

        static ExternalPluginException Unsafe() => new(ExternalPluginProblem.UnsafeDirective);
    }

    // The caller supplies a new host-owned staging folder, never a project path. Nothing
    // already present can become a package file, including through a parent link.
    internal void Materialize(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        ExternalPluginPaths.Check(root);
        if (Directory.Exists(root) || File.Exists(root)) throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        ExternalPluginPaths.CreateDirectory(root);
        foreach (var (name, bytes) in _files)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(name, root);
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
            ExternalPluginPaths.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
        }
        if (ReadDisk(root, Tree, token).Digest != Digest) throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
    }

    internal static ExternalPluginSnapshot ReadDisk(string directory, string tree, CancellationToken token)
    {
        var root = ExternalPluginPaths.PhysicalDirectory(directory);
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var names = new PackageNames();
        var remaining = MaxBytes;
        Visit(new DirectoryInfo(root), "");
        return new(tree, files);

        void Visit(DirectoryInfo folder, string prefix)
        {
            ExternalPluginPaths.RejectStreams(folder.FullName, directory: true);
            var found = false;
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                found = true;
                ExternalPluginPaths.RequirePlain(item.Attributes);
                var relative = prefix + item.Name;
                names.Add(relative, item is DirectoryInfo);
                if (item is DirectoryInfo child)
                {
                    Visit(child, relative + "/");
                    continue;
                }
                // The handle walk rejects hard links, redirected ancestors and non-regular
                // files (notably a FIFO before it can block a startup integrity check).
                using var stream = RegularFileHandles.OpenRegular(item.FullName, root, write: false);
                ExternalPluginPaths.RejectStreams(item.FullName, directory: false);
                if (!stream.CanSeek || stream.Length > remaining) throw new ExternalPluginException(ExternalPluginProblem.Limit);
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1) throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
                remaining -= bytes.Length;
                files.Add(relative, bytes);
            }
            if (!found) throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
        }
    }

    // Git ls-tree -t and the disk walk both enumerate directories before their children.
    internal sealed class PackageNames
    {
        private readonly HashSet<string> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
        private int _files;

        internal void Add(string path, bool directory)
        {
            var slash = path.LastIndexOf('/');
            var name = path[(slash + 1)..];
            if (path.Length > 4096 || path.Count(c => c == '/') >= MaxDepth || _entries.Count >= MaxFiles * MaxDepth
                || !directory && ++_files > MaxFiles) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            if (!PluginSourceSpec.IsPortableName(name) || !_entries.Add(path.Normalize())
                || slash >= 0 && !_folders.Contains(path[..slash])) throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
            if (name.ToLowerInvariant() is "directory.build.props" or "directory.build.targets" or "directory.packages.props" or "global.json"
                || name.Equals("plugin.cs", StringComparison.OrdinalIgnoreCase) && (directory || path != "plugin.cs"))
                throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
            if (directory) _folders.Add(path);
        }
    }
}
