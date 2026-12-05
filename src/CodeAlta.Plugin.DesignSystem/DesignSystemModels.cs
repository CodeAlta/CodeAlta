using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>A diagnostic emitted while parsing, resolving, auditing, or compiling a design system artifact.</summary>
/// <param name="Code">Stable machine-readable diagnostic code (e.g. <c>ds.token.cycle</c>).</param>
/// <param name="Severity">Severity level: <c>error</c>, <c>warning</c>, or <c>info</c>.</param>
/// <param name="Message">Human-readable description of the issue.</param>
/// <param name="Path">Optional file or token path where the issue occurred.</param>
public sealed record DesignSystemDiagnostic(string Code, string Severity, string Message, string? Path = null);

/// <summary>Resolved value and provenance of one DTCG token in a specific theme mode.</summary>
public sealed record ResolvedDesignToken
{
    /// <summary>Gets the canonical dot-separated token path (e.g. <c>color.accent</c>, <c>space.md</c>).</summary>
    public required string Path { get; init; }

    /// <summary>Gets the stable internal identifier stored in <c>$extensions["io.codealta"].id</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the DTCG 2025.10 token type (<c>color</c>, <c>dimension</c>, <c>fontFamily</c>, <c>fontWeight</c>, <c>number</c>, <c>duration</c>, <c>cubicBezier</c>, <c>shadow</c>, <c>border</c>, <c>typography</c>, etc.).</summary>
    public required string Type { get; init; }

    /// <summary>Gets the semantic group prefix (e.g. <c>color</c>, <c>space</c>, <c>radius</c>, <c>typography</c>).</summary>
    public required string Group { get; init; }

    /// <summary>Gets the CSS custom property name for this token (e.g. <c>--ds-color-accent</c>).</summary>
    public required string CssVariable { get; init; }

    /// <summary>Gets the raw authored JSON value before alias dereferencing.</summary>
    public JsonElement AuthoredValue { get; init; }

    /// <summary>Gets the fully resolved JSON value after dereferencing aliases.</summary>
    public JsonElement ResolvedValue { get; init; }

    /// <summary>Gets the CSS string representation emitted in <c>tokens.css</c>.</summary>
    public required string CssValue { get; init; }

    /// <summary>Gets whether the authored value is an alias reference (<c>{group.token}</c> or <c>$ref</c>).</summary>
    public bool IsAlias { get; init; }

    /// <summary>Gets the direct alias target token path when <see cref="IsAlias"/> is true; null otherwise.</summary>
    public string? AliasTarget { get; init; }

    /// <summary>Gets the ordered chain of token paths traversed to resolve this token.</summary>
    public IReadOnlyList<string> AliasChain { get; init; } = [];

    /// <summary>Gets the optional DTCG <c>$description</c>.</summary>
    public string? Description { get; init; }

    /// <summary>Gets optional provenance tag (e.g. <c>src/style.css:42</c> or <c>preset:swiss-editorial</c>).</summary>
    public string? Provenance { get; init; }

    /// <summary>Gets optional token role paired against for contrast auditing (from <c>$extensions["io.codealta"].contrastAgainst</c>).</summary>
    public string? ContrastAgainst { get; init; }

    /// <summary>Gets the contrast role (<c>normal-text</c>, <c>large-text</c>, or <c>ui</c>).</summary>
    public string? ContrastRole { get; init; }

    /// <summary>Gets whether this token is deprecated.</summary>
    public bool Deprecated { get; init; }

    /// <summary>Gets the source file relative to the artifact where this mode's value was defined.</summary>
    public required string SourceFile { get; init; }
}

/// <summary>Resolved token catalog across all modes defined in <c>tokens/theme.resolver.json</c>.</summary>
public sealed record DesignSystemResolvedModel
{
    /// <summary>Gets the ordered mode names (always starting with the default mode, typically <c>light</c>).</summary>
    public required IReadOnlyList<string> Modes { get; init; }

    /// <summary>Gets the default mode name.</summary>
    public required string DefaultMode { get; init; }

    /// <summary>Gets the resolved tokens keyed by mode name, then by canonical token path.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, ResolvedDesignToken>> ByMode { get; init; }

    /// <summary>Gets all diagnostics encountered while loading and resolving tokens.</summary>
    public IReadOnlyList<DesignSystemDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>Gets whether resolution completed without any error-level diagnostics.</summary>
    public bool IsValid => !Diagnostics.Any(static d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Local theme resolver document (<c>tokens/theme.resolver.json</c>).</summary>
public sealed record DesignSystemResolverFile
{
    /// <summary>Gets the resolver schema version (1).</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets the default mode name.</summary>
    public string DefaultMode { get; init; } = "light";

    /// <summary>Gets the ordered base token files loaded before mode overrides.</summary>
    public IReadOnlyList<string> BaseSets { get; init; } = ["tokens/base.tokens.json"];

    /// <summary>Gets mode override files keyed by mode name (for example <c>light</c>, <c>dark</c>, <c>high-contrast</c>).</summary>
    public Dictionary<string, IReadOnlyList<string>> Modes { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Presentation deck layout and chart styling patterns (<c>patterns/deck.json</c>).</summary>
public sealed record DesignSystemDeckPatterns
{
    /// <summary>Gets the schema version (1).</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets slide canvas width in CSS px (default 1920).</summary>
    public int SlideWidth { get; init; } = 1920;

    /// <summary>Gets slide canvas height in CSS px (default 1080).</summary>
    public int SlideHeight { get; init; } = 1080;

    /// <summary>Gets horizontal safe margin in CSS px.</summary>
    public int MarginX { get; init; } = 96;

    /// <summary>Gets vertical safe margin in CSS px.</summary>
    public int MarginY { get; init; } = 72;

    /// <summary>Gets the ordered chart series token paths or hex colors.</summary>
    public IReadOnlyList<string> ChartSeries { get; init; } =
    [
        "color.accent",
        "color.secondary",
        "color.success",
        "color.warning",
        "color.danger",
        "color.ink-muted",
    ];

    /// <summary>Gets the deck master definitions previewed on the Deck Masters artboard.</summary>
    public IReadOnlyList<DesignSystemDeckMaster> Masters { get; init; } = [];
}

/// <summary>One slide master archetype inside <see cref="DesignSystemDeckPatterns"/>.</summary>
public sealed record DesignSystemDeckMaster
{
    /// <summary>Gets the stable id of the master (e.g. <c>title</c>, <c>section</c>, <c>content-chart</c>, <c>two-column</c>, <c>table</c>, <c>quote</c>).</summary>
    public required string Id { get; init; }

    /// <summary>Gets the display name shown on the specimen.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the layout archetype (<c>title</c>, <c>section</c>, <c>content-chart</c>, <c>two-column</c>, <c>table</c>, <c>quote</c>).</summary>
    public required string Layout { get; init; }

    /// <summary>Gets the surface tone (<c>surface</c>, <c>surface-elevated</c>, or <c>accent-invert</c>).</summary>
    public string Tone { get; init; } = "surface";

    /// <summary>Gets sample heading text shown in the specimen preview.</summary>
    public string SampleHeading { get; init; } = string.Empty;

    /// <summary>Gets sample body or caption text shown in the specimen preview.</summary>
    public string SampleBody { get; init; } = string.Empty;
}

/// <summary>Data-only declarative UI component recipe (<c>components/&lt;id&gt;.json</c>) rendered safely in Shadow DOM.</summary>
public sealed record DesignSystemComponentRecipe
{
    /// <summary>Gets the schema version (1).</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets the stable component id (e.g. <c>button</c>, <c>text-field</c>, <c>card</c>, <c>badge</c>).</summary>
    public required string Id { get; init; }

    /// <summary>Gets the display name (e.g. <c>Button</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Gets the category (<c>Actions</c>, <c>Inputs</c>, <c>Surfaces</c>, <c>Feedback</c>, <c>Navigation</c>).</summary>
    public string Category { get; init; } = "Components";

    /// <summary>Gets a concise description of component purpose and accessibility guidance.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>Gets the interactive states demonstrated (<c>rest</c>, <c>hover</c>, <c>focus</c>, <c>pressed</c>, <c>disabled</c>, <c>error</c>).</summary>
    public IReadOnlyList<string> States { get; init; } = ["rest", "hover", "focus", "disabled"];

    /// <summary>Gets the named variants (e.g. <c>primary</c>, <c>secondary</c>, <c>ghost</c>, <c>danger</c>).</summary>
    public IReadOnlyList<DesignSystemComponentVariant> Variants { get; init; } = [];

    /// <summary>Gets the scoped CSS rules for the Shadow DOM host using only <c>--ds-*</c> custom properties.</summary>
    public string Css { get; init; } = string.Empty;
}

/// <summary>One named variant of a <see cref="DesignSystemComponentRecipe"/>.</summary>
public sealed record DesignSystemComponentVariant
{
    /// <summary>Gets the variant id (e.g. <c>primary</c>, <c>default</c>).</summary>
    public required string Id { get; init; }

    /// <summary>Gets the human-readable variant label.</summary>
    public required string Label { get; init; }

    /// <summary>Gets the declarative element tree rendered inside Shadow DOM (no raw scripts or inline event handlers).</summary>
    public required DesignSystemRecipeNode Root { get; init; }
}

/// <summary>A strictly declarative DOM node inside a <see cref="DesignSystemComponentRecipe"/>.</summary>
public sealed record DesignSystemRecipeNode
{
    /// <summary>Gets the allowlisted HTML tag name (<c>div</c>, <c>span</c>, <c>button</c>, <c>input</c>, <c>label</c>, <c>p</c>, <c>h1</c>–<c>h6</c>, <c>ul</c>, <c>li</c>, <c>small</c>).</summary>
    public required string Tag { get; init; }

    /// <summary>Gets optional CSS class names applied to the node.</summary>
    public string? ClassName { get; init; }

    /// <summary>Gets optional text content (HTML-escaped before rendering).</summary>
    public string? Text { get; init; }

    /// <summary>Gets optional safe HTML attributes (e.g. <c>type</c>, <c>placeholder</c>, <c>value</c>, <c>disabled</c>, <c>aria-label</c>, <c>aria-invalid</c>, <c>data-state</c>).</summary>
    public Dictionary<string, string>? Attributes { get; init; }

    /// <summary>Gets optional child nodes.</summary>
    public IReadOnlyList<DesignSystemRecipeNode>? Children { get; init; }
}

/// <summary>Asset catalog with redistribution rights metadata (<c>assets/catalog.json</c>).</summary>
public sealed record DesignSystemAssetCatalog
{
    /// <summary>Gets the schema version (1).</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets the declared local assets (fonts, logos, icons).</summary>
    public IReadOnlyList<DesignSystemAssetEntry> Assets { get; init; } = [];
}

/// <summary>One locally stored font or brand asset inside <see cref="DesignSystemAssetCatalog"/>.</summary>
public sealed record DesignSystemAssetEntry
{
    /// <summary>Gets the relative path inside the artifact (e.g. <c>assets/fonts/inter-regular.woff2</c>).</summary>
    public required string Path { get; init; }

    /// <summary>Gets the asset kind: <c>font</c>, <c>logo</c>, or <c>image</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>Gets the redistribution rights: <c>redistributable</c>, <c>internal-only</c>, or <c>unknown</c>.</summary>
    public string Rights { get; init; } = "unknown";

    /// <summary>Gets optional font family name (for <c>kind == "font"</c>).</summary>
    public string? Family { get; init; }

    /// <summary>Gets optional font weight (e.g. <c>400</c>, <c>400 700</c>).</summary>
    public string? Weight { get; init; }

    /// <summary>Gets optional font style (<c>normal</c> or <c>italic</c>).</summary>
    public string? Style { get; init; }

    /// <summary>Gets optional license name (e.g. <c>OFL-1.1</c>, <c>Commercial Internal</c>).</summary>
    public string? License { get; init; }

    /// <summary>Gets optional attribution note.</summary>
    public string? Attribution { get; init; }
}

/// <summary>Grouped extraction review decisions (<c>meta/decisions.json</c>).</summary>
public sealed record DesignSystemReviewDecisionSet
{
    /// <summary>Gets the schema version (1).</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets the extraction decision items.</summary>
    public IReadOnlyList<DesignSystemReviewDecision> Decisions { get; init; } = [];
}

/// <summary>One candidate token or conflict decision awaiting or recording user review.</summary>
public sealed record DesignSystemReviewDecision
{
    /// <summary>Gets the stable decision id.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the group label (e.g. <c>Brand Palette</c>, <c>Typography</c>).</summary>
    public required string Group { get; init; }

    /// <summary>Gets the short title (e.g. <c>color.accent conflict</c>).</summary>
    public required string Title { get; init; }

    /// <summary>Gets the status: <c>pending</c>, <c>accepted</c>, <c>deferred</c>, or <c>rejected</c>.</summary>
    public string Status { get; init; } = "pending";

    /// <summary>Gets the provenance string (e.g. <c>src/style.css:42</c> or <c>brand-guide.pdf p.7</c>).</summary>
    public string? Provenance { get; init; }

    /// <summary>Gets the confidence score (<c>high</c>, <c>medium</c>, <c>estimated</c>).</summary>
    public string Confidence { get; init; } = "high";

    /// <summary>Gets a human-readable description of the conflict or finding.</summary>
    public string? Summary { get; init; }

    /// <summary>Gets the optional target token path affected.</summary>
    public string? TokenPath { get; init; }

    /// <summary>Gets candidate values when resolving a conflict.</summary>
    public IReadOnlyList<DesignSystemDecisionCandidate> Candidates { get; init; } = [];
}

/// <summary>One selectable option inside a <see cref="DesignSystemReviewDecision"/>.</summary>
public sealed record DesignSystemDecisionCandidate(string Label, string Value, string? Provenance = null);

/// <summary>Multi-page artboard board manifest (<c>generated/board.json</c>) consumed by Desktop's shared Artboard Stage.</summary>
public sealed record DesignSystemBoardManifest
{
    /// <summary>Gets the schema version (1).</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets the default stage view mode (<c>board</c>, <c>focused</c>, or <c>grid</c>).</summary>
    public string DefaultView { get; init; } = "board";

    /// <summary>Gets the artboard id used as the cover / default selection.</summary>
    public string CoverArtboard { get; init; } = "overview";

    /// <summary>Gets the ordered logical pages of the artifact.</summary>
    public IReadOnlyList<DesignSystemBoardPage> Pages { get; init; } = [];

    /// <summary>Gets optional spatial section headings on pages.</summary>
    public IReadOnlyList<DesignSystemBoardSection> Sections { get; init; } = [];

    /// <summary>Gets the spatial artboards placed on pages.</summary>
    public IReadOnlyList<DesignSystemArtboard> Artboards { get; init; } = [];
}

/// <summary>One logical page inside <see cref="DesignSystemBoardManifest"/>.</summary>
public sealed record DesignSystemBoardPage(string Id, string Name);

/// <summary>One spatial section label on a page inside <see cref="DesignSystemBoardManifest"/>.</summary>
public sealed record DesignSystemBoardSection(string Id, string Page, string Title, double X, double Y);

/// <summary>One artboard frame on a page inside <see cref="DesignSystemBoardManifest"/>.</summary>
public sealed record DesignSystemArtboard
{
    /// <summary>Gets the stable artboard id.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the parent page id.</summary>
    public required string Page { get; init; }

    /// <summary>Gets the artboard title displayed above the frame.</summary>
    public required string Title { get; init; }

    /// <summary>Gets the relative HTML file served under <c>artifact://</c>.</summary>
    public required string File { get; init; }

    /// <summary>Gets world-space X coordinate in CSS px.</summary>
    public double X { get; init; }

    /// <summary>Gets world-space Y coordinate in CSS px.</summary>
    public double Y { get; init; }

    /// <summary>Gets artboard width in CSS px.</summary>
    public double Width { get; init; } = 960;

    /// <summary>Gets artboard height in CSS px.</summary>
    public double Height { get; init; } = 680;

    /// <summary>Gets sizing mode (<c>fixed</c> or <c>flow</c>).</summary>
    public string Sizing { get; init; } = "fixed";

    /// <summary>Gets optional CSS background color or variable.</summary>
    public string? Background { get; init; }

    /// <summary>Gets optional corner radius in px.</summary>
    public double Radius { get; init; } = 12;

    /// <summary>Gets the forced theme mode (<c>light</c> or <c>dark</c>) for this artboard; null for active mode.</summary>
    public string? Mode { get; init; }

    /// <summary>Gets the editable Markdown document id backing this artboard (for example <c>overview</c> or <c>accessibility</c>); null when the artboard is not a Markdown document.</summary>
    public string? DocId { get; init; }

    /// <summary>Gets the relative source path of the backing Markdown document (for example <c>DESIGN.md</c> or <c>docs/accessibility.md</c>).</summary>
    public string? DocPath { get; init; }

    /// <summary>Gets how edits to this Markdown artboard are saved (<c>doc</c> via <c>upsert-doc</c>, or <c>notes</c> via <c>upsert-artboard</c>).</summary>
    public string? DocKind { get; init; }
}

/// <summary>A Markdown documentation entry in the design system (<c>DESIGN.md</c> overview or <c>docs/&lt;id&gt;.md</c>).</summary>
/// <param name="Id">Stable document id (<c>overview</c> for <c>DESIGN.md</c>, or slug for <c>docs/&lt;id&gt;.md</c>).</param>
/// <param name="Title">Human-readable document title.</param>
/// <param name="Path">Relative path inside the artifact folder.</param>
/// <param name="Markdown">Markdown prose content (front matter stripped for <c>DESIGN.md</c>).</param>
/// <param name="IsOverview">True for the root <c>DESIGN.md</c> brief.</param>
public sealed record DesignSystemDocEntry(string Id, string Title, string Path, string Markdown, bool IsOverview = false);

/// <summary>Persistent user/agent customizations to pages and artboards (<c>meta/pages.json</c>).</summary>
public sealed record DesignSystemPagesConfig
{
    /// <summary>Gets the schema version (1).</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets user/agent-created custom pages appended to the board manifest.</summary>
    public IReadOnlyList<DesignSystemBoardPage> CustomPages { get; init; } = [];

    /// <summary>Gets user/agent-created custom artboards placed on built-in or custom pages.</summary>
    public IReadOnlyList<DesignSystemCustomArtboard> CustomArtboards { get; init; } = [];

    /// <summary>Gets custom display names for built-in or custom pages keyed by page id.</summary>
    public Dictionary<string, string> PageRenames { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Gets custom display titles for built-in or custom artboards keyed by artboard id.</summary>
    public Dictionary<string, string> ArtboardRenames { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Gets ids of built-in artboards explicitly hidden by the author.</summary>
    public IReadOnlyList<string> HiddenBuiltInArtboards { get; init; } = [];

    /// <summary>Gets explicit display order of page ids; unlisted pages preserve their default relative order.</summary>
    public IReadOnlyList<string> PageOrder { get; init; } = [];

    /// <summary>Gets explicit parent page overrides keyed by artboard id (supports moving any artboard between pages).</summary>
    public Dictionary<string, string> ArtboardPages { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Gets per-page explicit artboard ordering keyed by page id.</summary>
    public Dictionary<string, IReadOnlyList<string>> ArtboardOrder { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>A custom declarative artboard authored in <c>meta/pages.json</c> (Markdown doc or token group showcase).</summary>
public sealed record DesignSystemCustomArtboard
{
    /// <summary>Gets the stable artboard id.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the parent page id.</summary>
    public required string Page { get; init; }

    /// <summary>Gets the display title.</summary>
    public required string Title { get; init; }

    /// <summary>Gets the declarative kind: <c>doc</c> (renders a Markdown doc), <c>tokens</c> (renders a token group), or <c>notes</c> (inline Markdown).</summary>
    public string Kind { get; init; } = "doc";

    /// <summary>Gets the linked document id when <see cref="Kind"/> is <c>doc</c>.</summary>
    public string? DocId { get; init; }

    /// <summary>Gets the token group name when <see cref="Kind"/> is <c>tokens</c>.</summary>
    public string? Group { get; init; }

    /// <summary>Gets inline Markdown content when <see cref="Kind"/> is <c>notes</c>.</summary>
    public string? Markdown { get; init; }

    /// <summary>Gets default width in CSS px.</summary>
    public double Width { get; init; } = 960;

    /// <summary>Gets default height in CSS px.</summary>
    public double Height { get; init; } = 680;

    /// <summary>Gets optional forced theme mode.</summary>
    public string? Mode { get; init; }
}

/// <summary>Deterministic build receipt (<c>generated/build.json</c>) tracking input and output SHA-256 digests without timestamps.</summary>
public sealed record DesignSystemBuildReceipt
{
    /// <summary>Gets the schema version (1).</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets the compiler version string.</summary>
    public string CompilerVersion { get; init; } = "1.0.0";

    /// <summary>Gets sorted input file relative paths mapped to their lowercase SHA-256 hex digest.</summary>
    public SortedDictionary<string, string> Inputs { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Gets sorted generated output file relative paths mapped to their lowercase SHA-256 hex digest.</summary>
    public SortedDictionary<string, string> Outputs { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Result of checking 3-way drift between canonical inputs, last build receipt, and current generated files on disk.</summary>
/// <param name="HasReceipt">Whether <c>generated/build.json</c> existed and was readable.</param>
/// <param name="InputsChanged">Input paths whose current SHA-256 differs from the build receipt.</param>
/// <param name="ManualEdits">Generated output paths modified externally since the last build receipt.</param>
/// <param name="MissingOutputs">Generated output paths recorded in the receipt that are missing on disk.</param>
public sealed record DesignSystemDriftReport(
    bool HasReceipt,
    IReadOnlyList<string> InputsChanged,
    IReadOnlyList<string> ManualEdits,
    IReadOnlyList<string> MissingOutputs)
{
    /// <summary>Gets whether any generated file was externally edited since the last compile.</summary>
    public bool HasManualEdits => ManualEdits.Count > 0;

    /// <summary>Gets whether recompiling would update outputs because inputs changed or outputs are missing.</summary>
    public bool NeedsRebuild => !HasReceipt || InputsChanged.Count > 0 || MissingOutputs.Count > 0;
}

/// <summary>One contrast check entry (normative WCAG 2.2 AA + advisory APCA).</summary>
public sealed record DesignSystemContrastEntry
{
    /// <summary>Gets the mode name (e.g. <c>light</c>, <c>dark</c>).</summary>
    public required string Mode { get; init; }

    /// <summary>Gets the foreground token path.</summary>
    public required string ForegroundToken { get; init; }

    /// <summary>Gets the resolved foreground CSS color.</summary>
    public required string ForegroundColor { get; init; }

    /// <summary>Gets the background token path.</summary>
    public required string BackgroundToken { get; init; }

    /// <summary>Gets the resolved background CSS color.</summary>
    public required string BackgroundColor { get; init; }

    /// <summary>Gets the target role: <c>normal-text</c> (4.5:1), <c>large-text</c> (3.0:1), or <c>ui</c> (3.0:1).</summary>
    public required string Role { get; init; }

    /// <summary>Gets the normative WCAG 2.2 contrast ratio (1.0 to 21.0); null when manual review is required.</summary>
    public double? WcagRatio { get; init; }

    /// <summary>Gets the required minimum WCAG 2.2 AA ratio for this role.</summary>
    public double RequiredRatio { get; init; }

    /// <summary>Gets the normative status: <c>pass-aaa</c>, <c>pass-aa</c>, <c>fail</c>, or <c>manual-review</c>.</summary>
    public required string WcagStatus { get; init; }

    /// <summary>Gets the advisory signed APCA Lc score (-108 to +106); null when manual review is required.</summary>
    public double? ApcaLc { get; init; }

    /// <summary>Gets the APCA algorithm identifier (always explicitly labeled advisory).</summary>
    public string ApcaAlgorithm { get; init; } = "APCA-W3 0.0.98G-4g (advisory)";

    /// <summary>Gets an optional guidance note (for example why manual review is needed or suggested fix).</summary>
    public string? Note { get; init; }
}

/// <summary>Complete accessibility, token, and asset audit report for a design system.</summary>
public sealed record DesignSystemAuditReport
{
    /// <summary>Gets the normative WCAG 2.2 AA + advisory APCA contrast checks across all modes.</summary>
    public IReadOnlyList<DesignSystemContrastEntry> Contrast { get; init; } = [];

    /// <summary>Gets structural token, font, and asset diagnostics.</summary>
    public IReadOnlyList<DesignSystemDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>Gets the count of normative WCAG 2.2 AA contrast failures.</summary>
    public int WcagFailureCount => Contrast.Count(static c => string.Equals(c.WcagStatus, "fail", StringComparison.Ordinal));

    /// <summary>Gets the count of contrast pairs requiring manual review.</summary>
    public int ManualReviewCount => Contrast.Count(static c => string.Equals(c.WcagStatus, "manual-review", StringComparison.Ordinal));

    /// <summary>Gets the count of error-level structural diagnostics.</summary>
    public int ErrorCount => Diagnostics.Count(static d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
}
