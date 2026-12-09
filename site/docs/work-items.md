---
title: Work items
---

# Work items

Work items are what is left to do in a project: the **tasks** agents propose, the **plans** written in Plan mode, and the **reviews** in flight. CodeAlta Desktop shows them where you decide on them, and lists them all in one tab.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-work-items.webp" alt="The Work items tab of CodeAlta Desktop with the tasks of a project and one of them open" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Work items tab: the tasks and the plans of your projects, with what to do next for each.</figcaption>
</figure>

## Tasks

While an agent works, it can find something that is not part of what you asked: a gap, a problem, or an improvement. Before it ends its turn it proposes a follow-up task for it. The session shows the proposal at once, as a card beside Notes:

- a title, the kind of finding, and a short summary;
- **Details** opens the full description;
- with several proposals, the arrows go from one to the next.

The cards are docked to Notes and move with them when you drag Notes. To choose the side, drag the header of a card (or its chip) onto one of the arrows that appear around Notes, or use the **Place the proposals** button in the header of the card: **Left of Notes**, **Right of Notes**, **Above Notes**, **Below Notes**, or **Automatic**, which puts the cards on the left and on another side when there is no room. Notes make room for the side you chose, without changing their own place. The side you choose is the one of every session of the window. Cards you put away stay away, also when you come back from another space, until the session proposes something new.

A task belongs to the project whose files it changes. An agent that works in one project, such as a folder of notes, can propose a task for another one: the card shows in the session that proposed it, and the task is written and started in the project it belongs to.

You decide on each card:

{.table}
| Choice | What happens |
|---|---|
| **Start in a new worktree** | A new session does the task in its own [worktree](worktrees.md), on a new branch. Not offered when the project of the task is not in a git repository. |
| **Do it in this session** | The session does it after its current work. |
| **Start in a new session** | A new session does it in the folder of the project. |
| **Backlog** | You keep the task, out of the way, in the **Backlog** of the Work items tab. |
| **Dismiss** | The task is not worth doing. |

- **Runs with**, above the buttons, is the [Agent chip](workspace/prompt.md#agent-and-model) of the new session, small on the card, and with the same form when you click it. With **Use the defaults** on, the new session runs with the provider, model and reasoning effort of the session that shows the card, and on its [model tier](model-tiers.md) or [Adaptive](model-tiers.md#adaptive) when it runs on one. Turn it off to choose the agent prompt, such as **Orchestrator**, and a model, a tier or Adaptive at a level, as in the list of models of the prompt. **Do it in this session** keeps what the session runs with.
- When you ask the proposing session to do the task itself, its card says **Task in progress**: **OK** puts it away, and it goes away by itself once the task is done.
- Agents propose a task only for something concrete they verified, and never start it themselves. A session has at most five proposals waiting.

## Short ids

Each task has a short id of four characters, such as `p53b`, which agents use to name it.

- In the Work items tab, the short id is under the icon of each task, in the color of its kind. Select a task and click its short id to copy it. Type a short id in the search box to find its task.
- On the card of a task a session proposes, the short id follows the date.
- In a conversation, a short id written in code (`p53b`) is a chip with the icon of a task, in the color of its kind. Point at it, or reach it with `Tab`, to read the task's kind, status, title and summary. Click it, or press `Enter`, to open the task in the Work items tab. A task that is done or dismissed is struck through.
- In your prompts, name a task by its short id: `Do the task p53b.`

## Tags

Tags are yours, to organize tasks that pile up: `mobile`, `flaky-tests`, `windows`. Each has a name and one line that says what it is for.

- **Give a task a tag** in its details: **Add tag** offers the tags of its project, found by a part of their name or description, or **New tag** for a name it does not have. The tags the task has are ticked: click a tag to add it or remove it. The list stays open for the next tag until you press Escape or click outside it. The **×** of a tag removes it too.
- **Find tasks by tag** with the **Tags** menu beside the search box. When you select two or more tags, choose **OR** (the default) to match any of them or **AND** to require all of them. Tags typed in the search box, such as `#mobile`, are always required.
- **Manage tags** from the **Tags** menu: edit the name and the description of a tag, delete it (from its tasks too), describe a tag that was only written on tasks, and forget a name you declined.
- **A new tag finds its tasks.** With **Find the tasks it fits** ticked, a session reads the open tasks of the project and proposes the ones the tag fits. They wait above the list: **Review** shows them, with why each fits; untick the wrong ones and apply.
- **Agents use your tags.** An agent that creates a task gives it the tags whose description fits it, or whose name clearly does for a tag without a description, and never creates one. When no tag fits and at least two other open tasks share the topic, it proposes a new tag. The card of the task asks about it above its buttons, as do the details of the task in the Work items tab: **New tag**, its name, the open tasks it fits and what it would be for. **Review** shows those tasks, to tick the right ones and correct the description before you apply; **×** declines it, and no agent proposes that name again.

## Plans

A plan is a document you review before the work starts. In [Plan mode](prompts.md) the agent researches, writes the plan and asks for your [review](reviews.md): you comment on its blocks, then approve it or ask for changes. A plan that is not done can also be reviewed from its details in the Work items tab.

Once you approve it, the session shows the plan as a card with the same choices as a task. Nothing starts until you choose.

## The Work items tab

Open it with **Work items** in the title bar (in its **…** menu when the window is narrow), with `Ctrl+G Ctrl+I`, or with the mark of a project in the Explorer.

- **Inbox** holds what waits for your decision: the tasks proposed to you, and the plans and reviews that wait for you. **Backlog** holds the tasks you keep for later. **In progress** and **Closed** hold what is being done and what is done.
- **Runs with** is the [Agent chip](workspace/prompt.md#agent-and-model) of the new session. With **Use the defaults** on, it runs with the provider, model and reasoning effort of the session that proposed the item, else the [default provider](model-providers/readme.md) and its model. Turn it off to choose them, a [model tier](model-tiers.md) or [Adaptive](model-tiers.md#adaptive) at a level, the agent prompt, the permission mode, review before commit and the sandbox, before you start. On a tier, the session starts on the first ready model of the tier and falls back along it. **More options** turns [sub-sessions](sessions/delegation.md#sessions-without-sub-sessions) off for the new session.
- Filter by tasks, plans or [reviews](reviews.md#all-your-reviews), by project, by [tag](#tags), or by text. **All projects** are those of the [space](spaces.md) the window shows.
- Items are listed under the day they were created (**Today**, **Yesterday**, **This week**, **Last week**, then each month), each with its date. **Newest first** turns to **Oldest first**, and with **All projects**, **Group by project** lists them under their projects instead. The tab remembers your choice.
- Select an item to read it, start it, mark it done, open its file, or remove it.
- Start several items at once: a spinner marks each while its worktree is made. A ready session opens if you still read its item; otherwise a notification offers it with **Show**.

In the Explorer, a project shows how many work items wait for you, and a dot while a session works on one. A session that works on a task or a plan shows a mark: the task's short id when the Explorer is wide enough, or how many items it works on. Point at the mark to read them, and click it to open them in the Work items tab.

On a phone, the [Mobile plugin](plugins/mobile.md#work-items) lists the tasks and the plans, shows one with its text, and starts it.

## Files

Each work item is a Markdown file of its project, which you can read, edit and commit:

{.table}
| Kind | File | Status |
|---|---|---|
| Task | `.alta/tasks/yyyy-mm-dd-name-xxxx.md` | `pending` (Inbox), `later` (Backlog) |
| Plan | `<plans_folder>/yyyy-mm-dd-name.md` (`.alta/plans/` by default) | `draft`, `approved`, `in-progress`, `done`, `blocked` |

The name of a task ends with four random characters, its [short id](#short-ids), so that two branches of a project never create the same file.

```markdown
---
title: "Report why the model list is empty"
kind: gap
status: pending
created: 2026-10-07
summary: "The Models page shows nothing for a provider that failed. It should say why."
tags: [models]
---

## Why
...
```

Plans written before plans had this header are listed too, from their title and their `- Status:` line.

The tags of a project and what they are for are in `.alta/tags.yaml`, which you can edit and commit too:

```yaml
tags:
  models: "The model providers and the lists of their models."
  flaky-tests: "A test that fails at random, or only on some machines."
declined: [ci-noise]
```

A completed or dismissed task is deleted, and a completed plan is kept. **Settings > Agent & models > Work items** changes both, turns task proposals off, hides the cards, chooses which way of starting comes first, and lets you configure the **Plans folder** globally or for the selected project.

To change where plans are stored via configuration files, set `plans_folder` under `[work_items]`:

```toml
# ~/.alta/config.toml: default for every project
[work_items]
plans_folder = "docs/plans"

# <project>/.alta/config.toml: override for this project, shared with the team
[work_items]
plans_folder = "design/plans"
```

A project's `.alta/config.toml` takes precedence over the global `config.toml`, which falls back to `.alta/plans`. Sub-projects inherit their repository's setting unless they set their own, and git worktrees use the same relative folder inside each worktree. The path must be relative to the project root (no absolute paths, `..` segments, symbolic links, or protected `.alta` folders such as `plugins`, `skills`, `prompts`, `local`, or `tasks`). Changing the plans folder does not move existing plan files: plans left in the old folder are no longer listed until you move them. The tasks folder (`.alta/tasks`) is unchanged.

A closed task can also be kept for a while: choose **Keep the file, then delete it**, and set **Days before deleting a closed task** (14 by default). The file then says when the task was closed (`closed: 2026-12-01`), and CodeAlta deletes it once those days are over. Its short id then stops being a chip in conversations. A closed task whose file does not say, such as one kept before you chose this, is given the day you chose it. A project holds at most 300 task files, kept closed tasks included.

## From an agent

Agents use the same work items with `alta task`, `alta tag` and `alta plan`, also in CodeAlta TUI, which has no cards and no tab:

```text
Show me the open tasks of this project and do the one about the model list.
```

```text
Do the task p53b.
```

```text
Mark the plan 2026-10-07-task-cards as done.
```

```text
Tag p53b and 7c9w with mobile.
```

```text
Create a session in a new worktree and give it the task p53b.
```

An agent gives a task or a plan to another session of the project with `alta task give` or `alta plan give`. That session receives the prompt a start from the Work items tab sends, and shows as the one that does the item.

In a worktree, `alta plan list` includes plans written there, even if Git ignores them. The worktree's copy of a plan takes precedence; plans found only in the project folder remain available too.
