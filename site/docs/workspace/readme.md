---
title: Workspace
---

# Workspace

The CodeAlta window holds your projects, your sessions and the tools around them. It is keyboard-first: most popups close back to the prompt. In CodeAlta Desktop, a character typed while nothing that takes text has the keyboard (after a click on the timeline, a button or a row, or `Esc`) is written in the prompt, which takes the keyboard. `/` there opens the search of the commands when the prompt is empty, as it does in the prompt. The **Desktop / TUI** switch on a screenshot shows each app; [Desktop and TUI](../desktop-and-tui.md) lists the differences.

See also [the prompt and the timeline](prompt.md), [code and terminals](code.md), [Git](git.md), [session scenes](scenes.md) and [Settings](settings.md).

## The window

{{ alta_shot "alta-desktop-home.webp" "alta-home.png" "CodeAlta main workspace with projects sidebar, session tab, timeline and prompt editor" "The default workspace keeps navigation, the active session, prompt drafting, provider selection, and context status visible together." }}

The window has four areas:

- **Explorer** (the sidebar): projects, their sessions and sub-agents, and running work.
- **Tabs**: sessions, code editors, changes and terminals share one tab strip.
- **Timeline**: messages, reasoning, tool calls, results and statistics of the session. See [Timeline](prompt.md#timeline).
- **Prompt**: the editor, with the session status above it and the agent, model, context and Send below it. See [The prompt](prompt.md).

> [!TIP]
> Press `F1`, type `/help` or type `?` when you are unsure where an action lives.

In CodeAlta Desktop, the title bar has the buttons of the Explorer, the search, **Automations**, **Work items**, **Issues**, **Canvases**, **Bookmarks** and **Settings**; those that do not fit go in the **…** menu. It also has the space switch, the zoom and the theme switch. A [space](../spaces.md) is a group of projects with its own setup: the window shows one space at a time.

The buttons at the right of the title bar show when CodeAlta starts, then fold into a **‹** handle once unused, so that the tabs take their room. Point at the handle, tap it, or reach it with the keyboard (`Tab` then moves into the buttons), to show them over the tabs; `Esc` folds them again and keeps the focus on the handle. What needs your attention stays in sight: a zoom other than 100%, a Fleet stop or waiting approvals, a space or a plugin button with a mark. To keep them all shown, set **Settings > Appearance > Title bar buttons** to **Always show**.

In CodeAlta Desktop, right-click a text field, the prompt or a code editor, or press the menu key or `Shift+F10` in it, for **Cut**, **Copy**, **Paste** and **Select all**; a read-only field or editor only copies, and the text of a password is never copied. Right-click text you selected in the timeline or a dialog to **Copy** it.

| Shortcut | Action |
| --- | --- |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Desktop: a quick `Ctrl+Tab` returns to the last tab you used in this pane. Keep holding `Ctrl` and press `Tab` to go further back, or add `Shift` to go in reverse. Release `Ctrl` to switch to the highlighted tab, or press `Esc` to cancel. When the code editor has focus, these keys switch between its files |
| `Ctrl+PageDown` / `Ctrl+PageUp` | Next / previous open tab, in the order of the tab strip (desktop) |
| `Ctrl+Alt+Right` / `Ctrl+Alt+Left` | Next / previous tab |
| `Ctrl+T` or `/next_prompt` | Switch the session or draft to the next agent prompt |
| `Ctrl+G Ctrl+G` | Collapse or expand the Explorer |
| `Ctrl+G Ctrl+S` / `Ctrl+G Ctrl+P` | Go to the Explorer / back to the prompt |

> [!TIP]
> If these shortcuts do not work in Windows Terminal, see [Troubleshooting](../troubleshooting.md#windows-terminal-shortcuts).

## Explorer

<figure class="alta-figure my-4" style="max-width: 30rem;">
  <img src="{{site.basepath}}/img/alta-desktop-explorer.webp" alt="CodeAlta Desktop sidebar with the chats, favorite projects first, three open projects with their sessions, the buttons of a project row, and the spaces at its foot" loading="lazy">
  <figcaption class="small text-secondary mt-2">The chats, then favorite projects first, several projects open, the buttons of the project under the pointer, and the spaces at the foot.</figcaption>
</figure>

The Explorer lists the projects of the space the window shows. **Chats**, at the top, are sessions of no project. With several spaces, its foot has a button for each space and says what its sessions are doing.

- When you pause typing in **Filter sessions**, at the top, the Explorer keeps the sessions, chats, projects and Claude Code conversations whose title has every word you typed, however old the sessions are. A word `label:audit` keeps the sessions with a [label](../labels.md#labels-of-sessions) whose id starts with `audit`. `Esc` or **×** clears the filter immediately.
- Click the arrow of a project to show or hide its sessions; **Collapse all** closes them all. Open projects stay open at the next start.
- A project lists its most recent sessions. **Show more…** says how many older ones it has and lists a few more at each click ([Settings > Appearance](settings.md) sets that number); **Browse all…** opens the [session browser](#session-browser) on all of them.
- A project or a [label](../labels.md) shows a spinner while sessions run in it, with their number when there are several, and a yellow mark with the number of sessions that wait for you: a folded one tells it without being opened. A project with no session or terminal has no arrow.
- A dot of the accent color before the time of a session, **New since you last looked**, says that its turn ended (done, failed, or waiting for you) while you were looking at another session or another application. It goes once you show the session in a tab. The tab of the session has the same dot while another tab is in front of its pane, unless the tab says that the session runs or waits for you. A sub-agent gets none: its end goes to the session that created it. The dots are for the sessions this CodeAlta runs, and are not kept when it starts again.
- Click a project to write the prompt of a new session in it. Click a session to look at it; double-click it to keep its tab (see [Tabs](#tabs)). After a click, the prompt has the keyboard; `Enter` on a row keeps it in the Explorer, where the arrow keys go from row to row.
- Point at a project for its buttons: the star (adds it to **Favorites**), its [changes](git.md#changes), its [code editor](code.md#code-editor) and a [terminal](code.md#terminals).
- The `…` button or a right-click (`Ctrl`+click on macOS) opens the menu of a project or a session.
- The `+` button adds a folder as a project (see [Open a project](#open-a-project)).

`Ctrl+Shift+R` renames the selected session and `Ctrl+Shift+D` deletes it, even when the prompt has focus. Right-click a session to act on it without opening its tab. `Ctrl+Shift+B` forks and `Ctrl+Shift+A` archives the selected session, or the session whose row has keyboard focus.

The menu of a session also has:

- **Delete…**: deletes the history of the session, not the files of the project, after a small question beside the row (`Enter` deletes, `Esc` keeps). **Also remove the worktree** removes the [worktree](../worktrees.md) of the session too; a session with child sessions asks about them (see [Delete a session and its child sessions](../sessions/delegation.md#child-sessions)). A session at work is kept, and the message says what holds it: a turn, a prompt of its queue, or another process.
- **Attachments…**: every image and file of the session, by day; see [Attachments of a session](prompt.md#attachments-of-a-session).
- **Move to project…** (also drag the row onto a project) and **Move to space…**: see [Move a session to another project](../sessions/readme.md#move-a-session) and [to another space](../spaces.md#move-a-session).
- **Archive**: takes the session out of the Explorer; the search and the session browser restore it. See [Archive a session](../sessions/readme.md#archive-a-session).

The menu of a project has **Open in** your [external editor](code.md#external-editor), **Open in File Explorer** (**Open in Finder** on macOS), **Search sessions…**, **Archive project…** (read-only until you unarchive it) and **Delete project…** (deletes its sessions for good, keeps its folder; stop its running sessions first).

A session lists its [sub-agents](../sessions/delegation.md#sub-agents) under it. A bolt marks a session an [automation](../automations.md) started, a tree one in a [worktree](../worktrees.md).

**From Claude Code (N)**, at the end of a project, and **From Claude Code, no project (N)**, after the projects, list the Claude Code conversations started in VS Code or a terminal. Drag one onto a project to continue it there. See [Claude Code sessions](../sessions/claude-code.md).

### Card view

In CodeAlta Desktop, click the **Card view** button in the Explorer header to switch between the project tree and a compact, flattened feed of all sessions across every project and **Chats**, ordered with the most recent activity at the top. Active, waiting, unread, and selected cards stand out while idle cards dim, and running cards stay steady under the pointer until activity settles.

- **Projects and labels at a glance:** top-level cards fold their project and [labels](../labels.md) into the card with an integrated colored strip along the left edge and compact pills. Sub-session cards stay quiet without labels or color strips.
- **Provider and model icons:** each card shows the provider and model icons, a compact model name, and the reasoning effort.
- **Collapsible sub-sessions:** sub-sessions start collapsed under a summary bar with status dots and active, waiting, or failed counts. Click the bar (or press `Right` / `Left` on the card) to expand or collapse nested sub-session cards; **Collapse all** closes them all.
- **Quick new session:** click the **New session** button in the header to open a quick popup preselected to the current session's project (or switch to another project or **Chats**), or choose **New session in …** from any card's menu.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-explorer-cards.webp" alt="CodeAlta Desktop Explorer in compact card view showing sessions across CodeAlta, markdig, SharpYaml, scriban and Chats with colored label strips, provider and model icons, and collapsed and expanded sub-sessions" loading="lazy">
  <figcaption class="small text-secondary mt-2">Card view flattens sessions across projects and Chats with integrated label color strips, provider and model icons, and collapsible sub-sessions.</figcaption>
</figure>

<figure class="alta-figure my-4" style="max-width: 34rem;">
  <img src="{{site.basepath}}/img/alta-desktop-explorer-cards-new.webp" alt="The New session quick popup opened from the card-view header with the current project preselected" loading="lazy">
  <figcaption class="small text-secondary mt-2">The quick New session popup opens beside the card view with the current project preselected.</figcaption>
</figure>

## Search

Press `Ctrl+P` to search and run any command. In CodeAlta Desktop, `Ctrl+P` or the search icon of the title bar searches:

- the **sessions** of every project and your chats, then the Claude Code conversations not in CodeAlta yet;
- the **projects**, and the **files** of the current project;
- the **commands**, each with its slash command and its shortcut. A command that cannot run now is dimmed, and when the session in front knows why, the reason replaces its description;
- the **skills** of the current project.

`Tab` switches between **All**, **Sessions**, **Conversations**, **Projects**, **Files**, **Commands**, **Skills**, **Docs**, **Tools** and **Archived** (`Enter` restores an archived session). A word `label:pr-review` keeps the sessions of that [label](../labels.md#labels-of-sessions). **Conversations**, **Docs** and **Tools** come from the [search index](../search.md). Start with `/` for a command or a skill. A **?** beside a category means it has not been searched yet.

`Ctrl+F` in a session [finds in that session](../search.md#find-in-a-session). `Ctrl+Shift+F` opens this search on **Sessions**.

{{ alta_shot "alta-desktop-search.webp" "alta-command-palette.png" "Search listing sessions, projects and files that match, or the command palette of the TUI" "One search for sessions, projects, files and commands in the desktop app. The TUI has a command palette." }}

### Use a skill

Type `/` in the empty prompt of a session and choose a [skill](settings.md#skills-management): `/handoff ` is written in the prompt, and you go on writing your request, on as many lines as you need. In a prompt that already has text, `/` at the start of a word opens the list of the skills, and `Enter` or `Tab` writes the selected one.

A prompt can name several skills anywhere in its text, such as `/grilling the plan below, then /tdd`. When you send it, the agent receives the content of each skill with your text, and the timeline shows your prompt as you wrote it. A skill is offered when it is enabled, valid and trusted for the project; a `/name` that is no skill, or that is in code or in a link, stays text.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-skill-search.webp" alt="The search window of CodeAlta Desktop after a slash: the first commands, then the skills of the project, each with its slash name, its description and where it comes from" loading="lazy">
  <figcaption class="small text-secondary mt-2">After a slash, the search lists the first commands, then every skill of the project.</figcaption>
</figure>

### Session browser

In CodeAlta Desktop, `Ctrl+Alt+B`, **Browse saved sessions** in the menu of a project, or **Browse all…** at the end of a list of sessions, opens the session browser: a searchable table of all the sessions of a project, with their provider, last update and message count. Its scope list also shows **Chats**, the sessions of no project, and **All projects**: every project of the space shown, with its chats, and a **Project** column that says where each session is and sorts by it. **Show more…** lists older sessions of every project. **Archived** shows the [archived sessions](../sessions/readme.md#archive-a-session) instead: **Restore** (or `Enter`, or a double-click) restores and opens one, **Info…** shows what is recorded of it, and **Delete** deletes it.

Child sessions are listed under the session they come from, in **All projects** also when they are in another project. Typing a few words shows the sessions they find, each with the whole tree it belongs to, grayed: what a check of its top session would check too. A word `label:audit` keeps the sessions of that [label](../labels.md#labels-of-sessions), such as the runs of an automation to archive together.

To clean up a project, or a whole space with **All projects**, check the sessions in the first column: checking a session checks its child sessions too, and Shift-click checks the rows down to the one clicked before. The box of the header checks every session the search finds. Sort by **Updated** to put the oldest together. Then:

- **Archive N** archives them at once; under **Archived**, **Restore N** brings them back.
- **Delete N…** asks once for all of them. A session whose child sessions are not all checked, such as one with a child in another project when one project is shown, is kept. The question also names their [worktrees](../worktrees.md), which it can remove with them.
- A session at work, or one of an archived project, cannot be checked.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-session-browser.webp" alt="CodeAlta Desktop session browser listing saved sessions of a project, with its Archived button" loading="lazy">
  <figcaption class="small text-secondary mt-2">The session browser finds and opens any saved session; <strong>Archived</strong> shows the archived ones.</figcaption>
</figure>

## Tabs

In CodeAlta Desktop, a session you click opens in one tab whose title is in *italics*: the next session you click takes its place.

{.table}
| To | Do this |
|---|---|
| Look at a session | Click it |
| Keep a session open | Double-click it, or the title of its tab, or type in its prompt |
| Start a new session in a project | Click the project: its new-session prompt takes the italic tab |
| Keep that prompt open | Double-click the project or the tab. A prompt you typed in is kept too, in a tab named after its project |

<figure class="alta-figure my-4" style="max-width: 52rem;">
  <img src="{{site.basepath}}/img/alta-desktop-tabs.webp" alt="The tab strip of CodeAlta Desktop: a kept session, the Bookmarks and Issues tabs, and a tab with an italic title" loading="lazy">
  <figcaption class="small text-secondary mt-2">Kept tabs, and the tab with the italic title that the next session or project you click takes over.</figcaption>
</figure>

A session you create is kept from the start. Closing a tab never deletes a session. `Ctrl+W` (`Cmd+W` on macOS) or a middle click closes a tab: `Ctrl+W` closes the tab of the pane you last clicked in, such as a pane docked on the right. `Ctrl+Shift+T` reopens the last closed one. A pane at the top too narrow for its tabs beside the buttons of the title bar shows them below it.

`Ctrl+Tab` goes back to the tab you used last in the pane. Keep holding `Ctrl` to see the tabs in the order you used them, press `Tab` again to go further back, and release `Ctrl` to switch. While the list is open, click a tab to switch to it, or the cross of the highlighted or pointed tab to close it.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-tab-switcher.webp" alt="Ctrl+Tab held over a session of CodeAlta: the list of the four tabs of the pane in the order they were used, the scriban session highlighted below the current one" loading="lazy">
  <figcaption class="small text-secondary mt-2">Hold Ctrl and press Tab: the tabs of the pane, the last used first.</figcaption>
</figure>

Right-click a tab, or press `Shift+F10` on it, for **Close**, **Close others**, **Close to the right** and **Close all** (in the same pane), **Keep open** on an italic tab, and **Move to window** (see [Windows](#windows)). The `…` menu of a pane has **Close others**, **Close all** and **Reopen closed tab**. A code editor with unsaved changes asks before it closes.

### Single tab for sessions

Turn on **Single tab for sessions** in **Settings > Sessions** (off by default) to show every session you open, and the new-session prompt of a project, in one tab. A session that leaves the tab keeps working; other tabs, such as editors, are not concerned.

### Keep hidden session tabs mounted

By default, a session tab hidden behind another tab unmounts its transcript to save memory and restores your scroll position when you switch back. Turn on **Keep hidden session tabs mounted** in **Settings > Sessions** (off by default) to keep hidden session tabs mounted in memory so expanded cards, loaded older history, in-pane search and scroll state stay as you left them across tab switches.

## Split panes

In CodeAlta Desktop, tabs can be arranged in panes:

- drag a tab along the tab strip to reorder it;
- drag it to an edge of a pane to split side by side or stacked, or to the center of another pane to move it there;
- or use **Split right** and **Split below** in the `…` menu of a pane.

Each pane has its own timeline and prompt. Sessions of different projects stay open together. When you restart CodeAlta, the tabs that reopen come back in the same panes, with the same split sizes and selected tab in each. Each [space](../spaces.md) has its own tabs and pane layout.

<div class="row g-3 my-4">
  <div class="col-md-6">
    <figure class="alta-figure mb-0">
      <img src="{{site.basepath}}/img/alta-desktop-split-side.webp" alt="CodeAlta Desktop with a parent session and a child session side by side" loading="lazy">
      <figcaption class="small text-secondary mt-2">A parent session and one of its child sessions, side by side.</figcaption>
    </figure>
  </div>
  <div class="col-md-6">
    <figure class="alta-figure mb-0">
      <img src="{{site.basepath}}/img/alta-desktop-split-stacked.webp" alt="CodeAlta Desktop with two sessions from different projects stacked" loading="lazy">
      <figcaption class="small text-secondary mt-2">Sessions from two projects, stacked.</figcaption>
    </figure>
  </div>
</div>

## Windows

In CodeAlta Desktop, you can move tabs out of the main window into windows of their own, for example to keep a review on a second monitor. Such a window has the same tabs and panes, but no Explorer and no title-bar buttons.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-windows.webp" alt="Two CodeAlta Desktop windows side by side on Windows: the main window with a new session above Statistics, and Window 2, whose badge names it and its Default space, with a session" loading="lazy">
  <figcaption class="small text-secondary mt-2">The main window, with a new session and Statistics, beside Window 2, which holds a session: its badge, at the left of its tabs, shows its name and its space.</figcaption>
</figure>

Move a tab to another window:

- right-click it and choose a window under **Move to window**, or **New window**;
- use **Move tab to new window** in the search, or `/move_tab_to_window`;
- drag it out of its window: onto another window to join the pane under the pointer, or anywhere else for a new window (on Linux, a tab is dragged only inside its window);
- ask an agent, which uses `alta window tab move`.

A tab is in one window at a time: opening something another window shows brings that window to the front, on that tab, and what you ask it to show is shown there: a task you open from a session is selected in the Work items list, and a file or review you open from a session is shown in its Changes or Editor tab. In the Explorer, a session that another window holds carries that window's icon, and its row flashes when you click it, as does its tab in the window that comes forward. The badge at the left of the tabs names the window and its space; click it to change its name, icon and color, keep it or close it.

- A window closes with its last tab. Closing a window closes its tabs; the sessions keep running.
- A window you name, or mark **Keep this window** in its badge, is kept: once closed, it is listed *closed* in **Move to window** and in **Settings > Windows** (**Open**, **Forget**), and opens again where it was.
- Open windows come back with their pane layouts at the next start, unless you turn off **Restore windows at startup** in **Settings > Windows**.
- A window keeps the [space](../spaces.md) of its first tab: sessions and project tabs do not go to a window of another space.
- A window opens again on its monitor (on Windows, on its virtual desktop too), or on a connected one. **Monitor**, in **Settings > Windows**, pins it to one.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-windows-settings.webp" alt="Settings, Windows page of CodeAlta Desktop with Restore windows at startup, the main window and the Review window with their name, icon, color and monitor" loading="lazy">
  <figcaption class="small text-secondary mt-2">Settings &gt; Windows: the main window and a kept window, each with its name, icon, color and monitor.</figcaption>
</figure>

## Welcome page

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-landing.webp" alt="Welcome tab with recent sessions, a Statistics card and links to explore CodeAlta" loading="lazy">
  <figcaption class="small text-secondary mt-2">Start a session, return to recent work or explore CodeAlta from the Welcome tab.</figcaption>
</figure>

CodeAlta Desktop opens the **Welcome** tab at startup when it has no tabs to restore and **Show the welcome page at startup** is on. If you leave Welcome open, it comes back with your other tabs, even with the switch off, without changing which tab was in front. The tab has:

- **New session**, **Open a project** and **Documentation**;
- **Get started**, while a model provider or a first project is missing;
- **Recent sessions** and **Recent projects** of the space;
- the cards of your plugins, such as the [Statistics](../plugins/statistics.md) of the last seven days;
- **Fleet**: how many of your machines are online and your server, or how to start a fleet, with **Open Fleet** ([Fleet](../fleet/readme.md#open-fleet));
- **Explore**: the documentation, Canvases, Plugins, Model Providers, Settings and the keyboard shortcuts.

Open it with the **Home** icon of the title bar, **Welcome** in the search or `/landing`; an agent uses `alta landing open`. Its startup and animation switches are also in **Settings > General > Welcome page** (it never moves when your system asks for reduced motion). To remove it, turn off the **Landing page** plugin in **Settings > Plugins**. A plugin can add [its own card](../plugins/ui.md#welcome-page-cards).

## Open a project

Open the **Open Project** dialog with `Ctrl+O` or `/open`. Type a name to filter known projects, or a path to open a folder: rooted paths such as `/`, `C:` and `~` complete folders. In CodeAlta TUI, **Include hidden** includes archived projects. The project opens on its prompt, and a folder you add joins the space the window shows.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-open-project.webp" alt="CodeAlta Desktop Open project dialog filtering projects by name" loading="lazy">
  <figcaption class="small text-secondary mt-2">Type a name to filter known projects, or a path to open a folder.</figcaption>
</figure>

In CodeAlta Desktop, the folder dialog of your system opens with the `+` button of the Explorer, the button at the end of the field, or `Ctrl+O` `Ctrl+O`. Then **Trust and open folder** (`Enter`) adds the folder as a project.

## Documentation tab

CodeAlta Desktop ships this guide and shows it in a tab, without a connection. Open it with the book icon at the top right, or `/documentation`.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-documentation.webp" alt="Shipped documentation open to Agent Prompts, with page navigation, an outline and Ask an agent" loading="lazy">
  <figcaption class="small text-secondary mt-2">Read the guide beside your work, follow its headings or ask an agent about the page.</figcaption>
</figure>

- The pages are on the left and the headings of the page on the right.
- **Search the guide** (`/`) finds a text in every page.
- `Ctrl+F` (`Cmd+F` on macOS) finds a text in the page: `Enter` / `Shift+Enter` go to the next / previous match, and `Alt+C`, `Alt+W` and `Alt+R` match the case, whole words and regular expressions. Marks beside the scrollbar show where the matches are.
- `Alt+Left` and `Alt+Right` go back and forward. Click a picture to enlarge it.

**Ask an agent**, above the page, sends a question about the page or the whole guide to a new chat with your default provider. The agent answers with links to the pages it used. Agents in any session read the guide with `alta documentation list`, `search`, `read` and `open`.

## About and updates

Open **About** with `Ctrl+G Ctrl+A` or `/about`: it shows the version and whether a newer one exists.

In CodeAlta Desktop, About also says:

- **which .NET CodeAlta runs with**: the version of the runtime, its folder, the .NET installation it belongs to and the executable that was started. With several .NET installations on a computer, this is the one that was picked;
- **what it runs on**: the operating system, processor, memory, GPU, monitors, power mode, web view, start options and plugins, and on Linux the desktop session, GTK and the variables that change how the window is drawn.

The copy button copies these details for a bug report. They hold no computer name, account or project, and your home folder is written `~`; the plugins you installed are in them by name. The log has them too, at each start.

CodeAlta checks NuGet for a newer package at startup; CodeAlta Desktop checks again every ten minutes and when you open About. A notice gives the new version and its release notes:

- CodeAlta Desktop: **Update** downloads and installs the new version while CodeAlta stays open, then **Restart** switches to it immediately.
- CodeAlta TUI: the notice shows `dotnet tool update -g CodeAlta.Tui` to copy, and prints it again when you exit.

### Release notes

In CodeAlta Desktop, **Release notes** shows what changed in each version, as GitHub publishes it. Open it with `/release_notes`, from **What's new in CodeAlta** on the welcome page, or from the update notice.

- The top line says which version you run, whether it is the latest, and offers **Update to** a newer one.
- The version button finds a version by typing it, such as `4.1`.
- After an update, the release notes open once at startup. **Don't show again on startup** stops that.

Agents read them with `alta release-notes` (`--list` for the versions), and `alta release-notes --show` opens them for you.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-release-notes.webp" alt="The Release notes window of CodeAlta Desktop: the version 4.1.0 chosen, a line that says CodeAlta 4.1.0 is out while you run 4.0.0 with What's new and Update to 4.1.0, the notes with a picture, and Don't show again on startup" loading="lazy">
  <figcaption class="small text-secondary mt-2">The notes of the newer version, and the way to update to it.</figcaption>
</figure>

<figure class="my-4">
  <img class="img-fluid rounded-4 shadow" src="{{site.basepath}}/img/alta-release-toast.png" alt="CodeAlta TUI update-available toast showing a newer package version and a dotnet tool update command" loading="lazy">
  <figcaption class="small text-secondary mt-2">The update notice appears once per session when a newer CodeAlta package is available.</figcaption>
</figure>

## Close or keep running

CodeAlta Desktop opens its windows where you left them: same position and size, maximized or full screen, on a connected display.

Closing the main window asks whether CodeAlta keeps running or exits. **Keep running** hides the windows and keeps the sessions running, with an icon in the notification area (in the Dock on macOS) to show them again or exit. **Remember my choice** stops the question; **Settings > General > Startup and closing** changes it later. `Ctrl+Q` exits, after a question when sessions are running.

<figure class="alta-figure my-4" style="max-width: 30rem;">
  <img src="{{site.basepath}}/img/alta-desktop-close-question.webp" alt="CodeAlta Desktop asking Keep CodeAlta running? with Cancel, Exit CodeAlta and Keep running buttons and a Remember my choice check box" loading="lazy">
  <figcaption class="small text-secondary mt-2">Enter keeps CodeAlta running, Escape leaves the window open.</figcaption>
</figure>

While CodeAlta Desktop runs, your computer does not go to sleep on its own, so sessions, automations and reminders keep going; the display still turns off and the lid still sleeps. Turn off **Keep computer awake when CodeAlta is running** in **Settings > General > Startup and closing** to change that. On Linux this needs `systemd-inhibit`.

### Done or waiting

When a session finishes its work, or waits for your answer or approval, while you are in another application, CodeAlta tells you:

- A notification of the system, with the title of the session. Click it to open the session.
- On macOS, the Dock icon bounces and shows the number of such sessions.
- On Windows, the taskbar button shows that number and flashes until you come back.
- On Linux, the docks that show badges (KDE Plasma, Ubuntu Dock, Plank, Latte, not stock GNOME) show that number on the CodeAlta icon.

An [automation](../automations.md#follow-the-runs) whose run ends, a [plugin](../plugins/developers.md) and a [script](../sessions/code-mode.md#what-a-script-can-call) (`notify()`) tell you the same way: a notification of the system while you are in another application, which opens its session when clicked, and a notice in the window otherwise. When the setting below turns the notifications off, or the system has none, the notice waits in the window until you close it.

The badge and the notifications of the sessions go once you are back in CodeAlta; the [Explorer](#explorer) keeps a dot on such a session until you show it, whatever the setting below. CodeAlta waits for background jobs, scripts, sub-agents and any turns their results start before telling you a session is done. A sub-agent reports back to the session that started it, but a question or approval still comes to you. **Settings > General > Notifications > When a session is done or waits for you** chooses the notification and the mark, the mark alone, or nothing. On macOS the notification needs CodeAlta started as an application (from the Applications folder, Launchpad, Spotlight or the Dock); started with `alta` in a terminal, it has the Dock badge alone.
