---
title: Code, Changes and Terminals
---

# Code, Changes and Terminals

CodeAlta Desktop has a code editor, a Changes tab and terminals for each project. They are tabs like sessions: place them beside the session that works on them (see [Split panes](readme.md#split-panes)).

## Code editor

{{ alta_shot "alta-desktop-code-editor.webp" "alta-code-editor.png" "Code editor of a project with its files, the open files as tabs and syntax-highlighted source code" "The code editor of a project: its files on the left, the open files as tabs, and the selected file." }}

Each project has one code editor tab that holds its files and every file you open. Open it:

- with the `</>` button of a project in the Explorer, `Ctrl+E` `Ctrl+E`, or `/editor`; on one file with `Ctrl+E` or `/edit`;
- where a session works, with the editor button of the **Workspace** chip above the prompt or **Open the code editor** in the menu of the session in the Explorer (a [worktree](../worktrees.md) gets a tab of its own);
- with **Edit in the code editor** beside a [plugin](../plugins/developers.md#build-and-reload) or a [settings file](settings.md#files-of-the-settings);
- from a link to a file in a message. A file of no project opens on its folder, in an **Editor** tab without git status.

An agent opens a file for you with `alta editor open --file <path> --line <n>`.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-editor-session.webp" alt="CodeAlta Desktop with a session on the left and a source file in the code editor on the right" loading="lazy">
  <figcaption class="small text-secondary mt-2">A session and the file it talks about, side by side.</figcaption>
</figure>

In CodeAlta TUI, `Ctrl+E` opens a file in an editor tab with syntax highlighting; `Ctrl+S` saves, and closing asks first when there are unsaved edits.

## Files

The **Files** pane (`Ctrl+B` shows or hides it) lists the project without what `.gitignore` excludes. Changed files have the color and letter of their git status. The path of the project is under its name; **Copy path** in the `…` menu copies it.

- Click a file to preview it; double-click it, or edit it, to keep its tab.
- **New file** and **New folder** are at the top. `F2` renames, and `Delete` moves to the Recycle Bin or the Trash.
- Drag a file or folder onto a folder to move it.
- **Open a worktree in the editor**, beside the name of the project, lists the [worktrees](../worktrees.md) of its repository with their branch. Choosing one opens its files in a tab of its own, named by the worktree, or shows that tab when it is already open: the files and the unsaved edits of each checkout stay in their own tab. The button is shown only when the repository has more than one checkout, and only on the tab of the project.
- The menus of a file, a tab and the editor have **Reveal in File Explorer** (**Reveal in Finder** on macOS) and **Open in** your [external editor](#external-editor).

## Editing

| Action | Shortcut |
| --- | --- |
| New file | `Ctrl+N` |
| Save the file / all files | `Ctrl+S` / `Ctrl+Shift+S` |
| Select the language of the text | `Ctrl+K` `M` |
| Find / replace in the file, also with a regular expression | `Ctrl+F` / `Ctrl+H` |
| Go to a line | `Ctrl+G` |
| Switch files in order of last use. Keep holding `Ctrl` to show the list, add `Shift` to go in reverse, and release `Ctrl` to open the highlighted file. Click a file in the list to open it, or its cross to close it. Press `Esc` to cancel | `Ctrl+Tab` / `Ctrl+Shift+Tab` |
| Close the file | `Ctrl+W` |
| Show the files / search in files | `Ctrl+Shift+E` / `Ctrl+Shift+F` |
| Wrap lines | `Alt+Z` |

A new file (`Ctrl+N`, or **+** beside the tabs) is **Untitled-1**, plain text, kept in the editor only. `Ctrl+S` asks for its path in the project and creates missing folders. Choose its language with `Ctrl+K` `M`, or click the language in the status bar; this works for any open file. LaTeX files (`.tex`, `.sty`, `.cls`) and BibTeX files (`.bib`) are highlighted too. In a Markdown or LaTeX file, the formula that holds the caret is drawn above it, and `Alt+=` (`Ctrl+Alt+=` on macOS) opens it in the [equation editor](prompt.md#equations).

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-editor-new-file.webp" alt="A new untitled file in the code editor with the dialog that selects its language" loading="lazy">
  <figcaption class="small text-secondary mt-2">A new file, not saved yet, and the choice of its language.</figcaption>
</figure>

The status bar shows the path of the file; click it to copy the full path. The editor asks before closing a file with unsaved changes. A file changed by an agent or another program is reloaded, unless you edited it: then you choose.

## Search in files

The **Search** pane (`Ctrl+Shift+F`) searches the text of the project. It can match the case, whole words or a regular expression, and include or exclude files such as `src, *.ts`. A click on a result opens the file on the match.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-editor-search.webp" alt="CodeAlta Desktop code editor with the results of a regular expression search in the files of a project" loading="lazy">
  <figcaption class="small text-secondary mt-2">The results of a search, file by file. A click opens the file on the match.</figcaption>
</figure>

## Markdown editor

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-markdown-editor.webp" alt="CodeAlta Desktop Markdown Editor in Rich WYSIWYG mode showing a Tip callout, interactive task list, formatted table, inline and display LaTeX equations, a Mermaid flowchart, the formatting toolbar and the floating Outline" loading="lazy">
  <figcaption class="small text-secondary mt-2">The rich WYSIWYG Markdown editor: live headings, alerts, interactive tables, KaTeX equations, Mermaid diagrams and a floating Outline.</figcaption>
</figure>

Opening a Markdown file (`.md`) opens it in CodeAlta Desktop's rich WYSIWYG Markdown editor by default. The buttons at the right of the tab bar switch at any time between **Rich** (live WYSIWYG editing), **Preview** (read-only rendered page) and **Source** (`</>`, plain Monaco text).

- **Live formatting toolbar:** undo/redo, headings (`H1`–`H6`), bold, italic, strikethrough, inline code, links, lists, task lists, blockquotes, **Table**, code blocks, **Mermaid** diagrams, **Equation** (`Σ`), and an insert menu for alerts and containers.
- **Interactive tables:** edit cells in place, tab across cells, add or remove rows and columns, and switch column alignment without hand-formatting pipes.
- **Live LaTeX equations and visual Equation Editor:** inline (`$...$`) and display (`$$...$$`) equations render live with KaTeX as you write. Moving the caret inside a formula reveals its Markdown source with a live KaTeX preview above it; press `Alt+=` (`Ctrl+Alt+=` on macOS) or click **Σ** in the toolbar to edit or insert any formula visually in the [equation editor](prompt.md#equations).
- **Rich blocks in place:** click checkboxes directly to toggle task-list items, view GitHub alerts (`> [!NOTE]`, `> [!TIP]`, `> [!WARNING]`), inline images, styled containers and rendered `mermaid` diagrams while editing, and navigate long documents from the draggable **Outline** panel.

## Previews

Pictures open as pictures, and an SVG file as a drawing. A picture is copied to the clipboard with its context menu, the copy button beside the zoom, or `Ctrl+C`. A Markdown file opens in the [rich Markdown editor](#markdown-editor) by default, and the buttons at the right of the tabs switch between **Rich**, **Preview** (read-only page) and **Source** (`</>`).

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-editor-preview.webp" alt="CodeAlta Desktop code editor showing an SVG file as a drawing, with zoom controls" loading="lazy">
  <figcaption class="small text-secondary mt-2">An SVG file shown as a drawing. The buttons at the right of the tabs switch to its text.</figcaption>
</figure>

The Markdown page shows the front matter as a table, task lists as check boxes, GitHub alerts in color, highlighted code, `mermaid` diagrams, [Vega-Lite charts](prompt.md#charts), and [LaTeX formulas and footnotes](prompt.md#equations). A diagram or a displayed equation has a **Source** button under the pointer that shows its code, and **Preview** the drawing again. The expand button of a diagram opens it in a window nearly as large as CodeAlta's, fitted to it: zoom with the buttons, `Ctrl` and the wheel, or `+` and `-` (`0` fits it again), and drag a zoomed diagram to move it. The buttons of its title bar copy the diagram as a picture (PNG, on the color behind it), as SVG or as its Mermaid text, and show that text beside it in a read-only editor. Diagrams in the timeline, plans and plugin dialogs have the same button.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-diagram-viewer.webp" alt="A flowchart of a plan opened from the Markdown page of the code editor in its own window, nearly as large as CodeAlta Desktop: the diagram fitted at 62% with its zoom buttons at the bottom, its Mermaid text in a read-only editor on the right, and the Copy image, Copy the source and Show the source buttons in the title bar" loading="lazy">
  <figcaption class="small text-secondary mt-2">A diagram of a plan in its window, with its source beside it; the title bar copies it as a picture or as text.</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-math-preview.webp" alt="The Markdown page of a file in the code editor of CodeAlta Desktop: formulas, Maxwell's equations, a chemical equation, a matrix equation shown as its LaTeX with Preview, LaTeX and MathML buttons, a formula that cannot be read in red, and two footnotes" loading="lazy">
  <figcaption class="small text-secondary mt-2">A Markdown file with formulas and footnotes; one equation shows its LaTeX, and <strong>Preview</strong> draws it again.</figcaption>
</figure>
 A `mermaid` block that cannot be read stays code, with the reason under it (in a sequence diagram, `;` ends a statement; write `#59;` for one in a message).

`Ctrl+F` (`Cmd+F` on macOS) finds a text in the page, as in the [Documentation tab](readme.md#documentation-tab), in plans and files you [review](../reviews.md) and in Work items.

## Changes

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-changes.webp" alt="CodeAlta Desktop with the Changes tab of a project: the tree of changed files, the history and a side-by-side diff" loading="lazy">
  <figcaption class="small text-secondary mt-2">The changed files of a project, its recent commits, and the diff of the selected file.</figcaption>
</figure>

The Changes tab shows what changed in the git repository of a project. Open it with the `+` / `−` numbers of the **Workspace** chip above the prompt or `Ctrl+Shift+G`, **View changes** in its popover, or the changes button of a project in the Explorer. Each project has its own Changes tab. An agent opens it for you with `alta diff show`.

If the project folder is outside Git, the **Repository** picker lists repositories up to three folders below it and the number of changed files in each. The first one with changes opens by default. Choose another to see its files, branch and history. Paths in the diff start at that repository. CodeAlta skips hidden folders, build output and links, and stops at each repository.

- **Worktrees**: the [worktrees](../worktrees.md) of the project, above the files; click one for its changes. `/worktree` lists them all and removes those you no longer need.
- **Files**: the changed files as a tree or a list, with the lines added and removed, and a filter.
- **History**: **Uncommitted changes**, the changes of the branch since its base branch, or a recent commit; **Load more** shows older ones.
- **Diff**: side by side or inline, highlighted, with unchanged regions folded. `Alt+Down` and `Alt+Up` go to the next and previous change.
- **Hide the files**, at the left of the header, gives the diff the whole width; **Show the files** brings them back.
- **Auto-refresh** reads the changes every five seconds; the refresh button reads them at once.

The `…` menu of the diff has **Hide unchanged lines**, **Ignore whitespace changes**, **Wrap lines** and **Copy path**. **Open file** opens the file in the [code editor](#code-editor), and the button beside it in your [external editor](#external-editor). When the tab shows a [worktree](../worktrees.md), both open the file of that worktree: the code editor in a tab of its own, named by the worktree. Both are disabled for a deleted file.

## All files in one view

The two buttons in the header of the diff choose **One file at a time** or **All files in one view**, which scrolls through every change as in a pull request:

- each file has a header that stays at the top while you scroll; click it to fold the file, or use **Collapse all files** and **Expand all files**;
- the list of files follows the scroll; the arrows of the header, or `Alt+Up` and `Alt+Down`, go to the previous and next file;
- **Side by side**, **Inline** and the `…` options apply to every file.

A diff of more than 1000 lines scrolls in its own frame. **Settings > Appearance > Changes are shown** sets the same choice.

## Review the changes

Click **Review** in the header of the Changes tab to comment on lines of the diff, as in a pull request, and send your comments to a session with a verdict. It reviews what the tab shows: **Uncommitted changes** or the changes of the branch. An agent asks for your review with `alta review request changes`; **Open review** in its session opens this tab in review mode. See [Review the changes](../reviews.md#review-the-changes).

## Terminals

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-terminal.webp" alt="CodeAlta Desktop with a session at the top, a terminal under it and the terminals of the project listed in the sidebar" loading="lazy">
  <figcaption class="small text-secondary mt-2">A terminal under a session, and the terminals of the project in the sidebar.</figcaption>
</figure>

CodeAlta Desktop has terminals: your own shell, in a tab under your sessions.

- Open one in the folder of the project with its terminal button in the Explorer, or ``Ctrl+` ``. The terminal button of the **Workspace** chip, or **Open terminal** in its popover, opens one where the session works.
- A terminal keeps running when you close its tab. The terminals of a project are listed under its sessions, with their folder and a spinner while a command runs: click one to show it, rename it or end it. Clear the title and click **Rename** to restore the terminal's own title.
- `Ctrl+C` copies the selection, or interrupts when nothing is selected. `Ctrl+V` pastes and `Ctrl+F` finds text.
- The options button sets the cursor, the text size, **Copy on select**, the lines kept and the shell of new terminals.

<figure class="alta-figure my-4" style="max-width: 30rem;">
  <img src="{{site.basepath}}/img/alta-desktop-terminal-options.webp" alt="Options of a terminal in CodeAlta Desktop: cursor, blink, text size, copy on select, scrollback and shell integration" loading="lazy">
  <figcaption class="small text-secondary mt-2">The options of the terminals.</figcaption>
</figure>

The default shell is PowerShell on Windows and your login shell on macOS and Linux. Choose another in **Terminal options > Shell** or **Settings > General > Terminal**. The choice applies to new terminals, including those an agent opens. `alta terminal shells` lists the default first. `alta terminal create --shell <id>` overrides it for one terminal. The setting is `general.terminal_shell` in `alta settings`.

On Windows you can also choose the Command Prompt, Git Bash or a WSL distribution. The built-in font has the icons many prompts use.

## Commands from a message

A code block of a shell in a message (`bash`, `console`, `powershell`, `cmd`...) has a **Paste in terminal** button beside **Copy**. It puts the commands in the terminal of the session, in the folder the session works in, and opens one there if the session has none. Nothing runs: read the commands, change them if you need to, and press `Enter`.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-terminal-paste.webp" alt="A session whose answer has a console block of build and test commands, and a terminal under it with those commands on one line, waiting for Enter" loading="lazy">
  <figcaption class="small text-secondary mt-2">The commands of a <code>console</code> block, pasted in the terminal of the session: the comment and the output are left out.</figcaption>
</figure>

- In a `console` block, only the commands after a prompt (`$ `, `> `, `PS C:\…> `) are pasted, without the prompt; the lines they printed are left out. A `$ ` at the start of every line of a script is taken off too.
- A shell that takes a paste as one block (bash, zsh, fish) gets the lines as they are. PowerShell and the Command Prompt would run each line as it is pasted, so the commands go on one line instead, joined with `;` (`&` for the Command Prompt), without the comments and blank lines.
- Commands that cannot go on one line safely (a here-document, a string or a block over several lines, a `%VARIABLE%` in the Command Prompt, which expands it before the line runs) are copied to the clipboard instead, and a message says so. So are commands that hold a control character, which a terminal could take for a key.
- A terminal that runs a program, an editor or a build, is left alone: the commands go to a new terminal.
- The button is reached with `Tab` and pressed with `Enter` or `Space`.

## Terminals for agents

An agent can use the same terminals: create one, type in it, wait for a command and read its output. Ask in your own words:

```text
Start the dev server in a terminal and tell me when it is ready.
```

You see what the agent types and can type yourself. A terminal an agent created has a small robot mark in the list.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-terminal-agent.webp" alt="CodeAlta Desktop with a session that ran a command in a terminal it created, and that terminal under the session" loading="lazy">
  <figcaption class="small text-secondary mt-2">A session runs a command in a terminal it created, and reads the result.</figcaption>
</figure>

## External editor

To work on a folder in another editor, **Settings > General > External editor** chooses the editor that **Open in…** and `/external_editor` start.

CodeAlta Desktop finds Visual Studio Code, Visual Studio Code - Insiders, Cursor, Windsurf, Zed and Sublime Text the first time an action needs them; click **Detect again** after you install one. It uses Visual Studio Code when present, otherwise the first one found. **Custom…** takes the full path of a **Program** and its **Arguments**, where `{folder}`, `{file}`, `{line}` and `{column}` are replaced (an argument with `{file}` is left out when a folder opens; quotes keep spaces):

```text
{folder} "{file}:{line}:{column}"
```

Give the program itself, not a batch file (`.cmd`, `.bat`). Without an editor, the **Open in…** entries are hidden and `/external_editor` opens this setting.

| Where | What it opens |
| --- | --- |
| The menu of a project in the Explorer | The folder of the project |
| The path in the **Workspace** popover | The folder the session works in |
| `/external_editor`, `/file_explorer` | The folder the session works in, or of the project |
| The diff of a file in the Changes tab | The project, or the worktree the tab shows, on that file |
| A row of the [Worktrees](../worktrees.md#manage-worktrees) window | The folder of the worktree |
| The menus of the code editor | The file or the folder |
