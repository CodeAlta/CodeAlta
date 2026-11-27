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

    // What the person asked to export from each view and where to, kept while they read what was found in it: the
    // second request, which lets it leave, is for that file and no other.
    private readonly Dictionary<string, PendingExport> _exports = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or initializes what asks the person where to save a file (a title, a suggested name, the name of the kind of
    /// file and its extension): the dialog of the system. Null for a host that has none: nothing is exported.
    /// </summary>
    internal Func<string, string, string, string, CancellationToken, Task<string?>>? ChooseSavePath { get; init; }

    /// <summary>Lists the formats the artifact of a view can leave in.</summary>
    [NeoRpcMethod("formats")]
    public async Task<ArtifactFormatsResponse> FormatsAsync(ArtifactViewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ViewOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, []);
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
    /// Writes the artifact of a view to a file the person chooses, in a format. What would leave is scanned for
    /// secrets first: when some are found, nothing is written and the answer says where they are
    /// (<c>secrets</c>). The person who has read that list asks again with it (<see cref="ArtifactExportRequest.Shown"/>):
    /// the system then asks them to confirm, in a way no page and no tool answers, and the file is written only for
    /// what they were shown.
    /// </summary>
    [NeoRpcMethod("export", TimeoutMilliseconds = 600_000)]
    public async Task<ArtifactExportResponse> ExportAsync(ArtifactExportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ViewOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, null, [], []);
        if (ChooseSavePath is not { } choose) return new("unavailable", null, [], []);
        if (request.Format is not { Length: > 0 and <= 64 } || request.Shown is { Count: > MaximumShownFindings }) return new("invalid", null, [], []);
        try
        {
            var format = (await FormatsOfAsync(view, cancellationToken).ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == request.Format);
            if (format is null) return new("invalid", null, [], []);
            string? output;
            PendingExport? pending;
            lock (_exports) pending = _exports.GetValueOrDefault(view.Token);
            if (request.Shown is not null)
            {
                // The answer to what was found: for the file that was asked for, and no other.
                if (pending is null || pending.Format != format.Id || pending.IncludeReview != request.IncludeReview) return new("invalid", null, [], []);
                output = pending.Output;
            }
            else
            {
                var name = ArtifactName.FromTitle(ArtifactService.ReadManifest(view.Folder).Manifest?.Card?.Title ?? Path.GetFileName(view.Folder));
                output = await choose("Export the artifact", name + format.Extension, format.Name, format.Extension.TrimStart('.').Split('.')[^1], cancellationToken).ConfigureAwait(false);
                if (output is null) return new("cancelled", null, [], []);
                // The dialog of the system asked before it gave the name of a file that exists.
                if (File.Exists(output)) File.Delete(output);
            }

            lock (_exports) _exports.Remove(view.Token);
            var shown = request.Shown?.Select(static finding => new ArtifactSecretFinding(finding.Path, finding.Line, finding.Rule, string.Empty)).ToArray();
            var consent = shown is null ? null : _artifacts!.ConsentOfThePerson(shown);
            IReadOnlyList<ArtifactSecretFinding> findings;
            IReadOnlyList<ArtifactProblem> losses = [];
            string? written;
            if (format.Id == PackFormat)
            {
                var packed = await _artifacts!.PackAsync(view.Folder, output, request.IncludeReview, consent, cancellationToken).ConfigureAwait(false);
                (written, findings) = (packed.Path, packed.Findings);
            }
            else
            {
                var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
                var exported = await _artifacts!.ExportAsync(view.Folder, format.Id, output, request.IncludeReview, exportOptions: null, consent, place.Repository?.ProjectPath, cancellationToken)
                    .ConfigureAwait(false);
                (written, findings, losses) = (exported.Path, exported.Findings, exported.Losses);
            }

            var found = findings.Select(static finding => new ArtifactExportFinding(finding.Path, finding.Line, finding.Rule, finding.Preview)).ToArray();
            var lost = losses.Select(static loss => loss.Message).Take(20).ToArray();
            if (written is not null) return new("ok", written, found, lost);
            // Nothing was written. The person reads what was found, and may ask again for this file.
            lock (_exports) _exports[view.Token] = new(format.Id, request.IncludeReview, output);
            // Asked with what they were shown, and it did not leave: they said no, nobody could be asked, or what was
            // found is no longer what they were shown, which the list of the answer says.
            return new(shown is null || !SameFindings(shown, findings) ? "secrets" : "declined", null, found, lost);
        }
        catch (ArgumentException exception)
        {
            // The name the person gave the file is not one of this format.
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The file an artifact would be exported to is not one of its format.");
            return new("invalid_name", null, [], []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "An artifact could not be exported.");
            return new("failed", null, [], []);
        }
    }

    // The most findings a request gives back: what a person was shown.
    private const int MaximumShownFindings = 500;

    private static bool SameFindings(IReadOnlyList<ArtifactSecretFinding> shown, IReadOnlyList<ArtifactSecretFinding> found)
        => shown.Select(static finding => (finding.Path, finding.Line, finding.Rule)).SequenceEqual(found.Select(static finding => (finding.Path, finding.Line, finding.Rule)));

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

    private sealed record PendingExport(string Format, bool IncludeReview, string Output);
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
/// <param name="Shown">
/// Null to export. The secrets a first request found, as the person was shown them, to let them leave: the system asks
/// the person to confirm, and the file is the one the first request named.
/// </param>
internal sealed record ArtifactExportRequest(string ExpectedEpoch, string Token, string Format, bool IncludeReview, IReadOnlyList<ArtifactExportFinding>? Shown);

/// <summary>A secret found in what would leave: where it is, never the secret.</summary>
/// <param name="Path">The file, as a path inside the artifact.</param>
/// <param name="Line">The line, from 1.</param>
/// <param name="Rule">What was recognized.</param>
/// <param name="Preview">Enough for a person to find it.</param>
internal sealed record ArtifactExportFinding(string Path, int Line, string Rule, string? Preview);

/// <summary>What became of an export.</summary>
/// <param name="Status">
/// <c>ok</c> (the file was written); <c>cancelled</c> (the person chose no file); <c>secrets</c> (secrets were found: nothing was written, and
/// <paramref name="Findings"/> says where); <c>declined</c> (the person did not confirm, or could not be asked); <c>invalid_name</c> (the file is not
/// named as its format asks); <c>invalid</c>; else as for a view.
/// </param>
/// <param name="File">The file that was written; null unless the status is <c>ok</c>.</param>
/// <param name="Findings">The secrets found in what would leave, or that left with the consent of the person.</param>
/// <param name="Losses">What the format could not keep of the artifact.</param>
internal sealed record ArtifactExportResponse(string Status, string? File, IReadOnlyList<ArtifactExportFinding> Findings, IReadOnlyList<string> Losses);
