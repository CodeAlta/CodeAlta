# Artifacts

An artifact is a folder a person opens, reviews and shares: a manifest (`artifact.json`), the files of a page, and
optionally a review, vendored libraries and code. Agents write artifacts with the `alta artifact` commands; the window
shows them in a frame that is kept apart from the application; what leaves the computer goes through one gate that
looks for secrets. The user guide is `site/docs/artifacts/`.

| Part | Where |
| --- | --- |
| The format: manifest, upgrade steps, archive, names and forbidden paths, the secret scanner, the review record, the origin of a copy, the response policy and what a page may load | `src/CodeAlta.Artifacts.Format/` |
| The engine: `ArtifactService` (operations, places, trust, pack, export, stores), the trust store, the index, the stores of this computer, the server of "Open in browser" | `src/CodeAlta.Artifacts/` |
| The contracts of plugins: types, operations, exporters, stores | `src/CodeAlta.Plugins.Abstractions/Artifacts/` |
| The page type, the export formats, the catalog canvas | `src/CodeAlta.Plugin.Artifacts/` (`builtin:artifacts`) |
| The design-system type (W3C DTCG tokens, compiler, contrast audit, six exporters) | `src/CodeAlta.Plugin.DesignSystem/` (`builtin:design-system`) |
| Google Drive and Microsoft 365 | `src/CodeAlta.Plugin.ArtifactDrives/` (`builtin:artifact-drives`) |
| `alta artifact` | `src/CodeAlta.LiveTool/BuiltInAltaCommandContributor.Artifacts*.cs` |
| The host of the code an artifact carries, the confirmation of the person, the analysis by a model | `src/CodeAlta.Orchestration/` (`ArtifactPluginHost`, `ArtifactPresenceConfirmer`, `ArtifactAnalyst`) |
| The views, the `artifacts` RPC service, the tab, shared spatial stage & Blueprint Inspector kit | `src/CodeAlta/Desktop/Artifacts/`, `Desktop/Rpc/ArtifactsRpc*.cs`, `frontend/src/artifacts/`, `frontend/src/stage/`, `frontend/src/inspector/` |

The engine references the format, the plugin contracts and the catalog, and no frontend: CodeAlta TUI and `altacli`
compose the same `ArtifactService` (`CodeAltaHost`, `CliHost`), without the views.

## Model

- **The folder is the artifact.** Nothing about it is kept elsewhere that it needs to be read: a folder copied to
  another computer is the same artifact. The manifest keeps the members a newer version wrote (`Extra`), a type keeps
  its own data in `typeData`, and an artifact whose type is not installed is still listed, shown, packed and
  installed byte for byte.
- **Versions.** `schemaVersion` is the format of CodeAlta and `typeVersion` the one of the type. An older artifact is
  read through upgrade steps in memory and rewritten only by `alta artifact upgrade`; a newer one is read and never
  written. A change of several files is whole or not at all (`ArtifactFolderChange`).
- **Where it is** decides what it may do (`ArtifactPlaces`): a folder a project map declares (`[artifacts.<key>]`, a
  sub-project of kind `Artifact`), a draft a session keeps apart (under its attachments), or a copy that came from
  outside (`<project>/.alta/artifacts/<name>/`, or under the folder of the user). A folder of a project is trusted as
  the project is; a copy from outside is not given to a session to change (a person can comment it), and its note of
  origin (`.source.json`) decides nothing.
- **One path for changes.** The window, an agent and the editor of a type change an artifact through the operations
  of its type (`ArtifactService.RunOperationAsync`), each against the revision its caller read (`artifact.conflict`).
  Operations may declare `HotApply` on `ArtifactOperation` and return an inverse `ArtifactOperationUndo`
  on `ArtifactOperationResult` for 60 fps host preview and per-tab undo/redo.
  The catalog canvas runs the commands themselves, for the person.
- **Generic typed inputs (`uses` and `inputs/`).** Artifact types compose through versioned data-only protocols
  (`OfferedProtocols`, `InputSlots`, `ProjectAsync`). `ArtifactService` validates projections against a strict data-only
  extension allowlist (never HTML or executable scripts), materializes them atomically into `inputs/<key>/` with a
  deterministic SHA-256 content digest in `artifact.json` (`uses`), and enforces `Required` slots on create/detach.
  `ArtifactReferenceService` resolves provider artifacts across registered CodeAlta projects, detects upstream drift,
  and computes reverse dependents without modifying consumers until explicitly updated.
- **The index** (`ArtifactCatalogStore`, tables of the application database) is a cache of the folders for lists and
  search, rebuilt from them; `altacli` reads the folders instead.

## Showing a page

A page is content the application did not write, also when an agent of the user wrote it. It is shown in a frame of
its own origin and reaches the application through one message port.

```mermaid
flowchart LR
  T[Artifact tab] -- artifacts RPC --> H[DesktopArtifactViews]
  H -- "artifact://origin/v/token/..." --> F[Frame of the page]
  F -- "message port (bridge 1.0)" --> T
  S[ArtifactBrowserServer] -- "127.0.0.1, sandboxed frame" --> B[Web browser]
```

- **Origin.** `ArtifactOrigin` derives the origin of a copy from a secret of the profile and the physical folder, so
  two copies never share storage and an origin cannot be guessed. A view is served under a token that a reload
  replaces and a close ends; the window refuses any navigation of a frame outside the token of an open view.
- **What a page may load** is decided in one place, `ArtifactContent.Resolve`, for the window and for the browser
  server: never the code, the review, the note of origin, a file an artifact may not carry, or what a link reaches
  outside the folder. The libraries of the host are served under `/_codealta/lib/<name>@<major>/`, the copy the
  artifact carries first.
- **Headers** come from `ArtifactResponsePolicy`: a content security policy with no network but the origins the
  manifest names (and only for an artifact that is trusted), no peer connection, no embedding elsewhere. A peer
  connection is kept off by the switch of the engine, which WebView2 does not have: on Windows it is not blocked.
- **The bridge.** The helper the host adds to each document hands the tab a message port. The tab checks the frame
  and the origin of the message that hands the port over; the page gets tweaks, the theme, the pick mode, bounded
  `host/preview-patch` / `host/agent-presence` updates, and the elements open comments are about, and tells its errors,
  its selection, stage wheel/key gestures, the links to the web a reader clicked, the controls it declares itself and the
  values a reader set for those (checked against their controls, kept in the tab apart from the tweaks of the manifest,
  which no page changes). A document that follows another starts on a new port.
- **Multi-page spatial stage.** Artifacts that emit `generated/board.json` are read through the view-token RPC
  `artifacts.board` (so Desktop's `connect-src` CSP is never widened to `artifact://`) and rendered in the shared
  `Board | Focus | Grid` stage (`frontend/src/stage/`) beside the shared Blueprint v6 Inspector kit (`frontend/src/inspector/`).
- **Live reload** has no file watcher: the tab that shows asks for the stamp of the files of its view and opens the
  view again when it changed.
- **In a web browser** (`ArtifactBrowserServer`, also the only view of the TUI and of `altacli`) the page runs in a
  sandboxed frame without an origin, without storage and without the bridge. A copy from outside is not given to a
  browser, whose peer connections the server cannot turn off.
- **The session beside the tab** is told what the tab shows (`<artifact-view-context>`); what a copy from outside
  says of itself is never part of that note.

The pushes of the tab (`kind`: `show`, `action`, `close`) ride one channel, `artifacts.watch`, routed per window, with
tab replies returning over `artifacts.viewResult` and live state snapshots over `artifacts.viewState` for `alta artifact view`; see the
[channel budget](desktop.md#limits-and-the-channel-budget).

## Trust and code

- A **trust** (`ArtifactTrustStore`, `~/.alta/artifacts/trust.json`) is a decision of a person about one copy: it
  covers a hash of the code under `plugin/` and of what the manifest asks for, in one folder. A change of the page
  keeps it; one byte of the code, a new capability or another folder loses it.
- Only a person gives it. `ArtifactService.TrustAsync` records a trust for the hash the person was shown, after the
  confirmation of the user of the system (`IArtifactConfirmer`, on `IUserPresenceVerifier`), which the tools that
  drive the window neither see nor answer. Where the system has no such check, a copy is not trusted.
- **Code** is built and loaded by `ArtifactPluginHost` only for a folder of a project or a trusted copy: from a copy
  of exactly the files the trust covers, outside the folder of the artifact, in a context that unloads, with no
  service of the application. Only the operations and page handlers it declares are kept. Its hash is checked each
  time the code is asked for: code that changed, or whose trust ended, is not used again and is unloaded after that;
  nothing is loaded when plugins are turned off.
- A **page handler** is called by the page of the artifact in the window (`artifact/plugin.invoke`, which the
  helper sends for the event `codealta:invoke`): the bridge takes a name and an input as JSON, a few calls at a time,
  and answers the document that asked; `artifacts.invoke` calls `ArtifactService.InvokePageHandlerAsync`, which
  judges the copy again at each call, so a view opened before a trust was taken back calls nothing. The page is told
  that a handler failed, never what it threw.
- A **picture of what is commented** is a part of the page of the window, taken when the person points
  (`artifacts.capture`, `NeoView.CaptureAsync` with the region the tab computes from where the helper says the pick
  is seen in its frame). The region is cut to what the frame shows: the window, and the box the frame scrolls in
  (`shownPartOf`), and none is taken for a tab that does not show. It waits in the host until its comment is written,
  then is `review/pictures/<thread>.png` with the comments, under the lock of the artifact
  (`ArtifactService.ChangeReviewWithFilesAsync`), and named by the comment (`attachments`). One check says what the
  picture of a thread is (`PictureFileOf`: a PNG file of the review folder itself, no link), for the panel, for the
  stamp of the thread and for the prompt that names the file to a session.
- A **file a page saves** (`artifact/download`, for the event `codealta:download`) goes through the dialog of the
  system an export uses (`ArtifactsService.DownloadAsync`): only for a copy whose manifest declares
  `capabilities.downloads` and that is a folder of a project or trusted, judged at the call; a name of a document or
  of data, bounded bytes, one dialog of a copy at a time, none for a few seconds after the person closed one, and
  only while the person acts on the page: the tab shows and the keys are in its frame, as the window sees it
  (`actsInFrame`; what the helper checks in the page is the word of the page). The copy is judged again once the
  person said where. It is not scanned for secrets: it is written where the user of this computer says, and leaves
  nothing.
- The **analysis** (`alta artifact analyze`) is one request that belongs to no session, with no tool and nothing of
  the project, on bounded text between marks drawn for the prompt. Its answer is kept beside the trust and grants
  none.

## What leaves

`pack` and `push` share one path (`ArtifactService.PackStagedAsync`): a copy of the artifact is staged with the
libraries it names, the zip is written aside, and `ArtifactSecretScanner` scans those bytes for the secrets of the
computer and for what has the shape of a credential. The bytes that were scanned are the bytes that leave, hashed
again before a store gets them. `export` to another format stages a copy the same way, scans the staged files before
the exporter runs, then scans the file the exporter wrote before it is moved into place. What a store is told beside
the zip (the name, the title, the type, the identity) is scanned too; a finding never shows a name that holds a secret.

A finding stops the operation. A command gives no consent (`artifact.secretsDetected`); in the window a person lets
named findings leave after the same confirmation as a trust, bound to those bytes and that destination. When the
secrets of the computer cannot be read, nothing leaves.

## Stores

A store (`IArtifactStore`) keeps an artifact as one zip with a revision: the two stores of this computer (a folder of
folders, a folder of zips) and those plugins bring. The engine packs, scans and calls the store; the store compares
the revision its caller read with the one it holds, and a stale write is refused before anything is written. A store
that cannot compare and write in one step (Google Drive) compares, writes, then reads its history: for a write that
landed between the two it keeps both revisions and reports the conflict with the write
(`ArtifactStoreWriteResult.Conflict`). A write whose answer was lost is looked for: the file that holds what was
written is that write; one that holds something else is a conflict with no revision; one that cannot be told (a new
file known by its name alone, without a sum of its bytes) fails, and nothing is bound to it. The stores of this
computer keep the current content only; the older revisions of a folder are the commits of git that changed it
(`ArtifactGitHistory`: `git log` of the folder, and `git archive` read as a zip from outside), which
`ArtifactService.ListRevisionsAsync` also gives for an artifact of a project that is in no store. Git is run only in
a folder of a project or of a place the person connected.

- A store reaches only what the user gave it. The stores of this computer read and write directly inside a connected
  folder, never through a link. The drive plugin asks for the narrowest permission of each service (the files the
  application created or was given, the folder of the application) and sends the token of the user to the API host
  only.
- Where an artifact is kept is recorded for the user (`ArtifactStoreConnections`,
  `~/.alta/artifacts/connections.json`, by the canonical folder and the identity of the artifact), never in the
  artifact.
- Connecting a place, signing in and signing out are for the user alone: the commands refuse a session, and the
  catalog canvas runs them for the person on a store and a place it listed. A sandboxed session runs no `artifact`
  command.

## Extending

A plugin brings types (`GetArtifactTypes`: creation, operations, checks, upgrade, a skill, an editor script shown
beside the page, and optional `ViewActions` invoked via `alta artifact view do`), export formats (`GetArtifactExporters`)
and stores (`GetArtifactStores`); see [plugins](plugins.md). An `IArtifactType` that implements `IArtifactDocumentSource`
automatically inherits CodeAlta's shared headless `CodeAlta.Artifacts.Export` engine for Word (`.docx`), PowerPoint
(`.pptx`), and PDF (`.pdf`) without implementing OpenXML or Chromium drivers. A type never draws in the frame of the
page: its editor is a script of the plugin in a panel of the tab, whose calls are the operations of the type and whose
live view actions register through `useArtifactAction`.

What a plugin of the user brings is offered in the spaces the plugin is assigned to. `ArtifactService.InSpace(spaceId)`
gives the engine as a space has it (the same locks and records; one predicate, `Offered`, for the types, the stores and
the formats, asked of `ArtifactServiceOptions.OfferedInSpace`, which the host answers with
`PluginContributionAdapterService.IsAvailableInSpace`). A plugin of a project follows its project. Whoever asks says
its space: a view of the window keeps the space the window showed when it opened it (`ArtifactViewOpenRequest.Space`,
`DesktopArtifactView.Space`), `artifacts.types` is asked with it, a command of `alta artifact` takes the space of the
session that calls, else the one the window shows, else none, and the other names of skills (`/page`) are those of the
space of the session. Where its plugin is not assigned, a type is as the type of a plugin that does not run.
