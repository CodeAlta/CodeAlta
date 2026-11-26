using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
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
internal sealed class ArtifactsService
{
    /// <summary>The longest path of a folder a request names.</summary>
    internal const int MaximumPathUnits = 4096;

    private const string LogName = "CodeAlta.Artifacts.Views";
    private readonly ArtifactService? _artifacts;
    private readonly ArtifactPlaces? _places;
    private readonly DesktopArtifactViews? _views;
    private readonly DesktopArtifactTabs? _tabs;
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
    internal ArtifactsService(ArtifactService artifacts, ArtifactPlaces places, DesktopArtifactViews views, string epoch, DesktopArtifactTabs? tabs = null)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(places);
        ArgumentNullException.ThrowIfNull(views);
        ArgumentNullException.ThrowIfNull(epoch);
        (_artifacts, _places, _views, _epoch, _tabs) = (artifacts, places, views, epoch, tabs);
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
    /// Says what the files of an open view are now, as a stamp of their names, sizes and dates: a page whose stamp
    /// changed is shown again. The review of the artifact is left out, which a page does not show.
    /// </summary>
    [NeoRpcMethod("stamp")]
    public ArtifactViewStampResponse Stamp(ArtifactViewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_views is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (_views.Find(request.Token) is not { } view) return new("closed", null);
        try
        {
            return new("ok", ArtifactService.GetStamp(view.Folder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The folder is gone, or is being replaced: the next question finds it.
            return new("failed", null);
        }
    }

    /// <summary>Opens a view of the artifact a folder holds.</summary>
    [NeoRpcMethod("open")]
    public async Task<ArtifactViewResponse> OpenAsync(ArtifactViewOpenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (request.Folder is not { Length: > 0 and <= MaximumPathUnits } folder || !Path.IsPathFullyQualified(folder)) return new("invalid", null);
        return await ShowAsync(folder, cancellationToken).ConfigureAwait(false);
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
        _views.Close(view.Token);
        return await ShowAsync(view.Folder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes a view: its files are no longer served.</summary>
    [NeoRpcMethod("close")]
    public ArtifactViewCloseResponse Close(ArtifactViewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_views is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        return new(_views.Close(request.Token) ? "ok" : "closed");
    }

    private async Task<ArtifactViewResponse> ShowAsync(string folder, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(Path.Combine(folder, ArtifactManifest.FileName))) return new("not_found", null);
            var place = await _places!.LocateAsync(folder, cancellationToken).ConfigureAwait(false);
            var artifact = _artifacts!.Open(place.Folder, place.Repository?.ProjectPath);
            if (artifact.Manifest.Manifest is not { } manifest || artifact.Manifest.State == ArtifactManifestState.Invalid) return new("invalid_artifact", null);
            var trust = _artifacts.GetTrust(place.Folder, place.OfProject);
            // The network a page reaches is what its manifest asks for, once what it asks for is trusted: none before.
            IReadOnlyList<string> network = trust.State is ArtifactTrustState.Project or ArtifactTrustState.Trusted && trust.Subject is { } subject ? subject.Network : [];
            // The stamp of the files before the page is given: a change after it is one the page did not show.
            var stamp = ArtifactService.GetStamp(place.Folder);
            var view = _views!.Open(place.Folder, network);
            return new("ok", new ArtifactViewOpened(view.Token, view.UrlOf(manifest.Entry ?? ArtifactContent.IndexDocument), view.Prefix, place.Folder, manifest.Id, manifest.Card?.Title,
                manifest.Card?.Description, manifest.Type, artifact.Revision, ArtifactTrustNames.Of(trust.State),
                trust.Subject is { } judged && judged.PluginFiles.Contains(ArtifactTrust.EntryOf(manifest), StringComparer.Ordinal), place.Scope, place.Repository?.Id, network, stamp));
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
}

/// <summary>A request to open a view of an artifact.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Folder">The full path of the folder of the artifact.</param>
internal sealed record ArtifactViewOpenRequest(string ExpectedEpoch, string Folder);

/// <summary>A request about an open view.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
internal sealed record ArtifactViewRequest(string ExpectedEpoch, string Token);

/// <summary>The answer to a request that opens a view.</summary>
/// <param name="Status">
/// <c>ok</c>; <c>unavailable</c> (the host has not started), <c>stale_epoch</c>, <c>invalid</c> (the request),
/// <c>not_found</c> (no artifact in the folder), <c>invalid_artifact</c> (its manifest is not one), <c>closed</c>
/// (no view under the token), <c>failed</c>.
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
internal sealed record ArtifactViewOpened(string Token, string Url, string Prefix, string Folder, string? Id, string? Title, string? Description, string? TypeId, string Revision,
    string Trust, bool HasCode, string? Scope, string? ProjectId, IReadOnlyList<string> Network, string Stamp);

/// <summary>A request to be told which artifacts to show.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
internal sealed record ArtifactWatchRequest(string ExpectedEpoch);

/// <summary>An artifact a command asked to show in a tab.</summary>
/// <param name="Folder">The full path of the folder of the artifact.</param>
/// <param name="Title">Its title; null when the command gave none.</param>
/// <param name="ProjectId">The id of the project that holds it; null when none does.</param>
internal sealed record ArtifactShowEvent(string Folder, string? Title, string? ProjectId);

/// <summary>What the files of an open view are now.</summary>
/// <param name="Status"><c>ok</c>, <c>closed</c> (no view under the token), <c>failed</c>, <c>unavailable</c> or <c>stale_epoch</c>.</param>
/// <param name="Stamp">The stamp of the files; null unless the status is <c>ok</c>.</param>
internal sealed record ArtifactViewStampResponse(string Status, string? Stamp);

/// <summary>The answer to a request that closes a view.</summary>
/// <param name="Status"><c>ok</c>, <c>closed</c> (it was not open), <c>unavailable</c> or <c>stale_epoch</c>.</param>
internal sealed record ArtifactViewCloseResponse(string Status);
