using System.Globalization;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.CodeMode;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Scripts;

namespace CodeAlta.LiveTool.Scripts;

/// <summary>The options of the Code Mode tools of a host.</summary>
public sealed record CodeModeToolOptions
{
    /// <summary>Gets the runs of the host.</summary>
    public required CodeModeRunRegistry Runs { get; init; }

    /// <summary>Gets the prepared scripts of the host.</summary>
    public required CodeModeScriptCache Cache { get; init; }

    /// <summary>Gets the limits of a run.</summary>
    public CodeModeLimits Limits { get; init; } = CodeModeLimits.Default;

    /// <summary>Gets how long <c>exec</c> waits for a run before it goes on in the background, when the script does not say.</summary>
    public TimeSpan DefaultYield { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets the folder where the runs of a session keep their source, by session id, or null to keep none. It is asked at
    /// each run, and answers null for a session whose source is not kept: a sandboxed session, which reads no folder
    /// CodeAlta writes for it.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<string?>>? SourceFolder { get; init; }

    /// <summary>
    /// Gets whether the tools are those of sessions: a call of <c>exec</c> then comes with the tools of its session
    /// (<see cref="AgentToolInvocation.Tools"/>), which its script calls and whose hooks check its calls, and a call that
    /// comes without them (one a provider makes outside a turn of the session) is refused instead of running unchecked.
    /// </summary>
    public bool OfSessions { get; init; }

    /// <summary>Gets whether <c>exec</c> takes over the other tools (the <c>only</c> mode): the model calls them through scripts.</summary>
    public bool TakesOver { get; init; }

    /// <summary>Gets the sessions scripts start with <c>agent()</c>, or null for a host whose scripts start none.</summary>
    public ICodeModeAgents? Agents { get; init; }

    /// <summary>Gets where the questions of scripts (<c>ask()</c>) reach the user, or null for a host where nobody can be asked.</summary>
    public ICodeModeQuestions? Questions { get; init; }

    /// <summary>Gets where the notifications of scripts (<c>notify()</c>) reach the user, or null for a host that has nowhere to show them.</summary>
    public IUserNotifications? Notifications { get; init; }

    /// <summary>Gets the library of scripts that <c>workflow("name")</c> runs, or null for none.</summary>
    public CodeModeScriptLibrary? Library { get; init; }

    /// <summary>
    /// Gets what the space of a session has, by its id, when the host did not give it with the tools of the session
    /// (<see cref="AltaSessionToolOptions.Spaces"/>); null when the host keeps no spaces. A script of yours or a sample that
    /// a space does not have is neither found nor run there.
    /// </summary>
    public Func<string, CancellationToken, Task<SpaceFilter?>>? SpaceOf { get; init; }

    /// <summary>Gets the reader of the session's filtered MCP directory, or null for a host without one.</summary>
    public Func<CodeModeMcpMetadataRequest, CancellationToken, ValueTask<CodeModeMcpMetadata>>? McpMetadata { get; init; }

    /// <summary>
    /// Gets where <c>store(key, value)</c> keeps the values of a session for its later scripts, or null for a host that keeps
    /// none (<c>altacli</c>): they then last as long as the run.
    /// </summary>
    public CodeModeValueStore? Values { get; init; }
}

/// <summary>
/// Creates the tools of Code Mode: <c>exec</c> runs a script with the tools of the session as functions. Its description
/// and schema stay the same for the prompt cache; the script discovers its functions with <c>codemode.help()</c>.
/// </summary>
public static class CodeModeToolFactory
{
    /// <summary>The name of the tool that runs a script.</summary>
    public const string ExecToolName = "exec";

    /// <summary>Gets the name of the tool a library script with <c>meta.tool: true</c> is offered as: its name with underscores, such as <c>review_pr</c>.</summary>
    /// <param name="scriptName">The name of the script.</param>
    /// <returns>The name of the tool.</returns>
    public static string ScriptToolName(string scriptName) => scriptName.Replace('-', '_');

    // The longest a turn is held for a script: past it the script goes on in the background.
    private const int MaxYieldMilliseconds = 600_000;

    // How often exec looks again at a run whose yield has not passed: its clock stops while the run waits for the user.
    private static readonly TimeSpan YieldCheck = TimeSpan.FromMilliseconds(200);

    // The description of exec: the same text for every session that can start sessions of its own, so that prompt caches hold.
    private static readonly string ExecDescription = ExecDescriptionStart + """

        - `agent(prompt, { tier, model, title, schema })` starts a sub-agent, a child session of its own for a part of the work, and resolves with its final answer once it ended (`alta.session.send` does not wait for one), or with the JSON value it answered when `schema` (a JSON Schema) is given; `worktree: true` has it work in a new git worktree of the project, on a branch of its own, so that sessions that change files in parallel do not collide; `subSessions: false` creates it without sessions of its own, for a part it must do itself. It runs on your model and reasoning effort unless you name a `tier`, a `model` (`provider:model` or `provider:model@effort`) or a `reasoning` (`low` to `max`); `agent` names its agent prompt, and `codemode.describe({ path: "agent" })` gives every option. `parallel(thunks, { limit })` runs functions at once and turns a failure into `null`; `pipeline(items, ...stages)` takes each item through the stages on its own; `phase(title)` marks a part of the work. `session({ tier, title, worktree })` keeps a session for several prompts: `const s = await session(); await s.run("..."); await s.close();`, and `s.worktree` gives `{ folder, branch }` of its worktree.

        """ + ExecDescriptionLibrary + $$"""


        Options go on an optional first line: `// @exec: {"title": "…", "yield_ms": 30000, "timeout_ms": 600000, "budget_tokens": 500000}` (`budget_tokens` caps the tokens of the sessions the script starts; `max_output_tokens` is {{CodeModeResultFormatter.DefaultMaxOutputTokens}} by default). `exec` waits `yield_ms` (30 s by default) for the script. A script still running then goes on in the background, and its result comes back to this session as a prompt when it ends: go on with other work, or end your turn. Do not wait for it: while a tool call waits, the user cannot reach you.
        """ + ExecDescriptionEnd;

    // The description of exec for a session without sub-sessions: no agent() nor session(), which it does not have.
    private static readonly string ExecDescriptionWithoutSubSessions = ExecDescriptionStart + """

        - `parallel(thunks, { limit })` runs functions at once and turns a failure into `null`; `pipeline(items, ...stages)` takes each item through the stages on its own; `phase(title)` marks a part of the work.

        """ + ExecDescriptionLibrary + $$"""


        Options go on an optional first line: `// @exec: {"title": "…", "yield_ms": 30000, "timeout_ms": 600000}` (`max_output_tokens` is {{CodeModeResultFormatter.DefaultMaxOutputTokens}} by default). `exec` waits `yield_ms` (30 s by default) for the script. A script still running then goes on in the background, and its result comes back to this session as a prompt when it ends: go on with other work, or end your turn. Do not wait for it: while a tool call waits, the user cannot reach you.
        """ + ExecDescriptionEnd;

    private const string ExecDescriptionStart = """
        Run JavaScript in CodeAlta to compose tool calls: independent calls run together, and only what the script returns comes back to you. Use it to batch independent reads and searches, or edits you have decided, into one step; for a single call, call the tool directly when it is in your tool list.

        The script is the body of an async function: use `await` and `return`. It is plain JavaScript in strict mode, not Node.js: no TypeScript syntax, no `import` or `require`. It has no file, network or timer access of its own: every effect is a call of a function below, with this session's permissions.

        Functions (each takes one object and returns a promise of a value, not of text):
        - `tools.<name>(args)`: the tools of this session, such as `tools.read_file({ path })` (resolves to `{ content, startLine, endLine, more }`), `tools.list_dir({ path })` (resolves to text: one `[file] name` or `[dir] name` per line), `tools.grep({ pattern, path })`, `tools.shell_command({ command })` (resolves to `{ exitCode, stdout, stderr }`, also when the exit code is not 0).
        - `alta.<group>.<command>(args)`: the commands of `alta` as functions, not a shell, such as `alta.session.list({ limit: 20 })`. Positional arguments and options go by name in camelCase, and `stdin` holds what `--stdin` reads: `alta session send <id> --queue-if-busy --stdin` is `alta.session.send({ sessionId, queueIfBusy: true, stdin })`. Resolves to the record the command writes, to the list of its records, or to `null` when it writes none; a failure throws an `AltaError` with a `code`. Every command and every group has `help()`, the text `--help` writes: `alta.session.send.help()`, `alta.session.help()`, `alta.help()`. `alta.run({ args: ["session", "list", "--limit=5"] })` runs a command line as it is and resolves to `{ exitCode, output, records }`: for a syntax a function does not have.
        - `mcp.<server>.<tool>(args)`: cached MCP servers configured for this session are already available and connect on first call. Use `codemode.help({ path: "mcp.<server>" })` for full server instructions and tools. Batch `codemode.search({ query })` and `codemode.describe({ path: "mcp.<server>.<tool>" })` in one `exec` for declarations and any server instructions before calling. For an uncached server, `alta.mcp.tool.search({ server: "<id>" })` indexes its tools for the next `exec`. Use `alta.mcp.activate` only for direct top-level calls or rendered MCP App views.
        - `codemode.help({ path })`, `codemode.search({ query })`, `codemode.describe({ path })`: find functions and read their TypeScript declarations, results included. Never guess a function or a field of a result: describe it first.
        """;

    private const string ExecDescriptionLibrary = """
        - `workflow("name", args)` runs a script of the library (the project's `.alta/scripts`, the user's, the samples) and resolves with what it returns: `codemode.search` finds them as `workflow:<name>`, and `codemode.describe({ path: "workflow:<name>" })` gives their arguments. `workflow({ scriptPath }, args)` runs a script file.
        - `ask(question, { choices, default })` asks the user and resolves with the answer; it throws an `AskError` (code `cancelled` or `unavailable`, as in an automation).
        - `notify({ title, body, tone, session })` tells the user with a notification of CodeAlta (one of the system while CodeAlta is in the background), whose click opens this session: for the end of a long run nobody watches.
        - `sleep(duration)` waits (milliseconds, or "30s", "5m", "2h", "1d"; 7 days at most): a run CodeAlta ended during goes on by itself when it wakes.
        - `step(id, fn)` groups the calls of one part of the work; `log(...)`, `console.log(...)` and `text(...)` write output; `args` holds the arguments of the run.
        - `present(markdown)` shows Markdown to the user on the card of the run, at once; call it again to add a part. Use it when the user waits on a long run (progress, intermediate findings) or for a report the script writes for them; the result tells you what was presented, so do not repeat it. A quick script needs none: your answer presents its result. `image(path, { title })` attaches a picture to the result: the user sees it, and you too.
        - `await store(key, value)` keeps a JSON value for the later scripts of this session, and `await load(key)` reads it back (undefined when there is none).

        Calls run at the same time under `Promise.all`; tools that change files run one at a time. Await every call whose result matters: calls still pending when the script returns are cancelled. A failed call throws an error you can catch (a `ToolError` for a tool), and the calls made before a failure are not undone. In a batch, use `Promise.allSettled`, or `parallel()`, which turns a failure into `null`, so that one failure does not lose the other results.
        """;

    private const string ExecDescriptionEnd = """


        What the script returns is its result for you, not for the user: a string comes back as it is, another value as JSON. A result longer than `max_output_tokens` keeps its start and its end, and names the file that keeps the whole of it.

        The result says where the source of the run was kept: to fix a long script, edit that file with your file tools and run it again with `return await workflow({ scriptPath: "<path>" })` instead of sending it whole.

        A run is kept with the results of its steps: `// @exec: {"resume": "<run-id>"}` alone resumes one that stopped, its completed steps giving their recorded results; `"replay": "all"` runs changed code over those results, and `"from": "<step>"` runs again from a step.
        """;

    // The raw-text form of exec, as Codex declares it to the GPT-5 models and later: the model sends the source itself. Its
    // description says so where the JSON form's talks of the script, and is otherwise the same.
    private const string ExecScriptSentence = "The script is the body of an async function: use `await` and `return`.";
    private const string ExecFreeformSentence = " This is a FREEFORM tool: send the raw JavaScript source itself as the input, not JSON, a quoted string or a Markdown code fence.";
    private static readonly string FreeformExecDescription = ExecDescription.Replace(ExecScriptSentence, ExecScriptSentence + ExecFreeformSentence, StringComparison.Ordinal);
    private static readonly string FreeformExecDescriptionWithoutSubSessions = ExecDescriptionWithoutSubSessions.Replace(ExecScriptSentence, ExecScriptSentence + ExecFreeformSentence, StringComparison.Ordinal);

    // The grammar of Codex (codex-rs/core/src/tools/code_mode/execute_spec.rs): an optional `// @exec:` line, then the source.
    private static readonly string ExecGrammar = """
        start: pragma_source | plain_source
        pragma_source: PRAGMA_LINE NEWLINE SOURCE
        plain_source: SOURCE

        PRAGMA_LINE: /[ \t]*\/\/ @exec:[^\r\n]*/
        NEWLINE: /\r?\n/
        SOURCE: /[\s\S]+/
        """.ReplaceLineEndings("\n");

    private const string ExecSchema = """
        {
          "type": "object",
          "properties": {
            "code": { "type": "string", "description": "The JavaScript, optionally starting with a // @exec: {...} line of options." }
          },
          "required": ["code"],
          "additionalProperties": false
        }
        """;

    /// <summary>Creates the <c>exec</c> tool of a session.</summary>
    /// <param name="dispatcher">The dispatcher of <c>alta</c>.</param>
    /// <param name="caller">Who the session is, as for its <c>alta</c> tool.</param>
    /// <param name="options">The options of the host.</param>
    /// <returns>The tool.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static IReadOnlyList<AgentToolDefinition> Create(AltaCommandDispatcher dispatcher, AltaSessionToolOptions caller, CodeModeToolOptions options)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(options);
        return
        [
            new AgentToolDefinition(
                new AgentToolSpec(ExecToolName, caller.SessionOptions.SubSessions ? ExecDescription : ExecDescriptionWithoutSubSessions, Parse(ExecSchema))
                {
                    Exposure = AgentToolExposure.Model,
                    ScriptsTakeOver = options.TakesOver,
                    FreeformInput = new AgentToolFreeformInput("code", AgentToolFreeformSyntax.Lark, ExecGrammar)
                    {
                        Description = caller.SessionOptions.SubSessions ? FreeformExecDescription : FreeformExecDescriptionWithoutSubSessions,
                    },
                },
                (invocation, cancellationToken) => ExecAsync(dispatcher, caller, options, invocation, cancellationToken)),
        ];
    }

    /// <summary>
    /// Creates the tools of the scripts of the library that say <c>meta.tool: true</c>, those the project of the session and its
    /// space have: deferred tools named after them (<c>review_pr</c>), whose schema is their <c>params</c> and whose call runs
    /// them as <c>workflow("name", args)</c> through <c>exec</c>. Without the space of the session, only the scripts of the
    /// project are offered, which every space of its sessions has.
    /// </summary>
    /// <param name="dispatcher">The dispatcher of <c>alta</c>.</param>
    /// <param name="caller">Who the session is, as for its <c>alta</c> tool.</param>
    /// <param name="options">The options of the host.</param>
    /// <returns>The tools, or none without a library.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static IReadOnlyList<AgentToolDefinition> CreateScriptTools(AltaCommandDispatcher dispatcher, AltaSessionToolOptions caller, CodeModeToolOptions options)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Library is not { } library)
        {
            return [];
        }

        IReadOnlyList<CodeModeLibraryScript> scripts;
        try
        {
            scripts = library.List(CodeModeScriptLibrary.ProjectRootOf(caller.WorkingDirectoryProvider?.Invoke() ?? caller.WorkingDirectory), caller.Spaces);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var tools = new List<AgentToolDefinition>();
        foreach (var script in scripts)
        {
            if (script.Problem is not null || script.Source.Descriptor is not { Tool: true } meta || (caller.Spaces is null && script.Scope != CodeModeScriptScope.Project))
            {
                continue;
            }

            var name = ScriptToolName(script.Name);
            var description = string.Join(' ', new[] { meta.Description, meta.WhenToUse }.Where(static text => !string.IsNullOrWhiteSpace(text)))
                + $" Runs the script `{script.Name}` of the library: its steps may start sessions and take minutes. Past {options.DefaultYield.TotalSeconds:0} s it goes on in the background, and its result comes back to you as a prompt.";
            using var schema = JsonDocument.Parse(meta.ParametersSchemaJson ?? """{"type":"object","properties":{}}""");
            var title = script.Title is { Length: > 0 } named ? named : script.Name;
            var scriptName = script.Name;
            tools.Add(new AgentToolDefinition(
                new AgentToolSpec(name, description.Trim(), schema.RootElement.Clone()) { Deferred = true, Exposure = AgentToolExposure.Model },
                (invocation, cancellationToken) => ExecAsync(dispatcher, caller, options, invocation with { Arguments = WorkflowCall(scriptName, title, invocation.Arguments) }, cancellationToken)));
        }

        return tools;
    }

    // The arguments of exec that run a script of the library with the arguments of a call of its tool.
    private static JsonElement WorkflowCall(string name, string title, JsonElement arguments)
    {
        var args = arguments.ValueKind == JsonValueKind.Object ? arguments.GetRawText() : "{}";
        var options = "\"" + JsonEncodedText.Encode(title).ToString() + "\"";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("code", $"// @exec: {{\"title\": {options}}}\nreturn await workflow(\"{name}\", {args});");
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static async Task<AgentToolResult> ExecAsync(AltaCommandDispatcher dispatcher, AltaSessionToolOptions caller, CodeModeToolOptions options, AgentToolInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.ValueKind != JsonValueKind.Object || !invocation.Arguments.TryGetProperty("code", out var codeElement) || codeElement.ValueKind != JsonValueKind.String)
        {
            return Failure("exec needs `code`: the JavaScript to run.");
        }

        if ((options.OfSessions || invocation.ReadOnly) && invocation.Tools is null)
        {
            return Failure("This call of `exec` reached CodeAlta outside a turn of its session: its script would run without the tools of the session and without the checks of its calls. Call `exec` again.");
        }

        var code = codeElement.GetString() ?? string.Empty;
        var source = CodeModeSource.Prepare(code);
        if (source.Error is not null)
        {
            return NotStarted(new CodeModeRunResult(CodeModeRunStatus.Failed, TimeSpan.Zero) { Error = source.Error, Source = source }, source.Options);
        }

        var sessionId = invocation.SessionId;
        // A resume or a rerun runs the script a run kept, or changed code over its recorded results.
        var execOptions = source.Options;
        CodeModeResumePlan? plan = null;
        if (execOptions.Resume is not null)
        {
            (plan, var refusedResume) = await options.Runs.PlanResumeAsync(sessionId, code, execOptions).ConfigureAwait(false);
            if (plan is null)
            {
                return Failure(refusedResume!);
            }

            if (!ReferenceEquals(plan.Source, code))
            {
                var kept = CodeModeSource.Prepare(plan.Source);
                if (kept.Error is not null)
                {
                    return NotStarted(new CodeModeRunResult(CodeModeRunStatus.Failed, TimeSpan.Zero) { Error = kept.Error, Source = kept }, kept.Options);
                }

                // The options line of the resume says how to wait for it; the kept script says the rest.
                execOptions = kept.Options with
                {
                    Title = execOptions.Title ?? kept.Options.Title,
                    YieldMilliseconds = execOptions.YieldMilliseconds,
                    MaxOutputTokens = execOptions.MaxOutputTokens ?? kept.Options.MaxOutputTokens,
                    TimeoutMilliseconds = execOptions.TimeoutMilliseconds ?? kept.Options.TimeoutMilliseconds,
                    BudgetTokens = execOptions.BudgetTokens ?? kept.Options.BudgetTokens,
                };
                source = kept;
            }
        }

        var cwd = caller.WorkingDirectoryProvider?.Invoke() ?? caller.WorkingDirectory;
        var identity = new AltaCallerIdentity
        {
            Kind = string.IsNullOrWhiteSpace(caller.CallerKind) ? "agent" : caller.CallerKind,
            SourceSessionId = dispatcher.SourceSessionOf(invocation, caller),
            SourceAgentId = caller.SourceAgentId,
            SourceProjectId = caller.SourceProjectIdProvider?.Invoke() ?? caller.SourceProjectId,
            PluginRuntimeKey = caller.PluginRuntimeKey,
            RunTools = invocation.RunTools,
            SubSessions = caller.SessionOptions.SubSessions,
        };

        // A session without sub-sessions has no agent() nor session(): not in the API its scripts see, so a call is refused.
        var agentHost = !invocation.ReadOnly && caller.SessionOptions.SubSessions ? options.Agents : null;
        // The scripts of a session have the `alta` its model has: none when its tools leave `alta` out (a tool turned off
        // for the session), every command line of its tree otherwise.
        var hasAlta = invocation.Tools is not { } offered || offered.ListTools().Any(static spec => spec.Name == AltaSessionToolFactory.ToolName);
        var alta = new AltaScriptBinding(hasAlta ? await dispatcher.DescribeAsync(identity, cwd, cancellationToken).ConfigureAwait(false) : [], runsCommandLines: true);
        var tools = invocation.Tools is { } invoker ? new ToolScriptBinding(invoker, ["alta", ExecToolName]) : null;
        var api = new CodeModeApi([.. alta.Functions, .. tools?.Functions ?? [], .. CodeModeDiscovery.Functions,
            .. agentHost is null ? [] : CodeModeAgentBinding.Functions, CodeModeAskBinding.Function, CodeModeNotifyBinding.Function, .. CodeModeValueBinding.Functions]);
        // The library and MCP directory see the same space, including on hosts with no script library.
        var spaces = options.Library is null && options.McpMetadata is null ? null
            : caller.Spaces ?? (options.SpaceOf is { } spaceOf ? await spaceOf(sessionId, cancellationToken).ConfigureAwait(false) : null);
        var projectRoot = CodeModeScriptLibrary.ProjectRootOf(cwd);
        var metadata = CodeModeMcpMetadata.Empty;
        if (options.McpMetadata is { } readMetadata)
        {
            try
            {
                var request = new CodeModeMcpMetadataRequest(sessionId, projectRoot ?? cwd, spaces?.SpaceId);
                metadata = await readMetadata(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A missing or unreadable directory must not prevent scripts from using their bound tools.
            }
        }

        var discovery = new CodeModeDiscovery(() => api, options.Library is { } library ? () => library.List(projectRoot, spaces) : null, tools, metadata);
        var limits = execOptions.TimeoutMilliseconds is { } timeout ? options.Limits with { Timeout = TimeSpan.FromMilliseconds(timeout) } : options.Limits;
        var maxOutputTokens = execOptions.MaxOutputTokens ?? CodeModeResultFormatter.DefaultMaxOutputTokens;
        var host = new CodeModeHost(api, options.Cache);
        // What the record of runs keeps for a resume; the calls that may run again with the same effect are not recorded.
        var start = new CodeModeRunStart(plan?.Source ?? code)
        {
            ArgumentsJson = plan?.Run.ArgumentsJson,
            ResumesRunId = plan?.Run.Id,
            // The run a launcher of the library asked the session for: its value is for the user, not for an agent to work from.
            ForUser = options.Runs.RequiresCodeMode(sessionId) && CodeModeScriptRunPrompt.IsRunOfScript(plan?.Source ?? code),
            // Of the functions of scripts, only agents change something: a resume may show a notification (notify()) again, but
            // does not stop on it.
            IsIdempotent = path => path.StartsWith(AltaScriptBinding.Namespace + ".", StringComparison.Ordinal) ? alta.IsReadOnly(path)
                : path.StartsWith(CodeModeDiscovery.Namespace + ".", StringComparison.Ordinal) ? !CodeModeAgentBinding.Paths.Contains(path) || path == CodeModeAgentBinding.ClosePath
                : tools?.IsIdempotent(path) == true,
        };

        // Asked before the run starts: nothing is awaited between its start and what stops it with the turn.
        var sourceFolder = await SourceFolderOfAsync(options, sessionId, cancellationToken).ConfigureAwait(false);
        var run = options.Runs.TryStart(sessionId, execOptions.Title, maxOutputTokens, invocation.ToolCallId, start, (observer, runCancellation) =>
            {
                // The pictures of the result are read as the session reads a picture: through its own tool, in its sandbox.
                if (invocation.Tools is { } sessionTools)
                {
                    ((CodeModeRunHandle)observer).OpenImage = image => OpenImageAsync(sessionTools, image);
                }

                // The observer of a run is its handle: the sessions it starts know its id.
                var agents = agentHost is { } sessions ? new CodeModeAgentBinding(sessions, sessionId, () => ((CodeModeRunHandle)observer).Id, execOptions.BudgetTokens) : null;
                var values = new CodeModeValueBinding(options.Values, sessionId);
                var handler = new CodeModeCallRouter(
                [
                    .. agents is null ? [] : CodeModeAgentBinding.Paths.Select(path => (path, (ICodeModeCallHandler)agents)),
                    .. invocation.ReadOnly ? [] : new (string, ICodeModeCallHandler)[]
                    {
                        (CodeModeAskBinding.Path, new CodeModeAskBinding(options.Questions, sessionId, () => ((CodeModeRunHandle)observer).Id)),
                        (CodeModeNotifyBinding.Path, new CodeModeNotifyBinding(options.Notifications, sessionId)),
                    },
                    .. CodeModeValueBinding.Paths.Select(path => (path, (ICodeModeCallHandler)values)),
                    (AltaScriptBinding.Namespace, new AltaScriptCallHandler(dispatcher, alta, identity with { ScriptRunId = ((CodeModeRunHandle)observer).Id }, cwd, invocation.Tools)),
                    (ToolScriptBinding.ToolsNamespace, (ICodeModeCallHandler?)tools ?? new CodeModeCallRouter([])),
                    (ToolScriptBinding.McpNamespace, (ICodeModeCallHandler?)tools ?? new CodeModeCallRouter([])),
                    (CodeModeDiscovery.Namespace, discovery),
                ]);
                return host.RunAsync(source, handler, new CodeModeRunOptions
                {
                    Limits = limits,
                    ResolveScript = ResolveWith(invocation.Tools, options.Library, cwd, spaces, script => options.Runs.Record(((CodeModeRunHandle)observer).Id,
                        AgentWorkflowEventKind.ScriptLoaded, record => record with { ScriptName = script.Name, ScriptScope = CodeModeScriptScopeNames.NameOf(script.Scope) })),
                    ArgumentsJson = plan?.Run.ArgumentsJson,
                    Replay = plan?.Replay,
                    WorkingDirectory = cwd,
                }, observer, runCancellation);
            }, out var refusal);
        if (run is null)
        {
            return Failure(refusal!);
        }

        var sourcePath = KeepSource(sourceFolder, run.Id, source);

        // While the turn waits for the run, stopping the turn stops it; once it goes on in the background, it no longer does.
        var yieldTime = execOptions.YieldMilliseconds is { } yieldMs ? TimeSpan.FromMilliseconds(Math.Min(yieldMs, MaxYieldMilliseconds)) : options.DefaultYield;
        using (cancellationToken.Register(static state => ((CodeModeRunHandle)state!).Stop(), run))
        {
            try
            {
                // The time the script waits for the user (an answer, an approval) does not count: the turn keeps waiting for
                // it rather than sending it to the background because the user takes time. Stopping the turn still stops it.
                while (!run.Completion.IsCompleted)
                {
                    var left = yieldTime - run.TimeNotWaitingForUser;
                    if (left <= TimeSpan.Zero && !run.WaitingForUser)
                    {
                        break;
                    }

                    // A longer yield is for a computation the turn needs: a script that waits for sessions of its own or
                    // sleeps has the usual one, then leaves the turn free.
                    if (yieldTime > options.DefaultYield && run.TimeNotWaitingForUser >= options.DefaultYield && WaitsLongFor(run) is not null)
                    {
                        break;
                    }

                    var check = left > TimeSpan.Zero && left < YieldCheck ? left : YieldCheck;
                    await Task.WhenAny(run.Completion, Task.Delay(check, cancellationToken)).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                run.Stop();
                throw;
            }

            if (!run.Completion.IsCompleted)
            {
                await options.Runs.BackgroundAsync(run).ConfigureAwait(false);
            }
        }

        if (run.Completion.IsCompleted && run.TryCollect())
        {
            return await FinishedAsync(options.Runs, run, await run.Completion.ConfigureAwait(false), execOptions, sourcePath).ConfigureAwait(false);
        }

        return new AgentToolResult(true, [new AgentToolResultItem.Text(
            CodeModeResultFormatter.FormatRunning(run.Id, run.Elapsed, run.Calls, run.RecentOutput(), WaitsLongFor(run)) + SourceLine(sourcePath))]);
    }

    private const string ViewImageToolName = "view_image";

    // The content of a picture a script attached, as the tool of the session that looks at pictures gives it: a session
    // that has no such tool, or whose sandbox or permissions refuse the file, attaches no picture.
    private static async Task<(byte[]? Bytes, string? Why)> OpenImageAsync(IAgentRunToolInvoker tools, CodeModeImage image)
    {
        if (!tools.ListTools().Any(static spec => spec.Name == ViewImageToolName))
        {
            return (null, $"this session has no `{ViewImageToolName}` tool, so its scripts attach no picture.");
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("path", image.Path);
            writer.WriteEndObject();
        }

        using var arguments = JsonDocument.Parse(stream.ToArray());
        AgentToolResult result;
        try
        {
            result = await tools.InvokeAsync(new AgentNestedToolCall(ViewImageToolName, arguments.RootElement.Clone()), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (null, "the read was cancelled.");
        }

        if (!result.Success)
        {
            return (null, result.Error ?? string.Join(' ', result.Items.OfType<AgentToolResultItem.Text>().Select(static text => text.Value)));
        }

        foreach (var item in result.Items)
        {
            switch (item)
            {
                case AgentToolResultItem.Image picture:
                    return (Convert.FromBase64String(picture.Base64Data), null);
                case AgentToolResultItem.LocalImage local:
                    try
                    {
                        return (await File.ReadAllBytesAsync(local.Path).ConfigureAwait(false), null);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        return (null, $"cannot be read: {exception.Message}");
                    }
            }
        }

        return (null, $"`{ViewImageToolName}` gave no picture.");
    }

    private static readonly System.Collections.Frozen.FrozenSet<string> SessionCalls = System.Collections.Frozen.FrozenSet.Create(StringComparer.Ordinal, CodeModeAgentBinding.Path, CodeModeAgentBinding.AskPath);

    // What a run waits for that takes minutes, as its session is told; null when it computes or calls tools. A turn
    // is never held for these: the sub-sessions of a session answer it by themselves, and so does a script that waits for them.
    private static string? WaitsLongFor(CodeModeRunHandle run)
        => !run.Running ? null
            : run.PendingCalls(SessionCalls) is > 0 and var sessions ? (sessions == 1 ? "a sub-agent session" : $"{sessions.ToString(CultureInfo.InvariantCulture)} sub-agent sessions")
            : run.Sleeping ? "a sleep" : null;

    // workflow({ scriptPath }) reads the file with the session's own read_file, so its sandbox and its tools apply.
    // workflow("name") runs a script of the library, the project's before the user's; the run records which (Statistics counts
    // runs by the library script they load).
    internal static Func<CodeModeScriptReference, CancellationToken, ValueTask<CodeModeSource>> ResolveWith(IAgentRunToolInvoker? tools, CodeModeScriptLibrary? library, string? cwd,
        SpaceFilter? spaces, Action<CodeModeLibraryScript> loaded)
        => async (reference, cancellationToken) =>
        {
            if (reference.ScriptPath is not { Length: > 0 } path)
            {
                if (library is null)
                {
                    throw new InvalidOperationException($"This session has no library of scripts: name a script file with workflow({{ scriptPath }}) instead of `{reference.Name}`.");
                }

                var name = reference.Name ?? string.Empty;
                var projectRoot = CodeModeScriptLibrary.ProjectRootOf(cwd);
                if (library.Find(name, projectRoot, spaces) is { } script)
                {
                    loaded(script);
                    return script.Source;
                }

                throw new InvalidOperationException(spaces is not null && library.Find(name, projectRoot) is not null
                    ? ResourceNotInSpaceException.MessageOf(SpaceResourceKind.Script, name, spaces.SpaceId)
                    : $"No script `{reference.Name}` in the library: alta.script.list({{}}) lists them.");
            }

            if (tools is null)
            {
                throw new InvalidOperationException("This session cannot read files: workflow({ scriptPath }) is not available.");
            }

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("path", path);
                writer.WriteNumber("limit", 100_000);
                writer.WriteEndObject();
            }

            using var arguments = JsonDocument.Parse(stream.ToArray());
            var read = await tools.InvokeAsync(new AgentNestedToolCall("read_file", arguments.RootElement.Clone()), cancellationToken).ConfigureAwait(false);
            if (!read.Success || read.Structured is not { } value)
            {
                throw new InvalidOperationException(read.Error ?? $"`{path}` could not be read.");
            }

            if (value.TryGetProperty("more", out var more) && more.ValueKind == JsonValueKind.True)
            {
                throw new InvalidOperationException($"`{path}` is longer than a script read in one call.");
            }

            return CodeModeSource.Prepare(value.GetProperty("content").GetString() ?? string.Empty, Path.GetFileName(path));
        };

    // A script that could not start, such as one that does not parse: there is no run, and no value to keep.
    private static AgentToolResult NotStarted(CodeModeRunResult result, CodeModeExecOptions execOptions)
        => new(false, [new AgentToolResultItem.Text(CodeModeResultFormatter.Format(result, execOptions.MaxOutputTokens ?? CodeModeResultFormatter.DefaultMaxOutputTokens))],
            result.Error is { } error ? $"{error.Name}: {error.Message}" : null);

    private static async Task<AgentToolResult> FinishedAsync(CodeModeRunRegistry runs, CodeModeRunHandle run, CodeModeRunResult result, CodeModeExecOptions execOptions, string? sourcePath)
    {
        // The line of the source goes under the header: the result is the end of the text.
        var text = await runs.FormatResultAsync(run, result, execOptions.MaxOutputTokens ?? CodeModeResultFormatter.DefaultMaxOutputTokens).ConfigureAwait(false);
        var header = text.IndexOf('\n') + 1;
        text = text[..header] + SourceLine(sourcePath) + text[header..];
        return new AgentToolResult(result.Status == CodeModeRunStatus.Completed, await WithImagesAsync(runs, run, result, text).ConfigureAwait(false),
            result.Error is { } error ? $"{error.Name}: {error.Message}" : null);
    }

    // The text of a result, then the pictures the script attached (image()): the session keeps them with its attachments,
    // and the model and the user see them as the images of a tool.
    private static async Task<IReadOnlyList<AgentToolResultItem>> WithImagesAsync(CodeModeRunRegistry runs, CodeModeRunHandle run, CodeModeRunResult result, string text)
    {
        var images = await runs.ReadImagesAsync(run, result).ConfigureAwait(false);
        return [new AgentToolResultItem.Text(text), .. images.Images.Select(static image => new AgentToolResultItem.Image(Convert.ToBase64String(image.Bytes), image.MediaType, image.Title))];
    }

    private static string SourceLine(string? sourcePath) => sourcePath is null ? string.Empty : $"Source: {sourcePath}\n";

    // The source of each run is kept as a file, so that the model fixes a long script with its file tools.
    private static string? KeepSource(string? folder, string runId, CodeModeSource source)
    {
        if (folder is null)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, runId + ".js");
            File.WriteAllText(path, source.Original);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Where the source of a run of the session is kept, or null for none. A folder that cannot be told keeps none: the
    // script is in the call that starts it.
    private static async ValueTask<string?> SourceFolderOfAsync(CodeModeToolOptions options, string sessionId, CancellationToken cancellationToken)
    {
        if (options.SourceFolder is not { } folderOf)
        {
            return null;
        }

        try
        {
            return await folderOf(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static AgentToolResult Failure(string message) => new(false, [new AgentToolResultItem.Text(message)], message);

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Formats the line a timeline shows for a run, such as <c>exec · Review PR 231</c>.</summary>
    /// <param name="title">The title of the run.</param>
    /// <returns>The line.</returns>
    public static string DisplayName(string? title) => string.IsNullOrWhiteSpace(title) ? ExecToolName : string.Create(CultureInfo.InvariantCulture, $"{ExecToolName} · {title}");
}
