using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>The editor of a type: the panel its plugin shows beside the page, and the operations that panel runs.</content>
internal sealed partial class ArtifactsService
{
    /// <summary>The longest input of an operation the window passes on, and the longest output it gives back, in characters.</summary>
    internal const int MaximumOperationJsonLength = 1024 * 1024;

    /// <summary>
    /// Gets what makes the script of a plugin loadable by the window: given the id of the plugin and the script, it
    /// answers the path of its module on the origin of the application and the key of the plugin, or null when the
    /// plugin is not active or the script cannot be served. Null for a host that shows no editor.
    /// </summary>
    internal Func<string, PluginScript, (string Path, string PluginKey)?>? PublishEditor { get; init; }

    // The editor of the type of an artifact, for a copy the window may change: none for a copy that came from outside,
    // which is read and not changed, and none for an artifact this version does not change.
    private ArtifactViewEditor? EditorOf(ArtifactSnapshot artifact, ArtifactPlace place)
    {
        if (place.FromOutside || artifact.Manifest.State != ArtifactManifestState.Current || PublishEditor is not { } publish) return null;
        if (artifact.Type is not { Contribution.Editor: { HasEntry: true } script } type) return null;
        try
        {
            return publish(type.PluginId, script) is { Path.Length: > 0 } served ? new(served.Path, served.PluginKey) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The editor of the type of an artifact could not be served.");
            return null;
        }
    }

    /// <summary>
    /// Runs an operation of the type of the artifact of a view, for the editor of that type: the operation an agent
    /// runs with <c>alta artifact op</c>, with the same input and the same check of the revision. Only the operations of
    /// the type are run, never code the artifact carries, and nothing is run in a copy that came from outside.
    /// </summary>
    [NeoRpcMethod("operate")]
    public async Task<ArtifactOperateResponse> OperateAsync(ArtifactOperateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!ArtifactName.IsValid(request.Operation) || request.Input is { Length: > MaximumOperationJsonLength } || request.ExpectedRevision is { Length: 0 or > 128 }) return new("invalid");
        JsonDocument? input = null;
        try
        {
            if (request.Input is { } text) input = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return new("invalid");
        }

        using (input)
        {
            try
            {
                var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
                if (place.FromOutside) return new("read_only");
                var outcome = await _artifacts!.RunOperationAsync(view.Folder, request.Operation, input?.RootElement, request.ExpectedRevision, place.Repository?.ProjectPath, place.OfProject,
                    allowCode: false, cancellationToken).ConfigureAwait(false);
                var output = outcome.Output?.GetRawText();
                // An output the window does not carry is not given in part: the operation ran, and its revision says so.
                return new("ok", outcome.Revision, outcome.Changed, output is { Length: <= MaximumOperationJsonLength } ? output : null);
            }
            catch (ArtifactConflictException conflict)
            {
                // The artifact changed since the revision the editor shows: nothing ran.
                return new("changed", conflict.CurrentRevision);
            }
            catch (ArtifactOperationException refused)
            {
                // What the operation says of its input, for the panel that gave it.
                return new("refused", Code: refused.Code, Message: OneLine(refused.Message, 500));
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                // An artifact this version does not change, or whose type has no such operation.
                if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "An operation of the editor of an artifact was not run.");
                return new("read_only", Message: OneLine(exception.Message, 500));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "An operation of the editor of an artifact failed.");
                return new("failed");
            }
        }
    }
}

/// <summary>The editor of the type of an artifact: the script of its plugin the window shows beside the page.</summary>
/// <param name="Path">The path of its module on the origin of the application.</param>
/// <param name="PluginKey">The key of the plugin of the type, as the window names a plugin.</param>
internal sealed record ArtifactViewEditor(string Path, string PluginKey);

/// <summary>An operation of the type of an artifact, asked by its editor.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Operation">The name of the operation.</param>
/// <param name="Input">Its input, as JSON; null for none.</param>
/// <param name="ExpectedRevision">The revision the editor shows: the operation is refused when the artifact changed since. Null to run it on the artifact as it is.</param>
internal sealed record ArtifactOperateRequest(string ExpectedEpoch, string Token, string Operation, string? Input, string? ExpectedRevision);

/// <summary>What an operation did.</summary>
/// <param name="Status">
/// <c>ok</c>; <c>changed</c> (the artifact changed since the revision given: nothing ran, and <paramref name="Revision"/> is the one it has);
/// <c>refused</c> (the operation refused its input: see <paramref name="Code"/> and <paramref name="Message"/>); <c>read_only</c> (a copy
/// that came from outside, an artifact this version does not change, or no such operation); <c>invalid</c>; <c>failed</c>; or why the view is not there.
/// </param>
/// <param name="Revision">The revision of the artifact after the operation, or the one it has when it changed meanwhile.</param>
/// <param name="Changed">The files the operation changed, as paths inside the artifact.</param>
/// <param name="Output">What the operation answered, as JSON; null for nothing.</param>
/// <param name="Code">The code of a refusal, as the operation gives it.</param>
/// <param name="Message">What the operation says is wrong.</param>
internal sealed record ArtifactOperateResponse(string Status, string? Revision = null, IReadOnlyList<string>? Changed = null, string? Output = null, string? Code = null, string? Message = null);
