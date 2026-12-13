using System.Diagnostics;
using System.Text;
using CodeAlta.Catalog.Network;
using CodeAlta.Core.Processes;

namespace CodeAlta.Plugins;

// These are the only errors that cross the Git boundary. Neither command lines, rewritten
// destinations, helper output nor exception text are suitable for diagnostics or storage.
internal enum ExternalPluginProblem
{
    None, GitUnavailable, Authentication, HostKey, Certificate, Redirect, Rewrite, Offline, GitFailure,
    Timeout, Limit, InvalidResponse, UnsupportedObjectFormat, MissingRef, RevisionUnavailable, NotCommit,
    TargetChanged, MissingPath, InvalidPackage, UnsafeDirective, UnsafePath, Storage, InvalidState,
}

internal sealed class ExternalPluginException(ExternalPluginProblem problem) : IOException(problem.ToString())
{
    internal ExternalPluginProblem Problem { get; } = problem;

    internal static ExternalPluginProblem Classify(Exception error) => error switch
    {
        ExternalPluginException known => known.Problem,
        TimeoutException => ExternalPluginProblem.Timeout,
        PathTooLongException => ExternalPluginProblem.UnsafePath,
        _ => ExternalPluginProblem.Storage,
    };
}

internal readonly record struct PluginGitOutput(int ExitCode, byte[] Bytes, ExternalPluginProblem Problem = ExternalPluginProblem.None)
{
    internal byte[] RequireSuccess() => ExitCode == 0 ? Bytes : throw new ExternalPluginException(Problem);
}

internal delegate Task<PluginGitOutput> PluginGitRunner(ProcessStartInfo start, TimeSpan timeout, int maxBytes,
    string? input, CancellationToken cancellationToken);

internal static class ExternalPluginGitRunner
{
    internal static ProcessStartInfo StartInfo(string repository, string empty, string remote, string[] arguments)
    {
        // Only the host's PATH and non-interactive credential context. In particular no cwd
        // lookup, PATH-relative entries, session variables, inherited Git config or trace.
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(static part => part.Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var executable = directories.Select(path => Path.Combine(path, name)).FirstOrDefault(File.Exists)
            ?? throw new ExternalPluginException(ExternalPluginProblem.GitUnavailable);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = repository,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        start.Environment.Clear();
        foreach (var key in (string[])["SystemRoot", "WINDIR", "COMSPEC", "TEMP", "TMP", "TMPDIR", "USER", "USERNAME",
                     "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "APPDATA", "ProgramFiles",
                     "ProgramData", "XDG_CONFIG_HOME", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS", "SSH_AUTH_SOCK",
                     .. NetworkProxy.Variables])
        {
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        }
        // NetworkProxy.Apply updates the host's proxy variables, including removal in None mode.
        start.Environment["PATH"] = string.Join(Path.PathSeparator, directories);
        start.Environment["LC_ALL"] = "C";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "https:ssh";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "Never";
        start.Environment["GIT_ASKPASS"] = "";
        start.Environment["SSH_ASKPASS_REQUIRE"] = "never";
        start.Environment["GIT_SSH_VARIANT"] = "ssh";
        start.Environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes -o StrictHostKeyChecking=yes -o ForwardAgent=no -o ClearAllForwardings=yes";
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_TEMPLATE_DIR"] = empty;
        start.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(repository)!;

        start.ArgumentList.Add("--git-dir=" + repository);
        start.ArgumentList.Add("--no-pager");
        foreach (var setting in (string[])["core.hooksPath=" + empty, "core.fsmonitor=false", "core.askPass=",
                     "credential.interactive=false", "submodule.recurse=false", "fetch.recurseSubmodules=false",
                     "maintenance.auto=false", "gc.auto=0", "fetch.fsckObjects=true", "transfer.fsckObjects=true",
                     "fetch.unpackLimit=1", "fetch.writeCommitGraph=false", "fetch.parallel=1", "pack.threads=1",
                     "http.followRedirects=false", "http.sslVerify=true", "http.proxySSLVerify=true"])
        {
            Configure(setting);
        }
        // A more specific URL section in user config otherwise wins over a general -c http.*.
        if (remote.StartsWith("https://", StringComparison.Ordinal))
        {
            Configure($"http.{remote}.followRedirects=false");
            Configure($"http.{remote}.sslVerify=true");
            Configure($"http.{remote}.proxySSLVerify=true");
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;

        void Configure(string setting)
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(setting);
        }
    }

    internal static async Task<PluginGitOutput> RunAsync(ProcessStartInfo start, TimeSpan timeout, int maxBytes,
        string? input, CancellationToken cancellationToken)
    {
        if (input is null) start.StandardInputEncoding = null;
        var result = await ProcessRunner.RunAsync(start, timeout, input, async (process, token) =>
        {
            var stdout = ReadAsync(process.StandardOutput.BaseStream, maxBytes, token);
            var stderr = ReadAsync(process.StandardError.BaseStream, 64 * 1024, token);
            // Do not wait on the other (possibly full) pipe after a limit fault. ProcessRunner
            // kills the process tree when the reader fails, including while writing batch input.
            var first = await Task.WhenAny(stdout, stderr).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            return (Output: await stdout.ConfigureAwait(false), Error: await stderr.ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);

        return result.Status switch
        {
            ProcessRunStatus.NotStarted => throw new ExternalPluginException(ExternalPluginProblem.GitUnavailable),
            ProcessRunStatus.TimedOut => throw new ExternalPluginException(ExternalPluginProblem.Timeout),
            _ => new(result.ExitCode, result.Output.Output, result.Succeeded ? ExternalPluginProblem.None : Failure(result.Output.Error)),
        };
    }

    internal static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > limit) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    internal static ExternalPluginProblem Failure(byte[] bytes)
    {
        var text = NetworkProxy.RedactCredentials(Encoding.UTF8.GetString(bytes)) ?? "";
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("host key")) return ExternalPluginProblem.HostKey;
        if (Has("certificate") || Has("SSL verification")) return ExternalPluginProblem.Certificate;
        if (Has("redirect") || Has("returned error: 30")) return ExternalPluginProblem.Redirect;
        if (Has("authentication") || Has("permission denied") || Has("could not read username") || Has("terminal prompts disabled")
            || Has("returned error: 401") || Has("returned error: 403")) return ExternalPluginProblem.Authentication;
        if (Has("resolve host") || Has("resolve hostname") || Has("connect to") || Has("timed out") || Has("network is unreachable"))
            return ExternalPluginProblem.Offline;
        if (Has("not our ref") || Has("unadvertised object") || Has("couldn't find remote ref")) return ExternalPluginProblem.RevisionUnavailable;
        return ExternalPluginProblem.GitFailure;
    }
}
