using System.Collections.Frozen;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Core.IO;
using CodeAlta.Desktop.Artifacts;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>
/// What the page of an artifact asks beyond its frame, where its artifact may: of the plugin it carries
/// (<c>artifact/plugin.invoke</c>), and to save a file where the person says (<c>artifact/download</c>).
/// </content>
internal sealed partial class ArtifactsService
{
    /// <summary>The most calls of the pages of one copy that run at a time: a page that asks for more is told to wait.</summary>
    internal const int MaximumPageCalls = 8;

    // The calls that run, by the copy (`DesktopArtifactViews.CopyOf`): a page that is read again starts with a new
    // bridge, and the calls of the document before may still run.
    private readonly Dictionary<string, int> _pageCalls = new(DesktopArtifactViews.CopyNames);

    /// <summary>
    /// Calls a handler of the plugin an artifact carries, for the page of a view. The engine runs the code only of a
    /// copy that is a folder of a project or that a person trusted, as it is at the call: a view that was opened before
    /// a trust was taken back calls nothing.
    /// </summary>
    [NeoRpcMethod("invoke", TimeoutMilliseconds = 120_000)]
    public async Task<ArtifactInvokeResponse> InvokeAsync(ArtifactInvokeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!ArtifactName.IsValid(request.Handler) || request.Input is { Length: > MaximumOperationJsonLength }) return new("invalid");
        var copy = DesktopArtifactViews.CopyOf(view.Folder);
        lock (_pageCalls)
        {
            var running = _pageCalls.GetValueOrDefault(copy);
            if (running >= MaximumPageCalls) return new("busy");
            _pageCalls[copy] = running + 1;
        }

        try
        {
            JsonDocument? input;
            try
            {
                input = request.Input is { } text ? JsonDocument.Parse(text) : null;
            }
            catch (JsonException)
            {
                return new("invalid");
            }

            using (input)
            {
                var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
                var answer = await _artifacts!.InvokePageHandlerAsync(view.Folder, request.Handler, input?.RootElement.Clone(), place.OfProject, cancellationToken).ConfigureAwait(false);
                var output = answer?.GetRawText();
                // An answer the window does not carry is not given in part.
                return output is { Length: > MaximumOperationJsonLength } ? new("too_large") : new("ok", output);
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Nobody trusted the code of this copy, or its trust was taken back: nothing ran.
            return new("untrusted");
        }
        catch (KeyNotFoundException)
        {
            return new("unknown");
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // The code of the artifact failed: the page is told that it did, and the log why (what a handler throws may
            // name files of this computer, which a page is not told).
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A handler of the code of an artifact failed.");
            return new("failed");
        }
        finally
        {
            lock (_pageCalls)
            {
                if (_pageCalls.GetValueOrDefault(copy) is > 1 and var running) _pageCalls[copy] = running - 1;
                else _pageCalls.Remove(copy);
            }
        }
    }

    /// <summary>The largest file a page saves, in bytes: what the window carries in one message.</summary>
    internal const int MaximumDownloadBytes = 768 * 1024;

    // What a page saves is a document or data, by the end of its name: nothing the system runs when it is opened.
    private static readonly FrozenSet<string> DownloadExtensions = new[]
    {
        ".txt", ".md", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".html", ".svg", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".pdf", ".zip", ".docx", ".xlsx", ".pptx", ".ics", ".vcf", ".log",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // The copies whose page waits for the person to say where a file goes: one dialog of a copy at a time.
    private readonly HashSet<string> _downloading = new(DesktopArtifactViews.CopyNames);

    /// <summary>Gives the name a page may save a file under, or null: a plain name of a file of a kind that is saved, and no path.</summary>
    /// <param name="name">The name the page gave.</param>
    /// <returns>The name, or null when it is none.</returns>
    internal static string? DownloadNameOf(string? name)
    {
        if (name is not { Length: > 0 and <= 100 } || name[0] is '.' or ' ' || name[^1] is '.' or ' ') return null;
        foreach (var character in name)
        {
            if (!(char.IsLetterOrDigit(character) || character is ' ' or '.' or '_' or '-' or '(' or ')')) return null;
        }

        return DownloadExtensions.Contains(Path.GetExtension(name)) && Path.GetFileNameWithoutExtension(name).Length > 0 ? name : null;
    }

    /// <summary>
    /// Saves a file the page of a view made, where the person says in the dialog of the system. Only for a copy whose
    /// manifest asks to save files (<c>capabilities.downloads</c>) and whose code and asks may run, judged at the
    /// call. Nothing leaves the computer by this: the file is written where its user says.
    /// </summary>
    [NeoRpcMethod("download", TimeoutMilliseconds = 600_000)]
    public async Task<ArtifactDownloadResponse> DownloadAsync(ArtifactDownloadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (ChooseSavePath is not { } choose) return new("unavailable");
        if (DownloadNameOf(request.Name) is not { } name || request.Content is not { Length: <= (MaximumDownloadBytes + 2) / 3 * 4 } content) return new("invalid");
        var bytes = new byte[MaximumDownloadBytes];
        if (!Convert.TryFromBase64String(content, bytes, out var length)) return new("invalid");
        var copy = DesktopArtifactViews.CopyOf(view.Folder);
        lock (_downloading)
        {
            if (!_downloading.Add(copy)) return new("busy");
        }

        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            if (_artifacts!.GetTrust(view.Folder, place.OfProject) is not { State: ArtifactTrustState.Project or ArtifactTrustState.Trusted, Subject.Downloads: true }) return new("untrusted");
            var extension = Path.GetExtension(name);
            var output = await choose("Save a file of the artifact", name, extension[1..].ToUpperInvariant(), extension[1..], cancellationToken).ConfigureAwait(false);
            if (output is null) return new("cancelled");
            // The dialog was open as long as the person left it: the copy may save files only if it still may now, and
            // only for a view that is still there.
            if (_views!.Find(view.Token) is null) return new("closed");
            if (_artifacts!.GetTrust(view.Folder, place.OfProject) is not { State: ArtifactTrustState.Project or ArtifactTrustState.Trusted, Subject.Downloads: true }) return new("untrusted");
            // The name the person gave the file is still one of its kind: a page does not choose a kind the person renames into.
            if (!output.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || Directory.Exists(output)) return new("invalid_name");
            // The dialog of the system asked before it gave the name of a file that exists. The file is written beside
            // its place, then put there: the place never holds half a file.
            var arriving = StagedFileReplacement.StagedPathOf(output);
            try
            {
                await File.WriteAllBytesAsync(arriving, bytes.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                await StagedFileReplacement.MoveOverAsync(arriving, output).ConfigureAwait(false);
            }
            finally
            {
                try { File.Delete(arriving); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The failure that brought here is the one that is told. */ }
            }

            return new("ok");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A file of the page of an artifact could not be saved.");
            return new("failed");
        }
        finally
        {
            lock (_downloading) _downloading.Remove(copy);
        }
    }
}

/// <summary>A file the page of an artifact asks to save.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Name">The name the page proposes for the file.</param>
/// <param name="Content">The bytes of the file, in base64.</param>
internal sealed record ArtifactDownloadRequest(string ExpectedEpoch, string Token, string Name, string Content);

/// <summary>What became of a file a page asked to save.</summary>
/// <param name="Status">
/// <c>ok</c>; <c>cancelled</c> (the person closed the dialog); <c>untrusted</c> (the copy may not save files: its
/// manifest does not ask for it, or nobody trusted it); <c>busy</c> (a dialog of this copy is open); <c>invalid</c>
/// (the name or the content); <c>invalid_name</c> (the person gave the file another kind); <c>unavailable</c> (no
/// dialog here); <c>failed</c>; or why the view is not there.
/// </param>
internal sealed record ArtifactDownloadResponse(string Status);

/// <summary>A call of the page of an artifact to the plugin its artifact carries.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Handler">The name of the handler.</param>
/// <param name="Input">What the page sent, as JSON; null for nothing.</param>
internal sealed record ArtifactInvokeRequest(string ExpectedEpoch, string Token, string Handler, string? Input);

/// <summary>What a handler of the plugin of an artifact answered.</summary>
/// <param name="Status">
/// <c>ok</c>; <c>untrusted</c> (the code of this copy does not run: nobody trusted it, or it has none that can be
/// read); <c>unknown</c> (no such handler); <c>busy</c> (too many calls of this copy run); <c>too_large</c> (the answer
/// is larger than the window carries); <c>invalid</c>; <c>failed</c> (the handler failed); or why the view is not there.
/// </param>
/// <param name="Output">What the handler answered, as JSON; null for nothing.</param>
internal sealed record ArtifactInvokeResponse(string Status, string? Output = null);
