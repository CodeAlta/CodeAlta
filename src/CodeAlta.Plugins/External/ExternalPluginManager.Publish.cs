using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

// A batch report is not an approval and is never read for admission.
internal sealed record ExternalPluginBatchEntry(string Id, string Commit, string Generation, ExternalPluginOutcome Outcome);

internal sealed partial class ExternalPluginManager
{
    private sealed record Plan(PluginRoot? Root, bool Enabled);
    private sealed record Prepared(Candidate Candidate, Plan Plan, PluginBuildResult? Build);

    private static PluginScope Scope(PluginSourceOwner owner)
        => owner.Scope == ScopeKind.Global ? PluginScope.Global : PluginScope.Project;

    // Resolve against the STARTUP chain, not the project selected in Settings. A new
    // nearer declaration wins over a previously selected ancestor, but not vice versa.
    private Plan PlanFor(Candidate candidate, PluginInventory inventory)
    {
        var scope = Scope(candidate.Declaration.Owner);
        var config = inventory.Config;
        if (!config.Succeeded) throw new InvalidOperationException("Correct the plugin configuration before installing.");
        var winner = inventory.Find(scope, candidate.Id);
        foreach (var root in PluginRuntimeManager.BuildRoots(_options).Where(root => root.Scope == scope))
        {
            if (scope == PluginScope.Global || ExternalPluginPaths.PhysicalDirectory(root.ProjectPath!) == candidate.Owner.Root)
            {
                var enabled = PluginRuntimeConfigResolver.ResolveSourcePlugin(candidate.Id, scope, config.GlobalConfig!, config.ProjectConfig, _options.SafeMode).Enabled;
                return new(root with
                {
                    RootPath = ExternalPluginGenerations.Folder(_options.GlobalRoot, candidate.Next.Generation),
                    Origin = new(PluginOriginKind.External, candidate.Declaration.Owner.Root, candidate.Next.Generation),
                }, enabled);
            }
            if (winner?.Root.ProjectPath == root.ProjectPath) break;
        }
        return new(null, false);
    }

    private async Task PublishAsync(Pending pending, Dictionary<string, ExternalPluginResult> results, List<string> changed, CancellationToken token)
    {
        var prepared = new List<Prepared>();
        var leases = new List<IDisposable>();
        var committed = false;
        try
        {
            using (var publication = new ExternalPluginPublication())
            {
                await publication.AcquireAsync(pending.Candidates.Select(c => c.Owner), token).ConfigureAwait(false);
                Validate(pending);
                // Winner and enablement checks need claims, not a second disk digest of
                // every installed plugin. In particular keep that work off the state lock.
                var claimsOnly = _options with { SafeMode = true };
                var inventory = PluginInventory.Resolve(claimsOnly);
                foreach (var candidate in pending.Candidates)
                {
                    await RevalidateAsync(token).ConfigureAwait(false);
                    var plan = PlanFor(candidate, inventory);
                    var next = candidate.Next with { ApprovedAt = _clock.GetUtcNow() };
                    leases.Add(ExternalPluginGenerations.Lease(next.Owner.Profile, next.Generation));
                    ExternalPluginGenerations.PublishFolder(next, candidate.Staged);
                    void VerifyCandidate()
                    {
                        Validate(pending);
                        if (PlanFor(candidate, PluginInventory.Resolve(claimsOnly)) != plan) throw Stale();
                        next.Verify(_git, candidate.Declaration, token);
                    }
                    VerifyCandidate();
                    PluginBuildResult? build = null;
                    if (plan is { Root: { } root, Enabled: true })
                    {
                        var package = SourcePluginDiscoveryService.DiscoverPackage(root, Path.Combine(root.RootPath, candidate.Id));
                        if (package is null || package.Diagnostics.Count != 0) throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
                        build = await PluginRuntimeManager.BuildSourceAsync(_options, package, true, token, VerifyCandidate).ConfigureAwait(false);
                        if (!build.Succeeded)
                        {
                            results.Add(candidate.Id, new(candidate.Id, ExternalPluginOutcome.BuildFailed, build, Diagnostics: build.RuntimeDiagnostics,
                                PreviousGeneration: candidate.Previous?.Generation));
                            continue;
                        }
                    }
                    prepared.Add(new(candidate with { Next = next }, plan, build));
                }

                token.ThrowIfCancellationRequested();
                if (prepared.Count > 0)
                {
                    var changes = prepared.Select(p => new PluginApprovalChange(p.Candidate.Owner, p.Candidate.Previous, p.Candidate.Next)).ToArray();
                    var edits = prepared.Where(p => p.Candidate.EditsConfig).Select(p => new PluginSourceEdit(p.Candidate.Id, p.Candidate.Declaration.Spec)).ToArray();
                    // Hashing and compilation stay outside the short writer section.
                    foreach (var item in prepared)
                    {
                        item.Candidate.Next.Verify(_git, item.Candidate.Declaration, token);
                        if (item.Build is { } build && !ExternalPluginOutput.Matches(build)) throw Stale();
                    }
                    void Recheck()
                    {
                        Validate(pending);
                        var latest = PluginInventory.Resolve(claimsOnly);
                        if (prepared.Any(p => PlanFor(p.Candidate, latest) != p.Plan)) throw Stale();
                    }
                    await RevalidateAsync(token).ConfigureAwait(false);
                    try
                    {
                        await publication.ReplaceAsync(_state, changes, Recheck,
                            edits.Length == 0 ? null : () => _config.SavePluginSources(pending.Owner, edits), AfterConfigWrite, token).ConfigureAwait(false);
                        committed = true;
                        foreach (var item in prepared) ExternalPluginGenerations.Published(item.Candidate.Next);
                    }
                    catch (Exception ex) when (publication.ConfigPublished && ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        foreach (var item in prepared)
                            results.Add(item.Candidate.Id, new(item.Candidate.Id, ExternalPluginOutcome.Interrupted, item.Build,
                                Warning: "Installation interrupted after the configuration changed. Review and repair this installation."));
                    }
                }
            }

            // The state publication is the cancellation boundary. Callbacks run inside
            // the change gate but outside all publication locks, including on failure.
            foreach (var item in prepared)
            {
                var candidate = item.Candidate;
                var diagnostics = new List<PluginRuntimeDiagnostic>();
                PluginPackageStatus? status = null;
                if (item.Plan.Root is not null)
                {
                    changed.Add(candidate.Id);
                    try
                    {
                        status = await _runtime.TransitionExternalAsync(Scope(pending.Owner), candidate.Id, committed ? item.Build : null, diagnostics).ConfigureAwait(false);
                    }
                    catch (Exception error) when (!PluginDependencyRetention.Contains(error) && error is not OutOfMemoryException)
                    {
                        // A plugin can itself throw cancellation, even though the publisher
                        // never passes the caller's token beyond the durable state write.
                        diagnostics.Add(PluginRuntimeDiagnostic.Error(PluginRuntimeDiagnosticSource.Activation,
                            $"The published plugin failed to start: {error.Message}", candidate.Id, item.Plan.Root.RootPath, error));
                        status = _runtime.GetPackages().FirstOrDefault(row => row.Package.Origin.Generation == candidate.Next.Generation);
                    }
                }
                if (!committed) continue;
                var outcome = item.Plan.Root is null || _options.SafeMode ? ExternalPluginOutcome.NotStarted
                    : !item.Plan.Enabled ? ExternalPluginOutcome.Disabled
                    : status?.Package.Origin.Generation != candidate.Next.Generation ? ExternalPluginOutcome.StartFailed
                    : status.State == PluginPackageState.Unsupported ? ExternalPluginOutcome.Unsupported
                    : status.State != PluginPackageState.Running ? ExternalPluginOutcome.StartFailed
                    : diagnostics.Any(d => d.Severity >= PluginDiagnosticSeverity.Warning) ? ExternalPluginOutcome.RunningWithDiagnostics
                    : ExternalPluginOutcome.Running;
                var retain = outcome is ExternalPluginOutcome.StartFailed or ExternalPluginOutcome.RunningWithDiagnostics or ExternalPluginOutcome.Unsupported;
                results.Add(candidate.Id, new(candidate.Id, outcome, item.Build, status, diagnostics,
                    PreviousGeneration: retain ? candidate.Previous?.Generation : null));
                if (!retain) ExternalPluginGenerations.Schedule(candidate.Previous);
            }
            if (pending.Candidates.Count > 1) RecordBatch(pending, results);
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }

    private static void RecordBatch(Pending pending, Dictionary<string, ExternalPluginResult> results)
    {
        var entries = pending.Candidates.Select(c => new ExternalPluginBatchEntry(c.Id, c.Target.Commit, c.Next.Generation, results[c.Id].Outcome)).ToArray();
        try
        {
            var directory = Path.Combine(ExternalPluginGenerations.Store(pending.Candidates[0].Owner.Profile), "outcomes");
            ExternalPluginPaths.CreateDirectory(directory);
            var path = Path.Combine(directory, Path.GetFileName(pending.Staging) + ".json");
            ExternalPluginPaths.Check(path);
            SafeFile.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(entries, ExternalPluginJson.Default.ExternalPluginBatchEntryArray));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (id, result) in results)
                results[id] = result with { Warning = result.Warning ?? "Could not save the batch report." };
        }
    }

    internal Task<ExternalPluginResult> ForgetApprovalAsync(PluginSourceOwner owner, string id, CancellationToken token)
        => RevokeAsync(owner, id, remove: false, token);

    internal Task<ExternalPluginResult> RemoveSourceAsync(PluginSourceOwner owner, string id, CancellationToken token)
        => RevokeAsync(owner, id, remove: true, token);

    private async Task<ExternalPluginResult> RevokeAsync(PluginSourceOwner owner, string id, bool remove, CancellationToken token)
    {
        var epoch = _epoch();
        if (!PluginSourceSpec.IsValidPackageId(id)) throw new ArgumentException("Invalid package ID.", nameof(id));
        var declaration = ReadOwner(owner).SingleOrDefault(d => string.Equals(d.PackageId, id, StringComparison.OrdinalIgnoreCase));
        // Retry after an interrupted remove even when the declaration is already gone.
        var installation = PluginInstallation.Of(_options.GlobalRoot, declaration ?? new(owner, id, null, null));
        ExternalPluginApproval? previous = null;
        ExternalPluginResult? result = null;
        try { previous = _state.Read().GetValueOrDefault(installation); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result = new(id, ExternalPluginOutcome.RevocationIncomplete, Warning: "Repair the local approval state and retry revocation.");
        }
        if (result is null && declaration is null && previous is null) throw Stale();
        await _runtime.ChangeExternalAsync(async (options, changed) =>
        {
            var before = PluginInventory.Resolve(options);
            var scope = Scope(owner);
            var selected = before.Find(scope, id)?.Declaration?.Owner.Root == owner.Root;
            var active = _runtime.ActivePlugins.Any(p => p.SourcePackage is { } package && package.Root.Scope == scope
                && package.Origin.OwnerRoot == owner.Root && package.Origin.Kind == PluginOriginKind.External
                && string.Equals(package.PackageId, id, StringComparison.OrdinalIgnoreCase));
            if (result is null)
            {
                using var publication = new ExternalPluginPublication();
                try
                {
                    await publication.AcquireAsync([installation], token).ConfigureAwait(false);
                    await RevalidateAsync(token).ConfigureAwait(false);
                    void ValidateRemoval()
                    {
                        ReadOwner(owner);
                        if (_epoch() != epoch || installation != PluginInstallation.Of(_options.GlobalRoot, declaration ?? new(owner, id, null, null))) throw Stale();
                    }
                    await publication.ReplaceAsync(_state, [new(installation, previous, null)], ValidateRemoval,
                        remove && declaration is not null ? () => _config.SavePluginSources(owner, [new(id, null)]) : null,
                        AfterConfigWrite, token).ConfigureAwait(false);
                    ExternalPluginGenerations.ScheduleAll(installation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
                {
                    result = new(id, ExternalPluginOutcome.RevocationIncomplete, Warning: "Local approval revocation is incomplete. Refresh and retry.");
                }
            }
            if (result is not null) await RevalidateAsync(token).ConfigureAwait(false);
            var diagnostics = new List<PluginRuntimeDiagnostic>();
            PluginPackageStatus? status = null;
            if (selected || active)
            {
                changed.Add(id);
                status = await _runtime.TransitionExternalAsync(scope, id, null, diagnostics).ConfigureAwait(false);
            }
            if (result is not null) return;
            var after = selected ? _runtime.LastInventory! : before;
            var warnings = new List<string>();
            if (remove && selected && after.Find(scope, id) is { } fallback)
                warnings.Add($"A previously shadowed plugin at '{fallback.Origin.OwnerRoot}' is now effective.");
            var config = scope == PluginScope.Global ? after.Config.GlobalConfig : _config.LoadProject(owner.Root);
            if ((config?.Plugins?.GetValueOrDefault(id)?.Required == true || scope == PluginScope.Project && selected
                && before.Config.ProjectConfig?.Plugins?.GetValueOrDefault(id)?.Required == true)
                && status?.State != PluginPackageState.Running)
                warnings.Add($"Required plugin '{id}' is not running.");
            result = new(id, remove ? ExternalPluginOutcome.Removed : ExternalPluginOutcome.Forgotten, Runtime: status,
                Diagnostics: diagnostics, Warning: warnings.Count == 0 ? null : string.Join(" ", warnings));
        }, token).ConfigureAwait(false);
        return result!;
    }
}
