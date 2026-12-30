# CodeAlta [![ci](https://github.com/CodeAlta/CodeAlta/actions/workflows/ci.yml/badge.svg)](https://github.com/CodeAlta/CodeAlta/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/v/CodeAlta.svg?label=CodeAlta)](https://www.nuget.org/packages/CodeAlta/) [![NuGet](https://img.shields.io/nuget/v/CodeAlta.Tui.svg?label=CodeAlta.Tui)](https://www.nuget.org/packages/CodeAlta.Tui/) [![NuGet](https://img.shields.io/nuget/v/CodeAlta.Cli.svg?label=CodeAlta.Cli)](https://www.nuget.org/packages/CodeAlta.Cli/)

**Your agents. One workspace. One fleet.**

CodeAlta is an open-source agentic development environment, local and distributed: AI coding agents, your code, terminals and Git in one workspace. Run your agents on this computer, on your other machines, or across a whole company, from one laptop at home to the machines of your organization. It runs on Windows, macOS and Linux, with a desktop app, a terminal UI, a command line, and a node and a server for your fleet.

Its agent harness holds its own against the vendors' own agents: on hard tasks of [SWE-bench Pro](https://codealta.io/docs/benchmark/), it resolves as many tasks as Claude Code with Claude Opus, for 12% less, and one more than Codex with GPT.

**No telemetry:** CodeAlta does not send usage analytics to its developers.

<p align="center">
  <img src="site/img/alta-desktop-split-three.webp" alt="CodeAlta Desktop with a parent session and its two child sessions in three panes" width="920">
</p>

## 🚀 Install

One command installs CodeAlta Desktop, the app we recommend, with everything it needs. On macOS and Linux:

```sh
curl -fsSL https://codealta.io/install.sh | sh
```

On Windows, in PowerShell:

```powershell
irm https://codealta.io/install.ps1 | iex
```

Then start it from a project folder:

```sh
alta
```

On first launch it opens the provider setup: sign in with a Claude, ChatGPT or GitHub Copilot subscription, or add an API key. Run the command again to update.

CodeAlta TUI (`altatui`) shares your profile, providers and sessions: install both and continue your work in either. CodeAlta CLI (`altacli`) runs the same agents without a window, for scripts, CI and editors (ACP). The same script installs them with `--tui`, `--cli` or `--all`:

```sh
curl -fsSL https://codealta.io/install.sh | sh -s -- --all
```

See [Getting Started](https://codealta.io/docs/getting-started/#install) for the options, what the script installs, other ways to install and the first steps.

For your [fleet](https://codealta.io/docs/fleet/), CodeAlta Node runs sessions and automations on an always-on machine, a build machine or a cloud VM, driven from CodeAlta Desktop, which [installs it over SSH](https://codealta.io/docs/fleet/machines/). CodeAlta Server brings your people and machines together, for you alone or a whole team: CodeAlta Desktop [creates one for you](https://codealta.io/docs/fleet/server/#create-my-server) on this computer or over SSH.

## 🛰️ Fleet

<p align="center">
  <img src="site/img/fleet-in-action.svg" alt="CodeAlta Fleet in action: your desktop and a teammate's laptop connect to CodeAlta Server, which runs no agent and reads no conversation; sessions travel encrypted end to end to a Mac mini, also paired directly, and to a build box; a session moves from one machine to the other; a cloud runner joins once approved with the same six words; every machine checks the rules signed by your devices" width="920">
</p>

CodeAlta is no longer one desktop: [Fleet](https://codealta.io/docs/fleet/) scales it from home to enterprise, one optional step at a time.

- **Move a session, mid-task**: [send a session to another machine](https://codealta.io/docs/fleet/sessions/#move-a-session) and it goes on there, with its conversation, its commits and its changes; bring it back the same way.
- **Run on any machine**: start sessions on the Mac that runs your iOS tests or the box with the GPU, run automations where they fit or [on whichever machine has the right tags](https://codealta.io/docs/fleet/sessions/#run-it-on-the-machines-with-some-tags), and read, answer and steer them from CodeAlta Desktop; [a limit of sessions per machine](https://codealta.io/docs/fleet/machines/#limit-the-sessions-at-work) and of requests per model endpoint makes the rest wait for its turn.
- **Local models on your machines**: [model servers](https://codealta.io/docs/fleet/model-servers/) install the llama.cpp build that fits each machine's GPUs (CUDA, ROCm, Vulkan, Metal), download GGUF models from Hugging Face, keep them updated on your schedule, and give your sessions a provider for each server, on this computer or across the fleet; agents manage them with `alta llama`.
- **Agents that use the fleet**: ask an agent to "run the iOS tests on a Mac that is free": it [picks a machine, starts a session there and gets its answer back](https://codealta.io/docs/fleet/sessions/#let-agents-use-the-fleet), moves sessions, places automations and reads the health of the fleet with `alta fleet`, within the limits each machine accepts.
- **Your machines, no server**: [pair two CodeAlta Desktops](https://codealta.io/docs/fleet/machines/#pair-two-codealta-desktops) from a link and six words, both ways in one step, nothing to install, at home or away through Tailscale; or [add a machine](https://codealta.io/docs/fleet/machines/) over SSH and [give it Claude Code, Codex or an ACP agent](https://codealta.io/docs/fleet/machines/#give-it-providers) in one click from its page; your computers talk directly, encrypted end to end.
- **A server that cannot read**: [CodeAlta Server](https://codealta.io/docs/fleet/server/) reaches every machine from anywhere without opening a port, [your other CodeAlta Desktops](https://codealta.io/docs/fleet/server/#reach-a-codealta-desktop-through-the-server) too, behind Tailscale Serve or [a private Dev Tunnel](https://codealta.io/docs/fleet/server/#a-private-dev-tunnel) it sets up for you; it relays sessions encrypted end to end, runs no agent and reads no conversation.
- **Rules your devices sign**: who may do what is signed by your devices and checked by every machine; [a kill switch and an audit log](https://codealta.io/docs/fleet/policies-and-audit/) for the whole fleet.
- **For teams**: [people and teams](https://codealta.io/docs/fleet/people-and-access/) who sign in with Microsoft, Google, GitHub, a passkey or your company's sign-in; team machines, budgets, secrets, updates and statistics of every machine.

<p align="center">
  <img src="site/img/alta-desktop-fleet-canvas.webp" alt="The Fleet canvas of CodeAlta Desktop: the server online, three machines online, and a card per machine (this computer, Build box with its labels gpu and always-on, Workstation) with their sessions" width="920">
</p>

## ✨ Features

CodeAlta Desktop brings together:

- **Sessions & delegation**: run agents in split panes; resume, queue, steer (including with images and files), delegate work and stop all running sub-agents at once; [quote selected passages](https://codealta.io/docs/workspace/prompt/#quote-selected-text) or copy them as Markdown; insert reusable [prompt snippets](https://codealta.io/docs/snippets/) (`Ctrl+Shift+S`, `Ctrl+1`–`9`) and [model or agent prompt references](https://codealta.io/docs/workspace/prompt/#insert-a-model-or-agent-prompt) (`Ctrl+M`); open prefilled sessions from `codealta://` [deep links](https://codealta.io/docs/getting-started/#open-a-new-session-from-a-link-codealta) or `alta --prompt`; ask read-only [side questions](https://codealta.io/docs/workspace/prompt/#side-questions) (with Markdown editing, tools, prompt-cache reuse and fork continuation) without interrupting a session; archive finished sessions and restore them when you need them.
  In Desktop, `Enter` sends when idle and enqueues while busy; `Cmd+Enter` on macOS or `Ctrl+Enter` on Windows/Linux sends now (steers a busy turn).
- **Several windows**: [move or drag tabs](https://codealta.io/docs/workspace/#windows) into windows of their own, name and color them, and find them on their monitor at the next start (the terminal UI has one screen).
- **[Session scenes](https://codealta.io/docs/workspace/scenes/)**: put a picture or an animation behind your sessions, with colors to match: 24 built-in scenes (`/scene`), one per space, project or session if you like, or one an agent creates for you with `alta scene`.
- **Fork & rewind**: branch a session from any turn (optionally sending a first Markdown prompt right away) and keep the original, or roll it back to an earlier prompt.
- **Attach files**: [add files, images, folders and issues to a prompt](https://codealta.io/docs/getting-started/#attach-files) from a menu, a drop or a paste, and inspect every pasted image, tool screenshot and file of a session in one [Attachments](https://codealta.io/docs/workspace/prompt/#attachments-of-a-session) window; PDFs go to the models that read them, and other documents (Word, Excel, PowerPoint…) are converted to Markdown for any model.
- **[Shell commands](https://codealta.io/docs/workspace/prompt/#shell-commands)**: start a prompt with `!` to run a command in the folder of the session, watch its output live, and hand it to the agent with your next message.
- **[Math & research](https://codealta.io/docs/workspace/prompt/#equations)**: LaTeX formulas, chemistry and footnotes in messages and documents, a live preview of the formula you type and an equation editor in the prompt (`Alt+=`), and LaTeX and BibTeX files highlighted.
- **[Charts](https://codealta.io/docs/workspace/prompt/#charts)**: charts of data drawn from Vega-Lite blocks in messages and documents, with a CSV or JSON file of the project as their data.
- **Speech to prompt**: [dictate a prompt](https://codealta.io/docs/speech/) with a speech model that runs on your computer, downloaded the first time you use the microphone.
- **Search your work**: `Ctrl+P` and [`alta search`](https://codealta.io/docs/search/) find the prompts and answers of your sessions, your plans, the guide, the skills and the tools from a local index; turn on search by meaning to find them by what they are about, with a model that runs on your computer. `Ctrl+F` finds in the session you are in, with every match marked and counted.
- **Code, Markdown & Git**: search and edit files, write in the [rich WYSIWYG Markdown editor](https://codealta.io/docs/workspace/code/#markdown-editor) (interactive tables, live KaTeX equations + MathLive equation editor `Alt+=`, inline Mermaid diagrams, checklists, Outline), run terminals, inspect diffs (`Ctrl+Shift+G`) and work with the full [Git view](https://codealta.io/docs/workspace/git/) (commit graph, branches, remotes, stashes, interactive rebase and conflict resolution, `Ctrl+Shift+H`); [paste the commands of an answer](https://codealta.io/docs/workspace/code/#commands-from-a-message) in the terminal of its session.
- **Worktrees**: give sessions separate checkouts and branches, move a session to another worktree with its conversation; manage and clean them up.
- **[Disk usage](https://codealta.io/docs/disk-usage/)**: see what projects, worktrees and sessions take on disk, with the git state of each checkout; clean build output and remove worktrees.
- **Prompt suggestions**: after a turn, the model suggests the next prompt in the empty composer, with any provider; `Tab` or `→` takes it.
- **Session titles**: a title you give stays; other sessions are titled from the first prompt, the last message or by the model, as you choose.
- **Work items**: review agent-proposed tasks and plans in an Inbox; start them, keep them in the Backlog or dismiss them; [tag tasks](https://codealta.io/docs/work-items/#tags) and name them by their short id; follow the reviews in flight.
- **[Reviews](https://codealta.io/docs/reviews/)**: comment on the lines of a plan, a file or an agent's changes, send them with a verdict, and have agents wait for your approval before they commit.
- **[Artifacts, Pages, Slides & Design Systems](https://codealta.io/docs/artifacts/)**: ask an agent for an interactive Page (report, comparison, dashboard), a 16:9 [Slides](https://codealta.io/docs/artifacts/slides/) presentation deck (live Present mode with a `G` slide board, Speaker View thumbnail filmstrip, WebGL shaders, LaTeX, Mermaid, native charts, editable `.pptx`/`.docx`/`.pdf`/`.html` export), or a reusable [Design System](https://codealta.io/docs/artifacts/design-systems/) (W3C DTCG tokens, spatial artboards, live WCAG 2.2 AA contrast audit, 6 typed exporters); review with pinned visual comments and share through Google Drive or Microsoft 365.
- **Codebase health reviews**: ask an agent to [review the health of a codebase](https://codealta.io/docs/workspace/settings/#health-review-of-a-codebase): the models you choose analyze it alone and challenge each other's findings, and you get a report with the evidence, what each change removes, an order of work and a first step per finding.
- **[Memory & instructions](https://codealta.io/docs/memory/)**: sessions of every provider share one memory of your preferences, corrections and decisions, kept as Markdown files you review, edit and promote to the instructions of a project; the instructions of a project (`AGENTS.md`, `CLAUDE.md`, Copilot's instructions and their rules) load the same way for every provider.
- **Bookmarks**: mark a message or a whole session, jump between the bookmarks of a timeline, and find them all in one tab.
- **Issues & pull requests**: browse issues and PRs on GitHub, GitLab, Azure DevOps or Bitbucket, plus Jira issues, with views of your filters (on Azure DevOps, the PRs that wait for your review, also through nested groups); start sessions and open PRs.
- **Automations**: start sessions on a schedule, issue/PR events, Jira, Slack, incident.io and signed webhooks, or on demand, let [issue workers](https://codealta.io/docs/automations/#take-ready-issues) process ready issues sequentially on GitHub, GitLab and Azure Boards, and write the answer back where the event came from.
- **On your phone**: [follow, search, answer, steer and start sessions from a phone, follow their background jobs, answer the questions, permission requests and review requests of agents, and browse and start the tasks and plans of your projects](https://codealta.io/docs/plugins/mobile/), on your own tailnet through Tailscale, through a Dev Tunnel of Microsoft, or over your own private VPN.
- **Canvases**: use interactive boards, checklists, graphs and custom tools beside your conversations.
- **Plugins**: [install and update shared plugins from Git repositories](https://codealta.io/docs/plugins/#install-from-git) with explicit review and commit pinning, or ask agents to build trusted local .NET canvases, dialogs, tools, commands and buttons for one project or the whole workspace, and [hooks](https://codealta.io/docs/plugins/developers/) that check, block or change the tool calls and prompts of sessions, or continue a session when its run ends.
- **Local statistics**: track activity, models, tokens, generation speed (`tokens/s` and TTFT), costs, tool use, bound skills and MCP tools by project, session or sub-agent, all on your computer.
- **Context usage**: see context pressure as a ring beside the prompt and when the prompt cache expires; inspect the last operation and session-wide token usage and costs.
- **[Pseudonymized projects](https://codealta.io/docs/plugins/pseudonymizer/)**: the sessions of a project send pseudonyms in place of names, addresses and identifiers, found on your computer by a local model of the language of your documents; the answers, the tools and the files get the real values back, and nothing is sent that could not be pseudonymized.
- **Spaces**: give each kind of work its own setup: its projects and chats, providers and accounts (a second Claude account too), MCP servers, skills, agent prompts and plugins, and the Git, GitHub, Jira and command line (Azure, AWS, kubectl…) identity its agents use. Switch spaces while agents keep working. Inside a space, nested labels group the projects in the Explorer, and labels for sessions group the sessions of a project, such as the runs of an automation, which archive policies clean up by themselves.
- **Monorepos**: a repository declares the folders that are projects of their own in `.alta/projects.toml`. Whoever adds it gets every sub-project, grouped under it with the team's labels, each with its own sessions on top of the setup of the repository. An agent writes the map with the `codealta-monorepo` skill, or you do it in the Sub-projects window; [a sub-project can have a map of its own](https://codealta.io/docs/monorepos/#a-map-inside-a-sub-project), nested in the Explorer.
- **Welcome page**: jump back to recent projects and sessions, with useful shortcuts.
- **Built-in documentation**: read the guide beside your work, or ask an agent to help.
- **Model choice**: use Claude Code, Codex, [Google Antigravity (ACP)](https://codealta.io/docs/model-providers/setup/#google-antigravity-acp), GitHub Copilot (including native [Copilot SDK](https://codealta.io/docs/model-providers/setup/#copilot-sdk) with Fusion & Auto routing) or Mistral Vibe subscriptions, APIs ([OpenCode Zen and Go](https://codealta.io/docs/model-providers/setup/#opencode) built in), or a llama.cpp server of your own, with several accounts of the same provider; choose provider, model, reasoning effort and [fast mode](https://codealta.io/docs/workspace/prompt/#agent-and-model) per session, and [hide the models of a provider](https://codealta.io/docs/model-providers/#hidden-models) you never use.
- **Codex CLI**: run OpenAI's Codex agent as a provider, signed in from CodeAlta with Codex's own ChatGPT sign-in (ChatGPT Business and Enterprise included), with the instructions, tools, permissions and sandbox of CodeAlta.
- **ACP agents**: add a coding agent of the [ACP registry](https://agentclientprotocol.com/get-started/registry) ([Google Antigravity](https://codealta.io/docs/model-providers/setup/#google-antigravity-acp), GitHub Copilot, Gemini CLI, Cursor…) in one click as a provider — including multi-account copies with isolated data folders — with CodeAlta tools, subscription usage meters, named models, reasoning levels and one-click **Update all**, and continue its sessions with any other provider.
- **Adaptive**: CodeAlta [runs each turn on the models of a level](https://codealta.io/docs/model-tiers/#adaptive) (Low, Medium, High, Max): a strong, inexpensive model for the turns, and critics of another family that review each change of code, read-only, before the session fixes what they found.
- **Model tiers & fallback**: pick Complex, Standard, Quick or [your own custom tiers](https://codealta.io/docs/model-tiers/#your-own-tiers) (in Desktop and Mobile) instead of a model, and optionally [go on with the next model of the tier](https://codealta.io/docs/model-tiers/) when a provider runs out of quota or goes down, or resume by itself once the limit resets.
- **Claude Code with VS Code**: [continue in CodeAlta](https://codealta.io/docs/sessions/claude-code/) the Claude Code sessions you started in VS Code or a terminal, and open CodeAlta's in VS Code in one click.
- **Claude Code in the cloud**: [send a session to the cloud](https://codealta.io/docs/sessions/claude-code/#run-in-the-cloud), follow it on claude.ai or your phone, and continue it here with its conversation and its branch.
- **[Secrets in your vaults](https://codealta.io/docs/secrets/vaults/)**: keep the keys and tokens of providers, MCP servers and command line tools in 1Password, Bitwarden, KeePassXC, pass, the keychain of the system or the secret manager of a cloud; CodeAlta reads them through the vault's own unlock (Windows Hello for 1Password), masks them everywhere, can ask Windows Hello or Touch ID before a secret is used, and agents only ever see their names.
- **[Environment of a project](https://codealta.io/docs/secrets/#project-environment)**: the environment variables a project's sessions get, committed in its `.alta/config.toml` with their values from the secrets of each machine, and secrets limited to the projects that need them.
- **Permissions & visibility**: set each session to ask first, accept edits or run freely, and turn off tools a session should not have, such as the shell; inspect tool inputs, outputs, file changes and live commands.
- **[Sandbox](https://codealta.io/docs/sessions/sandbox/)**: run the commands and file tools of a session in a container of the operating system, built on Microsoft's [MXC](https://github.com/microsoft/mxc), for every session or only for a provider, a model, a space or a project: it writes in its project, reaches the hosts you allow, and never reads your credentials.
- **[Copilot enterprise policy](https://codealta.io/docs/model-providers/setup/#policy-of-your-organization)**: the policy a GitHub Copilot enterprise sets for its users (no bypass of permissions, the sandbox required) applies to every session, whatever its provider.
- **[Code Mode & workflows](https://codealta.io/docs/sessions/code-mode/)**: agents write short JavaScript programs that call their tools, MCP servers and `alta` commands in loops and in parallel, with the session's permissions, and run whole workflows: steps that give each part of the work to a sub-agent, drawn live as a graph in the timeline, that can go on in the background, sleep, ask you, resume and return Markdown with pictures. Keep a run that went well as a script of the library, run it again from the **Workflows** tab or an automation, or start from the samples.
- **Agent prompts**: plan, build, review or define your own roles.
- **Skills & MCP**: bring in skills, tools and services, and the skills MCP servers publish, loaded once you approve them; progressive MCP tool discovery keeps context lean across providers when many servers are enabled; the views of [MCP Apps](https://codealta.io/docs/plugins/mcp/#views-of-mcp-apps) show in the conversation; the skills used most come first in the prompt, and hundreds of them stay cheap.
- **Command line**: run a prompt to its end with [`altacli`](https://codealta.io/docs/command-line/) from a script, a CI job or a benchmark, with exit codes and a JSON Lines trace in the ACP format, or serve CodeAlta to an editor as an ACP agent; its sessions show in the app as they run.
- **Your agent files, unchanged**: reuse the instructions, skills and agents a project already has for other agents: `AGENTS.md`, `CLAUDE.md` and `.github/copilot-instructions.md`, the skills of `.agents/skills` and `.github/skills`, the custom agents of GitHub Copilot and the subagents of Claude Code.
- **UI automation**: let agents see and drive CodeAlta through built-in tools or MCP.
- **[Browser tools](https://codealta.io/docs/browser/)**: let agents drive CodeAlta's built-in browser tab — or Chrome, Edge, Firefox, Safari, or a one-click Chrome for Testing download — with the tools of Chrome DevTools MCP, without Node.js: in a private profile by default, in a contained MXC browser for sandboxed sessions, in a profile where you signed in once, or in your own browser after you agree, site by site. Mark elements of your own app or mockup in the page and send your notes as a prompt, with where each element is written.
- **[Settings you find](https://codealta.io/docs/workspace/settings/#search-settings)**: search Settings and change a setting where it is found, find settings with `Ctrl+P`, and ask an agent to show or change one with `alta settings`: it changes only what does not protect you, and the window offers Undo; plugins declare settings of their own.
- **Company networks**: [a proxy](https://codealta.io/docs/workspace/settings/#network-proxy) (the system's, none, or yours with integrated or password sign-in) for CodeAlta and every program it starts, and [a profile in a folder of your choice](https://codealta.io/docs/desktop-and-tui/#a-profile-in-another-folder) with `alta --profile` or `CODEALTA_HOME`.
- **Storage**: manage [local disk usage and cleanup](https://codealta.io/docs/workspace/settings/#storage).

<p align="center">
  <img src="site/img/alta-home.png" alt="CodeAlta TUI with the projects sidebar, a session timeline, and the prompt editor" width="920">
</p>

## 📖 Documentation

Visit the [website](https://codealta.io/) for the feature tour and [user guide](https://codealta.io/docs/getting-started/), including [model providers](https://codealta.io/docs/model-providers/), [Fleet](https://codealta.io/docs/fleet/) for your machines and your team, and [how Desktop and TUI compare](https://codealta.io/docs/desktop-and-tui/).

For architecture and contributor guidance, see the [developer documentation](doc/readme.md).

## 🪪 License

CodeAlta is released under the [BSD-2-Clause license](https://opensource.org/licenses/BSD-2-Clause).

## 🤗 Author

Alexandre Mutel aka [xoofx](https://xoofx.github.io).