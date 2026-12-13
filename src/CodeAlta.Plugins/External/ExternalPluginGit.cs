using System.Security.Cryptography;
using System.Text;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins;

// One instance per profile and host credential context. The context is a stable host-owned
// identity, never a secret, project setting, remote alias or credential supplied by a caller.
internal sealed class ExternalPluginGit(string globalRoot, string authContext, PluginGitRunner? runner = null)
{
    private readonly FilePathLocks _locks = new();
    private readonly SemaphoreSlim _slots = new(2);

    internal string GlobalRoot { get; } = Path.GetFullPath(globalRoot);

    internal string RepositoryKey(PluginSourceSpec source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authContext);
        // Catalog's canonical original-spelling grammar is injective over transport, user,
        // host, port and path (including scp relative vs ssh:// absolute). NUL is excluded.
        var remote = source.Git;
        if (!remote.StartsWith("https://", StringComparison.Ordinal) && !remote.StartsWith("ssh://", StringComparison.Ordinal)
            && !(remote.StartsWith("git@", StringComparison.Ordinal) && remote.Contains('/')))
            throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        return Convert.ToHexStringLower(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(
            $"codealta-git-v1\0{remote}\0{Environment.UserName}\0{authContext}")));
    }

    // Contact is authorized by the host before entering this method. No lock escapes into review.
    internal Task<ExternalPluginAcquisition> AcquireAsync(PluginSourceSpec spec, CancellationToken token)
        => WithRepositoryAsync(spec, async repository =>
        {
            var target = spec is { Branch: null, Tag: null, Commit: not null }
                ? new PluginGitTarget(spec.Commit, null)
                : (await repository.AdvertiseAsync().ConfigureAwait(false)).Install(spec);
            var tree = await repository.FetchAsync(target, spec.Commit is not null).ConfigureAwait(false);
            return new ExternalPluginAcquisition(target, await repository.SnapshotAsync(tree, spec.Path).ConfigureAwait(false));
        }, token);

    internal Task<IReadOnlyList<ExternalPluginCandidate>> InspectAsync(PluginSourceSpec spec, bool discover, CancellationToken token)
        => WithRepositoryAsync(spec, async repository =>
        {
            var target = (await repository.AdvertiseAsync().ConfigureAwait(false)).Install(spec);
            var tree = await repository.FetchAsync(target, spec.Commit is not null).ConfigureAwait(false);
            return await repository.InspectAsync(tree, spec, target, discover).ConfigureAwait(false);
        }, token);

    internal async Task<T> WithRepositoryAsync<T>(PluginSourceSpec spec, Func<PluginGitRepository, Task<T>> action, CancellationToken token)
    {
        var key = RepositoryKey(spec);
        var parent = Path.Combine(GlobalRoot, "cache", "plugins", "git");
        var path = Path.Combine(parent, key + ".git");
        using var local = await _locks.AcquireAsync(path, token).ConfigureAwait(false);
        await _slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ExternalPluginPaths.CreateDirectory(parent);
            ExternalPluginPaths.Check(path + ".lock");
            await using var held = await LockFile.AcquireAsync(path + ".lock", TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromMinutes(5));
            var repository = new PluginGitRepository(spec, path, runner ?? ExternalPluginGitRunner.RunAsync, budget.Token);
            await repository.InitializeAsync().ConfigureAwait(false);
            return await action(repository).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ExternalPluginException(ExternalPluginProblem.Timeout);
        }
        catch (ExternalPluginException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            throw new ExternalPluginException(ExternalPluginException.Classify(ex));
        }
        finally { _slots.Release(); }
    }
}

internal sealed record ExternalPluginAcquisition(PluginGitTarget Target, ExternalPluginSnapshot Snapshot);
internal sealed record ExternalPluginCandidate(PluginGitTarget Target, string Path, string SuggestedId, string Tree, string Digest);
internal enum PluginHistory { Unknown, FastForward, NonFastForward }

// A short-lived view under the repository lock. Only the two contact operations accept
// a remote; tree/blob reads take verified object IDs, never paths, revision syntax or URLs.
internal sealed partial class PluginGitRepository(PluginSourceSpec source, string path, PluginGitRunner run, CancellationToken token)
{
    private readonly string _remote = source.Git;
    private const int MiB = 1024 * 1024;
    private readonly string _empty = path + ".empty";
    private int _commands;
    private int _bytes;

    internal async Task InitializeAsync()
    {
        ExternalPluginPaths.CreateDirectory(_empty);
        if (Directory.EnumerateFileSystemEntries(_empty).Any()) throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        ExternalPluginPaths.CreateDirectory(path);
        CheckCache();
        if (!File.Exists(Path.Combine(path, "HEAD")))
        {
            (await CommandAsync(["init", "--bare", "--quiet", "--object-format=sha1", "--template=" + _empty]).ConfigureAwait(false)).RequireSuccess();
        }
    }

    private void CheckCache()
    {
        long size = 0;
        var count = 0;
        var root = new DirectoryInfo(path);
        if (File.Exists(Path.Combine(path, "objects", "info", "alternates"))
            || File.Exists(Path.Combine(path, "objects", "info", "http-alternates"))
            || File.Exists(Path.Combine(path, "info", "grafts"))) throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        Scan(root, 0);

        void Scan(DirectoryInfo directory, int depth)
        {
            if (depth > 12) throw new ExternalPluginException(ExternalPluginProblem.Limit);
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                ExternalPluginPaths.RequirePlain(item.Attributes);
                if (item is FileInfo file) size += file.Length;
                if (++count > 16000 || size > 512L * MiB) throw new ExternalPluginException(ExternalPluginProblem.Limit);
                if (item is DirectoryInfo child) Scan(child, depth + 1);
            }
        }
    }

    private async Task<PluginGitOutput> CommandAsync(string[] args, int maxBytes = 8192, string? input = null)
    {
        token.ThrowIfCancellationRequested();
        if (++_commands > 512 || _bytes >= 128 * MiB) throw new ExternalPluginException(ExternalPluginProblem.Limit);
        var start = ExternalPluginGitRunner.StartInfo(path, _empty, _remote, args);
        PluginGitOutput result;
        if (args[0] == "fetch")
        {
            CheckCache();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var fetch = run(start, TimeSpan.FromSeconds(120), maxBytes, input, stop.Token);
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
                while (!fetch.IsCompleted)
                {
                    if (await Task.WhenAny(fetch, timer.WaitForNextTickAsync(token).AsTask()).ConfigureAwait(false) == fetch) break;
                    token.ThrowIfCancellationRequested();
                    CheckCache();
                }
                result = await fetch.ConfigureAwait(false);
                CheckCache();
            }
            catch
            {
                stop.Cancel();
                await ((Task)fetch).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
        }
        else result = await run(start, TimeSpan.FromSeconds(30), maxBytes, input, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.Bytes.Length > maxBytes || (_bytes += result.Bytes.Length) > 128 * MiB)
            throw new ExternalPluginException(ExternalPluginProblem.Limit);
        return result;
    }

    private async Task VerifyUrlAsync()
    {
        var actual = (await CommandAsync(["ls-remote", "--get-url", _remote]).ConfigureAwait(false)).RequireSuccess();
        if (!actual.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(_remote + "\n")))
            throw new ExternalPluginException(ExternalPluginProblem.Rewrite);
    }

    internal async Task<PluginGitRefs> AdvertiseAsync()
    {
        await VerifyUrlAsync().ConfigureAwait(false);
        var response = await CommandAsync(["ls-remote", "--symref", _remote, "HEAD", "refs/heads/*", "refs/tags/*"], 4 * MiB).ConfigureAwait(false);
        return PluginGitRefs.Parse(response.RequireSuccess());
    }

    internal async Task<string> FetchAsync(PluginGitTarget target, bool pin)
    {
        RequireId(target.Commit);
        var destination = "refs/codealta/" + Guid.NewGuid().ToString("N");
        var fetched = await FetchRefAsync(pin ? target.Commit : target.Ref!).ConfigureAwait(false);
        var fallback = false;
        if (pin && target.Ref is not null && fetched.ExitCode != 0
            && fetched.Problem is ExternalPluginProblem.RevisionUnavailable or ExternalPluginProblem.GitFailure)
        {
            fallback = true;
            fetched = await FetchRefAsync(target.Ref).ConfigureAwait(false);
        }
        if (fetched.ExitCode != 0)
            throw new ExternalPluginException(fetched.Problem == ExternalPluginProblem.GitFailure
                ? ExternalPluginProblem.RevisionUnavailable : fetched.Problem);

        try
        {
            // A historical pin may have arrived as an ancestor. Never substitute the channel tip,
            // or let a tag object masquerade as an explicitly pinned commit.
            var commit = fallback ? target.Commit : destination;
            var peeled = await CommandAsync(["rev-parse", "--verify", commit + "^{commit}"]).ConfigureAwait(false);
            if (peeled.ExitCode != 0) throw new ExternalPluginException(fallback ? ExternalPluginProblem.RevisionUnavailable : ExternalPluginProblem.NotCommit);
            if (Id(peeled.Bytes) != target.Commit)
                throw new ExternalPluginException(pin ? ExternalPluginProblem.NotCommit : ExternalPluginProblem.TargetChanged);
            if (fallback && (await CommandAsync(["merge-base", "--is-ancestor", target.Commit, destination]).ConfigureAwait(false)).ExitCode != 0)
                throw new ExternalPluginException(ExternalPluginProblem.RevisionUnavailable);
            return Id((await CommandAsync(["rev-parse", "--verify", target.Commit + "^{tree}"]).ConfigureAwait(false)).RequireSuccess());
        }
        finally
        {
            if (!token.IsCancellationRequested)
                (await CommandAsync(["update-ref", "-d", destination]).ConfigureAwait(false)).RequireSuccess();
        }

        async Task<PluginGitOutput> FetchRefAsync(string source)
        {
            await VerifyUrlAsync().ConfigureAwait(false);
            return await CommandAsync(["fetch", "--quiet", "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance",
                "--no-write-fetch-head", "--depth=64", _remote, source + ":" + destination]).ConfigureAwait(false);
        }
    }

    internal async Task<PluginHistory> HistoryAsync(string installed, string candidate)
    {
        RequireId(installed);
        RequireId(candidate);
        var forward = await CommandAsync(["merge-base", "--is-ancestor", installed, candidate]).ConfigureAwait(false);
        if (forward.ExitCode == 0) return PluginHistory.FastForward;
        if (forward.ExitCode != 1) return PluginHistory.Unknown;
        if (!File.Exists(Path.Combine(path, "shallow"))) return PluginHistory.NonFastForward;
        var reverse = await CommandAsync(["merge-base", "--is-ancestor", candidate, installed]).ConfigureAwait(false);
        return reverse.ExitCode == 0 ? PluginHistory.NonFastForward : PluginHistory.Unknown;
    }

    private static void RequireId(string id)
    {
        if (!PluginGitRefs.IsId(id)) throw new ExternalPluginException(ExternalPluginProblem.InvalidResponse);
    }

    private static string Id(byte[] bytes)
    {
        var id = PluginGitRefs.Decode(bytes).TrimEnd('\n');
        RequireId(id);
        return id;
    }
}
