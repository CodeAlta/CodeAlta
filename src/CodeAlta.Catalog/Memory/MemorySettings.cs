using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace CodeAlta.Catalog.Memory;

/// <summary>Per-session or default memory access mode.</summary>
public enum MemoryMode
{
    /// <summary>Session may read memories and save new memories (subject to authority and pending rules).</summary>
    ReadWrite = 0,

    /// <summary>Session may list, read, and search memories, but may not save or delete.</summary>
    ReadOnly = 1,

    /// <summary>Session neither reads nor writes memories.</summary>
    Off = 2,
}

/// <summary>Helper conversions for <see cref="MemoryMode"/>.</summary>
public static class MemoryModes
{
    /// <summary>Formats a mode to its configuration/wire string.</summary>
    public static string Format(MemoryMode mode) => mode switch
    {
        MemoryMode.ReadWrite => "read_write",
        MemoryMode.ReadOnly => "read_only",
        MemoryMode.Off => "off",
        _ => "read_write",
    };

    /// <summary>Parses a configuration/wire string; returns <see langword="null"/> when blank or unknown.</summary>
    public static MemoryMode? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim().ToLowerInvariant() switch
        {
            "read_write" or "readwrite" or "read-write" => MemoryMode.ReadWrite,
            "read_only" or "readonly" or "read-only" => MemoryMode.ReadOnly,
            "off" or "disabled" => MemoryMode.Off,
            _ => null,
        };
    }

    /// <summary>Narrows a mode to at most <paramref name="ceiling"/> (e.g. child sessions capped at ReadOnly).</summary>
    public static MemoryMode Cap(MemoryMode mode, MemoryMode ceiling)
        => (MemoryMode)Math.Max((int)mode, (int)ceiling);
}

/// <summary>Represents the <c>[memory]</c> section of <c>config.toml</c>.</summary>
public sealed class CodeAltaMemorySettingsDocument
{
    /// <summary>Gets or sets whether CodeAlta Memory is enabled; true when absent. Project config may only set false.</summary>
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    /// <summary>Gets or sets the default session mode: <c>read_write</c> (when absent), <c>read_only</c>, or <c>off</c>.</summary>
    [JsonPropertyName("default_session_mode")]
    public string? DefaultSessionMode { get; set; }

    /// <summary>Gets or sets the maximum number of lines in the bounded prompt snapshot; 60 when absent.</summary>
    [JsonPropertyName("index_max_lines")]
    public int? IndexMaxLines { get; set; }

    /// <summary>Gets or sets the maximum UTF-8 bytes in the bounded prompt snapshot; 6144 when absent.</summary>
    [JsonPropertyName("index_max_bytes")]
    public int? IndexMaxBytes { get; set; }

    /// <summary>Gets or sets whether opt-in turn-level hybrid auto-recall is enabled; false when absent.</summary>
    [JsonPropertyName("auto_recall")]
    public bool? AutoRecall { get; set; }

    /// <summary>Gets or sets the maximum memories injected per turn by auto-recall; 3 when absent.</summary>
    [JsonPropertyName("auto_recall_max_items")]
    public int? AutoRecallMaxItems { get; set; }

    /// <summary>Gets or sets whether opt-in idle background extraction on the quick tier is enabled; false when absent.</summary>
    [JsonPropertyName("auto_extract")]
    public bool? AutoExtract { get; set; }

    /// <summary>Gets or sets the minimum idle minutes before background extraction runs; 10 when absent.</summary>
    [JsonPropertyName("extract_idle_minutes")]
    public int? ExtractIdleMinutes { get; set; }

    /// <summary>Gets or sets the minimum new user turns since watermark before extraction runs; 2 when absent.</summary>
    [JsonPropertyName("extract_min_turns")]
    public int? ExtractMinTurns { get; set; }

    /// <summary>Gets or sets whether opt-in periodic hygiene proposals are enabled; false when absent.</summary>
    [JsonPropertyName("auto_consolidate")]
    public bool? AutoConsolidate { get; set; }

    /// <summary>Gets or sets minimum hours between periodic hygiene runs; 24 when absent.</summary>
    [JsonPropertyName("consolidate_min_hours")]
    public int? ConsolidateMinHours { get; set; }

    /// <summary>Gets or sets minimum active sessions between periodic hygiene runs; 5 when absent.</summary>
    [JsonPropertyName("consolidate_min_sessions")]
    public int? ConsolidateMinSessions { get; set; }

    /// <summary>Gets or sets whether sessions with untrusted external context route saves to pending and skip auto-extraction; true when absent.</summary>
    [JsonPropertyName("ignore_external_context")]
    public bool? IgnoreExternalContext { get; set; }

    /// <summary>Gets or sets MCP server ids trusted not to taint sessions.</summary>
    [JsonPropertyName("trusted_mcp_servers")]
    public List<string>? TrustedMcpServers { get; set; }

    /// <summary>Gets or sets whether background extraction/hygiene may cross from a local provider to a cloud provider; false when absent.</summary>
    [JsonPropertyName("allow_cross_provider_background")]
    public bool? AllowCrossProviderBackground { get; set; }

    /// <summary>Gets or sets the daily cap of background extraction/hygiene model requests; 20 when absent.</summary>
    [JsonPropertyName("max_background_runs_per_day")]
    public int? MaxBackgroundRunsPerDay { get; set; }
}

/// <summary>Resolved CodeAlta Memory settings.</summary>
public sealed record MemorySettings(
    bool Enabled,
    MemoryMode DefaultSessionMode,
    int IndexMaxLines,
    int IndexMaxBytes,
    bool AutoRecall,
    int AutoRecallMaxItems,
    bool AutoExtract,
    int ExtractIdleMinutes,
    int ExtractMinTurns,
    bool AutoConsolidate,
    int ConsolidateMinHours,
    int ConsolidateMinSessions,
    bool IgnoreExternalContext,
    IReadOnlySet<string> TrustedMcpServers,
    bool AllowCrossProviderBackground,
    int MaxBackgroundRunsPerDay)
{
    /// <summary>Default maximum index lines (~1,500 tokens max combined with byte cap).</summary>
    public const int DefaultIndexMaxLines = 60;

    /// <summary>Default maximum index UTF-8 bytes (6 KiB).</summary>
    public const int DefaultIndexMaxBytes = 6144;

    /// <summary>Gets the default memory settings (explicit memory enabled, background spending off by default).</summary>
    public static MemorySettings Default { get; } = new(
        Enabled: true,
        DefaultSessionMode: MemoryMode.ReadWrite,
        IndexMaxLines: DefaultIndexMaxLines,
        IndexMaxBytes: DefaultIndexMaxBytes,
        AutoRecall: false,
        AutoRecallMaxItems: 3,
        AutoExtract: false,
        ExtractIdleMinutes: 10,
        ExtractMinTurns: 2,
        AutoConsolidate: false,
        ConsolidateMinHours: 24,
        ConsolidateMinSessions: 5,
        IgnoreExternalContext: true,
        TrustedMcpServers: FrozenSet<string>.Empty,
        AllowCrossProviderBackground: false,
        MaxBackgroundRunsPerDay: 20);

    /// <summary>Reads normalized settings from a configuration document.</summary>
    public static MemorySettings FromDocument(CodeAltaMemorySettingsDocument? document)
    {
        if (document is null) return Default;
        var trusted = document.TrustedMcpServers is { Count: > 0 }
            ? document.TrustedMcpServers.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).ToFrozenSet(StringComparer.OrdinalIgnoreCase)
            : FrozenSet<string>.Empty;
        return new MemorySettings(
            Enabled: document.Enabled != false,
            DefaultSessionMode: MemoryModes.Parse(document.DefaultSessionMode) ?? MemoryMode.ReadWrite,
            IndexMaxLines: Math.Clamp(document.IndexMaxLines ?? DefaultIndexMaxLines, 10, 400),
            IndexMaxBytes: Math.Clamp(document.IndexMaxBytes ?? DefaultIndexMaxBytes, 1024, 32768),
            AutoRecall: document.AutoRecall == true,
            AutoRecallMaxItems: Math.Clamp(document.AutoRecallMaxItems ?? 3, 1, 10),
            AutoExtract: document.AutoExtract == true,
            ExtractIdleMinutes: Math.Clamp(document.ExtractIdleMinutes ?? 10, 1, 1440),
            ExtractMinTurns: Math.Clamp(document.ExtractMinTurns ?? 2, 1, 50),
            AutoConsolidate: document.AutoConsolidate == true,
            ConsolidateMinHours: Math.Clamp(document.ConsolidateMinHours ?? 24, 1, 720),
            ConsolidateMinSessions: Math.Clamp(document.ConsolidateMinSessions ?? 5, 1, 100),
            IgnoreExternalContext: document.IgnoreExternalContext != false,
            TrustedMcpServers: trusted,
            AllowCrossProviderBackground: document.AllowCrossProviderBackground == true,
            MaxBackgroundRunsPerDay: Math.Clamp(document.MaxBackgroundRunsPerDay ?? 20, 0, 200));
    }

    /// <summary>Converts settings back to a sparse configuration document omitting defaults.</summary>
    public CodeAltaMemorySettingsDocument? ToDocument()
    {
        var doc = new CodeAltaMemorySettingsDocument
        {
            Enabled = Enabled ? null : false,
            DefaultSessionMode = DefaultSessionMode == MemoryMode.ReadWrite ? null : MemoryModes.Format(DefaultSessionMode),
            IndexMaxLines = IndexMaxLines == DefaultIndexMaxLines ? null : IndexMaxLines,
            IndexMaxBytes = IndexMaxBytes == DefaultIndexMaxBytes ? null : IndexMaxBytes,
            AutoRecall = AutoRecall ? true : null,
            AutoRecallMaxItems = AutoRecallMaxItems == 3 ? null : AutoRecallMaxItems,
            AutoExtract = AutoExtract ? true : null,
            ExtractIdleMinutes = ExtractIdleMinutes == 10 ? null : ExtractIdleMinutes,
            ExtractMinTurns = ExtractMinTurns == 2 ? null : ExtractMinTurns,
            AutoConsolidate = AutoConsolidate ? true : null,
            ConsolidateMinHours = ConsolidateMinHours == 24 ? null : ConsolidateMinHours,
            ConsolidateMinSessions = ConsolidateMinSessions == 5 ? null : ConsolidateMinSessions,
            IgnoreExternalContext = IgnoreExternalContext ? null : false,
            TrustedMcpServers = TrustedMcpServers.Count == 0 ? null : [.. TrustedMcpServers.Order(StringComparer.OrdinalIgnoreCase)],
            AllowCrossProviderBackground = AllowCrossProviderBackground ? true : null,
            MaxBackgroundRunsPerDay = MaxBackgroundRunsPerDay == 20 ? null : MaxBackgroundRunsPerDay,
        };
        return doc.Enabled is null && doc.DefaultSessionMode is null && doc.IndexMaxLines is null && doc.IndexMaxBytes is null
            && doc.AutoRecall is null && doc.AutoRecallMaxItems is null && doc.AutoExtract is null && doc.ExtractIdleMinutes is null
            && doc.ExtractMinTurns is null && doc.AutoConsolidate is null && doc.ConsolidateMinHours is null && doc.ConsolidateMinSessions is null
            && doc.IgnoreExternalContext is null && doc.TrustedMcpServers is null && doc.AllowCrossProviderBackground is null
            && doc.MaxBackgroundRunsPerDay is null
            ? null
            : doc;
    }
}
