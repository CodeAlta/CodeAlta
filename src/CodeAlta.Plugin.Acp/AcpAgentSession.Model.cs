using System.Text.Json;
using CodeAlta.Acp;
using CodeAlta.Agent.Runtime;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Acp;

// The model, the reasoning effort and the options of the model in the session of the agent, set through its
// configuration options.
internal sealed partial class AcpAgentSession
{
    // Pre-override model and thought level captured only when a temporary per-run override (such as an activated
    // skill) modifies the live connection, so the next ordinary turn restores the previous value without ever
    // overwriting another model's own native default.
    private Connection? _temporaryOverrideConnection;
    private bool _hasTemporaryModelChange;
    private string? _preTemporaryModelValue;
    private bool _hasTemporaryThoughtChange;
    private string? _preTemporaryThoughtModelValue;
    private string? _preTemporaryThoughtValue;

    // Sets the model the turn asks for, then the values chosen in CodeAlta for its other options (its context, a fast
    // mode, a toggle of thinking), then its reasoning effort when the model offers it, last as an option may change the
    // efforts: the options of an agent change with its model, so they are read again after each change.
    private async Task ApplyModelAsync(AgentTurnRequest request, CancellationToken cancellationToken)
    {
        var connection = _connection!;
        if (!ReferenceEquals(_temporaryOverrideConnection, connection))
        {
            _temporaryOverrideConnection = connection;
            _hasTemporaryModelChange = false;
            _preTemporaryModelValue = null;
            _hasTemporaryThoughtChange = false;
            _preTemporaryThoughtModelValue = null;
            _preTemporaryThoughtValue = null;
        }

        if (!string.IsNullOrWhiteSpace(request.ModelId) &&
            AcpConfigOptions.Find(connection.ConfigOptions, "model") is { } model &&
            _options.Quirks.ListedModelId(request.ModelId, [.. AcpConfigOptions.Values(model).Select(static value => value.Value)]) is { } listed)
        {
            var currentModelValue = AcpJson.GetString(model, "currentValue");
            if (!string.Equals(currentModelValue, listed, StringComparison.Ordinal))
            {
                // Restore any pending temporary thought_level change before switching models so the previous skill's
                // temporary effort does not bleed into the next model as its apparent native default.
                await RestoreTemporaryThoughtIfPendingAsync(connection, cancellationToken).ConfigureAwait(false);
                if (request.IsTemporaryModelOverride && !_hasTemporaryModelChange)
                {
                    _hasTemporaryModelChange = true;
                    _preTemporaryModelValue = currentModelValue;
                }
                else if (!request.IsTemporaryModelOverride)
                {
                    _hasTemporaryModelChange = false;
                    _preTemporaryModelValue = null;
                }

                await SetOptionAsync(connection, AcpJson.GetString(model, "id") ?? "model", listed, cancellationToken).ConfigureAwait(false);
            }
            else if (!request.IsTemporaryModelOverride)
            {
                _hasTemporaryModelChange = false;
                _preTemporaryModelValue = null;
            }

            // Only once the session runs that model: a model the agent does not list leaves it on another one, whose
            // options are not those chosen for the model asked for.
            if (AcpConfigOptions.Find(connection.ConfigOptions, "model") is { } chosenModel &&
                string.Equals(AcpJson.GetString(chosenModel, "currentValue"), listed, StringComparison.Ordinal))
            {
                await ApplyChoicesAsync(connection, listed, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.IsNullOrWhiteSpace(request.ModelId) &&
                 _hasTemporaryModelChange)
        {
            var restoreModel = _preTemporaryModelValue;
            _hasTemporaryModelChange = false;
            _preTemporaryModelValue = null;
            if (!string.IsNullOrWhiteSpace(restoreModel) &&
                AcpConfigOptions.Find(connection.ConfigOptions, "model") is { } currentModel &&
                !string.Equals(AcpJson.GetString(currentModel, "currentValue"), restoreModel, StringComparison.Ordinal))
            {
                await RestoreTemporaryThoughtIfPendingAsync(connection, cancellationToken).ConfigureAwait(false);
                await SetOptionAsync(connection, AcpJson.GetString(currentModel, "id") ?? "model", restoreModel, cancellationToken).ConfigureAwait(false);
            }
        }

        var activeModelValue = AcpConfigOptions.Find(connection.ConfigOptions, "model") is { } activeModel
            ? AcpJson.GetString(activeModel, "currentValue")
            : null;

        if (request.ReasoningEffort is { } effort &&
            AcpConfigOptions.EffortOption(connection.ConfigOptions) is { } thought &&
            AcpConfigOptions.EffortValue(connection.ConfigOptions, effort) is { } value)
        {
            var currentThoughtValue = AcpJson.GetString(thought, "currentValue");
            if (!string.Equals(currentThoughtValue, value, StringComparison.Ordinal))
            {
                if (request.IsTemporaryModelOverride &&
                    (!_hasTemporaryThoughtChange || !string.Equals(_preTemporaryThoughtModelValue, activeModelValue, StringComparison.Ordinal)))
                {
                    _hasTemporaryThoughtChange = true;
                    _preTemporaryThoughtModelValue = activeModelValue;
                    _preTemporaryThoughtValue = currentThoughtValue;
                }
                else if (!request.IsTemporaryModelOverride)
                {
                    _hasTemporaryThoughtChange = false;
                    _preTemporaryThoughtModelValue = null;
                    _preTemporaryThoughtValue = null;
                }

                await SetOptionAsync(connection, AcpJson.GetString(thought, "id") ?? "thought_level", value, cancellationToken).ConfigureAwait(false);
            }
            else if (!request.IsTemporaryModelOverride)
            {
                _hasTemporaryThoughtChange = false;
                _preTemporaryThoughtModelValue = null;
                _preTemporaryThoughtValue = null;
            }
        }
        else if (request.ReasoningEffort is null &&
                 _hasTemporaryThoughtChange)
        {
            await RestoreTemporaryThoughtIfPendingAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RestoreTemporaryThoughtIfPendingAsync(Connection connection, CancellationToken cancellationToken)
    {
        if (!_hasTemporaryThoughtChange)
        {
            return;
        }

        var restoreThought = _preTemporaryThoughtValue;
        var restoreForModel = _preTemporaryThoughtModelValue;
        _hasTemporaryThoughtChange = false;
        _preTemporaryThoughtModelValue = null;
        _preTemporaryThoughtValue = null;
        var currentModelValue = AcpConfigOptions.Find(connection.ConfigOptions, "model") is { } currentModel
            ? AcpJson.GetString(currentModel, "currentValue")
            : null;
        if (!string.IsNullOrWhiteSpace(restoreThought) &&
            string.Equals(currentModelValue, restoreForModel, StringComparison.Ordinal) &&
            AcpConfigOptions.EffortOption(connection.ConfigOptions) is { } currentThought &&
            !string.Equals(AcpJson.GetString(currentThought, "currentValue"), restoreThought, StringComparison.Ordinal))
        {
            await SetOptionAsync(connection, AcpJson.GetString(currentThought, "id") ?? "thought_level", restoreThought, cancellationToken).ConfigureAwait(false);
        }
    }

    // Read at each turn: the options are chosen in any runtime of the provider, in any CodeAlta of the profile. A value the
    // agent no longer offers is left out.
    private async Task ApplyChoicesAsync(Connection connection, string modelId, CancellationToken cancellationToken)
    {
        foreach (var (optionId, chosen) in _options.ModelStore?.ChoicesOf(_options.ProviderKey, modelId) ?? new Dictionary<string, string>())
        {
            if (FindOption(connection.ConfigOptions, optionId) is { } option &&
                AcpConfigOptions.Values(option).Any(offered => string.Equals(offered.Value, chosen, StringComparison.Ordinal)) &&
                !string.Equals(AcpConfigOptions.CurrentValue(option), chosen, StringComparison.Ordinal))
            {
                await SetOptionAsync(connection, optionId, chosen, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static JsonElement? FindOption(JsonElement options, string id)
    {
        if (options.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in options.EnumerateArray())
            {
                if (string.Equals(AcpJson.GetString(option, "id"), id, StringComparison.Ordinal))
                {
                    return option;
                }
            }
        }

        return null;
    }

    private async Task SetOptionAsync(Connection connection, string configId, string value, CancellationToken cancellationToken)
    {
        var isBoolean = FindOption(connection.ConfigOptions, configId) is { } option &&
            string.Equals(AcpJson.GetString(option, "type"), "boolean", StringComparison.Ordinal);
        var request = isBoolean && bool.TryParse(value, out var boolValue)
            ? AcpConfigOptions.CreateSetBooleanRequest(connection.AgentSessionId, configId, boolValue)
            : AcpConfigOptions.CreateSetRequest(connection.AgentSessionId, configId, value);
        try
        {
            var response = await connection.Client.SessionSetConfigOptionAsync(request, Timeout(cancellationToken)).ConfigureAwait(false);
            SetConfigOptions(connection, JsonSerializer.SerializeToElement(response.ConfigOptions, AcpClient.CreateJsonSerializerOptions()));
        }
        catch (AcpJsonRpcException ex)
        {
            // The agent refused the value: the turn goes on with the one it has.
            _logger?.Info($"{_options.AgentName} refused {configId} = {value}: {ex.Message}");
        }
    }
}
