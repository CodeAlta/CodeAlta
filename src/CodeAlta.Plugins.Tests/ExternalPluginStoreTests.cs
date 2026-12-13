using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class ExternalPluginStoreTests
{
    [TestMethod]
    public async Task DamagedMissingFieldsFutureSchemasAndDuplicateOwnersNeverGiveOrReplaceTrust()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        var store = new ExternalPluginApprovalStore(profile);
        var path = Path.Combine(profile, "external-plugins", "state.json");
        var record = Approval(profile);
        Assert.IsEmpty(store.Read());
        await store.ReplaceAsync([new(record.Owner, null, record)], default);
        var valid = File.ReadAllText(path);
        var item = valid[(valid.IndexOf('[') + 1)..valid.LastIndexOf(']')];
        foreach (var damaged in new[] { "", "{", "null", "{}", """{"schemaVersion":1,"approvals":[null]}""",
                     """{"schemaVersion":1,"approvals":null}""", valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":2", StringComparison.Ordinal),
                     valid.Replace(",\"pin\":null", "", StringComparison.Ordinal), valid.Replace(record.Generation, "../escape", StringComparison.Ordinal),
                     valid.Replace(item, item + "," + item, StringComparison.Ordinal), valid.Replace("\"tree\":", "\"tree\":null,\"tree\":", StringComparison.Ordinal) })
        {
            Assert.AreNotEqual(valid, damaged);
            File.WriteAllText(path, damaged);
            var error = Assert.ThrowsExactly<ExternalPluginException>(() => store.Read());
            Assert.AreEqual(ExternalPluginProblem.InvalidState, error.Problem);
            var edited = false;
            await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => store.ReplaceAsync([new(record.Owner, null, record)], default, () => edited = true));
            Assert.IsFalse(edited);
            Assert.AreEqual(damaged, File.ReadAllText(path));
        }
    }

    [TestMethod]
    public async Task StateChangesRequireExpectedApprovalAndPreserveUnrelatedOwners()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        var first = Approval(profile);
        var other = first with { Owner = first.Owner with { Scope = ScopeKind.Project, Root = Directory.CreateDirectory(Path.Combine(profile, "worktree")).FullName },
            Generation = ExternalPluginApproval.NewGeneration() };
        var store = new ExternalPluginApprovalStore(profile);
        var secondStore = new ExternalPluginApprovalStore(profile);
        await Task.WhenAll(store.ReplaceAsync([new(first.Owner, null, first)], default),
            secondStore.ReplaceAsync([new(other.Owner, null, other)], default));
        Assert.HasCount(2, store.Read());
        var next = first with { Generation = ExternalPluginApproval.NewGeneration() };
        await store.ReplaceAsync([new(first.Owner, first, next)], default);
        await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => secondStore.ReplaceAsync([new(first.Owner, first, null)], default));
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.ReplaceAsync([new(first.Owner, next, null)], new CancellationToken(true)));
        Assert.AreEqual(next, store.Read()[first.Owner]);
        await store.ReplaceAsync([new(first.Owner, next, null)], default);
        Assert.AreEqual(other, secondStore.Read().Single().Value);
    }

    [TestMethod]
    public async Task CheckResultsArePerInputOutOfOrderSafeAndNeverApprove()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        var approval = Approval(profile);
        var checks = new ExternalPluginCheckStore(profile);
        var now = DateTimeOffset.UtcNow;
        var newer = new PluginCheckRecord(1, approval.Fingerprint(), now, now, new(PluginUpdateStatus.Incomplete, Error: ExternalPluginProblem.Offline));
        var older = newer with { StartedAt = now.AddMinutes(-1), CheckedAt = now.AddMinutes(1), Result = new(PluginUpdateStatus.Current, approval.Commit) };
        await checks.SaveAsync(approval.Owner, newer, default);
        await checks.SaveAsync(approval.Owner, older, default);
        Assert.AreEqual(newer, checks.Read(approval));
        Assert.IsNull(checks.Read(approval with { Generation = ExternalPluginApproval.NewGeneration() }));
        Assert.IsNull(checks.Read(approval with { Source = approval.Source with { Branch = null } }));
        Assert.IsEmpty(new ExternalPluginApprovalStore(profile).Read());
    }

    private static ExternalPluginApproval Approval(string profile)
        => new(new(profile, ScopeKind.Global, profile, "APP"), new(new string('f', 64), "plugin", "main", null, null),
            new string('a', 40), null, new string('b', 40), "v1:" + new string('c', 64), ExternalPluginApproval.NewGeneration(), DateTimeOffset.UtcNow);
}
