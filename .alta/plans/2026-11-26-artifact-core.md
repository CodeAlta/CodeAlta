---
title: Artifact core framework for CodeAlta 5.0
status: in-progress
created: 2026-11-26
summary: The core framework for artifacts in CodeAlta 5.0: the versioned folder and zip format, type/store/exporter plugin contracts, project-folder/zip/Google Drive/Microsoft 365 stores, SQLite catalog index and sub-project behavior, sandboxed Desktop viewer and versioned bridge, trust and outgoing secret scanning with a consent only a person gives, `alta artifact` commands for agents and Code Mode, and the built-in plain `page` type. Reviewed twice; the owner's answers of 2026-11-26 are in section 6, and phase 0 holds the proofs to make before the contracts are written.
---

# Artifact core framework for CodeAlta 5.0

Today CodeAlta has no first-class way to produce, browse, view, review, version, or share visual deliverables such as pages, prototypes, design systems, or slide decks: HTML files cannot be viewed safely inside CodeAlta Desktop, there is no portable bundle format or cross-project catalog, and agents have no structured lifecycle commands for visual work.

After this work, CodeAlta 5.0 has an extensible **artifact core**: a versioned folder and `.alta-artifact.zip` format, public plugin contracts for artifact **types**, **stores**, and **exporters**, four built-in stores (project folder, zip on disk, Google Drive, Microsoft 365), a SQLite-indexed catalog with sub-project behavior, a sandboxed Desktop viewer with a versioned host bridge, explicit trust for external code and network access, an outgoing secret scan, full `alta artifact` commands mirrored in Code Mode, and a built-in plain `page` type that proves the framework end to end.

This plan implements the owner's decisions of 2026-11-26 for artifacts in CodeAlta 5.0. It stands alone: section 6 holds his answers to the questions this plan raised, what the plan chose by itself, and what is still open.

## 1. Goal and scope

The core owns everything shared across artifact experiences so later built-in and user plugins only implement what is specific to their artifact type, store, or export format.

| In scope (this plan) | Out of scope (later plans or separate features) |
| --- | --- |
| Versioned artifact format (folder and `name.alta-artifact.zip`) and upgrade pipeline | **Slides** built-in plugin (slide format, stage, speaker notes, property panel, PPTX mapping) — next plan |
| Public plugin contracts: `IArtifactType`, `IArtifactStore`, `IArtifactExporter` | **Design** and **Design System** built-in plugins (artboards, property panel, `DESIGN.md`/DTCG pipeline) — after Slides |
| Built-in plain `page` type (HTML & Markdown) and built-in `artifact-page` skill | Integrated browser feature of 5.0 (orthogonal; artifacts use an isolated `<iframe>`) |
| Four stores: project folder, zip on disk, Google Drive, Microsoft 365 | CodeAlta Fleet artifact hosting, relaying, or policies (nothing specific in 5.0) |
| SQLite catalog index, sub-project behavior (`.alta/projects.toml`, labels, sessions), Catalog canvas | Hosted cloud viewer or CodeAlta-operated backend (users keep artifacts in their own stores) |
| Sandboxed `artifact://` tab, vendored libraries, versioned bridge, Comment mode, Tweaks, loose project `.html` preview | Reading store-native comment threads (Google Drive / Microsoft 365 comments are future adapters) |
| External-artifact trust (C# code + CDNs), optional AI safety analysis session, outgoing secret scan | Real-time multi-user co-editing |
| `alta artifact` commands (Desktop, TUI, `altacli`) + Code Mode bindings + exports of a page (`zip`, single-file `html`, rendered `pdf`/`png`, `docx` through OfficeIMO) | TUI embedded viewer (`altatui` and `altacli` get commands, exports, and browser open only) |

## 2. Concepts and contracts

### 2.1 Artifact format, layout, and identity

An **artifact** is a folder of plain files (or a zip archive of that exact folder). Every artifact contains a manifest (`artifact.json`), an entry page, and optional assets, card media, design-system snapshot, review record, and C# plugin code.

```text
<artifact>/
  artifact.json              manifest (required, UTF-8 JSON)
  index.html                 entry page (or path named by manifest `entry`, e.g. index.md)
  assets/                    images, fonts, stylesheets, scripts, data files (optional)
  card/                      card media: banner.webp|png|jpg (<= 2 MiB), icon.svg (<= 32 KiB)
  design-system/             copied snapshot of the design system used (optional)
  review/                    brief.md, decisions.md, comments.json (optional)
  plugin/                    optional C# source plugin: plugin.cs (+ sibling .cs/.js files)
  vendor/                    copies of the vendored libraries the page names (optional in a folder, always in a zip)
  <anything else>            files the type owns (the slides of a deck, the DESIGN.md and tokens of a design system)
```

- **Why JSON for `artifact.json`:** the Desktop frontend, the bridge, type plugins, and Code Mode scripts all consume and update it directly; source-generated `System.Text.Json` keeps it AOT- and trimmer-safe.
- **No machine-local data inside `artifact.json`:** local paths, store bindings, and trust grants are never written to `artifact.json`, so git diffs stay clean and exported zips leak nothing about the author's machine. Local store metadata for unpacked downloads lives in a sibling `.source.json` excluded from packing and serving.
- **Identity:** `artifact.json` carries a stable UUID (`id`, lowercase RFC 9562 v4/v7) generated at creation and preserved across renames, folder moves, and folder/zip conversions. Remixing creates a new UUID and records `provenance.remixedFrom`. Two copies of one artifact share this id, so a reference can name the copy too (`<id>@<location>`), and a command refuses an id alone when it is ambiguous.
- **One content tree:** everything in the folder belongs to the artifact, except the host's own `.source.json` and what the import rules of 2.3 forbid. The names above (`artifact.json`, `card/`, `design-system/`, `review/`, `plugin/`, `vendor/`) and the prefix `_codealta/` are reserved by the core; every other path is the type's. Packing, unpacking, migration, serving and the secret scan walk this same tree, so a file a type adds is never lost, also when the plugin of the type is absent.

#### Manifest schema (`artifact.json`, `schemaVersion: 1`)

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `schemaVersion` | `int` | Yes | Core format version (`1`). |
| `id` | `string` | Yes | Stable artifact UUID. |
| `type` | `string` | Yes | Artifact type id (`page`, `slides`, `design`, `design-system`, or `<plugin>.<type>`). |
| `typeVersion` | `int` | Yes | Schema version of `typeData` and type-specific files (`>= 1`). |
| `bridgeVersion` | `string` | Yes | Host bridge protocol version (`"1.0"`) the page targets. |
| `entry` | `string` | Yes | Relative POSIX path to the entry `.html` or `.md` file (default `"index.html"`). |
| `card` | `object` | Yes | Display card: `title` (1–120 chars, single line), optional `description` (<= 500 chars), `icon` (Lucide name or `card/*.svg`), `color` (`#rgb`/`#rrggbb`), `banner` (`card/*.webp\|png\|jpg`, 8:3 band, <= 2 MiB). |
| `labels` | `string[]` | No | Portable labels carried inside the artifact. |
| `designSystem` | `object` | No | Copied snapshot metadata: `id?`, `name`, `version?`, `path` (default `"design-system"`). |
| `review` | `object` | No | Review record config: `path` (default `"review"`), `includeOnExport` (`bool`, default `false`). |
| `capabilities` | `object` | No | `network` (`string[]`, HTTPS origins, default `[]`), `libraries` (`string[]`, vendored libraries as `name@major`, default `[]`), `libraryLock` (written by the host: the exact version and SHA-256 of each), `downloads` (`bool`, default `false`), `storage` (`bool`, default `true`), `sessions` (`bool`, default `false`: the artifact may create sessions, see 2.4). |
| `plugin` | `object` | No | Optional C# plugin: `entry` (default `"plugin/plugin.cs"`), `minHostApiVersion?`. |
| `viewport` | `object` | No | `{ mode: "responsive" \| "fixed", width?: int, height?: int }`. |
| `tweaks` | `array` | No | Declarative tweak controls (`id`, `label`, `kind`, `default`, `min`, `max`, `step`, `options`). |
| `provenance` | `object` | No | Non-sensitive metadata: `createdAt`, `updatedAt`, `model?`, `appVersion?`, `remixedFrom?`. The session that created it is local data and stays in the catalog row. |
| `typeData` | `object` | No | Opaque JSON object owned by the `type` plugin; preserved verbatim by the core even when the type plugin is absent. |

```json
{
  "schemaVersion": 1,
  "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112",
  "type": "page",
  "typeVersion": 1,
  "bridgeVersion": "1.0",
  "entry": "index.html",
  "card": {
    "title": "API Latency Comparison",
    "description": "Interactive breakdown of p50/p95 across three cache layouts.",
    "icon": "layout-dashboard",
    "color": "#2d72d2",
    "banner": "card/banner.webp"
  },
  "capabilities": {
    "libraries": ["echarts@6"],
    "network": []
  },
  "review": { "path": "review", "includeOnExport": false }
}
```

#### Review record (`review/`)

Comments, design brief, and accepted decisions live inside the artifact apart from executable markup so another session, provider, or reviewer can continue without the original conversation:

- `review/brief.md` (optional): problem statement, audience, constraints.
- `review/decisions.md` (optional): accepted choices so later turns do not undo them.
- `review/comments.json` (`schemaVersion: 1`): `{ "schemaVersion": 1, "threads": [ ... ] }`. Each thread stores `id`, `revision` (git commit or content hash), `status` (`open`, `addressed`, `resolved`), `anchor` (`kind`: `element | area | document | type`, `page`, `selector?`, `textSnippet?`, `rect?`, `typeAnchor?`), and `comments[]` (`id`, `author`, `authorKind`: `user | agent`, `createdAt`, `body`, `attachments?`).

### 2.2 Versioning and upgrade

Artifacts are files that outlive the CodeAlta version that created them. The core separates five version axes so each evolves without breaking the others:

| Axis | Field | Owner | Upgrade strategy |
| --- | --- | --- | --- |
| Core manifest & layout | `schemaVersion` (`int`) | `CodeAlta.Artifacts` | Ordered pure step migrators (`1 -> 2 -> ...`) run in memory on read; persisted only on explicit `alta artifact upgrade` or an edit that requires new fields. |
| Type data & page dialect | `typeVersion` (`int`) | Registered `IArtifactType` plugin | Type declares `MinTypeVersion..CurrentTypeVersion` and step migrators (`MigrateAsync`). Core validates before delegating. |
| Host-to-page bridge | `bridgeVersion` (`"major.minor"`) | Desktop frontend bridge (`bridgeVersions.ts`) | Host negotiates on `artifact/initialize` and runs per-version message adapters so frozen HTML pages never require rewriting. |
| Vendored libraries | `capabilities.libraries` (`name@major`), `capabilities.libraryLock` | The vendored set, shipped with every frontend | The page names the major it was written against and the host locks the exact bytes. The host serves that major; a copy under the artifact's `vendor/` wins over the host's. |
| Plugin contracts | `plugin.minHostApiVersion` against the API version of `CodeAlta.Plugins.Abstractions` | `CodeAlta.Plugins.Abstractions` | Additive only: a member added to `IArtifactType`, `IArtifactStore` or `IArtifactExporter` has a default implementation, so a source plugin written for an earlier CodeAlta still compiles. A removal goes through `[Obsolete]` first. |

Behavior across version mismatches:

- **Older `schemaVersion`:** upgraded in memory on open (`needsUpgrade = true`); disk files stay untouched so opening an old artifact never dirties git. `alta artifact upgrade <ref>` (or a toolbar banner action) writes the upgraded manifest atomically via `StagedFileReplacement`.
- **Newer `schemaVersion`:** CodeAlta refuses every write, those a page asks for included (tweaks), preventing silent field loss, still opens the artifact **read-only** in the sandboxed viewer using best-effort fields (`entry`, `card`, `capabilities`), and shows *"Created by a newer CodeAlta (format vN). Update CodeAlta to edit."*
- **Additive fields in the same `schemaVersion`:** deserialized into `[JsonExtensionData]` and written back untouched on save.
- **Older `typeVersion`:** if within `MinTypeVersion..CurrentTypeVersion`, core runs the type's step migrators in memory; if below `MinTypeVersion`, opens read-only in the generic `page` viewer with a version notice.
- **Newer `typeVersion` or missing type plugin:** core preserves `typeData` verbatim, renders `entry` in the sandboxed `page` viewer with core toolbar actions (reload, comment, export), and disables type-specific editor chrome and operations with a notice naming the plugin or required version.
- **Bridge version:** within the same major version (`1.x`), host adapts older minor calls transparently. On an unknown future major version (e.g. `2.0`), the page still renders statically while the bridge refuses unknown methods with a clear notice.
- **Libraries, a year later:** the manifest locks each library it names to an exact version and SHA-256. CodeAlta keeps every major it shipped, with no end date, and ships the set with Desktop, TUI and `altacli` alike. `alta artifact vendor <ref>` copies the locked bytes into the artifact's `vendor/`, for a folder meant to be archived or read where CodeAlta's set is not; a zip always carries them. An artifact that names a library the host does not have, and carries no copy, opens with a notice naming it and its hash.
- **Bridge majors:** the host keeps the adapters of every bridge major it shipped; a page is a frozen file and is never asked to change.
- **Type migration over several files:** a type migrates in a staging copy of the content tree that replaces the folder in one step, as an unpack does; an interrupted migration leaves the artifact as it was.
- **Records of the host:** the trust record, the connections file and the catalog tables each carry a version of their own. A trust record of an unknown version grants nothing. Catalog tables of a newer version are never dropped (`ApplicationDatabase` refuses a newer version of an owner): that CodeAlta reads the files instead.
- **Plugin needing a newer host:** a type plugin or the plugin of an artifact whose required host API version is above the host's is not loaded; the artifact opens as a plain page with a notice naming the version it needs.

### 2.3 Folder and zip forms, lossless conversion, and import limits

An artifact has two interchangeable forms with the same content:

- **Folder form:** a normal folder inside a project (committed in git or not) or unpacked under `<project>/.alta/artifacts/<slug>/` (outside git).
- **Zip form:** `<slug>.alta-artifact.zip` with `artifact.json` at archive root (no wrapper directory), forward-slash UTF-8 paths, and lexicographically sorted entries.

Packing (`folder -> zip`) copies the whole content tree of 2.1 and populates `vendor/<name>@<major>/` with the locked copies of every library declared in `capabilities.libraries`, unless the folder already holds them. It never packs `.source.json` or OS junk files, and it stops with an error, instead of dropping the file silently, on a file the import rules below forbid. Unpacking (`zip -> folder`) restores the exact folder tree so `folder -> zip -> folder` is byte-lossless, also on a CodeAlta that does not have the plugin of the type.

Two ways out use this packing, and they differ on purpose:

- **Saving to a store** (`keep`, `push`) is lossless: the review record travels with its history, since the zip in a drive is the working copy the next pull reads back.
- **Exporting a copy for others** (`pack`, `export`) leaves `review/` out unless `review.includeOnExport` is true or the user asks for it.

#### Import validation and hard limits (enforced while streaming, like `SessionBundle.UnpackAsync`)

| Check | Rule / Limit |
| --- | --- |
| Entry count | At most `2,000` entries (checked from central directory before extracting). |
| Size limits | Total uncompressed `<= 128 MiB`; single file `<= 32 MiB`; `artifact.json <= 512 KiB`; `review/comments.json <= 4 MiB`; `card/banner.* <= 2 MiB`; `card/icon.svg <= 32 KiB`; rendered entry HTML `<= 16 MiB`. Byte counts are measured on decompressed stream bytes, never trusted from zip headers. |
| Path safety | Relative POSIX paths only; reject leading `/`, `\`, `..`, NUL/control chars, `:` (NTFS streams), trailing `.`/space, Windows reserved names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`LPT9`), case-insensitive duplicate paths, and zip symlink attributes (`S_IFLNK`). |
| Forbidden files | Reject any entry with a name that starts with a dot, at any depth: the folders and the files that tools read as settings or secrets are nearly all such names (`.git`, `.github`, `.alta`, `.vscode`, `.env`, `.npmrc`, `.ssh`, `.cursorrules`, `.DS_Store`). Reject too, by name: the instruction files of coding agents (`AGENTS.md`, `AGENTS.override.md`, `CLAUDE.md`, `CLAUDE.local.md`, `GEMINI.md`); what a build reads by itself (`Directory.Build.props`, `.targets`, `.rsp`, `Directory.Packages.props`, `MSBuild.rsp`, `global.json`, `nuget.config`, `dotnet-tools.json`, and `*.csproj`, `*.sln`, `*.props`, `*.targets`, `*.rsp`); the files of keys (`id_rsa` and the like, `credentials`, `known_hosts`, `*.pem`, `*.key`, `*.pfx`, `*.p12`, `*.kdbx`, `*.keystore`, `*.jks`); and what a system runs (`*.dll`, `*.exe`, `*.so` and its versions, `*.dylib`, `*.bat`, `*.cmd`, `*.ps1`, `*.sh`, `*.msi`, `*.lnk`, `*.command`, `*.pkg` and the like); the reserved `_codealta/` prefix. The lists of names without a dot copy what `AgentWriteGuard`, `AgentInstructionFileReader` and `BrowserFiles` hold: one shared list is still to make (step 1.4). |
| Atomicity | Unpack into a sibling staging folder, run full manifest and denylist verification, then rename atomically; delete staging folder on any failure. |

### 2.4 Plugin extension points: Types, Stores, and Exporters

All three extension points live in `src/CodeAlta.Plugins.Abstractions/Artifacts/` and register declaratively on `PluginBase`, following the same model as `GetCanvases()`, `GetAutomationTriggers()`, and `GetCredentialProviders()`. Built-in plugins (`page`, future `slides`, `design`, `design-system`) and user `plugin.cs` plugins use the exact same public API.

```csharp
// Virtual contribution methods added to PluginBase (src/CodeAlta.Plugins.Abstractions/PluginBase.cs)
public virtual IEnumerable<ArtifactTypeContribution> GetArtifactTypes() => [];
public virtual IEnumerable<ArtifactStoreContribution> GetArtifactStores() => [];
public virtual IEnumerable<ArtifactExporterContribution> GetArtifactExporters() => [];
```

```csharp
// Core shapes (src/CodeAlta.Plugins.Abstractions/Artifacts/)
public sealed record ArtifactTypeContribution
{
    public required string Id { get; init; }                  // e.g. "page", "slides", "acme.board"
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public string? Icon { get; init; }                        // Lucide name or plugin SVG path
    public string? Color { get; init; }                       // #rgb or #rrggbb
    public string? BannerAsset { get; init; }                 // optional 8:3 banner for type card
    public string? SlashCommand { get; init; }                // e.g. "slides" -> /slides
    public string? SkillName { get; init; }                   // skill shipped via GetResources()
    public int MinTypeVersion { get; init; } = 1;
    public int CurrentTypeVersion { get; init; } = 1;
    public required IArtifactType Handler { get; init; }
}

public interface IArtifactType
{
    ValueTask CreateAsync(ArtifactCreateContext context, CancellationToken ct);
    ValueTask<IReadOnlyList<ArtifactDiagnostic>> ValidateAsync(ArtifactReadContext context, CancellationToken ct);
    ValueTask<ArtifactMigrationOutcome> MigrateAsync(ArtifactMigrateContext context, int fromVersion, int toVersion, CancellationToken ct);
    IReadOnlyList<ArtifactOperationDescriptor> GetOperations();
    ValueTask<string?> DescribeAsync(ArtifactReadContext context, CancellationToken ct);
    ArtifactEditorView? CreateEditorView(ArtifactEditorContext context); // Desktop chrome around iframe (optional)
}
```

| Extension point | What the plugin supplies | What the core guarantees |
| --- | --- | --- |
| **Type** (`IArtifactType`) | Type card (icon, color, banner, description), `/command`, skill, `CreateAsync`, `ValidateAsync`, `MigrateAsync`, typed `ArtifactOperationDescriptor`s (name, JSON Schema, handler), `DescribeAsync`, optional Desktop editor chrome (`PluginScript` + RPC handlers). | Sandboxed `artifact://` frame & bridge, vendored libraries, live reload, folder/zip conversion, catalog indexing, sub-project behavior, trust & secret scan, review file, scratch-to-keep flow, automatic `alta artifact op` and Code Mode binding, composer picker & catalog card. |
| **Store** (`IArtifactStore`) | `GetStatusAsync`, `ConnectLocationAsync`, `ListAsync`, `ReadAsync(ref, rev?)`, `WriteAsync(ref, payload, expectedBaseRevision)` with stale-write refusal, `ListRevisionsAsync`, `GetLinkAsync`, optional `PinRevisionAsync`. | Unified store registry, outgoing secret scan before every `WriteAsync`, local unpacking to `.alta/artifacts/<slug>/` with import validation, catalog sync, encrypted token storage via `ISecretProtector`, CLI/RPC wiring. |
| **Exporter** (`IArtifactExporter`) | Target `Id`, `FileExtension`, `MimeType`, `SupportedTypes` (empty = all), `CanExport`, `ExportAsync(context, outputStream, ct)`. | Deterministic secret scan and user confirmation gate before `ExportAsync` runs, atomic output file staging, unified `alta artifact export` command and Desktop Export dialog. |

**Key invariant — editor and agent share one operation surface:** every mutation a type supports (for example, in later plans: adding a slide, setting a property, updating a token; in `page`: updating files, tweaks, or card) is declared in `IArtifactType.GetOperations()`. Both the Desktop editor chrome and `alta artifact op <ref> <op> --stdin` (and therefore Code Mode `alta.artifact.op(...)`) execute the same handler against the same revision check.

**Contracts evolve additively.** A plugin is compiled from source against the `CodeAlta.Plugins.Abstractions` of the CodeAlta that loads it. A member added to one of the three interfaces therefore ships with a default implementation, and the host API version it appeared in is recorded, so that `plugin.minHostApiVersion` and a type's own requirement are checked before loading. The abstractions project stays `IsAotCompatible`. Nothing of them is released before 5.0: the Slides plan may still change them.

**Card and command of a type.** Every type has a card and a command, as the owner asked. A contribution that gives no icon, color or banner gets the defaults of the core; one that gives no `SlashCommand` gets its id. A command that collides with a built-in command or with a type registered before it becomes `/<plugin>.<id>`, with a diagnostic.

**What the editor of a type needs from the core.** A property panel changes what is selected in the page, so the contract carries that from its first version:

- **Selection:** the page reports what is selected with stable ids the type writes into its markup (`data-alta-id`), over the bridge (`artifact/selection.changed`), and the host can set it (`host/selection.set`). The same selection is in the view context of 2.10.
- **Operations with a revision:** `alta artifact op` and the editor send the revision they expect and get back `{ revision, changed[] }`, or `artifact.conflict` with the current revision. An operation declares whether it only reads.
- **Editor endpoints:** the chrome of a type talks to its plugin over a transport scoped to the artifact tab. The calls of canvases (`alta.rpc`) are tied to a canvas instance (`src/CodeAlta/frontend/src/canvases/canvasRpc.ts`), so step 0.2 chooses whether an artifact tab is carried as such an instance or by a channel of its own.
- **Proof:** a fixture type that is not built in (step 0.3) selects an element and changes one of its properties, from the editor and from a Code Mode script, with no change of the core.

**What the C# plugin of an artifact may do.** It is a `PluginBase` scoped to its artifact: built and activated when the artifact is first opened or one of its operations runs, deactivated when its last view closes. In 5.0 it contributes the handlers its page calls (`artifact/plugin.invoke`), operations of this artifact, and editor chrome. That chrome runs in the window of the application and is code like the rest: it lives under `plugin/` and is part of what the trust covers. Its application-wide contributions (commands of `alta`, agent tools, session hooks, settings, canvases, credential providers, artifact types, stores and exporters) are ignored with a diagnostic: opening an artifact never changes what the application or other sessions can do. A new artifact type is distributed as a plugin, not inside an artifact.

**Sessions of an artifact.** One reach beyond itself is allowed, as the owner asked, for an artifact that shows agents at work: an artifact that declares `capabilities.sessions` and is trusted may create sessions and drive those it created, from its plugin (`Services.Sessions`) or over the bridge (`artifact/session.start`). Those sessions belong to the artifact: they are listed under it, the user sees and stops them like any other, and they run with the permission policy of its project, never a wider one. By default they are sandboxed to the folder of the artifact: they write only there, and read only there too, unless the manifest asks for the project and the trust covers it. Where the sandbox of the system is not available, the write guard and the read roots of the session hold the same limits. The capability is part of what the trust covers, and the banner names it. Without it, a page only drafts a message for the session beside it (2.7).

### 2.5 Stores in 5.0

CodeAlta runs no cloud service of its own. The `folder` and `zip` stores are the two forms of the format and live in `CodeAlta.Artifacts`. The two drive stores are a built-in plugin (`CodeAlta.Plugin.ArtifactDrives`) on the public `IArtifactStore` contract, enabled in Desktop, TUI and `altacli` alike.

| Store (`id`) | Form stored | Auth & reach | Versions & stale-write refusal | Links |
| --- | --- | --- | --- | --- |
| **Project folder** (`folder`) | Folder in project, declared in `.alta/projects.toml` | None (local workspace) | Git history (`git log`/`git show`); base revision is tree SHA-256 + `HEAD`, refusing stale writes with `artifact.conflict`. | Local path / git remote URL if known |
| **Zip on disk** (`zip`) | `<name>.alta-artifact.zip` (works with local synced folders too) | None (local disk) | Single zip updated atomically via `StagedFileReplacement`; checks current file SHA-256 against `expectedBaseRevision`. | File path |
| **Google Drive** (`google-drive`) | Single `<name>.alta-artifact.zip` updated in place | CodeAlta's registered Google OAuth 2.0 desktop client (loopback PKCE, tokens encrypted via `ISecretProtector`). Scope `drive.file` only: files CodeAlta created, and the files and folders, anywhere in the drive, that the user gives it through the Google Picker (served on loopback); never whole-drive scope. | Drive Revisions API (`revisions.list` / `get`); checks `headRevisionId` before the `PATCH` upload (`artifact.conflict` on mismatch). This is a check, then a write, with a window between the two: after the upload the store reads the revisions again, and when another writer got in between, it reports `artifact.conflict` with both revisions kept and pinned, so that none is lost; pins shared/reviewed revisions (`keepRevisionForever: true`, up to Drive's 200-pin limit). | `webViewLink` (read-only; never alters Drive permissions) |
| **Microsoft 365** (`microsoft-365`) | Single `<name>.alta-artifact.zip` updated in place | CodeAlta's registered Microsoft Entra ID public client (loopback PKCE, `common` authority, tokens encrypted via `ISecretProtector`). Two grants, both enforced by Microsoft: `Files.ReadWrite.AppFolder`, which limits the token to CodeAlta's own folder of the drive (`Apps/CodeAlta`) on personal and on work accounts; and, on work accounts, the files, folders and libraries granted to the CodeAlta application (`Files.SelectedOperations.Selected`, given by the owner of the item or an administrator), so that an artifact is stored wherever the user gave CodeAlta a place. Never a whole-drive scope: a place neither grant covers is refused, with what to grant. CodeAlta stores only user-connected `(driveId, folderItemId)` and picked item refs, and never reads or lists outside them. | Microsoft Graph `versions` API; `PUT .../content` (or resumable upload session > 4 MiB) sends `If-Match: <eTag>` so Graph enforces atomic stale-write refusal (`412` -> `artifact.conflict`). | `webUrl` (read-only; never alters M365 permissions) |

**Reach, as the owner decided:** an artifact can be stored in any part of a drive that the user granted to the CodeAlta application, and nowhere else. The grant is the platform's own (the Picker at Google; the app folder and the per-item grants at Microsoft), never a filter CodeAlta applies to a wider token.

**Repository note:** CodeAlta's registered clients are already desktop clients, and the drive stores use the same client IDs (`PublicSignInClients` in `src/CodeAlta.Server/Identity/SignIn/SignInOptions.cs`): at Microsoft Entra a multitenant and personal-accounts application on the platform "Mobile and desktop applications", with the loopback redirect and public client flows on; at Google a "Desktop app" client whose ID and "secret" come from the build. Today they serve only the sign-in of Fleet Server (scopes `openid profile email`), the server redeems the code, and no token of a provider reaches the desktop. No Google Drive or Microsoft Graph file access exists in `src`. What the drive stores add: the file scopes on the two registrations, the Drive and Picker APIs and a Picker API key in the Google project, the redeeming of the code by the application itself (so the Google client ID and its "secret", which Google documents as not secret for an installed application, ship with Desktop, TUI and `altacli`, not only with the server), and the client IDs in a project that both the server and the drive plugin reference. `FleetLoopbackRedirect` (`src/CodeAlta.Fleet/Server`), `ForwardedBrowserCallback.cs` and `ConfiguredProviderLogin.cs` (`src/CodeAlta.Hosting`) provide loopback callback plumbing.

### 2.6 Catalog, SQLite index, sub-project behavior, and Catalog canvas

#### Project map declaration (`.alta/projects.toml`)

Extend `ProjectManifest` (`src/CodeAlta.Catalog/ProjectManifest.cs`) and `ProjectManifestEditor` (`src/CodeAlta.Catalog/ProjectManifestEditor.cs`) with an `[artifacts.<key>]` table sharing `[labels.*]` and the exact same path validation and bounds as `[projects.<key>]`:

```toml
# <repository>/.alta/projects.toml
[labels.design]
name = "Design"
icon = "palette"
color = "#8f3f71"

[artifacts.onboarding-flow]
path = "docs/designs/onboarding"
labels = ["design"]
write = "folder"                   # default for artifacts: sessions stay in the artifact folder
```

- Using `[artifacts.<key>]` rather than overloading `[projects.<key>]` keeps older CodeAlta builds from displaying artifacts as code projects (they log one non-fatal `key.unknown` warning and ignore it), while 5.0 enforces path uniqueness across `projects` and `artifacts`.

#### Sub-project behavior

- Add `ProjectKind` (`Project`, `Artifact`) and optional `ArtifactId` to `ProjectDescriptor` (`src/CodeAlta.Catalog/ProjectDescriptor.cs`).
- Repository artifacts declared in `[artifacts.<key>]` and installed artifacts unpacked under `<project>/.alta/artifacts/<slug>/` materialize as sub-projects with `Kind = ProjectKind.Artifact`:
  - Inherit the repository's spaces, `AGENTS.md`, skills, prompts, MCP servers, and effective sandbox via existing `ProjectCatalog.SubProjects.cs` (`InheritedRoots`, `EffectiveSandbox`, `EffectiveSkillFolders`).
  - Support map labels (`DeclaredLabels`), user labels (`LabelCatalog`), hide/show visibility toggles, and **sessions attached directly to the artifact**.
  - `<project>/.alta/artifacts/` receives a generated `.gitignore` containing `*` (same pattern as `PluginRootBuildFileGenerator.WriteIgnoreFile`) so unpacked drive/zip artifacts never dirty git.
- **Guard interaction:** `AgentWriteGuard` judges a path from the deepest writable root above it (`src/CodeAlta.Agent/Runtime/Tools/AgentWriteGuard.cs`), so giving a session the folder of an installed artifact as a root would, alone, lose the protection of `.alta/` for its `plugin/`. A session attached to an installed artifact therefore gets that folder as a root **with `plugin/` and `.source.json` as protected roots** of its guard and of its sandbox profile; everything else of `.alta/` stays closed. Any other session reaches an installed artifact only through `alta artifact`, which checks the caller, the copy and the path at dispatch (2.9). The page of an artifact is served by the artifact's own resolver (2.7), never through a general exception in `BrowserFiles`.

#### SQLite catalog index

`ArtifactCatalogStore` registers on `IApplicationDatabase` (`src/CodeAlta.Catalog/ApplicationDatabase.cs`) with owner `"artifact_catalog"`, table prefix `"artifact_catalog_"`, schema version `1`:

| Table | Purpose |
| --- | --- |
| `artifact_catalog_items` | One row per `(artifact_id, location_key)`: `project_id`, `sub_project_id`, `space_ids_json`, `scope` (`repo \| installed \| global \| scratch`), `store_id`, `store_ref_json`, `local_path`, `type`, `type_version`, `schema_version`, `bridge_version`, card fields (`title`, `description`, `icon`, `color`, `banner_path`), `labels_json`, `has_plugin`, `network_origins_json`, `trust_state`, `code_hash`, `content_hash`, `revision_id`, `updated_utc_ticks`, `manifest_stamp`, `problem_code`, `problem_message`. |
| `artifact_catalog_fts` | FTS5 virtual table over `title`, `description`, `type`, `labels`, `project_name` for instant cross-project and global search. |
| `artifact_catalog_locations` | Projection, for the canvas, of the connected store folders (`store_id`, `location_id`, `display_name`, `project_id?`, `last_synced_utc_ticks`). The connections themselves are in `~/.alta/artifacts/connections.json`, which the stores own. |

- **Derived index, never the truth:** on startup (after `DesktopStartupGate`), the catalog verifies manifest stamps without walking repositories; on `alta artifact` mutations, `ProjectCatalog` changes, file-watcher events, or store sync, only affected rows update in one short `WriteAsync` transaction. Damaged or older tables are dropped and rebuilt from the files, the connections file and the trust and analysis records: nothing lives only in these tables. Tables of a newer version are left alone, and that CodeAlta reads the files. A drive that is offline keeps its last rows, marked stale. A process that does not own the application database (`altacli`, which never writes it) answers `alta artifact list` and `show` from the project map and the artifact folders; the host that owns the database picks its changes up from the manifest stamps.

#### Catalog canvas

Implemented as a canvas of the built-in plugin `builtin:artifacts` (canvas `catalog`, `Scope = Application`, button in the navigation rail, `/artifacts` command, `alta canvas open artifacts/catalog`) riding the existing `canvases.watch` RPC channel:

- **Create section:** one card per registered `ArtifactTypeContribution` (banner, icon, color, display name, short description, `/command` badge) to start a new artifact and attached session.
- **Browse & search section:** instant FTS5 search and filters across **Current project**, **Current space**, **All projects**, **Connected drives**, and **Scratch**, plus filters by type, store, label, and trust state; actions for **Import `.alta-artifact.zip`…**, **Connect Drive/M365 folder…**, Open, New session, Export, and Sync.

### 2.7 Artifact tab, sandboxed frame, vendored libraries, and versioned bridge

#### Sandboxed `artifact://` custom scheme

Generalizes `DesktopMcpAppViews` (`src/CodeAlta/Desktop/DesktopMcpApps.cs`) into `DesktopArtifactViews` (`src/CodeAlta/Desktop/Artifacts/DesktopArtifactViews.cs`), registered in `DesktopApplication.cs` as `NeoCustomScheme.Create("artifact", artifactViews)`. `src/CodeAlta/neoastra.json` updates `frame-src mcpapp:` to `frame-src mcpapp: artifact:;` (preserving `script-src` and `ImportMapPolicyTests`).

- **One origin per copy of an artifact:** `artifact://<origin>/v/<token>/<relativePath>`, where `<origin>` is the first 32 hex chars of an HMAC-SHA256, keyed by a secret of this profile, of the canonical physical folder of the copy (`ArtifactOrigin.Compute`). The id of the manifest plays no part: an artifact cannot choose its origin, and two copies with one id, installed or not, never share `localStorage`, IndexedDB, or Cache Storage. A copy that moves starts with empty storage.
- **Token per open view:** 128-bit random token, rotated on reload and revoked on close. Only `GET` and `HEAD` are served. Canonical path resolution (`PhysicalPath.Resolve`) rejects traversal, symlinks leaving the folder, `plugin/`, `.source.json`, `review/`, and `BrowserFiles.IsSecret`.
- **Response headers (`DesktopArtifactPolicy.Build`):**
  ```http
  Content-Security-Policy: default-src 'none'; script-src 'self' 'unsafe-inline' <trusted-cdns>; style-src 'self' 'unsafe-inline' <trusted-cdns>; img-src 'self' data: blob: <trusted-cdns>; font-src 'self' data: <trusted-cdns>; media-src 'self' data: blob: <trusted-cdns>; connect-src 'self' <trusted-cdns>; frame-src 'none'; object-src 'none'; base-uri 'self'; form-action 'none'; frame-ancestors app://codealta; webrtc 'block'
  Permissions-Policy: camera=(), microphone=(), geolocation=(), display-capture=(), usb=(), hid=(), serial=(), bluetooth=(), midi=(), payment=(), clipboard-read=(), clipboard-write=()
  X-Content-Type-Options: nosniff
  Referrer-Policy: no-referrer
  Cross-Origin-Opener-Policy: same-origin
  Cross-Origin-Resource-Policy: same-origin
  Cache-Control: no-store
  ```
  `<trusted-cdns>` is empty unless declared in `capabilities.network`, validated as strict `https://host[:port]` origins, and trusted.
- **Iframe attributes:** `sandbox="allow-scripts allow-same-origin allow-forms"`, `allow=""`, `referrerPolicy="no-referrer"`. `DesktopApplication.DecidePermission` already restricts device/clipboard/font permissions to `app://codealta`.
- **Vendored libraries (`/_codealta/lib/`):** built once into a content folder that every frontend ships (`content/artifact-vendor/<name>@<major>/`, as the user guide is shipped), with a pinned SHA-256 manifest: `altacli`, which is distributed alone, packs a zip with the same bytes as Desktop. The first set is chosen in step 4.1 among the packages `src/CodeAlta/frontend/package.json` already has (`katex`, `highlight.js`, `dompurify`, `echarts`, `vega`, `vega-lite`); a library that is not there (a diagram renderer, an icon set) is a new dependency to justify. Served read-only at `artifact://<origin>/v/<token>/_codealta/lib/<name>@<major>/...`: from the artifact's `vendor/<name>@<major>/` when it holds one, else from the host's set. Copied into `vendor/` on zip pack, so a zip opens the same offline and on a later CodeAlta.
- **In-artifact navigation:** unlike `McpAppView` (which terminates after the first document load), sibling navigation within the exact same `artifact://<origin>/v/<token>/` prefix is allowed and performs a fresh bridge handshake per page; any navigation outside that prefix is blocked and replaces the view with *"The view left its artifact."* `DesktopApplication.DecideNavigation` cancels today every navigation that is not a document of the application: step 4.2 finds out on each engine whether the navigation of a frame reaches it, and allows only one that stays inside the `artifact://` prefix the frame already shows.
- **Serve-time helper (`/_codealta/helper.js`):** appended to served HTML documents in memory (never written to disk). Captures uncaught exceptions, rejected promises, `console.error`, and CSP violations for the toolbar and agent; implements element/area picking for **Comment** mode (applying `AnnotationRedaction` rules); blocks file drops/pastes by default; notifies the host when an editable element holds focus so window shortcuts do not steal keys; preserves scroll position across live reloads.
- **Live reload and failure resilience:** `DesktopArtifactFileWatcher` debounces folder edits and swaps in a new token. If the updated page hits a load/script error, the toolbar surfaces the error with line/column and offers **Keep previous / Reload / Send error to session**, keeping the last good render available.
- **Markdown artifacts & any project HTML file:** a `.md` entry renders inside a bundled sandboxed HTML wrapper using the vendored Markdown bundle (math through `katex`; fenced diagrams only if step 4.1 vendors a renderer). Any `.html`/`.htm` file of a project opens in an artifact tab as an ephemeral plain `page` artifact (read-only synthesized manifest, zero network, Comment mode, live reload, optional **Convert to artifact…**).
- **Outside the Desktop frame (Open in browser, TUI, `altacli`):** a loopback server gives the browser a wrapper document of CodeAlta whose only content is a frame on the artifact with `sandbox="allow-scripts allow-forms"`. The page gets an opaque origin, so no cookie and no storage of `127.0.0.1` is shared between artifacts or with another local server, and the same response headers apply. There is no bridge there. Where a browser cannot be shown to hold these rules (the tests of step 4.8 watch the network), the command refuses an artifact that came from outside and proposes an export. The TUI serves for as long as it runs; `altacli` serves in the foreground until it is interrupted.

#### Versioned host bridge (`bridgeVersion: "1.0"`)

JSON-RPC 2.0 over `postMessage`, verified by `event.source === iframe.contentWindow` and `event.origin === expectedOrigin` (upgrading to a transferred `MessageChannel` port after `artifact/initialize`), capped at 8 in-flight requests and 16 KiB per session message. Pages work cleanly without a host when no bridge answers.

| Tier | Method / Notification | Direction | Gate |
| --- | --- | --- | --- |
| **1 — Always** | `artifact/initialize`, `artifact/ready`, `artifact/size`, `artifact/error`, `artifact/focus` | Frame → Host | Handshake required before other calls |
| **1 — Always** | `artifact/tweaks.register`, `artifact/tweaks.changed` | Frame → Host | Values are checked against the declared controls and kept in the state of the view. They are written into the artifact only when the user saves them, or by an operation; never for a read-only artifact. |
| **1 — Always** | `artifact/pick.selected` | Helper → Host | Active only while host enabled Comment/Edit pick mode |
| **1 — Always** | `artifact/selection.changed`, `host/selection.set` | Both | The stable ids of the type's markup (2.4); carried to the editor chrome and to the view context |
| **1 — Always** | `artifact/open-link` | Frame → Host | `http`/`https` only, user gesture, shows destination, opens system browser |
| **1 — Always** | `host/context-changed`, `host/tweaks-toggle`, `host/tweaks-apply`, `host/pick-mode`, `host/reload-prepare`, `host/teardown` | Host → Frame | Sent only after `artifact/ready` |
| **2 — The user sends** | `artifact/send-message` | Frame → Host | The text is put in the composer of the attached session as a draft marked as coming from the page; the user reads it and sends it. At most 1 per 2 s, max 16 KiB. A page never submits a prompt by itself. |
| **3 — Trusted** | `artifact/download` | Frame → Host | Declared `capabilities.downloads: true`, opens native save dialog |
| **3 — Trusted** | `artifact/session.start`, `artifact/session.send` | Frame → Host | Declared `capabilities.sessions: true` and trusted; reaches only the sessions this artifact created |
| **3 — Trusted** | `artifact/plugin.invoke` | Frame → Host | Only after the artifact's C# plugin is trusted; the bridge reaches only the handlers of that plugin. The plugin itself is local code with the rights of the user, which is what the trust action says. |

A navigation inside the artifact ends the port, and every pick or selection state of the previous document, before the new handshake.

### 2.8 Trust model, safety analysis, and outgoing secret scan

#### Incoming trust (C# code and network CDNs)

- **Project-folder artifacts** (declared in a project's `.alta/projects.toml` or plain project `.html` files): trusted as the project is, matching `<project>/.alta/plugins/`. No trust banner; C# plugin builds/loads unless safe mode (`CODEALTA_DISABLE_PLUGINS=1`) is on. Its code is built when the artifact is first opened or one of its operations runs, never when the project is only listed.
- **External / installed artifacts** (unpacked from a zip or drive under `<project>/.alta/artifacts/<slug>/` or `~/.alta/artifacts/<slug>/`): **untrusted by default**.
  - Before trust, the card and sandboxed HTML page open immediately with **no C# compilation/loading** (compiling runs MSBuild/NuGet and is itself code execution) and **no CDN origins** in CSP.
  - A trust banner lists all files under `plugin/`, any statically parsed `#:package` references, and all declared `capabilities.network` origins, with **Inspect files**, **Analyze safety**, and **Trust this version**. The banner says what the grant is: this code runs on this computer with the rights of the user, as any plugin does (`doc/plugins.md`), and is not sandboxed.
  - **Hash binding:** `trustHash = SHA256(the plugin object of the manifest (entry, required host version) + sorted relative paths and bytes of all files under plugin/, editor chrome included + sorted capabilities.network + capabilities.downloads + capabilities.sessions)`. What is hashed is what is built: the build runs on a staged copy of exactly those bytes; a source may use two directives only, `#:include` of a C# file under `plugin/` (`PluginBuildService` follows an include wherever it points, `src/CodeAlta.Plugins/PluginBuildService.cs`) and `#:package` with an exact version; every other directive (a property, an SDK, a project) is refused, as is a source that is not UTF-8, and a file on the disk under `plugin/` that the artifact does not carry. Persisted in `~/.alta/artifacts/trust.json` (under `GlobalRoot`, versioned, replaced through `StagedFileReplacement` under a `LockFile` of `CodeAlta.Core`, separate from the rebuildable SQLite index).
  - Editing `index.html`, CSS, assets, or `review/` leaves `trustHash` unchanged (no re-prompt). Changing any byte under `plugin/` or adding a CDN origin changes `trustHash`, immediately unloads the artifact plugin, locks CSP back to `'self'`, and shows the trust banner again.
  - **From outside into a project:** `alta artifact keep`, `remix`, or a move, that brings an installed artifact with untrusted code into a project folder asks for the trust first, since the trust of the project covers it from then on.
- **Staged C# plugin builds:** the plugin of an artifact, of a project or trusted from outside, is staged into `~/.alta/cache/artifact-plugins/<artifact-id>/<code-hash>/`, where `PluginRootBuildFileGenerator` writes `Directory.Build.props`/`targets`/`Packages.props`/`global.json` and `PluginBuildService` compiles into a collectible `PluginAssemblyLoadContext`. Repository folders are never polluted with MSBuild files. Artifact plugins inherit project-plugin limits: no `GetCredentialProviders()`, no `Services.Asks`, `Services.Permissions`, or `Services.Machines`. The build starts `dotnet`: it is declared where the commands that start programs are, so that a session with the shell turned off, or a sandboxed one, cannot cause it.
- **Optional safety analysis session (`alta artifact analyze <ref>`):**
  - Launched only on user request, after telling the user which provider and model will receive the content of the artifact. Runs a session **without any tool** and without the project around it (no instructions of the project, no MCP server, no skill, no history of another session): its only input is the text of the artifact's files, bounded in size, passed through the secret scan, and wrapped by a dedicated built-in prompt inside random-nonce delimiters (e.g. `<untrusted-artifact-7f3a9c>...</untrusted-artifact-7f3a9c>`) after neutralizing look-alike tags.
  - Returns structured JSON: `{ confidence: 0..100, riskLevel: "low|medium|high", summary, findings[] }`. Displayed on the trust banner to inform the user; **never** grants trust automatically. The result is kept beside the trust record with the digest of what was read, and is void as soon as that digest changes.

#### Consent only a person gives

Trusting code and letting a secret leave are the two decisions an agent must not be able to take. A button of the page is not enough: a session with the UI tools turned on clicks in the window of CodeAlta Desktop (`src/CodeAlta/Desktop/Ui/DesktopUiPlugin.cs`), and the permission path can approve by policy (`SessionPermissionService`). Both decisions therefore go through one confirmation that the UI tools neither see nor drive and that no approval policy answers. It is the presence check CodeAlta already has for the secrets of vaults (`IUserPresenceVerifier` of `CodeAlta.Credentials`: Windows Hello, Touch ID or the password of the account), as the owner decided. Where the system cannot verify the user (`GetAvailabilityAsync`), a dialog of the system, outside the page, asks instead. The banner and the dialog of the page only start it.

- The confirmation is bound to what it showed: the trust to the `trustHash`, the lifting of a secret block to the digest of the staged bytes and to their destination. A change after it asks again.
- Where no person can answer (`altacli`, an automation, a sandboxed session), the answer is no.

#### Outgoing secret scan

Before any save to a drive (`keep` to a drive, `push`) or any export (`zip`, `html`, `docx`, `pdf`, `pptx`, `png`), `ArtifactSecretScanner` scans all text content (including HTML comments, inline scripts, CSS, JSON, Markdown, `design-system/`, and `review/` if included) using three deterministic layers:

1. **Known secrets of this machine:** exact, JSON-escaped, and percent-encoded values from `AgentSecretMasker` / `LocalSecretStore.GetSecretValues()`.
2. **Structured token/key detectors:** PEM private keys, JWTs, well-known API/PAT/access-key prefixes (`ghp_`, `gho_`, `github_pat_`, `sk-`, `AKIA`, `ASIA`, `AIza`, connection strings with `AccountKey=`), URL credentials (`https://user:pass@`), and `AnnotationRedaction.SecretValue` patterns.
3. **Secret filenames:** `BrowserFiles.IsSecret`.

If any finding matches, the operation **blocks** and presents redacted findings (file, line, rule, masked preview — never the full secret): Only the user lifts the block, through the confirmation of the section above, also when an agent ran the command: Desktop shows the findings (**Cancel** / **Export anyway**) and then asks for that confirmation. The scan runs on the staged bytes, and those bytes are what leaves: nothing is packed again after it. No option of `alta artifact` confirms in the caller's place: where no person can answer (`altacli`, an automation, the TUI until it has such a confirmation), the command ends with exit code `4` (`artifact.secretsDetected`) and the redacted findings.

### 2.9 `alta artifact` commands and Code Mode parity

`"artifact"` is added as a reserved built-in root in `BuiltInAltaCommandContributor.Artifacts.cs`, `PluginAltaCommandContributor.ReservedRootCommands`, and `AltaCommandRegistryOptions.CliBuiltInRoots`. Because `AltaCommandRegistry.Describe` automatically exposes every command to `AltaScriptBinding`, Code Mode scripts immediately get `alta.artifact.*` functions.

| Command | Policy | Behavior (Desktop / TUI / `altacli`) |
| --- | --- | --- |
| `alta artifact types` | Read | Lists registered types, cards, `/commands`, supported versions, operations, exporters. |
| `alta artifact stores` | Read | Lists stores, sign-in status, and connected folders. |
| `alta artifact store connect\|disconnect <store> [--location]` | Mutating | Signs in to a store and connects or removes a folder of it; choosing a file or a folder opens the picker of the store for the user. Refused where no person can answer. |
| `alta artifact vendor <ref>` | Mutating | Copies the locked libraries of the artifact into its `vendor/` folder. |
| `alta artifact list [--project] [--space] [--type] [--store] [--label] [--query] [--scratch] [--all]` | Read | Queries SQLite catalog; returns compact `alta.artifact.item` records + summary. |
| `alta artifact show <ref> [--detailed]` | Read | Manifest, card, trust status, versions, `DescribeAsync` Markdown, operations, diagnostics. |
| `alta artifact create <name> --type <id> [--project] [--path] [--scratch] [--title] [--description] [--design-system] [--label...] [--open] [--stdin]` | Mutating | Creates artifact via `IArtifactType.CreateAsync`; registers in `.alta/projects.toml` (folder) or session scratch storage (`--scratch`). |
| `alta artifact keep <scratch-ref> --store <id> [--project] [--path] [--location]` | Mutating | Moves scratch artifact into a durable store and updates catalog & open tab. |
| `alta artifact open <ref-or-html-path> [--browser]` | Read | Desktop: opens/focuses sandboxed artifact tab (`--browser` opens system browser). TUI/`altacli`: serves the sandboxed wrapper of 2.7 on loopback and opens the browser (no embedded viewer); `altacli` keeps running while it serves. |
| `alta artifact op <ref> <operation> [--expected-revision] [--stdin]` | Policy per op | Runs a type-declared `ArtifactOperationDescriptor` with JSON input and answers the new revision and what changed, or `artifact.conflict`; same path used by editor chrome. |
| `alta artifact update <ref> [--title] [--description] [--icon] [--color] [--banner] [--label...] [--library...]` | Mutating | Updates manifest/card fields, and the libraries the page names, with revision check. |
| `alta artifact check <ref>` | Read | Runs core manifest/path checks, `IArtifactType.ValidateAsync`, and dry-run secret scan. |
| `alta artifact upgrade <ref> [--dry-run]` | Mutating | Runs core + type step migrators and writes updated files atomically. |
| `alta artifact pack <ref> --out <file.alta-artifact.zip> [--include-review]` | Mutating | Secret-scans, copies declared vendored libraries, writes deterministic zip. |
| `alta artifact unpack <file.alta-artifact.zip> [--project] [--name] [--global]` | Mutating | Validates zip limits & denylist, unpacks to `.alta/artifacts/<slug>/` (or `~/.alta/artifacts/<slug>/`), indexes. |
| `alta artifact push <ref> [--store] [--location] [--base-revision] [--include-review]` | Mutating | Secret-scans, packs, uploads in place with stale-write refusal (`artifact.conflict`). |
| `alta artifact pull <store-ref> [--project] [--revision]` | Mutating | Downloads revision from store, validates & unpacks, indexes. |
| `alta artifact revisions <ref> [--limit]` | Read | Lists revisions from owning store (git commits, Drive revisions, Graph versions). |
| `alta artifact link <ref> [--revision]` | Read | Returns shareable store link without changing permissions. |
| `alta artifact export <ref> --format <id> --out <path> [--include-review]` | Mutating | Secret-scans, runs matching `IArtifactExporter` (`zip`, `html`, `docx`, `pdf`, ...). |
| `alta artifact comment list\|add\|reply\|address <ref> [--stdin]` | Read / Mutating | Reads and updates `review/comments.json`. An agent answers a thread and marks it `addressed`; only a user resolves it, in Desktop, as for the reviews of changes. |
| `alta artifact analyze <ref>` | Read | Runs read-only safety analysis session on an external artifact and returns confidence + findings. |
| `alta artifact remix <ref> --name <new> [--project] [--path]` | Mutating | Copies artifact with a fresh UUID and `provenance.remixedFrom`. |
| `alta artifact delete <ref> [--delete-files]` | Mutating | Unregisters from catalog / project map; `--delete-files` removes local folder. |

**Authorization is decided at dispatch, not by the name of a command.** `alta` runs in CodeAlta with the rights of the user, outside the sandbox of a session (`AltaSandboxGate.cs`), and `show`, `check` and `op` can call the handlers of a type plugin. So `ArtifactService` checks, for each call, who calls (the session and its policy), which copy (of the project, installed, scratch), which operation, and where its output goes:

- A sandboxed session runs only what the core itself implements, on artifacts inside its roots: `types`, `list`, `show` and `check` without the handlers of a plugin, `comment list`, `create --scratch`, and the file operations of the built-in `page` type with their paths checked. It is refused every handler of a plugin, `push`, `pull`, `unpack`, `export`, `delete --delete-files` and any build.
- No command calls the code of an untrusted artifact, whoever asks.
- An operation declares whether it only reads; a read never calls a handler that is not declared so.

```js
// Code Mode script authoring a full page artifact lifecycle
const created = await alta.artifact.create({ name: "q4-metrics", type: "page", title: "Q4 Metrics", open: true });
await alta.artifact.op({ ref: created.id, operation: "write-file", stdin: JSON.stringify({ path: "index.html", content: html }) });
const check = await alta.artifact.check({ ref: created.id });
if (check.errors.length === 0) {
  await alta.artifact.export({ ref: created.id, format: "pdf", out: "out/q4-metrics.pdf" });
}
```

### 2.10 Starting an artifact, view context, scratch work, and built-in `page` type

- **Three entry points:**
  1. **Prompt & slash command:** natural language or `/<slashCommand>` (e.g. `/page`, later `/slides`, `/design`) registered dynamically from active `ArtifactTypeContribution`s; expands/activates the type's skill on submit without mutating the system prompt.
  2. **Composer choice:** an **Artifact** picker in the composer toolbar displaying each registered type's icon, color, title, and description so a user can pick a type before typing.
  3. **Catalog canvas:** clicking a type card creates an artifact (in project or scratch) and opens the artifact tab beside an attached session.
- **View context (prompt-cache safe):** while an artifact tab is open beside a session, the host appends an `AgentInputItem.HostContext("artifact", ...)` item to the outgoing prompt (matching `src/CodeAlta.Orchestration/Runtime/SessionRuntimeService.WorkFolder.cs:338` and `src/CodeAlta.Plugin.Browser/BrowserPlugin.cs:360`) carrying open artifact id, type, revision, active mode (`interact|comment|edit`), current selection, pending comment count, and `dirty` flag. The system prompt remains byte-stable.
- **Scratch work:** stored per session under `<StateRoot>/sessions/yyyy/MM/dd/<session-id>.attachments/artifacts/<slug>/` (beside `PromptImageAttachmentStore` attachments), so it never dirties git and cleans up automatically when session retention retires the session. **Keep** (`alta artifact keep`) promotes it to any store.
- **Built-in `page` type:** supports `index.html` (plain HTML/CSS/JS, no build step) and `index.md` (Markdown); ships built-in skill `src/CodeAlta.Catalog/BuiltinSkills/artifact-page/SKILL.md`; declares operations `write-file`, `delete-file`, `set-entry`, `set-tweaks` (the card of any artifact is changed by the core, `alta artifact update`); exports to `zip`, single-file `html`, `pdf` and `png` as the browser engine renders the page, and `docx` through OfficeIMO (complete for a Markdown page; for an HTML page, what maps to a document: headings, text, tables, images).
- **Provider-native artifact tools off:** `src/CodeAlta.Agent.Claude/ClaudeCodeLauncher.cs` adds any CLI-native artifact tool to `--disallowedTools` and `ClaudeCodePrompts.cs` directs sessions to `alta artifact`; API provider adapters (`src/CodeAlta.Agent.*`) never enable provider-native artifact betas or tools.

## 3. Architecture fit

```mermaid
flowchart LR
  subgraph Plugins["Built-in & User Plugins"]
    PT["IArtifactType<br/>(page; later slides, design, design-system)"]
    PS["IArtifactStore<br/>(folder, zip, Google Drive, M365)"]
    PE["IArtifactExporter<br/>(zip, html, pdf, png, OfficeIMO docx)"]
  end

  subgraph Core["CodeAlta.Artifacts (headless)"]
    AS["ArtifactService<br/>(ops, versioning, scratch)"]
    CAT["ArtifactCatalogStore<br/>(SQLite + FTS5)"]
    SEC["TrustStore + SecretScanner"]
    ARC["Archive pack/unpack<br/>+ Import validator"]
  end

  subgraph Interfaces["Surfaces"]
    LT["alta artifact + Code Mode<br/>(Desktop, TUI, altacli)"]
    DSK["Desktop: ArtifactsRpc +<br/>Catalog Canvas + ArtifactTab"]
    FRM["artifact:// sandboxed iframe<br/>(own origin, CSP, vendored libs)"]
  end

  Plugins --> AS
  AS --> CAT
  AS --> SEC
  AS --> ARC
  LT --> AS
  DSK --> AS
  DSK <-->|"versioned postMessage bridge"| FRM
```

| Project / Path | Responsibility | New / Modified |
| --- | --- | --- |
| `src/CodeAlta.Artifacts.Format/` | The format of an artifact and its rules, on `CodeAlta.Core` only: manifest and upgrade steps, paths and names, review record, zip pack and unpack, the check of a folder, what a trust covers and its hash, the secret scan, the origin of a copy, the response headers. | New project |
| `src/CodeAlta.Plugins.Abstractions/Artifacts/` & `PluginBase.cs` | Public `IArtifactType`, `IArtifactStore`, `IArtifactExporter` and their contributions, written with the types of the format. | New folder, modified `PluginBase.cs` and `PluginContributions.cs`; references `CodeAlta.Artifacts.Format` |
| `src/CodeAlta.Catalog/` | `[artifacts.<key>]` in `ProjectManifest.cs` & `ProjectManifestEditor.cs`; `ProjectKind.Artifact` on `ProjectDescriptor.cs` & `ProjectCatalog.SubProjects.cs`; `CatalogOptions.ArtifactsRoot`. | Modified |
| `src/CodeAlta.Artifacts/` | Headless engine above the format and the contracts (zero UI/NeoAstra/Terminal.UI refs, no OAuth or Office dependency): `ArtifactService`, `ArtifactCatalogStore` (SQLite), the trust record, the connections, the `folder` and `zip` stores, the `zip` exporter. | New project (added to `src/CodeAlta.slnx`) |
| `src/CodeAlta.Plugin.Artifacts/` | Built-in plugin `builtin:artifacts`, on the public contracts as a user plugin is: the `page` type, the `html`, `pdf`, `png` and OfficeIMO `docx` exporters, the Catalog canvas (as `CodeAlta.Plugin.Statistics` holds its canvas). | New project (OfficeIMO pinned in `src/Directory.Packages.props`) |
| `src/CodeAlta.Plugin.ArtifactDrives/` | Built-in plugin `builtin:artifactdrives`: the `google-drive` and `microsoft-365` stores, their sign-in and their connected folders. | New project |
| `src/CodeAlta.Plugins/` | Contribution registration for types/stores/exporters; staged artifact `plugin/plugin.cs` compilation & collectible loading in `~/.alta/cache/artifact-plugins/` after trust. | Modified |
| `src/CodeAlta.Orchestration/` | Wire `ArtifactService` into `CodeAltaHost`, host-context injection (`artifact`), `/type` command routing, read-only safety analysis child-session helper. | Modified |
| `src/CodeAlta.LiveTool/` | `BuiltInAltaCommandContributor.Artifacts.cs`; reserve `"artifact"` in `PluginAltaCommandContributor.cs`; add to `AltaCommandRegistryOptions.CliBuiltInRoots` and `AltaSandboxGate.cs`. | New partial, modified registries |
| `src/CodeAlta.Agent/Runtime/Tools/AgentWriteGuard.cs`, `src/CodeAlta.Catalog/ProjectManifest.cs` | Expose the forbidden-path policy as one API for the import of a zip; protected roots for a session attached to an installed artifact. | Modified |
| `src/CodeAlta.Agent.Claude/` | Keep CLI-native artifact tools off in `ClaudeCodeLauncher.cs` and `ClaudeCodePrompts.cs`. | Modified |
| `src/CodeAlta/Desktop/Artifacts/`, `Desktop/Rpc/ArtifactsRpc.cs`, `Desktop/DesktopApplication.cs`, `neoastra.json`, `BootRpc.cs` | `artifact://` custom scheme (`DesktopArtifactViews`, `DesktopArtifactPolicy`), file watcher, vendored assets, `ArtifactsService`, the page module of the Catalog canvas, `frame-src mcpapp: artifact:;`. | New folder/RPC, modified startup & CSP |
| `src/CodeAlta/frontend/src/artifacts/`, `fileTabs.ts`, `windows/tabRefs.ts`, `vite.config.ts` | `ArtifactTab`, `ArtifactFrame`, `artifactBridge` + `bridgeVersions`, toolbar, Comment/Tweaks UI, trust banner, secret-scan dialog, Catalog canvas module, composer picker. The vendored set is built once as content every frontend ships (2.7). | New folder, modified tab/build wiring |
| `src/CodeAlta.Tui/` & `src/CodeAlta.Cli/` | Wire `ArtifactService` via `CodeAltaHost`; expose `alta artifact` commands, exports, and browser-open fallback; no TUI viewer. | Modified (`CliHost.cs`, TUI composition) |
| `src/CodeAlta.Desktop.Tests/` & `src/CodeAlta.Tests/` | Update `DesktopArchitectureTests.cs` (allow `CodeAlta.Artifacts`), `RpcChannelBudgetTests.cs` (only if a channel is added, see section 6), `ArchitectureGuardrailTests.cs` (assert `CodeAlta.Artifacts` references no frontend). | Modified |

### Invariants (what must not happen)

- An artifact page **never** loads on `app://codealta`, **never** shares an origin with another artifact, and **never** reaches the NeoAstra native bridge.
- An external artifact's C# code is **never** built or loaded before user trust, and a trust grant **never** outlives a change to `plugin/` or `capabilities.network`.
- Outgoing exports and drive uploads **never** skip `ArtifactSecretScanner`, and an agent **never** bypasses a secret-scan block on its own.
- Opening an artifact from a newer version or an uninstalled type **never** crashes or strips unknown manifest/`typeData` fields.
- Artifact view context **never** modifies the byte-stable system prompt.
- A page **never** submits a prompt to the session beside it and, without the trusted `sessions` capability, never starts one; an agent **never** gives the trust of an artifact or lifts a secret block: both need the confirmation only a person gives.
- A file of an artifact is **never** lost by a pack, an unpack or a migration because the plugin of its type is absent.

## 4. Phased implementation steps

Each phase ends with a buildable, verified increment, and a command lands in the phase that holds its gate: none ships before the check that protects it. The whole core, phase 6 included, is done before the Slides plan starts, as the owner ordered.

After each phase, two adversarial reviews of its commits are asked from read-only child sessions, one on `codex:gpt-6.2-astra@high` (the first round, of Phase 1, was on `codex:gpt-6.2-sol@max`) and one on `antigravity-acp:gemini-4-neon@high` (the owner's instructions of 2026-11-26); each finding is checked, and what holds is fixed before the next phase.

### Phase 0 — Proofs before the contracts are written

- [x] 0.1 Check OfficeIMO on a sample page and a sample Markdown file: the packages, the licenses of what they depend on (the PDF bridge of its Word package brings a third-party PDF engine with terms of its own), what of an HTML page it maps; and print the same page to PDF through the browser engine.
  - Done on 2026-11-26 (a check outside the sources, under the ignored `tmp/artifact-core/officeimo-check/`). Pin `OfficeIMO.Word`, `OfficeIMO.Word.Markdown` and `OfficeIMO.Word.Html` 3.6.2 for DOCX, and `OfficeIMO.PowerPoint` later; they bring the Open XML SDK and AngleSharp, all MIT. No third-party PDF engine comes with them: it was a dependency of old versions of `OfficeIMO.Word.Pdf`, which this plan does not reference.
  - Markdown maps fully to DOCX. Of an HTML page, headings, text, links, lists and inline SVG are kept; a canvas, scripts and CSS layout are lost, table borders too, and an image is kept only when it is inlined as a `data:` URI first. The converter returns a report of what it lost (`OfficeConversionReport`), which the exporter shows to the user.
  - The browser engine prints the same page whole (headless Edge, PDF and PNG). `src/CodeAlta.Browser` has `Page.captureScreenshot` only: `Page.printToPDF` is not in `src/CodeAlta.Browser.Cdp.Generator/cdp-methods.json` and is added in step 6.1.
- [ ] 0.2 Prove the presence check as the confirmation of 2.8, and the dialog of the system where it is not available: the UI tools of a session answer neither. Find what the channel budget of 40 protects (the limits of the window's host in `DesktopApplication.RunOwnedAsync`), then choose with a small proof the transport of an artifact tab and of its editor endpoints: a channel that exists if it fits, else a new one, with the budget raised as far as that limit allows.
  - [x] Read the code for both, on 2026-11-26: who can verify the user, and what the channel budget protects (the two notes below).
  - [ ] Prove the presence check as the confirmation, and the dialog of the system where it is not available (with step 4.6, which shows them).
  - [ ] Prove the canvas carrier with an artifact tab open in two windows, or fall back to one `artifacts.watch` channel (with step 4.3).
  - Consent: only Desktop has a verifier (`SystemUserPresence.ForThisSystem`, `DesktopApplication.cs`); the TUI and `altacli` have none, so their answer is no. `CodeAlta.Artifacts` declares a small port for the confirmation and `CodeAlta.Orchestration`, the only project that references `CodeAlta.Credentials`, implements it by calling the verifier directly (not `CredentialBroker.ConfirmAsync`, which is tied to secret names and timed grants). The grant is single-use, in memory, keyed on purpose, hash and destination, and the bytes are hashed again after the answer. The dialog of the system is `INeoDialogs.ShowMessageAsync` of NeoAstra, with Cancel as its first button; it is weaker than the presence check (another process of the user can click it), and the documentation says so. No answer, a timeout, a closed window or a request that comes from another device mean no.
  - Channel: the budget counts the channel methods the services offer, not the open channels; what it protects is `MaximumChannelsPerSession = 512` (`DesktopApplication.cs`), far above the worst case. First choice: the artifact tab is an instance of a canvas of `builtin:artifacts`, keyed by the copy of the artifact, on the existing carrier (`canvasHub.rpc`), with no new channel. To prove first: a canvas open in the main window and in a second one, since a new watcher of `canvases.watch` replaces the previous one and drops its sessions (`DesktopCanvases.cs`); if the last watcher wins, keep one outbox per window there. Fallback: one `artifacts.watch` channel routed per window, with `Offered = 41` and `PageBudget = 48`.
- [ ] 0.3 Write the fixture type plugin of the tests (not built in, compiled from source, several files of its own at the root of the artifact, one operation, a selection) that phases 1 to 5 must carry without a change of the core.
  - [x] The fixture type at the level of the engine: `fixture.deck` of `ArtifactServiceTests` (not built in, with `deck.json` at the root of the artifact, a folder of slides, operations that read, write one file and write several together, and an upgrade from its first version) creates, changes, upgrades and round-trips an artifact through the service with no change of the core.
  - [ ] The same type compiled from source through the plugin runtime, as a user's plugin is. (The code an artifact carries is compiled from source in `ArtifactPluginHostTests`; a type is brought by a plugin of the user or of a project, which the runtime already builds: the fixture type as such a plugin is still to write.)
  - [ ] Its selection in the editor (with step 4.6).

### Phase 1 — Contracts, format, versioning/upgrade, and zip archive

Review of this phase (2026-11-26), on the commits up to the contracts: the review on `antigravity-acp:gemini-4-neon@high` gave 20 findings, nearly all of which held; they are fixed in the commit "Fix what the first review of the artifact format found". Not taken, each for a later step: the one shared list of forbidden names (step 1.4), turning peer connections off in the view and the resource policy of a frame without an origin (steps 4.2 and 4.7, said in the remarks of `ArtifactResponsePolicy`), and what the Slides and Design System plans will ask of the type contract. The review on `codex:gpt-6.2-sol@max` was refused twice by its provider's policy on security content; asked a third time on API design, correctness and tests only, it gave 16 findings. Those the first round had not fixed are fixed in "Fix what the second review of the artifact format found": a recovery that could remove a neighbour folder, saves of the review record that lost each other's change, an upgrade that could be published before it ended, a newer manifest that showed nothing for one member it could not read. Not taken: binding the id of a type to the id of its plugin (the ids of plugins are no stable namespace today; the service chooses a type by scope in step 2.3), and a declared capability for upgrades (a type that has none says so when it is asked).

- [x] 1.1 Define artifact plugin contracts in `src/CodeAlta.Plugins.Abstractions/Artifacts/` (`ArtifactCard`, `ArtifactManifestSnapshot`, `ArtifactTypeContribution`, `IArtifactType`, `ArtifactStoreContribution`, `IArtifactStore`, `ArtifactExporterContribution`, `IArtifactExporter`, `ArtifactOperationDescriptor`, `ArtifactDiagnostic`, `IPluginArtifactService`) and add virtual contribution methods to `PluginBase.cs` and `IPluginServices`.
  - Done, with one change of this plan, taken on the owner's "proceed" (2026-11-26): the contracts need the types of the format, and the engine needs the contracts, so the format is a project of its own, `CodeAlta.Artifacts.Format`, on `CodeAlta.Core` only; `CodeAlta.Plugins.Abstractions` references it and writes the contracts with its types (no second shape of the manifest); `CodeAlta.Artifacts` is the engine above both. A source plugin is compiled against the format too (`PluginRootBuildFileGenerator.DefaultHostAssemblyNames`).
  - The contributions are registered by the plugin runtime (`PluginArtifactValidation`, `PluginPoint.ArtifactType`, `ArtifactStore`, `ArtifactExporter`, the getters of `PluginRuntimeManager`): a plain type id is kept for the plugins of the application. With `PluginArtifactContractTests` and `PluginArtifactRegistrationTests`.
  - Moved to the steps that need them: the editor view of a type and its selection (step 4.6, after the proof of step 0.2), and a service of artifacts for plugins on `IPluginServices` (step 5.1, when the catalog canvas needs one). No `[Experimental]` attribute: nothing here is released before 5.0, and the attribute would make every plugin and every project of the solution turn a warning off.
- [x] 1.2 Create `src/CodeAlta.Artifacts/CodeAlta.Artifacts.csproj`, add it to `src/CodeAlta.slnx`, and add layer assertions in `src/CodeAlta.Tests/ArchitectureGuardrailTests.cs` and `src/CodeAlta.Desktop.Tests/DesktopArchitectureTests.cs`.
  - The project exists and is in the solution; `ArchitectureGuardrailTests` holds what it may reference. The allowlist of `DesktopArchitectureTests` gets it when Desktop first references it (step 2.3).
  - The rule `artifacts/` of `.gitignore` ignored every folder of that name, the source folders of this plan included (`src/CodeAlta.Tests/Artifacts/`, `Desktop/Artifacts/`, `frontend/src/artifacts/`, `site/docs/artifacts/`): it is now anchored to the two output folders of the SDK.
- [x] 1.3 Implement source-generated `ArtifactManifest` (`artifact.json`, `schemaVersion: 1`, `[JsonExtensionData]` preservation), `ArtifactManifestMigrator` (step migrator pipeline, in-memory forward upgrade, read-only future-version handling), and `ArtifactReviewStore` (`review/brief.md`, `decisions.md`, `comments.json`).
  - `ArtifactManifest` and its members with the unknown ones kept, `ArtifactManifestFile` (read, write, states current / needs upgrade / newer / invalid), `ArtifactManifestMigrator` (steps one version at a time, in memory), the checks of a manifest, and `ArtifactPath` (the path rules of 2.3, the paths the core keeps), with `ArtifactManifestTests`.
  - The review record is `ArtifactReview` (the comments, their states, load and save; an agent addresses, only a person resolves), with `ArtifactReviewTests`. The brief and the decisions are plain Markdown files it names.
  - The members of these records have setters, not `init`: the JSON source generator loses the default of an init-only member that the file does not hold, and cannot bind the kept members to one.
- [ ] 1.4 Implement lossless `ArtifactArchive` (folder <-> `<slug>.alta-artifact.zip` with sorted POSIX paths, vendored library inclusion, streaming byte-count limits, path/symlink/case-collision checks, and forbidden-file/instruction denylist) plus `FolderArtifactStore` and `ZipArtifactStore`, and `PageArtifactType` in the new built-in plugin project `src/CodeAlta.Plugin.Artifacts/` (registered in step 2.3). Expose the forbidden-path policy of `AgentWriteGuard` and `ProjectManifest` as one API and use it here.
  - [x] `ArtifactArchive` (the content tree, pack, unpack through a staging folder, the limits counted on the bytes that come out, links, case collisions, the same zip for the same folder) and `ArtifactPath.ForbiddenReason`.
  - [x] `ArtifactName` gives the name of an artifact for its folder and its zip (`name.alta-artifact.zip`): lowercase letters, digits and hyphens, made from the title, never a device name.
  - [x] The engine project `src/CodeAlta.Artifacts` exists with the two stores of this computer on the store contract: `FolderArtifactStore` (the revision is a hash of the content of the folder, `ArtifactArchive.ContentHash`; a new revision replaces the folder whole, `ArtifactFolderChange.Replace`) and `ZipArtifactStore` (the revision is the SHA-256 of the file, written aside and moved over), with `ArtifactDiskStoreTests`. The writers of one process are ordered; a lock file would stay beside the user's files, so there is none.
  - [x] `PageArtifactType` is in the built-in plugin `src/CodeAlta.Plugin.Artifacts` (`builtin:artifacts`), listed in Desktop, TUI and `altacli`: it creates an HTML or a Markdown page, and has the operations `write-file`, `delete-file`, `set-entry` and `set-tweaks` (the card is changed by `alta artifact update`, not by an operation of the type). `ArtifactPath.Combine` keeps whoever writes a file of an artifact from going through a link that leaves its folder. With `PageArtifactTypeTests`.
  - [x] The copy of the vendored libraries into `vendor/` when an artifact is packed: `ArtifactService.PackAsync` and `ExportAsync` work on a copy of the artifact that carries the libraries it names and does not hold (the folder is left as it is), each file hashed against the set as it is copied; an artifact that names a library that is nowhere does not leave. With `ArtifactLibraryTests`.
  - [ ] The forbidden-path policy as one API shared with `AgentWriteGuard`, `ProjectManifest` and `BrowserFiles`: `ArtifactPath` holds a copy of the names for now.
  - [ ] The history of a folder from git (`ListRevisionsAsync` of the folder store), with `alta artifact revisions` (Phase 6).
- [ ] 1.5 Add MSTest suite in `src/CodeAlta.Tests/Artifacts/`: manifest validation, lossless folder <-> zip round-trip, v1-to-vN migration + idempotency + future-version read-only tests, and hostile zip tests (zip slip, symlinks, zip bomb, case collision, `AGENTS.md`/`.mcp.json`/`.git`/`.env`/`Directory.Build.props`/`.dll` rejection). Round-trip the fixture type of step 0.3 byte for byte with its plugin absent; interrupt a multi-file migration and find the artifact as it was.
  - [x] In `src/CodeAlta.Tests/Artifacts/`: the manifest and its checks, the upgrade steps and the newer versions, the review record, the round trip of a folder with files only its type knows, the forbidden files, hostile zips (paths, links, no manifest, case collision), the limits.
  - [x] `ArtifactFolderChange` makes a change of several files whole or not at all (`ApplyAsync`, `ReplaceAsync`: a folder beside the folder that takes its place once the change, awaited to its end, is done; a file held while a change runs, so that two processes never undo each other; a recovery of what an interrupted process left), with `ArtifactFolderChangeTests`: it is what the upgrade of a type runs in.
  - [ ] The round trip of an artifact of the fixture type with its plugin absent, once that type is a plugin compiled from source (step 0.3).

### Phase 2 — Project map, sub-project behavior, SQLite catalog, and `alta artifact`

Review of this phase (2026-11-26), on its six commits: 22 findings from `codex:gpt-6.2-astra@high` and 21 from `antigravity-acp:gemini-4-neon@high`, most of them found by both; nearly all held. Fixed in the commit "Fix what the review of Phase 2 found":

- **Who a session is.** Its project and its checkout came from the working folder of the command, which the caller chooses: a session got the rights of any project, or of the whole repository, by naming a folder. They now come from what the host knows: the project the session was started in, and the worktree its session records.
- **What crosses a trust boundary.** `keep` moved a draft whose manifest could not be read without judging its code, and `remix` took "inside the folder of the repository" for "of the repository", also through a link. Both are judged by the service, under its lock, on the files that move: only an artifact this version reads, with nothing that needs trust unless the map of the same repository declares it, and for `keep` nothing an artifact never carries.
- **What a session reaches.** The draft another session keeps apart, by its path; a folder of settings (`.alta`, `.git`); a folder inside another artifact; an operation that says it only reads, on an artifact the session may not change. All refused now.
- **A worktree.** The map of the checkout is the authority for its repository (a branch renames a key, drops an artifact); `delete` removes the entry only when it still names this artifact; a search, which reads the folders of the projects, is refused there instead of answering with other folders.
- **Files.** `delete --delete-files` no longer takes another declared artifact with it, nor goes on when the map did not change; a move reads the artifact before it moves and never leaves two copies across volumes; an undo is not canceled with its command; a staged operation, and an upgrade, refuse to replace a folder somebody edited meanwhile; an operation that writes the manifest itself is undone; a read-only operation is checked on everything the folder holds; the two locks of a copy are ordered as the locks compare paths; `Open` waits for a change under way.
- **The index.** Tables that say they are current and are not (a text index without its rows, or gone) are made again, also right after a look; the scope of a search is part of the query, with `truncated` told; the text index is reached by row id; a word of a search is a run of letters and digits; the flag "needs trust" follows from what the stamp covers; a row that could not be read is read again.
- **Smaller.** `ProjectManifestEditor.RemoveLabel` wrote the labels of an artifact in the table of projects; `show --detailed` failed on a manifest of a newer version; a comment could make the review larger than its reader accepts; a wrong card is a wrong argument; CodeAlta Node had the commands without the plugin that brings the page type; the skill told a session to write a draft with its file tools.

Not taken, each with its reason:

- A project whose own folder is a link: the user registered that folder; the guard is about a link below it.
- Undoing what a read-only operation wrote: it would run every read on a copy of the artifact. The service finds it out and says the files are as the operation left them; a type is trusted code, and a session now runs operations only on what it may change.
- A second writer between the publication of a new artifact and a map that refuses it: closing it needs the map to accept a folder that is not there yet.
- Locks across two CodeAlta processes on one artifact (the window and `altacli`): the revision check before a replacement narrows it; a lock file per artifact comes with the stores that sync (Phase 6).
- A session of a folder-scoped sub-project that declares an artifact changes the map of its repository: `alta project manifest` lets it do the same today.
- The types of a plugin assigned to some spaces are offered in every space: the service takes the scope of a project, not of a space. It comes with the type cards of the Catalog canvas (step 5.1), which are per space; until then the built-in plugin is the only one that brings a type.

- [x] 2.1 Extend `ProjectManifest.cs`, `ProjectManifestEditor.cs`, `ProjectDescriptor.cs`, and `ProjectCatalog.SubProjects.cs` with `[artifacts.<key>]` and `ProjectKind.Artifact` (map labels, user labels, optional/visibility, inherited roots, `write = "folder"` default, generated `<project>/.alta/artifacts/.gitignore`). Give a session attached to an installed artifact that folder as a root with `plugin/` and `.source.json` as protected roots (`AgentWriteGuard`, the sandbox profile), with a test that a write to each is refused.
  - Done for the map: `[artifacts.<key>]` is read by the reader of `[projects.<key>]` (`ProjectKind`, `ProjectManifestEntry.Kind`; a key and a folder belong to one entry whatever its table; `path`, `labels`, `optional` and `write`, which is `folder` unless said otherwise; the name and the description are on the card). `ProjectManifestEditor.AddArtifact` writes the table, and `SetProject` and `RemoveProject` find an entry in the table of its kind. The catalog shows an artifact as a sub-project (`ProjectDescriptor.Kind`), and `alta project list` says `kind: artifact`.
  - Moved to Phase 3 (step 3.1), with `alta artifact unpack`, the first thing that creates one: the installed artifacts under `<project>/.alta/artifacts/` as sub-projects, their generated `.gitignore`, and the roots of a session attached to one with `plugin/` and `.source.json` protected.
- [x] 2.2 Implement `ArtifactCatalogStore` on `IApplicationDatabase` (`artifact_catalog_items`, `artifact_catalog_fts`, `artifact_catalog_locations`) with stamp-based startup sync, live upserts, and full rebuild recovery; `altacli` reads the files instead of the database.
  - Done: `ArtifactCatalogStore` (`artifact_catalog_items` and the text index `artifact_catalog_fts`; older tables are dropped and made again, those of a newer build are left alone) and `ArtifactCatalogIndex` in `src/CodeAlta.Artifacts`, with `ArtifactCatalogIndexTests`. The index is brought up to date when it is asked, not at startup and not by events: a search first compares one stamp per declared artifact (the date and the size of its manifest, the date of its `plugin/` folder, the project that holds it) and reads again only the rows that changed, at most once per `MaximumAge` (2 s) unless a change was just made (`Invalidate`, which the commands call). So tables that are empty, dropped or restored from a backup fill themselves at the next search. `CodeAltaHost.ArtifactCatalog` is given to the `alta` services of Desktop and of the TUI; `alta artifact list --query` searches it, and `list` without `--query` (and `--label`) reads the files in every host.
  - Differences from 2.6, on purpose: a row has the columns something fills today. `trust_state` comes with the trust store (step 3.1), `store_ref_json`, `revision_id` and the table `artifact_catalog_locations` with the drive stores (Phase 6), the rows of the scopes `installed`, `global` and `scratch` with what creates those copies; each bumps the schema version, which makes the tables again from the files. The row says that a trust is needed (`needs_trust`), never the hash a trust is given to, which is computed when the trust is asked.
  - Left: `list --space|--store`; a sync when the window starts if the Catalog canvas needs its first answer faster (step 5.1).
- [x] 2.3 Implement `ArtifactService` (registries wired to `PluginRuntimeManager`, unified operation dispatcher, session scratch storage under `<StateRoot>/sessions/.../<id>.attachments/artifacts/<slug>/`, and `Keep` promotion) and register it in `CodeAltaHost`, `CliHost.cs`, and TUI composition.
  - Done: `ArtifactService` in `src/CodeAlta.Artifacts` (`GetTypes` by scope, a type every project uses before a type of the project; `Open`; `CreateAsync`, which leaves nothing of an artifact that was not created; `RunOperationAsync` with the revision its caller read, a read-only operation held to its word, a staged one on a copy, and the manifest a type gives back kept as the manifest of the same artifact and checked before it is written; `UpdateCardAsync`; `CheckAsync`; `UpgradeAsync` on a copy; `DescribeAsync`; `ChangeReviewAsync` under the lock of the artifact), with `ArtifactServiceTests`. A member takes the folder of an artifact: finding the folder an id stands for is the catalog's (step 2.2).
  - Done since: the service is `CodeAltaHost.Artifacts`, built with the types of the plugin runtime and the version of the application, and given to the `alta` services of Desktop, of the headless hosts (`HeadlessAltaTools`, so `altacli` and CodeAlta Node) and of the TUI. It also copies an artifact as a new one (`RemixAsync`), reads its review (`ReadReview`), reads its manifest alone for a list (`ReadManifest`) and removes its folder (`DeleteAsync`).
  - Done since: the artifacts a session keeps apart are in `<session>.attachments/artifacts/<name>/`, beside its journal (`alta artifact create --scratch`, `list --scratch`): no map declares them, the session that made them names and changes them, and the retention of sessions removes them with the session. `alta artifact keep` moves one into a project (`ArtifactService.MoveAsync`: the same artifact, with its id and its review) and declares it; when the map refuses it, it is moved back. One with code, or a trust-covered capability, is not brought into a project by a command until the trust action exists (step 3.1).
  - Moved to Phase 3, with `unpack`, which is what creates them: the installed artifacts of a project.
- [x] 2.4 Implement `BuiltInAltaCommandContributor.Artifacts.cs` (the commands whose gates exist in this phase: `types`, `list`, `show`, `create`, `keep` to a folder, `op`, `update`, `check`, `upgrade`, `vendor`, `comment`, `remix`, `delete`; the others land with their gates: `pack`, `unpack`, `export` and `analyze` in phase 3, `open` in phase 4, `stores`, `store`, `push`, `pull`, `revisions` and `link` in phase 6), reserve `"artifact"` in `PluginAltaCommandContributor.cs`, add `"artifact"` to `AltaCommandRegistryOptions.CliBuiltInRoots`, and add to `AltaSandboxGate.cs` only the paths the core implements, with the checks at dispatch of 2.9.
  - Done: `types`, `list`, `show [--detailed]`, `create`, `remix`, `op`, `update`, `check`, `upgrade [--dry-run]`, `comment list|add|reply|address` and `delete [--delete-files]`, with the root reserved for plugins and listed for `altacli`, and `AltaSpaceCommandsTests.Artifacts.cs`. A reference is the id of the manifest, the key of the map, the project id or slug, or the path of the folder. `create` and `remix` declare the artifact in the map and leave nothing when the map refuses it; `check` succeeds when it ran and says `valid` and `errors`; a conflict of revision is `artifact.conflict`.
  - Authorization at dispatch, as it stands: a caller that is a session changes only the artifacts inside the folders it writes (its project; the repository for a sub-project whose sessions write it), never through a linked folder, and reads the others; a session in a git worktree creates, lists and changes the artifacts of its checkout, with the map of that checkout; an artifact with code or a trust-covered capability is not copied into another repository. `AltaSandboxGate` lists no artifact command yet: a sandboxed session runs none, until the reads the core implements alone are told apart from the handlers of a plugin (with step 3.2).
  - Done since: `create --scratch`, `list --scratch` and `keep` (to a folder of a project; `--store` and `--location` come with the drive stores). `vendor` and `update --library` (step 4.1). Left: `--open` (step 4.x), the dry run of the secret scan in `check` (step 3.3), `list --space|--store|--label|--query` (with the catalog store of step 2.2), the model of the calling session in the provenance.
- [x] 2.5 Add built-in `artifact-page` skill (`src/CodeAlta.Catalog/BuiltinSkills/artifact-page/SKILL.md`) and ensure provider-native artifact tools stay disabled (`ClaudeCodeLauncher.cs`, `ClaudeCodePrompts.cs`, plus provider guardrail test).
  - Done: the skill says what exists today (create, write, the rules of a page, check, review); the vendored libraries, the tweaks and opening the page are added to it with Phase 4, and the user guide names it with Phase 7. The CLI of Claude Code has a tool `Artifact` that publishes a page to its provider (its tools reference, version 2.1.329): every session is started without it (`ClaudeCodeLauncher.ArtifactTools`), its prompt names `alta artifact`, and the launcher tests pin the argument. The page type declares the schema of what a new page starts from. The API adapters send only the tools of CodeAlta and enable no beta: nothing to turn off there.
- [x] 2.6 Add MSTest suites covering `.alta/projects.toml` `[artifacts.*]`, sub-project inheritance and session attachment, SQLite catalog sync and corruption rebuild, `alta artifact` CLI and Code Mode `exec` end-to-end lifecycle, `AltaSandboxGate` refusals, and TUI/`altacli` headless smoke tests.
  - Done: the map and the catalog (`ProjectManifestTests`, `ProjectManifestEditorTests`, `SubProjectCatalogTests`), the service (`ArtifactServiceTests`), the index with its rebuild and the tables of a newer build (`ArtifactCatalogIndexTests`), the commands with the session rules, the worktree and the scratch folder (`AltaSpaceCommandsTests.Artifacts.cs`), a Code Mode script that authors an artifact (`AltaScriptBindingTests`), and a headless host whose built-in plugin brings the page type to its service and whose index finds the artifact (`CodeAltaHostTests`). The sandbox gate is pinned to list no artifact command.
  - With the phases that bring them: the attachment of a session to an artifact (the installed artifacts of step 3.1), and a smoke test of `altacli` and of the TUI serving a page (step 4.8).

### Phase 3 — Trust model, artifact C# plugin host, secret scanner, and safety analysis

Review of this phase (2026-11-26): 7 findings from `codex:gpt-6.2-astra@high`, whose review was cut short, on the commits up to the host of the code; then 18 from `antigravity-acp:gemini-4-neon@high` on the whole phase, with the fixes of the first. Nearly all held. Fixed in the commits "Fix what a review found in the trust and the code of an artifact" and "Fix what the second review of Phase 3 found":

- **What is built is what was judged.** The copy that is built is compared with the judged files at every load, not only when it is made; two CodeAlta of one user take turns at it under a lock file; the folder of the code is named `plugin` exactly, and its source is a C# source; a manifest that is not valid is no ground to run code on, even in a project; files beside the code without its source build nothing; code that asks for a newer plugin API is not built; a failed build is tried again after a while, and one that was canceled is not kept as a failure.
- **What is the project's.** A folder is judged under the names its folders have (a short name of Windows names `.alta` too); in a worktree, the links are those of the checkout that is read; `remix` asks the same question as everything else, so a map that declares an artifact under a folder of settings does not make its code the project's.
- **A trust.** It is for the folder as the disk spells it; a record that is damaged is kept beside the new one.
- **What leaves.** An export is scanned whatever it is (a text that starts as a zip does, a zip, a file of any size), an exporter is given nothing when a secret was found and nobody can answer, and the file that is put in its place is hashed again after the answer.
- **What arrives.** A zip is unpacked, checked and given its note beside its place, and put there last; an installation that is refused leaves no folder. A session that writes in its sub-project only installs nothing for the repository, and none installs through a link.
- **The analysis.** The names of the files it does not read are data; the line a secret is on is the line left out, however the file ends its lines, and a file that could not be scanned whole is not sent; its answer is read as it is or is none. Every project the artifact is in, the repository of a worktree included, decides whether its files may be sent as they are.
- **Running an operation.** A call that was not checked as one that may start a program builds no code, whatever the artifact became since; code that did not build says why where its operation is asked for; a build no longer holds what unloads another artifact.

Not taken: the shared dictionary of the loaded code stays insensitive to case (the same hash is the same code, and whether it runs is decided before the host is asked).

- [x] 3.1 Implement `ArtifactTrustStore` (`~/.alta/artifacts/trust.json`, versioned, `LockFile` + `StagedFileReplacement` of `CodeAlta.Core`) computing `trustHash` as 2.8 defines it, distinguishing implicit project-folder trust from explicit external-artifact trust.
  - Brought here from step 2.1, with `alta artifact unpack`, the first thing that creates one: the installed artifacts of a project and of the user, done below. What is left of that item went on to step 4.5: an installed artifact as a sub-project of its project, with a session attached to it.
  - Done ahead of the phase, since it needs nothing else: `ArtifactTrust.Describe` computes what a trust covers and its hash (every file under `plugin/`, the plugin member of the manifest, the network origins, the saving of files, the sessions), and refuses a source that builds more than its folder (`#:include` outside `plugin/`, `#:package` or `#:sdk` without an exact version, `#:project`), with `ArtifactTrustTests`.
  - Done since: `ArtifactTrustStore` records a trust in `artifacts/trust.json` under the folder of the user, for one copy (its folder) and one hash, replaced whole under a lock file; a file that cannot be read, or that a newer CodeAlta wrote, trusts nothing and is not written over. `ArtifactService.GetTrust` says how far a copy is trusted (`notNeeded`, `project`, `trusted`, `untrusted`, `refused`), and `alta artifact show` and `check` report it. A copy is "of the project" when a map declares it or a project of the catalog holds it, never what a session keeps apart, and never a folder under `.alta` or another folder of settings, whatever a map says. No command records a trust: the window does, after the confirmation of step 0.2 (step 4.6).
  - Done since: `alta artifact unpack` installs the zip of an artifact under `<project>/.alta/artifacts/<name>/` (with the generated `.gitignore`) or, for the user alone, under `artifacts/` of the folder of the user (`--global`), with the note of where it came from (`.source.json`, no file of the artifact). What a zip holds is checked as it is unpacked, and one that is no artifact leaves nothing. An installed copy is listed with the artifacts of its project (`scope: installed` or `global`), named by the name it was installed under, indexed for a search, and `untrusted` when it carries code. A session installs in the project it works in, changes nothing of an installed copy, and copies one into its project as a page (`remix`, which carries no code that needs trust).
- [ ] 3.2 Extend `CodeAlta.Plugins` (`PluginRuntimeManager`) to stage, build (`PluginRootBuildFileGenerator` + `PluginBuildService` in `~/.alta/cache/artifact-plugins/<id>/<hash>/`), and load artifact `plugin/plugin.cs` only after trust; unload immediately on `trustHash` change; respect `CODEALTA_DISABLE_PLUGINS=1` and project-plugin service restrictions; honor only the artifact-scoped contributions of 2.4; declare the build as a command that starts programs. Build from the staged copy of the hashed bytes, and refuse an include that leaves `plugin/` or a package without an exact version. Give an artifact its sessions (`capabilities.sessions`) only when trusted, under the policy of its project.
  - [x] What the code of an artifact brings, as a contract: `PluginBase.GetArtifactOperations` (operations of this artifact, beside those of its type) and `GetArtifactPageHandlers` (what its page can ask), read for the plugin an artifact carries only.
  - [x] When that code runs, decided in one place: `ArtifactService` hands it to the host that builds it (`IArtifactCodeHost`) only for a folder of a project or a copy a person trusted, with the subject it judged under the lock of the artifact; for any other artifact nothing is built, and code that ran is stopped (also when one byte of it changes, or the artifact is removed). `alta artifact op` runs an operation the code adds, refuses one of an untrusted copy (`artifact.untrusted`) and a caller that may not start a program (`artifact.buildRefused`); `show` says `hasCode` and builds nothing. With `ArtifactCodeTests`.
  - [x] The host itself: `ArtifactPluginHost` (in `CodeAlta.Orchestration`, on `PluginRuntimeManager.LoadDetachedAsync` of `CodeAlta.Plugins`, which builds and loads one source plugin apart from those of the application and registers nothing of it) copies exactly the files the trust covers to `cache/artifact-plugins/<artifact id>/<hash>/` under the folder of the user, checks that the copy has the hash that was judged, builds it with the build settings of the plugins, loads it in a context that unloads, and keeps its operations and the handlers of its page, each checked; what else it declares is named in a diagnostic and left. The folder of the artifact gets no file of a build. The code gets no service of the application. It builds nothing when plugins are turned off (`CODEALTA_DISABLE_PLUGINS=1`, `--no-plugins`), keeps the same code loaded for the same hash, and stops code whose hash changed, whose artifact is gone, or when the host stops. With `ArtifactPluginHostTests`, one of which builds a source for real.
  - Moved to step 4.5: the sessions of a trusted artifact (`capabilities.sessions`), under the policy of its project. What starts one is the bridge of the page (`artifact/session.start`, step 4.4) and what holds one in the folder of its artifact is the session attached to an artifact (step 4.5): before them there is nothing to call it and nothing to confine it, and until then no artifact starts a session at all.
- [ ] 3.3 Implement `ArtifactSecretScanner` combining `AgentSecretMasker` values, structured credential/key/JWT/URL patterns, and `BrowserFiles.IsSecret`, and enforce the blocking scan gate across `pack`, `export`, `keep` to a drive and `push`, on the staged bytes that then leave, with the confirmation only a person gives (step 0.2). Build the vendored set once into a content folder that Desktop, TUI and `altacli` ship, with its SHA-256 manifest, so that `pack` carries the same bytes in every frontend.
  - [x] `ArtifactSecretScanner.Scan` finds, in one text file, the secrets of this computer its caller gives it (as they are, as JSON holds them, as a URL holds them) and what has the shape of a key or of a token, with a preview that never shows the secret; `ScanArchive` scans the zip that is about to leave, so that the bytes scanned are the bytes that go. With `ArtifactSecretScannerTests`.
  - [x] `ArtifactService.PackAsync` writes the zip beside its place, scans those bytes with the secrets of the computer the host gives it (`LocalSecretStore.GetSecretValues`) and puts the zip in its place only when nothing was found, or when the consent it is given says yes for these bytes (their SHA-256) and this place. `alta artifact pack` gives no consent: a finding ends it with exit code 4 (`artifact.secretsDetected`) and the list of where each is (`alta.artifact.secrets`), never the secret.
  - [x] The same gate on `alta artifact export`: `ArtifactService.ExportAsync` gives the exporter a copy of the artifact that holds what the export may hold (its review only when it travels), scans that copy and the file the exporter wrote, and puts the file in its place only when nothing was found or the consent says yes. The formats are those the plugins bring (`GetArtifactExporters`); `alta artifact types` lists them per type, and the built-in plugin brings `zip`. The other formats of a page (single-file HTML, PDF, PNG, DOCX) come with step 6.1.
  - [ ] The same gate on `keep` to a drive and on `push` (with the drive stores, Phase 6).
  - [ ] The consent a person gives in the window, bound to the bytes and to their destination (step 4.6).
  - [ ] The vendored set, built once and shipped by every frontend (step 4.1).
- [x] 3.4 Implement `alta artifact analyze <ref>`: a session without any tool and without the project around it, whose only input is the bounded, scanned text of the artifact inside random-nonce delimiters, started after the user saw which provider receives it. It returns `{ confidence, riskLevel, summary, findings[] }`, kept beside the trust record with the digest of what was read and void when that digest changes, and it never grants trust.
  - [x] What the analysis is given, and how its answer is read (`ArtifactAnalysis`): the text of the files, the code first, bounded per file and as a whole, without the lines in which a secret is found, between two marks that hold a number drawn for the prompt, after everything that looks like a mark was taken apart; the answer is one JSON object read strictly (a confidence, a level, a summary, findings), tied to the hash of the content that was read, and anything else is no analysis. With `ArtifactAnalysisTests`.
  - [x] `alta artifact analyze <ref> --model <provider>:<model>[@<reasoning>]`, for the user alone (a session gets `artifact.userOnly`): the user names the model, and so sees which provider receives the files; without `--model` nothing is sent. Instead of a session with every tool turned off, which would still get the base prompt and the instruction files, it is one request that belongs to no session (`SessionRuntimeService.AskWithoutSessionAsync`, the path of a side question made general): no tool, a system message of its own, the prompt of `ArtifactAnalysis`, and an empty folder for a provider that needs one. A provider that runs an agent of its own answers only when it has a turn it does not keep; a pseudonymized project gets no analysis (it would send its files as they are). What the model said is kept in `artifacts/trust.json` beside the trusts (`ArtifactTrustStore.RecordAnalysisAsync`), with the provider, the model and the hash of the content that was read; `alta artifact show` gives it (`analysis`) as long as the content has that hash; no state of trust is ever read from it, and an answer that is not an analysis keeps nothing. With `ArtifactAnalystTests` (the service, and the request of a real host) and `AltaSpaceCommandsTests.Artifacts.cs`.
- [ ] 3.5 Add MSTest suites verifying: untrusted artifact `plugin.cs` never invokes `dotnet build`; changing HTML keeps trust while changing `plugin/` or adding a CDN revokes trust; secret scanner catches machine secrets, PEM keys, tokens, and hidden HTML comment secrets and blocks export/push; the analysis session has no tool at all, sees nothing of the project, and cannot grant trust; a session with the UI tools turned on cannot give the trust or lift a secret block; an include outside `plugin/` is refused; a change of the bytes after the scan asks again; a headless run is refused; an artifact without the trusted `sessions` capability starts no session.
  - [x] A change of the page keeps a trust, a change of one byte of `plugin/` or of what the artifact asks for loses it, and the same code in another folder is not trusted (`ArtifactTrustStoreTests`).
  - [x] A source that includes a file outside `plugin/` is refused, wherever the artifact is (`ArtifactTrustTests`, `ArtifactTrustStoreTests`).
  - [x] The scanner finds a secret of the computer, a key and a token, and keeps a zip from being written; a command, which no person answers, is refused (`ArtifactSecretScannerTests`, `AltaSpaceCommandsTests.Artifacts.cs`).
  - [x] The code of an untrusted artifact is never built: nothing is even copied for it (`ArtifactCodeTests`, `ArtifactPluginHostTests`, `AltaSpaceCommandsTests.Artifacts.cs`).
  - Moved to step 4.5 with the sessions of an artifact: an artifact without the trusted `sessions` capability starts no session.
  - [x] The analysis has no tool, sees nothing of the project (no instruction file, no file beside the artifact, no folder of the project), and grants no trust whatever the model answers (`ArtifactAnalystTests` of `CodeAlta.Tests` and of `CodeAlta.Orchestration.Tests`).
  - [ ] A session with the UI tools turned on gives no trust and lifts no secret block, and a change of the bytes after the scan asks again (with the consent of step 4.6).

### Phase 4 — Desktop sandboxed viewer, vendored libraries, versioned bridge, and Comment/Tweaks

Review of the first part of this phase (2026-11-27), the boundary of the viewer (the views of the window, the tab, the bridge 1.0, the trust banner and the server of "Open in browser"): 14 findings from `codex:gpt-6.2-astra@high` and 12 from `antigravity-acp:gemini-4-neon@high`, half of which were the same. All held. Fixed in the commits "Fix what the first review of the artifact viewer found" and "Fix what the second review of the artifact viewer found":

- **What a page loads.** A link is refused whole, inside the artifact too, and a file is looked at again once it is open; a short name of Windows is judged on the name the file has; an artifact whose manifest does not read serves nothing; the stamp of a view follows no link and reads a bounded number of entries.
- **What is the project's.** Two folders that a volume keeps apart by the case of a letter are never one; a worktree of the repository of a project holds the folders of that project, when the repository names it back; a folder a system marks for another reason than a link (a placeholder of a cloud drive) is a folder.
- **A trust.** It is given for the hash the view showed, kept by the host; taking it back closes every view of the folder, and the stamp of a view changes with its trust; everything a trust covers can be read before it is given; its record is for the folder its links lead to, as the origin of the page is.
- **The window.** It goes to the application only, and a frame to an open view only, under one check with the serving; a link a page proposes is shown to the user, who opens it or not, and must be one a message could carry; the helper of the host is placed by reading the start of the document as a browser does (comments, a script before the head, a `>` in a value, the mark of UTF-8); a view that fails to open or to reload is opened again from its folder.
- **The browser.** Each document is sandboxed by its own headers; the files are read by a page without an origin only, and a request that names another origin is refused; the page around the frame shows the documents of its artifact only, and none for an artifact whose manifest or first document is refused.

Not taken, and why: a file is not opened relative to a pinned folder, which .NET has no way to do, so who writes in the folder of an artifact can still swap a file between the two looks; a sandboxed frame on any site that was given the address of a view of the browser reads its files, the token of 128 bits being what prevents it; a navigation is not bound to the frame that asks, which the engines do not tell. To check in step 4.8: the short names on Windows, and `frame-src` with an address in Safari and Firefox for a page without an origin.

Review of the second part of this phase (2026-11-27), on the six commits that follow (the set of libraries and the page of a Markdown file, the lock and the copy of libraries, the server in the TUI and `altacli`, the size and zoom of the tab, Comment mode): 16 findings from `codex:gpt-6.2-astra@high` and 9 from `antigravity-acp:gemini-4-neon@high`, most of them the same. Fixed in the commit "Fix what the review of the libraries and of Comment mode found":

- **A review is a file of the artifact, which somebody else may have written.** What is sent to a session is what the person was shown, thread by thread, and nothing that changed since; no comment is said to be the person's own: each is quoted, line by line, with the author the file names; the prompt, whoever wrote what it holds, is scanned for secrets before it leaves; a review that does not read shows nothing; the review of a copy that came from outside is read and not sent; its file is never a link.
- **What a page says of an element.** A selector is kept only when it is one the helper of the host writes, and is shown to the person with the text; neither is kept when it looks like a secret; the page of a comment is a document the view serves; a document that follows another one in the frame ends the pointing.
- **A library.** The pages of the host itself (a Markdown file) load what renders and sanitizes their text from the host only (`_codealta/host/`), never from the `vendor/` of the artifact; a library the artifact carries is served from the artifact alone, so that what shows here is what shows once packed; `vendor` is never followed through a link, and what a system leaves in a folder is no file of a library; the manifest that leaves is locked to the bytes that leave with it; the charts of Vega are run by its interpreter, which the policy of a page allows.
- **A copy from outside and a web browser.** `alta artifact open` in the browser, the button of the tab, the TUI and `altacli` give a browser only a folder of a project or what a session keeps apart: until step 4.8 shows which browsers hold the rules, a copy from outside stays in the window.
- **Limits.** A Markdown file is shown as a page up to 4 MiB, and given as text beyond; a question about a file (`HEAD`) reads none of it; an artifact is measured before it is copied to be packed; the copy is removed whatever its files say, and its removal never changes what became of the pack.

Seen in the developer instance on macOS after the fixes: a Vega-Lite chart with a condition on its data drawn under the policy of a page, by the interpreter, with no refusal of the policy; a Markdown file rendered by the libraries of the host while its artifact carried a `vendor/dompurify@3` of its own, and with a `<style>` of the text left out.

Not taken, and why: the file that is published is hashed through its open handle and then moved by its path, which a process with the rights of the user could swap in between (the same limit as the pinned folder of the first part); the session a review is sent to is checked by the window, as for the reviews of changes, and not again by the host; the rules of `AnnotationRedaction` belong to the browser plugin, which Desktop does not reference: the secret scan of artifacts is applied instead; the sessions offered for a review are those of the folder of the project, not yet those of the worktree an artifact is in. A zip of a Markdown page does not carry the renderer: on a host without the set the text shows as it is written, until every frontend ships the set (see "What is still open").

Review of the third part of this phase (2026-11-27), on the three commits that follow (the note of a session, the export from the tab, the tweaks): 16 findings from `codex:gpt-6.2-astra@high` and 10 from `antigravity-acp:gemini-4-neon@high`, nearly all the same. All held. Fixed in the commit "Fix what the review of the export, the tweaks and the note of a session found":

- **What leaves.** A pack and an export are prepared and scanned in a folder of this computer that is the user's alone, and nothing is written where the file goes before it may go there; a file the person chose over another stays until the new one replaces it, and stays when nothing leaves. An export in which secrets were found waits, with the bytes that were scanned: the person answers that very export (`artifacts.exportDecide`), once, and the system asks them for those bytes and for the file by its full path; it ends with its view, with another export of that view, or after three minutes. Everything that was found is shown, each secret once; more than a person reads (500) is never let leave.
- **The note of a session.** Nothing a page says is told of a copy that came from outside, not even the name of its document; for the others, the document is one the view serves, and the note is scanned whole: one that holds a secret says only what the host knows. A view knows where its copy came from when it opens, so the session a tab shows beside is recorded at once, per view: with two tabs beside one session, the one that was told last is described, and the other one when it closes. The note says the revision the tab opened with, and that the person tries tweaks that are not saved; a selection made in one document is not told as the selection of the next.
- **Tweaks.** A save is for the revision that was read, and is refused when the artifact changed meanwhile; `set-tweaks` keeps what it does not know of a control; an option keeps the kind the manifest gives it, a number is one its control steps on, and a tweak is given one value. In the window, an id such as `constructor` is an id like any other, a range the slider cannot draw is a field, and Reset takes back what was set.

- [x] 4.1 Serve the vendored set to the frame (`/_codealta/lib/<name>@<major>/`, the artifact's `vendor/` first) and verify `ImportMapPolicyTests` stays green.
  - [x] The first set, from the packages the frontend already has, at the versions its lock file pins: `markdown-it@15`, `dompurify@3`, `katex@0` (with its `woff2` fonts, `auto-render` and `mhchem`), `highlight.js@11` (the common languages, built into one script that sets `hljs`, with the two GitHub styles), `echarts@6`, `vega@6` and `vega-lite@6`, each with its license: 3.8 MB. Since the review of this part: `vega-interpreter@2` too, built into one script that sets `vegaInterpreter`, without which Vega runs its expressions as code, which the policy of a page refuses. No diagram renderer and no icon set: neither is a package the frontend has.
  - [x] Built by the build of the page (`frontend/scripts/build-artifact-vendor.mjs`, the last step of `npm run build`) into `frontend/artifact-vendor/`, which git ignores, with a `manifest.json` that names each file and its SHA-256. `frontend/artifact-vendor.lock.json` pins that manifest: a set that differs stops the build, and `npm run artifact-vendor -- --update` writes the pin after a change of a package was looked at. The set is not in the repository: it is the bytes of pinned packages, and the pin says which.
  - [x] Shipped beside Desktop as `content/artifact-vendor/` (targets of `CodeAlta.csproj`, for a build and for a publish), found by `ArtifactLibraries.ShippedFolder()` and given to the views of the window and to the server of "Open in browser". With `ArtifactVendorSetTests`: the set is the pinned one file for file, and holds what the page of a Markdown file names.
  - [x] What uses the set in an artifact (`ArtifactLibrarySet`, read from the manifest of the set, given to `ArtifactService`): a page names its libraries with `alta artifact update <ref> --library <name>@<major>`, among those the host has or the artifact carries; the host writes `capabilities.libraryLock` with the manifest (the copy the artifact carries, else what was locked before, else the version of the host: a later CodeAlta does not rewrite it); `alta artifact vendor <ref>` copies them into `vendor/` and says what was copied, carried or missing; `alta artifact check` names a library that is nowhere (`library.missing`); a pack and an export carry them (step 1.4). The skill `artifact-page` says which libraries there are and how a page loads one. With `ArtifactLibraryTests`, and a test that no file of the real set looks like a secret to the scan of what leaves.
  - [ ] The set in the TUI and in `altacli`, which waits for a decision of the owner (see "What is still open"), and the notice of the tab for a library that is nowhere (with the toolbar, step 4.5).
- [ ] 4.2 Implement `DesktopArtifactViews` (`artifact://` `INeoResourceProvider`), `DesktopArtifactPolicy` (CSP, `Permissions-Policy`, `webrtc 'block'`, `frame-ancestors`), `DesktopArtifactFileWatcher`, serve-time `/_codealta/helper.js` injection, Markdown wrapper rendering, and register the scheme in `DesktopApplication.cs` + `frame-src mcpapp: artifact:;` in `src/CodeAlta/neoastra.json`. Extend `DesktopApplication.DecideNavigation`, with its tests in `DesktopStartupTests`, for a navigation inside an artifact's own prefix.
  - [x] `ArtifactOrigin.Compute`, the origin of a copy from the secret of the profile and its physical folder (`ArtifactOriginTests`), and that secret: `artifacts/origin.key` under the folder of the user, made the first time a view opens (`ArtifactOriginSecret`, `ArtifactOriginSecretTests`).
  - [x] `ArtifactResponsePolicy`, the response headers of the files of an artifact, in the headless project and not in Desktop as this step says, since the local server of "Open in browser" sends the same ones (`ArtifactResponsePolicyTests`). For the same reason, what a page may load of its folder is decided in one place of that project, `ArtifactContent.Resolve` (`ArtifactContentTests`): never the code, the review, the note of where a copy came from, what an artifact may not carry, or what a link reaches outside.
  - [x] `DesktopArtifactViews` (`src/CodeAlta/Desktop/Artifacts/`): `artifact://<origin>/v/<token>/<path>` for an open view, `GET` and `HEAD` only, the helper of the host added to a document as it is served, `/_codealta/lib/<name>@<major>/` from the `vendor/` of the artifact first and from the set of the host else, a new token on reload, nothing after a close (`DesktopArtifactViewsTests`).
  - [x] The scheme registered in `DesktopApplication.cs`, `frame-src mcpapp: artifact:` in `neoastra.json`, and `DecideNavigation`: a frame goes to a document under the token of an open view and nowhere else, and the window itself never does. What is known of the engines: WKWebView and WebKitGTK ask about the navigations of a frame, WebView2 does not, where the `frame-src` of the application and the tokens hold the same line. To check in the developer instance: whether the `mcpapp:` frame of an MCP App view, which this rule cancelled before as it cancels now, shows on macOS.
  - [x] Live reload, without a watcher of files: the tab that shows asks the host for the stamp of the files of its view (`artifacts.stamp`: names, sizes and dates, without the review) and opens the view again when it changed. A watcher would have to follow a folder that an operation replaces whole, and every folder under a project on Linux; a question every second and a half by the one tab that shows costs less and misses nothing. `DesktopArtifactFileWatcher` is not written.
  - [x] The helper script (`artifactHelper.js`, a resource of the application, served at `/_codealta/helper.js` of each view and named in a document before every script of the page, after its doctype): see step 4.4.
  - [x] The Markdown wrapper: `ArtifactMarkdownPage`, in the headless project, since the window and the server of "Open in browser" show the same page. A frame or a browser that goes to a `.md` file (a request for a document, or one that takes `text/html`) gets a page of the host that carries the text as text and renders it with the libraries of the set: Markdown, with what it holds of HTML sanitized, code colors, and formulas (`$…$`, `$$…$$`) kept from the rules of the text; a script that reads the file gets its text; without the libraries, the text shows as it is written. With `ArtifactMarkdownPageTests`, and seen in the developer instance on macOS on 2026-11-27: the page renders in the theme of the window, a script of the artifact reads the raw text, and a navigation of a page to a `.md` file shows it rendered.
- [ ] 4.3 Add `src/CodeAlta/Desktop/Rpc/ArtifactsRpc.cs` (`[NeoRpcService("artifacts", Version = 1)]`, `BootRpc.cs` JSON types; its pushes on a channel that exists if they fit, else one `artifacts.watch` channel with `RpcChannelBudgetTests.cs` raised from 40 to 41 and the reason written there), `view: "artifact"` in `fileTabs.ts` and `windows/tabRefs.ts`, and `<artifact-view-context>` `HostContext` injection in `SessionRuntimeService`.
  - [x] `ArtifactsRpc.cs`, the service `artifacts` v1: `open` (a view of the folder of an artifact, with the network of its manifest only when what it asks for is trusted), `reload` (the artifact is read and judged again, under a new token), `close`, `stamp` (what the files of a view are now, without the review: a page is shown again when it changes) and `watch` (the artifacts a command asks to show). Whether a copy is a folder of a project is decided by `ArtifactPlaces`, in the engine, as for the commands. With `ArtifactsRpcTests` and `ArtifactPlacesTests`.
  - [x] The carrier of the pushes: one `artifacts.watch` channel routed per window, the fallback of step 0.2, taken without trying the canvas carrier first: a tab of an artifact is no canvas of a plugin, and its only push is "show this artifact". `RpcChannelBudgetTests` goes to 41 offered and a budget of 48, with the reason written there. Live reload needs no push: the tab that shows asks for the stamp.
  - [x] `alta artifact open <ref>`, which exists where a window is: the tab opens in the window of the session that asks.
  - [x] `view: "artifact"` in `fileTabs.ts` and `windows/tabRefs.ts` (the tab is the folder of the artifact, kept for the next start), its icon and label, and `ArtifactTab.tsx`: the page in a frame of its own under a bar with its title, its trust and a reload, following the files while it shows. With `artifactTab.test.ts` and `artifactHost.test.ts`.
  - [x] `<artifact-view-context>` in the context of the session beside the tab. The tab tells the host what it shows while it shows, beside the session the user is in (`artifacts.context`: the document, whether the person comments, the element they point at, the problems the page reported), and `DesktopArtifactContexts` writes the note a run of that session carries: a `HostContext("artifact", …)` item of the prompt (`SessionRuntimeService.ArtifactView.cs`), told once, again when it changes, and once more when the tab is gone; the instructions stay as they are. What an artifact says of itself is quoted on one line each and said to be data; of a copy that came from outside, the note names the artifact and nothing its content says. Not in the note: the revision, which costs a read of every file at each prompt and which `alta artifact show` gives. With `SessionWorkFolderTests` (the note of a run) and `ArtifactsRpcTests`.
  - [x] Seen in the developer instance on macOS (WKWebView), on 2026-11-27, with a test copy outside any project: `alta artifact open` opens the tab in the window; the copy, which carries code, shows "Not trusted"; the page runs on its own `artifact://` origin, cannot read the window (`SecurityError`), cannot fetch from the web, reads its own files, gets a 404 for `plugin/plugin.cs`, and keeps its storage from one reload to the next; an edit of its files shows within two seconds, under a new token; a link to another document of the artifact loads, and a navigation to a view that is not open, or to the web, is cancelled with the page left where it was (WKWebView does ask about the navigations of a frame).
  - [ ] The same on Windows (WebView2) and Linux (WebKitGTK), and whether the `mcpapp:` frame of an MCP App view loads on macOS (step 4.8).
- [ ] 4.4 Build the frame and its bridge in `src/CodeAlta/frontend/src/artifacts/`: `ArtifactFrame.tsx`, `artifactBridge.ts` + `bridgeVersions.ts` (v1.0 handshake, adapters, 3-tier gates, in-artifact navigation re-handshake), with `artifactBridge.test.ts`.
  - [x] Bridge 1.0, the first tier: the helper hands the window a message port with `artifact/initialize` (checked by the tab to come from its frame and from the origin of its view), then `artifact/ready`, `artifact/error` (an uncaught error, a rejected promise, what the policy refused, `console.error`: shown in the bar of the tab), `artifact/focus`, `artifact/scroll` (given back to the document after a reload), `artifact/open-link` (an address of the web the user clicked, one a second at most) and `host/context-changed` (the theme). A document that follows another in the frame starts again on a new port. The frame and the bridge are in `ArtifactTab.tsx` and `artifactBridge.ts` (no separate `ArtifactFrame.tsx` or `bridgeVersions.ts`: there is one version). With `artifactBridge.test.ts`, and seen in the developer instance on macOS: the problems of a page that fails as it starts, the theme, the scroll kept across an edit.
  - [x] The pick mode of Comment mode (`host/pick-mode`, `artifact/pick.selected`, `artifact/pick.cancelled`): see step 4.5.
  - [x] The tweaks the window gives a page (`host/tweaks-apply`, and with the handshake): see step 4.5.
  - [ ] `artifact/size`, the tweaks a page registers itself, and the selection (with the editor, steps 4.5 and 4.6); `artifact/send-message` (a draft in the composer of the session beside); the trusted tier (`artifact/download`, `artifact/session.*`, `artifact/plugin.invoke`).
- [ ] 4.5 Build the tab around it: `ArtifactTab.tsx`, `ArtifactToolbar.tsx` (reload, viewport/zoom, Comment mode, Tweaks panel, versions, Open in browser, Export/Push, broken-edit recovery), and loose project `.html` preview.
  - [x] The size of the page, in the bar of the tab (`artifactViewport.ts`, `artifactViewport.test.ts`): the width of the tab, or the one of a desktop (1280), a tablet (768) or a phone (390), and a zoom from 50 % to 200 %. The page is laid out at its width and drawn at its zoom; a page wider than the tab is scrolled. The frame is drawn on the canvas of the scheme of the system, so that a page that follows that scheme (`color-scheme: light dark`) and sets no background is read in the dark one too. Seen in the developer instance on macOS on 2026-11-27.
  - [x] Comment mode. The bar of the tab opens the comments of the review beside the page (`ArtifactComments.tsx`), with the count of the open threads. The person points at an element of the page (`host/pick-mode`: the helper shows the element under the pointer, a click of the person chooses it, Escape leaves, and the page gets none of this; a click the page makes up chooses nothing) or comments the artifact as a whole, answers a thread, and resolves it. The comments are threads of the review record (`review/comments.json`), the ones `alta artifact comment` reads: `artifacts.comments|comment|reply|resolve` (`ArtifactsRpc.Comments.cs`). What the page says of an element (a selector, one line of its text, its rectangle) is data of the page, bounded on both sides, and a text that the secret scan of an artifact recognizes is not kept. `artifacts.sendReview` sends the open threads to a session the person chooses among those of the project, as a prompt of theirs ("# Comments on the artifact …", queued when the session is busy), which says how to answer and that what a thread quotes is data. With `ArtifactsRpcTests`, `artifactComments.test.ts`, and tests of the bridge and of the host object. Seen on 2026-11-27: the picking with real clicks in a Chromium browser (a button, a table cell, a word; the button of the page did not fire), and the panel in the developer instance on macOS (a comment on the whole artifact, the count, pointing started and ended by Escape). Not seen: a pick inside the window of the developer instance, whose frame the tools do not click in, and a send to a session.
  - [ ] An area of the page as the anchor of a comment, a picture of what is commented, and the open threads marked on the page.
  - [x] Export, from the bar of the tab (`ArtifactExport.tsx`, `artifacts.formats` and `artifacts.export` in `ArtifactsRpc.Export.cs`): the formats the running plugins bring for the artifact (the pack of the artifact as it is when none of them is it), whether its comments leave with it, and a file the person chooses in the dialog of the system. With `ArtifactsRpcTests`, `artifactExport.test.ts`; the strip seen in the developer instance on macOS on 2026-11-27, without the dialog of the system, which is the person's.
  - [x] The Tweaks panel (`ArtifactTweaks.tsx`, `ArtifactsRpc.Tweaks.cs`): the controls the manifest declares (`number`, `boolean`, `select`, `color`, `text`; a kind the window does not know is a text), beside the page. A value the person changes is given to the page at once (`host/tweaks-apply`, and with the handshake for a document that starts): the helper sets it as a custom property `--tweak-<id>` and tells the page (`codealta:tweaks`). It stays in the tab, also when the view is opened again because its files changed, and is written into the artifact when the person saves (`artifacts.saveTweaks`), by the operation `set-tweaks` of the type that an agent runs too; a value its control does not allow is refused on both sides, and a copy that came from outside is tried and not saved. The skill `artifact-page` says how a page declares and reads its tweaks. With `ArtifactsRpcTests`, `artifactTweaks.test.ts` and the bridge tests; seen in the developer instance on macOS on 2026-11-27 (a color, a text and a switch changed in the panel and shown by the page; a save refused for a copy outside the projects).
  - [ ] The controls a page declares while it runs (`artifact/tweaks.register`, `artifact/tweaks.changed`), the versions, Push (with the stores of Phase 6), the recovery of a broken edit, and the preview of a loose `.html` file of a project.
  - From step 3.1: an installed artifact (`<project>/.alta/artifacts/<name>/`) becomes a sub-project of its project (`ProjectKind.Artifact`), so that a session is attached to it, with `plugin/` and `.source.json` as protected roots of its guard and of its sandbox profile, and a test that a write to each is refused.
- [ ] 4.6 Add `ArtifactTrustBanner.tsx`, `ArtifactSecretScanDialog.tsx`, and type editor chrome mounting via `pluginScript/`. The banner and the dialog only start the confirmation of step 0.2. Prove the editor endpoints with the fixture type: a selection in the page reaches its panel, and a property changed there goes through the same operation as `alta artifact op`.
  - [x] The confirmation only a person gives, for a trust: a port of the engine (`IArtifactConfirmer`), implemented in `CodeAlta.Orchestration` by the verification of the user of the system (`ArtifactPresenceConfirmer` on `IUserPresenceVerifier`: Windows Hello, Touch ID or the password of the account), which the tools that drive the window neither see nor answer. `ArtifactService.TrustAsync` records a trust only for the hash the person was shown, after their confirmation, with the files hashed again after the answer; `RevokeTrustAsync` takes it back. With `ArtifactTrustConfirmationTests` and `ArtifactPresenceConfirmerTests`.
  - [x] The banner, in `ArtifactTab.tsx` (no separate `ArtifactTrustBanner.tsx`): for a copy that came from outside, what a trust covers (`artifacts.open` gives it: the files of its code, the packages they bring in, the network, saving files, sessions) and "Trust this artifact…" (`artifacts.trust`); for code that cannot be trusted, why; for a trusted copy, "Stop trusting" (`artifacts.revoke`). Seen in the developer instance on macOS, without pressing the button: the prompt of the system is for the person.
  - [ ] The presence check seen by a person on Windows and macOS, and the dialog of the system where there is none (Linux, Windows 10): until it is written, a copy cannot be trusted there, and the banner says so.
  - [x] The same confirmation for a secret that leaves, from the window (in `ArtifactExport.tsx`, no separate `ArtifactSecretScanDialog.tsx`): an export in which secrets are found writes nothing and says where they are, never what they are; the person who read that list asks again with it, for the same file, and `ArtifactService.ConsentOfThePerson` lets it leave only for the findings they were shown and after the system asked them to confirm. A secret that appeared since is shown first, whatever they would answer.
  - [ ] The editor chrome of a type.
- [ ] 4.7 Implement the loopback server of "Open in browser" with its sandboxed wrapper document and the artifact's own resolver (no exception in `BrowserFiles`), for Desktop, the TUI and `altacli`, which serves in the foreground.
  - [x] `ArtifactBrowserServer`, in the engine: on `127.0.0.1` only, a page of CodeAlta whose only content is a frame on the artifact with `sandbox="allow-scripts allow-forms"`, the files a page may load (`ArtifactContent`, with the libraries of the host through `ArtifactContent.ResolveLibrary`, shared with the window) under the headers of `ArtifactResponsePolicy`, no network origin, no bridge, a token per view, and no answer to a request that names the server otherwise. Since the page has no origin, its files carry no `Cross-Origin-Resource-Policy` and are readable by a request without an origin only (`Access-Control-Allow-Origin: null`); a request that names an origin is refused. With `ArtifactBrowserServerTests`.
  - [x] `alta artifact open <ref> --browser` in Desktop, and `alta artifact open` in a host without a window that registers the server: the answer gives the `url`, and says whether a browser was started.
  - [x] Seen in a Chromium browser (Edge), on 2026-11-27: the page of the artifact has no origin (`null`), cannot read the page around it, has no `localStorage` and no cookie, cannot fetch from the web, reads its own files, and does not get the code of the artifact.
  - [x] "Open in the browser" in the bar of the tab (`artifacts.browse`): the window opens the address as it opens any link.
  - [x] The server registered in the TUI (`alta artifact open` shows the artifact in the browser, for as long as the TUI runs) and in `altacli`, for a command a person runs and not for a run: `altacli alta artifact open <ref>` gives the `url`, starts the browser, and serves until it is interrupted (`CliHostCommandsTests`). Neither ships the set of libraries yet (see "What is still open").
  - [x] The refusal of a copy from outside: `ArtifactBrowserServer.Shows` is asked by every caller (the command, the button of the tab), and a copy that is neither a folder of a project nor what a session keeps apart is not given to a web browser (`artifact.fromOutside`). Step 4.8 lifts it for the browsers it shows to hold the rules.
- [ ] 4.8 Add tests: `DesktopArtifactPolicyTests`, `DesktopArtifactViewsTests`, and headless browser isolation test `src/CodeAlta/frontend/src/artifacts/artifactView.browser.test.ts` proving `window.top` blocked, foreign `fetch` blocked, two artifacts cannot share `localStorage`, sibling navigation re-handshakes while foreign navigation stops the bridge, file drop refused, `send-message` only ever drafting in the composer, two copies with one id on separate origins, and the wrapper of "Open in browser" sharing no storage. Run the escape probes with a network observer on each native engine (WebView2, WKWebView, WebKitGTK) and in the browser-open path; where an engine does not hold a rule, an artifact from outside is refused there.

### Phase 5 — Catalog canvas, composer entry points, and Explorer integration

- [ ] 5.1 Add to the built-in plugin `builtin:artifacts` its canvas `catalog` (rail button, `/artifacts` command) and `ArtifactCatalogCanvas.tsx` (type creation cards, cross-project/global/drive/scratch search & filters, Import zip, Keep from scratch, Connect folder).
  - From step 1.1: a service of artifacts for plugins on `IPluginServices`, when the canvas needs one.
  - From the review of Phase 2: the type cards are per space. Give `ArtifactService` the space of its caller beside the project (a scope of both), and filter the types of a plugin assigned to some spaces with `PluginRuntimeAdapter.IsAvailableInSpace`, for the list of types, for a creation and for an operation.
- [ ] 5.2 Add composer **Artifact** type choice picker and dynamic `/<slashCommand>` routing for registered `ArtifactTypeContribution`s.
- [ ] 5.3 Render artifact sub-projects in the Explorer (grouped under repository/labels with icon/color, visibility toggle, attached sessions) and add **Preview in Artifact tab** on project `.html` files in the code editor and Explorer.
- [ ] 5.4 Add frontend & browser tests for Catalog canvas filtering/creation, composer picker & `/page` command, and Explorer artifact sub-project visibility.

### Phase 6 — Cloud stores (Google Drive, Microsoft 365) and OfficeIMO exporters

- [ ] 6.1 With the outcome of step 0.1, pin the packages in `src/Directory.Packages.props`, add `Page.printToPDF` to the generated CDP bindings (`cdp-methods.json`) and a print method to the page driver, and implement, in `CodeAlta.Plugin.Artifacts`, `SingleHtmlArtifactExporter`, `OfficeImoDocumentExporter` (`docx`), and the `pdf` and `png` exporters that print the rendered page through the browser engine (`CodeAlta.Browser`; the WebView in Desktop).
- [ ] 6.2 With the file scopes added by the owner to the two existing registrations, the Drive and Picker APIs turned on and a Picker API key made in the Google project (the key given to the build as the Google client ID is today), move the client IDs where the server and the plugin both reference them, and create the built-in plugin `src/CodeAlta.Plugin.ArtifactDrives/` with a shared loopback PKCE OAuth helper and `ISecretProtector`-backed token storage (`~/.alta/auth/artifacts/`), plus `GoogleDriveArtifactStore` (`drive.file` scope, local loopback Google Picker for picking files/folders, single-file in-place update with `headRevisionId` check, `keepRevisionForever`, links).
- [ ] 6.3 Implement `Microsoft365ArtifactStore` (Entra ID loopback PKCE, the app folder and the per-item grants of 2.5, connected `(driveId, folderItemId)` confinement, single-file `PUT`/upload-session with `If-Match` ETag conflict refusal, Graph versions, links) and add connection management UI in Catalog canvas / Settings.
- [ ] 6.4 Add MSTest suites with mocked HTTP handlers covering OAuth refresh, `artifact.conflict` stale-write refusal for Drive and Graph, connected-folder confinement, secret-scan blocking prior to upload, OfficeIMO DOCX generation and the rendered PDF with content assertions, and offline verification of exported zip and single-file HTML. Add live tests, gated by environment variables and run by hand before a release, with two independent writers and an item that was not selected, on a personal and on a work account of each drive; a case a drive cannot hold is written as unsupported, not as passed.

### Phase 7 — Documentation and full verification

- [ ] 7.1 Add user guide pages under `site/docs/artifacts/` (`readme.md`, `stores-and-export.md`, `developers.md`, `menu.yml`) and register them in `site/docs/menu.yml` (Desktop first, concise `##` headings, `ShippedDocumentationMarkup`-compliant).
- [ ] 7.2 Add architecture doc `doc/artifacts.md` and link it in `doc/readme.md` and `doc/architecture.md` (documenting `CodeAlta.Artifacts`, the two built-in plugins, the `artifact://` security boundary, and the carrier of the artifact tab's pushes in `doc/desktop.md`).
- [ ] 7.3 Verify in the developer instance (`alta --dev` on the non-running build configuration, driven via `codealta-dev`) in both dark and light themes: Catalog canvas, create `page` via `/page` and via Code Mode, live reload, Comment mode, Tweaks persistence, loose `.html` open, external zip with C# plugin trust flow + safety analysis, and secret-scan block on export.
- [ ] 7.4 Run full verification: `dotnet build`, parallel `dotnet test --no-build` and `npm test` (in `src/CodeAlta/frontend`), and `lunet build` (in `site/`), all passing with zero regressions in Desktop, TUI, and `altacli`.

## 5. Acceptance criteria

- [ ] **Full command & Code Mode lifecycle:** a Code Mode script creates a `page` artifact, updates its files and tweaks, validates it, packs `.alta-artifact.zip`, unpacks it, and exports DOCX/PDF/single-HTML without UI interaction.
- [ ] **Targeted follow-up edit:** commenting on one element in Comment mode delivers the redacted element context and note to the session, and the follow-up edit of the fixture produces the expected diff, limited to that element, while the tab reloads.
- [ ] **Second person / second provider:** a teammate or a fresh session on a different model provider opens an exported `.alta-artifact.zip` (with `review/`), sees the card, brief, decisions, and open comments tied to a revision, and answers them without the original conversation; the person resolves them.
- [ ] **Offline & clean export:** an exported `.alta-artifact.zip` (with vendored libraries) and exported single-file HTML / DOCX / PDF open on a machine with no network, zero missing assets, and none of the named secret fixtures of the tests (a machine secret, a PEM key, each token prefix, a URL credential, one hidden in an HTML comment); an artifact containing a secret is blocked before upload/export until explicitly confirmed.
- [ ] **Sandbox & import isolation:** automated browser and .NET tests prove `window.top`, foreign `fetch`, WebRTC, cross-artifact `localStorage`, foreign navigation, zip slip, symlinks, zip bombs, `AGENTS.md` planting, and pre-trust C# compilation are all refused.
- [ ] **Version durability:** v1 golden fixtures upgrade cleanly and idempotently; future `schemaVersion`/`typeVersion`/`bridgeVersion` fixtures open read-only without crashing or stripping unknown fields; an artifact that names a library major opens with the copy in its `vendor/` when the host serves another major.
- [ ] **Optimistic concurrency:** a stale write against `folder`, `zip` and `microsoft-365` fails with `artifact.conflict`; against `google-drive`, whose check is not atomic, a lost race is detected after the write and reported with both revisions kept.
- [ ] **A type from outside the core:** the fixture type plugin, compiled from source like a user's, creates, edits (from its editor and from Code Mode), upgrades, packs and exports an artifact with several files of its own, with no change of the core; the same artifact round-trips byte for byte on a CodeAlta without that plugin.
- [ ] **A year later:** an archived folder artifact opens on a clean later host with the libraries it locked, and a source plugin written for the first version of the contracts still compiles.
- [ ] **Only a person consents:** a session with the UI tools turned on, an approval policy, and a headless run each fail to trust the code of an artifact and to lift a secret block.
- [ ] **Multi-frontend compliance:** CodeAlta TUI and `altacli` run all `alta artifact` commands and exports and keep all existing suites green; `lunet build` succeeds.

## 6. Assumptions and open points

### Decided by the owner on this plan (2026-11-26)

| Topic | Decision |
| --- | --- |
| Microsoft 365 reach | CodeAlta's own folder of the drive, plus the items granted to the CodeAlta application on work accounts. "We have a CodeAlta app that we can use to grant folders, and it would be nice to store to any parts (including for Google Drive)." |
| PDF and PNG of a page | Printed by the browser engine; OfficeIMO for DOCX and PPTX. |
| C# plugin of an artifact | Scoped to its artifact (the handlers of its page, its operations, its editor chrome); a new type is distributed as a plugin. |
| Sessions of an artifact | A trusted artifact may create sessions: "it could create also any new sessions if it wants (assuming that it got the trust/rights). For example if we want an artifact to simulate some agent work." |
| A page and the session beside it | The page drafts in the composer; the user sends. |
| Libraries of a folder artifact | Kept in CodeAlta (locked to a version and a hash, every major kept), copied into a folder on request with `alta artifact vendor`. |
| Consent only a person gives | The presence check CodeAlta has for the secrets of vaults; a dialog of the system, outside the page, where the system cannot verify the user. |
| Limits of an artifact's sessions | The permission policy of the project. "By default a sandbox within the artifact folder, and maybe read by default as well." |
| Review record | Always carried by a save to a store; opt-in in an export for others. |
| Where the built-in parts live | Core in `CodeAlta.Artifacts` (format, `folder` and `zip` stores, catalog, trust, scan); the `page` type, the exporters and the Catalog canvas in the built-in plugin `CodeAlta.Plugin.Artifacts`; the drive stores in `CodeAlta.Plugin.ArtifactDrives`. |
| Channel of the artifact tab | A channel that exists if it fits, else a new one with the budget raised. "Yes, or we could raise the budget more. Not sure about the limit of 40." |
| Where the contracts and the engine live | The format in `CodeAlta.Artifacts.Format`, the contracts in `CodeAlta.Plugins.Abstractions` on top of it, the engine in `CodeAlta.Artifacts` above both ("Proceed on the work", on the proposal of the note under step 1.1). |
| Registrations of the drives | The existing CodeAlta client IDs at Microsoft and at Google, which are desktop clients already; no new client. The Google ID and its "secret" still come from the build, and now ship with Desktop, TUI and `altacli` too, since a drive store has no server to redeem the code. |

### Assumptions adopted in this plan

| Topic | Choice made | Why |
| --- | --- | --- |
| Manifest file format | `artifact.json` (JSON) | Source-generated `System.Text.Json` (AOT-safe) and direct consumption by frontend, bridge, and Code Mode scripts. |
| Project map table | Dedicated `[artifacts.<key>]` in `.alta/projects.toml` | Keeps older CodeAlta builds from treating artifacts as code projects while sharing `[labels.*]` and sub-project machinery in 5.0. |
| Trust record location | `~/.alta/artifacts/trust.json` (`GlobalRoot`) | Shared across Desktop, `--dev`, TUI, and `altacli`, and survives rebuilds of the derived SQLite catalog index. |
| Artifact C# plugin build root | Staged under `~/.alta/cache/artifact-plugins/<id>/<hash>/` | Avoids writing generated `Directory.Build.props`/`global.json` into user repositories and enforces trust before `dotnet build`. |
| Artifact tab vs Catalog tab | Artifact tab = dedicated `view: "artifact"`; Catalog = canvas of the built-in plugin (`canvases.watch`). The page's channel budget is full (`RpcChannelBudgetTests`: 40 offered of 40), so step 4.3 first carries the tab's pushes on a channel that exists (`canvases.watch`, as the plugin's canvas does) and adds one `artifacts.watch` channel only if that does not fit, with the budget raised (the owner allows it, and more than one if the limit it protects leaves room) and its reason in the test and in `doc/desktop.md`. | Gives artifact tabs native multi-window routing, `artifact://` iframe lifecycle, and loose `.html` support without spending the budget by default. |
| Reading of an artifact's sessions | Sandboxed to the folder of the artifact for reads too, unless the manifest asks for the project | One reading of "maybe read by default as well": the other is that such a session only reads by default. To confirm when the sessions capability is built (step 3.2). |
| Loose project `.html` files | Ephemeral `page` artifact (read-only manifest in memory, zero network) | Lets any project HTML file open safely immediately without writing `artifact.json` until the user chooses to convert it. |
| Review comments | An agent marks a thread `addressed`; only a user resolves it | The rule of CodeAlta's reviews of changes (`src/CodeAlta.Catalog/Reviews/Reviews.cs`). |

### What is still open

- **On the registrations, before step 6.2:** at Microsoft, the delegated permissions `Files.ReadWrite.AppFolder` and `Files.SelectedOperations.Selected` (with `offline_access`); at Google, the Drive API and the Picker API turned on, the scope `drive.file` on the consent screen, and an API key for the Picker. A build without the Google values shows that store as not configured. Under `drive.file`, a file other people created inside a shared folder is reached only once the user picked it or its folder through the Picker.
- **Personal Microsoft accounts:** step 6.3 finds out whether such an account can grant CodeAlta an item outside its own folder (the per-item grants are for work accounts); where Microsoft offers no such grant, a personal account keeps to CodeAlta's folder.
- **The set of libraries in the TUI and in `altacli` (found in step 4.1):** the set is made by the build of the page of Desktop, from its npm packages, and is not in the repository. The TUI and `altacli` build without npm, so they do not ship it yet: an artifact shown from them loads the libraries it carries (`vendor/`), and `alta artifact vendor` copies nothing there. Two ways, for the owner to choose: keep the built set in the repository (3.8 MB of pinned files, changed with each update of a package), or make the builds of the TUI and of `altacli` run the build of the page first, which then need Node and npm.
- **OfficeIMO packages:** step 0.1 settles the exact NuGet package IDs and versions (`OfficeIMO.Word`, `OfficeIMO.Markdown`, and later `OfficeIMO.PowerPoint`) to pin in `src/Directory.Packages.props`, and the license terms of what they depend on.

### Handed off to later type plans

- **Slides plan:** slide deck `typeData` and file format, fixed stage layout and scaling, speaker notes and presenter view, direct-editing property panel and slide operations, hybrid PPTX export via `OfficeIMO.PowerPoint` (editable shapes/text vs rasterized fallback), built-in `slides` skill.
- **Design plan:** multi-screen/prototype `typeData` and constrained HTML dialect, device frames and variation grids, full direct-editing property panel (typography, layout, box, in-place text, move/resize), design operations, token lint, built-in `design` skill.
- **Design System plan:** `DESIGN.md` format, DTCG JSON token schema and CSS generation, font bundling, extraction workflow, discovery precedence across prompt/manifest/project/user defaults, built-in `design-system` skill.

## 7. Risks

| Risk | Mitigation |
| --- | --- |
| **WebView differences across OSes** (WebView2, WKWebView, WebKitGTK) on `artifact://` subframe navigation, `webrtc 'block'`, and `Permissions-Policy`. | Verify in-artifact sibling navigation and escape probes on all three engines during Phase 4 (and check `DesktopApplication.DecideNavigation` on real native views); fall back to strict `Permissions-Policy` + origin/token checks where an engine ignores `webrtc 'block'`. |
| **Drive API scope friction** (Google `drive.file` cannot enumerate unpicked third-party files in shared folders; M365 `Sites.ReadWrite.All` may require tenant admin consent). | Keep `folder` and `zip` stores zero-auth; use loopback Google Picker for Drive file/folder grants; on M365 use the app folder and the per-item grants, and say what to grant when a place is not covered. |
| **Untrusted code execution at compile time** (`dotnet build plugin.cs` runs MSBuild/NuGet). | Enforce trust check strictly *before* staging or invoking `PluginBuildService`; parse `#:package` directives statically as text for the trust banner; reject MSBuild root files during zip import. |
| **Unpacked `.alta/artifacts/` weakening `.alta/` write guards.** | Keep `AgentWriteGuard` blocking the writes of other sessions into `.alta/artifacts/`; give an artifact-attached session its folder with `plugin/` and `.source.json` as protected roots, tested; serve pages through the artifact's own resolver, with no exception in `BrowserFiles`. |
| **Prompt injection in safety analysis sessions.** | Run `alta artifact analyze` in a session without tools and without the project, on bounded and scanned text inside random-nonce delimiters; treat the result as advisory only, never auto-trusting. |
| **A session that drives the window** gives a trust or lifts a secret block in the user's place. | The confirmation of 2.8 is outside what the UI tools and the approval policies reach, chosen and proven in step 0.2 before any gate depends on it. |
| **A drive that cannot refuse a stale write atomically.** | Say per store whether its refusal is atomic; on Google Drive detect the lost race after the write and keep both revisions pinned. |
| **Secret-scan false positives or misses.** | Combine exact machine secrets from `AgentSecretMasker` with structured key/token patterns; always show redacted line context so users can either fix a true leak or confirm a false positive deliberately. |
