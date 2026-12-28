---
title: For developers
---

# Plugin development

A source plugin is a `plugin.cs` file (with any extra C# files it includes) that CodeAlta builds and loads. CodeAlta Desktop builds it again while it runs, so a change shows at once. The same plugin runs in CodeAlta Desktop and CodeAlta TUI.

> [!WARNING]
> Build and load only plugins you trust. Building runs the .NET SDK, NuGet and MSBuild; loading runs the plugin's code inside CodeAlta.

> [!IMPORTANT]
> The plugin API can change between CodeAlta releases.

This page covers the workflow and the core API. What a plugin shows in the window (HTML, scripts, buttons, canvases, cards) is on [Plugin UI](ui.md).

## Ask an agent to write it

In CodeAlta Desktop, ask a session in your own words:

```text
Write a plugin that shows the current git branch beside the prompt, with a command that lists the last ten commits in a dialog.
```

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-plugin-agent.webp" alt="A session of CodeAlta Desktop that wrote a plugin: its request, the tool calls of the agent, the dialog of the new command with the last ten commits, and the git branch beside the prompt" loading="lazy">
  <figcaption class="small text-secondary mt-2">A session wrote this plugin: the dialog of its command, and the branch beside the prompt.</figcaption>
</figure>

The agent creates the plugin under `~/.alta/plugins`, for all your projects. Ask for a plugin *for this project* to keep it under the project's `.alta/plugins`.

The agent follows the built-in `codealta-plugin-runtime` skill, which has sample plugins, a [script API reference](https://github.com/CodeAlta/CodeAlta/blob/main/src/CodeAlta.Catalog/BuiltinSkills/codealta-plugin-runtime/references/script-api.md) and a [library index](https://github.com/CodeAlta/CodeAlta/blob/main/src/CodeAlta.Catalog/BuiltinSkills/codealta-plugin-runtime/references/script-libraries.md) for JavaScript. It works with these commands:

{.table}
| Command | What it does |
|---|---|
| `alta plugin create <id>` | Writes a first `plugin.cs` under `~/.alta/plugins/<id>` (or the project with `--project`), builds it and starts it. |
| `alta plugin reload <id>` | Builds again and replaces the running plugin. A failed build returns the compiler errors, and the old version keeps running. |
| `alta plugin status <id>` | The state of the plugin, its last build, what it adds and its errors. |
| `alta plugin api <name>` | A type of the plugin API with its members, from the running version of CodeAlta. |
| `alta plugin open <id>` | Shows the plugin to you in the code editor. |

The agent can call a tool its plugin adds in the same turn. With the [UI tools](../ui-tools.md), it also runs the plugin's command in the window and checks the result.

CodeAlta Node (`altanode`) supports `alta plugin create`, `build`, `reload` and `refresh` in unrestricted sessions (without `open` or interactive Git review), and exposes `altanode plugins` plus the **Plugins** section on the machine's page in CodeAlta Desktop. Sandboxed sessions on a node can only run `alta plugin list`, `status` and `api`. The workshop also refuses changes when the session requires command review or has the shell turned off.

CodeAlta TUI loads plugins when it starts: the agent writes the file and you restart. A session whose [permission mode](../workspace/settings.md#tool-permissions) asks before commands cannot create or build a plugin.

## Create a plugin

In CodeAlta Desktop, open **Settings > Plugins** and click **New plugin**, then enter an id. CodeAlta creates the folder with a first `plugin.cs`, starts the plugin and opens it in the code editor. Choose **Project** at the top of the page first to create it in the selected project.

You can also create the folder yourself:

{.table}
| Scope | File |
|---|---|
| All projects | `~/.alta/plugins/<package-id>/plugin.cs` |
| One project | `<project>/.alta/plugins/<package-id>/plugin.cs` |

The package id uses letters, digits, `.`, `_` and `-`, and starts with a letter or digit. A project plugin is loaded when CodeAlta starts in that project.

```csharp
using CodeAlta.Plugins.Abstractions;

[Plugin("hello", DisplayName = "Hello", Description = "Adds a /hello command.")]
public sealed class HelloPlugin : PluginBase
{
    public override IEnumerable<PluginCommandContribution> GetCommands()
    {
        yield return Command.Shell("hello", "Says hello.", static async (context, cancellationToken) =>
        {
            await context.Ui.NotifyAsync("Hello from a plugin.", cancellationToken);
            return PluginCommandResult.Handled;
        });
    }
}
```

Click **Build and reload** on the plugin's card in **Settings > Plugins**: `/hello` appears among the commands of the search (`Ctrl+P`). In CodeAlta TUI, restart.

A plugin is a public class that inherits `PluginBase`, with a public parameterless constructor. The `[Plugin]` attribute is optional, and one file can declare several plugins.

What CodeAlta does with the folder:

- It runs `dotnet build plugin.cs` with the .NET 11 SDK. No project file is needed.
- It writes `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json` and a `.gitignore` in the plugin root. Do not edit them; git keeps only your sources.
- It references `CodeAlta.Plugins.Abstractions`, `CodeAlta.Plugins.Tui` and `XenoAtom.Terminal.UI` for you.
- At start, it builds again a plugin whose source changed.

Add NuGet packages with `#:package Name@Version` at the top of `plugin.cs`, and split larger plugins across multiple C# files with .NET 11's `#:include` (individual files or globs such as `#:include "helpers/**/*.cs"`) and `#:exclude`. An optional `README.md` beside `plugin.cs` describes the plugin in the plugin list.

### The card of a plugin

In CodeAlta Desktop, **Settings > Plugins** shows a plugin as a card. Give yours its own look:

```csharp
[Plugin("notes", DisplayName = "Notes", Description = "Keeps short notes.",
    Icon = "notebook-pen", Color = "#f59e0b", Version = "1.2.0", Author = "Ada", Tags = ["writing"])]
```

- `Icon` is the name of a [Lucide](https://lucide.dev/icons) icon and `Color` a color as `#rgb` or `#rrggbb`: the icon is drawn in that color. Write both as plain string literals, so that the card of a plugin that is turned off has them too.
- `Version`, `Author` and `Tags` are shown on the card, and the search finds the plugin by them.
- The picture of the card is a file `plugin.webp`, `plugin.png` or `plugin.jpg` beside `plugin.cs`, 2 MB at most. The card shows the middle of it as a wide band (8:3, such as 680x255 pixels): keep what matters in the middle, away from the bottom left corner, where the icon stands. Without a picture, the card draws the icon on the color of the plugin.

## Build and reload

In CodeAlta Desktop, **Settings > Plugins** is where you work on a source plugin, for all your projects (**User**) or for one (**Project**).

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-plugins.webp" alt="The Plugins page of Settings: a card with a picture for each plugin that ships with CodeAlta, a search and filters above them, New plugin, and the card of a source plugin after them" loading="lazy">
  <figcaption class="small text-secondary mt-2">The card of a source plugin has a button to build and reload it and one to edit it.</figcaption>
</figure>

The card of a local source plugin has:

- **Build and reload**: builds the plugin and replaces the running one. Its commands, shortcuts, status items and pickers change at once.
- **Edit in the code editor**: opens the plugin folder in a **Plugin** tab.
- **Remove** (red): stops the plugin and moves its folder to the trash, after you confirm. Built-in plugins cannot be removed; turn them off.
- A switch that starts or stops the plugin at once.

A failed build shows the compiler errors under the plugin, with their line, and the old version keeps running. **Source changed** marks a plugin whose file is not the one that runs.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-plugin-editor.webp" alt="The code editor of CodeAlta Desktop opened on the folder of a plugin, in a Plugin tab" loading="lazy">
  <figcaption class="small text-secondary mt-2">The folder of a plugin in the code editor.</figcaption>
</figure>

A reload starts the plugin again, with new fields. Keep data with `Services.State` (see [Lifecycle and data](#lifecycle-and-data)).

### Share plugins through Git

For one plugin, put `plugin.cs` at the repository root or in a folder of its own. For several, use separate folders such as `plugins/notes/plugin.cs` and `plugins/review/plugin.cs`. Don't nest one plugin inside another. People can [install several folders from one repository](readme.md#install-from-git).

CodeAlta copies only the selected folder. Keep it self-contained:

- Include C# files, scripts and images as regular files. CodeAlta rejects symlinks, submodules, Git LFS pointers and names that differ only by case.
- Don't rely on a repository-wide `Directory.Build.props`. Keep it, `Directory.Build.targets`, `Directory.Packages.props` and `global.json` out of the plugin folder. CodeAlta supplies the build settings.
- Save C# as UTF-8. Keep `#:include`, `#:exclude` and `#:ref` paths under the file's own directory. Use `#:include "helpers/**/*.cs"`, not `#:include "../shared/*.cs"`. A `#:ref` must name a single C# file. Use `#:package` for NuGet dependencies.

Tag stable releases as `v1.2.0`, or use a prefix per plugin, such as `notes/v1.2.0`. Keep the same prefix and spelling: a check for `notes/v1.2.0` can suggest `notes/v1.3.0`, not `review/v2.0.0` or a prerelease. Publish a new tag rather than moving an old one.

For a team, select the branch or tag in **Install from Git** and keep **Pin commit** on. Commit the resulting `[plugin_sources.<id>]` entry in `.alta/config.toml`. Everyone installs the same commit and can still check for updates on that branch or tag.

## One plugin, two apps

A plugin starts in both apps unless it says otherwise:

```csharp
[Plugin("notes", Frontends = PluginFrontends.Desktop)]   // or Terminal; the default is All
```

An app does not start a plugin that does not support it, and says so in its plugin list.

The command-line application (`altacli`) runs sessions without a window and starts only the plugins that name it. Add `Cli` when what your plugin gives agents works without a window: tools, `alta` commands, prompt text, hooks, model providers.

```csharp
[Plugin("notes", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
```

Most of the API is portable: each app shows it its own way. Where the look matters, you give two forms: an HTML fragment for the desktop and `XenoAtom.Terminal.UI` controls for the TUI. `Context.Host.Frontend` tells which app runs.

{.table}
| What | Portable | Desktop form | TUI form |
|---|---|---|---|
| Notification, confirm, input, selection, text editor | `context.Ui.NotifyAsync`, `ConfirmAsync`, `InputAsync`, `SelectAsync`, `EditTextAsync` | | |
| Notification with a title, a tone and a session to open | `context.Ui.NotifyAsync(new PluginNotification { Title, Body, Tone, SessionId })` | A notification of the system while CodeAlta is in the background, a notice in the window otherwise | The title and the body as a message |
| Dialog with your own content | | `PluginUi.HtmlDialog` | `PluginTui.CustomDialog` |
| Content around the prompt | `PluginUi.Content` with Markdown or text | `PluginRenderResult.FromHtml` | `PluginTui.Visual` |
| Status item | `PluginStatusContribution` | `Command` makes it clickable | |
| Button | | `PluginUi.Button`, with a `Command` or a `Canvas` | |
| Prompt picker | `PluginUi.PromptPicker` | | |
| Timeline card | `PluginDerivedSessionEvent.Markdown` | `Html` | `PluginTerminalDerivedSessionEvent.VisualFactory` |

The desktop ignores terminal controls and the TUI ignores HTML, so a result with both forms works in both.

## Contribution points and hooks

Override only the methods the plugin needs. A `Get…()` method is called once when the plugin starts. An `On…Async` method is a hook: CodeAlta calls it each time its moment comes (a tool call, the end of a run, an event), and calls only the plugins that override it.

{.table}
| Method | Adds | Desktop | TUI |
|---|---|---|---|
| `GetCommands()` | Commands for the search or palette, the `/` menu and shortcuts | yes | yes |
| `GetUiContributions()` | Status items and content around the prompt; buttons | yes | yes (no buttons) |
| `GetPromptPickers()` | A picker opened by a character typed in the prompt | yes | yes |
| `GetSessionEventProjections()` | Cards in the session timeline | yes | yes |
| `GetCanvases()` | Tabs the plugin fills, or its settings page | yes | no |
| `GetArtifactTypes()` | Custom [artifact types](../artifacts/developers.md) with operations, Inspector script, `ViewActions`, and optional `IArtifactDocumentSource` for shared Word/PowerPoint/PDF export | yes | yes (no Inspector) |
| `GetArtifactExporters()` | Custom artifact export formats (`IArtifactExporter`) | yes | yes |
| `GetArtifactStores()` | Custom artifact storage providers (`IArtifactStore`) | yes | yes |
| `GetLandingCards()` | Cards on the welcome page | yes | no |
| `GetSettings()` | Settings the user changes in Settings, found by its search and by agents: see [Settings](#settings) | yes | no |
| `GetAgentTools()` | Tools the model can call | yes | yes |
| `GetAltaCommands()` | Commands under the in-session `alta` tool | yes | yes |
| `GetSystemPromptContributions()` | Text added to the system or developer prompt | yes | yes |
| `GetInstructionProcessors()` | Changes to the final instructions of a session | yes | yes |
| `GetResources()` | Skills shipped with the plugin | yes | yes |
| `GetAutomationTriggers()` | Triggers of [automations](../automations.md#triggers-of-plugins): see [Automation triggers](#automation-triggers) | yes | no |
| `GetCredentialProviders()` | Kinds of [vaults](../secrets/vaults.md) secrets are kept in: see [Credential providers](#credential-providers) | yes | yes |
| `GetScripts()` | Scripts of the [library of Code Mode](../sessions/code-mode.md#scripts-of-the-library) | yes | yes |
| `OnBeforeAgentRunAsync` | Tools and messages for one run; can cancel the run | yes | yes |
| `OnAgentEventAsync` | Sees the events of the sessions | yes | yes |
| `OnToolCallAsync`, `OnToolResultAsync` | Sees, blocks or changes every tool call: see [Tool hooks](#tool-hooks) | yes | yes |
| `OnAgentRunEndedAsync` | Continues a session whose run ended, with a prompt of the plugin | yes | yes |
| `GetPromptProcessors()`, `OnPromptSubmittingAsync` | Changes, answers or stops a prompt of the user before it is sent | yes | yes |
| `GetCompactionContributions()` | Hooks of a manual compaction: see [Compaction hooks](#compaction-hooks) | yes | yes |
| `GetCommandLineContributions()` | Commands of the `altatui` command line | no | yes |

The factories `Command`, `PluginUi`, `PluginTui`, `Prompt`, `AgentTool`, `Resources`, `Setting` and `Startup` build the common contributions.

`OnAgentEventAsync` receives the events of every session, including a delta for each streamed fragment. A plugin that reads only finished content returns `false` from `ObservesContentDeltas` and is spared those calls. A plugin that does not override `OnAgentEventAsync` gets no events.

The events of a session arrive in order and one at a time: the next waits for your callback to return, so return quickly and do slow work in the background. After five seconds the next event stops waiting, and order is no longer guaranteed. Events of different sessions can arrive at the same time.

### A private network

A plugin brings a VPN or a tunnel that CodeAlta does not know, beside Tailscale and Dev Tunnels: its plugin class implements `IPrivateNetworkSource` and gives an `IPrivateNetworkProvider`. Its `Capabilities` say what it does:

- `Presence`: `FindThisComputerAsync` gives the name and the addresses of this computer on the network. The pairing links of [Your Machines](../fleet/machines.md#pair-two-codealta-desktops) name it there first.
- `Publish`: `CreatePublisher` publishes a page of this computer at an HTTPS address, such as the [phone page](mobile.md). The network is offered under **Phones connect through**, with its `DisplayName` and `Description`; the status it gives says what keeps the phones out, with a button for each of its `Actions` (a sign-in). `PublicPort` adds the port of the network to the settings.
- `BrowserSignIn`: a device signs in to the network in its browser before it reaches the page, which loses what follows `#` in the address it opened. The QR code of the phone page then carries its pairing token in the query (`?k=`), which such a sign-in must keep.

For **Create my server** over SSH, a publishing provider also implements `OwnsAddress` and `CheckRemoteAsync`. Use the supplied `IPrivateNetworkRemoteHost` for every command: the network runs on the server's machine, not the desktop. With `publish` false, inspect only and return instructions. Return `private_network_publish_missing` (or `private_network_publish_missing_sudo`) to offer publication; with `publish` true, publish persistently and return `Recheck = true`. The host quotes arguments, bounds commands and handles a sudo retry without retaining its password. Put a fix page in the detail when the network needs sign-in or configuration; never include credentials.

```csharp
public sealed class AcmePlugin : PluginBase, IPrivateNetworkSource
{
    public IReadOnlyList<IPrivateNetworkProvider> PrivateNetworks { get; } = [new AcmeNetwork()];
}

sealed class AcmeNetwork : IPrivateNetworkProvider
{
    public string Id => "acme-vpn";
    public string DisplayName => "Acme VPN";
    public PrivateNetworkCapabilities Capabilities => PrivateNetworkCapabilities.Publish;
    public IPrivateNetworkPublisher CreatePublisher(IPrivateNetworkHost host) => new AcmePublisher(host);
}
```

### Automation triggers

`GetAutomationTriggers()` gives triggers that [automations](../automations.md#triggers-of-plugins) start on. A `PluginAutomationTriggerContribution` has a type with the plugin's own prefix (`acme.deploys/deploy`), its events (`on = [...]` in the configuration file, the default first), its fields (the other keys of the trigger, drawn by the editor: text, a `${secret:NAME}`, choices, a space, a project, automations) and its source, an `IAutomationTriggerSource`:

- **Polled**: `ReadAsync(context, cursor)` answers the events since the cursor and the next cursor, which CodeAlta keeps with the trigger, across restarts. The first reading has no cursor and answers no event. CodeAlta reads every five minutes, or within seconds after the plugin raises the trigger's `Signal`.
- **Pushed**: `ListenAsync(context, sink)` runs while the trigger is armed and hands each event to `sink.PublishAsync`; the token is canceled when the automation is turned off or edited, and a listener that ends is started again after a pause.

An event runs once, by its `Id`. Its `Title` and `Fields` go into the prompt, marked as someone else's text, and its `DataJson` is the `event` argument of a script. `ValidateAsync` checks the settings beyond what the fields say; a page or the sink's `SetProblem` says why nothing comes, under the trigger.

`GetScripts()` gives scripts to the library, named with the same prefix (`acme.deploys/notify`), which the user runs but never saves over. A trigger names one in `Script` to come with it, to [run without a model](../automations.md#without-a-model) by default: an event then calls the plugin back, such as an `alta` command of the plugin, with no session.

```csharp
public override IEnumerable<PluginAutomationTriggerContribution> GetAutomationTriggers()
{
    yield return new PluginAutomationTriggerContribution
    {
        Type = "acme.deploys/deploy",
        DisplayName = "Deployment",
        Events = [new("succeeded", "Succeeded"), new("failed", "Failed")],
        Fields = [new("environment", "Environment", PluginTriggerFieldKind.Text) { Placeholder = "prod" }],
        Source = this, // IAutomationTriggerSource: Delivery and ReadAsync
        Script = new PluginTriggerScript("acme.deploys/notify"),
    };
}
```

The `automation-trigger` [sample](#samples) is a complete one.

### Credential providers

`GetCredentialProviders()` adds a kind of [vault](../secrets/vaults.md) that secrets can be kept in. A `PluginCredentialProviderContribution` has a type with the plugin's own prefix (`acme.vault/secrets`, written `type = "acme.vault/secrets"` in a `[credentials.<id>]` table), its name, an icon (a brand or Lucide name in `Icon`, or an SVG in `IconSvg`), the settings the form of **Settings > Secrets and environment** draws (text, a path, a list, a switch, or a `${secret:NAME}` of this computer for a token), the form of a reference in `ReferenceHint`, and `Create`, called for each provider of that type the user adds.

The `ICredentialProvider` it creates only says whether it can answer and reads:

- `GetStatusAsync` says whether the vault can be read now (ready, locked, sign-in needed, not installed, with how to install it), and never shows a prompt.
- `UnlockAsync` is called when the user clicks **Unlock**: the vault shows its own prompt, or takes the password the page asked when `UnlockAsksPassword` is set.
- `ReadAsync(reference, interactive)` reads one value. With `interactive` false it never shows a prompt, and throws a `CredentialProviderException` with `CredentialFailure.Locked` instead. A one-time code gives its `ExpiresAt`.
- `BrowseAsync`, optional, lists vaults, items and fields by name for the picker, never a value. `Lock` forgets what it holds, such as a session key.

Two more interfaces are optional, on the same class:

- `ICredentialBatchReader.ReadManyAsync` reads several values with one call of the vault, and answers for each reference with a value or its failure. CodeAlta then gives it every secret it reads from the vault at once, at start and after an unlock. Implement it where each read starts a program or asks a server, and read only what is asked: a listing of the whole vault reads every item, and can record a view of each in its audit log.
- `ICredentialVaultApplication.IsApplicationReadyAsync` says, without a prompt, whether the application that opens the vault answers. At start, CodeAlta waits for it before it asks the vault to unlock, instead of asking once too early.

CodeAlta does the rest: the secrets kept in the vault, the memory of what was read and its duration, the masking, Ask before use and the states shown. Run a program through the full path of its file and an array of arguments, never a shell, and give a password on its standard input or in its own environment, never in an argument. A value a provider reads in another way, such as a session key, goes through `context.Mask` before anything else gets it.

Only built-in plugins and the plugins of `~/.alta/plugins` add credential providers; the plugin of a project folder does not.

```csharp
public override IEnumerable<PluginCredentialProviderContribution> GetCredentialProviders()
{
    yield return new PluginCredentialProviderContribution
    {
        Type = "acme.vault/secrets",
        DisplayName = "Acme Vault",
        Icon = "vault",
        Settings = [new("address", "Address", PluginCredentialProviderSettingKind.Text) { Required = true }],
        ReferenceHint = "team/item#field",
        Create = context => new AcmeVaultProvider(context.GetString("address")!),
    };
}
```

The publisher keeps what it needs between starts with `host.ReadStateAsync` and `WriteStateAsync`, runs its background work with `host.Run`, and says a change with `host.ReportAsync`. A plugin reads the networks of this computer with `Services.PrivateNetworks`.

## Commands and dialogs

```csharp
yield return Command.Shell("note-add", "Adds a note.", AddNoteAsync) with
{
    Label = "Notes: add",
    KeyBinding = new PluginKeyBinding(new PluginKeyGesture(PluginKey.F9)),
};
```

- `Command.Shell` is always available, `Command.Session` needs a selected session, and `Command.Prompt` belongs to the prompt editor.
- A command takes no arguments: ask the user with `context.Ui`.
- Return `PluginCommandResult.Handled`, `Cancelled`, or `Message("…")`. Set `PromptText` to send a prompt, with `EnqueuePrompt = true` to queue it.
- `context.Sessions` and `context.Prompts` give the session and the prompt draft the command started from.
- A key binding is one stroke, or `Ctrl+G` then a second stroke. A key CodeAlta already uses keeps its meaning. On the desktop, a single letter needs `Ctrl` or `Alt`.

### Dialogs

The portable dialogs work in both apps:

```csharp
if (!await context.Ui.ConfirmAsync("Notes", "Delete all notes?", cancellationToken)) return PluginCommandResult.Cancelled;
var title = await context.Ui.InputAsync("Title", "Untitled", cancellationToken);   // null when cancelled
var kind = await context.Ui.SelectAsync("Kind", items, cancellationToken);
var text = await context.Ui.EditTextAsync("Note", "First line", cancellationToken);
```

For a dialog with its own content, build the request for the running app:

```csharp
var request = Context.Host.Frontend == PluginFrontends.Desktop
    ? PluginUi.HtmlDialog("Notes", html, closeButton) with { OnAction = HandleActionAsync }
    : PluginTui.CustomDialog("Notes", visual) with { Buttons = [closeButton] };
var response = await context.Ui.ShowDialogForResultAsync(request, cancellationToken);
```

`response.ButtonName` is the button that closed the dialog, and `response.Values` holds the named fields of an HTML dialog. In the TUI, read your own controls. How to write the HTML and handle its actions is on [Plugin UI](ui.md#html-fragments).

## Agent tools and alta

`GetAgentTools()` adds tools the model can call: wrap an `AgentToolDefinition` with `AgentTool.Create`. Its calls go through the [tool hooks](#tool-hooks) of every plugin, as the calls of any other tool do.

A session has the tools of a plugin from its next prompt. The session that created or reloaded the plugin has them in the same turn.

`GetAltaCommands()` adds commands under the in-session `alta` tool. A plugin can also run `alta` commands; the result has the JSONL output, the exit code and an error summary:

```csharp
var result = await Services.Alta.InvokeAsync(["session", "create", "--project", projectId], cancellationToken: cancellationToken);
```

A prompt a plugin sends this way is titled **Plugin** in the timeline. When the user typed it in a page the plugin serves, pass `new PluginAltaInvocationOptions { OnBehalfOfUser = true }`: the timeline shows it as the user's.

## Tool hooks

`OnToolCallAsync` is called before every tool call of a session, and `OnToolResultAsync` after it, with its result: the tools of CodeAlta (`shell_command`, `write_file`, `apply_patch`, `alta`, `exec`…), the tools of plugins and MCP servers, the calls a Code Mode script makes, and the tools an agent CLI runs itself. A hook that cares about some tools only checks `context.ToolName`.

{.table}
| The context gives | |
|---|---|
| `ToolName`, `Arguments` | The tool and its JSON arguments, as the hooks before this one left them |
| `ToolKind`, `ToolPluginId` | `BuiltIn`, `Plugin`, `Mcp` or `Agent` (a tool the agent CLI runs itself), and the plugin that provides it |
| `ShellCommand` | For a shell tool (`shell_command`, the `Bash` and `PowerShell` of Claude Code, the commands of an ACP agent): the command and the folder it runs in, already read from the arguments |
| `ModifiedFiles` | The files a file tool writes, deletes or moves |
| `SessionId`, `ProjectPath`, `WorkingDirectory`, `ParentToolCallId` | The session, its folder, and the tool call of the script that makes this call |
| `CanBlock`, `CanModifyArguments`, `CanChangeResult` | What applies to this call, which depends on who runs the tool |

A hook returns `null` to let the call go on, or:

- `PluginToolCallResult.Block(reason)`: the tool does not run, and the model reads `Blocked by <plugin>: <reason>` as its failed result.
- `PluginToolCallResult.ReplaceArguments(json)`: the call runs with other arguments, which the next plugin's hook sees.
- `PluginToolResult.Replace(result)`, `PluginToolResult.Append(text)` (a diagnostic or a reminder for the model), or `PluginToolResult.AttachDetails(json)`: details recorded with the call for timeline cards and `OnAgentEventAsync`, never sent to the model.

The hooks of the plugins run one after the other; the first that blocks ends the call. They run **before** the checks of CodeAlta, the [permission prompt](../workspace/settings.md#tool-permissions) and the sandbox, which still apply to the arguments the hooks leave: a hook makes the rules stricter, never looser. A hook has `HookTimeout` to answer (10 seconds unless the plugin overrides it). A hook that throws or does not answer in time is logged in the plugin's errors (`alta plugin status <id>`) and the call goes on, unless the plugin overrides `ToolHooksFailClosed` to return `true`: the call is then blocked.

{.table}
| Provider of the session | Before a call | After a call |
|---|---|---|
| Models CodeAlta runs (OpenAI, Anthropic, Google, Copilot…) | Every tool: block or change | Every tool |
| Claude Code | Its own tools (`Bash`, `Edit`, `Write`…): block only, the model reads why. The tools of CodeAlta: as above | The tools of CodeAlta only |
| ACP agents | The calls the agent asks permission for: block only, and the agent is only told no. The tools of CodeAlta: as above | The tools of CodeAlta only |

This plugin checks the syntax of each PowerShell command before it runs, and gives the errors to the model:

```csharp
using System.Diagnostics;
using CodeAlta.Plugins.Abstractions;

[Plugin("pwsh-check", DisplayName = "PowerShell check", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
public sealed class PwshCheckPlugin : PluginBase
{
    private const string ParseScript = """
        $errors = $null
        [void][System.Management.Automation.Language.Parser]::ParseInput([Console]::In.ReadToEnd(), [ref]$null, [ref]$errors)
        $errors | ForEach-Object { "$($_.Extent.StartLineNumber):$($_.Extent.StartColumnNumber) $($_.Message)" }
        """;

    // A check that must not be skipped: a command is blocked when pwsh does not answer.
    public override bool ToolHooksFailClosed => true;

    public override async ValueTask<PluginToolCallResult?> OnToolCallAsync(PluginToolCallContext context, CancellationToken cancellationToken = default)
    {
        // The shell of CodeAlta is PowerShell on Windows; Claude Code has a PowerShell tool of its own.
        if (context.ShellCommand is not { } shell || !(OperatingSystem.IsWindows() || context.ToolName == "PowerShell")) return null;
        var errors = await ParseAsync(shell.Command, cancellationToken);
        return errors.Length == 0 ? null : PluginToolCallResult.Block("the command has syntax errors:\n" + errors);
    }

    private static async Task<string> ParseAsync(string command, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("pwsh") { RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", ParseScript }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        // Disposing the process leaves the output it read open: it is closed here, with each command checked.
        using var output = process.StandardOutput;
        try
        {
            await process.StandardInput.WriteAsync(command);
            process.StandardInput.Close();
            var errors = await output.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return errors.Trim();
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
```

### Continue after a run

`OnAgentRunEndedAsync` is called when a run of a session ended normally: the agent answered and calls no more tools. It is not called for a run that failed or that the user stopped. Return `PluginAgentRunEndedResult.Continue(prompt)` to give the session a new prompt, which it shows as a prompt of a plugin: a check that the tests ran, for example. `context.LastAssistantMessage` is the last answer of the run. A session is continued at most 3 times in a row (`context.Continuations`, `context.MaxContinuations`); a prompt of anybody else starts the count again.

### Compaction hooks

`GetCompactionContributions()` returns a `PluginCompactionContribution` whose hooks run when the user compacts a session (the **Compact** button or command):

- `BeforeCompaction` runs first. `PluginBeforeCompactionResult.CancelWithReason("…")` stops the compaction. In CodeAlta Desktop the reason is in the timeline of the session and the prompt bar says that a plugin cancelled it; CodeAlta TUI shows it in its status line.
- `Instructions` returns text for the summary of the compaction, such as "Keep the list of open tasks". The summary request follows it, in CodeAlta Desktop and CodeAlta TUI; with Claude Code or an ACP agent, the text goes after its `/compact` command. It does not change the instructions of the session.
- `AfterCompaction` runs once the compaction ended: `context.Succeeded`, and `context.Summary`, the summary CodeAlta wrote (null when the agent compacted its own context) or the message of a failure.

The compactions a session makes by itself when its context is full, during a run, do not call these hooks.

## Prompts and resources

- `GetSystemPromptContributions()` adds text to the system or developer prompt: `Prompt.Developer("…")`. Keep it short: it uses context on every turn.
- `GetPromptProcessors()` and `OnPromptSubmittingAsync` see each prompt the user sends, as typed, before it is sent. `PluginPromptResult.Replace(text, attachments)` sends another text (return some of the attachments to drop or reorder them; in CodeAlta Desktop each has an `id` in `Metadata`). `Handled(message)` and `Cancel(message)` send nothing: in CodeAlta Desktop the status line under the prompt says that a plugin handled or cancelled it, with the message. `TemporaryPromptContributions` add text to the instructions of that run only, for a prompt that is sent: a prompt that steers a turn that runs goes through the hooks too, but the instructions of that turn do not change. The prompts CodeAlta sends itself (reminders, job results, a continuation of `OnAgentRunEndedAsync`) do not go through them.
- `GetInstructionProcessors()` can change the final instructions after CodeAlta composed them. CodeAlta records which plugin changed them.
- `GetResources()` ships skills with the plugin. Paths are relative to the plugin folder; the resources of a project plugin apply to that project only.

```csharp
public override IEnumerable<PluginResourceContribution> GetResources()
{
    yield return Resources.SkillRoot("skills");
}
```

## Settings

A plugin declares its settings with `GetSettings()`. CodeAlta Desktop shows them on the plugin's page in **Settings > Extensions** (above its settings canvas when it has one), finds them in the search of Settings and with `Ctrl+P`, and gives them to agents through `alta settings` and `alta search --kind setting`.

```csharp
public override IEnumerable<PluginSettingContribution> GetSettings()
{
    yield return Setting.Integer("poll_minutes", "Check every", "How often new builds are looked for, in minutes.", defaultValue: 5, minimum: 1, maximum: 120)
        with { Group = "Builds", Keywords = ["refresh", "interval"] };
    yield return Setting.Choice("notify", "Tell me when a build", "Which builds raise a toast.", ["failed", "always", "never"], defaultValue: "failed")
        with { Agents = PluginSettingAccess.ReadWrite };
}

// Read a value when it is used; Changed says that Settings or an agent changed one.
var minutes = Services.Settings.GetInt64("poll_minutes") ?? 5;
Services.Settings.Changed += (_, change) => Logger.Info($"{change.Key} changed");
```

- The kinds are `Boolean`, `Choice`, `Integer`, `Number`, `Text`, `Path` and `List`. A key has lower-case letters, digits and underscores; `enabled`, `required` and `spaces` are taken.
- CodeAlta keeps the values in `config.toml` under `[plugins.<id>]`: the user's file, or the project's `.alta/config.toml` for a setting with `Scope = PluginSettingScope.Project`. Every setting of a plugin of a project is kept in its project. A value never changed is the default.
- In `altacli`, `Services.Settings` reads the selected profile and the [command-line overrides](../command-line.md#configuration). For example, `-c plugins.builds.poll_minutes=10` changes the interval for one run without editing the file.
- Agents only read a setting unless it says `Agents = PluginSettingAccess.ReadWrite`. Leave a setting that protects the user, opens access or deletes data to the user.
- The values can be read from `OnActivatedAsync` on. `Changed` is raised off the window's thread while the plugin runs, never once it stops: return quickly. A hand edit of the file is read at the next `Get…`.
- A plugin declares at most 64 settings; one that is not valid is left out, and **Settings > Plugins** says why.

## Lifecycle and data

Override `InitializeAsync`, `OnActivatedAsync`, `OnDeactivatingAsync` and `DisposeAsync` only when the plugin owns something to set up or release.

- Start background work with `Tasks.Run(...)`, never an untracked `Task.Run`, so CodeAlta can cancel it on reload or unload. Set `PluginTaskOptions.SessionRetentionIndependent = true` only for work that never starts, resumes, queues or changes sessions; leave it false when unsure.
- `Services.State` keeps the plugin's data as JSON across runs and reloads. `PluginStateScope.User` stores under `~/.alta/plugin-data/`, and `PluginStateScope.Project` under `<project>/.alta/plugin-data/`. Use `PluginStateScope.Instance` for state that belongs only to the running instance, such as a port's tunnel identity. It uses `~/.alta/dev/plugin-data/` in the developer instance and the same folder as user state when the roots are the same:

  ```csharp
  var notes = await Services.State.ReadJsonAsync<List<string>>(PluginStateScope.User, "notes", cancellationToken) ?? [];
  await Services.State.WriteJsonAsync(PluginStateScope.User, "notes", notes, cancellationToken);
  ```

- `Services.Database` gives the plugin its own tables in CodeAlta's SQLite database, for data that is queried or grows. Every table name starts with `Services.Database.TablePrefix`, and `MigrateAsync` runs each version's changes once. `ReadAsync` never waits; `WriteAsync` writes in one transaction, in turn with other writers, so keep writes short. The data stays when the plugin is turned off.

  ```csharp
  var database = Services.Database;
  await database.MigrateAsync(1, async (connection, from, to, token) =>
  {
      await using var command = connection.CreateCommand();
      command.CommandText = $"CREATE TABLE {database.TablePrefix}notes (id INTEGER PRIMARY KEY, text TEXT)";
      await command.ExecuteNonQueryAsync(token);
  }, cancellationToken);
  ```

- In CodeAlta Desktop, `Services.Providers.List()` gives the enabled providers and `ReadUsageAsync` the [subscription usage](../model-providers/readme.md#subscription-usage) of one, as Settings shows it. `Favorite` is null until the window is open. A reading can start the command-line program of the provider: ask from a command or a background task, and keep the result for rendering.

  ```csharp
  foreach (var provider in Services.Providers.List().Where(p => p.Favorite == true))
  {
      var usage = await Services.Providers.ReadUsageAsync(provider.ProviderKey, cancellationToken: cancellationToken);
      if (usage.Supported && usage.Status == "ok")
          Logger.Info($"{provider.DisplayName} has {usage.Limits.Count} limits on {usage.Plan}");
  }
  ```

- `Services.Spaces.GetAssignedSpaces()` gives the [spaces](../spaces.md#what-a-space-has) the plugin is assigned to; an empty list means every space. CodeAlta already keeps the plugin out of other spaces: use it for what the plugin serves itself. Do not read `config.toml` yourself: declare [settings](#settings).
- `Logger` writes to the CodeAlta log.
- Keep no static references to host objects, and no secrets in plugin source.

## When it does not start

{.table}
| | Desktop | TUI |
|---|---|---|
| While it builds | The start-up screen names the plugin | The console shows the build before the interface |
| Build or load failure | A notice at start, and the errors under the plugin in **Settings > Plugins** | The error in the console and in `/plugins` |
| Not supported in this app | Marked in **Settings > Plugins** | Listed in `/plugins` |
| Full log | **Settings > Application Logs** | `~/.alta/logs/codealta.log` |

In a session, `alta plugin status <id>` returns the same errors with file, line and column. To disable a plugin or start without plugins, see [Disable or bypass plugins](readme.md#disable-or-bypass-plugins).

## Samples

The `codealta-plugin-runtime` skill ships complete plugins that CodeAlta's tests build and load:

{.table}
| Sample | Shows |
|---|---|
| `todo` | A complete plugin: commands, an HTML dialog with actions, a status item, a picker, tools, an `alta` command, prompt text, saved data |
| `hello-command` | A command |
| `desktop-and-terminal` | One plugin for both apps: portable dialogs, an HTML dialog, a status item, content above the prompt, a prompt picker |
| `saved-data` | Data kept between runs with `Services.State` |
| `settings` | Settings declared with `GetSettings()`, read with `Services.Settings` |
| `canvas-checklist` | A canvas for the application, a project and a session, ticked from the page, a command or an agent; buttons in the title bar and the project menu |
| `canvas-board` | A canvas drawn by a React script with Blueprint, a chart and `alta.host`, whose board lives in the plugin and is read with `alta.rpc` |
| `artifact-type` | A custom artifact type (`acme.checklist`) with operations, undo, `IArtifactDocumentSource` (automatic Word/PowerPoint/PDF export), a CSV exporter, a Blueprint Inspector script, and a `useArtifactAction` live view action |
| `canvas-flow` | A canvas that draws a pipeline with React Flow: custom nodes, links, a minimap, the graph kept in the plugin |
| `canvas-plot` | A canvas of charts drawn with Observable Plot in the colors of the window, its data read from the plugin, and one chart from a Vega-Lite spec |
| `landing-card` | A welcome page card, two commands and a canvas |
| `report-dialog` | A dialog with Markdown, a diagram and highlighted code |
| `agent-tool` | A tool the model calls |
| `alta-command` | A command of the `alta` tool |
| `automation-trigger` | A trigger of automations, with a script that runs without a model and calls a command of the plugin |
| `timeline-card` | A timeline card computed from session events |
| `ui-status`, `ui-all-regions` | Status items and content in every region |
| `prompt-guidance` | Text added to the prompt |
| `instruction-path-normalizer` | A change to the final instructions |
| `background-task` | Tracked background work |
| `package-reference` | A NuGet package |
| `skill-root` | A skill shipped by a plugin |
| `multi-file` | A plugin split across multiple C# files with `#:include` and `#:exclude` |
| `multi-plugin-assembly` | Several plugins in one file |
