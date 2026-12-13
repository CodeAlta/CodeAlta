# Code Mode

Code Mode lets an agent send a JavaScript program instead of a string of tool calls. CodeAlta runs it in-process, and
every effect of the program is a call through the functions its host binds: the tools of the session, `alta`, MCP
tools. Loops, filters and parallel calls run without model turns, and only what the program returns reaches the
model.

## Boundary

```mermaid
flowchart LR
    Model[Model of session S] -- exec(code) --> Source[CodeModeSource: options, descriptor, corrections]
    Source --> Run[CodeModeRun: one Jint engine]
    Run -- "__host(path, json)" --> Handler[ICodeModeCallHandler of S]
    Handler --> Tools[Tools, alta, MCP of S]
    Run -- result, calls, steps, output --> Result[CodeModeRunResult]
```

The script runs beside the agent loop, not on the computer it works on. The engine has no file, network, timer,
module or .NET access: CLR interop and string compilation (`eval`, `new Function`) are off, and the only way out is
one host function, `__host(path, json)`, which the prelude hides in a closure. So the rights of a script are exactly
those of the calls it makes, and a call runs with the permissions, the sandbox and the gates of the session that owns
it. That is why a script is safe in any session, a sandboxed one included.

A provider that judges the uses of its own tools can refuse a nested call (`IAgentProviderScriptTools`), before the call
runs or asks anything. Claude Code does so in its `auto` and `dontAsk` modes for the tools that change files or run
commands (`ClaudeCodePrompts.ScriptRefusal`): the CLI allows the tools of CodeAlta by name, so these calls would not reach
the decision of the mode, and the host would review each one (`SessionPermissionModes.Policy`). Its other modes keep the
review of the host, which is what they promise. `shell_command` stays where it is how the session runs its commands (a
sandbox on Windows). The mode read is the one of the session or of its provider: without one, the CLI follows the user's
settings, and the host's own policy answers. The refusal is checked at each call, so a change of mode applies to a script
that runs. In these two modes only, Claude Code is also told to make these changes with its own tools
(`CreateAppendSystemPrompt`, `scriptsRefuseChanges`): in the others, scripts stay the efficient way to batch edits, and
its instructions do not mention them. A mode chosen since changes the instructions, which the next prompt says.

`CodeAlta.CodeMode` knows no CodeAlta project (`ArchitectureGuardrailTests`): its host gives it a `CodeModeApi` (the
paths of the functions, their schemas) and an `ICodeModeCallHandler` (what runs them).

## Runs

- **One engine per run.** A Jint engine is not thread-safe, and costs microseconds to create, so each run has its
  own; runs of every session, and several runs of one session, execute at the same time. Nothing is shared but
  immutable prepared scripts (`CodeModeScriptCache`, one per host, bounded): the prelude of each API and scripts that
  run again.
- **One thread at a time runs the script; host work runs in parallel.** A call returns a promise of a .NET `Task`
  that the handler runs on the thread pool. Handlers never touch the engine; they settle promises, and
  `EvaluateAsync` resumes the script on the thread that wakes it. A run that awaits holds no thread.
- **Calls** go through a slot limit (`MaxCallsInFlight`); functions that are not `Parallel` run one at a time, so
  `Promise.all` over writes stays ordered. A call has an identity (index, path, step, source location) and a record
  (queued time, duration, status). An exception of a handler becomes an error the script can catch, never the end of
  the run.
- **Steps.** `step(id, fn)` makes `id` the current step while `fn` runs; the engine's job callbacks carry it across
  every `await` started inside, so calls belong to their step also in parallel branches.
- **Locations.** The innermost frame of the script in the engine's stack gives the line of each call. The bridge
  calls the host from a plain function: an async function in between would hide the script's frames.

## Hosts

`exec` (`CodeModeToolFactory`, in `CodeAlta.LiveTool`) is a tool of the session, given by the host beside
`alta` while the mode of the session is `on` or `only` (`CodeModeSessionTools`, read at each send). The mode depends on
the provider and the model of the send, by one rule (`CodeModeScopes`, in `CodeAlta.Catalog`): the model's
`code_mode`, its provider's, `[code_mode] mode`, else `on`; only the user's file decides it. Every host passes the
provider and the model to the tools, and the prompt builder passes the same to `CodeModeOf`, so both resolve the same
mode. In `only`, `exec` takes
over (`AgentToolSpec.ScriptsTakeOver`): the model is offered only the tools of exposure `Model` and those that stay
direct (`view_image`), and calls the others from scripts. Each `exec` binds the functions of
its run: the session's tools through `AgentToolInvocation.Tools` (`ToolScriptBinding`: `tools.*`, `mcp.<server>.*`), the
typed `alta` commands for its caller (`AltaScriptBinding`), and discovery over that same API (`CodeModeDiscovery`).
A call of `alta.*` is a call of the session's own `alta` tool (`AltaScriptCallHandler`), as a call of `tools.*` is a call
of its tool: a session whose `alta` is turned off has no `alta.*`, the tool hooks of the session check each command, and
the tool answers a script with all the command wrote instead of the transcript it makes for a model.
A tool's structured value (`AgentToolResult.Structured`) is what a script receives; the model reads its text.

Runs belong to the host (`CodeModeRunRegistry`, owned by `CodeAltaHost`), not to a turn:

- `exec` waits for its run until the yield time; the run then goes on in the background, and the turn may end. A turn
  is never held for sessions: a run that waits for its sub-agents or sleeps is left by `exec` after the default yield,
  whatever yield its script asks for.
- No tool waits for a run that went on: its result finds the session by itself, and a tool call that waits keeps the
  user out of the session.
- Its result is taken once: by the `exec` that waited, or else delivered to its session as a prompt of provenance
  `workflow`.
- That result is one text for the model (`CodeModeResultFormatter`), the value last. The value is data for the model,
  never Markdown for the user: what is for the user, the script shows with `present()` (see [records](#records)), and the
  result tells the model what was shown, in a block of its own, so that it does not repeat it. The window shows the value
  folded, as plain text, except for a run a launcher of the library started for the user (`ForUser` on its start), which
  no agent works from. A value over the output budget is written whole once per run with the attachments of its session
  (`tool-output/`, as a long command output is), and the text is a short preview of its start and its end that names the
  file; the output and the presented parts each take at most a third of the budget.
- Limits count runs (per session, per host) and refuse a run over them, never queue it.
- The host stops every run before its sessions close.

## Sessions of a script

`agent()` and `session()` start sessions of their own (`CodeModeAgents`, in `CodeAlta.Orchestration/Hosting`, through
the host's `HeadlessSessionDriver`). They are children of the script's session, created by kind `workflow`. The script
gets the settled answer, not a notification per turn. Its hold spans prompts of a kept session and cancellation.
Once it lets go, the first direct prompt (also one from the queue) switches the child to parent notifications at
the run gate, before the provider can fail. The session keeps that choice across attachments without changing
`CreatedBy`; callbacks of earlier runs still belong to the script. Adaptive review critics never make this switch.

A child has at most the tools of its creator and at least
its restrictions (review, permission mode, sandbox: a script turns a sandbox on, never off), as a session the model
creates with `alta session create`. A run has 8 sessions at work at once and 3 levels of sessions started by scripts, and
no count of sessions in all: research over many topics needs them, and `budget_tokens` bounds their cost. A tier the script asks for that is not set up gives the parent's model, with a warning: scripts are
examples copied into any profile. A child works in the project and the worktree of its parent, or with `worktree: true` in
a new worktree that stays when it closes, with its branch, for the work to be merged.

## Instructions

A session that has `exec` is told when to use it, by a section of its instructions that the prompt builder adds from the
mode the host gives it (`CodeModeRunRegistry.CodeModeOf`, set by the tools that give `exec`), so that the instructions
and the tools never disagree. Without it, models rarely write a script on their own: they work through the parts of a
request one turn after another. The section is the same text for every session of a mode, for prompt caches; a session
a script started is also told to do its part itself, since each level of sub-agents is a whole session more. Claude
Code loads `exec` with `alta` instead of deferring it behind its tool search.

## Records

A run writes `AgentWorkflowEvent` records in the journal of its session (`RunStarted`, `StepsDeclared`, steps,
sessions, waits, `ScriptLoaded`, `Presented`, `RunEnded`), all before its result is given, so what reads the journal after the result
sees the whole run. Each `present()` is a `Presented` record as it happens, which is how its card shows the part at once
and again after a restart; a part of a script `workflow()` runs belongs to the run that started it, so the parts keep one
order and one limit. Their `RunId` is null: a run outlives the turn that started it. The card of the run and its tab read
these records; they keep no state of their own, and pass over a kind they do not draw.

`ScriptLoaded` names each library script `workflow("name")` resolves (its name and its scope), and `RunStarted` says
that the run writes them (`RecordsScripts`), so that a run without one ran only the code sent to `exec`, and a run of a
journal written before is told apart. Statistics reads all these records (see [statistics](statistics.md)): the
`message` of an end is text of the script and is never kept, only the name of its error.

Desktop and TUI also keep each run in a store under the state root (`CodeModeRunStore`): its source, arguments, the
value of each step, the calls of tools that are not idempotent, its sleeps and its result. Writes are queued off the
script's thread. The store is the index of runs after a restart (listing reads `run.json` files, never a journal) and
the memory of resume. `altacli` keeps none: its state root is thrown away.

## Resume

Jint cannot save a suspended script, so a resume runs the script again over what the store recorded. A step has a key,
its id and occurrence under the path of the `workflow()` calls that reach it (`lib#0/read#0`), and a run with the
scripts it calls shares one step space (indexes, occurrences, the replay cursor, under one lock) so that parallel
scripts keep their keys. A replayed step gives its recorded value without running; a resume replays the longest
unchanged prefix, a rerun every matching step or the steps before one. A replay that would repeat a non-idempotent call
needs the user's consent: the call may already have had an effect, whether or not the script received its result. Closing CodeAlta leaves
its runs without an end, and the next start marks them interrupted. Only a run cut during `sleep()` resumes by itself,
at its wake time: a sleep is the script's own request to go on later.

## Runs started outside a turn

A script needs the tools of its session, which exist only inside a model turn (`AgentToolInvocation.Tools`), and a
provider that runs its own tools (Claude Code, the ACP agents) holds its conversation. So whatever starts a run without
a turn (an automation, **Run…** of the Workflows tab, `alta script run`, **Resume**) sends the session a short prompt
asking it to call `exec` (`CodeModeScriptRunPrompt`), and gives that session `exec` whatever the setting says
(`CodeModeRunRegistry.RequireCodeMode`). The run then has the permissions, the sandbox and the timeline of an ordinary
call.

An automation that runs a script **without a model** has no session, so no one is there to approve a call: what the run
may do is declared on the automation and bound by `UnattendedScriptRunner` (`CodeAlta.LiveTool`). Its `alta` is the
commands whose policy changes nothing, plus those of plugins, with caller kind `automation` and no sub-sessions; nothing
that starts or drives an agent, and no `agent()`, `ask()` or MCP; `notify()` goes where `UnattendedScriptRunner.Notifications` says. Its `tools.*` are the built-in tools that read, and,
when the automation declares write access, those that write, behind the same `SandboxToolRouter` as a session's
(`SessionRuntimeService.CreateUnattendedToolsAsync`). A script of a project's configuration that writes needs a sandbox,
since others change that file; only the user's own configuration may write without one. The value of the script is
the answer of the run.

## The library

`CodeModeScriptLibrary` reads the samples shipped with CodeAlta, the user's scripts (`~/.alta/scripts`) and the
project's (`.alta/scripts`), the project's winning on a name. Agents publish through `alta script save`, which checks
the script and refuses a copy changed since it was edited; they never write `.alta` with their file tools, which the
write guard and the sandbox keep out of their reach, because a library script later runs with the tools of whoever runs
it, an automation at night included. An automation that runs a script is allowed with the script's hash, so a change
brought by an agent or a pull waits for the user.

The running plugins add their scripts (scope `Plugin`, `CodeModeScriptLibrary.PluginScripts`), named
`<prefix>/<name>` so that no file of the library can take their name: they are read from the plugin each time, in the
spaces that have the plugin, and never edited or saved over, since they change with their plugin.

## Questions and time

`ask()` goes through the questions of `alta ask` and resolves the script's promise with the answer; a script's question
shows at once, also during its turn, because the turn's `exec` is the one waiting for it. Waiting for the user stops the
run's clocks (its time limit and `exec`'s yield), and the questions and approvals of a run come one at a time. A session
nobody watches (an automation's, `altacli`) gets `unavailable`. `sleep()` counts toward the yield, so a sleeping script
goes to the background, but not toward the time limit, and its wake time is recorded for a resume.

`notify()` calls `codemode.notify` (`CodeModeNotifyBinding`), which hands a `PluginNotification` to the host's
`IUserNotifications`: in the desktop, `DesktopNotices` (see [desktop](desktop.md#notifications)); a host without one answers
`shown: false`. A click opens the session the script names, else the session that runs it. A notification changes
nothing a resume must protect: it is idempotent, so a resume does not stop on it and may show it again.

## Limits

The limits protect the process, never the length of the work: memory, statements and CPU time per synchronous slice
(awaited time does not count), recursion with the stack overflow guard, regular-expression time, array size, the calls
in flight, the sessions at work and the runs at a time. A run has no wall time and no count of calls unless its script
sets them (`timeout_ms`): research runs for hours and sleeps for days, an await costs no CPU, and a run the user or
another session can stop needs no deadline. Jint 4.17 needs three settings that are not optional: the stack overflow
guard (deep recursion would end the process), no promise timeout (its 10 s default would fail any longer await; the
run's token bounds the wall time when the script sets one), and Task interop for host promises (the public promise API
cannot be settled from another thread).

A run is stopped by its model (`alta workflow cancel`), by the user (its card, its tab, the background tasks of its
session), by any session that may abort its session (`alta workflow cancel`; a sandboxed one, only its own runs and those
of the sessions it started), and with the tree of its session. Who stopped it is in its result, so that its session does
not start it again blindly.

A script that waits while no call is in flight and no JavaScript runs can never be resumed: a watchdog fails it as
stalled. Calls still pending when the script returns are cancelled and listed in the result.

## Sources

`CodeModeSource.Prepare` never throws. It reads the first-line options (`// @exec: {…}`, unknown keys refused) and
the descriptor (`export const meta = {…}`, a pure literal read with Acornima, never executed), and corrects what models
often send: Markdown fences, `export default`, a lone function, a final expression without `return`. TypeScript syntax
and `import` are refused with the fix. Lines keep their numbers: the script runs as the body of an async function
opened on its first line, so errors point at the line the model wrote.

## Determinism

`Date` reads the run's clock and `Math.random` its source, both given by the host. A replayed step gives back what it
recorded. Built-in prototypes stay writable: freezing them breaks common code (`this.name = …` in an `Error` subclass),
and each run has its own engine, so a script can only break its own globals. The bridge itself is frozen and its
globals are read-only.
