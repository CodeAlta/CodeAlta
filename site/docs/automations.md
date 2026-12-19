---
title: Automations
---

# Automations

An automation is a prompt that CodeAlta Desktop sends by itself: at a time you choose, when an issue or a pull request is opened, when a command of yours succeeds, when a project is added, or when you click **Run now**. Each run starts a new session, so you read the result like any other work; a [script without a model](#without-a-model) runs alone instead. Automations are in CodeAlta Desktop only.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-automations.webp" alt="CodeAlta Desktop Automations tab with the next 24 hours, six automations of a project and the details of the selected one" loading="lazy">
  <figcaption class="small text-secondary mt-2">The next 24 hours, the automations, and the runs of the selected one.</figcaption>
</figure>

## Create an automation

1. Click the bolt at the top of the window, or press `Ctrl+G` `Ctrl+M`, to open the **Automations** tab.
2. Click **New automation**, or start from a template such as **Issue triage** or **Pull request review**.
3. Choose where it runs: in a project, or as a chat in no project. In **My configuration**, choose any **Space**, or leave **Automatic** to use the project’s single space (otherwise **Default**). In the file, set `space = "work"`; with `alta automation create`, use `--space work`. If the space does not exist on the machine that runs the automation, the run is refused.
4. Add what starts it and write the prompt, or choose a [script](#run-a-script).
5. Choose what its sessions run with in **Runs with** (see below).
6. Click **Save**, or **Save and run** to try it right away.

<figure class="alta-figure my-4" style="max-width: 36rem;">
  <img src="{{site.basepath}}/img/alta-desktop-automation-editor.webp" alt="The window that edits an automation: name, project, triggers, prompt, model and reasoning" loading="lazy">
  <figcaption class="small text-secondary mt-2">An automation that runs every morning and for each new issue.</figcaption>
</figure>

The session starts with nothing but your prompt: say what to look at and what to report.

## Run a script

An automation can run a [script of the library](sessions/code-mode.md#scripts-of-the-library) in place of a prompt. The editor offers **Prompt** or **Script**: choose the script, and write its arguments as a JSON object. The editor lists its parameters under them. The template **Pull request review in parallel** runs the sample `review-pr` on each pull request.

- Its session calls the script through `exec`, even when [Code Mode](sessions/code-mode.md) is off, then answers with its result.
- A script that declares an `event` parameter gets what started the run in it: the issue, the pull request, or what the command printed. `review-pr` reads the number of the pull request there.
- An automation that runs a script waits for **Allow** until it is saved in the editor or created with `alta automation create`, and asks again whenever the script changes: a version saved by an agent, or one that came with a `git pull`.

```toml
script = "triage-issues"
script_args = '{"limit": 10}'
```

An agent creates one with `alta automation create --name "PR review" --trigger pull_request@opened --script review-pr`, and gives the arguments with `--script-args '{"lenses": ["security"]}'`. The script and its arguments are checked as a run checks them.

An automation an agent creates is disabled, and an agent enables none: what runs by itself is turned on by you, in the **Automations** tab. An agent can still run one now, disable or delete one.

### Without a model

Turn on **Run without a model** for a script that only does something on its own: write a line in a file, call a command of a plugin that sends a mail. No session starts and no model is called: the script runs alone, and what it returns is the answer of the run.

- It calls the `alta` commands that change nothing, and the commands of [plugins](plugins/readme.md). The commands that start, steer or create a session are not there, nor `agent()`, `ask()` or the tools of MCP servers. `notify()` is: it tells you what you need to know, with a [notification](sessions/code-mode.md#what-a-script-can-call) of CodeAlta.
- Its `tools.*` read files and search. Turn on **It may edit files and run commands** to let it write and run commands too, in the [sandbox](sessions/sandbox.md) chosen in **Runs with**.
- Without a sandbox, a script that writes runs only from **My configuration**: one in the configuration of a project, which others can change, needs a sandbox.

```toml
script = "branch-watch/log"
script_mode = "direct"
script_access = "write"
sandbox = "workspace"
```

`alta automation create` gives the same with `--script-mode direct`, `--script-access write` and `--sandbox`.

## What its sessions run with

**Runs with** is the [Agent chip](workspace/prompt.md#agent-and-model) of the prompt: click it for the same form, with the agent prompt, the provider, the model, the reasoning effort, the [permission mode](workspace/prompt.md#permission-modes), [review before commit](reviews.md#review-before-commit) and the [sandbox](sessions/sandbox.md).

- **Use the defaults**, at the top of the form, is on for a new automation. The rows then show what a run takes, grayed: the [default provider](model-providers/readme.md), its model and effort, and the defaults of your settings. A provider marked **(first enabled)** means no default provider is set.
- Turn it off to choose. What the defaults gave becomes your choice, and you change it from there.
- The model list also offers the [model tiers](model-tiers.md) and [Adaptive](model-tiers.md#adaptive) at a level. Each run then starts on the model the tier gives at that time, and goes on with the next model of the tier when one reaches its limit. The tiers are those of this computer: an automation that [runs on another machine](fleet/readme.md) names its model.
- A provider, model, tier or permission mode that is no longer offered stops the run, which says why.
- **More options**, at the end of the form, has **Sub-sessions**: off, the sessions of the automation do all the work themselves and start no [sub-agents](sessions/delegation.md#sessions-without-sub-sessions).

```toml
model = "codex:gpt-6.1-sol@high"
permission_mode = "acceptEdits"
review_before_commit = true
sandbox = "off"
sub_sessions = false
```

On a tier, `tier` replaces `model`: `complex`, `standard`, `quick`, a custom tier name, `adaptive` or `adaptive:<level>`.

```toml
tier = "quick"
```

`alta automation create` takes `--tier` in place of `--model`.

## What starts an automation

{.table}
| Trigger | When it runs |
| --- | --- |
| None | When you click **Run now**. |
| Hourly | Every hour, or every few hours, at the minute you choose. |
| Daily | Every day, at one or more times. |
| Weekly | On the days and at the times you choose. |
| Cron | When a cron expression matches, for example `0 9 * * 1-5`. |
| Issue | When an issue is opened or labeled in the repository of the project, or, on GitHub, GitLab and Azure Boards, [waits for a worker](#take-ready-issues). |
| Pull request | When a pull request is opened, receives commits or is labeled. |
| Jira issue | When an issue of the Jira project is created, or when it is updated. A project with [several Jira projects](plugins/jira.md#several-jira-projects) watches all of them. |
| Command | When a command that CodeAlta keeps running ends with success. |
| Jira version | When a version of a Jira project is released. |
| Jira query | When an issue starts to match a JQL query, or changes while it matches. |
| Slack | When the app is mentioned in a channel, or when a message is posted there. |
| incident.io | When incident.io declares or updates an incident ([a hook of a server](fleet/operations.md#receive-events-of-other-tools)). |
| Webhook | When another tool pushes a signed event ([a hook of a server](fleet/operations.md#receive-events-of-other-tools)). |
| Project | When a project is added to the catalog, archived or removed. |
| Automation | When a run of another automation completes, fails or waits for an approval. |
| A trigger of a plugin | When what the [plugin](#triggers-of-plugins) watches happens. |

An automation can have several triggers. Times are read on the clock of your computer.

### Issues and pull requests

- They work with GitHub, GitLab and Azure DevOps, with the [sign-in of the issue picker](plugins/git.md#sign-in-for-issue-lookup).
- CodeAlta looks at the repository every five minutes. The automation shows the repository it watches.
- The author filter checks who opened the issue or pull request. Choose **by anyone** to run for every author.
- Choose **is labeled** and name a label. For example, use `{ type = "issue", event = "labeled", label = "create-plan" }` in TOML or `--trigger issue@labeled:create-plan` with `alta automation create`. Matching ignores case.
- For an existing item, CodeAlta starts a run when it sees the label present after seeing it absent. The first page of results sets the baseline, and an older item that first appears with the label becomes part of that baseline. To trigger another run, leave the label off until a poll observes the removal, then apply it again. Choose one machine for label triggers.
- A script declaring an `event` parameter as an object receives structured JSON. Repository events include `kind`, `event`, `repository`, `number`, `title`, `author`, `url` and `labels`, plus `label` for labeled triggers and `head` for pull requests. Jira events include `kind`, `event`, `location`, `id`, `title`, `type`, `status`, `author`, `url` and `labels`. These triggers pass text to string and untyped event parameters.
- The **Jira issue** trigger needs the [Jira plugin](plugins/jira.md) turned on for the project.

#### Take ready issues

Choose **is ready for an agent** on an issue trigger to make the automation a worker. Each free place of the automation (`max_runs`) takes one waiting issue of GitHub, GitLab or Azure Boards and starts a run for it. In TOML write `{ type = "issue", event = "ready", label = "ready-for-agent" }`. With `alta automation create`, use `--trigger issue@ready` or `issue@ready:my-label`. The label is optional and defaults to `ready-for-agent`. It cannot be `agent-working`, `agent-done` or `agent-failed`, and it cannot start with `alta-`.

- It works for a repository on github.com, on gitlab.com, on a self-managed GitLab or on Azure DevOps Services, signed in with the account of the space or the project of the automation.
- On GitHub, the token needs read and write access to **Issues** for the labels and to **Contents** for the claim, a git ref under `refs/alta/claims/issues/<number>`.
- On GitLab, the token needs write access to issues and project labels. A self-managed GitLab must answer at the root of `https://<host>/`, on HTTPS port 443 and without a path for the instance. Projects in subgroups work. If the host name does not start with `gitlab.`, set `GITLAB_HOST` in the space. [Sign in to that host](plugins/git.md#self-managed-gitlab) with `glab` or set both `GITLAB_HOST` and `GITLAB_TOKEN` in the same space.
- By default, only issues of trusted authors are taken. On GitLab these are members of the project with Developer access or more, also through its groups.
- On GitLab, the ready label cannot be `Any` or `None`, which GitLab reads as any label and no label. Do not use `claim-issue-<number>` as the instance ID: its label is reserved for claims.
- On Azure Boards, the automation takes the open work items of the whole project, across all its repositories, and the ready label is a tag. The state and the assignee are never changed. The same author rule applies, and anyone who could create the work item counts as trusted.
- On Azure Boards, set `AZURE_DEVOPS_EXT_PAT` in the space or the project as a secret reference, for example `${secret:ACME_AZURE_PAT}`. The worker does not fall back to `az`. Besides a token with **Work Items** read and write, the account needs the project permissions **Edit work items in this node** and **Create tag definition**.
- Use a dedicated secret limited to that project for the token. [Ask before use](secrets/readme.md#ask-before-use) cannot be confirmed in an unattended run, and commands in the same project can read the variable once it is set.
- Several computers can work on the same issues. Each one runs CodeAlta Desktop with the automation locally, and the claim makes sure only one of them takes an issue. No fleet pool is needed.
- Each look reads the 30 oldest open issues with the label. On GitHub, pull requests count among them, while GitLab keeps a separate list of issues. Issues with an assignee or the label `agent-working` are skipped, and so are those of authors the author filter excludes. If none of the first 30 items qualify, newer issues wait until the list changes.
- A taken issue gets `agent-working` and `alta-<id>` of the instance (configured in **Settings > General > This instance**), and loses its ready label. On GitLab the claim is a temporary project label `alta-claim-issue-<iid>`, never a label of the issue. On Azure Boards the claim is a temporary tag `alta-claim <holder> <run>`, and all labels are tags. The run keeps its place after its turn ends, until it is completed or failed. A run that cannot start, for example because no model provider is enabled, fails its issue with `agent-failed`, so the next look takes a newer issue. If the start is cancelled or CodeAlta has no room for another run at that moment, or if the automations are paused or the automation changes before the run starts, the issue gets its ready label back instead. If CodeAlta closes meanwhile, the issue may keep its claim and `agent-working`, and you clean it up as described below.

Find the run ID in the first prompt of the session. Either you or the session can finish the run by issuing one of these commands once.

```text
alta automation work complete <run-id>
alta automation work fail <run-id>
```

CodeAlta adds `agent-done` or `agent-failed` (as tags on Azure Boards), removes the working labels, releases the claim and frees the slot. If the provider does not answer when CodeAlta first reads the claim, nothing is changed and the run keeps its slot: run the same command again. If the provider does not confirm a change during completion, CodeAlta marks the run as failed and reports the issue number. Check the issue and its claim before trying again.

To clean up a claim an interrupted run left behind, first stop every worker. Then delete the claim of the provider.

- GitHub. Delete `refs/alta/claims/issues/<number>`, for example with `gh api -X DELETE 'repos/OWNER/REPO/git/refs/alta/claims/issues/<number>'`. A running worker could lose a valid claim, because GitHub cannot delete a ref only when it still holds the expected claim.
- GitLab. Delete the project label `alta-claim-issue-<iid>` after checking in its description that it names the run you mean to clear. Never delete a label of the same name that belongs to a group.
- Azure Boards. Remove the tag `alta-claim <holder> <run>` from the work item after checking that it names that run.

Then remove `agent-working` and the `alta-<id>` label from the issue, and add the ready label again only if you want another attempt.

### Commands

A **Command** trigger is for a tool that waits for something and then ends: a script that waits for a file, or `gh run watch 123 --exit-status`, which waits for a workflow run of GitHub.

- CodeAlta starts the command and keeps it running. Each time it ends with exit code 0, the automation starts a session with your prompt followed by what the command printed. Another exit code starts no session. Either way, the command is started again.
- The command runs in the shell agents use: PowerShell on Windows, your shell on macOS and Linux. It runs in the folder of the project, or in your home folder for a chat. Type a folder next to the command to run it there.
- A command that ends in less than five seconds is started again after a pause, which grows up to five minutes. When it keeps failing, the automation shows its last line.
- When the command succeeds while the last session still works, the new session starts after it.
- Turning off the automation, or the **Running** switch at the top, ends the command.

```toml
triggers = [
  { type = "command", command = "gh run watch 123 --exit-status", cwd = "tools" },
]
```

### Jira, Slack and incident.io

These triggers read another tool with an account of yours: no project is needed.

- Keep their tokens in [Settings > Secrets and environment](secrets/readme.md) and type the name of the secret in the trigger: the configuration holds `${secret:NAME}`, never the token. A token written in the file is refused.
- **Set up** under the trigger says what to create in the tool. **Test the connection** checks the tokens; **Show a sample event** reads the latest event and shows the prompt the session would get; **Try it on this event** runs the saved automation once on it.
- Turn on **Write the answer back where the event came from** to post the last answer of the session as a comment on the Jira issue, a reply in the Slack thread or an item on the incident's timeline. A try keeps the answer on its run instead.
- Jira is looked at every five minutes, with the API token of an account (`id.atlassian.com`). Slack is reached over Socket Mode: the app needs an app-level token and a bot token, and nothing connects to your computer. Slack spreads the events of an app among the machines connected with it, so an app listens on one machine at a time: give each machine that runs Slack triggers its own app; a machine that finds its app connected elsewhere says so under the trigger and waits. A Slack trigger on every message leaves alone what people write in a thread it answered; turn on **Also start on people's replies in the threads it answered** to follow them too. incident.io and webhooks push their events to a [hook of a server](fleet/operations.md#receive-events-of-other-tools), for a machine of that server.
- What the event says reaches the session as someone else's text: the title, the message or the incident, read again from its tool, and for a webhook only the fields you list.

```toml
triggers = [
  { type = "jira_query", site = "https://acme.atlassian.net", email = "bot@acme.com", token = "${secret:JIRA_TOKEN}", jql = "project = PLAT AND labels = triage", reply = true },
  { type = "slack", event = "mention", channel = "C0123ABCDEF", app_token = "${secret:SLACK_APP}", bot_token = "${secret:SLACK_BOT}", reply = true },
]
```

### Projects and other automations

These triggers watch CodeAlta itself, on the machine that runs the automation.

- **Project** starts when a project is added, archived or removed: choose the events, and a space to watch only its projects. A project that joins the space counts as added, one that leaves it as removed. The session gets the name, the folder and the repository of the project, and how it was added: from the window, by `alta project add`, by a session, or `unknown`.
- **Automation** starts when a run of another automation completes, fails or waits for an approval: choose the events, and the automations to follow, by name or id, or none to follow all the others. An automation never starts on its own runs, and a chain of automations that start one another stops after five: the next run is recorded as skipped.
- A script of the automation gets the event as its `event` argument, a JSON object: `on` (the event), `id`, and the fields of the project or of the run, such as `path` or `status`.

```toml
triggers = [
  { type = "project", on = ["added"], space = "work" },
  { type = "automation", on = ["failed"], automations = ["nightly-build"] },
]
```

An agent writes them `--trigger project@added,archived` or `--trigger automation@failed`.

### Triggers of plugins

A [plugin](plugins/readme.md) can add its own triggers, which **Add a trigger** lists with the others under their name. Its type is written with the prefix of the plugin, such as `{ type = "acme.deploys/deploy", on = ["succeeded"], environment = "prod" }`.

- CodeAlta keeps where the trigger stopped reading, and runs the automation once for each event, also after a restart.
- A trigger can come with a script of its plugin: in an automation that has no prompt and no script yet, **Add a trigger** says **With its script**, and choosing it fills the script, which most often [runs without a model](#without-a-model).
- While the plugin is turned off, the automation says so, and runs only with **Run now**.

## Decide what it does without you

An automation runs unattended. Turn on **Autonomy** in the editor to decide what its runs do without a person; the machine that runs them enforces it, whatever the prompt says.

- Its runs read freely. A command or an edit follows the permission mode of its sessions, which must be one that asks: one that allows everything is refused. Any other tool, such as one of an MCP server or a plugin, waits for your approval unless it is listed in **Tools it calls by itself**. A listed tool of an MCP server Claude Code runs itself, such as its claude.ai connectors (`mcp__claude_ai_Slack__slack_read_channel`), is called by itself too, however many calls it makes at once; one that is not listed is asked as Claude Code asks, which its own settings may already allow. The tools an ACP agent runs itself are asked as that agent asks, whatever the list says: the agent names them, not CodeAlta.
- Its sessions hand prompts, reminders and jobs only to the sessions of the same run, and start or move no session on another machine: none of these would be checked.
- **Calls in an hour, at most** stops those tools after that many calls, all runs together: the next call waits for you.
- A run that waits for you says **Waits for you** in its list of runs, and in its session you answer as for any session. **Minutes an approval waits** stops the run once that time is over, or keeps it waiting. Leave it empty to wait as long as it takes.
- **Take over** on a run that waits opens its session and makes it yours: nothing stops it any more, and what it asks waits for you. The [phone](plugins/mobile.md) offers it too, under the request of the run.
- **Try it (dry run)** runs it once, a script too, but the tools it calls by itself are not called: each call is recorded on the run instead, under **Recorded, not made**. One that runs on another machine is tried there: the calls are in the session of the run on that machine.

```toml
autonomy = { allowed_tools = ["k8s_restart_pod"], max_calls_per_hour = 3, approval_timeout = 30, on_timeout = "stop", approvers = "owner" }
```

In the configuration file, a tool it calls by itself can say more than its name:

- **A pin**: `hash` is the hash of the definition of the tool (its name, description and parameters), and `version` the version its MCP server reports. A try says both for each tool it calls. A call of a tool whose definition or version changed since you pinned it waits for you. A pin is of what the tool says it is, not of its code: keep the MCP servers of a machine that runs automations installed and updated by you only.
- **Bounds**: the values an argument may take, or its `min` and `max`. A call outside them waits for you.
- **Preconditions**: another tool it allows, which reads the target first, called with the arguments it names; its answer must contain what it `expect`s. When it does not, the call is not made, also after you approved it.

```toml
autonomy = { allowed_tools = ["k8s_get_deployment", { name = "k8s_restart_pod", hash = "sha256:…", version = "1.4.2", bounds = { namespace = ["shop"], replicas = { min = 1, max = 5 } }, preconditions = [{ tool = "k8s_get_deployment", arguments = ["namespace", "name"], expect = "available" }] }] }
```

The approvals go to the owner of the automation: you, or on a [server](fleet/sessions.md#run-your-automations-on-it) the team that owns it and the people granted to approve it. There, a run that waits comes to them as a message too. Choose **The person on call of its team** (`approvers = "oncall"`) to ask only who of the team is [on call](fleet/people-and-access.md#teams-and-team-machines) now. To read who is on call from incident.io, PagerDuty or Opsgenie instead, add to its autonomy in the file `oncall = { source = "pagerduty", schedule = "<schedule id>", token = "${secret:NAME}" }` (`source` is `incident_io`, `pagerduty` or `opsgenie`, with `region = "eu"` for Opsgenie in Europe). The machine reads the schedule with that secret when a run starts, and again each time the run waits for an approval, before the approval is sent. The person it names then is asked if they answer the approvals of the automation; when it names nobody or does not answer, the rotation of the team is.

## Follow the runs

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-automation-session.webp" alt="A session started by an automation, with a bolt in the sidebar and the name of the automation on the card of the prompt it sent" loading="lazy">
  <figcaption class="small text-secondary mt-2">A session started by an automation.</figcaption>
</figure>

- A session started by an automation has a bolt in the sidebar. Its first card, **Automation**, is the prompt the automation sent: it names the automation, which you open with a click, and what started the run.
- Every session of a run gets the [label](labels.md#labels-of-sessions) of the automation: by default a label of its name, made at its first run, or the one you write in **Label of its runs**, under **More options** (its name or its id). With **Group sessions by labels** in the menu of the project, the runs of each automation fold into one group of the Explorer, apart from the work done by hand. In the file it is `label = "pr-review"`, and `alta automation create` takes `--label`.
- An [archive policy](sessions/readme.md#archive-policies) archives the older runs by itself, such as `automations = ["Nightly review"]` with `keep_last = 10`.
- Turn on **Notify me when a run ends** in an automation that runs on this computer, for **Every run** or **Failures only**, to be told without watching: the name of the automation, how the run ended and how long it took, then the start of its answer or why it failed. Click it to open the session of the run; a run that failed before its session started brings CodeAlta to the front. It comes as a [notification of the system](workspace/readme.md#done-or-waiting) while you are in another application, and as a notice in the window otherwise, also for a script [without a model](#without-a-model). In the file it is `notify = "always"` or `notify = "failures"`, and `alta automation create` takes `--notify`.
- In the **Automations** tab, select an automation to see its runs. Click a run to open its session. A run started by another tool says what was done with its answer. When the history runs out of space, the oldest finished run loses its recorded tool calls first, then its entry if more space is needed.
- The switch of an automation turns its triggers off. The **Running** switch at the top turns off the triggers of all of them. **Run now** always works.

## Good to know

- Automations run while CodeAlta Desktop is open, also when it [stays in the notification area](desktop-and-tui.md#runs-in-the-background). One set to run on a paired machine (**Runs on**) runs there while this computer is closed: see [Run your automations on it](fleet/sessions.md#run-your-automations-on-it). With **Machines with tags…**, it runs on whichever machine of your server has the tags, one machine for each run: see [Run it on the machines with some tags](fleet/sessions.md#run-it-on-the-machines-with-some-tags). On a machine of a team or of the organization, **Publish to** gives it to them: see [Automations of a team](fleet/people-and-access.md#automations-of-a-team).
- What was due while CodeAlta was closed is skipped. Turn on **Catch up on what was missed while CodeAlta was closed** in an automation to run it at the next start.
- An automation is stored in **My configuration** (`~/.alta/config.toml`) or in **The project** (`.alta/config.toml` of its folder), which you can commit to share it with your team.
- An automation that came with a project, written by someone else, waits until you read its prompt and click **Allow**. It asks again when its prompt, triggers or what its sessions run with change, including the command of a trigger.
- An agent can list, create and run automations; one it creates waits, disabled, until you enable it. Ask in your own words, for example:

```text
Create an automation that reviews the open pull requests every morning at 9.
```
