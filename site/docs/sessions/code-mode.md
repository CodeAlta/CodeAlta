---
title: Code Mode
---

# Code Mode

With Code Mode, an agent can write a short JavaScript program that calls its tools, instead of calling them one by one. Loops, filters and calls in parallel then run without a round trip to the model, and only what the script returns comes back to it: fewer turns, fewer tokens, and work that keeps going while the model waits.

Code Mode is on by default, for every provider and model. Agents keep all their tools and get one more, `exec`, which runs a script.

Their instructions lead them to it for work that splits. A request about several topics, files, modules or options becomes one script that gives each part to a sub-agent and runs them all at once, and you follow its steps and sessions [in the timeline](#in-the-timeline). A sub-agent does its own part itself instead of starting sub-agents of its own.

## Turn it off or change it

Turn it off for a small model with a short context: the description of `exec` takes a few thousand tokens of each request.

In CodeAlta Desktop, **Settings > Code Mode** has **Mode**, for every session:

- **Off**: agents call their tools one at a time, as usual.
- **On**, the default: agents also get `exec`.
- **Only**: agents get `exec` in place of their tools, which they call from scripts. They still look at images and ask you questions directly.

For a provider or one of its models: in **Settings > Providers**, select the provider, then **Code Mode**. Its select sets the mode of the provider; **Code Mode by model** adds a model with a mode of its own. **Follow the settings** leaves it to the next place: a session takes the mode of its model, else of its provider, else the one of **Settings > Code Mode**. **Where it applies**, on the Code Mode page, lists the providers and models that choose one, each a link to its provider.

It is saved in `~/.alta/config.toml`, never in the file of a project:

```toml
[code_mode]
mode = "off"

[providers.ollama]
code_mode = "off"

[providers.ollama.model_overrides."qwen3-coder"]
code_mode = "off"
```

A session takes the change with its next prompt. It applies to the sessions of the window, to the sessions agents create, and to CodeAlta TUI. With `altacli`, `--code-mode on|only|off` (or `--code-mode=on|only|off`) sets the mode of every session of `run` and `acp`, whatever the file says; without it, the settings decide (on by default).

Agents of Claude Code get `exec` through CodeAlta's MCP server, beside `alta`. They and the [ACP agents](../model-providers/acp-agents.md) keep their own tools, so **Only** works as **On** for them.

## What a script can call

A script is the body of an async function: it uses `await` and `return`, in plain JavaScript (no TypeScript, no `import`). It has no file, network or timer access of its own. Everything it does is a call of a function of the session:

| Functions | What they are |
| --- | --- |
| `tools.<name>(args)` | The tools of the session, such as `tools.read_file({ path })` or `tools.shell_command({ command })` |
| `mcp.<server>.<tool>(args)` | The tools of configured [MCP servers](../plugins/mcp.md). Cached servers connect on first call, without activation. `codemode.help({ path: "mcp" })` lists their titles and descriptions from `ServerInfo`. `codemode.search` finds tools by those terms too. `codemode.describe` includes a preview of server instructions; use `codemode.help({ path: "mcp.<server>" })` for the full listing. `alta mcp tool search` indexes uncached tools and returns server instructions when available. |
| `alta.<group>.<command>(args)` | The [`alta` commands](delegation.md#what-agents-can-use), such as `alta.session.list({ limit: 20 })`: every command the session's `alta` tool has, with its arguments and options by name. A session whose `alta` tool is turned off has none |
| `alta.<group>.<command>.help()` | The help of a command, a group (`alta.session.help()`) or `alta` itself (`alta.help()`), as `--help` writes it |
| `alta.run({ args, stdin })` | Any `alta` command line as it is, such as `alta.run({ args: ["session", "list", "--limit=5"] })`; it gives the exit code, the output and the records, also when the command fails |
| `codemode.help()`, `codemode.search({ query })`, `codemode.describe({ path })` | Find functions and read their TypeScript declarations |
| `agent(prompt, { tier, model, reasoning, agent, title, schema, worktree, subSessions })` | Start a session of its own for a part of the work, and get its final answer, or the JSON value it answered with `schema`. It is a sub-agent of the session, which you can open; 8 run at once. It runs on the model and the reasoning effort of the session that runs the script, unless a `tier`, a `model` (`provider:model` or `provider:model@effort`) or a `reasoning` effort names another; `agent` names its agent prompt, `sandbox` a sandbox profile, `timeout` the milliseconds it is given. An option it does not take is an error, not ignored. A [tier](../model-tiers.md) that is not set up runs it on the model of the session that runs the script, and the output says so once. With `worktree: true` it works in a new [worktree](../worktrees.md) of the project, on a branch of its own, so that sub-agents that change files at the same time do not collide; the worktree stays, with the work to merge. With `subSessions: false` it starts no session of its own. A session [without sub-sessions](delegation.md#sessions-without-sub-sessions) has neither `agent()` nor `session()` |
| `session({ tier, model, reasoning, agent, title, worktree })` | Keep a session for several prompts: `run(prompt)` sends one, `close()` releases the session so you or its parent can [continue it directly](delegation.md), and `worktree` names the folder and branch of its worktree. Its options work as for `agent()` |
| `present(markdown)` | Show you Markdown on the card of the run, at once: progress, findings, a report. Each call adds a part, which the card keeps. See [the result](#the-result) |
| `ask(question, { choices, default })` | Ask you a question and get your answer. It shows at once where the session asks its questions, also while the turn runs, one question of a script at a time. The time you take counts neither toward the script's time limit nor toward its `yield_ms`: the turn waits for your answer. In an automation, nobody is asked: the script gets an `AskError` |
| `notify({ title, body, tone, session })` | Tell you with a notification of CodeAlta: one of the system while you are in another application, a notice in the window otherwise. `tone` is `info`, `success`, `warning` or `danger`; a click opens the session named by `session`, else the session that runs the script. `notify("Done")` gives a title alone. It resolves with `{ shown }`, `false` where nothing can show it (CodeAlta TUI, `altacli`). Also in an automation that runs a script [without a model](../automations.md#without-a-model) |
| `sleep(duration)` | Wait: milliseconds, or `"30s"`, `"5m"`, `"2h"`, `"1d"`, up to 7 days. A sleeping script goes on in the background, and the time it sleeps does not count toward its time limit. If CodeAlta closes meanwhile, the script goes on by itself when it wakes |
| `parallel(functions, { limit })`, `pipeline(items, ...stages)` | Run work at once: a failure is `null`, and a warning in the output |
| `workflow("name", args)`, `workflow({ scriptPath }, args)` | Run a [script of the library](#scripts-of-the-library), or a script file read with the session's own `read_file` |
| `store(key, value)`, `load(key)` | Keep a JSON value for the later scripts of the session, and read it back (`undefined` when there is none; `store(key, undefined)` removes it). A value takes at most 64 KB, the values of a session 1 MB. A step that a rerun replays does not store again. In `altacli`, a value lasts as long as its run |

A script receives the whole result of a call, such as all the output of a command or every line of a read, not the [part an agent is given](../workspace/prompt.md#tool-calls).

A call has the permissions of the session: a tool turned off is missing, a command that needs your approval asks, and a [sandboxed session](sandbox.md) runs its calls in its sandbox. Commands that wait for your answer, such as `alta ask`, are not available to scripts: they use `ask()`.

In the **Auto** and **Don't ask** [permission modes](../workspace/prompt.md#permission-modes) of Claude Code, a script cannot change files or run commands with `tools.*`: Claude Code decides what runs in these modes, and it never sees the calls of a script. The call fails and tells the agent to use Claude Code's own tools. A saved script that needs these tools runs in the other modes. Where a [sandboxed session](sandbox.md) runs its commands with CodeAlta's shell, a script can still run them, and each one asks for your approval.

A script that went on in the background still asks for its approvals in its session, as during the turn. Its card says that it waits for your answer or your approval, and **Open** shows where to give it.

For example, an agent can count the lines of every file of a folder in one call:

```js
// @exec: {"title": "Count lines"}
const files = ["notes.txt", "readme.md"];
const read = await Promise.all(files.map(path => tools.read_file({ path })));
return read.map((r, i) => ({ file: files[i], lines: r.content.split("\n").length }));
```

## In the timeline

A script shows as one card: `exec`, its title (the `title` of its first line), its state, and the calls it made, with the running and failed ones first.

A script that runs steps or starts sessions is a workflow: it gets a block of its own in the timeline, the width of the conversation, under the tool calls of the turn and shown even when they are folded. Its `exec` card stays one line, and a click on it goes to the block.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-workflow-run.webp" alt="A session of CodeAlta asked for a visual tour of its user guide: the workflow block of its script with three steps left to right, plan, explore with three sessions, and write, each session with its model, duration and tokens, then the Workflow message with the tour" loading="lazy">
  <figcaption class="small text-secondary mt-2">A workflow in the timeline: one quick session plans, three explore in parallel, one writes, and the tour comes back as a <strong>Workflow</strong> message.</figcaption>
</figure>

- **The head**: the title and the run id, the state (running with its time, waiting for you, sleeping, completed, failed, interrupted), the sessions it started, their tokens and its duration, and the actions as icons (in its **…** menu when the conversation is narrow): **Resume**, **Rerun with recorded results**, **Save as script…**, **Copy as Mermaid**, **Show the call** (the window of the `exec` call) and **Open run**.
- **The graph**, left to right: a box per step, from the steps the script declares (`meta.steps`, laid out by `after`) or else from the steps it ran, the steps that run together one above the other. In a conversation too narrow for it, the graph runs top to bottom. A step is dim until it runs; while it runs, its ring fills as its sessions end, and the arrow that leads to it flows. Each step lists the sessions it started: the logo of their provider, their title, model, duration and tokens. A click opens a session. Above six sessions, they fold into one bar of how many are done, running and failed; a click lists them, the running and failed ones first.
- What the run waits for, or until when it sleeps, shows on a line under the head.
- What the script presented with `present()`, part after part as it comes, under the graph. A script that presents gets this block even without steps.

**Open run** opens the tab of the run: its graph large, which you pan and zoom (a minimap shows once it is larger than the view); the sessions it started (title, step, state, duration, tokens; each opens its session); a timeline of its steps, each with its sessions under it, in the colors of their states; its expandable nested calls; its result and its script. The tab is restored when CodeAlta starts again, while the run is still kept.

Even if the graph doesn't load, you can still read the session and use **Copy as Mermaid** in the block or the run tab. It copies the graph as a Mermaid `flowchart`, just like `alta workflow show <run-id> --format mermaid`.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-workflow-tab.webp" alt="The tab of a run: its graph of three steps, the five sessions it started with their step, state, duration and tokens, and a timeline of its steps and sessions" loading="lazy">
  <figcaption class="small text-secondary mt-2">The tab of a run: its graph, its sessions, and the timeline of its steps.</figcaption>
</figure>

Click the card of a script without steps or sessions, or **Show the call** on a workflow, for the window of the call:

- **Console**: each nested call shows its target or command inline and expands to inspect its arguments, exit code and decoded multiline output. JSON results render in a readable **Formatted** view with a **Raw JSON** toggle.
- **Script**: the code that ran, automatically pretty-printed when compact, with a **Formatted** / **Original** toggle that keeps exact line numbers for errors.
- **Details**: the records of the call, showing tool execution time separately from total turn activity time.

## Long scripts

`exec` waits 30 seconds for a script, or what its first line says (`yield_ms`). A script still running then goes on in the background, and the agent goes on with other work or ends its turn: when the script ends, its result comes back to the session as a **Workflow** message, so you can write to the session meanwhile. A script that waits for its sub-agents or sleeps never keeps the turn longer than those 30 seconds, whatever `yield_ms` says. No tool waits for a script: an agent never holds its turn for one.

While it runs, it is listed above the prompt with what the session runs in the background: click it there to go to its card in the timeline.

Another session, or you from a terminal, reads a run with `alta workflow list`, `alta workflow show <run-id>` (its steps and the sessions it started) and `alta workflow result <run-id>`, and stops it with `alta workflow cancel <run-id>`. CodeAlta Desktop and CodeAlta TUI keep the runs that ended, the 100 newest for 14 days at most, so these commands, the **Workflows** tab and the tab of a run still find them after CodeAlta starts again.

The source of each script is kept in the scratchpad of the session, and its result says where. An agent fixes a long script by editing that file and running it again with `workflow({ scriptPath })`. A [sandboxed](sandbox.md) session keeps none: it writes its scripts itself, in the scratchpad of its sandbox.

## The result

What a script returns is for the agent: data it works from, such as source code or JSON. What is for you, the script shows with `present(markdown)`: a long script you wait on shows its progress and its findings as they come, and a report at its end. The agent is told what was presented, so it does not repeat it. A quick script presents nothing: the agent's answer tells you what it found.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-workflow-present.webp" alt="A session asked to compare the providers of CodeAlta from its guide: the card of its script run with two steps, read and compare, and under them what the script presented, a line naming the pages it read and a report with a table of seven providers, how each signs in and what it is best for" loading="lazy">
  <figcaption class="small text-secondary mt-2">What a script presented, under the steps of its run: the agent's own answer stays one sentence.</figcaption>
</figure>

- What a script presented is Markdown on the card of its run (its block in the timeline), in the **Workflow** message of a script that ended in the background, and under **Presented** in the tab of its run. It stays there after CodeAlta starts again. A link to a file opens it in CodeAlta, a picture too (`![chart](chart.png)`).
- The value the script returned is folded under **Result**, as plain text, the way the output of a tool is. A script you run from the [Workflows tab](#the-workflows-tab) or an [automation](../automations.md) is read by no agent: its value is shown as Markdown.
- `image(path, { title })` attaches a picture file to the result (PNG, JPEG, GIF or WebP, 8 at most): you see it as a thumbnail, and the agent sees the picture too. A file that is missing or not a picture is named in the result instead.
- A result longer than the budget of the script (`max_output_tokens`, 10,000 tokens by default) is saved whole in a file of the session, with its attachments under `~/.alta/sessions`, and goes with it. The agent and the card get a preview of its start and its end with the path of that file: the agent reads the rest there when it needs it, and **Open the full result** opens it.
- **Run details** shows what the run wrote besides its result: its output, where its time went, an error.

## Resume a run

CodeAlta Desktop and CodeAlta TUI keep each run with the result of each `step()`. A script that ran when CodeAlta ended shows as **interrupted** in the timeline. Its card, or its block, then offers:

- **Resume**, on an interrupted run: the script runs again, and the steps it completed give their recorded results without running. A step that changed, and everything after it, runs again.
- **Rerun with recorded results**, on a run that ended: every recorded step gives its result, and only the rest of the code runs. This fixes the end of a script without paying again for the sessions its steps started.
- **Rerun from this step**, on a step of the graph (its button shows when the pointer is over it): the steps before it give their results, and that step and what follows run again.

Each one asks the session of the run to call `exec` again: it runs with that session's tools and permissions. From a terminal or another session, `alta workflow resume <run-id>` does the same, with `--all` or `--from <step>`.

A run that CodeAlta closed during a `sleep()` resumes by itself when it wakes, and its card says when. This is the only resume that happens without you, and only when nothing below stops it; otherwise the run waits for **Resume**. A resumed run sleeps only the rest of its sleep.

A run does not resume:

- when the script changed: rerun it with recorded results instead;
- when it would repeat a call that may change something, such as a command: the agent asks you first, even if the call finished. Put the call inside a `step()` so a resume can reuse its result.

Reads, listings and searches are run again without asking. A step whose value is not JSON, or is larger than 256 KB, always runs again.

The steps of a library script, such as those **Run…** and the automations start, are kept and replayed like the others. Their names start with the name of the script and the number of its call, from 0: `count-steps#0/count`. `alta workflow resume <run-id> --from count-steps/count` names it while the script was called once, and `--from count` while no other step has that name; a name that fits several steps is refused with their names.

## Scripts of the library

A script worth keeping goes in the library, where any session runs it by its name with `workflow("name", args)`:

- the samples that come with CodeAlta;
- your scripts, in `~/.alta/scripts/<name>.js`;
- the scripts of a project, in `.alta/scripts/<name>.js`, committed with it. A project script wins over yours of the same name, and yours over a sample;
- the scripts of the [plugins](../plugins/readme.md) that run, named with the prefix of their plugin, such as `acme.deploys/notify`. They change with their plugin, and are never edited or saved over: to change one, save a copy under another name.

The samples show what scripts do well, and are a start for your own (`alta script edit <name>` gives a copy to change):

| Sample | What it does |
| --- | --- |
| `review-pr` | Reviews a pull request from several angles at once, one session each, then merges the findings into one review |
| `compare-models` | Gives the same task to several models, then has a judge compare their answers |
| `fix-failing-tests` | Runs the tests, then gives each failing test to a session of its own. The sessions share the folder of the project: one works at a time unless `at_once` says more |
| `triage-issues` | Classifies each open issue of the project's tracker (kind, priority, summary) and reports them by priority |
| `research` | Splits a question into sub-questions, researches each in a session, then writes one answer |

A library script starts by describing itself. Its `params` are checked before it runs: a missing argument, an unknown one or one of the wrong type stops the call with a message that says which.

```js
export const meta = {
  name: "count-lines",
  description: "Counts the lines of files.",
  whenToUse: "To size the files of a change.",
  params: { files: { type: "array", description: "The paths" } },
};
const read = await Promise.all(args.files.map(path => tools.read_file({ path })));
return read.map((r, i) => ({ file: args.files[i], lines: r.content.split("\n").length }));
```

Agents find a script by what it does: `codemode.search()` in a script returns it as `workflow:<name>`, and `alta search --kind script` finds it by its name, its description and its `whenToUse`. With `tool: true` in its `meta`, a script is also a tool of the sessions of its project while Code Mode is on, named after it (`review_pr`), whose arguments are its `params`: the model loads it when it needs it, and calling it runs the script.

Agents manage the library with `alta script`:

| Command | What it does |
| --- | --- |
| `alta script list`, `alta script show <name>` | List the scripts, read one (`--declarations` for how to call it) |
| `alta script run <name> --arg <key>=<value>` | Run a script in a new session of the project, as **Run…** does. A value is JSON (`7`, `["a","b"]`) unless the parameter is a string |
| `alta script edit <name>` | Copy a script into the scratchpad of the session, where the agent changes it with its file tools. A sandboxed session gets its source instead, and writes the copy itself |
| `alta script check <name-or-path>` | Check that a script parses and describes itself. A sandboxed session gives the script with `--stdin` |
| `alta script save <name> --from <path>` | Publish a script, in the project (`--scope global` for yours). With the `--hash` that `edit` gave, a save is refused when the library copy changed since |
| `alta script delete <name>` | Delete a script |

A [sandboxed session](sandbox.md) reads the library but does not save in it. `alta script run` from a terminal needs a CodeAlta that keeps running: `altacli alta script run` refuses, since its CodeAlta ends with the command.

Your scripts and the samples are in every [space](../spaces.md) unless you limit them, as skills are, in `~/.alta/config.toml`. A script limited so is listed, found and run only in those spaces; the scripts of a project are in every space of its sessions, and those of a plugin in the spaces that have the plugin.

```toml
[scripts.spaces]
review-pr = ["work"]
```

## The Workflows tab

In CodeAlta Desktop, the **Workflows** button of the title bar (or **Workflows** in the command palette) opens a tab with the library and the runs:

- **Library**: the scripts the project chosen at the top sees in the space the window shows, in three parts: **This project** (its `.alta/scripts` folder, shared with it), **My scripts** (your `~/.alta/scripts` folder, for every project) and **Built-in samples** (they come with CodeAlta). A script of the project replaces one of yours or a sample of the same name. The scripts of plugins that run are in a fourth part, **Plugins**. **Hide built-in samples**, beside the search, keeps the samples out of the list until **Show built-in samples**. Each card has the description of its script, its parameters (`*` for a required one) and its steps drawn small; a step that runs once per item shows `×`.
  - **Show the script** opens it in a window of its own: what it does (its description, its steps and its parameters), then its code, highlighted.
  - **Edit** opens a script of the project or of yours in the code editor; **Delete** deletes its file, after a question. A sample or a script of a plugin is neither edited nor deleted.
  - Agents write the scripts: ask for one in a session, or click **Save as script…** on the card of a run that went well.
- **Runs**: the scripts running in CodeAlta and those it keeps that ended, the running ones first. Click a run to open its tab.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-workflows.webp" alt="The Workflows tab of the CodeAlta project: the library with This project, My scripts and five samples with their steps and parameters, and the runs on the right, one of them running" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Workflows tab: the library of scripts, with the samples, and the runs.</figcaption>
</figure>

To run a script, click **Run…** on it, fill in its parameters, choose the project it runs in, then click **Run**. A list or an object is written as JSON. The script runs in a new session of that project, which opens. That session has `exec` even when Code Mode is off.

**Runs with** is the [Agent chip](../workspace/prompt.md#agent-and-model) of that session: with **Use the defaults** on, it takes the [default provider](../model-providers/readme.md) and your settings; turn it off to choose the agent prompt, a model and its reasoning effort, a [model tier](../model-tiers.md) or [Adaptive](../model-tiers.md#adaptive) at a level, the permission mode, review before commit and the sandbox. The model of the session starts the script, and the sessions the script starts without a `tier` or a `model` run with it too.

To keep a script that ran in a session, click **Save as script…** on its card in the timeline once it ended, and give it a name. The session is asked to turn it into a library script: the values it was written for become parameters, then it is checked and saved under that name.

## Stop a script

A script can run for hours, or sleep for days. To stop one:

- in the timeline, click **Stop** on its card, or in its tab;
- or click **Stop** beside it in the list of what the session runs in the background, above the prompt.

An agent stops one, its own or one of another session it can stop, with `alta workflow cancel <run-id>`. The sessions the script started stop with it. Its session is told who stopped it.

## Limits

No limit of time or of number of calls cuts a script, so research over many topics or several days is not cut short. What protects CodeAlta:

- 256 MB of memory and a few seconds of computing at a time, which a script uses only between its calls; a guard against deep recursion;
- 32 calls at once, and 8 sessions at work at once, per script: the others wait for their turn;
- sessions started by scripts, 3 levels deep;
- 32 scripts at a time per session, 128 in CodeAlta.

A script that reaches one stops with a message that says which. A script can set its own limits on its first line: `timeout_ms` for its time, and `budget_tokens` for the tokens of the sessions it starts.

Calls made before a failure are not undone: the result lists them.
