# Catalog, configuration and state

`CodeAlta.Catalog` owns the durable state of the user: configuration, projects, spaces, the session-view records of
journals, the application database and the editable text files. It has no UI and no provider code. Paths come from
`CatalogOptions`; nothing derives them elsewhere.

## Global root and instance state root

Two roots, because two instances may run on one profile:

- The **global root** (`CatalogOptions.GlobalRoot`, `~/.alta` by default) holds what the user configures and every
  instance shares: settings, credentials, projects, spaces, prompts, skills, plugins, caches.
- The **state root** (`CatalogOptions.StateRoot`) holds what one running instance alone writes: sessions, the
  application database, view state, drafts, scratchpads. It is the global root for the normal instance and `~/.alta/dev/`
  for the developer instance (`--dev`, `CodeAltaInstanceProfile` in `CodeAlta.Hosting`).

Why: two processes must never write the same journal or database, but a developer instance must see the user's real
providers, prompts and plugins. Each instance holds the lock of its state root (`alta.lock`), so one instance of each
kind runs at a time. The command line runs beside an instance on the same state root without that lock: it writes only
the journals of its sessions (with a private database), names them in markers, and the lease of each session keeps one
writer per session ([runtime](runtime.md#sessions-shared-with-other-processes)). A host with a separate state root only creates the coordinator
`AGENTS.md` of the global root when it is missing, and on its first run seeds its view state from the normal instance's
per-project provider preferences.

| Under the global root | Owner |
| --- | --- |
| `config.toml` | `CodeAltaConfigStore`: settings, providers, plugins, automations of the user. |
| `mcp.json` | MCP plugin: server connections ([MCP](mcp.md)). |
| `auth/` | Provider auth managers: subscription credentials, token caches. |
| `projects/`, `spaces/`, `labels/` | `ProjectCatalog`, `SpaceCatalog`, `LabelCatalog`: one Markdown file per project, space or label. |
| `prompts/`, `skills/`, `plugins/`, `plugin-data/` | Prompt resources, skills, source plugins, what plugins store with `Services.State`. |
| `external-plugins/` | Installed [Git plugins](plugins.md#external-plugins) and local approvals, including those of projects. `ProfileStorageScanner` counts them under `extensions`. |
| `cache/` | Rebuildable data: model metadata, plugin builds, downloaded tools and models (`speech/`, `search/`, `runtime/`). |
| `worktrees/`, `color-schemes/` | Session worktrees (by default), desktop color schemes. |

| Under the state root | Owner |
| --- | --- |
| `sessions/yyyy/MM/dd/<id>.jsonl`, `<id>.attachments/` | Session journals and their files ([runtime](runtime.md#journals-are-the-source-of-truth)). |
| `sessions/leases/<id>.lease` | `SessionLeaseStore`: the process that runs or shows a session holds an open handle on its lease, so no other process runs or changes it; the system releases it when the process ends. Never removed by retention. |
| `sessions/leases/<id>.moved` | `SessionRelinquishmentStore`: a session frozen for a move to another machine, or given to it. Written by rename by the holder of the lease; every writer checks it once it holds the lease, so the session stays read-only here. Never removed by retention. |
| `fleet/moves/` | `SessionMoveTransactionStore`: the state of each move on this side (offered, prepared, committed, finished, aborted), the write-once decisions of this machine as arbiter, and the bundles (`bundles/<move-id>/`). |
| `sessions/markers/<id>.json` | `SessionMarkerStore`: a process without the database (the command line) names each journal it writes there; the instance lists those sessions, then deletes the markers. Written by rename, never read as journals, never removed by retention. |
| `data/alta.sqlite3`, `data/backups/`, `data/search.sqlite3` | `ApplicationDatabase` and its copies; the desktop search index (derived). |
| `saved_statistics_after_deleted_sessions/` | `StatisticsArchiveStore`: statistics of retired sessions (see below). |
| `ui-state.yaml`, `saved_prompts/` | `SessionViewCatalog` view state, `PromptDraftStore` unsent drafts. |
| `scratchpad/` | Files where agents write down long instructions; named in the session context; files unchanged for a week are removed at startup. |
| `automations.json`, `work_items.json` | Desktop automation state; links of tasks and plans to sessions. |
| `alta.lock`, `mcp_url.txt` | The instance lock, the address of the desktop MCP server while it runs. |

Protocol traces stay under the global root (`sessions/traces/`). Journals, traces, auth files and caches hold prompts,
tool output, paths and credentials: they are private user data.

## Project-local state

| Under `<project>/.alta/` | Content |
| --- | --- |
| `config.toml` | Project overrides, environment and CLI profiles of its sessions (`[env]`, `[identity.cli.*]`), project automations, the archive policies of its sessions (`[[sessions.archive_policies]]`), `[search] enabled`. |
| `issues.toml`, `local/issues.toml` | Views of the issues and of the pull requests (`[<service>.pull_requests]`), and the Jira link of the team; the user's own on top (`local/` is git-ignored). |
| `mcp.json`, `plugins/`, `plugin-data/`, `skills/`, `prompts/` | Project MCP servers, plugins, plugin data, skills, prompts. |
| `plans/`, `tasks/` | Plans and follow-up tasks, Markdown with a front matter. |
| `projects.toml` | The project map of a repository: its sub-projects and their labels (see Projects below). |
| `worktrees/` | Worktrees kept inside the repository when the user chose so (git-ignored). |

Skills are also read from `.agents/skills/` of the project and of the home folder.

## Configuration

`config.toml` of the user is the one settings file; a project's `.alta/config.toml` overlays what it may override
(providers, plugins, skills disablement, which is additive: a project cannot re-enable a globally disabled skill).
`CodeAltaConfigDocument` maps its tables, each read by a typed method of `CodeAltaConfigStore`:

| Table | Holds |
| --- | --- |
| `[chat]`, `[providers.<key>]` | Default provider; provider definitions (`type`, `enabled`, `model`, credentials by environment variable name). |
| `[plugin_sources.<package-id>]` | The Git repository, folder and revision of an external plugin (below). |
| `[plugins.<id>]` | Enablement, `required`, the settings the plugin declares (one key each, written by `PluginSettingsStore`), plus plugin-owned policy (`[plugins.mcp]`, `[plugins.mcp.servers.*]`) the store does not model. |
| `[skills]`, `[tools]` | Disabled skills and the folders of skills added for every space; tools every session does without. |
| `[sessions]`, `[review]`, `[commits]`, `[external_writing]`, `[work_items]` | Title mode, prompt suggestions and archive policies; review before commit; co-author trailer; the attribution of what agents write in other systems; tasks and plans. |
| `[worktrees]`, `[storage]`, `[speech]`, `[search]` | Where worktrees go; scratchpad and session retention; desktop speech and search. |
| `[models]` | Model tiers and fallback (below). |
| `[automations.<guid>]` | Desktop automations, read and written by the desktop, kept by every typed save. |
| `spaces = [...]` on a resource, `[skills.spaces]`, `[prompts.spaces]` | The spaces of providers, MCP servers, plugins, skills and prompts. |

- Defaults are not written, and a table left empty is removed, so the file holds only what the user chose.
- The bundled template (`src/CodeAlta.Catalog/DefaultConfig/config.toml`, every provider disabled) is written only when
  the file is missing; an existing file is never reconciled with new defaults. A provider entry without `enabled` is
  enabled; one with missing credentials is skipped at startup and stays in the file.
- Session-specific choices (provider, model, effort, tier, mode, labels) are not configuration: they live in the local
  state of the journal, so a session keeps them when defaults change.
- **Archive policies** (`SessionArchivePolicy`, `[[sessions.archive_policies]]`) are read from the user's file, for every
  session, and from the file of each project, for its own sessions (`LoadGlobalSessionArchivePolicies`,
  `LoadProjectSessionArchivePolicies`): a policy is a team's, committed with its repository. A policy that names neither
  labels nor automations, or neither an age nor a number to keep, is not read. `SessionArchivePolicyService` (desktop:
  `DesktopSessionArchivePolicies`, after the restoration, then hourly) archives, never deletes, through
  `SetSessionArchivedAsync` with the children, so its refusals (work, questions, queued prompts) apply; it leaves out the
  sessions `SessionRetentionProtection.IsSessionKept` names (open, bookmarked, claimed) and every session while an owner
  is not ready. A policy of a project archives nothing outside its project: it does not apply to a session with a session
  below it that is not of the project, and the archive checks that again on the family it takes
  (`ArchiveSessionFamilyWithinProjectAsync`), which can hold a session started, forked or moved since the sessions were
  listed. Why archive and not retention: the result of a run stays findable, and retention keeps deleting by age. The policies of a file change one at a time under its lock (`AddGlobalSessionArchivePolicy`,
  `RemoveGlobalSessionArchivePolicy` and their project forms), from Settings › Storage and `alta session archive-policy`.
  Those of the user's file are a setting of the user (`sessions.archive_policies`): a change by anyone but the window is
  told to it with a way to take it back (`IAltaSettings.Announce`), again to each page that starts watching until one says it showed it, and a
  host without a window does not change them. The file of a project whose folder holds the profile, as the home folder
  does, is the user's file (`IsGlobalConfigOfProject`): it is guarded and told as such.
- MCP connections are JSON (`mcp.json`) so they stay compatible with other clients; TOML only overlays policy.
- **Overlays.** `CatalogOptions.Config` (`CodeAltaConfigOptions`) tells every store built from those options how to read
  the user's configuration: the file, or none (`IgnoreUserConfig`), then each `CodeAltaConfigOverlay` in order (the
  `CODEALTA_CONFIG_CONTENT` variable, then the `-c key=value` of a command line), tables merged key by key and the later
  layer winning on values and arrays; a strict reading that rejects settings no part of CodeAlta reads; and a read-only
  store whose saves fail. Overlays are never written, errors name the layer at fault, and a project file still overlays
  the result. Why options and not a mode of the process: a headless run reads the user's settings without changing
  them while Desktop runs on the same file. A plugin that reads its own table of the file (MCP and `[plugins.mcp]`)
  is given the text the store composes (`McpPluginOptions.GlobalConfigContent`), so that the overlays reach it too.

### Plugin sources

A source declares **what to install**. It grants no permission to build it. `PluginSourceConfig` reads one table per
package from the profile's `config.toml` or a project's `.alta/config.toml`. Overlays cannot declare sources. A project
sharing the profile file has no second claim on it. IDs must be unique ignoring case and portable across filesystems.
Use 1–64 ASCII letters, digits, dots, underscores or hyphens, starting with a letter or digit. Quote an ID containing
dots: `[plugin_sources."team.notes"]`.

Only these lowercase keys are accepted. `PluginSourceSpec` validates their string values:

- `git` (required): HTTPS or SSH, without embedded credentials, query, fragment or local path. An SSH user is allowed.
- `path`: a literal, case-sensitive relative directory with portable names and `/` separators, no glob or `..`.
  Omitted or empty means the repository root. One file cannot name the same normalized repository and path twice.
- `branch` or `tag`: at most one short Git name, not a `refs/` path or revision expression. With neither and no pin,
  installation resolves the remote's `HEAD`.
- `commit`: a full 40-digit hexadecimal commit ID. It fixes the install revision even beside a branch or tag, which
  still tells the update checker where to look. A commit alone has no update channel.

Project inheritance replaces a **whole entry** by ID, never individual fields. `PluginSourceOwner` keeps the declaring
root, scope, file and revision of its unmerged text. The nearest project claim wins, even an invalid or pending one;
a local folder and declaration at the same root conflict rather than override each other. Global scope stays separate.
The ordinary `[plugins.<id>]` policy still applies: an ancestor's `enabled = false` survives a nearer declaration, and
`RemovePluginEnabled` clears the override without dropping `required`.

`CodeAltaConfigStore.SavePluginSources` edits explicit tables in one owning file under its config lock. It rereads
and checks the expected revision, validates the batch and rechecks the file before replacement, preserving unrelated
text and plugin settings. It refuses linked paths, stale, ignored or read-only files, edits through an inheriting
child and new IDs already claimed by local folders.

### Shared-file rules

Several stores, both instances and the user's editor write the same files. The rules:

- **One writer at a time.** Every save reads, changes and writes under `ConfigFileLock`, a named system mutex derived
  from the path, shared across processes. Writers outside the store take the same lock
  (`CodeAltaConfigStore.EditConfigFile`, `LockConfigFile`).
- **Saves keep what they do not model.** Typed saves edit the table model of the existing file, so unknown keys,
  plugin policy, key order, line endings and end-of-line comments stay. The table model drops the comments on lines of
  their own: `ConfigComments` puts them back, with their blank lines, above the same table or setting, or above the next
  one when the save removed theirs (a value back to its default); a comment of the user is moved, never lost.
  `ConfigTableSyntax` edits one value in the text when the layout must stay exactly as it is (space assignments, MCP
  policy, issue views).
- **Readers take no lock**, so a write publishes with `StagedFileReplacement` (a rename with POSIX semantics):
  a reader finds the old file or the new one, never none, which it would read as an empty configuration. `File.Replace`
  is not used for these files because it moves the target away first.
- **Editable documents** (`TextFileCodec`) save against the raw-byte revision they loaded: a stale save conflicts
  instead of overwriting, encoding, BOM and line endings are preserved, and invalid bytes are refused rather than
  replaced. This is cooperative: a writer outside the codec can still race the final check, so a revision is not an
  authorization token.
- Project and space files are edited over the bytes that were read (`ProjectCatalog.UpdateSpacesAsync` writes only the
  `spaces` line); a file changed meanwhile is read again.

### Reads and the cache of the parsed files

Configuration is read on paths that run with every prompt (title mode, disabled tools, tiers, space assignments).
`CodeAltaConfigStore` and `ProjectCatalog` therefore keep what each file parses to (`ParsedFileCache`, per store
instance) and parse again only when the file's stamp (existence, length, last write time) changed. A file written in
the last three seconds is compared by content at each read, since two writes within a clock step can leave the same
stamp. A file that does not read or parse is never kept, so every read reports the error again. `LoadGlobal()` and
`LoadProject()` return deep copies the caller owns; the narrow reads return values. Every save reads its file again
under its lock and forgets what the store kept.

### Model tiers and fallback

`[models.tiers]` lists, for `complex`, `standard` and `quick` work, ordered targets
`<provider>:<model>@<effort>,<effort>`: the provider is a configured key, which names an account, and efforts are in
order of preference. Up to eight user-defined tiers follow in `[[models.custom_tiers]]` (`name`, optional `label` and
`description`, and `models`). `[models.fallback]` (`enabled`, off by default; `on = ["quota", "unavailable"]`) says whether a
failed run continues on the next target ([runtime](runtime.md#provider-fallback)).

```toml
[models.tiers]
complex  = ["claude-code:opus@high,xhigh", "codex:gpt-6.1@xhigh"]
standard = ["claude-code:opus@medium", "codex:gpt-6.1@medium"]
quick    = ["claude-code:haiku@low"]

[[models.custom_tiers]]
name = "review"
label = "Review"
description = "Review changes with another model family."
models = ["codex:gpt-6.1@high"]

[models.fallback]
enabled = true
```

- `ModelTierResolver.Resolve` gives the first target whose provider is enabled, ready and lists the model, with the
  first effort the model supports. A missing or unready provider is skipped, never a validation error.
- `ModelTierScope` is what a session uses: the tiers of its space when the space sets its own (`new_sessions.tiers` or
  `new_sessions.custom_tiers`, with its own `new_sessions.fallback`), else the global ones, filtered to providers of the space.
- The tier of a session is part of its local state, not configuration.
- `[models.adaptive]` (`AdaptiveModelSettings`) sets Adaptive up, for every space: its levels (`low`, `medium`, `high`,
  `max`) each name the model of the turns and the critics that review its changes, of any provider, independent of the
  tiers; `level` is the default level. A session can be put on it only once a level is set
  (`ModelTierScope.IsAdaptiveReady`) ([runtime](runtime.md#adaptive-turns)). The keys of the first version (`code`,
  `escalate`, `recheck`) are read and ignored, so that its files still load. `AdaptiveProposals` turns the models of
  the ready providers into the tested levels the settings offer.

## Projects

`ProjectCatalog` keeps one `<slug>.md` per project under `projects/` (legacy `<slug>/readme.md` is still read): a stable
id, slug, name, path, archive state and the ids of its spaces besides the default one, and what the user chose for it
alone and keeps out of its repository (its sandbox, its added folders of skills). The current directory at launch
is offered as an in-memory project until a session is created for it. A filesystem root is a valid project.

The working directory of a session ties it to its project; a session in a git worktree records the worktree beside it
(`worktreeDirectory` of its summary).

**Sub-projects.** A repository declares folders of it as projects in its project map, `<project>/.alta/projects.toml`
(`ProjectManifest`): keys, relative paths, labels, `optional`, `write`. `ProjectCatalog.LoadAsync` reads the maps of
the projects and adds their sub-projects, then the maps of those sub-projects (nested maps), down to
`ProjectManifest.MaximumDepth` levels; they are computed, not copied. A sub-project of a nested map inherits from its
repository and from what that one inherits.

- **Identity.** The id of a sub-project derives from the id of its repository and its key
  (`DeriveSubProjectId`), so it is the same before and after its file is written, and a folder that moves keeps it.
  Nothing is written to `projects/` until the user uses a sub-project or sets something of it (a session, hide,
  sandbox, a label); a folder added by hand is recognized by its path and keeps its file and id.
- **Overlay, not copy.** What the map gives (parent, sub-path, labels of the map, the repository's spaces, sandbox and
  added skill folders as fallbacks, the folders it inherits its setup from) are computed properties of
  `ProjectDescriptor`; a save writes the user's values (`ForFile`), so the file never freezes what the map says.
- **Any folder.** The repository is the folder of the map, not the git top level: a sub-project can be a git
  submodule, whose git operations (worktrees, Changes) are its own.
- **Bounded reads.** The map is parsed once per text (`ParsedFileCache`) and the state of its folders is kept for that
  text; only missing folders are looked at again. A load walks no repository. A map with mistakes costs the entries
  at fault (`Problems`), never the load.
- **One owner.** A load takes the folders from the outside in, so every map that can declare a folder is read before
  it: a folder two maps declare belongs to the nearer repository, one project and one group per folder, and the outer
  map reports the entry it lost. A map deeper than the bound, or whose folder is, through a link, one whose map is
  read already, is not read and says why (`map.tooDeep`, `map.loop`): no walk is endless.
- Labels of a map are served by `LabelCatalog` beside the user's, read-only, with ids `<repository slug>.<key>`.
  `ProjectManifestEditor` edits the map one table at a time (`ConfigTableSyntax`) under `ConfigFileLock`, and refuses a
  change that would add a problem.

## Spaces

A space is a named group of projects and a setup for their sessions. `SpaceCatalog` keeps one Markdown file per space
under `spaces/`: the file name is the id (derived from the first name, kept on rename), the front matter has `name`,
`icon`, `color`, `order` and optional settings, the body is the description. The default space (`default`) holds every
project, comes first, cannot be deleted, and has a file only when it is customized. A file that cannot be read as a
space is left out, never hiding the others; an invalid value written by hand is dropped with the rest kept.

Space settings (`SpaceSettings`): `new_sessions` (agent prompt, tiers, fallback), `identity` (Git author and signing,
SSH key, GitHub CLI profile, Jira, CLI profiles), `tools.disabled` and `skills.folders`. Only paths and names of environment variables
are stored, never a secret.

- **The space of a session** is fixed at creation and recorded in the first line of its journal (`space_id`): the
  calling session's space for an agent, the shown space for the window, the project's only space for an automation. A
  session without one (older, or from the TUI) is in its project's space when the project has exactly one, else in the
  default space. `SpaceCatalog.ResolveSessionSpace` applies these rules and never throws for what a journal says.
  Why fixed: a session must never gain, mid-life, providers, tools or an identity its space did not give it.
- **Resources per space.** Providers, MCP servers, plugins, skills and prompts carry an optional `spaces` list in
  `config.toml`; absent means every space (`SpaceScope.IsAvailable`). `SpaceFilter` is what a session's space has,
  applied before global and project enablement, so a project cannot bring into a space what the space does not have.
  Only the window writes these lists.
- **Identity.** On hosts that apply space identities, `SessionIdentityResolver` builds one process environment from
  the space identity, then the project's CLI profiles, then the project's `[env]`. The project configuration inherits
  the monorepo's settings; the CLI profile validator and scoped secret resolver apply to `[env]` too. A shadowed
  assignment is not resolved. The attachment keeps the resulting environment for the processes of the session, with the
  variables the session set for itself (`alta environment set`, kept in memory) over it. A profile separates accounts;
  it is not a sandbox.

Which space a window shows, and its tabs, belong to the page's local storage, not the catalog.

## Labels

A label names a group of projects inside a space, or a group of sessions inside a project; labels nest. `LabelCatalog`
(reached as `SpaceCatalog.Labels`) keeps one Markdown file per label under `labels/`, written as spaces are: the file
name is the id, kept on rename and move; the front matter has `name`, `icon`, `color`, `order` among its siblings,
`parent`, `favorite`, `space` and `for: sessions` (`LabelDescriptor.Target`). A project names its labels in its own
file (`labels`), edited one line at a time as `spaces` is (`UpdateLabelsAsync`); a session names its labels in the
local state of its journal (`labels`), changed by `SessionRuntimeService.SetSessionLabelsAsync` and listed by the session
list (`local_labels`).

- **Only a top-level label has a space**; the labels under it are in the same one. Why: a tree split across spaces
  would show its branches in spaces where their parent is missing. A label without a space is in every space
  (`SpaceScope.IsAvailable`).
- **One catalog, two trees.** A top-level label is for projects or for sessions, chosen at its creation; the labels
  under it are the same, and a label does not move to the other tree. Why one catalog: a label of sessions has what a
  label of projects has (name, icon, color, what it stands for, space, sub-labels) and the same pages and commands; a
  label of sessions never shows in the tree of the projects, where an empty label is a group of its own.
- **A session keeps the id of a deleted label of sessions**, which is shown nowhere: deleting a label writes no journal.
  An automation finds the label it names, or creates it for sessions (`GetOrCreateForSessionsAsync`), at the start of
  each run.
- **Reads never fail on the tree.** A parent that does not exist, that makes a loop, or that puts a label deeper than
  `LabelDescriptor.MaximumDepth` is read as none; the labels are listed in the order of their tree.
- **Deletes cascade without losing projects.** A deleted label leaves the project files and its sub-labels take its
  place; a deleted space deletes its labels, which would otherwise name a missing space and show nowhere.
- Every copy of a project goes through `ProjectDescriptor.Copy`, so that an editor that saves a whole project file
  (CodeAlta TUI's details) keeps the lines it does not show.

## The application database

One SQLite file per instance, `<state root>/data/alta.sqlite3`, owned by `ApplicationDatabase` (one per host, shared
with the session catalog and the plugin runtime). It holds the session projections, bookmarks, provider caches of
external conversation headers, and the tables of plugins.

It is **not a cache that may be deleted**: plugin tables hold data that cannot be rebuilt (statistics of deleted
sessions), and bookmarks point to the sessions of one instance. Nothing deletes the file.

- **Concurrency.** WAL mode, so readers never wait for the writer. Writes go one at a time through a FIFO queue, each a
  `BEGIN IMMEDIATE` transaction; a write that awaits another write is refused, since it would wait for the queue it
  holds.
- **Owners and versions.** Each user (`session_cache`, `plugin:<id>`) records its schema version in `app_meta` and
  migrates under its table prefix; objects outside the prefix are refused. A version from a newer build is an error,
  not a downgrade; owners whose data is derived (the session list) drop and rebuild their tables instead.
- **Damage.** Malformed or missing files are never deleted: derived tables are rebuilt first; otherwise the file is moved
  aside and replaced by the newest valid copy, as a new `Generation`, and plugins migrate again. Replacement waits for
  the service's connections to close on every platform, because an old connection would remove the new file's WAL/SHM.
- **Copies.** `data/backups/`, made with the SQLite backup API about daily and checked; a copy records its copy number,
  so a restored file is recognized after a restart.

**Session projections.** The session list (`SessionJournalSqliteCache`) and the session index
(`SessionJournalIndexStore`) let normal operation work without reading journals (see
[runtime](runtime.md#journals-are-the-source-of-truth)). A row is the projection of its journal only at the journal's
stamp: writers append to the journal first, then write the row with the stamp taken under the journal gate; a reader
that finds another stamp reprojects. A listing reads named short columns; per-session detail (provider state, last
state record) is a separate table read for one session. The journals stay authoritative: every table here is made again
from them when missing, damaged, replaced or from another layout.

**Statistics archive.** `StatisticsArchiveStore` keeps the statistics of retired sessions in its own file under the
state root, with an initialized marker. It is irreplaceable, so it never goes through the recovery of the application
database, and its loss requires explicit repair instead of a silent fresh start.

## Other stores

- `SessionViewCatalog` owns `ui-state.yaml`: open sessions, selection, project preferences, and frontend-owned trees
  (`frontend_layouts`, `logical_tabs`) that every frontend preserves even when it cannot render them. Malformed YAML is
  an error, never dropped data.
- `PromptDraftStore` owns unsent text; `PromptImageAttachmentStore` copies prompt images beside the journal with
  create-new semantics, never overwriting.
- `PromptResourceStore` owns agent and system prompt files: built-in prompts cannot be written, project scope never
  falls back to global, linked path components are refused.
- `SkillManagementService` creates skills and edits skill enablement; skill discovery is in [skills](skills.md).
