using System.Text.Json.Serialization;
using Tomlyn.Model;

namespace CodeAlta.Catalog;

/// <summary>
/// A provider of a configuration file whose type this version does not know.
/// </summary>
/// <param name="ProviderKey">The normalized provider key.</param>
/// <param name="ProviderType">The type as the file writes it.</param>
public sealed record CodeAltaUnsupportedProvider(string ProviderKey, string ProviderType);

/// <summary>
/// Represents the top-level CodeAlta TOML configuration document.
/// </summary>
public sealed class CodeAltaConfigDocument
{
    /// <summary>
    /// Gets or sets chat-level defaults and preferences.
    /// </summary>
    [JsonPropertyName("chat")]
    public CodeAltaChatSettingsDocument? Chat { get; set; }

    /// <summary>
    /// Gets or sets configured provider definitions keyed by provider key.
    /// </summary>
    [JsonPropertyName("providers")]
    public Dictionary<string, CodeAltaProviderDocument>? Providers { get; set; }

    /// <summary>
    /// Gets or sets the providers of the file whose type this version does not know, which a newer version
    /// wrote. They are not among <see cref="Providers"/> and are not offered; their sections stay in the file
    /// as they are when it is saved.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<CodeAltaUnsupportedProvider> UnsupportedProviders { get; set; } = [];

    /// <summary>
    /// Gets or sets skill enablement settings.
    /// </summary>
    [JsonPropertyName("skills")]
    public CodeAltaSkillSettingsDocument? Skills { get; set; }

    /// <summary>
    /// Gets or sets plugin configuration keyed by plugin package id or built-in plugin id.
    /// </summary>
    [JsonPropertyName("plugins")]
    public Dictionary<string, CodeAltaPluginSettingsDocument>? Plugins { get; set; }

    /// <summary>
    /// Gets the nearest whole declaration per package, including invalid claims. The source writer alone edits these
    /// tables; ordinary typed saves leave the original TOML in place.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<PluginSourceDeclaration> PluginSources { get; internal set; } = [];

    /// <summary>
    /// Gets or sets where the git worktrees CodeAlta creates are placed. Read from the user's file only.
    /// </summary>
    [JsonPropertyName("worktrees")]
    public CodeAltaWorktreeSettingsDocument? Worktrees { get; set; }

    /// <summary>
    /// Gets or sets the choices for work items: the tasks agents propose, and plans. Most keys are read from the user's
    /// file only; <see cref="CodeAltaWorkItemSettingsDocument.PlansFolder"/> may also be overridden per project.
    /// </summary>
    [JsonPropertyName("work_items")]
    public CodeAltaWorkItemSettingsDocument? WorkItems { get; set; }

    /// <summary>Gets or sets profile storage policy, read from the user's configuration only.</summary>
    [JsonPropertyName("storage")]
    public CodeAltaStorageSettingsDocument? Storage { get; set; }

    /// <summary>Gets or sets the choices for sessions. Read from the user's file only.</summary>
    [JsonPropertyName("sessions")]
    public CodeAltaSessionSettingsDocument? Sessions { get; set; }

    /// <summary>Gets or sets the choices for the reviews of the user. Read from the user's file only.</summary>
    [JsonPropertyName("review")]
    public CodeAltaReviewSettingsDocument? Review { get; set; }

    /// <summary>
    /// Gets or sets the pseudonymization of what sessions send to their providers. The user's file turns it on for every
    /// session; a project file can only turn it on for the sessions of its project, never off.
    /// </summary>
    [JsonPropertyName("privacy")]
    public CodeAltaPrivacySettingsDocument? Privacy { get; set; }

    /// <summary>Gets or sets the choices for the commits agents make. Read from the user's file only.</summary>
    [JsonPropertyName("commits")]
    public CodeAltaCommitSettingsDocument? Commits { get; set; }

    /// <summary>
    /// Gets or sets what agents are told about the texts they write in an external system (a pull request comment,
    /// an issue, chat, email). Read from the user's file only.
    /// </summary>
    [JsonPropertyName("external_writing")]
    public CodeAltaExternalWritingSettingsDocument? ExternalWriting { get; set; }

    /// <summary>Gets or sets who this instance of CodeAlta is to the others that share a repository. Read from the user's file only.</summary>
    [JsonPropertyName("instance")]
    public CodeAltaInstanceSettingsDocument? Instance { get; set; }

    /// <summary>Gets or sets the choices for speech to prompt. Read from the user's file only.</summary>
    [JsonPropertyName("speech")]
    public CodeAltaSpeechSettingsDocument? Speech { get; set; }

    /// <summary>
    /// Gets or sets the choices for search. The global file holds them all; a project file can only turn the
    /// index off for its project (<c>enabled = false</c>).
    /// </summary>
    [JsonPropertyName("search")]
    public CodeAltaSearchSettingsDocument? Search { get; set; }

    /// <summary>Gets or sets the model tiers and the provider fallback. Read from the user's file only.</summary>
    [JsonPropertyName("models")]
    public CodeAltaModelSettingsDocument? Models { get; set; }

    /// <summary>Gets or sets the tools every session does without. Read from the user's file only.</summary>
    [JsonPropertyName("tools")]
    public CodeAltaToolSettingsDocument? Tools { get; set; }

    /// <summary>Gets or sets whether sessions get the tools of Code Mode. Read from the user's file only.</summary>
    [JsonPropertyName("code_mode")]
    public CodeAltaCodeModeSettingsDocument? CodeMode { get; set; }

    /// <summary>
    /// Gets or sets the sandbox of sessions: every session, and the profiles. Read from the user's file only: a
    /// repository would otherwise loosen its own sandbox.
    /// </summary>
    [JsonPropertyName("sandbox")]
    public CodeAltaSandboxSettingsDocument? Sandbox { get; set; }

    /// <summary>Gets or sets what the application writes to its log, by feature. Read from the user's file only.</summary>
    [JsonPropertyName("logging")]
    public CodeAltaLoggingSettingsDocument? Logging { get; set; }

    /// <summary>Gets or sets how CodeAlta and the programs it starts reach the network: its proxy. Read from the user's file only.</summary>
    [JsonPropertyName("network")]
    public CodeAltaNetworkSettingsDocument? Network { get; set; }

    /// <summary>Gets or sets the user sources of other tools. Only the global file controls these.</summary>
    [JsonPropertyName("other_tools")]
    public OtherToolsDiscoveryDocument? OtherTools { get; set; }

    /// <summary>Gets or sets instruction discovery and processing choices (<c>[instructions]</c>). Read from the user's file only.</summary>
    [JsonPropertyName("instructions")]
    public CodeAltaInstructionSettingsDocument? Instructions { get; set; }

    /// <summary>
    /// Gets or sets CodeAlta Memory choices (<c>[memory]</c>). The global file holds all settings; a project file
    /// may only set <c>enabled = false</c> to turn memory off for that project.
    /// </summary>
    [JsonPropertyName("memory")]
    public Memory.CodeAltaMemorySettingsDocument? Memory { get; set; }

    /// <summary>
    /// Gets or sets what the sessions of a project work under over the identity of their space: its CLI profiles,
    /// <c>[identity.cli.&lt;name&gt;]</c> with <c>env</c>, <c>check</c> and <c>login</c>. Read from a project file only, as a
    /// table, so that a value of another type is left out without making the rest of the file unreadable
    /// (<see cref="CodeAltaConfigStore.LoadProjectCliProfiles(string?)"/>).
    /// </summary>
    [JsonPropertyName("identity")]
    public TomlTable? Identity { get; set; }

    /// <summary>Gets or sets the <c>[env]</c> table of a project, whose variables go to each of its sessions.</summary>
    [JsonPropertyName("env")]
    public TomlTable? Env { get; set; }

    /// <summary>
    /// Gets or sets where the links of the sessions of a project open, over the setting of their space: <c>[links]</c> with
    /// <c>browser</c> and <c>profile</c>. Read from a project file only, as a table, so that a value of another type is left
    /// out without making the rest of the file unreadable (<see cref="CodeAltaConfigStore.LoadProjectLinks(string?)"/>).
    /// </summary>
    [JsonPropertyName("links")]
    public TomlTable? Links { get; set; }

    /// <summary>
    /// Gets or sets optional repository-shared visual appearance defaults (<c>[appearance]</c>: <c>scene</c>,
    /// <c>match_scene_theme</c>, <c>theme</c>, <c>darker</c>, <c>color_scheme</c>, <c>timeline_opacity</c>,
    /// <c>prompt_opacity</c>). Read from a project file only; activation requires explicit local user approval
    /// pinned by content digest in <see cref="Scenes.SceneTrustStore"/>.
    /// </summary>
    [JsonPropertyName("appearance")]
    public TomlTable? Appearance { get; set; }
}

/// <summary>Represents whether sessions get the tools of Code Mode.</summary>
public sealed class CodeAltaCodeModeSettingsDocument
{
    /// <summary>
    /// Gets or sets the mode: <c>off</c> (when absent), <c>on</c> for <c>exec</c> and <c>wait</c> beside the other tools, or
    /// <c>only</c> for them alone (the model calls the other tools through scripts).
    /// </summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }
}

/// <summary>Represents the tools every session does without.</summary>
public sealed class CodeAltaToolSettingsDocument
{
    /// <summary>Gets or sets the names of the tools turned off, such as <c>shell_command</c>.</summary>
    [JsonPropertyName("disabled")]
    public List<string>? Disabled { get; set; }
}

/// <summary>Represents the choices for speech to prompt.</summary>
public sealed class CodeAltaSpeechSettingsDocument
{
    /// <summary>Gets or sets whether the microphone of the prompt is offered; true when absent.</summary>
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    /// <summary>
    /// Gets or sets the id of a preset model or the address of a Hugging Face repository
    /// (<see cref="CodeAlta.Catalog.Speech.SpeechSettings.DefaultModel"/> when absent).
    /// </summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    /// <summary>
    /// Gets or sets what is done with the prompt when a dictation stops: <c>manual</c> (it stays for the user to
    /// send; when absent) or <c>on_stop</c> (it is sent).
    /// </summary>
    [JsonPropertyName("send")]
    public string? Send { get; set; }
}

/// <summary>Represents the choices for search.</summary>
public sealed class CodeAltaSearchSettingsDocument
{
    /// <summary>Gets or sets whether the index exists; true when absent. In a project file, false keeps the project out of it.</summary>
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    /// <summary>Gets or sets whether the prompts and final answers of sessions are indexed; true when absent.</summary>
    [JsonPropertyName("sessions")]
    public bool? Sessions { get; set; }

    /// <summary>Gets or sets whether search by meaning is on; false when absent.</summary>
    [JsonPropertyName("semantic")]
    public bool? Semantic { get; set; }

    /// <summary>Gets or sets the id of the embedding preset (<see cref="CodeAlta.Catalog.Search.SearchSettings.DefaultModel"/> when absent).</summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    /// <summary>Gets or sets how skills are listed in the prompt: <c>auto</c> (when absent), <c>full</c> or <c>compact</c>.</summary>
    [JsonPropertyName("prompt_catalog")]
    public string? PromptCatalog { get; set; }

    /// <summary>Gets or sets the Auto catalog's percentage of the context window.</summary>
    [JsonPropertyName("prompt_catalog_budget_percent")]
    public object? PromptCatalogBudgetPercent { get; set; }

    /// <summary>Gets or sets the minimum Auto catalog budget, in characters.</summary>
    [JsonPropertyName("prompt_catalog_min_chars")]
    public object? PromptCatalogMinChars { get; set; }

    /// <summary>Gets or sets the maximum Auto catalog budget, in characters.</summary>
    [JsonPropertyName("prompt_catalog_max_chars")]
    public object? PromptCatalogMaxChars { get; set; }

    /// <summary>Gets or sets the ids of the projects kept out of search.</summary>
    [JsonPropertyName("excluded_projects")]
    public List<string>? ExcludedProjects { get; set; }

    /// <summary>Gets or sets the ids of the spaces kept out of search.</summary>
    [JsonPropertyName("excluded_spaces")]
    public List<string>? ExcludedSpaces { get; set; }

    /// <summary>Gets or sets what was answered to the offer of search by meaning: <c>never</c>, <c>turned_off</c> or <c>later:&lt;date&gt;</c>.</summary>
    [JsonPropertyName("meaning_offer")]
    public string? MeaningOffer { get; set; }

    /// <summary>Gets or sets how many batches search by meaning embeds at once, each in a worker of its own; 2 when absent.</summary>
    [JsonPropertyName("parallelism")]
    public int? Parallelism { get; set; }
}

/// <summary>Represents the choices for sessions.</summary>
public sealed class CodeAltaSessionSettingsDocument
{
    /// <summary>
    /// Gets or sets how a session nobody named is titled: <c>first_prompt</c>, <c>last_message</c> or <c>model</c>
    /// (<see cref="CodeAlta.Agent.AgentSessionTitles.DefaultMode"/> when absent).
    /// </summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>
    /// Gets or sets whether the model of a session the user writes in suggests the next prompt at the end of each
    /// turn; true when absent.
    /// </summary>
    [JsonPropertyName("prompt_suggestions")]
    public bool? PromptSuggestions { get; set; }

    /// <summary>
    /// Gets or sets whether the window lists the Claude Code conversations started in VS Code or a terminal that no
    /// session continues, to import them; true when absent.
    /// </summary>
    [JsonPropertyName("claude_code_conversations")]
    public bool? ClaudeCodeConversations { get; set; }

    /// <summary>
    /// Gets or sets the archive policies: which sessions CodeAlta archives by itself, by their labels or by the automation
    /// that started them. Read from the user's file, for the sessions of every project and the chats, and from the file of
    /// a project, for its own sessions, so that a team shares them.
    /// </summary>
    [JsonPropertyName("archive_policies")]
    public List<CodeAltaSessionArchivePolicyDocument>? ArchivePolicies { get; set; }
}

/// <summary>
/// Represents one archive policy (<c>[[sessions.archive_policies]]</c>): the sessions it applies to, and when they are
/// archived. A session is archived, never deleted.
/// </summary>
public sealed class CodeAltaSessionArchivePolicyDocument
{
    /// <summary>Gets or sets the labels for sessions whose sessions it applies to, by their id; a label under one of them counts too.</summary>
    [JsonPropertyName("labels")]
    public List<string>? Labels { get; set; }

    /// <summary>Gets or sets the automations whose runs it applies to, by their id or their name.</summary>
    [JsonPropertyName("automations")]
    public List<string>? Automations { get; set; }

    /// <summary>Gets or sets how many days a session stays inactive before it is archived; null for no age.</summary>
    [JsonPropertyName("older_than_days")]
    public int? OlderThanDays { get; set; }

    /// <summary>Gets or sets how many of its sessions, the most recently active, are never archived; null for no such number.</summary>
    [JsonPropertyName("keep_last")]
    public int? KeepLast { get; set; }
}

/// <summary>Represents the choices for the reviews of the user.</summary>
public sealed class CodeAltaReviewSettingsDocument
{
    /// <summary>
    /// Gets or sets whether the user reviews the changes of every session before an agent commits them; false when
    /// absent. A session can turn it on or off for itself.
    /// </summary>
    [JsonPropertyName("before_commit")]
    public bool? BeforeCommit { get; set; }
}

/// <summary>Represents the pseudonymization of what sessions send to their providers.</summary>
public sealed class CodeAltaPrivacySettingsDocument
{
    /// <summary>
    /// Gets or sets whether the sessions are confidential: what they send to their provider is pseudonymized first, and
    /// nothing is sent when it cannot be. False when absent.
    /// </summary>
    [JsonPropertyName("pseudonymize")]
    public bool? Pseudonymize { get; set; }
}

/// <summary>Represents the choices for the commits agents make.</summary>
public sealed class CodeAltaCommitSettingsDocument
{
    /// <summary>
    /// Gets or sets whether agents end the message of their commits with the <c>Co-authored-by</c> line of CodeAlta; true
    /// when absent.
    /// </summary>
    [JsonPropertyName("co_author")]
    public bool? CoAuthor { get; set; }

    /// <summary>
    /// Gets or sets the trailer that ends the message of a commit, one line such as <c>Co-authored-by: Name &lt;email&gt;</c>;
    /// the one of CodeAlta when absent.
    /// </summary>
    [JsonPropertyName("co_author_trailer")]
    public string? CoAuthorTrailer { get; set; }
}

/// <summary>Represents who this instance of CodeAlta is to the others that share a repository (<c>[instance]</c>).</summary>
public sealed class CodeAltaInstanceSettingsDocument
{
    /// <summary>
    /// Gets or sets the id of the instance (see <see cref="InstanceIds"/>), shown in the labels and git refs of the
    /// repositories it takes work from; made up the first time it is read when absent.
    /// </summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }
}

/// <summary>Represents what agents are told about the texts they write in an external system on the user's behalf.</summary>
public sealed class CodeAltaExternalWritingSettingsDocument
{
    /// <summary>
    /// Gets or sets whether agents are told to say that such a text comes from CodeAlta, with <see cref="Instruction"/>;
    /// true when absent.
    /// </summary>
    [JsonPropertyName("attribution")]
    public bool? Attribution { get; set; }

    /// <summary>Gets or sets the instruction agents are told, on one line; the one of CodeAlta when absent.</summary>
    [JsonPropertyName("instruction")]
    public string? Instruction { get; set; }
}

/// <summary>
/// Represents what the application writes to its log, from the global <c>[logging]</c> table: a level for every
/// feature, and the level of some features (<c>[logging.features]</c>) over it.
/// </summary>
public sealed class CodeAltaLoggingSettingsDocument
{
    /// <summary>Gets or sets the least severe level written for a feature the file does not name; <c>info</c> when absent.</summary>
    [JsonPropertyName("level")]
    public string? Level { get; set; }

    /// <summary>Gets or sets the level of a feature, by the id of the feature (<c>issues = "debug"</c>).</summary>
    [JsonPropertyName("features")]
    public Dictionary<string, string>? Features { get; set; }
}

/// <summary>Represents how CodeAlta and the programs it starts reach the network, from the global <c>[network]</c> table.</summary>
public sealed class CodeAltaNetworkSettingsDocument
{
    /// <summary>Gets or sets the proxy, <c>[network.proxy]</c>; as the system says when absent.</summary>
    [JsonPropertyName("proxy")]
    public CodeAltaProxySettingsDocument? Proxy { get; set; }
}

/// <summary>Represents the proxy of CodeAlta, <c>[network.proxy]</c> (<see cref="CodeAlta.Catalog.Network.ProxySettings"/>).</summary>
public sealed class CodeAltaProxySettingsDocument
{
    /// <summary>Gets or sets the mode: <c>system</c> (when absent), <c>none</c> or <c>manual</c>.</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>Gets or sets the address of the manual proxy, such as <c>http://proxy.example.com:8080</c>.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>Gets or sets the hosts, domains, addresses and CIDR ranges reached without the manual proxy.</summary>
    [JsonPropertyName("no_proxy")]
    public List<string>? NoProxy { get; set; }

    /// <summary>Gets or sets how CodeAlta signs in to the manual proxy: <c>none</c> (when absent), <c>account</c> or <c>password</c>.</summary>
    [JsonPropertyName("authentication")]
    public string? Authentication { get; set; }

    /// <summary>Gets or sets the user name of the <c>password</c> authentication.</summary>
    [JsonPropertyName("user")]
    public string? User { get; set; }

    /// <summary>Gets or sets the name of the CodeAlta secret that keeps the password of the <c>password</c> authentication.</summary>
    [JsonPropertyName("password_secret")]
    public string? PasswordSecret { get; set; }
}

/// <summary>Global-only automatic storage maintenance preferences.</summary>
public sealed class CodeAltaStorageSettingsDocument
{
    /// <summary>Gets or sets whether startup clears this instance's scratchpad; true when absent.</summary>
    [JsonPropertyName("clear_scratchpad_on_startup")]
    public bool? ClearScratchpadOnStartup { get; set; }

    /// <summary>Gets or sets session retention; three calendar months when absent.</summary>
    [JsonPropertyName("session_retention")]
    public CodeAltaSessionRetentionSettingsDocument? SessionRetention { get; set; }
}

/// <summary>A configurable duration for inactive sessions, independent of manual deletion confirmations.</summary>
public sealed class CodeAltaSessionRetentionSettingsDocument
{
    /// <summary>Gets or sets whether retention is enabled; true when absent, false for Never.</summary>
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    /// <summary>Gets or sets the positive whole-number duration; one when absent.</summary>
    [JsonPropertyName("amount")]
    public int? Amount { get; set; }

    /// <summary>Gets or sets days, weeks, months or years; months when absent.</summary>
    [JsonPropertyName("unit")]
    public string? Unit { get; set; }
}

/// <summary>
/// Represents the choices for work items: the tasks agents propose, and plans.
/// </summary>
public sealed class CodeAltaWorkItemSettingsDocument
{
    /// <summary>
    /// Gets or sets whether agents may propose follow-up tasks; true when absent.
    /// </summary>
    [JsonPropertyName("propose")]
    public bool? Propose { get; set; }

    /// <summary>
    /// Gets or sets whether a session shows the tasks and plans it proposed as cards; true when absent.
    /// </summary>
    [JsonPropertyName("notify")]
    public bool? Notify { get; set; }

    /// <summary>
    /// Gets or sets what becomes of a completed task: <c>delete</c> (the default), <c>keep</c> or <c>keep_for_days</c>.
    /// </summary>
    [JsonPropertyName("completed_tasks")]
    public string? CompletedTasks { get; set; }

    /// <summary>
    /// Gets or sets what becomes of a dismissed task: <c>delete</c> (the default), <c>keep</c> or <c>keep_for_days</c>.
    /// </summary>
    [JsonPropertyName("dismissed_tasks")]
    public string? DismissedTasks { get; set; }

    /// <summary>
    /// Gets or sets the days a task closed with <c>keep_for_days</c> is kept before its file is deleted; 14 when absent.
    /// </summary>
    [JsonPropertyName("closed_task_days")]
    public int? ClosedTaskDays { get; set; }

    /// <summary>
    /// Gets or sets what becomes of a plan once it is done: <c>keep</c> (the default) or <c>delete</c>.
    /// </summary>
    [JsonPropertyName("completed_plans")]
    public string? CompletedPlans { get; set; }

    /// <summary>
    /// Gets or sets the way of starting that comes first: <c>worktree</c> (the default), <c>session</c> or <c>here</c>.
    /// </summary>
    [JsonPropertyName("start")]
    public string? Start { get; set; }

    /// <summary>
    /// Gets or sets the folder of plan files, relative to the project root; <c>.alta/plans</c> when absent.
    /// May be set globally or overridden per project in <c>.alta/config.toml</c>.
    /// </summary>
    [JsonPropertyName("plans_folder")]
    public string? PlansFolder { get; set; }
}

/// <summary>
/// Represents the choice of where the git worktrees CodeAlta creates are placed.
/// </summary>
public sealed class CodeAltaWorktreeSettingsDocument
{
    /// <summary>
    /// Gets or sets the kind of place: <c>global</c> (under the CodeAlta folder of the user, the default),
    /// <c>project</c> (inside the repository, ignored by git) or <c>custom</c> (under <see cref="Folder"/>).
    /// </summary>
    [JsonPropertyName("location")]
    public string? Location { get; set; }

    /// <summary>
    /// Gets or sets the folder of the <c>custom</c> location: an absolute path, in which a leading <c>~</c>
    /// stands for the folder of the user.
    /// </summary>
    [JsonPropertyName("folder")]
    public string? Folder { get; set; }
}

/// <summary>
/// Represents skill enablement configuration settings.
/// </summary>
public sealed class CodeAltaSkillSettingsDocument
{
    /// <summary>
    /// Gets or sets normalized skill names disabled by this configuration scope.
    /// </summary>
    [JsonPropertyName("disabled")]
    public List<string>? Disabled { get; set; }

    /// <summary>
    /// Gets or sets the folders of skills the user added for every space (global configuration only), in the order of
    /// the list: full paths, in which a leading <c>~</c> stands for the home folder.
    /// </summary>
    [JsonPropertyName("folders")]
    public List<string>? Folders { get; set; }
}

/// <summary>
/// Represents plugin-specific configuration settings.
/// </summary>
public sealed class CodeAltaPluginSettingsDocument
{
    /// <summary>
    /// Gets or sets a value indicating whether the plugin is enabled.
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a run of <c>altacli</c> fails at its start (exit code 2) when the plugin does
    /// not start, instead of running without it. The applications ignore it.
    /// </summary>
    [JsonPropertyName("required")]
    public bool? Required { get; set; }
}

/// <summary>
/// Represents chat-specific configuration settings.
/// </summary>
public sealed class CodeAltaChatSettingsDocument
{
    /// <summary>
    /// Gets or sets the default provider key.
    /// </summary>
    [JsonPropertyName("default_provider")]
    public string? DefaultProvider { get; set; }
}
