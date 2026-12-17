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
        var entry = Assembly.GetEntryAssembly();
#pragma warning disable IL3000 // Read only when the process runs under the dotnet host, which is never a single-file app.
        var entryLocation = entry?.Location;
#pragma warning restore IL3000
        return ForWorker(
            Environment.ProcessPath,
            AppContext.BaseDirectory,
            entry?.GetName().Name,
            entryLocation,
            OperatingSystem.IsWindows(),
            File.Exists);
    }

    internal static string ForWorker(
        string? processPath,
        string baseDirectory,
        string? entryAssemblyName,
        string? entryAssemblyLocation,
        bool isWindows,
        Func<string, bool> fileExists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentNullException.ThrowIfNull(fileExists);
        var trimmedBase = TrimEndingSeparator(baseDirectory, isWindows);
        var trimmedProcess = string.IsNullOrWhiteSpace(processPath) ? null : TrimEndingSeparator(processPath, isWindows);

        if (trimmedProcess is not null && IsDotnetExecutable(trimmedProcess, isWindows))
        {
            var assembly = !string.IsNullOrWhiteSpace(entryAssemblyLocation) && fileExists(entryAssemblyLocation)
                ? entryAssemblyLocation
                : !string.IsNullOrWhiteSpace(entryAssemblyName)
                  && CombinePath(trimmedBase, entryAssemblyName + ".dll", isWindows) is var candidateDll
                  && fileExists(candidateDll)
                    ? candidateDll
                    : null;
            if (assembly is not null)
                return Format(trimmedProcess, [assembly, Worker.SandboxWorker.Option], isWindows);
        }

        if (trimmedProcess is null || !IsInsideDirectory(trimmedBase, trimmedProcess, isWindows))
        {
            if (!string.IsNullOrWhiteSpace(entryAssemblyName))
            {
                var apphost = CombinePath(trimmedBase, isWindows ? entryAssemblyName + ".exe" : entryAssemblyName, isWindows);
                if (fileExists(apphost))
                    return Format(apphost, [Worker.SandboxWorker.Option], isWindows);
            }
        }

        if (trimmedProcess is not null)
            return Format(trimmedProcess, [Worker.SandboxWorker.Option], isWindows);

        throw new InvalidOperationException("The executable path of the sandbox worker could not be determined.");
    }

    private static string Format(string executable, IEnumerable<string> arguments, bool isWindows)
        => isWindows ? CreateForWindows(executable, arguments) : CreateForShell(executable, arguments);

    private static string TrimEndingSeparator(string path, bool isWindows)
    {
        var trimmed = path;
        while (trimmed.Length > 1 && (trimmed[^1] == '/' || (isWindows && trimmed[^1] == '\\')))
        {
            if (isWindows && trimmed.Length == 3 && trimmed[1] == ':') break;
            trimmed = trimmed[..^1];
        }

        return trimmed;
    }

    private static string CombinePath(string directory, string fileName, bool isWindows)
    {
        var separator = isWindows ? '\\' : '/';
        return directory.EndsWith(separator) || (isWindows && directory.EndsWith('/'))
            ? directory + fileName
            : directory + separator + fileName;
    }

    private static bool IsDotnetExecutable(string path, bool isWindows)
    {
        var lastSeparator = isWindows ? path.LastIndexOfAny(['\\', '/']) : path.LastIndexOf('/');
        var fileName = lastSeparator >= 0 ? path[(lastSeparator + 1)..] : path;
        return isWindows
            ? fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) || fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            : fileName.Equals("dotnet", StringComparison.Ordinal);
    }

    private static bool IsInsideDirectory(string directory, string path, bool isWindows)
    {
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedDir = isWindows ? directory.Replace('/', '\\') : directory;
        var normalizedPath = isWindows ? path.Replace('/', '\\') : path;
        var separator = isWindows ? '\\' : '/';
        if (!normalizedPath.StartsWith(normalizedDir, comparison)) return false;
        if (normalizedPath.Length == normalizedDir.Length) return true;
        return normalizedDir.EndsWith(separator) || normalizedPath[normalizedDir.Length] == separator;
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
