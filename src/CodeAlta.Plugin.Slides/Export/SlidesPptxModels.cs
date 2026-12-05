using CodeAlta.Artifacts;

namespace CodeAlta.Plugin.Slides.Export;

/// <summary>Export fidelity profile for PowerPoint (<c>.pptx</c>) generation.</summary>
public enum SlidesExportProfile
{
    /// <summary>Browser-measured native editable objects with explicit per-node island fallback receipts.</summary>
    EditableDeck,

    /// <summary>High-DPI full-slide visual pictures plus optional native speaker notes.</summary>
    VisualCopy,

    /// <summary>Requires full browser-measured native objects; refuses export before writing if any node falls back.</summary>
    StrictEditable,
}

/// <summary>Options controlling <c>.pptx</c> export behavior.</summary>
public sealed record SlidesPptxOptions(
    SlidesExportProfile Profile = SlidesExportProfile.EditableDeck,
    bool IncludeNotes = false,
    bool IncludeSkipped = false,
    bool IncludeBuildSteps = true,
    bool OneSlidePerBuildStep = false);

/// <summary>Deck color palette and typography mapped into <c>ppt/theme/theme1.xml</c>.</summary>
public sealed record SlidesPptxThemePalette(
    string Name = "CodeAlta Slides",
    string Dark1 = "0F172A",
    string Light1 = "F8FAFC",
    string Dark2 = "1E293B",
    string Light2 = "E2E8F0",
    string Accent1 = "2563EB",
    string Accent2 = "7C3AED",
    string Accent3 = "059669",
    string Accent4 = "D97706",
    string Accent5 = "DC2626",
    string Accent6 = "0891B2",
    string Hyperlink = "38BDF8",
    string FollowedHyperlink = "A78BFA",
    string HeadingFont = "Segoe UI",
    string BodyFont = "Segoe UI",
    bool IsDark = true);

/// <summary>One color stop inside a linear gradient (<see cref="Position"/> in <c>0..1</c>).</summary>
public sealed record SlidesPptxGradientStop(
    double Position,
    string ColorHex,
    double Alpha = 1.0);

/// <summary>A CSS linear gradient expressed in CSS degrees (0 = bottom-to-top, 90 = left-to-right, 180 = top-to-bottom).</summary>
public sealed record SlidesPptxLinearGradient(
    double AngleDeg,
    IReadOnlyList<SlidesPptxGradientStop> Stops);

/// <summary>An outer drop shadow measured from CSS <c>box-shadow</c>.</summary>
public sealed record SlidesPptxShadow(
    double OffsetXPx,
    double OffsetYPx,
    double BlurPx,
    string ColorHex,
    double Alpha = 0.3);

/// <summary>Box or cell padding insets in logical CSS pixels.</summary>
public sealed record SlidesPptxInsets(
    double LeftPx = 0,
    double TopPx = 0,
    double RightPx = 0,
    double BottomPx = 0);

/// <summary>One edge of a table cell or shape border.</summary>
public sealed record SlidesPptxBorderSide(
    double WidthPx,
    string ColorHex,
    double Alpha = 1.0);

/// <summary>Resolved visual styling for a native OOXML chart so titles, axes, gridlines, and series match the slide theme and mode.</summary>
public sealed record SlidesPptxChartStyle(
    string TextColorHex = "F8FAFC",
    string MutedColorHex = "94A3B8",
    string GridlineColorHex = "F8FAFC",
    double GridlineAlpha = 0.14,
    string FontFamily = "Segoe UI",
    IReadOnlyList<string>? SeriesColorsHex = null,
    double TitleFontSizePx = 24,
    double AxisFontSizePx = 16,
    double LegendFontSizePx = 17,
    double? AxisMin = null,
    double? AxisMax = null,
    double? MajorUnit = null);

/// <summary>A single placeholder slot declared on an OpenXML <c>slideLayout</c>.</summary>
public sealed record SlidesPptxPlaceholder(
    string Name,
    string PlaceholderType,
    uint? PlaceholderIndex,
    double X,
    double Y,
    double Width,
    double Height);

/// <summary>A layout definition emitted as <c>ppt/slideLayouts/slideLayoutN.xml</c>.</summary>
public sealed record SlidesPptxLayoutInput(
    string Id,
    string Name,
    IReadOnlyList<SlidesPptxPlaceholder> Placeholders);

/// <summary>One styled run of text inside a paragraph.</summary>
public sealed record SlidesPptxTextRun(
    string Text,
    string FontFamily = "Segoe UI",
    double FontSizePx = 28,
    bool Bold = false,
    bool Italic = false,
    bool Underline = false,
    bool Strikethrough = false,
    string ColorHex = "F8FAFC",
    string? Href = null,
    double ColorAlpha = 1.0,
    double? LetterSpacingPx = null,
    bool AllCaps = false,
    SlidesPptxLinearGradient? TextGradient = null,
    string? HighlightHex = null,
    double HighlightAlpha = 1.0,
    bool LineBreakAfter = false,
    int BaselinePercent = 0);

/// <summary>One paragraph inside a shape or table cell.</summary>
public sealed record SlidesPptxParagraph(
    IReadOnlyList<SlidesPptxTextRun> Runs,
    string Align = "left",
    string? ListKind = null,
    int ListLevel = 0,
    double? LineHeightPx = null,
    double SpaceBeforePx = 0,
    double SpaceAfterPx = 0,
    double MarginLeftPx = 0,
    double IndentPx = 0,
    string? BulletColorHex = null,
    int? OrderedStartAt = null);

/// <summary>One cell inside a native OpenXML <c>a:tbl</c> table.</summary>
public sealed record SlidesPptxTableCell(
    int Row,
    int Column,
    bool IsHeader,
    IReadOnlyList<SlidesPptxParagraph> Paragraphs,
    string? FillHex = null,
    string? BorderHex = null,
    int RowSpan = 1,
    int ColSpan = 1,
    double FillAlpha = 1.0,
    SlidesPptxInsets? Padding = null,
    string VerticalAlign = "top",
    SlidesPptxBorderSide? BorderTop = null,
    SlidesPptxBorderSide? BorderRight = null,
    SlidesPptxBorderSide? BorderBottom = null,
    SlidesPptxBorderSide? BorderLeft = null);

/// <summary>Media payload for a native <c>p:pic</c> element (with optional SVG blip paired with PNG fallback).</summary>
public sealed record SlidesPptxImageInput(
    byte[] PngFallbackBytes,
    byte[]? SvgBytes = null,
    string AltText = "",
    double NaturalWidth = 0,
    double NaturalHeight = 0,
    string? ObjectFit = null,
    double ObjectPositionX = 0.5,
    double ObjectPositionY = 0.5);

/// <summary>Native chart data exported as <c>ppt/charts/chartN.xml</c> plus an embedded <c>.xlsx</c> workbook.</summary>
public sealed record SlidesPptxChartSeriesInput(string Name, IReadOnlyList<double> Values);

/// <summary>Structured chart payload attached to a <see cref="SlidesPptxNodeKind.Chart"/> node.</summary>
public sealed record SlidesPptxChartInput(
    string ChartType,
    string? Title,
    IReadOnlyList<string> Categories,
    IReadOnlyList<SlidesPptxChartSeriesInput> Series,
    SlidesPptxChartStyle? Style = null);

/// <summary>Kind of object emitted onto a PowerPoint slide.</summary>
public enum SlidesPptxNodeKind
{
    /// <summary>Native PresentationML text/shape (<c>p:sp</c> with <c>p:txBody</c>).</summary>
    ShapeText,
    /// <summary>Native DrawingML table (<c>p:graphicFrame</c> / <c>a:tbl</c> with <c>a:tc/a:txBody</c>).</summary>
    Table,
    /// <summary>Native picture (<c>p:pic</c> with <c>a:blip</c> PNG fallback and optional <c>asvg:svgBlip</c>).</summary>
    Picture,
    /// <summary>Native editable DrawingML chart (<c>ppt/charts/chartN.xml</c> + embedded <c>.xlsx</c>).</summary>
    Chart,
}

/// <summary>One concrete visual object emitted onto a PowerPoint slide.</summary>
public sealed record SlidesPptxNodeInput(
    string Name,
    SlidesPptxNodeKind Kind,
    double X,
    double Y,
    double Width,
    double Height,
    string? PlaceholderType = null,
    uint? PlaceholderIndex = null,
    string? FillHex = null,
    string? StrokeHex = null,
    double StrokeWidthPx = 0,
    double CornerRadiusPx = 0,
    double RotationDeg = 0,
    IReadOnlyList<SlidesPptxParagraph>? Paragraphs = null,
    IReadOnlyList<SlidesPptxTableCell>? TableCells = null,
    IReadOnlyList<double>? ColumnWidthsPx = null,
    IReadOnlyList<double>? RowHeightsPx = null,
    SlidesPptxImageInput? Image = null,
    int? Step = null,
    string? MatchKey = null,
    SlidesPptxChartInput? Chart = null,
    double FillAlpha = 1.0,
    SlidesPptxLinearGradient? FillGradient = null,
    double StrokeAlpha = 1.0,
    double Opacity = 1.0,
    SlidesPptxShadow? Shadow = null,
    SlidesPptxInsets? TextInsets = null,
    string VerticalAnchor = "top",
    bool NoWrap = false,
    bool AutoFitText = false,
    bool IsEllipse = false);

/// <summary>One slide ready to be serialized into <c>ppt/slides/slideN.xml</c>.</summary>
public sealed record SlidesPptxSlideInput(
    string SlideId,
    string LayoutId,
    bool Skipped,
    string? BackgroundHex,
    IReadOnlyList<SlidesPptxNodeInput> Nodes,
    string? NotesText = null,
    string? Transition = null,
    SlidesPptxLinearGradient? BackgroundGradient = null,
    byte[]? BackgroundImagePng = null,
    bool? IsDark = null);

/// <summary>Full resolved deck ready for pure-C# OpenXML packaging.</summary>
public sealed record SlidesPptxDeckInput(
    string Title,
    int CanvasWidthPx,
    int CanvasHeightPx,
    SlidesPptxThemePalette Theme,
    string? MasterFooter,
    bool ShowSlideNumbers,
    IReadOnlyList<SlidesPptxLayoutInput> Layouts,
    IReadOnlyList<SlidesPptxSlideInput> Slides,
    IReadOnlyList<ArtifactProblem> PreflightLosses,
    string Lang = "en-US");
