using System.Security.Cryptography;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

internal sealed record ExternalPluginSelection(string Id, PluginSourceSpec Source, bool? Pin = null);
internal sealed record ExternalPluginReview(string Id, PluginSourceSpec Source, PluginGitTarget Target, string Digest,
    string? PreviousCommit, bool BaselineUnavailable, PluginFileDelta Delta, IReadOnlyList<string> Directives, bool EditsConfig);
internal sealed record ExternalPluginPreview(string Token, DateTimeOffset Expires, PluginSourceOwner Owner, IReadOnlyList<ExternalPluginReview> Entries);
internal enum ExternalPluginOutcome
{
    Disabled, NotStarted, Running, Unsupported, BuildFailed, StartFailed, RunningWithDiagnostics, Interrupted,
    Forgotten, Removed, RevocationIncomplete,
}
internal sealed record ExternalPluginResult(string Id, ExternalPluginOutcome Outcome, PluginBuildResult? Build = null,
    PluginPackageStatus? Runtime = null, IReadOnlyList<PluginRuntimeDiagnostic>? Diagnostics = null,
    string? Warning = null, string? PreviousGeneration = null);

// One manager per trusted host context. The caller resolves the physical owner through Catalog,
// authorizes contact before Prepare/Inspect, and confirms the returned review outside agent UI
// before ApplyConfirmed. Only an opaque, one-use token comes back, never replacement inputs.
internal sealed partial class ExternalPluginManager : IDisposable
{
    private sealed record Candidate(PluginSourceDeclaration Declaration, PluginSourceSpec Requested, PluginGitTarget Target,
        ExternalPluginApproval? Previous, ExternalPluginApproval Next, string Staged, bool EditsConfig)
    {
        internal string Id => Declaration.PackageId;
        internal PluginInstallation Owner => Next.Owner;
    }

    private sealed record Pending(long Epoch, DateTimeOffset Expires, PluginSourceOwner Owner, string Staging, List<Candidate> Candidates);
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly PluginRuntimeManager _runtime;
    private readonly PluginRuntimeManagerOptions _options;
    private readonly CodeAltaConfigStore _config;
    private readonly ExternalPluginApprovalStore _state;
    private readonly ExternalPluginGit _git;
    private readonly Func<long> _epoch;
    private readonly Func<bool> _authorized;
    private readonly TimeProvider _clock;
    private bool _disposed;

    internal ExternalPluginManager(PluginRuntimeManager runtime, Func<long> epoch, Func<bool> authorized, TimeProvider? clock = null)
    {
        _runtime = runtime;
        _options = runtime.StartOptions ?? throw new InvalidOperationException("The plugin runtime has not started.");
        _git = _options.CreateGit();
        _state = new(_options.GlobalRoot);
        _config = new(new CatalogOptions { GlobalRoot = _options.GlobalRoot, Config = _options.Config, ReadOnlyGlobalState = _options.ReadOnlyGlobalState });
        _epoch = epoch;
        _authorized = authorized;
        _clock = clock ?? TimeProvider.System;
    }

    // A live caller's scope and sandbox can change during Git or compilation. Run asynchronous
    // policy checks outside the configuration writer; the synchronous gate still guards publication.
    internal Func<Task<bool>>? StillAllowed { get; init; }

    private async ValueTask RevalidateAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (StillAllowed is { } check && !await check().ConfigureAwait(false)) throw Stale();
        RequireAuthorized();
    }

    // Fault injection at the only non-atomic boundary. No asynchronous work under the writer.
    internal Action? AfterConfigWrite { get; init; }

    private ExternalPluginUpdateChecker Updates(PluginProjectContext? project)
        => new(_options with { ProjectContext = project }, _ => _git, _clock);

    internal IReadOnlyList<PluginCheckRow> ReadCached(PluginProjectContext? project, Func<PluginInventoryEntry, bool> visible)
        => Updates(project).ReadCached(visible);

    internal async Task<IReadOnlyList<PluginCheckRow>> CheckUpdatesAsync(PluginProjectContext? project,
        Func<PluginInventoryEntry, bool> visible, CancellationToken token)
    {
        RequireAuthorized();
        var epoch = _epoch();
        var rows = await Updates(project).CheckAsync(visible, token, RevalidateAsync).ConfigureAwait(false);
        await RevalidateAsync(token).ConfigureAwait(false);
        if (epoch != _epoch()) throw Stale();
        _runtime.RememberChecks(rows);
        return rows;
    }

    internal async Task<IReadOnlyList<ExternalPluginCandidate>> InspectAsync(PluginSourceSpec source, bool discover, CancellationToken token)
    {
        RequireAuthorized();
        var epoch = _epoch();
        var candidates = await _git.InspectAsync(source, discover, token).ConfigureAwait(false);
        await RevalidateAsync(token).ConfigureAwait(false);
        if (epoch != _epoch()) throw Stale();
        return candidates;
    }

    internal static bool CanManage(PluginRuntimeManager? runtime)
        => runtime?.StartOptions is { SafeMode: false, ReadOnlyGlobalState: false, Config.ReadOnly: false };

    private void RequireAuthorized()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_authorized()) throw new UnauthorizedAccessException("External plugin management is not available in this context.");
    }

    private static ExternalPluginException Stale() => new(ExternalPluginProblem.TargetChanged);

    private IReadOnlyList<PluginSourceDeclaration> ReadOwner(PluginSourceOwner owner)
    {
        RequireAuthorized();
        var global = owner.Scope == ScopeKind.Global;
        if (_options.Config.ReadOnly || _options.ReadOnlyGlobalState || owner.Inherited || (global ? _options.Config.IgnoreUserConfig : _config.IsGlobalConfigOfProject(owner.Root)))
            throw new InvalidOperationException("Manage this source at its writable declaration.");
        var current = global ? _config.LoadGlobalPluginSources() : _config.LoadProjectPluginSources(owner.Root);
        if (current.Owner != owner) throw Stale();
        return current.Declarations;
    }

    private void CheckClaim(PluginSourceDeclaration declaration)
    {
        var id = declaration.PackageId;
        var local = Path.Combine(Path.GetDirectoryName(declaration.Owner.ConfigPath)!, "plugins");
        if (_options.BuiltIns.Any(builtIn => string.Equals(builtIn.Id, id, StringComparison.OrdinalIgnoreCase))
            || PluginInventory.LocalDirectories(_options.GlobalRoot, local).Any(path => string.Equals(Path.GetFileName(path), id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A local or built-in plugin already claims '{id}'.");
    }

    internal async Task<ExternalPluginPreview> PrepareAsync(PluginSourceOwner owner, IReadOnlyList<ExternalPluginSelection> selections, CancellationToken token)
    {
        var epoch = _epoch();
        var declarations = ReadOwner(owner).ToDictionary(d => d.PackageId, StringComparer.OrdinalIgnoreCase);
        var requested = selections.ToArray();
        if (requested.Length is < 1 or > 16) throw new ExternalPluginException(ExternalPluginProblem.Limit);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new HashSet<(string, string)>();
        foreach (var selection in requested)
        {
            var id = selection.Id;
            if (!PluginSourceSpec.IsValidPackageId(id) || !ids.Add(id) || !sources.Add((selection.Source.Git, selection.Source.Path))
                || declarations.TryGetValue(id, out var existing) && (existing.Spec is null || existing.PackageId != id))
                throw new InvalidOperationException("Select distinct valid plugin IDs and repository folders, using the declared spelling.");
            CheckClaim(new(owner, id, selection.Source, null));
        }
        // A batch can publish only a subset after compilation. Don't rely on a different
        // selected entry vacating a folder to make this selection legal.
        if (declarations.Values.Any(d => d.Spec is { } spec && requested.Any(s => s.Id != d.PackageId
            && s.Source.Git == spec.Git && s.Source.Path == spec.Path)))
            throw new InvalidOperationException("A selected repository folder is already declared under another ID.");

        var approvals = _state.Read();
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var staging = Path.Combine(ExternalPluginGenerations.Store(_options.GlobalRoot), "staging", ExternalPluginApproval.NewGeneration());
        var candidates = new List<Candidate>();
        var reviews = new List<ExternalPluginReview>();
        try
        {
            foreach (var selection in requested)
            {
                await RevalidateAsync(token).ConfigureAwait(false);
                if (_epoch() != epoch) throw Stale();
                var id = selection.Id;
                var existing = declarations.GetValueOrDefault(id);
                var source = selection.Source;
                var acquired = await _git.AcquireAsync(source, token).ConfigureAwait(false);
                var target = acquired.Target;
                var snapshot = acquired.Snapshot;
                if (source.Commit is null && (selection.Pin ?? (existing is null && owner.Scope == ScopeKind.Project)))
                    source = new(source.Git, source.Path, source.Branch ?? target.DefaultBranch, source.Tag, target.Commit);
                var declaration = new PluginSourceDeclaration(owner, id, source, null);
                var installation = PluginInstallation.Of(_options.GlobalRoot, declaration);
                var previous = approvals.GetValueOrDefault(installation);
                ExternalPluginSnapshot? baseline = null;
                if (previous is not null)
                {
                    try { baseline = previous.ReadInstalled(id, token); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                var next = new ExternalPluginApproval(installation, PluginApprovalSource.Of(_git, source), target.Commit,
                    source.Commit is null ? target.DefaultBranch : null, snapshot.Tree, snapshot.Digest,
                    ExternalPluginApproval.NewGeneration(), _clock.GetUtcNow());
                var staged = Path.Combine(staging, next.Generation);
                snapshot.Materialize(Path.Combine(staged, id), token);
                var edits = existing?.Spec != source;
                candidates.Add(new(declaration, selection.Source, target, previous, next, staged, edits));
                reviews.Add(new(id, source, target, snapshot.Digest, previous?.Commit, previous is not null && baseline is null,
                    snapshot.Compare(baseline, 2 * ExternalPluginSnapshot.MaxFiles), snapshot.Directives, edits));
            }
            var pending = new Pending(epoch, _clock.GetUtcNow().AddMinutes(10), owner, staging, candidates);
            Validate(pending);
            token.ThrowIfCancellationRequested();
            lock (_pending)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                foreach (var pair in _pending.Where(pair => pair.Value.Expires <= _clock.GetUtcNow()).ToArray())
                {
                    _pending.Remove(pair.Key);
                    Discard(pair.Value.Staging);
                }
                if (_pending.Count >= 16) throw new ExternalPluginException(ExternalPluginProblem.Limit);
                _pending.Add(key, pending);
            }
            return new(key, pending.Expires, owner, reviews.AsReadOnly());
        }
        catch
        {
            Discard(staging);
            throw;
        }
    }

    private void Validate(Pending pending)
    {
        if (_epoch() != pending.Epoch || _clock.GetUtcNow() >= pending.Expires) throw Stale();
        ReadOwner(pending.Owner);
        var approvals = _state.Read();
        foreach (var entry in pending.Candidates)
        {
            if (entry.Owner != PluginInstallation.Of(_options.GlobalRoot, entry.Declaration)
                || approvals.GetValueOrDefault(entry.Owner) != entry.Previous) throw Stale();
            CheckClaim(entry.Declaration);
        }
    }

    internal async Task<IReadOnlyList<ExternalPluginResult>> ApplyConfirmedAsync(string previewToken, CancellationToken token)
    {
        Pending pending;
        lock (_pending)
        {
            if (!_pending.Remove(previewToken, out pending!)) throw Stale();
        }
        try
        {
            token.ThrowIfCancellationRequested();
            _runtime.ThrowIfAgentEventSelfJoin();
            Validate(pending);
            foreach (var candidate in pending.Candidates)
            {
                await RevalidateAsync(token).ConfigureAwait(false);
                if (pending.Epoch != _epoch()) throw Stale();
                var source = candidate.Requested;
                if (source is not { Commit: not null, Tag: null, Branch: null })
                {
                    var current = await _git.WithRepositoryAsync(source, async repo =>
                        (await repo.AdvertiseAsync().ConfigureAwait(false)).Install(source), token).ConfigureAwait(false);
                    if (current != candidate.Target) throw Stale();
                }
                if (!PluginInventory.ValidGeneration(candidate.Staged, candidate.Id) || Directory.EnumerateFiles(candidate.Staged).Any()
                    || ExternalPluginSnapshot.ReadDisk(Path.Combine(candidate.Staged, candidate.Id), candidate.Next.Tree, token).Digest != candidate.Next.Digest)
                    throw Stale();
            }
            var results = new Dictionary<string, ExternalPluginResult>();
            await _runtime.ChangeExternalAsync((_, changed) => PublishAsync(pending, results, changed, token), token).ConfigureAwait(false);
            return pending.Candidates.Select(candidate => results[candidate.Id]).ToArray();
        }
        finally { Discard(pending.Staging); }
    }

    // Never open a path supplied by the page. Select bytes from the same verified snapshot as the review.
    internal ExternalPluginSnapshot ReviewSnapshot(string previewToken, string id, bool previous, CancellationToken token)
    {
        Pending pending;
        lock (_pending)
        {
            if (!_pending.TryGetValue(previewToken, out pending!)) throw Stale();
        }
        Validate(pending);
        var candidate = pending.Candidates.Single(c => c.Id == id);
        if (previous) return candidate.Previous?.ReadInstalled(id, token) ?? throw Stale();
        var snapshot = ExternalPluginSnapshot.ReadDisk(Path.Combine(candidate.Staged, id), candidate.Next.Tree, token);
        if (snapshot.Digest != candidate.Next.Digest) throw Stale();
        return snapshot;
    }

    internal void Cancel(string previewToken)
    {
        Pending? pending;
        lock (_pending) _pending.Remove(previewToken, out pending);
        if (pending is not null) Discard(pending.Staging);
    }

    public void Dispose()
    {
        lock (_pending)
        {
            _disposed = true;
            foreach (var item in _pending.Values) Discard(item.Staging);
            _pending.Clear();
        }
    }

    private static void Discard(string stage)
    {
        try { ExternalPluginGenerations.DeletePlainDirectory(stage); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
