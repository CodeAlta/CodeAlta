using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>An artifact leaves from its tab: packed, or exported to a format, to a file the person chooses.</content>
internal sealed partial class ArtifactsService
{
    /// <summary>The id of the format that packs an artifact as it is, when no running plugin brings one that does.</summary>
    internal const string PackFormat = "artifact";

    /// <summary>The most findings a person is shown, and can let leave: more is not something one reads.</summary>
    internal const int MaximumShownFindings = 500;

    // The export of each view that waits for the decision of the person: one at a time for a view.
    private readonly Dictionary<string, PendingExport> _exports = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or initializes what asks the person where to save a file (a title, a suggested name, the name of the kind of
    /// file and its extension): the dialog of the system. Null for a host that has none: nothing is exported.
    /// </summary>
    internal Func<string, string, string, string, CancellationToken, Task<string?>>? ChooseSavePath { get; init; }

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
            return new("ok", await FormatsOfAsync(view, cancellationToken).ConfigureAwait(false));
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
        try
        {
            var format = (await FormatsOfAsync(view, cancellationToken).ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == request.Format);
            if (format is null) return new("invalid", null, [], [], null);
            var name = ArtifactName.FromTitle(ArtifactService.ReadManifest(view.Folder).Manifest?.Card?.Title ?? Path.GetFileName(view.Folder));
            var output = await choose("Export the artifact", name + format.Extension, format.Name, format.Extension.TrimStart('.').Split('.')[^1], cancellationToken).ConfigureAwait(false);
            if (output is null) return new("cancelled", null, [], [], null);
            // The name the person gave the file is one of the format, before anything is prepared for it.
            if (!output.EndsWith(format.Extension, StringComparison.OrdinalIgnoreCase)
                || (format.Extension == ArtifactArchive.FileSuffix && !ArtifactName.TryFromZipFileName(Path.GetFileName(output), out _))) return new("invalid_name", null, [], [], null);
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);

            // An export of this view that still waits is over: the person asked for another one.
            EndExport(view.Token);
            var pending = new PendingExport(Guid.NewGuid().ToString("N"), view.Token, output);
            ArtifactSecretConsent consent = async (findings, digest, _, token) =>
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

                // The person read the list: the system asks them, for these bytes and for the file they chose.
                return await _artifacts!.ConfirmSecretsLeaveAsync(findings.Count, digest, output, token).ConfigureAwait(false);
            };
            // The dialog of the system asked before it gave the name of a file that exists: it is replaced when the new one may leave.
            pending.Work = Task.Run(() => WriteAsync(view.Folder, format.Id, output, request.IncludeReview, consent, place.Repository?.ProjectPath, pending.Ended.Token));
            lock (_exports) _exports[view.Token] = pending;
            await Task.WhenAny(pending.Work, pending.Found.Task).ConfigureAwait(false);
            if (!pending.Work.IsCompleted && pending.Findings.Count <= MaximumShownFindings) return new("secrets", null, Found(pending.Findings), [], pending.Id);
            var written = await pending.Work.ConfigureAwait(false);
            EndExport(view.Token, pending);
            return written.File is null && pending.Findings.Count > MaximumShownFindings ? new("too_many", null, Found(pending.Findings), written.Losses, null) : Answer(written, declined: "secrets");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "An artifact could not be exported.");
            return new("failed", null, [], [], null);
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
        return request.Allow ? Answer(written, declined: "declined") : new("cancelled", null, [], [], null);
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

        pending.Decision.TrySetResult(false);
        if (pending.Work is { IsCompleted: true }) pending.Ended.Dispose();
        else pending.Work?.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(), pending.Ended, TaskScheduler.Default);
    }

    private static ArtifactExportResponse Answer(Written written, string declined)
        => written.Problem is { } problem ? new(problem, null, [], [], null)
            : written.File is not null ? new("ok", written.File, Found(written.Findings), written.Losses, null)
            : new(written.Findings.Count > 0 ? declined : "failed", null, Found(written.Findings), written.Losses, null);

    private static ArtifactExportFinding[] Found(IReadOnlyList<ArtifactSecretFinding> findings)
        => [.. findings.Take(MaximumShownFindings).Select(static finding => new ArtifactExportFinding(finding.Path, finding.Line, finding.Rule, finding.Preview))];

    // Packs or exports, and says what became of it: a failure is an answer, since nobody waits for this task to throw.
    private async Task<Written> WriteAsync(string folder, string format, string output, bool includeReview, ArtifactSecretConsent consent, string? projectPath, CancellationToken cancellationToken)
    {
        try
        {
            if (format == PackFormat)
            {
                var packed = await _artifacts!.PackAsync(folder, output, includeReview, consent, replace: true, cancellationToken).ConfigureAwait(false);
                return new(packed.Path, packed.Findings, [], null);
            }

            var exported = await _artifacts!.ExportAsync(folder, format, output, includeReview, exportOptions: null, consent, projectPath, replace: true, cancellationToken).ConfigureAwait(false);
            return new(exported.Path, exported.Findings, [.. exported.Losses.Select(static loss => loss.Message).Take(20)], null);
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
        var formats = _artifacts!.GetExporters(place.Repository?.ProjectPath, type)
            .Select(static exporter => new ArtifactExportFormat(exporter.Contribution.Id, exporter.Contribution.DisplayName, exporter.Contribution.FileExtension)).ToList();
        if (!formats.Any(static format => format.Extension == ArtifactArchive.FileSuffix)) formats.Insert(0, new(PackFormat, "CodeAlta artifact", ArtifactArchive.FileSuffix));
        return [.. formats];
    }

    private sealed record Written(string? File, IReadOnlyList<ArtifactSecretFinding> Findings, IReadOnlyList<string> Losses, string? Problem);

    // An export that runs: where it goes, what was found in it, and the decision it waits for.
    private sealed class PendingExport(string id, string token, string output)
    {
        public string Id { get; } = id;

        public string Token { get; } = token;

        public string Output { get; } = output;

        public TaskCompletionSource Found { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Ended { get; } = new();

        public IReadOnlyList<ArtifactSecretFinding> Findings { get; set; } = [];

        public Task<Written>? Work { get; set; }
    }
}

/// <summary>The formats an artifact can leave in.</summary>
/// <param name="Status"><c>ok</c>, or as for a view (<c>closed</c>, <c>unavailable</c>, <c>stale_epoch</c>, <c>failed</c>).</param>
/// <param name="Formats">The formats.</param>
internal sealed record ArtifactFormatsResponse(string Status, IReadOnlyList<ArtifactExportFormat> Formats);

/// <summary>A format an artifact is exported to.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name, for a person.</param>
/// <param name="Extension">The extension of its files, with its dot.</param>
internal sealed record ArtifactExportFormat(string Id, string Name, string Extension);

/// <summary>A request to export the artifact of a view.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Format">The id of the format.</param>
/// <param name="IncludeReview">Whether the review of the artifact, its comments, leaves with it.</param>
internal sealed record ArtifactExportRequest(string ExpectedEpoch, string Token, string Format, bool IncludeReview);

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
internal sealed record ArtifactExportResponse(string Status, string? File, IReadOnlyList<ArtifactExportFinding> Findings, IReadOnlyList<string> Losses, string? ExportId);
