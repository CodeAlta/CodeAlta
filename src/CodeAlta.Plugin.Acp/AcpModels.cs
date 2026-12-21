using System.Globalization;
using System.Text.Json;
using CodeAlta.Acp;
using CodeAlta.Agent;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Acp;

/// <summary>A value of a select option of a session: its value, its name, its description and the <c>_meta</c> the agent adds.</summary>
internal readonly record struct AcpOptionValue(string Value, string? Name, string? Description, JsonElement Meta);

/// <summary>
/// A model as an agent lists it, with its reasoning efforts once they are known: <see cref="Efforts"/> is
/// <see langword="null"/> while they are not, and empty for a model that runs without one.
/// </summary>
/// <param name="Id">The value of the <c>model</c> option.</param>
/// <param name="Name">The name the agent gives it, or <see langword="null"/>.</param>
/// <param name="Description">The description the agent gives it, or <see langword="null"/>.</param>
/// <param name="Meta">The <c>_meta</c> of the value, or <see langword="default"/>.</param>
internal sealed record AcpListedModel(string Id, string? Name, string? Description, JsonElement Meta)
{
    /// <summary>Gets the reasoning efforts of the model, or <see langword="null"/> when they are not known.</summary>
    public IReadOnlyList<AgentReasoningEffort>? Efforts { get; init; }

    /// <summary>Gets the effort the agent chooses for the model, or <see langword="null"/>.</summary>
    public AgentReasoningEffort? DefaultEffort { get; init; }

    /// <summary>
    /// Gets the other options of the model (<c>model_config</c>, such as its context and a fast mode), with the values the
    /// agent gave them, learned with its efforts: <see langword="null"/> while they are not known.
    /// </summary>
    public IReadOnlyList<AgentModelOption>? Options { get; init; }

    public static AcpListedModel From(AcpOptionValue value) => new(value.Value, value.Name, value.Description, value.Meta);

    /// <summary>Keeps what was learned of each model before, when a new list does not tell its efforts and options.</summary>
    public static IReadOnlyList<AcpListedModel> Merge(IReadOnlyList<AcpListedModel> listed, IReadOnlyList<AcpListedModel>? known)
    {
        if (known is not { Count: > 0 })
        {
            return listed;
        }

        var learned = new Dictionary<string, AcpListedModel>(StringComparer.Ordinal);
        foreach (var model in known)
        {
            if (model.Efforts is not null)
            {
                learned.TryAdd(model.Id, model);
            }
        }

        return [.. listed.Select(model => model.Efforts is null && learned.TryGetValue(model.Id, out var earlier)
            ? model with { Efforts = earlier.Efforts, DefaultEffort = earlier.DefaultEffort, Options = model.Options ?? earlier.Options }
            : model)];
    }
}

/// <summary>What the window shows of a model of an agent.</summary>
/// <param name="DisplayName">The name shown.</param>
/// <param name="Description">The description, or <see langword="null"/>.</param>
/// <param name="CatalogModelId">The identifier the catalog of models knows it by, or <see langword="null"/> for its own.</param>
/// <param name="Efforts">Its reasoning efforts, or <see langword="null"/> when they are not known.</param>
/// <param name="DefaultEffort">The effort the agent chooses for it, or <see langword="null"/>.</param>
/// <param name="ContextWindow">The size of its context in tokens, as the agent gives it, or <see langword="null"/>.</param>
internal sealed record AcpModelFacts(
    string DisplayName,
    string? Description,
    string? CatalogModelId,
    IReadOnlyList<AgentReasoningEffort>? Efforts,
    AgentReasoningEffort? DefaultEffort,
    long? ContextWindow);

/// <summary>The resolved launch parameters of an unsandboxed ACP agent process.</summary>
/// <param name="Arguments">The arguments passed to the agent process.</param>
/// <param name="Environment">The complete environment variables passed to the agent process.</param>
/// <param name="IsolationEnvironment">Only the non-secret variables added for <see cref="DataDirectory"/> isolation (safe to include in terminal sign-in commands).</param>
/// <param name="DataDirectory">The resolved data folder path, or <see langword="null"/> when unset.</param>
internal sealed record AcpAgentLaunch(
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyDictionary<string, string> IsolationEnvironment,
    string? DataDirectory);

/// <summary>
/// What CodeAlta knows of an agent beyond the protocol: how it names its models, and which provider of the catalog of
/// models serves them. An agent with ways of its own has a subclass, which <see cref="For"/> chooses; the others are
/// read as the protocol says.
/// </summary>
internal class AcpAgentQuirks
{
    /// <summary>The ways of an agent CodeAlta knows nothing particular of.</summary>
    public static AcpAgentQuirks Protocol { get; } = new();

    /// <summary>Returns the ways of the agent a provider runs: by its id in the ACP registry, else by its command.</summary>
    public static AcpAgentQuirks For(AcpAgentSettings agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (CursorAcpQuirks.Runs(agent))
        {
            return CursorAcpQuirks.Instance;
        }

        if (AntigravityAcpQuirks.Runs(agent))
        {
            return AntigravityAcpQuirks.Instance;
        }

        if (AntigravityCliQuirks.Runs(agent))
        {
            return AntigravityCliQuirks.Instance;
        }

        if (CopilotAcpQuirks.Runs(agent))
        {
            return CopilotAcpQuirks.Instance;
        }

        if (ClaudeAcpQuirks.Runs(agent))
        {
            return ClaudeAcpQuirks.Instance;
        }

        if (CodexAcpQuirks.Runs(agent))
        {
            return CodexAcpQuirks.Instance;
        }

        return GeminiCliAcpQuirks.Runs(agent) ? GeminiCliAcpQuirks.Instance : Protocol;
    }

    /// <summary>
    /// Returns the arguments and environment an unsandboxed agent process starts with, applying
    /// <see cref="AcpAgentSettings.DataDirectory"/> when configured without overriding explicit arguments or variables.
    /// </summary>
    public AcpAgentLaunch ResolveLaunch(AcpAgentSettings agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var arguments = new List<string>(agent.Arguments);
        var environment = new Dictionary<string, string>(agent.Environment, StringComparer.Ordinal);
        var isolation = new Dictionary<string, string>(StringComparer.Ordinal);
        var dataDirectory = agent.ResolveDataDirectory();
        if (dataDirectory is not null)
        {
            ApplyDataDirectory(dataDirectory, arguments, environment, isolation);
        }

        ApplyExplicitIsolation(dataDirectory, arguments, environment, isolation);
        return new AcpAgentLaunch(arguments, environment, isolation, dataDirectory);
    }

    /// <summary>Applies <paramref name="dataDirectory"/> to an agent launch, without overriding what the provider already sets.</summary>
    protected virtual void ApplyDataDirectory(
        string dataDirectory,
        List<string> arguments,
        Dictionary<string, string> environment,
        Dictionary<string, string> isolation)
    {
        SetDefaultEnvironment("XDG_CONFIG_HOME", Path.Combine(dataDirectory, "config"), environment, isolation);
        SetDefaultEnvironment("XDG_DATA_HOME", Path.Combine(dataDirectory, "data"), environment, isolation);
        SetDefaultEnvironment("XDG_CACHE_HOME", Path.Combine(dataDirectory, "cache"), environment, isolation);
        SetDefaultEnvironment("XDG_STATE_HOME", Path.Combine(dataDirectory, "state"), environment, isolation);
    }

    /// <summary>
    /// Applies isolation settings implied by explicit arguments and preserves non-secret profile-selector variables
    /// explicitly configured in <paramref name="environment"/> so launch and terminal sign-in target the same profile
    /// even when <see cref="AcpAgentSettings.DataDirectory"/> is overridden or blank.
    /// </summary>
    protected virtual void ApplyExplicitIsolation(
        string? dataDirectory,
        IReadOnlyList<string> arguments,
        Dictionary<string, string> environment,
        Dictionary<string, string> isolation)
        => CollectExplicitIsolationEnvironment(environment, isolation);

    /// <summary>
    /// Preserves non-secret profile-selector variables explicitly configured in <paramref name="environment"/> so
    /// terminal sign-in targets the same profile even when <see cref="AcpAgentSettings.DataDirectory"/> is overridden or blank.
    /// </summary>
    protected virtual void CollectExplicitIsolationEnvironment(
        IReadOnlyDictionary<string, string> environment,
        Dictionary<string, string> isolation)
    {
        CopyExplicitIsolationVariable("XDG_CONFIG_HOME", environment, isolation);
        CopyExplicitIsolationVariable("XDG_DATA_HOME", environment, isolation);
        CopyExplicitIsolationVariable("XDG_CACHE_HOME", environment, isolation);
        CopyExplicitIsolationVariable("XDG_STATE_HOME", environment, isolation);
    }

    /// <summary>Sets an environment variable for data-directory isolation unless the provider already sets it.</summary>
    protected static void SetDefaultEnvironment(
        string name,
        string value,
        Dictionary<string, string> environment,
        Dictionary<string, string> isolation)
    {
        if (TryFindEnvironmentKey(environment, name) is { } existingKey)
        {
            var existingValue = environment[existingKey];
            if (!existingValue.Contains("${", StringComparison.Ordinal))
            {
                isolation[existingKey] = existingValue;
            }

            return;
        }

        environment[name] = value;
        isolation[name] = value;
    }

    /// <summary>Copies a non-secret profile-selector variable from <paramref name="environment"/> into <paramref name="isolation"/> when present.</summary>
    protected static void CopyExplicitIsolationVariable(
        string name,
        IReadOnlyDictionary<string, string> environment,
        Dictionary<string, string> isolation)
    {
        if (TryFindEnvironmentKey(environment, name) is { } existingKey &&
            TryFindEnvironmentKey(isolation, name) is null)
        {
            var existingValue = environment[existingKey];
            if (!existingValue.Contains("${", StringComparison.Ordinal))
            {
                isolation[existingKey] = existingValue;
            }
        }
    }

    private static string? TryFindEnvironmentKey(IReadOnlyDictionary<string, string> map, string name)
        => map.Keys.FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns the arguments for a <c>terminal</c> sign-in method of the agent: by default the package-runner prefix
    /// followed by the arguments the method named.
    /// </summary>
    public virtual IReadOnlyList<string> TerminalSignInArguments(
        AcpAgentSettings agent,
        AcpAgentLaunch launch,
        IReadOnlyList<string> packageArguments,
        IReadOnlyList<string> methodArguments)
        => [.. packageArguments, .. methodArguments];

    /// <summary>Returns the ways to sign in the agent lists that CodeAlta offers: by default all of them.</summary>
    public virtual IReadOnlyList<JsonElement> SignInMethods(AcpAgentCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        return capabilities.AuthMethods;
    }

    /// <summary>Gets the provider of the catalog of models that serves the models of the agent, or <see langword="null"/> to find each by its vendor.</summary>
    public virtual string? CatalogProviderId => null;

    /// <summary>
    /// Gets whether the agent reports the end of some of its tool calls only when its prompt ends: a call of its own
    /// tools that waits for its end is then ended when the agent goes on, with a new tool call or with text.
    /// </summary>
    public virtual bool EndsToolCallsWithThePrompt => false;

    /// <summary>
    /// Returns what the agent can do, from what it said when it was initialized: an agent may do more than the protocol
    /// lets it say, or say it in a place of its own.
    /// </summary>
    /// <param name="announced">What its answer says as the protocol reads it.</param>
    /// <param name="initialize">Its whole answer to <c>initialize</c>.</param>
    public virtual AcpAgentCapabilities Capabilities(AcpAgentCapabilities announced, JsonElement initialize) => announced;

    /// <summary>
    /// Returns the <c>_meta</c> of a request that opens a session (<c>session/new</c>, <c>session/resume</c>,
    /// <c>session/load</c>) which appends a text to the system prompt of the agent, for an agent that takes it there;
    /// <see langword="null"/> for an agent that takes the <c>systemPrompt</c> of the protocol.
    /// </summary>
    public virtual Dictionary<string, JsonElement>? SystemPromptMeta(string text) => null;

    /// <summary>
    /// Returns what the agent needs from the computer in the sandbox of a session, the same for every agent: a home
    /// folder of its own, kept for its provider, where it signs in and keeps its state; the folder of its executable; the
    /// hosts its provider lists, those CodeAlta knows for it (<see cref="AcpAgentSandbox"/>) and the registry its package
    /// runner downloads it from; and the variables of its provider, with their values, where a token signs it in.
    /// </summary>
    /// <param name="agent">The settings of the agent.</param>
    /// <param name="executable">The full path of its executable.</param>
    /// <param name="providerKey">The key of its provider, which names its home folder.</param>
    public virtual AcpAgentNeeds SandboxNeeds(AcpAgentSettings agent, string executable, string providerKey)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        var known = AcpAgentSandbox.Of(agent);
        var readOnly = new List<string>();
        AddFolderOf(readOnly, executable);
        var hosts = new List<string>(agent.SandboxHosts.Select(static host => host.Trim()).Where(static host => host.Length > 0));
        hosts.AddRange(known.Hosts);
        hosts.AddRange(agent.CommandName switch
        {
            "npx" or "pnpx" or "bunx" => ["registry.npmjs.org"],
            "uvx" => ["pypi.org", "files.pythonhosted.org"],
            _ => [],
        });
        return new AcpAgentNeeds(readOnly, [.. hosts.Distinct(StringComparer.OrdinalIgnoreCase)], [.. agent.Environment.Keys], known.Environment, "acp-" + providerKey);

        static void AddFolderOf(List<string> folders, string file)
        {
            if (Path.GetDirectoryName(Path.GetFullPath(file)) is { } folder)
            {
                folders.Add(folder);
            }

            // An agent installed by a package manager is often a link to the folder of its version.
            try
            {
                if (File.ResolveLinkTarget(file, returnFinalTarget: true) is { } target && Path.GetDirectoryName(target.FullName) is { } real)
                {
                    folders.Add(real);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// Returns whether the probe chooses each of the models in turn to read its reasoning efforts and its options. An
    /// agent that names them otherwise, or for which it takes too long, does not.
    /// </summary>
    public virtual bool LearnsEffortsByModel(IReadOnlyList<AcpListedModel> models) => true;

    /// <summary>
    /// Returns the value of the <c>model</c> option that stands for a model a session asks for: the model itself when
    /// the agent lists it, else the one an agent with ways of its own lists for it; <see langword="null"/> for none.
    /// </summary>
    public virtual string? ListedModelId(string modelId, IReadOnlyList<string> listed)
        => listed.Contains(modelId, StringComparer.Ordinal) ? modelId : null;

    /// <summary>Describes a model: its name and description as the agent gives them, the description left out when it only repeats the name.</summary>
    public virtual AcpModelFacts Describe(AcpListedModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var name = string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name.Trim();
        var description = string.IsNullOrWhiteSpace(model.Description) || string.Equals(model.Description.Trim(), name, StringComparison.OrdinalIgnoreCase)
            ? null
            : model.Description.Trim();
        return new AcpModelFacts(name, description, null, model.Efforts, model.DefaultEffort, null);
    }

    /// <summary>The name of the executable of a command, whichever separator its folders have (a provider may be written on another system).</summary>
    protected static string CommandFileName(string command)
        => command[(command.LastIndexOfAny(['/', '\\']) + 1)..];

    /// <summary>Reads a size of context as an agent writes it: <c>256k</c>, <c>1m</c>, <c>200000</c>.</summary>
    internal static long? ParseTokens(string? value)
    {
        value = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var multiplier = value.EndsWith('k') ? 1_000L : value.EndsWith('m') ? 1_000_000L : 1L;
        var digits = multiplier == 1 ? value : value[..^1];
        return decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && number > 0
            ? (long)(number * multiplier)
            : null;
    }

    /// <summary>Joins the parts of a description that are there.</summary>
    protected static string? Join(params string?[] parts)
    {
        var present = parts.Where(static part => !string.IsNullOrWhiteSpace(part)).ToArray();
        return present.Length == 0 ? null : string.Join(" · ", present);
    }
}

/// <summary>
/// Cursor lists its models by their names, and their parameters as options of the session (its effort, and its
/// context and a fast mode as <c>model_config</c>), to a client that says <c>parameterizedModelPicker</c>
/// (<see cref="AcpClientInfo.CreateCapabilities"/>). A version that does not lists one variant of each model, named by
/// its parameters (<c>grok-4.7[context=256k,reasoning_effort=high,fast=true]</c>), and takes only the variants it
/// lists: their reasoning effort is the one of their name, and the session has no option for it.
/// </summary>
internal sealed class CursorAcpQuirks : AcpAgentQuirks
{
    public static CursorAcpQuirks Instance { get; } = new();

    public static bool Runs(AcpAgentSettings agent)
        => string.Equals(agent.AgentId, "cursor", StringComparison.OrdinalIgnoreCase) ||
           CommandFileName(agent.Command).StartsWith("cursor-agent", StringComparison.OrdinalIgnoreCase);

    protected override void ApplyDataDirectory(string dataDirectory, List<string> arguments, Dictionary<string, string> environment, Dictionary<string, string> isolation)
        => SetDefaultEnvironment("CURSOR_CONFIG_DIR", dataDirectory, environment, isolation);

    protected override void CollectExplicitIsolationEnvironment(IReadOnlyDictionary<string, string> environment, Dictionary<string, string> isolation)
        => CopyExplicitIsolationVariable("CURSOR_CONFIG_DIR", environment, isolation);

    // Choosing a variant would not tell what the others have, and Cursor keeps the last one chosen.
    public override bool LearnsEffortsByModel(IReadOnlyList<AcpListedModel> models)
        => !models.Any(static model => TryParse(model.Id, out _, out _));

    /// <summary>
    /// Returns the model a session of an earlier version names by its variant
    /// (<c>claude-opus-5-5[context=300k,effort=medium,fast=false]</c>) as Cursor lists it now, by its name, when it does.
    /// </summary>
    public override string? ListedModelId(string modelId, IReadOnlyList<string> listed)
        => base.ListedModelId(modelId, listed) ?? (TryParse(modelId, out var name, out _) && listed.Contains(name, StringComparer.Ordinal) ? name : null);

    public override AcpModelFacts Describe(AcpListedModel model)
    {
        var facts = base.Describe(model);
        if (!TryParse(model.Id, out var name, out var parameters))
        {
            return facts;
        }

        AgentReasoningEffort? effort = null;
        long? context = null;
        var words = new List<string>();
        foreach (var (key, value) in parameters)
        {
            switch (key)
            {
                case "context":
                    context = ParseTokens(value);
                    words.Add($"{value.ToUpperInvariant()} context");
                    break;
                case "reasoning_effort" or "effort" or "reasoning":
                    effort ??= AcpConfigOptions.ToEffort(value);
                    words.Add($"{value} reasoning");
                    break;
                case "thinking":
                    words.Add(value == "true" ? "thinking" : "no thinking");
                    break;
                case "fast":
                    if (value == "true")
                    {
                        words.Add("fast");
                    }

                    break;
                default:
                    words.Add($"{key} {value}");
                    break;
            }
        }

        // The agent has no option for the effort: a variant runs at the one of its name, or without one.
        IReadOnlyList<AgentReasoningEffort> efforts = facts.Efforts is { Count: > 0 } offered ? offered : effort is { } fixedEffort ? [fixedEffort] : [];
        return facts with
        {
            // A name that is the whole id is the name of the model, without the parameters the description gives.
            DisplayName = string.Equals(facts.DisplayName, model.Id, StringComparison.OrdinalIgnoreCase) ? name : facts.DisplayName,
            Description = Join(facts.Description, words.Count == 0 ? null : string.Join(" · ", words)),
            CatalogModelId = string.Equals(name, "default", StringComparison.Ordinal) ? null : name,
            Efforts = efforts,
            DefaultEffort = facts.Efforts is { Count: > 0 } ? facts.DefaultEffort : effort,
            ContextWindow = context,
        };
    }

    /// <summary>Reads a model id with the parameters of its variant: <c>name[key=value,...]</c>.</summary>
    internal static bool TryParse(string id, out string name, out IReadOnlyList<(string Key, string Value)> parameters)
    {
        name = id;
        parameters = [];
        var open = id.IndexOf('[', StringComparison.Ordinal);
        if (open <= 0 || !id.EndsWith(']'))
        {
            return false;
        }

        name = id[..open];
        var list = new List<(string, string)>();
        foreach (var part in id[(open + 1)..^1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                list.Add((part[..equals].Trim().ToLowerInvariant(), part[(equals + 1)..].Trim().ToLowerInvariant()));
            }
        }

        parameters = list;
        return true;
    }

}

/// <summary>
/// The ACP server of Google Antigravity that the ACP registry has (<c>agy_acp_server</c>) reports its reads
/// (<c>view_file</c>) as they start, but their end only when its prompt ends, with no output: a session that waited
/// for it would show nothing of a long turn after its first read. The Antigravity CLI (<c>agy acp</c>), which CodeAlta
/// installs for the agent (<see cref="AntigravityCliReleases"/>), reports each end as it happens.
/// </summary>
internal sealed class AntigravityAcpQuirks : AcpAgentQuirks
{
    public static AntigravityAcpQuirks Instance { get; } = new();

    public static bool Runs(AcpAgentSettings agent)
        => string.Equals(Path.GetFileNameWithoutExtension(CommandFileName(agent.Command)), "agy_acp_server", StringComparison.OrdinalIgnoreCase);

    public override bool EndsToolCallsWithThePrompt => true;
}

/// <summary>
/// The Antigravity CLI (<c>agy acp</c>), as of 1.5.20:
/// <list type="bullet">
/// <item>connects to the MCP servers its client gives over HTTP, as the server of the registry does, but does not say
/// so when it is initialized (no <c>mcpCapabilities</c>): without this, its sessions would run without the tools of
/// CodeAlta. Its <c>--process-per-session</c>, which its documentation asks for with these servers, is not passed: a
/// session of CodeAlta has an agent process of its own, where the option would only add a worker process;</item>
/// <item>takes a text appended to its system prompt in the <c>_meta</c> of the requests that open a session
/// (<c>antigravity.systemPrompt.append</c>), which it announces in the <c>_meta</c> of its capabilities, where the
/// protocol has <c>sessionCapabilities.systemPrompt</c> and the <c>systemPrompt</c> of the request.</item>
/// </list>
/// </summary>
internal sealed class AntigravityCliQuirks : AcpAgentQuirks
{
    public static AntigravityCliQuirks Instance { get; } = new();

    /// <summary>The CLI by its executable (<c>agy</c>, or <c>antigravity</c> as its archive names it) started as an ACP server.</summary>
    public static bool Runs(AcpAgentSettings agent)
        => AntigravityCli.IsAcpServer(agent.Command, agent.Arguments);

    public override AcpAgentCapabilities Capabilities(AcpAgentCapabilities announced, JsonElement initialize)
    {
        ArgumentNullException.ThrowIfNull(announced);
        AcpJson.TryGetObject(initialize, "agentCapabilities", out var agent);
        AcpJson.TryGetObject(agent, "_meta", out var meta);
        AcpJson.TryGetObject(meta, "antigravity", out var antigravity);
        AcpJson.TryGetObject(antigravity, "systemPrompt", out var systemPrompt);
        return announced with { McpHttp = true, SystemPrompt = announced.SystemPrompt || AcpJson.GetBoolean(systemPrompt, "append") };
    }

    public override Dictionary<string, JsonElement>? SystemPromptMeta(string text)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("systemPrompt");
            writer.WriteString("append", text);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["antigravity"] = document.RootElement.Clone() };
    }

    protected override void ApplyDataDirectory(string dataDirectory, List<string> arguments, Dictionary<string, string> environment, Dictionary<string, string> isolation)
    {
        if (!HasFlag(arguments, "--gemini-dir") && !HasFlag(arguments, "--gemini_dir"))
        {
            arguments.Add("--gemini-dir");
            arguments.Add(Path.Combine(dataDirectory, ".gemini"));
        }
    }

    protected override void ApplyExplicitIsolation(
        string? dataDirectory,
        IReadOnlyList<string> arguments,
        Dictionary<string, string> environment,
        Dictionary<string, string> isolation)
    {
        // Isolate browser/terminal OAuth tokens into <gemini-dir>/antigravity-cli/antigravity-oauth-token whenever an
        // isolated data_dir or explicit non-default --gemini-dir/--app-data-dir is active, so ACP launch, terminal
        // sign-in and /usage all agree on file-based token storage instead of the shared OS keyring.
        if (AntigravityCli.IsIsolatedProfile(dataDirectory, arguments, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
        {
            SetDefaultEnvironment("AGY_CLI_FORCE_FILE_TOKEN_STORAGE", "1", environment, isolation);
        }
        else
        {
            CopyExplicitIsolationVariable("AGY_CLI_FORCE_FILE_TOKEN_STORAGE", environment, isolation);
        }
    }

    // From 1.5.32 on (seen up to 1.6.1), the page the CLI opens in the browser for `oauth-personal`
    // (http://127.0.0.1:<port>/onboarding?login=true&acpOnboarding=1, of its embedded web UI) stays blank: it talks to
    // the CLI over a WebSocket (/connect-websocket) that the listener of the sign-in does not serve, and uses HTTP
    // requests in its place only under https. The CLI opens the browser itself, so the address cannot be corrected
    // from here (useWebSocket=false). The sign-in with a code in a terminal (`agy acp --login`) opens no such page,
    // on any system: it is the one offered with Google while the CLI lists it. Remove this once a release of the CLI
    // shows the page again.
    private static readonly Version BlankSignInPageSince = new(1, 5, 32);

    public override IReadOnlyList<JsonElement> SignInMethods(AcpAgentCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var methods = capabilities.AuthMethods;
        return Version.TryParse(capabilities.AgentVersion, out var version) && version >= BlankSignInPageSince &&
               methods.Any(static method => string.Equals(AcpJson.GetString(method, "type"), "terminal", StringComparison.Ordinal))
            ? [.. methods.Where(static method => !string.Equals(AcpJson.GetString(method, "id"), "oauth-personal", StringComparison.Ordinal))]
            : methods;
    }

    // `agy acp` advertises terminal-login with args ["--login"] (or ["acp", "--login"]): `acp` must always come first,
    // followed by the provider's --gemini-dir / --app-data-dir flags and the remaining method arguments.
    public override IReadOnlyList<string> TerminalSignInArguments(
        AcpAgentSettings agent,
        AcpAgentLaunch launch,
        IReadOnlyList<string> packageArguments,
        IReadOnlyList<string> methodArguments)
    {
        var result = new List<string>(packageArguments) { "acp" };
        var startIndex = methodArguments.Count > 0 && string.Equals(methodArguments[0], "acp", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var remaining = startIndex == 0 ? methodArguments : methodArguments.Skip(startIndex).ToArray();
        CopyFlagIfMissing(launch.Arguments, remaining, result, "--gemini-dir", "--gemini_dir");
        CopyFlagIfMissing(launch.Arguments, remaining, result, "--app-data-dir", "--app_data_dir");
        result.AddRange(remaining);
        return result;
    }

    private static bool HasFlag(IReadOnlyList<string> arguments, string flag)
        => arguments.Any(argument =>
            string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase) ||
            argument.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase));

    private static void CopyFlagIfMissing(
        IReadOnlyList<string> source,
        IReadOnlyList<string> methodArguments,
        List<string> target,
        string primaryFlag,
        string alternateFlag)
    {
        if (HasFlag(methodArguments, primaryFlag) || HasFlag(methodArguments, alternateFlag))
        {
            return;
        }

        for (var i = 0; i < source.Count; i++)
        {
            var argument = source[i];
            if (argument.StartsWith(primaryFlag + "=", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith(alternateFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                target.Add(argument);
                return;
            }

            if ((string.Equals(argument, primaryFlag, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(argument, alternateFlag, StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < source.Count)
            {
                target.Add(argument);
                target.Add(source[i + 1]);
                return;
            }
        }
    }
}

/// <summary>Claude Agent ACP isolates its profile through <c>CLAUDE_CONFIG_DIR</c>.</summary>
internal sealed class ClaudeAcpQuirks : AcpAgentQuirks
{
    public static ClaudeAcpQuirks Instance { get; } = new();

    public static bool Runs(AcpAgentSettings agent)
        => string.Equals(agent.AgentId, "claude-acp", StringComparison.OrdinalIgnoreCase) ||
           agent.Arguments.Any(static argument => argument.Contains("claude-agent-acp", StringComparison.OrdinalIgnoreCase) ||
                                                  argument.Contains("claude-code-acp", StringComparison.OrdinalIgnoreCase));

    protected override void ApplyDataDirectory(string dataDirectory, List<string> arguments, Dictionary<string, string> environment, Dictionary<string, string> isolation)
        => SetDefaultEnvironment("CLAUDE_CONFIG_DIR", dataDirectory, environment, isolation);

    protected override void CollectExplicitIsolationEnvironment(IReadOnlyDictionary<string, string> environment, Dictionary<string, string> isolation)
        => CopyExplicitIsolationVariable("CLAUDE_CONFIG_DIR", environment, isolation);
}

/// <summary>Codex ACP isolates its profile through <c>CODEX_HOME</c>.</summary>
internal sealed class CodexAcpQuirks : AcpAgentQuirks
{
    public static CodexAcpQuirks Instance { get; } = new();

    public static bool Runs(AcpAgentSettings agent)
        => string.Equals(agent.AgentId, "codex-acp", StringComparison.OrdinalIgnoreCase) ||
           agent.Arguments.Any(static argument => argument.Contains("codex-acp", StringComparison.OrdinalIgnoreCase));

    protected override void ApplyDataDirectory(string dataDirectory, List<string> arguments, Dictionary<string, string> environment, Dictionary<string, string> isolation)
        => SetDefaultEnvironment("CODEX_HOME", dataDirectory, environment, isolation);

    protected override void CollectExplicitIsolationEnvironment(IReadOnlyDictionary<string, string> environment, Dictionary<string, string> isolation)
        => CopyExplicitIsolationVariable("CODEX_HOME", environment, isolation);
}

/// <summary>Gemini CLI ACP isolates its profile through <c>GEMINI_CLI_HOME</c>.</summary>
internal sealed class GeminiCliAcpQuirks : AcpAgentQuirks
{
    public static GeminiCliAcpQuirks Instance { get; } = new();

    public static bool Runs(AcpAgentSettings agent)
        => string.Equals(agent.AgentId, "gemini", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(Path.GetFileNameWithoutExtension(CommandFileName(agent.Command)), "gemini", StringComparison.OrdinalIgnoreCase) ||
           agent.Arguments.Any(static argument => argument.Contains("gemini-cli", StringComparison.OrdinalIgnoreCase));

    protected override void ApplyDataDirectory(string dataDirectory, List<string> arguments, Dictionary<string, string> environment, Dictionary<string, string> isolation)
        => SetDefaultEnvironment("GEMINI_CLI_HOME", dataDirectory, environment, isolation);

    protected override void CollectExplicitIsolationEnvironment(IReadOnlyDictionary<string, string> environment, Dictionary<string, string> isolation)
        => CopyExplicitIsolationVariable("GEMINI_CLI_HOME", environment, isolation);
}

/// <summary>
/// The Copilot CLI serves the models of GitHub Copilot, as the catalog of models lists them, and says in <c>_meta</c>
/// how many premium requests a prompt to a model counts (<c>copilotUsage</c>).
/// </summary>
internal sealed class CopilotAcpQuirks : AcpAgentQuirks
{
    public static CopilotAcpQuirks Instance { get; } = new();

    public static bool Runs(AcpAgentSettings agent)
        => string.Equals(agent.AgentId, "github-copilot-cli", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(Path.GetFileNameWithoutExtension(CommandFileName(agent.Command)), "copilot", StringComparison.OrdinalIgnoreCase) ||
           agent.Arguments.Any(static argument => argument.StartsWith("@github/copilot", StringComparison.OrdinalIgnoreCase));

    public override string? CatalogProviderId => "github-copilot";

    protected override void ApplyDataDirectory(string dataDirectory, List<string> arguments, Dictionary<string, string> environment, Dictionary<string, string> isolation)
        => SetDefaultEnvironment("COPILOT_HOME", dataDirectory, environment, isolation);

    protected override void CollectExplicitIsolationEnvironment(IReadOnlyDictionary<string, string> environment, Dictionary<string, string> isolation)
        => CopyExplicitIsolationVariable("COPILOT_HOME", environment, isolation);

    public override AcpModelFacts Describe(AcpListedModel model)
    {
        var facts = base.Describe(model);
        var usage = AcpJson.GetString(model.Meta, "copilotUsage");
        return string.IsNullOrWhiteSpace(usage) ? facts : facts with { Description = Join(facts.Description, $"{usage.Trim()} premium requests") };
    }
}

/// <summary>Gives the models of an agent as the window shows them.</summary>
internal static class AcpModels
{
    public static IReadOnlyList<AgentModelInfo> Present(IReadOnlyList<AcpListedModel> models, AcpAgentQuirks quirks, IPluginModelCatalog? catalog,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? choices = null)
        => [.. models.Select(model => Present(model, quirks, catalog, choices is not null && choices.TryGetValue(model.Id, out var chosen) ? chosen : null))];

    /// <summary>
    /// Describes a model by what the agent says of it, then by the catalog of models. Its efforts, once known, are all it
    /// has: CodeAlta sets no other one. Its options have the values chosen in CodeAlta, else the ones the agent gave.
    /// </summary>
    public static AgentModelInfo Present(AcpListedModel model, AcpAgentQuirks quirks, IPluginModelCatalog? catalog,
        IReadOnlyDictionary<string, string>? chosen = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(quirks);
        var facts = quirks.Describe(model);
        var options = model.Options is { Count: > 0 } listed
            ? listed.Select(option => chosen is not null && chosen.TryGetValue(option.Id, out var value) &&
                option.Values.Any(offered => string.Equals(offered.Value, value, StringComparison.Ordinal))
                    ? option with { Value = value }
                    : option).ToArray()
            : null;
        var capabilities = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (facts.Efforts is not null)
        {
            capabilities[AgentReasoningEffortCapability.CompleteListKey] = true;
        }

        // The size of the variant the agent runs, or the one its option of context is set to, which the catalog does
        // not replace.
        if ((facts.ContextWindow ?? ContextOf(options)) is { } context)
        {
            capabilities["contextWindow"] = context;
            capabilities["contextWindowTokens"] = context;
        }

        var info = new AgentModelInfo(
            model.Id,
            facts.DisplayName,
            facts.Description,
            DefaultReasoningEffort: facts.Efforts is { Count: > 0 } ? facts.DefaultEffort : null,
            SupportedReasoningEfforts: facts.Efforts,
            Capabilities: capabilities.Count == 0 ? null : capabilities)
        {
            Options = options,
        };
        return catalog?.Describe(info, facts.CatalogModelId, quirks.CatalogProviderId) ?? info;
    }

    // An option named for the context (Cursor's context, the context_size of the protocol) whose values are sizes.
    private static long? ContextOf(IReadOnlyList<AgentModelOption>? options)
        => options?.FirstOrDefault(static option => option.Id.Contains("context", StringComparison.OrdinalIgnoreCase)) is { } context
            ? AcpAgentQuirks.ParseTokens(context.Value)
            : null;
}
