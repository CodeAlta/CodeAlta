using System.Buffers.Text;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Fleet.Client;

/// <summary>Uploads composer copies without ever sending a path to the session's machine.</summary>
public static class FleetPromptAttachments
{
    /// <summary>Uploads in prompt order; retrying the same prompt reuses the keys of its files.</summary>
    /// <exception cref="FleetException">The machine is too old, the files are invalid or the machine refused them.</exception>
    /// <exception cref="OperationCanceledException">The transfer was canceled.</exception>
    public static async Task<IReadOnlyList<string>?> UploadAsync(IFleetSessionAccess client, string sessionId, IReadOnlyList<OwnedPromptImage>? files,
        string retryKey, FleetAgentReadScope? scope, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (files is not { Count: > 0 }) return null;
        if (!await client.SupportsAttachmentsAsync(token).ConfigureAwait(false))
            throw new FleetException("attachments_unsupported", null, "Update CodeAlta on the other machine to send files and photos, or send just the text.");
        if (files.Count > 64 || files.Sum(static file => (long)(file?.Base64?.Length ?? 0)) > (FleetUploadParams.MaximumBytes / 3 + 64L) * 4)
            throw TooLarge();

        var ids = new List<string>(files.Count);
        var total = 0;
        foreach (var file in files)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(file?.Base64 ?? ""); }
            catch (FormatException) { throw new FleetException(FleetErrorCodes.InvalidParams, null, "An attachment is not valid base64."); }
            if (file is null || bytes.Length == 0 || Convert.ToBase64String(bytes) != file.Base64)
                throw new FleetException(FleetErrorCodes.InvalidParams, null, "An attachment is empty or not canonical base64.");
            if ((total += bytes.Length) > FleetUploadParams.MaximumBytes) throw TooLarge();
            var key = FleetAgentRequestDocuments.HashText($"{retryKey}:{ids.Count}");
            for (var offset = 0; offset < bytes.Length; offset += FleetUploadParams.ChunkBytes)
            {
                var size = Math.Min(bytes.Length - offset, FleetUploadParams.ChunkBytes);
                var part = new FleetUploadParams(sessionId, file.Title, file.MediaType, bytes.Length, offset,
                    Base64Url.EncodeToString(bytes.AsSpan(offset, size))) { AgentScope = scope };
                var result = await client.UploadAsync(part, key, token).ConfigureAwait(false);
                if (offset + size == bytes.Length)
                {
                    if (string.IsNullOrWhiteSpace(result.AttachmentId)) throw new FleetException(FleetErrorCodes.ProtocolError, null, "The machine did not confirm the attachment.");
                    ids.Add(result.AttachmentId);
                }
            }
        }
        return ids;

        static FleetException TooLarge() => new(FleetErrorCodes.InvalidParams, null, "A remote prompt takes up to 64 attachments and 16 MB in all.");
    }
}
