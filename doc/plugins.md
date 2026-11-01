# Plugins

A plugin is trusted .NET code loaded into the CodeAlta process. It adds commands, agent tools, `alta` commands,
prompt text, model provider types, issue trackers, artifact types/exporters/stores, and in CodeAlta Desktop tabs
(canvases), artifact editor scripts, buttons, landing cards and scripts that draw with the window's own components.
Plugins are how CodeAlta extends itself too: Artifacts, Slides, Design System, Artifact Drives, Git, Jira, MCP,
Statistics, ACP and Search are built-in plugins on the same contracts.

Plugins are not sandboxed. Building one runs SDK, NuGet and MSBuild logic, and loading one runs its code in the
process. A [sandboxed session](sandbox.md#what-a-sandboxed-session-does-with-codealta) cannot use external plugin
code. This limits what the session can invoke, not what an installed plugin can do on the host.

| Project | Owns |
| --- | --- |
| `src/CodeAlta.Plugins.Abstractions` | The public authoring API: `PluginBase`, contribution records, contexts, `IPluginServices`, `PluginHtml`, `PluginScript`, canvas RPC. No dependency on a frontend, NeoAstra or terminal UI |
| `src/CodeAlta.Plugins.Tui` | Optional terminal authoring types (`PluginTui`: native visuals, dialogs, prompt-editor hosts, key mapping) |
| `src/CodeAlta.Plugins` | Inventory, Git acquisition and installation, generated build files, builds, loading, activation, the contribution registry and adapters, diagnostics, reload (`PluginRuntimeManager`), state and database services, `PluginApiReference` |
| `src/CodeAlta.Orchestration/Runtime/Plugins` | `PluginOrchestrationBridge`: plugin tools, prompt parts and hooks for agent runs, the tool hooks of sessions; `PluginRunEndHooks` |
| `src/CodeAlta.Hosting` | `PluginModelProviderTypes`: providers of plugin types in the provider registry |
| `src/CodeAlta/Desktop` | The desktop host: `DesktopPlugins` (built-ins), `DesktopPluginUi`, `DesktopCanvases`, `DesktopCanvasRpc`, `DesktopPluginModules` |
| `src/CodeAlta/frontend/src` | The page side: `PluginHtml.tsx`, `pluginHtmlSanitizer.ts`, `pluginScript/`, `lent/`, `canvases/`, `pluginButtons/` |
| `src/CodeAlta.Tui/Plugins` | The terminal host: `TerminalPluginUi`, startup feedback, terminal presentation of built-ins |
| `src/CodeAlta.Plugin.*` | The built-in plugins |

## Authoring model

A plugin is a public, concrete, non-generic `PluginBase` subclass with a public parameterless constructor; one assembly
may hold several. It overrides the contribution methods it needs and returns declarative records:

```csharp
[Plugin(DisplayName = "Hello")]
public sealed class HelloPlugin : PluginBase
{
    public override IEnumerable<PluginCommandContribution> GetCommands()
    {
        yield return Command.Prompt("hello", "Say hello.", static async (context, ct) =>
        {
            await context.Ui.NotifyAsync("Hello from a plugin.", ct);
            return PluginCommandResult.Handled;
        });
    }
}
```

- **A contribution method is called once per activation.** What it returns is what the plugin contributes until it is
  stopped or rebuilt. The runtime owns handles, registration, ordering, validation and removal; a contribution that
  breaks a rule (a duplicate id, too many buttons) is left out with a diagnostic, not thrown.
- **A notification with a title** (`IPluginUiService.NotifyAsync(PluginNotification)`: title, body, tone, session) is a
  default interface method that falls back to `NotifyAsync(string)` with the title and the body; the desktop sends it
  through `DesktopNotices`, the channel of the sessions that are done or wait.
- **Plugins see services, not frontends.** A command receives `PluginCommandContext` (`Ui`, `Sessions`, `Prompts`,
  `Workspace`), never raw command text, frontend view models or controls. `IPluginServices` gives the `alta` bridge,
  state, database, tasks, canvases, spaces, identity and asks. A host without a window gives no-op services
  (`HasInteractiveUi` is false).
- **Asks are answered for the user, never by an agent.** `Services.Asks` (`IPluginAskService`) reads the question or
  review request a session waits on and answers or cancels it as the window does, naming the revision it read, so an
  answer to an ask that changed meanwhile is refused. An agent must not answer what it asks (an approved review lets it
  commit), and an agent can write a plugin of a folder, so only the built-in Mobile plugin gets a working service: the
  runtime asks the host for the service of each plugin (`IPluginAskRuntimeService.ForPlugin`, with whether the plugin
  is built in), and the desktop gives it to `builtin:mobile` without a package folder, the no-op service to every other
  plugin; a host without that interface gives none. The services of a plugin's `alta` command, which an agent runs,
  are always wrapped and have the no-op service.
- **Permission requests are answered the same way.** `Services.Permissions` (`IPluginPermissionService`) reads the
  commands, file changes and skills a session waits on, and allows one once or denies it, through the service the window
  answers with, which takes one answer for a request. An agent must not allow what it asks, so the same rule applies:
  `IPluginPermissionRuntimeService.ForPlugin` gives it to `builtin:mobile` without a package folder and the no-op service
  to every other plugin, a host without that interface gives none, and a plugin's `alta` command has the no-op service.
  A plugin cannot allow a skill for good: that stays in the window.
- **Other machines are served the same way.** `Services.Machines` (`IPluginMachineService`) lists the machines the
  desktop reaches (paired, and those of its server) with their state, how they are reached and what this computer may do
  there, and reads, prompts, stops and starts sessions on them, by the machine and the session together, never by a
  session id alone (a moved session exists on two machines). It acts with the desktop's device key and the node API, so
  each machine checks `view`, `drive` and `start`, and no plugin runs a command line on another machine. As for asks and
  permissions, `IPluginMachineRuntimeService.ForPlugin` gives it to `builtin:mobile` without a package folder and the
  no-op service to every other plugin; a node, which is not a controller device, gives none.
- **One contract, four applications.** All hosts run the same runtime. `PluginAttribute.Frontends` says which
  applications a plugin supports; a host does not activate one made for another. The default, `All`, is the desktop
  and the terminal: the command-line application (`altacli`, no window and no user) is a third value, `Cli`, that a
  plugin names explicitly when its contributions for agents work without a window, so a plugin written for a window
  never starts there by surprise. CodeAlta Node (`altanode`, no window, stays on) is a fourth, `Node`: a node starts the
  plugins that name it and those that name `Cli`, so a plugin that serves something while its host runs (the Mobile
  page) names `Node` and never starts in `altacli`, which ends with its prompt. A node gives its plugins the services
  that need no window (the `alta` bridge, private networks, the page files); the asks and permissions of a node reach
  `builtin:mobile` only, and a plugin of a folder gets the no-op services. A host that names no application (`None`, tests and tools) starts every plugin.
  Portable results carry `Text`,
  `Markdown` and `Html`: the desktop shows the richest, the terminal ignores `Html`. Desktop-only contributions
  (canvases, buttons, landing cards, scripts) are declared everywhere and drawn only by the desktop.
- **The scope comes from the location.** A plugin under `~/.alta/plugins` is global; one under
  `<project>/.alta/plugins` belongs to that project and only applies there.

Contribution areas, all virtual methods of `PluginBase`:

| For agents | For the window |
| --- | --- |
| Agent tools (`AgentTool`), `alta` command roots (`GetAltaCommands`), static and dynamic prompt parts, final instruction processors, prompt-submit, before-run, tool-call, tool-result and run-end hooks, agent-event observers, model provider types (`GetModelProviders`), resource roots (skills), issue trackers (`IIssueTrackerSource`), private networks (`IPrivateNetworkSource`) | Commands with key bindings, status items and region content, dialogs, prompt pickers, buttons, canvases, landing cards, timeline cards (session-event projections), command-line options (terminal) |

**Private networks.** The ways the person's own devices reach this computer without opening it to the Internet are
`IPrivateNetworkProvider`s: Tailscale and Dev Tunnels in `CodeAlta.Plugins/PrivateNetworks`, then those of the active
plugins (`IPrivateNetworkSource`), in one `PrivateNetworkRegistry` of the desktop, which plugins read as
`Services.PrivateNetworks`. A network says where this computer is on it (`Presence`: the fleet names it so in its pairing
links) or publishes a page of the loopback address at an HTTPS address (`Publish`: the Mobile plugin). One id names one
network, CodeAlta's first; a network that fails is passed over, never fatal. The publisher keeps its own state through its
host, so the Mobile plugin knows no network of the registry by name. The plugin adds one of its own on a desktop,
`OwnAddressNetwork`: an HTTPS address of the person. It publishes nothing: it asks the address for the id its server
made in this run, and serves only when that id comes back.
For a server reached over SSH, the same registry recognizes its public address through `OwnsAddress`. The matching
provider diagnoses or publishes through `IPrivateNetworkRemoteHost`; only that host knows SSH and elevation, and only
an explicit publication request permits changes. Network-specific commands and diagnostics stay in the provider,
not the reach step or the desktop's process adapter.

**Automation triggers and scripts.** `GetAutomationTriggers()` gives triggers of automations, each with an
`IAutomationTriggerSource` that is polled with a cursor or keeps a listener running. The plugin only reports events:
the automation engine (`AutomationSources`, `AutomationService.Sources.cs`) owns the cursor, the dedup by event id, the
retries and the runs, and treats the events as someone else's text. The built-in Project and Automation triggers are
sources of the same contract, so the engine has one path for all of them. `GetScripts()` gives scripts to the library
of Code Mode; a trigger may name one it comes with, which an automation runs without a model to call the plugin back.
A type or a script name carries a prefix of the plugin, since the configuration file names it alone: a second plugin
with the same one shadows the first, with a diagnostic.

Two rules protect the host from a plugin:

- **Bounded admission.** An activation has at most 64 outstanding callbacks (agent events, landing cards). An event
  observer is called only when it overrides `OnAgentEventAsync`, and can opt out of streaming deltas
  (`ObservesContentDeltas`); deltas never take the last 16 slots, so the events that end a run always get through. A
  slow observer must enqueue and return.
- **Synchronous callbacks read fields.** Status items and button states are read whenever the window draws: they
  must not touch files or the network. Anything slower is asynchronous with a limit (landing cards: 5 seconds).

The events of a session reach the observers in the order the session published them, each after the one before it has
returned (`PluginEventOrder`; a turn is taken on the session's actor). The wait is bounded: an observer that takes longer
than five seconds no longer holds the later events, which then go on as they come, so a stuck plugin cannot hold the queue
of a session. Different sessions never wait for each other.

Instruction processors run after the whole prompt is composed and before it is hashed and sent; the host records what
each changed in the prompt manifest, without the text. They are an audit and extensibility hook for trusted code, not a
security boundary.

### Tool hooks

`OnToolCallAsync` and `OnToolResultAsync` see every tool call of a session, whoever provides the tool. The session owns
the one place they run: `AgentSession` wraps each tool of its table with the `AgentToolInterceptor` of its options
(built-ins, plugin and MCP tools, tools registered during a run, the nested calls of Code Mode, the tools of CodeAlta an
agent CLI calls over MCP), and `SessionRuntimeService` makes it from `PluginOrchestrationBridge.CreateToolInterceptor`
for every host. The plugin tool wrapper checks the current owner and session policy (`StartsPrograms`, `SafeInSandbox`)
without running the hooks a second time. A turn executor whose agent runs its own tools asks the same interceptor
before them: Claude Code from a `PreToolUse` callback for every tool (block, the model reads why; approve, below),
an ACP agent when it asks permission (block only; the protocol carries no reason). Their results are not hooked.

The order is an invariant: **plugin before-hooks → host guards (`AgentCommandGuard`, `AgentWriteGuard`, disabled
tools, `StartsPrograms`) → permission prompt → sandbox router → the tool → plugin after-hooks.** The guards and the
prompt live in the handlers of the tools, below the interceptor, so arguments a hook replaces go through all of them: a
plugin can make the policy stricter, never looser. That is also why no plugin hook answers a permission prompt: one that
could allow would be the only way around the guards. The one decision that answers a prompt,
`AgentToolCallDecision.Approve`, belongs to the guard of an automation with Autonomy (`SessionToolGuards` keeps it, the
plugin bridge masks its capability): Claude Code offers it (`AgentToolHookCapabilities.Approve`) for a tool of an MCP
server it runs itself (`mcp__<server>__<tool>`, named by the CLI), and answers the `can_use_tool` of that same call
(same id, tool and input) without asking the run, after its own checks (no shell, plan mode). An ACP agent names its
tools by a title it writes, so it offers none.

The adapter calls only the plugins that override a hook (read once at activation), one after the other: the first block
wins, replaced arguments are the next hook's input, each result hook sees the result the one before left, and details a
hook attaches go on `AgentToolResult.Details` under its plugin id, recorded with the call and never sent to the model.
Each hook runs with the plugin's `HookTimeout` and its own failure handling: a hook that throws or times out is a
diagnostic of its plugin and does not decide (fail open), unless the plugin declares `ToolHooksFailClosed`, for checks
that must not be skipped. A hook the host stops waiting for is left running and observed, never awaited.

`OnAgentRunEndedAsync` follows the published events (`PluginRunEndHooks`, beside `RuntimePluginAgentEventObserver`): a
run that ended with its idle event, never one that failed or was stopped, asks the plugins, and the first prompt is
delivered as a host prompt of provenance `plugin`. A session is continued at most three times in a row; a prompt of any
other provenance resets the count, so a plugin cannot keep a session running by itself. The hooks run beside the events,
never in their way.

The prompt-submit hooks (`GetPromptProcessors`, `OnPromptSubmittingAsync`) run where a prompt of the user is sent: the
owned send of `OwnedSessionCommandService` (the desktop, the command line), its steering of a running turn (the
desktop) and the terminal's own dispatch. They see a prompt only when it has no provenance, that is when the user typed
it: a host prompt (a reminder, a job result, a fallback, a run-end continuation) never goes through them, so a plugin's
continuation is not rewritten in a loop. They run before the prompt's references are resolved and before anything is saved or attached;
a prompt they handle or cancel settles its send or its steer with `plugin_handled` or `plugin_cancelled` and the
plugin's message, and their prompt parts join those of the before-run hooks for that run only: a steer carries its text
alone, so the instructions of the turn it joins do not change.

The compaction hooks (`GetCompactionContributions`) run around a manual compaction only: the desktop runs them in
`OwnedSessionCommandService`, the TUI in `PluginHostBridge`. The before-hooks come first; in the desktop a cancel
settles the compaction with a stable code (`compact_plugin_cancelled`) while its reason is recorded in the journal. In
both, the instruction text goes with the compaction (`AgentCompactionOptions`) to the summary request, or after the
`/compact` of an agent that compacts its own context, never into the instructions of the session; the after-hooks run
once it settled (in the desktop before its receipt does) with the summary of `AgentCompactionOutcome`. A compaction a
session makes by itself inside a run is not hooked: it recovers a context that is full, so it can neither wait for a
plugin nor be refused.

## Source plugins: build and load

Startup, refresh, explicit changes, Settings and CLI requirements share one resolver, `PluginInventory`. It considers
local folders (`~/.alta/plugins/`, `<project>/.alta/plugins/`) alongside [Git declarations](catalog-and-config.md#plugin-sources)
(`[plugin_sources.<id>]`). It chooses the nearest project owner by ID before reading package files, independently of
the global scope. A pending or conflicting entry has diagnostics but no package to build. An external ID cannot take
a built-in's name. Explicit operations recheck the current inventory: neither an old path nor another activation
with the same ID proves ownership.

The host assigns each activation and registration a `PluginOrigin`. Its `PluginOriginKind` is `Local`, `BuiltIn` or
`External`. For external packages the origin carries the declaring root and approved generation, not the consuming
project or an ID supplied by the plugin. Local and admitted external packages share the build and load path:

```mermaid
flowchart LR
    Inventory["PluginInventory<br/>admitted, enabled packages"] --> Generate[generate root build files]
    Generate --> Build["dotnet build plugin.cs"]
    Build --> Load[collectible load context]
    Load --> Activate[activate, startup hooks]
    Activate --> Register[register contributions]
```

- **Layout.** A package is `<root>/<package-id>/plugin.cs` (a file-based C# program, plus any files it pulls in with `#:include`, `#:exclude` or `#:ref`). CodeAlta
  owns the root files `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props` and `global.json`:
  they pin the SDK and the versions of the host assemblies and shared packages, so a plugin always compiles against
  the API it will run with. A package that brings its own copies of those files is diagnosed as unsupported. A generated `.gitignore`
  keeps only the sources in a repository. An installed tool has no `Directory.Packages.props`, so versions come from
  the host assemblies' product versions.
- **One authoring profile for both applications.** Both ship `CodeAlta.Plugins.Tui` and the terminal UI assemblies
  (`PluginAuthoringProfile.Terminal`), so a plugin with terminal visuals still loads in the desktop. The generated
  props record the running executable: starting the other application regenerates them and rebuilds once.
- **Build** (`PluginBuildService`) runs only when the sources or the generated inputs changed (a manifest stamps
  both). Compiler errors become `PluginBuildDiagnostic`s with paths relative to the package.
- **Load** (`PluginAssemblyLoadContext`): each package gets a collectible `AssemblyLoadContext`, and its assembly is
  read into memory with its symbols, so the build output is never locked and the next build writes over it. CodeAlta
  assemblies and shared authoring packages resolve from the host context (one copy of each type); a plugin's own
  package dependencies resolve from its output folder.
- **Desktop startup** builds while the start screen shows progress; failures are logged, notified once and shown per
  plugin in Settings > Plugins. The terminal shows build progress in the console.

### Changing plugins while the application runs

`PluginRuntimeManager` changes one package at a time (`PluginRuntimeReload.cs`): `BuildPackageAsync` (compile only),
`ReloadPackageAsync`, `StopPackageAsync`, `RefreshPackagesAsync` (apply what changed on disk and in configuration) and
`ApplyBuiltInAsync`. A reload keeps the application usable while a plugin is written:

1. The package is built first. A failed build changes nothing: the running version keeps running.
2. The running plugins are deactivated and their contributions removed, with ten seconds to stop; the collection of
   the old load context is not awaited, since a session may still hold one of its tools.
3. The new assembly is loaded and activated; when nothing starts, nothing of the package runs.

Changes are serialized and owned by the runtime: once the build ended, a change completes whatever its caller does,
and a plugin callback that asks for a change of plugins is refused rather than waiting for itself. `Changed` tells a
host to read contributions again. A session binds a plugin tool at call time (`PluginOrchestrationBridge`), so a tool
whose plugin was rebuilt calls the new code, and `alta plugin reload` registers changed tools into the running turn.
This is how an agent writes a plugin from a session: `alta plugin create|build|reload|status|api` and the built-in
`codealta-plugin-runtime` skill.

## External plugins

The declaration travels with the project; the approval stays on the machine. Under the global profile,
`external-plugins/state.json` binds the physical profile, scope, declaring root and ID to the repository and host
authentication context, folder, selector, pin, resolved commit, Git tree, digest and generation. Only a matching,
intact snapshot in `external-plugins/packages/<generation>/<id>/` is admitted. Startup and listing never contact
Git. A changed declaration, missing approval or modified file requires review, not fallback to an older copy.

### Acquisition and review

- Desktop's `PluginsService` uses `IUserPresenceVerifier` to confirm contact before inspecting a repository or
  fetching a pending declaration. This is separate from confirming installation. No system verification means no
  new approval. Upgrades and revocations also require verification. `plugins.list` and `plugins.git` (`availability`)
  surface system verification availability and its reason up front, and refusals carry the verifier's reason to the UI
  and `alta plugin` callers. Settings and live requests use the same `ExternalPluginManager`.
- `ExternalPluginGit` runs host Git non-interactively against a bare cache in `cache/plugins/git/`, limited to
  HTTPS and SSH, with redirects, URL rewrites, hooks and submodule recursion excluded. `PluginGitRepository`
  walks the selected tree with `ls-tree -z` and reads raw blobs with `cat-file --batch`, without a checkout or
  working-tree filters. The bounded export accepts portable, non-colliding regular files, not links, submodules,
  LFS pointers or build settings supplied by the package.
- `ExternalPluginSnapshot` checks every C# file for directives. It accepts `#:package` and restricts `#:include`,
  `#:exclude` and `#:ref` to C# paths within the source file's directory. Its `v1:` SHA-256 digest covers sorted,
  length-prefixed UTF-8 paths and file bytes, including scripts and images. Desktop shows the staged changes
  before asking the operating system to verify the user again. The review expires after ten minutes and can be
  used only once. The host rechecks the caller, scope, config revision, previous approval, target and staged bytes.
- `ExternalPluginUpdateChecker` contacts only unchanged, verified sources with an update channel, on request.
  It shares ref listings by repository and authentication context and fetches each target once. An unchanged
  subtree needs no upgrade. Results in `cache/plugins/checks/` are tied to the approval, never a grant of trust.
  An inherited source can be checked in a child but upgraded only at its owner. An upgrade requires a verified
  fast-forward without warnings, checked within the last 24 hours.

### Publication and retirement

1. `ChangeExternalAsync` enters the runtime change gate once. Under ordered installation locks the publisher moves
   each reviewed package to a fresh generation that the inventory cannot yet admit. For each enabled package
   selected by this host's startup roots, it **builds before retiring the old version**. A failed build leaves
   that entry's config, approval and running code intact. Disabled packages and those outside the startup roots
   are installed without a build.
2. Build attempts use fresh directories under `cache/plugins/build/<generation>/`, outside the immutable sources.
   `ExternalPluginOutput` hashes the output directory including dependencies and runtime files. Reusing a manifest
   requires its separate SHA-256 receipt and matching package and output. Publication and load recheck integrity.
3. Under the approval writer lock the publisher revalidates the successful entries, makes any config edit once
   for the owner and replaces the approval records. These are separate writes: a pending marker blocks stale
   approval after an interruption between them. The batch reports each outcome separately.
4. After publication the transition completes despite cancellation. Outside the publication locks but still inside
   the change gate, `TransitionExternalAsync` resolves the winner again, retires all old keys for that scope and ID
   and activates the matching prepared build. It never re-enters `ReloadPackageAsync`. A startup failure is not a
   compile failure: the host reports what runs rather than rolling back code that may have had side effects.

`ExternalPluginGenerations` leases snapshots across processes during reads, builds and active use. Another host may
keep the previous generation until it refreshes or restarts. Cleanup requires an ownership receipt, no current
approval for that generation and an exclusive lock; deferred deletes are retried on lease release and startup.
Disabling keeps approval. Forgetting approval revokes it locally; removing a source also edits its declaring file.
Neither deletes the plugin's settings or data.

### Live commands

`alta plugin list [--detailed]` and `alta plugin status <id> [--global | --project]` read the inventory and cached
results without Git or `AltaPluginWorkshop`. They include pending sources. The `origin` field distinguishes
`builtin`, `local` and `git`.
The Git operations require an interactive, unrestricted Desktop agent session with shell commands enabled and
without command review. Scope and visibility come from the calling session's catalog project and space, not its
working directory. A worktree session cannot target the original project.

- `check-updates [<id>] [--global | --project]` checks approved sources without building or installing.
- `inspect <repo>` lists candidate folders without building. `add <repo> --id <id>` selects one folder, the root
  by default. Both accept `--path <dir>` and at most one of `--branch <name>`, `--tag <name>` or `--commit <sha>`.
- `add`, `upgrade <id>...` and `remove <id>` require exactly one of `--global` and `--project`. They request
  Desktop review, never grant approval. `reviewRequested` is distinct from the result of applying the change.

## Enablement, spaces and safe mode

- Source plugins default to enabled; enablement never substitutes for approval. `[plugins.<id>] enabled = false`
  keeps one from building or loading. Each built-in has its own default (`BuiltInPluginDefinition.EnabledByDefault`);
  a switch applies at once.
- `[plugins.<id>] spaces` in the global configuration assigns a plugin to spaces. Plugins load once per process, so a
  space only hides what a plugin contributes to the sessions and panes of other spaces
  (`PluginContributionAdapterService.IsAvailableInSpace`, checked before the project). Observers and background work
  keep running. A plugin that serves something of its own (Mobile) reads its spaces with `Services.Spaces`; a plugin
  never reads `config.toml` itself: its settings come through `Services.Settings`.
- Safe mode (`CODEALTA_DISABLE_PLUGINS=1`; `--no-plugins` or `--plugin-safe-mode` in the terminal) skips discovery,
  build and load before any plugin command-line option runs, and starts the window without plugin scripts.

## The page side (CodeAlta Desktop)

### HTML is data

A plugin's HTML (results, dialogs, canvases, cards) is sanitized by DOMPurify (`pluginHtmlSanitizer.ts`): an
allow-list of elements and attributes, `alta-*` classes only, links shown and never followed; scripts, styles, event
handlers, images, frames and forms are removed. Interaction goes through attributes that `PluginHtml.tsx` handles by
delegation: `data-alta-command` runs a command of the plugin for the pane the fragment belongs to, `data-alta-action`
calls the plugin's action handler with the named fields. Elements of class `alta-markdown` and `alta-chart` are drawn
by the window's own Markdown and chart components. This is the invariant: text that comes from outside (an issue, a
tool result) never becomes script, whatever the plugin writes.

### Scripts

A plugin that wants JavaScript gives a `PluginScript` beside its HTML, never inside it: `File` (a `.js`/`.mjs` of the
package), `Inline` (modules as text), or `App` (a module of the application's own build, accepted only for built-in
plugins). The module either exports a React component, drawn in the window's own tree inside an error boundary, or
`mount(root, alta)`, which fills the sanitized fragment and returns a cleanup. The `alta` object is the only thing a
script touches: its context, visibility, an abort signal, `alta.host` (open a file, a session, a canvas; notify; set
the tab title), the theme, `alta.html` (sanitize), and `alta.rpc` for canvases.

`DesktopPluginModules` serves modules at `app://codealta/plugin/<plugin key>/<stamp>/<path>`, from the application's
origin, so the page's content security policy (`script-src 'self'`, no inline script, no eval) stays unchanged. It
serves only files below the package folder, of web types and bounded size, never through a link. The stamp changes
with each reload, so a new version is a new module address.

### Lent libraries

Scripts import `react`, `react-dom`, `@blueprintjs/core`, `@blueprintjs/table`, `flexlayout-react`, `lucide-react`,
`@xyflow/react`, `@observablehq/plot` and `codealta` and get **the instances the window runs**. Sharing is a requirement, not a saving: two copies of React
break hooks and contexts, and a plugin's popover must open in the window's layer with its theme.

- Each library is an entry of the Vite build (`frontend/src/lent/*.ts`, listed in `lent/libraries.ts`) emitted at a
  fixed address with its exports whole, sharing chunks with the application.
- An import map in the entry document maps the names. An import map is inline, so its SHA-256 is the one addition to
  `script-src` in `neoastra.json`; the build writes the map, and tests on both sides compare its hash with the policy.
  Adding a library means a new entry, `libraries.ts`, and the new hash.
- There are two tiers. The HTML vocabulary and the `codealta` module (`html` for JSX without a build, hooks for the
  `alta` object and RPC, Markdown, code, diagrams, Vega-Lite charts, icons, links, charts) are CodeAlta's and stay stable across
  releases. The libraries follow their own versions (`alta.versions`). The application's state, RPC services and dock
  are never lent.
- Agents write plugins from the skill's references (`codealta-plugin-runtime/references/script-api.md`,
  `script-libraries.md`), checked against the exports by `scriptApiReference.test.ts`. A measured authoring run showed
  that without them an agent reverse-engineers the minified bundle; keep them aligned when a lent library changes.
  An authoring API is added only for a measured benefit.
- A built-in plugin whose interface is part of the frontend names an application module (`lent/appModules.ts`, served
  at `lib/app/<name>.js`) instead of a file.

### Canvases

A canvas is a tab whose state belongs to the plugin; the tab is a view. Closing the tab loses nothing, a restart
restores the tab and asks the plugin again, and an agent can describe it or run its actions without a tab
(`alta canvas ...`). A canvas has a scope (application, project, session) and an instance is identified by canvas,
space, scope subject and an optional key, so opening the same identity twice focuses one tab. `Open` returns a view
(fixed HTML, or a renderer called again on invalidation), and the plugin pushes updates through its context. A
rebuilt plugin reopens its instances; a stopped one leaves its tabs waiting, offering to rebuild. A canvas with
`Placement = Settings` is the settings page of its plugin instead of a tab. Buttons (title bar, rail, project and
session menus) and landing cards name a command or a canvas of the same plugin; their limits per place keep the window
the user's.

### The RPC carrier of `alta.rpc`

A canvas script calls its plugin's C# handlers by name (`canvas.Rpc.Handle`, `Stream`, `PublishAsync`; `useRpc` and
`useStream` on the page). The page's RPC contract is generated and frozen when the host is built, and plugin code gets
no native bridge, so plugin calls cannot be services of that contract. Instead:

- Each open canvas instance gets **its own NeoAstra host, built at run time** from what its plugin registered in
  `Open` (`DesktopCanvasRpc.cs`: `PluginRpcRegistry`, `CanvasRpcEndpoint`). Requests are `JsonElement` to NeoAstra and
  typed records to the plugin, read with the plugin's `JsonOptions`. The abstractions know nothing of NeoAstra, so the
  terminal and the plugin contract take no dependency on it.
- Frames travel on the existing `canvases.watch` channel (`ICanvasRpcCarrier`), because the page has a fixed
  [budget of channels](desktop.md#limits-and-the-channel-budget); frames are batched by the page and queued in order by the host, and a slow page holds back the stream
  behind it (stream credits stop the plugin's iterator, also while the tab is hidden).
- Connections are named per instance and per page generation, so a reloaded page never talks to the session of the
  page it replaced. Handlers run on the thread pool; the page's RPC thread never waits for a plugin.
- What a handler throws never reaches the page: it is logged by the plugin's logger and the script gets
  `internal_error`, unless the handler throws `PluginRpcException` with a code and a message made to be shown. Limits
  (frame and result sizes, concurrent calls and streams, rate, 30 s timeout) are NeoAstra options of the endpoint.
- A call is never replayed: after `timeout` or `connection_closed` a mutation may have been applied, and the script
  decides.

## Data

| Service | Use | Where |
| --- | --- | --- |
| `Services.Settings` (`IPluginSettingsService`) | The settings the plugin declares (`GetSettings()`), which the user changes in Settings and agents with `alta settings` | `config.toml` under `[plugins.<id>]`: the user's file, or the project's for a setting of each project (`PluginSettingsStore`) |
| `Services.State` (`IPluginStateStore`) | Small documents read and written whole | JSON files under `~/.alta/plugin-data/<plugin key>/` (user, session) or `<project>/.alta/plugin-data/<plugin key>/`, written atomically |
| `Services.Database` (`IPluginDatabase`) | Rows that are queried, filtered, summed, or that grow | Tables of the application database (`<state root>/data/alta.sqlite3`, see [catalog and config](catalog-and-config.md)) |

Settings are declared, not stored by the plugin: the host validates them (`PluginSettingValidation`), writes one key
of the table with `ConfigTableSyntax` so the rest of the file stays, and gives each plugin a view of its own keys whose
`Changed` is raised after a write through the registry of the settings (`DesktopSettings`). A hand edit is read at
the next read, which is why a plugin reads a value when it uses it. The same declarations put the settings in the search
of Settings, `Ctrl+P`, `alta settings` and `alta search`; agents change only those the plugin marks `ReadWrite`.

The database service gives each plugin a stable `TablePrefix` from its key, versioned migrations run in one write
transaction, reads on a connection that never waits for a writer, and writes in turn with every other writer of the
application. A migration that touches an object outside its prefix is rolled back: a plugin is trusted, so this is a
checked convention, not a wall. Writes must stay short (others wait), and a write cannot start another write. When
the database file is replaced after damage, the host reruns the last migration before the plugin's next access, so
migrations depend on nothing but their arguments. Data stays when a plugin is disabled; the host can list and drop a
plugin's tables.

## Background work and unload

Long work uses `Services.Tasks.Run` (or `Tasks`), never an untracked `Task.Run`: the runtime cancels tracked tasks at
deactivation and waits for them before unloading. Where the host retains sessions automatically, a task claims
protection of every session before it starts unless it declares `SessionRetentionIndependent` (it never starts,
queues or changes a session); a callback whose dependencies cannot be proven finished keeps its claim. Unload can still
be delayed by static references, native resources or untracked work: collectible contexts are not a guarantee.

## Built-in plugins

| Id | Project | Applications | What it adds |
| --- | --- | --- | --- |
| `git` | `CodeAlta.Plugin.Git` | all three | The provider of a repository from its remotes (GitHub, GitLab, Azure DevOps, Bitbucket), its issues and pull requests as an issue tracker, and the provider CLIs (`gh`, `glab`, `az`) as agent tools when installed |
| `jira` | `CodeAlta.Plugin.Jira` | all three | A Jira tracker for projects whose `.alta/issues.toml` names one, through the Atlassian CLI, and `alta jira` |
| `mcp` | `CodeAlta.Plugin.Mcp` | all three | MCP servers, see [MCP](mcp.md) |
| `statistics` | `CodeAlta.Plugin.Statistics` | desktop, terminal | Timeline cards everywhere; in the desktop the statistics store, canvas, button and landing card, see [statistics](statistics.md) |
| `acp` | `CodeAlta.Plugin.Acp` | all three | The provider type `acp`, see [providers](providers.md) |
| `landing` | desktop project | desktop | The canvas of the landing page; the cards on it are other plugins' |
| `search` | desktop project | desktop | The canvas and landing card of the search index |
| `mobile` | `CodeAlta.Plugin.Mobile` | desktop and node, off by default | A local server published through a private network of `Services.PrivateNetworks` (Tailscale Serve on the tailnet, a Dev Tunnel of the user hosted by the `devtunnel` command line, or a network a plugin brings), that serves the sessions of its spaces to a phone, acting through `alta` (images by an id resolved from the records of their session, never a path from the phone), and answers their asks through `Services.Asks`. It keeps no usable secret on disk, only the SHA-256 of the pairing token and of each phone's key, so a program that reads its files cannot answer as the user. A desktop lists the machines it reaches through `Services.Machines` once its person allows it; a node serves its own sessions for its owner (permission requests only, no questions, reviews or files, and not on a machine that lets other people in), admitted as a paired device's work |
| `ui` | desktop project | desktop | On request, the tools that see and drive the window; not offered when the user reviews commands, since a session could then answer its own review |
| `browser` | `CodeAlta.Plugin.Browser` | desktop, command line | On request, the tools of Chrome DevTools MCP over a real browser, with the same names as those of `ui`, so that a session has one set or the other; see [browser](browser.md) |

"All three" is the desktop, the terminal and the command-line application (`Cli`), and a node runs them too: what these plugins give agents
(tools, `alta` roots, prompt parts, hooks, provider types) needs no window. Their attribute and their definitions in the
built-in lists of the hosts say the same.

Two invariants of the integrations:

- **Credentials go only to their own host.** Issue trackers resolve a token per provider host (environment, then the
  provider's CLI) and send it nowhere else; the one exception is the `vssps` host of the same Azure DevOps
  organization, which alone answers the group memberships the filters of pull requests need. Provider CLIs run with the identity of the session's space (its CLI
  profile folders), and lookups are cached per profile, so one account never reads what another read. Jira signs in
  through `acli` with the token on standard input, never on its command line, and a project's shared file cannot
  choose which token goes to its site.
- **Tools that start programs** (`gh`, `glab`, `az`) take arguments as an array (`ProcessStartInfo.ArgumentList`,
  never a shell string), are marked `StartsPrograms` so the host refuses them to a session without `shell_command`, and
  on Windows never start a batch file, which `cmd.exe` would parse again.

The desktop serves each built-in's backend only; the terminal adds its own presentation (the `/mcp` dialog, the `#`
issue picker, statistics visuals) from `src/CodeAlta.Tui`.

## Troubleshooting

- **Build failures**: Settings > Plugins and `alta plugin status <id>` show compiler errors with file, line and
  column; the log has the full output.
- **Missing SDK**: source plugins need the .NET 11 SDK the generated `global.json` selects.
- **Dependency load failures**: plugin-owned packages must be copied to the plugin output by the SDK.
- **A broken plugin**: start in safe mode, then disable or fix it.
