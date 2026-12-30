---
title: Git
---

# Git

CodeAlta Desktop has a Git tab for each project, with two modes at the left of its header:

- **Changes** shows what is not committed yet, or what a branch changed, for reading and [reviewing](../reviews.md);
- **History** is a git client: the graph of the commits, the branches, worktrees, remotes, stashes and tags, and the commands that act on them.

| To open | Do this |
| --- | --- |
| Changes | `Ctrl+Shift+G` or `/changes`, the `+` / `−` numbers of the **Workspace** chip above the prompt, or the changes button of a project in the Explorer |
| History | `Ctrl+Shift+H` or `/git_history`, or **View history** in the **Workspace** popover |

An agent opens the tab for you with `alta diff show`.

If the project folder is outside Git, the **Repository** picker lists repositories up to three folders below it and the number of changed files in each. The first one with changes opens by default. Paths start at the repository you choose. CodeAlta skips hidden folders, build output and links, and stops at each repository.

## Changes

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-changes.webp" alt="CodeAlta Desktop with the changes of a project: the tree of changed files, the history and a side-by-side diff" loading="lazy">
  <figcaption class="small text-secondary mt-2">The changed files of a project, its recent commits, and the diff of the selected file.</figcaption>
</figure>

- **Worktrees**: the [worktrees](../worktrees.md) of the project, above the files; click one for its changes. `/worktree` lists them all and removes those you no longer need.
- **Files**: the changed files as a tree or a list, with the lines added and removed, and a filter.
- **History**: **Uncommitted changes**, the changes of the branch since its base branch, or a recent commit; **Load more** shows older ones.
- **Diff**: side by side or inline, highlighted, with unchanged regions folded. `Alt+Down` and `Alt+Up` go to the next and previous change.
- **Hide the files**, at the left of the header, gives the diff the whole width; **Show the files** brings them back.
- **Auto-refresh** reads the repository every five seconds; the refresh button reads it at once.

The `…` menu of the diff has **Hide unchanged lines**, **Ignore whitespace changes**, **Wrap lines** and **Copy path**. **Open file** opens the file in the [code editor](code.md#code-editor), and the button beside it in your [external editor](code.md#external-editor). When the tab shows a [worktree](../worktrees.md), both open the file of that worktree: the code editor in a tab of its own, named by the worktree. Both are disabled for a deleted file.

### All files in one view

The two buttons in the header of the diff choose **One file at a time** or **All files in one view**, which scrolls through every change as in a pull request:

- each file has a header that stays at the top while you scroll; click it to fold the file, or use **Collapse all files** and **Expand all files**;
- the list of files follows the scroll; the arrows of the header, or `Alt+Up` and `Alt+Down`, go to the previous and next file;
- **Side by side**, **Inline** and the `…` options apply to every file.

A diff of more than 1000 lines scrolls in its own frame. **Settings > Appearance > Changes are shown** sets the same choice.

### Review the changes

Click **Review** in the header of the changes to comment on lines of the diff, as in a pull request, and send your comments to a session with a verdict. It reviews what the tab shows: **Uncommitted changes** or the changes of the branch. An agent asks for your review with `alta review request changes`; **Open review** in its session opens this tab in review mode. See [Review the changes](../reviews.md#review-the-changes).

## History

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-git-history.webp" alt="CodeAlta Desktop Git tab in History mode showing branches, worktrees, remotes and tags on the left, the colored commit graph in the middle, and the commit inspector with changed files and diff below" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Git view in <strong>History</strong> mode: branches, worktrees and remotes, the commit graph, and the commit inspector with its changed files and diff.</figcaption>
</figure>

The graph shows the newest commits first. Each branch has a line of its own color, and labels mark the branches, remote branches, tags and the commit that is checked out. The history is read page by page as you scroll, so a repository with a long history opens as fast as a small one.

- **All branches**, **Current branch**, or **Show only this branch** in the menu of a branch choose what the graph shows. **First parent** follows only the main line: a merge stands for the commits it brought.
- Click a commit for its message, author, parents and changed files, with the diff of each. Click its hash to copy it, and a parent to go to it.
- Right-click a commit to check it out, create a branch or a tag there, cherry-pick or revert it, reset the branch to it, or start an [interactive rebase](#interactive-rebase).
- `Up`/`Down` (or `j`/`k`), `Page Up`, `Page Down`, `Home` and `End` move in the list; `p` (`Shift+P` for a merge's second parent) goes to a parent commit; `[`/`]` (or `Alt+Left`/`Alt+Right`) step back and forward through visited commits; `h` jumps to `HEAD`, `u` to uncommitted changes, `/` focuses search, `c`/`Shift+C` copies the hash or subject, `b` toggles the sidebar, `m` expands the commit inspector, `r` refreshes, `f` fetches, `1`/`2` switches between Changes and History, `Shift+F10` opens the commit menu, and `?` shows the shortcuts.

### Search the commits

Type in **Search the commits** to find commits by words of their message, or by the start of their hash. Two prefixes search something else:

| Type | To find |
| --- | --- |
| `author:ada` | The commits of an author, by a part of the name or email |
| `path:src/app` | The commits that changed a file or a folder |

They combine: `author:ada path:src fix` finds the fixes Ada made in `src`. A search looks through what the graph shows, all branches or one, also when you type a hash.

## Branches, remotes, stashes and tags

The list at the left of the history has everything that has a name in the repository. Click a branch or a tag to go to its commit, double-click a branch to check it out, and right-click for the rest. `↑` and `↓` count the commits to push and to pull.

- **Branches**: the one checked out comes first. Check out, create, rename, delete, copy the name, publish, set the upstream, merge into the current branch, or rebase the current branch onto it.
- **Worktrees**: open one in the tab, create or remove one. A new one starts from the commit the tab shows, or from the one whose menu you used. See [Worktrees](../worktrees.md).
- **Remotes**: fetch one, remove the branches that no longer exist on it, add, change or remove a remote.
- **Stashes**: set your changes aside, see what a stash has, apply, pop or drop it. **Show the new files** opens the files git did not track yet.
- **Tags**: create, push or delete a tag.

Deleting a branch that is not merged asks a second time. In a narrow tab, the button beside **History** shows the list.

## Fetch, pull, push and commit

The header has the commands you use the most:

- **Commit…** commits the files you select, all of them at first, or adds them to the last commit. **Commit and push** pushes too.
- **Fetch** reads the new commits of the remotes and changes none of your files.
- **Pull** only moves forward (`--ff-only`): when your branch and its remote both have new commits, it stops and offers to merge or to rebase. Its menu does either directly, for that time only.
- **Push** sends the branch to the one it follows, and no other branch, whatever `push.default` says. A branch that follows none is published. Its menu has **Force push with lease…**, which replaces only the commit the tab shows for the remote: it is refused when somebody pushed since.

The **Workspace** popover above the prompt copies the name of the branch, fetches, and pulls without leaving the session.

## Interactive rebase

<figure class="alta-figure my-4" style="max-width: 44rem;">
  <img src="{{site.basepath}}/img/alta-desktop-git-rebase.webp" alt="The Interactive rebase dialog in CodeAlta Desktop showing commits with Pick, Reword, Squash and Fixup actions, reorder arrows, and an editable commit message" loading="lazy">
  <figcaption class="small text-secondary mt-2">Interactive rebase: reorder commits and pick, reword, squash, fixup or drop each one.</figcaption>
</figure>

**Interactive rebase from here…** in the menu of a commit rewrites the commits of the current branch, from that commit to the last one. Drag the commits, use the arrows, or press `Alt+Up`/`Alt+Down` to reorder and `P`, `R`, `S`, `F` or `D` to choose what happens to each:

| Choice | Effect |
| --- | --- |
| **Pick** | Keeps the commit |
| **Reword** | Keeps the commit, with the message you type |
| **Squash** | Joins it to the commit below, with both messages |
| **Fixup** | Joins it to the commit below, without its message |
| **Drop** | Removes the commit |

A merge and a rebase can set aside the changes you have not committed, and put them back after. A rebase makes new commits: for a branch you already pushed, use **Force push with lease…** after it, and only when nobody else works on that branch.

A commit whose changes the other branch already has is dropped. It stays, without changes, when it gets a new message or others are joined to it.

## Conflicts

When a merge, a rebase, a cherry-pick or a revert stops on a conflict, a banner says what is in progress and lists the files with conflicts. It shows in both modes, also when an agent or a terminal started the operation. A stash that conflicts with your files is listed the same way, and is kept until you drop it.

- Click a file to edit it, then **Mark resolved**, which is refused while the file still has conflict marks; or take one side of it with **Use HEAD** or **Use incoming**. You can also ask the session to resolve the conflicts.
- **Continue** goes on once every file is resolved. **Skip** leaves out the commit of a rebase: of the commits that were to be joined to it, the first one takes its place.
- **Abort** puts everything back as it was before the operation.
