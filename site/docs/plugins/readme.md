---
title: Plugins
---

# Plugins

Plugins extend CodeAlta with commands, dialogs, status items, timeline cards, agent tools, `alta` commands and prompt text. Use the built-in plugins, install one from Git or write your own in C#.

A plugin can also hook the tool calls of sessions: check each shell command before it runs, block a call and tell the model why, or change a result. See [Tool hooks](developers.md#tool-hooks).

> [!WARNING]
> Install only plugins you trust. Plugins build and run with your permissions, outside the sandbox. Sandboxed sessions cannot call plugins installed from Git.

> [!IMPORTANT]
> The plugin API can change between CodeAlta releases.

## When to use a plugin

{.table}
| Need | Prefer |
|---|---|
| A repeatable session workflow or mode | [Agent prompts](../prompts.md) |
| Agents coordinating sessions, questions, notes and reminders | [Delegation](../sessions/delegation.md) |
| External tools from a standard protocol | [MCP servers](mcp.md) |
| Reusable context that runs no code | [Skills](../workspace/settings.md#skills-management) |
| Host UI, runtime, prompt, timeline or `alta` command extensions, hooks on tool calls | Source plugins |

A prompt, an MCP server or a skill is easier to inspect and review. Use a plugin when you need .NET code inside CodeAlta.

## Built-in plugins

{.table}
| Plugin | What it adds |
|---|---|
| [ACP agents](../model-providers/acp-agents.md) | The coding agents of the Agent Client Protocol registry (GitHub Copilot, Gemini CLI, Cursor…) as model providers, from **Add provider** in **Settings > Providers**. |
| [Git](git.md) | Issues and pull requests of GitHub, GitLab, Azure DevOps and Bitbucket, the `#` lookup in a prompt, and the `gh`, `glab` and `az` agent tools. |
| [Jira](jira.md) | The issues of a Jira project, for projects that name one. |
| [MCP](mcp.md) | Model Context Protocol servers, their tools for agents, `alta mcp` and the MCP Servers page. |
| [Mobile](mobile.md) | In CodeAlta Desktop: your sessions on a phone, through Tailscale or Dev Tunnels. Off until you turn it on. |
| [Pseudonymizer](pseudonymizer.md) | In CodeAlta Desktop: pseudonyms in place of the personal data that the sessions of a pseudonymized project send to their provider, found on your computer. Off until you turn it on. |
| [Statistics](statistics.md) | A statistics card for each turn, `alta statistics`, and in CodeAlta Desktop the Statistics page. |
| [UI tools](../ui-tools.md) | In CodeAlta Desktop: tools an agent uses to see and drive the window. |
| [Browser](../browser.md) | In CodeAlta Desktop and `altacli`: tools an agent uses to drive Chrome, Edge, Firefox or Safari. |

## Manage plugins

Open plugin management with `Ctrl+G Ctrl+N`, `/plugins` or `/plugin`.

{{ alta_shot "alta-desktop-plugins.webp" "alta-plugins.png" "Plugin management with the plugins of CodeAlta" "Plugin management lists the plugins of the global and project scopes and lets you enable or disable them." }}

In CodeAlta Desktop, **Settings > Plugins** shows a card for each plugin, with its picture, its icon, who made it and what it does:

- **Search plugins** finds a plugin by name, description, author, tags, canvas title or Git repository, folder or revision.
- Combine **Built-in**, **User** or **Project** with **On** or **Off**. **External** shows plugins from Git, including those waiting for approval.
- **Pictures** turns the pictures of the cards off, for a more compact page. The choice is kept.
- Use the switch to turn a plugin on or off. Turning it off keeps the installation and your approval.
- A card lists the canvases of its plugin, and **Buttons** shows the buttons it puts in the window, each with its switch.
- **New plugin** creates a local plugin. Its card has **Build and reload**, **Edit in the code editor** and **Remove** (see [Plugin development](developers.md#build-and-reload)).
- A failed build shows its compiler errors; a plugin made for the TUI only is marked as not supported.
- Turning off or reloading a plugin whose agents are working (an ACP agent, for instance) asks first: the turns of those sessions stop, and they can go on later.
- With more than the Default space, a user plugin has a chip with its [spaces](../spaces.md#what-a-space-has). It adds nothing (tools, buttons, canvases, prompt text) to sessions of other spaces; its background work keeps running. A project plugin follows its project.
- A configuration file that does not parse, an unreadable plugin folder, or a folder whose name is not a plugin id is named in red above the cards.

The CodeAlta TUI dialog shows each plugin's scope and state, its diagnostics (discovery, build, load, contributions, unload), what it contributes, unknown config entries, and actions to open its source and README. For a summary without the interface:

```sh
altatui --plugins-status
```

On a remote machine running **CodeAlta Node** (`altanode`), manage built-in and local source plugins (`~/.alta/plugins`) from the **Plugins** section of the machine's page in CodeAlta Desktop ([Manage a machine from CodeAlta Desktop](../fleet/machines.md#manage-a-machine-from-codealta-desktop)) or on the machine itself with `altanode plugins` (`list`, `enable`, `disable`, `build`, `reload`, `refresh`). Only plugins declaring `PluginFrontends.Node` or `PluginFrontends.Cli` run on a node; UI-only plugins appear as **Unsupported**, and Git plugins cannot be approved headlessly because they require interactive OS verification.

## Install from Git

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-plugins-git.webp" alt="Settings > Plugins showing the Install from Git panel and external project plugins awaiting approval" loading="lazy">
  <figcaption class="small text-secondary mt-2">Install plugins from a Git repository in Settings > Plugins, filter external or pending entries, and review exact revisions before building.</figcaption>
</figure>

1. In CodeAlta Desktop, open **Settings > Plugins**. Choose **Global** for your own plugins or **Project** to share a plugin with the team. Click **Install from Git** and check which `config.toml` will change.
2. Enter the HTTPS or SSH repository address. Leave **Branch** blank for the default branch, or specify a branch, tag or full commit SHA. Click **Inspect** and verify your identity with your operating system to allow contact with the repository.
3. Select the folders you want from the list, including **Repository root** if offered. You can change the suggested plugin ids. For a team, keep **Pin commit** checked (the project default) so everyone gets the same revision.
4. Click **Review changes**. Check the destination, commit and proposed settings. Use **View files** to read the code. Click **Install** and verify your identity again to allow the build.

For a **private repository**, set up access in Git on the computer running CodeAlta. Use a Git credential helper for HTTPS or an SSH key and a known host key for SSH. Git runs without prompting. Never put a token or password in the address.

## Open a team project

To share a plugin, commit the `[plugin_sources]` entry in `.alta/config.toml`. When a teammate opens the project, a new source or changed pin shows **Approval required**. CodeAlta waits for permission before contacting that repository or building the plugin.

In **Settings > Plugins**, filter by **Needs approval**. Choose **Not now** to skip a plugin. To install it, choose **Review & install**, confirm access to the repository and inspect the files. Your operating system asks you to verify your identity before the build. Approval stays on this computer. It does not change the team's file or turn on a disabled plugin.

## Check for updates

Click **Check updates** on a card, or select several plugins and check them together. **Select visible** respects the filters. A check contacts approved repositories without installing anything. A pinned plugin still gets update suggestions if you chose a branch or tag. A commit alone gets none.

Filter by **Updates**. Choose **Upgrade** on one card, or select up to 16 plugins from the same scope and click **Upgrade selected**. Review the old and new revisions and the changed files before confirming. For a shared project, commit the updated pins so teammates can review them too.

An agent can use `alta plugin list` and `alta plugin status <id>` without contacting Git. In an interactive Desktop session without sandbox or command restrictions, `alta plugin check-updates` checks approved sources. The agent can ask to inspect a repository (`alta plugin inspect`) or request a change (`alta plugin add`, `alta plugin upgrade`, `alta plugin remove`). Only you can approve it in Desktop.

## Remove a Git plugin

- **Forget approval** stops the plugin and withdraws your approval on this computer. The source stays in `config.toml`.
- **Remove source** also deletes the entry from that file. For an **Inherited** plugin, open the project that declared it to make changes.

Both keep the plugin's settings and data.

## Plugins in both apps

CodeAlta Desktop and CodeAlta TUI share installed plugins and local approvals. Agent tools, instructions, `alta` commands, commands, shortcuts, status items, dialogs, prompt pickers and timeline cards work in both. Each app draws plugin UI its own way, and a plugin can target one app only.

CodeAlta builds enabled local and approved Git plugins as needed at startup. The desktop start-up screen names the plugin being built; the TUI shows the build in the console. A failed build shows a notice and the error in **Settings > Plugins** on the desktop, and in the console and `/plugins` in the TUI. CodeAlta Desktop also rebuilds a plugin while it runs.

## Source plugins

CodeAlta finds local source plugins in:

- `~/.alta/plugins/<package-id>/plugin.cs`, for all projects;
- `<project>/.alta/plugins/<package-id>/plugin.cs`, for one project, loaded when CodeAlta starts in it.

An agent can write a plugin for you. See [Plugin development](developers.md) for the workflow and the API, and [Plugin UI](ui.md) for what a plugin shows in the window.

## Disable or bypass plugins

Source plugins are on by default, but an external plugin still needs approval. To disable a plugin in `config.toml`, use its id (lowercase for built-in plugins):

```toml
[plugins.HelloWorld]
enabled = false

[plugins.git]
enabled = false
```

If a plugin breaks startup, start without plugins:

- Set the environment variable `CODEALTA_DISABLE_PLUGINS=1`. It works for both apps.
- Start the TUI with `altatui --no-plugins` or `altatui --plugin-safe-mode`.

These bypasses are read before any plugin's command-line options.

## Troubleshooting

- **System verification unavailable.** On Windows, Windows Hello verifies you, or the Windows Security prompt where Windows Hello is unavailable, such as over Remote Desktop: enter the password of the account that runs CodeAlta. A blank password or another account does not count. On macOS, Touch ID or your account password verifies you. Where the system cannot verify you, the Plugins page and **Install from Git** say why.
- **Modified** or the selection changed: refresh the list and review the source again. Edit the original repository, not the installed copy.
- **Not started**: for a project plugin, start CodeAlta in that project. **Running previous version** after a failed upgrade: check the build errors on the card.
- No **Upgrade** button? Check again if the result is over a day old. CodeAlta does not offer an upgrade if a tag moved or it cannot verify that the new commit follows the installed one.
