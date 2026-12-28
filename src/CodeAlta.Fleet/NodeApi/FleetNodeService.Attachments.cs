using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Fleet.NodeApi;

// Kept by the node, never deserialized from the wire. A held send keeps the copies, not expiring upload ids.
internal sealed record FleetStoredAttachment(PromptImageAttachmentReference Copy, bool Image, int Length, string MediaType, string[] Hashes)
{
    internal AgentInputItem Input() => Image ? new AgentInputItem.LocalImage(Copy.Path, Copy.Title, Copy.MediaType)
        : new AgentInputItem.LocalFile(Copy.Path, Copy.Title, Copy.MediaType);
}

[JsonSerializable(typeof(FleetStoredAttachment))]
internal sealed partial class FleetAttachmentJsonContext : JsonSerializerContext;

public sealed partial class FleetNodeService
{
    // Only incomplete files need buffers. A disconnect leaves at most four files here, never a partial file on disk.
    private sealed class Upload(FleetUploadParams first, DateTimeOffset now)
    {
        internal readonly string Title = first.Title;
        internal readonly string MediaType = first.MediaType;
        internal readonly byte[] Bytes = new byte[first.Length];
        internal readonly List<string> Hashes = [];
        internal DateTimeOffset Last = now;
    }

    private readonly Dictionary<string, Upload> _uploads = new(StringComparer.Ordinal);

    private Task<FleetUploadResult> UploadAsync(FleetNodeCall call, FleetUploadParams part, CancellationToken token)
    {
        _ = RetryKey(call);
        return UploadAsync(call.Caller.DeviceId, call.Context.IdempotencyKey!, part, token);
    }

    private static string UploadKey(string device, string session, string id) => $"sessions.upload|{device}|{session}|{id}";

    private async Task<FleetUploadResult> UploadAsync(string device, string id, FleetUploadParams part, CancellationToken token)
    {
        RequireWork();
        RequireNotHalted();
        const int chunk = FleetUploadParams.ChunkBytes;
        if (part.Length is < 1 or > FleetUploadParams.MaximumBytes || part.Offset < 0 || part.Offset >= part.Length || part.Offset % chunk != 0
            || part.Data is null || part.Data.Length > 3 * 1024 * 1024 || !Base64Url.IsValid(part.Data, out var size)
            || size != Math.Min(chunk, part.Length - part.Offset))
            throw InvalidAttachment("A prompt takes up to 16 MB. Send complete, ordered pieces of the attachment.");
        if (string.IsNullOrWhiteSpace(part.Title) || part.Title.Length > 80 || part.Title.Any(static c => char.IsControl(c) || c is '/' or '\\')
            || !PromptImageAttachmentStore.ValidMediaType(part.MediaType))
            throw InvalidAttachment("An attachment needs a plain file name and a valid media type.");

        var session = await RequireSessionAsync(part.SessionId, token).ConfigureAwait(false);
        await CheckAttachmentPolicyAsync(session, null, token).ConfigureAwait(false);
        if (part.AgentScope is { } scope)
        {
            await RequireAgentScopeAsync(session.SessionId, scope, token).ConfigureAwait(false);
            if (Policy?.RulesFor(scope.SpaceId) is { AgentStarts: false }) throw Refused("This space does not accept prompts from remote agents.");
        }

        var key = UploadKey(device, session.SessionId, id);
        var bytes = Base64Url.DecodeFromChars(part.Data);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var index = part.Offset / chunk;
        var last = part.Offset + size == part.Length;
        var answer = new FleetUploadResult(last ? id : null);
        var type = FleetAttachmentJsonContext.Default.FleetStoredAttachment;
        if (_receipts.FindResult(key, type) is { } saved)
        {
            if (saved.Copy.Title != part.Title || saved.MediaType != part.MediaType || saved.Length != part.Length || saved.Hashes[index] != hash)
                throw ChangedUpload();
            return answer;
        }

        Upload upload;
        lock (_uploads)
        {
            var now = _options.TimeProvider.GetUtcNow();
            foreach (var stale in _uploads.Where(pair => now - pair.Value.Last > TimeSpan.FromMinutes(5)).ToArray()) _uploads.Remove(stale.Key);
            if (!_uploads.TryGetValue(key, out upload!))
            {
                if (index != 0) throw InvalidAttachment("Restart the attachment upload from its first piece.");
                if (_uploads.Count >= 4) throw new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, "The machine is receiving other attachments.");
                _uploads.Add(key, upload = new Upload(part, now));
            }

            if (upload.Title != part.Title || upload.MediaType != part.MediaType || upload.Bytes.Length != part.Length
                || index < upload.Hashes.Count && upload.Hashes[index] != hash) throw ChangedUpload();
            if (index > upload.Hashes.Count) throw InvalidAttachment("A piece of the attachment is missing.");
            if (index == upload.Hashes.Count)
            {
                bytes.CopyTo(upload.Bytes, part.Offset);
                upload.Hashes.Add(hash);
            }
            upload.Last = now;
        }
        if (!last) return answer;

        try
        {
            // The one durable effect is saving the complete, validated file. Never put its bytes in the retry ledger.
            var fingerprint = $"{part.Title}\n{part.MediaType}\n{string.Join(',', upload.Hashes)}";
            await _receipts.RunOnceAsync(key, fingerprint, type, async () =>
            {
                var image = new OwnedPromptImage(part.Title, part.MediaType, Convert.ToBase64String(upload.Bytes));
                var copy = await PromptAttachmentInput.SaveCopyAsync(session, _host.CatalogOptions, image, CancellationToken.None).ConfigureAwait(false);
                return new FleetStoredAttachment(copy, image.MediaType == "image/png", part.Length, part.MediaType, [.. upload.Hashes]);
            }).ConfigureAwait(false);
            return answer;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            throw InvalidAttachment("The attachment is invalid. Images must be RGB or RGBA PNGs.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FleetException(FleetNodeErrorCodes.Unavailable, null, "The machine could not save the attachment.");
        }
        finally
        {
            lock (_uploads) if (_uploads.GetValueOrDefault(key) == upload) _uploads.Remove(key);
        }

        static FleetException ChangedUpload() => new(FleetErrorCodes.InvalidRequest, null, "The upload key was already used for different content.");
    }

    private static FleetException InvalidAttachment(string message) => new(FleetErrorCodes.InvalidParams, null, message);

    private async Task CheckAttachmentPolicyAsync(SessionViewDescriptor session, string? modelId, CancellationToken token)
    {
        var spaceId = await PolicySpaceAsync(session.SpaceId, session.ProjectRef, token).ConfigureAwait(false);
        var rules = RequirePolicySelection(session, new FleetModelSelection(ModelId: modelId ?? session.ModelId), spaceId);
        var sandbox = await _host.RuntimeService.GetSessionSandboxAsync(session.SessionId, token).ConfigureAwait(false);
        if (sandbox.Problem is not null || sandbox.IsSandboxed && (sandbox.Profile is null || !_host.RuntimeService.GetSandboxAvailability().IsAvailable))
            throw Refused("The session's sandbox is unavailable. The machine cannot accept attachments.");
        if (rules is not null && PolicySandboxProblem(sandbox.Choice.Profile, rules) is { } problem)
            throw Refused($"The session cannot accept attachments: {problem}.");
    }

    private async Task<FleetStoredAttachment[]> AttachmentsAsync(string device, SessionViewDescriptor session, IReadOnlyList<string>? ids,
        string? modelId, CancellationToken token)
    {
        if (ids is not { Count: > 0 }) return [];
        if (ids.Count > 64 || ids.Any(static id => string.IsNullOrWhiteSpace(id) || id.Length > MaxIdempotencyKeyLength)
            || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            throw InvalidAttachment("A prompt takes up to 64 distinct attachment references.");
        await CheckAttachmentPolicyAsync(session, modelId, token).ConfigureAwait(false);
        var files = ids.Select(id => _receipts.FindResult(UploadKey(device, session.SessionId, id), FleetAttachmentJsonContext.Default.FleetStoredAttachment)
            ?? throw InvalidAttachment("An attachment is missing or expired. Upload it again.")).ToArray();
        if (files.Sum(static file => file.Length) > FleetUploadParams.MaximumBytes) throw InvalidAttachment("A prompt takes up to 16 MB of attachments.");

        var provider = _host.ModelProviderInitializationService.CurrentStates.FirstOrDefault(state => state.ProviderId.Value == session.ResolvedProviderKey);
        modelId ??= session.ModelId ?? provider?.SelectedModelId ?? provider?.Descriptor.DefaultModelId;
        var model = provider?.Models.FirstOrDefault(candidate => candidate.Id == modelId);
        if (files.Any(static file => file.Image) && AgentImageInputCapability.Read(model) != true)
            throw InvalidAttachment("This model does not read images.");
        var confidential = await _host.RuntimeService.IsConfidentialAsync(session, token).ConfigureAwait(false);
        foreach (var file in files)
        {
            var info = new FileInfo(file.Copy.Path);
            if (!info.Exists || info.LinkTarget is not null || info.Length != file.Length)
                throw InvalidAttachment("An attachment is no longer available.");
            if (!file.Image && (PromptAttachmentInput.NeedsConversion(file.Copy.MediaType, model) || confidential && file.Copy.MediaType == "application/pdf"))
                await new AttachedDocumentConverter().ConvertAsync(file.Copy.Path, token).ConfigureAwait(false);
        }
        return files;
    }
}
