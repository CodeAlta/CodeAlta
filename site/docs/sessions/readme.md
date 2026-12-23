---
title: Sessions
---

# Sessions

A session is one conversation with an agent: its provider, model and reasoning, its prompts and answers, and its queue. CodeAlta keeps every session in a journal under `~/.alta/sessions/yyyy/mm/dd/<session-id>.jsonl`, whatever the provider.

- [Delegation](delegation.md): sub-agents, background jobs, reminders and what agents can do with CodeAlta.
- [Claude Code sessions](claude-code.md): sessions shared with VS Code and `claude` in a terminal.

## Global vs project sessions

- **Project sessions** belong to one project. They work in the project folder, or in a [git worktree](../worktrees.md) of their own, and read the project's `.alta/config.toml`.
- **Global sessions** belong to no project. Use them to plan, triage or coordinate work across projects. CodeAlta Desktop calls them **Chats** and lists them first in the Explorer.

Every session also belongs to one [space](../spaces.md).

Closing a tab does not stop a session: running sessions stay in the Explorer, and their queued prompts are still sent. Unsent drafts are saved under `~/.alta/saved_prompts/`.

## Starting and reopening work

Open a project with `Ctrl+O`, choose a provider, a model and a reasoning effort, and send a prompt.

To create a session without sending a prompt, click **+** on the row of a project in CodeAlta Desktop, or **New session…** in its **…** menu (**Chats** has the same button). A form opens beside the row:

- a title, if you want one;
- the agent, the model (or a [tier](../model-tiers.md)), the reasoning and the [permissions](../workspace/prompt.md#agent-and-model);
- **Review before commit** (see [Reviews](../reviews.md#review-before-commit));
- the project folder, or a new or existing [worktree](../worktrees.md).

Click **Create**. The session opens in its own tab, titled **Starting…** until it is ready, and you can keep working meanwhile. For a new worktree, the tab shows each step with its time, and **Retry** or **Close** if a step fails. The form remembers your choices for the next session of that project.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-new-session-popover.webp" alt="The form that opens beside a project row of CodeAlta Desktop to create a session: a title, the agent, the model, the reasoning, the permissions and the folder" loading="lazy">
  <figcaption class="small text-secondary mt-2">The form of a new session opens beside the row of its project.</figcaption>
</figure>

A session you reopen shows its history at once, before its provider is ready. While it is idle, you can switch it to another compatible provider.

### Links in messages

In CodeAlta Desktop, the links of your messages and of the agent's answers work:

- **A web link** opens in your browser.
- **A link to a file** opens it in the [code editor](../workspace/code.md#code-editor), at the line it names (`src/Program.cs#L42` or `src/Program.cs:42`). A relative path is read from the folder the session works in. A file outside every project opens with its folder in the editor. Pictures open; other files that are not text do not.
- **A `file://` link to an HTML page or a PDF** opens in the program your system uses for it.
- **A link to a session**, `[title](session:<id>)`, is a chip with a dot of its state (green while it runs), its title and its project; pointing at it says its state and when it was last active. It opens the session's tab; `session:<id>#<offset>` opens it at that message, as a [bookmark](../bookmarks.md) does (the `offset` of a bookmark). A session that is archived, or that CodeAlta does not know, has a muted, dashed chip. Agents are asked to name the sessions they delegate to with such links.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-session-links.webp" alt="A prompt that names four sessions of markdig, inserted with #, and the answer of the agent that names them too: each is a chip with a dot of its state, its title and its project" loading="lazy">
  <figcaption class="small text-secondary mt-2">A prompt that names four sessions, inserted with <code>#</code>, and the answer that names them too: a click on a chip opens the session.</figcaption>
</figure>

Click a link, or press `Enter` on it after moving to it with `Tab`. Ctrl-click (Cmd-click on macOS), Shift-click and middle click work too. A link of more than 2,048 characters, such as a prefilled GitHub link that carries a whole text, does not open: CodeAlta says so and offers to copy its address, which you can paste in your browser. Agents are asked to write file names as such links. The same links work in session notes, issues, pull requests, work items and the Markdown preview of the code editor.

Right-click a link, or press the menu key on it, for its menu. A web link has **Open** and **Copy link**, a link to a session **Open**, **Copy session id** and **Copy link**. A link to a file has **Open**, **Copy path**, **Reveal in File Explorer** (**Reveal in Finder** on macOS) and **Open in** your [external editor](../workspace/code.md#external-editor), at the line it names.

## Session titles

A title you give stays: set it when you create the session, or with **Rename** in its menu.

A session you did not name takes a short title from its first prompt. Then it follows your choice in **Settings > Sessions**:

| Choice | The title |
| --- | --- |
| **First prompt** | Stays the title of the first prompt. |
| **Last message** | Follows the first line of the last answer. |
| **Chosen by the model** | Is chosen by the model, and changes with the subject of the session. This is the default. |

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-session-settings.webp" alt="The Sessions page of the Settings of CodeAlta Desktop with the choice of how a session you did not name is titled, Suggest the next prompt, Review changes before commit, Single tab for sessions, and the start of Why CodeAlta signs its work" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Sessions page of the Settings chooses how a session you did not name is titled, and whether agents wait for your review before they commit.</figcaption>
</figure>

The same page has [Suggest the next prompt](#prompt-suggestions), [Review changes before commit](../reviews.md#review-before-commit), [Add CodeAlta as co-author](#codealta-as-co-author), [Say that CodeAlta wrote it](#what-agents-write-elsewhere) and [Single tab for sessions](../workspace/readme.md#single-tab-for-sessions). The title choice is saved in `~/.alta/config.toml`, and a session takes it with its next prompt:

```toml
[sessions]
title = "first_prompt" # or "last_message", or "model"
```

A session can have a choice of its own: ask its agent to name it or to change how it is titled. The agent uses `alta session title`:

```text
alta session title                          # the title, who chose it and how the session is titled
alta session title --set "Parser rewrite"   # name the session
alta session title --mode last_message      # the title of this session follows its last message
alta session title --mode default           # this session follows your choice in Settings again
```

A session started in CodeAlta TUI keeps the title of its first prompt.

## Busy sessions and queues

`Enter` sends the prompt when the session is idle, and adds it to the queue when the session is busy, whatever the send options of the prompt. The queue is shown above the status line.

Queued prompts can be edited, repeated, deleted, cleared with `F10`, or turned into steering when the provider supports it. **Enqueue until idle** sends at once when the session is already idle.

### Steering

Steering adds a message to the running turn without waiting for it to end:

```markdown
Focus on the parser only. Do not refactor unrelated files.
```

| To steer | CodeAlta Desktop | CodeAlta TUI |
| --- | --- | --- |
| Send the prompt now | `Ctrl+Enter` (`Cmd+Enter` on macOS), or **Send now (steer)** | `Ctrl+Enter` |
| Send the first queued prompt now | **Steer the running turn** in the **⋯** menu of the prompt, with an empty prompt | |

- When no turn runs, steering is a normal send.
- When the provider cannot steer, the prompt waits in the queue for the next turn.
- A steering prompt shows **Steer pending** until the agent reads it, after its current step. In CodeAlta Desktop, its delete button takes it back before then. If no matching prompt is pending, the delete button only removes the row. If the host cannot confirm the withdrawal, press delete again to retry.
- In CodeAlta Desktop, include text to steer with pictures or files. Without text, or if the running model cannot read the pictures, the prompt waits in the queue. Choose a model that reads images before sending pictures.
- **Steer now** on a queued prompt sends one copy to the running turn. Any remaining repeats stay in the queue.

## Compaction

Compaction replaces the conversation of a long session with a summary, so that it can go on without reaching the context limit. To compact an idle session, press `Ctrl+F11`, run `/compact`, or choose **Compact the conversation** in the **⋯** menu of the prompt.

- It uses the provider, model and reasoning of the session, and the timeline shows when it starts and ends.
- It needs a session that has started and is idle. Otherwise **Compact the conversation** is disabled and its tooltip says why, `/compact` is shown dimmed with the reason, and `Ctrl+F11` shows the reason in a notice.
- A compaction that fails says so in the status line under the prompt, and the timeline shows the error of the provider.
- The summary is a request like any other, billed by the provider. The details of the completion notice show what it used (input, cached input, output, and AI credits for Copilot), and the [context usage](../workspace/prompt.md#context-usage) shows it until the next request.
- It aims at a context much smaller than the limit, so the session does not reach it again soon.

See [Context usage and compaction](../model-providers/readme.md#context-and-compaction) for automatic compaction and its settings.

## Fork and rewind

In CodeAlta Desktop, a session can continue from an earlier point:

- **Fork** creates a new session that starts with the turns before that point. The original session is not changed, and may even be working: a running turn is never part of a fork. For example, fork a review once per finding and treat each finding in its own session.
- **Rewind** takes the session itself back: the chosen turn and every later one are removed. The session must be idle.

A point is just before the prompt of a turn, or the end of the session (fork only). The prompt of that turn is put in the composer, so you can edit it and send it again.

Open the **Fork or rewind** window with:

- `/fork` or `/rewind`, from the search or by typing `/` in an empty prompt. A message after `/fork` becomes the prompt of the new fork (see below);
- **Fork from here** or **Rewind to here** on one of your prompts in the timeline (beside **Copy**, or in its right-click menu);
- **Fork…** in the **Actions** menu of a session in the Explorer, or `Ctrl`+`Shift`+`B` (the selected session, or the session of the row that has the keyboard).

The window lists the points, newest first: **End of the session**, then one row per turn. Select one and the window says what the action does there, for example "Turns 4 to 9 (6 turns) are removed from this session". **Only my prompts** is on at first: it hides the turns started by another agent, an answer to a question or a background job.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-fork-rewind.webp" alt="The Fork or rewind window of CodeAlta Desktop with the turns of a session, one of them selected, and what a fork at that point does" loading="lazy">
  <figcaption class="small text-secondary mt-2">Choose a point of the session: the window says what a fork or a rewind does there.</figcaption>
</figure>

| Key | Action |
| --- | --- |
| type | Filter the turns by the text of their prompt |
| `Up` / `Down`, `PageUp` / `PageDown` | Move the selection |
| `Tab` (in the filter) | Switch between **Fork** and **Rewind** |
| `Ctrl+O` | List every turn, or **Only my prompts** |
| `Enter` | Fork or rewind at the selected point; in **Prompt for the new fork**, a new line |
| `Ctrl+Enter` (`Cmd+Enter` on macOS) | Fork, from **Prompt for the new fork** |
| `Esc` | Close the window. A fork or rewind already started goes on. |

In **Fork** mode, **Prompt for the new fork** takes an optional first message, in Markdown. **Fork and send** creates the new session and sends the message there. If the message cannot be sent, or you leave the new session before it is ready, it stays in its composer as a draft. Without a message, the composer of the fork holds the prompt of the turn you forked before, or starts empty. Check **Open as child** to nest the new session under the original session in the Explorer.

**After a fork**, a line above its timeline names the session it came from (click it to open it) and how many turns it started with. Even when opened as a child, a fork is a session of its own and does not send its answers back to its source. It reuses the provider's prompt cache of its source, so its first request does not pay for the copied turns again.

**After a rewind**, a message says how many turns were removed.

- **Files are not restored.** Undo the edits of the removed turns with git or the [Changes](../workspace/code.md#changes) tab.
- **Nothing is lost by default.** With **Keep the removed turns in a separate session** checked, the session as it was is kept as "*title* (before rewind)". Clear it to delete the removed turns: the button becomes **Rewind and delete**. Your choice is remembered.
- If the composer already holds a draft, the draft is kept and the message offers the removed prompt to copy.

When a rewind is not possible now (the session works, a question waits for you, or a command or task runs in its background), the window says why. A fork is still possible.

Agents can fork and rewind too: see [Fork or rewind by an agent](delegation.md#fork-or-rewind-by-an-agent).

## Archive a session

Archive a session you are done with for now but may come back to. In CodeAlta Desktop, choose **Archive** in the menu of the session, or press `Ctrl`+`Shift`+`A` (the selected session, or the session of the row that has the keyboard): it leaves the Explorer and its tab closes. Its history, project and space are kept.

- A session with child sessions asks first: **Archive with its N child sessions**, or **Archive this session only**.
- Only an idle session can be archived, with idle sessions below it: none may run, wait for an answer or have queued prompts.
- Find archived sessions with **Archived** in the session browser (`Ctrl+Alt+B`), or in the search (`Ctrl+P`), where they come last.
- **Restore**, in the session browser or in the message shown just after archiving, puts the session back where it was, with the sessions archived below it.
- In the session browser, **Info…** shows what is recorded of an archived session, and **Delete** deletes it. Check several sessions to archive, restore or delete them together, in one project or in all the projects of the space (see [Session browser](../workspace/readme.md#session-browser)).
- A prompt sent to an archived session by an agent, a reminder or an automation restores it first, with a message **Restored to run …**.
- Statistics keep counting archived sessions.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-archived-sessions.webp" alt="The session browser of CodeAlta Desktop showing the archived sessions of a project, with when each was archived, and the Restore, Info and Delete buttons" loading="lazy">
  <figcaption class="small text-secondary mt-2"><strong>Archived</strong> in the session browser: restore a session, read what is recorded of it, or delete it.</figcaption>
</figure>

Agents use `alta session archive <id>` and `alta session restore <id>` (with `--with-children` for the sessions below), for sessions of their own space only. `alta session list` shows archived sessions only with `--archived`. CodeAlta TUI does not list archived sessions.

`alta session delete <id>...` deletes sessions for good, on your request. A session with children requires `--with-children`, and every session must be idle. If a child is on another machine, review the tree in CodeAlta Desktop instead. This command is not available in CodeAlta TUI. Besides you and the [phone](../plugins/mobile.md), a client of the MCP server of CodeAlta Desktop, the script of an automation, a reminder or another plugin cannot delete sessions with it.

An agent deletes archived sessions only, and never the session it runs in. A card of its session names every session it deletes, the sessions below included, each with its own project or chat, last update and bookmarks; a call with more sessions than a card can name is refused. Nothing is deleted until you choose **Delete** there, in any permission mode, on the computer or on the [phone](../plugins/mobile.md). A session restored since the card is not deleted.

### Archive policies

An archive policy archives sessions by itself: those of some [labels](../labels.md#labels-of-sessions), or the runs of some [automations](../automations.md), once they have been inactive for some days, or beyond the most recent ones.

In CodeAlta Desktop, **Settings > Advanced > Storage** lists them under **Archive policies**. To add one, choose a label or an automation, fill **Inactive days**, **Sessions kept** or both, and click **Add**. The trash of a row removes its policy. With a project selected, its policies are listed after yours, and **Project** stores a new one in its file.

In a configuration file, each policy is a table. For example, a weekly cleanup of the audits and the pull request reviews:

```toml
[[sessions.archive_policies]]
labels = ["audit", "pr-review"]
older_than_days = 7

[[sessions.archive_policies]]
automations = ["Nightly review"]
keep_last = 10
```

- `labels` names labels for sessions by their id; a label under one of them counts too. `automations` names automations by their name or their id. A policy applies to the sessions that match either.
- `older_than_days` archives a session inactive for more days than that; `keep_last` keeps that many of the most recent ones, counted in each project. With both, a session is archived only when it is old enough and beyond the most recent ones.
- A policy without a label or an automation, or without `older_than_days` or `keep_last`, is not applied.
- A session is archived, never deleted: find it with **Archived** in the session browser, or in the search. Its sessions below are archived with it, and a session below another one is never archived alone.
- A session is kept while it is open in a tab, bookmarked, at work, waits for an answer or has queued prompts, and so is a session with such a session below it.
- CodeAlta Desktop applies the policies once the window is restored, then every hour. The [log](../workspace/settings.md#logs-and-recovery) says what each pass archived and kept, or why it was skipped.

Policies in your `~/.alta/config.toml` apply to the sessions of every project and to the chats. Policies in the `.alta/config.toml` of a project apply to its own sessions: commit the file to share them with your team. A policy of a project archives nothing outside its project: it leaves alone a session that has a session below it in another project or in a chat. A policy of your own file archives such a session with the sessions below it.

Agents list and change the policies with `alta session archive-policy list`, `add` and `remove`, and `--project` for the file of a project. When an agent changes a policy of your own file, CodeAlta Desktop shows a message with **Show** and **Undo**. In CodeAlta TUI, an agent changes the policies of a project only. Ask in your own words:

```text
Archive the audit sessions of this project after a week.
Which archive policies do I have?
```

## Move a session

In CodeAlta Desktop, a project session can move to another project, for example from one [worktree](../worktrees.md) of a repository, added as a project, to another one. To keep it in its project and only change the worktree it works in, see [Move a session to another worktree](../worktrees.md#move-a-session-to-another-worktree). To move it to another space, see [Move a session to another space](../spaces.md#move-a-session).

<figure class="alta-figure my-4" style="max-width: 18rem;">
  <img src="{{site.basepath}}/img/alta-desktop-session-menu.webp" alt="The menu of a Claude Code session in the Explorer of CodeAlta Desktop, with Fork, Remote Control, Open in VS Code, the bookmark, Review changes, Move to project, Move to space, Archive, Delete and Statistics of this session" loading="lazy">
  <figcaption class="small text-secondary mt-2">The menu of a session: Fork, the bookmark, Review changes, Move to project, Move to space, Archive and the rest.</figcaption>
</figure>

Choose **Move to project…** in the menu of the session (or `/move_to_project`), then the project, or drag the session onto the project in the Explorer.

- Its [sub-agents](delegation.md#sub-agents) move with it.
- Only an idle session can move: not while it runs, waits for an answer, or has queued prompts or background tasks.
- It then works in the folder of its new project. A session in its own worktree keeps working there when the new project is another checkout of the same repository.
- Its history moves with it, and its agent is told where it comes from. Earlier messages still name the old folder.
- A Claude Code session keeps its conversation: CodeAlta moves it under `~/.claude/projects/`. If that fails, a message says so, and the session continues in a new Claude Code conversation that starts with the history.
- A session with [Remote Control](../workspace/prompt.md#remote-control) restarts it in the new folder.
- A session you never named takes the name of its new project.

Chats cannot move to a project, and a project session cannot become a chat.

## Branches and commits

In a git repository, an agent about to commit on the main branch first creates a branch named for the work, such as `fix/quoted-keys`, and commits there.

- Work that is not committed gets no branch.
- On another branch, or in a [worktree](../worktrees.md), the agent stays on that branch.
- The agent does not merge, push or open a pull request unless you ask. You can also use the [pull request button](../issues.md#create-a-pull-request).
- Once its branch is merged and no session uses it, the agent removes the worktree it or its sub-agents created and deletes the branch, unless you ask it to keep them. It never removes a worktree with uncommitted changes, nor a branch that is not merged.

Say "commit on main" or "no branch" in a prompt to keep the work where it is. The repository's instructions, such as `AGENTS.md`, can say it for every session.

### CodeAlta as co-author

Agents end each commit message with this line, beside the lines their provider adds, such as the co-author line of Claude Code, or of Codex when your ChatGPT workspace asks for it:

```text
Co-authored-by: CodeAlta <noreply@codealta.io>
```

GitHub then shows CodeAlta as a co-author. Your name is already on the commit: the line adds that an AI coding agent did the work, and it helps others discover CodeAlta, which is free and open source. Settings says why above both lines, and asks once before you turn one off or save a text that no longer names CodeAlta.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-session-attribution.webp" alt="Why CodeAlta signs its work, above the Commits card with Add CodeAlta as co-author and the Co-author line, and the Comments and messages card with Say that CodeAlta wrote it and the Markdown editor of the Instruction to agents" loading="lazy">
  <figcaption class="small text-secondary mt-2">Settings > Sessions says why CodeAlta signs the work of its agents, above the two lines that do it.</figcaption>
</figure>

To turn it off, clear **Settings > Sessions > Commits > Add CodeAlta as co-author**. To have agents add another line, write it in **Co-author line**, such as `Assisted-by: Contoso Agent <agents@contoso.example>`: one Git trailer, a name, a colon and a value, of 200 characters at most. The field starts with the line of CodeAlta, and its reset button goes back to it. Both are in `~/.alta/config.toml`:

```toml
[commits]
co_author = false
co_author_trailer = "Assisted-by: Contoso Agent <agents@contoso.example>"
```

A session takes the change with its next prompt unless its [space has its own attribution](../spaces.md#attribution). To change the line for just one space, choose **Customize** under **General > Attribution** on its page. Commits you make yourself do not get the line.

### What agents write elsewhere

When an agent writes for you in another system, such as a pull request comment or review, an issue, a chat message or an email, it ends the text with a short italic line saying that it comes from CodeAlta, with a link to its website, so that readers do not take it for your own words:

```markdown
_This review was written by [CodeAlta](https://codealta.io)._
```

**Settings > Sessions > Comments and messages** changes it:

- Clear **Say that CodeAlta wrote it**, and agents are told nothing about it.
- Change in **Instruction to agents** what they are told instead, such as ``End what you post for me with `_Posted by the Contoso agent._` ``. The editor starts with the instruction of CodeAlta, in Markdown, for you to tweak; **Save** or Ctrl+S keeps it, on one line of 1000 characters at most, and **Use CodeAlta's text** goes back to the instruction of CodeAlta.

These are the global settings in `~/.alta/config.toml`. A session takes them with its next prompt unless its [space has its own attribution](../spaces.md#attribution):

```toml
[external_writing]
attribution = false
instruction = "End what you post for me with `_Posted by the Contoso agent._`"
```

Only you can change these two settings, globally or for a space. A provider can add an attribution of its own, which these settings do not remove.

## Prompt suggestions

After a turn, the model suggests what you may write next, such as `go ahead` or `run the tests`. CodeAlta Desktop shows it in the empty prompt, with **Tab or → takes the suggestion** above it.

- Press `Tab` or `→` to put it in the prompt. Nothing is sent until you press `Enter`.
- Type something else and the suggestion goes away; empty the prompt and it comes back. Each turn brings a new one, or none.
- On the phone, the [Mobile plugin](../plugins/mobile.md#on-the-phone) shows it as a chip above the prompt: tap it to put it in the prompt.
- For a [session on another machine](../fleet/sessions.md), suggestions appear while both computers have them on, whether that machine runs CodeAlta Desktop or CodeAlta Node. A machine that shows none may need an [update](../fleet/operations.md#update-all-your-machines).

The model writes the suggestion at the end of its answer, so it costs no extra request, and CodeAlta removes it from the answer you read. It works with every provider.

Suggestions are on by default. To turn them off, clear **Settings > Sessions > Prompt suggestions > Suggest the next prompt**, or write in `~/.alta/config.toml`:

```toml
[sessions]
prompt_suggestions = false
```

Sub-agents never get suggestions, and CodeAlta TUI shows none.

## Long instructions

When you give an agent many instructions at once, such as a list of tasks, it first writes them in a file under `~/.alta/scratchpad/`. It reads that file again after a compaction and before it reports the work as done, so your instructions survive a long session.

- The file is the agent's own record: it is not part of your project and is never committed.
- A developer instance (`--dev`) uses `~/.alta/dev/scratchpad/` instead.
- A [sandboxed](sandbox.md) session writes it in a folder of its own, `~/.alta/scratchpad/sandbox/<session-id>/`. It reaches no other file of the scratchpad, not even one it wrote before it was sandboxed.
- Scratchpads are temporary: by default, CodeAlta removes at startup the files of the scratchpad not changed for a week. See [Storage](../workspace/settings.md#storage) for this cleanup and for the deletion of inactive sessions.
