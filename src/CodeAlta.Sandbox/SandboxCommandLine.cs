using System.Reflection;
using System.Text;

namespace CodeAlta.Sandbox;

/// <summary>
/// Writes the command line a sandbox starts a program with: on Windows the line of <c>CreateProcess</c>, which the
/// program splits by the rules of the C runtime; elsewhere a line for <c>/bin/sh -c</c>, which mxc runs it with.
/// </summary>
public static class SandboxCommandLine
{
    /// <summary>Writes a command line for this system.</summary>
    /// <param name="executable">The program.</param>
    /// <param name="arguments">Its arguments, given to it one by one as they are.</param>
    /// <returns>The command line.</returns>
    /// <exception cref="ArgumentException"><paramref name="executable"/> is empty.</exception>
    public static string Create(string executable, IEnumerable<string> arguments)
        => OperatingSystem.IsWindows() ? CreateForWindows(executable, arguments) : CreateForShell(executable, arguments);

    /// <summary>
    /// Writes the command line that starts the sandbox worker of the running CodeAlta application.
    /// </summary>
    /// <remarks>
    /// On macOS, the desktop bundle (<c>~/Applications/CodeAlta.app/Contents/MacOS/CodeAlta</c>) lives outside
    /// <see cref="AppContext.BaseDirectory"/> and resolves the application through <c>~/.alta/integration/app</c>,
    /// both of which a real sandbox denies. Starting the apphost beside the entry assembly inside
    /// <see cref="AppContext.BaseDirectory"/> keeps the worker inside <see cref="SandboxHost.ProgramFolders"/>.
    /// When the application runs through <c>dotnet</c>, the entry assembly is passed to it.
    /// </remarks>
    public static string ForCurrentProcess()
    {
        var processPath = Environment.ProcessPath;
        var entry = Assembly.GetEntryAssembly();
#pragma warning disable IL3000 // Only the dotnet host needs the location; it cannot host a single-file app.
        var location = IsDotnet(processPath) ? entry?.Location : null;
#pragma warning restore IL3000
        return ForWorker(processPath, AppContext.BaseDirectory, entry?.GetName().Name, location);
    }

    private static bool IsDotnet(string? path)
        => OperatingSystem.IsWindows()
            ? string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase)
            : Path.GetFileName(path) == "dotnet";

    internal static string ForWorker(string? processPath, string baseDirectory, string? entryAssemblyName, string? entryAssemblyLocation)
    {
        if (IsDotnet(processPath))
        {
            var assembly = File.Exists(entryAssemblyLocation) ? entryAssemblyLocation
                : string.IsNullOrEmpty(entryAssemblyName) ? null : Path.Combine(baseDirectory, entryAssemblyName + ".dll");
            if (!File.Exists(assembly)) throw new SandboxUnavailableException("The entry assembly of the sandbox worker could not be found.");
            return Create(processPath!, [assembly, Worker.SandboxWorker.Option]);
        }

        if (!string.IsNullOrEmpty(entryAssemblyName) &&
            (string.IsNullOrWhiteSpace(processPath) || !SandboxPolicyBuilder.IsInside(baseDirectory, processPath)))
        {
            var apphost = Path.Combine(baseDirectory, OperatingSystem.IsWindows() ? entryAssemblyName + ".exe" : entryAssemblyName);
            if (File.Exists(apphost)) processPath = apphost;
        }

        if (string.IsNullOrWhiteSpace(processPath))
            throw new SandboxUnavailableException("The executable path of the sandbox worker could not be determined.");
        return Create(processPath, [Worker.SandboxWorker.Option]);
    }

    /// <summary>Writes a command line for <c>CreateProcess</c>.</summary>
    public static string CreateForWindows(string executable, IEnumerable<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        // The program name ends at the next quote: it cannot hold one, and is always quoted.
        var line = new StringBuilder().Append('"').Append(executable).Append('"');
        foreach (var argument in arguments)
        {
            line.Append(' ');
            AppendWindowsArgument(line, argument);
        }

        return line.ToString();
    }

    /// <summary>Writes a command line for a POSIX shell: each part in single quotes.</summary>
    public static string CreateForShell(string executable, IEnumerable<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        return string.Join(' ', new[] { executable }.Concat(arguments).Select(static part => "'" + part.Replace("'", "'\\''", StringComparison.Ordinal) + "'"));
    }

    // The rules of CommandLineToArgvW: backslashes are literal unless they precede a quote, where they double.
    private static void AppendWindowsArgument(StringBuilder line, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            line.Append(argument);
            return;
        }

        line.Append('"');
        for (var index = 0; index < argument.Length; index++)
        {
            var backslashes = 0;
            while (index < argument.Length && argument[index] == '\\')
            {
                backslashes++;
                index++;
            }

            if (index == argument.Length)
            {
                line.Append('\\', backslashes * 2);
                break;
            }

            if (argument[index] == '"')
            {
                line.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                line.Append('\\', backslashes).Append(argument[index]);
            }
        }

        line.Append('"');
    }
}
