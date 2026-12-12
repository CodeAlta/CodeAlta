---
title: Memory and Instructions
---

# Memory and Instructions

CodeAlta gives every provider the same view of your project instructions and a glass-box persistent memory stored as plain Markdown files on your computer. Memories are scoped to a **Project**, a **Space**, or your **User** profile, stay inspectable and editable in **Settings › Memory**, and are never shared across providers or machines without your control.

## Settings and memories in CodeAlta Desktop

Open **Settings › Memory** (or type `/memory` in any prompt) to configure memory and browse everything CodeAlta remembers. A project selector at the top of the page defaults to your active workspace project (tagged `(current)`) and lets you switch to any other project — or **No project (Space & User only)** — to inspect its memories, index budget, and on-disk folder while keeping global `[memory]` settings clear. The page has two tabs:

- **Settings** controls global memory, the default mode for new sessions (**Read & learn**, **Read only**, or **Off**), the bounded index given at the start of each conversation (`60` lines / `6 KiB` by default, with a live usage meter), optional turn-level recall, the external-context guard, opt-in background extraction and hygiene, and one-time import from Claude Code.
- **Memories** lists every memory across scopes and types, shows a badge for items waiting for review or hygiene proposals, lets you search, sort, group, edit, restore from Trash, or promote a memory into shared repository instructions.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-memory-settings.webp" alt="Settings > Memory on the Settings tab showing the Memory toggle, Read & learn default mode, live index budget bar, auto-recall, and Hold what follows outside text guard" loading="lazy">
  <figcaption class="small text-secondary mt-2"><strong>Settings › Memory › Settings</strong>: global controls, live index snapshot budget, turn-level recall, and external-context guard.</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-memory-memories.webp" alt="Settings > Memory on the Memories tab showing the pending review banner, scope and type filters, sort and group-by controls, and the Markdown detail pane with Edit and Promote actions" loading="lazy">
  <figcaption class="small text-secondary mt-2"><strong>Settings › Memory › Memories</strong>: filter by scope or type, inspect or edit Markdown files, and promote durable facts into project instructions.</figcaption>
</figure>

Each session can also override its mode in the **Agent** chip below the prompt (**Read & learn**, **Read only**, or **Off**). Turning memory **Off** stops all further reads, writes, recall, and background jobs for that session; start a new session when you want earlier turns excluded from the model's context as well.

## Review triage at scale

Memories saved from sessions that read untrusted external content (web pages, browser tools, or non-allowlisted MCP servers), sandboxed sessions, cross-project writes to Space or User scope, or opt-in background extraction wait in `pending/` and are invisible to agents until you accept them.

To keep large review queues fast, CodeAlta groups waiting items into two tiers:

- **Ready to accept**: additive, low-risk project notes from clean sessions, pre-checked for one-click **Accept all routine (N)** (or **Reject selected**).
- **Needs individual review**: items held for a specific reason — such as external/web content, cross-project scope, sandbox origin, or overwriting a memory you wrote — shown unchecked with the host's reason so you validate them one by one.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-memory-triage.webp" alt="Pending review triage panel expanded with Ready to accept routine items and Accept all routine button above Needs individual review with an external-content warning" loading="lazy">
  <figcaption class="small text-secondary mt-2">Pending review groups low-risk routine items for one-click batch acceptance while isolating items that require individual validation.</figcaption>
</figure>

The **Memories** explorer also supports multi-select checkboxes (with **Select all**, **Move to Trash**, and **Restore** in Trash), **Sort by**, and **Group by** (Type, Origin, or Scope) with collapsible headers so hundreds of memories stay easy to scan.

## Promote a memory to project instructions

Personal memories stay private to your machine. When a project fact or convention should apply to everyone working on a repository, click **Promote…** on the memory to move it into a repository instruction file (`AGENTS.md`, `CLAUDE.md`, `.alta/rules/<slug>.md`, or `.claude/rules/<slug>.md`).

CodeAlta previews a hash-checked unified diff against the active worktree, applies the edit without committing so you review it like any other change, and optionally moves the local memory to `.trash/`.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-memory-promote.webp" alt="Promote to the instructions of the project modal showing the target selector for AGENTS.md, unified diff preview with base hash, Trash toggle, and Apply promotion button" loading="lazy">
  <figcaption class="small text-secondary mt-2">Promoting a memory previews a hash-checked diff against <code>AGENTS.md</code> or a rule file without committing.</figcaption>
</figure>

## Unified project instructions

CodeAlta loads project and user instructions through one deterministic pipeline across providers:

| Source | Scope | Notes |
| --- | --- | --- |
| `AGENTS.md`, `CLAUDE.md`, `.claude/CLAUDE.md`, `.github/copilot-instructions.md` | Shared per directory | Discovered worktree-first from the ancestor root to the working directory; largest file per directory wins. |
| `AGENTS.local.md`, `CLAUDE.local.md` | Local personal override | Appended after that directory's shared file. |
| `.alta/rules/**/*.md`, `.claude/rules/**/*.md`, `.github/instructions/**/*.instructions.md` | Rules | Files with `paths:` or `applyTo:` globs appear in a path-scoped manifest; files without globs load eagerly. |
| `~/.alta/AGENTS.local.md`, `~/.copilot/copilot-instructions.md` | User global | Loaded when the session reads the user home and the source is enabled. `~/.alta/AGENTS.md` stays scoped to Global Coordinator sessions. |
| `~/.claude/CLAUDE.md`, `~/.claude/rules/**/*.md` | Claude user instructions | The same rule globs apply. CodeAlta follows links in user rules, except to sensitive files or folders. It rejects links in project rules. |

- **HTML comments and `@import`**: block-level `<!-- ... -->` comments outside code fences are stripped (`strip_html_comments = true`), and `@path/to/file` imports inside the repository expand automatically (bounded to depth 4, max 32 files, secret-path denied). Imports outside the project root are blocked by default unless explicitly approved in your user `~/.alta/config.toml` under `[instructions.approved_external_imports]`.
- **Instruction receipts**: open **System Prompt** in a session to inspect exactly which instruction files were loaded, imported, delegated natively, truncated, or blocked.
- **User instructions**: [Other tools](workspace/settings.md#other-tools) controls the instructions and imports CodeAlta reads from Claude Code and GitHub Copilot. It does not change a provider's own loader.

### Claude Code interoperability

The [Claude Code provider](model-providers/setup.md#claude-code-settings) uses an **account folder** (`config_dir`, then `CLAUDE_CONFIG_DIR`, otherwise `~/.claude`). If it differs from the **Claude folder** in [Other tools](workspace/settings.md#other-tools), you get `CLAUDE.md` and `rules/` from both. Two paths to the same folder count once.

| Native loading | Account folder | Project files | Account files | Claude folder files |
| --- | --- | --- | --- | --- |
| On (default) | Same | CLI | CLI | Same files |
| On | Elsewhere | CLI | CLI | CodeAlta |
| Off | Same | CodeAlta | CodeAlta | Same files |
| Off | Elsewhere | CodeAlta | CodeAlta | CodeAlta |

Set `disable_claude_mds = true` on the provider or put `"CLAUDE_CODE_DISABLE_CLAUDE_MDS": "1"` in the `env` object of a Claude settings file to hand loading to CodeAlta. The CLI uses the first value it finds in `--settings`, project `.claude/settings.local.json`, project `.claude/settings.json`, account `settings.json`, then the launch environment.

Turning off `other_tools.claude.instructions` skips only the Claude folder files CodeAlta would load, even when it is also the account folder. It cannot stop the CLI from loading them.

While CodeAlta Memory is active, CodeAlta disables Claude Code's auto-memory unless you set `use_native_memory = true`.

## Scopes, privacy and safety

| Scope | Disk folder under `~/.alta/memory/` | Visibility |
| --- | --- | --- |
| **Project** | `projects/<repo-key>/` | Shared across all [worktrees](worktrees.md) of the same repository; never visible to other projects. |
| **Space** | `spaces/<space-id>/` | Private to that [space](spaces.md); can be turned off per space in Space settings. |
| **User** | `user/` | Personal preferences shared across your projects and spaces. |

- **Prompt-cache stability**: each conversation captures a bounded snapshot of its memory index (grouped once by scope and type, with plain human-readable IDs) at the start of the context window and keeps it byte-identical across turns and restarts, refreshing only on compaction or a new session.
- **Interactive user sessions only**: memories are only created or updated from real user–LLM conversations — never from sub-sessions, agent-created sessions, automations, workflows, or non-human turns (such as background-job or reminder wakes), which remain read-only for memory.
- **Secret scanning**: every save, edit, import, and background pass runs a fail-closed secret scanner that rejects credentials and known machine secrets before anything is written to disk.
- **Confidential and sandboxed sessions**: pseudonymized (confidential) sessions neither read nor write memory. [Sandboxed](sessions/sandbox.md) sessions may read/search project scope only and their saves always wait in `pending/`.
- **Reversible deletes**: deleting a memory moves it to `.trash/` (restorable in **Memories › Trash** and purged after 30 days).

## Opt-in background extraction and hygiene

Automatic background work is **off by default** so CodeAlta never spends tokens unexpectedly.

- **Background extraction** (`auto_extract = true`): extracts durable facts from idle interactive sessions using a zero-tool call on the space's `quick` model tier and places candidates into `pending/` for review.
- **Hygiene consolidation** (**Run hygiene check now**, or `auto_consolidate = true`): audits a scope in a single zero-tool call on the `quick` tier (paired with deterministic checks for relative dates and missing repository paths) and emits reviewable proposals — exact duplicate merges and date cleanups grouped under **Routine cleanups** for one-click apply, and stale-archival or update proposals under **Needs individual review**.
- **Privacy and budget caps**: background calls respect the space's allowed providers, refuse crossing from a local provider to a cloud provider unless `allow_cross_provider_background = true`, back off on provider quota limits, and stop at `max_background_runs_per_day` (default `20`).

## Using `alta memory`, Code Mode and TUI

Agents and scripts interact with the same memory store through `alta memory` (and through `alta.memory.*` inside [Code Mode](sessions/code-mode.md) `exec` scripts):

```text
alta memory list [--scope project|space|user] [--type user|feedback|project|reference]
alta memory read <id> [--scope ...]
alta memory search "<query>" [--scope ...] [--limit 5]
alta memory save --scope project --type feedback --name "..." --description "..." --stdin
alta memory delete <id> [--scope project]
alta memory promote <id> --target agents|claude|alta-rule|claude-rule
```

- Every command enforces the same host authority, confidentiality, sandbox, and secret-scanning rules whether called directly or through `exec`.
- In **CodeAlta TUI** (`altatui`), agents get the same project instructions, memory snapshot, and `alta memory` commands (using a fast file-scan fallback when the desktop search index is unavailable).
- In **CodeAlta CLI** (`altacli`), `altacli run` disables memory by default (no memory snapshot, turn-level recall, `alta memory` commands, or provider native auto-memory) so scripts and headless runs do not rely on or maintain persistent memory; pass `--enable memory` (or `--enable all`) to activate read-only memory access for a run (`altacli` keeps global state read-only). `altacli acp` keeps read-only memory enabled for interactive editor sessions (pass `--disable memory` to turn it off), and `altacli alta memory ...` inspects memories directly from the command line.

## Configuration reference

Settings are stored in `~/.alta/config.toml` (a repository's `.alta/config.toml` may set `[memory] enabled = false` to disable memory for that repository, but can never override global switches on or approve external `@import` paths):

```toml
[instructions]
max_bytes = 0                        # 0 = warn at 128 KiB; > 0 enforces UTF-8 line-boundary ceiling
strip_html_comments = true
enable_imports = true

[instructions.approved_external_imports]
# "github.com/org/repo" = ["~/.alta/shared-rules.md"]

[memory]
enabled = true
default_session_mode = "read_write"  # read_write | read_only | off
index_max_lines = 60
index_max_bytes = 6144
auto_recall = false
auto_recall_max_items = 3
auto_extract = false
extract_idle_minutes = 10
extract_min_turns = 2
auto_consolidate = false
consolidate_min_hours = 24
consolidate_min_sessions = 5
ignore_external_context = true
trusted_mcp_servers = []
allow_cross_provider_background = false
max_background_runs_per_day = 20
```
