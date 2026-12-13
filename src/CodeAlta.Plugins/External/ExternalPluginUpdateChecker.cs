using System.Globalization;
using System.Numerics;
using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

internal sealed record PluginCheckRow(PluginInventoryEntry Entry, ExternalPluginApproval? Approval, PluginCheckResult? Result,
    DateTimeOffset? CheckedAt = null)
{
    internal bool BulkEligible => !Entry.Root.Inherited && Result?.BulkEligible == true;

    internal bool CanCheck => Entry.Admission == ExternalPluginAdmission.Verified && Approval is not null
        && Entry.Declaration?.Spec is not { Branch: null, Tag: null, Commit: not null };

    internal bool CanUpgrade => CanCheck && BulkEligible && Result!.Target != Approval!.Commit
        && CheckedAt is { } time && time >= DateTimeOffset.UtcNow.AddDays(-1)
        && time <= DateTimeOffset.UtcNow;

    internal string Admission => Entry.Admission == ExternalPluginAdmission.None ? "Invalid" : Entry.Admission.ToString();
    internal string Update => Result?.Status.ToString() ?? "Unchecked";
    internal string? Reason => Result is { Error: not ExternalPluginProblem.None } error ? error.Error.ToString()
        : Result is { Warning: not PluginUpdateWarning.None } warning ? warning.Warning.ToString()
        : Result is { Status: PluginUpdateStatus.Available, History: not PluginHistory.FastForward } result ? result.History.ToString() : null;

    internal ExternalPluginSelection Upgrade()
    {
        if (!CanUpgrade || Entry.Declaration?.Spec is not { } source) throw new ExternalPluginException(ExternalPluginProblem.TargetChanged);
        // Resolve the moving channel again at review and confirmation. A commit passed as input
        // would be authoritative even after the branch moved. Pin the verified output instead.
        return new(Entry.PackageId, new(source.Git, source.Path, source.Branch, Result!.Tag ?? source.Tag), source.Commit is not null);
    }
}

// The host supplies the visible inventory scope and credential context, never a URL or
// filesystem path from a check request. Only CheckAsync may start a network operation.
internal sealed class ExternalPluginUpdateChecker(PluginRuntimeManagerOptions options,
    Func<PluginSourceDeclaration, ExternalPluginGit> gitFor, TimeProvider? clock = null)
{
    private readonly ExternalPluginApprovalStore _state = new(options.GlobalRoot);
    private readonly ExternalPluginCheckStore _cache = new(options.GlobalRoot);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal IReadOnlyList<PluginCheckRow> ReadCached(Func<PluginInventoryEntry, bool>? visible = null)
    {
        var rows = Resolve(visible, CancellationToken.None);
        return rows.Select(row => row is { Approval: { } approval, Result: null } && _cache.Read(approval) is { } cached
            ? row with { Result = cached.Result, CheckedAt = cached.CheckedAt } : row).ToArray();
    }

    private List<PluginCheckRow> Resolve(Func<PluginInventoryEntry, bool>? visible, CancellationToken token)
    {
        var inventory = PluginInventory.Resolve(options);
        IReadOnlyDictionary<PluginInstallation, ExternalPluginApproval>? approvals;
        try { approvals = _state.Read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { approvals = null; }
        var rows = new List<PluginCheckRow>();
        foreach (var entry in inventory.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Declaration is not { } declaration || visible?.Invoke(entry) == false) continue;
            if (!inventory.Config.Succeeded || options.SafeMode || declaration.Spec is not { } spec
                || entry.Admission == ExternalPluginAdmission.Interrupted || entry.Diagnostic?.Severity == PluginDiagnosticSeverity.Error)
            {
                rows.Add(new(entry, null, new(PluginUpdateStatus.Invalid)));
                continue;
            }
            ExternalPluginApproval? approval = null;
            try
            {
                var owner = PluginInstallation.Of(options.GlobalRoot, declaration);
                approval = approvals?.GetValueOrDefault(owner);
                if (approval is null)
                {
                    rows.Add(new(entry, null, new(PluginUpdateStatus.ApprovalRequired,
                        Error: approvals is null ? ExternalPluginProblem.InvalidState : ExternalPluginProblem.None)));
                    continue;
                }
                var git = gitFor(declaration);
                var source = PluginApprovalSource.Of(git, spec);
                if (approval.Source != source)
                {
                    var onlyPin = approval.Source with { Pin = spec.Commit } == source;
                    rows.Add(new(entry, approval, new(onlyPin ? PluginUpdateStatus.UpdateConfigured : PluginUpdateStatus.ApprovalRequired)));
                    continue;
                }
                var folder = Path.Combine(owner.Profile, "external-plugins", "packages", approval.Generation, entry.PackageId);
                if (!Directory.Exists(folder))
                {
                    rows.Add(new(entry, approval, new(PluginUpdateStatus.Missing)));
                    continue;
                }
                approval.Verify(git, declaration, token);
                rows.Add(new(entry, approval, spec is { Branch: null, Tag: null, Commit: not null } ? new(PluginUpdateStatus.Pinned) : null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                rows.Add(new(entry, approval, new(approval is null ? PluginUpdateStatus.Invalid : PluginUpdateStatus.Modified,
                    Error: ExternalPluginException.Classify(ex))));
            }
        }
        return rows;
    }

    internal async Task<IReadOnlyList<PluginCheckRow>> CheckAsync(Func<PluginInventoryEntry, bool>? visible, CancellationToken token,
        Func<CancellationToken, ValueTask>? revalidate = null)
    {
        var started = _clock.GetUtcNow();
        var rows = Resolve(visible, token);
        var results = new Dictionary<PluginInstallation, PluginCheckResult>();
        foreach (var group in rows.Where(row => row.Result is null).GroupBy(row => row.Approval!.Source.Repository))
        {
            if (revalidate is not null) await revalidate(token).ConfigureAwait(false);
            var declaration = group.First().Entry.Declaration!;
            try
            {
                var git = gitFor(declaration);
                if (git.RepositoryKey(declaration.Spec!) != group.Key)
                    throw new ExternalPluginException(ExternalPluginProblem.TargetChanged);
                await git.WithRepositoryAsync(declaration.Spec!, async repository =>
                {
                    var refs = await repository.AdvertiseAsync().ConfigureAwait(false);
                    var fetched = new Dictionary<string, Task<string>>(StringComparer.Ordinal);
                    foreach (var row in group)
                    {
                        token.ThrowIfCancellationRequested();
                        var approved = row.Approval!;
                        var source = row.Entry.Declaration!.Spec!;
                        var candidate = Select(refs, source, approved);
                        if (candidate.Target is not { } target || target.Commit == approved.Commit)
                        {
                            results.Add(approved.Owner, candidate.Result);
                            continue;
                        }
                        try
                        {
                            if (!fetched.TryGetValue(target.Commit, out var fetch))
                                fetched.Add(target.Commit, fetch = repository.FetchAsync(target, pin: false));
                            var tree = await fetch.ConfigureAwait(false);
                            var subtree = await repository.SubtreeAsync(tree, source.Path).ConfigureAwait(false);
                            if (subtree == approved.Tree)
                            {
                                results.Add(approved.Owner, candidate.Result with { Status = PluginUpdateStatus.UnchangedPath });
                                continue;
                            }
                            var next = await repository.SnapshotAsync(subtree, "").ConfigureAwait(false);
                            var baseline = approved.Verify(git, row.Entry.Declaration!, token);
                            var history = await repository.HistoryAsync(approved.Commit, target.Commit).ConfigureAwait(false);
                            results.Add(approved.Owner, candidate.Result with { Delta = next.Compare(baseline), History = history });
                        }
                        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
                        {
                            results.Add(approved.Owner, Failed(candidate.Result, ex));
                        }
                    }
                    return true;
                }, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                foreach (var row in group) results.TryAdd(row.Approval!.Owner, Failed(new(PluginUpdateStatus.Incomplete), ex));
            }
        }

        // A concurrent edit, replacement, revocation or visibility change invalidates this run.
        if (results.Count == 0) return rows;
        if (revalidate is not null) await revalidate(token).ConfigureAwait(false);
        var current = Resolve(visible, token);
        var inputs = rows.Where(row => row.Result is null).ToDictionary(row => row.Approval!.Owner, row => row.Approval!);
        for (var index = 0; index < current.Count; index++)
        {
            var row = current[index];
            if (row is not { Approval: { } approval, Result: null } || inputs.GetValueOrDefault(approval.Owner) != approval
                || !results.TryGetValue(approval.Owner, out var result)) continue;
            var checkedAt = _clock.GetUtcNow();
            var record = new PluginCheckRecord(1, approval.Fingerprint(), started, checkedAt, result);
            try
            {
                await _cache.SaveAsync(approval.Owner, record, token).ConfigureAwait(false);
                var latest = _cache.Read(approval) ?? record;
                current[index] = row with { Result = latest.Result, CheckedAt = latest.CheckedAt };
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                current[index] = row with { Result = Failed(result, ex), CheckedAt = checkedAt };
            }
        }
        return current;
    }

    private static PluginCheckResult Failed(PluginCheckResult result, Exception error)
    {
        var problem = ExternalPluginException.Classify(error);
        var status = problem switch
        {
            ExternalPluginProblem.MissingPath => PluginUpdateStatus.MissingPath,
            ExternalPluginProblem.InvalidPackage or ExternalPluginProblem.UnsafeDirective or ExternalPluginProblem.UnsafePath
                or ExternalPluginProblem.NotCommit => PluginUpdateStatus.InvalidPackage,
            _ => PluginUpdateStatus.Incomplete,
        };
        return result with { Status = status, Error = problem };
    }

    internal static (PluginGitTarget? Target, PluginCheckResult Result) Select(PluginGitRefs refs, PluginSourceSpec source,
        ExternalPluginApproval installed)
    {
        var target = refs.Channel(source);
        var tag = source.Tag;
        if (target is null) return (null, new(PluginUpdateStatus.MissingRef, Tag: tag,
            Warning: tag is null ? PluginUpdateWarning.None : PluginUpdateWarning.MissingTag, Error: ExternalPluginProblem.MissingRef));
        var warning = PluginUpdateWarning.None;
        if (tag is not null)
        {
            if (target.Commit != installed.Commit) warning = PluginUpdateWarning.MovedTag;
            else if (Stable(tag) is { } current)
            {
                var best = current;
                foreach (var other in refs.Tags)
                {
                    if (Stable(other) is not { } next || next.Style != current.Style || next.Version.CompareTo(best.Version) <= 0) continue;
                    best = next;
                    tag = other;
                }
                if (tag != source.Tag)
                {
                    target = refs.Channel(new PluginSourceSpec(source.Git, tag: tag))!;
                }
            }
        }
        else if (source.Branch is null && target.DefaultBranch != installed.DefaultBranch)
        {
            warning = PluginUpdateWarning.DefaultChanged;
        }
        var status = warning != PluginUpdateWarning.None ? PluginUpdateStatus.ReviewRequired
            : target.Commit == installed.Commit ? PluginUpdateStatus.Current : PluginUpdateStatus.Available;
        return (target, new(status, target.Commit, tag, target.DefaultBranch, warning));
    }

    // Only the exact stable numeric spelling, in the same path prefix and v style.
    private static (string Style, (BigInteger Major, BigInteger Minor, BigInteger Patch) Version)? Stable(string name)
    {
        if (name.Length > 200) return null;
        var start = name.LastIndexOf('/') + 1;
        if (start < name.Length && name[start] == 'v') start++;
        var parts = name[start..].Split('.');
        if (parts.Length != 3 || parts.Any(part => part.Length == 0 || part.Length > 1 && part[0] == '0'
            || !part.All(char.IsAsciiDigit))) return null;
        return (name[..start], (Number(parts[0]), Number(parts[1]), Number(parts[2])));

        static BigInteger Number(string value) => BigInteger.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
