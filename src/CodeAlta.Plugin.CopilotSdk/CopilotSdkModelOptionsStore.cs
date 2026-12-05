using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Agent;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugin.CopilotSdk;

/// <summary>The catalog shared by discovery and turns, and the routing choices kept across provider restarts.</summary>
internal sealed class CopilotSdkModelOptionsStore(string path)
{
    private readonly FilePathLocks _writers = new();
    private IReadOnlyList<AgentModelInfo>? _models;

    public IReadOnlyList<AgentModelInfo>? Models
    {
        get => Volatile.Read(ref _models);
        set => Volatile.Write(ref _models, value);
    }

    public Dictionary<string, string> Read()
    {
        using var stream = StagedFileReplacement.OpenReplacedFile(path);
        try
        {
            return stream is null ? [] : JsonSerializer.Deserialize(stream, CopilotSdkOptionsJsonContext.Default.DictionaryStringString) ?? [];
        }
        catch (JsonException) { return []; }
    }

    // The option ids are unique across these two virtual models. Another runtime of this provider can
    // change a choice while a session stays open, so read it before a routed turn, not just on startup.
    public string? Selected(string modelId, string optionId, AgentModelInfo? requestModel)
    {
        var models = Models;
        var listed = models?.FirstOrDefault(m => m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        var requestOption = requestModel?.Options?.FirstOrDefault(o => o.Id == optionId);
        var option = models is null ? requestOption : listed?.Options?.FirstOrDefault(o => o.Id == optionId);
        var chosen = Read().GetValueOrDefault(optionId);
        if (option is null) return models is null && requestModel?.Options is null ? chosen : null;
        if (chosen is not null && option.Values.Any(v => v.Value == chosen)) return chosen;
        return requestOption is not null && option.Values.Any(v => v.Value == requestOption.Value) ? requestOption.Value : option.Value;
    }

    public async Task ChooseAsync(string optionId, string value, CancellationToken ct)
    {
        using var writer = await _writers.AcquireAsync(path, ct).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var held = await LockFile.AcquireAsync(path + ".lock", ct).ConfigureAwait(false);
        var choices = Read();
        choices[optionId] = value;
        await SafeFile.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(choices, CopilotSdkOptionsJsonContext.Default.DictionaryStringString), ct).ConfigureAwait(false);
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class CopilotSdkOptionsJsonContext : JsonSerializerContext;
