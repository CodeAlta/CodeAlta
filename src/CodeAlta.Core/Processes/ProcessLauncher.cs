using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodeAlta.Core.Processes;

/// <summary>
/// Starts what this process neither waits for nor reads: a page or a document the system opens, a program the user
/// goes on with (an editor, a browser, the file manager). A command whose result is waited for is run by
/// <see cref="ProcessRunner"/>, and a process that is kept by <see cref="ChildProcess"/>.
/// </summary>
public static class ProcessLauncher
{
    /// <summary>Opens a web address or a document with what the system registered for it.</summary>
    /// <param name="address">The address, or the full path of the document. The caller knows it to be one: the system starts whatever it names.</param>
    /// <returns>False when the system could not open it: a host without a desktop, or nothing registered for it.</returns>
    /// <exception cref="ArgumentException"><paramref name="address"/> is null or blank.</exception>
    public static bool TryOpen(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        return TryStart(new ProcessStartInfo { FileName = address, UseShellExecute = true });
    }

    /// <summary>Starts a program that goes on by itself.</summary>
    /// <param name="startInfo">The program, its arguments, folder and environment; none of its streams is redirected. It inherits no handle of this process but its standard ones, unless it lists some.</param>
    /// <returns>False when the program is missing or cannot be run.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> is null.</exception>
    public static bool TryStart(ProcessStartInfo startInfo)
    {
        try
        {
            Start(startInfo);
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Starts a program that goes on by itself.</summary>
    /// <param name="startInfo">The program, its arguments, folder and environment; none of its streams is redirected. It inherits no handle of this process but its standard ones, unless it lists some.</param>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> is null.</exception>
    /// <exception cref="Win32Exception">The program is missing or cannot be run.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program, or redirects a stream.</exception>
    public static void Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (startInfo.UseShellExecute)
        {
            // The shell may hand the document to a program that already runs, and then starts none: Process.StartAndForget
            // refuses it for that reason. What it started, if anything, is released at once.
            using var started = Process.Start(startInfo);
            return;
        }

        startInfo.InheritedHandles ??= Array.Empty<SafeHandle>();
        Process.StartAndForget(startInfo);
    }
}
