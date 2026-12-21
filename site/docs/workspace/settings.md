---
title: Settings
---

# Settings

Settings holds your preferences and the pages that manage providers, models, prompts, skills, plugins, MCP servers and permissions.

## Settings window

Open it with `Ctrl+,`, the gear of the title bar, `Ctrl+G Ctrl+W` or `/settings`. CodeAlta Desktop has one window with a page per area: **Appearance**, **General**, **Windows**, **Speech**, **Sessions**, **Permissions**, **Code Mode**, **Providers**, **Models**, **Agent prompts**, **Skills**, **Other tools**, **Plugins**, **MCP Servers**, **Configuration file**, **Application Logs** and **About**, plus a page for each [space](../spaces.md). It opens on Appearance, and closes with `Esc`, its close button or a click outside it. Its **Fleet** tab, beside **General** at the top of the pages, holds those of [Fleet](../fleet/readme.md#open-fleet): its Overview, your machines, the server and what your organization shares.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-settings.webp" alt="CodeAlta Desktop Settings window showing the Appearance page" loading="lazy">
  <figcaption class="small text-secondary mt-2">Settings groups visual preferences in Appearance, language and startup behavior in General, and confirmations in Permissions.</figcaption>
</figure>

What you create in Settings (a prompt, a skill, a plugin, an MCP server, a color scheme, a kind of pull request) has a red **Remove** button there, which asks first.

### Search settings

Settings opens with the focus in **Search settings**, at the top of its pages. Type what you look for, in your language or in English: the settings of every page that match show at once, grouped by page and by the part of the page they are on, and you change them right there. Pages without a match are dimmed, and the others show how many they have.

<figure class="alta-figure my-4" style="max-width: 48rem;">
  <img src="{{site.basepath}}/img/alta-desktop-settings-search.webp" alt="Settings over a SharpYaml session with tab typed in Search settings: results from Appearance, Windows and Sessions with their controls, the other pages dimmed and the matching ones counted" loading="lazy">
  <figcaption class="small text-secondary mt-2">A search in Settings: the settings that match, from every page, changed where they are found.</figcaption>
</figure>

- **Open page** shows the whole page of a group. A list (providers, MCP servers, prompts) or a setting changed on its page has **Open**.
- `Enter` opens the first result on its page, `↓` moves into the results, and `Esc` clears the search; a second `Esc` closes Settings.
- A setting you open from the search, from `Ctrl+P` or from an agent glows for a moment on its page, so you see where it is.

`Ctrl+P` finds settings too: see [Search](../search.md#find-a-conversation).

### Ask an agent

Agents know the settings of CodeAlta: ask one where a setting is, what it does, or to change it. An agent shows you a setting by opening Settings on it, and changes one only when you ask.

- When an agent changes a setting, a toast names it, with **Show** and **Undo**.
- Agents never change what protects you: the permission modes, the confirmations, the tools turned off, **Review changes before commit**, the sandbox, Code Mode, the CodeAlta MCP server, Remote Control, storage cleanup and search by meaning. They show you those, and you change them.
- A list of items, such as the MCP servers, the prompts or the windows, is changed with its own commands, as before.

<figure class="alta-figure my-4" style="max-width: 48rem;">
  <img src="{{site.basepath}}/img/alta-desktop-settings-agent-change.webp" alt="A toast saying the agent of a session changed Suggest the next prompt to Off, with Show and Undo, over Settings open on Sessions where Suggest the next prompt glows" loading="lazy">
  <figcaption class="small text-secondary mt-2">A setting an agent changed: the toast with <strong>Show</strong> and <strong>Undo</strong>, and Settings open on the setting, which glows.</figcaption>
</figure>

The zoom of the window is in the title bar, before the theme switch: click it, or use `Ctrl+-`, `Ctrl+=` and `Ctrl+0`. It is kept for the next start.

### Files of the settings

Most settings are files. Each page shows its paths, with **Edit in the code editor** (opens it in the [code editor](code.md#code-editor)), **Copy path** and **Reveal in File Explorer** (**Reveal in Finder** on macOS) beside each.

| Page | Files and folders |
| --- | --- |
| **Configuration file** | `~/.alta/config.toml`, and `.alta/config.toml` of the selected project |
| **Providers**, **Sessions**, **Code Mode**, **Worktrees**, **Work items** | `~/.alta/config.toml` |
| **MCP Servers** | `~/.alta/mcp.json`, `.alta/mcp.json` of the project, and the files of other tools CodeAlta reads |
| **Agent prompts** | `~/.alta/prompts`, `.alta/prompts` of the project, and the selected prompt |
| **Skills** | Folded **Skill folders** panel (standard folders and added folders) and the selected skill |
| **Plugins** | `~/.alta/plugins`, `.alta/plugins` of the project, and each source plugin |
| **Appearance** | The folder of your color schemes and your session scenes (`~/.alta/scenes`) |

Opening `~/.alta/skills` or `~/.alta/plugins` lets you work on all of them at once. A file that does not exist yet says **Not created yet** beside its path, and has no button to open it: nothing of it applies until you create it. `config.toml` and `mcp.json` of `~/.alta` open alone in their tab.

## Appearance

- **Theme and colors**: **Dark**, **Light** or **Auto** (follows the system), **Darker dark theme**, and one of 13 color schemes (each with dark, darker and light variants) or [your own](#your-own-color-scheme).
- **Scene**: a visual backdrop behind session tabs (new-session drafts and conversations), with optional animation and translucent timeline and prompt surfaces. See [Session scenes](#session-scenes).
- **Fonts**: the code font, the prompt font, and the size of the text of the code and of the rest of the window. See [Fonts](#fonts).
- **Explorer**: project sorting, the number of recent sessions and sub-agents, and whether the project rail is collapsed.
- **Conversation and changes**: the [conversation width](prompt.md#conversation-width), [Focused timeline](prompt.md#focused-timeline), **Images under folded lines**, [Entry appearance](prompt.md#entry-appearance), and whether [changes](code.md#all-files-in-one-view) show one file at a time or all at once.

<div class="row g-3 my-4">
  <div class="col-md-6">
    <figure class="alta-figure mb-0">
      <img src="{{site.basepath}}/img/alta-desktop-theme-dark.webp" alt="CodeAlta Desktop in the dark theme" loading="lazy">
      <figcaption class="small text-secondary mt-2">Dark</figcaption>
    </figure>
  </div>
  <div class="col-md-6">
    <figure class="alta-figure mb-0">
      <img src="{{site.basepath}}/img/alta-desktop-theme-light.webp" alt="CodeAlta Desktop in the light theme" loading="lazy">
      <figcaption class="small text-secondary mt-2">Light</figcaption>
    </figure>
  </div>
</div>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-themes.webp" alt="CodeAlta Desktop in six color schemes, dark and light" loading="lazy">
  <figcaption class="small text-secondary mt-2">Blueprint, Cherry, Kiwi, Plum and Orange in dark mode, and Blueberry in light mode.</figcaption>
</figure>

### Fonts

CodeAlta Desktop brings its own code font, **CaskaydiaCove Nerd Font** (Cascadia Code with the Nerd Fonts icons), used by code blocks, the editor, diffs, tool output, terminals and the prompt.

- **Code font** takes installed font names separated by commas, such as `JetBrains Mono, Sarasa Mono SC`; a missing character comes from the next font. On Windows, **Installed fonts** lists the system fonts. **Reset** goes back to the built-in font.
- **Prompt font** writes the prompt in the code font (the default) or the **Interface font**.
- **Code text size** sets the size of the text of the editor, of the diffs of **Changes** and of reviews, and of the prompt: 13 px by default.
- **Interface text size** sets the size of the rest of the text, the conversation, lists, menus and dialogs, from 80% to 130% of the default. The zoom of the window, beside the theme switch of the title bar, enlarges the text and everything around it.

Chinese or Japanese text uses the sans-serif font of the system. If a prompt that mixes it with code looks too wide, choose the **Interface font** for the prompt, or name a monospace font made for your language first.

### Your own color scheme

**Customize**, beside the color scheme, makes a scheme of your own from the selected one. Name it, pick the theme to edit (**Light**, **Dark** or **Darker**), and change any of:

| Color | What it changes |
| --- | --- |
| **Background** | The window background; panels follow its tint |
| **Text** | The text |
| **Muted text** | Secondary text, icons and borders |
| **Accent** | Buttons, links and selections |
| **Success**, **Warning**, **Danger** | What succeeded, needs attention or failed |

Click a color for the system color picker, or type `#rrggbb`; nothing is kept until **Save**. Colors you leave alone follow the base scheme. **Edit** opens a scheme of yours again to change, duplicate or remove it.

Your schemes are files in `~/.alta/color-schemes/`, which you can copy, share or write by hand:

```json
{
  "name": "Deep Sea",
  "base": "plum",
  "dark": {
    "background": "#0b1d2a",
    "accent": "#33ccff"
  }
}
```

`base` is `blueprint`, `cherry`, `tomato`, `orange`, `pineapple`, `apple`, `kiwi`, `kale`, `blueberry`, `plum`, `elderberry`, `blackberry` or `raspberry`. `light`, `dark` and `darker` hold `background`, `text`, `muted`, `accent`, `success`, `warning` and `danger`. A file that cannot be used is listed on the Appearance page with the reason.

### Session scenes

CodeAlta Desktop can render a **scene** behind new-session drafts and conversation tabs: a static image (SVG, WebP, PNG, JPEG or AVIF), an optional animation shader over it (such as aurora, rain, falling petals, snow, glowing masks or signal pulses), or a pure theme-adaptive shader. Scenes are **None** by default and add no rendering or GPU cost when turned off.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scene-session.webp" alt="CodeAlta Desktop showing a Markdig session with the Crystal Grotto scene behind translucent conversation cards and prompt bar" loading="lazy">
  <figcaption class="small text-secondary mt-2">A session with the <strong>Crystal Grotto</strong> built-in scene: translucent conversation cards, frosted activity rows and prompt bar keep text readable over animated artwork.</figcaption>
</figure>

Open **Settings > Appearance > Scene** and click **Choose scene…** (or run `/scene` from the command palette) to browse the 24 built-in scenes — spanning scenic landscapes, all four seasons, atmospheric illustrated artwork, technical grids and pure procedural shaders — alongside any scenes you add globally, per space, per project or from skills.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scene-picker.webp" alt="The Choose a scene window in CodeAlta Desktop showing the gallery of built-in scenes on the left and a live preview stage with opacity and animation controls on the right" loading="lazy">
  <figcaption class="small text-secondary mt-2">The scene picker: browse by category or source, try a scene live on the draft or conversation stage, or turn on <strong>Preview in window</strong> before clicking <strong>Apply</strong>.</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-scenes-gallery.webp" alt="Six built-in session scenes in CodeAlta Desktop: Sky Lanterns, Cyber Rain, Sunlit Atelier, Circuit Trace, Synth Grid and Autumn Foliage" loading="lazy">
  <figcaption class="small text-secondary mt-2">Six built-in scenes with matched dark and light palettes: Sky Lanterns, Cyber Rain and Sunlit Atelier (top), and Circuit Trace, Synth Grid and Autumn Foliage (bottom).</figcaption>
</figure>

- **Match scene theme**: on by default. When you choose a scene, CodeAlta adopts its recommended theme and color scheme without overwriting your own saved palette; turn it off (or pick a theme manually) to keep yours.
- **Scene animations**: choose **Auto** (follows your OS reduced-motion setting), **Play** or **Paused**. You can also toggle animation from the command palette, disable every scene at once without erasing scoped settings, or start CodeAlta Desktop with `alta --no-scenes`.
- **Surface opacity**: each scene suggests readable timeline and prompt opacities. Turn on **Custom surface opacity** (or adjust the sliders in the picker) to tune the timeline and prompt composer independently; high-contrast mode always restores opaque surfaces.
- **Per-space and per-project overrides**: set a scene, theme, color scheme or opacity for a [space](../spaces.md) on its **Appearance** tab, or for a project from its Explorer menu (**Appearance…**). Repository defaults declared under `[appearance]` in `.alta/config.toml` and custom GLSL shaders from non-built-in sources always ask for explicit approval before activating.
- **Create and share with CodeAlta**: click **Create with CodeAlta…** in the picker (or use the built-in `codealta-scenes` skill and `alta scene` commands) to author a new scene, validate its assets, capture its `preview.webp` thumbnail, preview it in your session and export it as a shareable skill with `alta scene export`.

## General and Sessions

**General** has:

- **Language**: **Auto**, English, Spanish, French, German, Japanese or Simplified Chinese. Where the desktop uses a regional format that matches this language, dates, times and numbers use that region's conventions. For example, English (Europe) uses a 24-hour clock.
- **Welcome page**: whether to open [Welcome](readme.md#welcome-page) at startup when there are no tabs to restore, and whether to animate it.
- **Startup and closing**: turn [Remote Control](prompt.md#remote-control) back on at startup, what closing the main window does (see [Close or keep running](readme.md#close-or-keep-running)), **Keep computer awake when CodeAlta is running**, and **Open `codealta://` links** (registers or unregisters the OS URL handler; prompts from external links are never sent automatically, and an organization policy can disable them).
- **Notifications**: what tells you that a session is done or waits for you while CodeAlta is in the background (see [Done or waiting](readme.md#done-or-waiting)).
- **External editor**: see [External editor](code.md#external-editor).

**Sessions** has **Session titles** (see [Session titles](../sessions/readme.md#session-titles)), **Suggest the next prompt** (see [Prompt suggestions](../sessions/readme.md#prompt-suggestions)), with a Claude Code provider **Claude Code conversations from VS Code and the terminal** (see [Conversations from VS Code](../sessions/claude-code.md#conversations-from-vs-code)), **Review changes before commit** (see [Review before commit](../reviews.md#review-before-commit)), **Add CodeAlta as co-author** and the **Co-author line** (see [CodeAlta as co-author](../sessions/readme.md#codealta-as-co-author)), **Say that CodeAlta wrote it** and its **Instruction to agents** (see [What agents write elsewhere](../sessions/readme.md#what-agents-write-elsewhere)), [Single tab for sessions](readme.md#single-tab-for-sessions) and [Keep hidden session tabs mounted](readme.md#keep-hidden-session-tabs-mounted).

**Windows** is described in [Windows](readme.md#windows), and **Speech** in [Speech](../speech.md).

## Tool permissions

Agents ask before running commands or changing files, depending on the [permission mode](prompt.md#permission-modes) of the session. **Settings > Permissions** has:

- **Default mode**, for sessions without one: **Bypass permissions** (the default) or **Ask first**.
- **Sessions created by agents**: **Bypass permissions** (the default, so a sub-agent never stops its parent's work with a question), or **Same as the session that creates them**.
- **Tools**: the [tools turned off](#tools-turned-off) for every session.
- **Confirmations**: ask before deleting a session, archiving a project or stopping a plugin whose agents are at work. Turn one on again here after **Do not ask again**.

In CodeAlta TUI, **Auto approve commands**, in the Workspace Settings, is on by default; turn it off to answer each request with **Allow Once**, **Allow for Session** or **Deny**.

A mode decides what you are asked; an agent that is not sandboxed runs with your user privileges. **Settings > Sandbox** limits what it can read, write and reach whatever you approve: see [sandbox](../sessions/sandbox.md).

Code Mode, on by default, lets agents write scripts that call their tools; each call of a script asks as a call of the agent does. **Settings > Code Mode** sets it off, on or only for every session, and the **Code Mode** of a provider in **Settings > Providers** for that provider or one of its models. See [Code Mode](../sessions/code-mode.md).

### Answer a request

A request appears on top of the prompt of its session, with the command and its folder, or the folder a change writes under. When an agent asks several at once, such as for calls it makes together, they all wait: the oldest shows first, and each answer brings the next.

- `Enter` allows once; `2` or `Esc` denies. Or write what the agent should do instead and press `Enter`, or **Deny**: the agent reads your text with the denial. A denial does not stop the agent: use Stop.
- A command longer than 4,096 characters is shown cut, with a red warning: deny it unless you know what it does.
- A session that waits is marked in the Explorer and on its tab, and a message with **Show** goes to it. A sub-session's request also shows on the sessions above it, where **Allow once** and **Deny** answer it.

A session in a mode that asks cannot start a [background job](../sessions/delegation.md#background-jobs), type in a terminal, give an automation a command, create or build a plugin, or use the [UI tools](../ui-tools.md).

## Tools turned off

A session can do without some built-in tools, such as `shell_command` when you give the agent specific tools through MCP servers or plugins instead. The tools turned off in three places add up:

{.table}
| Where | For | File |
|---|---|---|
| Settings > Permissions, **Tools** | every session | `[tools] disabled = ["shell_command"]` in `~/.alta/config.toml` |
| The page of a space, **Tools** | the sessions of that space | `tools: { disabled: [...] }` in the file of the space |
| The editor of an agent prompt, **Tools turned off** | the sessions of that agent | `disabled_tools: [...]` in the front matter of the prompt |

Click **Turn off a tool** to choose a built-in tool, or type the name of another. A change applies from the next turn.

For tools that Claude Code runs itself, including claude.ai connectors, use the tool's Claude Code name (such as `mcp__claude_ai_Slack__slack_send_message`). Turning off a tool takes precedence over an automation's allowed tools.

Without `shell_command`, a session runs no program of its choice:

- no jobs, terminals, plugin builds, new MCP servers or automations that run commands, no UI tools, and plugin tools that run programs (`gh`, `glab`, `az`) refuse;
- its worktree is checked out without git hooks, and its file tools write only in its project, worktree and scratchpad, never in `.git`, `.claude`, `.codex`, `.vscode`, `.mcp.json` or `.alta` (except `plans` and `tasks`);
- a Claude Code session runs the CLI in its restricted mode, without shell, subagents, skills, settings files or other MCP servers.

A session never hands a tool it does without to another session, and does not change agent prompts, spaces, projects or automations: you do that from the window. The MCP servers you turned on stay available.

## Storage

**Settings > Advanced > Storage** has two cards.

**Automatic cleanup**:

- **Remove old scratchpad files on startup**, on by default: the files of the scratchpad not changed for a week. A session that runs again after a restart still finds its recent files. Once **File sizes** has measured, a line under it says how much the next start removes.
- **Delete inactive sessions**, **After 3 months** by default: a number and a unit (days, weeks, months, years), or **Never**. A session with a [bookmark](../bookmarks.md) is kept.
- **Archive policies**: the [archive policies](../sessions/readme.md#archive-policies) of your configuration, and of the selected project. They archive the sessions of a label or the runs of an automation while CodeAlta runs, and do not wait for the next startup.

Cleanup runs at the **next startup**, never at once: scratchpad cleanup on Windows, macOS and Linux, session cleanup on local Windows storage only. When one does not run, the card says why. A session is inactive since its file was last written (viewing it does not count). Open sessions, drafts and active work are kept, and a session goes only with the sessions it started or that continue it, once all are inactive; its [Statistics](../plugins/statistics.md) are saved first. Other files of the `sessions` folder older than the duration go too. The card shows the progress and result of the last cleanup.

**File sizes** shows what takes room in your profile (sessions, scratchpads, saved Statistics, database, configuration, extensions, caches and logs; reviews, browser data and local models count as other state), for information only. **Refresh** measures again.

The switch in its header goes from **CodeAlta profile** to **Disk usage**: your projects, their worktrees and their sessions too, where you can free space. See [Disk usage](../disk-usage.md).

## Network proxy

**Settings > Advanced > Network** sets how CodeAlta and the programs it starts (agent CLIs such as `claude`, `codex` and `copilot`, git, npm, MCP servers, the shells of sessions, terminals) reach the internet:

- **Use the system settings**, the default: the variables `HTTP_PROXY`, `HTTPS_PROXY` and `NO_PROXY` of the environment CodeAlta started in, else the proxy of the operating system. The page says which proxy that is now.
- **No proxy**: directly; the programs CodeAlta starts get no proxy variable.
- **Manual proxy configuration**: the address of your proxy (`http://proxy.example.com:8080`), and **No proxy for**: hosts, domains (`corp.example.com` also covers its subdomains), addresses and CIDR ranges (`10.0.0.0/8`) reached directly. This computer always is. The programs get `HTTP_PROXY`, `HTTPS_PROXY` and `NO_PROXY`, in both cases.

**Proxy authentication** of a manual proxy is **None**, **My account (integrated)**, the account CodeAlta runs under (Windows integrated authentication, Kerberos), or **User name and password**. The password is kept as the [secret](../secrets/readme.md) `NETWORK_PROXY_PASSWORD`, never in `config.toml`; the programs CodeAlta starts receive it in the address of the proxy.

**Check connection** requests an address, `https://www.codealta.io` or the endpoint of a provider, through the settings as the page shows them, saved or not, and says how it answered and through which proxy.

**Save** applies at once: to every request CodeAlta makes from then on, and to the programs it starts. With the system settings, CodeAlta uses the proxy of the system as it is (on Windows, its PAC script and the fallback from one proxy to the next); when you switch to or from them while CodeAlta runs, the connections it opened before keep the proxy they had until it restarts, and the page says so. Agent CLIs, MCP servers and terminals already running keep their proxy until they restart (restart a session's provider, the server, or CodeAlta). A [sandboxed session](../sessions/sandbox.md) always goes through the proxy of its sandbox, which reaches the internet through a manual proxy. CodeAlta TUI and `altacli` apply the same settings when they start.

```toml
[network.proxy]
mode = "manual"                        # system (default), none or manual
url = "http://proxy.example.com:8080"
no_proxy = ["*.corp.example.com", "10.0.0.0/8"]
authentication = "password"            # none (default), account or password
user = "CORP\\jdoe"
password_secret = "NETWORK_PROXY_PASSWORD"
```

## Providers and models

{{ alta_shot "alta-desktop-model-providers.webp" "alta-model-providers.png" "Model provider configuration with validation controls" "Provider setup, endpoint details, credential options, and tests live in one place." }}

**Settings > Providers** enables providers, takes their credentials, tests them and signs in to Codex or Copilot. Open it with `Ctrl+G Ctrl+R`, `/model_providers`, or **N active providers** in the **⋯** menu of the prompt (**N provider errors** above it). See [Model Providers](../model-providers/readme.md).

{{ alta_shot "alta-desktop-models.webp" "alta-models.png" "Model browser showing provider models and capability metadata" "The model browser lists the models of every provider with their context size and capabilities." }}

**Settings > Models** (`Ctrl+G Ctrl+O` or `/models`) has three tabs:

- **Models** lists the models of every provider with their ids, context size, prices and capabilities (reasoning, tool calls, images), which you filter, sort and group. A model ref names a provider, a model and an effort, such as `codex:gpt-5.5@high`. See [List of the models](../model-providers/readme.md#list-of-the-models).
- **Tiers** sets the models of the Complex, Standard, Quick and custom tiers, the fallback to the next model of a tier when a provider fails, and the resume of a session when the limit resets. See [Model Tiers and Fallback](../model-tiers.md).
- **Adaptive** sets the model and the critics of each of its levels. See [Adaptive](../model-tiers.md#adaptive).

## Agent prompts

Open the prompt manager with `Ctrl+G Ctrl+H` or `/prompt` (**Settings > Agent prompts**). It lists the built-in prompts, such as Default and Plan, and your global and project prompts, shows which are overridden, and edits the selected one: `name`, `description`, `system` and the Markdown body. Built-in prompts are read-only: **Customize a copy**, or a prompt with the same id, overrides one. System prompt files follow the same rules. The `</>` button opens the file of a prompt in the [code editor](code.md#code-editor). See [Agent Prompts](../prompts.md).

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-prompts.webp" alt="CodeAlta Desktop Agent prompts page listing built-in prompts with the selected prompt on the right" loading="lazy">
  <figcaption class="small text-secondary mt-2">The <strong>Agent prompts</strong> page of the desktop Settings. <strong>Customize a copy</strong> creates your own version of a built-in prompt.</figcaption>
</figure>

### Other tools

Open **Settings > Other tools** to choose what CodeAlta reads from your home folder. All switches start on. Turning one off leaves the files where they are and does not affect a project's own files, folders you add separately or what a provider loads itself.

- **Claude Code**: skills, agents and instructions (`CLAUDE.md` and `rules/`).
- **GitHub Copilot**: skills, agents, instructions (`copilot-instructions.md`) and MCP servers (`mcp-config.json`).
- **Shared skills**: `~/.agents/skills`.

For Claude Code and GitHub Copilot, the page shows the folder CodeAlta uses and where the choice came from. Enter an absolute path or a path starting with `~/`. Clear it to go back to automatic discovery. CodeAlta uses the first of:

1. Your **Folder** setting (`other_tools.claude.folder` or `other_tools.copilot.folder`).
2. The environment variable CodeAlta started with (`CLAUDE_CONFIG_DIR` or `COPILOT_HOME`). Restart CodeAlta after changing one.
3. `~/.claude` or `~/.copilot`.

If the chosen folder is missing or invalid, CodeAlta reads nothing from that tool. It does not try the next folder. The order of duplicate skills stays the same: shared, Claude Code, then GitHub Copilot.

Turning off instructions also blocks imports from that tool's folder. Only your global `~/.alta/config.toml` controls these sources. For example, to skip Claude Code instructions and Copilot servers:

```toml
[other_tools.claude]
instructions = false

[other_tools.copilot]
mcp = false
```

`other_tools.claude.instructions` replaces `instructions.include_claude_user_file`. CodeAlta uses the old value only if the new one is absent.

## Skills management

{{ alta_shot "alta-desktop-skills.webp" "alta-skills.png" "Skills management showing discovered skills" "Skills management shows discovered skill packages grouped by origin, with provenance icons, filter counts, and details." }}

Open it with `Ctrl+G Ctrl+K` or `/skills`. CodeAlta finds Agent Skills `SKILL.md` packages in CodeAlta (`.alta/skills`, `~/.alta/skills`), shared `.agents/skills`, Claude Code (`.claude/skills`, `~/.claude/skills`), and GitHub Copilot (`.github/skills`, `~/.copilot/skills`) folders, as well as plugins, built-in skills, and MCP servers. Each row starts with its provenance icon (the Claude Code or GitHub Copilot mark, the MCP server's brand mark, or a folder/plugin/built-in mark) so you can tell at a glance where every skill comes from.

Inspect skills, create one with **New skill**, and enable or disable each for every project (`~/.alta/config.toml`) or the selected one (`.alta/config.toml`). A disabled skill is not offered to models. To use a skill yourself, see [Use a skill](readme.md#use-a-skill).

- **Overview & filters**: clickable origin chips (**All**, **Project**, **User**, **Claude Code**, **GitHub Copilot**, **Plugins**, **Built-in**, **MCP**) and state chips (**Enabled**, **Disabled**, **Manual only**, **Needs attention**) show live counts and filter the list directly; **Used recently** sorts the list by most used first over the last 28 days in the current space (prior days' snapshot).
- **Grouping & sorting**: the list is **Grouped by origin** by default with collapsible headers showing `enabled/total` counts, or switch to **By name** or **Most used first** (last 28 days in the current space).
- **Edit** (`</>`), **View files**, and **Remove**: open a skill's folder in the [code editor](code.md#code-editor) (built-in and plugin skills open read-only), or move a user or project skill to the trash after confirming.
- **Invalid** and **Overridden** skills appear under **Needs attention** with diagnostics explaining the issue or which higher-precedence skill shadows them.
- **Enable all** and **Disable all** act on the local skills that match the active search, origin, and state filters (MCP skills are toggled per row).
- With several spaces, a chip shows the [spaces](../spaces.md#what-a-space-has) a skill of yours is offered in.
- The [skills of MCP servers](../plugins/mcp.md#skills-of-mcp-servers) appear in their own server groups with a brand icon and a switch each.

CodeAlta comes with built-in skills: `codealta-plugin-runtime` to write [plugins](../plugins/developers.md), `codealta-fleet` to let agents use your [machines](../fleet/sessions.md#let-agents-use-the-fleet), `document-conversion` to read PDF and Office documents, `improve-codebase-health` to [review the health of a codebase](#health-review-of-a-codebase), and `ultra-profiler` to profile the CPU of a .NET or native application with [Ultra](https://github.com/xoofx/ultra), run with `dotnet dnx` of the .NET SDK 10 or later.

A folder of skills can hold symbolic links, for example to a library of skills shared with other tools: CodeAlta finds the skills where the links lead, offers them to agents and sees a change made there; a broken link is skipped. Skills management lists them, shows their details with a **Linked** tag and switches them on or off, but does not edit or remove a skill through a link: change it where the link leads.

### Skill folders

The **Skill folders** panel at the top of **Settings > Skills** folds to a single summary line when no extra folder is added, and expands to show both the standard folders CodeAlta reads and any extra folders you added. To use a library of skills kept elsewhere, such as a shared repository or a subfolder of a project, click **Add folder**, type its path or **Browse…**, and choose where it is read:

- **Every space**: saved in `~/.alta/config.toml` (`[skills] folders`);
- **Space:** the space the window shows, when you have several: only its sessions read it;
- **Project:** the selected project, saved in your own file of the project under `~/.alta/projects/`, never in the repository. Project folders also accept **relative paths** from the project root (such as `tools/skills`), which resolve against the repository root for monorepo sub-projects.

The folder holds skill folders, each with its `SKILL.md`, as `~/.agents/skills` does. Its skills are read where they are: they are listed, switched on or off, edited and used like the others, and a skill added, changed or removed there shows at the next **Reload**. Each folder says how many skills it brings, or **Not found** or **Cannot be read**; the other folders are read anyway. Its `×` button takes it out of the list and leaves its files where they are. A whole disk, your home folder, `~/.alta`, and (for project folders) the project root or its parent folders cannot be added.

Of two skills with the same name, the one closest to the work wins: the project's own folders (`.alta/skills`, `.agents/skills`, `.claude/skills`, `.github/skills`), then the folders added for the project, those added for the space, your folders (`~/.alta/skills`, `~/.agents/skills`, `~/.claude/skills`, `~/.copilot/skills`), those added for every space, then the skills of plugins and of CodeAlta. In one list, the first folder wins.

A [sandboxed session](../sessions/sandbox.md) reads your skill folders and the ones you added, and never writes them.

### Health review of a codebase

Ask an agent of a project to review the health of its codebase, of one folder, or only of its tests or its docs: `/improve-codebase-health`, or in your own words.

- The agent asks which other models review with its own, each with its provider and reasoning effort. Choose none to keep the review to the model of the session.
- Each model analyzes alone, then tries to refute the findings of the others. The agent checks every finding in the code before it keeps it.
- The report is in `.alta/report/<date>-<name>/` of the project: `index.html` to read, with the evidence, what each change removes and adds, the order of work and a first step per finding; `report.md` and `report.json` for agents; the analysis of each model beside them.
- Nothing else of the project is changed. Tell the agent what to do, defer or reject: it creates the [tasks and plans](../work-items.md) of what you chose, and keeps your decisions in `.alta/report/ledger.md`, so that the next review does not propose again what you rejected.

In `SKILL.md`, `disable-model-invocation: true` makes a skill **Manual only** (called with `/` and its name, never auto-loaded by the model), and `user-invocable: false` makes it **Model only** (offered to models, hidden from `/`). When a skill starts a run (with `/name` or `alta skill activate`), `model`, `tier`, and `effort` (also accepted as `reasoning-effort` or `reasoning_effort`) temporarily override the model and reasoning effort for that run only without changing the session's own selection:

- **`model`**: a single value or an ordered YAML fallback list accepting CodeAlta model refs (`provider:model` or `provider:model@effort`), model tiers (`tier:complex`, `tier:standard`, `tier:quick`, or `tier:<custom>`), a model id on the session's provider, Claude aliases (`opus`, `sonnet`, `haiku`) on any provider offering Claude models, or `inherit`.
- **`tier`**: a CodeAlta [model tier](../model-tiers.md) (`complex`, `standard`, `quick`, a custom tier name, or `inherit`), resolved against the session's space tiers for the session's provider.
- **`effort`** (`reasoning-effort` / `reasoning_effort`): `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`, or `inherit`. Models that do not support the exact level use the closest effort they support. An unresolvable model, tier, or effort never blocks the skill: it runs on the session's model with a warning in the session and a diagnostic in `alta skill show`.

`argument-hint`, `arguments`, `when_to_use`, `paths`, `disallowed-tools`, `context`, `agent`, `background`, `hooks`, `shell`, `triggers` and `version` are also accepted in every folder (and shown in the skill detail pane and `/` picker where applicable); `${CLAUDE_SKILL_DIR}` and `${CLAUDE_PROJECT_DIR}` are substituted when activated. Any other unknown field makes the skill **Invalid**, except in a Claude Code (`.claude/skills`, `~/.claude/skills`) or [GitHub Copilot](../copilot-layout.md#skills) folder.

The prompt of a session lists the skills of CodeAlta first, then those used most in the project lately; agents find the others with [`alta search`](../search.md).

In CodeAlta TUI, the `G` and `P` checkboxes set the global and project state, and bulk actions enable, disable or invert the skills shown.

## Plugins and MCP servers

{{ alta_shot "alta-desktop-plugins.webp" "alta-plugins.png" "Plugin management" "Plugin management lists built-in and source plugins and lets you enable or disable them." }}

Open **Plugins** with `Ctrl+G Ctrl+N` or `/plugins`. It lists built-in, global, project and Git-sourced plugins with a switch for each. **Install from Git** installs shared plugins from a Git repository after review; a source plugin has buttons to build and reload it, edit it in the code editor and remove it; **New plugin** creates one. See [Plugins](../plugins/readme.md).

{{ alta_shot "alta-desktop-mcp.webp" "alta-plugin-mcp.png" "MCP server configuration" "MCP servers are defined globally or per project, with a local command or an HTTP endpoint." }}

Open **MCP Servers** with `/mcp`, or `Ctrl+G Ctrl+Y` in CodeAlta Desktop. See [MCP](../plugins/mcp.md).

## Logs and recovery

{{ alta_shot "alta-desktop-logs.webp" "alta-logs.png" "Logs viewer with diagnostic output and search controls" "The logs viewer keeps startup, provider, credential, and plugin diagnostics available inside CodeAlta." }}

Open the logs with `Ctrl+G Ctrl+L` or `/logs` (**Settings > Application Logs**): startup, provider, credential and plugin messages, with search and level filters.

In CodeAlta Desktop, each message belongs to a feature: **System**, **Providers**, **Sessions**, **Tools**, **Issue trackers**, **Git**, **MCP**, **Plugins**, **Search**, **Speech** or **Mobile**. The feature list beside the level filter shows the messages of one feature, with the number of messages of each.

**Log levels** sets what is written to the log: a default level, and a level for any feature that needs another one. Choose **Debug** for the feature you investigate, such as **Issue trackers**, and its details are written while the others stay quiet. The change applies at once and is saved in `config.toml`:

```toml
[logging]
level = "info"        # trace, debug, info, warn or error

[logging.features]
issues = "debug"      # system, providers, sessions, tools, issues, git, mcp, plugins, search, speech, mobile
```

If `~/.alta/config.toml` cannot be loaded at startup, CodeAlta opens a recovery editor with TOML highlighting and live errors: fix the file and save to continue. **Settings > Configuration file** edits it at any time.

<figure class="my-4">
  <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-config-recovery.png" alt="CodeAlta TUI configuration recovery editor with TOML validation feedback" loading="lazy">
  <figcaption class="small text-secondary mt-2">The recovery editor opens before normal startup continues, highlights TOML issues, and lets you save once the configuration is valid.</figcaption>
</figure>

## TUI settings

In CodeAlta TUI, the Workspace Settings dialog sets the navigator, the theme, the language (applied fully after a restart) and **Auto approve commands**. Providers have their own editor.

<div class="row g-3 my-4">
  <div class="col-md-6 col-xl-4">
    <figure>
      <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-theme-default.png" alt="CodeAlta TUI default dark theme" loading="lazy">
      <figcaption class="small text-secondary mt-2">Default</figcaption>
    </figure>
  </div>
  <div class="col-md-6 col-xl-4">
    <figure>
      <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-theme-blue.png" alt="CodeAlta TUI blue theme" loading="lazy">
      <figcaption class="small text-secondary mt-2">Blue</figcaption>
    </figure>
  </div>
  <div class="col-md-6 col-xl-4">
    <figure>
      <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-theme-green.png" alt="CodeAlta TUI green theme" loading="lazy">
      <figcaption class="small text-secondary mt-2">Green</figcaption>
    </figure>
  </div>
  <div class="col-md-6 col-xl-4">
    <figure>
      <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-theme-cherry.png" alt="CodeAlta TUI cherry theme" loading="lazy">
      <figcaption class="small text-secondary mt-2">Cherry</figcaption>
    </figure>
  </div>
  <div class="col-md-6 col-xl-4">
    <figure>
      <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-theme-light.png" alt="CodeAlta TUI light theme" loading="lazy">
      <figcaption class="small text-secondary mt-2">Light</figcaption>
    </figure>
  </div>
  <div class="col-md-6 col-xl-4">
    <figure>
      <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-theme-multi.png" alt="CodeAlta TUI theme selector showing multiple available themes" loading="lazy">
      <figcaption class="small text-secondary mt-2">Theme selector</figcaption>
    </figure>
  </div>
</div>

<figure class="my-4">
  <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-workspace-settings-with-language.png" alt="CodeAlta Workspace Settings dialog showing theme, recent sessions, language, and auto-approve options" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Workspace Settings dialog includes the language selector and a restart notice for fully applying language changes.</figcaption>
</figure>
