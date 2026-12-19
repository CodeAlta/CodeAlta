---
title: Agents of the ACP Registry
---

# Agents of the ACP Registry

The [Agent Client Protocol](https://agentclientprotocol.com) (ACP) lets an application run a coding agent: [Google Antigravity](setup.md#google-antigravity-acp), GitHub Copilot, Gemini CLI, Cursor, Qwen Code, OpenCode and many others. The agent keeps its own models, tools and account; CodeAlta runs it as a provider.

A session of an ACP agent is a CodeAlta session like the others: you can continue it with another provider, such as Codex or Claude Code, and come back to the agent later.

## Add an agent

1. In CodeAlta Desktop, open **Settings > Providers**, choose **Add provider**, then **ACP registry…**. The window lists the agents of the [ACP registry](https://agentclientprotocol.com/get-started/registry), with a search.
2. Choose **Add** on an agent.
   - An agent that comes as a program is downloaded into `~/.alta/cache/acp`, with its progress.
   - One that comes as a package runs with `npx` (Node.js) or `uvx` (uv), which fetch it when it first starts.
   - [Google Antigravity](setup.md#google-antigravity-acp) is installed as its command-line program, `agy`, from Google's releases: it starts faster than the program of the registry, shows the thoughts of the model, and reports subscription usage limits.
   - An agent that cannot run on your computer says why, for example when Node.js is missing.
3. Choose **Open**, then **Test selected provider**. The test starts the agent and reads its models without calling one.
4. Start a session with it, and choose its model and reasoning below the prompt, as for any other provider.

<figure class="alta-figure my-4" style="max-width: 40rem;">
  <img src="{{site.basepath}}/img/alta-desktop-acp-registry.webp" alt="The ACP registry window with a card for each agent, its version, authors and distribution, and an Add button; Copilot is marked Added" loading="lazy">
  <figcaption class="small text-secondary mt-2">ACP registry: one card per agent, added in one click.</figcaption>
</figure>

After the test, the tags of the provider say what the agent can do: take CodeAlta's instructions in its system prompt, call CodeAlta's tools, read images, resume a session after a restart.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-acp-provider.webp" alt="The form of the GitHub Copilot agent on its General tab: the Account card with Sign in, the command it runs and the tags of what the agent can do, then its command and arguments" loading="lazy">
  <figcaption class="small text-secondary mt-2">Copilot from the registry, tested: its sign-in, the command it runs, and what the agent can do.</figcaption>
</figure>

An agent named like a provider you already have is added with **(ACP)** after its name, such as **Copilot (ACP)** beside the **Copilot** provider of CodeAlta.

## Multiple accounts and Spaces

You can run more than one configuration of the same ACP agent — for example, a personal and a work Google Antigravity account assigned to different [Spaces](../spaces.md):

1. Open **Add provider > ACP registry…** and choose **Add another** on an already-added agent, or open an existing ACP provider in **Settings > Providers** and choose **Duplicate**.
2. CodeAlta creates a numbered copy without the source's **Environment** secrets or **Spaces**, and assigns it its own **Data folder** (`data_dir`) under the active CodeAlta profile (`<profile>/plugin-data/acp/<provider key>`).
3. Outside a sandbox, **Data folder** keeps the provider's cache, settings and sign-in separate from the agent's default folder:
   - **Google Antigravity (`agy`)** passes `--gemini-dir <data_dir>/.gemini` and sets `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`, storing its cache, settings and OAuth token inside `<data_dir>` instead of the shared OS keyring.
   - **Claude**, **Codex**, **Gemini CLI**, **GitHub Copilot** and **Cursor** receive their native config directory variable (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`, `GEMINI_CLI_HOME`, `COPILOT_HOME`, `CURSOR_CONFIG_DIR`); other ACP agents receive `XDG_CONFIG_HOME`, `XDG_DATA_HOME`, `XDG_CACHE_HOME` and `XDG_STATE_HOME` under `<data_dir>`.
   - In a sandboxed session, the sandbox isolates each provider in its own sandbox home instead of mounting a host `data_dir`.
4. Open the **Sessions** tab of the new provider to assign it to a Space (such as **Personal** or **Work**), then [sign in](#sign-in) and test it.

## Sign in

When the agent is not signed in, its card in the list says **Signed out**, and its form says so above its fields and shows how to sign in, also when the agent says it in its own words rather than with the code of the protocol. A command to run in a terminal comes with **Run in a terminal**, which opens a terminal in CodeAlta with it. Test the provider again once you are signed in.

An agent that does not start for another reason says **Failed**: its form says so, and **Settings > Application Logs** keeps what the agent answered.

## In a session

- The agent works with its own tools (reading and editing files, running commands) and asks before it acts. The [permission mode](../workspace/settings.md#tool-permissions) of the session answers for it: reads always, edits in **Accept edits**, everything in **Bypass permissions**; you are asked otherwise.
- CodeAlta's tools reach it through an MCP server of the session: the `alta` tool, the tools of plugins, and the tools turned on during a turn, such as the [UI tools](../ui-tools.md) with `alta ui activate`.
- The model list shows the agent's models with their names, limits and prices, and the reasoning levels of each, read when the provider is tested. An agent with many models, such as Cursor, has the levels of the others read at its next tests.
- The models are sorted by name, the newest version first: `Claude Fable 5.1` before `Claude Fable 5`. **Model order** in the form of the provider keeps the agent's own order instead (`models_order = "provider"`, see [Models of a provider](configuration.md#models-of-a-provider)).
- A model that has other options, such as the context size or the fast mode of Cursor's models, shows them in the [Agent chip](../workspace/prompt.md#agent-and-model). CodeAlta sends them with every turn of that model.
- Its tool calls, plan, thoughts and file changes appear in the timeline, and its usage, when it reports one, in the context usage of the session.
- A picture the agent reads or a tool gives it shows under its tool call: the image the agent reports, or the image file it read when it reports none, as Google Antigravity does.
- The agent keeps and compacts its own context. After a restart, CodeAlta resumes the agent's session when possible. Otherwise it starts a new one with the recorded conversation. A restart of the agent alone doesn't stop CodeAlta's background jobs, reminders or child sessions.

## Limitations

An ACP agent runs its own loop with its own tools, context and account: CodeAlta sees only what the agent reports, and some of its features work less well than with a provider it drives itself, such as Codex, Claude Code or an API key. Check the tags of the provider after its test.

- **Usage and cost.** The context ring shows the agent's latest context measurement. When the agent doesn't report one, CodeAlta estimates it from the previous window and new messages (marked **Estimated**). A turn can include several model calls, so its token total goes to [Statistics](../plugins/statistics.md), not the context ring. Agents that report no usage add no tokens or cost to Statistics.
- **CodeAlta's tools.** Without the **CodeAlta tools** tag, the agent runs without `alta` and the tools of plugins: no sub-agents, notes, reminders, reviews or UI tools in its sessions.
- **Instructions.** Without the **System prompt** tag, CodeAlta's instructions and the agent prompt come with the first prompt of a session and after a compaction, and the agent may follow them less closely.
- **Review before commit** only asks the agent not to commit: CodeAlta cannot refuse a commit the agent runs with its own tools.
- **Sandbox.** In a [sandboxed session](../sessions/sandbox.md#providers), the agent runs in the sandbox with a home folder of its own: it signs in there with a token or an API key set in the **Environment** of its provider.
- **Fork, rewind and other providers.** When the agent's session no longer matches the conversation (a fork, a rewind, turns of another provider), the agent starts a new session that is told the conversation as text: it loses its own state and its prompt cache.

## Update or turn off

- **Update** in the form of an agent installs the version the registry has now, or the latest `agy` for Google Antigravity. In **Settings > Providers**, enabled agents with an available update also show an **Update** badge on their row and can be updated together with **Update all**. An Antigravity provider added with an earlier version of CodeAlta moves to `agy` with its update; [sign in](#sign-in) again when its card says **Signed out**.
- The agents come from the built-in **ACP agents** plugin of **Settings > Plugins**. Turning it off while a session of an agent is at work asks first: the turn is stopped, and the session can go on later.

## Write one by hand

An agent that is not in the registry is a provider of type `acp`:

```toml
[providers.my-agent]
type = "acp"
display_name = "My agent"
command = "my-agent"         # a program on PATH, or a full path
arguments = ["--acp"]        # what starts it in ACP mode
data_dir = "~/.alta/plugin-data/acp/my-agent" # optional: isolated cache, settings and account state
env = { MY_AGENT_LOG = "1" } # optional: variables of its process
permission_mode = "default"  # optional: default, acceptEdits or bypassPermissions
sandbox_hosts = ["api.example.com"] # optional: the hosts of its service, in a sandbox
models_order = "provider"    # optional: provider, name or name_version (the default)
```

An agent added from the registry also has `agent` and `agent_version`, the name and version of its registry entry.
