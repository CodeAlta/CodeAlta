using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Artifacts;

/// <summary>
/// The manifest of an artifact: the file <c>artifact.json</c> at the root of its folder, or of its zip. It says what the
/// artifact is (its identity, its type, its card) and what its page asks of CodeAlta; it holds nothing of the computer
/// it was made on. A member this version of CodeAlta does not know is kept in <see cref="Extra"/> and written back.
/// </summary>
public sealed record ArtifactManifest
{
    /// <summary>The name of the manifest file.</summary>
    public const string FileName = "artifact.json";

    /// <summary>The version of the format this CodeAlta writes.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The largest manifest that is read, in bytes.</summary>
    public const int MaximumBytes = 512 * 1024;

    /// <summary>
    /// Says whether a text is the id of a type of artifact: lowercase letters, digits and hyphens, with one dot after the
    /// id of the plugin that brings it, such as <c>page</c> or <c>acme.board</c>.
    /// </summary>
    /// <param name="value">The text.</param>
    /// <returns>Whether it is the id of a type.</returns>
    public static bool IsTypeId(string? value) => ArtifactManifestValidator.IsTypeId(value);

    /// <summary>Says whether a text is a versioned artifact input protocol id, such as <c>design.tokens/v1</c>.</summary>
    /// <param name="value">The text.</param>
    /// <returns>Whether it is a valid protocol id.</returns>
    public static bool IsProtocolId(string? value) => ArtifactManifestValidator.IsProtocolId(value);

    /// <summary>Says whether a text is a content payload digest (<c>sha256:&lt;64 lowercase hex&gt;</c>).</summary>
    /// <param name="value">The text.</param>
    /// <returns>Whether it is a valid digest.</returns>
    public static bool IsPayloadDigest(string? value) => ArtifactManifestValidator.IsPayloadDigest(value);

    /// <summary>Gets the version of the format of the manifest and of the layout of the artifact.</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Gets the identity of the artifact: a lowercase UUID, kept across renames, moves and the zip form.</summary>
    public string? Id { get; set; }

    /// <summary>Gets the id of the type of the artifact, such as <c>page</c> or <c>acme.board</c>.</summary>
    public string? Type { get; set; }

    /// <summary>Gets the version of what the type owns: <see cref="TypeData"/> and the files of the type.</summary>
    public int TypeVersion { get; set; } = 1;

    /// <summary>Gets the version of the bridge between the page and its host that the page was written for.</summary>
    public string? BridgeVersion { get; set; } = "1.0";

    /// <summary>Gets the path of the page that opens, relative to the artifact.</summary>
    public string? Entry { get; set; } = "index.html";

    /// <summary>Gets the card of the artifact.</summary>
    public ArtifactCard? Card { get; set; }

    /// <summary>Gets the labels that travel with the artifact.</summary>
    public IReadOnlyList<string>? Labels { get; set; }

    /// <summary>Gets the typed inputs from other artifacts materialized into this artifact under <c>inputs/</c>.</summary>
    public IReadOnlyList<ArtifactInputBinding>? Uses { get; set; }

    /// <summary>Gets where the review record is and whether an export for others carries it.</summary>
    public ArtifactReviewSettings? Review { get; set; }

    /// <summary>Gets what the page asks of its host.</summary>
    public ArtifactCapabilities? Capabilities { get; set; }

    /// <summary>Gets the C# plugin of the artifact.</summary>
    public ArtifactPluginSettings? Plugin { get; set; }

    /// <summary>Gets the size the page is shown at.</summary>
    public ArtifactViewport? Viewport { get; set; }

    /// <summary>Gets the controls the page declares for its tweaks.</summary>
    public IReadOnlyList<ArtifactTweak>? Tweaks { get; set; }

    /// <summary>Gets where the artifact comes from.</summary>
    public ArtifactProvenance? Provenance { get; set; }

    /// <summary>Gets the object the type owns. The core keeps it as it is, also when the plugin of the type is absent.</summary>
    public JsonElement? TypeData { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know, kept to be written back.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>The card of an artifact: what a catalog shows of it.</summary>
public sealed record ArtifactCard
{
    /// <summary>The longest title.</summary>
    public const int MaximumTitleLength = 120;

    /// <summary>The longest description.</summary>
    public const int MaximumDescriptionLength = 500;

    /// <summary>Says whether a text is a color of a card: <c>#rgb</c> or <c>#rrggbb</c>.</summary>
    /// <param name="value">The text.</param>
    /// <returns>Whether it is such a color.</returns>
    public static bool IsColor(string? value) => ArtifactManifestValidator.IsColor(value);

    /// <summary>Gets the title, on one line.</summary>
    public string? Title { get; set; }

    /// <summary>Gets the short description.</summary>
    public string? Description { get; set; }

    /// <summary>Gets the icon: the name of an icon of the application, or an SVG file under <c>card/</c>.</summary>
    public string? Icon { get; set; }

    /// <summary>Gets the color, as <c>#rgb</c> or <c>#rrggbb</c>.</summary>
    public string? Color { get; set; }

    /// <summary>Gets the banner: an image file under <c>card/</c>.</summary>
    public string? Banner { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>A typed input from another artifact, materialized as a pinned data snapshot under <c>inputs/</c>.</summary>
public sealed record ArtifactInputBinding
{
    /// <summary>The policy of a binding whose projected bytes are pinned locally in the consumer artifact.</summary>
    public const string PinnedPolicy = "pinned";

    /// <summary>Gets the name of the consumer input slot, such as <c>theme</c>, <c>partner</c>, or <c>dataset</c>.</summary>
    public string? Slot { get; set; }

    /// <summary>Gets the optional item key within a multi-binding slot (<c>MaxCount &gt; 1</c>).</summary>
    public string? Key { get; set; }

    /// <summary>Gets the mount key for this binding: <see cref="Key"/> when set, otherwise <see cref="Slot"/>.</summary>
    [JsonIgnore]
    public string EffectiveKey => string.IsNullOrEmpty(Key) ? Slot ?? string.Empty : Key;

    /// <summary>Gets the versioned data protocol offered by the provider, such as <c>design.tokens/v1</c>.</summary>
    public string? Protocol { get; set; }

    /// <summary>Gets the portable identity of the provider artifact the snapshot was projected from.</summary>
    public ArtifactInputSource? Source { get; set; }

    /// <summary>Gets the update policy; <see cref="PinnedPolicy"/> by default.</summary>
    public string? Policy { get; set; } = PinnedPolicy;

    /// <summary>Gets the pinned content digest and local mount folder of the materialized input.</summary>
    public ArtifactInputLock? Lock { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Portable provenance of a provider artifact referenced by an <see cref="ArtifactInputBinding"/>.</summary>
public sealed record ArtifactInputSource
{
    /// <summary>Gets the stable lowercase UUID of the provider artifact.</summary>
    public string? Id { get; set; }

    /// <summary>Gets the display name of the provider artifact when the binding was materialized.</summary>
    public string? Name { get; set; }

    /// <summary>Gets an optional symbolic project locator (<c>.</c> for the same project, or a project slug); never an OS path.</summary>
    public string? Project { get; set; }

    /// <summary>Gets an optional artifact key in the provider project's map (<c>.alta/projects.toml</c>).</summary>
    public string? Key { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>The reproducible content lock of a materialized artifact input.</summary>
public sealed record ArtifactInputLock
{
    /// <summary>Gets the deterministic content payload digest (<c>sha256:&lt;64 lowercase hex&gt;</c>).</summary>
    public string? Digest { get; set; }

    /// <summary>Gets the relative folder inside the consumer artifact where the projected files live, under <c>inputs/</c>.</summary>
    public string? Path { get; set; }

    /// <summary>Gets an optional human-readable release or version label of the provider.</summary>
    public string? Release { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Where the review record of an artifact is, and whether a copy given away carries it.</summary>
public sealed record ArtifactReviewSettings
{
    /// <summary>Gets the folder of the review record, relative to the artifact.</summary>
    public string? Path { get; set; } = "review";

    /// <summary>Gets a value indicating whether an export for others carries the review record.</summary>
    public bool IncludeOnExport { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>What the page of an artifact asks of its host. Everything is off unless it is declared here.</summary>
public sealed record ArtifactCapabilities
{
    /// <summary>Gets the origins the page may reach, each as <c>https://host</c> or <c>https://host:port</c>.</summary>
    public IReadOnlyList<string>? Network { get; set; }

    /// <summary>Gets the vendored libraries the page uses, each as <c>name@major</c>.</summary>
    public IReadOnlyList<string>? Libraries { get; set; }

    /// <summary>Gets the exact bytes of the libraries, which the host writes.</summary>
    public IReadOnlyList<ArtifactLibraryLock>? LibraryLock { get; set; }

    /// <summary>Gets a value indicating whether the page may ask to save a file.</summary>
    public bool Downloads { get; set; }

    /// <summary>Gets a value indicating whether the page keeps data in the storage of its origin.</summary>
    public bool Storage { get; set; } = true;

    /// <summary>Gets a value indicating whether the artifact may create sessions.</summary>
    public bool Sessions { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>The exact version and bytes of a vendored library a page was written for.</summary>
public sealed record ArtifactLibraryLock
{
    /// <summary>Gets the name of the library.</summary>
    public string? Name { get; set; }

    /// <summary>Gets its exact version.</summary>
    public string? Version { get; set; }

    /// <summary>Gets the SHA-256 of its files, in lowercase hexadecimal.</summary>
    public string? Sha256 { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>The C# plugin an artifact carries.</summary>
public sealed record ArtifactPluginSettings
{
    /// <summary>Gets the source file the plugin starts from, under <c>plugin/</c>.</summary>
    public string? Entry { get; set; } = "plugin/plugin.cs";

    /// <summary>Gets the lowest version of the plugin API of the host that the plugin needs.</summary>
    public string? MinHostApiVersion { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>The size a page is shown at.</summary>
public sealed record ArtifactViewport
{
    /// <summary>The mode of a page that follows the size of its tab.</summary>
    public const string Responsive = "responsive";

    /// <summary>The mode of a page with a size of its own, which is scaled to its tab.</summary>
    public const string Fixed = "fixed";

    /// <summary>Gets the mode: <see cref="Responsive"/> or <see cref="Fixed"/>.</summary>
    public string? Mode { get; set; } = Responsive;

    /// <summary>Gets the width of a fixed page, in CSS pixels.</summary>
    public int? Width { get; set; }

    /// <summary>Gets the height of a fixed page, in CSS pixels.</summary>
    public int? Height { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>A control the page declares for one of its tweaks.</summary>
public sealed record ArtifactTweak
{
    /// <summary>Gets the id of the tweak, unique in the artifact.</summary>
    public string? Id { get; set; }

    /// <summary>Gets its label.</summary>
    public string? Label { get; set; }

    /// <summary>Gets the kind of control.</summary>
    public string? Kind { get; set; }

    /// <summary>Gets the value it starts with.</summary>
    public JsonElement? Default { get; set; }

    /// <summary>Gets the lowest value of a number.</summary>
    public double? Min { get; set; }

    /// <summary>Gets the highest value of a number.</summary>
    public double? Max { get; set; }

    /// <summary>Gets the step of a number.</summary>
    public double? Step { get; set; }

    /// <summary>Gets the values of a choice.</summary>
    public IReadOnlyList<JsonElement>? Options { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Where an artifact comes from. Nothing here names a computer, a folder or a session.</summary>
public sealed record ArtifactProvenance
{
    /// <summary>Gets when the artifact was created.</summary>
    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>Gets when it was last changed.</summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Gets the model that wrote it.</summary>
    public string? Model { get; set; }

    /// <summary>Gets the version of CodeAlta that created it.</summary>
    public string? AppVersion { get; set; }

    /// <summary>Gets the identity of the artifact it was copied from.</summary>
    public string? RemixedFrom { get; set; }

    /// <summary>Gets the members this version of CodeAlta does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(ArtifactManifest))]
internal sealed partial class ArtifactJsonContext : JsonSerializerContext;

// The same manifest on one line, for one that is too large when it is indented.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ArtifactManifest))]
internal sealed partial class ArtifactCompactJsonContext : JsonSerializerContext;
