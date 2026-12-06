namespace CodeAlta.Catalog.Search;

/// <summary>The choices for search, from the global <c>[search]</c> table.</summary>
/// <param name="Enabled">Whether the index exists: keyword search, the conversations of the search window, <c>alta search</c> and tool search.</param>
/// <param name="Sessions">Whether the prompts and final answers of sessions are indexed.</param>
/// <param name="Semantic">Whether search by meaning is on: the embedding model computes vectors and queries use them.</param>
/// <param name="Model">The id of the embedding preset.</param>
/// <param name="PromptCatalog">How skills are listed in the prompt: <see cref="PromptCatalogAuto"/>, <see cref="PromptCatalogFull"/> or <see cref="PromptCatalogCompact"/>.</param>
public sealed record SearchSettings(bool Enabled, bool Sessions, bool Semantic, string Model, string PromptCatalog)
{
    /// <summary>Gets the ids of the projects kept out of search: nothing of them is indexed or found.</summary>
    public IReadOnlyList<string> ExcludedProjects { get; init; } = [];

    /// <summary>Gets the ids of the spaces kept out of search: nothing of their sessions is indexed or found.</summary>
    public IReadOnlyList<string> ExcludedSpaces { get; init; } = [];

    /// <summary>
    /// Gets what was answered to the offer of search by meaning: null when it was never answered,
    /// <see cref="MeaningOfferNever"/>, <see cref="MeaningOfferTurnedOff"/>, or <c>later:&lt;yyyy-MM-dd&gt;</c> for the day it was put off.
    /// </summary>
    public string? MeaningOffer { get; init; }

    /// <summary>
    /// Gets how many batches search by meaning embeds at once, each in a worker process of its own (the model loaded
    /// once per worker, about 1 GB for EmbeddingGemma 2). Kept as written; <see cref="EffectiveParallelism"/> is what runs.
    /// </summary>
    public int Parallelism { get; init; } = DefaultParallelism;

    /// <summary>The batches embedded at once when none is chosen.</summary>
    public const int DefaultParallelism = 2;

    /// <summary>The most that may be written; a computer runs at most <see cref="MaximumParallelism"/>.</summary>
    public const int ParallelismLimit = 64;

    /// <summary>Gets the most batches embedded at once on a computer: half of its cores, and at least one.</summary>
    /// <param name="processorCount">The cores, as <see cref="Environment.ProcessorCount"/> gives them.</param>
    /// <returns>The most.</returns>
    public static int MaximumParallelism(int processorCount) => Math.Max(1, processorCount / 2);

    /// <summary>Gets the batches embedded at once on a computer: the setting, within one and <see cref="MaximumParallelism"/>.</summary>
    /// <param name="processorCount">The cores.</param>
    /// <returns>The batches at once.</returns>
    public int EffectiveParallelism(int processorCount) => Math.Clamp(Parallelism, 1, MaximumParallelism(processorCount));

    /// <summary>The offer was refused with "Don't ask again".</summary>
    public const string MeaningOfferNever = "never";

    /// <summary>The user turned search by meaning off: it is not offered again.</summary>
    public const string MeaningOfferTurnedOff = "turned_off";

    /// <summary>Share of the context window used by the Auto skill catalog, in percent.</summary>
    public double PromptCatalogBudgetPercent { get; init; } = 2.0;

    /// <summary>Smallest catalog budget, also used without model metadata.</summary>
    public int PromptCatalogMinChars { get; init; } = 8_000;

    /// <summary>Largest catalog budget, including instructions, markup and escaping.</summary>
    public int PromptCatalogMaxChars { get; init; } = 24_000;

    /// <summary>Computes the character budget at four characters per token.</summary>
    public int PromptCatalogBudget(long? contextWindowTokens)
        => (int)Math.Clamp((contextWindowTokens ?? 0) * 4.0 * (PromptCatalogBudgetPercent / 100), PromptCatalogMinChars, PromptCatalogMaxChars);

    private const int MinimumCatalogChars = 1024;

    internal string? GetBudgetError() => GetBudgetError(PromptCatalogBudgetPercent, PromptCatalogMinChars, PromptCatalogMaxChars);

    private static string? GetBudgetError(double percent, int min, int max)
        => percent is not (> 0 and <= 100) ? "The search prompt_catalog_budget_percent must be greater than 0 and at most 100."
            : min < MinimumCatalogChars ? "The search prompt_catalog_min_chars must be at least 1024 to fit catalog instructions."
            : max < min ? "The search prompt_catalog_max_chars must be at least prompt_catalog_min_chars."
            : null;

    /// <summary>Full descriptions while the catalog fits in its context budget.</summary>
    public const string PromptCatalogAuto = "auto";

    /// <summary>Always the whole list, as before search existed.</summary>
    public const string PromptCatalogFull = "full";

    /// <summary>Always the short form.</summary>
    public const string PromptCatalogCompact = "compact";

    /// <summary>The id of the embedding preset used when none is chosen.</summary>
    public const string DefaultModel = "embeddinggemma-2";

    private const int MaximumModelLength = 128;

    /// <summary>Gets the choices when configuration is absent: the index on, sessions indexed, search by meaning off.</summary>
    public static SearchSettings Default { get; } = new(true, true, false, DefaultModel, PromptCatalogAuto);

    // The TOML document retains the raw values: a bad type must not prevent reading unrelated settings.
    // TOML integers deserialize as Int64; a document built for saving contains the CLR setting types.
    internal static double? BudgetPercent(object? value) => value switch { double d => d, long l => l, int i => i, _ => null };
    internal static int? BudgetChars(object? value) => value switch { int i => i, long l when l is >= int.MinValue and <= int.MaxValue => (int)l, _ => null };

    /// <summary>Reads the global search table, ignoring invalid optional skill budget overrides.</summary>
    /// <param name="document">The table, or null when absent.</param>
    /// <returns>The choices.</returns>
    /// <exception cref="InvalidDataException">The model is not a preset id, the prompt catalog mode is unknown, or the parallelism is out of range.</exception>
    public static SearchSettings Read(CodeAltaSearchSettingsDocument? document) => Read(document, validateBudget: false);

    internal static SearchSettings Read(CodeAltaSearchSettingsDocument? document, bool validateBudget)
    {
        var model = document?.Model ?? DefaultModel;
        var catalog = document?.PromptCatalog ?? PromptCatalogAuto;
        var parallelism = document?.Parallelism ?? DefaultParallelism;
        if ((GetModelError(model) ?? GetPromptCatalogError(catalog) ?? GetParallelismError(parallelism)) is { } error) throw new InvalidDataException(error);
        // Invalid types become invalid numeric sentinels, so explicit validation diagnoses the same key as a bad range.
        var percent = document?.PromptCatalogBudgetPercent is { } p ? BudgetPercent(p) ?? double.NaN : Default.PromptCatalogBudgetPercent;
        var min = document?.PromptCatalogMinChars is { } lo ? BudgetChars(lo) ?? 0 : Default.PromptCatalogMinChars;
        var max = document?.PromptCatalogMaxChars is { } hi ? BudgetChars(hi) ?? 0 : Default.PromptCatalogMaxChars;
        if (validateBudget && GetBudgetError(percent, min, max) is { } budgetError) throw new InvalidDataException(budgetError);
        if (percent is not (> 0 and <= 100)) percent = Default.PromptCatalogBudgetPercent;
        if (min < MinimumCatalogChars) min = Default.PromptCatalogMinChars;
        if (max < min)
        {
            // Prefer a valid floor over a contradictory cap. If even the default cap is too small,
            // the floor cannot stand on its own either.
            if (min > Default.PromptCatalogMaxChars) min = Default.PromptCatalogMinChars;
            if (max < min) max = Default.PromptCatalogMaxChars;
        }
        return new SearchSettings(document?.Enabled ?? true, document?.Sessions ?? true, document?.Semantic ?? false, model, catalog)
        {
            ExcludedProjects = Normalize(document?.ExcludedProjects),
            ExcludedSpaces = Normalize(document?.ExcludedSpaces),
            MeaningOffer = string.IsNullOrWhiteSpace(document?.MeaningOffer) ? null : document.MeaningOffer.Trim(),
            Parallelism = parallelism,
            PromptCatalogBudgetPercent = percent,
            PromptCatalogMinChars = min,
            PromptCatalogMaxChars = max,
        };
    }

    /// <summary>Gets whether search by meaning may be offered now: it is off, and the offer was not refused nor put off in the last 30 days.</summary>
    /// <param name="today">The day.</param>
    /// <returns>True when it may.</returns>
    public bool MayOfferMeaning(DateOnly today)
    {
        if (Semantic || !Enabled) return false;
        if (MeaningOffer is null) return true;
        if (!MeaningOffer.StartsWith("later:", StringComparison.Ordinal)) return false;
        return !DateOnly.TryParseExact(MeaningOffer["later:".Length..], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var day) || today.DayNumber - day.DayNumber >= 30;
    }

    /// <summary>Gets whether a project or a space is kept out of search.</summary>
    /// <param name="projectId">The project, or null.</param>
    /// <param name="spaceId">The space, or null.</param>
    /// <returns>True when either is excluded.</returns>
    public bool IsExcluded(string? projectId, string? spaceId)
        => (projectId is not null && ExcludedProjects.Contains(projectId, StringComparer.OrdinalIgnoreCase))
            || (spaceId is not null && ExcludedSpaces.Contains(spaceId, StringComparer.OrdinalIgnoreCase));

    /// <summary>Gets the ids of a list once each, without the empty ones.</summary>
    /// <param name="ids">The ids, or null.</param>
    /// <returns>The ids.</returns>
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? ids)
        => ids is null ? [] : [.. ids.Where(static id => !string.IsNullOrWhiteSpace(id)).Select(static id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Gets a configuration error, or null when the parallelism is between 1 and <see cref="ParallelismLimit"/>.</summary>
    /// <param name="parallelism">The batches at once.</param>
    /// <returns>The error, or null.</returns>
    public static string? GetParallelismError(int parallelism)
        => parallelism is >= 1 and <= ParallelismLimit ? null : $"The search parallelism must be between 1 and {ParallelismLimit}.";

    /// <summary>Gets a configuration error, or null when the mode is one of the three.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The error, or null.</returns>
    public static string? GetPromptCatalogError(string? mode)
        => mode is PromptCatalogAuto or PromptCatalogFull or PromptCatalogCompact ? null : "The search prompt_catalog must be auto, full or compact.";

    /// <summary>Gets a configuration error, or null when the model is a preset id: lowercase letters, digits, <c>-</c> and <c>.</c>.</summary>
    /// <param name="model">The model id.</param>
    /// <returns>The error, or null.</returns>
    public static string? GetModelError(string? model)
    {
        const string error = "The search model must be the id of an embedding preset.";
        if (string.IsNullOrEmpty(model) || model.Length > MaximumModelLength || model[0] is '-' or '.') return error;
        foreach (var character in model)
        {
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.')) return error;
        }

        return null;
    }
}
