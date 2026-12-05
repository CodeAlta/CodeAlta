using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Slides.Markdown;

/// <summary>Exact UTF-8 byte slice inside an artifact-relative Markdown source file (<c>deck.md</c> or <c>slides/*.md</c>).</summary>
/// <param name="File">Artifact-relative path using forward slashes.</param>
/// <param name="ByteOffset">Zero-based UTF-8 byte offset from the start of <paramref name="File"/>.</param>
/// <param name="ByteLength">Length of the slice in UTF-8 bytes.</param>
/// <param name="StartLine">One-based inclusive start line number.</param>
/// <param name="EndLine">One-based inclusive end line number.</param>
public readonly record struct SourceSpan(string File, int ByteOffset, int ByteLength, int StartLine, int EndLine);

/// <summary>Logical slide canvas size in CSS pixels (default 1920x1080).</summary>
/// <param name="Width">Logical canvas width in CSS pixels.</param>
/// <param name="Height">Logical canvas height in CSS pixels.</param>
public sealed record DeckCanvasSize(int Width = 1920, int Height = 1080);

/// <summary>Default presentation settings declared in <c>deck.md</c> frontmatter.</summary>
public sealed record DeckDefaults(
    string Layout = "content",
    string Transition = "fade",
    string Mode = "dark");

/// <summary>Deck-wide slide master chrome settings.</summary>
public sealed record DeckChrome(
    string? Header = null,
    string? Footer = null,
    string? Logo = null,
    bool Number = false);

/// <summary>Declarative custom layout variant defined in frontmatter <c>layouts:</c>.</summary>
public sealed record DeckLayoutVariant(
    string Name,
    string Recipe,
    string? Tone = null,
    string? Chrome = null);

/// <summary>Optional deck-level font stack overrides declared in <c>deck.md</c> frontmatter under <c>fonts:</c>.</summary>
public sealed record DeckFonts(
    string? Display = null,
    string? Body = null,
    string? Mono = null);

/// <summary>Parsed deck frontmatter from the start of <c>deck.md</c>.</summary>
public sealed record DeckFrontmatter(
    int SlidesSchemaVersion,
    string? Title,
    string? Lang,
    string? Theme,
    DeckCanvasSize Canvas,
    DeckDefaults Defaults,
    DeckChrome Chrome,
    IReadOnlyDictionary<string, DeckLayoutVariant> Layouts,
    IReadOnlyDictionary<string, string> UnknownTopLevelKeys,
    DeckFonts? Fonts = null);

/// <summary>Attributes parsed from an optional per-slide header comment <c>&lt;!-- slide ... --&gt;</c>.</summary>
public sealed record SlideHeaderAttrs(
    string? Id = null,
    string? Layout = null,
    string? Section = null,
    bool Skip = false,
    string? Transition = null,
    string? Tone = null,
    string? Chrome = null,
    string? Mode = null,
    string? Shader = null,
    string? ShaderImage = null,
    string? ShaderPoster = null,
    double? ShaderSpeed = null,
    double? ShaderIntensity = null,
    double? ShaderStillMs = null);

/// <summary>Explicit pinned geometry for a <c>::: frame</c> container in logical slide CSS pixels.</summary>
public sealed record FrameGeometry(
    double X,
    double Y,
    double Width,
    double Height,
    int Layer = 0,
    double Rotation = 0);

/// <summary>Motion and export-still metadata attached to a block or frame container.</summary>
public sealed record MotionMetadata(
    int? Step = null,
    string? Enter = null,
    string? Delay = null,
    string? Duration = null,
    string? Match = null,
    double? StillMs = null,
    string? Poster = null);

/// <summary>Animated WebGL shader background metadata attached to a <c>::: shader</c> container.</summary>
public sealed record ShaderMetadata(
    string Preset = "aurora",
    string? Image = null,
    string? Poster = null,
    double Speed = 0.6,
    double Intensity = 0.5,
    double Opacity = 1.0,
    double StillMs = 1500,
    string? CustomFragmentGlsl = null);

/// <summary>Semantic kind of a parsed slide AST node.</summary>
public enum SlideNodeKind
{
    /// <summary>Markdown heading (<c>#</c>–<c>######</c>).</summary>
    Heading,
    /// <summary>Markdown paragraph.</summary>
    Paragraph,
    /// <summary>Ordered or unordered list.</summary>
    List,
    /// <summary>Pipe table.</summary>
    Table,
    /// <summary>Standalone image paragraph.</summary>
    Image,
    /// <summary>Inline SVG HTML block.</summary>
    SvgIsland,
    /// <summary>Fenced or indented code block.</summary>
    Code,
    /// <summary>Blockquote.</summary>
    BlockQuote,
    /// <summary>Named layout slot container (<c>::: slot</c>).</summary>
    Slot,
    /// <summary>Annotated flow block container (<c>::: block</c>).</summary>
    Block,
    /// <summary>Pinned geometric frame container (<c>::: frame</c>).</summary>
    Frame,
    /// <summary>Sequential click-steps list container (<c>::: steps</c>).</summary>
    Steps,
    /// <summary>Structured chart container (<c>::: chart</c>).</summary>
    Chart,
    /// <summary>Animated WebGL fragment shader background (<c>::: shader</c>).</summary>
    Shader,
    /// <summary>Raw sanitized HTML block.</summary>
    Html,
}

/// <summary>A single pipe-table cell with its exact UTF-8 inner text span and content digest.</summary>
public sealed record SlideTableCellAst(
    int Row,
    int Column,
    bool IsHeader,
    string MarkdownText,
    SourceSpan InnerTextSpan,
    string SpanSha256,
    string StructuralGuardSha256);

/// <summary>A parsed AST node within a slide with exact UTF-8 spans and optimistic-concurrency hashes.</summary>
public sealed record SlideNodeAst(
    string NodeId,
    bool HasExplicitId,
    SlideNodeKind Kind,
    string? SlotName,
    FrameGeometry? Frame,
    MotionMetadata? Motion,
    SourceSpan OuterSpan,
    SourceSpan? InnerTextSpan,
    SourceSpan? OpeningLineSpan,
    string MarkdownText,
    string SpanSha256,
    string StructuralGuardSha256,
    IReadOnlyList<SlideTableCellAst>? Cells = null,
    IReadOnlyList<SlideNodeAst>? Children = null,
    IReadOnlyDictionary<string, string>? RawAttributes = null,
    ShaderMetadata? Shader = null,
    IReadOnlyList<string>? Classes = null);

/// <summary>One slide segment in a deck (either inline inside <c>deck.md</c> or included from <c>slides/*.md</c>).</summary>
public sealed record SlideSegmentAst(
    int Index,
    string SlideId,
    bool HasExplicitId,
    string SourceFile,
    bool IsIncluded,
    SourceSpan RootDirectiveSpan,
    SourceSpan ContentSpan,
    SourceSpan? LeadingDelimiterSpan,
    SourceSpan? HeaderCommentSpan,
    SlideHeaderAttrs Header,
    IReadOnlyList<SlideNodeAst> Nodes,
    SourceSpan? NotesSpan,
    string? NotesMarkdown,
    string ContentSha256);

/// <summary>Parsed representation of an entire slide deck (<c>deck.md</c> plus any included <c>slides/*.md</c> files).</summary>
public sealed record SlideDocumentAst(
    string ArtifactFolder,
    string RootFile,
    bool HasUtf8Bom,
    string DefaultLineEnding,
    SourceSpan? FrontmatterSpan,
    DeckFrontmatter Frontmatter,
    IReadOnlyList<SlideSegmentAst> Segments,
    IReadOnlyDictionary<string, byte[]> SourceFiles,
    IReadOnlyList<ArtifactProblem> Diagnostics);

/// <summary>Target geometry patch for one <c>::: frame</c> container.</summary>
public sealed record FramePatchItem(
    string NodeId,
    string ExpectedOpeningLineSha256,
    double? X = null,
    double? Y = null,
    double? Width = null,
    double? Height = null,
    int? Layer = null,
    double? Rotation = null,
    string? ExpectedStructuralGuard = null,
    string? RawOpeningLine = null);

/// <summary>Result of a byte-exact source patch operation.</summary>
public sealed record SourcePatchResult(
    IReadOnlyDictionary<string, byte[]> UpdatedFiles,
    IReadOnlyList<string> RemovedFiles,
    ArtifactUndoOperation InverseUndo);
