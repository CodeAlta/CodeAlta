using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CodeAlta.Sandbox;

/// <summary>
/// A short, private (<c>0700</c>) temporary folder for one contained browser launch on backends that do not mount
/// a private <c>/tmp</c> (macOS Seatbelt). Keeping <c>TMPDIR</c> short ensures Chromium's
/// <c>ProcessSingleton</c> Unix socket fits within POSIX <c>sockaddr_un.sun_path</c> limits.
/// </summary>
public sealed partial class ContainedBrowserTemp : IAsyncDisposable
{
    // Linux sockaddr_un.sun_path is 108 bytes (107 + NUL); macOS is 104 bytes (103 + NUL).
    internal const int LinuxMaxSocketPathBytes = 107;
    internal const int MacOSMaxSocketPathBytes = 103;

    // Chromium creates "<TMPDIR>/org.chromium.Chromium.XXXXXX/SingletonSocket" (45 ASCII bytes).
    internal const string ChromiumSingletonSocketSuffix = "/org.chromium.Chromium.XXXXXX/SingletonSocket";

    private const UnixFileMode ModeOwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static string TempRoot => OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp";
    private const int ErrorExists = 17;       // EEXIST on macOS and Linux
    private const int MaxAttempts = 16;

    private int _disposed;

    private ContainedBrowserTemp(string directoryPath) => DirectoryPath = directoryPath;

    /// <summary>Gets the canonical path of the created temporary directory.</summary>
    public string DirectoryPath { get; }

    /// <summary>Creates a fresh <c>0700</c> temporary folder under <c>/private/tmp</c> (or <paramref name="baseDirectory"/> in tests).</summary>
    /// <param name="baseDirectory">Optional parent directory override for tests; null uses the resolved <c>/tmp</c>.</param>
    /// <returns>The created directory handle; dispose it after the container exits.</returns>
    /// <exception cref="SandboxUnavailableException">A private short temporary folder could not be created.</exception>
    public static ContainedBrowserTemp Create(string? baseDirectory = null)
    {
        var root = baseDirectory is not null
            ? SandboxPolicyBuilder.RealPath(baseDirectory) ?? Path.GetFullPath(baseDirectory)
            : TempRoot;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var candidate = Path.Combine(root, "ca-" + RandomNumberGenerator.GetHexString(12, lowercase: true));
            if (baseDirectory is null && Encoding.UTF8.GetByteCount(candidate) + ChromiumSingletonSocketSuffix.Length > MacOSMaxSocketPathBytes)
            {
                throw new SandboxUnavailableException($"The temporary path '{candidate}' is too long for a browser singleton socket.");
            }

            if (OperatingSystem.IsWindows())
            {
                if (Directory.Exists(candidate) || File.Exists(candidate)) continue;
                Directory.CreateDirectory(candidate);
                return new ContainedBrowserTemp(candidate);
            }

            if (Mkdir(candidate, (uint)ModeOwnerOnly) == 0)
            {
                try
                {
                    // A restrictive umask may even remove owner permissions.
                    File.SetUnixFileMode(candidate, ModeOwnerOnly);
                    return new ContainedBrowserTemp(candidate);
                }
                catch
                {
                    Directory.Delete(candidate);
                    throw;
                }
            }

            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorExists) continue;
            throw new SandboxUnavailableException($"Cannot create a private temporary folder for the contained browser in '{root}' (errno {error}).");
        }

        throw new SandboxUnavailableException($"Cannot allocate a unique temporary folder for the contained browser in '{root}'.");
    }

    internal static bool IsPrivateDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path) || SandboxPolicyBuilder.RealPath(path) != path)
            return false;
        var name = Path.GetFileName(path);
        if (name.Length != 15 || !name.StartsWith("ca-", StringComparison.Ordinal) ||
            name.AsSpan(3).ContainsAnyExcept("0123456789abcdef")) return false;
        // Windows only simulates the Seatbelt policy in tests.
        return OperatingSystem.IsWindows() || (Path.GetDirectoryName(path) == TempRoot && File.GetUnixFileMode(path) == ModeOwnerOnly);
    }

    /// <summary>Deletes the temporary folder, retrying briefly while exiting browser helpers release files.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        for (var attempt = 0; attempt < 20 && Directory.Exists(DirectoryPath); attempt++)
        {
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "mkdir", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Mkdir(string path, uint mode);
}
