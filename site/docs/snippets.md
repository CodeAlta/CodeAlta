---
title: Prompt Snippets
---

# Prompt Snippets

Prompt snippets store reusable text that you insert at the cursor in the prompt editor of CodeAlta Desktop. Snippets can be recalled with a keyboard shortcut (`Ctrl+1`–`Ctrl+9`), picked from a searchable popup (`Ctrl+Shift+S`), or created directly from selected text in the prompt.

## Insert a snippet

- **With a shortcut**: while typing in the prompt editor (or the expanded prompt editor), press `Ctrl+1` through `Ctrl+9`. The snippet bound to that slot is inserted at the cursor as a single undoable edit.
- **From the Snippets popup**: press `Ctrl+Shift+S`, run `/snippets`, or choose **Snippets…** from the prompt's **⋯** menu. Type to search by title, text, scope, or shortcut; press `Enter` to insert the highlighted snippet, or press `Ctrl+1`–`Ctrl+9` to insert a shortcut slot directly.

## Create a snippet from selected text

Select text in the prompt editor and press `Ctrl+Shift+1` through `Ctrl+Shift+9` (or `Ctrl+Alt+1`–`Ctrl+Alt+9` on keyboards without AltGr).

- The selected text is saved immediately in the current **Project** scope (or **Global** in chats without a project) and assigned to that shortcut slot.
- Use the bar above the prompt to rename the snippet, move it to another scope, or click **Undo**. Moving or undoing restores the previous shortcut in the scope you leave. If either snippet has changed, open **Settings > Snippets** to review it.
- Pressing `Ctrl+Shift+1`–`Ctrl+Shift+9` with no text selected opens the Snippets popup in **Add snippet** mode with that shortcut preselected.

## Scopes and shortcut overrides

Snippets live as plain Markdown files with YAML frontmatter in three scopes:

| Scope | Folder | Availability |
| --- | --- | --- |
| **Project** | `<project>/.alta/snippets/` | That project (can be committed to git and shared with teammates) |
| **Space** | `~/.alta/snippets/spaces/<space>/` | Projects and chats in that [space](spaces.md) |
| **Global** | `~/.alta/snippets/global/` | Every project and space |

When several scopes use the same shortcut, **Project** takes precedence over **Space**, then **Global**. You can still find overridden snippets in the popup and Settings.

A worktree session uses the main checkout’s snippets. A subproject inherits snippets from its parent projects. The nearest project wins when two projects use the same shortcut or file name. To edit an inherited snippet, select the project that owns it in Settings.

## Manage snippets in Settings

Open **Settings > Agent & models > Snippets** (or click **Manage in Settings** at the bottom of the Snippets popup) to view, filter, create, edit, move, or remove snippets.

- Filter by **All scopes**, **Project**, **Space**, or **Global**, and switch the inspected project from the bar at the top.
- Edit the snippet text in the Markdown code editor, assign or clear its shortcut slot (with conflict and override hints), or move the snippet to another scope.
- If a snippet changes while you edit it, copy any text you want to keep before choosing **Revert** or **Reload**.
- Open a snippet file or folder in CodeAlta's code editor or your file manager.

## Snippets and agents

Agents manage snippets with `alta snippet`:

- `alta snippet list [--scope project|space|global] [--body]` — list visible snippets with effective shortcut resolution
- `alta snippet show <id> [--scope ...]` — show a snippet's metadata and full text
- `alta snippet create --title "<title>" [--scope project|space|global] [--shortcut 1-9] [--replace-shortcut] --stdin` — create a snippet
- `alta snippet update <id> [--scope ...] [--title ...] [--shortcut 1-9|none] [--stdin]` — update an existing snippet
- `alta snippet move <id> [--from ...] --to project|space|global [--replace-shortcut]` — move a snippet across scopes
- `alta snippet delete <id> [--scope ...]` — remove a snippet
