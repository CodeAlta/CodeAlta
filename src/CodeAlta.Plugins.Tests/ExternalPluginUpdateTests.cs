using System.Text;
using CodeAlta.Catalog;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class ExternalPluginUpdateTests
{
    private const string Url = ExternalPluginRepository.Url;

    [TestMethod]
    public async Task DisabledAndVisibleRowsShareOneAdvertisementAndOneFetchPerRevisionAndAuth()
    {
        using var repo = new ExternalPluginRepository();
        foreach (var id in new[] { "alpha", "beta", "gamma", "delta", "gone", "broken" })
            repo.Write(id + "/plugin.cs", "// original");
        repo.Write("alpha/deleted", "file");
        var first = repo.Commit();
        repo.Git("branch", "feature/next");
        repo.Git("tag", "-a", "feature/next", "-m", "same name");
        repo.Configure(Entry("alpha", $"branch = \"feature/next\"\ncommit = \"{first}\"\n[plugins.alpha]\nenabled = false\n")
            + Entry("beta") + Entry("gamma") + Entry("delta", "tag = \"feature/next\"\n") + Entry("gone") + Entry("broken"));
        var secondContext = new ExternalPluginGit(repo.Profile, "second", repo.RunAsync);
        var checker = new ExternalPluginUpdateChecker(repo.Options, declaration => declaration.PackageId == "gamma" ? secondContext : repo.Client);
        var alpha = await repo.ApproveAsync("alpha");
        await repo.ApproveAsync("beta");
        await repo.ApproveAsync("gamma", secondContext);
        await repo.ApproveAsync("delta");
        await repo.ApproveAsync("gone");
        await repo.ApproveAsync("broken");
        repo.Write("alpha/plugin.cs", "// changed");
        repo.Write("alpha/added", [0, 1, 255]);
        repo.Git("rm", "alpha/deleted", "gone/plugin.cs");
        repo.Write("gamma/plugin.cs", "// changed");
        repo.Write("broken/plugin.cs", "#:include ../alpha/plugin.cs");
        var next = repo.Commit();
        repo.Git("branch", "-f", "feature/next", next);
        repo.ResetCounts();
        var rows = (await checker.CheckAsync(null, default)).ToDictionary(row => row.Entry.PackageId);
        Assert.HasCount(2, repo.Advertisements);
        Assert.IsTrue(repo.Advertisements.Values.All(count => count == 1));
        Assert.HasCount(2, repo.Fetches);
        Assert.AreEqual(PluginUpdateStatus.Available, rows["alpha"].Result!.Status);
        Assert.AreEqual(PluginHistory.FastForward, rows["alpha"].Result!.History);
        Assert.AreEqual(next, rows["alpha"].Result!.Target);
        Assert.IsTrue(rows["alpha"].BulkEligible);
        Assert.IsTrue(rows["alpha"].Result!.Delta is { Added: 1, Removed: 1, Changed: 1 });
        Assert.AreEqual(PluginUpdateStatus.UnchangedPath, rows["beta"].Result!.Status);
        Assert.IsFalse(rows["beta"].BulkEligible);
        Assert.AreEqual(PluginUpdateStatus.Available, rows["gamma"].Result!.Status);
        Assert.AreEqual(PluginUpdateStatus.Current, rows["delta"].Result!.Status);
        Assert.AreEqual(PluginUpdateStatus.MissingPath, rows["gone"].Result!.Status);
        Assert.AreEqual(PluginUpdateStatus.InvalidPackage, rows["broken"].Result!.Status);
        Assert.AreEqual(ExternalPluginProblem.UnsafeDirective, rows["broken"].Result!.Error);
        repo.ResetCounts();
        var cached = checker.ReadCached(row => row.PackageId == "alpha").Single();
        Assert.AreEqual(next, cached.Result!.Target);
        Assert.IsNotNull(cached.CheckedAt);
        Assert.IsEmpty(repo.Advertisements);
        Assert.IsEmpty(repo.Fetches);
        Assert.AreEqual(alpha, new ExternalPluginApprovalStore(repo.Profile).Read()[alpha.Owner]);
        Assert.AreEqual(first, repo.Declaration("alpha").Spec!.Commit);
        repo.ClearCache();
        Assert.IsNull(checker.ReadCached(row => row.PackageId == "alpha").Single().Result);
        Assert.AreEqual(alpha, new ExternalPluginApprovalStore(repo.Profile).Read()[alpha.Owner]);
        var withoutHistory = (await checker.CheckAsync(row => row.PackageId == "alpha", default)).Single();
        Assert.AreEqual(PluginHistory.FastForward, withoutHistory.Result!.History);
        Assert.HasCount(1, repo.Advertisements);
        Assert.HasCount(1, repo.Fetches);
    }

    [TestMethod]
    public async Task StableTagSuggestionsUsePeeledTargetsAndWarningsSurviveIdenticalTrees()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("tools/plugin.cs", "// tools");
        repo.Write("head/plugin.cs", "// head");
        var installed = repo.Commit();
        repo.Git("tag", "-a", "plugins/tools/v1.2.3", "-m", "start");
        repo.Configure(Entry("tools", $"tag = \"plugins/tools/v1.2.3\"\ncommit = \"{installed}\"\n") + Entry("head"));
        await repo.ApproveAsync("tools");
        await repo.ApproveAsync("head");
        var checker = new ExternalPluginUpdateChecker(repo.Options, _ => repo.Client);
        repo.Write("outside", "irrelevant");
        var other = repo.Commit();
        repo.Git("branch", "new/default", other);
        repo.Git("symbolic-ref", "HEAD", "refs/heads/new/default");
        repo.Git("tag", "plugins/tools/v1.9.9", other);
        repo.Write("tools/plugin.cs", "// new");
        var next = repo.Commit();
        repo.Git("tag", "-a", "plugins/tools/v1.10.0", "-m", "upgrade");
        foreach (var noise in new[] { "plugins/tools/3.0.0", "plugins/tools/v3.0.0-rc", "plugins/tools/v3.0.0+build",
                     "plugins/tools/v03.0.0", "plugins/other/v4.0.0", "v5.0.0", "plugins/tools/v99.0" })
            repo.Git("tag", noise, other);
        var rows = (await checker.CheckAsync(null, default)).ToDictionary(row => row.Entry.PackageId);
        var tag = rows["tools"].Result!;
        Assert.AreEqual(next, tag.Target);
        Assert.AreEqual("plugins/tools/v1.10.0", tag.Tag);
        Assert.AreEqual(PluginUpdateStatus.Available, tag.Status);
        Assert.IsTrue(tag.BulkEligible);
        var head = rows["head"].Result!;
        Assert.AreEqual("new/default", head.DefaultBranch);
        Assert.AreEqual(PluginUpdateWarning.DefaultChanged, head.Warning);
        Assert.AreEqual(PluginUpdateStatus.UnchangedPath, head.Status);
        Assert.IsFalse(head.BulkEligible);
        repo.Git("tag", "-f", "-a", "plugins/tools/v1.2.3", other, "-m", "moved");
        var moved = (await checker.CheckAsync(row => row.PackageId == "tools", default)).Single().Result!;
        Assert.AreEqual(PluginUpdateWarning.MovedTag, moved.Warning);
        Assert.AreEqual(other, moved.Target);
        Assert.AreEqual(PluginUpdateStatus.UnchangedPath, moved.Status);
        Assert.IsFalse(moved.BulkEligible);
        repo.Git("tag", "-d", "plugins/tools/v1.2.3");
        var missing = (await checker.CheckAsync(row => row.PackageId == "tools", default)).Single().Result!;
        Assert.AreEqual(PluginUpdateWarning.MissingTag, missing.Warning);
        Assert.AreEqual(PluginUpdateStatus.MissingRef, missing.Status);
    }

    [TestMethod]
    public async Task DistinctTargetsFetchOnceAndAMovedTagWithChangedFilesRequiresReview()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("one/plugin.cs", "// first");
        repo.Write("two/plugin.cs", "// second");
        repo.Write("three/plugin.cs", "// third");
        repo.Commit();
        repo.Git("tag", "stable");
        repo.Configure(Entry("one", "tag = \"stable\"\n") + Entry("two") + Entry("three"));
        await repo.ApproveAsync("one");
        await repo.ApproveAsync("two");
        await repo.ApproveAsync("three");
        repo.Write("one/plugin.cs", "// moved tag");
        repo.Commit();
        repo.Git("tag", "-f", "stable");
        repo.Write("two/plugin.cs", "// latest");
        repo.Write("three/plugin.cs", "// latest");
        repo.Commit();
        repo.ResetCounts();
        var checker = new ExternalPluginUpdateChecker(repo.Options, _ => repo.Client);
        var rows = await checker.CheckAsync(null, default);
        Assert.AreEqual(1, repo.Advertisements.Values.Single());
        CollectionAssert.AreEquivalent(new[] { "HEAD", "refs/tags/stable" }, repo.Fetches);
        var moved = rows.Single(row => row.Entry.PackageId == "one");
        Assert.IsTrue(moved.Result is { Status: PluginUpdateStatus.ReviewRequired, Warning: PluginUpdateWarning.MovedTag, Delta.Changed: 1 });
        Assert.IsFalse(moved.BulkEligible);
        Assert.AreEqual(2, rows.Count(row => row.BulkEligible));
    }

    [TestMethod]
    public async Task RewindIsNotAnUpgradeAndLostHistoryIsNotAClaimOfAncestry()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("app/plugin.cs", "// old");
        var older = repo.Commit();
        repo.Write("app/plugin.cs", "// new");
        repo.Commit();
        repo.Git("branch", "stable");
        repo.Configure(Entry("app", "branch = \"stable\"\n"));
        await repo.ApproveAsync("app");
        var checker = new ExternalPluginUpdateChecker(repo.Options, _ => repo.Client);
        repo.Git("branch", "-f", "stable", older);
        var rewind = (await checker.CheckAsync(null, default)).Single().Result!;
        Assert.AreEqual(PluginHistory.NonFastForward, rewind.History);
        Assert.IsFalse(rewind.BulkEligible);
        repo.ClearCache();
        var unknown = (await checker.CheckAsync(null, default)).Single().Result!;
        Assert.AreEqual(PluginHistory.Unknown, unknown.History);
        Assert.IsFalse(unknown.BulkEligible);
        repo.Git("branch", "-D", "stable");
        Assert.AreEqual(PluginUpdateStatus.MissingRef, (await checker.CheckAsync(null, default)).Single().Result!.Status);
    }

    [TestMethod]
    public async Task NoContactForPendingDriftModifiedMissingPinnedConflictsAndInvalidSources()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("app/plugin.cs", "// content");
        var sha = repo.Commit();
        var config = Entry("app", $"commit = \"{sha}\"\n");
        repo.Configure(config + Entry("pending"));
        var approval = await repo.ApproveAsync("app");
        var checker = new ExternalPluginUpdateChecker(repo.Options, _ => repo.Client);
        repo.ResetCounts();
        Assert.AreEqual(PluginUpdateStatus.Pinned, await Status());
        repo.Configure(Entry("app"));
        Assert.AreEqual(PluginUpdateStatus.UpdateConfigured, await Status());
        Assert.AreEqual(ExternalPluginProblem.TargetChanged, Assert.ThrowsExactly<ExternalPluginException>(
            () => approval.Verify(repo.Client, repo.Declaration("app"), default)).Problem);
        repo.Configure(Entry("app", "branch = \"main\"\n"));
        Assert.AreEqual(PluginUpdateStatus.ApprovalRequired, await Status());
        repo.Configure(config.Replace("Owner", "owner", StringComparison.Ordinal));
        Assert.AreEqual(PluginUpdateStatus.ApprovalRequired, await Status());
        repo.Configure(config.Replace("path = \"app\"", "path = \"App\"", StringComparison.Ordinal));
        Assert.AreEqual(PluginUpdateStatus.ApprovalRequired, await Status());
        repo.Configure(config);
        var otherAuth = new ExternalPluginUpdateChecker(repo.Options, _ => new(repo.Profile, "different", repo.RunAsync));
        Assert.AreEqual(PluginUpdateStatus.ApprovalRequired, (await otherAuth.CheckAsync(null, default)).Single().Result!.Status);
        var folder = Path.Combine(repo.Profile, "external-plugins", "packages", approval.Generation, "app");
        File.WriteAllText(Path.Combine(folder, "extra.js"), "extra");
        Assert.AreEqual(PluginUpdateStatus.Modified, await Status());
        File.Delete(Path.Combine(folder, "extra.js"));
        File.WriteAllText(Path.Combine(folder, "plugin.cs"), "// modified");
        Assert.AreEqual(PluginUpdateStatus.Modified, await Status());
        Directory.Delete(folder, true);
        Assert.AreEqual(PluginUpdateStatus.Missing, await Status());
        Directory.CreateDirectory(Path.Combine(repo.Profile, "plugins", "app"));
        Assert.AreEqual(PluginUpdateStatus.Invalid, await Status());
        repo.Configure(Entry("app").Replace(Url, "file:///repo", StringComparison.Ordinal));
        Assert.AreEqual(PluginUpdateStatus.Invalid, await Status());
        Assert.IsEmpty(repo.Advertisements);
        Assert.IsEmpty(repo.Fetches);

        async Task<PluginUpdateStatus> Status()
            => (await checker.CheckAsync(null, default)).Single(row => row.Entry.PackageId == "app").Result!.Status;
    }

    [TestMethod]
    public async Task MissingHeadAndDetachedHeadAreDistinctAndCheckErrorsReplaceOldCurrency()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("app/plugin.cs", "// original");
        var sha = repo.Commit();
        repo.Configure(Entry("app"));
        var approved = await repo.ApproveAsync("app");
        var spec = repo.Declaration("app").Spec!;
        var missing = PluginGitRefs.Parse(Encoding.UTF8.GetBytes("ref: refs/heads/main\tHEAD\n"));
        Assert.AreEqual(PluginUpdateStatus.MissingRef, ExternalPluginUpdateChecker.Select(missing, spec, approved).Result.Status);
        var detached = PluginGitRefs.Parse(Encoding.UTF8.GetBytes($"{sha}\tHEAD\n"));
        var changed = ExternalPluginUpdateChecker.Select(detached, spec, approved).Result;
        Assert.AreEqual(PluginUpdateWarning.DefaultChanged, changed.Warning);
        Assert.AreEqual(PluginUpdateStatus.ReviewRequired, changed.Status);
        var checker = new ExternalPluginUpdateChecker(repo.Options, _ => repo.Client);
        Assert.AreEqual(PluginUpdateStatus.Current, (await checker.CheckAsync(null, default)).Single().Result!.Status);
        var offline = new ExternalPluginGit(repo.Profile, "test", (start, timeout, limit, input, token) =>
            start.ArgumentList.Contains("--symref") ? Task.FromResult(new PluginGitOutput(1, [], ExternalPluginProblem.Offline))
                : repo.RunAsync(start, timeout, limit, input, token));
        var failed = (await new ExternalPluginUpdateChecker(repo.Options, _ => offline).CheckAsync(null, default)).Single().Result!;
        Assert.AreEqual(PluginUpdateStatus.Incomplete, failed.Status);
        Assert.AreEqual(ExternalPluginProblem.Offline, checker.ReadCached().Single().Result!.Error);
        var capped = new ExternalPluginGit(repo.Profile, "test", (start, timeout, limit, input, token) =>
            start.ArgumentList.Contains("--symref") ? Task.FromResult(new PluginGitOutput(0, new byte[limit + 1]))
                : repo.RunAsync(start, timeout, limit, input, token));
        var limited = (await new ExternalPluginUpdateChecker(repo.Options, _ => capped).CheckAsync(null, default)).Single().Result!;
        Assert.AreEqual(PluginUpdateStatus.Incomplete, limited.Status);
        Assert.AreEqual(ExternalPluginProblem.Limit, limited.Error);
        repo.Write("app/plugin.cs", "// new");
        repo.Commit();
        repo.BeforeFetch = () => repo.Configure(Entry("app", "branch = \"main\"\n"));
        var stale = (await checker.CheckAsync(null, default)).Single();
        Assert.AreEqual(PluginUpdateStatus.ApprovalRequired, stale.Result!.Status);
        Assert.IsNull(stale.CheckedAt);
    }

    private static string Entry(string id, string extra = "")
        => $"[plugin_sources.{id}]\ngit = \"{Url}\"\npath = \"{id}\"\n{extra}\n";
}
