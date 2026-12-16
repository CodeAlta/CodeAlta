using System.Text;
using CodeAlta.Catalog;
using CodeAlta.Credentials;
using CodeAlta.LiveTool;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

internal sealed record PluginsGitInfo(string Key, string Owner, string? Generation, string? Package, string Admission,
    string? Repo, string? Path, string? Selector, string? Commit, string? Installed, string? Latest, string? LatestTag,
    string Update, string? Reason, string? CheckedAt, IReadOnlyList<string> Actions);
internal sealed record PluginsGitSelection(string Id, string? Key = null, string? Path = null, string? Target = null);
internal sealed record PluginsGitRequest(string? ExpectedEpoch, string? ProjectId, string Operation, string? Scope = null,
    IReadOnlyList<PluginsGitSelection>? Selection = null, string? Token = null, string? Repo = null, string? Branch = null,
    string? Tag = null, string? Commit = null, bool? Pin = null, string? File = null, bool Previous = false);
internal sealed record PluginsGitCandidate(string Id, string Path, string Commit);
internal sealed record PluginsGitChange(string Id, string Repo, string Path, string? Branch, string? Tag, string? Pin,
    string? Previous, string? PreviousTag, string? Commit, bool EditsConfig, bool BaselineUnavailable,
    int Added, int Removed, int Changed, IReadOnlyList<string> Files, IReadOnlyList<string> Directives);
internal sealed record PluginsGitReview(string Token, string? ProjectId, string Operation, string Owner,
    IReadOnlyList<PluginsGitChange> Changes, int Sessions);
internal sealed record PluginsGitOutcome(string Id, string Status, string? Reason = null, string? Owner = null, bool RunningPrevious = false);
internal sealed record PluginsGitResponse(string Status, string? Token = null, IReadOnlyList<PluginsGitCandidate>? Candidates = null,
    PluginsGitReview? Review = null, IReadOnlyList<PluginsGitOutcome>? Outcomes = null, string? Reason = null,
    IReadOnlyList<string>? Files = null, string? Text = null);

internal sealed partial class PluginsService
{
    private sealed record Inspection(string Token, string? ProjectId, PluginSourceOwner Owner, PluginSourceSpec Source,
        IReadOnlyList<ExternalPluginCandidate> Candidates, DateTimeOffset Expires);

    private sealed record Review(PluginsGitReview View, PluginSourceOwner Owner, DateTimeOffset Expires,
        ExternalPluginManager Manager, string[] Affected, PluginGitRequest? Caller, CancellationToken CallerToken, string? RevokedGeneration)
    {
        internal TaskCompletionSource<PluginGitReply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal IUserPresenceVerifier? Verifier { get; init; }
    internal Func<string, bool>? ShowReview { get; init; }
    internal Action? Notify { get; init; }
    private volatile bool _closed;
    private Inspection? _inspection;
    private Review? _review;

    private bool CanManage => !_closed && ExternalPluginManager.CanManage(_runtime);

    private static string Key(PluginInventoryEntry entry)
        => $"{entry.Root.Scope}:{entry.Origin.OwnerRoot}:{entry.PackageId}:{entry.Origin.Generation}:{entry.Declaration?.Owner.Revision}";

    private static bool MatchesKey(PluginInventoryEntry entry, string? key) => Key(entry) == key;

    private IReadOnlyList<PluginCheckRow> GitRows(PluginProjectContext? project)
    {
        if (_runtime?.StartOptions is null) return [];
        using var manager = new ExternalPluginManager(_runtime, static () => 0, static () => false);
        return manager.ReadCached(project, static _ => true);
    }

    private PluginsGitInfo GitInfo(PluginInventoryEntry entry, PluginCheckRow? row, PluginPackageStatus? status)
    {
        var declaration = entry.Declaration!;
        var spec = declaration.Spec;
        var actions = new List<string>();
        if (row is not null && CanManage)
        {
            if (row.CanCheck) actions.Add("check");
            if (row.CanUpgrade) actions.Add("upgrade");
            if (spec is not null && entry.Admission is ExternalPluginAdmission.ApprovalRequired or ExternalPluginAdmission.Modified
                or ExternalPluginAdmission.ConfiguredRevisionChanged or ExternalPluginAdmission.Interrupted) actions.Add("approve");
            if (!entry.Root.Inherited)
            {
                actions.Add("remove");
                if (row.Approval is not null) actions.Add("forget");
                if (entry.Package is not null)
                {
                    actions.Add("enable");
                    if (status is not null) actions.Add("reload");
                }
            }
        }
        if (row?.Approval is not null && entry.Admission == ExternalPluginAdmission.Verified) actions.Add("source");
        return new(Key(entry), declaration.Owner.ConfigPath, entry.Origin.Generation, entry.Package is { } package ? PluginFolder.JoinKey(package) : null,
            row?.Admission ?? (entry.Admission == ExternalPluginAdmission.None ? "Invalid" : entry.Admission.ToString()),
            spec?.Git, spec?.Path, spec?.Tag ?? spec?.Branch, spec?.Commit, row?.Approval?.Commit, row?.Result?.Target, row?.Result?.Tag,
            row?.Update ?? "Unchecked", row?.Reason, row?.CheckedAt?.ToString("O"), actions);
    }

    // Match the exact registered contribution objects, not a provider type name or a plugin's self-reported ID.
    private IReadOnlyList<string> Providers(string? id, string? scope, string? key, SourcePluginPackage? package = null)
    {
        if (_runtime is null || ProviderTypes is null) return [];
        var keys = _runtime.ActivePlugins.Where(p =>
        {
            if (package is not null) return package.Matches(p.SourcePackage);
            if (p.SourcePackage is not { } source)
                return key is null && scope is null or "BuiltIn" && (id is null ||
                    string.Equals(PluginContributionRegistry.PluginIdOf(p.Descriptor.RuntimeKey, null), id, StringComparison.OrdinalIgnoreCase));
            // One package can expose several different plugin IDs. Match its package, not the inner ID.
            if (id is not null && !string.Equals(source.PackageId, id, StringComparison.OrdinalIgnoreCase)) return false;
            if (scope is not null && (scope == InheritedScope ? !source.Root.Inherited : source.Root.Scope.ToString() != scope)) return false;
            return key is null || source.Origin.Kind == PluginOriginKind.External && key.StartsWith(
                $"{source.Root.Scope}:{source.Origin.OwnerRoot}:{source.PackageId}:{source.Origin.Generation}:", StringComparison.Ordinal);
        }).Select(p => p.Descriptor.RuntimeKey).ToHashSet(StringComparer.Ordinal);
        var registrations = _runtime.Registry.GetSnapshot().Where(r => keys.Contains(r.Handle.PluginRuntimeKey));
        return ProviderTypes.GetProvidersOf(registrations.Select(r => r.Contribution).OfType<PluginModelProviderContribution>());
    }

    private string[] Running(IEnumerable<string> providers)
    {
        var keys = providers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (keys.Count == 0) return [];
        return (Sessions?.Invoke() ?? []).Where(s => s.Running && s.ProviderKey is { } key && keys.Contains(key))
            .Select(s => $"{s.SessionId}:{s.ProviderKey}").Order(StringComparer.Ordinal).ToArray();
    }

    internal bool WouldInterrupt(SourcePluginPackage? package) => Running(Providers(null, null, null, package)).Length > 0;

    private bool AffectsStartup(string? root)
        => root is null || _runtime?.StartOptions?.ProjectContext is { } project && (SameDirectory(project.ProjectPath, root)
            || project.InheritedRoots.Any(path => SameDirectory(path, root)));

    private readonly record struct ConfirmationRefusal(string Status, string? Reason = null);

    private async Task<(ConfirmationRefusal? Refusal, Func<SourcePluginPackage?, bool>? RefuseStop)> ProtectAsync(
        string id, string? scope, string? root, CancellationToken token, Func<bool> stillCurrent)
    {
        if (scope == "Project" && !AffectsStartup(root)) return default;
        var affected = Running(Providers(id, scope, null));
        if (affected.Length > 0)
        {
            if (await ConfirmAsync($"Stop {affected.Length} running provider session(s) for plugin {id}?", token).ConfigureAwait(false) is { } refusal)
                return (refusal, null);
            if (!stillCurrent() || !affected.SequenceEqual(Running(Providers(id, scope, null)))) return (new ConfirmationRefusal("stale"), null);
        }

        // Re-evaluate the exact activation after waiting for the change gate and after any compilation.
        return (null, package => Running(Providers(id, package is null ? "BuiltIn" : scope, null, package))
            .Any(session => !affected.Contains(session, StringComparer.Ordinal)));
    }

    private async Task<PluginsVerification> CheckVerificationAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closed) return new(false, null);
        if (Verifier is null) return new(false, UserPresenceAvailability.None.Reason);
        try
        {
            var availability = await Verifier.GetAvailabilityAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return _closed ? new(false, null) : new(availability.Available, availability.Available ? null : availability.Reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return new(false, null);
        }
    }

    private async Task<ConfirmationRefusal?> ConfirmAsync(string message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var availability = await CheckVerificationAsync(token).ConfigureAwait(false);
            if (!availability.Available) return new("unavailable", availability.Reason);
            var answer = await Verifier!.VerifyAsync(message, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (answer == UserPresenceResult.Verified && !_closed) return null;
            if (answer == UserPresenceResult.Unavailable)
            {
                var refreshed = await CheckVerificationAsync(token).ConfigureAwait(false);
                return new("unavailable", refreshed.Reason);
            }

            return new("declined");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return new("unavailable");
        }
    }

    private PluginSourceOwner Owner(SettingsProjectScope.Resolution project, string? scope)
        => scope switch
        {
            "Global" when !_projects!.Options.Config.IgnoreUserConfig => _store!.LoadGlobalPluginSources().Owner,
            "Project" when project.Root is { } root && !_store!.IsGlobalConfigOfProject(root) => _store.LoadProjectPluginSources(root).Owner,
            _ => throw new ArgumentException("Select a writable scope."),
        };

    private string[] Affected(PluginSourceOwner owner, IEnumerable<string> ids)
        => !AffectsStartup(owner.Scope == ScopeKind.Global ? null : owner.Root) ? []
            : Running(ids.SelectMany(id => Providers(id, owner.Scope.ToString(), null)));

    private Review? CurrentReview()
    {
        var current = Volatile.Read(ref _review);
        if (current is null || current.Expires > DateTimeOffset.UtcNow && !current.CallerToken.IsCancellationRequested) return current;
        Drop(current, "stale");
        return null;
    }

    private PluginsGitReview? LiveReview() => CurrentReview() is { Caller: not null } current ? current.View : null;

    private void Drop(Review pending, string status)
    {
        if (Interlocked.CompareExchange(ref _review, null, pending) != pending) return;
        pending.Manager.Dispose();
        pending.Completion.TrySetResult(new(status, true));
    }

    internal void CloseReviews()
    {
        _closed = true;
        if (CurrentReview() is { } pending) Drop(pending, "unavailable");
    }

    internal PluginsGitResponse Failure(Exception ex, bool stale = false) => ex switch
    {
        ExternalPluginException { Problem: ExternalPluginProblem.TargetChanged } => new("stale"),
        ExternalPluginException problem => new("failed", Reason: problem.Problem.ToString()),
        ArgumentException => new("invalid"),
        UnauthorizedAccessException when !CanManage => new("unavailable"),
        UnauthorizedAccessException when stale => new("stale"),
        UnauthorizedAccessException => new("failed", Reason: "AccessDenied"),
        _ => new("failed"),
    };

    [NeoRpcMethod("git", TimeoutMilliseconds = 600_000)]
    public async Task<PluginsGitResponse> GitAsync(PluginsGitRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_projects is null || _runtime?.StartOptions is null || _closed) return new("unavailable");
        if (request.ExpectedEpoch != _epoch) return new("stale_epoch");
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (request.Operation is "apply" or "cancel" or "file")
                return await FinishAsync(request, cancellationToken).ConfigureAwait(false);
            var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, cancellationToken).ConfigureAwait(false);
            if (project.Status != "ok") return new(project.Status);
            if (!CanManage && request.Operation != "source") return new("unavailable");
            if (request.Operation == "availability")
            {
                var availability = await CheckVerificationAsync(cancellationToken).ConfigureAwait(false);
                return availability.Available ? new("ok") : new("unavailable", Reason: availability.Reason);
            }
            if (request.Operation == "inspect")
            {
                var owner = Owner(project, request.Scope);
                if (new[] { request.Branch, request.Tag, request.Commit }.Count(s => s is not null) > 1) return new("invalid");
                var spec = new PluginSourceSpec(request.Repo!, null, request.Branch, request.Tag, request.Commit);
                if (await ContactAsync(spec, cancellationToken).ConfigureAwait(false) is { } refusal) return new(refusal.Status, Reason: refusal.Reason);
                Task<bool> Current() => ScopeCurrentAsync(project, cancellationToken);
                if (!await Current().ConfigureAwait(false) || Owner(project, request.Scope) != owner) return new("stale");
                using var manager = Manager(cancellationToken, stillAllowed: Current);
                var candidates = await manager.InspectAsync(spec, true, cancellationToken).ConfigureAwait(false);
                if (Owner(project, request.Scope) != owner) return new("stale");
                var inspection = new Inspection(Guid.NewGuid().ToString("N"), request.ProjectId, owner, spec, candidates, DateTimeOffset.UtcNow.AddMinutes(10));
                Volatile.Write(ref _inspection, inspection);
                return new("ok", inspection.Token, [.. candidates.Select(c => new PluginsGitCandidate(c.SuggestedId, c.Path, c.Target.Commit))]);
            }
            return await PrepareAsync(request, project, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(ex);
        }
    }

    private async Task<bool> ScopeCurrentAsync(SettingsProjectScope.Resolution project, CancellationToken token)
    {
        if (!CanManage) return false;
        if (project.Project is null) return true;
        var current = await SettingsProjectScope.ResolveAsync(_projects!, project.Project.Id, token).ConfigureAwait(false);
        return current.Status == "ok" && current.Root == project.Root
            && ProjectResourceRoots.Inherited(current.Project).SequenceEqual(ProjectResourceRoots.Inherited(project.Project));
    }

    private ExternalPluginManager Manager(CancellationToken token, Func<bool>? allowed = null, Func<Task<bool>>? stillAllowed = null)
        => new(_runtime!, () => _closed ? 1 : 0, () => CanManage && !token.IsCancellationRequested && (allowed?.Invoke() ?? true))
        {
            StillAllowed = stillAllowed,
        };

    private Task<ConfirmationRefusal?> ContactAsync(PluginSourceSpec spec, CancellationToken token)
        => ConfirmAsync($"Contact Git repository {spec.Git} to inspect external plugins?", token);

    internal async Task<PluginGitReply> RequestReviewAsync(PluginGitRequest caller, CancellationToken token)
    {
        if (!CanManage || ShowReview is null || !await caller.StillAllowed().ConfigureAwait(false)) return new("unavailable");
        if (Verifier is null) return new("unavailable", Reason: UserPresenceAvailability.None.Reason);
        var project = await SettingsProjectScope.ResolveAsync(_projects!, caller.Project, token).ConfigureAwait(false);
        if (project.Status != "ok") return new("stale");
        try
        {
            if (caller.Source is { } source)
            {
                if (await ContactAsync(source, token).ConfigureAwait(false) is { } refusal) return new(refusal.Status, Reason: refusal.Reason);
                if (!await caller.StillAllowed().ConfigureAwait(false)) return new("stale");
                if (caller.Verb == "inspect")
                {
                    using var manager = Manager(token, stillAllowed: caller.StillAllowed);
                    return new("ok", Candidates: await manager.InspectAsync(source, caller.Discover, token).ConfigureAwait(false));
                }
            }
            var request = new PluginsGitRequest(_epoch, caller.Project, caller.Verb, caller.Global ? "Global" : "Project",
                [.. caller.Ids.Select(id => new PluginsGitSelection(id))]);
            var result = await PrepareAsync(request, project, caller, token).ConfigureAwait(false);
            if (result.Review is null) return new(result.Status, Reason: result.Reason);
            if (CurrentReview() is not { } pending || pending.View != result.Review) return new("stale");
            try
            {
                token.ThrowIfCancellationRequested();
                if (_closed || !ShowReview(caller.Session)) return new("unavailable");
                Notify?.Invoke();
                return await pending.Completion.Task.WaitAsync(TimeSpan.FromMinutes(10), token).ConfigureAwait(false);
            }
            catch (TimeoutException) { return new("stale", true); }
            finally
            {
                Drop(pending, "stale");
                Notify?.Invoke();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            var failure = Failure(ex);
            return new(failure.Status, Reason: failure.Reason);
        }
    }

    private async Task<PluginsGitResponse> PrepareAsync(PluginsGitRequest request, SettingsProjectScope.Resolution project,
        PluginGitRequest? caller, CancellationToken token)
    {
        var operation = request.Operation;
        if (request.Selection is not { Count: > 0 } selected || selected.Count > (operation == "check" ? MaximumPlugins : 16)
            || selected.Any(s => s is null || !PluginSourceSpec.IsValidPackageId(s.Id))) return new("invalid");
        var context = InventoryOptions(project.Project).ProjectContext;
        var rows = new List<PluginCheckRow>();
        var choices = new List<ExternalPluginSelection>();
        var targets = new Dictionary<string, string>();
        PluginSourceOwner owner;
        if (operation == "add")
        {
            owner = Owner(project, request.Scope);
            var inspection = Volatile.Read(ref _inspection);
            if (caller is null && (inspection is null || inspection.Token != request.Token || inspection.Owner != owner
                || inspection.ProjectId != request.ProjectId || inspection.Expires <= DateTimeOffset.UtcNow)) return new("stale");
            var spec = caller?.Source ?? inspection!.Source;
            var inventory = PluginInventory.Resolve(InventoryOptions(project.Project));
            foreach (var item in selected)
            {
                if (inventory.Find(request.Scope == "Global" ? PluginScope.Global : PluginScope.Project, item.Id) is not null) return new("exists");
                if (caller is null)
                {
                    var match = inspection!.Candidates.SingleOrDefault(c => c.Path == item.Path && c.Target.Commit == item.Target);
                    if (match is null) return new("stale");
                    targets.Add(item.Id, match.Target.Commit);
                }
                choices.Add(new(item.Id, new(spec.Git, caller is null ? item.Path : spec.Path, spec.Branch, spec.Tag, spec.Commit), request.Pin));
            }
        }
        else
        {
            var listing = await ListInventoryAsync(new(_epoch, request.ProjectId), token).ConfigureAwait(false);
            if (listing.Status != "ok") return new(listing.Status);
            var checks = GitRows(context);
            foreach (var item in selected)
            {
                var listed = listing.Plugins.SingleOrDefault(p => p.Id == item.Id && p.Git is not null
                    && (caller is null ? p.Git.Key == item.Key : p.Scope == request.Scope));
                if (listed?.Git is not { } info || !info.Actions.Contains(operation)
                    || checks.SingleOrDefault(row => MatchesKey(row.Entry, info.Key)) is not { } current || rows.Contains(current)) return new("stale");
                rows.Add(current);
            }
            if (operation == "check")
            {
                using var checker = Manager(token, stillAllowed: () => ScopeCurrentAsync(project, token));
                var results = await checker.CheckUpdatesAsync(context, entry => rows.Any(row => row.Entry.Declaration == entry.Declaration
                    && row.Entry.Origin == entry.Origin), token).ConfigureAwait(false);
                if (results.Count != rows.Count) return new("stale");
                return new("ok", Outcomes: [.. results.Select(r => new PluginsGitOutcome(r.Entry.PackageId, r.Update, r.Reason,
                    r.Entry.Declaration!.Owner.ConfigPath))]);
            }
            var first = rows[0];
            if (operation == "source" && rows.Count == 1 && first.Approval is { } approved)
                return ReadFile(approved.ReadInstalled(first.Entry.PackageId, token), request.File);
            if (operation is not ("approve" or "upgrade" or "remove" or "forget") || operation != "upgrade" && rows.Count != 1) return new("invalid");
            var claim = first.Entry.Declaration!;
            if (rows.Any(row => row.Entry.Declaration!.Owner != claim.Owner)) return new("invalid");
            // An inherited source can only be approved unchanged, using the revision of the actual declaring file.
            owner = claim.Owner.Inherited ? _store!.LoadProjectPluginSources(claim.Owner.Root).Owner : claim.Owner;
            if (owner.Revision != claim.Owner.Revision || claim.Owner.Inherited && operation != "approve") return new("stale");
            if (operation == "approve")
            {
                if (await ContactAsync(claim.Spec!, token).ConfigureAwait(false) is { } refusal) return new(refusal.Status, Reason: refusal.Reason);
                choices.Add(new(claim.PackageId, claim.Spec!, false));
            }
            else if (operation == "upgrade")
            {
                for (var index = 0; index < rows.Count; index++)
                {
                    var row = rows[index];
                    if (!row.CanUpgrade || caller is null && row.Result!.Target != selected[index].Target) return new("stale");
                    choices.Add(row.Upgrade());
                    targets.Add(row.Entry.PackageId, row.Result!.Target!);
                }
            }
        }
        if (CurrentReview() is not null) return new("busy");
        var verification = await CheckVerificationAsync(token).ConfigureAwait(false);
        if (!verification.Available) return new("unavailable", Reason: verification.Reason);
        var ids = selected.Select(s => s.Id).ToArray();
        var affected = Affected(owner, ids);
        var callerToken = caller is null ? CancellationToken.None : token;
        async Task<bool> StillSelected()
        {
            if (caller is not null && !await caller.StillAllowed().ConfigureAwait(false)) return false;
            if (!await ScopeCurrentAsync(project, callerToken).ConfigureAwait(false)) return false;
            if (owner.Scope != ScopeKind.Project || owner.Root == project.Root) return true;
            // A new child claim can shadow an inherited declaration without changing the owner's file.
            var visible = PluginInventory.Resolve(InventoryOptions(project.Project) with { SafeMode = true });
            return rows.All(row => visible.Find(PluginScope.Project, row.Entry.PackageId)?.Declaration == row.Entry.Declaration);
        }
        var manager = Manager(callerToken, () => affected.SequenceEqual(Affected(owner, ids)), StillSelected);
        var retained = false;
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var expires = DateTimeOffset.UtcNow.AddMinutes(10);
            var changes = new List<PluginsGitChange>();
            if (operation is "remove" or "forget")
            {
                var row = rows.Single();
                var spec = row.Entry.Declaration!.Spec;
                changes.Add(new(row.Entry.PackageId, spec?.Git ?? "", spec?.Path ?? "", spec?.Branch, spec?.Tag, spec?.Commit,
                    row.Approval?.Commit, spec?.Tag, null, operation == "remove", false, 0, 0, 0, [], []));
            }
            else
            {
                var preview = await manager.PrepareAsync(owner, choices, token).ConfigureAwait(false);
                key = preview.Token;
                expires = preview.Expires;
                foreach (var entry in preview.Entries)
                {
                    if (entry.Target.TagMismatch || targets.TryGetValue(entry.Id, out var target) && target != entry.Target.Commit
                        || operation == "approve" && entry.EditsConfig) return new("stale");
                    var old = rows.FirstOrDefault(r => r.Entry.PackageId == entry.Id);
                    changes.Add(new(entry.Id, entry.Source.Git, entry.Source.Path, entry.Source.Branch, entry.Source.Tag, entry.Source.Commit,
                        entry.PreviousCommit, old?.Approval?.Source.Tag, entry.Target.Commit, entry.EditsConfig, entry.BaselineUnavailable,
                        entry.Delta.Added, entry.Delta.Removed, entry.Delta.Changed, entry.Delta.Paths, entry.Directives));
                }
            }
            if (!await StillSelected().ConfigureAwait(false)) return new("stale");
            token.ThrowIfCancellationRequested();
            var view = new PluginsGitReview(key, request.ProjectId, operation, owner.ConfigPath, changes, affected.Length);
            var review = new Review(view, owner, expires, manager, affected, caller, callerToken,
                operation is "remove" or "forget" ? rows.Single().Approval?.Generation : null);
            if (Interlocked.CompareExchange(ref _review, review, null) is not null) return new("busy");
            retained = true;
            if (_closed || token.IsCancellationRequested)
            {
                Drop(review, "stale");
                token.ThrowIfCancellationRequested();
                return new("unavailable");
            }
            return new("ok", Review: view);
        }
        catch (UnauthorizedAccessException ex)
        {
            token.ThrowIfCancellationRequested();
            return Failure(ex, stale: !affected.SequenceEqual(Affected(owner, ids)));
        }
        finally { if (!retained) manager.Dispose(); }
    }

    private async Task<PluginsGitResponse> FinishAsync(PluginsGitRequest request, CancellationToken token)
    {
        var pending = CurrentReview();
        if (pending is null || pending.View.Token != request.Token || request.ProjectId != pending.View.ProjectId) return new("stale");
        if (request.Operation == "cancel")
        {
            Drop(pending, "declined");
            return new("declined");
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, pending.CallerToken);
        token = linked.Token;
        async Task<bool> Current()
        {
            token.ThrowIfCancellationRequested();
            if (pending.Expires <= DateTimeOffset.UtcNow || pending.Manager.StillAllowed is not { } allowed
                || !await allowed().ConfigureAwait(false)) return false;
            var owner = pending.Owner;
            if (pending.View.Operation is "remove" or "forget")
            {
                var project = await SettingsProjectScope.ResolveAsync(_projects!, request.ProjectId, token).ConfigureAwait(false);
                if (project.Status != "ok") return false;
                var change = pending.View.Changes.Single();
                var current = GitRows(InventoryOptions(project.Project).ProjectContext).SingleOrDefault(r =>
                    r.Entry.PackageId == change.Id && r.Entry.Declaration?.Owner == owner);
                if (current is null || current.Approval?.Commit != change.Previous || current.Approval?.Generation != pending.RevokedGeneration) return false;
            }
            return pending.Affected.SequenceEqual(Affected(owner, pending.View.Changes.Select(c => c.Id)));
        }
        if (request.Operation == "file")
        {
            if (!await Current().ConfigureAwait(false) || request.Selection is not { Count: 1 } selection) return new("stale");
            return ReadFile(pending.Manager.ReviewSnapshot(request.Token!, selection[0].Id, request.Previous, token), request.File);
        }
        // Claim once, before the challenge. No gate is held while a person reviews, Git runs or the host builds.
        if (Interlocked.CompareExchange(ref _review, null, pending) != pending) return new("stale");
        var reply = new PluginGitReply("failed", true);
        try
        {
            var view = pending.View;
            if (!await Current().ConfigureAwait(false))
            {
                reply = new("stale", true);
                return new(reply.Status);
            }
            var action = view.Operation switch { "forget" => "Forget approval", "remove" => "Remove source", "upgrade" => "Upgrade", _ => "Install" };
            var message = $"{action} in {view.Owner}: " + string.Join("; ", view.Changes.Select(c =>
                $"{c.Id} · {c.Repo} · {c.Path} · {c.Previous} → {c.Commit}"));
            if (view.Operation is not ("remove" or "forget")) message = "External plugin: builds and runs with your permissions, outside the sandbox. " + message;
            if (view.Sessions > 0) message += $" Stop {view.Sessions} running provider session(s).";
            var refusal = await ConfirmAsync(message, token).ConfigureAwait(false);
            if (refusal is not null || !await Current().ConfigureAwait(false))
            {
                var status = refusal?.Status ?? "stale";
                var reason = refusal?.Reason;
                reply = new(status, true, Reason: reason);
                return new(status, Reason: reason);
            }
            IReadOnlyList<ExternalPluginResult> results = view.Operation switch
            {
                "remove" => [await pending.Manager.RemoveSourceAsync(pending.Owner, view.Changes.Single().Id, token).ConfigureAwait(false)],
                "forget" => [await pending.Manager.ForgetApprovalAsync(pending.Owner, view.Changes.Single().Id, token).ConfigureAwait(false)],
                _ => await pending.Manager.ApplyConfirmedAsync(view.Token, token).ConfigureAwait(false),
            };
            var failed = results.Count(r => r.Outcome is ExternalPluginOutcome.BuildFailed or ExternalPluginOutcome.StartFailed
                or ExternalPluginOutcome.RevocationIncomplete or ExternalPluginOutcome.Interrupted);
            reply = new(failed == 0 ? "applied" : failed == results.Count ? "failed" : "partial", true, Results: results);
            Notify?.Invoke();
            return new(reply.Status, Outcomes: [.. results.Select(r => new PluginsGitOutcome(r.Id, r.Outcome.ToString(), r.Warning,
                view.Owner, r.Outcome == ExternalPluginOutcome.BuildFailed && r.PreviousGeneration is { } generation
                    && _runtime!.ActivePlugins.Any(p => p.SourcePackage?.Origin.Generation == generation)))]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            var stale = ex is UnauthorizedAccessException && !pending.Affected.SequenceEqual(Affected(pending.Owner, pending.View.Changes.Select(c => c.Id)));
            var result = Failure(ex, stale);
            reply = new(result.Status, true, Reason: result.Reason);
            return result;
        }
        finally
        {
            pending.Manager.Dispose();
            pending.Completion.TrySetResult(reply);
        }
    }

    private static PluginsGitResponse ReadFile(ExternalPluginSnapshot snapshot, string? file)
    {
        if (file is null) return new("ok", Files: [.. snapshot.Names]);
        if (!snapshot.Names.Contains(file, StringComparer.Ordinal)) return new("unknown");
        var bytes = snapshot.Content(file).Span;
        if (bytes.Length > 256 * 1024 || bytes.Contains((byte)0)) return new("binary");
        return new("ok", Text: Encoding.UTF8.GetString(bytes));
    }
}
