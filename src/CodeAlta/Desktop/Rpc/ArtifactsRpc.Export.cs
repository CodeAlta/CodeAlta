using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Plugins.Abstractions;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>
/// An artifact leaves from its tab: packed, or exported to a format, to a file the person chooses; or kept in a place of
/// a store the person connected.
/// </content>
internal sealed partial class ArtifactsService
{
    /// <summary>The id of the format that packs an artifact as it is, when no running plugin brings one that does.</summary>
    internal const string PackFormat = "artifact";

    /// <summary>The most findings a person is shown, and can let leave: more is not something one reads.</summary>
    internal const int MaximumShownFindings = 500;

    /// <summary>The most places of stores a tab is given, and the most revisions it lists.</summary>
    internal const int MaximumShownPlaces = 100, MaximumShownRevisions = 50;

    // The export of each view that waits for the decision of the person: one at a time for a view.
    private readonly Dictionary<string, PendingExport> _exports = new(StringComparer.Ordinal);

    // Exported files written by this window, keyed by view token: exportReveal and exportOpen only ever operate on these paths.
    private readonly Dictionary<string, HashSet<string>> _exportedFiles = new(StringComparer.Ordinal);

    // What the choices given to the tabs are made with: those of this window, since it started.
    private readonly byte[] _choiceKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Gets or initializes what asks the person where to save a file (a title, a suggested name, the name of the kind of
    /// file and its extension): the dialog of the system. Null for a host that has none: nothing is exported.
    /// </summary>
    internal Func<string, string, string, string, CancellationToken, Task<string?>>? ChooseSavePath { get; init; }

    /// <summary>Gets or initializes how an exported file is shown in the OS file manager (injectable for tests).</summary>
    internal Func<string, bool> RevealExportFile { get; init; } = DesktopFileReveal.Show;

    /// <summary>Gets or initializes how an exported file is opened externally (injectable for tests).</summary>
    internal Func<string, bool> OpenExportFile { get; init; } = DesktopLinks.Open;

    /// <summary>Gets or initializes how long an export in which secrets were found waits for the decision of the person: after that, nothing leaves.</summary>
    internal TimeSpan ExportDecisionTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Lists the formats the artifact of a view can leave in.</summary>
    [NeoRpcMethod("formats")]
    public async Task<ArtifactFormatsResponse> FormatsAsync(ArtifactViewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, []);
        try
        {
            var formats = await FormatsOfAsync(view, cancellationToken).ConfigureAwait(false);
            // The stores are asked apart: what fails there does not take the formats of a file away.
            ArtifactExportPlace[] places = [];
            ArtifactKeptView? kept = null;
            try
            {
                (places, kept, _) = await PlacesOfAsync(view, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The places an artifact can be kept in could not be listed.");
            }

            return new("ok", formats) { Places = places.Length == 0 ? null : places, Kept = kept };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The formats of an artifact could not be listed.");
            return new("failed", []);
        }
    }

    /// <summary>
    /// Writes the artifact of a view to a file the person chooses, in a format. What would leave is prepared and scanned
    /// in a folder of this computer first: nothing is written where the file goes before it may go there, and a file
    /// that is there stays until the new one replaces it.
    /// </summary>
    /// <remarks>
    /// When secrets are found, the export waits: the answer says where they are (<c>secrets</c>) and names the export.
    /// <see cref="ExportDecideAsync"/> then gives the decision of the person for that very export: the bytes that were
    /// scanned, and the file that was chosen. Letting them leave is confirmed by the system, in a way no page and no
    /// tool answers. Without a decision the export ends, and nothing leaves.
    /// </remarks>
    [NeoRpcMethod("export", TimeoutMilliseconds = 600_000)]
    public async Task<ArtifactExportResponse> ExportAsync(ArtifactExportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, null, [], [], null);
        if (ChooseSavePath is not { } choose) return new("unavailable", null, [], [], null);
        if (request.Format is not { Length: > 0 and <= 64 }) return new("invalid", null, [], [], null);
        var pending = BeginExport(view, request.AttemptId);
        if (pending is null) return new("closed", null, [], [], null);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pending.Ended.Token);
        var token = linked.Token;
        var handedOff = false;
        try
        {
            var format = (await FormatsOfAsync(view, token).ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == request.Format);
            if (format is null) return new("invalid", null, [], [], null);
            var name = ArtifactName.FromTitle(ArtifactService.ReadManifest(view.Folder).Manifest?.Card?.Title ?? Path.GetFileName(view.Folder));
            var output = await choose("Export the artifact", name + format.Extension, format.Name, format.Extension.TrimStart('.').Split('.')[^1], token).ConfigureAwait(false);
            if (output is null || pending.Ended.IsCancellationRequested)
                return new(_views!.Find(view.Token) is null ? "closed" : "cancelled", null, [], [], null);
            // The name the person gave the file is one of the format, before anything is prepared for it.
            if (!output.EndsWith(format.Extension, StringComparison.OrdinalIgnoreCase)
                || (format.Extension == ArtifactArchive.FileSuffix && !ArtifactName.TryFromZipFileName(Path.GetFileName(output), out _))) return new("invalid_name", null, [], [], null);
            var place = await _places!.LocateAsync(view.Folder, token).ConfigureAwait(false);
            JsonElement? parsedOptions = null;
            if (!string.IsNullOrWhiteSpace(request.Options))
            {
                try
                {
                    using var doc = JsonDocument.Parse(request.Options);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) return new("invalid", null, [], [], null);
                    parsedOptions = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return new("invalid", null, [], [], null);
                }
            }
            // The dialog of the system asked before it gave the name of a file that exists: it is replaced when the new one may leave.
            // ExpectedRevision is enforced under the export lock inside ArtifactService.ExportAsync so no intervening edit can slip through.
            var expectedRev = string.IsNullOrWhiteSpace(request.ExpectedRevision) ? null : request.ExpectedRevision;
            handedOff = true;
            return await LeaveAsync(view, pending, output, (consent, onProgress, workToken) => WriteAsync(view, format.Id, output, request.IncludeReview, parsedOptions, expectedRev, consent, place.Repository?.ProjectPath, onProgress, workToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pending.Ended.IsCancellationRequested)
        {
            return new(_views!.Find(view.Token) is null ? "closed" : "cancelled", null, [], [], null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "An artifact could not be exported.");
            return new("failed", null, [], [], null);
        }
        finally
        {
            if (!handedOff)
            {
                EndExport(view.Token, pending);
                try { pending.Ended.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// Keeps the artifact of a view in a place of a store the person connected: a new artifact there, or a new revision
    /// of the one the store keeps for it already. What leaves is scanned as for an export, and waits for the person the
    /// same way (<see cref="ExportDecideAsync"/>).
    /// </summary>
    [NeoRpcMethod("push", TimeoutMilliseconds = 600_000)]
    public async Task<ArtifactExportResponse> PushAsync(ArtifactPushToStoreRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, null, [], [], null);
        if (request.Choice is not { Length: > 0 and <= 128 }) return new("invalid", null, [], [], null);
        var pending = BeginExport(view, request.AttemptId);
        if (pending is null) return new("closed", null, [], [], null);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pending.Ended.Token);
        var token = linked.Token;
        var handedOff = false;
        try
        {
            // A place the tab was given, and no other: what the person chose in the list, named by what it was then
            // (`ArtifactExportPlace.Choice`): its store and its id, the sign-in of its store and where the store keeps
            // the artifact. The ids of the places of a drive are the same for every account, and "where it is kept"
            // names no place at all: a place that is no longer what the list showed is not the one that was chosen.
            var (places, _, choices) = await PlacesOfAsync(view, token).ConfigureAwait(false);
            var index = Array.FindIndex(places, candidate => string.Equals(candidate.Choice, request.Choice, StringComparison.Ordinal));
            if (index < 0) return new("changed", null, [], [], null) { Store = true };
            var (chosen, choice) = (places[index], choices[index]);
            var project = (await _places!.LocateAsync(view.Folder, token).ConfigureAwait(false)).Repository?.ProjectPath;
            var where = chosen.Name.Length == 0 ? chosen.StoreName : $"{chosen.StoreName} ({chosen.Name})";
            // Asked again once the person answered, which may take minutes: somebody signed in as another account, or
            // another tab kept the artifact elsewhere, and nothing leaves for what was chosen before.
            async Task<bool> StillAsync(CancellationToken stillToken)
            {
                var (_, _, now) = await PlacesOfAsync(view, stillToken).ConfigureAwait(false);
                return now.Contains(choice);
            }

            handedOff = true;
            return await LeaveAsync(view, pending, where, still: StillAsync, work: async (consent, _, workToken) =>
            {
                try
                {
                    var pushed = await Of(view).PushAsync(new ArtifactPushRequest
                    {
                        Folder = view.Folder, Store = chosen.Store, LocationId = chosen.Location, ProjectPath = project, IncludeReview = request.IncludeReview,
                        // What is written is what the list showed: the store of that plugin, under that account, and,
                        // for where the artifact is kept, the artifact the store kept then. The engine holds to it with
                        // the artifact held, also when nobody is asked, and the store under its sign-in.
                        Expected = new()
                        {
                            PluginId = choice.PluginId, ProjectPath = choice.ProjectPath, AccountKey = choice.AccountKey, Account = choice.Account, Reference = choice.Reference,
                        },
                    }, consent, workToken).ConfigureAwait(false);
                    // Refused by the store: somebody saved a revision this computer did not start from. Nothing was written.
                    if (pushed.Item is null) return new(null, pushed.Findings, [], pushed.Conflict ? "conflict" : null) { Store = true, CurrentRevision = pushed.CurrentRevision };
                    return new(where, pushed.Findings, [], null) { Store = true, Revision = pushed.Item.Revision, CurrentRevision = pushed.CurrentRevision, Conflict = pushed.Conflict };
                }
                catch (Exception exception) when (exception is ArtifactStoreAccountChangedException or ArtifactPushChangedException)
                {
                    if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A store is no longer what an artifact was to be kept in.");
                    return new(null, [], [], "changed") { Store = true };
                }
                catch (Exception exception) when (exception is UnauthorizedAccessException)
                {
                    if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A store refused an artifact.");
                    return new(null, [], [], "refused") { Store = true };
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArgumentException or OperationCanceledException)
                {
                    if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "An artifact could not be kept in a store.");
                    return new(null, [], [], "failed") { Store = true };
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pending.Ended.IsCancellationRequested)
        {
            return new(_views!.Find(view.Token) is null ? "closed" : "cancelled", null, [], [], null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "An artifact could not be kept in a store.");
            return new("failed", null, [], [], null);
        }
        finally
        {
            if (!handedOff)
            {
                EndExport(view.Token, pending);
                try { pending.Ended.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>Lists the revisions the store of the artifact of a view keeps of it, the latest first.</summary>
    [NeoRpcMethod("revisions", TimeoutMilliseconds = 120_000)]
    public async Task<ArtifactRevisionsResponse> RevisionsAsync(ArtifactViewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, null, []);
        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            var (store, binding, revisions) = await Of(view).ListRevisionsAsync(view.Folder, MaximumShownRevisions, place.Repository?.ProjectPath, place.OfProject, cancellationToken).ConfigureAwait(false);
            // (An artifact of a project that is in no store has the commits of git that changed its folder, when there are some.)
            if ((store is null || binding is null) && revisions.Count == 0) return new("not_kept", null, []);
            return new("ok", store is null ? null : Shown(store.Contribution.DisplayName, 200), [.. revisions.Take(MaximumShownRevisions).Select(revision => new ArtifactRevisionView(
                Shown(revision.Id, 512), revision.ModifiedAt, revision.Author is { } author ? Shown(author, 200) : null, revision.Pinned,
                binding is not null && string.Equals(revision.Id, binding.Revision, StringComparison.Ordinal))
            {
                Summary = revision.Summary is { } summary ? Shown(summary, 200) : null,
            })]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or FileNotFoundException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The revisions of an artifact could not be listed.");
            return new("failed", null, []);
        }
    }

    // Registers a pending export before preparation begins so early cancellation aborts preparation and prevents
    // a delayed cancel from cancelling a later replacement attempt.
    private PendingExport? BeginExport(DesktopArtifactView view, string? attemptId)
    {
        var id = !string.IsNullOrWhiteSpace(attemptId) && attemptId.Length <= 128 ? attemptId : Guid.NewGuid().ToString("N");
        var pending = new PendingExport(id, view.Token, string.Empty);
        PendingExport? before;
        lock (_exports)
        {
            if (_views!.Find(view.Token) is null)
            {
                pending.Ended.Dispose();
                return null;
            }
            _exports.Remove(view.Token, out before);
            _exports[view.Token] = pending;
        }
        if (before is not null) End(before);
        return pending;
    }

    // What leaves a view, to a file or to a store: it is prepared and scanned by `work`, which is given the consent that
    // waits for the person. When secrets are found, the answer names what waits; else it says what became of it.
    // `still` says, once the person answered, whether what they chose is still what it was: nothing leaves otherwise.
    private async Task<ArtifactExportResponse> LeaveAsync(DesktopArtifactView view, PendingExport pending, string destination, Func<ArtifactSecretConsent, Action<ArtifactExportProgress>, CancellationToken, Task<Written>> work,
        Func<CancellationToken, Task<bool>>? still = null)
    {
        pending.Output = destination;
        Action<ArtifactExportProgress> onProgress = progress => pending.Progress = progress;
        ArtifactSecretConsent consent = async (findings, digest, resolved, token) =>
        {
            pending.Findings = [.. findings];
            pending.Found.TrySetResult();
            // More than a person reads is not something they can let leave.
            if (findings.Count > MaximumShownFindings) return false;
            try
            {
                if (!await pending.Decision.Task.WaitAsync(ExportDecisionTimeout, token).ConfigureAwait(false)) return false;
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                return false;
            }

            // The person read the list: the system asks them, for these bytes and for where they go. For a store, that
            // is what the engine resolved (the store, and the artifact or the place in it), beside the name the list gave.
            var asked = still is not null && resolved is { Length: > 0 } ? $"{destination}: {resolved}" : destination;
            if (!await _artifacts!.ConfirmSecretsLeaveAsync(findings.Count, digest, asked, token).ConfigureAwait(false)) return false;
            // A view that closed meanwhile lets nothing leave, whatever was answered after it.
            token.ThrowIfCancellationRequested();
            if (still is not null && !await still(token).ConfigureAwait(false))
            {
                pending.Changed = true;
                return false;
            }

            return true;
        };
        // Start work under the exports lock only if this attempt is still the active export of an open view.
        lock (_exports)
        {
            if (_views!.Find(view.Token) is null)
            {
                _exports.Remove(view.Token);
                try { pending.Ended.Dispose(); } catch (ObjectDisposedException) { }
                return new("closed", null, [], [], null);
            }
            if (!_exports.TryGetValue(view.Token, out var current) || !ReferenceEquals(current, pending) || pending.Ended.IsCancellationRequested)
            {
                try { pending.Ended.Dispose(); } catch (ObjectDisposedException) { }
                return new("cancelled", null, [], [], null);
            }
            pending.Work = Task.Run(() => work(consent, onProgress, pending.Ended.Token));
        }

        await Task.WhenAny(pending.Work, pending.Found.Task).ConfigureAwait(false);
        // (What was ended meanwhile waits for nobody: its work is over in a moment, and nothing leaves.)
        if (!pending.Work.IsCompleted && !pending.Ended.IsCancellationRequested && pending.Findings.Count <= MaximumShownFindings)
            return new("secrets", null, Found(pending.Findings), [], pending.Id);
        var written = await pending.Work.ConfigureAwait(false);
        var ended = pending.Ended.IsCancellationRequested;
        EndExport(view.Token, pending);
        if (ended && written.File is null) return new("cancelled", null, [], [], null);
        if (written.File is not null && !written.Store) RecordExportedFile(view.Token, written.File);
        return written.File is null && pending.Findings.Count > MaximumShownFindings ? new("too_many", null, Found(pending.Findings), written.Losses, null) { Store = written.Store ? true : null }
            : Answer(written, declined: "secrets");
    }

    // The places an artifact can be kept in: those of the stores that are ready, the one it is kept in first; and where
    // it is kept already, when it is. A store that cannot say what it is now is left out. Each place comes with what
    // it is for the one who chooses it (`Choices`, in the order of the places).
    private async Task<(ArtifactExportPlace[] Places, ArtifactKeptView? Kept, StoreChoice[] Choices)> PlacesOfAsync(DesktopArtifactView view, CancellationToken cancellationToken)
    {
        var project = (await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false)).Repository?.ProjectPath;
        var binding = _artifacts!.GetStoreBinding(view.Folder);
        var places = new List<(ArtifactExportPlace Place, StoreChoice Choice)>();
        ArtifactKeptView? kept = null;
        foreach (var store in Of(view).GetStores(project))
        {
            ArtifactStoreStatus status;
            try
            {
                status = await store.Contribution.Handler.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // (Whatever a store of a plugin throws: it is left out, and the others are listed.)
                continue;
            }

            if (!status.Ready) continue;
            var name = Shown(store.Contribution.DisplayName, 200);
            var account = status.Account is { Length: > 0 } signedInAs ? Shown(signedInAs, 200) : null;
            var bound = binding is not null && binding.Store == store.Id;
            // (A store that names its sign-in by a key is that sign-in whatever its account is called by now: the name
            // is shown, and is no part of what was chosen.)
            var named = status.AccountKey is null ? status.Account : null;
            foreach (var location in status.Locations)
            {
                // (One place is left for where the artifact is kept.)
                if (places.Count >= MaximumShownPlaces - 1 || location.Id is not { Length: > 0 and <= 4096 }) break;
                // The place the store keeps the artifact in is listed once, as where it is kept (below): a push there
                // writes a new revision, and says so.
                if (bound && string.Equals(binding!.LocationId, location.Id, StringComparison.Ordinal)) continue;
                // (A place the store does not keep the artifact in is chosen for a new artifact: one kept there since
                // the list is not what was chosen.)
                var choice = new StoreChoice(store.PluginId, store.ProjectPath, store.Id, location.Id, status.AccountKey, named, null);
                places.Add((new(store.Id, name, location.Id, Shown(location.DisplayName, 400), false, ChoiceOf(choice)) { Account = account }, choice));
            }

            if (!bound) continue;
            // Where it is kept comes first, and names no place: a new revision goes where the artifact is, wherever
            // the store has it by now.
            var where = status.Locations.FirstOrDefault(location => string.Equals(location.Id, binding!.LocationId, StringComparison.Ordinal))?.DisplayName;
            kept = new(store.Id, name, binding!.LocationId, binding.Revision is { } revision ? Shown(revision, 512) : null);
            // (A store of this computer writes only in the folders that are connected: one that was disconnected is
            // where the artifact was kept, which is still said, and no place to keep it in. A drive writes an
            // artifact by what names it, wherever it is.)
            if (where is null && store.PluginId == ArtifactService.BuiltInStorePlugin) continue;
            var keptThere = new StoreChoice(store.PluginId, store.ProjectPath, store.Id, null, status.AccountKey, named, binding.Reference);
            places.Insert(0, (new(store.Id, name, null, Shown(where ?? string.Empty, 400), true, ChoiceOf(keptThere)) { Account = account }, keptThere));
        }

        return ([.. places.Select(static place => place.Place)], kept, [.. places.Select(static place => place.Choice)]);
    }

    // What a place is for the one who chooses it: the plugin that brings its store (two may bring a store of one id) and
    // the project that plugin is of, its store and its id, the sign-in of the store (what names it, and the name the
    // store shows for it: a store of a plugin may give the name alone), and what the store names the artifact by
    // where it keeps it: what a push there writes a new revision of.
    private sealed record StoreChoice(string PluginId, string? ProjectPath, string Store, string? Location, string? AccountKey, string? Account, string? Reference);

    // What names a choice for the tab that was given it: nothing of it can be read back, and no other window makes it.
    private string ChoiceOf(StoreChoice choice)
    {
        var text = new StringBuilder();
        foreach (var part in (ReadOnlySpan<string?>)[choice.PluginId, choice.ProjectPath, choice.Store, choice.Location, choice.AccountKey, choice.Account, choice.Reference])
        {
            // (Each part with its length: no two choices are written the same.)
            text.Append(part is null ? "-" : $"{part.Length}:").Append(part).Append('\n');
        }

        return Convert.ToHexStringLower(HMACSHA256.HashData(_choiceKey, Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    private static string Shown(string text, int most)
    {
        var line = string.Concat(text.Where(static character => !char.IsControl(character)));
        return line.Length <= most ? line : line[..most];
    }

    /// <summary>
    /// Previews export fidelity losses for a format and options at the current revision without writing a file.
    /// </summary>
    [NeoRpcMethod("previewExport")]
    public async Task<ArtifactExportPreviewResponse> PreviewExportAsync(ArtifactExportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, null, [], 0);
        if (request.Format is not { Length: > 0 and <= 64 }) return new("invalid", null, [], 0);
        try
        {
            var format = (await FormatsOfAsync(view, cancellationToken).ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == request.Format);
            if (format is null) return new("invalid", null, [], 0);
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            var currentRev = Of(view).Open(view.Folder, place.Repository?.ProjectPath).Revision;
            if (!string.IsNullOrWhiteSpace(request.ExpectedRevision) && !string.Equals(currentRev, request.ExpectedRevision, StringComparison.Ordinal))
                return new("changed", currentRev, [], 0);

            if (format.Id == PackFormat) return new("unavailable", currentRev, [], 0);

            // Verify the artifact's type explicitly declares a ReadOnly `preview-export` operation (never run mutating ops or artifact-carried code!).
            var artifactTypeId = ArtifactService.ReadManifest(view.Folder).Manifest?.Type;
            var registeredType = !string.IsNullOrWhiteSpace(artifactTypeId)
                ? Of(view).GetTypes(place.Repository?.ProjectPath).FirstOrDefault(t => string.Equals(t.Contribution.Id, artifactTypeId, StringComparison.Ordinal))
                : null;
            var previewOp = registeredType?.Contribution.Handler.Operations.FirstOrDefault(static o => string.Equals(o.Name, "preview-export", StringComparison.Ordinal));
            if (previewOp is null || !previewOp.ReadOnly)
                return new("unavailable", currentRev, [], 0);

            var payload = new System.Text.Json.Nodes.JsonObject
            {
                ["format"] = format.Id,
                ["includeReview"] = request.IncludeReview,
            };
            if (!string.IsNullOrWhiteSpace(request.Options))
            {
                try
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(request.Options);
                    if (node is not System.Text.Json.Nodes.JsonObject obj) return new("invalid", currentRev, [], 0);
                    payload["options"] = obj;
                }
                catch (JsonException)
                {
                    return new("invalid", currentRev, [], 0);
                }
            }

            using var inputDoc = JsonDocument.Parse(payload.ToJsonString());
            try
            {
                var outcome = await Of(view).RunOperationAsync(
                    view.Folder,
                    "preview-export",
                    inputDoc.RootElement.Clone(),
                    currentRev,
                    place.Repository?.ProjectPath,
                    place.OfProject,
                    allowCode: false,
                    includeDiagnostics: false,
                    cancellationToken).ConfigureAwait(false);
                var messages = new List<string>();
                var total = 0;
                if (outcome.Output is { ValueKind: JsonValueKind.Object } outObj
                    && outObj.TryGetProperty("losses", out var lossesEl)
                    && lossesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in lossesEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } msg)
                        {
                            total++;
                            if (messages.Count < 50) messages.Add(msg);
                        }
                    }
                    if (outObj.TryGetProperty("lossCount", out var lcEl) && lcEl.ValueKind == JsonValueKind.Number && lcEl.TryGetInt32(out var lc) && lc > total)
                        total = lc;
                }
                else if (outcome.Diagnostics is { Count: > 0 } diags)
                {
                    total = diags.Count;
                    messages.AddRange(diags.Select(FormatLossLine).Take(50));
                }
                return new("ok", currentRev, messages, total);
            }
            catch (ArtifactConflictException conflict)
            {
                return new("changed", conflict.CurrentRevision, [], 0);
            }
            catch (KeyNotFoundException)
            {
                return new("unavailable", currentRev, [], 0);
            }
            catch (ArtifactOperationException ex) when (ex.Code is "artifact.unknownOperation" or "artifact.unsupportedType")
            {
                return new("unavailable", currentRev, [], 0);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "Export preview could not be computed.");
            return new("failed", null, [], 0);
        }
    }

    /// <summary>
    /// Gives the decision of the person for an export that waits (<see cref="ExportAsync"/>): let what was found leave,
    /// which the system then asks them to confirm, or not.
    /// </summary>
    [NeoRpcMethod("exportDecide", TimeoutMilliseconds = 600_000)]
    public async Task<ArtifactExportResponse> ExportDecideAsync(ArtifactExportDecision request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, null, [], [], null);
        PendingExport? pending;
        lock (_exports) pending = _exports.GetValueOrDefault(view.Token);
        // The export the person was shown, and no other: one that ended, or another one of this view, is not answered.
        if (pending is null || !string.Equals(pending.Id, request.ExportId, StringComparison.Ordinal)) return new("invalid", null, [], [], null);
        pending.Decision.TrySetResult(request.Allow);
        var written = await pending.Work!.ConfigureAwait(false);
        EndExport(view.Token, pending);
        if (!request.Allow) return new("cancelled", null, [], [], null);
        // What the person chose changed while they were asked (another account, another place of the artifact): nothing left.
        if (!pending.Changed && written.File is not null && !written.Store) RecordExportedFile(view.Token, written.File);
        return pending.Changed ? new("changed", null, [], [], null) { Store = true } : Answer(written, declined: "declined");
    }

    /// <summary>Returns the latest progress of an active export for this view.</summary>
    [NeoRpcMethod("exportProgress")]
    public ArtifactExportProgressResponse ExportProgress(ArtifactViewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, false, null, null, null);
        PendingExport? pending;
        lock (_exports) pending = _exports.GetValueOrDefault(view.Token);
        if (pending is null) return new("ok", false, null, null, null);
        var progress = pending.Progress;
        return new("ok", true, progress?.Message, progress?.Completed, progress?.Total);
    }

    /// <summary>Cancels the active export for this view (matching <see cref="ArtifactExportCancelRequest.AttemptId"/> when supplied).</summary>
    [NeoRpcMethod("exportCancel")]
    public ArtifactExportActionResponse ExportCancel(ArtifactExportCancelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        PendingExport? matched;
        lock (_exports)
        {
            if (!_exports.TryGetValue(view.Token, out matched)
                || (!string.IsNullOrWhiteSpace(request.AttemptId) && !string.Equals(matched.Id, request.AttemptId, StringComparison.Ordinal)))
            {
                return new("not_found");
            }
            _exports.Remove(view.Token);
        }
        End(matched);
        return new("ok");
    }

    /// <summary>Reveals a file previously exported by this view in the OS file manager (Explorer/Finder).</summary>
    [NeoRpcMethod("exportReveal")]
    public ArtifactExportActionResponse ExportReveal(ArtifactExportFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!TryResolveAllowedExportPath(view.Token, request.Path, out var fullPath)) return new("invalid");
        if (!File.Exists(fullPath)) return new("not_found");
        return new(RevealExportFile(fullPath) ? "ok" : "failed");
    }

    /// <summary>Opens a supported document/media file previously exported by this view with the OS default application.</summary>
    [NeoRpcMethod("exportOpen")]
    public ArtifactExportActionResponse ExportOpen(ArtifactExportFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!TryResolveAllowedExportPath(view.Token, request.Path, out var fullPath)) return new("invalid");
        if (!IsSafeToOpenExportExtension(fullPath)) return new("unsupported");
        if (!File.Exists(fullPath)) return new("not_found");
        return new(OpenExportFile(fullPath) ? "ok" : "failed");
    }

    /// <summary>
    /// Restricts OS shell-open on exported files to safe document/media/archive formats so plugin exporters can never
    /// cross from saving a file into executing a script or binary. File-manager reveal remains available for every export.
    /// </summary>
    internal static bool IsSafeToOpenExportExtension(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pptx" or ".pdf" or ".html" or ".htm" or ".docx" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".svg" or ".md" or ".txt" or ".csv" or ".json" or ".yaml" or ".yml" or ".zip" => true,
            _ => false,
        };

    private void RecordExportedFile(string token, string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            lock (_exportedFiles)
            {
                if (!_exportedFiles.TryGetValue(token, out var set))
                {
                    set = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    _exportedFiles[token] = set;
                }
                if (set.Count >= 32) set.Clear();
                set.Add(full);
            }
        }
        catch (ArgumentException)
        {
        }
    }

    private bool TryResolveAllowedExportPath(string token, string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var candidate = Path.GetFullPath(path);
            lock (_exportedFiles)
            {
                if (_exportedFiles.TryGetValue(token, out var set) && set.Contains(candidate))
                {
                    fullPath = candidate;
                    return true;
                }
            }
        }
        catch (ArgumentException)
        {
        }
        return false;
    }

    private void ForgetExportedFiles(string token)
    {
        lock (_exportedFiles) _exportedFiles.Remove(token);
    }

    // Ends the export of a view that waits: the person asked for another one, or the view is gone. Nothing leaves.
    private void EndExport(string token, PendingExport? only = null)
    {
        PendingExport? pending;
        lock (_exports)
        {
            if (!_exports.TryGetValue(token, out pending) || (only is not null && !ReferenceEquals(pending, only))) return;
            _exports.Remove(token);
        }

        End(pending);
    }

    // Ends what waits on the views that are gone: a change of what an artifact is trusted with closes every view of it.
    private void EndExportsOfClosedViews()
    {
        string[] tokens;
        lock (_exports) tokens = [.. _exports.Keys];
        foreach (var token in tokens)
        {
            if (_views!.Find(token) is null) EndExport(token);
        }

        string[] fileTokens;
        lock (_exportedFiles) fileTokens = [.. _exportedFiles.Keys];
        foreach (var token in fileTokens)
        {
            if (_views!.Find(token) is null) ForgetExportedFiles(token);
        }
    }

    // What still runs is given up, also while the system asks the person to confirm: an answer that comes after lets nothing leave.
    private static void End(PendingExport pending)
    {
        pending.Decision.TrySetResult(false);
        if (pending.Work is { IsCompleted: true })
        {
            pending.Ended.Dispose();
            return;
        }

        try
        {
            pending.Ended.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        pending.Work?.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(), pending.Ended, TaskScheduler.Default);
    }

    private static ArtifactExportResponse Answer(Written written, string declined)
        => written.Problem is { } problem ? new(problem, null, [], [], null) { Store = written.Store ? true : null, CurrentRevision = written.CurrentRevision }
            : written.File is not null
                ? new("ok", written.File, Found(written.Findings), written.Losses, null)
                {
                    Store = written.Store ? true : null, Revision = written.Revision, CurrentRevision = written.CurrentRevision, Conflict = written.Conflict ? true : null,
                    TotalLossCount = written.TotalLossCount > 0 ? written.TotalLossCount : null,
                }
            : new(written.Findings.Count > 0 ? declined : "failed", null, Found(written.Findings), written.Losses, null)
            {
                Store = written.Store ? true : null,
                TotalLossCount = written.TotalLossCount > 0 ? written.TotalLossCount : null,
            };

    private static ArtifactExportFinding[] Found(IReadOnlyList<ArtifactSecretFinding> findings)
        => [.. findings.Take(MaximumShownFindings).Select(static finding => new ArtifactExportFinding(finding.Path, finding.Line, finding.Rule, finding.Preview))];

    private static string FormatLossLine(ArtifactProblem loss)
        => string.IsNullOrWhiteSpace(loss.Path) ? loss.Message : $"[{loss.Path}] {loss.Message}";

    // Packs or exports, and says what became of it: a failure is an answer, since nobody waits for this task to throw.
    private async Task<Written> WriteAsync(DesktopArtifactView view, string format, string output, bool includeReview, JsonElement? exportOptions, string? expectedRevision, ArtifactSecretConsent consent, string? projectPath, Action<ArtifactExportProgress> onProgress, CancellationToken cancellationToken)
    {
        var folder = view.Folder;
        try
        {
            if (format == PackFormat)
            {
                onProgress(new ArtifactExportProgress("Packing artifact…"));
                if (expectedRevision is not null)
                {
                    var currentRev = Of(view).Open(folder, projectPath).Revision;
                    if (!string.Equals(currentRev, expectedRevision, StringComparison.Ordinal))
                        return new(null, [], [], "changed") { CurrentRevision = currentRev };
                }
                var packed = await _artifacts!.PackAsync(folder, output, includeReview, consent, replace: true, cancellationToken).ConfigureAwait(false);
                return new(packed.Path, packed.Findings, [], null);
            }

            var exported = await Of(view).ExportAsync(folder, format, output, includeReview, exportOptions: exportOptions, consent, projectPath, replace: true, expectedRevision: expectedRevision, onProgress: onProgress, cancellationToken).ConfigureAwait(false);
            return new(exported.Path, exported.Findings, [.. exported.Losses.Select(FormatLossLine).Take(50)], null)
            {
                TotalLossCount = exported.Losses.Count,
            };
        }
        catch (ArtifactConflictException conflict)
        {
            return new(null, [], [], "changed") { CurrentRevision = conflict.CurrentRevision };
        }
        catch (ArgumentException exception)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The file an artifact would be exported to is not one of its format.");
            return new(null, [], [], "invalid_name");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "An artifact could not be exported.");
            return new(null, [], [], "failed");
        }
    }

    // The formats the plugins bring for this artifact, and the pack of the artifact as it is when none of them is it.
    private async Task<ArtifactExportFormat[]> FormatsOfAsync(DesktopArtifactView view, CancellationToken cancellationToken)
    {
        var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
        var type = ArtifactService.ReadManifest(view.Folder).Manifest?.Type;
        var formats = Of(view).GetExporters(place.Repository?.ProjectPath, type)
            .Select(static exporter => new ArtifactExportFormat(
                exporter.Contribution.Id,
                exporter.Contribution.DisplayName,
                exporter.Contribution.FileExtension,
                exporter.Contribution.Description,
                exporter.Contribution.OptionsSchema)).ToList();
        if (!formats.Any(static format => format.Extension == ArtifactArchive.FileSuffix)) formats.Insert(0, new(PackFormat, "CodeAlta artifact", ArtifactArchive.FileSuffix));
        return [.. formats];
    }

    // What became of what left: the file that was written, or the place it is kept in; for a store, the revision that
    // was written, the one somebody else saved, and whether the store keeps both.
    private sealed record Written(string? File, IReadOnlyList<ArtifactSecretFinding> Findings, IReadOnlyList<string> Losses, string? Problem)
    {
        // Whether it went to a store, and not to a file.
        public bool Store { get; init; }

        public string? Revision { get; init; }

        public string? CurrentRevision { get; init; }

        public bool Conflict { get; init; }

        public int TotalLossCount { get; init; }
    }

    // An export that runs: where it goes, what was found in it, and the decision it waits for.
    private sealed class PendingExport(string id, string token, string output)
    {
        public string Id { get; } = id;

        public string Token { get; } = token;

        public string Output { get; set; } = output;

        public TaskCompletionSource Found { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Ended { get; } = new();

        public IReadOnlyList<ArtifactSecretFinding> Findings { get; set; } = [];

        // Whether what the person chose was no longer what it was once they answered.
        public bool Changed { get; set; }

        public Task<Written>? Work { get; set; }

        public volatile ArtifactExportProgress? Progress;
    }
}

/// <summary>The formats an artifact can leave in.</summary>
/// <param name="Status"><c>ok</c>, or as for a view (<c>closed</c>, <c>unavailable</c>, <c>stale_epoch</c>, <c>failed</c>).</param>
/// <param name="Formats">The formats.</param>
internal sealed record ArtifactFormatsResponse(string Status, IReadOnlyList<ArtifactExportFormat> Formats)
{
    /// <summary>Gets the places of the stores the person connected, which the artifact can be kept in; absent when there is none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ArtifactExportPlace>? Places { get; init; }

    /// <summary>Gets where the artifact is kept already; absent when it is in no store.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ArtifactKeptView? Kept { get; init; }
}

/// <summary>A place of a store an artifact can be kept in.</summary>
/// <param name="Store">The id of the store.</param>
/// <param name="StoreName">The name of the store, for a person.</param>
/// <param name="Location">The id of the place, as the store names it; null for where the store keeps the artifact already.</param>
/// <param name="Name">The name of the place, for a person; empty when the store told none for where it keeps the artifact.</param>
/// <param name="Kept">Whether it is where the artifact is kept already: keeping it there again writes a new revision.</param>
/// <param name="Choice">What names the place as this list shows it, with the sign-in of its store: what a push gives back.</param>
internal sealed record ArtifactExportPlace(string Store, string StoreName, string? Location, string Name, bool Kept, string Choice)
{
    /// <summary>Gets the account the store is signed in with, as the store shows it; null when it shows none.</summary>
    public string? Account { get; init; }
}

/// <summary>Where an artifact is kept: its store, the place when the store told one, and the revision this computer last wrote or read.</summary>
internal sealed record ArtifactKeptView(string Store, string StoreName, string? Location, string? Revision);

/// <summary>A request to keep the artifact of a view in a place of a store.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Choice">The place, as the tab was given it (<see cref="ArtifactExportPlace.Choice"/>).</param>
/// <param name="IncludeReview">Whether the review of the artifact, its comments, leaves with it.</param>
internal sealed record ArtifactPushToStoreRequest(string ExpectedEpoch, string Token, string Choice, bool IncludeReview)
{
    /// <summary>Gets an optional caller-chosen attempt identifier used to scope cancellation to this export.</summary>
    public string? AttemptId { get; init; }
}

/// <summary>The revisions a store keeps of an artifact.</summary>
/// <param name="Status"><c>ok</c>; <c>not_kept</c> (the artifact is in no store); else as for a view.</param>
/// <param name="StoreName">The name of the store; null for an artifact that is in no store, whose revisions are the commits of git that changed its folder.</param>
/// <param name="Revisions">The revisions, the latest first.</param>
internal sealed record ArtifactRevisionsResponse(string Status, string? StoreName, IReadOnlyList<ArtifactRevisionView> Revisions);

/// <summary>A revision of an artifact in its store: its id, when and by whom it was written when the store says, whether the store keeps it for good, and whether it is the one this computer has.</summary>
internal sealed record ArtifactRevisionView(string Id, DateTimeOffset? ModifiedAt, string? Author, bool Pinned, bool Current)
{
    /// <summary>Gets what its writer said of it, in a line (the subject of a commit); null when the store tells none.</summary>
    public string? Summary { get; init; }
}

/// <summary>A format an artifact is exported to.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name, for a person.</param>
/// <param name="Extension">The extension of its files, with its dot.</param>
internal sealed record ArtifactExportFormat(string Id, string Name, string Extension, string? Description = null, string? OptionsSchema = null);

/// <summary>A request to export the artifact of a view.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Format">The id of the format.</param>
/// <param name="IncludeReview">Whether the review of the artifact, its comments, leaves with it.</param>
internal sealed record ArtifactExportRequest(string ExpectedEpoch, string Token, string Format, bool IncludeReview)
{
    /// <summary>Gets optional JSON-encoded exporter options matching the exporter's <c>OptionsSchema</c>.</summary>
    public string? Options { get; init; }

    /// <summary>Gets an optional expected artifact revision (binds export to the revision that was previewed).</summary>
    public string? ExpectedRevision { get; init; }

    /// <summary>Gets an optional caller-chosen attempt identifier used to scope cancellation to this export.</summary>
    public string? AttemptId { get; init; }
}

/// <summary>Predicted export fidelity losses for a format and options at a specific revision.</summary>
internal sealed record ArtifactExportPreviewResponse(string Status, string? Revision, IReadOnlyList<string> Losses, int TotalLossCount);

/// <summary>The decision of the person for an export in which secrets were found.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="ExportId">The export, as its answer named it.</param>
/// <param name="Allow">Whether what was found may leave, once the system has asked the person to confirm.</param>
internal sealed record ArtifactExportDecision(string ExpectedEpoch, string Token, string ExportId, bool Allow);

/// <summary>A secret found in what would leave: where it is, never the secret.</summary>
/// <param name="Path">The file, as a path inside the artifact.</param>
/// <param name="Line">The line, from 1.</param>
/// <param name="Rule">What was recognized.</param>
/// <param name="Preview">Enough for a person to find it.</param>
internal sealed record ArtifactExportFinding(string Path, int Line, string Rule, string? Preview);

/// <summary>What became of an export.</summary>
/// <param name="Status">
/// <c>ok</c> (the file was written); <c>cancelled</c> (the person chose no file, or chose not to let the secrets leave); <c>secrets</c> (secrets were
/// found: the export waits for the decision of the person, and <paramref name="Findings"/> says where they are); <c>too_many</c> (more were found than a
/// person reads: nothing leaves); <c>declined</c> (the person did not confirm, or could not be asked); <c>invalid_name</c> (the file is not named as
/// its format asks); <c>invalid</c>; else as for a view.
/// </param>
/// <param name="File">The file that was written; null unless the status is <c>ok</c>.</param>
/// <param name="Findings">The secrets found in what would leave, or that left with the consent of the person.</param>
/// <param name="Losses">What the format could not keep of the artifact.</param>
/// <param name="ExportId">The export that waits for a decision; null unless the status is <c>secrets</c>.</param>
/// <remarks>
/// For an artifact kept in a store (<c>push</c>), <paramref name="File"/> names the place, and the status is also
/// <c>conflict</c> (somebody saved a revision this computer did not start from: nothing was written) or <c>refused</c>
/// (the store refuses it, or nobody is signed in) or <c>changed</c> (the store or the artifact was no longer what the
/// person chose once they answered: nothing left).
/// </remarks>
internal sealed record ArtifactExportResponse(string Status, string? File, IReadOnlyList<ArtifactExportFinding> Findings, IReadOnlyList<string> Losses, string? ExportId)
{
    /// <summary>Gets whether the artifact went, or would have gone, to a store and not to a file. Absent for a file.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Store { get; init; }

    /// <summary>Gets the revision a store wrote; absent for a file.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Revision { get; init; }

    /// <summary>Gets the revision somebody else saved in the store, when there is a conflict.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentRevision { get; init; }

    /// <summary>Gets whether the store wrote the artifact and found that somebody else saved at the same time: it keeps both revisions. Absent otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Conflict { get; init; }

    /// <summary>Gets the total number of export losses when greater than zero (the <c>Losses</c> list may be capped at 50).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalLossCount { get; init; }
}

/// <summary>Live progress of an in-flight artifact export.</summary>
internal sealed record ArtifactExportProgressResponse(string Status, bool Active, string? Message, int? Completed, int? Total);

/// <summary>A request to cancel an active export attempt for a view.</summary>
internal sealed record ArtifactExportCancelRequest(string ExpectedEpoch, string Token, string? AttemptId = null);

/// <summary>A request to reveal or open a file previously exported by a view.</summary>
internal sealed record ArtifactExportFileRequest(string ExpectedEpoch, string Token, string Path);

/// <summary>Status response for export cancellation, reveal, or open actions.</summary>
internal sealed record ArtifactExportActionResponse(string Status);
