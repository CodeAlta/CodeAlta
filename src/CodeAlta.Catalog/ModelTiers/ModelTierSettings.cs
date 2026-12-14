using CodeAlta.Agent;

namespace CodeAlta.Catalog.ModelTiers;

/// <summary>The name of a tier of models.</summary>
public readonly record struct ModelTier
{
    private ModelTier(string name) => Name = name;

    /// <summary>The tier for complex work.</summary>
    public static ModelTier Complex { get; } = new("complex");

    /// <summary>The tier new sessions start with.</summary>
    public static ModelTier Standard { get; } = new("standard");

    /// <summary>The tier for quick work.</summary>
    public static ModelTier Quick { get; } = new("quick");

    /// <summary>Gets the tier's name in configuration and commands.</summary>
    public string Name { get; }

    /// <summary>Gets whether this is one of CodeAlta's three tiers.</summary>
    public bool IsBuiltIn => this == Complex || this == Standard || this == Quick;

    /// <summary>Parses a tier name, ignoring case and surrounding whitespace.</summary>
    /// <param name="value">The written name.</param>
    /// <param name="tier">The parsed tier.</param>
    /// <returns>Whether the name is valid.</returns>
    public static bool TryParse(string? value, out ModelTier tier)
    {
        tier = default;
        var text = value?.Trim();
        if (text is not { Length: > 0 and <= 32 }
            || !char.IsAsciiLetterOrDigit(text[0])
            || !text.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch == '-'))
            return false;

        var name = text.ToLowerInvariant();
        if (name is "adaptive" or "inherit") return false;
        tier = new ModelTier(name);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Name ?? string.Empty;
}

/// <summary>The metadata of a tier.</summary>
/// <param name="Tier">The tier's stable name.</param>
/// <param name="Label">The display name, if specified.</param>
/// <param name="Description">Guidance on when to use the tier, if specified.</param>
public sealed record ModelTierDefinition(ModelTier Tier, string? Label = null, string? Description = null);

/// <summary>A user-defined tier and its targets in order of preference.</summary>
/// <param name="Definition">The tier's name and metadata.</param>
/// <param name="Targets">The models the tier can use.</param>
public sealed record CustomModelTier(ModelTierDefinition Definition, IReadOnlyList<ModelTierTarget> Targets);

/// <summary>
/// One target of a tier: a model of a configured provider, with the reasoning efforts to use in order of preference.
/// Written <c>provider:model@reasoning1,reasoning2</c>; the reasoning part is optional.
/// </summary>
/// <param name="ProviderKey">The key of the configured provider, which names the account.</param>
/// <param name="ModelId">The model.</param>
/// <param name="Reasoning">The reasoning efforts in order of preference; empty for the provider's own choice.</param>
public sealed record ModelTierTarget(string ProviderKey, string ModelId, IReadOnlyList<AgentReasoningEffort> Reasoning)
{
    /// <summary>The longest text of a target.</summary>
    public const int MaximumLength = 256;

    /// <summary>Gets the preferred reasoning effort, or <see langword="null"/> for the provider's own choice.</summary>
    public AgentReasoningEffort? PreferredReasoning => Reasoning.Count == 0 ? null : Reasoning[0];

    /// <summary>Gets whether the target is the model of a provider, whatever its reasoning.</summary>
    /// <param name="providerKey">The provider key.</param>
    /// <param name="modelId">The model.</param>
    public bool IsModel(string? providerKey, string? modelId)
        => string.Equals(ProviderKey, providerKey?.Trim(), StringComparison.OrdinalIgnoreCase)
           && string.Equals(ModelId, modelId?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Formats the target as the configuration writes it.</summary>
    /// <returns><c>provider:model</c>, followed by <c>@</c> and the reasoning efforts when there are any.</returns>
    public string Format()
        => Reasoning.Count == 0
            ? $"{ProviderKey}:{ModelId}"
            : $"{ProviderKey}:{ModelId}@{string.Join(',', Reasoning.Select(static effort => CodeAltaConfigStore.FormatReasoningEffort(effort)))}";

    /// <summary>Parses a target written <c>provider:model@reasoning1,reasoning2</c>.</summary>
    /// <param name="value">The written target.</param>
    /// <param name="target">The target when it is valid.</param>
    /// <param name="error">What is wrong with it, otherwise <see langword="null"/>.</param>
    /// <returns>Whether the target is valid.</returns>
    public static bool TryParse(string? value, out ModelTierTarget target, out string? error)
    {
        target = null!;
        var text = value?.Trim() ?? string.Empty;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == text.Length - 1 || text.Length > MaximumLength || text.Any(char.IsWhiteSpace))
        {
            error = $"'{text}' must be written '<provider>:<model>' or '<provider>:<model>@<reasoning>,<reasoning>'.";
            return false;
        }

        var providerKey = text[..colon].Trim();
        if (!providerKey.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))
        {
            error = $"'{text}': '{providerKey}' is not the key of a provider.";
            return false;
        }
        var modelAndReasoning = text[(colon + 1)..];
        var at = modelAndReasoning.LastIndexOf('@');
        var modelId = (at < 0 ? modelAndReasoning : modelAndReasoning[..at]).Trim();
        if (providerKey.Length == 0 || modelId.Length == 0)
        {
            error = $"'{text}' must name a provider and a model.";
            return false;
        }

        var reasoning = new List<AgentReasoningEffort>();
        if (at >= 0)
        {
            foreach (var part in modelAndReasoning[(at + 1)..].Split(','))
            {
                if (CodeAltaConfigStore.ParseReasoningEffort(part) is not { } effort)
                {
                    error = $"'{text}': '{part.Trim()}' is not a reasoning effort. Use none, minimal, low, medium, high, xhigh, max or persistent.";
                    return false;
                }

                if (reasoning.Contains(effort))
                {
                    error = $"'{text}': the reasoning effort '{part.Trim()}' is listed twice.";
                    return false;
                }

                reasoning.Add(effort);
            }
        }

        target = new ModelTierTarget(providerKey.ToLowerInvariant(), modelId, reasoning);
        error = null;
        return true;
    }

    /// <inheritdoc />
    public bool Equals(ModelTierTarget? other)
        => other is not null
           && string.Equals(ProviderKey, other.ProviderKey, StringComparison.Ordinal)
           && string.Equals(ModelId, other.ModelId, StringComparison.Ordinal)
           && Reasoning.SequenceEqual(other.Reasoning);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(ProviderKey, ModelId, Reasoning.Count);

    /// <summary>Writes the target as it is read (see <see cref="Format"/>).</summary>
    /// <returns>The text of the target.</returns>
    public override string ToString() => Format();
}

/// <summary>The ordered tier definitions and targets.</summary>
public sealed class ModelTierSettings
{
    private static IReadOnlyList<ModelTierDefinition> BuiltInDefinitions { get; } = Array.AsReadOnly<ModelTierDefinition>(
        [new(ModelTier.Complex), new(ModelTier.Standard), new(ModelTier.Quick)]);

    /// <summary>Initializes the tiers.</summary>
    /// <param name="complex">The targets for complex work.</param>
    /// <param name="standard">The targets for standard work.</param>
    /// <param name="quick">The targets for quick work.</param>
    /// <exception cref="ArgumentNullException">A list is null.</exception>
    public ModelTierSettings(
        IReadOnlyList<ModelTierTarget> complex,
        IReadOnlyList<ModelTierTarget> standard,
        IReadOnlyList<ModelTierTarget> quick)
        : this(complex, standard, quick, [])
    {
    }

    /// <summary>Initializes the built-in and custom tiers.</summary>
    internal ModelTierSettings(
        IReadOnlyList<ModelTierTarget> complex,
        IReadOnlyList<ModelTierTarget> standard,
        IReadOnlyList<ModelTierTarget> quick,
        IReadOnlyList<CustomModelTier> customTiers)
    {
        ArgumentNullException.ThrowIfNull(complex);
        ArgumentNullException.ThrowIfNull(standard);
        ArgumentNullException.ThrowIfNull(quick);
        Complex = complex;
        Standard = standard;
        Quick = quick;
        CustomTiers = Array.AsReadOnly(customTiers.ToArray());
        Definitions = CustomTiers.Count == 0 ? BuiltInDefinitions
            : Array.AsReadOnly(BuiltInDefinitions.Concat(CustomTiers.Select(static tier => tier.Definition)).ToArray());
    }

    /// <summary>Gets tiers with no target: the user set none.</summary>
    public static ModelTierSettings Empty { get; } = new([], [], []);

    /// <summary>Gets the tier definitions in display order.</summary>
    public IReadOnlyList<ModelTierDefinition> Definitions { get; }

    /// <summary>Gets the custom tiers in display order.</summary>
    public IReadOnlyList<CustomModelTier> CustomTiers { get; }

    /// <summary>The most custom tiers in global settings or in one space.</summary>
    public const int MaximumCustomTiers = 8;

    /// <summary>The most model targets in one tier.</summary>
    public const int MaximumTargets = 16;

    /// <summary>The longest display label or description.</summary>
    public const int MaximumMetadataLength = 200;

    /// <summary>Gets whether this scope defines the tier.</summary>
    public bool Contains(ModelTier tier) => Definitions.Any(definition => definition.Tier == tier);

    /// <summary>Gets the targets for complex work.</summary>
    public IReadOnlyList<ModelTierTarget> Complex { get; }

    /// <summary>Gets the targets for standard work.</summary>
    public IReadOnlyList<ModelTierTarget> Standard { get; }

    /// <summary>Gets the targets for quick work.</summary>
    public IReadOnlyList<ModelTierTarget> Quick { get; }

    /// <summary>Gets whether there are no custom tiers and no built-in targets.</summary>
    public bool IsEmpty => CustomTiers.Count == 0 && Complex.Count == 0 && Standard.Count == 0 && Quick.Count == 0;

    /// <summary>Gets the targets of a tier, in order of preference.</summary>
    /// <param name="tier">The tier.</param>
    public IReadOnlyList<ModelTierTarget> Get(ModelTier tier)
        => tier.Name switch
        {
            "complex" => Complex,
            "standard" => Standard,
            "quick" => Quick,
            _ => CustomTiers.FirstOrDefault(custom => custom.Definition.Tier == tier)?.Targets ?? [],
        };

    /// <summary>
    /// Finds the tier a model belongs to, so that a session on a model chosen by hand falls back within it: the
    /// tier where it comes first, with ties going to standard, complex, quick, then the custom tiers in order.
    /// </summary>
    /// <param name="providerKey">The provider key.</param>
    /// <param name="modelId">The model.</param>
    /// <returns>The tier, or <see langword="null"/> when no tier lists the model.</returns>
    public ModelTier? FindTierOf(string? providerKey, string? modelId)
    {
        ModelTier? found = null;
        var best = int.MaxValue;
        foreach (var tier in FallbackOrder())
        {
            var targets = Get(tier);
            for (var index = 0; index < targets.Count && index < best; index++)
            {
                if (targets[index].IsModel(providerKey, modelId))
                {
                    found = tier;
                    best = index;
                    break;
                }
            }
        }

        return found;
    }

    private IEnumerable<ModelTier> FallbackOrder()
    {
        yield return ModelTier.Standard;
        yield return ModelTier.Complex;
        yield return ModelTier.Quick;
        foreach (var custom in CustomTiers) yield return custom.Definition.Tier;
    }

    /// <summary>
    /// Gets the tiers once a provider is gone: without its targets when it was removed, or with its targets under its
    /// new key when it was renamed (a target whose model a tier already lists under that key is left out).
    /// </summary>
    /// <param name="providerKey">The key of the provider, whatever its case.</param>
    /// <param name="renamedTo">The new key of the provider, or <see langword="null"/> when it was removed.</param>
    /// <returns>The tiers; this instance when no target names the provider.</returns>
    /// <exception cref="ArgumentException"><paramref name="providerKey"/> is empty.</exception>
    public ModelTierSettings ReplaceProvider(string providerKey, string? renamedTo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        var key = providerKey.Trim();
        var newKey = string.IsNullOrWhiteSpace(renamedTo) ? null : renamedTo.Trim().ToLowerInvariant();
        if (!Definitions.Any(definition => Get(definition.Tier).Any(Names))) return this;
        return new ModelTierSettings(Replace(Complex), Replace(Standard), Replace(Quick),
            [.. CustomTiers.Select(custom => custom with { Targets = Replace(custom.Targets) })]);

        bool Names(ModelTierTarget target) => string.Equals(target.ProviderKey, key, StringComparison.OrdinalIgnoreCase);

        IReadOnlyList<ModelTierTarget> Replace(IReadOnlyList<ModelTierTarget> targets)
        {
            var kept = new List<ModelTierTarget>(targets.Count);
            foreach (var target in targets)
            {
                var next = !Names(target) ? target : newKey is null ? null : target with { ProviderKey = newKey };
                if (next is not null && !kept.Any(other => other.IsModel(next.ProviderKey, next.ModelId))) kept.Add(next);
            }

            return kept;
        }
    }

    /// <summary>Gets the targets of the tiers as the configuration writes them, or null when there are none.</summary>
    /// <returns>The table, or <see langword="null"/> when no tier has a target.</returns>
    public CodeAltaModelTiersDocument? ToDocument()
        => Complex.Count == 0 && Standard.Count == 0 && Quick.Count == 0
            ? null
            : new CodeAltaModelTiersDocument
            {
                Complex = Complex.Count == 0 ? null : [.. Complex.Select(static target => target.Format())],
                Standard = Standard.Count == 0 ? null : [.. Standard.Select(static target => target.Format())],
                Quick = Quick.Count == 0 ? null : [.. Quick.Select(static target => target.Format())],
            };

    internal List<CodeAltaModelCustomTierDocument>? CustomTiersToDocument()
        => CustomTiers.Count == 0 ? null : [.. CustomTiers.Select(static custom => new CodeAltaModelCustomTierDocument
        {
            Name = custom.Definition.Tier.Name,
            Label = custom.Definition.Label,
            Description = custom.Definition.Description,
            Models = [.. custom.Targets.Select(static target => target.Format())],
        })];
}

/// <summary>When a session goes on with the next target of its tier after a failure, from <c>[models.fallback]</c>.</summary>
/// <param name="Enabled">Whether the fallback is on; it is off unless the user turns it on.</param>
/// <param name="OnQuota">Whether an exhausted quota or allowance leads to the next target.</param>
/// <param name="OnUnavailable">Whether a provider that stays unavailable after its retries leads to the next target.</param>
public sealed record ModelFallbackSettings(bool Enabled, bool OnQuota, bool OnUnavailable)
{
    /// <summary>The name of the quota trigger.</summary>
    public const string QuotaTrigger = "quota";

    /// <summary>The name of the unavailable trigger.</summary>
    public const string UnavailableTrigger = "unavailable";

    /// <summary>How many times in a row a session resumes by itself when nothing else is configured.</summary>
    public const int DefaultMaxResumes = 5;

    /// <summary>The most automatic resumes in a row the settings accept.</summary>
    public const int MaximumMaxResumes = 50;

    /// <summary>Gets the choices when nothing is configured: off, on both failures once turned on.</summary>
    public static ModelFallbackSettings Default { get; } = new(false, true, true);

    /// <summary>
    /// Gets whether a session that stopped on a limit, with no other model of its tier to take over, resumes by itself
    /// when the earliest limit of its tier resets. Off unless the user turns it on; it acts only with the fallback on.
    /// </summary>
    public bool Resume { get; init; }

    /// <summary>
    /// Gets how many times in a row a session resumes by itself; a prompt sent to the session starts the count again.
    /// Between 1 and <see cref="MaximumMaxResumes"/>.
    /// </summary>
    public int MaxResumes { get; init; } = DefaultMaxResumes;

    /// <summary>Gets the table as the configuration writes it, or null for the defaults.</summary>
    /// <returns>The table, or <see langword="null"/> when every choice is the default.</returns>
    public CodeAltaModelFallbackDocument? ToDocument()
        => this == Default
            ? null
            : new CodeAltaModelFallbackDocument
            {
                Enabled = Enabled ? true : null,
                On = OnQuota && OnUnavailable ? null : [.. Triggers()],
                Resume = Resume ? true : null,
                MaxResumes = MaxResumes == DefaultMaxResumes ? null : MaxResumes,
            };

    /// <summary>Gets the number of automatic resumes a setting asks for, brought within the accepted bounds.</summary>
    /// <param name="value">The written value, or <see langword="null"/> for the default.</param>
    /// <returns>A number between 1 and <see cref="MaximumMaxResumes"/>.</returns>
    public static int ClampMaxResumes(int? value)
        => value is { } count ? Math.Clamp(count, 1, MaximumMaxResumes) : DefaultMaxResumes;

    // The failures it falls back on, as the configuration names them.
    internal IEnumerable<string> Triggers()
    {
        if (OnQuota) yield return QuotaTrigger;
        if (OnUnavailable) yield return UnavailableTrigger;
    }
}

/// <summary>The model tiers, the provider fallback and Adaptive, from the global <c>[models]</c> table.</summary>
/// <param name="Tiers">The ordered targets of each tier.</param>
/// <param name="Fallback">When a session goes on with the next target of its tier.</param>
public sealed record ModelSettings(ModelTierSettings Tiers, ModelFallbackSettings Fallback)
{
    /// <summary>Gets the choices when nothing is configured: no tier, fallback off, Adaptive not set up.</summary>
    public static ModelSettings Default { get; } = new(ModelTierSettings.Empty, ModelFallbackSettings.Default);

    /// <summary>Gets how CodeAlta chooses the model of each turn of a session on Adaptive, or <see langword="null"/> when it is not set up.</summary>
    public AdaptiveModelSettings? Adaptive { get; init; }

    /// <summary>Reads the <c>[models]</c> table.</summary>
    /// <param name="document">The table, or <see langword="null"/> when the file has none.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidDataException">A target or a fallback trigger is not valid; the message says which.</exception>
    public static ModelSettings Read(CodeAltaModelSettingsDocument? document)
    {
        if (document is null) return Default;
        var errors = Validate(document);
        if (errors.Count > 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
        return new ModelSettings(
            new ModelTierSettings(
                ParseTier(document.Tiers?.Complex),
                ParseTier(document.Tiers?.Standard),
                ParseTier(document.Tiers?.Quick),
                ReadCustomTiers(document.CustomTiers)),
            ReadFallback(document.Fallback))
        {
            Adaptive = AdaptiveModelSettings.Read(document.Adaptive),
        };
    }

    /// <summary>Lists what is wrong with a <c>[models]</c> table, each message naming the setting.</summary>
    /// <param name="document">The table, or <see langword="null"/>.</param>
    /// <returns>The messages; empty when the table is valid.</returns>
    public static IReadOnlyList<string> Validate(CodeAltaModelSettingsDocument? document)
    {
        var errors = new List<string>();
        if (document is null) return errors;
        ValidateTier(errors, "models.tiers.complex", document.Tiers?.Complex);
        ValidateTier(errors, "models.tiers.standard", document.Tiers?.Standard);
        ValidateTier(errors, "models.tiers.quick", document.Tiers?.Quick);
        ValidateCustomTiers(errors, "models.custom_tiers", document.CustomTiers);
        foreach (var trigger in document.Fallback?.On ?? [])
        {
            if (trigger?.Trim().ToLowerInvariant() is not (ModelFallbackSettings.QuotaTrigger or ModelFallbackSettings.UnavailableTrigger))
            {
                errors.Add($"models.fallback.on: '{trigger}' is not a failure to fall back on. Use quota or unavailable.");
            }
        }

        if (document.Fallback?.MaxResumes is { } resumes and (< 1 or > ModelFallbackSettings.MaximumMaxResumes))
        {
            errors.Add($"models.fallback.max_resumes: {resumes} is not a number of resumes. Use a number from 1 to {ModelFallbackSettings.MaximumMaxResumes}.");
        }

        AdaptiveModelSettings.Validate(errors, document.Adaptive);
        return errors;
    }

    /// <summary>Gets the table as the configuration writes it, or null when every choice is the default.</summary>
    /// <returns>The table, or <see langword="null"/>.</returns>
    public CodeAltaModelSettingsDocument? ToDocument()
    {
        var tiers = Tiers.ToDocument();
        var customTiers = Tiers.CustomTiersToDocument();
        var fallback = Fallback.ToDocument();
        var adaptive = Adaptive?.ToDocument();
        return tiers is null && customTiers is null && fallback is null && adaptive is null
            ? null
            : new CodeAltaModelSettingsDocument { Tiers = tiers, CustomTiers = customTiers, Fallback = fallback, Adaptive = adaptive };
    }

    internal static void ValidateCustomTiers(List<string> errors, string setting, List<CodeAltaModelCustomTierDocument>? customTiers)
    {
        if (customTiers is null) return;
        if (customTiers.Count > ModelTierSettings.MaximumCustomTiers)
            errors.Add($"{setting}: at most {ModelTierSettings.MaximumCustomTiers} custom tiers.");

        var seen = new HashSet<ModelTier>();
        for (var index = 0; index < customTiers.Count; index++)
        {
            var custom = customTiers[index];
            var entry = $"{setting}[{index + 1}]";
            if (!ModelTier.TryParse(custom?.Name, out var tier))
            {
                errors.Add($"{entry}.name: '{custom?.Name}' must start with an ASCII letter or digit and use ASCII letters, digits or '-' (1 to 32 characters). 'adaptive' and 'inherit' are reserved.");
            }
            else if (tier.IsBuiltIn)
            {
                errors.Add($"{entry}.name: '{tier.Name}' is a tier of CodeAlta. Choose another name.");
            }
            else if (!seen.Add(tier))
            {
                errors.Add($"{entry}.name: '{tier.Name}' is defined twice.");
            }

            ValidateMetadata(errors, $"{entry}.label", custom?.Label);
            ValidateMetadata(errors, $"{entry}.description", custom?.Description);
            ValidateTier(errors, $"{entry}.models", custom?.Models);
        }
    }

    private static bool IsValidMetadata(string? value)
        => value is null || (value.Length <= ModelTierSettings.MaximumMetadataLength
            && !value.Any(static ch => char.IsControl(ch) || ch is '\u2028' or '\u2029'));

    private static void ValidateMetadata(List<string> errors, string setting, string? value)
    {
        if (!IsValidMetadata(value))
            errors.Add($"{setting}: at most {ModelTierSettings.MaximumMetadataLength} characters, on one line.");
    }

    internal static IReadOnlyList<CustomModelTier> ReadCustomTiers(List<CodeAltaModelCustomTierDocument>? customTiers)
        => customTiers is null ? [] : [.. customTiers.Select(static custom =>
        {
            ModelTier.TryParse(custom.Name, out var tier);
            return new CustomModelTier(new ModelTierDefinition(tier, OptionalText(custom.Label), OptionalText(custom.Description)), ParseTier(custom.Models));
        })];

    internal static IReadOnlyList<CustomModelTier> ReadValidCustomTiers(List<CodeAltaModelCustomTierDocument>? customTiers)
    {
        if (customTiers is null) return [];
        var kept = new List<CustomModelTier>();
        var seen = new HashSet<ModelTier>();
        foreach (var custom in customTiers)
        {
            if (kept.Count >= ModelTierSettings.MaximumCustomTiers) break;
            if (custom is null || !ModelTier.TryParse(custom.Name, out var tier) || tier.IsBuiltIn || !seen.Add(tier)) continue;
            var targets = new List<ModelTierTarget>();
            foreach (var raw in custom.Models ?? [])
            {
                if (targets.Count >= ModelTierSettings.MaximumTargets) break;
                if (ModelTierTarget.TryParse(raw, out var target, out _) && !targets.Any(other => other.IsModel(target.ProviderKey, target.ModelId)))
                    targets.Add(target);
            }

            kept.Add(new CustomModelTier(
                new ModelTierDefinition(tier, IsValidMetadata(custom.Label) ? OptionalText(custom.Label) : null, IsValidMetadata(custom.Description) ? OptionalText(custom.Description) : null),
                targets));
        }

        return kept;
    }

    private static string? OptionalText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void ValidateTier(List<string> errors, string tierSetting, List<string>? targets)
    {
        if (targets is null) return;
        if (targets.Count > ModelTierSettings.MaximumTargets)
            errors.Add($"{tierSetting}: at most {ModelTierSettings.MaximumTargets} models.");
        var seen = new List<ModelTierTarget>();
        for (var index = 0; index < targets.Count; index++)
        {
            var setting = $"{tierSetting}[{index + 1}]";
            if (!ModelTierTarget.TryParse(targets[index], out var target, out var error))
            {
                errors.Add($"{setting}: {error}");
            }
            else if (seen.Any(other => other.IsModel(target.ProviderKey, target.ModelId)))
            {
                errors.Add($"{setting}: '{target.ProviderKey}:{target.ModelId}' is listed twice; give one entry its reasoning efforts in order.");
            }
            else
            {
                seen.Add(target);
            }
        }
    }

    private static IReadOnlyList<ModelTierTarget> ParseTier(List<string>? targets)
        => targets is null
            ? []
            : [.. targets.Select(static value => ModelTierTarget.TryParse(value, out var target, out _) ? target : null).OfType<ModelTierTarget>()];

    private static ModelFallbackSettings ReadFallback(CodeAltaModelFallbackDocument? document)
    {
        if (document is null) return ModelFallbackSettings.Default;
        var on = document.On?.Select(static trigger => trigger.Trim().ToLowerInvariant()).ToArray();
        return new ModelFallbackSettings(
            document.Enabled ?? false,
            on is null || on.Contains(ModelFallbackSettings.QuotaTrigger),
            on is null || on.Contains(ModelFallbackSettings.UnavailableTrigger))
        {
            Resume = document.Resume ?? false,
            MaxResumes = ModelFallbackSettings.ClampMaxResumes(document.MaxResumes),
        };
    }
}
