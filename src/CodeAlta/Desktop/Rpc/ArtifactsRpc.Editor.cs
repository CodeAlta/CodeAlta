using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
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
    /// Gets what makes the script of a running plugin loadable by the window: given the key of the plugin and the
    /// script, it answers the path of its module on the origin of the application, or null when the plugin is not
    /// active, is not available where the window is, or the script cannot be served. Null for a host that shows no editor.
    /// </summary>
    internal Func<string, PluginScript, string?, string?>? PublishEditor { get; init; }

    // The type whose editor may change an artifact: none for a copy that came from outside or through a link, which is
    // read and not changed, none for an artifact this version does not change (a manifest or a version of its type
    // that is not the current one), and none for a type without an editor.
    private static ArtifactTypeRegistration? EditedBy(ArtifactSnapshot artifact, ArtifactPlace place)
        => !place.FromOutside && artifact.Manifest is { State: ArtifactManifestState.Current, Manifest: { } manifest }
            && artifact.Type is { Contribution.Editor.HasEntry: true, PluginKey.Length: > 0 } type && manifest.TypeVersion == type.Contribution.CurrentTypeVersion
                ? type
                : null;

    // The script each open view was given as its editor, by the token of the view: what its stamp asks about again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string PluginKey, PluginScript Script)> _editors = new(StringComparer.Ordinal);

    // The editor of the type of an artifact, as the window loads it.
    private ArtifactViewEditor? EditorOf(ArtifactSnapshot artifact, ArtifactPlace place, string? space)
        => EditedBy(artifact, place) is { } type && Published(type.PluginKey!, type.Contribution.Editor!, space) is { } path ? new(path, type.PluginKey!) : null;

    // Remembers the editor a view was given, and marks its stamp with it.
    private string WithEditor(string stamp, string token, ArtifactSnapshot artifact, ArtifactViewEditor? editor)
    {
        if (editor is null || artifact.Type?.Contribution.Editor is not { } script) return stamp;
        _editors[token] = (editor.PluginKey, script);
        return $"{stamp}:{editor.Path}";
    }

    // The stamp of a view with the editor it was given, as the plugin of its type serves that script now: a plugin
    // that was loaded again serves it elsewhere, and one that is gone does not serve it, so the tab opens the view again.
    private string EditorStampOf(string stamp, DesktopArtifactView view)
        => _editors.TryGetValue(view.Token, out var given) ? $"{stamp}:{Published(given.PluginKey, given.Script, view.Space) ?? "gone"}" : stamp;

    // (In the space of the view: a window that shows another space does not take the editor of this one away.)
    private string? Published(string pluginKey, PluginScript script, string? space)
    {
        if (PublishEditor is not { } publish) return null;
        try
        {
            return publish(pluginKey, script, space) is { Length: > 0 } path ? path : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The editor of the type of an artifact could not be served.");
            return null;
        }
    }

    /// <summary>
    /// Lists the types of artifact the running plugins bring, for the choice of a type beside the prompt: those every
    /// project uses, and those of the plugins of the project whose folder is given.
    /// </summary>
    [NeoRpcMethod("types")]
    public ArtifactTypesResponse Types(ArtifactTypesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null) return new("unavailable", []);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", []);
        // The folder of a project, as the window knows it: a full path, which says which plugins of a project bring types.
        string? project = null;
        if (request.ProjectPath is { } given)
        {
            if (given.Length is 0 or > 4096 || given.Any(char.IsControl) || !Path.IsPathFullyQualified(given)) return new("invalid", []);
            try
            {
                project = Path.GetFullPath(given);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new("invalid", []);
            }
        }

        if (!IsSpace(request.Space)) return new("invalid", []);
        // The types of the space the window shows: a plugin brings its types to the spaces it is assigned to.
        var types = _artifacts.InSpace(request.Space).GetTypes(project);
        return new("ok", [.. types.Take(MaximumListedTypes).Select(static type => type.Contribution).Select(static type =>
            new ArtifactTypeCard(
                type.Id,
                type.DisplayName,
                type.Description,
                type.Icon,
                type.Color,
                type.Command,
                type.SkillName,
                type.AgentPromptName,
                type.OfferedProtocols.Count > 0 ? [.. type.OfferedProtocols.Select(static p => p.Protocol)] : null,
                type.InputSlots.Count > 0 ? [.. type.InputSlots.Select(static s => new ArtifactInputSlotCard(s.Slot, s.DisplayName, s.AcceptedProtocols, s.Required, s.MaxCount, s.Description))] : null))]) { More = types.Count > MaximumListedTypes };
    }

    /// <summary>The most types of artifact the window is told of.</summary>
    internal const int MaximumListedTypes = 64;

    /// <summary>
    /// Runs an operation of the type of the artifact of a view, for the editor of that type: the operation an agent
    /// runs with <c>alta artifact op</c>, with the same input, always at the revision the editor shows. Only the
    /// operations of the type are run, never code the artifact carries, and only in an artifact whose view has an
    /// editor: nothing is run in a copy that came from outside, or in an artifact whose type has no editor.
    /// </summary>
    [NeoRpcMethod("operate")]
    public async Task<ArtifactOperateResponse> OperateAsync(ArtifactOperateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!ArtifactName.IsValid(request.Operation) || request.Input is { Length: > MaximumOperationJsonLength } || request.ExpectedRevision is not { Length: > 0 and <= 128 }) return new("invalid");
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
                // What the view was given an editor for is judged again: the copy, its manifest and its type as they are now.
                if (EditedBy(Of(view).Open(view.Folder, place.Repository?.ProjectPath), place) is null) return new("read_only");
                ArtifactOperationOutcome outcome;
                try
                {
                    outcome = await Of(view).RunOperationAsync(view.Folder, request.Operation, input?.RootElement, request.ExpectedRevision, place.Repository?.ProjectPath, place.OfProject,
                        allowCode: false, includeDiagnostics: false, cancellationToken).ConfigureAwait(false);
                }
                catch (ArtifactConflictException conflict) when (SupportsGuardedDisjointRebase(request.Operation, input?.RootElement) && !string.IsNullOrEmpty(conflict.CurrentRevision))
                {
                    // Disjoint rebase once: ONLY for operations that explicitly validate BOTH content and structural
                    // guards (`replace-text`, `set-cell`, `set-frames`). Retry once at the fresh revision so concurrent
                    // edits to disjoint slides/nodes commit cleanly while same-span or structural collisions fail closed.
                    outcome = await Of(view).RunOperationAsync(view.Folder, request.Operation, input?.RootElement, conflict.CurrentRevision, place.Repository?.ProjectPath, place.OfProject,
                        allowCode: false, includeDiagnostics: false, cancellationToken).ConfigureAwait(false);
                }
                var output = outcome.Output?.GetRawText();
                var nextStamp = EditorStampOf(StampOf(ArtifactService.GetStamp(view.Folder), Of(view).GetTrust(view.Folder, place.OfProject)), view);
                var undo = outcome.Undo is { } u ? new ArtifactUndoPayload(u.Operation, u.Input?.GetRawText(), u.Label) : null;
                // An output the window does not carry is not given in part: the operation ran, and its revision says so.
                return new("ok", outcome.Revision, outcome.Changed, output is { Length: <= MaximumOperationJsonLength } ? output : null,
                    Stamp: nextStamp, HotApplied: outcome.HotApplied, Undo: undo);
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

    private static bool SupportsGuardedDisjointRebase(string operation, JsonElement? input)
    {
        if (input is not { ValueKind: JsonValueKind.Object } obj) return false;
        static bool HasNonEmptyString(JsonElement parent, string a, string? b = null)
            => (parent.TryGetProperty(a, out var pa) && pa.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pa.GetString()))
               || (b is not null && parent.TryGetProperty(b, out var pb) && pb.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pb.GetString()));

        if (string.Equals(operation, "replace-text", StringComparison.Ordinal)
            || string.Equals(operation, "set-cell", StringComparison.Ordinal))
        {
            return HasNonEmptyString(obj, "beforeHash")
                && HasNonEmptyString(obj, "structuralGuard", "beforeStructureHash");
        }

        if (string.Equals(operation, "set-frames", StringComparison.Ordinal))
        {
            if ((!obj.TryGetProperty("frames", out var frames) && !obj.TryGetProperty("items", out frames))
                || frames.ValueKind != JsonValueKind.Array
                || frames.GetArrayLength() == 0)
            {
                return false;
            }

            foreach (var item in frames.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return false;
                if (!HasNonEmptyString(item, "beforeHash", "expectedOpeningLineSha256")) return false;
                if (!HasNonEmptyString(item, "structuralGuard", "expectedStructuralGuard")) return false;
            }

            return true;
        }

        return false;
    }
}

/// <summary>Asks for the types of artifact.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="ProjectPath">The folder of the project whose plugins bring types of their own; null for the types every project uses.</param>
/// <param name="Space">The space the window shows: the types are those of the plugins assigned to it; null for no space.</param>
internal sealed record ArtifactTypesRequest(string ExpectedEpoch, string? ProjectPath, string? Space = null);

/// <summary>The types of artifact.</summary>
/// <param name="Status"><c>ok</c>, <c>invalid</c>, <c>stale_epoch</c> or <c>unavailable</c>.</param>
/// <param name="Types">The types, one per id.</param>
internal sealed record ArtifactTypesResponse(string Status, IReadOnlyList<ArtifactTypeCard> Types)
{
    /// <summary>Gets a value indicating whether there are more types than the window is told of.</summary>
    public bool More { get; init; }
}

/// <summary>An optional or required input slot declared by an artifact type.</summary>
internal sealed record ArtifactInputSlotCard(string Slot, string DisplayName, IReadOnlyList<string> AcceptedProtocols, bool Required, int MaxCount, string? Description = null);

/// <summary>A type of artifact, as its card shows it.</summary>
internal sealed record ArtifactTypeCard(
    string Id,
    string Name,
    string Description,
    string? Icon,
    string? Color,
    string Command,
    string? Skill,
    string? AgentPrompt = null,
    IReadOnlyList<string>? OfferedProtocols = null,
    IReadOnlyList<ArtifactInputSlotCard>? InputSlots = null);

/// <summary>Inverse operation payload returned by a mutating operation for host per-tab Undo/Redo.</summary>
internal sealed record ArtifactUndoPayload(string Operation, string? Input = null, string? Label = null);

/// <summary>The editor of the type of an artifact: the script of its plugin the window shows beside the page.</summary>
/// <param name="Path">The path of its module on the origin of the application.</param>
/// <param name="PluginKey">The key of the plugin of the type, as the window names a plugin.</param>
internal sealed record ArtifactViewEditor(string Path, string PluginKey);

/// <summary>An operation of the type of an artifact, asked by its editor.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Operation">The name of the operation.</param>
/// <param name="Input">Its input, as JSON; null for none.</param>
/// <param name="ExpectedRevision">The revision the editor shows: the operation is refused when the artifact changed since.</param>
internal sealed record ArtifactOperateRequest(string ExpectedEpoch, string Token, string Operation, string? Input, string ExpectedRevision);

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
internal sealed record ArtifactOperateResponse(
    string Status,
    string? Revision = null,
    IReadOnlyList<string>? Changed = null,
    string? Output = null,
    string? Code = null,
    string? Message = null,
    string? Stamp = null,
    bool HotApplied = false,
    ArtifactUndoPayload? Undo = null);
