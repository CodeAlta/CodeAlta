using System.Security.Cryptography;
using System.Text;
using CodeAlta.Agent;
using CodeAlta.Agent.ModelCatalog;
using CodeAlta.Agent.Runtime.Compaction;
using CodeAlta.Catalog.Skills;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;
using Tomlyn.Text;

namespace CodeAlta.Catalog;

/// <summary>
/// Describes whether CodeAlta TOML configuration content can be loaded.
/// </summary>
/// <param name="IsValid"><see langword="true"/> when the configuration can be loaded.</param>
/// <param name="Message">The diagnostic message, or <see langword="null"/> when valid.</param>
/// <param name="Line">The 1-based diagnostic line when available.</param>
/// <param name="Column">The 1-based diagnostic column when available.</param>
public sealed record CodeAltaConfigValidationResult(bool IsValid, string? Message, int? Line, int? Column)
{
    /// <summary>
    /// Gets a successful validation result.
    /// </summary>
    public static CodeAltaConfigValidationResult Valid { get; } = new(true, null, null, null);

    /// <summary>
    /// Gets what a configuration that can be loaded leaves out, or <see langword="null"/>: the providers whose
    /// type this version does not know.
    /// </summary>
    public string? Warning { get; init; }
}

/// <summary>
/// Loads and persists CodeAlta TOML configuration files.
/// </summary>
public sealed partial class CodeAltaConfigStore
{
    private const string DefaultGlobalConfigResourceName = "CodeAlta.Catalog.DefaultConfig.config.toml";
    private const string CodexProviderKey = "codex";
    private const string CopilotProviderKey = "copilot";
    private const string CodexSubscriptionProviderType = "codex";
    private const string CopilotDirectProviderType = "copilot";
    private const string XaiDirectProviderType = "xai";
    private const string ClaudeCodeProviderType = "claude-code";
    private const string AnthropicProviderType = "anthropic";
    private const string LlamaCppProviderType = "llama-cpp";
    private const string LlamaCppDefaultDisplayName = "llama.cpp";
    private const string MistralProviderType = "mistral";
    private const string MistralVibeProviderType = "mistral-vibe";
    private const string MistralVibeDefaultDisplayName = "Mistral Vibe";
    // The address llama-server listens on by default since llama.cpp 0.8.0.
    private const string LlamaCppDefaultApiUrl = "http://127.0.0.1:9931/v1";
    private const string ClaudeCodeDefaultDisplayName = "Claude Code";
    private static readonly string[] ClaudeCodePermissionModes = ["default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions"];
    private static readonly string[] ClaudeCodeApiKeyChoices = ["use", "ignore"];
    private const string CopilotDirectDefaultDisplayName = "Copilot";
    private const string CopilotDirectDefaultAuthSource = "github_device_flow";
    private const string CopilotDirectDefaultModelDiscovery = "copilot_endpoint_with_static_fallback";
    private const string XaiDirectDefaultDisplayName = "xAI Grok";
    private const string XaiDirectDefaultAuthSource = "xai_browser_oauth";
    private const string XaiDirectDefaultModelDiscovery = "xai_endpoint_with_static_fallback";
    private const string CodexSubscriptionDefaultDisplayName = "Codex";
    private const string CodexSubscriptionDefaultApiUrl = "https://api.openai.com/v1";
    private const string CodexSubscriptionDefaultAuthSource = "codealta_oauth";
    private const string CodexSubscriptionDefaultModelDiscovery = "codex_endpoint_with_static_fallback";
    private const string CodexSubscriptionDefaultResponseTransport = "http";
    private const string CodexSubscriptionDefaultInstallationIdSource = "codealta_state";
    private const int CodexSubscriptionDefaultMaxConcurrentRequests = 16;

    private static readonly CodeAltaProviderCompactionDocument DefaultCompaction = new()
    {
        Enabled = AgentCompactionSettings.DefaultEnabled,
        Ratio = AgentCompactionSettings.DefaultRatio,
        SummaryOutputRatio = AgentCompactionSettings.DefaultSummaryOutputRatio,
        PostCompactionTargetRatio = AgentCompactionSettings.DefaultPostCompactionTargetRatio,
        SummaryShareOfTarget = AgentCompactionSettings.DefaultSummaryShareOfTarget,
        FileContextShareOfSummaryTarget = AgentCompactionSettings.DefaultFileContextShareOfSummaryTarget,
        KeepLastUserMessage = AgentCompactionSettings.DefaultKeepLastUserMessage,
        AllowSplitTurn = AgentCompactionSettings.DefaultAllowSplitTurn,
    };

    private readonly CatalogOptions _options;
    private readonly CodeAltaConfigOptions _config;
    private readonly TextFileCodec _textFiles;

    // What the files this store reads parse to, parsed again only when a file changes. The documents are shared by the
    // reads of the store: they are never changed, and what is handed out is a copy, or a value read from them. The saves
    // read their file again under its lock, and forget all of it once they wrote. The user's file has a cache of its own,
    // since it parses with the overlays merged over it; a project file at the same path would not.
    private readonly ParsedFileCache<CodeAltaConfigDocument> _documents = new();
    private readonly ParsedFileCache<CodeAltaConfigDocument> _globalDocuments = new();
    private readonly ParsedFileCache<SpaceAssignments> _assignments = new();
    // The texts of the configurations a sub-project inherits, merged at each read (LoadProject with inherited roots).
    private readonly ParsedFileCache<string> _inheritedTexts = new();

    // The user's configuration when no file is read: the overlays alone, which do not change.
    private readonly Lazy<CodeAltaConfigDocument> _overlaysOnly;

    // Parses the text of the user's file with the overlays: one delegate for every read.
    private readonly Func<string, string, CodeAltaConfigDocument> _parseGlobalFile;

    /// <summary>
    /// Initializes a new instance of the <see cref="CodeAltaConfigStore"/> class.
    /// </summary>
    /// <param name="options">Catalog layout options, with how the configuration is read and written (<see cref="CatalogOptions.Config"/>).</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <see cref="CatalogOptions.GlobalRoot"/> is empty.</exception>
    public CodeAltaConfigStore(CatalogOptions options)
        : this(options, new TextFileCodec())
    {
    }

    /// <summary>Initializes the config owner with a shared codec for nonoverwriting first-run creation.</summary>
    /// <exception cref="ArgumentNullException">Options or codec is null.</exception>
    /// <exception cref="ArgumentException">The global root is empty.</exception>
    public CodeAltaConfigStore(CatalogOptions options, TextFileCodec textFiles)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(textFiles);
        if (string.IsNullOrWhiteSpace(options.GlobalRoot))
        {
            throw new ArgumentException("Global catalog root is required.", nameof(options));
        }

        _options = options;
        _config = options.Config;
        _textFiles = textFiles;
        // Not kept when it throws: every read reports the error again, as for a file.
        _overlaysOnly = new Lazy<CodeAltaConfigDocument>(() => ParseGlobal(GlobalLayers(null)), LazyThreadSafetyMode.PublicationOnly);
        _parseGlobalFile = (_, content) => ParseGlobal(GlobalLayers(content));
    }

    /// <summary>
    /// Gets the global user configuration file path.
    /// </summary>
    public string ConfigPath => _options.ConfigPath;

    /// <summary>
    /// Loads the global user configuration.
    /// </summary>
    /// <returns>The parsed configuration document, which the caller owns and may change.</returns>
    /// <remarks>
    /// The file is read and parsed again only when it changed since this store last did (see "Reads and the cache of the
    /// parsed files" in <c>doc/catalog-and-config.md</c>); each call returns a copy of its own.
    /// </remarks>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public CodeAltaConfigDocument LoadGlobal()
        => LoadOwnedGlobalDocument();

    /// <summary>Reads the global choices for speech to prompt. A missing file gives the defaults.</summary>
    /// <exception cref="InvalidDataException">The configuration or the model is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public Speech.SpeechSettings LoadGlobalSpeechSettings()
        => Speech.SpeechSettings.Read(ReadSharedGlobalDocument().Speech);

    /// <summary>Reads the global choices for search. A missing file gives the defaults.</summary>
    /// <returns>The choices.</returns>
    /// <exception cref="InvalidDataException">The configuration is invalid.</exception>
    public Search.SearchSettings LoadGlobalSearchSettings()
        => Search.SearchSettings.Read(ReadSharedGlobalDocument().Search);

    // The configuration of a project as its sessions read it: for a sub-project, those of the folders it inherits from
    // (its repository) under its own, as CatalogOptions.InheritedProjectRoots tells them; read, never written.
    private CodeAltaConfigDocument ReadEffectiveProjectDocument(string projectRoot)
    {
        var inherited = _options.InheritedProjectRoots?.Invoke(projectRoot) ?? [];
        return inherited.Count == 0 ? ReadSharedDocument(GetProjectConfigPath(projectRoot)) : LoadProject(projectRoot, inherited);
    }

    /// <summary>Reads whether a project's configuration keeps it out of search (<c>[search] enabled = false</c>), its repository's under its own for a sub-project.</summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>True when the project file turns search off for the project.</returns>
    public bool IsProjectExcludedFromSearch(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return false;
        try
        {
            return ReadEffectiveProjectDocument(projectRoot).Search?.Enabled == false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads where a project's own configuration opens the links of its sessions, over the setting of their space
    /// (<c>[links]</c>, with <c>browser</c> and <c>profile</c>). What is not valid is left out, and a file that cannot be read
    /// gives none.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>The setting of the project; <see langword="null"/> when it sets nothing.</returns>
    public SpaceLinks? LoadProjectLinks(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return null;
        TomlTable? links;
        try
        {
            links = ReadEffectiveProjectDocument(projectRoot).Links;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }

        if (links is null) return null;
        static string? Text(TomlTable table, string key)
            => table.TryGetValue(key, out var value) && value is string text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        return new SpaceLinks(Text(links, "browser"), Text(links, "profile")).Sanitized();
    }

    /// <summary>
    /// Reads optional repository-shared visual appearance defaults from a project's <c>.alta/config.toml</c>
    /// (<c>[appearance]</c>). Invalid fields are dropped. Activation in Desktop requires explicit local user
    /// approval pinned to <see cref="Scenes.ScopedAppearance.ComputeContentDigest"/>.
    /// </summary>
    /// <param name="projectRoot">The project root directory.</param>
    /// <returns>The sanitized appearance defaults, or <see langword="null"/> when none are declared.</returns>
    public Scenes.ScopedAppearance? LoadProjectAppearance(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return null;
        TomlTable? appearance;
        try
        {
            appearance = ReadEffectiveProjectDocument(projectRoot).Appearance;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }

        return ParseAppearanceTable(appearance);
    }

    private static Scenes.ScopedAppearance? ParseAppearanceTable(TomlTable? appearance)
    {
        if (appearance is null) return null;
        static string? Text(TomlTable table, string key)
            => table.TryGetValue(key, out var value) && value is string text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        static bool? Bool(TomlTable table, string key)
            => table.TryGetValue(key, out var value) && value is bool b ? b : null;
        static int? Int(TomlTable table, string key)
            => table.TryGetValue(key, out var value) && value is long l && l is >= int.MinValue and <= int.MaxValue ? (int)l : null;

        return new Scenes.ScopedAppearance(
            Scene: Text(appearance, "scene"),
            MatchSceneTheme: Bool(appearance, "match_scene_theme"),
            Theme: Text(appearance, "theme"),
            Darker: Bool(appearance, "darker"),
            ColorScheme: Text(appearance, "color_scheme"),
            TimelineOpacity: Int(appearance, "timeline_opacity"),
            PromptOpacity: Int(appearance, "prompt_opacity")).Sanitized();
    }

    /// <summary>
    /// Writes or clears <c>[appearance]</c> in a project's <c>.alta/config.toml</c>, preserving comments and unrelated settings.
    /// </summary>
    /// <param name="projectRoot">The project root directory.</param>
    /// <param name="appearance">The appearance override to save, or <see langword="null"/> to remove the table.</param>
    /// <exception cref="ArgumentException"><paramref name="projectRoot"/> is blank or <paramref name="appearance"/> is invalid.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only or the project shares the global configuration file.</exception>
    public void SaveProjectAppearance(string projectRoot, Scenes.ScopedAppearance? appearance)
        => TrySaveProjectAppearance(projectRoot, appearance, expectedCurrent: null);

    /// <summary>
    /// Atomically checks <paramref name="expectedCurrent"/> under <c>ConfigFileLock</c> and saves
    /// <paramref name="appearance"/> to the project's <c>.alta/config.toml</c>. Returns <see langword="false"/> on conflict.
    /// </summary>
    public bool TrySaveProjectAppearance(
        string projectRoot,
        Scenes.ScopedAppearance? appearance,
        Func<Scenes.ScopedAppearance?, bool>? expectedCurrent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        if (IsGlobalConfigOfProject(projectRoot))
        {
            throw new InvalidOperationException("This project shares the global configuration file; change global appearance settings instead.");
        }

        if (appearance is not null && appearance.Problem() is { } problem)
        {
            throw new ArgumentException(problem, nameof(appearance));
        }

        var sanitized = appearance?.Sanitized();
        ThrowIfReadOnly();
        var path = GetProjectConfigPath(projectRoot);
        using var writing = ConfigFileLock.Acquire(path);
        var document = LoadDocument(path);
        NormalizeDocument(document);
        if (expectedCurrent is not null)
        {
            var current = ParseAppearanceTable(document.Appearance);
            if (!expectedCurrent(current)) return false;
        }
        if (sanitized is null)
        {
            document.Appearance = null;
        }
        else
        {
            var table = new TomlTable();
            if (sanitized.Scene is not null) table["scene"] = sanitized.Scene;
            if (sanitized.MatchSceneTheme is { } match) table["match_scene_theme"] = match;
            if (sanitized.Theme is not null) table["theme"] = sanitized.Theme;
            if (sanitized.Darker is { } darker) table["darker"] = darker;
            if (sanitized.ColorScheme is not null) table["color_scheme"] = sanitized.ColorScheme;
            if (sanitized.TimelineOpacity is { } tl) table["timeline_opacity"] = (long)tl;
            if (sanitized.PromptOpacity is { } pr) table["prompt_opacity"] = (long)pr;
            document.Appearance = table;
        }

        Save(path, document);
        return true;
    }

    /// <summary>
    /// Reads the profiles of command line tools a project's own configuration gives its sessions over the ones of
    /// their space (<c>[identity.cli.&lt;name&gt;]</c>). What is not valid is left out, and a file that cannot be read
    /// gives none.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>The profiles, in the order of the file; empty for none.</returns>
    public IReadOnlyList<SpaceCliProfile> LoadProjectCliProfiles(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return [];
        TomlTable? identity;
        try
        {
            identity = ReadEffectiveProjectDocument(projectRoot).Identity;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return [];
        }

        // The file is shared by the reads of this store: the table is only read here, never changed.
        if (identity is null || !identity.TryGetValue("cli", out var cli) || cli is not TomlTable written) return [];
        static string? Text(object? value) => value is string text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        var profiles = new List<SpaceCliProfile>();
        foreach (var (name, value) in written)
        {
            if (profiles.Count == SpaceCliProfile.MaximumProfiles) break;
            if (value is not TomlTable profile) continue;
            // A value that is not text is no variable: it is left out with the others that are not valid.
            var variables = profile.TryGetValue("env", out var env) && env is TomlTable table
                ? table.Select(static variable => new KeyValuePair<string, string>(variable.Key.Trim(), Text(variable.Value) ?? string.Empty)).ToArray()
                : [];
            if (new SpaceCliProfile(name.Trim(), variables, Text(profile.TryGetValue("check", out var check) ? check : null),
                Text(profile.TryGetValue("login", out var login) ? login : null)).Sanitized() is { } kept
                && (kept.Environment.Count > 0 || kept.Check is not null || kept.Login is not null))
            {
                profiles.Add(kept);
            }
        }

        return profiles;
    }

    /// <summary>Reads the global model tiers and provider fallback. A missing file gives no tier, fallback off.</summary>
    /// <exception cref="InvalidDataException">The configuration, a target or a fallback trigger is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public ModelTiers.ModelSettings LoadGlobalModelSettings()
        => ModelTiers.ModelSettings.Read(ReadSharedGlobalDocument().Models);

    /// <summary>
    /// Runs a change of the global configuration made of a read and a save, such as a change of one field of a table,
    /// under the lock of its file: no other writer, of this process or another, writes between the read and the save.
    /// </summary>
    /// <remarks>The lock is reentrant on the thread: <paramref name="update"/> calls the loads and saves of this store, synchronously.</remarks>
    /// <param name="update">Reads and saves.</param>
    /// <exception cref="ArgumentNullException"><paramref name="update"/> is null.</exception>
    /// <exception cref="IOException">Another writer has held the lock of the file for too long.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void UpdateGlobal(Action update)
    {
        ArgumentNullException.ThrowIfNull(update);
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        update();
    }

    /// <summary>Saves the global model tiers and provider fallback. Defaults are not written.</summary>
    /// <exception cref="ArgumentNullException">The settings are null.</exception>
    /// <exception cref="InvalidDataException">The existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalModelSettings(ModelTiers.ModelSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        document.Models = settings.ToDocument();
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Saves the global model tiers and provider fallback, and keeps <c>[models.adaptive]</c> as the file writes it:
    /// the save that repairs tiers the file writes wrong, which <see cref="LoadGlobalModelSettings"/> cannot read then.
    /// </summary>
    /// <param name="tiers">The tiers.</param>
    /// <param name="fallback">The fallback.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidDataException">The existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalModelTiers(ModelTiers.ModelTierSettings tiers, ModelTiers.ModelFallbackSettings fallback)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        ArgumentNullException.ThrowIfNull(fallback);
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        var adaptive = document.Models?.Adaptive;
        var models = new ModelTiers.ModelSettings(tiers, fallback).ToDocument();
        if (adaptive is not null) (models ??= new CodeAltaModelSettingsDocument()).Adaptive = adaptive;
        document.Models = models;
        Save(_options.ConfigPath, document);
    }

    /// <summary>Reads global cleanup policy. Only an actually missing file uses the enabled defaults.</summary>
    /// <remarks>Unlike a File.Exists probe, an inaccessible file must not look like permission to delete.</remarks>
    /// <exception cref="InvalidDataException">The configuration or duration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public Storage.StorageSettings LoadGlobalStorageSettings()
    {
        var content = ReadGlobalFileText();
        if (content is null && _config.Overlays.Count == 0) return Storage.StorageSettings.Default;
        try { return Storage.StorageSettings.Read(ParseGlobal(GlobalLayers(content)).Storage); }
        catch (Exception ex) when (IsConfigLoadException(ex))
        {
            throw new InvalidDataException($"Failed to read storage settings from '{_options.ConfigPath}'.", ex);
        }
    }

    /// <summary>
    /// Creates the global user configuration from the bundled first-run template when it is missing.
    /// </summary>
    /// <returns><see langword="true"/> when a new config file was written.</returns>
    /// <exception cref="IOException">The config cannot be read or created.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied.</exception>
    /// <exception cref="InvalidOperationException">The bundled template is unavailable.</exception>
    public bool EnsureGlobalConfigExists()
        => EnsureGlobalConfigExistsAsync().GetAwaiter().GetResult();

    /// <summary>Creates missing defaults through the shared conditional-save gate; never replaces a competing creator.</summary>
    /// <remarks>Does nothing in a read-only store, or one that ignores the user's file (<see cref="CatalogOptions.Config"/>).</remarks>
    /// <inheritdoc cref="EnsureGlobalConfigExists"/>
    public async Task<bool> EnsureGlobalConfigExistsAsync()
    {
        if (_config.ReadOnly || _config.IgnoreUserConfig)
        {
            return false;
        }

        try
        {
            var result = await _textFiles.SaveAsync(new TextFileSaveRequest(
                _options.ConfigPath, GetDefaultGlobalConfigContent(), new UTF8Encoding(false), false,
                TextFileRevision.Missing)).ConfigureAwait(false);
            return !result.IsConflict;
        }
        catch (IOException)
        {
            // A creator can win even after the codec's last revision check (File.Move is nonoverwriting).
            // The caller must load/validate that file; an unreadable competitor still fails closed.
            if ((await _textFiles.GetRevisionAsync(_options.ConfigPath).ConfigureAwait(false)).Exists) return false;
            throw;
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Creates the global user configuration from the bundled first-run template when it is missing.
    /// </summary>
    /// <param name="backupPath">Always receives <see langword="null"/>; existing configs are not modified.</param>
    /// <returns><see langword="true"/> when a new config file was written.</returns>
    /// <remarks>
    /// Existing user configuration files are left untouched so users can remove or rename bundled default entries.
    /// </remarks>
    /// <exception cref="IOException">Thrown when the config file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when access to the config file is denied.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the bundled first-run template is unavailable.</exception>
    public bool UpgradeGlobalConfigFromDefaults(out string? backupPath)
    {
        backupPath = null;
        return EnsureGlobalConfigExists();
    }

    /// <summary>
    /// Loads the global user configuration TOML content.
    /// </summary>
    /// <returns>
    /// The existing config content, or the bundled first-run template when the config file is missing. With overlays or
    /// an ignored file (<see cref="CatalogOptions.Config"/>), the content the store reads: the layers merged, as TOML.
    /// </returns>
    /// <exception cref="IOException">Thrown when the config file or default template cannot be read.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the bundled first-run template is unavailable.</exception>
    /// <exception cref="InvalidDataException">Thrown when the file or an overlay is not TOML, with overlays.</exception>
    public string LoadGlobalConfigContent()
    {
        if (ChangesGlobalContent)
        {
            var layers = GlobalLayers(ReadGlobalFileText());
            return layers.Count == 0 ? string.Empty : ComposeText(layers, layers.Count);
        }

        return SharedTextFile.TryReadAllText(_options.ConfigPath) ?? GetDefaultGlobalConfigContent();
    }

    /// <summary>Returns the stable revision token for configuration text.</summary>
    /// <param name="content">The configuration text to identify.</param>
    /// <returns>A content revision for comparison, not for authorization.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> is null.</exception>
    public static string GetGlobalConfigRevision(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)).AsSpan(0, 16));
    }

    /// <summary>
    /// Validates and saves the global user configuration TOML content without reformatting it.
    /// </summary>
    /// <param name="content">The complete TOML content to save.</param>
    /// <exception cref="InvalidDataException">Thrown when the supplied configuration cannot be loaded.</exception>
    /// <exception cref="IOException">Thrown when the config file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the config file cannot be written because access is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalConfigContent(string? content)
    {
        ThrowIfReadOnly();
        var validation = ValidateGlobalConfigContent(content, _options.ConfigPath);
        if (!validation.IsValid)
        {
            throw new InvalidDataException(validation.Message ?? "CodeAlta configuration is invalid.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_options.ConfigPath)!);
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        try
        {
            SharedTextFile.WriteAllText(_options.ConfigPath, content ?? string.Empty);
        }
        finally
        {
            Written();
        }
    }

    // Test seam invoked when LockGlobalConfig contends on an already-held lock before blocking.
    internal Action? OnGlobalConfigLockContended { get; init; }

    /// <summary>
    /// Holds the lock of the global configuration file until the result is disposed: the store's own writes wait
    /// for it, in this process and in the others. A caller reads, checks and saves the file under it, on one thread.
    /// </summary>
    /// <returns>The held lock.</returns>
    /// <exception cref="IOException">Another writer has held the lock for too long.</exception>
    public IDisposable LockGlobalConfig() => ConfigFileLock.Acquire(_options.ConfigPath, OnGlobalConfigLockContended);

    /// <summary>
    /// Holds the lock of a configuration file of CodeAlta, the user's or a project's, until the result is disposed: the
    /// saves of the stores wait for it, in this process and in the others. A caller that writes the file its own way
    /// reads, changes and writes it under it, on one thread, without waiting for anything else.
    /// </summary>
    /// <param name="path">The path of the file, as the stores name it.</param>
    /// <returns>The held lock; disposing it releases it, on the same thread.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty or not a valid path.</exception>
    /// <exception cref="IOException">Another writer has held the lock for too long.</exception>
    public static IDisposable LockConfigFile(string path) => ConfigFileLock.Acquire(path);

    /// <summary>
    /// Gets the bundled first-run global configuration template.
    /// </summary>
    /// <returns>The default global config TOML content.</returns>
    public static string GetDefaultGlobalConfigContent()
    {
        using var stream = typeof(CodeAltaConfigStore).Assembly.GetManifestResourceStream(DefaultGlobalConfigResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{DefaultGlobalConfigResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Loads the provider definitions of the bundled first-run template, normalized like a loaded configuration.
    /// </summary>
    /// <returns>
    /// New definitions identified by <see cref="CodeAltaProviderDocument.ProviderKey"/>. Type defaults are not filled
    /// in, and a value the template writes that equals its type default is left unset.
    /// </returns>
    /// <exception cref="InvalidOperationException">The bundled template is unavailable or cannot be parsed.</exception>
    public static IReadOnlyList<CodeAltaProviderDocument> LoadDefaultProviderDefinitions()
    {
        try
        {
            return [.. (ParseDocument(GetDefaultGlobalConfigContent(), null).Providers ?? []).Values.Select(CloneProviderDefinition)];
        }
        catch (Exception ex) when (ex is FormatException or TomlException)
        {
            throw new InvalidOperationException("The bundled first-run configuration template is invalid.", ex);
        }
    }

    /// <summary>
    /// Creates a blank, disabled definition of one provider type completed with the defaults that type fills in.
    /// </summary>
    /// <param name="providerType">A provider type or one of its aliases.</param>
    /// <returns>A definition holding only the type's defaults; a type without defaults leaves the optional settings unset.</returns>
    /// <exception cref="ArgumentException"><paramref name="providerType"/> is blank.</exception>
    /// <exception cref="InvalidOperationException">The provider type is not supported.</exception>
    public static CodeAltaProviderDocument CreateProviderTypeDefaults(string providerType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerType);

        // Disabled: completion does not then require the settings an enabled provider of the type needs.
        var definition = new CodeAltaProviderDocument { ProviderKey = "type-defaults", ProviderType = providerType, Enabled = false };
        CompleteAndValidateProviderDefinition(definition);
        return definition;
    }

    /// <summary>
    /// Validates global CodeAlta TOML configuration content without starting providers or sessions.
    /// </summary>
    /// <param name="content">The TOML content to validate.</param>
    /// <param name="sourcePath">Optional source path used in diagnostics.</param>
    /// <returns>The validation result, including the first diagnostic location when available.</returns>
    public static CodeAltaConfigValidationResult ValidateGlobalConfigContent(string? content, string? sourcePath = null)
        => ValidateGlobalConfigContent(content, sourcePath, isKnownProviderType: null);

    /// <summary>
    /// Validates global CodeAlta TOML configuration content without starting providers or sessions, knowing the provider
    /// types the running plugins add (such as <c>acp</c>): only a provider of a type that neither this version nor a
    /// plugin knows is warned about.
    /// </summary>
    /// <param name="content">The TOML content to validate.</param>
    /// <param name="sourcePath">Optional source path used in diagnostics.</param>
    /// <param name="isKnownProviderType">Says whether a type this version does not know is one a running plugin adds; null for none.</param>
    /// <returns>The validation result, including the first diagnostic location when available.</returns>
    public static CodeAltaConfigValidationResult ValidateGlobalConfigContent(string? content, string? sourcePath, Func<string, bool>? isKnownProviderType)
    {
        try
        {
            var document = ParseDocument(content ?? string.Empty, sourcePath);
            ValidateGlobalDocument(document);
            var unknown = isKnownProviderType is null
                ? document.UnsupportedProviders
                : [.. document.UnsupportedProviders.Where(provider => !isKnownProviderType(provider.ProviderType))];
            return unknown.Count == 0
                ? CodeAltaConfigValidationResult.Valid
                : CodeAltaConfigValidationResult.Valid with { Warning = DescribeUnsupportedProviders(unknown) };
        }
        catch (Exception ex) when (IsConfigLoadException(ex))
        {
            return CreateValidationFailure(ex);
        }
    }

    /// <summary>
    /// Says which providers a configuration leaves out because this version does not know their type.
    /// </summary>
    /// <param name="providers">The providers that were set aside.</param>
    /// <returns>One sentence naming each provider and its type.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="providers"/> is <see langword="null"/>.</exception>
    public static string DescribeUnsupportedProviders(IReadOnlyList<CodeAltaUnsupportedProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var names = string.Join(", ", providers.Select(static provider => $"providers.{provider.ProviderKey} (type \"{provider.ProviderType}\")"));
        return $"This version of CodeAlta does not know the provider type of {names}: left out, and kept in the file as written.";
    }

    /// <summary>
    /// Loads the project-local configuration when present.
    /// </summary>
    /// <param name="projectRoot">The project root directory.</param>
    /// <returns>The parsed configuration document, or an empty document when the file is missing.</returns>
    public CodeAltaConfigDocument LoadProject(string? projectRoot)
        => string.IsNullOrWhiteSpace(projectRoot) || (_config.IgnoreUserConfig && IsGlobalConfigOfProject(projectRoot))
            ? new CodeAltaConfigDocument()
            : LoadOwnedDocument(GetProjectConfigPath(projectRoot));

    /// <summary>
    /// Loads the configuration of a project with the one of the folders it inherits its setup from: for a sub-project of
    /// a monorepo, the <c>.alta/config.toml</c> of its repository (and of the declared folders between), the farthest
    /// first, then its own on top (<see cref="ProjectResourceRoots.Inherited"/>). What a farther one turns off stays off:
    /// an <c>enabled = false</c> is kept, and the lists named <c>disabled</c> add up.
    /// </summary>
    /// <param name="projectRoot">The project root directory.</param>
    /// <param name="inheritedRoots">The folders it inherits from, the nearest first; empty for a project that is no sub-project.</param>
    /// <returns>The merged configuration, or the one of the project alone when no folder it inherits from has one.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="inheritedRoots"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">A configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">A configuration file cannot be read.</exception>
    public CodeAltaConfigDocument LoadProject(string? projectRoot, IReadOnlyList<string> inheritedRoots)
        => LoadProjectCore(projectRoot, inheritedRoots, onReadError: null).Effective;

    /// <summary>
    /// Loads the project configuration for inspection, keeping its own and inherited values separate as well as
    /// computing the effective configuration with the usual inheritance rules. An unreadable file is reported by
    /// path and contributes no values; the result must not be used as runtime policy.
    /// </summary>
    /// <param name="projectRoot">The project root directory, or null for no project.</param>
    /// <param name="inheritedRoots">The inherited folders, nearest first.</param>
    /// <param name="onReadError">Receives the path and cause of each unreadable or malformed file.</param>
    /// <returns>The effective configuration and the separate local and inherited configurations, when present.</returns>
    /// <exception cref="ArgumentNullException">The inherited folders or diagnostic callback are null.</exception>
    /// <exception cref="InvalidDataException">The combined configuration cannot be parsed.</exception>
    public (CodeAltaConfigDocument Effective, CodeAltaConfigDocument? Local, CodeAltaConfigDocument? Inherited) LoadProject(
        string? projectRoot, IReadOnlyList<string> inheritedRoots, Action<string, Exception> onReadError)
    {
        ArgumentNullException.ThrowIfNull(onReadError);
        return LoadProjectCore(projectRoot, inheritedRoots, onReadError);
    }

    private (CodeAltaConfigDocument Effective, CodeAltaConfigDocument? Local, CodeAltaConfigDocument? Inherited) LoadProjectCore(
        string? projectRoot, IReadOnlyList<string> inheritedRoots, Action<string, Exception>? onReadError)
    {
        ArgumentNullException.ThrowIfNull(inheritedRoots);
        if (string.IsNullOrWhiteSpace(projectRoot)) return (new CodeAltaConfigDocument(), null, null);
        var inherited = inheritedRoots.Where(static root => !string.IsNullOrWhiteSpace(root)).Select(GetProjectConfigPath).Where(Present).ToList();
        var own = GetProjectConfigPath(projectRoot);
        if (inherited.Count == 0)
        {
            try
            {
                var local = LoadProject(projectRoot);
                return (local, local, null);
            }
            catch (Exception exception) when (onReadError is not null && exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                onReadError(own, exception);
                return (new CodeAltaConfigDocument(), null, null);
            }
        }

        var merged = new TomlTable();
        var sources = new Dictionary<string, PluginSourceDeclaration>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Enumerable.Reverse(inherited)) _ = ReadAndMerge(path, isInherited: true);
        var inheritedDocument = onReadError is not null && merged.Count > 0 ? Effective() : null;
        var localDocument = Present(own) ? ReadAndMerge(own, isInherited: false) : null;
        return (Effective(), localDocument, inheritedDocument);

        CodeAltaConfigDocument Effective()
        {
            var document = merged.Count == 0 ? new CodeAltaConfigDocument() : ParseLoadedContent(own, TomlSerializer.Serialize(merged));
            document.PluginSources = [.. sources.Values];
            return document;
        }

        // A file whose presence cannot be established is reported as one that cannot be read, where errors are reported.
        bool Present(string path)
        {
            try
            {
                return !(_config.IgnoreUserConfig && IsGlobalConfigPath(path)) && ConfigFileExists(path);
            }
            catch (Exception exception) when (onReadError is not null && exception is IOException or UnauthorizedAccessException)
            {
                onReadError(path, exception);
                return false;
            }
        }

        CodeAltaConfigDocument? ReadAndMerge(string path, bool isInherited)
        {
            try
            {
                var text = _inheritedTexts.Read(path, static (_, content) => content);
                if (string.IsNullOrWhiteSpace(text)) return null;
                // Inspection skips a file with invalid typed values, not just one with broken TOML syntax.
                var document = onReadError is not null ? ParseLoadedContent(path, text) : null;
                var layer = new ConfigLayer($"'{path}'", path, text, IsFile: true);
                var table = layer.Parse();
                var declarations = ReadDeclarations(layer, ScopeKind.Project, table, isInherited);
                if (_config.Strict) RejectUnknownSettings([layer], declarations);
                if (document is not null) document.PluginSources = declarations;
                foreach (var entry in declarations) sources[entry.PackageId] = entry;
                CodeAltaConfigOverlay.Merge(merged, table, inherited: true);
                return document;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // Removed since it was seen: an absent file says nothing.
                return null;
            }
            catch (Exception exception) when (onReadError is not null && exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                onReadError(path, exception);
                return null;
            }
        }
    }

    /// <summary>
    /// Loads globally disabled skill names.
    /// </summary>
    /// <returns>The normalized disabled skill names.</returns>
    public IReadOnlySet<string> LoadGlobalDisabledSkillNames()
        => ReadDisabledSkillNames(ReadSharedGlobalDocument());

    /// <summary>
    /// Loads project-local disabled skill names.
    /// </summary>
    /// <param name="projectRoot">The project root directory.</param>
    /// <returns>The normalized disabled skill names.</returns>
    public IReadOnlySet<string> LoadProjectDisabledSkillNames(string? projectRoot)
        => ReadDisabledSkillNames(ReadSharedProjectDocument(projectRoot));

    /// <summary>Reads globally disabled skill names with a hard byte limit; does not create or update files.</summary>
    /// <remarks>Missing configuration means no disabled names. For every other non-complete outcome,
    /// enablement is unknown; callers must not substitute an empty set.</remarks>
    /// <param name="maxBytes">Byte budget, between 1 and 262144 inclusive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Read outcome and names, without private diagnostics.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The budget is outside the supported range.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public async Task<SkillDisabledNamesReadResult> LoadGlobalDisabledSkillNamesBoundedAsync(
        int maxBytes, CancellationToken cancellationToken = default)
    {
        if (!ChangesGlobalContent)
        {
            return await LoadDisabledSkillNamesBoundedAsync(_options.ConfigPath, maxBytes, cancellationToken).ConfigureAwait(false);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBytes, SkillBoundedTextReader.MaximumBytes);
        cancellationToken.ThrowIfCancellationRequested();
        string? content = null;
        if (!_config.IgnoreUserConfig)
        {
            var read = await SkillBoundedTextReader.ReadAsync(_options.ConfigPath, maxBytes, cancellationToken).ConfigureAwait(false);
            if (read.Status is not (SkillBoundedReadStatus.Complete or SkillBoundedReadStatus.Missing))
            {
                return new SkillDisabledNamesReadResult(read.Status, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }

            content = read.Content;
        }

        try
        {
            return new SkillDisabledNamesReadResult(SkillBoundedReadStatus.Complete, LoadDisabledSkillNames(ParseGlobal(GlobalLayers(content))));
        }
        catch (Exception ex) when (IsConfigLoadException(ex))
        {
            return new SkillDisabledNamesReadResult(SkillBoundedReadStatus.Invalid, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>Reads project-disabled skill names with a hard byte limit; does not create or update files.</summary>
    /// <remarks>A null project root omits project disablement. Other non-complete outcomes mean unknown enablement.</remarks>
    /// <param name="projectRoot">Optional project root, resolved to its standard configuration path.</param>
    /// <param name="maxBytes">Byte budget, between 1 and 262144 inclusive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Read outcome and names, without private diagnostics.</returns>
    /// <exception cref="ArgumentException">A non-null project root is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The budget is outside the supported range.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public Task<SkillDisabledNamesReadResult> LoadProjectDisabledSkillNamesBoundedAsync(
        string? projectRoot, int maxBytes, CancellationToken cancellationToken = default)
        => LoadDisabledSkillNamesBoundedAsync(
            projectRoot is null ? null : GetProjectConfigPath(projectRoot), maxBytes, cancellationToken);

    private static async Task<SkillDisabledNamesReadResult> LoadDisabledSkillNamesBoundedAsync(
        string? path, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBytes, SkillBoundedTextReader.MaximumBytes);
        cancellationToken.ThrowIfCancellationRequested();
        if (path is null)
        {
            return new SkillDisabledNamesReadResult(SkillBoundedReadStatus.Missing, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        var read = await SkillBoundedTextReader.ReadAsync(path, maxBytes, cancellationToken).ConfigureAwait(false);
        if (read.Status != SkillBoundedReadStatus.Complete)
        {
            return new SkillDisabledNamesReadResult(read.Status, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        try
        {
            return new SkillDisabledNamesReadResult(SkillBoundedReadStatus.Complete,
                LoadDisabledSkillNames(ParseDocument(read.Content!, path)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or IOException or TomlException)
        {
            return new SkillDisabledNamesReadResult(SkillBoundedReadStatus.Invalid, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Loads the effective disabled skill names for a scope.
    /// </summary>
    /// <param name="projectRoot">Optional project root for project-local disablement.</param>
    /// <returns>The normalized global/project disabled skill names.</returns>
    public IReadOnlySet<string> LoadEffectiveDisabledSkillNames(string? projectRoot = null)
    {
        var disabled = new HashSet<string>(LoadGlobalDisabledSkillNames(), StringComparer.OrdinalIgnoreCase);
        disabled.UnionWith(LoadProjectDisabledSkillNames(projectRoot));
        return disabled;
    }

    /// <summary>
    /// Reads the folders of skills the user added for every space (<c>[skills] folders</c>), from the user's file only, as
    /// it writes them: a project file never adds one.
    /// </summary>
    /// <returns>The folders, in the order of the list; empty when the file adds none.</returns>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read.</exception>
    public IReadOnlyList<string> LoadGlobalSkillFolders()
        => ProjectDescriptor.NormalizeSkillFolders(ReadSharedGlobalDocument().Skills?.Folders ?? []);

    /// <summary>Saves the folders of skills the user added for every space; an empty list removes the setting.</summary>
    /// <param name="folders">The folders, in their order.</param>
    /// <exception cref="ArgumentNullException"><paramref name="folders"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A path is not on one line, or there are too many.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read or written.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalSkillFolders(IEnumerable<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var paths = folders.ToArray();
        _ = UpdateGlobalSkillFolders(_ => paths);
    }

    /// <summary>
    /// Changes the folders of skills the user added for every space in one read and write of the file, under its lock:
    /// two windows that add a folder at once both keep theirs.
    /// </summary>
    /// <param name="change">Gives the folders from those the file has now; <see langword="null"/> to leave the file as it is.</param>
    /// <returns><see langword="true"/> when the file was written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="change"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A path is not on one line, or there are too many.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read or written.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public bool UpdateGlobalSkillFolders(Func<IReadOnlyList<string>, IEnumerable<string>?> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        var current = ProjectDescriptor.NormalizeSkillFolders(document.Skills?.Folders ?? []);
        if (change(current) is not { } next) return false;
        var paths = next.Select(static folder => folder?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        if (paths.FirstOrDefault(static folder => !SpaceSettings.IsLine(folder, Skills.AddedSkillFolders.MaximumPathLength)) is { } wrong)
            throw new ArgumentException($"'{wrong}' is not the path of a folder.", nameof(change));
        if (paths.Count > Skills.AddedSkillFolders.MaximumFolders)
            throw new ArgumentException($"At most {Skills.AddedSkillFolders.MaximumFolders} folders of skills are added.", nameof(change));
        if (paths.SequenceEqual(document.Skills?.Folders ?? [], StringComparer.Ordinal)) return false;
        if (paths.Count > 0) (document.Skills ??= new CodeAltaSkillSettingsDocument()).Folders = paths;
        else if (document.Skills is { } skills)
        {
            skills.Folders = null;
            if (skills.Disabled is null) document.Skills = null;
        }

        Save(_options.ConfigPath, document);
        return true;
    }

    /// <summary>
    /// Reads the tools every session does without (<c>[tools] disabled</c>), from the user's file only. A name that
    /// is not the name of a tool is left out.
    /// </summary>
    /// <returns>The names; empty when the file sets none.</returns>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read.</exception>
    public IReadOnlySet<string> LoadGlobalDisabledTools()
    {
        var document = ReadSharedGlobalDocument();
        return new HashSet<string>((document.Tools?.Disabled ?? []).Where(SpaceTools.IsToolName).Select(static name => name.Trim()), StringComparer.Ordinal);
    }

    /// <summary>Saves the tools every session does without; an empty list removes the setting.</summary>
    /// <param name="tools">The names of the tools.</param>
    /// <exception cref="ArgumentNullException"><paramref name="tools"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A name is not the name of a tool, or there are too many.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read or written.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalDisabledTools(IEnumerable<string> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ThrowIfReadOnly();
        var names = tools.Select(static name => name?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        if (names.FirstOrDefault(static name => !SpaceTools.IsToolName(name)) is { } wrong) throw new ArgumentException($"'{wrong}' is not the name of a tool.", nameof(tools));
        if (names.Count > SpaceTools.MaximumTools) throw new ArgumentException($"At most {SpaceTools.MaximumTools} tools are turned off.", nameof(tools));
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Tools = names.Count == 0 ? null : new CodeAltaToolSettingsDocument { Disabled = names };
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// The modes of Code Mode: <c>off</c>; <c>on</c>, the default, for its tools beside the others; <c>only</c> for its
    /// tools alone, through which the model calls the others.
    /// </summary>
    public static IReadOnlyList<string> CodeModeModes => CodeModeScopes.Modes;

    /// <summary>Reads the mode of Code Mode of every session (<c>[code_mode] mode</c>), from the user's file only.</summary>
    /// <returns><c>on</c> when the file sets none, or sets a mode this version does not know.</returns>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read.</exception>
    public string LoadCodeModeMode() => CodeModeScopes.Known(ReadSharedGlobalDocument().CodeMode?.Mode) ?? CodeModeScopes.On;

    /// <summary>Saves the mode of Code Mode of every session; <c>on</c>, the default, removes the setting.</summary>
    /// <param name="mode">The mode, one of <see cref="CodeModeModes"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="mode"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="mode"/> is not a mode.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read or written.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveCodeModeMode(string mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        var normalized = CodeModeMode(mode, nameof(mode)) ?? throw new ArgumentException("A mode of Code Mode is named.", nameof(mode));
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.CodeMode = normalized == CodeModeScopes.On ? null : new CodeAltaCodeModeSettingsDocument { Mode = normalized };
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Resolves the mode of Code Mode of a session on a provider and a model, from the user's file only
    /// (<see cref="CodeModeScopes"/>): its model, its provider, every session, else <c>on</c>.
    /// </summary>
    /// <param name="providerKey">The key of its provider, or null.</param>
    /// <param name="modelId">Its model, or null.</param>
    /// <returns><c>off</c>, <c>on</c> or <c>only</c>.</returns>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read.</exception>
    public string ResolveCodeMode(string? providerKey, string? modelId)
    {
        var document = ReadSharedGlobalDocument();
        var provider = FindProvider(document, providerKey);
        var model = provider?.ModelOverrides is { } overrides && FindModelOverride(overrides, modelId) is { } entry ? entry.CodeMode : null;
        return CodeModeScopes.Resolve(model, provider?.CodeMode, document.CodeMode?.Mode);
    }

    /// <summary>
    /// Saves the mode of Code Mode of the sessions of a provider, or of one of its models
    /// (<c>[providers.x.model_overrides."id"]</c>), and nothing else of the provider. An override that is left with nothing
    /// is removed.
    /// </summary>
    /// <param name="providerKey">The provider.</param>
    /// <param name="modelId">The model, or null for the provider itself.</param>
    /// <param name="mode">A mode of <see cref="CodeModeModes"/>, or null for none.</param>
    /// <returns>False when the file has no such provider; nothing is written then.</returns>
    /// <exception cref="ArgumentException">The key is empty, or <paramref name="mode"/> is not a mode.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read or written.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public bool SaveGlobalProviderCodeMode(string providerKey, string? modelId, string? mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        var normalized = CodeModeMode(mode, nameof(mode));
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        if (document.Providers is null || !document.Providers.TryGetValue(providerKey.Trim(), out var provider)) return false;
        if (CodeAltaSandboxSettings.Text(modelId) is not { } model)
        {
            provider.CodeMode = normalized;
        }
        else
        {
            provider.ModelOverrides ??= new Dictionary<string, CodeAltaProviderModelOverrideDocument>(StringComparer.OrdinalIgnoreCase);
            if (!provider.ModelOverrides.TryGetValue(model, out var entry))
            {
                if (normalized is null) return true;
                provider.ModelOverrides[model] = entry = new CodeAltaProviderModelOverrideDocument();
            }

            entry.CodeMode = normalized;
            RemoveIfEmpty(provider, model, entry);
        }

        Save(_options.ConfigPath, document);
        return true;
    }

    // A mode to save: null (or blank) for none.
    private static string? CodeModeMode(string? mode, string parameter)
    {
        if (string.IsNullOrWhiteSpace(mode)) return null;
        return CodeModeScopes.Known(mode) ?? throw new ArgumentException($"'{mode}' is not a mode of Code Mode: {string.Join(", ", CodeModeModes)}.", parameter);
    }

    private static CodeAltaProviderDocument? FindProvider(CodeAltaConfigDocument document, string? providerKey)
    {
        if (string.IsNullOrWhiteSpace(providerKey) || document.Providers is not { } providers) return null;
        var key = providerKey.Trim();
        return providers.TryGetValue(key, out var provider) ? provider
            : providers.FirstOrDefault(entry => string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private static CodeAltaProviderModelOverrideDocument? FindModelOverride(Dictionary<string, CodeAltaProviderModelOverrideDocument> overrides, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        var id = modelId.Trim();
        return overrides.TryGetValue(id, out var entry) ? entry
            : overrides.FirstOrDefault(candidate => string.Equals(candidate.Key, id, StringComparison.OrdinalIgnoreCase)).Value;
    }

    // An override that sets nothing any more is removed, and the table of overrides once it is empty.
    private static void RemoveIfEmpty(CodeAltaProviderDocument provider, string model, CodeAltaProviderModelOverrideDocument entry)
    {
        if (entry is { Sandbox: null, CodeMode: null, DisplayName: null, Description: null, ContextWindow: null, InputTokenLimit: null, OutputTokenLimit: null, MaxTokens: null,
            SupportsReasoning: null, SupportsToolCall: null, SupportsAttachments: null, SupportsStructuredOutput: null })
            provider.ModelOverrides!.Remove(model);
        if (provider.ModelOverrides!.Count == 0) provider.ModelOverrides = null;
    }

    /// <summary>
    /// Reads the sandbox settings (<c>[sandbox]</c>), from the user's file only: the same table in a project's file is
    /// never read, since a repository would loosen its own sandbox (<see cref="ProjectSetsSandbox"/> tells it is there).
    /// </summary>
    /// <returns>The settings; <see cref="CodeAltaSandboxSettings.Empty"/> when the file sets none.</returns>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read.</exception>
    public CodeAltaSandboxSettings LoadGlobalSandbox() => CodeAltaSandboxSettings.From(ReadSharedGlobalDocument().Sandbox);

    /// <summary>Saves the sandbox settings; settings that set nothing remove the table.</summary>
    /// <param name="settings">The settings.</param>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read or written.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalSandbox(CodeAltaSandboxSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Sandbox = settings.ToDocument();
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Saves the sandbox of the sessions of a provider, or of one of its models (<c>[providers.x.model_overrides."id"]</c>),
    /// and nothing else of the provider. An override that is left with nothing is removed.
    /// </summary>
    /// <param name="providerKey">The provider.</param>
    /// <param name="modelId">The model, or null for the provider itself.</param>
    /// <param name="sandbox">A sandbox profile, <c>off</c>, or null for none.</param>
    /// <returns>False when the file has no such provider; nothing is written then.</returns>
    /// <exception cref="ArgumentException">The key is empty, or <paramref name="sandbox"/> is not a sandbox name.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read or written.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public bool SaveGlobalProviderSandbox(string providerKey, string? modelId, string? sandbox)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        sandbox = CodeAltaSandboxSettings.Text(sandbox);
        if (sandbox is not null && !SpaceNewSessions.IsSandboxName(sandbox)) throw new ArgumentException($"'{sandbox}' is not a sandbox name.", nameof(sandbox));
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        if (document.Providers is null || !document.Providers.TryGetValue(providerKey.Trim(), out var provider)) return false;
        if (CodeAltaSandboxSettings.Text(modelId) is not { } model)
        {
            provider.Sandbox = sandbox;
        }
        else
        {
            provider.ModelOverrides ??= new Dictionary<string, CodeAltaProviderModelOverrideDocument>(StringComparer.Ordinal);
            if (!provider.ModelOverrides.TryGetValue(model, out var entry))
            {
                if (sandbox is null) return true;
                provider.ModelOverrides[model] = entry = new CodeAltaProviderModelOverrideDocument();
            }

            entry.Sandbox = sandbox;
            RemoveIfEmpty(provider, model, entry);
        }

        Save(_options.ConfigPath, document);
        return true;
    }

    /// <summary>
    /// Says whether the configuration file of a project has a <c>[sandbox]</c> table, which is ignored: only the user's
    /// own files decide a sandbox.
    /// </summary>
    /// <param name="projectRoot">The project root, or null.</param>
    /// <returns>True when the project's file sets one; false when it does not, or cannot be read.</returns>
    public bool ProjectSetsSandbox(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return false;
        var path = Path.Combine(projectRoot, ".alta", "config.toml");
        try
        {
            return ConfigFileExists(path) && ParseDocument(File.ReadAllText(path), path).Sandbox is not null;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return false;
        }
    }

    /// <summary>
    /// Persists the complete global disabled skill set.
    /// </summary>
    /// <remarks>Edits only skill enablement tokens, preserving TOML comments and unknown settings. This is not an external-writer compare-and-swap.</remarks>
    /// <param name="skillNames">The skill names to disable globally.</param>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalDisabledSkillNames(IEnumerable<string> skillNames)
    {
        ArgumentNullException.ThrowIfNull(skillNames);
        ThrowIfReadOnly();
        try
        {
            SaveDisabledSkillNames(_options.ConfigPath, skillNames);
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Persists the complete project-local disabled skill set.
    /// </summary>
    /// <remarks>Edits only skill enablement tokens, preserving TOML comments and unknown settings. This is not a transaction with global configuration.</remarks>
    /// <param name="projectRoot">The project root directory.</param>
    /// <param name="skillNames">The skill names to disable for the project.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="projectRoot"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveProjectDisabledSkillNames(string projectRoot, IEnumerable<string> skillNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(skillNames);
        ThrowIfReadOnly();
        var path = GetProjectConfigPath(projectRoot);
        try
        {
            SaveDisabledSkillNames(path, skillNames);
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Persists a global skill enablement setting.
    /// </summary>
    /// <param name="skillName">The skill name.</param>
    /// <param name="enabled">A value indicating whether the skill should be enabled globally.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="skillName"/> is empty or invalid.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalSkillEnabled(string skillName, bool enabled)
    {
        ThrowIfReadOnly();
        var normalizedName = NormalizeSkillConfigNameForSave(skillName);
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var disabled = new HashSet<string>(LoadDisabledSkillNames(LoadDocument(_options.ConfigPath)), StringComparer.OrdinalIgnoreCase);
        SetSkillEnabled(disabled, normalizedName, enabled);
        SaveGlobalDisabledSkillNames(disabled);
    }

    /// <summary>
    /// Persists a project-local skill enablement setting.
    /// </summary>
    /// <param name="projectRoot">The project root directory.</param>
    /// <param name="skillName">The skill name.</param>
    /// <param name="enabled">A value indicating whether the skill should be enabled for the project.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="projectRoot"/> or <paramref name="skillName"/> is empty, or when the skill name is invalid.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveProjectSkillEnabled(string projectRoot, string skillName, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ThrowIfReadOnly();
        var normalizedName = NormalizeSkillConfigNameForSave(skillName);
        using var writing = ConfigFileLock.Acquire(GetProjectConfigPath(projectRoot));
        var disabled = new HashSet<string>(LoadDisabledSkillNames(LoadDocument(GetProjectConfigPath(projectRoot))), StringComparer.OrdinalIgnoreCase);
        SetSkillEnabled(disabled, normalizedName, enabled);
        SaveProjectDisabledSkillNames(projectRoot, disabled);
    }

    /// <summary>
    /// Reads the spaces each resource is assigned to in the global configuration: providers, MCP servers, plugins,
    /// skills and agent prompts. A resource it does not list is in every space.
    /// </summary>
    /// <returns>The assignments; empty when the file does not exist.</returns>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read.</exception>
    public SpaceAssignments LoadGlobalSpaceAssignments()
    {
        // Immutable: one value serves every read of the same text.
        var path = _options.ConfigPath;
        if (ChangesGlobalContent)
        {
            return _config.IgnoreUserConfig || !ConfigFileExists(path)
                ? SpaceAssignments.Parse(LoadGlobalConfigContent())
                : _assignments.Read(path, (source, content) =>
                {
                    var layers = GlobalLayers(content);
                    return SpaceAssignments.Parse(layers.Count == 0 ? string.Empty : ComposeText(layers, layers.Count), source);
                });
        }

        return ConfigFileExists(path)
            ? _assignments.Read(path, static (source, content) => SpaceAssignments.Parse(content, source))
            : SpaceAssignments.Empty;
    }

    /// <summary>
    /// Writes the spaces a resource is assigned to in the global configuration, beside its definition: only that
    /// list changes, and the comments and the other settings of the file stay as they are.
    /// </summary>
    /// <remarks>
    /// An empty list removes the line: the resource is then in every space. A provider is assigned only when its
    /// table is in the file, so that a table with nothing but its spaces never stands for an incomplete provider;
    /// the table of an MCP server, a plugin, the skills or the prompts is added when it is missing. This is ordinary
    /// configuration persistence, not a compare-and-swap with another writer.
    /// </remarks>
    /// <param name="kind">The kind of the resource.</param>
    /// <param name="key">Its key, name or id.</param>
    /// <param name="spaces">The identifiers of its spaces; <see langword="null"/> or empty for every space.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty, or a space is not the identifier of a space.</exception>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed, or writes the resource in a form that is not edited here.</exception>
    /// <exception cref="InvalidOperationException">The provider is not defined in the configuration file, or the store is read-only.</exception>
    /// <exception cref="IOException">The configuration file cannot be read or written.</exception>
    public void SaveGlobalSpaceAssignment(SpaceResourceKind kind, string key, IEnumerable<string>? spaces)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ThrowIfReadOnly();
        var list = SpaceScope.Normalize(spaces ?? []);
        if (list.FirstOrDefault(static id => !SpaceDescriptor.IsValidId(id)) is { } invalid)
            throw new ArgumentException($"'{invalid}' is not the identifier of a space.", nameof(spaces));
        var (table, entry) = SpaceAssignments.Location(kind, key.Trim());
        try
        {
            EditConfigFile(_options.ConfigPath, content => ConfigTableSyntax.Set(content, table, entry, list, createTable: kind != SpaceResourceKind.Provider));
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Edits a configuration file of CodeAlta, the user's or a project's, under the lock every save of the stores takes on
    /// it, in this process and in the others: the text is read, changed by <paramref name="edit"/> and written back
    /// before another writer reads it. The file is written only when the text changes, and only when the new text is
    /// still a configuration this version reads. A missing file is read as empty and created.
    /// </summary>
    /// <remarks>
    /// <paramref name="edit"/> runs on the calling thread while the lock is held: it changes the text and returns, without
    /// waiting for anything. <see cref="ConfigTableSyntax"/> changes one setting and leaves the rest of the text as it is.
    /// </remarks>
    /// <param name="path">The path of the file.</param>
    /// <param name="edit">Returns the new text of the file from its current text.</param>
    /// <returns><see langword="true"/> when the file was written; <see langword="false"/> when the text did not change.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty or not a valid path.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="edit"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="edit"/> returned <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The new text is not a configuration this version reads.</exception>
    /// <exception cref="IOException">The file cannot be read or written, or another writer has held its lock for too long.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public static bool EditConfigFile(string path, Func<string, string> edit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(edit);
        path = Path.GetFullPath(path);
        using var writing = ConfigFileLock.Acquire(path);
        var content = SharedTextFile.TryReadAllText(path) ?? string.Empty;
        var updated = edit(content) ?? throw new InvalidOperationException("The edit of the configuration returned no text.");
        if (string.Equals(updated, content, StringComparison.Ordinal)) return false;
        // The edited text must still be a configuration this version reads before it replaces the file.
        try
        {
            _ = ParseDocument(updated, path);
        }
        catch (Exception ex) when (IsConfigLoadException(ex))
        {
            throw new InvalidDataException($"Failed to parse CodeAlta config '{path}'.", ex);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SharedTextFile.WriteAllText(path, updated);
        return true;
    }

    /// <summary>
    /// Persists a global plugin enablement override.
    /// </summary>
    /// <param name="pluginId">The built-in plugin id or source plugin package id.</param>
    /// <param name="enabled">A value indicating whether the plugin should be enabled.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="pluginId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalPluginEnabled(string pluginId, bool enabled)
    {
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        try
        {
            SavePluginEnabled(_options.ConfigPath, document, pluginId, enabled);
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Persists a project-local plugin enablement override.
    /// </summary>
    /// <param name="projectRoot">The project root directory.</param>
    /// <param name="pluginId">The source plugin package id.</param>
    /// <param name="enabled">A value indicating whether the plugin should be enabled.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="projectRoot"/> or <paramref name="pluginId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveProjectPluginEnabled(string projectRoot, string pluginId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ThrowIfReadOnly();
        var path = GetProjectConfigPath(projectRoot);
        using var writing = ConfigFileLock.Acquire(path);
        var document = LoadDocument(path);
        try
        {
            SavePluginEnabled(path, document, pluginId, enabled);
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Removes the global enablement override of a plugin. The other settings of its table are kept, and the
    /// table goes when nothing is left in it.
    /// </summary>
    /// <param name="pluginId">The built-in plugin id or source plugin package id.</param>
    /// <returns><see langword="true"/> when an override was removed; <see langword="false"/> when the file has none.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="pluginId"/> is empty.</exception>
    /// <exception cref="InvalidDataException">Thrown when the configuration file cannot be parsed.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public bool RemoveGlobalPluginEnabled(string pluginId)
    {
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        try
        {
            return RemovePluginEnabled(_options.ConfigPath, document, pluginId);
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Removes the project-local enablement override of a plugin. The other settings of its table are kept, and
    /// the table goes when nothing is left in it.
    /// </summary>
    /// <param name="projectRoot">The project root directory.</param>
    /// <param name="pluginId">The source plugin package id.</param>
    /// <returns><see langword="true"/> when an override was removed; <see langword="false"/> when the file has none.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="projectRoot"/> or <paramref name="pluginId"/> is empty.</exception>
    /// <exception cref="InvalidDataException">Thrown when the configuration file cannot be parsed.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public bool RemoveProjectPluginEnabled(string projectRoot, string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ThrowIfReadOnly();
        var path = GetProjectConfigPath(projectRoot);
        using var writing = ConfigFileLock.Acquire(path);
        var document = LoadDocument(path);
        try
        {
            return RemovePluginEnabled(path, document, pluginId);
        }
        finally
        {
            Written();
        }
    }

    /// <summary>
    /// Resolves the effective provider preference for a scope.
    /// </summary>
    /// <param name="providerKey">The provider key.</param>
    /// <param name="projectRoot">Optional project root for project-local overrides.</param>
    /// <returns>The merged provider preference.</returns>
    public CodeAltaProviderPreference GetEffectiveProviderPreference(string providerKey, string? projectRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);

        var global = ReadSharedGlobalDocument();
        var project = ReadSharedProjectDocument(projectRoot);
        return ResolveProviderPreference(global, project, providerKey);
    }

    /// <summary>
    /// Persists the global provider preference.
    /// </summary>
    /// <param name="providerKey">The provider key.</param>
    /// <param name="model">The preferred model identifier.</param>
    /// <param name="reasoningEffort">The preferred reasoning effort.</param>
    /// <exception cref="ArgumentException">The provider key is empty.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalProviderPreference(
        string providerKey,
        string? model,
        AgentReasoningEffort? reasoningEffort)
    {
        ThrowIfReadOnly();
        var normalizedProviderKey = NormalizeProviderKey(providerKey)
            ?? throw new ArgumentException("Provider key is required.", nameof(providerKey));
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        var normalizedModel = NormalizeModel(model);
        var normalizedReasoning = FormatReasoningEffort(reasoningEffort);

        if (normalizedModel is null && normalizedReasoning is null)
        {
            if (document.Providers?.TryGetValue(normalizedProviderKey, out var existing) == true)
            {
                existing.Model = null;
                existing.ReasoningEffort = null;
                PruneProviderPreferenceFields(normalizedProviderKey, existing);
                if (CanDropProviderEntry(normalizedProviderKey, existing))
                {
                    document.Providers!.Remove(normalizedProviderKey);
                }
            }
        }
        else
        {
            var definition = GetOrCreateProviderPreferenceEntry(document, normalizedProviderKey);
            definition.Model = normalizedModel;
            definition.ReasoningEffort = normalizedReasoning;
            PruneProviderPreferenceFields(normalizedProviderKey, definition);
        }

        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Resolves the effective default provider key.
    /// </summary>
    /// <param name="projectRoot">Optional project root for project-local overrides.</param>
    /// <returns>The configured default provider key, or <see langword="null"/> when none is configured.</returns>
    public string? GetEffectiveDefaultProvider(string? projectRoot = null)
    {
        var global = ReadSharedGlobalDocument();
        var project = string.IsNullOrWhiteSpace(projectRoot) ? ReadSharedProjectDocument(projectRoot) : ReadEffectiveProjectDocument(projectRoot);
        return NormalizeProviderKey(project.Chat?.DefaultProvider)
            ?? NormalizeProviderKey(global.Chat?.DefaultProvider);
    }

    /// <summary>
    /// Persists the global default provider key.
    /// </summary>
    /// <param name="providerKey">The provider key, or <see langword="null"/> to clear the setting.</param>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalDefaultProvider(string? providerKey)
    {
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Chat ??= new CodeAltaChatSettingsDocument();
        document.Chat.DefaultProvider = NormalizeProviderKey(providerKey);
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Persists where the git worktrees CodeAlta creates are placed, in the user's configuration file.
    /// </summary>
    /// <param name="location"><c>global</c>, <c>project</c> or <c>custom</c>; <c>global</c>, the default, is not written.</param>
    /// <param name="folder">The folder of the <c>custom</c> location; it is kept when another location is chosen.</param>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalWorktreeSettings(string? location, string? folder)
    {
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Worktrees = new CodeAltaWorktreeSettingsDocument { Location = location, Folder = folder };
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Persists the choices for tasks and plans, in the user's configuration file. A choice that is the default
    /// is not written.
    /// </summary>
    /// <param name="settings">The choices.</param>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
    /// <exception cref="ArgumentException"><see cref="WorkItems.WorkItemSettings.PlansFolder"/> is not a valid relative project folder.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalWorkItemSettings(WorkItems.WorkItemSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string plansFolder;
        if (string.IsNullOrWhiteSpace(settings.PlansFolder))
        {
            plansFolder = WorkItems.WorkItemFiles.PlansFolder;
        }
        else if (!WorkItems.WorkItemFiles.TryNormalizePlansFolder(settings.PlansFolder, out plansFolder, out var error))
        {
            throw new ArgumentException(error, nameof(settings));
        }

        ThrowIfReadOnly();
        var defaults = WorkItems.WorkItemSettings.Default;
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        var tasks = new CodeAltaWorkItemSettingsDocument
        {
            Propose = settings.Propose == defaults.Propose ? null : settings.Propose,
            Notify = settings.Notify == defaults.Notify ? null : settings.Notify,
            CompletedTasks = settings.CompletedTasks == defaults.CompletedTasks ? null : WorkItems.WorkItemSettings.NameOf(settings.CompletedTasks),
            DismissedTasks = settings.DismissedTasks == defaults.DismissedTasks ? null : WorkItems.WorkItemSettings.NameOf(settings.DismissedTasks),
            ClosedTaskDays = settings.ClosedTaskDays == defaults.ClosedTaskDays ? null : settings.ClosedTaskDays,
            CompletedPlans = settings.CompletedPlans == defaults.CompletedPlans ? null : WorkItems.WorkItemSettings.NameOf(settings.CompletedPlans),
            Start = settings.Start == defaults.Start ? null : WorkItems.WorkItemSettings.NameOf(settings.Start),
            PlansFolder = string.Equals(plansFolder, defaults.PlansFolder, StringComparison.Ordinal) ? null : plansFolder,
        };
        document.WorkItems = tasks is { Propose: null, Notify: null, CompletedTasks: null, DismissedTasks: null, ClosedTaskDays: null, CompletedPlans: null, Start: null, PlansFolder: null } ? null : tasks;
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Reads the global default plans folder from the user's configuration file (<c>[work_items] plans_folder</c>).
    /// </summary>
    /// <returns>The normalized relative folder; <see cref="WorkItems.WorkItemFiles.PlansFolder"/> when absent, invalid or unreadable.</returns>
    public string LoadGlobalPlansFolder()
    {
        try
        {
            return WorkItems.WorkItemFiles.NormalizePlansFolderOrDefault(ReadSharedGlobalDocument().WorkItems?.PlansFolder);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return WorkItems.WorkItemFiles.PlansFolder;
        }
    }

    /// <summary>
    /// Gets whether the project's <c>.alta/config.toml</c> is the same file as the user's global configuration file
    /// (for example when the home directory itself is opened as a project).
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>True when the project shares the global configuration file.</returns>
    public bool IsProjectSharingGlobalConfig(string? projectRoot)
        => !string.IsNullOrWhiteSpace(projectRoot) && IsGlobalConfigOfProject(projectRoot);

    /// <summary>
    /// Resolves a project's plans folder layer by layer: own <c>.alta/config.toml</c>, then nearest inherited
    /// repository <c>.alta/config.toml</c>, then global <c>config.toml</c>, then <see cref="WorkItems.WorkItemFiles.PlansFolder"/>.
    /// An invalid value in a nearer layer is ignored so the next valid layer still applies consistently everywhere.
    /// </summary>
    /// <param name="projectRoot">The folder of the project, or null for the global default.</param>
    /// <returns>The effective folder, the project's own override (if any), the inherited fallback, the effective source, and whether the project shares the global config file.</returns>
    public (string Effective, string? Own, string Inherited, string Source, bool SharesGlobalConfig) ResolveProjectPlansFolder(string? projectRoot)
    {
        var sharesGlobal = IsProjectSharingGlobalConfig(projectRoot);
        var own = sharesGlobal ? null : ReadValidProjectPlansFolder(projectRoot);
        var (inherited, inheritedSource) = LoadInheritedPlansFolder(projectRoot);
        var effective = own ?? inherited;
        var source = own is not null ? "project" : inheritedSource;
        return (effective, own, inherited, source, sharesGlobal);
    }

    /// <summary>
    /// Reads the plans folder override of a project's effective configuration (<c>[work_items] plans_folder</c>),
    /// including what a sub-project inherits from its repository.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>The normalized relative folder when overridden by the project or its repository; null otherwise.</returns>
    public string? LoadProjectPlansFolder(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || IsGlobalConfigOfProject(projectRoot)) return null;
        if (ReadValidProjectPlansFolder(projectRoot) is { } own) return own;
        var inheritedRoots = _options.InheritedProjectRoots?.Invoke(projectRoot) ?? [];
        foreach (var root in inheritedRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || IsGlobalConfigOfProject(root)) continue;
            if (ReadValidProjectPlansFolder(root) is { } inherited) return inherited;
        }

        return null;
    }

    /// <summary>
    /// Reads the plans folder explicitly set in a project's own <c>.alta/config.toml</c>, without inherited repository layers.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>The normalized relative folder when set directly on the project; null otherwise.</returns>
    public string? LoadProjectOwnPlansFolder(string? projectRoot)
        => string.IsNullOrWhiteSpace(projectRoot) || IsGlobalConfigOfProject(projectRoot) ? null : ReadValidProjectPlansFolder(projectRoot);

    private string? ReadValidProjectPlansFolder(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return null;
        try
        {
            var raw = ReadSharedProjectDocument(projectRoot).WorkItems?.PlansFolder;
            return WorkItems.WorkItemFiles.TryNormalizePlansFolder(raw, out var normalized, out _) ? normalized : null;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the plans folder a project would inherit when its own <c>.alta/config.toml</c> sets none, together with its source
    /// (<c>repository</c>, <c>global</c> or <c>default</c>).
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>The inherited relative folder and where it comes from.</returns>
    public (string Folder, string Source) LoadInheritedPlansFolder(string? projectRoot)
    {
        if (!string.IsNullOrWhiteSpace(projectRoot) && !IsGlobalConfigOfProject(projectRoot))
        {
            var inheritedRoots = _options.InheritedProjectRoots?.Invoke(projectRoot) ?? [];
            foreach (var root in inheritedRoots)
            {
                if (string.IsNullOrWhiteSpace(root) || IsGlobalConfigOfProject(root)) continue;
                if (ReadValidProjectPlansFolder(root) is { } normalized)
                {
                    return (normalized, "repository");
                }
            }
        }

        var global = LoadGlobalPlansFolder();
        return string.Equals(global, WorkItems.WorkItemFiles.PlansFolder, StringComparison.Ordinal)
            ? (WorkItems.WorkItemFiles.PlansFolder, "default")
            : (global, "global");
    }

    /// <summary>
    /// Resolves the effective plans folder for a project: project effective <c>.alta/config.toml</c>, then global
    /// <c>config.toml</c>, then <see cref="WorkItems.WorkItemFiles.PlansFolder"/>.
    /// </summary>
    /// <param name="projectRoot">The folder of the project, or null for the global default.</param>
    /// <returns>The normalized relative folder.</returns>
    public string LoadEffectivePlansFolder(string? projectRoot)
        => ResolveProjectPlansFolder(projectRoot).Effective;

    /// <summary>
    /// Persists or clears the project-level plans folder override (<c>[work_items] plans_folder</c>) in the project's
    /// <c>.alta/config.toml</c>. Passing null or blank removes the override so the project inherits again.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <param name="plansFolder">The relative folder to set, or null/blank to clear the override.</param>
    /// <exception cref="ArgumentException"><paramref name="projectRoot"/> is blank or <paramref name="plansFolder"/> is invalid.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>), or the project shares the global configuration file.</exception>
    public void SaveProjectPlansFolder(string projectRoot, string? plansFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        if (IsGlobalConfigOfProject(projectRoot))
        {
            throw new InvalidOperationException("This project shares the global configuration file; change the global Plans folder setting instead.");
        }

        string? normalized = null;
        if (!string.IsNullOrWhiteSpace(plansFolder))
        {
            if (!WorkItems.WorkItemFiles.TryNormalizePlansFolder(plansFolder, out var valid, out var error))
            {
                throw new ArgumentException(error, nameof(plansFolder));
            }

            normalized = valid;
        }

        ThrowIfReadOnly();
        var path = GetProjectConfigPath(projectRoot);
        using var writing = ConfigFileLock.Acquire(path);
        var document = LoadDocument(path);
        NormalizeDocument(document);
        var workItems = document.WorkItems ?? new CodeAltaWorkItemSettingsDocument();
        workItems.PlansFolder = normalized;
        document.WorkItems = workItems is { Propose: null, Notify: null, CompletedTasks: null, DismissedTasks: null, ClosedTaskDays: null, CompletedPlans: null, Start: null, PlansFolder: null }
            ? null
            : workItems;
        Save(path, document);
    }

    /// <summary>
    /// Reads how a session nobody named is titled, from the user's configuration file (<c>[sessions] title</c>).
    /// </summary>
    /// <returns>The mode; <see cref="CodeAlta.Agent.AgentSessionTitles.DefaultMode"/> when the file names none, or cannot be read.</returns>
    public CodeAlta.Agent.AgentSessionTitleMode LoadGlobalSessionTitleMode()
    {
        try
        {
            return CodeAlta.Agent.AgentSessionTitles.ParseMode(ReadSharedGlobalDocument().Sessions?.Title) ?? CodeAlta.Agent.AgentSessionTitles.DefaultMode;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return CodeAlta.Agent.AgentSessionTitles.DefaultMode;
        }
    }

    /// <summary>
    /// Reads the archive policies of the user's configuration file (<c>[[sessions.archive_policies]]</c>), which apply to the
    /// sessions of every project and to the chats. A policy that cannot be applied is left out.
    /// </summary>
    /// <returns>The policies; none when the file names none, or cannot be read.</returns>
    public IReadOnlyList<SessionArchivePolicy> LoadGlobalSessionArchivePolicies()
    {
        try
        {
            return SessionArchivePolicy.ReadAll(ReadSharedGlobalDocument().Sessions?.ArchivePolicies);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return [];
        }
    }

    /// <summary>
    /// Reads the archive policies of the configuration file of a project (<c>.alta/config.toml</c>), which apply to the
    /// sessions of that project and are shared with its repository. A policy that cannot be applied is left out.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>The policies; none when the file names none, or cannot be read.</returns>
    public IReadOnlyList<SessionArchivePolicy> LoadProjectSessionArchivePolicies(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return [];
        // The file of a project whose folder holds the user's own configuration is the user's file: its policies are those of the user.
        if (IsGlobalConfigOfProject(projectRoot)) return [];
        try
        {
            return SessionArchivePolicy.ReadAll(LoadProject(projectRoot).Sessions?.ArchivePolicies);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return [];
        }
    }

    /// <summary>
    /// Reads every archive policy the user's configuration file writes, in its order, each with the policy that is applied
    /// or why it is not: what a list of them shows, and what a change of them starts from.
    /// </summary>
    /// <returns>One entry per policy of the file; none when the file does not exist, or is ignored (<see cref="CodeAltaConfigOptions.IgnoreUserConfig"/>).</returns>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration file is denied.</exception>
    public IReadOnlyList<SessionArchivePolicyEntry> LoadGlobalSessionArchivePolicyEntries()
        => ReadGlobalFileText() is { } content ? SessionArchivePolicy.ReadEntries(ParseLoadedContent(_options.ConfigPath, content).Sessions?.ArchivePolicies) : [];

    /// <summary>
    /// Tells whether the configuration file of a project is the user's own file: a project whose folder holds the
    /// profile of CodeAlta, such as the home folder, shares its <c>.alta/config.toml</c> with the user. What is written
    /// there is a change of the settings of the user, not of a project.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns><see langword="true"/> when both are one file.</returns>
    /// <exception cref="ArgumentException"><paramref name="projectRoot"/> is empty.</exception>
    public bool IsGlobalConfigOfProject(string projectRoot) => IsGlobalConfigPath(GetProjectConfigPath(projectRoot));

    private bool IsGlobalConfigPath(string path)
        => Skills.AddedSkillFolders.PathComparer.Equals(Path.GetFullPath(path), Path.GetFullPath(_options.ConfigPath));

    /// <summary>
    /// Reads every archive policy the configuration file of a project writes (<c>.alta/config.toml</c>), as
    /// <see cref="LoadGlobalSessionArchivePolicyEntries"/> does for the user's file.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <returns>One entry per policy of the file; none when the file does not exist.</returns>
    /// <exception cref="ArgumentException"><paramref name="projectRoot"/> is empty.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration file is denied.</exception>
    public IReadOnlyList<SessionArchivePolicyEntry> LoadProjectSessionArchivePolicyEntries(string projectRoot)
        => IsGlobalConfigOfProject(projectRoot)
            ? LoadGlobalSessionArchivePolicyEntries()
            : SessionArchivePolicy.ReadEntries(LoadDocument(GetProjectConfigPath(projectRoot)).Sessions?.ArchivePolicies);

    /// <summary>
    /// Adds an archive policy at the end of those of the user's configuration file. A policy the file already has, whatever
    /// the order of its names, is not written twice.
    /// </summary>
    /// <param name="policy">The policy.</param>
    /// <returns>How it ended, with the policies before and now.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read, locked or saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration file is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>), or ignores the user's file (<see cref="CodeAltaConfigOptions.IgnoreUserConfig"/>).</exception>
    public SessionArchivePolicyEdit AddGlobalSessionArchivePolicy(SessionArchivePolicy policy) => AddSessionArchivePolicy(_options.ConfigPath, policy, null);

    /// <summary>
    /// Adds an archive policy to the user's configuration file, as <see cref="AddGlobalSessionArchivePolicy(SessionArchivePolicy)"/>
    /// does, and says so to <paramref name="saved"/> while the file is still locked: what tells of the changes of the file
    /// tells of them in the order they were written, also when two of them are made at once.
    /// </summary>
    /// <param name="policy">The policy.</param>
    /// <param name="saved">Called with the change once the file is saved, before another writer can change it; not called when nothing was written.</param>
    /// <returns>How it ended, with the policies before and now.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read, locked or saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration file is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>), or ignores the user's file (<see cref="CodeAltaConfigOptions.IgnoreUserConfig"/>).</exception>
    public SessionArchivePolicyEdit AddGlobalSessionArchivePolicy(SessionArchivePolicy policy, Action<SessionArchivePolicyEdit> saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return AddSessionArchivePolicy(_options.ConfigPath, policy, saved);
    }

    /// <summary>
    /// Adds an archive policy at the end of those of the configuration file of a project, as
    /// <see cref="AddGlobalSessionArchivePolicy(SessionArchivePolicy)"/> does for the user's file.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <param name="policy">The policy.</param>
    /// <returns>How it ended, with the policies before and now.</returns>
    /// <exception cref="ArgumentException"><paramref name="projectRoot"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read, locked or saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration file is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public SessionArchivePolicyEdit AddProjectSessionArchivePolicy(string projectRoot, SessionArchivePolicy policy)
        => AddSessionArchivePolicy(GetProjectConfigPath(projectRoot), policy, null);

    /// <summary>
    /// Removes one archive policy of the user's configuration file: the one at a place of the file, or the one written a
    /// given way, so that a list read before another change never removes another policy.
    /// </summary>
    /// <param name="index">The place of the policy in the file, from 0; negative to find it by how it is written.</param>
    /// <param name="written">
    /// How the policy to remove is written; <see langword="null"/> to remove whatever is at <paramref name="index"/>. When
    /// the policy at <paramref name="index"/> is written another way, the first one written this way is removed.
    /// </param>
    /// <returns>How it ended, with the policies before and now.</returns>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read, locked or saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration file is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>), or ignores the user's file (<see cref="CodeAltaConfigOptions.IgnoreUserConfig"/>).</exception>
    public SessionArchivePolicyEdit RemoveGlobalSessionArchivePolicy(int index, CodeAltaSessionArchivePolicyDocument? written = null)
        => RemoveSessionArchivePolicy(_options.ConfigPath, index, written, null);

    /// <summary>
    /// Removes one archive policy of the user's configuration file, as
    /// <see cref="RemoveGlobalSessionArchivePolicy(int, CodeAltaSessionArchivePolicyDocument?)"/> does, and says so to
    /// <paramref name="saved"/> while the file is still locked (see <see cref="AddGlobalSessionArchivePolicy(SessionArchivePolicy, Action{SessionArchivePolicyEdit})"/>).
    /// </summary>
    /// <param name="index">The place of the policy in the file, from 0; negative to find it by how it is written.</param>
    /// <param name="written">How the policy to remove is written; <see langword="null"/> to remove whatever is at <paramref name="index"/>.</param>
    /// <param name="saved">Called with the change once the file is saved, before another writer can change it; not called when nothing was written.</param>
    /// <returns>How it ended, with the policies before and now.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="saved"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read, locked or saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration file is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>), or ignores the user's file (<see cref="CodeAltaConfigOptions.IgnoreUserConfig"/>).</exception>
    public SessionArchivePolicyEdit RemoveGlobalSessionArchivePolicy(int index, CodeAltaSessionArchivePolicyDocument? written, Action<SessionArchivePolicyEdit> saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return RemoveSessionArchivePolicy(_options.ConfigPath, index, written, saved);
    }

    /// <summary>
    /// Removes one archive policy of the configuration file of a project, as <see cref="RemoveGlobalSessionArchivePolicy(int, CodeAltaSessionArchivePolicyDocument?)"/>
    /// does for the user's file.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <param name="index">The place of the policy in the file, from 0; negative to find it by how it is written.</param>
    /// <param name="written">How the policy to remove is written; <see langword="null"/> to remove whatever is at <paramref name="index"/>.</param>
    /// <returns>How it ended, with the policies before and now.</returns>
    /// <exception cref="ArgumentException"><paramref name="projectRoot"/> is empty.</exception>
    /// <exception cref="InvalidDataException">The configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration file cannot be read, locked or saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration file is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public SessionArchivePolicyEdit RemoveProjectSessionArchivePolicy(string projectRoot, int index, CodeAltaSessionArchivePolicyDocument? written = null)
        => RemoveSessionArchivePolicy(GetProjectConfigPath(projectRoot), index, written, null);

    private SessionArchivePolicyEdit AddSessionArchivePolicy(string path, SessionArchivePolicy policy, Action<SessionArchivePolicyEdit>? saved)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return EditSessionArchivePolicies(path, saved, (policies, before) =>
        {
            if (before.Any(entry => entry.Policy?.IsSameAs(policy) == true)) return (SessionArchivePolicyEdit.Exists, null);
            if (policies.Count >= SessionArchivePolicy.MaximumPolicies) return (SessionArchivePolicyEdit.Full, null);
            var added = policy.ToDocument();
            policies.Add(added);
            return (SessionArchivePolicyEdit.Ok, added);
        });
    }

    private SessionArchivePolicyEdit RemoveSessionArchivePolicy(string path, int index, CodeAltaSessionArchivePolicyDocument? written, Action<SessionArchivePolicyEdit>? saved)
        => EditSessionArchivePolicies(path, saved, (policies, _) =>
        {
            var at = index >= 0 && index < policies.Count && (written is null || SessionArchivePolicy.AreWrittenTheSame(policies[index], written))
                ? index
                : written is null ? -1 : policies.FindIndex(candidate => SessionArchivePolicy.AreWrittenTheSame(candidate, written));
            if (at < 0) return (SessionArchivePolicyEdit.NotFound, null);
            var removed = policies[at];
            policies.RemoveAt(at);
            return (SessionArchivePolicyEdit.Ok, removed);
        });

    // One change of the policies of a file, under the lock of the file: the policies are read, changed and saved with no
    // other writer between.
    private SessionArchivePolicyEdit EditSessionArchivePolicies(string path, Action<SessionArchivePolicyEdit>? saved,
        Func<List<CodeAltaSessionArchivePolicyDocument>, IReadOnlyList<SessionArchivePolicyEntry>, (string Status, CodeAltaSessionArchivePolicyDocument? Changed)> edit)
    {
        ThrowIfReadOnly();
        if (IsGlobalConfigPath(path)) ThrowIfUserConfigIgnored();
        using var writing = ConfigFileLock.Acquire(path);
        var document = LoadDocument(path);
        NormalizeDocument(document);
        var policies = (document.Sessions?.ArchivePolicies ?? []).Select(static policy => policy ?? new CodeAltaSessionArchivePolicyDocument()).ToList();
        var before = SessionArchivePolicy.ReadEntries(policies);
        var (status, changed) = edit(policies, before);
        if (changed is null) return new(status, before, before, null);
        document.Sessions ??= new CodeAltaSessionSettingsDocument();
        // An empty list is not written: the table goes with it when it holds nothing else.
        document.Sessions.ArchivePolicies = policies;
        Save(path, document);
        var done = new SessionArchivePolicyEdit(status, before, SessionArchivePolicy.ReadEntries(policies), changed);
        // Still under the lock of the file: the next writer, of this process or another, has not read it yet.
        saved?.Invoke(done);
        return done;
    }

    /// <summary>
    /// Persists how a session nobody named is titled, in the user's configuration file. The default is not written.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalSessionTitleMode(CodeAlta.Agent.AgentSessionTitleMode mode)
    {
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Sessions ??= new CodeAltaSessionSettingsDocument();
        // The default is not written: an empty table is removed when the document is saved.
        document.Sessions.Title = mode == CodeAlta.Agent.AgentSessionTitles.DefaultMode ? null : CodeAlta.Agent.AgentSessionTitles.NameOf(mode);
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Reads whether the model of a session the user writes in suggests the next prompt at the end of each turn, from
    /// the user's configuration file (<c>[sessions] prompt_suggestions</c>).
    /// </summary>
    /// <returns>The choice; true when the file says nothing or cannot be read.</returns>
    public bool LoadGlobalPromptSuggestions()
    {
        try
        {
            return ReadSharedGlobalDocument().Sessions?.PromptSuggestions != false;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return true;
        }
    }

    /// <summary>
    /// Persists whether the model of a session the user writes in suggests the next prompt at the end of each turn.
    /// The default (true) is not written.
    /// </summary>
    /// <param name="enabled">The choice.</param>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalPromptSuggestions(bool enabled)
    {
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Sessions ??= new CodeAltaSessionSettingsDocument();
        document.Sessions.PromptSuggestions = enabled ? null : false;
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Reads whether the window lists the Claude Code conversations started in VS Code or a terminal that no session
    /// continues, from the user's configuration file (<c>[sessions] claude_code_conversations</c>).
    /// </summary>
    /// <returns>The choice; true when the file says nothing or cannot be read.</returns>
    public bool LoadGlobalClaudeCodeConversations()
    {
        try
        {
            return ReadSharedGlobalDocument().Sessions?.ClaudeCodeConversations != false;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return true;
        }
    }

    /// <summary>
    /// Persists whether the window lists the Claude Code conversations started in VS Code or a terminal that no session
    /// continues. The default (true) is not written.
    /// </summary>
    /// <param name="enabled">The choice.</param>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalClaudeCodeConversations(bool enabled)
    {
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Sessions ??= new CodeAltaSessionSettingsDocument();
        document.Sessions.ClaudeCodeConversations = enabled ? null : false;
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Reads whether the user reviews the changes of every session before an agent commits them, from the user's
    /// configuration file (<c>[review] before_commit</c>).
    /// </summary>
    /// <returns>The choice; false when the file says nothing or cannot be read.</returns>
    public bool LoadGlobalReviewBeforeCommit()
    {
        try
        {
            return ReadSharedGlobalDocument().Review?.BeforeCommit == true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return false;
        }
    }

    /// <summary>
    /// Persists whether the user reviews the changes of every session before an agent commits them. The default
    /// (false) is not written.
    /// </summary>
    /// <param name="beforeCommit">The choice.</param>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalReviewBeforeCommit(bool beforeCommit)
    {
        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Review = beforeCommit ? new CodeAltaReviewSettingsDocument { BeforeCommit = true } : null;
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Reads whether a project's configuration makes its sessions confidential (<c>[privacy] pseudonymize = true</c>), its
    /// repository's under its own for a sub-project.
    /// </summary>
    /// <param name="projectRoot">The folder of the project; null or empty for a session without a project.</param>
    /// <returns>True when the project turns it on; false when it says nothing or its file cannot be read.</returns>
    public bool IsProjectPseudonymized(string? projectRoot) => ReadProjectPseudonymized(projectRoot) == true;

    /// <summary>
    /// Reads whether a project's configuration makes its sessions confidential, as <see cref="IsProjectPseudonymized"/>
    /// does, for what must not take a file that cannot be read for a project that says nothing: what decides whether a
    /// session sends as it is.
    /// </summary>
    /// <param name="projectRoot">The folder of the project; null or empty for a session without a project.</param>
    /// <returns>True when the project turns it on, false when it says nothing, <see langword="null"/> when its file cannot be read.</returns>
    public bool? ReadProjectPseudonymized(string? projectRoot) => ReadProjectPseudonymized(projectRoot, out _);

    /// <summary>Reads whether a project's configuration makes its sessions confidential, and why it cannot be told.</summary>
    /// <param name="projectRoot">The folder of the project; null or empty for a session without a project.</param>
    /// <param name="unreadable">
    /// What kept a configuration file from being read, with its path, when the answer is <see langword="null"/>;
    /// otherwise <see langword="null"/>.
    /// </param>
    /// <returns>True when the project turns it on, false when it says nothing, <see langword="null"/> when a file cannot be read.</returns>
    public bool? ReadProjectPseudonymized(string? projectRoot, out string? unreadable)
    {
        unreadable = null;
        if (string.IsNullOrWhiteSpace(projectRoot)) return false;
        try
        {
            return ReadEffectiveProjectDocument(projectRoot).Privacy?.Pseudonymize == true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            unreadable = exception.Message;
            return null;
        }
    }

    /// <summary>
    /// Persists whether a project is secure: its sessions are confidential. It is written in the project's own file;
    /// false removes it.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <param name="pseudonymize">The choice.</param>
    /// <exception cref="ArgumentException"><paramref name="projectRoot"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveProjectPseudonymize(string projectRoot, bool pseudonymize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ThrowIfReadOnly();
        var path = GetProjectConfigPath(projectRoot);
        using var writing = ConfigFileLock.Acquire(path);
        var document = LoadDocument(path);
        NormalizeDocument(document);
        document.Privacy = pseudonymize ? new CodeAltaPrivacySettingsDocument { Pseudonymize = true } : null;
        Save(path, document);
    }

    /// <summary>
    /// Reads whether agents end the message of their commits with the <c>Co-authored-by</c> line of CodeAlta, from the
    /// user's configuration file (<c>[commits] co_author</c>).
    /// </summary>
    /// <returns>The choice; true when the file says nothing or cannot be read.</returns>
    public bool LoadGlobalCommitCoAuthor() => LoadGlobalAttributionSettings().CoAuthor;

    /// <summary>
    /// Persists whether agents end the message of their commits with the <c>Co-authored-by</c> line of CodeAlta; the
    /// trailer the user wrote stays. The default (true) is not written.
    /// </summary>
    /// <param name="coAuthor">The choice.</param>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalCommitCoAuthor(bool coAuthor)
        => UpdateGlobal(() => SaveGlobalAttributionSettings(LoadGlobalAttributionSettings() with { CoAuthor = coAuthor }));

    /// <summary>
    /// Reads how agents say that CodeAlta took part in what they write, from the user's configuration file: the
    /// trailer of their commits (<c>[commits]</c>) and the instruction about the texts they write in an external system
    /// (<c>[external_writing]</c>).
    /// </summary>
    /// <returns>
    /// The choices; <see cref="AttributionSettings.Default"/> when the file says nothing or cannot be read, and the
    /// text of CodeAlta in the place of one that is not valid.
    /// </returns>
    public AttributionSettings LoadGlobalAttributionSettings()
    {
        CodeAltaConfigDocument document;
        try
        {
            document = ReadSharedGlobalDocument();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return AttributionSettings.Default;
        }

        return AttributionSettings.FromValues(document.Commits?.CoAuthor, document.Commits?.CoAuthorTrailer,
            document.ExternalWriting?.Attribution, document.ExternalWriting?.Instruction).Sanitized();
    }

    /// <summary>
    /// Reads global project instruction processing settings (<c>[instructions]</c>) from the user's configuration file.
    /// </summary>
    public InstructionSettings LoadGlobalInstructionSettings()
    {
        try
        {
            var document = ReadSharedGlobalDocument();
            var settings = InstructionSettings.FromDocument(document.Instructions);
            return document.OtherTools?.Claude?.Instructions is { } enabled ? settings with { IncludeClaudeUserFile = enabled } : settings;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return InstructionSettings.Default;
        }
    }

    /// <summary>Reads global CodeAlta Memory settings (<c>[memory]</c>) from the user's configuration file (fails closed if unreadable).</summary>
    public Memory.MemorySettings LoadGlobalMemorySettings()
    {
        try
        {
            return Memory.MemorySettings.FromDocument(ReadSharedGlobalDocument().Memory);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return Memory.MemorySettings.Default with { Enabled = false };
        }
    }

    /// <summary>Saves global CodeAlta Memory settings (<c>[memory]</c>) to the user's configuration file.</summary>
    public void SaveGlobalMemorySettings(Memory.MemorySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfReadOnly();
        UpdateGlobal(() =>
        {
            using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
            var document = LoadDocument(_options.ConfigPath);
            NormalizeDocument(document);
            document.Memory = settings.ToDocument();
            SaveDocument(_options.ConfigPath, document);
        });
    }

    /// <summary>Returns whether a project's own <c>.alta/config.toml</c> explicitly disables memory (<c>[memory] enabled = false</c>) or is unreadable (fail-closed).</summary>
    public bool IsProjectMemoryDisabled(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return false;
        try
        {
            return ReadEffectiveProjectDocument(projectRoot).Memory?.Enabled == false;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return true;
        }
    }

    /// <summary>
    /// Persists how agents say that CodeAlta took part in what they write. The defaults are not written: a switch
    /// that is on, a text that is empty or the one of CodeAlta.
    /// </summary>
    /// <param name="settings">The choices; an empty text is the one of CodeAlta.</param>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
    /// <exception cref="ArgumentException">The trailer or the instruction is not valid; the message says why.</exception>
    /// <exception cref="InvalidDataException">The existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalAttributionSettings(AttributionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings = AttributionSettings.FromValues(settings.CoAuthor, settings.CoAuthorTrailer, settings.ExternalWriting, settings.ExternalWritingInstruction);
        if (settings.Problem() is { } error)
        {
            throw new ArgumentException(error, nameof(settings));
        }

        ThrowIfReadOnly();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        document.Commits = new CodeAltaCommitSettingsDocument { CoAuthor = settings.CoAuthor ? null : false, CoAuthorTrailer = settings.CoAuthorTrailer };
        document.ExternalWriting = new CodeAltaExternalWritingSettingsDocument { Attribution = settings.ExternalWriting ? null : false, Instruction = settings.ExternalWritingInstruction };
        Save(_options.ConfigPath, document);
    }

    /// <summary>Reads the id of this instance (<c>[instance] id</c>) from the user's configuration, normalized.</summary>
    /// <returns>The id; null when the configuration has none.</returns>
    /// <exception cref="InvalidDataException">The configuration is invalid, or its id is one that <see cref="InstanceIds.GetError"/> refuses.</exception>
    /// <exception cref="IOException">The configuration cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public string? LoadGlobalInstanceId() => ValidInstanceId(ReadSharedGlobalDocument());

    /// <summary>Reads the id of this instance (<c>[instance] id</c>) as the configuration has it, valid or not.</summary>
    /// <returns>The text of the id; null when the configuration has none.</returns>
    /// <exception cref="InvalidDataException">The configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public string? LoadGlobalInstanceIdText() => ReadSharedGlobalDocument().Instance?.Id;

    /// <summary>
    /// Reads the id of this instance, and makes one up and saves it when the file has none.
    /// Two processes that do it at once save one id: the second reads the one of the first under the lock of the file.
    /// </summary>
    /// <remarks>
    /// An id that is there but not valid is never replaced: a new one would make what the instance holds under its id
    /// (such as git locks) look like the work of another instance. The user corrects it.
    /// </remarks>
    /// <returns>The id, normalized.</returns>
    /// <exception cref="InvalidDataException">The configuration is invalid, or its id is one that <see cref="InstanceIds.GetError"/> refuses.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>), or ignores the user's file (<see cref="CodeAltaConfigOptions.IgnoreUserConfig"/>).</exception>
    public string LoadOrCreateGlobalInstanceId()
    {
        if (LoadGlobalInstanceId() is { } known) return known;
        ThrowIfReadOnly();
        ThrowIfUserConfigIgnored();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        if (ValidInstanceId(document) is { } saved) return saved;
        var id = InstanceIds.Create();
        NormalizeDocument(document);
        document.Instance = new CodeAltaInstanceSettingsDocument { Id = id };
        Save(_options.ConfigPath, document);
        return id;
    }

    /// <summary>Saves the id of this instance (<c>[instance] id</c>) to the user's configuration.</summary>
    /// <param name="id">The id; it is trimmed and put in lowercase.</param>
    /// <exception cref="ArgumentException">The id is not valid; the message says why.</exception>
    /// <exception cref="InvalidDataException">The existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>), or ignores the user's file (<see cref="CodeAltaConfigOptions.IgnoreUserConfig"/>).</exception>
    public void SaveGlobalInstanceId(string id)
    {
        if (InstanceIds.GetError(id) is { } error) throw new ArgumentException(error, nameof(id));
        ThrowIfReadOnly();
        ThrowIfUserConfigIgnored();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        (document.Instance ??= new CodeAltaInstanceSettingsDocument()).Id = InstanceIds.Normalize(id);
        Save(_options.ConfigPath, document);
    }

    // The id of the document, normalized; null when it has none. One that is there but not valid is an error to correct.
    private string? ValidInstanceId(CodeAltaConfigDocument document)
    {
        var text = document.Instance?.Id;
        if (InstanceIds.Normalize(text) is not { } id) return null;
        if (InstanceIds.GetError(id) is not { } error) return id;
        throw new InvalidDataException(
            $"The instance id '{text}' of the CodeAlta configuration ('{_options.ConfigPath}') cannot be used: {error} " +
            "Correct it in Settings › General › This instance, or edit [instance] id in that file.");
    }

    /// <summary>Saves global storage choices, omitting default fields and retaining unknown TOML settings.</summary>
    /// <exception cref="ArgumentNullException">The settings or retention is null.</exception>
    /// <exception cref="InvalidDataException">The duration or existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalStorageSettings(Storage.StorageSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(settings.SessionRetention);
        ThrowIfReadOnly();
        if (settings.SessionRetention.GetValidationError() is { } error) throw new InvalidDataException(error);
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        document.Storage = new CodeAltaStorageSettingsDocument
        {
            ClearScratchpadOnStartup = settings.ClearScratchpadOnStartup,
            SessionRetention = new CodeAltaSessionRetentionSettingsDocument
            {
                Enabled = settings.SessionRetention.Enabled,
                Amount = settings.SessionRetention.Amount,
                Unit = settings.SessionRetention.Unit,
            },
        };
        Save(_options.ConfigPath, document);
    }

    /// <summary>Saves the global choices for search. Defaults are not written.</summary>
    /// <param name="settings">The choices.</param>
    /// <exception cref="ArgumentNullException">The settings are null.</exception>
    /// <exception cref="InvalidDataException">The model, the mode or the existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalSearchSettings(Search.SearchSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfReadOnly();
        if ((Search.SearchSettings.GetModelError(settings.Model) ?? Search.SearchSettings.GetPromptCatalogError(settings.PromptCatalog)
            ?? Search.SearchSettings.GetParallelismError(settings.Parallelism) ?? settings.GetBudgetError()) is { } error) throw new InvalidDataException(error);
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        document.Search = new CodeAltaSearchSettingsDocument
        {
            Enabled = settings.Enabled, Sessions = settings.Sessions, Semantic = settings.Semantic, Model = settings.Model, PromptCatalog = settings.PromptCatalog,
            ExcludedProjects = [.. Search.SearchSettings.Normalize(settings.ExcludedProjects)],
            ExcludedSpaces = [.. Search.SearchSettings.Normalize(settings.ExcludedSpaces)],
            MeaningOffer = settings.MeaningOffer,
            Parallelism = settings.Parallelism,
            PromptCatalogBudgetPercent = settings.PromptCatalogBudgetPercent,
            PromptCatalogMinChars = settings.PromptCatalogMinChars,
            PromptCatalogMaxChars = settings.PromptCatalogMaxChars,
        };
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Reads what the application writes to its log (<c>[logging]</c>). A file that is missing or cannot be read gives
    /// the defaults, and a value that is not understood is ignored: the log must work whatever the file says.
    /// </summary>
    /// <returns>The settings.</returns>
    public Logging.LoggingSettings LoadGlobalLoggingSettings()
    {
        try
        {
            return Logging.LoggingSettings.Read(ReadSharedGlobalDocument().Logging);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            return Logging.LoggingSettings.Default;
        }
    }

    /// <summary>Saves what the application writes to its log (<c>[logging]</c>). The defaults are not written.</summary>
    /// <param name="settings">The settings.</param>
    /// <exception cref="ArgumentNullException">The settings are null.</exception>
    /// <exception cref="ArgumentException">A level or a feature of the settings is not one the log knows.</exception>
    /// <exception cref="InvalidDataException">The existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalLoggingSettings(Logging.LoggingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfReadOnly();
        var table = settings.ToDocument();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        document.Logging = table;
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Reads the proxy of CodeAlta (<c>[network.proxy]</c>). A file that is missing gives the defaults: as the system says.
    /// </summary>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidDataException">The table, or the configuration, is not valid.</exception>
    /// <exception cref="IOException">The configuration cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public Network.ProxySettings LoadGlobalProxySettings()
        => Network.ProxySettings.Read(ReadSharedGlobalDocument().Network?.Proxy);

    /// <summary>
    /// Reads the proxy of CodeAlta (<c>[network.proxy]</c>) at the start of an application, which starts whatever the file
    /// says: a configuration that cannot be read gives the defaults (as the system says), and the reason.
    /// </summary>
    /// <param name="settings">The settings, or the defaults when they cannot be read.</param>
    /// <param name="error">Why they could not be read, or null.</param>
    /// <returns>True when the settings were read.</returns>
    public bool TryLoadGlobalProxySettings(out Network.ProxySettings settings, out string? error)
    {
        try
        {
            settings = LoadGlobalProxySettings();
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            settings = Network.ProxySettings.Default;
            error = exception.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>Saves the proxy of CodeAlta (<c>[network.proxy]</c>). The defaults are not written.</summary>
    /// <param name="settings">The settings.</param>
    /// <exception cref="ArgumentNullException">The settings are null.</exception>
    /// <exception cref="ArgumentException">The settings are not valid (<see cref="Network.ProxySettings.GetError"/>).</exception>
    /// <exception cref="InvalidDataException">The existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalProxySettings(Network.ProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfReadOnly();
        var table = settings.ToDocument();
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        document.Network = table is null ? null : new CodeAltaNetworkSettingsDocument { Proxy = table };
        Save(_options.ConfigPath, document);
    }

    /// <summary>Saves the global choices for speech to prompt. Defaults are not written.</summary>
    /// <exception cref="ArgumentNullException">The settings are null.</exception>
    /// <exception cref="InvalidDataException">The model or the existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).</exception>
    public void SaveGlobalSpeechSettings(Speech.SpeechSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfReadOnly();
        if ((Speech.SpeechSettings.GetModelError(settings.Model) ?? Speech.SpeechSettings.GetSendError(settings.Send)) is { } error) throw new InvalidDataException(error);
        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        document.Speech = new CodeAltaSpeechSettingsDocument { Enabled = settings.Enabled, Model = settings.Model, Send = settings.Send };
        Save(_options.ConfigPath, document);
    }

    /// <summary>
    /// Loads globally configured provider definitions.
    /// </summary>
    /// <param name="includeDisabled"><see langword="true"/> to include disabled definitions.</param>
    /// <returns>The configured provider definitions.</returns>
    public IReadOnlyList<CodeAltaProviderDocument> LoadGlobalProviderDefinitions(bool includeDisabled = false)
    {
        var document = LoadGlobal();
        NormalizeDocument(document);
        var definitions = (document.Providers ?? new Dictionary<string, CodeAltaProviderDocument>(StringComparer.OrdinalIgnoreCase))
            .Values
            .Select(CloneProviderDefinition)
            .ToDictionary(
                static definition => definition.ProviderKey,
                static definition => definition,
                StringComparer.OrdinalIgnoreCase);

        foreach (var definition in definitions.Values)
        {
            CompleteAndValidateProviderDefinition(definition);
        }

        return definitions.Values
            .Where(definition => includeDisabled || definition.Enabled != false)
            .OrderBy(static definition => definition.DisplayName ?? definition.ProviderKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Edits the provider definitions of the global file without filling in defaults or applying overlays. Disabled
    /// providers are included; the sections of types this version does not know are left alone.
    /// </summary>
    /// <param name="edit">
    /// Changes the definitions synchronously while the file is locked. Return <see langword="true"/> to save the list,
    /// or <see langword="false"/> to skip saving it.
    /// </param>
    /// <param name="expectedRevision">
    /// The revision of the text the editor read (see <see cref="GetGlobalConfigRevision"/>), or <see langword="null"/> not to check it.
    /// </param>
    /// <returns><see langword="false"/> if the revision did not match and the edit did not run; otherwise <see langword="true"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="edit"/> is null.</exception>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed.</exception>
    /// <exception cref="IOException">The configuration cannot be read, locked or saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">A definition is invalid or uses an unknown provider's key, or the store is read-only.</exception>
    public bool UpdateGlobalProviderDefinitions(Func<List<CodeAltaProviderDocument>, bool> edit, string? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var matched = false;
        UpdateGlobal(() =>
        {
            if (expectedRevision is not null && !string.Equals(expectedRevision, GetGlobalConfigRevision(LoadGlobalConfigContent()), StringComparison.Ordinal))
                return;

            var document = LoadDocument(_options.ConfigPath);
            var definitions = document.Providers?.Values.ToList() ?? [];
            if (edit(definitions)) SaveGlobalProviderDefinitions(document, definitions);
            matched = true;
        });
        return matched;
    }

    /// <summary>
    /// Saves the complete set of global provider definitions. The providers of the file whose type this version
    /// does not know are not part of that set: their sections stay as they are. To edit an existing set, use
    /// <see cref="UpdateGlobalProviderDefinitions"/> instead.
    /// </summary>
    /// <param name="definitions">The provider definitions to persist.</param>
    /// <exception cref="ArgumentNullException"><paramref name="definitions"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// A definition is not valid, has the key of a provider whose type this version does not know, or the store is
    /// read-only (<see cref="CodeAltaConfigOptions.ReadOnly"/>).
    /// </exception>
    public void SaveGlobalProviderDefinitions(IEnumerable<CodeAltaProviderDocument> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ThrowIfReadOnly();

        using var writing = ConfigFileLock.Acquire(_options.ConfigPath);
        var document = LoadDocument(_options.ConfigPath);
        NormalizeDocument(document);
        SaveGlobalProviderDefinitions(document, definitions);
    }

    private void SaveGlobalProviderDefinitions(CodeAltaConfigDocument document, IEnumerable<CodeAltaProviderDocument> definitions)
    {
        var normalizedDefinitions = definitions
            .Select(CloneProviderDefinition)
            .Select(static definition =>
            {
                definition.ProviderKey = NormalizeProviderKey(definition.ProviderKey) ?? string.Empty;
                return definition;
            })
            .Where(static definition => !string.IsNullOrWhiteSpace(definition.ProviderKey))
            .ToDictionary(
                static definition => definition.ProviderKey,
                static definition => definition,
                StringComparer.OrdinalIgnoreCase);

        // Saving under the key of a provider of a newer version would write into that provider's section.
        if (normalizedDefinitions.Keys.FirstOrDefault(key => IsUnsupported(document.UnsupportedProviders, key)) is { } taken)
        {
            throw new InvalidOperationException(
                $"providers.{taken} is in the configuration with a type this version of CodeAlta does not know: use another key.");
        }

        foreach (var definition in normalizedDefinitions.Values)
        {
            NormalizeProviderEntry(definition.ProviderKey, definition);
            ValidateProviderCredentialsForSave(definition);
        }

        document.Providers = normalizedDefinitions.Count == 0
            ? null
            : normalizedDefinitions;

        // A default that names a provider of a newer version is that version's choice: it stays in the file.
        var defaultProvider = NormalizeProviderKey(document.Chat?.DefaultProvider);
        if (!string.IsNullOrWhiteSpace(defaultProvider) &&
            !IsUnsupported(document.UnsupportedProviders, defaultProvider) &&
            !LoadEnabledProviderKeys(normalizedDefinitions.Values).Contains(defaultProvider))
        {
            document.Chat ??= new CodeAltaChatSettingsDocument();
            document.Chat.DefaultProvider = LoadEnabledProviderKeys(normalizedDefinitions.Values).FirstOrDefault();
        }

        Save(_options.ConfigPath, document);
    }

    internal static AgentReasoningEffort? ParseReasoningEffort(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "none" => AgentReasoningEffort.None,
            "minimal" => AgentReasoningEffort.Minimal,
            "low" => AgentReasoningEffort.Low,
            "medium" => AgentReasoningEffort.Medium,
            "high" => AgentReasoningEffort.High,
            "xhigh" => AgentReasoningEffort.XHigh,
            "max" => AgentReasoningEffort.Max,
            "persistent" => AgentReasoningEffort.Persistent,
            _ => null,
        };
    }

    internal static string? FormatReasoningEffort(AgentReasoningEffort? effort)
    {
        return effort switch
        {
            null => null,
            AgentReasoningEffort.None => "none",
            AgentReasoningEffort.Minimal => "minimal",
            AgentReasoningEffort.Low => "low",
            AgentReasoningEffort.Medium => "medium",
            AgentReasoningEffort.High => "high",
            AgentReasoningEffort.XHigh => "xhigh",
            AgentReasoningEffort.Max => "max",
            AgentReasoningEffort.Persistent => "persistent",
            _ => null,
        };
    }

    internal static CodeAltaProviderPreference ResolveProviderPreference(
        CodeAltaConfigDocument global,
        CodeAltaConfigDocument? project,
        string providerKey)
    {
        ArgumentNullException.ThrowIfNull(global);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);

        return MergeProviderPreference(
            GetProviderSettings(global, providerKey),
            project is null ? null : GetProviderSettings(project, providerKey));
    }

    internal static CodeAltaProviderDocument? GetProviderSettings(CodeAltaConfigDocument document, string providerKey)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);

        var normalizedProviderKey = NormalizeProviderKey(providerKey);
        if (normalizedProviderKey is null)
        {
            return null;
        }

        if (document.Providers?.TryGetValue(normalizedProviderKey, out var settings) == true)
        {
            return settings;
        }

        return null;
    }

    private static CodeAltaProviderPreference MergeProviderPreference(
        CodeAltaProviderDocument? global,
        CodeAltaProviderDocument? project)
    {
        var model = NormalizeModel(project?.Model) ?? NormalizeModel(global?.Model);
        var reasoning = ParseReasoningEffort(project?.ReasoningEffort) ?? ParseReasoningEffort(global?.ReasoningEffort);
        return new CodeAltaProviderPreference(model, reasoning);
    }

    private static string? NormalizeModel(string? model)
        => string.IsNullOrWhiteSpace(model) ? null : model.Trim();

    private static string GetProjectConfigPath(string projectRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        return Path.Combine(projectRoot, ".alta", "config.toml");
    }

    // The document of a file read and parsed now, not kept: what a save reads under the lock of the file before it
    // changes it, so that it never works from what another writer replaced.
    private static CodeAltaConfigDocument LoadDocument(string path)
    {
        return SharedTextFile.TryReadAllText(path) is { } content ? ParseLoadedContent(path, content) : new CodeAltaConfigDocument();
    }

    // A document the caller owns: a copy of the one this store keeps for the file.
    private CodeAltaConfigDocument LoadOwnedDocument(string path)
        => ConfigFileExists(path)
            ? CodeAltaConfigDocumentCopy.Copy(_documents.Read(path, ParseFile))
            : new CodeAltaConfigDocument();

    // The document of a file as it is now, shared by the reads of this store: what reads it never changes it and never
    // hands out a part of it that can be changed.
    private CodeAltaConfigDocument ReadSharedDocument(string path)
        => ConfigFileExists(path) ? _documents.Read(path, ParseFile) : new CodeAltaConfigDocument();

    // Whether a configuration file is there. Unlike File.Exists, a file whose presence cannot be established (access
    // denied to it or to its folder, an error of the disk) is not taken for an absent one: the caller gets the error,
    // which names the path. Only a file or a folder that is not there says "no configuration".
    private static bool ConfigFileExists(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) == 0;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private CodeAltaConfigDocument ReadSharedProjectDocument(string? projectRoot)
        => string.IsNullOrWhiteSpace(projectRoot) ? new CodeAltaConfigDocument() : ReadSharedDocument(GetProjectConfigPath(projectRoot));

    private static CodeAltaConfigDocument ParseLoadedContent(string path, string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new CodeAltaConfigDocument();
        }

        try
        {
            return ParseDocument(content, path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or IOException or TomlException)
        {
            throw new InvalidDataException($"Failed to parse CodeAlta config '{path}'.", ex);
        }
    }

    // Saves a document and forgets what the store kept of the files.
    private void Save(string path, CodeAltaConfigDocument document)
    {
        try
        {
            SaveDocument(path, document);
        }
        finally
        {
            Written();
        }
    }

    // After each write of the store, also one that failed half way: the next read reads the files again.
    private void Written()
    {
        _documents.Invalidate();
        _globalDocuments.Invalidate();
        _assignments.Invalidate();
        _inheritedTexts.Invalidate();
    }

    private static CodeAltaConfigDocument ParseDocument(string content, string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new CodeAltaConfigDocument();
        }

        ThrowIfLegacyConfigShapeDetected(content, sourcePath);
        var options = string.IsNullOrWhiteSpace(sourcePath)
            ? TomlSerializerOptions.Default
            : TomlSerializerOptions.Default with { SourceName = sourcePath };
        var document = TomlSerializer.Deserialize<CodeAltaConfigDocument>(content, options)
            ?? new CodeAltaConfigDocument();
        NormalizeDocument(document);
        return document;
    }

    private static void ValidateGlobalDocument(CodeAltaConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        NormalizeDocument(document);
        _ = Storage.StorageSettings.Read(document.Storage);
        _ = Speech.SpeechSettings.Read(document.Speech);
        _ = Network.ProxySettings.Read(document.Network?.Proxy);
        _ = Search.SearchSettings.Read(document.Search, validateBudget: true);
        _ = ModelTiers.ModelSettings.Read(document.Models);
        _ = AttributionSettings.Read(document.Commits, document.ExternalWriting);
        var definitions = (document.Providers ?? new Dictionary<string, CodeAltaProviderDocument>(StringComparer.OrdinalIgnoreCase))
            .Values
            .Select(CloneProviderDefinition)
            .ToDictionary(
                static definition => definition.ProviderKey,
                static definition => definition,
                StringComparer.OrdinalIgnoreCase);

        foreach (var definition in definitions.Values)
        {
            CompleteAndValidateProviderDefinition(definition);
        }
    }

    private static bool IsConfigLoadException(Exception ex)
        => ex is InvalidOperationException or FormatException or InvalidDataException or IOException or TomlException;

    private static CodeAltaConfigValidationResult CreateValidationFailure(Exception exception)
    {
        var tomlException = FindTomlException(exception);
        var message = exception.GetBaseException().Message;
        if (tomlException is not null)
        {
            message = tomlException.Message;
        }

        return new CodeAltaConfigValidationResult(
            IsValid: false,
            Message: message,
            Line: tomlException?.Line,
            Column: tomlException?.Column);
    }

    private static TomlException? FindTomlException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            if (current is TomlException tomlException)
            {
                return tomlException;
            }
        }

        return null;
    }

    private static void SaveDocument(string path, CodeAltaConfigDocument document)
    {
        NormalizeDocument(document);
        var existing = SharedTextFile.TryReadAllText(path) ?? string.Empty;
        var content = string.IsNullOrWhiteSpace(existing)
            ? TomlSerializer.Serialize(document)
            : MergeIntoExistingContent(existing, document, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SharedTextFile.WriteAllText(path, content);
    }

    // The typed document models only part of the file. Everything else (settings a plugin reads itself, such as
    // the MCP policy under [plugins.mcp], ignored legacy tables, settings of another version) must survive a save,
    // so the typed changes are applied to the file's own table model instead of replacing the file.
    private static string MergeIntoExistingContent(string existing, CodeAltaConfigDocument document, string path)
    {
        var options = TomlSerializerOptions.Default with
        {
            SourceName = path,
            // Carries the end-of-line comments of the settings that stay in place; ConfigComments puts back the others.
            MetadataStore = new TomlMetadataStore(),
            NewLine = existing.Contains("\r\n", StringComparison.Ordinal) ? TomlNewLineKind.CrLf : TomlNewLineKind.Lf,
        };
        TomlTable root;
        TomlTable modeled;
        IReadOnlyList<CodeAltaUnsupportedProvider> unsupported;
        try
        {
            root = TomlSerializer.Deserialize<TomlTable>(existing, options) ?? new TomlTable();
            // The file as the typed document reads it, before any normalization: its keys are the modeled ones.
            var read = TomlSerializer.Deserialize<CodeAltaConfigDocument>(
                existing, TomlSerializerOptions.Default with { SourceName = path }) ?? new CodeAltaConfigDocument();
            modeled = ToTable(read);
            unsupported = [.. FindUnsupportedProviders(read).Select(static entry => entry.Provider)];
        }
        catch (Exception ex) when (IsConfigLoadException(ex))
        {
            throw new InvalidDataException($"Failed to parse CodeAlta config '{path}'.", ex);
        }

        var updated = ToTable(document);
        // The providers this version does not know are not in the typed document: neither their modeled
        // settings nor their tables are taken as dropped.
        ForgetProviders(modeled, unsupported);
        ApplyModeledSettings(root, modeled, updated);
        RemoveDroppedProviders(root, updated, unsupported);
        return ConfigComments.Restore(existing, TomlSerializer.Serialize(root, options));
    }

    private static TomlTable ToTable(CodeAltaConfigDocument document)
    {
        var content = TomlSerializer.Serialize(document);
        return string.IsNullOrWhiteSpace(content)
            ? new TomlTable()
            : TomlSerializer.Deserialize<TomlTable>(content) ?? new TomlTable();
    }

    // Gives every modeled key its updated value, or removes it when the typed document dropped it,
    // and leaves every key the typed document does not model as it is.
    private static void ApplyModeledSettings(TomlTable target, TomlTable modeled, TomlTable updated)
    {
        foreach (var (key, value) in modeled)
        {
            if (FindKey(updated, key) is not null || !target.TryGetValue(key, out var existing))
            {
                continue;
            }

            if (value is TomlTable modeledTable && existing is TomlTable existingTable)
            {
                ApplyModeledSettings(existingTable, modeledTable, new TomlTable());
                if (existingTable.Count > 0)
                {
                    continue; // Unmodeled settings remain in the table.
                }
            }

            target.Remove(key);
        }

        foreach (var (key, value) in updated)
        {
            // Normalization may change the case of a provider or plugin key; the file keeps its spelling.
            var targetKey = FindKey(modeled, key) ?? key;
            if (value is TomlTable updatedTable &&
                target.TryGetValue(targetKey, out var existing) && existing is TomlTable existingTable)
            {
                var modeledTable = modeled.TryGetValue(targetKey, out var modeledValue) ? modeledValue as TomlTable : null;
                ApplyModeledSettings(existingTable, modeledTable ?? new TomlTable(), updatedTable);
            }
            else if (value is TomlTableArray updatedArray &&
                string.Equals(targetKey, "custom_tiers", StringComparison.OrdinalIgnoreCase) &&
                target.TryGetValue(targetKey, out var existingArrayValue) && existingArrayValue is TomlTableArray existingArray)
            {
                var modeledArray = modeled.TryGetValue(targetKey, out var modeledValue) ? modeledValue as TomlTableArray : null;
                target[targetKey] = MergeCustomTiersArray(existingArray, modeledArray, updatedArray);
            }
            else
            {
                target[targetKey] = value;
            }
        }
    }

    // Merges [[models.custom_tiers]] entries by normalized name in the updated order, preserving unmodeled per-entry keys.
    private static TomlTableArray MergeCustomTiersArray(TomlTableArray existing, TomlTableArray? modeled, TomlTableArray updated)
    {
        static string? TierNameOf(TomlTable table)
            => FindKey(table, "name") is { } nameKey && table.TryGetValue(nameKey, out var raw) && raw is string name
                && ModelTiers.ModelTier.TryParse(name, out var tier)
                ? tier.Name
                : null;

        var existingByName = new Dictionary<string, TomlTable>(StringComparer.Ordinal);
        foreach (var table in existing)
        {
            if (TierNameOf(table) is { } name) existingByName.TryAdd(name, table);
        }

        var modeledByName = new Dictionary<string, TomlTable>(StringComparer.Ordinal);
        if (modeled is not null)
        {
            foreach (var table in modeled)
            {
                if (TierNameOf(table) is { } name) modeledByName.TryAdd(name, table);
            }
        }

        var result = new TomlTableArray();
        foreach (var updatedTable in updated)
        {
            if (TierNameOf(updatedTable) is { } name && existingByName.TryGetValue(name, out var existingTable))
            {
                ApplyModeledSettings(existingTable, modeledByName.GetValueOrDefault(name) ?? new TomlTable(), updatedTable);
                result.Add(existingTable);
            }
            else
            {
                result.Add(updatedTable);
            }
        }

        return result;
    }

    // The settings this version models of a provider it does not know are not compared: they are not its to drop.
    private static void ForgetProviders(TomlTable modeled, IReadOnlyList<CodeAltaUnsupportedProvider> unsupported)
    {
        if (unsupported.Count == 0 || !modeled.TryGetValue("providers", out var value) || value is not TomlTable providers)
        {
            return;
        }

        foreach (var providerKey in providers.Keys.Where(key => IsUnsupported(unsupported, key)).ToArray())
        {
            providers.Remove(providerKey);
        }
    }

    private static bool IsUnsupported(IReadOnlyList<CodeAltaUnsupportedProvider> unsupported, string? providerKey)
        => NormalizeProviderKey(providerKey) is { } key
           && unsupported.Any(provider => string.Equals(provider.ProviderKey, key, StringComparison.OrdinalIgnoreCase));

    // A provider the typed document no longer has goes with its whole table: settings left behind
    // would bring it back as an incomplete definition on the next load. Not one this version does not know.
    private static void RemoveDroppedProviders(TomlTable root, TomlTable updated, IReadOnlyList<CodeAltaUnsupportedProvider> unsupported)
    {
        const string ProvidersKey = "providers";
        if (!root.TryGetValue(ProvidersKey, out var value) || value is not TomlTable providers)
        {
            return;
        }

        var kept = updated.TryGetValue(ProvidersKey, out var updatedValue) ? updatedValue as TomlTable : null;
        foreach (var providerKey in providers.Keys)
        {
            if ((kept is null || FindKey(kept, providerKey) is null) && !IsUnsupported(unsupported, providerKey))
            {
                providers.Remove(providerKey);
            }
        }

        if (kept is null && providers.Count == 0)
        {
            root.Remove(ProvidersKey);
        }
    }

    private static string? FindKey(TomlTable table, string key)
    {
        if (table.ContainsKey(key))
        {
            return key;
        }

        foreach (var pair in table)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Key;
            }
        }

        return null;
    }

    // Nothing is written when the file says nothing of the plugin: a file that does not exist is not created.
    private static bool RemovePluginEnabled(string path, CodeAltaConfigDocument document, string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        NormalizeDocument(document);
        var key = document.Plugins?.Keys.FirstOrDefault(key => string.Equals(key, pluginId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (key is null || document.Plugins![key].Enabled is null)
        {
            return false;
        }

        var plugin = document.Plugins[key];
        plugin.Enabled = null;
        if (plugin.Required is null)
        {
            document.Plugins.Remove(key);
            if (document.Plugins.Count == 0) document.Plugins = null;
        }

        SaveDocument(path, document);
        return true;
    }

    private static void SavePluginEnabled(string path, CodeAltaConfigDocument document, string pluginId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        NormalizeDocument(document);
        document.Plugins ??= new Dictionary<string, CodeAltaPluginSettingsDocument>(StringComparer.OrdinalIgnoreCase);
        document.Plugins.TryGetValue(pluginId.Trim(), out var existing);
        document.Plugins[pluginId.Trim()] = new CodeAltaPluginSettingsDocument { Enabled = enabled, Required = existing?.Required };
        SaveDocument(path, document);
    }

    private static void SaveDisabledSkillNames(string path, IEnumerable<string> skillNames)
    {
        ArgumentNullException.ThrowIfNull(skillNames);
        var disabled = NormalizeSkillConfigNameList(skillNames);
        using var writing = ConfigFileLock.Acquire(path);
        var content = SharedTextFile.TryReadAllText(path) ?? string.Empty;
        try
        {
            _ = ParseDocument(content, path);
        }
        catch (Exception ex) when (IsConfigLoadException(ex))
        {
            throw new InvalidDataException($"Failed to parse CodeAlta config '{path}'.", ex);
        }
        var updated = Skills.SkillConfigSyntax.UpdateDisabledNames(content, disabled ?? []);
        // Validate the edited document before writing; this remains ordinary config-owner persistence,
        // not a multi-file transaction or external-writer compare-and-swap.
        _ = ParseDocument(updated, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SharedTextFile.WriteAllText(path, updated);
    }

    // The disabled names of a document as the store keeps it: it was normalized when it was parsed, which a second
    // normalization would not change, so it is only read.
    private static IReadOnlySet<string> ReadDisabledSkillNames(CodeAltaConfigDocument document)
        => document.Skills?.Disabled is { Count: > 0 } disabled
            ? new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlySet<string> LoadDisabledSkillNames(CodeAltaConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        NormalizeDocument(document);
        return document.Skills?.Disabled is { Count: > 0 } disabled
            ? new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private static void SetSkillEnabled(HashSet<string> disabled, string skillName, bool enabled)
    {
        if (enabled)
        {
            disabled.Remove(skillName);
        }
        else
        {
            disabled.Add(skillName);
        }
    }

    private static void NormalizeDocument(CodeAltaConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (document.Chat is not null)
        {
            document.Chat.DefaultProvider = NormalizeProviderKey(document.Chat.DefaultProvider);
            if (document.Chat.DefaultProvider is null)
            {
                document.Chat = null;
            }
        }


        if (document.Providers is not null)
        {
            // A type this version does not know is one a newer version added: the provider is set aside, not
            // offered, instead of the whole file being refused. Its section stays in the file as it is.
            var unsupported = FindUnsupportedProviders(document);
            if (unsupported.Length > 0)
            {
                foreach (var (key, _) in unsupported)
                {
                    document.Providers.Remove(key);
                }

                document.UnsupportedProviders = [.. document.UnsupportedProviders, .. unsupported.Select(static entry => entry.Provider)];
            }

            var providers = document.Providers
                .Where(static entry => !string.IsNullOrWhiteSpace(entry.Key))
                .Select(static entry => NormalizeProviderEntry(entry.Key, entry.Value))
                .Where(static definition => !string.IsNullOrWhiteSpace(definition.ProviderKey) && CanPersistProviderEntry(definition))
                .ToDictionary(
                    static definition => definition.ProviderKey,
                    static definition => definition,
                    StringComparer.OrdinalIgnoreCase);

            document.Providers = providers.Count == 0 ? null : providers;
        }

        if (document.Worktrees is { } worktrees)
        {
            // The default location is the absence of one; a folder is kept for when `custom` is chosen again.
            var location = worktrees.Location?.Trim().ToLowerInvariant();
            worktrees.Location = location is "project" or "custom" ? location : null;
            worktrees.Folder = string.IsNullOrWhiteSpace(worktrees.Folder) ? null : worktrees.Folder.Trim();
            if (worktrees.Location is null && worktrees.Folder is null)
            {
                document.Worktrees = null;
            }
        }

        if (document.Sessions is { } sessions)
        {
            // The default is the absence of a mode.
            sessions.Title = CodeAlta.Agent.AgentSessionTitles.ParseMode(sessions.Title) is { } titleMode && titleMode != CodeAlta.Agent.AgentSessionTitles.DefaultMode
                ? CodeAlta.Agent.AgentSessionTitles.NameOf(titleMode)
                : null;
            // The default is to suggest the next prompt: the absence of the setting.
            if (sessions.PromptSuggestions is not false) sessions.PromptSuggestions = null;
            // The default is to list the Claude Code conversations: the absence of the setting.
            if (sessions.ClaudeCodeConversations is not false) sessions.ClaudeCodeConversations = null;
            if (sessions.ArchivePolicies is { Count: 0 }) sessions.ArchivePolicies = null;
            if (sessions is { Title: null, PromptSuggestions: null, ClaudeCodeConversations: null, ArchivePolicies: null })
            {
                document.Sessions = null;
            }
        }

        if (document.Sandbox is { } sandbox)
        {
            // Nothing is the default: no session is sandboxed, no profile is added.
            sandbox.AllSessions = string.IsNullOrWhiteSpace(sandbox.AllSessions) ? null : sandbox.AllSessions.Trim();
            if (sandbox.Profiles is { Count: 0 }) sandbox.Profiles = null;
            if (sandbox is { AllSessions: null, Profiles: null }) document.Sandbox = null;
        }

        if (document.Review is { BeforeCommit: not true })
        {
            // The default is not to review before commit: the absence of the section.
            document.Review = null;
        }

        if (document.Commits is { } commits)
        {
            // The default is to add the line of CodeAlta: the absence of the section.
            if (commits.CoAuthor is not false) commits.CoAuthor = null;
            commits.CoAuthorTrailer = AttributionSettings.Normalize(commits.CoAuthorTrailer) is { } trailer
                && !string.Equals(trailer, AttributionSettings.DefaultCoAuthorTrailer, StringComparison.Ordinal) ? trailer : null;
            if (commits is { CoAuthor: null, CoAuthorTrailer: null }) document.Commits = null;
        }

        if (document.ExternalWriting is { } external)
        {
            // The default is to tell agents the instruction of CodeAlta: the absence of the section.
            if (external.Attribution is not false) external.Attribution = null;
            external.Instruction = AttributionSettings.Normalize(external.Instruction) is { } instruction
                && !string.Equals(instruction, AttributionSettings.DefaultExternalWritingInstruction, StringComparison.Ordinal) ? instruction : null;
            if (external is { Attribution: null, Instruction: null }) document.ExternalWriting = null;
        }

        if (document.Storage is { } storage)
        {
            // Only known defaults are omitted. Unknown/invalid values must survive normalization so they
            // produce a visible validation failure, never silently enable a shorter destructive policy.
            if (storage.ClearScratchpadOnStartup == true) storage.ClearScratchpadOnStartup = null;
            if (storage.SessionRetention is { } retention)
            {
                var defaults = Storage.SessionRetentionSettings.Default;
                if (retention.Enabled == defaults.Enabled) retention.Enabled = null;
                if (retention.Amount == defaults.Amount) retention.Amount = null;
                if (retention.Unit == defaults.Unit) retention.Unit = null;
                if (retention is { Enabled: null, Amount: null, Unit: null }) storage.SessionRetention = null;
            }
            if (storage is { ClearScratchpadOnStartup: null, SessionRetention: null }) document.Storage = null;
        }

        if (document.Network is { } network)
        {
            // Only the defaults are omitted: an invalid value survives, so that validation reports it.
            if (network.Proxy is { } proxy)
            {
                if (string.Equals(proxy.Mode?.Trim(), Network.ProxySettings.SystemName, StringComparison.OrdinalIgnoreCase)) proxy.Mode = null;
                if (string.Equals(proxy.Authentication?.Trim(), Network.ProxySettings.NoneName, StringComparison.OrdinalIgnoreCase)) proxy.Authentication = null;
                if (string.IsNullOrWhiteSpace(proxy.Url)) proxy.Url = null;
                if (string.IsNullOrWhiteSpace(proxy.User)) proxy.User = null;
                if (string.IsNullOrWhiteSpace(proxy.PasswordSecret)) proxy.PasswordSecret = null;
                if (proxy.NoProxy is { Count: 0 }) proxy.NoProxy = null;
                if (proxy is { Mode: null, Url: null, NoProxy: null, Authentication: null, User: null, PasswordSecret: null }) network.Proxy = null;
            }

            if (network.Proxy is null) document.Network = null;
        }

        if (document.Speech is { } speech)
        {
            // Only the defaults are omitted: an invalid model survives, so that validation reports it.
            if (speech.Enabled == true) speech.Enabled = null;
            if (speech.Model == Speech.SpeechSettings.DefaultModel) speech.Model = null;
            if (speech.Send == Speech.SpeechSettings.ManualSend) speech.Send = null;
            if (speech is { Enabled: null, Model: null, Send: null }) document.Speech = null;
        }

        if (document.Privacy is { Pseudonymize: not true }) document.Privacy = null;

        if (document.Search is { } search)
        {
            // Only the defaults are omitted: an invalid value survives, so that validation reports it.
            if (search.Enabled == true) search.Enabled = null;
            if (search.Sessions == true) search.Sessions = null;
            if (search.Semantic == false) search.Semantic = null;
            if (search.Model == Search.SearchSettings.DefaultModel) search.Model = null;
            if (search.PromptCatalog == Search.SearchSettings.PromptCatalogAuto) search.PromptCatalog = null;
            if (Search.SearchSettings.BudgetPercent(search.PromptCatalogBudgetPercent) == Search.SearchSettings.Default.PromptCatalogBudgetPercent) search.PromptCatalogBudgetPercent = null;
            if (Search.SearchSettings.BudgetChars(search.PromptCatalogMinChars) == Search.SearchSettings.Default.PromptCatalogMinChars) search.PromptCatalogMinChars = null;
            if (Search.SearchSettings.BudgetChars(search.PromptCatalogMaxChars) == Search.SearchSettings.Default.PromptCatalogMaxChars) search.PromptCatalogMaxChars = null;
            if (search.ExcludedProjects is { Count: 0 }) search.ExcludedProjects = null;
            if (search.ExcludedSpaces is { Count: 0 }) search.ExcludedSpaces = null;
            if (string.IsNullOrWhiteSpace(search.MeaningOffer)) search.MeaningOffer = null;
            if (search.Parallelism == Search.SearchSettings.DefaultParallelism) search.Parallelism = null;
            if (search is { Enabled: null, Sessions: null, Semantic: null, Model: null, PromptCatalog: null, PromptCatalogBudgetPercent: null, PromptCatalogMinChars: null, PromptCatalogMaxChars: null, ExcludedProjects: null, ExcludedSpaces: null, MeaningOffer: null, Parallelism: null }) document.Search = null;
        }

        if (document.Models is { } models)
        {
            // Only empty tables are omitted: an invalid target survives, so that validation reports it.
            if (models.Tiers is { } tiers)
            {
                if (tiers.Complex is { Count: 0 }) tiers.Complex = null;
                if (tiers.Standard is { Count: 0 }) tiers.Standard = null;
                if (tiers.Quick is { Count: 0 }) tiers.Quick = null;
                if (tiers is { Complex: null, Standard: null, Quick: null }) models.Tiers = null;
            }

            if (models.Fallback is { Enabled: null or false, On: null, Resume: null or false, MaxResumes: null }) models.Fallback = null;
            // An [models.adaptive] table that names nothing still sets Adaptive up.
            if (models.CustomTiers is { Count: 0 }) models.CustomTiers = null;
            if (models is { Tiers: null, CustomTiers: null, Fallback: null, Adaptive: null }) document.Models = null;
        }

        if (document.Skills is not null)
        {
            document.Skills.Disabled = NormalizeSkillConfigNameList(document.Skills.Disabled ?? []);
            if (document.Skills.Folders is { Count: 0 }) document.Skills.Folders = null;
            if (document.Skills is { Disabled: null, Folders: null })
            {
                document.Skills = null;
            }
        }

        if (document.Plugins is not null)
        {
            var plugins = document.Plugins
                .Where(static entry => !string.IsNullOrWhiteSpace(entry.Key))
                .ToDictionary(
                    static entry => entry.Key.Trim(),
                    static entry => entry.Value ?? new CodeAltaPluginSettingsDocument(),
                    StringComparer.OrdinalIgnoreCase);

            document.Plugins = plugins.Count == 0 ? null : plugins;
        }
    }

    private static CodeAltaProviderDocument NormalizeProviderEntry(string key, CodeAltaProviderDocument? value)
    {
        var definition = value ?? new CodeAltaProviderDocument();
        definition.ProviderKey = NormalizeProviderEntryKey(key, definition) ?? string.Empty;
        definition.DisplayName = NormalizeText(definition.DisplayName);
        definition.Icon = NormalizeText(definition.Icon)?.ToLowerInvariant();
        definition.Color = NormalizeText(definition.Color);
        definition.ProviderType = NormalizeProviderType(definition.ProviderKey, definition.ProviderType);
        definition.Model = NormalizeModel(definition.Model);
        definition.ReasoningEffort = NormalizeReasoningEffortText(definition.ReasoningEffort);
        definition.ApiKey = NormalizeText(definition.ApiKey);
        definition.ApiKeyEnv = NormalizeText(definition.ApiKeyEnv);
        definition.ApiKeySecret = NormalizeText(definition.ApiKeySecret);
        definition.ApiUrl = NormalizeText(definition.ApiUrl);
        definition.Sandbox = NormalizeText(definition.Sandbox);
        definition.CodeMode = NormalizeText(definition.CodeMode);
        definition.GitHubEnterpriseUrl = NormalizeText(definition.GitHubEnterpriseUrl);
        definition.GitHubTokenEnv = NormalizeText(definition.GitHubTokenEnv);
        definition.CopilotTokenEnv = NormalizeText(definition.CopilotTokenEnv);
        if (definition.ProtocolTrace == false)
        {
            definition.ProtocolTrace = null;
        }

        definition.AuthSource = NormalizeCodexSubscriptionAuthSource(definition.AuthSource);
        definition.AccountId = NormalizeText(definition.AccountId);
        definition.TextVerbosity = NormalizeCodexSubscriptionTextVerbosity(definition.TextVerbosity);
        definition.ServiceTier = NormalizeText(definition.ServiceTier)?.ToLowerInvariant() switch
        {
            "fast" => "priority",
            var tier => tier,
        };
        definition.WebSearch = NormalizeText(definition.WebSearch)?.ToLowerInvariant();
        definition.ModelDiscovery = NormalizeCodexSubscriptionModelDiscovery(definition.ModelDiscovery);
        definition.ResponseTransport = NormalizeCodexSubscriptionResponseTransport(definition.ResponseTransport);
        definition.InstallationIdSource = NormalizeCodexSubscriptionInstallationIdSource(definition.InstallationIdSource);
        definition.OrganizationId = NormalizeText(definition.OrganizationId);
        definition.ProjectId = NormalizeText(definition.ProjectId);
        definition.Project = NormalizeText(definition.Project);
        definition.Location = NormalizeText(definition.Location);
        definition.ModelsDevProviderId = NormalizeProviderKey(definition.ModelsDevProviderId);
        definition.SingleModelId = NormalizeModel(definition.SingleModelId);
        definition.ModelsIncludeRegex = NormalizeText(definition.ModelsIncludeRegex);
        definition.ModelsOrder = NormalizeText(definition.ModelsOrder)?.ToLowerInvariant();
        definition.ModelsHide = NormalizeModelRules(definition.ModelsHide);
        definition.ModelsShow = NormalizeModelRules(definition.ModelsShow);
        definition.ExtraBody = NormalizeExtraBody(definition.ExtraBody);
        definition.Request = NormalizeRequest(definition.Request);
        definition.Profile = NormalizeProfile(definition.Profile);
        definition.ModelOverrides = NormalizeModelOverrides(definition.ModelOverrides);
        definition.ModelRequest = NormalizeModelRequests(definition.ModelRequest);
        definition.Compaction = NormalizeCompaction(definition.Compaction);
        CompleteAndValidateProviderDefinition(CloneProviderDefinition(definition));
        PruneProviderDefaults(definition);
        return definition;
    }

    private static string? NormalizeReasoningEffortText(string? value)
        => FormatReasoningEffort(ParseReasoningEffort(value));

    private static string? NormalizeText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string>? NormalizeSkillConfigNameList(IEnumerable<string> values)
    {
        var normalized = values
            .Select(NormalizeSkillConfigName)
            .Where(static value => value is not null)
            .Select(static value => value!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return normalized.Count == 0 ? null : normalized;
    }

    private static string NormalizeSkillConfigNameForSave(string? value)
    {
        try
        {
            return NormalizeSkillConfigName(value)
                ?? throw new ArgumentException("Skill name is required.", nameof(value));
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message, nameof(value), ex);
        }
    }

    private static string? NormalizeSkillConfigName(string? value)
    {
        var normalized = NormalizeText(value)?.ToLowerInvariant();
        if (normalized is null)
        {
            return null;
        }

        try
        {
            return Skills.SkillAuthoring.NormalizeName(normalized, portable: false);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"skills.disabled contains invalid skill name '{value}'.", ex);
        }
    }

    private static string? NormalizeDomain(string? value)
    {
        var normalized = NormalizeText(value);
        if (normalized is null)
        {
            return null;
        }

        if (!normalized.Contains("://", StringComparison.Ordinal))
        {
            normalized = "https://" + normalized;
        }

        return Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host
            : null;
    }

    private static string? NormalizeCodexSubscriptionAuthSource(string? value)
        => NormalizeText(value)?.ToLowerInvariant() switch
        {
            null => null,
            "codealta_oauth" => "codealta_oauth",
            "codex_auth_import" => "codex_auth_import",
            "codex_auth_file_readonly" => "codex_auth_file_readonly",
            "external_token_command" => "external_token_command",
            var normalized => normalized,
        };

    private static string? NormalizeCodexSubscriptionTextVerbosity(string? value)
        => NormalizeText(value)?.ToLowerInvariant() switch
        {
            null => null,
            "low" => "low",
            "medium" => "medium",
            "high" => "high",
            var normalized => normalized,
        };

    private static string? NormalizeCodexSubscriptionModelDiscovery(string? value)
        => NormalizeText(value)?.ToLowerInvariant() switch
        {
            null => null,
            "codex_endpoint_with_static_fallback" => "codex_endpoint_with_static_fallback",
            "codex_endpoint" => "codex_endpoint",
            "static" => "static",
            var normalized => normalized,
        };

    private static string? NormalizeCodexSubscriptionResponseTransport(string? value)
        => NormalizeText(value)?.ToLowerInvariant() switch
        {
            null => null,
            "auto" or "websocket" or "websocket_with_fallback" or "websocket_with_http_fallback" => "websocket_with_http_fallback",
            "http" or "sse" => "http",
            var normalized => normalized,
        };

    private static string? NormalizeCodexSubscriptionInstallationIdSource(string? value)
        => NormalizeText(value)?.ToLowerInvariant() switch
        {
            null => null,
            "codealta_state" => "codealta_state",
            "codex_home_import" => "codex_home_import",
            "codex_home_readonly" => "codex_home_readonly",
            var normalized => normalized,
        };

    private static List<string>? NormalizeList(List<string>? values)
    {
        if (values is null)
        {
            return null;
        }

        var normalized = values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .ToList();
        return normalized.Count == 0 ? null : normalized;
    }

    // The rules of a list of models, trimmed, the empty ones left out; null for none.
    private static List<string>? NormalizeModelRules(List<string>? rules)
    {
        var normalized = rules?.Select(static rule => rule?.Trim()).Where(static rule => !string.IsNullOrEmpty(rule)).Select(static rule => rule!).ToList();
        return normalized is { Count: > 0 } ? normalized : null;
    }

    private static void ValidateModelRules(CodeAltaProviderDocument definition)
    {
        try
        {
            ModelVisibility.Parse(definition.ModelsHide, definition.ModelsShow);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} models_hide and models_show must hold valid rules: {ex.Message}", ex);
        }
    }

    private static void ValidateModelsIncludeRegex(CodeAltaProviderDocument definition)
    {
        if (string.IsNullOrWhiteSpace(definition.ModelsIncludeRegex))
        {
            return;
        }

        try
        {
            AgentModelCatalogFilter.ValidateIncludeRegex(definition.ModelsIncludeRegex);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                $"providers.{definition.ProviderKey} models_include_regex must be a valid regular expression: {ex.Message}",
                ex);
        }
    }

    private static Dictionary<string, string>? NormalizeDictionary(Dictionary<string, string>? values)
    {
        if (values is null)
        {
            return null;
        }

        var normalized = values
            .Where(static entry => !string.IsNullOrWhiteSpace(entry.Key))
            .ToDictionary(
                static entry => entry.Key.Trim(),
                static entry => entry.Value ?? string.Empty,
            StringComparer.OrdinalIgnoreCase);
        return normalized.Count == 0 ? null : normalized;
    }

    private static string? NormalizeProviderKey(string? value)
    {
        var normalized = NormalizeText(value);
        return normalized?.ToLowerInvariant();
    }

    private static string? NormalizeProviderEntryKey(string key, CodeAltaProviderDocument definition)
    {
        var normalizedKey = NormalizeProviderKey(key);
        if (normalizedKey is null)
        {
            return null;
        }

        var normalizedType = NormalizeText(definition.ProviderType)?.ToLowerInvariant();
        if (normalizedKey is "openai-codex-subscription" or "codex-subscription" or "codex_subscription")
        {
            return "codex";
        }

        if (normalizedKey is "github-copilot-direct" or "github_copilot_direct" or "copilot-direct")
        {
            return "copilot";
        }

        return normalizedKey;
    }

    // The providers of a document as it was read, by the key the file writes, whose type is written and that
    // this version cannot name. A missing type stays an error of the file.
    private static (string Key, CodeAltaUnsupportedProvider Provider)[] FindUnsupportedProviders(CodeAltaConfigDocument document)
        => [.. (document.Providers ?? [])
            .Where(static entry => !string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value?.ProviderType))
            .Select(static entry => (entry.Key, Normalized: NormalizeProviderKey(entry.Key) ?? entry.Key.Trim(), Type: entry.Value.ProviderType!.Trim()))
            .Where(static entry => NormalizeProviderType(entry.Normalized, entry.Type) is null)
            .Select(static entry => (entry.Key, new CodeAltaUnsupportedProvider(entry.Normalized, entry.Type)))];

    private static string? NormalizeProviderType(string providerKey, string? value)
    {
        var normalized = NormalizeText(value)?.ToLowerInvariant();
        normalized = normalized switch
        {
            null => null,
            "openai" or "openai-chat" or "openai-chat-completions" or "chat" or "chat-completions" or "chat_completions" => "openai-chat",
            "openai-responses" or "responses" or "response" => "openai-responses",
            "azure-openai" or "azure-openai-chat" or "azure_openai" or "azure_openai_chat" or "aoai" => "azure-openai",
            "openai-codex-subscription" or "codex-subscription" or "codex_subscription" => CodexSubscriptionProviderType,
            "github-copilot-direct" or "copilot-direct" or "github-copilot" or "github-copilot-local" => CopilotDirectProviderType,
            "anthropic" or "anthropic-messages" or "messages" or "message" => "anthropic",
            "google" or "google-genai" or "google_genai" or "gemini" or "genai" => "google-genai",
            "vertex" or "vertex-ai" or "google-vertex" or "google_vertex" => "vertex-ai",
            "mistral" or "mistral-chat" or "mistral_chat" => MistralProviderType,
            "mistral-vibe" or "mistral_vibe" or "vibe" => MistralVibeProviderType,
            "codex" => CodexSubscriptionProviderType,
            "copilot" => CopilotDirectProviderType,
            "xai" or "xai-grok" or "grok" or "x-ai" => XaiDirectProviderType,
            "claude-code" or "claude_code" or "claudecode" or "claude-cli" or "claude-code-cli" => ClaudeCodeProviderType,
            "llama-cpp" or "llama.cpp" or "llamacpp" or "llama_cpp" or "llama-server" => LlamaCppProviderType,
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Equals(providerKey, CodexProviderKey, StringComparison.OrdinalIgnoreCase)
                ? CodexSubscriptionProviderType
                : string.Equals(providerKey, CopilotProviderKey, StringComparison.OrdinalIgnoreCase)
                    ? CopilotDirectProviderType
                    : null;
        }

        return normalized;
    }

    private static void CompleteAndValidateProviderDefinition(CodeAltaProviderDocument definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        definition.Enabled ??= GetDefaultProviderEnabled(definition.ProviderKey);
        definition.ProviderType = NormalizeProviderType(definition.ProviderKey, definition.ProviderType)
            ?? throw new InvalidOperationException(
                $"providers.{definition.ProviderKey} type must be one of: codex, copilot, openai-chat, openai-responses, azure-openai, anthropic, google-genai, vertex-ai, mistral, mistral-vibe, xai, claude-code, llama-cpp.");
        definition.Compaction = NormalizeAndCompleteCompactionSettings(definition.Compaction, DefaultCompaction);
        ApplyCodexSubscriptionDefaults(definition);
        ApplyCopilotDirectDefaults(definition);
        ApplyXaiDirectDefaults(definition);
        ApplyClaudeCodeDefaults(definition);
        ApplyLlamaCppDefaults(definition);
        ApplyMistralDefaults(definition);
        if (string.Equals(definition.ProviderType, AnthropicProviderType, StringComparison.Ordinal))
        {
            // On is the absence of the setting.
            definition.RefusalFallback = definition.RefusalFallback == false ? false : null;
            // So are five minutes, the TTL the API keeps without one.
            definition.PromptCacheTtl = NormalizeText(definition.PromptCacheTtl)?.ToLowerInvariant() switch
            {
                null or "5m" => null,
                "1h" => "1h",
                var other => throw new InvalidOperationException($"providers.{definition.ProviderKey} prompt_cache_ttl must be \"5m\" or \"1h\", not \"{other}\"."),
            };
        }

        ValidateProviderFields(definition);
    }

    private static void ApplyLlamaCppDefaults(CodeAltaProviderDocument definition)
    {
        if (!string.Equals(definition.ProviderType, LlamaCppProviderType, StringComparison.Ordinal))
        {
            return;
        }

        definition.DisplayName ??= LlamaCppDefaultDisplayName;
        definition.Server = NormalizeText(definition.Server);
        if (definition.Server is { } server && !IsModelServerReference(server))
            throw new InvalidOperationException($"providers.{definition.ProviderKey} server must be <machine>/<server>, such as local/coding.");
        // A provider of a model server gets its address from CodeAlta: this one is a placeholder the transport replaces.
        definition.ApiUrl ??= definition.Server is null ? LlamaCppDefaultApiUrl : ModelServerApiUrl;
        // Chat Completions, the most mature API of llama-server, is the absence of the setting.
        NormalizeApi(definition);
    }

    /// <summary>The address a provider of a model server names: its transport sends each request to the server itself.</summary>
    public const string ModelServerApiUrl = "http://model-server.invalid/v1";

    /// <summary>Whether a text names a model server: <c>&lt;machine&gt;/&lt;server&gt;</c>, each of letters, digits, '-', '_' and '.'.</summary>
    /// <param name="server">The text.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsModelServerReference(string? server)
        => server?.Split('/') is [{ Length: > 0 and <= 64 } machine, { Length: > 0 and <= 40 } id]
           && machine.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && id.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static void ApplyMistralDefaults(CodeAltaProviderDocument definition)
    {
        if (string.Equals(definition.ProviderType, MistralVibeProviderType, StringComparison.Ordinal))
        {
            definition.DisplayName ??= MistralVibeDefaultDisplayName;
        }
        else if (!string.Equals(definition.ProviderType, MistralProviderType, StringComparison.Ordinal))
        {
            return;
        }

        // Chat Completions is the absence of the setting; the Responses API of Mistral is in preview.
        NormalizeApi(definition);
    }

    private static void NormalizeApi(CodeAltaProviderDocument definition)
        => definition.Api = NormalizeText(definition.Api)?.ToLowerInvariant() switch
        {
            null or "chat" or "chat-completions" or "chat_completions" => null,
            "responses" => "responses",
            var other => throw new InvalidOperationException($"providers.{definition.ProviderKey} api must be \"chat\" or \"responses\", not \"{other}\"."),
        };

    private static void ApplyCodexSubscriptionDefaults(CodeAltaProviderDocument definition)
    {
        if (!string.Equals(definition.ProviderType, CodexSubscriptionProviderType, StringComparison.Ordinal))
        {
            return;
        }

        definition.DisplayName ??= CodexSubscriptionDefaultDisplayName;
        if (definition.ApiUrl is "https://chatgpt.com/backend-api/codex" or "https://chatgpt.com/backend-api/codex/")
        {
            // Move the former built-in endpoint along with the replaced OAuth flow.
            definition.ApiUrl = CodexSubscriptionDefaultApiUrl;
        }

        definition.ApiUrl ??= CodexSubscriptionDefaultApiUrl;
        definition.AuthSource ??= CodexSubscriptionDefaultAuthSource;
        definition.MaxConcurrentRequests ??= CodexSubscriptionDefaultMaxConcurrentRequests;
        definition.IncludeEncryptedReasoning ??= true;
        definition.ModelDiscovery ??= CodexSubscriptionDefaultModelDiscovery;
        definition.ResponseTransport ??= CodexSubscriptionDefaultResponseTransport;
        definition.SendResponsesBetaHeader ??= false;
        definition.SendInstallationId ??= false;
        definition.InstallationIdSource ??= CodexSubscriptionDefaultInstallationIdSource;
        definition.Experimental ??= false;
        definition.CodexHome = NormalizeText(definition.CodexHome);
        definition.CodexCliProvider = NormalizeText(definition.CodexCliProvider)?.ToLowerInvariant();
    }

    private static void ApplyCopilotDirectDefaults(CodeAltaProviderDocument definition)
    {
        if (!string.Equals(definition.ProviderType, CopilotDirectProviderType, StringComparison.Ordinal))
        {
            return;
        }

        definition.DisplayName ??= CopilotDirectDefaultDisplayName;
        definition.AuthSource ??= CopilotDirectDefaultAuthSource;
        definition.ModelDiscovery ??= CopilotDirectDefaultModelDiscovery;
        definition.EnableModelPolicies ??= false;
        definition.IncludePreviewModels ??= false;
        definition.Experimental ??= false;
    }

    private static void ApplyXaiDirectDefaults(CodeAltaProviderDocument definition)
    {
        if (!string.Equals(definition.ProviderType, XaiDirectProviderType, StringComparison.Ordinal))
        {
            return;
        }

        definition.DisplayName ??= XaiDirectDefaultDisplayName;
        definition.AuthSource ??= XaiDirectDefaultAuthSource;
        definition.ModelDiscovery ??= XaiDirectDefaultModelDiscovery;
    }

    private static void ApplyClaudeCodeDefaults(CodeAltaProviderDocument definition)
    {
        if (!string.Equals(definition.ProviderType, ClaudeCodeProviderType, StringComparison.Ordinal))
        {
            return;
        }

        definition.DisplayName ??= ClaudeCodeDefaultDisplayName;
        definition.Command = NormalizeText(definition.Command);
        definition.PermissionMode = NormalizeText(definition.PermissionMode);
        definition.AnthropicApiKey = NormalizeText(definition.AnthropicApiKey);
        definition.ConfigDir = NormalizeText(definition.ConfigDir);
        definition.Env = NormalizeEnvironment(definition.Env);
        if (definition.Arguments is { Count: 0 })
        {
            definition.Arguments = null;
        }
    }

    // The variables of a provider by their trimmed names; null when there are none.
    private static Dictionary<string, string>? NormalizeEnvironment(Dictionary<string, string>? environment)
    {
        if (environment is null) return null;
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in environment)
        {
            if (!string.IsNullOrWhiteSpace(name)) normalized[name.Trim()] = value ?? string.Empty;
        }

        return normalized.Count == 0 ? null : normalized;
    }

    private static bool IsVariableName(string name)
        => name.Length is > 0 and <= 256 && !char.IsAsciiDigit(name[0]) && name.All(static character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static void ValidateProviderFields(CodeAltaProviderDocument definition)
    {
        if (definition.Server is not null && !string.Equals(definition.ProviderType, LlamaCppProviderType, StringComparison.Ordinal))
            throw new InvalidOperationException($"providers.{definition.ProviderKey} server is only for type 'llama-cpp'.");
        // A model server decides how many requests it serves at once: its slots, whose queue its machine holds for the whole fleet.
        if (definition.Server is not null && definition.MaxConcurrentRequests is not null)
            throw new InvalidOperationException($"providers.{definition.ProviderKey} max_concurrent_requests is not for a provider of a model server: the slots of its models decide.");
        if (!string.Equals(definition.ProviderType, ClaudeCodeProviderType, StringComparison.Ordinal))
        {
            RejectUnsupportedField(definition, "command", definition.Command);
            RejectUnsupportedField(definition, "args", definition.Arguments is { Count: > 0 } ? definition.Arguments : null);
            RejectUnsupportedField(definition, "permission_mode", definition.PermissionMode);
            RejectUnsupportedField(definition, "anthropic_api_key", definition.AnthropicApiKey);
            RejectUnsupportedField(definition, "disable_claude_mds", definition.DisableClaudeMds);
            RejectUnsupportedField(definition, "use_native_memory", definition.UseNativeMemory);
            RejectUnsupportedField(definition, "native_subagents", definition.NativeSubagents);
            RejectUnsupportedField(definition, "config_dir", definition.ConfigDir);
            RejectUnsupportedField(definition, "env", definition.Env is { Count: > 0 } ? definition.Env : null);
        }
        else if (definition.Env?.Keys.FirstOrDefault(static name => !IsVariableName(name)) is { } variable)
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} env: '{variable}' is not the name of a variable (letters, digits and '_', not starting with a digit).");
        }

        if (definition.ProviderType is not (LlamaCppProviderType or MistralProviderType or MistralVibeProviderType))
        {
            RejectUnsupportedField(definition, "api", definition.Api);
        }

        if (!string.Equals(definition.ProviderType, AnthropicProviderType, StringComparison.Ordinal))
        {
            RejectUnsupportedField(definition, "refusal_fallback", definition.RefusalFallback);
            RejectUnsupportedField(definition, "prompt_cache_ttl", definition.PromptCacheTtl);
        }

        if (!string.Equals(definition.ProviderType, CodexSubscriptionProviderType, StringComparison.Ordinal))
        {
            RejectUnsupportedField(definition, "service_tier", definition.ServiceTier);
            RejectUnsupportedField(definition, "web_search", definition.WebSearch);
            RejectUnsupportedField(definition, "codex_home", definition.CodexHome);
            RejectUnsupportedField(definition, "codex_cli_provider", definition.CodexCliProvider);
        }

        if (!string.Equals(definition.ProviderType, CodexSubscriptionProviderType, StringComparison.Ordinal) &&
            !string.Equals(definition.ProviderType, CopilotDirectProviderType, StringComparison.Ordinal) &&
            !string.Equals(definition.ProviderType, XaiDirectProviderType, StringComparison.Ordinal))
        {
            RejectCodexSubscriptionOnlyFields(definition);
        }

        if (!string.Equals(definition.ProviderType, CopilotDirectProviderType, StringComparison.Ordinal))
        {
            RejectCopilotDirectOnlyFields(definition);
        }

        if (!IsOpenAISdkProviderType(definition.ProviderType))
        {
            RejectUnsupportedField(definition, "network_timeout_seconds", definition.NetworkTimeoutSeconds);
        }

        if (definition.NetworkTimeoutSeconds is <= 0)
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} network_timeout_seconds must be greater than zero.");
        }

        // Every type takes it: the requests of a provider beyond it wait in turn (a turn of an agent that runs its own loop).
        if (definition.MaxConcurrentRequests is <= 0)
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} max_concurrent_requests must be greater than zero.");
        }

        ValidateModelsIncludeRegex(definition);
        ValidateModelRules(definition);
        if (definition.ModelsOrder is not null && !ModelOrdering.TryParse(definition.ModelsOrder, out _))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} models_order must be one of: {string.Join(", ", ModelOrdering.Values)}.");
        }

        ValidateFolderField(definition, "config_dir", definition.ConfigDir);
        ValidateFolderField(definition, "codex_home", definition.CodexHome);
        ValidateProviderKeyReferenceField(definition, "codex_cli_provider", definition.CodexCliProvider);

        switch (definition.ProviderType)
        {
            case "openai-chat":
            case "openai-responses":
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                ValidateTextVerbosity(definition);
                break;

            case LlamaCppProviderType:
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                break;

            case "azure-openai":
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                if (definition.Enabled != false && string.IsNullOrWhiteSpace(definition.ApiUrl))
                {
                    throw new InvalidOperationException($"providers.{definition.ProviderKey} api_url is required for type 'azure-openai'.");
                }

                if (definition.Enabled != false &&
                    string.IsNullOrWhiteSpace(definition.Model) &&
                    string.IsNullOrWhiteSpace(definition.SingleModelId))
                {
                    throw new InvalidOperationException($"providers.{definition.ProviderKey} model or single_model_id is required for type 'azure-openai'.");
                }

                break;

            case CodexSubscriptionProviderType:
                RejectCodexSubscriptionApiKeyFields(definition);
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                RejectUnsupportedField(definition, "models_dev_provider_id", definition.ModelsDevProviderId);
                RejectUnsupportedField(definition, "single_model_id", definition.SingleModelId);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                RejectUnsupportedField(definition, "request", definition.Request);
                RejectUnsupportedField(definition, "model_request", definition.ModelRequest);
                ValidateCodexSubscriptionFields(definition);
                break;

            case CopilotDirectProviderType:
                RejectUnsupportedField(definition, "account_id", definition.AccountId);
                RejectUnsupportedField(definition, "text_verbosity", definition.TextVerbosity);
                RejectUnsupportedField(definition, "include_encrypted_reasoning", definition.IncludeEncryptedReasoning);
                RejectUnsupportedField(definition, "response_transport", definition.ResponseTransport);
                RejectUnsupportedField(definition, "send_responses_beta_header", definition.SendResponsesBetaHeader);
                RejectUnsupportedField(definition, "send_installation_id", definition.SendInstallationId);
                RejectUnsupportedField(definition, "installation_id_source", definition.InstallationIdSource);
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                RejectUnsupportedField(definition, "request", definition.Request);
                RejectUnsupportedField(definition, "model_request", definition.ModelRequest);
                ValidateCopilotDirectFields(definition);
                break;

            case "anthropic":
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                RejectRequestExtraBodyFields(definition);
                RejectUnsupportedField(definition, "model_request", definition.ModelRequest);
                break;

            case "google-genai":
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                RejectRequestExtraBodyFields(definition);
                RejectUnsupportedField(definition, "model_request", definition.ModelRequest);
                break;

            case MistralVibeProviderType:
                // The key comes from the sign-in to Mistral Vibe, kept by CodeAlta: the configuration holds none.
                RejectUnsupportedField(definition, "api_key", definition.ApiKey);
                RejectUnsupportedField(definition, "api_key_env", definition.ApiKeyEnv);
                RejectUnsupportedField(definition, "api_key_secret", definition.ApiKeySecret);
                goto case MistralProviderType;

            case MistralProviderType:
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                RejectRequestExtraBodyFields(definition);
                RejectUnsupportedField(definition, "model_request", definition.ModelRequest);
                break;

            case "vertex-ai":
                RejectUnsupportedField(definition, "api_key", definition.ApiKey);
                RejectUnsupportedField(definition, "api_key_env", definition.ApiKeyEnv);
                RejectUnsupportedField(definition, "api_key_secret", definition.ApiKeySecret);
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                RejectRequestExtraBodyFields(definition);
                RejectUnsupportedField(definition, "model_request", definition.ModelRequest);
                if (definition.Enabled != false && string.IsNullOrWhiteSpace(definition.Project))
                {
                    throw new InvalidOperationException($"providers.{definition.ProviderKey} project is required for type 'vertex-ai'.");
                }

                if (definition.Enabled != false && string.IsNullOrWhiteSpace(definition.Location))
                {
                    throw new InvalidOperationException($"providers.{definition.ProviderKey} location is required for type 'vertex-ai'.");
                }

                break;

            case ClaudeCodeProviderType:
                // The CLI authenticates by itself, with what the user set up for it: CodeAlta holds no credential
                // and names no endpoint for it.
                RejectUnsupportedField(definition, "api_key", definition.ApiKey);
                RejectUnsupportedField(definition, "api_key_env", definition.ApiKeyEnv);
                RejectUnsupportedField(definition, "api_key_secret", definition.ApiKeySecret);
                RejectUnsupportedField(definition, "api_url", definition.ApiUrl);
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                RejectUnsupportedField(definition, "models_dev_provider_id", definition.ModelsDevProviderId);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                RejectUnsupportedField(definition, "request", definition.Request);
                RejectUnsupportedField(definition, "model_request", definition.ModelRequest);
                if (definition.PermissionMode is { } permissionMode &&
                    !ClaudeCodePermissionModes.Contains(permissionMode, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"providers.{definition.ProviderKey} permission_mode must be one of: {string.Join(", ", ClaudeCodePermissionModes)}.");
                }

                if (definition.AnthropicApiKey is { } apiKeyChoice &&
                    !ClaudeCodeApiKeyChoices.Contains(apiKeyChoice, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"providers.{definition.ProviderKey} anthropic_api_key must be one of: {string.Join(", ", ClaudeCodeApiKeyChoices)}.");
                }

                if (definition.Arguments is { } arguments && arguments.Exists(static argument => string.IsNullOrWhiteSpace(argument)))
                {
                    throw new InvalidOperationException($"providers.{definition.ProviderKey} args must not contain empty values.");
                }

                break;

            case XaiDirectProviderType:
                RejectUnsupportedField(definition, "account_id", definition.AccountId);
                RejectUnsupportedField(definition, "text_verbosity", definition.TextVerbosity);
                RejectUnsupportedField(definition, "include_encrypted_reasoning", definition.IncludeEncryptedReasoning);
                RejectUnsupportedField(definition, "response_transport", definition.ResponseTransport);
                RejectUnsupportedField(definition, "send_responses_beta_header", definition.SendResponsesBetaHeader);
                RejectUnsupportedField(definition, "send_installation_id", definition.SendInstallationId);
                RejectUnsupportedField(definition, "installation_id_source", definition.InstallationIdSource);
                RejectUnsupportedField(definition, "experimental", definition.Experimental);
                RejectUnsupportedField(definition, "organization_id", definition.OrganizationId);
                RejectUnsupportedField(definition, "project_id", definition.ProjectId);
                RejectUnsupportedField(definition, "project", definition.Project);
                RejectUnsupportedField(definition, "location", definition.Location);
                RejectUnsupportedField(definition, "extra_body", definition.ExtraBody);
                RejectUnsupportedField(definition, "api_key", definition.ApiKey);
                RejectUnsupportedField(definition, "api_key_env", definition.ApiKeyEnv);
                RejectUnsupportedField(definition, "api_key_secret", definition.ApiKeySecret);
                ValidateXaiDirectFields(definition);
                break;
        }

        if (!string.IsNullOrWhiteSpace(definition.ApiUrl) &&
            !Uri.TryCreate(definition.ApiUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} api_url must be an absolute URI.");
        }

        if ((string.Equals(definition.ProviderType, CodexSubscriptionProviderType, StringComparison.Ordinal) ||
             string.Equals(definition.ProviderType, "azure-openai", StringComparison.Ordinal) ||
             string.Equals(definition.ProviderType, CopilotDirectProviderType, StringComparison.Ordinal) ||
             string.Equals(definition.ProviderType, XaiDirectProviderType, StringComparison.Ordinal)) &&
            !string.IsNullOrWhiteSpace(definition.ApiUrl) &&
            Uri.TryCreate(definition.ApiUrl, UriKind.Absolute, out var directUri) &&
            !IsHttpsOrLocalhost(directUri))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} api_url must use HTTPS except for localhost test transports.");
        }
    }

    private static void RejectCodexSubscriptionOnlyFields(CodeAltaProviderDocument definition)
    {
        RejectUnsupportedField(definition, "auth_source", definition.AuthSource);
        RejectUnsupportedField(definition, "account_id", definition.AccountId);
        if (!string.Equals(definition.ProviderType, "openai-responses", StringComparison.Ordinal))
        {
            RejectUnsupportedField(definition, "text_verbosity", definition.TextVerbosity);
        }

        RejectUnsupportedField(definition, "include_encrypted_reasoning", definition.IncludeEncryptedReasoning);
        RejectUnsupportedField(definition, "model_discovery", definition.ModelDiscovery);
        RejectUnsupportedField(definition, "response_transport", definition.ResponseTransport);
        RejectUnsupportedField(definition, "send_responses_beta_header", definition.SendResponsesBetaHeader);
        RejectUnsupportedField(definition, "send_installation_id", definition.SendInstallationId);
        RejectUnsupportedField(definition, "installation_id_source", definition.InstallationIdSource);
        RejectUnsupportedField(definition, "experimental", definition.Experimental);
    }

    // Not set, the model's own default verbosity is sent, where it is known.
    private static void ValidateTextVerbosity(CodeAltaProviderDocument definition)
    {
        if (definition.TextVerbosity is not (null or "low" or "medium" or "high"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} text_verbosity must be one of: low, medium, high.");
        }
    }

    private static void RejectRequestExtraBodyFields(CodeAltaProviderDocument definition)
    {
        RejectUnsupportedField(definition, "request.extra_body", definition.Request?.ExtraBody);
        RejectUnsupportedField(definition, "request.remove_extra_body", definition.Request?.RemoveExtraBody);
    }

    private static void RejectCopilotDirectOnlyFields(CodeAltaProviderDocument definition)
    {
        RejectUnsupportedField(definition, "github_enterprise_url", definition.GitHubEnterpriseUrl);
        RejectUnsupportedField(definition, "github_token_env", definition.GitHubTokenEnv);
        RejectUnsupportedField(definition, "copilot_token_env", definition.CopilotTokenEnv);
        RejectUnsupportedField(definition, "enable_model_policies", definition.EnableModelPolicies);
        RejectUnsupportedField(definition, "include_preview_models", definition.IncludePreviewModels);
    }

    private static void RejectCodexSubscriptionApiKeyFields(CodeAltaProviderDocument definition)
    {
        if (!string.IsNullOrWhiteSpace(definition.ApiKey) || !string.IsNullOrWhiteSpace(definition.ApiKeyEnv) || !string.IsNullOrWhiteSpace(definition.ApiKeySecret))
        {
            throw new InvalidOperationException(
                $"providers.{definition.ProviderKey} uses ChatGPT OAuth; api_key, api_key_env and api_key_secret are not supported for type '{CodexSubscriptionProviderType}'.");
        }
    }

    private static void ValidateCodexSubscriptionFields(CodeAltaProviderDocument definition)
    {
        if (definition.ServiceTier is not (null or "default" or "priority"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} service_tier must be one of: default, priority, fast (alias for priority).");
        }

        if (definition.WebSearch is not (null or "cached" or "live" or "disabled"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} web_search must be one of: cached, live, disabled.");
        }

        if (definition.AuthSource != "codealta_oauth")
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} auth_source must be codealta_oauth. Use Continue with ChatGPT in CodeAlta; legacy Codex credential imports are not supported.");
        }

        ValidateTextVerbosity(definition);
        if (definition.ModelDiscovery is not ("codex_endpoint_with_static_fallback" or "codex_endpoint" or "static"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} model_discovery must be one of: codex_endpoint_with_static_fallback, codex_endpoint, static.");
        }

        if (definition.ResponseTransport is not ("websocket_with_http_fallback" or "http"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} response_transport must be one of: websocket_with_http_fallback, http.");
        }

        if (definition.InstallationIdSource is not ("codealta_state" or "codex_home_import" or "codex_home_readonly"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} installation_id_source must be one of: codealta_state, codex_home_import, codex_home_readonly.");
        }
    }

    private static void ValidateXaiDirectFields(CodeAltaProviderDocument definition)
    {
        if (definition.AuthSource is not ("xai_browser_oauth" or "xai_device_flow"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} auth_source must be one of: xai_browser_oauth, xai_device_flow.");
        }

        if (definition.ModelDiscovery is not ("xai_endpoint_with_static_fallback" or "xai_endpoint" or "static"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} model_discovery must be one of: xai_endpoint_with_static_fallback, xai_endpoint, static.");
        }
    }

    private static void ValidateCopilotDirectFields(CodeAltaProviderDocument definition)
    {
        if (definition.AuthSource is not ("github_device_flow" or "github_token_env" or "copilot_token_env"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} auth_source must be one of: github_device_flow, github_token_env, copilot_token_env.");
        }

        if (definition.ModelDiscovery is not ("copilot_endpoint_with_static_fallback" or "copilot_endpoint" or "static"))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} model_discovery must be one of: copilot_endpoint_with_static_fallback, copilot_endpoint, static.");
        }

        if (definition.Enabled != false && definition.AuthSource == "github_token_env" && string.IsNullOrWhiteSpace(definition.GitHubTokenEnv))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} github_token_env is required when auth_source is 'github_token_env'.");
        }

        if (definition.Enabled != false && definition.AuthSource == "copilot_token_env" && string.IsNullOrWhiteSpace(definition.CopilotTokenEnv))
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} copilot_token_env is required when auth_source is 'copilot_token_env'.");
        }

        if (!string.IsNullOrWhiteSpace(definition.GitHubEnterpriseUrl) && NormalizeDomain(definition.GitHubEnterpriseUrl) is null)
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} github_enterprise_url must be a valid URL or domain.");
        }
    }

    private static bool IsHttpsOrLocalhost(Uri uri)
        => string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
           uri.IsLoopback ||
           string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);

    private static bool IsOpenAISdkProviderType(string? providerType)
        => providerType is "openai-chat" or "openai-responses" or "azure-openai" or CodexSubscriptionProviderType or LlamaCppProviderType;

    // A folder the CLI of a provider is given: a relative one would depend on the folder CodeAlta was started in.
    private static void ValidateFolderField(CodeAltaProviderDocument definition, string fieldName, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value == "~" || value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal) ||
            Path.IsPathRooted(value))
        {
            return;
        }

        throw new InvalidOperationException($"providers.{definition.ProviderKey} {fieldName} must be a full path or start with ~.");
    }

    private static void ValidateProviderKeyReferenceField(CodeAltaProviderDocument definition, string fieldName, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (value.Length <= 64 && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            return;
        }

        throw new InvalidOperationException($"providers.{definition.ProviderKey} {fieldName} must be a valid provider key (letters, digits, '-' or '_', at most 64).");
    }

    private static void RejectUnsupportedField(CodeAltaProviderDocument definition, string fieldName, object? value)
    {
        var hasValue = value switch
        {
            null => false,
            string text => !string.IsNullOrWhiteSpace(text),
            TomlTable table => table.Count > 0,
            _ => true,
        };

        if (hasValue)
        {
            throw new InvalidOperationException($"providers.{definition.ProviderKey} field '{fieldName}' is not supported for type '{definition.ProviderType}'.");
        }
    }

    private static bool CanDropProviderEntry(string providerKey, CodeAltaProviderDocument definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentNullException.ThrowIfNull(definition);

        return !CanPersistProviderEntry(definition);
    }

    private static void PruneProviderPreferenceFields(string providerKey, CodeAltaProviderDocument definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentNullException.ThrowIfNull(definition);

        _ = providerKey;
    }

    private static CodeAltaProviderDocument GetOrCreateProviderPreferenceEntry(CodeAltaConfigDocument document, string providerKey)
    {
        document.Providers ??= new Dictionary<string, CodeAltaProviderDocument>(StringComparer.OrdinalIgnoreCase);
        if (document.Providers.TryGetValue(providerKey, out var existing))
        {
            return existing;
        }

        throw new InvalidOperationException($"Provider '{providerKey}' is not configured.");
    }

    private static bool GetDefaultProviderEnabled(string providerKey)
        => CodeAltaProviderDocument.DefaultEnabled;

    private static CodeAltaProviderProfileDocument? NormalizeProfile(CodeAltaProviderProfileDocument? profile)
    {
        if (profile is null)
        {
            return null;
        }

        profile.MaxTokensFieldName = NormalizeText(profile.MaxTokensFieldName);
        profile.ReasoningInputFieldName = NormalizeText(profile.ReasoningInputFieldName);
        profile.ThinkingFormat = NormalizeText(profile.ThinkingFormat);
        profile.ReasoningFieldNames = NormalizeList(profile.ReasoningFieldNames)?
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return profile;
    }

    private static Dictionary<string, CodeAltaProviderModelOverrideDocument>? NormalizeModelOverrides(
        Dictionary<string, CodeAltaProviderModelOverrideDocument>? overrides)
    {
        if (overrides is null)
        {
            return null;
        }

        var normalized = overrides
            .Where(static entry => !string.IsNullOrWhiteSpace(entry.Key))
            .Select(static entry =>
            {
                var modelOverride = entry.Value ?? new CodeAltaProviderModelOverrideDocument();
                modelOverride.DisplayName = NormalizeText(modelOverride.DisplayName);
                modelOverride.Description = NormalizeText(modelOverride.Description);
                modelOverride.Sandbox = NormalizeText(modelOverride.Sandbox);
                modelOverride.CodeMode = NormalizeText(modelOverride.CodeMode);
                return KeyValuePair.Create(entry.Key.Trim(), modelOverride);
            })
            .ToDictionary(
                static entry => entry.Key,
                static entry => entry.Value,
            StringComparer.OrdinalIgnoreCase);
        return normalized.Count == 0 ? null : normalized;
    }

    private static CodeAltaProviderRequestDocument? NormalizeRequest(CodeAltaProviderRequestDocument? request)
    {
        if (request is null)
        {
            return null;
        }

        request.Headers = NormalizeDictionary(request.Headers);
        request.RemoveHeaders = NormalizeList(request.RemoveHeaders);
        request.ExtraBody = NormalizeExtraBody(request.ExtraBody);
        request.RemoveExtraBody = NormalizeList(request.RemoveExtraBody);
        return request.Headers is { Count: > 0 } ||
               request.RemoveHeaders is { Count: > 0 } ||
               request.ExtraBody is { Count: > 0 } ||
               request.RemoveExtraBody is { Count: > 0 }
            ? request
            : null;
    }

    private static Dictionary<string, CodeAltaProviderModelRequestDocument>? NormalizeModelRequests(
        Dictionary<string, CodeAltaProviderModelRequestDocument>? requests)
    {
        if (requests is null)
        {
            return null;
        }

        var normalized = requests
            .Where(static entry => !string.IsNullOrWhiteSpace(entry.Key))
            .Select(static entry => KeyValuePair.Create(entry.Key.Trim(), NormalizeModelRequest(entry.Value)))
            .Where(static entry => entry.Value is not null)
            .ToDictionary(
                static entry => entry.Key,
                static entry => entry.Value!,
                StringComparer.OrdinalIgnoreCase);
        return normalized.Count == 0 ? null : normalized;
    }

    private static CodeAltaProviderModelRequestDocument? NormalizeModelRequest(CodeAltaProviderModelRequestDocument? request)
    {
        if (request is null)
        {
            return null;
        }

        request.Headers = NormalizeDictionary(request.Headers);
        request.RemoveHeaders = NormalizeList(request.RemoveHeaders);
        request.ExtraBody = NormalizeExtraBody(request.ExtraBody);
        request.RemoveExtraBody = NormalizeList(request.RemoveExtraBody);
        return request.Headers is { Count: > 0 } ||
               request.RemoveHeaders is { Count: > 0 } ||
               request.ExtraBody is { Count: > 0 } ||
               request.RemoveExtraBody is { Count: > 0 }
            ? request
            : null;
    }

    private static void PruneProviderDefaults(CodeAltaProviderDocument definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (definition.Enabled == GetDefaultProviderEnabled(definition.ProviderKey))
        {
            definition.Enabled = null;
        }

        if (string.Equals(definition.ProviderType, CodexSubscriptionProviderType, StringComparison.Ordinal))
        {
            if (string.Equals(definition.DisplayName, CodexSubscriptionDefaultDisplayName, StringComparison.Ordinal))
            {
                definition.DisplayName = null;
            }

            if (string.Equals(definition.ApiUrl, CodexSubscriptionDefaultApiUrl, StringComparison.Ordinal))
            {
                definition.ApiUrl = null;
            }

            if (string.Equals(definition.AuthSource, CodexSubscriptionDefaultAuthSource, StringComparison.Ordinal))
            {
                definition.AuthSource = null;
            }

            if (definition.MaxConcurrentRequests == CodexSubscriptionDefaultMaxConcurrentRequests)
            {
                definition.MaxConcurrentRequests = null;
            }

            if (definition.ServiceTier == "default")
            {
                definition.ServiceTier = null;
            }

            if (definition.WebSearch == "cached")
            {
                definition.WebSearch = null;
            }

            if (definition.IncludeEncryptedReasoning == true)
            {
                definition.IncludeEncryptedReasoning = null;
            }

            if (string.Equals(definition.ModelDiscovery, CodexSubscriptionDefaultModelDiscovery, StringComparison.Ordinal))
            {
                definition.ModelDiscovery = null;
            }

            if (string.Equals(definition.ResponseTransport, CodexSubscriptionDefaultResponseTransport, StringComparison.Ordinal))
            {
                definition.ResponseTransport = null;
            }

            if (definition.SendResponsesBetaHeader == false)
            {
                definition.SendResponsesBetaHeader = null;
            }

            if (definition.SendInstallationId == false)
            {
                definition.SendInstallationId = null;
            }

            if (string.Equals(definition.InstallationIdSource, CodexSubscriptionDefaultInstallationIdSource, StringComparison.Ordinal))
            {
                definition.InstallationIdSource = null;
            }
        }

        if (string.Equals(definition.ProviderType, CopilotDirectProviderType, StringComparison.Ordinal))
        {
            if (string.Equals(definition.DisplayName, CopilotDirectDefaultDisplayName, StringComparison.Ordinal))
            {
                definition.DisplayName = null;
            }

            if (string.Equals(definition.AuthSource, CopilotDirectDefaultAuthSource, StringComparison.Ordinal))
            {
                definition.AuthSource = null;
            }

            if (string.Equals(definition.ModelDiscovery, CopilotDirectDefaultModelDiscovery, StringComparison.Ordinal))
            {
                definition.ModelDiscovery = null;
            }

            if (definition.EnableModelPolicies == false)
            {
                definition.EnableModelPolicies = null;
            }

            if (definition.IncludePreviewModels == false)
            {
                definition.IncludePreviewModels = null;
            }
        }

        if ((string.Equals(definition.ProviderType, ClaudeCodeProviderType, StringComparison.Ordinal) &&
             string.Equals(definition.DisplayName, ClaudeCodeDefaultDisplayName, StringComparison.Ordinal)) ||
            (string.Equals(definition.ProviderType, MistralVibeProviderType, StringComparison.Ordinal) &&
             string.Equals(definition.DisplayName, MistralVibeDefaultDisplayName, StringComparison.Ordinal)))
        {
            definition.DisplayName = null;
        }

        if (string.Equals(definition.ProviderType, XaiDirectProviderType, StringComparison.Ordinal))
        {
            if (string.Equals(definition.DisplayName, XaiDirectDefaultDisplayName, StringComparison.Ordinal))
            {
                definition.DisplayName = null;
            }

            if (string.Equals(definition.AuthSource, XaiDirectDefaultAuthSource, StringComparison.Ordinal))
            {
                definition.AuthSource = null;
            }

            if (string.Equals(definition.ModelDiscovery, XaiDirectDefaultModelDiscovery, StringComparison.Ordinal))
            {
                definition.ModelDiscovery = null;
            }
        }

        if ((string.Equals(definition.ProviderType, CodexSubscriptionProviderType, StringComparison.Ordinal) ||
             string.Equals(definition.ProviderType, CopilotDirectProviderType, StringComparison.Ordinal)) &&
            definition.Experimental == false)
        {
            definition.Experimental = null;
        }

        definition.Compaction = PruneCompactionDefaults(definition.Compaction);
    }

    private static bool CanPersistProviderEntry(CodeAltaProviderDocument definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        return definition.Enabled is not null ||
               !string.IsNullOrWhiteSpace(definition.DisplayName) ||
               !string.IsNullOrWhiteSpace(definition.Icon) ||
               !string.IsNullOrWhiteSpace(definition.Color) ||
               !string.IsNullOrWhiteSpace(definition.ProviderType) ||
               !string.IsNullOrWhiteSpace(definition.Model) ||
               !string.IsNullOrWhiteSpace(definition.ReasoningEffort) ||
               definition.ContextSize is not null ||
               !string.IsNullOrWhiteSpace(definition.ApiKey) ||
               !string.IsNullOrWhiteSpace(definition.ApiKeyEnv) ||
               !string.IsNullOrWhiteSpace(definition.ApiKeySecret) ||
               !string.IsNullOrWhiteSpace(definition.ApiUrl) ||
               definition.NetworkTimeoutSeconds is not null ||
               !string.IsNullOrWhiteSpace(definition.Command) ||
               definition.Arguments is { Count: > 0 } ||
               !string.IsNullOrWhiteSpace(definition.PermissionMode) ||
               !string.IsNullOrWhiteSpace(definition.Sandbox) ||
               !string.IsNullOrWhiteSpace(definition.AnthropicApiKey) ||
               definition.DisableClaudeMds is not null ||
               definition.UseNativeMemory is not null ||
               definition.NativeSubagents is not null ||
               definition.RefusalFallback is not null ||
               !string.IsNullOrWhiteSpace(definition.PromptCacheTtl) ||
               !string.IsNullOrWhiteSpace(definition.ConfigDir) ||
               definition.Env is { Count: > 0 } ||
               !string.IsNullOrWhiteSpace(definition.CodexHome) ||
               !string.IsNullOrWhiteSpace(definition.CodexCliProvider) ||
               !string.IsNullOrWhiteSpace(definition.GitHubEnterpriseUrl) ||
               !string.IsNullOrWhiteSpace(definition.GitHubTokenEnv) ||
               !string.IsNullOrWhiteSpace(definition.CopilotTokenEnv) ||
               definition.EnableModelPolicies is not null ||
               definition.IncludePreviewModels is not null ||
               definition.ProtocolTrace == true ||
               !string.IsNullOrWhiteSpace(definition.AuthSource) ||
               !string.IsNullOrWhiteSpace(definition.AccountId) ||
               definition.MaxConcurrentRequests is not null ||
               !string.IsNullOrWhiteSpace(definition.TextVerbosity) ||
               !string.IsNullOrWhiteSpace(definition.Api) ||
               !string.IsNullOrWhiteSpace(definition.ServiceTier) ||
               !string.IsNullOrWhiteSpace(definition.WebSearch) ||
               definition.IncludeEncryptedReasoning is not null ||
               !string.IsNullOrWhiteSpace(definition.ModelDiscovery) ||
               !string.IsNullOrWhiteSpace(definition.ResponseTransport) ||
               definition.SendResponsesBetaHeader is not null ||
               definition.SendInstallationId is not null ||
               !string.IsNullOrWhiteSpace(definition.InstallationIdSource) ||
               definition.Experimental is not null ||
               !string.IsNullOrWhiteSpace(definition.OrganizationId) ||
               !string.IsNullOrWhiteSpace(definition.ProjectId) ||
               !string.IsNullOrWhiteSpace(definition.Project) ||
               !string.IsNullOrWhiteSpace(definition.Location) ||
               !string.IsNullOrWhiteSpace(definition.ModelsDevProviderId) ||
               !string.IsNullOrWhiteSpace(definition.SingleModelId) ||
               !string.IsNullOrWhiteSpace(definition.ModelsIncludeRegex) ||
               definition.SortModels is not null ||
               !string.IsNullOrWhiteSpace(definition.ModelsOrder) ||
               definition.ModelsHide is { Count: > 0 } ||
               definition.ModelsShow is { Count: > 0 } ||
               definition.ExtraBody is { Count: > 0 } ||
               definition.Request is not null ||
               definition.Profile is not null ||
               definition.Compaction is not null ||
               definition.ModelOverrides is { Count: > 0 } ||
               definition.ModelRequest is { Count: > 0 };
    }

    private static HashSet<string> LoadEnabledProviderKeys(IEnumerable<CodeAltaProviderDocument> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        return definitions
            .Select(CloneProviderDefinition)
            .Select(static definition =>
            {
                CompleteAndValidateProviderDefinition(definition);
                return definition;
            })
            .Where(static definition => definition.Enabled != false)
            .Select(static definition => definition.ProviderKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void ValidateProviderCredentialsForSave(CodeAltaProviderDocument definition)
    {
        if (definition.Enabled == false)
        {
            return;
        }

        switch (definition.ProviderType)
        {
            case "openai-chat":
            case "openai-responses":
            case "azure-openai":
            case "anthropic":
            case "google-genai":
                if (string.IsNullOrWhiteSpace(definition.ApiKey) &&
                    string.IsNullOrWhiteSpace(definition.ApiKeyEnv) &&
                    string.IsNullOrWhiteSpace(definition.ApiKeySecret))
                {
                    throw new InvalidOperationException($"providers.{definition.ProviderKey} requires api_key, api_key_secret or api_key_env when enabled.");
                }

                break;
        }
    }

    /// <summary>
    /// Copies a provider definition, with its tables and lists, as it is: no default is filled in.
    /// </summary>
    /// <param name="definition">The definition to copy.</param>
    /// <returns>A copy that shares nothing the caller can change with <paramref name="definition"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
    public static CodeAltaProviderDocument CloneProviderDefinition(CodeAltaProviderDocument definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        return new CodeAltaProviderDocument
        {
            ProviderKey = definition.ProviderKey,
            Enabled = definition.Enabled,
            DisplayName = definition.DisplayName,
            Icon = definition.Icon,
            Color = definition.Color,
            ProviderType = definition.ProviderType,
            Model = definition.Model,
            ReasoningEffort = definition.ReasoningEffort,
            ContextSize = definition.ContextSize,
            ApiKey = definition.ApiKey,
            ApiKeyEnv = definition.ApiKeyEnv,
            ApiKeySecret = definition.ApiKeySecret,
            ApiUrl = definition.ApiUrl,
            NetworkTimeoutSeconds = definition.NetworkTimeoutSeconds,
            Command = definition.Command,
            Arguments = definition.Arguments is null ? null : [.. definition.Arguments],
            PermissionMode = definition.PermissionMode,
            Sandbox = definition.Sandbox,
            CodeMode = definition.CodeMode,
            AnthropicApiKey = definition.AnthropicApiKey,
            DisableClaudeMds = definition.DisableClaudeMds,
            UseNativeMemory = definition.UseNativeMemory,
            NativeSubagents = definition.NativeSubagents,
            RefusalFallback = definition.RefusalFallback,
            PromptCacheTtl = definition.PromptCacheTtl,
            ConfigDir = definition.ConfigDir,
            Env = definition.Env is null ? null : new Dictionary<string, string>(definition.Env, StringComparer.Ordinal),
            CodexHome = definition.CodexHome,
            CodexCliProvider = definition.CodexCliProvider,
            GitHubEnterpriseUrl = definition.GitHubEnterpriseUrl,
            GitHubTokenEnv = definition.GitHubTokenEnv,
            CopilotTokenEnv = definition.CopilotTokenEnv,
            EnableModelPolicies = definition.EnableModelPolicies,
            IncludePreviewModels = definition.IncludePreviewModels,
            ProtocolTrace = definition.ProtocolTrace,
            AuthSource = definition.AuthSource,
            AccountId = definition.AccountId,
            MaxConcurrentRequests = definition.MaxConcurrentRequests,
            TextVerbosity = definition.TextVerbosity,
            Api = definition.Api,
            ServiceTier = definition.ServiceTier,
            WebSearch = definition.WebSearch,
            IncludeEncryptedReasoning = definition.IncludeEncryptedReasoning,
            ModelDiscovery = definition.ModelDiscovery,
            ResponseTransport = definition.ResponseTransport,
            SendResponsesBetaHeader = definition.SendResponsesBetaHeader,
            SendInstallationId = definition.SendInstallationId,
            InstallationIdSource = definition.InstallationIdSource,
            Experimental = definition.Experimental,
            OrganizationId = definition.OrganizationId,
            ProjectId = definition.ProjectId,
            Project = definition.Project,
            Location = definition.Location,
            ModelsDevProviderId = definition.ModelsDevProviderId,
            SingleModelId = definition.SingleModelId,
            Server = definition.Server,
            ModelsIncludeRegex = definition.ModelsIncludeRegex,
            SortModels = definition.SortModels,
            ModelsOrder = definition.ModelsOrder,
            ModelsHide = definition.ModelsHide is null ? null : [.. definition.ModelsHide],
            ModelsShow = definition.ModelsShow is null ? null : [.. definition.ModelsShow],
            ExtraBody = CloneExtraBody(definition.ExtraBody),
            Request = CloneRequest(definition.Request),
            Profile = CloneProfile(definition.Profile),
            Compaction = CloneCompaction(definition.Compaction),
            ModelOverrides = CloneModelOverrides(definition.ModelOverrides),
            ModelRequest = CloneModelRequests(definition.ModelRequest),
        };
    }

    private static CodeAltaProviderRequestDocument? CloneRequest(CodeAltaProviderRequestDocument? request)
    {
        if (request is null)
        {
            return null;
        }

        return new CodeAltaProviderRequestDocument
        {
            Headers = request.Headers is null ? null : new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase),
            RemoveHeaders = request.RemoveHeaders is null ? null : [.. request.RemoveHeaders],
            ExtraBody = CloneExtraBody(request.ExtraBody),
            RemoveExtraBody = request.RemoveExtraBody is null ? null : [.. request.RemoveExtraBody],
        };
    }

    private static CodeAltaProviderProfileDocument? CloneProfile(CodeAltaProviderProfileDocument? profile)
    {
        if (profile is null)
        {
            return null;
        }

        return new CodeAltaProviderProfileDocument
        {
            SupportsDeveloperRole = profile.SupportsDeveloperRole,
            SupportsStore = profile.SupportsStore,
            SupportsReasoningEffort = profile.SupportsReasoningEffort,
            SupportsParallelToolCalls = profile.SupportsParallelToolCalls,
            StreamsUsage = profile.StreamsUsage,
            SupportsThoughtSignatures = profile.SupportsThoughtSignatures,
            RequiresToolResultName = profile.RequiresToolResultName,
            RequiresAssistantAfterToolResult = profile.RequiresAssistantAfterToolResult,
            SupportsToolResultImages = profile.SupportsToolResultImages,
            SupportsCacheControl = profile.SupportsCacheControl,
            SupportsToolDeferral = profile.SupportsToolDeferral,
            SupportsStrictTools = profile.SupportsStrictTools,
            ThinkingFormat = profile.ThinkingFormat,
            MaxTokensFieldName = profile.MaxTokensFieldName,
            ReasoningFieldNames = profile.ReasoningFieldNames is null ? null : [.. profile.ReasoningFieldNames],
            ReasoningInputFieldName = profile.ReasoningInputFieldName,
        };
    }

    private static TomlTable? NormalizeExtraBody(TomlTable? extraBody)
        => CloneExtraBody(extraBody);

    private static TomlTable? CloneExtraBody(TomlTable? extraBody)
    {
        if (extraBody is null || extraBody.Count == 0)
        {
            return null;
        }

        var clone = new TomlTable(extraBody.Kind == ObjectKind.InlineTable);
        foreach (var entry in extraBody)
        {
            if (string.IsNullOrWhiteSpace(entry.Key))
            {
                continue;
            }

            clone[entry.Key.Trim()] = CloneExtraBodyValue(entry.Value)!;
        }

        return clone.Count == 0 ? null : clone;
    }

    private static object? CloneExtraBodyValue(object? value)
    {
        return value switch
        {
            null => null,
            TomlTable table => CloneExtraBody(table),
            TomlArray array => CloneExtraBodyArray(array),
            _ => value,
        };
    }

    private static TomlArray CloneExtraBodyArray(TomlArray array)
    {
        ArgumentNullException.ThrowIfNull(array);

        var clone = new TomlArray(array.Count);
        foreach (var item in array)
        {
            clone.Add(CloneExtraBodyValue(item));
        }

        return clone;
    }

    private static CodeAltaProviderCompactionDocument CloneCompaction(CodeAltaProviderCompactionDocument? compaction)
    {
        return compaction is null
            ? new CodeAltaProviderCompactionDocument()
            : new CodeAltaProviderCompactionDocument
            {
                Enabled = compaction.Enabled,
                Ratio = compaction.Ratio,
                SummaryOutputRatio = compaction.SummaryOutputRatio,
                PostCompactionTargetRatio = compaction.PostCompactionTargetRatio,
                SummaryShareOfTarget = compaction.SummaryShareOfTarget,
                FileContextShareOfSummaryTarget = compaction.FileContextShareOfSummaryTarget,
                KeepLastUserMessage = compaction.KeepLastUserMessage,
                AllowSplitTurn = compaction.AllowSplitTurn,
            };
    }

    private static CodeAltaProviderCompactionDocument? NormalizeCompaction(CodeAltaProviderCompactionDocument? compaction)
    {
        if (compaction is null)
        {
            return null;
        }

        var normalized = CloneCompaction(compaction);
        return IsEmptyCompaction(normalized) ? null : normalized;
    }

    private static CodeAltaProviderCompactionDocument? PruneCompactionDefaults(CodeAltaProviderCompactionDocument? compaction)
    {
        if (compaction is null)
        {
            return null;
        }

        var pruned = CloneCompaction(compaction);

        if (pruned.Enabled == AgentCompactionSettings.DefaultEnabled)
        {
            pruned.Enabled = null;
        }

        if (pruned.Ratio == AgentCompactionSettings.DefaultRatio)
        {
            pruned.Ratio = null;
        }

        if (pruned.SummaryOutputRatio == AgentCompactionSettings.DefaultSummaryOutputRatio)
        {
            pruned.SummaryOutputRatio = null;
        }

        if (pruned.PostCompactionTargetRatio == AgentCompactionSettings.DefaultPostCompactionTargetRatio)
        {
            pruned.PostCompactionTargetRatio = null;
        }

        if (pruned.SummaryShareOfTarget == AgentCompactionSettings.DefaultSummaryShareOfTarget)
        {
            pruned.SummaryShareOfTarget = null;
        }

        if (pruned.FileContextShareOfSummaryTarget == AgentCompactionSettings.DefaultFileContextShareOfSummaryTarget)
        {
            pruned.FileContextShareOfSummaryTarget = null;
        }

        if (pruned.KeepLastUserMessage == AgentCompactionSettings.DefaultKeepLastUserMessage)
        {
            pruned.KeepLastUserMessage = null;
        }

        if (pruned.AllowSplitTurn == AgentCompactionSettings.DefaultAllowSplitTurn)
        {
            pruned.AllowSplitTurn = null;
        }

        return IsEmptyCompaction(pruned) ? null : pruned;
    }

    private static bool IsEmptyCompaction(CodeAltaProviderCompactionDocument compaction)
    {
        ArgumentNullException.ThrowIfNull(compaction);

        return compaction.Enabled is null &&
               compaction.Ratio is null &&
               compaction.SummaryOutputRatio is null &&
               compaction.PostCompactionTargetRatio is null &&
               compaction.SummaryShareOfTarget is null &&
               compaction.FileContextShareOfSummaryTarget is null &&
               compaction.KeepLastUserMessage is null &&
               compaction.AllowSplitTurn is null;
    }

    private static CodeAltaProviderCompactionDocument NormalizeAndCompleteCompactionSettings(
        CodeAltaProviderCompactionDocument? compaction,
        CodeAltaProviderCompactionDocument? inherited)
    {
        var merged = CloneCompaction(inherited);
        var normalized = compaction is null ? null : CloneCompaction(compaction);

        if (normalized is not null)
        {
            merged.Enabled = normalized.Enabled ?? merged.Enabled;
            merged.Ratio = normalized.Ratio ?? merged.Ratio;
            merged.SummaryOutputRatio = normalized.SummaryOutputRatio ?? merged.SummaryOutputRatio;
            merged.PostCompactionTargetRatio = normalized.PostCompactionTargetRatio ?? merged.PostCompactionTargetRatio;
            merged.SummaryShareOfTarget = normalized.SummaryShareOfTarget ?? merged.SummaryShareOfTarget;
            merged.FileContextShareOfSummaryTarget = normalized.FileContextShareOfSummaryTarget ?? merged.FileContextShareOfSummaryTarget;
            merged.KeepLastUserMessage = normalized.KeepLastUserMessage ?? merged.KeepLastUserMessage;
            merged.AllowSplitTurn = normalized.AllowSplitTurn ?? merged.AllowSplitTurn;
        }

        merged.Enabled ??= AgentCompactionSettings.DefaultEnabled;
        merged.Ratio ??= AgentCompactionSettings.DefaultRatio;
        merged.SummaryOutputRatio ??= AgentCompactionSettings.DefaultSummaryOutputRatio;
        merged.PostCompactionTargetRatio ??= AgentCompactionSettings.DefaultPostCompactionTargetRatio;
        merged.SummaryShareOfTarget ??= AgentCompactionSettings.DefaultSummaryShareOfTarget;
        merged.FileContextShareOfSummaryTarget ??= AgentCompactionSettings.DefaultFileContextShareOfSummaryTarget;
        merged.KeepLastUserMessage ??= AgentCompactionSettings.DefaultKeepLastUserMessage;
        merged.AllowSplitTurn ??= AgentCompactionSettings.DefaultAllowSplitTurn;

        ValidateCompaction(merged);
        return merged;
    }

    private static void ValidateCompaction(CodeAltaProviderCompactionDocument compaction)
    {
        ArgumentNullException.ThrowIfNull(compaction);

        if (compaction.Ratio is not > 0 or > 1)
        {
            throw new InvalidOperationException("provider compaction ratio must be > 0 and <= 1.");
        }

        if (compaction.SummaryOutputRatio is not > 0 ||
            compaction.SummaryOutputRatio > AgentCompactionSettings.MaxSummaryOutputRatio)
        {
            throw new InvalidOperationException(
                FormattableString.Invariant($"provider compaction summary_output_ratio must be > 0 and <= {AgentCompactionSettings.MaxSummaryOutputRatio:0.##}."));
        }

        if (compaction.PostCompactionTargetRatio is not > 0 ||
            compaction.PostCompactionTargetRatio > AgentCompactionSettings.MaxPostCompactionTargetRatio)
        {
            throw new InvalidOperationException(
                FormattableString.Invariant($"provider compaction post_compaction_target_ratio must be > 0 and <= {AgentCompactionSettings.MaxPostCompactionTargetRatio:0.##}."));
        }

        if (compaction.SummaryShareOfTarget is not > 0 ||
            compaction.SummaryShareOfTarget > AgentCompactionSettings.MaxSummaryShareOfTarget)
        {
            throw new InvalidOperationException(
                FormattableString.Invariant($"provider compaction summary_share_of_target must be > 0 and <= {AgentCompactionSettings.MaxSummaryShareOfTarget:0.##}."));
        }

        if (compaction.FileContextShareOfSummaryTarget is not >= 0 ||
            compaction.FileContextShareOfSummaryTarget > AgentCompactionSettings.MaxFileContextShareOfSummaryTarget)
        {
            throw new InvalidOperationException(
                FormattableString.Invariant($"provider compaction file_context_share_of_summary_target must be >= 0 and <= {AgentCompactionSettings.MaxFileContextShareOfSummaryTarget:0.##}."));
        }
    }

    private static Dictionary<string, CodeAltaProviderModelOverrideDocument>? CloneModelOverrides(
        Dictionary<string, CodeAltaProviderModelOverrideDocument>? overrides)
    {
        if (overrides is null)
        {
            return null;
        }

        return overrides.ToDictionary(
            static entry => entry.Key,
            static entry => new CodeAltaProviderModelOverrideDocument
            {
                DisplayName = entry.Value.DisplayName,
                Description = entry.Value.Description,
                ContextWindow = entry.Value.ContextWindow,
                InputTokenLimit = entry.Value.InputTokenLimit,
                OutputTokenLimit = entry.Value.OutputTokenLimit,
                MaxTokens = entry.Value.MaxTokens,
                SupportsReasoning = entry.Value.SupportsReasoning,
                SupportsToolCall = entry.Value.SupportsToolCall,
                SupportsAttachments = entry.Value.SupportsAttachments,
                SupportsStructuredOutput = entry.Value.SupportsStructuredOutput,
                Sandbox = entry.Value.Sandbox,
                CodeMode = entry.Value.CodeMode,
            },
            StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, CodeAltaProviderModelRequestDocument>? CloneModelRequests(
        Dictionary<string, CodeAltaProviderModelRequestDocument>? requests)
    {
        if (requests is null || requests.Count == 0)
        {
            return null;
        }

        var clone = new Dictionary<string, CodeAltaProviderModelRequestDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in requests)
        {
            var request = CloneModelRequest(entry.Value);
            if (!string.IsNullOrWhiteSpace(entry.Key) && request is not null)
            {
                clone[entry.Key.Trim()] = request;
            }
        }

        return clone.Count == 0 ? null : clone;
    }

    private static CodeAltaProviderModelRequestDocument? CloneModelRequest(CodeAltaProviderModelRequestDocument? request)
    {
        if (request is null)
        {
            return null;
        }

        return new CodeAltaProviderModelRequestDocument
        {
            Headers = request.Headers is null ? null : new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase),
            RemoveHeaders = request.RemoveHeaders is null ? null : [.. request.RemoveHeaders],
            ExtraBody = CloneExtraBody(request.ExtraBody),
            RemoveExtraBody = request.RemoveExtraBody is null ? null : [.. request.RemoveExtraBody],
        };
    }

    private static void ThrowIfLegacyConfigShapeDetected(string content, string? sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        // A legacy key is a key: the text of a string value (the prompt of an automation, a description) is not one.
        var normalized = MaskTomlStrings(content).ToLowerInvariant();
        string[] legacyMarkers =
        [
            "[backends",
            "[raw_api",
            "wire_api =",
            "base_uri =",
            "use_vertex_ai =",
            "default_responses =",
            "default_chat =",
            "is_default =",
            "\nprovider =",
        ];

        int FindMarker(string text) => text.StartsWith("provider =", StringComparison.Ordinal)
            ? 0
            : legacyMarkers
                .Select(marker => text.IndexOf(marker, StringComparison.Ordinal))
                .Where(static index => index >= 0)
                .DefaultIfEmpty(-1)
                .Min();

        var markerOffset = FindMarker(normalized);
        if (markerOffset >= 0 && PluginSourceConfig.MayContainSection(content))
        {
            // An unknown field of one plugin source invalidates that claim, not the whole configuration.
            markerOffset = FindMarker(ConfigTableSyntax.MaskSection(content, normalized, PluginSourceConfig.Section));
        }

        if (markerOffset >= 0)
        {
            if (normalized[markerOffset] == '\n')
            {
                markerOffset++;
            }

            var position = GetTomlTextPosition(content, markerOffset);
            var span = new TomlSourceSpan(sourcePath ?? string.Empty, position, position);
            throw new TomlException(
                span,
                "Legacy CodeAlta config keys are no longer supported. Migrate to [chat].default_provider, providers.<key>.type, and providers.<key>.api_url.");
        }
    }

    /// <summary>
    /// Returns the content with the text of every TOML string replaced by spaces, offsets and line breaks unchanged.
    /// </summary>
    internal static string MaskTomlStrings(string content)
    {
        var masked = content.ToCharArray();
        var index = 0;
        while (index < masked.Length)
        {
            var current = masked[index];
            if (current == '#')
            {
                // A comment runs to the end of its line; a quote in it opens nothing.
                while (index < masked.Length && masked[index] != '\n') index++;
            }
            else if (current is '"' or '\'')
            {
                var multiline = index + 2 < masked.Length && masked[index + 1] == current && masked[index + 2] == current;
                index += multiline ? 3 : 1;
                while (index < masked.Length)
                {
                    if (masked[index] == current && (!multiline
                        || index + 2 < masked.Length && masked[index + 1] == current && masked[index + 2] == current))
                    {
                        index += multiline ? 3 : 1;
                        break;
                    }

                    // An unterminated single-line string ends with its line, as it does for the parser.
                    if (!multiline && masked[index] == '\n') break;
                    if (current == '"' && masked[index] == '\\' && index + 1 < masked.Length && masked[index + 1] is not ('\r' or '\n'))
                    {
                        masked[index++] = ' ';
                    }

                    if (masked[index] is not ('\r' or '\n')) masked[index] = ' ';
                    index++;
                }
            }
            else
            {
                index++;
            }
        }

        return new string(masked);
    }

    private static TomlTextPosition GetTomlTextPosition(string content, int offset)
    {
        var clampedOffset = Math.Clamp(offset, 0, content.Length);
        var line = 0;
        var column = 0;
        for (var i = 0; i < clampedOffset; i++)
        {
            if (content[i] == '\n')
            {
                line++;
                column = 0;
            }
            else if (content[i] != '\r')
            {
                column++;
            }
        }

        return new TomlTextPosition(clampedOffset, line, column);
    }
}
