using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Fleet;

/// <summary>An operation a remote host admitted: its session, and the operation the node gave it once it answered.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="NodeOperation">The operation of the node; null when the node did not admit it.</param>
internal sealed record RemoteOperation(string SessionId, Task<Guid?> NodeOperation);

internal sealed partial class RemoteSessionHost
{
    /// <summary>How many receipts the host keeps, as the command owner of this process does.</summary>
    public const int KeptReceipts = 256;

    // The code of a command the machine could not be asked, or did not answer.
    internal const string MachineOfflineCode = "machine_offline";

    private static readonly TimeSpan OperationWait = TimeSpan.FromSeconds(30);
    private const int MaximumJobOutputBytes = 256 * 1024;
    private readonly ConcurrentDictionary<string, OwnedSessionCommandReceipt> _receipts = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _receiptOrder = new();
    // The identity of this host's view of the runtime of the node, which the handles of asks and requests carry.
    private readonly Guid _instance = Guid.NewGuid();
    private readonly ConcurrentDictionary<string, OwnedAskPage> _asks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _askReads = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, OwnedAskDisposition> _askOutcomes = new();

    /// <inheritdoc />
    public int ReceiptCapacity => KeptReceipts;

    /// <inheritdoc />
    /// <remarks>
    /// Admitted here at once, then sent to the node with the client request id as its retry key: the receipt completes
    /// with what the node answers, failed with <see cref="MachineOfflineCode"/> when it could not be asked. A send while
    /// the session works is queued on the node.
    /// </remarks>
    public OwnedSessionCommandAdmission AdmitSend(OwnedTextSendRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Admit(request.ClientRequestId, OwnedSessionCommandKind.Send, request.SessionId, null, (client, operation) => SendAsync(client, request, operation));
    }

    /// <inheritdoc />
    public OwnedSessionCommandAdmission AdmitAbort(OwnedAbortRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_operations.TryGetValue(request.TargetOperationId, out var target)) return new(OwnedSessionCommandAdmissionKind.UnknownTarget);
        return Admit(request.ClientRequestId, OwnedSessionCommandKind.Abort, target.SessionId, request.TargetOperationId, async (client, operation) =>
        {
            operation.TrySetResult(null);
            var node = await target.NodeOperation.WaitAsync(OperationWait).ConfigureAwait(false);
            if (node is null) return new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Failed, null, "unknown_target");
            return ToResult(await client.AbortAsync(new FleetAbortParams(target.SessionId, node), request.ClientRequestId).ConfigureAwait(false));
        });
    }

    /// <inheritdoc />
    public OwnedSessionCommandAdmission AdmitSteer(OwnedTextSteerRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Admit(request.ClientRequestId, OwnedSessionCommandKind.Steer, request.SessionId, null, async (client, operation) =>
        {
            var ids = await FleetPromptAttachments.UploadAsync(client, request.SessionId, request.Images, request.ClientRequestId, null, cancellationToken).ConfigureAwait(false);
            var result = await client.SteerAsync(new FleetSteerParams(request.SessionId, request.Text, request.ExpectedRuntimeInstanceId,
                request.ExpectedAttachmentGeneration, request.ExpectedRunId) { AttachmentIds = ids }, request.ClientRequestId).ConfigureAwait(false);
            operation.TrySetResult(result.OperationId);
            return ToResult(result);
        });
    }

    /// <inheritdoc />
    /// <remarks>A remote session is compacted by its machine; the page cannot ask it yet.</remarks>
    public OwnedSessionCommandAdmission AdmitCompact(OwnedCompactRequest request, CancellationToken cancellationToken)
        => new(OwnedSessionCommandAdmissionKind.UnknownTarget);

    /// <inheritdoc />
    public OwnedSessionCommandAdmission AdmitAbortRun(OwnedAbortRunRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Admit(request.ClientRequestId, OwnedSessionCommandKind.AbortRun, request.SessionId, null, async (client, operation) =>
        {
            var result = await client.AbortAsync(new FleetAbortParams(request.SessionId, null, request.ExpectedRuntimeInstanceId,
                request.ExpectedAttachmentGeneration, request.ExpectedRunId), request.ClientRequestId).ConfigureAwait(false);
            operation.TrySetResult(result.OperationId);
            return ToResult(result);
        });
    }

    // One admission: a retry of the same key is the same receipt, another command with that key a conflict, and an
    // offline machine admits nothing.
    private OwnedSessionCommandAdmission Admit(string clientRequestId, OwnedSessionCommandKind kind, string sessionId, Guid? target,
        Func<FleetNodeClient, TaskCompletionSource<Guid?>, Task<OwnedSessionCommandResult>> forward)
    {
        if (string.IsNullOrWhiteSpace(clientRequestId) || string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("A command names its retry key and its session.");
        if (_receipts.TryGetValue(clientRequestId, out var existing))
        {
            return existing.Kind == kind && string.Equals(existing.SessionId, sessionId, StringComparison.OrdinalIgnoreCase) && existing.TargetOperationId == target
                ? new(OwnedSessionCommandAdmissionKind.Replay, existing)
                : new(OwnedSessionCommandAdmissionKind.Conflict);
        }

        FleetNodeClient client;
        try { client = RequireClient(); }
        catch (ObjectDisposedException) { return new(OwnedSessionCommandAdmissionKind.Closed); }
        var operation = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = OwnedSessionCommandReceipt.CreateForwarded(clientRequestId, kind, sessionId, target, ForwardAsync());
        if (!_receipts.TryAdd(clientRequestId, receipt))
            return _receipts.TryGetValue(clientRequestId, out var raced) ? new(OwnedSessionCommandAdmissionKind.Replay, raced) : new(OwnedSessionCommandAdmissionKind.Conflict);
        _receiptOrder.Enqueue(clientRequestId);
        _operations[receipt.OperationId] = new RemoteOperation(sessionId, operation.Task);
        _operationOrder.Enqueue(receipt.OperationId);
        Trim();
        return new(OwnedSessionCommandAdmissionKind.Accepted, receipt);

        async Task<OwnedSessionCommandResult> ForwardAsync()
        {
            try
            {
                var result = await forward(client, operation).ConfigureAwait(false);
                RequestRefresh();
                return result;
            }
            catch (FleetException exception)
            {
                return new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Failed, null, exception.Error.Code) { Message = exception.Error.Message };
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or TimeoutException or InvalidOperationException or OperationCanceledException)
            {
                return new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Failed, null, MachineOfflineCode);
            }
            finally
            {
                operation.TrySetResult(null);
            }
        }
    }

    private void Trim()
    {
        while (_receiptOrder.Count > KeptReceipts && _receiptOrder.TryDequeue(out var key)) _receipts.TryRemove(key, out _);
        while (_operationOrder.Count > KeptReceipts && _operationOrder.TryDequeue(out var id)) _operations.TryRemove(id, out _);
    }

    private async Task<OwnedSessionCommandResult> SendAsync(FleetNodeClient client, OwnedTextSendRequest request, TaskCompletionSource<Guid?> operation)
    {
        // Host path references are never an instruction to read a file for another machine.
        if (request.Attachments is { Count: > 0 })
            return new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Failed, null, "attachments_unsupported");
        var ids = await FleetPromptAttachments.UploadAsync(client, request.SessionId, request.Images, request.ClientRequestId, null, CancellationToken.None).ConfigureAwait(false);
        // Bind the send to the provider the composer showed. The node keeps its own model, effort and agent prompt.
        var selection = request.Selection is { } seen ? new FleetModelSelection(ProviderKey: seen.ProviderKey) : null;
        var result = await client.SendAsync(new FleetSendParams(request.SessionId, request.Text, selection) { AttachmentIds = ids }, request.ClientRequestId).ConfigureAwait(false);
        if (result.Status == "busy")
        {
            // The session works: the prompt waits on the node for the end of the turn, as a send does here.
            await client.QueueAsync(new FleetQueueParams(request.SessionId, request.Text) { AttachmentIds = ids, Selection = selection }, "queue-" + request.ClientRequestId).ConfigureAwait(false);
            return new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Completed, null, "queued");
        }

        operation.TrySetResult(result.OperationId);
        return ToResult(result);
    }

    // The admission of the node, as a result: an admitted command is a completed submission, a refusal a failure with
    // the status of the node as its code.
    internal static OwnedSessionCommandResult ToResult(FleetCommandResult result)
    {
        AgentRunId? run = result.RunId is { Length: > 0 } id ? new AgentRunId(id) : null;
        // A prompt held by a budget of the machine is sent once its owner continues it anyway: not a failure of the send.
        if (result.Status == FleetBudgetCommandStatuses.Held) return new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Completed, run, FleetBudgetCommandStatuses.Held);
        // A prompt that waits for a seat of the machine is sent once its turn comes: not a failure either.
        if (result.Status == FleetSeatStatuses.Queued) return new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Completed, run, FleetSeatStatuses.Queued);
        if (result.Status is not ("accepted" or "replay")) return new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Failed, run, result.Code ?? result.Status);
        return result.Outcome switch
        {
            "Cancelled" => new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Cancelled, run, result.Code),
            "Failed" => new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Failed, run, result.Code),
            _ => new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Completed, run, result.Code),
        };
    }

    /// <summary>
    /// The choices the composer of a remote session offers: the provider, the agent prompt and the model the machine
    /// listed for it, and nothing else, since a send keeps them. The provider and the model are named as the machine
    /// names them: a provider of the same key on this computer may be another account, with another name.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>The choices; null when the machine does not list the session.</returns>
    public OwnedSelectionChoices? SelectionChoices(string sessionId)
    {
        var listing = Listing;
        var session = listing.Sessions.FirstOrDefault(value => string.Equals(value.Id, sessionId, StringComparison.OrdinalIgnoreCase));
        if (session is null) return null;
        var provider = session.ProviderKey ?? "default";
        var described = listing.Info?.Providers.FirstOrDefault(value => string.Equals(value.Key, provider, StringComparison.Ordinal))
            ?? (session.ProviderKey is null ? listing.Info?.Providers.FirstOrDefault(static value => value.IsDefault) : null);
        var modelId = session.ModelId ?? described?.DefaultModelId;
        var info = described?.Models.FirstOrDefault(value => value.Id == modelId);
        var model = modelId is { Length: > 0 } id ? new OwnedModelChoice(id, info?.Name ?? id, []) { ImageInput = info?.ImageInput } : null;
        return new OwnedSelectionChoices(new OwnedSessionSelection(provider, "default", model?.Id, null), [new OwnedPromptChoice("default", "Default")],
            model is null ? [] : [model])
        {
            RemoteAttachments = listing.Info?.Features.Contains(FleetUploadParams.Feature) == true,
            HostProviderName = described?.Name ?? (session.ProviderKey is null ? null : provider),
        };
    }

    /// <inheritdoc />
    public bool AsksEnabled => true;

    /// <inheritdoc />
    /// <remarks>
    /// The page asks often and this call does not wait: it gives what the node said last, and asks the node again for
    /// the next call.
    /// </remarks>
    public OwnedAskPage ListAsks(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _askReads.GetOrAdd(sessionId, id => Task.Run(async () =>
        {
            try { await ReadAsksAsync(id).ConfigureAwait(false); }
            finally { _askReads.TryRemove(id, out _); }
        }));
        return _asks.TryGetValue(sessionId, out var page) ? page : new OwnedAskPage(null, null, false);
    }

    private async Task ReadAsksAsync(string sessionId)
    {
        FleetAskList list;
        try { list = await RequireClient().ListAsksAsync(sessionId, _stopToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is FleetException or IOException or ObjectDisposedException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            return;
        }

        var previous = _asks.TryGetValue(sessionId, out var known) ? known.Latest : null;
        _asks[sessionId] = new OwnedAskPage(list.Ask is { } ask ? HeadOf(sessionId, ask) : null, previous, list.HasMore);
    }

    /// <summary>
    /// The ask of a machine as the window shows it. Only an ask the machine says is made of questions is shown: a review request is answered with a
    /// verdict the node API does not carry, and an ask of an older machine, which does not say what it is, is not known to be a question. Both are answered
    /// on the machine.
    /// </summary>
    internal OwnedAskHead? HeadOf(string sessionId, FleetAsk ask)
        => ask.Kind == FleetAsk.KindQuestions ? new OwnedAskHead(AskHandle(sessionId, ask), ToRequest(ask), ask.State) { Immediate = ask.Immediate } : null;

    private OwnedAskHandle AskHandle(string sessionId, FleetAsk ask)
        => new(StableId(MachineId + "/" + sessionId + "/" + ask.AskId), _instance, 1, "fleet", sessionId, ask.RunId, ask.AskId, ResponseGeneration(ask.Revision));

    // The revision of an ask is the node's text of its response generation; one that is not a number is 0, which the node then rejects on its own.
    internal static long ResponseGeneration(string? revision)
        => long.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var generation) ? generation : 0;

    internal static AltaAskRequest ToRequest(FleetAsk ask) => new()
    {
        Questions = [.. ask.Questions.Select(static question => new AltaAskQuestion
        {
            Title = question.Title, Question = question.Question, Description = question.Description,
            Choices = [.. question.Choices.Select(static choice => new AltaAskChoice { Title = choice.Title, Description = choice.Description })],
            IsOptional = question.IsOptional,
            AllowMultiSelect = question.AllowMultiSelect,
            Freeform = question.AllowsText ? new AltaAskFreeform { Title = question.FreeformTitle, Placeholder = question.FreeformPlaceholder } : null,
        })],
    };

    private static Guid StableId(string text)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(text), hash);
        return new Guid(hash[..16]);
    }

    /// <inheritdoc />
    public OwnedAskDisposition? ObserveAsk(Guid actionId, OwnedAskHandle handle)
        => _askOutcomes.TryGetValue(actionId, out var outcome) && outcome.Handle == handle ? outcome : null;

    /// <inheritdoc />
    public Task<OwnedAskDisposition> AnswerAskAsync(OwnedAskAction action, CancellationToken cancellationToken) => ActOnAskAsync(action, cancel: false, cancellationToken);

    /// <inheritdoc />
    public Task<OwnedAskDisposition> CancelAskAsync(OwnedAskAction action, CancellationToken cancellationToken) => ActOnAskAsync(action, cancel: true, cancellationToken);

    private async Task<OwnedAskDisposition> ActOnAskAsync(OwnedAskAction action, bool cancel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_askOutcomes.TryGetValue(action.ActionId, out var known)) return known;
        var handle = action.Handle;
        var answers = cancel ? [] : action.Answers.Select(static answer => new FleetAskAnswer(answer.QuestionIndex, [.. answer.SelectedChoiceIndexes], answer.FreeformText)).ToArray();
        string status;
        string? run = null;
        try
        {
            // The revision the person read goes with the answer: the machine rejects it when the ask changed since.
            var result = await RequireClient().AnswerAskAsync(new FleetAskAnswerParams(handle.SessionId, handle.AskId, answers, cancel)
                { Revision = handle.ResponseGeneration.ToString(CultureInfo.InvariantCulture) }, action.ActionId.ToString("N"), cancellationToken).ConfigureAwait(false);
            (status, run) = (result.Status, result.RunId);
        }
        catch (FleetException exception)
        {
            status = exception.Error.Code;
        }
        catch (ObjectDisposedException)
        {
            status = MachineOfflineCode;
        }

        var disposition = new OwnedAskDisposition(action.ActionId, handle, status, run);
        _askOutcomes[action.ActionId] = disposition;
        if (_asks.TryGetValue(handle.SessionId, out var page)) _asks[handle.SessionId] = page with { Head = null, Latest = disposition };
        _ = ListAsks(handle.SessionId);
        return disposition;
    }

    /// <inheritdoc />
    public async ValueTask<SessionOwnedPermissionPage> ListPermissionsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var list = await RequireClient().ListPermissionsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return new SessionOwnedPermissionPage([.. list.Requests.Select(request =>
        {
            var attempt = new SessionPermissionHandle(sessionId, request.RunId, request.Id.ToString("N"), request.Id);
            return new SessionOwnedPermissionSnapshot(new SessionOwnedPermissionHandle(request.Id, _instance, 1, attempt), ToSnapshot(attempt, request));
        })], list.HasMore);
    }

    internal static SessionPermissionSnapshot ToSnapshot(SessionPermissionHandle attempt, FleetPermissionRequest request) => new(attempt, new ModelProviderId("fleet"),
        request.Timestamp, request.Kind, request.Command, request.WorkingDirectory, request.Reason, request.GrantRoot)
    {
        Shortened = request.Shortened,
        OutsideSandbox = request.OutsideSandbox,
        // The node names the skill and its server only: what it would load is not known here, so it is allowed once at most, as a skill a server generates is.
        Skill = request.SkillName is { Length: > 0 } skill ? new SessionPermissionSkill(request.SkillServer ?? "", skill, "", 0, 0, Dynamic: true) : null,
        // A node that does not say the sessions of a deletion leaves it without them: the window then refuses to show it.
        SessionDeletion = request.SessionDeletionDetail is { Length: > 0 } detail ? new SessionPermissionSessionDeletion(request.SessionDeletionCount, detail) : null,
    };

    /// <inheritdoc />
    /// <remarks>
    /// The answer a node takes carries no words of the user: its requests never offer them
    /// (<see cref="SessionPermissionSnapshot.DenialTakesFeedback"/>), and the window sends them as a prompt instead.
    /// </remarks>
    public async ValueTask<bool> ResolvePermissionAsync(SessionOwnedPermissionHandle handle, AgentPermissionDecisionKind decision, string? userFeedback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!string.IsNullOrWhiteSpace(userFeedback)) return false;
        var answer = decision switch
        {
            AgentPermissionDecisionKind.AllowOnce => "allow_once",
            AgentPermissionDecisionKind.AllowAlways => "allow_always",
            AgentPermissionDecisionKind.Deny => "deny",
            _ => "cancel",
        };
        var result = await RequireClient().AnswerPermissionAsync(handle.Attempt.SessionId, handle.Attempt.AttemptId, answer, cancellationToken).ConfigureAwait(false);
        return result.Status == "resolved";
    }

    /// <inheritdoc />
    /// <remarks>The questions of a provider are answered on the machine of the session for now.</remarks>
    public ValueTask<SessionOwnedUserInputPage> ListUserInputsAsync(string sessionId, CancellationToken cancellationToken)
        => ValueTask.FromResult(new SessionOwnedUserInputPage([], false));

    /// <inheritdoc />
    public ValueTask<bool> ResolveUserInputAsync(SessionOwnedUserInputHandle handle, IReadOnlyList<SessionOwnedUserInputAnswer> answers, CancellationToken cancellationToken)
        => ValueTask.FromResult(false);

    /// <inheritdoc />
    public ValueTask<bool> CancelUserInputAsync(SessionOwnedUserInputHandle handle, CancellationToken cancellationToken) => ValueTask.FromResult(false);

    /// <inheritdoc />
    public async Task<BackgroundJobDetails?> ReadJobAsync(string sessionId, string jobId, CancellationToken cancellationToken)
    {
        try
        {
            if (await ReadJobRecordAsync("job.status", sessionId, jobId, cancellationToken).ConfigureAwait(false) is not { } job
                || RecordText(job, "command") is not { } command || RecordText(job, "folder") is not { } folder) return null;
            return new BackgroundJobDetails(jobId, RecordText(job, "title"), command, folder,
                job.TryGetProperty("timeoutSeconds", out var timeout) && timeout.TryGetInt32(out var seconds) ? seconds : null);
        }
        catch (Exception exception) when (exception is FleetException or IOException or ObjectDisposedException or TimeoutException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The node sends no output by itself: its end is read again whenever the job wrote more. An update continues the one
    /// before when the read holds all of it; a read that starts further replaces what is shown.
    /// </remarks>
    public async IAsyncEnumerable<RuntimeToolOutputUpdate> ObserveJobOutputAsync(string sessionId, string jobId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var shown = "";
        long start = 0, written = -1;
        var first = true;
        while (true)
        {
            var running = true;
            RuntimeToolOutputUpdate? update = null;
            try
            {
                if (await ReadJobRecordAsync("job.status", sessionId, jobId, cancellationToken).ConfigureAwait(false) is not { } status) break;
                running = RecordText(status, "state") == "running";
                var total = status.TryGetProperty("outputCharacters", out var count) && count.TryGetInt64(out var characters) ? characters : 0;
                // The state alone is read while the job is quiet: its output can be large.
                if (total != written)
                {
                    if (await ReadJobRecordAsync("job.output", sessionId, jobId, cancellationToken).ConfigureAwait(false) is not { } output) break;
                    // Without the end of its last line, which the next read may continue.
                    var text = (RecordText(output, "text") ?? "").TrimEnd('\r', '\n');
                    var cut = output.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True;
                    written = total;
                    if (!first && text.StartsWith(shown, StringComparison.Ordinal))
                    {
                        if (text.Length > shown.Length)
                            update = new(text[shown.Length..], start + shown.Length, Math.Max(total, start + text.Length), false, false);
                    }
                    else
                    {
                        // Past the end of what is shown, so that the window replaces it.
                        start = first ? cut ? Math.Max(1, total - text.Length) : 0 : Math.Max(start + shown.Length + 1, total - text.Length);
                        update = new(text, start, Math.Max(total, start + text.Length), true, false);
                        first = false;
                    }

                    shown = text;
                }
            }
            catch (Exception exception) when (exception is FleetConnectionClosedException or IOException or ObjectDisposedException or TimeoutException)
            {
                // The machine cannot be asked now: what is shown stays, and it is asked again.
            }
            catch (FleetException)
            {
                // The job is gone, or this computer may no longer read it.
                break;
            }

            if (update is { } next) yield return next;
            if (!running) break;
            await Task.Delay(_options.JobOutputInterval, _time, cancellationToken).ConfigureAwait(false);
            if (_stopToken.IsCancellationRequested) break;
        }

        yield return new(string.Empty, start + shown.Length, Math.Max(written, start + shown.Length), false, true);
    }

    // A record about a job of a session of the machine; null when the machine has none for it.
    private async Task<JsonElement?> ReadJobRecordAsync(string read, string sessionId, string jobId, CancellationToken cancellationToken)
    {
        var result = await RequireClient().ReadSessionAsync(new FleetSessionReadParams(read, sessionId) { Arguments = [jobId], MaxBytes = MaximumJobOutputBytes },
            cancellationToken).ConfigureAwait(false);
        foreach (var record in result.Records)
        {
            if (record.ValueKind == JsonValueKind.Object && RecordText(record, "id") == jobId) return record;
        }

        return null;
    }

    private static string? RecordText(JsonElement record, string name)
        => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <inheritdoc />
    public async Task<string> StopBackgroundTaskAsync(string sessionId, string taskId, CancellationToken cancellationToken)
    {
        try
        {
            return (await RequireClient().StopBackgroundTaskAsync(sessionId, taskId, cancellationToken).ConfigureAwait(false)).Status;
        }
        catch (Exception exception) when (exception is FleetException or IOException or ObjectDisposedException or TimeoutException or InvalidOperationException)
        {
            return "unavailable";
        }
    }

    /// <inheritdoc />
    public async Task<SessionHostProviderChoices> GetProviderSelectionAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        FleetNodeClient client;
        try { client = RequireClient(); }
        catch (ObjectDisposedException) { return new SessionHostProviderChoices(MachineOfflineCode, null, null, null, null, []); }

        try
        {
            var choices = await client.GetSessionProviderChoicesAsync(sessionId, cancellationToken).ConfigureAwait(false);
            RequireCurrent(client);
            if (choices.SessionId != sessionId) return new("stale_selection", null, null, null, null, []);
            if (choices.Status != "ok")
                return new SessionHostProviderChoices(choices.Status, null, null, null, null, []);

            // The composer re-reads choices immediately when another device changed the provider.
            var cached = Listing.Sessions.FirstOrDefault(session => string.Equals(session.Id, sessionId, StringComparison.OrdinalIgnoreCase));
            if (cached is not null && !string.Equals(cached.ProviderKey, choices.ProviderKey, StringComparison.Ordinal))
                await RefreshAfterProviderSwitchAsync(client, cancellationToken).ConfigureAwait(false);
            RequireCurrent(client);

            return new SessionHostProviderChoices("ok", choices.RuntimeInstanceId, choices.AttachmentGeneration, choices.ProviderKey, choices.Revision,
                [.. choices.Providers.Take(32).Select(static provider => new SessionHostProviderChoice(provider.Key, provider.Name, provider.Type))]);
        }
        catch (FleetException exception)
        {
            return new SessionHostProviderChoices(exception is FleetConnectionClosedException ? MachineOfflineCode : MapProviderChoicesError(exception.Error.Code), null, null, null, null, []);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            return new SessionHostProviderChoices(MachineOfflineCode, null, null, null, null, []);
        }
    }

    /// <inheritdoc />
    public async Task<string> SelectProviderAsync(OwnedProviderSelectionContext expected, string providerKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        FleetNodeClient client;
        try { client = RequireClient(); }
        catch (ObjectDisposedException) { return MachineOfflineCode; }

        try
        {
            var result = await client.SelectSessionProviderAsync(
                new FleetSelectProviderParams(expected.SessionId, expected.RuntimeInstanceId, expected.AttachmentGeneration,
                    expected.ProviderKey, expected.Revision, providerKey),
                retryKey: null, cancellationToken).ConfigureAwait(false);
            if (result.Status is "ok" or "selected_cleanup_required" or "selection_unconfirmed" or "stale_selection" or "stale_attachment" or "stale_runtime")
                await RefreshAfterProviderSwitchAsync(client, cancellationToken).ConfigureAwait(false);
            return result.Status;
        }
        catch (FleetException exception)
        {
            return exception is FleetConnectionClosedException ? MachineOfflineCode : MapSelectProviderError(exception.Error.Code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            return MachineOfflineCode;
        }
    }

    private static string MapProviderChoicesError(string code) => code switch
    {
        FleetErrorCodes.MethodNotFound => "unsupported",
        FleetErrorCodes.Forbidden or FleetErrorCodes.Revoked or FleetErrorCodes.Unauthenticated => "forbidden",
        FleetNodeErrorCodes.SessionNotFound => "session_missing",
        FleetNodeErrorCodes.FleetStopped => "fleet_stopped",
        FleetNodeErrorCodes.NodeStopping or FleetNodeErrorCodes.NodeUpdating or FleetErrorCodes.ServerBusy => "busy",
        _ => "unavailable",
    };

    private static string MapSelectProviderError(string code) => code switch
    {
        FleetErrorCodes.MethodNotFound => "unsupported",
        FleetErrorCodes.Forbidden or FleetErrorCodes.Revoked or FleetErrorCodes.Unauthenticated => "forbidden",
        FleetNodeErrorCodes.PolicyRefused => "policy_refused",
        FleetNodeErrorCodes.FleetStopped => "fleet_stopped",
        FleetNodeErrorCodes.SessionNotFound => "session_missing",
        FleetNodeErrorCodes.NodeStopping or FleetNodeErrorCodes.NodeUpdating or FleetErrorCodes.ServerBusy => "busy",
        FleetErrorCodes.InvalidParams => "invalid_request",
        _ => "selection_unconfirmed",
    };

    /// <inheritdoc />
    /// <remarks>
    /// The node holds the steer under the retry key it recorded, <c>fleet:&lt;device&gt;:&lt;key&gt;</c>, and takes it back
    /// by <c>session.unsteer</c>. A steer still on its way to the node is waited for first; <see cref="MachineOfflineCode"/>
    /// when the machine could not be asked.
    /// </remarks>
    public async Task<string> TryWithdrawSteerAsync(string sessionId, string clientRequestId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        if (_ownKey is null) return "unavailable";
        // Taken back before the node admitted it, it would reach the run afterwards; refused by the node, it never reaches it.
        // One whose answer was lost may have reached it: the node is asked.
        if (_receipts.TryGetValue(clientRequestId, out var receipt) && receipt.Kind == OwnedSessionCommandKind.Steer
            && string.Equals(receipt.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)
            && SteerAdmissionRefused(await receipt.Completion.WaitAsync(cancellationToken).ConfigureAwait(false)))
            return "withdrawn";
        try
        {
            var result = await RequireClient().ReadSessionAsync(new FleetSessionReadParams("session.unsteer", sessionId) { Arguments = [_ownKey + clientRequestId] },
                cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0) return "unavailable";
            var withdrawn = result.Records.FirstOrDefault(static record => record.TryGetProperty("type", out var type) && type.ValueEquals("alta.session.unsteered"));
            if (withdrawn.ValueKind != JsonValueKind.Object || !withdrawn.TryGetProperty("withdrawn", out var value)) return "unavailable";
            return value.ValueKind switch { JsonValueKind.True => "withdrawn", JsonValueKind.False => "taken", _ => "unavailable" };
        }
        catch (FleetConnectionClosedException) { return MachineOfflineCode; }
        catch (FleetException) { return "unavailable"; }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or TimeoutException or InvalidOperationException)
        {
            return MachineOfflineCode;
        }
    }

    // Only an explicit admission refusal establishes that this steer never reached the run. A lost connection,
    // a timeout, or an expired receipt can all follow admission: ask the node about the original key.
    internal static bool SteerAdmissionRefused(OwnedSessionCommandResult result)
        => result is { Outcome: OwnedSessionCommandOutcome.Failed, Code: "busy" or "capacity" or "closed" or "unknown_target" or "conflict" };

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always: a session of another machine is created with <see cref="CreateRemoteSessionAsync"/>.</exception>
    public OwnedPermissionModeChoices GetNewSessionPermissionModes(string providerKey)
        => throw new NotSupportedException("The permission modes of a new session are the ones of its machine.");

    /// <inheritdoc />
    public Task<OwnedDraftPrompts?> GetDraftPromptsAsync(OwnedProjectReferenceScope? scope, string? spaceId, CancellationToken cancellationToken)
        => Task.FromResult<OwnedDraftPrompts?>(null);

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always: the descriptors of this catalog mean nothing on another machine; see <see cref="CreateRemoteSessionAsync"/>.</exception>
    public Task<SessionViewDescriptor> CreateSessionAsync(ProjectDescriptor? project, ModelProviderDescriptor provider, string? title, string? worktreeDirectory,
        string? spaceId, string? permissionMode, AgentSessionOptions? options)
        => Task.FromException<SessionViewDescriptor>(new NotSupportedException("A session of another machine is created with the project and provider of that machine."));

    /// <summary>Creates a session on the machine, with the project and the provider it knows, and its first prompt when one is given.</summary>
    /// <param name="parameters">The project, space, title, prompt and model, as the machine names them.</param>
    /// <param name="retryKey">The key of the creation: the same key again is the same session.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The new session.</returns>
    /// <exception cref="ObjectDisposedException">The machine is not online.</exception>
    /// <exception cref="FleetException">The machine refused the creation (<see cref="FleetNodeErrorCodes.Unavailable"/>, a permission).</exception>
    public async Task<FleetCreateSessionResult> CreateRemoteSessionAsync(FleetCreateSessionParams parameters, string retryKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var created = await RequireClient().CreateSessionAsync(parameters, retryKey, cancellationToken).ConfigureAwait(false);
        RequestRefresh();
        return created;
    }

    /// <summary>Deletes an idle session of the machine with its history, as its own window would; never its project or files.</summary>
    /// <param name="parameters">The session and the title shown when asking.</param>
    /// <param name="retryKey">The key of the deletion: the same key again is the same answer.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>What the machine did; see <see cref="FleetDeleteSessionResult"/>.</returns>
    /// <exception cref="ObjectDisposedException">The machine is not online.</exception>
    /// <exception cref="FleetException">The machine refused the call (a permission).</exception>
    public async Task<FleetDeleteSessionResult> DeleteRemoteSessionAsync(FleetDeleteSessionParams parameters, string retryKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var deleted = await RequireClient().DeleteSessionAsync(parameters, retryKey, cancellationToken).ConfigureAwait(false);
        RequestRefresh();
        return deleted;
    }
}
