using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Windows;
using CodeAlta.LiveTool;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Serves the views of artifacts to the window: opens a view of the folder of an artifact, says whether its files
/// changed, opens it again, and closes it; and tells the page which artifact a command asked to show.
/// </summary>
/// <remarks>
/// A view is named by the token <c>open</c> returns. Opening one gives no trust: the page is shown in its frame, with
/// the network origins of its manifest only when its code and what it asks for are trusted (a folder of a project, or
/// a copy a person trusted), and none otherwise. Whether a copy is a folder of a project is decided by
/// <see cref="ArtifactPlaces"/>, as it is for the commands.
/// </remarks>
[NeoRpcService("artifacts", Version = 1)]
internal sealed partial class ArtifactsService
{
    /// <summary>The longest path of a folder a request names.</summary>
    internal const int MaximumPathUnits = 4096;

    private const string LogName = "CodeAlta.Artifacts.Views";
    private readonly ArtifactService? _artifacts;
    private readonly ArtifactPlaces? _places;
    private readonly DesktopArtifactViews? _views;
    private readonly DesktopArtifactTabs? _tabs;
    private readonly ArtifactBrowserServer? _browser;
    private readonly Func<string, string, CancellationToken, Task<string?>>? _send;
    private readonly DesktopArtifactContexts? _contexts;
    private readonly PresentationShowController? _present;
    private readonly DesktopWindows? _windows;
    private readonly string _epoch = string.Empty;

    /// <summary>Creates a service that answers <c>unavailable</c>: the host has not started.</summary>
    internal ArtifactsService()
    {
    }

    /// <summary>Creates the service.</summary>
    /// <param name="artifacts">The service of artifacts of the host.</param>
    /// <param name="places">What says where a copy of an artifact is.</param>
    /// <param name="views">The views the window serves.</param>
    /// <param name="epoch">The epoch of the host: a request of a page of another one is refused.</param>
    /// <param name="tabs">Where a command asks to show an artifact; null for a host whose commands ask for none.</param>
    /// <param name="browser">What shows an artifact in a web browser of this computer; null for a host that does not.</param>
    /// <param name="send">Sends a prompt of the person to a session, by its id, and gives what went wrong or null; null for a host that sends none.</param>
    /// <param name="contexts">What records the artifact shown beside a session, for the note of its runs; null for a host that tells none.</param>
    internal ArtifactsService(ArtifactService artifacts, ArtifactPlaces places, DesktopArtifactViews views, string epoch, DesktopArtifactTabs? tabs = null,
        ArtifactBrowserServer? browser = null, Func<string, string, CancellationToken, Task<string?>>? send = null, DesktopArtifactContexts? contexts = null,
        DesktopWindows? windows = null)
    {
        (_send, _contexts, _windows) = (send, contexts, windows);
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(places);
        ArgumentNullException.ThrowIfNull(views);
        ArgumentNullException.ThrowIfNull(epoch);
        (_artifacts, _places, _views, _epoch, _tabs, _browser) = (artifacts, places, views, epoch, tabs, browser);
        _present = new PresentationShowController(views);
    }

    /// <summary>
    /// Gives the address at which a web browser of this computer shows the artifact of a view: the window opens it as
    /// it opens any link. The page there has an origin of its own and no network, whatever the view is trusted with.
    /// </summary>
    [NeoRpcMethod("browse")]
    public async Task<ArtifactBrowseResponse> BrowseAsync(ArtifactViewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_views is null || _browser is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (_views.Find(request.Token) is not { } view) return new("closed", null);
        if (view.Document is not null) return new("no_artifact", null);
        try
        {
            // A copy that came from outside stays in the window, which keeps its page apart by itself.
            if (!ArtifactBrowserServer.Shows(await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false))) return new("from_outside", null);
            return new("ok", _browser.Show(view.Folder).AbsoluteUri);
        }
        catch (Exception exception) when (exception is System.Net.HttpListenerException or ObjectDisposedException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The page of an artifact could not be served to a browser.");
            return new("failed", null);
        }
    }

    /// <summary>Tells the page of a window which artifacts to show in a tab, as a command asks for them.</summary>
    [NeoRpcMethod("watch")]
    public NeoRpcChannel<ArtifactShowEvent> Watch(ArtifactWatchRequest request, NeoRpcContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(WatchAsync(request, context.ViewLabel, cancellationToken), DesktopJsonContext.Default.ArtifactShowEvent);
    }

    // The page of a window gets the requests that go to that window (see DesktopPageWatchers).
    internal async IAsyncEnumerable<ArtifactShowEvent> WatchAsync(ArtifactWatchRequest request, string? label, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_tabs is null || !string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) yield break;
        // A page that does not read keeps the newest requests.
        var requests = Channel.CreateBounded<ArtifactShowEvent>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        using var registration = _tabs.Watch(label, value => requests.Writer.TryWrite(value));
        await foreach (var value in requests.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return value;
    }

    /// <summary>
    /// Says what an open view shows now, as a stamp: the names, the sizes and the dates of the files of its artifact,
    /// without the review, which a page does not show, and how far the artifact is trusted. A view whose stamp
    /// changed is opened again: its page is then the one of the files, with what the artifact is trusted with now.
    /// </summary>
    [NeoRpcMethod("stamp")]
    public ArtifactViewStampResponse Stamp(ArtifactViewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_views is null || _artifacts is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (_views.Find(request.Token) is not { } view) return new("closed", null);
        try
        {
            return new("ok", view.Document is null
                ? EditorStampOf(StampOf(ArtifactService.GetStamp(view.Folder), _artifacts.GetTrust(view.Folder, view.OfProject)), view)
                : DocumentStamp(view.Folder, view.Document));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The folder is gone, or is being replaced: the next question finds it.
            return new("failed", null);
        }
    }

    /// <summary>Opens a view of the artifact a folder holds, or of a plain HTML document of a project (<see cref="ArtifactViewOpened.Document"/>).</summary>
    [NeoRpcMethod("open")]
    public async Task<ArtifactViewResponse> OpenAsync(ArtifactViewOpenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (request.Folder is not { Length: > 0 and <= MaximumPathUnits } folder || !Path.IsPathFullyQualified(folder) || !IsSpace(request.Space)) return new("invalid", null);
        return await ShowAsync(folder, request.Space, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the view of a token again, under a new token: its artifact is read again, and what it is trusted with is
    /// decided again. The page of the token before gets nothing more.
    /// </summary>
    [NeoRpcMethod("reload")]
    public async Task<ArtifactViewResponse> ReloadAsync(ArtifactViewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_views is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (_views.Find(request.Token) is not { } view) return new("closed", null);
        // The view before is gone, with what waited on it and what it showed beside a session: the tab says it again for the new one.
        // (The view closes first: what starts on it after that finds it closed, and what started before is ended.)
        _contexts?.ForgetView(view.Token);
        _editors.TryRemove(view.Token, out _);
        _views.Close(view.Token);
        EndExport(view.Token);
        var reopened = await ShowAsync(view.Document is { } document ? Path.Combine(view.Folder, document) : view.Folder, view.Space, cancellationToken, replacingToken: view.Token).ConfigureAwait(false);
        if (!string.Equals(reopened.Status, "ok", StringComparison.Ordinal))
            _tabs?.UnregisterView(view.Token);
        return reopened;
    }

    /// <summary>
    /// Records that the person at this computer trusts the artifact of a view: its code and what it asks for, as the
    /// view showed them. The system asks the person to confirm; the page that asks cannot answer for them.
    /// </summary>
    /// <remarks>
    /// The answer is <c>trusted</c>, <c>declined</c>, <c>unavailable</c> (nobody can be asked on this computer),
    /// <c>changed</c> (the artifact is no longer what the view showed: open it again), <c>refused</c> (nothing of it
    /// needs trust, or it cannot be trusted), <c>closed</c>, <c>invalid</c>, <c>failed</c> or <c>stale_epoch</c>.
    /// </remarks>
    [NeoRpcMethod("trust", TimeoutMilliseconds = 180_000)]
    public async Task<ArtifactTrustResponse> TrustAsync(ArtifactTrustRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || _views is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (request.Hash is not { Length: > 0 and <= 128 }) return new("invalid");
        if (_views.Find(request.Token) is not { } view) return new("closed");
        // The trust is for what this view showed the person: the hash the view was opened on, which the page must name.
        // A view that showed nothing to trust, or another subject than the one the page names, trusts nothing.
        if (view.ShownHash is null) return new("refused");
        if (!string.Equals(view.ShownHash, request.Hash, StringComparison.Ordinal)) return new("changed");
        try
        {
            var outcome = await _artifacts.TrustAsync(view.Folder, view.ShownHash, cancellationToken).ConfigureAwait(false);
            // Trusted: every view of the copy was opened on what it was before, and is closed. Their tabs open them again.
            if (outcome == ArtifactTrustOutcome.Trusted)
            {
                TrustChanged(view.Folder);
                _views.CloseFolder(view.Folder);
                EndExportsOfClosedViews();
            }
            return new(outcome switch
            {
                ArtifactTrustOutcome.Trusted => "trusted",
                ArtifactTrustOutcome.Declined => "declined",
                ArtifactTrustOutcome.Changed => "changed",
                _ => "unavailable",
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            return new("refused");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException or NotSupportedException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The trust of an artifact could not be recorded.");
            return new("failed");
        }
    }

    /// <summary>Takes back the trust a person gave to the artifact of a view: <c>ok</c>, <c>none</c> (it had none), <c>closed</c>, <c>failed</c>, <c>unavailable</c> or <c>stale_epoch</c>.</summary>
    [NeoRpcMethod("revoke")]
    public async Task<ArtifactTrustResponse> RevokeAsync(ArtifactViewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || _views is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (_views.Find(request.Token) is not { } view) return new("closed");
        if (view.Document is not null) return new("none");
        try
        {
            // No view of the copy keeps what it was opened with: the network of a trust that was taken back goes with
            // the documents that had it, in this tab and in every other. They close first: what waits for a person on
            // one of them holds the artifact, and is ended, and nothing starts on a view that is closed, so that
            // taking a trust back waits for nobody.
            _views.CloseFolder(view.Folder);
            EndExportsOfClosedViews();
            bool revoked;
            try
            {
                revoked = await _artifacts.RevokeTrustAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // A view that opened while the trust was taken back was opened with it: it closes too, and its tab
                // opens it again with what the copy is trusted with now. (Also when the trust could not be taken back:
                // the tabs open their views again as they were.) One that read the trust before and is registered
                // after this is told by the count of the changes, and reads again.
                TrustChanged(view.Folder);
                _views.CloseFolder(view.Folder);
                EndExportsOfClosedViews();
            }

            return new(revoked ? "ok" : "none");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or NotSupportedException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The trust of an artifact could not be taken back.");
            return new("failed");
        }
    }

    // How often a view is read again when what its copy is trusted with changes while it opens.
    private const int RegistrationAttempts = 8;

    // How often what a copy is trusted with changed here: what tells a view that read the trust that it is no longer
    // so by the time the view is there. (By the copy, whichever path names it: the trust is kept for the folder,
    // through its links.)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _trustChanges = new(DesktopArtifactViews.CopyNames);

    private void TrustChanged(string folder) => _trustChanges.AddOrUpdate(DesktopArtifactViews.CopyOf(folder), 1, static (_, count) => count + 1);

    private int TrustChangesOf(string folder) => _trustChanges.GetValueOrDefault(DesktopArtifactViews.CopyOf(folder));

    // The most libraries a view is told are missing: as many as a manifest names.
    private const int MaximumToldLibraries = 32;

    /// <summary>Reports the live UI state and registered actions of an open artifact tab to the host.</summary>
    [NeoRpcMethod("viewState")]
    public ArtifactViewCloseResponse ViewState(ArtifactViewStateRequest request, NeoRpcContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_views is null || _tabs is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (_views.Find(request.Token) is null) return new("closed");
        _tabs.ReportViewState(request.Token, context.ViewLabel, request.Active, request.Presenting, request.StateJson, request.RegisteredActions);
        return new("ok");
    }

    /// <summary>Returns the outcome of a live view action or close request pushed to a tab over <c>artifacts.watch</c>.</summary>
    [NeoRpcMethod("viewResult")]
    public ArtifactViewCloseResponse ViewResult(ArtifactViewResultRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_tabs is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        var matched = _tabs.CompleteRequest(request.RequestId, request.Token, request.Status, request.ErrorCode, request.ErrorMessage, request.OutputJson, request.StateJson);
        return new(matched ? "ok" : "expired");
    }

    /// <summary>Closes a view: its files are no longer served.</summary>
    [NeoRpcMethod("close")]
    public ArtifactViewCloseResponse Close(ArtifactViewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_views is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        _contexts?.ForgetView(request.Token);
        _tabs?.UnregisterView(request.Token);
        _editors.TryRemove(request.Token, out _);
        // The view closes first: what starts on it after that finds it closed, and what started before is ended.
        var closed = _views.Close(request.Token);
        EndExport(request.Token);
        ForgetExportedFiles(request.Token);
        return new(closed ? "ok" : "closed");
    }

    // What a view shows: the stamp of its files, and how far its artifact is trusted with what it asks for.
    private static string StampOf(string files, ArtifactTrustReport trust) => $"{files}:{ArtifactTrustNames.Of(trust.State)}:{trust.Subject?.Hash}";

    // Whether what a window says of its space can be the id of one: nothing, or a short text without controls.
    internal static bool IsSpace(string? space) => space is null || space is { Length: > 0 and <= 128 } && !space.Any(char.IsControl);

    // The engine as the space of a view has it: what the plugins bring for its artifact is what they bring there.
    private ArtifactService Of(DesktopArtifactView view) => _artifacts!.InSpace(view.Space);

    private async Task<ArtifactViewResponse> ShowAsync(string folder, string? space, CancellationToken cancellationToken, string? replacingToken = null)
    {
        try
        {
            if (!File.Exists(Path.Combine(folder, ArtifactManifest.FileName)))
                return IsPlainDocument(folder) ? await ShowDocumentAsync(folder, space, cancellationToken).ConfigureAwait(false) : new("not_found", null);
            var place = await _places!.LocateAsync(folder, cancellationToken).ConfigureAwait(false);
            if (!place.FromOutside)
            {
                try
                {
                    await _artifacts!.InSpace(space).EnsureGeneratedAsync(place.Folder, place.Repository?.ProjectPath, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "Could not compile missing generated artifact outputs before opening.");
                }
            }
            // The stamp of the files first, then what the artifact is trusted with: a change of either after this is
            // one the view did not show, and the next stamp says so. The trust is read a moment before the view is
            // there to be closed: when it changed in between (given, or taken back, which closes the views of the
            // copy), this view was opened with what is no longer so. It is closed, and all of it is read again: the
            // artifact too, so that what is told of it is of one moment.
            ArtifactSnapshot artifact;
            ArtifactManifest manifest;
            string files;
            ArtifactTrustReport trust;
            IReadOnlyList<string> network;
            DesktopArtifactView view;
            for (var attempt = 0; ; attempt++)
            {
                var changes = TrustChangesOf(place.Folder);
                artifact = _artifacts!.InSpace(space).Open(place.Folder, place.Repository?.ProjectPath);
                if (artifact.Manifest.Manifest is not { } read || artifact.Manifest.State == ArtifactManifestState.Invalid) return new("invalid_artifact", null);
                manifest = read;
                files = ArtifactService.GetStamp(place.Folder);
                trust = _artifacts.GetTrust(place.Folder, place.OfProject);
                // The network a page reaches is what its manifest asks for, once what it asks for is trusted: none before.
                network = trust.State is ArtifactTrustState.Project or ArtifactTrustState.Trusted && trust.Subject is { } subject ? subject.Network : [];
                view = _views!.Open(place.Folder, network, place.OfProject, trust.Subject is { NeedsTrust: true } shown ? shown.Hash : null, place.FromOutside, artifact.Revision, space);
                // (The count moves before the views of the copy are closed: a view that was registered between the
                // two is closed with them, and is no view to give.)
                if (TrustChangesOf(place.Folder) == changes && _views.Find(view.Token) is not null) break;
                _views.Close(view.Token);
                if (attempt == RegistrationAttempts - 1)
                {
                    EndExportsOfClosedViews();
                    return new("failed", null);
                }
            }

            var stamp = StampOf(files, trust);
            // (A view that opens may close the oldest of too many: what waited on it is over.)
            EndExportsOfClosedViews();
            // What a trust of this copy covers, for the person who decides: nothing when nothing of it needs trust.
            var editor = EditorOf(artifact, place, view.Space);
            var asks = trust.Subject is { NeedsTrust: true } covered
                ? new ArtifactViewAsks(covered.Hash!, covered.CanBeTrusted, covered.PluginFiles, covered.Packages, covered.Network, covered.Downloads, covered.Sessions,
                    [.. covered.Problems.Take(8).Select(static problem => problem.Message)])
                : null;
            if (replacingToken is not null)
                _tabs?.ReplaceView(replacingToken, view, manifest.Id, manifest.Card?.Title, manifest.Type);
            else
                _tabs?.RegisterView(view, manifest.Id, manifest.Card?.Title, manifest.Type, windowLabel: null);
            var hasCustomBanner = ArtifactBannerRenderer.HasCustomBanner(manifest);
            var hasBanner = hasCustomBanner || ArtifactBannerRenderer.HasValidBanner(place.Folder, manifest);
            return new("ok", new ArtifactViewOpened(view.Token, view.UrlOf(manifest.Entry ?? ArtifactContent.IndexDocument), view.Prefix, place.Folder, manifest.Id, manifest.Card?.Title,
                manifest.Card?.Description, manifest.Type, artifact.Revision, ArtifactTrustNames.Of(trust.State),
                trust.Subject is { } judged && judged.PluginFiles.Contains(ArtifactTrust.EntryOf(manifest), StringComparer.Ordinal), place.Scope, place.Repository?.Id, network,
                WithEditor(stamp, view.Token, artifact, editor), asks, TweaksOf(manifest))
            {
                Editor = editor, FromOutside = place.FromOutside ? true : null,
                Downloads = trust is { State: ArtifactTrustState.Project or ArtifactTrustState.Trusted, Subject.Downloads: true } ? true : null,
                MissingLibraries = _artifacts!.GetMissingLibraries(place.Folder, manifest) is { Count: > 0 } missing ? [.. missing.Take(MaximumToldLibraries)] : null,
                HasBanner = hasBanner ? true : null,
                HasCustomBanner = hasCustomBanner ? true : null,
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            // Never the details of the failure to the page: they name paths. The log has them.
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The view of an artifact could not be opened.");
            return new("failed", null);
        }
    }

    /// <summary>The most entries of the folder of a plain document its stamp tells of: a folder of a project holds what no page shows.</summary>
    internal const int MaximumDocumentStampEntries = 2000;

    // Whether a path is a plain HTML document: a file, named as one. What an artifact is has a folder and a manifest.
    private static bool IsPlainDocument(string path)
        => Path.GetExtension(path) is { } extension && (extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase)) && File.Exists(path);

    // A plain HTML document of a project is shown as a page with no manifest: nothing is written beside it, its page
    // reaches no network, and nothing of it is trusted, commented, exported or saved. A document of no project is not shown.
    private async Task<ArtifactViewResponse> ShowDocumentAsync(string path, string? space, CancellationToken cancellationToken)
    {
        var folder = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(folder) || !ArtifactPath.IsSafe(name)) return new("invalid", null);
        // A document of an artifact is shown by its artifact, which says what its page may load: the one at the root of
        // an artifact opens it, and one deeper in it is not a plain document.
        if (File.Exists(Path.Combine(folder, ArtifactManifest.FileName))) return await ShowAsync(folder, space, cancellationToken).ConfigureAwait(false);
        for (var above = Path.GetDirectoryName(folder); !string.IsNullOrEmpty(above); above = Path.GetDirectoryName(above))
        {
            if (File.Exists(Path.Combine(above, ArtifactManifest.FileName))) return new("in_artifact", null);
        }

        var place = await _places!.LocateAsync(folder, cancellationToken).ConfigureAwait(false);
        if (!place.OfProject) return new("outside_project", null);
        if (ArtifactContent.Resolve(place.Folder, name, plain: true) is not { IsDocument: true }) return new("not_found", null);
        var stamp = DocumentStamp(place.Folder, name);
        var view = _views!.OpenDocument(place.Folder, name);
        EndExportsOfClosedViews();
        return new("ok", new ArtifactViewOpened(view.Token, view.UrlOf(name), view.Prefix, place.Folder, null, name, null, null, string.Empty, ArtifactTrustNames.Of(ArtifactTrustState.Project),
            false, place.Scope, place.Repository?.Id, [], stamp, null, [], name));
    }

    // What a plain document shows, as a stamp: the document itself first, whatever else its folder holds, then the
    // names, the sizes and the dates of what is around it, as far as a page is likely to load it. A folder of a
    // project also holds what no page does (what starts with a dot, the packages of a tool), and may hold more than is
    // worth listing again and again: what is near the document is told first, no more entries are listed than are told,
    // and the stamp says there is more. A folder that cannot be listed is one entry, not a failure: it is not the page.
    internal static string DocumentStamp(string folder, string document)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        Tell(document, new FileInfo(Path.Combine(folder, document)));
        var count = 0;
        var folders = new Queue<DirectoryInfo>();
        folders.Enqueue(new DirectoryInfo(folder));
        while (folders.TryDequeue(out var directory) && count <= MaximumDocumentStampEntries)
        {
            FileSystemInfo[] entries;
            try
            {
                entries = [.. directory.EnumerateFileSystemInfos().Where(static entry => !entry.Name.StartsWith('.') && entry.Name is not "node_modules")
                    .Take(MaximumDocumentStampEntries + 1 - count).OrderBy(static entry => entry.Name, StringComparer.Ordinal)];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (++count > MaximumDocumentStampEntries)
                {
                    hash.AppendData("more\n"u8);
                    break;
                }

                Tell(Path.GetRelativePath(folder, entry.FullName), entry);
                // A link is an entry, never a folder to walk.
                if (entry is DirectoryInfo { LinkTarget: null } inner && !inner.Attributes.HasFlag(FileAttributes.ReparsePoint)) folders.Enqueue(inner);
            }
        }

        return "document:" + Convert.ToHexStringLower(hash.GetHashAndReset());

        void Tell(string name, FileSystemInfo entry)
        {
            string line;
            try
            {
                // Directory mtimes update lazily in NTFS parent indices and also move on ignored dotfiles; every visible child is hashed itself.
                var size = entry is FileInfo { Exists: true } file ? file.Length : -1;
                var ticks = entry is FileInfo { Exists: true } ? entry.LastWriteTimeUtc.Ticks : 0;
                line = $"{name}|{size}|{ticks}|{entry.LinkTarget}\n";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Gone, or not readable, since it was listed: its name is what there is to tell.
                line = name + "|?\n";
            }

            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(line));
        }
    }
}

/// <summary>A request to open a view of an artifact.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Folder">The full path of the folder of the artifact.</param>
/// <param name="Space">The space the window shows: what the plugins bring for the artifact is what they bring to that space; null for no space.</param>
internal sealed record ArtifactViewOpenRequest(string ExpectedEpoch, string Folder, string? Space = null);

/// <summary>A request about an open view.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
internal sealed record ArtifactViewRequest(string ExpectedEpoch, string Token);

/// <summary>The answer to a request that opens a view.</summary>
/// <param name="Status">
/// <c>ok</c>; <c>unavailable</c> (the host has not started), <c>stale_epoch</c>, <c>invalid</c> (the request),
/// <c>not_found</c> (no artifact in the folder), <c>invalid_artifact</c> (its manifest is not one), <c>outside_project</c>
/// (a plain document that is in no project), <c>in_artifact</c> (a document inside an artifact, below its folder), <c>closed</c> (no view under the token), <c>failed</c>.
/// </param>
/// <param name="View">The open view; null unless the status is <c>ok</c>.</param>
internal sealed record ArtifactViewResponse(string Status, ArtifactViewOpened? View);

/// <summary>An open view of an artifact, as the window shows it.</summary>
/// <param name="Token">The token that names the view.</param>
/// <param name="Url">The address of the document the frame shows first: the entry of the artifact.</param>
/// <param name="Prefix">The address every document of the view is under: a frame that leaves it left its artifact.</param>
/// <param name="Folder">The folder of the artifact.</param>
/// <param name="Id">The id of its manifest.</param>
/// <param name="Title">Its title.</param>
/// <param name="Description">Its description.</param>
/// <param name="TypeId">The id of its type.</param>
/// <param name="Revision">Its revision when it was opened.</param>
/// <param name="Trust">How far its code and what it asks for is trusted: <c>notNeeded</c>, <c>project</c>, <c>trusted</c>, <c>untrusted</c>, <c>refused</c>.</param>
/// <param name="HasCode">Whether it carries code.</param>
/// <param name="Scope">Where the copy is kept: <c>repo</c>, <c>installed</c>, <c>global</c>, <c>scratch</c>; null for a folder of no project.</param>
/// <param name="ProjectId">The id of the project that holds it; null when none does.</param>
/// <param name="Network">The network origins its page may reach in this view.</param>
/// <param name="Stamp">The stamp of its files when the view opened (see <c>stamp</c>): the page is shown again when it changes.</param>
/// <param name="Asks">What a trust of this copy covers; null when nothing of it needs trust.</param>
/// <param name="Tweaks">The tweaks its manifest declares, with the values its page starts with.</param>
/// <param name="Document">
/// The name of the document in <paramref name="Folder"/>, when the view shows a plain HTML document of a project and
/// no artifact: it has no id, no type and no revision, and nothing of it is commented, exported or saved. Null for an artifact.
/// </param>
internal sealed record ArtifactViewOpened(string Token, string Url, string Prefix, string Folder, string? Id, string? Title, string? Description, string? TypeId, string Revision,
    string Trust, bool HasCode, string? Scope, string? ProjectId, IReadOnlyList<string> Network, string Stamp, ArtifactViewAsks? Asks, IReadOnlyList<ArtifactViewTweak> Tweaks, string? Document = null)
{
    /// <summary>Gets the editor of its type, which the window shows beside the page; null when the type has none or the copy is not changed here.</summary>
    public ArtifactViewEditor? Editor { get; init; }

    /// <summary>Gets a value that is true when its page may save files where the person says: its manifest asks for it, and what it asks for may run.</summary>
    public bool? Downloads { get; init; }

    /// <summary>
    /// Gets whether the copy came from outside the projects (somebody gave it to the user): its page says nothing to a
    /// session, whatever it is trusted with. Absent for an artifact of a project, for one a session keeps apart and for a plain document.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? FromOutside { get; init; }

    /// <summary>
    /// Gets the libraries its manifest names that are nowhere: the artifact does not carry them and this CodeAlta does
    /// not have them, so its page is served nothing for them. Absent when there is none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? MissingLibraries { get; init; }

    /// <summary>Gets whether the artifact already has a valid preview banner on disk (or a custom declared banner).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasBanner { get; init; }

    /// <summary>Gets whether the artifact's manifest declares a custom banner path other than <c>card/banner.jpg</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasCustomBanner { get; init; }
};

/// <summary>What a trust of a copy of an artifact covers: what a person is shown before they decide.</summary>
/// <param name="Hash">The hash of all of it: a trust is given to this value.</param>
/// <param name="CanBeTrusted">Whether it can be trusted at all; false when its code would build more than its folder.</param>
/// <param name="PluginFiles">The files of its code, as paths inside the artifact.</param>
/// <param name="Packages">The packages its code brings in, each with its exact version.</param>
/// <param name="Network">The network origins its page asks to reach.</param>
/// <param name="Downloads">Whether its page asks to save files.</param>
/// <param name="Sessions">Whether it asks to start sessions.</param>
/// <param name="Problems">Why it cannot be trusted, when it cannot.</param>
internal sealed record ArtifactViewAsks(string Hash, bool CanBeTrusted, IReadOnlyList<string> PluginFiles, IReadOnlyList<string> Packages, IReadOnlyList<string> Network, bool Downloads,
    bool Sessions, IReadOnlyList<string> Problems);

/// <summary>A request to trust the artifact of a view.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Hash">The hash the view showed (<see cref="ArtifactViewAsks.Hash"/>): what the person saw.</param>
internal sealed record ArtifactTrustRequest(string ExpectedEpoch, string Token, string Hash);

/// <summary>The answer to a request about the trust of an artifact.</summary>
/// <param name="Status">What became of it: see the method.</param>
internal sealed record ArtifactTrustResponse(string Status);

/// <summary>A request to be told which artifacts to show.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
internal sealed record ArtifactWatchRequest(string ExpectedEpoch);

/// <summary>An artifact a command asked to show in a tab.</summary>
/// <param name="Folder">The full path of the folder of the artifact.</param>
/// <param name="Title">Its title; null when the command gave none.</param>
/// <param name="ProjectId">The id of the project that holds it; null when none does.</param>
internal sealed record ArtifactShowEvent(
    string Folder,
    string? Title,
    string? ProjectId,
    string Kind = "show",
    string? RequestId = null,
    string? Token = null,
    string? Action = null,
    string? InputJson = null);

/// <summary>Live UI state reported by an open artifact tab for <c>alta artifact view</c>.</summary>
internal sealed record ArtifactViewStateRequest(
    string ExpectedEpoch,
    string Token,
    bool? Active = null,
    bool? Presenting = null,
    string? StateJson = null,
    IReadOnlyList<string>? RegisteredActions = null);

/// <summary>Reply sent by an open artifact tab for a live view action or close request.</summary>
internal sealed record ArtifactViewResultRequest(
    string ExpectedEpoch,
    string RequestId,
    string Token,
    string Status,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? OutputJson = null,
    string? StateJson = null);

/// <summary>What the files of an open view are now.</summary>
/// <param name="Status"><c>ok</c>, <c>closed</c> (no view under the token), <c>failed</c>, <c>unavailable</c> or <c>stale_epoch</c>.</param>
/// <param name="Stamp">The stamp of the files; null unless the status is <c>ok</c>.</param>
internal sealed record ArtifactViewStampResponse(string Status, string? Stamp);

/// <summary>Where a web browser of this computer shows the artifact of a view.</summary>
/// <param name="Status"><c>ok</c>, <c>closed</c> (no view under the token), <c>from_outside</c> (the copy came from outside the projects: it stays in the window), <c>failed</c>, <c>unavailable</c> or <c>stale_epoch</c>.</param>
/// <param name="Url">The address, on this computer only; null unless the status is <c>ok</c>.</param>
internal sealed record ArtifactBrowseResponse(string Status, string? Url);

/// <summary>The answer to a request that closes a view.</summary>
/// <param name="Status"><c>ok</c>, <c>closed</c> (it was not open), <c>unavailable</c> or <c>stale_epoch</c>.</param>
internal sealed record ArtifactViewCloseResponse(string Status);
