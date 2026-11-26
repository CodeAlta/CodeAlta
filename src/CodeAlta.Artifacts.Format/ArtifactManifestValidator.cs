using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

// What a manifest of the current version must hold. Every problem is reported, not the first only.
internal static partial class ArtifactManifestValidator
{
    private const int MaximumLabelLength = 64;
    private const int MaximumViewportSize = 16384;

    private static readonly string[] EntryExtensions = [".html", ".htm", ".md"];
    private static readonly string[] BannerExtensions = [".webp", ".png", ".jpg", ".jpeg"];

    public static List<ArtifactProblem> Validate(ArtifactManifest manifest)
    {
        var problems = new List<ArtifactProblem>();
        void Add(string member, string message) => problems.Add(new("manifest." + member, message, member));

        if (manifest.Id is null || !Guid.TryParseExact(manifest.Id, "D", out _) || !manifest.Id.Equals(manifest.Id.ToLowerInvariant(), StringComparison.Ordinal))
            Add("id", "`id` must be a UUID in lowercase, such as 019a2f7c-3e18-7b20-9a14-8d2f41c0e112.");
        if (manifest.Type is null || !TypeId().IsMatch(manifest.Type))
            Add("type", "`type` must be the id of an artifact type: lowercase letters, digits and hyphens, with one dot after the id of a plugin, such as `page` or `acme.board`.");
        if (manifest.TypeVersion < 1) Add("typeVersion", "`typeVersion` must be 1 or more.");
        if (manifest.BridgeVersion is null || !BridgeVersion().IsMatch(manifest.BridgeVersion))
            Add("bridgeVersion", "`bridgeVersion` must be a major and a minor number, such as `1.0`.");
        if (!ArtifactPath.IsSafe(manifest.Entry) || ArtifactPath.IsReserved(manifest.Entry!) || !HasExtension(manifest.Entry!, EntryExtensions))
            Add("entry", "`entry` must be the relative path of an .html or .md file of the artifact, outside the folders the core keeps (card, design-system, review, plugin, vendor).");

        ValidateCard(manifest.Card, Add);
        if (manifest.Labels is { } labels && labels.Any(static label => string.IsNullOrWhiteSpace(label) || label.Length > MaximumLabelLength || label.Any(char.IsControl)))
            Add("labels", $"A label must have 1 to {MaximumLabelLength} characters on one line.");
        if (manifest.DesignSystem is { } designSystem)
        {
            if (string.IsNullOrWhiteSpace(designSystem.Name)) Add("designSystem.name", "`designSystem.name` is required.");
            if (!ArtifactPath.IsSafe(designSystem.Path)) Add("designSystem.path", "`designSystem.path` must be a relative path inside the artifact.");
        }

        if (manifest.Review is { } review && !ArtifactPath.IsSafe(review.Path)) Add("review.path", "`review.path` must be a relative path inside the artifact.");
        ValidateCapabilities(manifest.Capabilities, Add);
        if (manifest.Plugin is { } plugin && (!ArtifactPath.IsSafe(plugin.Entry) || !ArtifactPath.IsUnder(plugin.Entry!, "plugin") || !HasExtension(plugin.Entry!, [".cs"])))
            Add("plugin.entry", "`plugin.entry` must be a .cs file under `plugin/`.");
        ValidateViewport(manifest.Viewport, Add);
        ValidateTweaks(manifest.Tweaks, Add);
        if (manifest.TypeData is { ValueKind: not JsonValueKind.Object }) Add("typeData", "`typeData` must be an object.");
        return problems;
    }

    internal static bool IsTypeId(string? value) => value is not null && TypeId().IsMatch(value);

    internal static bool IsColor(string? value) => value is not null && Color().IsMatch(value);

    private static void ValidateCard(ArtifactCard? card, Action<string, string> add)
    {
        if (card is null)
        {
            add("card", "`card` is required.");
            return;
        }

        if (string.IsNullOrWhiteSpace(card.Title) || card.Title.Length > ArtifactCard.MaximumTitleLength || card.Title.Any(char.IsControl))
            add("card.title", $"`card.title` must have 1 to {ArtifactCard.MaximumTitleLength} characters on one line.");
        if (card.Description is { Length: > ArtifactCard.MaximumDescriptionLength })
            add("card.description", $"`card.description` must have at most {ArtifactCard.MaximumDescriptionLength} characters.");
        if (card.Icon is { } icon && !IconName().IsMatch(icon) && !(ArtifactPath.IsSafe(icon) && ArtifactPath.IsUnder(icon, "card") && HasExtension(icon, [".svg"])))
            add("card.icon", "`card.icon` must be the name of an icon, such as `layout-dashboard`, or an .svg file under `card/`.");
        if (card.Color is { } color && !Color().IsMatch(color)) add("card.color", "`card.color` must be `#rgb` or `#rrggbb`.");
        if (card.Banner is { } banner && !(ArtifactPath.IsSafe(banner) && ArtifactPath.IsUnder(banner, "card") && HasExtension(banner, BannerExtensions)))
            add("card.banner", "`card.banner` must be a .webp, .png or .jpg file under `card/`.");
    }

    private static void ValidateCapabilities(ArtifactCapabilities? capabilities, Action<string, string> add)
    {
        if (capabilities is null) return;
        if (capabilities.Network is { } network && !network.All(IsHttpsOrigin))
            add("capabilities.network", "An entry of `capabilities.network` must be an origin as `https://host` or `https://host:port`, in lowercase, with nothing after it.");
        if (capabilities.Libraries is { } libraries && !libraries.All(static library => library is not null && Library().IsMatch(library)))
            add("capabilities.libraries", "An entry of `capabilities.libraries` must be a library and its major version, such as `echarts@6`.");
        if (capabilities.LibraryLock is { } locks && locks.Any(static entry => entry is null || string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Version) || entry.Sha256 is null || !Sha256().IsMatch(entry.Sha256)))
            add("capabilities.libraryLock", "An entry of `capabilities.libraryLock` must have a `name`, a `version` and a `sha256` of 64 lowercase hexadecimal digits.");
    }

    private static void ValidateViewport(ArtifactViewport? viewport, Action<string, string> add)
    {
        if (viewport is null) return;
        if (viewport.Mode is not (ArtifactViewport.Responsive or ArtifactViewport.Fixed))
        {
            add("viewport.mode", "`viewport.mode` must be `responsive` or `fixed`.");
            return;
        }

        static bool Size(int? value) => value is null or (> 0 and <= MaximumViewportSize);
        if (!Size(viewport.Width) || !Size(viewport.Height) || (viewport.Mode == ArtifactViewport.Fixed && (viewport.Width is null || viewport.Height is null)))
            add("viewport", $"`viewport.width` and `viewport.height` must be between 1 and {MaximumViewportSize}, and a fixed viewport has both.");
    }

    private static void ValidateTweaks(IReadOnlyList<ArtifactTweak>? tweaks, Action<string, string> add)
    {
        if (tweaks is null) return;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tweak in tweaks)
        {
            if (tweak?.Id is null || !TweakId().IsMatch(tweak.Id) || !ids.Add(tweak.Id) || string.IsNullOrWhiteSpace(tweak.Label) || string.IsNullOrWhiteSpace(tweak.Kind))
            {
                add("tweaks", "A tweak must have an `id` that no other tweak has (letters, digits, `-` and `_`), a `label` and a `kind`.");
                return;
            }
        }
    }

    private static bool HasExtension(string path, string[] extensions)
        => extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    // An origin and nothing else: no path, query, fragment or user, and written as a browser compares it.
    internal static bool IsHttpsOrigin(string? value)
    {
        if (value is null || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0) return false;
        var origin = uri.IsDefaultPort ? $"https://{uri.IdnHost}" : $"https://{uri.IdnHost}:{uri.Port}";
        return value.Equals(origin, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,63}(\.[a-z][a-z0-9-]{0,63})?$")]
    private static partial Regex TypeId();

    [GeneratedRegex(@"^[0-9]{1,4}\.[0-9]{1,4}$")]
    private static partial Regex BridgeVersion();

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex IconName();

    [GeneratedRegex(@"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex Color();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}@[0-9]{1,4}$")]
    private static partial Regex Library();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex TweakId();
}
