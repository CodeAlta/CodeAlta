using System.Diagnostics;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;
using CodeAlta.Core.Processes;

namespace CodeAlta.Plugins.Tests;

// Substitute a file transport only in the test process runner. Git cannot reach any
// network, even if a test accidentally forgets to substitute a URL.
internal sealed class ExternalPluginRepository : IDisposable
{
    internal const string Url = "https://plugins.invalid/Owner/Tools.git";
    private readonly TestTempDirectory _temp = new();
    private readonly string _remote;
    private readonly string _config;

    internal ExternalPluginRepository()
    {
        var root = PhysicalPath.Resolve(_temp.Path);
        _config = Path.Combine(root, "empty");
        File.WriteAllText(_config, "");
        _remote = Directory.CreateDirectory(Path.Combine(root, "repository")).FullName;
        Profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        Git("init", "--initial-branch=main");
        Git("config", "user.email", "test@example.invalid");
        Git("config", "user.name", "Test");
        Git("config", "core.autocrlf", "false");
        Client = new(Profile, "test", RunAsync);
    }

    internal string Profile { get; }
    internal ExternalPluginGit Client { get; }
    internal PluginRuntimeManagerOptions Options => new() { GlobalRoot = Profile };
    internal Dictionary<string, int> Advertisements { get; } = [];
    internal List<string> Fetches { get; } = [];
    internal bool RefuseDirect { get; set; }
    internal Action? BeforeFetch { get; set; }

    internal void ResetCounts()
    {
        Advertisements.Clear();
        Fetches.Clear();
    }

    internal void Write(string name, string text) => Write(name, System.Text.Encoding.UTF8.GetBytes(text));

    internal void Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_remote, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    internal string Commit()
    {
        Git("add", "-A");
        Git("commit", "-m", "snapshot");
        return Git("rev-parse", "HEAD");
    }

    internal string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git", args) { WorkingDirectory = _remote };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        Isolate(start);
        var result = ProcessRunner.Run(start, TestTime.Seconds(30));
        if (result.Status == ProcessRunStatus.NotStarted) Assert.Inconclusive("git is not installed.");
        Assert.IsTrue(result.Succeeded, result.StandardError);
        return result.StandardOutput.TrimEnd('\r', '\n');
    }

    private void Isolate(ProcessStartInfo start)
    {
        start.Environment["GIT_ALLOW_PROTOCOL"] = "file";
        start.Environment["GIT_CONFIG_GLOBAL"] = _config;
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
    }

    internal Task<PluginGitOutput> RunAsync(ProcessStartInfo start, TimeSpan timeout, int maxBytes, string? input, CancellationToken token)
    {
        var args = start.ArgumentList;
        Assert.AreEqual("https:ssh", start.Environment["GIT_ALLOW_PROTOCOL"]);
        Isolate(start);
        var url = args.IndexOf(Url);
        if (url >= 0 && !args.Contains("--get-url"))
        {
            if (args.Contains("fetch"))
            {
                BeforeFetch?.Invoke();
                var source = args[url + 1].Split(':')[0];
                Fetches.Add(source);
                if (RefuseDirect && PluginGitRefs.IsId(source))
                    return Task.FromResult(new PluginGitOutput(128, [], ExternalPluginProblem.RevisionUnavailable));
            }
            else
            {
                Assert.IsTrue(args.Contains("--symref"));
                Advertisements[start.WorkingDirectory] = Advertisements.GetValueOrDefault(start.WorkingDirectory) + 1;
            }
            args[url] = new Uri(_remote).AbsoluteUri;
        }
        return ExternalPluginGitRunner.RunAsync(start, timeout, maxBytes, input, token);
    }

    internal PluginSourceDeclaration Declaration(string id)
        => PluginInventory.Resolve(Options).Entries.Single(row => row.PackageId == id).Declaration!;

    internal void Configure(string text) => File.WriteAllText(Path.Combine(Profile, "config.toml"), text);

    internal async Task<ExternalPluginApproval> ApproveAsync(string id, ExternalPluginGit? client = null, ExternalPluginAcquisition? acquired = null)
    {
        client ??= Client;
        var declaration = Declaration(id);
        var spec = declaration.Spec!;
        var package = acquired ?? await client.AcquireAsync(spec, CancellationToken.None);
        var owner = PluginInstallation.Of(Profile, declaration);
        var generation = ExternalPluginApproval.NewGeneration();
        package.Snapshot.Materialize(Path.Combine(Profile, "external-plugins", "packages", generation, id), CancellationToken.None);
        var approval = new ExternalPluginApproval(owner, PluginApprovalSource.Of(client, spec), package.Target.Commit,
            spec.Commit is null ? package.Target.DefaultBranch : null, package.Snapshot.Tree, package.Snapshot.Digest, generation, DateTimeOffset.UtcNow);
        await new ExternalPluginApprovalStore(Profile).ReplaceAsync([new(owner, null, approval)], CancellationToken.None);
        return approval;
    }

    internal void ClearCache()
    {
        var path = Path.Combine(Profile, "cache");
        ClearReadOnly(path);
        Directory.Delete(path, recursive: true);
    }

    private static void ClearReadOnly(string folder)
    {
        // Git marks object packs and indices read-only on Windows.
        if (!OperatingSystem.IsWindows()) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            File.SetAttributes(file, FileAttributes.Normal);
    }

    public void Dispose()
    {
        ClearReadOnly(_temp.Path);
        _temp.Dispose();
    }
}
