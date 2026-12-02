using System.Net;
using System.Net.Http.Headers;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>The bytes of a stream that belongs to the host, as the body of a request: sent from where the stream is, and left open.</summary>
internal sealed class LeaveOpenContent : HttpContent
{
    private readonly Stream _stream;
    private readonly long _length;

    /// <summary>Creates the body.</summary>
    /// <param name="stream">The stream, at the first byte to send.</param>
    /// <param name="length">The number of bytes to send.</param>
    /// <param name="contentType">The type of the bytes.</param>
    public LeaveOpenContent(Stream stream, long length, string contentType)
    {
        ArgumentNullException.ThrowIfNull(stream);
        (_stream, _length) = (stream, length);
        Headers.ContentType = new MediaTypeHeaderValue(contentType);
    }

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => _stream.CopyToAsync(target);

    /// <inheritdoc />
    protected override Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken) => _stream.CopyToAsync(target, cancellationToken);

    /// <inheritdoc />
    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }
}
