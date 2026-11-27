using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Artifacts;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>The tweaks of an artifact: the controls its manifest declares, shown beside its page and saved from there.</content>
internal sealed partial class ArtifactsService
{
    /// <summary>The longest value of a tweak, as a text.</summary>
    internal const int MaximumTweakValueLength = 500;

    /// <summary>
    /// Saves the values the person chose for the tweaks of the artifact of a view: they become the values its page
    /// starts with. It runs the operation of its type that an agent runs (<c>set-tweaks</c>), with the controls the
    /// manifest declares and their new values; a value that its control does not allow is refused, and so is a save in
    /// a copy that came from outside, which is read and not changed.
    /// </summary>
    [NeoRpcMethod("saveTweaks")]
    public async Task<ArtifactTweaksResponse> SaveTweaksAsync(ArtifactTweaksRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (request.Values is not { Count: > 0 and <= 64 } values || values.Any(static value => value is null || string.IsNullOrEmpty(value.Id) || value.Value is not { Length: <= MaximumTweakValueLength })
            || values.Select(static value => value.Id).Distinct(StringComparer.Ordinal).Count() != values.Count)
        {
            return new("invalid");
        }

        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            if (place.FromOutside) return new("read_only");
            // The manifest and the revision it is read at: the save is for that revision, so that what somebody else
            // changed meanwhile is not written over.
            var artifact = _artifacts!.Open(view.Folder, place.Repository?.ProjectPath);
            if (artifact.Manifest is not { State: ArtifactManifestState.Current, Manifest.Tweaks: { Count: > 0 } declared }) return new("read_only");
            var controls = new JsonArray();
            foreach (var tweak in declared)
            {
                // The control as the operation takes it: what the manifest declares of it.
                var control = new JsonObject { ["id"] = tweak.Id, ["label"] = tweak.Label, ["kind"] = tweak.Kind };
                if (tweak.Default is { } before) control["default"] = JsonNode.Parse(before.GetRawText());
                if (tweak.Min is { } min) control["min"] = min;
                if (tweak.Max is { } max) control["max"] = max;
                if (tweak.Step is { } step) control["step"] = step;
                if (tweak.Options is { } options) control["options"] = new JsonArray([.. options.Select(static option => JsonNode.Parse(option.GetRawText()))]);
                // And what this version does not know of it, which the operation keeps.
                foreach (var (name, extra) in tweak.Extra ?? []) control[name] = JsonNode.Parse(extra.GetRawText());
                if (values.FirstOrDefault(value => value.Id == tweak.Id) is { } chosen)
                {
                    if (ValueOf(tweak, chosen.Value) is not { } value) return new("invalid");
                    control["default"] = value;
                }

                controls.Add(control);
            }

            if (values.Any(value => declared.All(tweak => tweak.Id != value.Id))) return new("invalid");
            using var input = JsonDocument.Parse(new JsonObject { ["tweaks"] = controls }.ToJsonString());
            await _artifacts.RunOperationAsync(view.Folder, "set-tweaks", input.RootElement, artifact.Revision, place.Repository?.ProjectPath, place.OfProject, allowCode: false, cancellationToken)
                .ConfigureAwait(false);
            return new("ok");
        }
        catch (ArtifactConflictException)
        {
            // The artifact changed while the values were being saved: the tab shows it again, and the person saves again.
            return new("changed");
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            // An artifact this version does not change, or whose type has no such operation.
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The tweaks of an artifact could not be saved.");
            return new("read_only");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or CodeAlta.Plugins.Abstractions.ArtifactOperationException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "The tweaks of an artifact could not be saved.");
            return new("failed");
        }
    }

    /// <summary>
    /// Gives the value of a tweak as its control allows it: a number within its bounds, a choice among its options, a
    /// colour, yes or no, or a text. Null when the control does not allow the value.
    /// </summary>
    /// <param name="tweak">The control.</param>
    /// <param name="value">The value, as a text.</param>
    /// <returns>The value as the manifest keeps it; null when it is refused.</returns>
    internal static JsonNode? ValueOf(ArtifactTweak tweak, string value)
    {
        switch (TweakKind(tweak))
        {
            case "number":
                return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && !(number < tweak.Min) && !(number > tweak.Max)
                    && OnStep(tweak, number) ? JsonValue.Create(number) : null;
            case "boolean":
                return value is "true" or "false" ? JsonValue.Create(value == "true") : null;
            case "select":
                // The option as the manifest has it: a number stays a number.
                foreach (var option in tweak.Options ?? [])
                {
                    if (TextOf(option) == value) return JsonNode.Parse(option.GetRawText());
                }

                return null;
            case "color":
                return value.Length is 4 or 7 && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0 ? JsonValue.Create(value) : null;
            default:
                return value.Any(char.IsControl) ? null : JsonValue.Create(value);
        }
    }

    // Whether a number is one its control steps on: from its lowest value, by its step.
    private static bool OnStep(ArtifactTweak tweak, double number)
    {
        if (tweak.Step is not { } step || tweak.Min is not { } min) return true;
        var steps = (number - min) / step;
        return Math.Abs(steps - Math.Round(steps)) < 1e-6;
    }

    // The kind of control the window shows for a tweak: what its manifest says, among those the window has; a text otherwise.
    private static string TweakKind(ArtifactTweak tweak) => tweak.Kind switch
    {
        "number" or "range" => "number",
        "boolean" or "toggle" => "boolean",
        "select" or "choice" when tweak.Options is { Count: > 0 } => "select",
        "color" => "color",
        _ => "text",
    };

    // A value of the manifest as the text a control shows: a number as it is written everywhere, yes or no, a text.
    private static string? TextOf(JsonElement? value) => value is not { } element ? null : element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetDouble().ToString(CultureInfo.InvariantCulture),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    // The tweaks of a manifest, as the window shows them: nothing a control does not allow is given as its value.
    private static ArtifactViewTweak[] TweaksOf(ArtifactManifest manifest)
        => [.. (manifest.Tweaks ?? []).Where(static tweak => tweak is { Id: not null, Label: not null }).Select(static tweak =>
        {
            var kind = TweakKind(tweak);
            var value = TextOf(tweak.Default) is { Length: <= MaximumTweakValueLength } text && ValueOf(tweak, text) is not null ? text : null;
            return new ArtifactViewTweak(tweak.Id!, tweak.Label!.Length <= 80 ? tweak.Label : tweak.Label[..80], kind, value, tweak.Min, tweak.Max, tweak.Step,
                kind == "select" ? [.. tweak.Options!.Select(static option => TextOf(option)).Where(static option => option is { Length: <= MaximumTweakValueLength }).Select(static option => option!).Take(64)] : []);
        })];
}

/// <summary>A tweak of an artifact, as the window shows it: a control, and the value the page starts with.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Label">Its label.</param>
/// <param name="Kind">The control: <c>number</c>, <c>boolean</c>, <c>select</c>, <c>color</c> or <c>text</c>.</param>
/// <param name="Value">The value the page starts with, as a text; null when the manifest gives none its control allows.</param>
/// <param name="Min">The lowest value of a number.</param>
/// <param name="Max">The highest value of a number.</param>
/// <param name="Step">The step of a number.</param>
/// <param name="Options">The values of a choice.</param>
internal sealed record ArtifactViewTweak(string Id, string Label, string Kind, string? Value, double? Min, double? Max, double? Step, IReadOnlyList<string> Options);

/// <summary>A request to save values of the tweaks of the artifact of a view.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Values">The values, each for a tweak the manifest declares.</param>
internal sealed record ArtifactTweaksRequest(string ExpectedEpoch, string Token, IReadOnlyList<ArtifactTweakValue> Values);

/// <summary>The value of a tweak.</summary>
/// <param name="Id">The id of the tweak.</param>
/// <param name="Value">Its value, as a text.</param>
internal sealed record ArtifactTweakValue(string Id, string Value);

/// <summary>What became of a request about the tweaks of an artifact.</summary>
/// <param name="Status"><c>ok</c>; <c>invalid</c> (a value its control does not allow, or a tweak the manifest does not declare); <c>changed</c> (the artifact changed meanwhile: nothing was saved); <c>read_only</c> (the artifact is shown, not changed); else as for a view.</param>
internal sealed record ArtifactTweaksResponse(string Status);
