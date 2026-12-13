using System.Diagnostics;
using System.Text;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class ExternalPluginGitTests
{
    private const string Url = ExternalPluginRepository.Url;

    [TestMethod]
    public void OriginalSpellingAndAccessPathsCannotBeConfused()
    {
        foreach (var invalid in new[] { "C:/repo", @"\\host\repo", "/repo", "file:///repo", "http://host/r", "git://host/r",
            "ext::command", "--upload-pack=bad", "https://host/r?token=secret", "https://host/r#secret", "https://user@host/r",
            "ssh://user:secret@host/r", "https://host/\r\nr", "ssh://host/foo bar", "https://host/%2E%2E/r",
            "https://host/../r", "https://host\\r", "https://host:99999/r", "ssh://-p/r", "git@host:x;echo", "git@host:$(id)",
            "git@host:/bad//r", "git@host:-o", "ssh://git@host/dir|who", "https://host:0/r", "git@host:dir\u0000x" })
        {
            var error = Assert.ThrowsExactly<ArgumentException>(() => new PluginSourceSpec(invalid));
            Assert.IsFalse(error.Message.Contains(invalid, StringComparison.Ordinal));
        }
        using var temp = new TestTempDirectory();
        var git = new ExternalPluginGit(temp.Path, "account-a");
        string Key(string value) => git.RepositoryKey(new(value));
        Assert.AreEqual(Key("https://HOST:443/Owner/Repo"), Key("https://host/Owner/Repo"));
        Assert.AreEqual(Key("git@host:/Owner/Repo"), Key("ssh://git@host/Owner/Repo"));
        var keys = new[] { Key("https://host/Owner/Repo"), Key("https://host/owner/Repo"), Key("https://host:8443/Owner/Repo"),
            Key("git@host:Owner/Repo"), Key("ssh://git@host/Owner/Repo"), Key("ssh://git@host:22/Owner/Repo"),
            Key("ssh://user@host/Owner/Repo"), new ExternalPluginGit(temp.Path, "account-b").RepositoryKey(new("https://host/Owner/Repo")) };
        Assert.AreEqual(keys.Length, keys.Distinct().Count());
        Assert.ThrowsExactly<ExternalPluginException>(() => Key("other@host:Owner/Repo.git"));
        Assert.ThrowsExactly<ExternalPluginException>(() => Key("git@host:missingOwner"));
    }

    [TestMethod]
    public async Task RunnerConstrainsAllContactAndRejectsRewriteBeforeAdvertisement()
    {
        using var temp = new TestTempDirectory();
        var calls = new List<string>();
        var rewrite = true;
        var git = new ExternalPluginGit(PhysicalPath.Resolve(temp.Path), "account", Run);
        var error = await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => git.AcquireAsync(new(Url), default));
        Assert.AreEqual(ExternalPluginProblem.Rewrite, error.Problem);
        Assert.IsFalse(error.ToString().Contains("secret", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "init", "verify" }, calls);
        rewrite = false;
        error = await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => git.AcquireAsync(new(Url), default));
        Assert.AreEqual(ExternalPluginProblem.Redirect, error.Problem);
        Assert.AreEqual("refs", calls[^1]);
        Assert.AreEqual(ExternalPluginProblem.Authentication,
            ExternalPluginGitRunner.Failure("fatal: Authentication failed for https://user:secret@host/r"u8.ToArray()));
        Assert.AreEqual(ExternalPluginProblem.Certificate, ExternalPluginGitRunner.Failure("SSL certificate error"u8.ToArray()));
        Assert.AreEqual(ExternalPluginProblem.HostKey, ExternalPluginGitRunner.Failure("Host key verification failed"u8.ToArray()));
        Assert.AreEqual(ExternalPluginProblem.Offline, ExternalPluginGitRunner.Failure("Could not resolve host"u8.ToArray()));

        Task<PluginGitOutput> Run(ProcessStartInfo start, TimeSpan timeout, int maxBytes, string? input, CancellationToken token)
        {
            Assert.IsTrue(Path.IsPathFullyQualified(start.FileName));
            Assert.IsFalse(start.UseShellExecute);
            Assert.AreEqual("https:ssh", start.Environment["GIT_ALLOW_PROTOCOL"]);
            Assert.AreEqual("0", start.Environment["GIT_TERMINAL_PROMPT"]);
            Assert.AreEqual("", start.Environment["GIT_ASKPASS"]);
            Assert.AreEqual("Never", start.Environment["GCM_INTERACTIVE"]);
            StringAssert.Contains(start.Environment["GIT_SSH_COMMAND"]!, "BatchMode=yes");
            StringAssert.Contains(start.Environment["GIT_SSH_COMMAND"]!, "StrictHostKeyChecking=yes");
            foreach (var key in new[] { "GIT_WORK_TREE", "GIT_CONFIG_GLOBAL", "GIT_CONFIG_COUNT", "GIT_TRACE", "GIT_SSL_NO_VERIFY",
                         "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_SSH", "SSH_ASKPASS", "GIT_LITERAL_PATHSPECS", "CODEALTA_CONFIG_CONTENT" })
                Assert.IsFalse(start.Environment.ContainsKey(key), key);
            var args = start.ArgumentList;
            Assert.IsTrue(args.Contains("--git-dir=" + start.WorkingDirectory));
            foreach (var setting in new[] { "core.fsmonitor=false", "http.followRedirects=false", "http.sslVerify=true",
                         "submodule.recurse=false", "gc.auto=0", "fetch.fsckObjects=true", "credential.interactive=false" })
                Assert.IsTrue(args.Contains(setting), setting);
            Assert.IsTrue(args.Contains("core.hooksPath=" + start.Environment["GIT_TEMPLATE_DIR"]));
            Assert.IsTrue(maxBytes <= 4 * 1024 * 1024);
            Assert.AreEqual(TimeSpan.FromSeconds(30), timeout);
            if (args.Contains("init"))
            {
                calls.Add("init");
                return Task.FromResult(new PluginGitOutput(0, []));
            }
            if (args.Contains("--get-url"))
            {
                calls.Add("verify");
                return Task.FromResult(new PluginGitOutput(0, Encoding.UTF8.GetBytes((rewrite ? "https://secret@elsewhere" : Url) + "\n")));
            }
            calls.Add("refs");
            CollectionAssert.AreEqual(new[] { "ls-remote", "--symref", Url, "HEAD", "refs/heads/*", "refs/tags/*" }, args.TakeLast(6).ToArray());
            return Task.FromResult(new PluginGitOutput(128, [], ExternalPluginGitRunner.Failure("redirect: https://secret@elsewhere"u8.ToArray())));
        }
    }

    [TestMethod]
    public async Task ExactBytesInspectionLiteralPathsAndHistoricalPins()
    {
        using var repo = new ExternalPluginRepository();
        byte[] binary = [0, 255, 13, 10, 0, 128, 127];
        repo.Write("plugin.cs", "// ambiguous outer");
        repo.Write("shared.cs", "// not imported");
        repo.Write("plug/plugin.cs", "#:include lib/*.cs\n#:package Example@1.2.3\n// $Format:%H$");
        repo.Write("plug/lib/path.cs", "#:ref other.cs");
        repo.Write("plug/lib/other.cs", "// nested");
        repo.Write("plug/.gitattributes", "asset export-ignore\nplugin.cs export-subst\n");
        repo.Write("plug/asset", binary);
        repo.Write("other/plugin.cs", "// second");
        var first = repo.Commit();
        repo.Git("branch", "release/main");
        repo.Git("tag", "-a", "release/main", "-m", "annotated");
        var tagObject = repo.Git("rev-parse", "refs/tags/release/main");
        repo.Write("plug/asset", "next");
        var latest = repo.Commit();
        var candidates = await repo.Client.InspectAsync(new(Url), true, default);
        CollectionAssert.AreEquivalent(new[] { "plug", "other" }, candidates.Select(c => c.Path).ToArray());
        Assert.IsTrue(candidates.All(c => c.Target.Commit == latest && c.Target.DefaultBranch == "main"));
        var tag = await repo.Client.AcquireAsync(new(Url, "plug", tag: "release/main"), default);
        Assert.AreEqual(first, tag.Target.Commit);
        Assert.AreNotEqual(tagObject, tag.Target.Commit);
        var snapshot = tag.Snapshot;
        CollectionAssert.AreEqual(binary, snapshot.Content("asset").ToArray());
        StringAssert.Contains(Encoding.UTF8.GetString(snapshot.Content("plugin.cs").Span), "$Format:%H$");
        Assert.IsFalse(snapshot.Names.Contains("shared.cs"));
        Assert.HasCount(3, snapshot.Directives);
        var output = Path.Combine(repo.Profile, "staging", "package");
        snapshot.Materialize(output, default);
        CollectionAssert.AreEqual(binary, File.ReadAllBytes(Path.Combine(output, "asset")));
        Assert.AreEqual(snapshot.Digest, ExternalPluginSnapshot.ReadDisk(output, snapshot.Tree, default).Digest);
        await Fails(new(Url), ExternalPluginProblem.InvalidPackage);
        await Fails(new(Url, "Plug"), ExternalPluginProblem.MissingPath);
        await Fails(new(Url, "plug", commit: tagObject), ExternalPluginProblem.NotCommit);
        repo.RefuseDirect = true;
        var older = await repo.Client.AcquireAsync(new(Url, "plug", branch: "main", commit: first), default);
        Assert.AreEqual(first, older.Target.Commit);
        Assert.AreEqual(snapshot.Digest, older.Snapshot.Digest);
        Assert.AreEqual("refs/heads/main", repo.Fetches[^1]);
        await Fails(new(Url, "plug", branch: "main", commit: new string('a', 40)), ExternalPluginProblem.RevisionUnavailable);
        await Fails(new(Url, "plug", tag: "release/main", commit: latest), ExternalPluginProblem.RevisionUnavailable);
        repo.RefuseDirect = false;
        var mismatch = await repo.Client.AcquireAsync(new(Url, "plug", tag: "release/main", commit: latest), default);
        Assert.IsTrue(mismatch.Target.TagMismatch);
        Assert.AreEqual(latest, mismatch.Target.Commit);

        async Task Fails(PluginSourceSpec source, ExternalPluginProblem problem)
            => Assert.AreEqual(problem, (await Assert.ThrowsExactlyAsync<ExternalPluginException>(
                () => repo.Client.AcquireAsync(source, default))).Problem);
    }

    [TestMethod]
    public async Task RejectsGitlinksSymlinksAndChangedAdvertisedTarget()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("plugin.cs", "// root");
        var initial = repo.Commit();
        var blob = repo.Git("rev-parse", "HEAD:plugin.cs");
        var root = await repo.Client.InspectAsync(new(Url), false, default);
        Assert.AreEqual("Tools", root.Single().SuggestedId);
        foreach (var (mode, id) in new[] { ("160000", initial), ("120000", blob) })
        {
            repo.Git("update-index", "--add", "--cacheinfo", $"{mode},{id},unsafe");
            repo.Git("commit", "-m", "unsupported mode");
            var error = await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => repo.Client.AcquireAsync(new(Url), default));
            Assert.AreEqual(ExternalPluginProblem.InvalidPackage, error.Problem);
        }
        repo.BeforeFetch = () => repo.Git("update-ref", "refs/heads/main", initial);
        var stale = await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => repo.Client.AcquireAsync(new(Url), default));
        Assert.AreEqual(ExternalPluginProblem.TargetChanged, stale.Problem);
    }

    [TestMethod]
    public async Task BatchSizeIdentityAndTruncationAreCheckedBeforeMaterialization()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("plugin.cs", "// content");
        repo.Commit();
        var mode = 0;
        var git = new ExternalPluginGit(repo.Profile, "batch", async (start, timeout, limit, input, token) =>
        {
            if (start.ArgumentList.Contains("fetch"))
            {
                Assert.AreEqual(TimeSpan.FromSeconds(120), timeout);
                foreach (var flag in new[] { "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head", "--depth=64" })
                    Assert.IsTrue(start.ArgumentList.Contains(flag));
                StringAssert.StartsWith(start.ArgumentList[^1], "HEAD:refs/codealta/");
            }
            var output = await repo.RunAsync(start, timeout, limit, input, token);
            if (!start.ArgumentList.Contains("cat-file")) return output;
            Assert.IsTrue(start.ArgumentList.Contains("--batch"));
            Assert.IsTrue(PluginGitRefs.IsId(input!.TrimEnd('\n')));
            var bytes = mode switch
            {
                0 => output.Bytes[..^1],
                1 => Encoding.UTF8.GetBytes($"{input.Trim()} blob 33554433\n"),
                _ => Encoding.UTF8.GetBytes($"{new string('a', 40)} blob 1\na\n"),
            };
            return output with { Bytes = bytes };
        });
        for (; mode < 3; mode++)
        {
            var error = await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => git.AcquireAsync(new(Url), default));
            Assert.AreEqual(mode == 1 ? ExternalPluginProblem.Limit : ExternalPluginProblem.InvalidResponse, error.Problem);
        }
    }

    [TestMethod]
    public async Task OutputLimitsAndCancellationNeverBecomeSuccess()
    {
        var limit = await Assert.ThrowsExactlyAsync<ExternalPluginException>(() =>
            ExternalPluginGitRunner.ReadAsync(new MemoryStream(new byte[101]), 100, default));
        Assert.AreEqual(ExternalPluginProblem.Limit, limit.Problem);
        var id = new string('f', 40);
        var refs = string.Concat(Enumerable.Range(0, 20001).Select(i => $"{id}\trefs/tags/{i}\n"));
        Assert.AreEqual(ExternalPluginProblem.Limit, Assert.ThrowsExactly<ExternalPluginException>(
            () => PluginGitRefs.Parse(Encoding.UTF8.GetBytes(refs))).Problem);
        Assert.ThrowsExactly<ExternalPluginException>(() => PluginGitRefs.Parse(Encoding.UTF8.GetBytes($"{id}\tHEAD\n{id}\tHEAD\n")));
        using var repo = new ExternalPluginRepository();
        repo.Write("plugin.cs", "// root");
        repo.Commit();
        using var cancel = new CancellationTokenSource();
        repo.BeforeFetch = cancel.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(() => repo.Client.AcquireAsync(new(Url), cancel.Token));
        repo.BeforeFetch = null;
        Assert.IsNotNull(await repo.Client.AcquireAsync(new(Url), default));
    }
}
