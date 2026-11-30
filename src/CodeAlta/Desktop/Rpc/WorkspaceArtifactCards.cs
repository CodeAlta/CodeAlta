using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// What the Explorer draws of the card of each artifact it lists: the icon and the color its manifest gives, else those
/// of its type. A manifest is read again only when its file changed; nothing else of the artifact is read.
/// </summary>
internal sealed partial class WorkspaceArtifactCards
{
    // More folders than a window lists: past it, what is kept is dropped and read again.
    private const int MaximumKept = 4096;

    // How long after it was written a manifest is read each time it is asked for.
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(2);

    private readonly Func<string, IReadOnlyList<ArtifactTypeRegistration>> _types;
    private readonly ConcurrentDictionary<string, Known> _known = new(StringComparer.Ordinal);

    /// <summary>Creates the reader.</summary>
    /// <param name="types">The types an artifact in a folder may have.</param>
    internal WorkspaceArtifactCards(Func<string, IReadOnlyList<ArtifactTypeRegistration>> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        _types = types;
    }

    /// <summary>Gives the type, icon and color of the artifact in a folder.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>
    /// The manifest type id, the name of an icon and a color as <c>#rgb</c> or <c>#rrggbb</c>, each null when neither
    /// the card nor the type gives one the row can draw: an icon that is a file is not one. All are null for a folder
    /// whose manifest cannot be read.
    /// </returns>
    internal (string? Type, string? Icon, string? Color) Of(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        Known? card;
        try
        {
            var file = new FileInfo(Path.Combine(folder, ArtifactManifest.FileName));
            if (!file.Exists)
            {
                _known.TryRemove(folder, out _);
                return default;
            }

            // A file written a moment ago is read each time and not kept: two writes of one length may share the date a
            // file system keeps, and what is kept of the first would stand for the second.
            var settling = DateTime.UtcNow - file.LastWriteTimeUtc < Settling;
            if (settling || !_known.TryGetValue(folder, out card) || card.Length != file.Length || card.Written != file.LastWriteTimeUtc)
            {
                var manifest = ArtifactService.ReadManifest(folder).Manifest;
                card = new(file.Length, file.LastWriteTimeUtc, manifest?.Type, NameOf(manifest?.Card?.Icon), ColorOf(manifest?.Card?.Color));
                if (settling)
                {
                    _known.TryRemove(folder, out _);
                }
                else
                {
                    if (_known.Count >= MaximumKept) _known.Clear();
                    _known[folder] = card;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return default;
        }

        if ((card.Icon is not null && card.Color is not null) || card.Type is null) return (card.Type, card.Icon, card.Color);
        // The types are asked each time: a plugin that starts later brings the look of the artifacts of its type.
        var type = _types(folder).FirstOrDefault(type => string.Equals(type.Contribution.Id, card.Type, StringComparison.Ordinal))?.Contribution;
        return (card.Type, card.Icon ?? NameOf(type?.Icon), card.Color ?? ColorOf(type?.Color));
    }

    private static string? NameOf(string? icon) => icon is { Length: > 0 and <= 64 } && IconName().IsMatch(icon) ? icon : null;

    private static string? ColorOf(string? color) => ArtifactCard.IsColor(color) ? color : null;

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex IconName();

    private sealed record Known(long Length, DateTime Written, string? Type, string? Icon, string? Color);
}
