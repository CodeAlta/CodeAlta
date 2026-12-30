---
title: Set Up a Provider
---

# Set Up a Provider

Each section below sets up one provider. The general steps, the test and the default provider are on the [overview](readme.md#open-the-providers); every setting of the file is in [Configuration file](configuration.md).

Subscriptions need no API key: **Claude Code** for a Claude plan, **Codex** for a ChatGPT plan, **Copilot** and **Copilot SDK** for GitHub Copilot, **Google Antigravity (ACP)** for a Google AI / Antigravity plan, **xAI Grok** for SuperGrok, **Mistral Vibe** for Mistral Pro. Their credentials stay in CodeAlta's own state or the agent's own login, apart from API keys.

For an API-key provider, put the key in an environment variable and name it with `api_key_env`:

```sh
# macOS/Linux
export CODEALTA_OPENAI_API_KEY="..."

# PowerShell
$env:CODEALTA_OPENAI_API_KEY = "..."
```

> [!TIP]
> Set the variable where CodeAlta starts, then restart CodeAlta. Started from the Start Menu, the Dock or the applications menu, CodeAlta Desktop sees the variables of your user session, not those of a terminal.

## Claude Code

The `claude-code` provider runs your sessions through the [Claude Code](https://code.claude.com/docs/en/overview) CLI, with the account it is signed in to. This is how a Claude subscription is used from CodeAlta: Anthropic does not let other applications sign in to a Claude account.

1. In CodeAlta Desktop, open **Settings > Providers** and select **Claude Code**. The **Claude Code CLI** box says which CLI the provider runs. **Download** gets the version CodeAlta is tested with (about 130 MB, once for all your Claude providers). The same download is proposed above the prompt when you choose a Claude Code provider without a CLI, and under the error of a turn that could not start.
2. Sign in: copy the command the box gives, run it in a terminal, then type `/login`. An API key or a cloud provider configured for the CLI works too.
3. Enable the provider and **Test** it. The test asks the CLI for its models without calling one. A provider whose account is not signed in is tagged **Signed out**, and its form says how to sign in.
4. Start a session. The models are the ones the CLI offers for your account; the first is the one Claude Code recommends.

CodeAlta never sees your Claude credentials. Usage counts against the account the CLI is signed in to, with the limits of its plan. A claude.ai sign-in ends after some weeks: CodeAlta shows it [below the prompt](../workspace/prompt.md#below-the-editor) in its last week, so that you can sign in again before your turns fail.

### Which CLI runs

Each version of CodeAlta is tested with one version of Claude Code. CodeAlta runs, in this order:

1. the program `command` names, when the provider has one;
2. the tested version, once downloaded: the official release from GitHub, checked before use, kept in `~/.alta/cache/claude-code/<version>/<platform>`;
3. the Claude Code you installed, on `PATH` or where its installers put it (`~/.local/bin`, Homebrew, npm). When it is another version, **Test** says so.

On Windows, CodeAlta runs the native `claude.exe`, not the `claude.cmd` of an npm installation: without the native installer, download the tested version.

### Several accounts

Each Claude account is a provider of its own, with its own folder for Claude Code: its login, settings, memory and conversations.

1. Select a Claude Code provider and choose **Duplicate**: CodeAlta adds `claude-code-2` with the same settings.
2. In **Account folder**, give it another folder, such as `~/.claude-work`, and save.
3. Sign in with the command the box gives: it starts Claude Code with that folder.

The provider's `config_dir` selects its account, conversations and account instructions. It does not change the Claude folder CodeAlta uses across providers. Choose that folder in [Other tools](../workspace/settings.md#other-tools).

A new folder starts empty. Copy any settings or MCP servers you want from your usual folder (`~/.claude`). You do not need to copy `CLAUDE.md` or `rules/`: by default you get instructions from both folders.

The conversations of the provider are in its folder too: **Copy resume command** and **Run in terminal** set `CLAUDE_CONFIG_DIR` to it, and **Open in VS Code** is refused, because VS Code opens conversations from the folder of its own account (see [Open a session in VS Code or a terminal](../sessions/claude-code.md#open-in-vs-code)). Changing the folder of a provider that has sessions asks first: their conversations stay in the old folder, where Claude Code no longer finds them.

### The ANTHROPIC_API_KEY variable

When `ANTHROPIC_API_KEY` is set, Claude Code started by another application uses it without asking, and bills the API account of the key instead of your plan. CodeAlta follows the answer you gave Claude Code for that key: with **No**, it starts Claude Code without the variable, so your login is used.

When Claude Code has no answer for the key, a session does not start, and its error says what to choose: **ANTHROPIC_API_KEY** in the provider editor (use it, or ignore it and use your Claude login), or `anthropic_api_key` in the file. The variable is left alone when Claude Code uses Bedrock, Vertex AI or Foundry.

### Claude Code sessions

A session of this provider is a Claude Code session shown in CodeAlta:

- Claude Code keeps its own system prompt, tools (`Read`, `Edit`, `Bash`...), settings, permission rules, hooks and skills. CodeAlta adds its own instructions (agent prompt, skills, `AGENTS.md`, `.alta/rules/`) and sends changes with your next prompt.
- Claude Code normally loads project and account instructions. Set `disable_claude_mds = true` or set `CLAUDE_CODE_DISABLE_CLAUDE_MDS` to `"1"` in a Claude settings file's `env` object for CodeAlta to load them instead. User instructions include `~/.claude/CLAUDE.md` and `~/.claude/rules/`. CodeAlta follows links in user rules except to sensitive files or folders. See [who loads which files](../memory.md#claude-code-interoperability).
- CodeAlta's tools reach it as MCP tools named `mcp__codealta__<name>`: the `alta` tool, plugin tools and the tools of the MCP servers you activated.
- What it delegates is a [sub-agent](../sessions/delegation.md#sub-agents) of CodeAlta, which you can open, follow and stop. Claude Code's own subagent tool and workflows are not used unless you set `native_subagents = true`. Native subagents do not appear as CodeAlta sessions: you cannot open, steer or stop one as a session. A session with the shell turned off never has them. Either way, the subagents of `.claude/agents` and `~/.claude/agents` are [agent prompts](../prompts.md#claude-code-subagents) of CodeAlta, which a session can select or give to a sub-agent.
- Its tool calls, output and diffs appear in the timeline; the session is saved, resumed, queued and steered like any other. Claude Code keeps the conversation in its transcript under `projects` of the account folder; when that transcript is gone, the session goes on in a new conversation that starts with the history CodeAlta recorded.
- The same conversation can be continued in VS Code and in a terminal: see [Claude Code sessions in VS Code and in a terminal](../sessions/claude-code.md) and [Claude Code sessions from VS Code and terminals](../sessions/claude-code.md).
- A permission that your Claude Code settings do not decide follows the [permission mode](../workspace/settings.md#tool-permissions) of the session. A question of Claude opens CodeAlta's question form.
- Claude Code's plan mode is not used: use the **Plan** agent prompt of CodeAlta. With `permission_mode = "plan"` in the provider, a session stays read-only and gives its plan as its answer.
- **Permissions** in the provider editor sets the mode: `default`, `acceptEdits`, `plan`, `auto`, `dontAsk` or `bypassPermissions`. Left blank, your Claude Code settings choose. In CodeAlta Desktop it is also the default mode of the provider's sessions: with `bypassPermissions` what the CLI asks is approved, otherwise you are asked.
- A session can have a mode of its own, with **Permissions** in the **Agent** chip below the prompt (see [Agent prompt, model and permissions](../workspace/prompt.md#agent-and-model)). It switches the running CLI at once, also during a turn. `plan` stays a provider setting. In **Ask first**, Claude Code still runs by itself what it holds to be safe, such as a command that only reads.
- [Remote Control](../workspace/prompt.md#remote-control) follows and drives a session from claude.ai and the Claude app, with the CLI signed in to your claude.ai account.
- Claude Code compacts its context itself; **Compact** asks it to (`/compact`). A prompt that starts with `/` is a Claude Code slash command.
- A command Claude Code leaves running in the background can start a turn when it ends; CodeAlta shows it as a new run, whose first message says what started it. While such a command, a watch or a background agent runs, the call reads **Running in the background**, the session has a dot in the sidebar and on its tab, and the line above the prompt counts them: select it to see or stop them. Closing CodeAlta ends them.
- A picture a tool returns is also saved by Claude Code in `~/.claude/projects/<folder>/<session>/tool-results`.

### Claude Code settings

```toml
[providers.claude-code]
type = "claude-code"
model = "sonnet"                 # optional
reasoning_effort = "high"        # optional: low, medium, high, xhigh, max
config_dir = "~/.claude-work"    # optional: the folder of the account (default: ~/.claude)
command = "~/.local/bin/claude"  # optional: a Claude Code of your own
permission_mode = "default"      # optional: default, acceptEdits, plan, auto, dontAsk, bypassPermissions
anthropic_api_key = "ignore"     # optional: use or ignore ANTHROPIC_API_KEY (default: your answer in Claude Code)
disable_claude_mds = false       # optional: true hands instruction loading to CodeAlta
use_native_memory = false        # optional: keep Claude Code's native auto-memory instead of disabling it when CodeAlta Memory is on
native_subagents = false         # optional: true keeps Claude Code's subagent tools; those subagents are not CodeAlta sessions
args = ["--add-dir", "/specs"]   # optional: more arguments for the CLI

[providers.claude-code.env]      # optional: variables the CLI starts with (Environment in the editor)
CLAUDE_CODE_OAUTH_TOKEN = "..."  # a token of the account, from `claude setup-token`
```

`config_dir` is a full path or starts with `~`; Claude Code gets it as `CLAUDE_CONFIG_DIR`. The variables of `env` (**Environment** on the **Advanced** tab of the provider editor, see [Environment of a provider](readme.md#environment-of-a-provider)) are given to Claude Code over those CodeAlta inherits, also in a [sandbox](../sessions/sandbox.md#providers), where a token is what signs it in on macOS. A `command` that is a name is looked for on `PATH`, then in the folders of the Claude Code installers. The provider takes no `api_key`, `api_key_env` or `api_url`.

## Codex (ChatGPT)

The `codex` provider uses your ChatGPT plan. It is separate from OpenAI platform API keys.

```toml
[providers.codex]
enabled = true
display_name = "Codex"
type = "codex"
model = "gpt-5.5"
reasoning_effort = "high"
```

Sign in with **Sign in with the browser** (CodeAlta Desktop) or **Continue with ChatGPT** (CodeAlta TUI), and authorize CodeAlta in the system browser. No developer account or key is needed. The browser returns to `127.0.0.1` on the computer that runs CodeAlta, so it must reach that computer.

- **Another account or workspace**: add another `type = "codex"` provider with its own `display_name`, even for the same email address. The **Account** row of the provider (CodeAlta Desktop) or **Account Info** (CodeAlta TUI) shows the account it signed in to.
- **Plan access declined**: the sign-in is kept but requests are refused; choose **Sign in with the browser** (CodeAlta Desktop) or **Continue with ChatGPT** (CodeAlta TUI) again to grant access.
- **`invalid_grant` at the first sign-in**: sign in again; the retry reuses the same registration.
- **Credentials of an older CodeAlta**: they are not imported; sign in again. Remove an old `auth_source` or set `auth_source = "codealta_oauth"`.
- **Sign out** revokes the session and clears the tokens. When the revocation cannot be confirmed, disconnect CodeAlta in ChatGPT Settings.
- **A response that stops**: CodeAlta asks again when the connection breaks or sends nothing for 5 minutes. OpenAI also ends a response that runs for about 15 minutes; CodeAlta asks again twice, then the run fails. If it happens often, use a lower reasoning effort or ask for smaller steps.

Credentials are written under CodeAlta's state folder, protected with Windows DPAPI or owner-only permissions on Unix: never copy them into source control or a report. Plan usage is at [ChatGPT Settings → Usage](https://chatgpt.com/settings/usage); to see it in CodeAlta, see [Subscription usage](readme.md#subscription-usage). For a second account whose Codex CLI uses another folder, set `codex_home` to that folder.

### Web search

The model can search the web through your plan; OpenAI runs the search during the answer. Each search shows as a `web_search` tool call, and the answer cites its sources.

```toml
[providers.codex]
type = "codex"
web_search = "live" # "cached" (the default), "live" or "disabled"
```

- `cached`: the index OpenAI keeps, which can be a little behind the web.
- `live`: the web as it is now.
- `disabled`: no search.

What a search costs of your plan, and whether your workspace allows it, depend on your account. A compaction summary never searches.

### Fast routing

Fast routing is off by default. To turn it on:

```toml
[providers.codex]
type = "codex"
service_tier = "priority" # "fast" is an alias
```

- CodeAlta asks for the priority tier only when the selected model offers it; otherwise it uses standard routing and shows a warning.
- It applies to every session of the provider, its sub-agents and compactions, and may use more of your plan.
- `service_tier = "default"`, or no setting, returns to standard routing.
- A session turns it on or off for itself with **Fast mode**, under **More options** of the [Agent chip](../workspace/prompt.md#agent-and-model).

### Codex reasoning

CodeAlta offers the reasoning efforts Codex lists for each model; GPT-5.6 Sol, Terra and Luna go up to `max`. Codex's `ultra` level is not offered. A model can ask for several tool calls in one answer; CodeAlta runs them one after the other.

**Persistent** is a mode, not a higher effort than Max. Choose it in the Agent chip on models that offer it. When switching to a model without it, CodeAlta prefers that model's default effort.

- **Codex CLI** passes `persistent` to the Codex app-server for the turn.
- **Codex** keeps one copy of the mode instructions in the conversation and adds the UTC time at the start of each turn. When the official OpenAI catalog supplies a turn budget, CodeAlta adds a deadline for the root task and refreshes it on schedule; this guides the model and does not cap tokens or stop a running command.

Side questions in **Codex** and **Codex CLI**, and requests to other providers, do not use Persistent; CodeAlta uses the model's ordinary default effort instead, or leaves the effort unset if there is none.

CodeAlta accepts mode instructions and turn budgets only from the official HTTPS OpenAI catalog, falling back to built-in resumption guidance otherwise. CodeAlta uses background jobs and reminders for wake-ups rather than a built-in sleep tool; a final answer alone does not schedule another turn.

## Codex CLI

The `codex-cli` provider runs OpenAI's Codex agent itself, with your ChatGPT plan. Codex signs in with its own ChatGPT sign-in, which ChatGPT Business and Enterprise workspaces accept. Choose it when the [Codex (ChatGPT)](#codex-chatgpt) provider is refused with `3p_delegated_access_policy_denied`, or when you want Codex's own agent and tools.

| | Codex (ChatGPT) | Codex CLI |
| --- | --- | --- |
| Runs the model loop | CodeAlta | Codex |
| Tools | CodeAlta's | Codex's shell, `apply_patch`, web search and image generation, with the tools of CodeAlta (`alta`, plugins, MCP) |
| Sign-in | CodeAlta's ChatGPT sign-in | Codex's ChatGPT sign-in, run by CodeAlta |
| Business and Enterprise workspaces | refused by most | accepted |

To add it in CodeAlta Desktop: **Settings > Providers > Add provider > Codex CLI…**, then **Add**. CodeAlta downloads the version of Codex it is tested with (Codex 0.180.0, about 170 MB) and adds the provider. Then **Sign in** in its form:

- **Sign in with ChatGPT** opens the ChatGPT sign-in in the browser.
- **Sign in with a device code** shows a code to enter on the page it opens, for a computer whose browser cannot return to CodeAlta.

Then **Test selected provider** to see its models. Codex keeps its sign-in in its own folder; CodeAlta never reads it.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-codex-cli.webp" alt="Settings > Providers with a Codex CLI provider that was just added: it is marked Signed out, its form says to sign in, and its Account card has Sign in, the version of Codex that CodeAlta downloaded and what it supports" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Codex CLI provider before its first sign-in: <strong>Sign in</strong>, and the version of Codex that CodeAlta runs.</figcaption>
</figure>

```toml
[providers.codex-cli]
type = "codex-cli"
display_name = "Codex CLI"
# codex_home = "~/.codex-work"   # its folder: sign-in and threads (default: ~/.alta/plugin-data/codex-cli/<key>)
# command = "/opt/homebrew/bin/codex"   # a codex or codex-app-server you installed, instead of the one CodeAlta downloads
```

- **Its own folder.** Each provider has a Codex folder of its own (`CODEX_HOME`), separate from the `~/.codex` of your Codex CLI: CodeAlta writes the settings of that folder, so your own settings, MCP servers and skills do not apply. Several accounts are several providers. `~/.codex` cannot be used.
- **CodeAlta's way.** Codex gets CodeAlta's instructions and tools. Its own sub-agents, skills, plugins, hooks and memories are off: sub-agents are CodeAlta sessions you see, skills are CodeAlta's. The AGENTS.md of the project reaches it with CodeAlta's instructions.
- **Images.** With a model that reads images, Codex can generate one when you ask for it. The image shows in the session after its call, and CodeAlta keeps a copy with the session. Codex also saves it in its folder, under `generated_images`.
- **Permissions.** `default` asks you before the commands and edits Codex asks for, `acceptEdits` allows the edits, `bypassPermissions` allows everything. Codex's own sandbox is off: a [sandboxed session](../sessions/sandbox.md#providers) runs Codex in CodeAlta's sandbox.
- **Sessions.** A session keeps its Codex thread: it goes on after a restart, and a fork or a rewind continues from the same point of the thread. Codex compacts its own context. A message sent while Codex works steers its turn, and ends a wait of Codex, which shows as a call.
- **The version.** A provider without `command` runs the version CodeAlta is tested with, and moves to the next one with CodeAlta. A program you name runs as it is; its status says when it is another version.
- **Workspace policies.** A Business or Enterprise workspace can forbid what CodeAlta runs Codex with (full access, with its own sandbox off). The session then says that the configuration could not be loaded.

## Copilot

```toml
[providers.copilot]
enabled = true
display_name = "Copilot"
type = "copilot"
model = "claude-sonnet-4.6"
reasoning_effort = "high"
auth_source = "github_device_flow"
```

Sign in with **Sign in with the browser** or **Sign in with a device code**. Where nobody can sign in, set `auth_source` to read a GitHub token or a Copilot token from an environment variable (see [Codex, Copilot and xAI](configuration.md#codex-copilot-and-xai)). Each model is called through the endpoint Copilot lists for it: Messages for Claude, Responses for GPT and Grok, chat completions otherwise.

### Copilot SDK

Both providers use your GitHub Copilot subscription. Choose **Copilot SDK** when you want Copilot itself to run the session.

| | GitHub Copilot (`copilot`) | Copilot SDK (`copilot-sdk`) |
| --- | --- | --- |
| Runs the model loop | CodeAlta | Copilot |
| Tools | CodeAlta's | Copilot's file, search and shell tools, plus CodeAlta tools such as `alta` and MCP |
| Model routing | You choose the model | A model, **Copilot Fusion** or **Auto**, as your account allows |
| Assisted Permissions | Not offered | Copilot reviews actions and asks you when unsure |
| Sandboxed session | CodeAlta sandboxes its tools | Copilot applies the session's filesystem and network rules to its native tools |

In CodeAlta Desktop, choose **Settings > Providers > Add provider > Copilot SDK…**, then **Add**. In the provider form, choose **Sign in > GitHub sign-in** and enter the device code on GitHub. Choose **Test selected provider** to see your models.

```toml
[providers.work]
type = "copilot-sdk"
auth_source = "github-device-flow"  # or "github-token-env" or "copilot-cli"
# github_token_env = "GITHUB_TOKEN"  # variable to read with github-token-env (default: GITHUB_TOKEN)
# github_enterprise_url = "https://company.ghe.com"
# command = "/opt/copilot/copilot-runtime"  # use an installed runtime instead of the download
# copilot_home = "~/.copilot-work"          # override the folder for this provider
```

- **Runtime.** CodeAlta caches the version of Copilot it is tested with on first use (about 100–130 MB). The runtime is not bundled with CodeAlta.
- **Accounts.** Each provider has its own folder, separate from your CLI. To reuse your CLI sign-in, choose `copilot-cli` and set `copilot_home` to its folder, usually `~/.copilot`. Only `copilot-cli` authentication can share the user folder shown in [Other tools](../workspace/settings.md#other-tools). Changing `copilot_home` affects this provider alone.
- **Tools and permissions.** Copilot follows the project's CodeAlta instructions. To have Copilot review tool requests, choose **Assisted Permissions** in the session. Your [organization's policy](#policy-of-your-organization) can restrict the available modes or require a sandbox.
- **Routing.** In the model picker, choose **Copilot Fusion > Tier** to use multiple models, or **Auto > Routing** to let Copilot select a model. **Default** leaves the routing preference to Copilot. Changes apply to the provider's next turn, even in open sessions.

### Policy of your organization

An enterprise can set a policy for its Copilot users, on GitHub or on the computer ([enterprise managed settings](https://docs.github.com/en/copilot/reference/enterprise-administrators/enterprise-managed-settings)). CodeAlta reads the policy of the account each Copilot provider is signed in with, and the one of the computer, and applies it to every session, whatever its provider:

| The policy sets | In CodeAlta |
| --- | --- |
| `permissions.disableBypassPermissionsMode` | No session runs in **Bypass permissions**. A session in it switches to the widest permitted mode its provider offers. |
| `permissions.disableAssistedPermissionsMode` | Neither Copilot SDK's **Assisted Permissions** nor Claude Code's **Auto** is offered. |
| `permissions.defaultMode` | The mode of a new session that has none. If the default is **Assisted Permissions**, Copilot SDK reviews actions and asks you when unsure; providers without that mode use **Ask first**. |
| `sandbox.enabled` | Every session runs in the [sandbox](../sessions/sandbox.md), in `workspace` when nothing else sandboxes it. With `failIfUnavailable`, a computer where the sandbox cannot run runs no command. |
| `sandbox.allowBypass` set to `false` | No command runs outside the sandbox. |
| `forceRemoteSettingsRefresh` | After a start, no session runs until the policy is read again. |

- The policy reader uses the same [Copilot runtime](#copilot-sdk) with either provider. It reads each account's policy from its configured GitHub host (github.com by default). After changing the host, sign in again or supply a token issued by the new host. CodeAlta cannot read the Copilot CLI's own sign-in.
- The policy is read again about every hour. The last one read applies from the next start, offline too.
- In CodeAlta Desktop, open **Settings > Providers** and select a Copilot provider. **Policy of your organization** lists the restrictions across all sessions. Expand **Full policy details** to see the settings Copilot returned for this provider. **Informational** settings are not enforced by CodeAlta. **Refresh the policy** updates both views.
- **Settings > Permissions** and **Settings > Sandbox** show a lock on what the policy decides, with **Who to ask** when your organization names a page.
- CodeAlta TUI applies the same policy.

## Google Antigravity (ACP)

Google Antigravity runs as an [ACP agent](acp-agents.md) through Google's Antigravity CLI (`agy acp`), giving you access to Gemini, Claude and other models offered by your Antigravity subscription right inside CodeAlta — with fast startup, visible model thoughts, image reads, CodeAlta tools (`alta`, MCP servers, plugins, UI tools), interactive questions and live subscription usage meters.

1. In CodeAlta Desktop, open **Settings > Providers**, choose **Add provider**, then **ACP registry…**.
2. Search for **Antigravity** and choose **Add** on **Google Antigravity**. CodeAlta downloads the official `agy` release for your platform into `~/.alta/cache/acp` (faster and richer than the generic registry binary).

<figure class="alta-figure my-4" style="max-width: 44rem;">
  <img src="{{site.basepath}}/img/alta-desktop-antigravity-registry.webp" alt="The ACP registry window filtered by Antigravity showing the Google Antigravity card with version 1.5.25, binary badge, Added status, Open and Add another buttons" loading="lazy">
  <figcaption class="small text-secondary mt-2">Adding Google Antigravity from <strong>Add provider > ACP registry…</strong> installs <code>agy</code> automatically.</figcaption>
</figure>

3. Choose **Open** to open the **Google Antigravity** provider form, then choose **Sign in** in the **Account** card and **Run in a terminal** on the login command it offers: open the Google link the command prints, sign in with your Google account, and paste the code Google shows back in the terminal.
4. Choose **Test selected provider**. Once ready, the **Account** card shows all four capability tags (**System prompt**, **CodeAlta tools**, **Images**, **Resume**) and the **Usage** card reports your 5-hour and weekly limits for Gemini models and for Claude and GPT models.
5. Start a session with **Google Antigravity** and pick its model and reasoning effort below the prompt, as with any other provider.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-antigravity-session.webp" alt="A session of CodeAlta Desktop on Google Antigravity with Gemini 4 Hydrogen, showing its tool calls, a thought and its answer about how Markdig parses emphasis" loading="lazy">
  <figcaption class="small text-secondary mt-2">A Google Antigravity session: the tool calls of the agent, the thoughts of the model and its answer.</figcaption>
</figure>

<figure class="alta-figure my-4" style="max-width: 40rem;">
  <img src="{{site.basepath}}/img/alta-desktop-antigravity-provider.webp" alt="The Google Antigravity provider form in Settings > Providers showing Ready status, Account card with Sign in and the agy acp command, all four capability tags (System prompt, CodeAlta tools, Images, Resume), Usage meters for Gemini and Claude/GPT 5-hour and weekly limits, and Default model" loading="lazy">
  <figcaption class="small text-secondary mt-2">Google Antigravity configured and ready: sign-in, capability tags, and live 5-hour and weekly subscription usage meters.</figcaption>
</figure>

- **Several accounts and Spaces.** To use both a personal and a work Google Antigravity account, click **Add another** in the ACP registry or **Duplicate** on the provider form. CodeAlta assigns the copy its own **Data folder** (`data_dir`) and passes `--gemini-dir <data_dir>/.gemini` with `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`, keeping its sign-in, settings and cache isolated from your default account. Assign each provider to a Space on its **Sessions** tab, then sign in and test it.
- **Updating `agy`.** Choose **Update** in the provider form whenever Google releases a newer Antigravity CLI version.
- **Session behavior.** See [Agents of the ACP Registry](acp-agents.md#in-a-session) for how ACP sessions handle permissions, context compaction, sandboxing and switching providers mid-conversation.

## xAI Grok

The `xai` provider uses the xAI API at `https://api.x.ai/v1`. Its sign-in unlocks SuperGrok and Grok Heavy on accounts that subscribed.

```toml
[providers.xai]
enabled = true
display_name = "xAI Grok"
type = "xai"
model = "grok-4.3"
reasoning_effort = "high"
auth_source = "xai_browser_oauth"
```

- `xai_browser_oauth`: sign in in the browser.
- `xai_device_flow`: sign in with a device code, for a computer without a browser (SSH, server).

CodeAlta renews the tokens by itself. The models listed are the text models of xAI (`grok-4.3`, `grok-4`, `grok-4-fast` when the list cannot be read).

## OpenAI

```toml
[providers.openai]
enabled = true
display_name = "OpenAI"
type = "openai-responses"
model = "gpt-5.5"
reasoning_effort = "high"
api_key_env = "CODEALTA_OPENAI_API_KEY"
api_url = "https://api.openai.com/v1"
```

Use `openai-chat` for an endpoint that speaks the Chat Completions API. A reasoning model of the OpenAI API shows its reasoning summary in the timeline.

When the answer of an `openai-chat` provider (DeepSeek, OpenRouter, llama.cpp) stops in the middle, because the connection broke or the provider reported an outage or a rate limit in the stream, CodeAlta asks again up to five times over about half a minute, or after the wait the provider gives when it is under a minute. What the cut answer wrote is replaced by the new one; no tool of it ran.

## Anthropic

```toml
[providers.anthropic]
enabled = true
display_name = "Anthropic"
type = "anthropic"
model = "claude-sonnet-4-6"
api_key_env = "CODEALTA_ANTHROPIC_API_KEY"
```

An Anthropic-compatible provider uses the same type with its own `api_url`, and `single_model_id` when it lists no models.

- **Another key**: you can change the key for one of another account and go on with the sessions in progress. The model continues without the earlier reasoning that the new account cannot verify.
- **Output limit**: CodeAlta sends the output limit of the model. For a custom model that publishes none, set `output_token_limit` in its [model overrides](configuration.md#model-metadata-overrides).
- **Refusals**: when a Claude model declines a request, the run fails with the category and explanation Anthropic gives; what the model wrote before is not kept. Rephrase, or continue with another model.
- **Refusal fallback**: on the Claude API, Claude Fable 5, 5.1 and 5.2, Opus 5, 5.5 and 5.6, and Sonnet 5.5 and 5.6 have a declined request run again by Anthropic on another model, shown by a model line in the timeline. The run fails when that model declines too, or when Anthropic has no other model for the reason of the refusal. `refusal_fallback = false` turns it off for the provider.
- **PDF files**: a PDF added to a prompt (paperclip, `@`, or a Markdown link) reaches a Claude model that reads PDFs, of Anthropic or of Claude Code, as the document itself, up to 20 MB. Other models get its text (see [Attach files](../getting-started.md#attach-files)).
- **Overload**: when Anthropic is overloaded in the middle of an answer, before a tool call, CodeAlta asks again after two seconds. Google and Mistral get the same retry.
- **Retired models** are not listed; a session on one asks you to choose another model. A deprecated model runs until it retires: **Models** marks it **Deprecated**, with its retirement date when known.

## Gemini and Vertex AI

`google-genai` uses the Gemini API with an API key. Leave `model` unset to choose among the models it lists:

```toml
[providers.gemini]
enabled = true
display_name = "Gemini"
type = "google-genai"
api_key_env = "CODEALTA_GEMINI_API_KEY"
model = "gemini-2.5-pro"
```

`vertex-ai` uses a Google Cloud project and location instead of a key; both are required:

```toml
[providers.vertex]
enabled = true
display_name = "Vertex"
type = "vertex-ai"
project = "my-gcp-project"
location = "europe-west4"
models_dev_provider_id = "google"
model = "gemini-2.5-pro"
reasoning_effort = "high"
```

## Azure OpenAI

Azure names models by deployment: set `model`, or `single_model_id`, to your deployment name. Azure lists no models, so the deployment of `model` is the one shown.

```toml
[providers.azure-openai]
enabled = true
display_name = "Azure OpenAI"
type = "azure-openai"
model = "my-gpt-4o-mini-deployment"
api_key_env = "CODEALTA_AZURE_OPENAI_API_KEY"
api_url = "https://your-resource.openai.azure.com"
network_timeout_seconds = 180
```

Raise `network_timeout_seconds` (100 seconds by default) when long answers fail on a network timeout.

## Mistral

```toml
[providers.mistral]
enabled = true
display_name = "Mistral"
type = "mistral"
api_key_env = "CODEALTA_MISTRAL_API_KEY"
model = "mistral-small-latest"
models_dev_provider_id = "mistral"
# api = "responses"   # the Responses API of Mistral (preview) instead of Chat Completions
```

- **The API** is Chat Completions. Set `api = "responses"` for the [Responses API](https://docs.mistral.ai/studio/conversations/responses) of Mistral, which is in preview. It keeps nothing between requests: CodeAlta sends the whole conversation each time, as it does for Chat Completions.
- **Reasoning**: each model offers the efforts Mistral takes for it. Most take **None** and **High**; Mistral Large 4 takes **Low**, **Medium** and **High**, and reasons when no effort is chosen; GLM 5.3 takes **Low**, **High** and **Max**.

## Mistral Vibe

The `mistral-vibe` provider signs in to Mistral Vibe, with a Mistral Pro subscription or higher, instead of an API key:

```toml
[providers.mistral-vibe]
enabled = true
display_name = "Mistral Vibe"
type = "mistral-vibe"
model = "mistral-medium-latest"
```

In CodeAlta Desktop, open its form in **Settings > Providers** and choose **Sign in with the browser**. The page of Mistral opens: sign in, choose the workspace, and come back. The sign-in creates an API key in that workspace, as the Vibe CLI does; CodeAlta keeps it in its own state, and **Sign out** removes it from there. The key itself stays in the workspace until you revoke it in the console of Mistral.

The models are the ones Mistral Vibe offers, GLM 5.3 among them. The CodeAlta TUI uses a provider signed in from CodeAlta Desktop, but cannot sign in itself. `api = "responses"` works here too.

## Alibaba Cloud

Alibaba Cloud Model Studio has an [OpenAI-compatible Chat API](https://modelstudio.console.alibabacloud.com/ap-southeast-1?tab=api#/api/?type=model&url=3016807):

```toml
[providers.alibaba]
enabled = true
display_name = "Alibaba"
type = "openai-chat"
model = "qwen3.7-max"
api_key_env = "CODEALTA_ALIBABA_API_KEY"
api_url = "https://dashscope-intl.aliyuncs.com/compatible-mode/v1"
```

CodeAlta already sends what this API expects: no developer role, no `store`, `max_tokens` for the output limit, no `reasoning_effort`, the usage of a streamed answer, and Alibaba's thinking with `enable_thinking` and `preserve_thinking`. Other Alibaba parameters (`thinking_budget`, `top_k`, `enable_search`, `search_options`) are yours to add in `request.extra_body`; see [Request customizations](configuration.md#request-customizations).

## llama.cpp

A llama.cpp server (`llama-server`) has a type of its own, `llama-cpp`:

```toml
[providers.llama]
type = "llama-cpp"
api_url = "http://localhost:9931/v1"  # optional: the address of llama-server 0.8.0 by default
```

- **No key** is needed. Give one with `api_key` or `api_key_env` only for a server started with `--api-key`, or behind a proxy that asks for it.
- **The model** is the one the server loaded. The context it was started with (`--ctx-size`) sizes the compaction, and a model started with its vision projector (`--mmproj`) takes pasted images. **Refresh** reads them again after you restart the server with another model.
- **The API** is Chat Completions. Set `api = "responses"` for the Responses API of llama-server 0.8.0 or later; with an older server, the answer of a reasoning model shows twice there.
- **Reasoning** follows the options of the server, such as `--reasoning-effort`: the server lists no efforts for its model, so CodeAlta offers none.
- A slow model on a small machine may need a longer `network_timeout_seconds`.
- **A server CodeAlta runs** (Settings > Fleet > [Model servers](../fleet/model-servers.md)) is named with `server` instead of `api_url`: `server = "local/coder"` for the server `coder` of this computer, `"<machine>/<server>"` for one of a paired machine, reached through the connection to that machine. CodeAlta adds such providers when you tick **Use in the sessions of**.

The server runs the model: what one model does wrong (a tool call left in its thinking, a template that ignores the effort) is fixed in llama.cpp or with its options, not in CodeAlta.

## OpenCode

OpenCode Zen (`opencode`, pay as you go) and OpenCode Go (`opencode-go`, the subscription) are built in, turned off: add your key from the OpenCode console, or set `CODEALTA_OPENCODE_API_KEY`.

- Each request names its session in `x-opencode-session`, which keeps a conversation on the same backend and its prompt cache. Go requires it.
- They use Chat Completions, through which OpenCode serves every paid and Go model, translating the request for the models of another API.
- They do not list the free models (`-free`, `big-pickle`): OpenCode answers 403 for them outside its own app. `models_include_regex` in their table says which models are shown.

## Other endpoints

Any endpoint that speaks a supported API works as a provider of your own: **Custom provider…** in **Add provider**, or a table in the file with its `type`, `api_url` and key.

- **DeepSeek, MiniMax, Kimi and Z.ai** are built in, with what their APIs expect already set; see the [built-in providers](readme.md#built-in-providers).
- **OpenRouter** and similar services use `openai-responses` or `openai-chat`; see [Request customizations](configuration.md#request-customizations) for their headers.
- **OpenCode Go and Zen** are built in: see [OpenCode](#opencode).
- **Local servers** such as Ollama use `openai-chat` with their local `api_url`; llama.cpp has [its own type](#llamacpp).
- An endpoint that serves one model, or lists none, takes `single_model_id` (see [Single-model endpoints](configuration.md#single-model-endpoints)); one that behaves differently from the API it imitates takes a [compatibility profile](configuration.md#compatibility-profile).
