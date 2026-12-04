using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides;

/// <summary>Source-generated JSON serialization metadata for <c>CodeAlta.Plugin.Slides</c> (reflection-free, NativeAOT-compatible).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ReplaceTextUndoInput))]
[JsonSerializable(typeof(SetTableCellUndoInput))]
[JsonSerializable(typeof(PatchFramesUndoInput))]
[JsonSerializable(typeof(ExtractSlideUndoInput))]
[JsonSerializable(typeof(InlineSlideUndoInput))]
[JsonSerializable(typeof(FramePatchItem))]
[JsonSerializable(typeof(IReadOnlyList<FramePatchItem>))]
internal sealed partial class SlidesJsonContext : JsonSerializerContext
{
    /// <summary>Serializes a strongly typed payload to a <see cref="JsonElement"/> without reflection.</summary>
    internal static JsonElement ToElement<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }
}

/// <summary>Inverse input payload for undoing a <c>replace-text</c> operation.</summary>
internal sealed record ReplaceTextUndoInput(
    string SlideId,
    string NodeId,
    string BeforeHash,
    string? StructuralGuard,
    string Text);

/// <summary>Inverse input payload for undoing a <c>set-cell</c> operation.</summary>
internal sealed record SetTableCellUndoInput(
    string SlideId,
    string TableId,
    int Row,
    int Column,
    string BeforeHash,
    string? StructuralGuard,
    string Text);

/// <summary>Inverse input payload for undoing a <c>set-frames</c> operation.</summary>
internal sealed record PatchFramesUndoInput(
    string SlideId,
    IReadOnlyList<FramePatchItem> Items);

/// <summary>Inverse input payload for undoing an <c>extract-slide</c> operation.</summary>
internal sealed record ExtractSlideUndoInput(string SlideId);

/// <summary>Inverse input payload for undoing an <c>inline-slide</c> operation.</summary>
internal sealed record InlineSlideUndoInput(string SlideId, string Path);
