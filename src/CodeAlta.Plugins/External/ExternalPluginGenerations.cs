using System.Text;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins;

// Neither a declaration nor state.json is a deletion capability. Only generations created by
// this publisher have a separate ownership receipt. Lock files stay put across process exits.
internal static class ExternalPluginGenerations
{
    internal static string Store(string profile) => Path.Combine(profile, "external-plugins");

    internal static string Folder(string profile, string generation)
        => Path.Combine(Store(profile), "packages", Segment(generation));

    private static string Segment(string generation)
        => CodeAlta.Catalog.PluginSourceSpec.IsValidPackageId(generation) ? generation : throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);

    private static string LockPath(string profile, string generation)
        => Path.Combine(Store(profile), "leases", Segment(generation) + ".lock");

    internal static IDisposable? Lease(SourcePluginPackage package)
        => package.Origin.Kind == PluginOriginKind.External ? Lease(package.Root.ProfileRoot!, package.Origin.Generation!) : null;

    internal static IDisposable Lease(string profile, string generation)
    {
        var path = LockPath(profile, generation);
        ExternalPluginPaths.CreateDirectory(Path.GetDirectoryName(path)!);
        ExternalPluginPaths.Check(path);
        return new Reader(profile, generation, new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, 1));
    }

    private sealed class Reader(string profile, string generation, FileStream held) : IDisposable
    {
        public void Dispose()
        {
            held.Dispose();
            if (File.Exists(LockPath(profile, generation) + ".delete")) Collect(profile, generation);
        }
    }

    internal static void PublishFolder(ExternalPluginApproval approval, string staged)
    {
        var profile = approval.Owner.Profile;
        var path = Folder(profile, approval.Generation);
        ExternalPluginPaths.Check(staged);
        ExternalPluginPaths.Check(path);
        if (Directory.Exists(path) || File.Exists(path) || Directory.Exists(ExternalPluginOutput.Root(profile, approval.Generation)))
            throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        ExternalPluginPaths.CreateDirectory(Path.GetDirectoryName(path)!);
        var receipt = LockPath(profile, approval.Generation) + ".owner";
        ExternalPluginPaths.Check(receipt);
        var fingerprint = Encoding.ASCII.GetBytes(approval.Owner.Fingerprint());
        using (var file = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            file.Write(fingerprint);
        try { Directory.Move(staged, path); }
        catch
        {
            // We did not create the destination. Never give cleanup a claim to it.
            File.Delete(receipt);
            throw;
        }
        // The publisher holds a reader until after the state write. If it disappears
        // earlier, another host can collect the abandoned candidate on its next start.
        var marker = LockPath(profile, approval.Generation) + ".delete";
        ExternalPluginPaths.Check(marker);
        SafeFile.WriteAllBytes(marker, fingerprint);
    }

    internal static void Published(ExternalPluginApproval approval)
    {
        try { File.Delete(LockPath(approval.Owner.Profile, approval.Generation) + ".delete"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void Schedule(ExternalPluginApproval? approval)
    {
        if (approval is not null) Schedule(approval.Owner, approval.Generation);
    }

    // Revocation also retires snapshots kept for a reviewed revert after a failed start.
    // Called with this installation's publication lock still held.
    internal static void ScheduleAll(PluginInstallation owner)
    {
        var directory = Path.Combine(Store(owner.Profile), "leases");
        try
        {
            ExternalPluginPaths.Check(directory);
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*.lock.owner"))
                Schedule(owner, Path.GetFileName(file)[..^".lock.owner".Length]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Schedule(PluginInstallation owner, string generation)
    {
        if (!Guid.TryParseExact(generation, "N", out _)) return;
        var path = LockPath(owner.Profile, generation);
        try
        {
            ExternalPluginPaths.Check(path + ".owner");
            var fingerprint = owner.Fingerprint();
            if (ReadReceipt(path + ".owner") != fingerprint) return;
            ExternalPluginPaths.Check(path + ".delete");
            SafeFile.WriteAllBytes(path + ".delete", Encoding.ASCII.GetBytes(fingerprint));
            Collect(owner.Profile, generation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Retry deferred deletes after a host was killed without releasing its last reader.
    internal static void CollectDeferred(string profile)
    {
        var leases = Path.Combine(Store(profile), "leases");
        if (!Directory.Exists(leases)) return;
        try
        {
            ExternalPluginPaths.Check(leases);
            foreach (var file in Directory.EnumerateFiles(leases, "*.lock.delete"))
            {
                var generation = Path.GetFileName(file)[..^".lock.delete".Length];
                if (Guid.TryParseExact(generation, "N", out _)) Collect(profile, generation);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string? ReadReceipt(string path)
    {
        using var file = StagedFileReplacement.OpenReplacedFile(path);
        if (file is not { Length: 64 }) return null;
        Span<byte> bytes = stackalloc byte[64];
        file.ReadExactly(bytes);
        return Encoding.ASCII.GetString(bytes);
    }

    private static void Collect(string profile, string generation)
    {
        var path = LockPath(profile, generation);
        try
        {
            ExternalPluginPaths.Check(path);
            if (!LockFile.TryAcquire(path, out var held)) return;
            using (held)
            {
                ExternalPluginPaths.Check(path + ".owner");
                ExternalPluginPaths.Check(path + ".delete");
                var fingerprint = ReadReceipt(path + ".delete");
                if (fingerprint is null || !ExternalPluginApproval.Hash(fingerprint) || ReadReceipt(path + ".owner") != fingerprint) return;
                if (new ExternalPluginApprovalStore(profile).Read().Values.Any(row => row.Generation == generation))
                {
                    File.Delete(path + ".delete");
                    return;
                }

                DeletePlainDirectory(Folder(profile, generation));
                DeletePlainDirectory(ExternalPluginOutput.Root(profile, generation));
                File.Delete(Path.ChangeExtension(path, ".sha256"));
                File.Delete(path + ".owner");
                File.Delete(path + ".delete");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void DeletePlainDirectory(string path)
    {
        ExternalPluginPaths.Check(path);
        if (!Directory.Exists(path)) return;
        // Never follow a junction, including one substituted for a package subdirectory.
        foreach (var child in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            ExternalPluginPaths.RequirePlain(child.Attributes);
            if (child is DirectoryInfo) DeletePlainDirectory(child.FullName);
            else child.Delete();
        }
        Directory.Delete(path);
    }
}
