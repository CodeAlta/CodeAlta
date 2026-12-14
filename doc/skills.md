# Skills

A skill is a folder with a `SKILL.md` (YAML frontmatter, then Markdown instructions) and optional helper files
(`scripts/`, `references/`, `assets/`). The prompt advertises skills by name and description; the body enters a session
only when the user, the window, a plugin or the agent activates the skill. Activation never runs a script: helper files
are offered for reading. CodeAlta reads the Agent Skills format, so skills written for other agents work unchanged.

| Part | Where |
| --- | --- |
| Discovery, validation, shadowing, enablement, cache | `src/CodeAlta.Catalog/Skills/` (`SkillCatalog`, `SkillCatalogQuery`, `SkillFrontmatterReader`) |
| Built-in skills | `src/CodeAlta.Catalog/BuiltinSkills/` (`artifact-page`, `codealta-fleet`, `codealta-model-servers`, `codealta-monorepo`, `codealta-plugin-runtime`, `document-conversion`, `improve-codebase-health`, `ultra-profiler`) |
| The prompt's skill list | `AgentInstructionTemplateProvider` (`src/CodeAlta.Orchestration/Runtime`) |
| Activation | `SessionRuntimeService`, `alta skill` (`src/CodeAlta.LiveTool`) |
| Preferred skills | `DesktopSkillUsage` (`src/CodeAlta/Desktop`), from the Statistics plugin |

## Roots and precedence

Highest first (`SkillRootPrecedence`):

1. `<project>/.alta/skills/`, then `<project>/.agents/skills/`, `<project>/.claude/skills/` and `<project>/.github/skills/`;
   for a sub-project of a monorepo, then the same folders of each folder it inherits from, the nearest first
   (`ProjectResourceRoots`)
2. Folders the user added for the project, then for the space of the session, each list in its order
3. `~/.alta/skills/`, then shared (`~/.agents/skills/`), Claude Code and GitHub Copilot. The last two use the
   folders resolved by `OtherToolFolders`. Each source has its own precedence so a different path cannot change the winner.
4. Folders the user added for every space
5. Skill roots of plugins (resource contributions), with the scope of their plugin
6. Built-in skills

Added folders (`AddedSkillFolders`) are read in place, as `~/.agents/skills` is: the closer to the work, the stronger,
and a folder in two lists is read once, in the more specific one. Only the window writes their lists, in files of the
user (`[skills] folders` of the global `config.toml`, `skills.folders` of the file of a space, `skill_folders` of the
user's file of a project): a repository never names one, so it cannot make CodeAlta, or a sandbox, read outside of it.
Project-scoped added folders also accept relative paths from the project root (such as `tools/skills`), which resolve
against the repository root when inherited by monorepo sub-projects.
A folder that is gone or cannot be read brings no skill and hides none of the others; a disk, the home folder, the
folder of CodeAlta, and (for project-scoped folders) the project root or its ancestors are refused, since walking them
would read everything.

A sub-project reads the skills of its repository because a monorepo shares its setup; a skill the repository disables
stays disabled in its sub-projects, as a global disablement does in every project. The folders come from the descriptor
the catalog computed, so a prompt walks no repository.

A skill with the name of a higher one is shadowed: it stays inspectable, and only the winner can be activated. Use
`.alta/skills/` for skills that depend on CodeAlta; the `.agents`, Claude Code (`.claude/skills/`, `~/.claude/skills/`),
and GitHub Copilot (`.github/skills/`, `~/.copilot/skills/`) folders are shared with other agents and are read as those
agents write them (the Claude Code and Copilot folders accept any top-level field, the others refuse an unknown one;
Claude roots also allow omitted frontmatter, `name` differing from the folder name, and fallback descriptions from the
first non-empty body line, while skipping dot-folders such as `.trash/` and `.staging/` and the internal
`~/.claude/skills/synced/` sync cache). Skills that MCP servers publish are a separate origin, named by server and URI,
that never shadows these (see [MCP](mcp.md)).

## Validation

- `name` is required (defaults to the folder name in Claude Code folders), matches the folder outside Claude roots, and
  is lowercase letters, digits and single hyphens. Reserved `anthropic-skills` / `anthropic-skills:*` names are rejected
  in Claude roots.
- `description` is required (falls back to the first non-empty body line in Claude Code folders).
- Frontmatter fields are checked against the allowed set. The fields other skill tools add (`argument-hint`,
  `arguments`, `when_to_use`, `user-invocable`, `disable-model-invocation`, `disallowed-tools`, `context`, `agent`,
  `background`, `model`, `tier`, `effort`, `reasoning-effort`, `reasoning_effort`, `hooks`, `paths`, `shell`,
  `triggers`, `version`) are accepted in every folder:
  `disable-model-invocation: true` hides the skill from the model while the user can still activate it with `/name`,
  `user-invocable: false` hides it from `/` while keeping it offered to the model, and `when_to_use` / `paths` are
  surfaced in the `<available_skills>` prompt entry. Unrecognized `model`, `tier`, or `effort` values emit warning
  diagnostics without invalidating the skill.
- At activation, `${CLAUDE_SKILL_DIR}` and `${CLAUDE_PROJECT_DIR}` are substituted with the skill folder and project root.
- Resource paths are relative and stay inside the skill folder; walking respects `.gitignore` and skips VCS, `.trash/`,
  and `.staging/` folders.

## Enablement and spaces

Skills are enabled by default. `[skills] disabled = [...]` in the global `config.toml` disables names everywhere; a
project's `config.toml` adds to it and cannot re-enable. `[skills.spaces]` in the global file assigns names to spaces;
a skill outside the session's space is disabled whatever folder it comes from. `SkillCatalogQuery.ForSession` builds
the one query a session uses for activation, instructions and `alta skill`, with the added folders of its space
(`SpaceFilter.SkillFolders`) and of its project, so what an agent sees is what it can activate.

A sandboxed session reads the folders of skills of the user and the added folders, never writes them (see
[sandbox](sandbox.md#profiles-and-the-policy-of-a-session)): the agent reads the files of a skill it activates.

## The prompt

The instructions are rebuilt at each send and must stay byte-identical while nothing changes, or the provider's
prompt cache is lost. So:

- **The catalog is cached.** `SkillCatalog` keeps each parsed `SKILL.md` until its length or write time changes, and
  each root's walk until a folder, a `.gitignore` or the repository it read changes. A walk is not kept when something
  it read changed in the last five seconds, since that change could be missing from it. Shadowing, enablement and
  spaces are applied again on every call.
- **The list is sorted and does not depend on the turn.** Desktop Auto keeps descriptions within a bounded share of the model's context window
  (see [search configuration](../site/docs/search.md)); it keeps names before omitting entries. The TUI and a desktop without search keep the whole list.
- **Built-in skills come first**, with first claim on space for their description: they say how CodeAlta itself works.
- **Preferred skills** (desktop) are the skills used most recently, from Statistics: an exponential moving average of
  uses over 28 days, full weight in the session's project, a quarter elsewhere in its space. The ranking is read once
  per local day from uses before today, and a session keeps its first ranking for the life of the process, so the
  prompt changes as seldom as possible.

## Activation

`alta skill activate <name>` (or `/name` in the prompt, the window, or a plugin) resolves the winning enabled skill for
the session's project and space, builds the payload (the `SKILL.md` body and a bounded list of its files), journals
the activation, and injects it into the session with a visible activity. When starting a run, `model` (a single value
or an ordered fallback list of `provider:model[@effort]`, `tier:<name>`, bare model ids, Claude aliases `opus`/
`sonnet`/`haiku`, or `inherit`), `tier` (`complex`, `standard`, `quick`, a custom tier name, or `inherit`), and `effort` (`none`, `minimal`,
`low`, `medium`, `high`, `xhigh`, `max`, `inherit`; also read from `reasoning-effort` or `reasoning_effort`) are
resolved against the session's provider and space tiers via `SkillModelOverrideResolver` and applied to that run only
through `AgentSendOptions` without mutating the session's persisted model or effort. An unsupported effort is clamped
to the closest effort the resolved model supports; an unresolvable hint never blocks activation and emits a session
warning (and a warning diagnostic in `alta skill show`). A resumed session replays its activations from the journal.
After a compaction, active skills are restated in the composed instructions instead of their payloads being carried as
history; a skill whose folder is gone keeps its history and is reported missing.

`alta skill list|show|activate` is the agent's interface; `list` stays within the `alta` tool's output caps and points
to `alta search --kind skill` where the desktop keeps a search index.
