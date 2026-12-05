using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Storage;
using CodeAlta.Orchestration.Runtime;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Owned-host storage settings and metadata measurement, and the archive policies of sessions of the user's file and of
/// the file of a project. No RPC accepts a path or deletes data.
/// </summary>
[NeoRpcService("storage", Version = 1)]
internal sealed class StorageService
{
    private readonly CodeAltaConfigStore? _config;
    private readonly ProfileStorageScanner? _scanner;
    private readonly string? _root;
    private readonly string? _epoch;
    private readonly IStartupScratchpadCleanup? _scratchpadCleanup;
    private readonly SessionRetentionService? _retention;
    private readonly ProjectCatalog? _projects;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);

    internal StorageService() { }

    internal StorageService(CatalogOptions options, string epoch) : this(options, epoch, null) { }

    internal StorageService(CatalogOptions options, string epoch, IStartupScratchpadCleanup? scratchpadCleanup)
        : this(options, epoch, scratchpadCleanup, null) { }

    internal StorageService(CatalogOptions options, string epoch, IStartupScratchpadCleanup? scratchpadCleanup,
        SessionRetentionService? retention) : this(options, epoch, scratchpadCleanup, retention, null) { }

    /// <param name="projects">The projects whose archive policies the page reads and changes; null for those of the user alone.</param>
    internal StorageService(CatalogOptions options, string epoch, IStartupScratchpadCleanup? scratchpadCleanup,
        SessionRetentionService? retention, ProjectCatalog? projects)
    {
        _projects = projects;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        _config = new(options);
        _scanner = new(options);
        _root = Path.GetFullPath(options.GlobalRoot);
        _epoch = epoch;
        _scratchpadCleanup = scratchpadCleanup;
        _retention = retention;
    }

    /// <summary>Reads global policy separately from the potentially long filesystem scan.</summary>
    [NeoRpcMethod("readSettings")]
    public async Task<StorageSettingsResponse> ReadSettingsAsync(StorageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } status) return new(status, null, null, null);
        return await Task.Run(ReadSettings, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Saves choices for the next startup; never triggers a cleanup.</summary>
    [NeoRpcMethod("saveSettings")]
    public async Task<StorageSettingsResponse> SaveSettingsAsync(StorageSaveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } status) return new(status, null, null, null);
        if (request.Settings is not { } wanted) return new("invalid_request", _root, null, "Storage settings are required.");
        var retention = new SessionRetentionSettings(wanted.RetentionEnabled, wanted.RetentionAmount, wanted.RetentionUnit);
        if (retention.GetValidationError() is { } error || retention.Enabled && !retention.TryGetCutoff(DateTimeOffset.UtcNow, out _, out error))
            return new("invalid_request", _root, null, error);
        await _settingsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    _config!.SaveGlobalStorageSettings(new(wanted.ClearScratchpadOnStartup, retention));
                    return ReadSettings();
                }
                catch (Exception exception) when (IsConfigurationFailure(exception))
                {
                    return new StorageSettingsResponse("write_failed", _root, null, "The storage configuration could not be saved.");
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _settingsGate.Release(); }
    }

    /// <summary>
    /// Reads the archive policies of sessions: those of the user's file, then those of the file of the project named,
    /// each in the order of its file.
    /// </summary>
    [NeoRpcMethod("archivePolicies")]
    public async Task<StorageArchivePoliciesResponse> ArchivePoliciesAsync(StorageArchivePoliciesRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } status) return new(status, []);
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return new(project.Status, []);
        return await Task.Run(() => ReadArchivePolicies(project.Root), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds an archive policy to the user's file (<c>Global</c>) or to the file of the project named (<c>Project</c>); a
    /// policy the file already has is not written twice.
    /// </summary>
    [NeoRpcMethod("addArchivePolicy")]
    public Task<StorageArchivePoliciesResponse> AddArchivePolicyAsync(StorageArchivePolicyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Policy is not { } wanted || !SessionArchivePolicy.TryRead(Document(wanted), out var policy, out _))
            return Task.FromResult(new StorageArchivePoliciesResponse(Refuse(request.ExpectedEpoch) ?? "invalid", []));
        return ChangeArchivePoliciesAsync(request, (root, _) => root is null ? _config!.AddGlobalSessionArchivePolicy(policy!) : _config!.AddProjectSessionArchivePolicy(root, policy!), cancellationToken);
    }

    /// <summary>
    /// Removes an archive policy from the user's file or from the file of the project named: the one written as the page
    /// shows it, at the place the page shows it or wherever a change made meanwhile left it.
    /// </summary>
    [NeoRpcMethod("removeArchivePolicy")]
    public Task<StorageArchivePoliciesResponse> RemoveArchivePolicyAsync(StorageArchivePolicyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Policy is not { } shown) return Task.FromResult(new StorageArchivePoliciesResponse(Refuse(request.ExpectedEpoch) ?? "invalid", []));
        return ChangeArchivePoliciesAsync(request, (root, index) => root is null
            ? _config!.RemoveGlobalSessionArchivePolicy(index, Document(shown))
            : _config!.RemoveProjectSessionArchivePolicy(root, index, Document(shown)), cancellationToken);
    }

    private async Task<StorageArchivePoliciesResponse> ChangeArchivePoliciesAsync(StorageArchivePolicyRequest request, Func<string?, int, SessionArchivePolicyEdit> change,
        CancellationToken cancellationToken)
    {
        if (Refuse(request.ExpectedEpoch) is { } status) return new(status, []);
        if (request.Scope is not ("Global" or "Project") || request.Scope == "Project" && request.ProjectId is null) return new("invalid", []);
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return new(project.Status, []);
        await _settingsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var edit = change(request.Scope == "Project" ? project.Root : null, request.Policy?.Index ?? -1);
                    // A policy that is there already, or gone already, is what the page asked for: it reads the list again.
                    return edit.Status == SessionArchivePolicyEdit.Full ? new StorageArchivePoliciesResponse("full", []) : ReadArchivePolicies(project.Root);
                }
                catch (InvalidDataException) { return new StorageArchivePoliciesResponse("config_invalid", []); }
                catch (Exception exception) when (IsConfigurationFailure(exception)) { return new StorageArchivePoliciesResponse("write_failed", []); }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _settingsGate.Release(); }
    }

    private StorageArchivePoliciesResponse ReadArchivePolicies(string? projectRoot)
    {
        try
        {
            var policies = _config!.LoadGlobalSessionArchivePolicyEntries().Select(static (entry, index) => Policy("Global", index, entry)).ToList();
            // A project whose file is the user's own has no policies of its own: they are listed once, as the user's.
            if (projectRoot is not null && !_config.IsGlobalConfigOfProject(projectRoot)) policies.AddRange(_config.LoadProjectSessionArchivePolicyEntries(projectRoot).Select(static (entry, index) => Policy("Project", index, entry)));
            return new("ok", policies);
        }
        // Parser exceptions can quote configuration contents. Do not send them to the renderer.
        catch (InvalidDataException) { return new("config_invalid", []); }
        catch (Exception exception) when (IsConfigurationFailure(exception)) { return new("read_failed", []); }
    }

    private async Task<(string Status, string? Root)> ResolveProjectAsync(string? projectId, CancellationToken cancellationToken)
        => projectId is null ? ("ok", null)
            : _projects is null ? ("project_unavailable", null)
            : await SettingsProjectScope.ResolveRootAsync(_projects, projectId, cancellationToken).ConfigureAwait(false);

    private static StorageArchivePolicy Policy(string scope, int index, SessionArchivePolicyEntry entry)
        => new(scope, index, entry.Document.Labels ?? [], entry.Document.Automations ?? [], entry.Document.OlderThanDays, entry.Document.KeepLast, entry.Policy is not null);

    private static CodeAltaSessionArchivePolicyDocument Document(StorageArchivePolicy policy) => new()
    {
        Labels = policy.Labels is { Count: > 0 } labels ? [.. labels] : null,
        Automations = policy.Automations is { Count: > 0 } automations ? [.. automations] : null,
        OlderThanDays = policy.OlderThanDays,
        KeepLast = policy.KeepLast,
    };

    /// <summary>Streams bounded metadata progress and a final measurement; closing it stops only this scan.</summary>
    [NeoRpcMethod("scan")]
    public NeoRpcChannel<StorageScanResponse> Scan(StorageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(ScanAsync(request, cancellationToken), DesktopJsonContext.Default.StorageScanResponse);
    }

    internal async IAsyncEnumerable<StorageScanResponse> ScanAsync(StorageRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Refuse(request.ExpectedEpoch) is { } status) { yield return new(status, null); yield break; }
        yield return new("running", null);
        using var scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var updates = Channel.CreateBounded<StorageScanResponse>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        var worker = ProduceScanAsync(updates.Writer, scanCancellation.Token);
        try
        {
            await foreach (var update in updates.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return update;
        }
        finally
        {
            await scanCancellation.CancelAsync().ConfigureAwait(false);
            await worker.ConfigureAwait(false);
        }
    }

    private async Task ProduceScanAsync(ChannelWriter<StorageScanResponse> updates, CancellationToken cancellationToken)
    {
        try
        {
            var measured = await _scanner!.ScanAsync(new ScanProgress(updates), cancellationToken).ConfigureAwait(false);
            updates.TryWrite(new("ok", new(measured.RootPath, measured.TotalBytes, measured.CompletedAt,
                measured.Categories.Select(category => new StorageCategory(category.Id, category.Bytes, category.FileCount)).ToArray(),
                measured.SkippedLinks, measured.SkippedEntries, measured.IsPartial)
            {
                OldScratchpadBytes = measured.OldScratchpadBytes, OldScratchpadFiles = measured.OldScratchpadFiles,
            })
            { ProcessedFiles = measured.ProcessedFiles, ProcessedDirectories = measured.ProcessedDirectories });
            updates.TryComplete();
        }
        catch (Exception exception) { updates.TryComplete(exception); }
    }

    private sealed class ScanProgress(ChannelWriter<StorageScanResponse> updates) : IProgress<ProfileStorageProgress>
    {
        public void Report(ProfileStorageProgress value) => updates.TryWrite(new("running", null)
        { ProcessedFiles = value.ProcessedFiles, ProcessedDirectories = value.ProcessedDirectories });
    }

    /// <summary>Replays and follows the host-owned startup operation; closing the stream never cancels cleanup.</summary>
    [NeoRpcMethod("watchMaintenance")]
    public NeoRpcChannel<StorageMaintenance> WatchMaintenance(StorageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(WatchMaintenanceAsync(request, cancellationToken), DesktopJsonContext.Default.StorageMaintenance);
    }

    internal async IAsyncEnumerable<StorageMaintenance> WatchMaintenanceAsync(StorageRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Refuse(request.ExpectedEpoch) is not null || _scratchpadCleanup is null) yield break;
        // Only the latest state matters. Subscribe replays atomically, closing the read/subscribe race.
        var snapshots = Channel.CreateBounded<ScratchpadCleanupSnapshot>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        using var subscription = _scratchpadCleanup.Subscribe(snapshot => snapshots.Writer.TryWrite(snapshot));
        await foreach (var snapshot in snapshots.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return new(snapshot.State.ToString().ToLowerInvariant(), snapshot.RemovedFiles,
                snapshot.RemovedDirectories, snapshot.SkippedEntries, snapshot.Reasons, snapshot.StartedAt, snapshot.CompletedAt)
            { ProcessedFiles = snapshot.ProcessedFiles, ProcessedDirectories = snapshot.ProcessedDirectories, RemovedBytes = snapshot.RemovedBytes };
    }

    /// <summary>Replays and follows retention outcomes without starting, retrying or canceling the host pass.</summary>
    [NeoRpcMethod("watchRetention")]
    public NeoRpcChannel<StorageRetentionMaintenance> WatchRetention(StorageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(WatchRetentionAsync(request, cancellationToken), DesktopJsonContext.Default.StorageRetentionMaintenance);
    }

    internal async IAsyncEnumerable<StorageRetentionMaintenance> WatchRetentionAsync(StorageRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Refuse(request.ExpectedEpoch) is not null || _retention is null) yield break;
        // Callbacks cannot block the worker. Each window holds only the latest bounded snapshot.
        var snapshots = Channel.CreateBounded<SessionRetentionStatus>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        using var subscription = _retention.Subscribe(snapshot => snapshots.Writer.TryWrite(snapshot));
        await foreach (var snapshot in snapshots.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return new(snapshot.State, snapshot.Examined, snapshot.Deleted, snapshot.Skipped, snapshot.Reason)
            { Total = snapshot.Total, FreedBytes = snapshot.FreedBytes };
    }

    private StorageSettingsResponse ReadSettings()
    {
        try
        {
            var settings = _config!.LoadGlobalStorageSettings();
            return new("ok", _root, new(settings.ClearScratchpadOnStartup, settings.SessionRetention.Enabled,
                settings.SessionRetention.Amount, settings.SessionRetention.Unit), null);
        }
        catch (Exception exception) when (IsConfigurationFailure(exception))
        {
            // Parser/provider exceptions can quote configuration contents. Do not send them to the renderer.
            return new("read_failed", _root, null, "The storage configuration could not be read. Automatic cleanup is skipped until it is valid.");
        }
    }

    private string? Refuse(string? epoch) => _config is null ? "unavailable" : epoch == _epoch ? null : "stale_epoch";
    private static bool IsConfigurationFailure(Exception exception)
        => exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException;
}

internal sealed record StorageRequest(string? ExpectedEpoch);
internal sealed record StoragePreferences(bool ClearScratchpadOnStartup, bool RetentionEnabled, int RetentionAmount, string RetentionUnit);
internal sealed record StorageSettingsResponse(string Status, string? RootPath, StoragePreferences? Settings, string? Error);
internal sealed record StorageSaveRequest(string? ExpectedEpoch, StoragePreferences? Settings);

/// <summary>Asks for the archive policies of the user's file and of the file of a project.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project whose policies are listed after those of the user; null for those of the user alone.</param>
internal sealed record StorageArchivePoliciesRequest(string? ExpectedEpoch, string? ProjectId);

/// <summary>One archive policy as its file writes it.</summary>
/// <param name="Scope"><c>Global</c> for the user's file, <c>Project</c> for the file of the project.</param>
/// <param name="Index">Its place in its file, from 0.</param>
/// <param name="Labels">The ids of the labels for sessions whose sessions it archives.</param>
/// <param name="Automations">The automations whose runs it archives, by their name or their id.</param>
/// <param name="OlderThanDays">The days of inactivity after which a session is archived; null for no age.</param>
/// <param name="KeepLast">How many of the most recent sessions are kept; null for no such number.</param>
/// <param name="Applied">False for a policy the file writes that is not applied.</param>
internal sealed record StorageArchivePolicy(string Scope, int Index, IReadOnlyList<string> Labels, IReadOnlyList<string> Automations, int? OlderThanDays, int? KeepLast,
    bool Applied);

/// <summary>The archive policies now, or why they were not read or changed.</summary>
/// <param name="Status">
/// <c>ok</c>; <c>invalid</c> for a policy that names no session or no time; <c>full</c> for a file that holds as many policies as
/// are read; <c>config_invalid</c>, <c>read_failed</c> or <c>write_failed</c> for the file; else the refusal of the project.
/// </param>
/// <param name="Policies">The policies of the user's file, then those of the project.</param>
internal sealed record StorageArchivePoliciesResponse(string Status, IReadOnlyList<StorageArchivePolicy> Policies);

/// <summary>Asks to add or to remove an archive policy.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project the page shows; null for none.</param>
/// <param name="Scope"><c>Global</c> for the user's file, <c>Project</c> for the file of the project.</param>
/// <param name="Policy">The policy to add, or the one to remove as the page shows it.</param>
internal sealed record StorageArchivePolicyRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, StorageArchivePolicy? Policy);
internal sealed record StorageCategory(string Id,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long Bytes,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long FileCount);
internal sealed record StorageMeasurement(string RootPath,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long TotalBytes,
    DateTimeOffset CompletedAt, IReadOnlyList<StorageCategory> Categories,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long SkippedLinks,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long SkippedEntries,
    bool IsPartial)
{
    /// <summary>Gets the bytes of scratchpad files old enough for startup cleanup by creation and last write.</summary>
    [NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))]
    public long OldScratchpadBytes { get; init; }

    /// <summary>Gets the number of those files.</summary>
    [NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))]
    public long OldScratchpadFiles { get; init; }
}
internal sealed record StorageScanResponse(string Status, StorageMeasurement? Snapshot)
{
    [NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))]
    public long ProcessedFiles { get; init; }
    [NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))]
    public long ProcessedDirectories { get; init; }
}
internal sealed record StorageMaintenance(string State,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long RemovedFiles,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long RemovedDirectories,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long SkippedEntries,
    IReadOnlyList<string> Reasons, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt)
{
    [NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))]
    public long ProcessedFiles { get; init; }
    [NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))]
    public long ProcessedDirectories { get; init; }
    /// <summary>Gets the bytes of the files removed so far.</summary>
    [NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))]
    public long RemovedBytes { get; init; }
}
internal sealed record StorageRetentionMaintenance(string State, int Examined, int Deleted, int Skipped, string? Reason)
{
    /// <summary>Gets the number of sessions the pass checks, zero until it has listed them.</summary>
    public int Total { get; init; }
    /// <summary>Gets the bytes the pass removed so far.</summary>
    [NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))]
    public long FreedBytes { get; init; }
}
