---
title: The Prompt and the Timeline
---

# The Prompt and the Timeline

The prompt is where you write to a session; the timeline above it shows what the session does. For starting, steering, compacting and forking sessions, see [Sessions](../sessions/readme.md).

## Send and queue

{{ alta_shot "alta-desktop-prompt.webp" "alta-prompt.png" "The prompt of CodeAlta Desktop: status, Workspace and MCP chips above the editor; Agent chip, context ring, prompt-cache timer, ⋯ menu, microphone and Send below" "The inline prompt editor keeps model controls, context usage, queue state, and send actions close to your draft." }}

| Key | Action |
| --- | --- |
| `Enter` | Send; while the session works, add the prompt to its queue |
| `Shift+Enter` | New line |
| `Ctrl+Enter` (`Cmd+Enter` on macOS) | **Send now**: steer the running turn (CodeAlta TUI: `Ctrl+Enter`) |
| `F8` | Stop the running turn |
| `F6` | Open the larger prompt editor; `Esc` or `Ctrl+Enter` closes it and keeps the draft |
| `F10` | Clear the queue |
| `Alt+=` (`Ctrl+Alt+=` on macOS) | Write or edit an [equation](#equations) (CodeAlta Desktop) |
| `Ctrl+M` | Insert a [model or agent prompt reference](#insert-a-model-or-agent-prompt) (CodeAlta Desktop) |
| `Ctrl+Shift+S` | Open the [Prompt Snippets](../snippets.md) popup; `Ctrl+1`–`Ctrl+9` inserts a snippet and `Ctrl+Shift+1`–`Ctrl+Shift+9` opens the confirmation bar to save the selection as one (CodeAlta Desktop) |

The empty prompt in CodeAlta Desktop shows its shortcuts. Use `?` for help, `/` for commands and `!` for a [shell command](#shell-commands). At the start of a word, `@` links a project file and `#` inserts [a reference](#insert-a-reference) to an issue, task, plan or session. `Ctrl+M` opens the model and agent prompt picker, and `Ctrl+Shift+S` opens [Prompt Snippets](../snippets.md).

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-prompt-hints.webp" alt="An empty prompt of CodeAlta Desktop: Ask CodeAlta to work on this project, then ? help, / commands, ! shell, @ file, # reference, Ctrl+M model/agent, Ctrl+Shift+S snippets" loading="lazy">
  <figcaption class="small text-secondary mt-2">An empty prompt lists its shortcuts: <code>?</code>, <code>/</code>, <code>!</code>, <code>@</code>, <code>#</code>, <code>Ctrl+M</code> and <code>Ctrl+Shift+S</code>.</figcaption>
</figure>

Queued prompts can be edited, repeated, sent at once to steer, or deleted. When a provider cannot steer a running turn, the prompt waits for the next turn. See [Busy sessions and queues](../sessions/readme.md#busy-sessions-and-queues).

### Quote selected text

In CodeAlta Desktop, select a passage in one of your prompts or a finished answer in the timeline.

- Choose **Quote** on the floating bar, or right-click and choose **Quote selection**. The passage goes at the end of your draft as a Markdown blockquote. The cursor moves to the blank line below it, ready for your reply. You can quote several passages in the same prompt.
- Choose **Copy Markdown** to copy the passage with formatting such as links, lists, tables, code blocks and equations. You can still copy when the prompt is unavailable, including in archived or read-only sessions.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-quote-selection.webp" alt="A finished assistant answer in CodeAlta Desktop with the last sentence selected and the floating Quote and Copy Markdown bar right below it" loading="lazy">
  <figcaption class="small text-secondary mt-2">Select any passage in the timeline to quote it into your prompt or copy it as Markdown.</figcaption>
</figure>

### Side questions

In CodeAlta Desktop, ask about a session without interrupting it or adding anything to its conversation.

- Click the speech bubbles beside the microphone or in a question form, or type `/ask` followed by your question and press `Enter`.
- Select text in the timeline or a side answer, right-click and choose **Ask a question**. The new thread quotes the selection. You can do this while a question or permission request waits for your answer.
- Use **Follow up…** for another question in the same thread, or **New thread** for a fresh look at the session. Write Markdown and press `Shift+Enter` for a new line. Send with `Enter` or `Ctrl+Enter` (`Cmd+Enter` on macOS). Click **Stop** to stop a running answer without closing the panel, or press `Esc` to stop and close it. Drag the top edge to resize the panel, and click the bubbles or send `/ask` alone to see recent threads.
- **Continue in a fork** opens the thread in its own tab under the original session. Closing the tab archives it. Choose **Make independent** in its session menu to keep it open as an ordinary fork that can edit files.

With API providers, Claude Code and Codex CLI, a thread is a read-only fork of the conversation when you asked, including a note about any turn in progress. It can inspect files, search and run shell commands. It survives a restart. **Delete thread** removes it. Archiving or deleting the original session removes its hidden threads. At startup, CodeAlta removes threads unopened for more than seven days.

Other providers that support side questions answer without tools. Those threads stay in this window only unless you continue in a fork. Standalone questions are unavailable for confidential sessions.

### Shell commands

In CodeAlta Desktop, a prompt that starts with `!` runs a command in the folder of the session, as in a terminal, and gives its output to the agent with your next message. In the prompt of a new session, it runs in the folder of the project, and its output goes with the prompt that starts the session.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-shell-mode.webp" alt="The prompt of a session in shell mode: an orange frame with ! before the command git log --oneline -5, the status line Shell command, Enter runs it, Backspace on an empty line returns to the prompt, and an orange Run button" loading="lazy">
  <figcaption class="small text-secondary mt-2">Typed at the start of the prompt, <code>!</code> turns it into a shell command.</figcaption>
</figure>

- Type `!` at the start of an empty prompt: the `!` goes, and the prompt, framed in orange, takes a command. Press `Enter` to run it. `Backspace` in the empty prompt gives the normal prompt back. **Shell command** (`/shell`) in the commands does the same.
- The command runs in the shell of the agent's commands (PowerShell on Windows, your shell elsewhere), in the folder or worktree of the session, with the variables of its commands. It is yours: no permission is asked, and the [sandbox](../sessions/sandbox.md) of the session does not apply.
- A panel above the prompt shows the output as it comes, then the exit code and the time it took. **Stop** ends a command; closing the panel (`Esc`) does not, and the tab of a session whose command runs stays in its window.
- Once the command ended, its output is attached to the prompt (`$ git status`), for the agent to read with your next message: remove the attachment, or click **In the prompt** in the panel, to keep it out. The agent gets at most the first 10,000 and the last 20,000 characters.
- Once the prompt has commands, a **!** button after the Workspace chip, above the prompt, counts them, and a spinner shows one that runs: click it for the list, with how each ended. Copy a command or its output, paste it in a [terminal](code.md#terminals), run it again or remove it. In shell mode, `Alt+↑` brings back the commands run before.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-shell-command.webp" alt="The panel of a shell command over the timeline: git log --oneline -5 with its output in a terminal, Exit code 0, In the prompt and the buttons to paste it in a terminal, run it again and remove it; below, the prompt with the attachment $ git log --oneline -5 and the ! button with the count of the commands" loading="lazy">
  <figcaption class="small text-secondary mt-2">The output of a command, attached to the next prompt once it ended.</figcaption>
</figure>

The commands stay in the window until it closes.

## Above the editor

In CodeAlta Desktop, the line above the editor shows:

- **The status**: **Prompt ready**, or **Thinking · 4m 13s**, and the count of background tasks (click it to see or stop them). **N provider errors** opens the settings of failing providers.
- **The Workspace chip**: the project, the worktree (in turquoise) or branch, and the lines changed since the last commit (click them for the [changes](git.md#changes)), with buttons for the [code editor](code.md#code-editor) and a [terminal](code.md#terminals). Before a session starts, it chooses **Project folder** or **Worktree**: a new one with its base branch, or an [existing one](../worktrees.md#start-in-an-existing-worktree). Before the session starts, the code editor and terminal buttons open where it will work: the folder of the project, the worktree it joins, or the new worktree, which git makes first.
- **The browser button**: a split globe button to open or focus the [browser of the session](../browser.md#open-the-browser-of-a-session-yourself) (showing a status dot while open), with a dropdown arrow to launch or switch among available browsers without changing Settings.
- **The MCP servers**: their status; click it to see the [servers and tools of the session](../plugins/mcp.md#servers-and-tools-of-a-session).

Click the project or the branch for the **Workspace** popover: switch the branch, copy the path or open it in your [external editor](code.md#external-editor) or file manager, copy the name of the branch, fetch and pull, **View changes**, **View history** (see [Git](git.md)), **Pull request** (asks the session for one), **Open editor** and **Open terminal**.

<figure class="alta-figure my-4" style="max-width: 36rem;">
  <img src="{{site.basepath}}/img/alta-desktop-workspace-popover.webp" alt="The Workspace popover above the prompt of a session in a worktree: project, worktree, branch, changes and path with buttons to copy it and open it in Visual Studio Code and the file manager, then View changes, Pull request, Open editor and Open terminal" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Workspace popover of a session in a worktree: where it works, its changes, and what to do with them.</figcaption>
</figure>

## Below the editor

- **The Agent chip**, on the left: the agent prompt, the provider and model, the reasoning effort, a shield for the [permission mode](#permission-modes), and an eye when [review before commit](../reviews.md#review-before-commit) is on. Click it to change them (see [Agent and model](#agent-and-model)).
- On the right: the sub-agents at work (click to open or [stop them](../sessions/delegation.md#stopping-sub-agents)), the selected provider's usage gauges (click for [Provider usage](../model-providers/readme.md#subscription-usage)), the context ring with the tokens used and the window size (click for [context usage](#context-usage)), the prompt cache timer, a warning when the sign-in of the provider ends soon, the **⋯** menu, Stop, the [microphone](../speech.md) and Send.

The **⋯** menu holds **Session info** (a report of the session for troubleshooting or handoff), **Reminders**, [Attachments…](#attachments-of-a-session), [Remote Control](#remote-control), **Compact the conversation**, **Archive**, **Expand prompt editor**, **Insert equation**, **Insert model or agent prompt**, **New artifact**, **N active providers** and, while the session works, **Steer the running turn** and **Enqueue for the next turn**. A number or a dot on **⋯** says something inside needs you.

<figure class="alta-figure my-4" style="max-width: 30rem;">
  <img src="{{site.basepath}}/img/alta-desktop-more-menu.webp" alt="The ⋯ menu of the prompt: Session info, Reminders, Attachments, Remote Control, Compact the conversation, Archive, Expand prompt editor, Insert equation, New artifact and the providers" loading="lazy">
  <figcaption class="small text-secondary mt-2">The ⋯ menu holds what is used less often.</figcaption>
</figure>

**Prompt cache.** For Claude Code, the Anthropic API, the Claude models of Copilot, the OpenAI API and Codex, a timer such as **37m** says how long the provider keeps the conversation in its cache: a message sent before then costs a fraction of the input price. It turns yellow in its last three minutes, then reads **expired**. Claude Code keeps the cache one hour, the Anthropic API and Copilot five minutes (one hour with that setting), the OpenAI API and Codex 30 minutes. See [Prompt caching](../model-providers/readme.md#prompt-caching).

**Sign-in.** A claude.ai sign-in of Claude Code ends after some weeks, and the turns of the provider fail until you sign in again. In its last week a warning such as **⚠ 3d** follows the prompt cache timer, red in its last day and once it ended; its tooltip says when. With three days left, the session also says it once, with the command that signs the provider in again. An API key or a token has no such end, and nothing is shown.

## Agent and model

In CodeAlta Desktop, the **Agent** chip opens one picker for the agent prompt, the provider, the model, the reasoning effort, the permission mode and review before commit.

<figure class="alta-figure my-4" style="max-width: 38rem;">
  <img src="{{site.basepath}}/img/alta-desktop-session-config.webp" alt="The picker of the Agent chip: the agent prompt, provider, model, reasoning effort, Permissions and Review before commit" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Agent chip: agent prompt, provider, model, reasoning effort, permission mode and review before commit.</figcaption>
</figure>

- **Agent prompt**: built-in prompts, then yours and the project's (see [Agent Prompts](../prompts.md)). A new session starts with the agent prompt of its [space](../spaces.md), **Default** unless you changed it; a prompt you pick, such as **Plan**, is for that session only.
- **Provider**: type part of a name, key or type in the search box and press `Enter`. The [favorite providers](../model-providers/readme.md) of **Settings > Providers** come first, then the others, each group by name; each provider shows its logo, and its key and type beside its name when they say more.
- **Model**: type part of a name or id in the search box and press `Enter`. The models are in the order of the provider. When its **Model order** sorts them by name, the latest version of each model family comes first, such as Gemini 4 Argon and Gemini 3.8 Flash, and the older versions come after **Other models**; both parts keep the models of each vendor together and list the highest version first. [Model tiers](../model-tiers.md) come first, with the model each gives now, then [Adaptive](../model-tiers.md#adaptive) and its levels, where CodeAlta runs each turn on the models of a level and has its changes reviewed. **Settings > Models** sets how many models the list shows.

  The models are read again when you open the list and they are more than two minutes old; the button in its search box reads them now. A server that adds or drops models while CodeAlta runs, such as llama.cpp or a server of your own, needs no **Test provider**. When a read fails, the list keeps the models it had.

  A model the provider no longer lists shows **Not offered** with a warning, on the chip and in the list. **Send** then reads the models of the provider again, unless they were read in the last ten seconds: the prompt goes if the provider lists the model, otherwise the picker opens to choose another one, and the status line says whether the model is not offered or the models could not be read. A run that fails because its provider no longer has the model has them read again the same way, and the chip shows the result when the run ends. A model shows **Unverified** while its provider lists no model yet.
- **Reasoning effort**: the efforts of the model. For Claude Code, Copilot and the Anthropic API, a model that lists none has none. With other providers, an effort the model does not list is marked **Unverified**.
- **Model options**, for a model whose provider offers some, such as **Context** and **Fast** for Cursor's models: a list or a switch under the reasoning effort. An option belongs to the model: it applies to every session of the provider that uses this model.
- **Review before commit**: **On**, **Off**, or **Default** (the setting of **Settings > Sessions**). See [Review before commit](../reviews.md#review-before-commit).
- **Sandbox**: a profile, **Off**, or **Default** (what the settings choose for this provider, project or space). A small mark on the chip shows a sandboxed session. See [Sandbox](../sessions/sandbox.md).
- **More options**, at the end of the picker: options that are rarely changed. **Sub-sessions**, on by default, lets the agent [delegate](../sessions/delegation.md) to sessions of its own; off, it does all the work itself, is not told about sub-agents and has no tool to start them. A change applies from the next prompt.

  **Fast mode**, for a model that has one (the models Claude Code marks as supporting it, the Claude models that have one on the Anthropic API, the supported models of the OpenAI API, and the Codex models that offer it), runs the model faster at a higher price per token. A colored ⚡ before the model name on the chip shows it; a dimmed ⚡ says the provider served the last turn at standard speed, for example after a rate limit or without usage credits left. Codex does not say which speed ran a turn.

  Until you use the switch, it shows what the provider does: off for Claude Code and the Anthropic API, the [`service_tier`](../model-providers/setup.md#fast-routing) of the Codex provider, and for the OpenAI API the default tier of your project, once a response names it. Fast and standard speed do not share the prompt cache of Anthropic: turning fast mode on in the middle of a conversation reads it again, at the fast price.

  **Context size**, for a model that offers several, sets the [input limit](../model-providers/readme.md#context-and-compaction) of the session. The section opens by itself when an option is not its default, and a struck-through mark on the chip shows a session without sub-sessions.

<figure class="alta-figure my-4" style="max-width: 24rem;">
  <img src="{{site.basepath}}/img/alta-desktop-provider-search.webp" alt="The provider list of the picker of CodeAlta Desktop: a search box, the favorite providers first, then the other providers by name, each with its logo, key and type" loading="lazy">
  <figcaption class="small text-secondary mt-2">The favorite providers come first in the provider list.</figcaption>
</figure>

<figure class="alta-figure my-4" style="max-width: 24rem;">
  <img src="{{site.basepath}}/img/alta-desktop-model-search.webp" alt="The model list of the picker of CodeAlta Desktop: the Complex, Standard and Quick tiers and Adaptive at the top, then the models filtered by a search box" loading="lazy">
  <figcaption class="small text-secondary mt-2">Type in the search box of the model list to find a model.</figcaption>
</figure>

The picker of a new session has the same rows, except the model options: the session starts with your choices, and the next new session of the project starts from them, except **More options**, which are for that session only.

Agents use the same choices: `alta session choices <session-id>` lists the models, efforts, agent prompts, permission modes and sandboxes of a session, and `alta session send` and `alta session queue` take `--model`, `--reasoning`, `--prompt-id`, `--permission-mode` and `--sandbox`.

<figure class="my-4">
  <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-system-prompt-and-user-prompt.png" alt="CodeAlta timeline showing system prompt details and an agent prompt" loading="lazy">
  <figcaption class="small text-secondary mt-2">Prompt and system-prompt details are visible in the timeline, including the selected agent prompt and source path, so you can review what context was sent.</figcaption>
</figure>

## Permission modes

The **Permissions** row of the picker sets what the session asks before it acts. The shield on the chip is green for **Ask first**, blue for **Accept edits**, **Assisted Permissions** and **Auto**, yellow for the modes that ask nothing.

| Mode | What the session does |
| --- | --- |
| **Ask first** | Asks before it runs a command or changes a file |
| **Accept edits** | Changes files without asking; asks before commands |
| **Assisted Permissions** (Copilot SDK only) | Copilot reviews actions and asks you when unsure. Its approvals are identified in the session. |
| **Bypass permissions** | Runs commands and changes files without asking |
| **Auto** (Claude Code only) | Claude Code decides for each request |
| **Don't ask** (Claude Code only) | Runs what Claude Code's own settings allow and refuses the rest |

The [policy of your organization](../model-providers/setup.md#policy-of-your-organization) can turn off bypass or assisted decisions. Disabled modes are not offered.

- **Default** is the mode of the provider, or else that of **Settings > Permissions** (see [Tool permissions](settings.md#tool-permissions)).
- A mode applies at once, also to a running turn and to a request that waits. It stays with the session until you switch provider.
- With **Auto** and **Don't ask**, what the agent changes and runs goes through Claude Code's own tools: [scripts](../sessions/code-mode.md) cannot do it for them.
- An agent sets the mode of a session it creates with `alta session create --permission-mode <mode>` (`default`, `acceptEdits`, `bypassPermissions`, `assisted` for Copilot SDK, or `auto` and `dontAsk` for Claude Code), never one that asks less than its own.

## Attachments

{{ alta_shot "alta-desktop-file-selection.webp" "alta-file-selection.gif" "File picker for attaching project files to a prompt" "The <code>@</code> picker searches project files and folders, then inserts accepted entries as structured prompt attachments." }}

Type `@` in the prompt to search the files and folders of the project. An accepted entry becomes a Markdown link and is sent as an attachment. You can also type references, with an optional line range:

```text
@src/CodeAlta.Tui/Program.cs
@"src/path with spaces/file.cs":10-40
```

`Esc` closes the picker for that `@`; put the caret right after it and press `Ctrl+Space` to open it again. The `#` picker works the same way. Only a typed `@` or `#` opens a picker by itself: a path or a number that arrives by pasting, by taking a suggestion or by putting the caret after it stays plain text, and `Ctrl+Space` opens the picker there. `Ctrl+E` or `/edit` opens the same picker to edit a file in the [code editor](code.md#code-editor).

> [!NOTE]
> Attach only what the task needs: focused context is easier to review and compacts less often.

### Insert a reference

In CodeAlta Desktop, type `#` at the start of a word to insert a reference. One list mixes the [issues](../plugins/git.md#issue-picker) of its repository, its [tasks and plans](../work-items.md), and sessions, the most recently changed first. Type a number, a [short id](../work-items.md#short-ids) or words to filter, then press `Enter` or click to insert:

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-reference-picker.webp" alt="The Insert a reference window over a markdig session: a search field, the Issues, Tasks, Plans and Sessions toggles with their counts and keys, and a list mixing pull requests, issues, a task and sessions, the most recent first" loading="lazy">
  <figcaption class="small text-secondary mt-2">The <code>#</code> picker of a markdig session, with the sessions shown too (<code>Ctrl+4</code>).</figcaption>
</figure>


{.table}
| Kind | Inserted as | In a message |
| --- | --- | --- |
| Issue or pull request | `[#18](https://github.com/org/repo/issues/18)` | a link to its page |
| Task | its short id, `p53b`, between backticks | a [chip](../work-items.md#short-ids) that shows and opens the task |
| Plan | a link to its file in the project's [plans folder](../work-items.md#files) (`.alta/plans/` by default), named by its title | a link to its file |
| Session | `[Review the parser](session:<id>)` | a [chip](../sessions/readme.md#links-in-messages) that opens the session |

The buttons above the list show or hide each kind: **Issues** (`Ctrl+1`), **Tasks** (`Ctrl+2`), **Plans** (`Ctrl+3`) and **Sessions** (`Ctrl+4`; `Cmd` on macOS). The sessions are hidden at first. With `Shift`, or `Alt`+click, a kind is shown alone. What you choose stays for the next `#` of that prompt. **Include closed** (`Ctrl+I`) shows or hides closed issues, done tasks and plans.

When **Sessions** is on, the selector next to it changes only the sessions listed. **This repository** includes the parent and sibling projects but never other projects whose sessions write only their own folder. It is the default in a monorepo; a folder-isolated or standalone project starts at **This project** instead. Choose **This Space** for sessions and chats in the current Space, or **All projects** to include other Spaces. A label beside the title names a session’s other project or marks it as a chat.

### Insert a model or agent prompt

In CodeAlta Desktop, press `Ctrl+M` or choose **Insert model or agent prompt** in the **⋯** menu. The picker also works in the expanded editor, including when you edit a queued prompt.

Choose a model to insert `` `provider:model@effort` `` or `` `provider:model` ``, or an agent prompt to insert `` `agent:plan` ``, for example. The reference replaces the selection or goes at the caret. Use it to tell the agent which model or prompt to use for a sub-session. It leaves the current session’s choices alone.

- The last three combinations still available appear first. Press `Enter` to reuse the first one. Favorite providers come before other enabled providers, followed by agent prompts.
- Search by name or id. Type `codex:` to show one provider, `@hi` to select an effort by prefix, or `agent:` to find an agent prompt.
- Move with `↑` and `↓`. Choose a reasoning effort from the dropdown or cycle with `Tab` and `Shift+Tab`. When the search is empty, `←` and `→` also cycle efforts.
- The picker reuses your last available choice for that provider and model. Otherwise it tries the provider’s configured effort, then `high`, then the model’s default. **No suffix** omits the effort; `none` explicitly inserts `@none`.
- `Ctrl+1` and `Ctrl+2` (`⌘1` and `⌘2` on macOS) show or hide **Models** and **Agent prompts**. `Ctrl+M` cycles through models, agent prompts and both.
- Press `Enter` to insert or `Esc` to return to the prompt without changing it.

<figure class="alta-figure my-4" style="max-width: 48rem;">
  <img src="{{site.basepath}}/img/alta-desktop-model-reference-picker.webp" alt="The Insert a model or an agent prompt window of CodeAlta Desktop filtered to codex, listing Codex models with reasoning effort dropdowns and a preview of codex:gpt-6.3-astra@high in the footer" loading="lazy">
  <figcaption class="small text-secondary mt-2">The <code>Ctrl+M</code> picker filters enabled models and agent prompts, picks a reasoning effort inline, and previews the reference it will insert.</figcaption>
</figure>

## Equations

CodeAlta Desktop shows LaTeX math in messages and documents: `$…$` or `\(…\)` in a line of text, `$$…$$`, `\[…\]` or a `math` code block on lines of their own, and the `equation` and `align` environments. Chemistry is written `\ce{2H2 + O2 -> 2H2O}`. A price such as `$5 and $10` stays text. A formula that cannot be read shows its LaTeX in red, with the reason under the pointer.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-math-message.webp" alt="An answer in the timeline of CodeAlta Desktop with a displayed fraction, inline formulas, the formation of water written in chemistry, and a footnote at the end" loading="lazy">
  <figcaption class="small text-secondary mt-2">An answer with formulas, a chemical equation and a footnote, drawn as the model writes them.</figcaption>
</figure>

- **Copy and source**: a selection that holds formulas copies their LaTeX. A displayed equation has **LaTeX** and **MathML** buttons under the pointer (MathML pastes into Word as an equation), and **Source**, which shows its LaTeX in its place; a diagram has **Source** too, and an expand button that opens it in a window where it can be zoomed, copied as a picture or as SVG and read as text (see [Code editor](code.md)).
- **In the prompt** and in the Markdown files of the [code editor](code.md#code-editor): formulas are colored as you type, and the one that holds the caret is drawn above it. Its **✎** button opens it in the equation editor.
- **Equation editor**: `Alt+=` (`Ctrl+Alt+=` on macOS), `/equation` or **Insert equation** in the **⋯** menu. Type the formula as it looks (`/` makes a fraction, `^` a superscript, `sqrt` a root, `alpha` a Greek letter) or open its keyboard of symbols; its LaTeX is kept below it, and can be edited there. Choose **Inline** or **Display**, then **Insert** (`Ctrl+Enter`). With the caret in a formula, the editor opens on it and **Replace** writes it back.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-math-editor.webp" alt="A Markdown file as text in the code editor of CodeAlta Desktop: its formulas colored, and the Maxwell equations that hold the caret drawn above them with the edit button" loading="lazy">
  <figcaption class="small text-secondary mt-2">A Markdown file in the code editor: the formulas are colored, and the one that holds the caret is drawn above it as you type.</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-equation-editor.webp" alt="The Edit equation window of CodeAlta Desktop over a session: the formula drawn in its field, its LaTeX below, Inline or Display, and Replace; in the prompt below, the formula is colored and drawn above the caret with its edit button" loading="lazy">
  <figcaption class="small text-secondary mt-2">The equation editor opened with <code>Alt+=</code> on a formula of the prompt, which is drawn above the caret as it is written.</figcaption>
</figure>

Footnotes are written `[^1]` with their note `[^1]: The source.`, or `^[a note]` in the text: the number goes to the note, and **↩** back.

CodeAlta TUI shows formulas and footnotes as written.

## Charts

CodeAlta Desktop draws a chart of data from a `vega-lite` code block (or `vegalite`) that holds a [Vega-Lite](https://vega.github.io/vega-lite/) spec in JSON, in messages, Code Mode cards, the Markdown page of the [code editor](code.md#previews) and plugins. Ask for a chart of your data, and the agent writes the block:

````markdown
```vega-lite
{
  "data": { "url": "out/results.csv" },
  "mark": "bar",
  "encoding": { "x": { "field": "test", "type": "nominal" }, "y": { "field": "ms", "type": "quantitative" } }
}
```
````

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-chart-message.webp" alt="An answer in the timeline of CodeAlta Desktop with a bar chart of the tests passed per project, stacked by suite with a legend, drawn in the colors of the window from a CSV file of the project, and a sentence of what it shows" loading="lazy">
  <figcaption class="small text-secondary mt-2">An answer with a chart of a CSV file of the project.</figcaption>
</figure>

- **Data**: in the spec (`"values"`), or a CSV, TSV or JSON file of the project named by `"url"`. In a message, its path starts from the folder the session works in; in a Markdown file, from the folder of the file. The file must be inside that folder or project, 4 MB at most; a path with `..`, a full path and an address of the web are refused. A chart reads its file again when it is shown again a few seconds later, and is drawn again if the file changed.
- **Look**: the font and colors of the window, drawn again when the theme changes; a `"config"` in the spec overrides them.
- **Source and copy**: as a diagram, a chart has **Source** under the pointer and an expand button that opens it in a window, where it is copied as a picture (PNG), as SVG or as its spec.
- **Safety**: a chart is data only. It reads nothing from the web, loads no image, follows no link and runs no code; a spec that takes too long to draw is stopped, and one that would make more than a chart shows (millions of rows, ticks or values) is refused. A block that cannot be drawn stays code, with the reason under it.

CodeAlta TUI shows the spec as code.

## Remote Control

A Claude Code session can be followed and driven from claude.ai or the Claude app on your phone. Turn it on with **Remote Control** in the **⋯** menu of the prompt or in the menu of the session. Its icon is green when on and red when failed. Its popover has the link of the session, a QR code for your phone, and **Turn off**.

<figure class="alta-figure my-4" style="max-width: 36rem;">
  <img src="{{site.basepath}}/img/alta-desktop-remote-control.webp" alt="The popover of Remote Control, opened from the ⋯ menu of the prompt: Remote Control is off, the popover explains how to follow a Claude Code session and offers Turn on" loading="lazy">
  <figcaption class="small text-secondary mt-2">Remote Control, in the <strong>⋯</strong> menu of the prompt, is off until you turn it on for the session.</figcaption>
</figure>

While it is on, a prompt sent from claude.ai runs as yours, a permission request is asked on both sides (the first answer wins), and stopping there stops the session; questions of the agent are asked in CodeAlta only. If Claude Code stops, your next prompt or **Try again** connects again.

To have Claude Code run a session on Anthropic's machines rather than on this computer, see [Run in the cloud](../sessions/claude-code.md#run-in-the-cloud).

Remote Control needs Claude Code signed in with your claude.ai account, not an API key. Closing CodeAlta ends it, and the session stays offline in claude.ai until you archive it there. **Settings > General > Startup and closing** can turn it back on at startup.

## Timeline

{{ alta_shot "alta-desktop-modified-files.webp" "alta-modified-files.png" "Diff of a modified file opened from the timeline" "Modified-file cards summarize changed files and diff totals. Open a file to read its diff." }}

The timeline shows:

- messages in Markdown; in CodeAlta Desktop a code block has a copy button, a block of a shell a button that [pastes its commands in a terminal](code.md#commands-from-a-message), a `mermaid` block is drawn as a diagram (or stays code, with the reason, when it cannot be read), and [formulas and footnotes](#equations) are drawn. A picture on disk that a message shows (`![chart](out/chart.png)`, a PNG, JPEG, GIF, WebP or BMP file) is drawn in the message: click it to open it in a window with **Copy image**, its path with **Copy path**, and a button that shows the file in its folder. `Ctrl`+click (`Cmd`+click on macOS) opens the file in the code editor;
- reasoning and status messages;
- [tool calls](#tool-calls) as compact tiles;
- the modified-files card, with the lines added and removed per file and their diffs;
- statistics cards: timing, tools, usage and plugin details.

| Key | Action |
| --- | --- |
| `F3` / `F4` | Previous / next message |
| `Ctrl+F3` / `Ctrl+F4` | First message / back to the bottom |
| `Ctrl+F` (`Cmd+F` on macOS) | [Find in the session](../search.md#find-in-a-session), with every match marked and counted (desktop) |
| Arrows, `Page Up`, `Page Down`, `Home`, `End` | Scroll, after a click in the timeline (desktop) |

On Desktop and on your phone, the timeline formats your prompts as Markdown but shows tags and type arguments such as `<EditForm>` and `List<T>` as text. Use a code block to keep indentation and spacing.

CodeAlta Desktop opens a session on its latest messages; earlier turns load as you scroll up. **Load all messages**, at the top, loads them all; **Stop** keeps what was loaded.

A very long message shows its start, with a line that says the rest is too long to show there: **Show the whole message** reads the rest. The message's **Copy** button reads the whole message without expanding it, including in a remote session. If the message cannot be read or the clipboard refuses it, the row says why and how to retry; it never silently copies only the visible start. The failure code is recorded in **Logs**, without the message or clipboard contents.

### Focused timeline

In CodeAlta Desktop, the work between two messages (reasoning, tool calls, jobs) takes one line, with the latest thought of the model and counts of thoughts, calls, failures, lines changed and time. While the agent works, it shows the last three steps. Images the model read show under it as thumbnails. Click the line to unfold it. **Settings > Appearance** turns off **Focused timeline** and **Images under folded lines**.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-focused-timeline.webp" alt="A CodeAlta session in CodeAlta Desktop: the work of each turn folded into one line under the latest thought of the model, with its counts and duration, between the prompts and the answers; the work that goes on shows its last three tool calls under its line" loading="lazy">
  <figcaption class="small text-secondary mt-2">The work between two messages takes one line; the work that goes on shows its last steps.</figcaption>
</figure>

### Attachments of a session

In CodeAlta Desktop, **Attachments…** in the menu of a session, or in **⋯** under the prompt (or the command **Session Attachments**), opens a window with every attachment of the session: the images and files you attached to its prompts and the images tools showed the model, such as screenshots. They are grouped by day, newest first; **Pasted**, **From tools** and **Files** narrow them, and the search finds a title or the name of a tool. The slider in the bar, `Ctrl`+`+` and `Ctrl`+`−` (`Cmd` on macOS) or `Ctrl` with the wheel change the size of the tiles, which the window keeps. A session of a machine of the [fleet](../fleet/readme.md) lists its attachments too; the window shows at most the 2,000 newest.

Click an image to see it larger: the arrow keys go to the other images shown, and **Go to message** closes the window and scrolls the timeline to the message or tool result that holds it, opening the folded work if needed. Click a file for **Go to message** and, for a session of this computer, **Reveal in Finder** (**Reveal in File Explorer** on Windows), which shows the copy CodeAlta keeps. Agents list the same attachments with `alta session attachments <session-id>`.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-session-attachments.webp" alt="The Attachments window of a session in CodeAlta Desktop: a search field, the filters All 19, Pasted 5, From tools 12 and Files 2, the slider of the size of the tiles, and under the day Tuesday, December 15, 2026 a grid of screenshots of CodeAlta that a tool read, each named by its file, two attached text files and a pasted picture" loading="lazy">
  <figcaption class="small text-secondary mt-2">The attachments of a session, newest first by day, with the slider of the size of the tiles.</figcaption>
</figure>

### Entry appearance

**Settings > Appearance > Entry appearance** (off by default) dims the entries you read less: its preset shows intermediate answers and tool calls at 70%, and reasoning, system prompts, status and plugin cards at 50%, at full strength under the pointer. Errors and requests that need you are never dimmed. **Customize** sets the opacity, tint, border and shadow of each entry type; **Reset all** restores the preset.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-entry-appearance.webp" alt="The Entry appearance window of CodeAlta Desktop: the settings of the intermediate answers and a preview of their two states" loading="lazy">
  <figcaption class="small text-secondary mt-2">Each type of entry has its own opacity, tint, border and shadow, with a preview of both states.</figcaption>
</figure>

### Conversation width

In CodeAlta Desktop, drag an edge of the prompt to narrow or widen the conversation, which stays centered; double-click it for the whole width. The width, 75% by default, is the same for every session (**Settings > Appearance > Width of the conversation**). An agent you ask ("show this conversation at 70%") changes its own session only.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-conversation-width.webp" alt="A session whose timeline and prompt take 70% of the width, centered" loading="lazy">
  <figcaption class="small text-secondary mt-2">A conversation at 70% of the width: the timeline and the prompt stay centered.</figcaption>
</figure>

## Tool calls

{{ alta_shot "alta-desktop-tool-details.webp" "alta-tool-input-output-dialog.png" "Details of a tool call opened from the timeline" "Open a tool call to follow a command while it runs, or to read the file or the diff it worked on." }}

A tool call has one tile showing the tool, what it works on, its state and its output; a running command shows its last line. In CodeAlta Desktop, click a tile to open the call, which follows it while it runs:

- **a command**: its command line and a terminal with its output;
- **a file read**: its lines, numbered and colored;
- **an edit**: the diff, with a tab per file for a patch;
- **a search**: its matches by file; **another tool**: its arguments and result.

The line under the title gives the duration, the exit code and the lines changed. **Details** shows the raw arguments and result. In CodeAlta TUI, a tile opens a dialog with the details and output.

The agent gets a bounded part of a long result, which stays in every later request:

- **a command** that prints more than 30,000 characters: the start and the end of its output, and the path of a file of the session that holds all of it, for the agent to read;
- **a file read**: lines cut at 2,000 characters, and at most 40,000 characters, with the line to read on from; a read of lines the agent already has, of a file unchanged since, gets a short note that points to that earlier read, until the conversation is compacted;
- **a search**: matching lines cut at 500 characters around the match, and at most 30,000 characters.

The window of a command still shows you its whole output.

## System prompts

The timeline has a line for the system prompt of the session, and one each time it changes, with the agent prompt, its size in tokens and the lines changed. In CodeAlta Desktop, click it: **Changes** compares it with the one before, and **Prompt** shows what was sent, with a button to copy it as Markdown.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-system-prompt.webp" alt="The System prompt window of CodeAlta Desktop comparing the Plan prompt of a session with the Default prompt it replaced" loading="lazy">
  <figcaption class="small text-secondary mt-2">A system prompt that changed, compared with the one before.</figcaption>
</figure>

## Session notes

Each session has Markdown notes its agent keeps up to date: a checklist, a status, next actions. CodeAlta Desktop shows them in a **Notes** window over the timeline that you can move, resize, collapse into a tab, copy and clear; `Ctrl+Shift+N` or `/notes` hides or shows them. CodeAlta TUI shows them in the **Notes** panel of the sidebar.

{{ alta_shot "alta-desktop-notes.webp" "alta-notes.png" "Session notes with a Markdown checklist" "Notes belong to the session and stay visible while the agent works." }}

## Context usage

{{ alta_shot "alta-desktop-context-usage.webp" "alta-context-usage.png" "Context usage with token sections and provider usage details" "The usage popup explains active context, recent usage, compaction pressure, and provider-reported limits." }}

Open it with the context ring below the prompt, or `Ctrl+G Ctrl+U`. It shows the size of the context window, what is used, how close the session is to compaction, and what the provider reports.

- **Last operation**: the tokens of the last request (cache reads, cache writes, other input, output, reasoning), with its cost in AI credits for Copilot. See [Prompt caching](../model-providers/readme.md#prompt-caching).
- **Current session** (desktop): the same for the whole session, with the time and the cost; a fork counts from the fork. **Copy as Markdown** copies it.
- **Subscription usage** (desktop; Codex, Copilot, Claude Code and Google Antigravity): the limits of your plan and when they reset. See [Usage of a subscription](../model-providers/readme.md#subscription-usage).
- **Sign-in** (desktop; Claude Code signed in to claude.ai): when the [sign-in](#below-the-editor) ends.

When the provider reports no token usage, as some [ACP agents](../model-providers/acp-agents.md#limitations) do, CodeAlta estimates the context from the conversation: the count starts with `~` and the window says **Estimated**.

<figure class="alta-figure my-4" style="max-width: 30rem;">
  <img src="{{site.basepath}}/img/alta-desktop-current-session-costs.webp" alt="Context usage popup of CodeAlta Desktop with the Current session card under the last operation: a token bar, the duration and the cost of the whole session" loading="lazy">
  <figcaption class="small text-secondary mt-2">Current session adds up the tokens, the duration and the cost of every request of the session.</figcaption>
</figure>

**Session info**, in the **⋯** menu (or `Ctrl+G Ctrl+T`), reports the scope, provider and model, run and queue state and history of the session, for troubleshooting or a handoff. **Session folder** is the folder that stores the session on this computer; the buttons beside it copy its path and show the session in the file manager.
