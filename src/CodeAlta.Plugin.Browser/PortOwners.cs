using System.Globalization;
using CodeAlta.Browser.Tools;
using CodeAlta.Core.Processes;

namespace CodeAlta.Plugin.Browser;

/// <summary>The program that listens on a port of this computer.</summary>
/// <param name="ProcessId">Its process.</param>
/// <param name="Command">Its command line, as the system shows it.</param>
/// <param name="WorkingDirectory">The folder it runs in, or null when the system does not say.</param>
internal sealed record PortOwner(int ProcessId, string Command, string? WorkingDirectory)
{
    /// <summary>
    /// The folder of the program inside the folder of a project, or null when it does not run there. Where the system
    /// does not tell the folder of another process (Windows), see <see cref="FolderIn(string, bool)"/>.
    /// </summary>
    /// <param name="project">The folder of the project, as <see cref="BrowserFiles.RealPath"/> gives it.</param>
    public string? FolderIn(string project) => FolderIn(project, byCommandLine: OperatingSystem.IsWindows());

    /// <summary>
    /// The folder of the program inside the folder of a project: the folder it runs in when the system tells it.
    /// Otherwise, with <paramref name="byCommandLine"/>, a program whose command line names a file or a folder of the
    /// project, as the script of a dev server (<c>node C:\app\node_modules\vite\bin\vite.js</c>) or a program built
    /// there (<c>C:\app\bin\Debug\App.exe</c>) do, counts as one of the project, with the folder of the project as its
    /// folder. A program started with paths relative to its folder only (<c>python manage.py runserver</c>) is then not
    /// found.
    /// </summary>
    internal string? FolderIn(string project, bool byCommandLine)
    {
        if (WorkingDirectory is { } directory)
        {
            var folder = Real(directory);
            return folder is not null && BrowserFiles.IsWithin(folder, project) ? folder : null;
        }

        if (!byCommandLine) return null;
        foreach (var path in SystemPortOwners.CommandLinePaths(Command))
        {
            if ((File.Exists(path) || Directory.Exists(path)) && Real(path) is { } real && BrowserFiles.IsWithin(real, project)) return project;
        }

        return null;
    }

    private static string? Real(string path)
    {
        try { return BrowserFiles.RealPath(path); }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>A port of this computer a program listens on, for the loopback.</summary>
/// <param name="Port">The port.</param>
/// <param name="Owner">The program.</param>
internal sealed record ListeningPort(int Port, PortOwner Owner);

/// <summary>Finds the program that listens on a port of the loopback.</summary>
internal interface IPortOwners
{
    /// <summary>
    /// The program that answers a page of the loopback at a host and a port, or null when none does, when several
    /// programs listen where the page could reach, or when the system does not say.
    /// </summary>
    /// <param name="host">The host of the page: <c>localhost</c> or an address of the loopback.</param>
    /// <param name="port">The port of the page.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    Task<PortOwner?> FindAsync(string host, int port, CancellationToken cancellationToken);

    /// <summary>The ports <c>localhost</c> reaches and the programs that listen on them, CodeAlta's own left out, in the order of the ports.</summary>
    Task<IReadOnlyList<ListeningPort>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The programs of this computer that listen on its ports (<see cref="PortListeners"/>), with what <c>ps</c> and
/// <c>lsof</c> tell of them on macOS and Linux, and the command line of the process on Windows, which does not tell
/// the folder of another process without reading its memory (see <see cref="PortOwner.FolderIn(string, bool)"/>).
/// </summary>
/// <remarks>Nothing is remembered: a port can change hands at any time, and the page of a port is checked as it is now.</remarks>
internal sealed class SystemPortOwners : IPortOwners
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <inheritdoc />
    public async Task<PortOwner?> FindAsync(string host, int port, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (port is <= 0 or > 65535) return null;
        var listeners = await PortListeners.ListAsync(port, cancellationToken).ConfigureAwait(false);
        if (PortListeners.OwnerOf(listeners, host, port, Environment.ProcessId) is not { } pid
            || PortListeners.HasUnidentifiedListener(listeners, System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(), host, port)) return null;
        return (await DescribeAsync([pid], cancellationToken).ConfigureAwait(false))[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ListeningPort>> ListAsync(CancellationToken cancellationToken)
    {
        var listeners = await PortListeners.ListAsync(null, cancellationToken).ConfigureAwait(false);
        // The start page links each server as http://localhost:port/.
        var endpoints = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        var ports = listeners.Select(static item => item.Port).Distinct().Order()
            .Where(port => !PortListeners.HasUnidentifiedListener(listeners, endpoints, "localhost", port))
            .Select(port => (Port: port, Pid: PortListeners.OwnerOf(listeners, "localhost", port, Environment.ProcessId))).Where(static item => item.Pid is not null).ToList();
        if (ports.Count == 0) return [];
        var owners = (await DescribeAsync([.. ports.Select(static item => item.Pid!.Value).Distinct()], cancellationToken).ConfigureAwait(false)).ToDictionary(static owner => owner.ProcessId);
        return [.. ports.Select(item => new ListeningPort(item.Port, owners[item.Pid!.Value]))];
    }

    /// <summary>
    /// The absolute paths a command line names: its words, as Windows splits them at spaces outside double quotes, and
    /// the value of a word such as <c>--root=C:\app</c>. A path of a network share is left out: it is never touched.
    /// </summary>
    internal static IReadOnlyList<string> CommandLinePaths(string command) => CommandLinePaths(command, OperatingSystem.IsWindows());

    /// <summary>The absolute paths a command line names, as on Windows (<c>C:\app</c>) or as on the other systems (<c>/app</c>).</summary>
    internal static IReadOnlyList<string> CommandLinePaths(string command, bool windows)
    {
        var paths = new List<string>();
        foreach (var word in CommandLineWords(command))
        {
            foreach (var path in word.IndexOf('=') is var equals and > 0 ? [word, word[(equals + 1)..]] : new[] { word })
            {
                var absolute = windows
                    ? path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
                    : path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal);
                if (absolute) paths.Add(path);
            }
        }

        return paths;
    }

    // The words of a command line, split at spaces outside double quotes, the quotes removed.
    internal static IEnumerable<string> CommandLineWords(string command)
    {
        var word = new System.Text.StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var character in command)
        {
            if (character == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(character) && !quoted)
            {
                if (any) yield return word.ToString();
                word.Clear();
                any = false;
            }
            else
            {
                word.Append(character);
                any = true;
            }
        }

        if (any) yield return word.ToString();
    }

    // The command line and the folder of processes, in the order of their ids.
    private static async Task<IReadOnlyList<PortOwner>> DescribeAsync(IReadOnlyList<int> pids, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var described = new List<PortOwner>(pids.Count);
            foreach (var id in pids) described.Add(new PortOwner(id, WindowsProcesses.CommandLine(id) ?? string.Empty, null));
            return described;
        }

        var ids = string.Join(',', pids.Select(static id => id.ToString(CultureInfo.InvariantCulture)));
        var folders = new Dictionary<int, string>();
        var cwd = await ProcessOutput.ReadAsync("lsof", ["-a", "-p", ids, "-d", "cwd", "-Fpn"], Timeout, cancellationToken).ConfigureAwait(false);
        var pid = 0;
        foreach (var raw in (cwd ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('p')) pid = int.TryParse(line.AsSpan(1), out var value) ? value : 0;
            else if (line.StartsWith('n') && pid > 0 && line.Length > 1) folders[pid] = line[1..];
        }

        var commands = new Dictionary<int, string>();
        var listed = await ProcessOutput.ReadAsync("ps", ["-o", "pid=,command=", "-p", ids], Timeout, cancellationToken).ConfigureAwait(false);
        foreach (var raw in (listed ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            var space = line.IndexOf(' ');
            if (space > 0 && int.TryParse(line.AsSpan(0, space), out var id)) commands[id] = line[(space + 1)..].Trim();
        }

        return [.. pids.Select(id => new PortOwner(id, commands.GetValueOrDefault(id, string.Empty), folders.GetValueOrDefault(id)))];
    }
}
