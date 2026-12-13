using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins;

// Each attempt gets a new directory, including intermediates: an untrusted cache miss must
// not turn into an incremental build reusing the very DLL we just rejected.
internal static class ExternalPluginOutput
{
    internal static string Root(string profile, string generation)
        => Path.GetFullPath(Path.Combine(profile, "cache", "plugins", "build", generation));

    internal static string Root(SourcePluginPackage package) => Root(package.Root.ProfileRoot!, package.Origin.Generation!);

    internal static string Receipt(SourcePluginPackage package)
        => Path.Combine(ExternalPluginGenerations.Store(package.Root.ProfileRoot!), "leases", package.Origin.Generation + ".sha256");

    internal static string CreateAttempt(SourcePluginPackage package)
    {
        var path = Path.Combine(Root(package), Guid.NewGuid().ToString("N"));
        ExternalPluginPaths.CreateDirectory(path);
        return path;
    }

    internal static bool Matches(PluginBuildResult build)
        => build.OutputDigest is not null && build.OutputDigest == Digest(build.Package, build.OutputAssemblyPath!);

    internal static string Digest(SourcePluginPackage package, string assembly, string? attempt = null)
    {
        var root = Root(package);
        var path = Path.GetFullPath(assembly);
        var relative = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
        if (path != assembly || relative.Length < 3 || !Guid.TryParseExact(relative[0], "N", out _)
            || relative[1] != "bin" || attempt is not null && Path.Combine(root, relative[0]) != attempt)
            throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        ExternalPluginPaths.Check(path);
        if (!File.Exists(path)) throw new ExternalPluginException(ExternalPluginProblem.Storage);

        // Dependencies and runtime configuration are load inputs too. Hash framed relative
        // paths and the fixed-size file hashes, without following links.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Visit(new DirectoryInfo(Path.GetDirectoryName(path)!), "", 0);
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void Visit(DirectoryInfo directory, string prefix, int depth)
        {
            if (depth > 32) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                ExternalPluginPaths.RequirePlain(item.Attributes);
                if (item is DirectoryInfo child)
                {
                    Visit(child, prefix + item.Name + "/", depth + 1);
                    continue;
                }
                using var file = RegularFileHandles.OpenRegular(item.FullName, root, write: false);
                hash.AppendData(Encoding.UTF8.GetBytes(prefix + item.Name + "\0"));
                hash.AppendData(SHA256.HashData(file));
            }
        }
    }

    // The disposable manifest must not be its own authority for the expected output hash.
    internal static bool HasReceipt(SourcePluginPackage package, byte[] bytes)
    {
        var path = Receipt(package);
        ExternalPluginPaths.Check(path);
        using var file = StagedFileReplacement.OpenReplacedFile(path);
        if (file is not { Length: 32 }) return false;
        Span<byte> expected = stackalloc byte[32];
        file.ReadExactly(expected);
        return expected.SequenceEqual(SHA256.HashData(bytes));
    }
}
