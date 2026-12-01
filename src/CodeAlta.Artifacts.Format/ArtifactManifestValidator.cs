using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

// What a manifest of the current version must hold. Every problem is reported, not the first only.
internal static partial class ArtifactManifestValidator
{
    private const int MaximumLabelLength = 64;
    private const int MaximumViewportSize = 16384;

    // The most entries a list of a manifest holds: a manifest is read whole by everything that shows an artifact.
    private const int MaximumLabels = 32;
    private const int MaximumUses = 32;
    private const int MaximumTweaks = 64;
    private const int MaximumOrigins = 16;
    private const int MaximumLibraries = 32;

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
        if (!ArtifactPath.IsSafe(manifest.Entry) || ArtifactPath.IsReserved(manifest.Entry!) || ArtifactPath.ForbiddenReason(manifest.Entry!) is not null || !HasExtension(manifest.Entry!, EntryExtensions))
            Add("entry", "`entry` must be the relative path of an .html or .md file of the artifact, outside the folders the core keeps (card, inputs, review, plugin, vendor).");

        ValidateCard(manifest.Card, Add);
        if (manifest.Labels is { } labels && (labels.Count > MaximumLabels || labels.Any(static label => string.IsNullOrWhiteSpace(label) || label.Length > MaximumLabelLength || label.Any(char.IsControl))))
            Add("labels", $"An artifact has at most {MaximumLabels} labels, each of 1 to {MaximumLabelLength} characters on one line.");
        ValidateUses(manifest.Uses, Add);

        if (manifest.Review is { } review && !IsOwnFolder(review.Path, "review")) Add("review.path", "`review.path` must be the name of one folder at the root of the artifact, which is not one the core keeps for something else.");
        ValidateCapabilities(manifest.Capabilities, Add);
        if (manifest.Plugin is { } plugin)
        {
            if (!ArtifactPath.IsSafe(plugin.Entry) || !ArtifactPath.IsUnder(plugin.Entry!, "plugin") || !HasExtension(plugin.Entry!, [".cs"]))
                Add("plugin.entry", "`plugin.entry` must be a .cs file under `plugin/`.");
            if (plugin.MinHostApiVersion is { } version && (!Version.TryParse(version, out _) || version.Length > 32))
                Add("plugin.minHostApiVersion", "`plugin.minHostApiVersion` must be a version, such as `1.2` or `1.2.3`.");
        }

        ValidateViewport(manifest.Viewport, Add);
        ValidateTweaks(manifest.Tweaks, Add);
        if (manifest.TypeData is { ValueKind: not JsonValueKind.Object }) Add("typeData", "`typeData` must be an object.");
        return problems;
    }

    internal static bool IsTypeId(string? value) => value is not null && TypeId().IsMatch(value);

    internal static bool IsColor(string? value) => value is not null && Color().IsMatch(value);

    internal static bool IsProtocolId(string? value) => value is not null && ProtocolId().IsMatch(value);

    internal static bool IsPayloadDigest(string? value) => value is not null && PayloadDigest().IsMatch(value);

    private static void ValidateUses(IReadOnlyList<ArtifactInputBinding>? uses, Action<string, string> add)
    {
        if (uses is null) return;
        if (uses.Count > MaximumUses)
        {
            add("uses", $"An artifact binds at most {MaximumUses} inputs.");
            return;
        }

        var slotKeys = new HashSet<string>(StringComparer.Ordinal);
        var paths = new List<string>(uses.Count);
        foreach (var binding in uses)
        {
            if (binding is null || !ArtifactName.IsValid(binding.Slot))
            {
                add("uses", "Each entry of `uses` must have a valid `slot` name (1 to 64 lowercase letters, digits and hyphens).");
                return;
            }

            if (binding.Key is not null && !ArtifactName.IsValid(binding.Key))
            {
                add("uses", $"The input `{binding.Slot}` has a `key` that is not 1 to 64 lowercase letters, digits and hyphens.");
                return;
            }

            var compositeKey = binding.Key is null ? binding.Slot! : $"{binding.Slot}/{binding.Key}";
            if (!slotKeys.Add(compositeKey))
            {
                add("uses", $"The input slot `{compositeKey}` is bound more than once.");
                return;
            }

            if (!IsProtocolId(binding.Protocol))
            {
                add("uses", $"The input `{binding.Slot}` must name a versioned `protocol`, such as `design.tokens/v1`.");
                return;
            }

            if (binding.Policy is not (null or ArtifactInputBinding.PinnedPolicy))
            {
                add("uses", $"The input `{binding.Slot}` has an unsupported `policy` (`pinned` is supported).");
                return;
            }

            if (binding.Source is null || binding.Source.Id is null || !Guid.TryParseExact(binding.Source.Id, "D", out _)
                || !binding.Source.Id.Equals(binding.Source.Id.ToLowerInvariant(), StringComparison.Ordinal))
            {
                add("uses", $"The input `{binding.Slot}` must have a `source.id` that is a lowercase UUID.");
                return;
            }

            if (binding.Source.Name is { Length: > ArtifactCard.MaximumTitleLength } || (binding.Source.Name is { } sourceName && sourceName.Any(char.IsControl)))
            {
                add("uses", $"The input `{binding.Slot}` has a `source.name` that is too long or not on one line.");
                return;
            }

            if (binding.Source.Project is { } project && (string.IsNullOrWhiteSpace(project) || project.Length > 128 || project.Any(char.IsControl) || project.Contains('/') || project.Contains('\\')))
            {
                add("uses", $"The input `{binding.Slot}` has a `source.project` that must be `.` or a symbolic project slug, never a path.");
                return;
            }

            if (binding.Source.Key is { } key && !ArtifactName.IsValid(key))
            {
                add("uses", $"The input `{binding.Slot}` has a `source.key` that is not a valid artifact key.");
                return;
            }

            if (binding.Lock is null || !IsPayloadDigest(binding.Lock.Digest))
            {
                add("uses", $"The input `{binding.Slot}` must have a `lock.digest` formatted as `sha256:<64 lowercase hex digits>`.");
                return;
            }

            if (!ArtifactPath.IsSafe(binding.Lock.Path) || !ArtifactPath.IsUnder(binding.Lock.Path!, ArtifactPath.InputsFolder)
                || ArtifactPath.ForbiddenReason(binding.Lock.Path!) is not null)
            {
                add("uses", $"The input `{binding.Slot}` must have a `lock.path` inside `{ArtifactPath.InputsFolder}/`.");
                return;
            }

            if (binding.Lock.Release is { } release && (release.Length > 64 || release.Any(char.IsControl)))
            {
                add("uses", $"The input `{binding.Slot}` has a `lock.release` that is too long or not on one line.");
                return;
            }

            var path = binding.Lock.Path!;
            foreach (var existing in paths)
            {
                if (path.Equals(existing, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(existing + "/", StringComparison.OrdinalIgnoreCase)
                    || existing.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))
                {
                    add("uses", $"The input `{binding.Slot}` mounts at `{path}`, which overlaps `{existing}`.");
                    return;
                }
            }

            paths.Add(path);
        }
    }

    private static void ValidateCard(ArtifactCard? card, Action<string, string> add)
    {
        if (card is null)
        {
            add("card", "`card` is required.");
            return;
        }

        if (string.IsNullOrWhiteSpace(card.Title) || card.Title.Length > ArtifactCard.MaximumTitleLength || card.Title.Any(char.IsControl))
            add("card.title", $"`card.title` must have 1 to {ArtifactCard.MaximumTitleLength} characters on one line.");
        if (card.Description is { } description && (description.Length > ArtifactCard.MaximumDescriptionLength || description.Any(static character => char.IsControl(character) && character is not ('\n' or '\r'))))
            add("card.description", $"`card.description` must have at most {ArtifactCard.MaximumDescriptionLength} characters, without control characters.");
        if (card.Icon is { } icon && !IconName().IsMatch(icon) && !(ArtifactPath.IsSafe(icon) && ArtifactPath.IsUnder(icon, "card") && HasExtension(icon, [".svg"])))
            add("card.icon", "`card.icon` must be the name of an icon, such as `layout-dashboard`, or an .svg file under `card/`.");
        if (card.Color is { } color && !Color().IsMatch(color)) add("card.color", "`card.color` must be `#rgb` or `#rrggbb`.");
        if (card.Banner is { } banner && !(ArtifactPath.IsSafe(banner) && ArtifactPath.IsUnder(banner, "card") && HasExtension(banner, BannerExtensions)))
            add("card.banner", "`card.banner` must be a .webp, .png or .jpg file under `card/`.");
    }

    private static void ValidateCapabilities(ArtifactCapabilities? capabilities, Action<string, string> add)
    {
        if (capabilities is null) return;
        if (capabilities.Network is { } network && (network.Count > MaximumOrigins || !network.All(IsHttpsOrigin)))
            add("capabilities.network", $"`capabilities.network` holds at most {MaximumOrigins} origins, each as `https://host` or `https://host:port`, in lowercase, with nothing after it.");
        if (capabilities.Libraries is { } libraries && (libraries.Count > MaximumLibraries || !libraries.All(static library => library is not null && Library().IsMatch(library))))
            add("capabilities.libraries", $"`capabilities.libraries` holds at most {MaximumLibraries} libraries, each with its major version, such as `echarts@6`.");
        if (capabilities.LibraryLock is { } locks && (locks.Count > MaximumLibraries || locks.Any(static entry => entry is null || string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Version) || entry.Sha256 is null || !Sha256().IsMatch(entry.Sha256))))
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
        if (tweaks.Count > MaximumTweaks)
        {
            add("tweaks", $"A page declares at most {MaximumTweaks} tweaks.");
            return;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tweak in tweaks)
        {
            if (tweak?.Id is null || !TweakId().IsMatch(tweak.Id) || !ids.Add(tweak.Id) || string.IsNullOrWhiteSpace(tweak.Label) || string.IsNullOrWhiteSpace(tweak.Kind))
            {
                add("tweaks", "A tweak must have an `id` that no other tweak has (letters, digits, `-` and `_`), a `label` and a `kind`.");
                return;
            }

            if (tweak.Min > tweak.Max || tweak.Step <= 0 || !Finite(tweak.Min) || !Finite(tweak.Max) || !Finite(tweak.Step))
            {
                add("tweaks", $"The tweak `{tweak.Id}` must have a `min` that is not above its `max`, and a `step` above 0.");
                return;
            }
        }
    }

    private static bool Finite(double? value) => value is null || double.IsFinite(value.Value);

    // A folder of the artifact a member of the manifest names: one name at its root, its usual one or one of the
    // type's own, never one the core keeps for something else and never one an artifact cannot carry.
    private static bool IsOwnFolder(string? path, string usual)
        => ArtifactPath.IsSafe(path) && !path!.Contains('/') && ArtifactPath.ForbiddenReason(path) is null
            && (path.Equals(usual, StringComparison.Ordinal) || !ArtifactPath.IsReserved(path + "/x"));

    private static bool HasExtension(string path, string[] extensions)
        => extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    // An origin and nothing else: no path, query, fragment or user, and written as a browser compares it.
    internal static bool IsHttpsOrigin(string? value)
    {
        if (value is null || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.Port is < 1 or > 65535) return false;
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

    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,31}(\.[a-z][a-z0-9-]{0,31}){0,3}/v[1-9][0-9]{0,3}$")]
    private static partial Regex ProtocolId();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}$")]
    private static partial Regex PayloadDigest();
}
