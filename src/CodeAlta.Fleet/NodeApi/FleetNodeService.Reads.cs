using System.Text.Json;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Fleet.NodeApi;

// sessions.read and sessions.act: a device reads a session the way the person reads it on this machine, by the alta command
// of the list of FleetSessionReads, and does the few small things that start no work (take a queued prompt back, change the
// provider, archive, stop a job). The machine builds each command from checked values; who may see the session is decided
// here as for sessions.history, and a list of sessions is cut to those the caller may see.
public sealed partial class FleetNodeService
{
    private async Task RequireAgentScopeAsync(string sessionId, FleetAgentReadScope scope, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(scope.SpaceId) || !FleetAgentRequestDocuments.IsValidFloor(scope.Floor))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "The agent's space and floor are required.");
        if (!SameId(scope.SpaceId, await _host.RuntimeService.GetSessionSpaceIdAsync(sessionId, cancellationToken).ConfigureAwait(false)))
            throw new FleetException(FleetNodeErrorCodes.AgentRequestDenied, null, "An agent reaches only the sessions of its own space.");
        RequireAgentSpace(scope.SpaceId);
        await RequireAgentFloorAsync(sessionId, scope.Floor, cancellationToken).ConfigureAwait(false);
    }

    private void RegisterReads(FleetNodeCaller caller)
    {
        Register(FleetNodeMethods.SessionsRead, FleetNodeMethods.SessionsAct, agent: false);
        Register(FleetNodeMethods.SessionsAgentRead, FleetNodeMethods.SessionsAgentAct, agent: true);

        void Register(string read, string act, bool agent)
        {
            On(caller, read, Access.View, FleetNodeJsonContext.Default.FleetSessionReadParams, FleetNodeJsonContext.Default.FleetSessionReadResult,
                (call, parameters, token) => ReadSessionAsync(call, parameters, acts: false, agent, token));
            On(caller, act, Access.Drive, FleetNodeJsonContext.Default.FleetSessionReadParams, FleetNodeJsonContext.Default.FleetSessionReadResult,
                (call, parameters, token) => Once(call, FleetNodeJsonContext.Default.FleetSessionReadResult, () => ReadSessionAsync(call, parameters, acts: true, agent, CancellationToken.None)));
        }
    }

    private async Task<FleetSessionReadResult> ReadSessionAsync(FleetNodeCall call, FleetSessionReadParams parameters, bool acts, bool agent, CancellationToken cancellationToken)
    {
        var alta = _options.Alta ?? throw new FleetException(FleetNodeErrorCodes.Unavailable, null, "This machine answers no read of its sessions.");
        var args = FleetSessionReads.Build(parameters, out var spec);
        if (spec.Acts != acts)
            throw new FleetException(FleetErrorCodes.InvalidParams, null, spec.Acts ? $"'{spec.Name}' changes the session: it goes by sessions.act." : $"'{spec.Name}' is a read: it goes by sessions.read.");
        if (agent != (parameters.AgentScope is not null) || (agent && spec.Name is not
            ("session.status" or "session.turns" or "session.events" or "session.tail" or "session.queued" or "session.unqueue" or "session.unsteer")))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "An agent call requires a scoped session read or take-back.");
        var ownOnly = call.Device is { OwnSessionsOnly: true };
        if (acts)
        {
            RequireWork();
            RequireNotHalted();
        }

        if (spec.Target == FleetSessionReads.Target.Machine)
        {
            // What the machine has (its projects, its providers, its models) is for the devices of its owner: a person a team
            // machine lets in reads what node.info gives them.
            if (ownOnly && !spec.ListsSessions) throw new FleetException(FleetErrorCodes.Forbidden, null, "This is read by the devices of the owner of the machine.");
        }
        else
        {
            // A Private session is not shown to exist; one of another person was refused before the handler (RequireOwnSession).
            var session = await RequireViewedSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
            if (_host.RuntimeService.Relinquishments.ListRelinquished().Contains(parameters.SessionId!)) throw SessionNotFound(parameters.SessionId!);
            if (parameters.AgentScope is { } scope)
            {
                await RequireAgentScopeAsync(session.SessionId, scope, cancellationToken).ConfigureAwait(false);
            }
        }

        // Archiving the sessions below one reaches sessions the caller may not see on a team machine.
        if (ownOnly && parameters.Options?.ContainsKey("with-children") == true)
            throw new FleetException(FleetErrorCodes.Forbidden, null, "On a team machine a session is archived alone.");
        if (parameters.Options?.ContainsKey("with-children") == true)
        {
            var children = await alta(["session", "children", parameters.SessionId!, "--recursive"], FleetSessionReads.MaxBytes, cancellationToken).ConfigureAwait(false);
            if (children.ExitCode != 0 || children.Truncated) throw new FleetException(FleetErrorCodes.Forbidden, null, "The descendants could not all be checked.");
            foreach (var child in Records(children.Jsonl))
                if (Text(child, "sessionId") is { } id && !await MaySeeAsync(call, id, cancellationToken).ConfigureAwait(false))
                    throw new FleetException(FleetErrorCodes.Forbidden, null, "A descendant is not available to this device.");
        }

        if (spec.Name == "session.set_provider")
        {
            var session = await RequireSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
            var project = session.ProjectRef is { } projectId ? await _host.ProjectCatalog.GetByIdAsync(projectId, cancellationToken).ConfigureAwait(false) : null;
            var provider = ResolveProvider(parameters.Options?.GetValueOrDefault("provider"), project?.ProjectPath, call.Device);
            _ = RequirePolicyStart(session.SpaceId, provider, null, agent: false);
        }
        if (spec.Target == FleetSessionReads.Target.Job) await RequireJobOfSessionAsync(alta, parameters.Arguments![0], parameters.SessionId!, cancellationToken).ConfigureAwait(false);

        var image = spec.Name == "session.image";
        var maxBytes = image ? 16 * 1024 * 1024 : Math.Clamp(parameters.MaxBytes ?? FleetSessionReads.DefaultMaxBytes, 16 * 1024, FleetSessionReads.MaxBytes);
        FleetNodeAltaResult result;
        try
        {
            result = await alta(args, maxBytes, acts ? CancellationToken.None : cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new FleetException(FleetNodeErrorCodes.NodeStopping, FleetErrorHints.Retry, "The node is stopping.");
        }

        var records = new List<JsonElement>();
        string? error = null;
        foreach (var record in Records(result.Jsonl))
        {
            var type = record.TryGetProperty("type", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;
            if (type == "alta.result") continue;
            if (type == "alta.error")
            {
                error ??= Text(record, "message") ?? Text(record, "code");
                continue;
            }

            if (spec.ListsSessions && Text(record, "sessionId") is { } listed && !await MaySeeAsync(call, listed, cancellationToken).ConfigureAwait(false)) continue;
            records.Add(image ? ImagePiece(record, parameters.Options) : SessionParent(await VisibleChildrenAsync(call, record, cancellationToken).ConfigureAwait(false)));
        }

        if (acts) LogInfo($"{Capitalized(Who(call))} ran {spec.Name} on the session {parameters.SessionId}.");
        return new FleetSessionReadResult(result.ExitCode, records, result.Truncated, result.ExitCode == 0 ? null : error ?? result.Error ?? "The command failed.");
    }

    // The sessions a record names below its own (the status of a session lists its sub-agents) are checked one by one: a
    // Private one, or one of another person, is not shown to exist by its parent either.
    private async Task<JsonElement> VisibleChildrenAsync(FleetNodeCall call, JsonElement record, CancellationToken cancellationToken)
    {
        if (!record.TryGetProperty("childSessionIds", out var children) || children.ValueKind != JsonValueKind.Array) return record;
        var visible = new List<string>();
        var hidden = false;
        foreach (var child in children.EnumerateArray())
        {
            if (child.ValueKind == JsonValueKind.String && await MaySeeAsync(call, child.GetString()!, cancellationToken).ConfigureAwait(false)) visible.Add(child.GetString()!);
            else hidden = true;
        }

        if (!hidden) return record;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in record.EnumerateObject())
            {
                if (property.NameEquals("childSessionIds"))
                {
                    writer.WriteStartArray("childSessionIds");
                    foreach (var id in visible) writer.WriteStringValue(id);
                    writer.WriteEndArray();
                }
                else if (property.NameEquals("childCount")) writer.WriteNumber("childCount", visible.Count);
                else property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    // The machine of a remote sub-agent's parent is recorded by its admitted agent request, not guessed from its id.
    private JsonElement SessionParent(JsonElement record)
    {
        if (Text(record, "sessionId") is not { } sessionId || _agents.Find(sessionId) is not { ParentDeviceId: { } parentMachine } request) return record;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in record.EnumerateObject())
                if (!property.NameEquals("parentMachineId") && !property.NameEquals("parentMachineName")) property.WriteTo(writer);
            writer.WriteString("parentMachineId", parentMachine);
            writer.WriteString("parentMachineName", request.ParentMachineName);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    // A job is read and stopped only through its session: another session's job is not shown to exist.
    private static async Task RequireJobOfSessionAsync(Func<IReadOnlyList<string>, int, CancellationToken, Task<FleetNodeAltaResult>> alta, string jobId, string sessionId,
        CancellationToken cancellationToken)
    {
        var status = await alta(["job", "status", jobId], 64 * 1024, cancellationToken).ConfigureAwait(false);
        foreach (var record in Records(status.Jsonl))
        {
            if (Text(record, "sessionId") is { } owner && string.Equals(owner, sessionId, StringComparison.OrdinalIgnoreCase)) return;
        }

        throw new FleetException(FleetNodeErrorCodes.SessionNotFound, null, "No job of this session has this id.");
    }

    // Whether the caller may see a session a list names: not a Private one, not one the machine gave away, and on a team
    // machine only one its person started.
    private async Task<bool> MaySeeAsync(FleetNodeCall call, string sessionId, CancellationToken cancellationToken)
    {
        if (!MayStillRead(call.Caller, sessionId)) return false;
        if (_host.RuntimeService.Relinquishments.ListRelinquished().Contains(sessionId)) return false;
        return !await IsPrivateAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    // One piece of the base64 of an image, from the offset the request names, with where it is in the whole.
    private static JsonElement ImagePiece(JsonElement record, IReadOnlyDictionary<string, string>? options)
    {
        if (Text(record, "base64") is not { } whole) return record;
        var offset = options is not null && options.TryGetValue("offset", out var text) && int.TryParse(text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var asked) ? Math.Min(asked, whole.Length) : 0;
        var length = Math.Min(FleetSessionReads.ImageChunk, whole.Length - offset);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in record.EnumerateObject())
            {
                if (property.NameEquals("base64")) continue;
                property.WriteTo(writer);
            }

            writer.WriteString("base64", whole.AsSpan(offset, length));
            writer.WriteNumber("base64Offset", offset);
            writer.WriteNumber("base64Length", whole.Length);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static IEnumerable<JsonElement> Records(string jsonl)
    {
        foreach (var line in jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonElement record;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                record = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            yield return record;
        }
    }

    private static string? Text(JsonElement record, string name)
        => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
}
