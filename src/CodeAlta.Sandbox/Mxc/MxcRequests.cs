using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Mxc.Sdk.V1;

namespace CodeAlta.Sandbox.Mxc;

/// <summary>The mxc request of a policy.</summary>
internal static class MxcRequests
{
    // The most entries denied beside the parent folders of the grants: a folder with more is left out of the chain.
    private const int MaximumChainEntries = 20_000;

    // The services of macOS that tools need beside those of mxc's baseline:
    // - the names of users and groups (getpwuid, the groups of a file), which .NET asks when it writes an apphost;
    // - the check of a certificate: .NET validates TLS with Security.framework, which needs securityd and trustd
    //   (NuGet fails with "bad certificate format" without them). The keychains stay out of reach: their files are
    //   not granted, and mxc's `keychainAccess`, which grants them, is never set.
    private static readonly string[] SeatbeltMachServices =
        ["com.apple.system.opendirectoryd.libinfo", "com.apple.SecurityServer", "com.apple.trustd", "com.apple.trustd.agent"];

    // Services allowed under mxc 1.1.0-alpha customMachLookups when keychainAccess is false: mxc rejects
    // com.apple.SecurityServer there, and contained browsers use --use-mock-keychain rather than Keychain.
    private static readonly string[] SeatbeltCustomMachLookups =
        ["com.apple.system.opendirectoryd.libinfo", "com.apple.trustd", "com.apple.trustd.agent"];

    public static ContainerRequest Create(SandboxPolicy policy, string commandLine, string? proxyEndpoint, bool listsVolumeRoots = true)
    {
        var filesystem = BuildFilesystem(policy, out var containerFilesystem, listsVolumeRoots);

        return new ContainerRequest(commandLine)
        {
            Containment = OperatingSystem.IsWindows() ? new Containment.ProcessContainer { Filesystem = containerFilesystem }
                : OperatingSystem.IsMacOS() ? new Containment.Seatbelt { ExtraMachLookups = [.. SeatbeltMachServices] }
                : new Containment.Bubblewrap(),
            WorkingDirectory = policy.WorkingDirectory,
            Environment = new Dictionary<string, string>(policy.Environment),
            Filesystem = filesystem,
            Network = Network(policy, proxyEndpoint),
            // Disabled UI stops the processes of tools at start (win32k lockdown); the clipboard stays closed.
            Ui = new UiPolicy { Disable = false, Clipboard = ClipboardPolicy.None, AllowInputInjection = false },
        };
    }

    // mxc's typed V1 Seatbelt contract (1.0.0) only exposes exact extraMachLookups and has no mach-register field;
    // customMachRegisters and prefix-matched customMachLookups require the 1.1.0-alpha one-shot JSON contract.
    internal static string? CreateSeatbeltCustomJson(SandboxPolicy policy, string commandLine, string? proxyEndpoint)
    {
        if (policy.SeatbeltMachRegisters.Count == 0) return null;
        var filesystem = BuildFilesystem(policy, out _, listsVolumeRoots: false, forMacSeatbelt: true);
        var network = NonWindowsNetwork(policy, proxyEndpoint);

        var buffer = new ArrayBufferWriter<byte>(2048);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("version", "1.1.0-alpha");
            writer.WriteString("containerId", $"codealta-{Guid.NewGuid():N}");
            writer.WriteString("containment", "seatbelt");

            writer.WriteStartObject("lifecycle");
            writer.WriteBoolean("destroyOnExit", true);
            writer.WriteBoolean("preservePolicy", false);
            writer.WriteEndObject();

            writer.WriteStartObject("process");
            writer.WriteString("commandLine", commandLine);
            writer.WriteString("cwd", policy.WorkingDirectory);
            writer.WriteNumber("timeout", 0);
            writer.WriteStartArray("env");
            foreach (var (key, value) in policy.Environment)
            {
                if (string.IsNullOrEmpty(key) || key.Contains('=', StringComparison.Ordinal))
                    throw new ArgumentException("Environment keys must be nonempty and must not contain '='.", nameof(policy));
                writer.WriteStringValue(key + "=" + value);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WriteStartObject("filesystem");
            WriteStringArray(writer, "readwritePaths", filesystem.ReadwritePaths);
            WriteStringArray(writer, "readonlyPaths", filesystem.ReadonlyPaths);
            WriteStringArray(writer, "deniedPaths", filesystem.DeniedPaths);
            writer.WriteEndObject();

            writer.WriteStartObject("network");
            if (network.Egress is { Default: { } egressDefault })
            {
                writer.WriteStartObject("egress");
                writer.WriteString("default", FormatNetworkAction(egressDefault));
                writer.WriteEndObject();
            }
            if (network.Ingress is not null)
            {
                writer.WriteStartObject("ingress");
                if (network.Ingress.Default is { } ingressDefault) writer.WriteString("default", FormatNetworkAction(ingressDefault));
                if (network.Ingress.HostLoopback is { } hostLoopback) writer.WriteString("hostLoopback", FormatNetworkAction(hostLoopback));
                writer.WriteEndObject();
            }
            writer.WriteEndObject();

            if (network.RuntimeConfig?.NetworkProxy is { } proxy)
            {
                writer.WriteStartObject("runtimeConfig");
                writer.WriteString("networkProxy", proxy);
                writer.WriteEndObject();
            }

            writer.WriteStartObject("ui");
            writer.WriteBoolean("disable", false);
            writer.WriteString("clipboard", "none");
            writer.WriteBoolean("injection", false);
            writer.WriteEndObject();

            writer.WriteStartObject("seatbelt");
            writer.WriteStartObject("customMachLookups");
            writer.WriteString("default", "deny");
            WriteStringArray(writer, "allow", SeatbeltCustomMachLookups.Concat(policy.SeatbeltMachRegisters).Distinct(StringComparer.Ordinal));
            writer.WriteEndObject();

            writer.WriteStartObject("customMachRegisters");
            writer.WriteStartObject("global");
            writer.WriteString("default", "deny");
            WriteStringArray(writer, "allow", policy.SeatbeltMachRegisters.Distinct(StringComparer.Ordinal));
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string propertyName, IEnumerable<string> values)
    {
        writer.WriteStartArray(propertyName);
        foreach (var value in values) writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    private static string FormatNetworkAction(NetworkAction action) => action == NetworkAction.Allow ? "allow" : "deny";

    private static FilesystemPolicy BuildFilesystem(SandboxPolicy policy, out ProcessContainerFilesystemPolicy? containerFilesystem,
        bool listsVolumeRoots, bool forMacSeatbelt = false)
    {
        var filesystem = new FilesystemPolicy();
        foreach (var path in policy.ReadWrite) filesystem.ReadwritePaths.Add(path);
        foreach (var path in policy.ReadOnly.Where(static path => Directory.Exists(path) || File.Exists(path))) filesystem.ReadonlyPaths.Add(path);
        // A denied path needs its parent folder (the container refuses a path it cannot find); one without it cannot
        // be created by the sandbox either, unless inside a folder it writes, where Prepare made the parent.
        foreach (var path in policy.Denied.Where(Reachable)) filesystem.DeniedPaths.Add(path);
        // An entry that exists is read-only; one that does not is denied, which keeps it from being created
        // without creating it (a read-only grant of a missing path protects nothing).
        foreach (var path in policy.Protected)
        {
            if (Directory.Exists(path) || File.Exists(path)) filesystem.ReadonlyPaths.Add(path);
            else if (Reachable(path)) filesystem.DeniedPaths.Add(path);
        }

        // Bubblewrap mounts each grant, and a mount point is neither moved nor removed: each folder above a protected
        // entry is mounted on itself, so that the sandbox cannot take the entry out of its path, nor put a new folder
        // in its place (Windows holds them open, see ProtectedEntryHolds).
        if (!forMacSeatbelt && OperatingSystem.IsLinux())
        {
            foreach (var folder in ProtectedEntryHolds.FoldersAbove(policy)) filesystem.ReadwritePaths.Add(folder);
        }

        containerFilesystem = null;
        if (!forMacSeatbelt && OperatingSystem.IsWindows() && !policy.ExactGrants)
        {
            var volumeRoots = AddParentChain(filesystem, grantParents: true);
            if (listsVolumeRoots) containerFilesystem = new ProcessContainerFilesystemPolicy { EnumeratePaths = volumeRoots };
            // The only grant that Windows 11 24H2 and 25H2 offer: tools can walk from the root, and the sandbox can create
            // folders there (doc/sandbox.md).
            else filesystem.ReadwritePaths.AddRange(volumeRoots);
        }
        else if (forMacSeatbelt || OperatingSystem.IsMacOS()) AddParentChain(filesystem, grantParents: false, policy.DataRoot, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        return filesystem;
    }

    // Tools resolve a path one folder at a time from the volume root (git, node) and fail on a folder that is not
    // granted. A read-only grant cascades to everything below it, so each parent folder of a read-write grant is
    // granted read-only with every other entry denied. The volume root is returned, for the enumeration list of the
    // container where Windows has one: read-only it opens the whole disk, and read-write it lets the sandbox create
    // folders there and write in them, which a default Windows lets every user do at the root of a disk. A link to a folder the sandbox needs stays:
    // mxc denies what a denied link names, and a Windows profile has such links (`Local Settings` names AppData\Local),
    // so that a shell that walks through that folder could not reach a project below it. What the link leads to is
    // checked as by its real path. A compatibility junction Windows blocks is also left out (IsBlockedJunction).
    // A file another program holds open is told apart by how it refuses to open:
    // - delete-on-close (the temporary files of %TEMP%): the container opens a denied path without sharing its deletion,
    //   which such a file refuses, and would not start; it is left out;
    // - held by the system for the whole sign-in (NTUSER.DAT and its logs): nobody else reads it; it is left out;
    // - locked a moment (a journal writing its header): it is checked again a few times, and denied once it is free,
    //   since left out it would stay readable through the grant of its folder for the whole life of the container.
    //   One still held then is left out: nobody reads it while it is.
    // On macOS (grantParents false) the parents are not granted: Seatbelt lets every path be looked up, but shows the
    // metadata of every file, so a file in a parent folder (.editorconfig, Directory.Build.props) seems there and
    // cannot be opened, and builds fail. Its other entries are denied with their metadata, so that they are not there,
    // as on Windows and Linux. A link is left out: mxc denies what a denied link names, which may be a grant. The
    // grants in the data folder of the sandboxes (`unchained`) are left out too: tools walk up from the project, and
    // mxc takes about half a second more to start with the hundreds of entries of `~/Library` and its caches denied.
    // Only the folders inside `within` (the home folder) deny their entries: those of `/private` are the system's own.
    internal static List<string> AddParentChain(FilesystemPolicy filesystem, bool grantParents, string? unchained = null, string? within = null,
        Action<TimeSpan>? wait = null)
    {
        var comparer = SandboxPolicyBuilder.PathComparer;
        var grants = new HashSet<string>(filesystem.ReadwritePaths.Concat(filesystem.ReadonlyPaths).Select(static path => Path.TrimEndingDirectorySeparator(path)), comparer);
        var chain = new HashSet<string>(comparer);
        var roots = new HashSet<string>(comparer);
        void AddParents(string path)
        {
            for (var folder = Directory.GetParent(path); folder is not null; folder = folder.Parent)
            {
                if (folder.Parent is null) roots.Add(folder.FullName);
                else chain.Add(Path.TrimEndingDirectorySeparator(folder.FullName));
            }
        }

        foreach (var grant in filesystem.ReadwritePaths.Where(grant => unchained is null || !SandboxPolicyBuilder.IsInside(unchained, grant)).ToList()) AddParents(grant);
        // A read-only grant below a folder of the chain (a tool folder under the home folder) chains its own parents
        // too: otherwise its parent (~/.cargo) would stay readable whole, with what it holds beside the grant.
        foreach (var grant in filesystem.ReadonlyPaths.ToList())
        {
            if (chain.Any(folder => !comparer.Equals(folder, grant) && SandboxPolicyBuilder.IsInside(folder, grant))) AddParents(grant);
        }

        var denied = 0;
        var locked = new List<string>();
        foreach (var folder in chain.Where(folder => !grants.Any(grant => SandboxPolicyBuilder.IsInside(grant, folder))
                     && (within is null || SandboxPolicyBuilder.IsInside(within, folder))).Order(comparer))
        {
            List<FileSystemInfo> entries;
            try
            {
                entries = [.. new DirectoryInfo(folder).EnumerateFileSystemInfos()];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (denied + entries.Count > MaximumChainEntries) continue;
            if (grantParents) filesystem.ReadonlyPaths.Add(folder);
            foreach (var info in entries)
            {
                var entry = info.FullName;
                // An entry that leads to a grant stays (the data folder of the sandboxes, when it is not chained).
                if (chain.Contains(entry) || grants.Any(grant => SandboxPolicyBuilder.IsInside(entry, grant))) continue;
                if (!grantParents)
                {
                    if (IsLink(entry)) continue;
                }
                else
                {
                    var target = FinalTargetOf(entry);
                    if (target is not null && (roots.Contains(target) || chain.Contains(target) || grants.Any(grant => SandboxPolicyBuilder.IsInside(grant, target))))
                    {
                        continue;
                    }

                    if (IsBlockedJunction(info, target, chain))
                    {
                        continue;
                    }

                    if (File.Exists(entry) && HoldOf(entry) is var hold && hold != FileHold.Free)
                    {
                        if (hold == FileHold.Locked && !IsRegistryHive(entry)) locked.Add(entry);
                        continue;
                    }
                }

                filesystem.DeniedPaths.Add(entry);
                denied++;
            }
        }

        if (locked.Count > 0) DenyOnceFree(filesystem, locked, wait ?? Thread.Sleep);
        return grantParents ? [.. roots.Where(root => !grants.Contains(root))] : [];
    }

    // The waits for a file locked a moment, about a quarter of a second in all: only a start beside such a file waits.
    private static ReadOnlySpan<int> LockWaits => [10, 20, 40, 80, 100];

    private static void DenyOnceFree(FilesystemPolicy filesystem, List<string> locked, Action<TimeSpan> wait)
    {
        foreach (var milliseconds in LockWaits)
        {
            wait(TimeSpan.FromMilliseconds(milliseconds));
            locked.RemoveAll(path =>
            {
                var hold = HoldOf(path);
                if (hold == FileHold.Free) filesystem.DeniedPaths.Add(path);
                return hold != FileHold.Locked;
            });
            if (locked.Count == 0) return;
        }
    }

    // The addresses of the networks of this computer and of the cloud it may run in (private, carrier-grade, link-local
    // with its metadata service, multicast and reserved), which a network that is on never reaches. The loopback of the
    // container stays its own: that of the host is closed by the ingress policy.
    private static readonly string[] LocalNetworks =
    [
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "169.254.0.0/16", "172.16.0.0/12", "192.168.0.0/16", "224.0.0.0/4", "240.0.0.0/4",
        "fc00::/7", "fe80::/10", "ff00::/8",
    ];

    private static NetworkEgressPolicy InternetOnly() => new()
    {
        Default = NetworkAction.Allow,
        Deny = [new NetworkRulePolicy { To = [.. LocalNetworks.Select(static cidr => new NetworkPeerPolicy(cidr))] }],
    };

    private static NetworkPolicy Network(SandboxPolicy policy, string? proxyEndpoint)
        => OperatingSystem.IsWindows() ? WindowsNetwork(policy, proxyEndpoint) : NonWindowsNetwork(policy, proxyEndpoint);

    private static NetworkPolicy NonWindowsNetwork(SandboxPolicy policy, string? proxyEndpoint) => policy.ThroughProxy
        // Nothing comes in, and the loopback of this computer stays closed: Seatbelt opens every port of this computer
        // for an allowed host loopback (only the port of the proxy is opened then), and Bubblewrap refuses ingress. A
        // network that is on goes through the proxy too, with every host (SandboxPolicy.ThroughProxy).
        ? new NetworkPolicy
        {
            Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny },
            Ingress = new NetworkIngressPolicy { Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny },
            RuntimeConfig = new NetworkRuntimeConfig { NetworkProxy = proxyEndpoint },
        }
        // The container has a network namespace of its own, with its own loopback.
        : new NetworkPolicy { Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny } };

    private static NetworkPolicy WindowsNetwork(SandboxPolicy policy, string? proxyEndpoint) => policy.Network switch
    {
        // Through the proxy alone: the process container lets the container reach that loopback port and nothing else
        // (its proxy without a peer identity needs host loopback and ingress allowed).
        SandboxNetwork.Hosts => new NetworkPolicy
        {
            Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny },
            Ingress = new NetworkIngressPolicy { Default = NetworkAction.Allow, HostLoopback = NetworkAction.Allow },
            RuntimeConfig = new NetworkRuntimeConfig { NetworkProxy = proxyEndpoint },
        },
        SandboxNetwork.On => new NetworkPolicy
        {
            Egress = InternetOnly(),
            Ingress = new NetworkIngressPolicy { Default = NetworkAction.Allow, HostLoopback = NetworkAction.Deny },
        },
        // No network; the loopback of the container is allowed, so that its own programs talk to each other (a test
        // host and its runner), while the services of the host stay out of reach.
        _ => new NetworkPolicy
        {
            Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny, Allow = [new NetworkRulePolicy { To = [new NetworkPeerPolicy("127.0.0.0/8")] }] },
            Ingress = new NetworkIngressPolicy { Default = NetworkAction.Allow, HostLoopback = NetworkAction.Deny },
        },
    };

    private static bool Reachable(string path) => Directory.Exists(path) || File.Exists(path) || Directory.Exists(Path.GetDirectoryName(path));

    private static bool IsLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string? FinalTargetOf(string path)
    {
        try
        {
            return new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) is { } target ? Path.TrimEndingDirectorySeparator(target.FullName) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Windows blocks listing compatibility junctions such as Documents\My Music, even for mxc when
    // installing a deny. Only omit this generated rule when the resolved final target is covered by the parent chain.
    private static bool IsBlockedJunction(FileSystemInfo entry, string? finalTarget, HashSet<string> chain)
    {
        const FileAttributes junction = FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;
        if ((entry.Attributes & junction) != junction) return false;
        if (finalTarget is null || !Path.IsPathFullyQualified(finalTarget)
            || !chain.Any(folder => SandboxPolicyBuilder.IsInside(folder, finalTarget))) return false;

        try
        {
            _ = Directory.EnumerateFileSystemEntries(entry.FullName).Any();
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private enum FileHold
    {
        /// <summary>It opens as the container opens it: it is denied.</summary>
        Free,

        /// <summary>It is no longer there: the container refuses a path it cannot find.</summary>
        Gone,

        /// <summary>It opens only when its deletion is shared: another program holds it delete-on-close.</summary>
        DeleteOnClose,

        /// <summary>It does not open at all: another program locks it, or the system holds it.</summary>
        Locked,
    }

    private static FileHold HoldOf(string path)
    {
        // Without FileShare.Delete first, as the container opens it: a file open delete-on-close refuses that open.
        return Open(path, FileShare.ReadWrite) is { } plain ? plain
            : Open(path, FileShare.ReadWrite | FileShare.Delete) is { } shared ? shared == FileHold.Free ? FileHold.DeleteOnClose : shared
            : FileHold.Locked;

        static FileHold? Open(string path, FileShare share)
        {
            try
            {
                using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, share);
                return FileHold.Free;
            }
            catch (UnauthorizedAccessException)
            {
                // Not readable here: denied as any other entry.
                return FileHold.Free;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return FileHold.Gone;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    // The registry hive of the user (NTUSER.DAT and its logs, at the root of the profile) stays locked by the system for
    // the whole sign-in: no start waits for it.
    private static bool IsRegistryHive(string path)
        => Path.GetFileName(path).StartsWith("ntuser.", StringComparison.OrdinalIgnoreCase)
           && string.Equals(Path.GetDirectoryName(path), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase);
}
