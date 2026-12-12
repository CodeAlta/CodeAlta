using System.Text.Json;
using System.Text.Unicode;
using CodeAlta.Core.Processes;

namespace CodeAlta.Browser.Drivers;

/// <summary>
/// A hostile peer: the relay, like the browser, is inside the container. Validate each whole frame here,
/// before dispatch to either driver. Losing framing, even by cancelling a partial write, ends the process.
/// </summary>
internal sealed class BrowserPipe(BrowserRelayProcess process, bool firefox)
{
    private readonly BrowserPipeReader _reader = new(process.Output);
    private int _closed;

    public bool Closed => Volatile.Read(ref _closed) != 0;

    public void Abort()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) process.Kill();
    }

    public async Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken token)
    {
        using var stop = token.Register(Abort);
        try
        {
            if (Closed) throw new EndOfStreamException("The browser relay closed.");
            if (message.Length is 0 or > BrowserPipeReader.MaximumBytes || message.Span.Contains((byte)0))
                throw new InvalidDataException("Invalid outgoing browser frame.");
            await process.Input.WriteAsync(message, token).ConfigureAwait(false);
            await process.Input.WriteAsync(new byte[1], token).ConfigureAwait(false);
            await process.Input.FlushAsync(token).ConfigureAwait(false);
        }
        catch
        {
            Abort();
            throw;
        }
    }

    public async Task<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token)
    {
        using var stop = token.Register(Abort);
        try
        {
            var frame = await _reader.ReadAsync(token).ConfigureAwait(false);
            Validate(frame, firefox);
            return frame;
        }
        catch
        {
            Abort();
            throw;
        }
    }

    internal static void Validate(ReadOnlyMemory<byte> frame, bool firefox)
    {
        if (!Utf8.IsValid(frame.Span)) throw new InvalidDataException("Invalid browser UTF-8.");
        using var json = JsonDocument.Parse(frame, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
        var root = json.RootElement;
        static bool Has(JsonElement value, string name, JsonValueKind kind)
            => value.TryGetProperty(name, out var item) && item.ValueKind == kind &&
               (kind != JsonValueKind.String || item.GetString() is not null);

        if (root.ValueKind == JsonValueKind.Object &&
            (!root.TryGetProperty("sessionId", out _) || Has(root, "sessionId", JsonValueKind.String)))
        {
            var type = firefox && Has(root, "type", JsonValueKind.String) ? root.GetProperty("type").GetString() : null;
            if (root.TryGetProperty("id", out var id))
            {
                if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && number >= 0 && !root.TryGetProperty("method", out _))
                {
                    if (root.TryGetProperty("error", out var error))
                    {
                        if (!root.TryGetProperty("result", out _) && (firefox
                            ? type == "error" && error.ValueKind == JsonValueKind.String && Has(root, "message", JsonValueKind.String)
                            : error.ValueKind == JsonValueKind.Object && Has(error, "message", JsonValueKind.String) &&
                              Has(error, "code", JsonValueKind.Number) && error.GetProperty("code").TryGetInt32(out _))) return;
                    }
                    else if ((!firefox || type == "success") && Has(root, "result", JsonValueKind.Object)) return;
                }
            }
            else if ((!firefox || type == "event") && !root.TryGetProperty("result", out _) && !root.TryGetProperty("error", out _) &&
                     Has(root, "method", JsonValueKind.String) &&
                     !string.IsNullOrEmpty(root.GetProperty("method").GetString()) &&
                     (!root.TryGetProperty("params", out var parameters) ? !firefox : parameters.ValueKind == JsonValueKind.Object)) return;
        }
        throw new InvalidDataException("Invalid browser protocol envelope.");
    }
}
