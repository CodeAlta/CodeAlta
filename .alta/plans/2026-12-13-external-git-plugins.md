---
title: Distributed Git-sourced plugins (Issue #315)
status: draft
created: 2026-12-13
summary: Evaluates and designs decentralized Git-sourced plugin distribution for CodeAlta (#315) — repo + optional branch/tag/commit + subpath in global/project/monorepo config.toml, clean disk materialization reusing the existing SourcePluginPackage runtime, hardened Git fetching and fail-closed trust, update verification and selective upgrades via `alta plugin` and Settings > Plugins, and concise external-plugin UI warnings.
---

# Distributed Git-sourced plugins (Issue #315)

This document evaluates the opportunity to solve [CodeAlta#315 ("How to share plugins")](https://github.com/CodeAlta/CodeAlta/issues/315) and lays out a concrete, idiomatic design and phased implementation plan for CodeAlta.

---

## 1. Opportunity Evaluation

### Why #315 is worth doing (even after closing #176 and #177)

On 2026-12-13, [#176 (skill registries)](https://github.com/CodeAlta/CodeAlta/issues/176) and [#177 (curated MCP registry)](https://github.com/CodeAlta/CodeAlta/issues/177) were closed because adding a skill (Markdown) or an MCP server (a few lines in `mcp.json`) is lightweight and trivial for an agent to configure directly.

Source plugins are fundamentally different:

1. **Multi-file compiled .NET packages with an evolving host API.** A source plugin is `plugin.cs` plus optional C# files, JS/CSS modules, icons/cover images, `README.md`, `skills/`, and `prompts/`, compiled against the host's .NET 11 SDK and assemblies. Because the plugin API can evolve between CodeAlta releases, users need a low-friction way to check for and apply upstream plugin updates.
2. **Real team & multi-repo sharing gap.** Today, sharing a plugin such as [`windischb/codealta-repo-browser`](https://github.com/windischb/codealta-repo-browser) requires manually cloning into `~/.alta/plugins/<id>` and periodically running `git pull` + **Build and reload**. For an engineering team using the same internal plugins across dozens of repositories — or across sub-projects in a monorepo — copying plugin source into every `.alta/plugins/` folder does not scale and causes version drift.
3. **Declarative, Git-reviewed pinning.** As noted by `@kzu` in #315, pointing `config.toml` at a Git repository + ref + subpath gives teams an explicit version bump and code-review point inside normal pull requests, without vendoring plugin source code into every consumer repo.
4. **Decentralized Git avoids centralized registry risk.** The main concern raised in #315 is trust: running an official public CodeAlta marketplace/registry creates a review bottleneck and a false implication of security endorsement (especially because plugins can pull arbitrary NuGet `#:package` dependencies). Supporting **any Git repository** (public GitHub/GitLab/Bitbucket/Azure DevOps or private corporate SSH/HTTPS repos) solves individual and team sharing with **zero central infrastructure** and **zero implicit CodeAlta endorsement**.

### Verdict

**Strong yes** for **decentralized Git-sourced plugins** declared in `config.toml` (global, project, or monorepo sub-project), materialized cleanly on disk so the existing plugin runtime handles them identically, with fail-closed trust, lightweight upgrade verification, `alta plugin` live commands, and clear, concise UI controls and warnings.

### Explicit Non-Goals (v1)

- **No CodeAlta-hosted public registry or marketplace server.** No central index, no "verified publisher" badge, no remote discovery API.
- **No runtime sandboxing illusion.** As documented in [plugins.md](doc/plugins.md), plugins are unsandboxed .NET code compiled with MSBuild/NuGet and loaded into the host process; safety comes from **explicit user trust, pinning, visibility, and fail-closed defaults**, not a leaky sandbox.
- **No silent auto-fetch or auto-update on startup.** Opening a cloned repository or restarting CodeAlta must never silently download, compile, or execute new external code.
- **No mandatory custom manifest file in plugin repos.** Any repository with `plugin.cs` at the root or in one or more subdirectories works out of the box.
- **No symlink-based remote distribution.** Materialized snapshots are plain files (`DesktopPluginModules` explicitly forbids symlinks/reparse points for path-escape safety).
- **No new TUI interactive management dialogs in v1.** Per [AGENTS.md](AGENTS.md), new UI goes in CodeAlta Desktop; TUI, `altacli`, and `altanode` automatically load already-approved materialized external plugins through the shared `CodeAlta.Plugins` runtime.

---

## 2. Ecosystem Comparison (Homebrew & Peers)

| Ecosystem | Mechanism | Strengths to Borrow | Pitfalls / Mismatches to Avoid |
| --- | --- | --- | --- |
| **Homebrew** (`brew tap`, `outdated`, `upgrade`, `pin`) | Git repos ("taps") holding one or many formulas; local tap clone shared across packages; separate `outdated` check vs explicit `upgrade` + `pin`. | 1. **Check vs apply separation**: read-only update checks (`outdated`) vs explicit, selective `upgrade`.<br>2. **One cached clone per repo** serving multiple plugins via subpaths.<br>3. **Multi-plugin discovery** when adding a repo that hosts several plugins.<br>4. **Pinning** to stop accidental upgrades. | Global-only scope (no project/monorepo config hierarchy); mandatory `homebrew-*` naming and bespoke Ruby formula DSL. |
| **GitHub Actions** (`owner/repo/path@ref`) & **`gref.sh`** (`[host/]owner/repo@ref:path`) | Direct Git addressing with repo, ref (tag/branch/SHA), and subpath; teams pin to full 40-hex SHAs with a comment or tag. | 1. **Zero central registry**.<br>2. **Explicit PR bump + review point** in config.<br>3. **Convenient shorthand input** in UI/CLI (parsed into structured TOML). | Single untyped `@ref` string is ambiguous when a branch and tag share a name or when checking whether a tag has newer semver releases vs tracking a branch tip. |
| **Cargo / uv / npm** Git deps + lockfiles | Structured `{ git, branch \| tag \| rev }` in manifest + resolved commit SHA in lockfile. | 1. **Typed ref kinds** (`branch`, `tag`, `commit`) make update semantics unambiguous.<br>2. **Resolved SHA separation** ensures deterministic offline runs and detects unexpected tag movement. | Committing a separate `.alta/plugins.lock` file adds merge-conflict noise for small repos (see Section 4 for optional inline `commit` pinning). |
| **Neovim `lazy.nvim`** (`lazy-lock.json`) | Git-sourced plugins in a managed directory, lockfile of exact SHAs, UI with "Check updates" (commit log/delta) and selective "Update". | Best-in-class developer UX for Git-sourced plugins: clear per-plugin update badges, commit delta / diff inspection before applying, selective upgrades. | Auto-installing on startup without approval would be unsafe for CodeAlta project configs. |
| **VS Code / Claude Code marketplaces** | JSON marketplace catalogs + per-extension trust prompts. | Clear source badges distinguishing third-party extensions from built-in/local ones; concise trust callouts at install time. | Central registry ownership and implied vetting liability. |

### The Homebrew "Tap" Question: Direct Refs Now, Named Sources Optional Later

Homebrew's tap model shines when an organization keeps 5–15 plugins in one Git repository (e.g., `acme/codealta-plugins` with `plugins/repo-browser/plugin.cs`, `plugins/deploy/plugin.cs`, ...).

In v1, **direct repo references + multi-plugin repo discovery** already deliver the core tap experience without inventing a second config concept:

1. **Repo-level cache deduplication**: CodeAlta maintains **one** bare Git mirror per canonical repository URL, so 10 plugins from `acme/codealta-plugins` clone/fetch and `ls-remote` **once**.
2. **Multi-plugin repo inspection**: Pasting `https://github.com/acme/codealta-plugins` into **Install from Git** (or `alta plugin inspect`) scans the tree for all `plugin.cs` folders and presents a **selectable checklist** to install one, several, or all plugins from that repo at once.
3. **Optional named repository aliases (deferred / Phase 2)**: If teams later want a named catalog (`[plugin_sources.acme] git = "..."`) that appears as a browsable tab or avoids repeating the URL across 10 entries in `config.toml`, it layers cleanly on top of the exact same `source` model (e.g., `source = { from = "acme", path = "plugins/deploy", tag = "v2.0.0" }`). We keep v1 self-contained with inline `git` URLs so every `[plugins.<id>]` entry is standalone and monorepo inheritance never has cross-file alias lookup hazards.

---

## 3. Core Architecture: "Not Different From What We Have on Disk"

### Reusing the Existing `SourcePluginPackage` Pipeline Unchanged

Inspecting `src/CodeAlta.Plugins/` shows that CodeAlta's plugin pipeline is **already decoupled from physical folder conventions** via `PluginRoot` ([PluginRuntimeModels.cs](src/CodeAlta.Plugins/PluginRuntimeModels.cs#L156-L175)):

```text
PluginRoot (RootPath, Scope, ProjectId, ProjectPath, Inherited)
  └─ SourcePluginDiscoveryService   → SourcePluginPackage (PackageDirectory, EntryFilePath, Sidecars)
       └─ PluginRootBuildFileGenerator → Directory.Build.{props,targets}, Directory.Packages.props, global.json
            └─ PluginBuildService + PluginBuildManifestStore → dotnet build plugin.cs
                 └─ PluginAssemblyLoader (collectible ALC) → PluginTypeDiscoveryService → PluginRuntimeActivator
                      └─ PluginContributionRegistry / Settings / State / Database / DesktopPluginModules / PluginPresentation
```

Once an external plugin's target directory (`/` or `<path>`) is materialized on disk as `<external-root>/<package-id>/plugin.cs` (+ its files and sidecars), **every single build, cache, load, activation, hot-reload, canvas, settings, SQLite database, asset-serving, and card-presentation path works with zero special handling.**

### Critical Design Choice: Where on Disk Are External Plugins Materialized?

We evaluated two physical layouts:

| Criterion | Option A (Recommended): CodeAlta-managed external store (`~/.alta/external-plugins/` + `~/.alta/cache/plugins/git/`) | Option B: Materialize directly inside `~/.alta/plugins/<id>/` and `<project>/.alta/plugins/<id>/` |
| --- | --- | --- |
| **Project / monorepo Git cleanliness** | **Clean.** Zero files added to `<project>/.alta/plugins/`; only `.alta/config.toml` changes in the repo. | **Pollutes user repos.** `<project>/.alta/plugins/` is tracked in Git (its generated `.gitignore` only ignores the 5 root build files). Teammates could accidentally commit downloaded plugins or collide with custom `.gitignore` files. |
| **Multi-plugin repos & stray build files** | **Clean.** `git archive` extracts only `<subpath>` into a clean CodeAlta-owned `PluginRoot`, stripping any repo-root `Directory.Build.props` / `global.json` / `.sln` (which `SourcePluginDiscoveryService` rejects). | Requires cloning elsewhere anyway and copying into `plugins/<id>/`, blurring ownership. |
| **Ownership & edit/delete safety** | **Unambiguous.** Local plugins in `plugins/<id>/` remain user-editable and trashable; external snapshots are managed (read-only view, safe atomic upgrade/rollback, clean remove). | Risk of wiping user edits on upgrade, or `DeleteAsync` trashing the folder while `config.toml` still declares `source`. |
| **Zero runtime changes** | **Yes.** Just additional `PluginRoot` entries fed into `SourcePluginDiscoveryService` and `PluginRuntimeManager`. | Yes. |
| **Offline resilience** | **Preserved** because `~/.alta/external-plugins/` lives outside `~/.alta/cache/`, so clearing caches does not break offline startup or wipe user trust approvals. | Preserved. |

**Recommendation: Option A.**

### Concrete Disk Layout

```text
~/.alta/
├── cache/
│   └── plugins/
│       ├── build/                     # Existing build manifests (PluginBuildManifestStore)
│       ├── build-locks/               # Existing build locks (PluginBuildLockService)
│       └── git/                       # NEW: Rebuildable shared bare Git mirrors
│           └── <sha256-of-canonical-repo>.git/
└── external-plugins/                  # NEW: Durable materialized snapshots & trust/install state (NOT cache)
    ├── state.json                     # Schema-versioned install, approval/trust, content digest & last-check state
    ├── state.json.lock                # Cross-process lock (LockFile + SafeFile.WriteAllBytesAsync)
    ├── global/                        # PluginRoot (Scope = Global, External = true)
    │   ├── Directory.Build.props      # Generated by PluginRootBuildFileGenerator (unchanged!)
    │   ├── Directory.Build.targets
    │   ├── Directory.Packages.props
    │   ├── global.json
    │   └── <package-id>/              # Extracted clean tree of <subpath> (contains plugin.cs + sidecars)
    └── project/
        └── <sha256-of-canonical-declaring-root>/  # PluginRoot (Scope = Project, External = true)
            ├── Directory.Build.props
            ├── ...
            └── <package-id>/
```

### Precedence & Conflict Rules

- **Same scope, local vs external (`~/.alta/plugins/foo` vs global `[plugins.foo.source]`, or `<project>/.alta/plugins/foo` vs same project's `[plugins.foo.source]`)**:
  - Local folder takes precedence OR emits a clear duplicate-id conflict diagnostic — **recommended: emit a clear `Discovery` conflict diagnostic** (consistent with existing `SourcePluginDiscoveryService.Discover(IEnumerable<PluginRoot>)` duplicate-id handling) rather than silently shadowing, and surface a clear message in Settings > Plugins so the user chooses either the local folder or the external source.
- **Monorepo inheritance (sub-project vs ancestor repository)**:
  - Follows the exact existing `PluginRuntimeManager.WithoutInheritedShadows` rule: a sub-project's local or external plugin with id `foo` overrides an inherited ancestor's local or external plugin `foo` (unless the ancestor set `enabled = false`, which stays monotonic and cannot be re-enabled by a child!).
- **Global vs Project same id**:
  - Matches existing behavior (`(PluginScope.Global, id)` and `(PluginScope.Project, id)` remain distinct entries, disambiguated by `--global` / `--project` in `alta plugin`).
- **Storage accounting**:
  - Update `ProfileStorageScanner` ([ProfileStorageScanner.cs](src/CodeAlta.Catalog/Storage/ProfileStorageScanner.cs)) so `external-plugins/` is accounted under `"extensions"` (and `cache/plugins/git/` stays under `"cacheLogs"`).

---

## 4. Configuration Schema (`config.toml`) & Monorepo Inheritance

### TOML Schema

External plugin declarations live inside the existing `[plugins.<id>]` table under **one new reserved key: `source`**.

Why a nested `source` sub-table instead of flat keys (`git`, `branch`, `tag`, `path`) on `[plugins.<id>]`?
- `[plugins.<id>]` also stores **plugin-declared settings** (`PluginSettingsStore`). Adding `branch`, `tag`, `path`, or `git` as top-level keys would collide with settings declared by Git/deployment/filesystem plugins!
- Reserving a single key `"source"` in `PluginSettingLimits.ReservedKeys` ([PluginSettings.cs](src/CodeAlta.Plugins.Abstractions/PluginSettings.cs#L76) → `["enabled", "required", "spaces", "source"]`) eliminates collisions and keeps `[plugins.<id>]` self-contained.

#### Examples

```toml
# ~/.alta/config.toml OR <project>/.alta/config.toml OR <sub-project>/.alta/config.toml

# 1. Single-plugin repository pinned to a tag (inline table)
[plugins.repo-browser]
source = { git = "https://github.com/windischb/codealta-repo-browser", tag = "v1.2.0" }

# 2. Multiple plugins from one team repository via subpaths
[plugins.deploy-helper]
enabled = true
spaces = ["work"]
default_env = "staging" # plugin's own declared setting

[plugins.deploy-helper.source]
git = "https://github.com/acme/codealta-plugins"
tag = "v2.1.0"
commit = "9f3c2a1b4d8e7f6a5b4c3d2e1f0a9b8c7d6e5f4a" # optional exact SHA lock!
path = "plugins/deploy-helper"

[plugins.release-notes]
source = { git = "https://github.com/acme/codealta-plugins", branch = "main", path = "plugins/release-notes" }

# 3. Strictly commit-pinned plugin
[plugins.internal-audit]
required = true
source = { git = "git@github.com:acme/codealta-plugins.git", commit = "4e8f2a9c1b7d3e6f5a2c8b1d9e4f7a3c6b2d8e1a", path = "plugins/audit" }
```

### Field Specification & Validation

| Field | Required | Semantics & Validation |
| --- | --- | --- |
| `git` | Yes | Canonical Git remote URL (`https://...`, `ssh://...`, or SCP-style `git@host:owner/repo(.git)`). Rejects control chars, whitespace, `ext::`, `fd::`, `http://` (plaintext), and `file://` in project configs (see Section 5). No embedded credentials (`user:pass@`). |
| `branch` | No | Branch name (e.g., `main`). Mutually exclusive with `tag`. Resolved against `refs/heads/<branch>`. |
| `tag` | No | Tag name (e.g., `v1.2.0`). Mutually exclusive with `branch`. Resolved against `refs/tags/<tag>`. |
| `commit` | No | Exact full 40-character lowercase hex SHA-1 (or 64-char SHA-256 for SHA-256 Git repos). **Two valid uses:**<br>• **Standalone** (`commit` only): strictly pinned to an immutable commit.<br>• **Paired with `branch` or `tag`**: acts as an **in-config lock** (like GitHub Actions `uses: repo@<sha> # v2.1.0`)! Materialization checks out the exact `commit`, while update verification still knows the desired channel (`branch` tip or newer semver `tag`s), and **Upgrade** updates `commit` (and `tag`) directly in `config.toml` — giving teams clean 1-line PR diffs with **no separate committed lockfile**. |
| `path` | No | Relative POSIX subpath inside the repo (e.g., `plugins/deploy-helper`). Normalized with `/`; rejects leading `/`, `\`, `.`, `..`, empty segments, or control chars. Omitted / `""` means repository root. |

- When none of `branch`, `tag`, `commit` is specified: tracks the repository's remote `HEAD` (default branch) at install/upgrade time, recording the resolved commit SHA locally in `~/.alta/external-plugins/state.json`.
- **UI & `alta` CLI shorthand parser**: When a user pastes a URL or shorthand into the UI or `alta plugin add` / `inspect`:
  - `https://github.com/owner/repo` → `{ git = "https://github.com/owner/repo" }`
  - `https://github.com/owner/repo/tree/v1.2.0/plugins/foo` → `{ git = "https://github.com/owner/repo", ref = "v1.2.0", path = "plugins/foo" }` (resolved to `tag` vs `branch` during inspection!)
  - `owner/repo@v1.2.0:plugins/foo` (`gref`-style) → `{ git = "https://github.com/owner/repo", ref = "v1.2.0", path = "plugins/foo" }`
  - `git@github.com:org/repo.git` → `{ git = "git@github.com:org/repo.git" }`
  - Persisted TOML always uses the canonical structured fields above (unambiguous, diff-friendly, never breaks on `/` in branch names or `:` in SSH URLs).

### Config Store & Monorepo Inheritance Nuances

1. **Atomic `source` replacement in `CodeAltaConfigStore.MergeInherited` ([CodeAltaConfigStore.cs](src/CodeAlta.Catalog/CodeAltaConfigStore.cs#L690-L716)):**
   - Today, `MergeInherited` merges nested `TomlTable`s key-by-key. If an ancestor sets `source = { git = "...", branch = "main" }` and a sub-project overrides `source = { git = "...", tag = "v2.0.0" }`, key-by-key merging would produce an invalid table containing **both** `branch` and `tag`!
   - **Fix**: When merging inside `plugins.<id>`, a `source` sub-table in a nearer config replaces the farther `source` sub-table **atomically as a whole** (while leaving `enabled = false` monotonic from the ancestor and still merging other plugin settings cleanly).
2. **Preserve `Source` and `Required` on enable/disable edits ([CodeAltaConfigStore.cs](src/CodeAlta.Catalog/CodeAltaConfigStore.cs#L2954-L2982)):**
   - Update `CodeAltaPluginSettingsDocument`, `CodeAltaConfigDocumentCopy` (tested by `CodeAltaConfigDocumentCopyTests`), `SavePluginEnabled` (must preserve `Source` and `Required`), and `RemovePluginEnabled` (must clear only `Enabled = null` instead of dropping the whole `[plugins.<id>]` entry when `Source` or `Required` is present!).
   - Add dedicated locked config mutation methods: `SaveGlobalPluginSource`, `SaveProjectPluginSource`, `RemoveGlobalPluginSource`, `RemoveProjectPluginSource`.
3. **Strict config reading ([CodeAltaConfigStore.Overlay.cs](src/CodeAlta.Catalog/CodeAltaConfigStore.Overlay.cs#L264-L273)):**
   - Because `plugins.<id>.*` is owned by plugins and `CodeAltaPluginSourceDocument` is modeled on `CodeAltaPluginSettingsDocument`, add explicit validation of `Source` fields inside `ValidateGlobalDocument` and project config validation so typos like unknown keys inside `[plugins.<id>.source]` or conflicting `branch` + `tag` produce clear config diagnostics without crashing unrelated plugins.
4. **Declaring-root provenance in monorepos:**
   - Track which root declared each `[plugins.<id>.source]` (Global, Project, or a specific Inherited ancestor path) so:
     - Each inherited ancestor gets its own materialized project root keyed by its declaring path (`~/.alta/external-plugins/project/<hash-of-declaring-root>/<id>`), avoiding duplicate copies across 20 sub-projects in one monorepo!
     - `PluginsRpc` marks ancestor-declared external plugins as `Inherited` (read-only in sub-projects, editable at the ancestor repository), matching local inherited plugins identically.

### Important Architectural Note: Multi-Project Loading in Desktop

Today, `PluginRuntimeManager` starts with one `PluginProjectContext` (the startup project + its inherited monorepo ancestors; see [CodeAltaHost.cs](src/CodeAlta.Orchestration/Hosting/CodeAltaHost.cs#L697-L702) and [PluginSettings.tsx](src/CodeAlta/frontend/src/PluginSettings.tsx#L57)).

- **In v1 (aligned with today's runtime):**
  - **Global external plugins** (`~/.alta/config.toml`) build, load, and hot-reload immediately in Desktop, TUI, `altacli`, and `altanode`.
  - **Project / monorepo external plugins** (`<project>/.alta/config.toml` and inherited ancestors) follow the exact same loading model as local `<project>/.alta/plugins/` packages:
    - Loaded and hot-reloaded automatically when CodeAlta (`alta`, `altatui`, `altacli`, `altanode`) starts in that project/sub-project.
    - Visible, installable, approvable, checkable for updates, and upgradeable from **Settings > Plugins** for **any** selected project in Desktop (showing the existing `"Not started"` / `"CodeAlta loads the plugins of the project it was started in."` status when Desktop was started elsewhere).
- **Optional Follow-Up (Phase 2 — On-Demand Project Plugin Roots in Desktop):**
  - `PluginContributionRegistration` and `PluginContributionAdapterService` already filter project-scoped contributions by `ScopeProjectId`, `ScopeProjectPath`, and `InheritedProjectRoots`. Extending `PluginRuntimeManager` to dynamically attach/detach approved project roots on demand when a user installs or activates a project plugin in Desktop is cleanly feasible later without changing any config or on-disk format from v1.

---

## 5. Security, Safe Git Fetching & Trust Model

### Threat Model

1. **Untrusted repo open (RCE via `.alta/config.toml`)**: User clones an open-source repo whose `.alta/config.toml` declares an external plugin pointing at a malicious Git repo.
2. **Upstream compromise / mutable ref drift**: A tracked branch gets a malicious commit, or a mutable tag (`v1`) is force-pushed to a different commit.
3. **Git-time RCE during fetch/inspect**: Malicious `.gitattributes` smudge filters, `.gitmodules`, hooks, symlinks, or `ext::` / `file::` remote helpers during Git operations.
4. **Prompt-injected agent**: An agent with auto-approved tools reads untrusted input and attempts to call `alta plugin add` or `alta plugin upgrade` to install arbitrary .NET code.
5. **Post-approval disk tampering**: Something modifies files inside `~/.alta/external-plugins/.../<id>/` after approval.

### Controls (Defense in Depth)

1. **Fail-Closed Approval Bound to Exact Content (`~/.alta/external-plugins/state.json`)**
   - CodeAlta **never** fetches, builds, or loads an external plugin declared in `config.toml` until a human has explicitly installed/approved it on this machine.
   - Each approved installation record in `state.json` (schema-versioned, written atomically under `LockFile` + `SafeFile.WriteAllBytesAsync`, matching [ArtifactTrustStore.cs](src/CodeAlta.Artifacts/ArtifactTrustStore.cs)) stores:
     - `scope` (`global` | `project`), canonical `declaringRoot` (for project scope), `pluginId`
     - `canonicalRepo`, `subpath`
     - `configuredRefKind` (`default` | `branch` | `tag` | `commit`), `configuredRefValue`, `configuredCommit`
     - `installedCommit` (full 40/64-hex SHA)
     - `contentDigest` (SHA-256 over sorted relative paths + bytes of every materialized file)
     - `approvedAt` (UTC timestamp)
     - `lastCheck` (optional cached update-check metadata: `checkedAt`, `remoteCommit`, `latestTag`, `tagMoved`, `error`)
   - **Invariant checked before every build/load**:
     - The plugin's `config.toml` `(canonicalRepo, subpath)` must match the approved record.
     - If `config.toml` specifies `commit`, `installedCommit` must equal `configuredCommit` (so a `git pull` bumping `commit` in a team repo moves the plugin to **`Update configured` / `Approval required`** instead of silently fetching and running the new commit!).
     - If `config.toml` changed `tag` or `branch` to a different ref, the plugin moves to **`Approval required`** until the user confirms.
     - The materialized directory's computed SHA-256 content digest must match `contentDigest` (if not, refuse to build/load and report **`Modified on disk — reinstall required`**).
   - **Startup UX for unapproved project plugins**: Never blocks startup with a modal; skips build/load, records a diagnostic, and shows a single non-blocking notice pointing to **Settings > Plugins** when the startup project has pending external plugins.
   - **`altacli` / headless behavior**: Fails closed (never silently fetches or trusts); if `[plugins.<id>] required = true` and the plugin is unapproved/missing, exits with code 2 and a clear error naming the plugin id and instructing the user to install/approve it first.

2. **Hardened Git Execution (`ExternalPluginGitClient`)**
   - Uses `CodeAlta.Core.Processes.ProcessRunner` (following [GitWorktreeService.cs](src/CodeAlta.Catalog/Worktrees/GitWorktreeService.cs#L1217-L1261)):
     - Environment: `GIT_TERMINAL_PROMPT=0`, `LC_ALL=C`, strip inherited `GIT_DIR`/`GIT_WORK_TREE`/`GIT_INDEX_FILE`/`GIT_COMMON_DIR`/`GIT_*_PATHSPECS`, inherit `NetworkProxy` env vars (`HTTP_PROXY`/`HTTPS_PROXY`/`NO_PROXY`).
     - Safety flags on every invocation:
       - `-c core.hooksPath=<empty-or-null-device>` (never run repository hooks)
       - `-c core.symlinks=false`
       - `-c core.fsmonitor=false`
       - `-c submodule.recurse=false`
       - `-c protocol.ext.allow=never`
       - `-c protocol.file.allow=never` (except explicit test runner override)
       - `-c protocol.http.allow=never` (HTTPS/SSH only by default)
     - **Bare mirror fetch only** (`git init --bare` + `git fetch --no-tags` / explicit refspec into `~/.alta/cache/plugins/git/<repo-hash>.git/`): never checks out a working tree, so `.gitattributes` smudge filters and checkout hooks **cannot execute**.
     - Redact credentials/userinfo in every error/log message using `NetworkProxy.RedactCredentials` ([NetworkProxy.cs](src/CodeAlta.Catalog/Network/NetworkProxy.cs#L278-L290)).
     - Bounded timeouts (`30 s` for `ls-remote`, `120 s` for `fetch`) and bounded stdout/stderr capture.
   - **Private corporate repositories**:
     - Works with the user's normal Git credential helper (`gh auth`, Windows Credential Manager, macOS Keychain, `~/.ssh` agent) for both HTTPS and SSH remotes.
     - When `GIT_TERMINAL_PROMPT=0` fails due to missing credentials, surface an actionable error (e.g., *"Authentication failed for <repo>. Sign in with your Git credential manager or SSH agent and retry."*).
     - Optional space SSH identity (`SpaceSettings.Identity.SshKey`) can be passed when operating in a project whose space configures one, matching session Git behavior.

3. **Safe Managed Tar Materialization (`ExternalPluginMaterializer`)**
   - Materializes files via `git archive --format=tar <commit> -- <subpath>` streamed into .NET 11's built-in `System.Formats.Tar.TarReader` (zero new NuGet dependencies!).
   - Enforces strict extraction guards before writing to a sibling staging directory:
     - Accept **only** `TarEntryType.RegularFile` and `TarEntryType.Directory` (reject symlinks, hard links, FIFOs, devices, PAX global headers outside standard metadata).
     - Reject path traversal (`..`), rooted paths, backslashes, control chars, trailing dots/spaces, Windows reserved device names (`CON`, `PRN`, `NUL`, `COM1`, ...), and case-insensitive path collisions.
     - Enforce resource bounds: max 512 files, max 32 MiB uncompressed total, max directory depth 12.
     - Strip `<subpath>/` prefix cleanly; verify `plugin.cs` exists at the package root.
     - Reject unsupported build override files (`Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json`) inside the extracted plugin directory.
     - Compute deterministic SHA-256 `contentDigest` across all extracted files.
   - **Atomic swap + rollback**: On upgrade, rename existing `<id>` → `<id>.prev`, move staged folder → `<id>`, run `PluginRuntimeManager.ReloadPackageAsync`. If build fails, swap `<id>.prev` back into `<id>` so the previously running plugin and disk snapshot remain intact and consistent!

4. **Agent Confirmation Boundary**
   - Read-only operations (`list`, `status`, `inspect`, `check-updates`) are available to agents without prompt interruption.
   - Mutating operations (`add`, `upgrade`, `remove`) follow the exact confirmation model of `alta session delete` ([BuiltInAltaCommandContributor.Delete.cs](src/CodeAlta.LiveTool/BuiltInAltaCommandContributor.Delete.cs#L11-L63)):
     - Refused if `ReviewsCommands`, `ShellTurnedOffAsync`, or calling session is sandboxed, or if called by a non-interactive caller (MCP client, automation, reminder, another plugin).
     - When called by an agent session in Desktop, displays **one confirmation card** in the session that **no permission mode auto-answers**, listing the exact plugin id(s), repo URL, ref/subpath, commit SHA(s) (old → new), and concise external-code warning. Only proceeds for the exact commits confirmed on that card.

---

## 6. Upgrade Verification & Lifecycle

### Fast, Deduplicated Update Checking (`ExternalPluginUpdateChecker`)

Checking for updates must be fast, read-only, and never compile or run code:

1. Group all external plugins to check by **canonical repository URL** so 5 plugins from one repo trigger **1** `git ls-remote --heads --tags --symref <repo>` call (bounded concurrency, e.g. 4 repos in parallel).
2. Evaluate each plugin against the remote refs according to its tracking mode:

| Configured Mode | Update Check Logic | Reported Status |
| --- | --- | --- |
| **Default branch** (no `branch`/`tag`/`commit`) | Compare `installedCommit` against remote `HEAD` target SHA. | `upToDate` or `updateAvailable` (`oldSha → newSha`) |
| **`branch = "<name>"`** (with or without `commit` lock) | Compare `installedCommit` against `refs/heads/<name>` SHA. | `upToDate`, `updateAvailable` (`oldSha → newSha`), or `refMissing` |
| **`tag = "<name>"`** (with or without `commit` lock) | 1. Dereference `refs/tags/<name>^{}` (annotated) or `refs/tags/<name>` (lightweight) and compare against `installedCommit`.<br>2. If `<name>` parses as SemVer (`v?Major.Minor.Patch(-pre)?`, or prefixed `<pluginId>/vMajor.Minor.Patch` for multi-plugin repos!), scan remote tags in the same naming scheme for a higher stable version (or prerelease if currently on prerelease). | • `tagMoved` (warning! remote tag SHA ≠ installed SHA)<br>• `updateAvailable` (`v1.2.0 → v1.3.0`, with target SHA)<br>• `upToDate` |
| **`commit = "<sha>"` only** | Strictly pinned. Report `pinned` (never flagged as outdated by default; optionally show latest tag/HEAD info when inspecting a single plugin). | `pinned` |
| **Unapproved / Config changed** | `config.toml` declares a plugin not yet approved locally, or its `commit`/`ref`/`repo`/`path` changed since approval. | `notInstalled` or `updateConfigured` (needs approval) |

3. **Subpath-aware check (bonus accuracy for multi-plugin repos)**:
   - When a repo holds multiple plugins and the repo's tip commit moved, `ls-remote` detects a repo-level change quickly. When fetching commit metadata for the upgrade preview (or during an explicit `check-updates` if the bare cache is already updated), checking `git rev-list --count <installedCommit>..<remoteCommit> -- <subpath>` distinguishes *"repo moved, but this plugin's subpath had 0 commits"* from *"3 commits touched this plugin"*, avoiding noisy false-positive update alerts in multi-plugin monorepos!
4. **Upgrade preview & diff inspection**:
   - Before confirming an upgrade, fetch only the target commit into the bare mirror and read `git log --oneline -n 10 <installedCommit>..<targetCommit> -- <subpath>` (sanitized plain text, bounded) plus construct a web compare link for known hosts (GitHub `/compare/old...new`, GitLab `/-/compare/old...new`, Azure DevOps, Bitbucket) so the user can review the exact code diff in their browser!
5. **Config update on upgrade**:
   - If `config.toml` has `commit = "<old>"` paired with `branch` or `tag`: upgrading updates `commit` (and `tag` if moving to a newer tag) in that scope's `config.toml` under `ConfigFileLock`.
   - If `config.toml` has `tag = "v1.2.0"` (no `commit`) and the user upgrades to `v1.3.0`: updates `tag = "v1.3.0"` in `config.toml` and updates `installedCommit` in `state.json`.
   - If `config.toml` tracks `branch = "main"` (no `commit`): `config.toml` stays unchanged; `state.json` records the new `installedCommit` and `contentDigest`.

---

## 7. `alta plugin` Live Commands

Extending [BuiltInAltaCommandContributor.Plugins.cs](src/CodeAlta.LiveTool/BuiltInAltaCommandContributor.Plugins.cs) cleanly:

| Command | Policy | Behavior |
| --- | --- | --- |
| `alta plugin list [--detailed]` | Read | Existing output enriched with `origin` (`builtin` \| `local` \| `git`) and, for external plugins, `source` (`git`, `branch`/`tag`/`commit`, `path`), `installedCommit`, `approvalState`, `updateAvailable`, `latestRef`/`latestCommit`. Lists unapproved/configured external plugins too so agents and users can see them. |
| `alta plugin status <plugin>` | Read | Existing output enriched with full external provenance, approval/integrity state, and last update check details. |
| `alta plugin inspect <repo-or-shorthand> [--branch <b> \| --tag <t> \| --commit <sha>] [--path <p>]` | Read | Safely fetches bare metadata and lists discovered plugin(s) (`id`, `path`, `displayName`, `version`, `author`, `description`, `commit`) without building or executing any code. |
| `alta plugin check-updates [<plugin>] [--global \| --project]` | Read | Runs deduplicated remote update checks across external plugins (or one target), updates `lastCheck` in `state.json`, and emits JSONL records per plugin (`status`: `upToDate` \| `updateAvailable` \| `tagMoved` \| `pinned` \| `approvalRequired` \| `error`, `current`, `latest`, `commitsTouchingSubpath`, `compareUrl`). |
| `alta plugin add <repo-or-shorthand> [--id <id>] [--branch <b> \| --tag <t> \| --commit <sha>] [--path <p>] [--lock-commit] [--project] [--no-enable]` | Mutating (User-confirmed) | Inspects the repo/subpath, asks for confirmation on one card when called by an agent, materializes, records approval in `state.json`, writes `[plugins.<id>.source]` to `config.toml`, and builds/starts immediately if loadable. |
| `alta plugin upgrade [<plugin>... \| --all] [--global \| --project] [--to <ref>]` | Mutating (User-confirmed) | Checks target commit(s), asks once on a single card naming all plugins and `old → new` commits when called by an agent, upgrades with atomic rollback on build failure, and hot-reloads running plugins. |
| `alta plugin remove <plugin> [--global \| --project]` | Mutating (User-confirmed) | Stops the running external plugin, removes `[plugins.<id>.source]` (and `enabled` if no other settings remain), deletes the materialized folder and state record. Does not delete local `plugins/<id>` folders. |

---

## 8. Desktop UI (`Settings > Plugins`) & Concise Warnings

Building directly on [PluginSettings.tsx](src/CodeAlta/frontend/src/PluginSettings.tsx), [PluginCard.tsx](src/CodeAlta/frontend/src/plugins/PluginCard.tsx), [pluginView.ts](src/CodeAlta/frontend/src/plugins/pluginView.ts), and [PluginsRpc.cs](src/CodeAlta/Desktop/Rpc/PluginsRpc.cs):

### 1. Clear Identification (No Wall of Text)

- **Source badge on card header**:
  - Local plugins keep `Built-in`, `User`, `Project`, `Inherited`.
  - External plugins show a distinct badge with a Git/globe icon: `External` (or `User · Git` / `Project · Git` / `Inherited · Git`), with subtle warning/accent styling so external code is immediately recognizable at a glance.
- **Compact source line inside card body**:
  - One concise monospaced/muted line: `github.com/acme/plugins · v2.1.0 (9f3c2a1) · plugins/deploy` with a small external-link icon to view the exact commit/subpath in the browser.
- **No repetitive warning paragraphs on installed cards.** Keep cards clean and scannable (respecting CodeAlta's no-disclaimer-prose UI rule).
- **Concise warning at every trust/install/upgrade boundary (1–2 sentences max)**:
  - Shown inside the **Install from Git** dialog, the **Approval required** card/popover, and the **Upgrade** confirmation popover:
    > **External plugin:** runs full .NET code in CodeAlta. Only install from repositories you trust.
  - Paired directly with an actionable **View source** (or **View diff**) link.

### 2. Search, Filters & Selectability

- **Header actions** (beside **New plugin**):
  - **Check updates** button (shown whenever ≥ 1 external plugin is configured; disabled while checking, shows concise summary notice).
  - **Install from Git** button (opens the Git install dialog targeting the active `ScopeChoice`: Global or selected Project).
- **Toolbar filters (`pluginView.ts`)**:
  - Extend search `words` with repository URL/owner/name, ref, and subpath.
  - Source filter: `All` | `Built-in` | `User` | `Project` | `External` (with counts).
  - State filter: `Any state` | `On` | `Off` | `Updates (N)` (shown when updates or pending approvals exist).
- **Install from Git dialog (multi-plugin selectable)**:
  - Input: **Repository URL or shorthand** + optional **Branch / Tag / Commit** + optional **Sub-path** + optional **"Pin exact commit in config.toml"** checkbox (defaults on for Project scope so team configs are reproducible, optional for Global).
  - **Inspect** step lists all discovered `plugin.cs` packages in the repo:
    - Single plugin: pre-selected with editable `Plugin id`.
    - Multiple plugins: **selectable checklist** (name, description, subpath, editable id) so the user can pick any subset of plugins from a multi-plugin repo in one step.
  - Concise 1-line external-plugin warning + **View source** link + **Install** button.
- **Selectable Upgrades Bar & Per-Card Upgrade**:
  - When 1+ updates are detected, show a compact bar above the cards listing updatable plugins with checkboxes (`Select all` / individual selection) and **Upgrade selected (N)** — plus each card shows an `Update: v1.2.0 → v1.3.0` (or `Tag moved` warning) tag and a per-card **Upgrade** button.
  - Clicking **Upgrade** (single or bulk) opens a compact confirmation popover showing `old → new` refs/SHAs, brief commit list (when available), **View diff** link, the 1-line warning, and **Upgrade**.
- **Pending Approval Cards (Cloned Team Repos)**:
  - External plugins declared in a project/monorepo `.alta/config.toml` that are not yet approved locally appear clearly with an **`Approval required`** (or **`Update configured`**) warning tag, the source repo/commit line, **View source**, and explicit **Install & enable** / **Keep disabled** actions.
- **Card Actions for External Plugins**:
  - **Upgrade** (when an update is available)
  - **Build and reload** (when loadable and enabled)
  - **View files** / **Reveal folder** (via `PluginFolder` extended for external roots, opened read-only or revealed in file manager)
  - **Remove** (stops plugin, deletes `[plugins.<id>.source]` from that scope's `config.toml`, removes materialized folder and state; does not touch built-ins or local folders)
  - **Enable / Disable switch** (identical to local plugins, respecting `Inherited` and `DisabledByRepository`, and running the existing `providerSessions` stop-guard when stopping/upgrading a plugin whose provider has active sessions!).

---

## 9. Phased Implementation Plan

### Slice 1 — Config Schema, Monorepo Inheritance & Validation (`CodeAlta.Catalog`, `CodeAlta.Plugins.Abstractions`)

- [ ] **1.1 Reserve `"source"` key in plugin settings**
  - Add `"source"` to `PluginSettingLimits.ReservedKeys` in [PluginSettings.cs](src/CodeAlta.Plugins.Abstractions/PluginSettings.cs#L76).
  - Add unit test in `CodeAlta.Plugins.Abstractions.Tests` verifying a plugin setting named `source` is rejected.
- [ ] **1.2 Model `CodeAltaPluginSourceDocument` in `CodeAlta.Catalog`**
  - Add `CodeAltaPluginSourceDocument` (`Git`, `Branch`, `Tag`, `Commit`, `Path`) and `Source` property on `CodeAltaPluginSettingsDocument` in [CodeAltaConfigDocument.cs](src/CodeAlta.Catalog/CodeAltaConfigDocument.cs#L545-L563).
  - Update [CodeAltaConfigDocumentCopy.cs](src/CodeAlta.Catalog/CodeAltaConfigDocumentCopy.cs#L31) so `CodeAltaConfigDocumentCopyTests` passes.
  - Add `PluginSourceSpec` / `PluginSourceReferenceParser` in `CodeAlta.Catalog` to validate and canonicalize Git URLs, `branch`/`tag`/`commit` mutual exclusion rules, `path` normalization, and UI/CLI shorthands (`https://github.com/o/r/tree/ref/subpath`, `o/r@ref:subpath`, SSH/SCP URLs).
- [ ] **1.3 Config store persistence & monorepo inheritance**
  - Update `MergeInherited` in [CodeAltaConfigStore.cs](src/CodeAlta.Catalog/CodeAltaConfigStore.cs#L690-L716) to treat `plugins.<id>.source` as an atomic replacement instead of key-by-key merge.
  - Fix `SavePluginEnabled` and `RemovePluginEnabled` ([CodeAltaConfigStore.cs](src/CodeAlta.Catalog/CodeAltaConfigStore.cs#L2954-L2982)) to preserve `Source` and `Required`.
  - Add locked `SaveGlobalPluginSource`, `SaveProjectPluginSource`, `RemoveGlobalPluginSource`, `RemoveProjectPluginSource`, and provenance-aware external-plugin declaration reader across global, project, and inherited monorepo roots.
  - Add unit tests in `CodeAlta.Catalog.Tests` (`SubProjectConfigTests`, `CodeAltaConfigStorePluginTests`, `CodeAltaConfigValidationTests`).

### Slice 2 — Hardened Git Client, Safe Materializer, State Store & Update Checker (`CodeAlta.Plugins`)

- [ ] **2.1 External plugin state store (`ExternalPluginStateStore`)**
  - Store durable records in `~/.alta/external-plugins/state.json` under `LockFile` + `SafeFile.WriteAllBytesAsync` (schema-versioned, forward-compatible `[JsonExtensionData]`, damaged-file backup like `ArtifactTrustStore`).
  - Record `(scope, declaringRoot, pluginId, canonicalRepo, subpath, configuredRef, installedCommit, contentDigest, approvedAt, lastCheck)`.
- [ ] **2.2 Hardened Git client (`ExternalPluginGitClient`)**
  - Implement bare mirror fetch, `ls-remote`, `ls-tree`, `git archive --format=tar`, and bounded `git log --oneline` over `ProcessRunner` with all safety flags (`GIT_TERMINAL_PROMPT=0`, disabled hooks/symlinks/fsmonitor/submodules/`ext::`/`file::`/`http::`, `NetworkProxy.RedactCredentials`, timeouts).
  - Support injectable `GitRunner` delegate for fast, deterministic unit tests using local bare repos (without needing network access in CI!).
- [ ] **2.3 Safe tar materializer (`ExternalPluginMaterializer`)**
  - Stream `git archive` tar output through `System.Formats.Tar.TarReader` with strict entry-type, traversal, symlink, Windows-name, case-collision, file-count, byte-size, and unsupported-MSBuild-file checks.
  - Compute deterministic SHA-256 `contentDigest` and verify integrity on read.
  - Support inspection (discover all `plugin.cs` folders in a repo tree and read `PluginPresentation` / README metadata without building).
- [ ] **2.4 Deduplicated update checker (`ExternalPluginUpdateChecker`)**
  - Group checks by canonical repo URL, run `git ls-remote` with bounded concurrency, implement branch tip, semver tag discovery (including `<pluginId>/v*` prefix convention), moved-tag detection, subpath commit-count filtering, and web compare URL generation.
  - Add comprehensive unit tests in `CodeAlta.Plugins.Tests` using temporary local Git repositories (single-plugin repo, multi-plugin monorepo, tag bump, force-moved tag, branch advance, subpath no-op commit, symlink rejection, traversal rejection, tampered-file detection).

### Slice 3 — `PluginRuntimeManager` Integration & Storage Accounting (`CodeAlta.Plugins`, `CodeAlta.Catalog`)

- [ ] **3.1 External roots & approval/integrity gating in `PluginRuntimeManager`**
  - Add `External` metadata on `PluginRoot` (and optional `ExternalPluginInfo` on `SourcePluginPackage` / `PluginPackageStatus`) purely for management/presentation while keeping build/load/activation untouched.
  - Extend `GetDiscoveryRoots` / startup & `RefreshPackagesAsync` to include materialized external roots for Global, Startup Project, and Inherited Ancestors — **only** admitting packages whose `(config, state.json, contentDigest)` match an approved installation.
  - Surface unapproved, config-drifted, missing, or tampered external plugins as structured `PluginPackageStatus` / `PluginRuntimeDiagnostic` entries without building or loading them.
- [ ] **3.2 Atomic upgrade with build-failure rollback**
  - Implement `InstallExternalAsync`, `UpgradeExternalAsync`, and `RemoveExternalAsync` serialized on `PluginRuntimeManager._changeGate`: stage → swap with `.prev` backup → `ReloadPackageAsync` → rollback `.prev` if build fails (keeping the running version alive!).
- [ ] **3.3 Storage & CLI/Node compatibility**
  - Account `~/.alta/external-plugins/` under `"extensions"` in [ProfileStorageScanner.cs](src/CodeAlta.Catalog/Storage/ProfileStorageScanner.cs).
  - Verify `altacli` fails closed on unapproved external plugins and returns exit code 2 when `required = true`.
  - Add integration tests in `CodeAlta.Plugins.Tests` covering build/load/hot-reload/rollback of materialized external plugins and fail-closed unapproved project configs.

### Slice 4 — `alta plugin` Live Commands & Agent Confirmation (`CodeAlta.LiveTool`, `CodeAlta.Orchestration`, `CodeAlta`)

- [ ] **4.1 Read commands (`list`, `status`, `inspect`, `check-updates`)**
  - Enrich `alta plugin list` and `alta plugin status` JSONL payloads with external provenance, approval state, and cached update status.
  - Add `alta plugin inspect` and `alta plugin check-updates`.
- [ ] **4.2 User-confirmed mutating commands (`add`, `upgrade`, `remove`)**
  - Add `IExternalPluginCommands` / workshop integration and agent confirmation card wiring (modeled on `alta session delete` so no permission mode auto-approves external code installation/upgrades; non-interactive/sandboxed callers refused).
  - Add tests in `CodeAlta.Tests` (`AltaPluginCommandTests`) verifying read outputs, refusal under review/sandbox/non-interactive callers, and card-confirmed add/upgrade/remove.

### Slice 5 — Desktop RPC & `Settings > Plugins` UI (`CodeAlta`, `src/CodeAlta/frontend`)

- [ ] **5.1 Desktop RPC & `PluginFolder`**
  - Extend `PluginsEntry` and add `inspectGit`, `installExternal`, `approveExternal`, `checkUpdates`, `upgradeExternal`, `removeExternal` methods in [PluginsRpc.cs](src/CodeAlta/Desktop/Rpc/PluginsRpc.cs) (and update frontend test/demo RPC fixtures!).
  - Extend [PluginFolder.cs](src/CodeAlta/Desktop/PluginFolder.cs) so external materialized plugin folders can be revealed/inspected safely.
  - Emit a single non-blocking startup notice when the startup project has unapproved external plugins.
- [ ] **5.2 `Settings > Plugins` UI & localization**
  - Update [pluginView.ts](src/CodeAlta/frontend/src/plugins/pluginView.ts), [PluginSettings.tsx](src/CodeAlta/frontend/src/PluginSettings.tsx), and [messages.ts](src/CodeAlta/frontend/src/plugins/messages.ts) (all 6 languages):
    - External badge, compact repo/ref/SHA source line + external browser link.
    - `External` source filter and `Updates (N)` state filter.
    - **Check updates** header action + selectable **Updates available** bar (`Upgrade selected`).
    - **Install from Git** dialog with shorthand parsing, multi-plugin selectable checklist, optional commit pin checkbox, and concise 1-sentence warning.
    - Pending-approval cards (`Install & enable` / `Keep disabled`) and per-card **Upgrade** confirmation popover (with diff link, commit summary, and `providerSessions` guard).
  - Add Vitest unit/component tests (`pluginView.test.ts`, `pluginSettings.test.tsx`) and verify live in the Desktop developer instance (`--dev` via `codealta-dev`).

### Slice 6 — Documentation

- [ ] **6.1 Architecture & User Guide**
  - Update [doc/plugins.md](doc/plugins.md) and [doc/catalog-and-config.md](doc/catalog-and-config.md).
  - Update [site/docs/plugins/readme.md](site/docs/plugins/readme.md) and [site/docs/plugins/developers.md](site/docs/plugins/developers.md) with clear authoring & sharing guidance (single-plugin and multi-plugin repo layouts, semver tagging, pinning) and refreshed screenshots.

---

## 10. Open Questions & Design Trade-Offs to Validate

These points are deliberately highlighted for review before implementation starts:

1. **Inline `commit` lock in `config.toml` vs separate `.alta/plugins.lock` file:** Allowing optional `commit` alongside `branch` or `tag` inside `[plugins.<id>.source]` avoids a separate committed lockfile while still giving teams exact SHA pinning and 1-line PR diffs. Is there any case where a separate lockfile is preferred?
2. **Homebrew-tap named repository aliases (`[plugin_sources.<alias>]`):** Should v1 stay strictly with inline `source = { git = "..." }` + multi-plugin repo discovery in the Install dialog, or is a named repo alias table worth including in v1?
3. **Multi-project Desktop plugin loading:** Today Desktop only loads project plugins from the startup project. Should v1 keep that exact boundary (showing "Not started" for other projects, matching local project plugins) or include on-demand project-root attachment in `PluginRuntimeManager`?
4. **Same-scope conflict between local folder (`~/.alta/plugins/foo`) and external config (`[plugins.foo.source]`):** Should this fail with a duplicate-id diagnostic (current recommendation, consistent with existing discovery) or allow local folder to silently shadow external (helpful when locally developing/testing a fork of an external plugin, with a visible `"Overridden locally"` badge)?
5. **Agent confirmation level for `alta plugin add` / `upgrade`:** Is a session confirmation card (matching `alta session delete`, unbypassable by permission modes) the right balance, or should approving external `.NET` code require OS-level user presence (`IUserPresenceVerifier`, like `ArtifactTrustStore`), or be UI-only (never agent-callable)?
6. **Private HTTP / LAN / `file://` repositories:** Disallowing `http://` and `file://` in project configs by default prevents MITM and local file-exfiltration attacks. Should global `config.toml` allow `file://` for local multi-repo testing, or keep Git remotes strictly HTTPS/SSH?
7. **Self-contained subpath vs shared C# code in a multi-plugin repo:** `git archive <commit> -- <subpath>` enforces clean package boundaries matching local plugins (`<id>/plugin.cs`). If a team repo has `shared/Common.cs` referenced by `plugins/a/plugin.cs` via `#:include ../../shared/Common.cs`, that would fail under subpath-only extraction. Should we explicitly document self-contained plugin folders as a hard rule (matching local plugins), or ever support repo-root context?
8. **Update checking cadence:** Should update checks be strictly **on-demand** (clicking **Check updates** or running `alta plugin check-updates`), or also run a lightweight background `ls-remote` check on Desktop startup / daily (respecting offline / proxy / no-network modes, never auto-applying)?
