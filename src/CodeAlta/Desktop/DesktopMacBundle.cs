using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.IO;
using CodeAlta.Core.Processes;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>
/// The executable of the macOS bundle, <c>CodeAlta.app</c>. The system knows a process by its executable:
/// the tool's own (<c>alta</c> in the .NET tools store, which the SDK signs as <c>apphost</c>) is in no bundle,
/// so the system listed it as "alta" in Privacy &amp; Security, once for each version (the folder of a version
/// holds its number) and with nothing to show in the Finder once that version was replaced. The bundle's
/// executable is therefore the .NET host itself: a copy of the tool's, which starts the application through
/// <see cref="AppLink"/>, a link to the folder of the installed version, and is signed as the bundle. The
/// process is then CodeAlta for the system, with its icon, and the bundle does not change when the tool is
/// updated, so neither does what the system has allowed it.
/// </summary>
/// <remarks>
/// A bundle started by the system has the bare environment of the Finder: <see cref="EnterLoginShell"/> starts
/// the same executable again through the user's login shell, which gives it the PATH of a terminal. When
/// the host cannot be made (no host beside the application, no <c>codesign</c>), the bundle's executable is
/// the script of <see cref="DesktopIntegration.MacLauncherScript"/>, which becomes the tool.
/// </remarks>
internal static class DesktopMacBundle
{
    /// <summary>The executable of the bundle, as its <c>Info.plist</c> names it.</summary>
    internal const string Executable = "CodeAlta";

    /// <summary>Set for the process started again through the login shell, and inherited by what it starts.</summary>
    internal const string LoginVariable = "CODEALTA_LOGIN_ENVIRONMENT";

    /// <summary>
    /// Set across <see cref="Reexec"/> so a failed stamp write cannot loop. Only the same process, not
    /// a child that inherited its environment, can consume it.
    /// </summary>
    internal const string ReexecVariable = "CODEALTA_BUNDLE_REEXEC";

    internal static string ReexecMarker(bool iconChanged) => $"{Environment.ProcessId}:{(iconChanged ? "icon" : "1")}";

    // The managed application the host starts: alta.dll.
    private static readonly string AppFile = typeof(DesktopMacBundle).Assembly.GetName().Name + ".dll";

    // The SDK's host keeps the path of the application in a buffer of 1025 bytes, zero after the path.
    private const int HostPathCapacity = 1024;

    // Prefix for temporary staging folders beside the bundle; unique per write to avoid collisions.
    private const string StagingPrefix = ".CodeAlta-staging";

    // PROC_PIDPATHINFO_MAXSIZE: 4 * MAXPATHLEN.
    private const int MaximumProcessPathBytes = 4 * 1024;

    private static readonly TimeSpan SignTimeout = TimeSpan.FromSeconds(60);

    // A competing launch must allow for a whole codesign run before giving up on the refresh.
    internal static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30) + (OperatingSystem.IsMacOS() ? SignTimeout : TimeSpan.Zero);

    /// <summary>The link to the folder of the installed version that the bundle starts.</summary>
    internal static string AppLink(string dataRoot) => Path.Combine(dataRoot, "integration", "app");

    /// <summary>The cross-process lock file that serializes desktop-entry and bundle refreshes for <paramref name="dataRoot"/>.</summary>
    internal static string LockPath(string dataRoot) => Path.Combine(dataRoot, "integration", "integration.lock");

    /// <summary>The executable path inside <paramref name="bundle"/>.</summary>
    internal static string ExecutablePath(string bundle) => Path.Combine(bundle, "Contents", "MacOS", Executable);

    /// <summary>
    /// Acquires the cross-process lock that serializes desktop-entry and macOS bundle refreshes.
    /// Returns null when another process holds the lock past <paramref name="timeout"/> or the lock cannot be opened.
    /// </summary>
    internal static FileStream? TryAcquireRefreshLock(string lockPath, TimeSpan timeout, out bool contended)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockPath);
        contended = false;
        try
        {
            if (Path.GetDirectoryName(lockPath) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            if (!LockFile.TryAcquire(lockPath, out var held))
            {
                contended = true;
                held = LockFile.Acquire(lockPath, timeout);
            }
            // FileShare.None is best effort on Unix (including file systems without flock). Never
            // remove another writer's staging area if the runtime silently skipped locking.
            const int exclusiveNonBlocking = 2 | 4; // LOCK_EX | LOCK_NB
            if (OperatingSystem.IsMacOS() && flock(held.SafeFileHandle, exclusiveNonBlocking) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                held.Dispose();
                throw new IOException($"Could not lock {lockPath} (errno {error}).");
            }
            return held;
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException
            or SecurityException or NotSupportedException)
        {
            if (LogManager.IsInitialized)
                LogManager.GetLogger("CodeAlta.Desktop").Warn($"The desktop entry lock could not be acquired: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Runs a serialized macOS bundle refresh under <paramref name="lockPath"/>: prepares the stamp (including
    /// updating the app link), re-checks <paramref name="stampPath"/> after acquiring the lock, and writes the
    /// bundle only when it is missing or out of date.
    /// </summary>
    internal static DesktopIntegration.DesktopEntryChange RefreshLocked(
        string lockPath,
        TimeSpan lockTimeout,
        string stampPath,
        string bundle,
        Func<string> prepareStamp,
        Func<bool> writeBundle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(stampPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundle);
        ArgumentNullException.ThrowIfNull(prepareStamp);
        ArgumentNullException.ThrowIfNull(writeBundle);

        using var held = TryAcquireRefreshLock(lockPath, lockTimeout, out var contended);
        var unchanged = new DesktopIntegration.DesktopEntryChange { Contended = contended };
        if (held is null) return unchanged;

        var existed = false;
        var iconChanged = false;
        var written = false;
        try
        {
            var current = prepareStamp();
            existed = Directory.Exists(bundle);
            var executableExists = existed && File.Exists(ExecutablePath(bundle));
            if (executableExists && File.Exists(stampPath) && File.ReadAllText(stampPath) == current)
                return unchanged;

            iconChanged = writeBundle();
            written = true;
            if (Path.GetDirectoryName(stampPath) is { Length: > 0 } stampDir) Directory.CreateDirectory(stampDir);
            SafeFile.WriteAllText(stampPath, current);
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Info($"Desktop entry written: {bundle}");
            return new(!existed, existed && iconChanged) { Written = true };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
            or NotSupportedException or ArgumentException or PlatformNotSupportedException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Warn($"The desktop entry could not be written: {exception.Message}");
            return written ? new(!existed, existed && iconChanged) { Written = true } : unchanged;
        }
    }

    /// <summary>
    /// The host of the bundle: <paramref name="apphost"/>, the SDK's host of the installed version, with the
    /// path of the application it starts replaced by <paramref name="relativePath"/>, relative to the folder
    /// of the executable as the host requires. Null when that path is not found once, or does not fit.
    /// </summary>
    internal static byte[]? Host(ReadOnlySpan<byte> apphost, string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        var current = Encoding.UTF8.GetBytes(AppFile + "\0");
        var at = apphost.IndexOf(current);
        if (at < 0 || apphost[(at + 1)..].IndexOf(current) >= 0) return null;
        var path = Encoding.UTF8.GetBytes(relativePath);
        if (path.Length >= HostPathCapacity || at + HostPathCapacity > apphost.Length) return null;
        // What follows the current path in the buffer is zero: nothing else is overwritten.
        if (apphost.Slice(at + current.Length, HostPathCapacity - current.Length).ContainsAnyExcept((byte)0)) return null;
        var host = apphost.ToArray();
        path.CopyTo(host, at);
        host.AsSpan(at + path.Length, HostPathCapacity - path.Length).Clear();
        return host;
    }

    /// <summary>
    /// The path of the application through <paramref name="appLink"/>, relative to the folder of the bundle's
    /// executable; null when there is none (another volume).
    /// </summary>
    internal static string? HostPath(string bundle, string appLink)
    {
        bundle = Path.TrimEndingDirectorySeparator(bundle);
        appLink = Path.TrimEndingDirectorySeparator(appLink);
        // The host starts from its physical folder, which can be at another depth when Applications
        // is a symlink. Resolve the link's parent, not the link: it must still select the installed version.
        if (!OperatingSystem.IsWindows()
            && Path.GetDirectoryName(bundle) is { } parent && RealPath(parent) is { } apps
            && Path.GetDirectoryName(appLink) is { } folder && RealPath(folder) is { } integration)
        {
            bundle = RealPath(bundle) ?? Path.Combine(apps, Path.GetFileName(bundle));
            appLink = Path.Combine(integration, Path.GetFileName(appLink));
        }
        var relative = Path.GetRelativePath(Path.Combine(bundle, "Contents", "MacOS"), Path.Combine(appLink, AppFile));
        return Path.IsPathRooted(relative) ? null : relative;
    }

    /// <summary>
    /// Points <paramref name="link"/> at <paramref name="folder"/>, the folder of the running version, at once
    /// for a bundle that starts at that moment.
    /// </summary>
    /// <returns>Whether the link changed.</returns>
    internal static bool RefreshAppLink(string link, string folder)
    {
        var target = Path.TrimEndingDirectorySeparator(folder);
        if (new FileInfo(link).LinkTarget is { } existing && Path.TrimEndingDirectorySeparator(existing) == target) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var next = $"{link}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.CreateSymbolicLink(next, target);
        try
        {
            if (rename(next, link) != 0) throw new IOException($"The link {link} could not be replaced (errno {Marshal.GetLastPInvokeError()}).");
            return true;
        }
        catch
        {
            try { File.Delete(next); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* Best-effort cleanup of temp link. */ }
            throw;
        }
    }

    /// <summary>What the bundle's content depends on: the stamp of the bundle, without the version of the tool.</summary>
    internal static string Fingerprint(string infoPlist, byte[]? host, string script, string iconFile)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(infoPlist));
        hash.AppendData(host ?? Encoding.UTF8.GetBytes(script));
        hash.AppendData(Encoding.UTF8.GetBytes(iconFile));
        return (host is null ? "script " : "host ") + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Whether <paramref name="processPath"/> is the executable inside <paramref name="bundle"/>.</summary>
    internal static bool IsRunningFromBundle(string? processPath, string? bundle)
    {
        if (string.IsNullOrWhiteSpace(processPath) || string.IsNullOrWhiteSpace(bundle)) return false;
        // On macOS let the file system resolve case: a case-sensitive volume can contain both names.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullProcess = Path.GetFullPath(processPath);
        var fullExpected = Path.GetFullPath(ExecutablePath(bundle));
        if (string.Equals(fullProcess, fullExpected, comparison)) return true;
        // On macOS, Environment.ProcessPath is realpath-canonicalized while ~/Applications or /var may traverse a symlink.
        if (OperatingSystem.IsWindows()) return false;
        return ResolvePath(fullProcess) is { } realProcess
            && ResolvePath(fullExpected) is { } realExpected
            && realProcess == realExpected;
    }

    /// <summary>
    /// Queries macOS <c>proc_pidpath</c> for the live executable path. Lookup can fail when the
    /// running binary has been unlinked (for example, replaced by a concurrent bundle refresh).
    /// </summary>
    [SupportedOSPlatform("macos")]
    internal static string? LiveProcessPath(int processId)
    {
        var buffer = new byte[MaximumProcessPathBytes];
        var length = proc_pidpath(processId, buffer, (uint)buffer.Length);
        return length > 0 && length < buffer.Length ? Encoding.UTF8.GetString(buffer, 0, length) : null;
    }

    /// <summary>
    /// Whether a process started from <paramref name="bundle"/> must <see cref="Reexec"/> after refreshing it:
    /// after contention a path alone cannot distinguish the old and new binary at the same name.
    /// </summary>
    internal static bool NeedsReexec(DesktopIntegration.DesktopEntryChange change, string? liveProcessPath, string bundle, bool bundleExecutableExists)
        => bundleExecutableExists && (change.Written || change.Contended || !IsRunningFromBundle(liveProcessPath, bundle));

    /// <summary>
    /// Writes the bundle: its contents are made and signed beside it, then take the place of the previous
    /// ones. The executable of a running application is never written over, and the bundle's folder stays the
    /// one the Dock knows. When the current process itself was started from this bundle's executable, callers
    /// must re-exec the new executable (<see cref="Reexec"/>) before starting the application so macOS path
    /// and code-signature lookups (<c>proc_pidpath</c>, <c>SecCodeCopyGuestWithAttributes</c>) do not fail on
    /// the unlinked previous binary.
    /// </summary>
    /// <returns>Whether the bundle's executable is the host; false for the script.</returns>
    [SupportedOSPlatform("macos")]
    internal static bool Write(string bundle, string infoPlist, byte[]? host, string script, string? icon)
        => Write(bundle, infoPlist, host, script, icon, cleanupStaleStaging: false);

    [SupportedOSPlatform("macos")]
    internal static bool Write(string bundle, string infoPlist, byte[]? host, string script, string? icon, bool cleanupStaleStaging)
        => WriteCore(bundle, infoPlist, host, script, icon, Sign, Directory.Move, cleanupStaleStaging, TrySwap);

    internal static bool WriteCore(
        string bundle,
        string infoPlist,
        byte[]? host,
        string script,
        string? icon,
        Func<string, bool> sign,
        Action<string, string> moveDirectory,
        bool cleanupStaleStaging,
        Func<string, string, bool>? trySwap = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundle);
        ArgumentNullException.ThrowIfNull(infoPlist);
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(sign);
        ArgumentNullException.ThrowIfNull(moveDirectory);

        var trimmedBundle = Path.TrimEndingDirectorySeparator(bundle);
        var parent = Path.GetDirectoryName(trimmedBundle)
            ?? throw new ArgumentException($"The bundle path '{bundle}' has no parent directory.", nameof(bundle));
        var bundleName = Path.GetFileName(trimmedBundle);
        Directory.CreateDirectory(parent);

        var staging = Path.Combine(parent, $"{StagingPrefix}-{Environment.ProcessId}-{Guid.NewGuid():N}");
        var removeStaging = true;
        try
        {
            var staged = Path.Combine(staging, bundleName);
            var contents = Path.Combine(staged, "Contents");
            var executable = Path.Combine(contents, "MacOS", Executable);
            Directory.CreateDirectory(Path.Combine(contents, "MacOS"));
            Directory.CreateDirectory(Path.Combine(contents, "Resources"));
            File.WriteAllText(Path.Combine(contents, "Info.plist"), infoPlist, new UTF8Encoding(false));
            if (icon is not null && File.Exists(icon)) File.Copy(icon, Path.Combine(contents, "Resources", "alta.icns"));
            var hosted = false;
            if (host is not null)
            {
                File.WriteAllBytes(executable, host);
                SetExecutable(executable);
                hosted = sign(staged);
            }
            if (!hosted)
            {
                // What a failed signature left: a script needs none, and a bundle that does not match its own does not open.
                if (Directory.Exists(Path.Combine(contents, "_CodeSignature"))) Directory.Delete(Path.Combine(contents, "_CodeSignature"), recursive: true);
                File.Delete(executable);
                File.WriteAllText(executable, script, new UTF8Encoding(false));
                SetExecutable(executable);
            }
            Directory.CreateDirectory(trimmedBundle);
            var current = Path.Combine(trimmedBundle, "Contents");
            if (!Directory.Exists(current)) moveDirectory(contents, current);
            else if (trySwap?.Invoke(contents, current) != true)
            {
                // A volume without atomic exchange needs two moves. Once the first succeeds the only
                // copy of the old bundle is in staging: keep it until installation or rollback succeeds.
                var previous = Path.Combine(staging, "previous");
                moveDirectory(current, previous);
                removeStaging = false;
                try { moveDirectory(contents, current); }
                catch
                {
                    try
                    {
                        moveDirectory(previous, current);
                        removeStaging = true;
                    }
                    catch (Exception rollbackException) when (rollbackException is IOException or UnauthorizedAccessException)
                    {
                        if (LogManager.IsInitialized)
                            LogManager.GetLogger("CodeAlta.Desktop").Warn($"The previous macOS bundle could not be restored from {previous}: {rollbackException.Message}");
                    }
                    throw;
                }
                removeStaging = true;
            }
            // A failed retry must not discard the only backup from an earlier interrupted swap.
            if (cleanupStaleStaging) CleanupStaleStagingDirectories(parent, staging);
            return hosted;
        }
        finally
        {
            if (removeStaging && Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* Removed by the next serialized write. */ }
            }
        }
    }

    // Keep Contents present for other launches, including a login shell about to exec the bundle.
    [SupportedOSPlatform("macos")]
    private static bool TrySwap(string staged, string current)
    {
        const uint renameSwap = 2; // RENAME_SWAP
        if (renamex_np(staged, current, renameSwap) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error is 45 or 102) return false; // ENOTSUP or EOPNOTSUPP
        throw new IOException($"Could not swap {staged} and {current} (errno {error}).");
    }

    private static void CleanupStaleStagingDirectories(string parent, string staging)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(parent, StagingPrefix + "*"))
            {
                if (directory == staging) continue;
                var name = Path.GetFileName(directory);
                // Old versions use the fixed name without taking our lock: only remove it if empty.
                var legacy = name == StagingPrefix;
                if (!legacy)
                {
                    if (!name.StartsWith(StagingPrefix + "-", StringComparison.Ordinal)) continue;
                    var suffix = name.AsSpan(StagingPrefix.Length + 1);
                    var dash = suffix.IndexOf('-');
                    if (dash <= 0 || suffix[..dash].ContainsAnyExceptInRange('0', '9') || !Guid.TryParseExact(suffix[(dash + 1)..], "N", out _)) continue;
                }
                try { Directory.Delete(directory, recursive: !legacy); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* Best-effort cleanup. */ }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* Best-effort enumeration. */ }
    }

    /// <summary>
    /// In the bundle started by the system: starts this executable again through the user's login shell
    /// (<c>exec</c>, so the process stays the one the system started, with its place in the Dock), as a
    /// terminal would, so that the application has the PATH of the user (git, node, the .NET runtime).
    /// Returns when this process is not that bundle, was started that way already, or the shell does not start.
    /// </summary>
    [SupportedOSPlatform("macos")]
    internal static void EnterLoginShell(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var executable = Environment.ProcessPath;
        if (!IsBundleExecutable(executable) || Environment.GetEnvironmentVariable(LoginVariable) is not null) return;
        // The Finder starts applications in the root folder, which is nobody's project.
        if (Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home && Directory.Exists(home)) Directory.SetCurrentDirectory(home);
        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (!IsLoginShell(shell) || !File.Exists(shell)) return;
        // Returns only when the shell did not start: the application runs with the environment it has. Nothing
        // is logged yet at this point of the start.
        execve(shell!, LoginShellArguments(shell!, executable!, args), EnvironmentWith(Environment.GetEnvironmentVariables(), LoginVariable, "1"));
    }

    /// <summary>The arguments of the login shell that becomes <paramref name="executable"/> again, ended by null.</summary>
    internal static string?[] LoginShellArguments(string shell, string executable, IReadOnlyList<string> args)
        => [shell, "-l", "-c", "exec \"$0\" \"$@\"", executable, .. args, null];

    /// <summary>The arguments of <see cref="Reexec"/>, ended by null.</summary>
    internal static string?[] ReexecArguments(string executable, IReadOnlyList<string> args)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentNullException.ThrowIfNull(args);
        return [executable, .. args, null];
    }

    /// <summary>
    /// Replaces the current process in place with the executable of <paramref name="bundle"/> after it was
    /// rewritten, keeping the same PID and Dock entry while restoring a valid on-disk binary and code signature.
    /// Returns only when <c>execve</c> fails.
    /// </summary>
    [SupportedOSPlatform("macos")]
    internal static void Reexec(string bundle, IReadOnlyList<string> args, bool iconChanged)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundle);
        ArgumentNullException.ThrowIfNull(args);
        var executable = Path.Combine(bundle, "Contents", "MacOS", Executable);
        execve(executable, ReexecArguments(executable, args),
            EnvironmentWith(Environment.GetEnvironmentVariables(), ReexecVariable, ReexecMarker(iconChanged)));
    }

    /// <summary>Copies <paramref name="environment"/> for <c>execve</c> with <paramref name="key"/> set to <paramref name="value"/>.</summary>
    internal static string?[] EnvironmentWith(IDictionary environment, string key, string value)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        var entries = new List<string?>(environment.Count + 2);
        foreach (DictionaryEntry variable in environment)
            if (variable.Key is string name && name != key) entries.Add(name + "=" + variable.Value);
        entries.Add(key + "=" + value);
        entries.Add(null);
        return [.. entries];
    }

    /// <summary>
    /// Reads and clears <see cref="ReexecVariable"/> from this process's environment.
    /// </summary>
    /// <param name="iconChanged">Whether the bundle rewrite that triggered the re-exec changed the bundle icon.</param>
    /// <returns>Whether this process was started by <see cref="Reexec"/>.</returns>
    internal static bool ConsumeReexec(out bool iconChanged)
    {
        var value = Environment.GetEnvironmentVariable(ReexecVariable);
        iconChanged = false;
        if (value is null) return false;
        Environment.SetEnvironmentVariable(ReexecVariable, null);
        iconChanged = value == ReexecMarker(iconChanged: true);
        return iconChanged || value == ReexecMarker(iconChanged: false);
    }

    /// <summary>Whether <paramref name="path"/> is the executable of a bundle written by <see cref="Write"/>.</summary>
    internal static bool IsBundleExecutable(string? path)
        => path is not null && path.EndsWith(".app/Contents/MacOS/" + Executable, StringComparison.Ordinal);

    /// <summary>The shells whose syntax <see cref="LoginShellArguments"/> is written in; any other starts nothing.</summary>
    internal static bool IsLoginShell(string? shell)
        => shell is not null && shell.StartsWith('/') && shell[(shell.LastIndexOf('/') + 1)..] is "zsh" or "bash" or "sh" or "dash" or "ksh";

    // Signs the bundle for this computer: the system then knows the process as the bundle, CodeAlta.
    private static bool Sign(string bundle)
    {
        var start = new ProcessStartInfo("/usr/bin/codesign", ["--force", "--sign", "-", bundle]);
        var run = ProcessRunner.Run(start, SignTimeout);
        if (run.Succeeded) return true;
        if (run.Status != ProcessRunStatus.TimedOut && LogManager.IsInitialized)
            LogManager.GetLogger("CodeAlta.Desktop").Warn($"The bundle could not be signed: {run.StartFailure ?? run.StandardError.Trim()}");
        return false;
    }

    private static void SetExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
                | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static string? RealPath(string path)
    {
        var resolved = realpath(path, 0);
        if (resolved == 0) return null;
        try { return Marshal.PtrToStringUTF8(resolved); }
        finally { free(resolved); }
    }

    private static string? ResolvePath(string path)
    {
        if (RealPath(path) is { } direct) return direct;
        // While another process swaps CodeAlta.app/Contents, Contents/MacOS/CodeAlta momentarily
        // does not exist even though the bundle folder (or its Applications parent) still does.
        var suffix = new Stack<string>();
        var current = Path.TrimEndingDirectorySeparator(path);
        while (Path.GetDirectoryName(current) is { Length: > 0 } parent && parent != current)
        {
            suffix.Push(Path.GetFileName(current));
            current = parent;
            if (RealPath(current) is { } resolvedParent)
            {
                var result = resolvedParent;
                while (suffix.Count > 0) result = Path.Combine(result, suffix.Pop());
                return result;
            }
        }
        return null;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(Microsoft.Win32.SafeHandles.SafeFileHandle file, int operation);

    [DllImport("libc", SetLastError = true)]
    private static extern int renamex_np([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int rename([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    [DllImport("libc", SetLastError = true)]
    private static extern nint realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint resolvedPath);

    [DllImport("libc")]
    private static extern void free(nint pointer);

    [DllImport("libc", SetLastError = true)]
    private static extern int proc_pidpath(int pid, [Out] byte[] buffer, uint bufferSize);

    // An array of strings takes LPStr only, which is UTF-8 outside Windows.
    [DllImport("libc", SetLastError = true)]
    private static extern int execve([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] argv,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] envp);
}
