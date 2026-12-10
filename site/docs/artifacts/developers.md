---
title: Writing artifacts
---

# Writing artifacts

This page is for who writes an artifact by hand, drives agents that do, or extends artifacts with a plugin. To use artifacts, start with the [overview](readme.md).

## The folder

An artifact is a folder that holds a manifest and the files of its page:

| Path | What it holds |
| --- | --- |
| `artifact.json` | The manifest: the identity of the artifact, its type, the page that opens (`entry`), its card (title, description, icon, color), its labels, the libraries it uses, its tweaks. |
| `index.html` or `index.md` | The page that opens, with its styles, scripts, pictures and data beside it. |
| `card/` | The pictures of the card: an icon, a banner. |
| `review/` | The comments of its review. |
| `vendor/` | The libraries it carries once it is packed. |
| `plugin/` | Code the artifact carries, when it has some: see [Code of an artifact](#code-of-an-artifact). |

Its project declares it in `.alta/projects.toml`, which makes it a [sub-project](../monorepos.md) with its own sessions:

```toml
[artifacts.q4-metrics]
path = "artifacts/q4-metrics"
labels = ["finance"]
```

Change the manifest with the commands (`alta artifact update` and the operations of the type), not by hand: they check what they write and tell the tab.

## Rules of a page

- **Plain files.** HTML, CSS and JavaScript, or Markdown, with no build step. A Markdown page is rendered by CodeAlta, with formulas and colored code.
- **No network.** No CDN, no remote font or image, no request to a server. What the page needs is in its folder. A page that must reach a server names its origins in the manifest (`capabilities.network`); a copy from outside reaches them only once its reader trusted it.
- **One folder.** Relative links with forward slashes; nothing outside the folder is part of the artifact.
- **Made to be shared.** No token, key, password or private path: what the page shows is what its reader gets.
- **Both themes, any width.** `color-scheme: light dark`, and a layout that fits a phone and a desktop.

An artifact never holds a file or a folder whose name starts with a dot, a file agents read as instructions (`AGENTS.md`, `CLAUDE.md`), the files of a .NET build (`Directory.Build.props`, a `.csproj`), or a file whose name or extension is the one of a key, of a certificate store, of a program or of a system script. The list is one of names: what a file holds is not looked at for this. A file holds 32 MiB at most, and an artifact 2000 files and 128 MiB. `alta artifact check <ref>` says what is wrong.

## Libraries

For a chart, a formula, colored code or Markdown, a page loads a library of CodeAlta instead of a copy of it. Name it once, then load it from the root of the artifact:

```text
alta artifact update q4-metrics --library echarts@6
```

```html
<script src="_codealta/lib/echarts@6/echarts.min.js"></script>
```

The set is ECharts 6, Vega 6 with Vega-Lite 6 and the Vega interpreter, KaTeX, highlight.js 11, Pele 1 (Mermaid diagrams), markdown-it 15 and DOMPurify 3. The manifest locks the version the page was written with, and the zip of a pack carries the libraries in `vendor/`, so the artifact shows the same on a later CodeAlta; a single HTML file has them written into it.

## What the page gets from the tab

CodeAlta adds a small helper to each document it shows. A page works without it, in a web browser or in an export.

- **Tweaks.** Declare the controls with the operation `set-tweaks` (`number`, `boolean`, `select`, `color`, `text`). Each value reaches the page as a custom property `--tweak-<id>`; read it with its default as the fallback, `color: var(--tweak-accent, #2d72d2)`. A script listens to `codealta:tweaks` on `window`. A page declares controls that only matter while it runs with the event `codealta:tweaks-register` (`detail.tweaks`): those are tried in the tab and never saved, and the page tells the value the person set for one with a control of its own with `codealta:tweaks-change` (`detail.values`). A page changes no tweak of the manifest.
- **Selection.** An element the markup names with `data-alta-id` is selected when the reader clicks it. The selected elements carry `data-alta-selected`, the page is told with `codealta:selection`, and the session beside the tab knows what is selected.
- **A message for the session.** While the reader clicks or types in the page, a script can propose a message for the session beside the tab: `window.dispatchEvent(new CustomEvent("codealta:send-message", { detail: { text } }))`. The tab shows its start, and the reader puts it in the prompt of that session or not; the session is then shown, where they read it and send it, or not. A page writes in no prompt and sends nothing. `codealta:message` says whether it was shown (`detail.proposed`). One message in two seconds, 16 KiB at most; a copy from outside proposes none.
- **A file to save.** An artifact whose manifest asks for it (`"capabilities": { "downloads": true }`) saves a file its page made, while the reader clicks or types in the page: `window.dispatchEvent(new CustomEvent("codealta:download", { detail: { id, name, text } }))`, or `base64` for bytes. The reader says where in the dialog of the system, or closes it; `codealta:downloaded` says what became of it (`detail.saved`, else `detail.error`). A document or data only (`.csv`, `.json`, `.txt`, `.md`, `.html`, `.svg`, `.png`, `.jpg`, `.pdf`, `.zip`, an Office file and a few more), 768 KiB at most, one dialog at a time, and not again for a few seconds after the reader closed one (`busy`). In a copy from outside, saving files is part of what the reader trusts.
- **Theme.** The window sets `data-codealta-theme` (`light` or `dark`) on the `<html>` element of the page, and changes it with its theme. Follow it first, and `prefers-color-scheme` where no window says: in a web browser, or in a single HTML file. The page a new artifact starts with does both.
- **Links.** A link to another document of the artifact loads it. A link to the web asks the reader before it opens in their web browser.

## Agents and commands

The built-in skill `artifact-page` teaches an agent the rules above. In a prompt, `/artifact-page` calls it, and so does `/page`, the command of the type: the command of a type is another name of its skill. What the window does to an artifact is an `alta artifact` command, so an agent, a script in Code Mode and a person in a terminal do the same things. The two decisions that are yours alone, trusting a copy and letting a secret leave, are made in the window only:

| Commands | Use |
| --- | --- |
| `types`, `list`, `show`, `check` | Read: the types, the artifacts, one artifact with its `revision`, what is wrong with it. |
| `create`, `remix`, `keep`, `delete` | Create an artifact, copy one, move a draft of a session into the project, take one out of the map. |
| `op <ref> <operation>` | Run an operation of its type: `write-file`, `delete-file`, `set-entry`, `set-tweaks` for a page; `set-token`, `batch-set-tokens`, `audit`, `sync` for a design system. |
| `inputs list`, `bind`, `preview`, `update`, `detach`, `dependents` | Inspect, pin, preview, update, or detach typed inputs (`inputs/<slot>/`) and list reverse dependents. |
| `update`, `vendor`, `upgrade` | Change its card and its libraries, fill its `vendor/` folder, rewrite it after an update of CodeAlta. |
| `comment list`, `add`, `reply`, `address` | Read and answer its review. |
| `open` | Show it to the user, in a tab or with `--browser` in the web browser. |
| `pack`, `unpack`, `export`, `stores`, `store`, `push`, `pull`, `revisions`, `link` | [Share it](stores-and-export.md). |
| `analyze` | For the user alone: ask a model what a copy from outside does. |

`alta artifact <command> --help` gives the options. An operation takes `--expected-revision`, and is refused with `artifact.conflict` when the artifact changed since it was read. A session in a [sandbox](../sessions/sandbox.md) runs none of these commands.

## Types, stores and formats from a plugin

A [plugin](../plugins/developers.md) extends artifacts by overriding methods of `PluginBase`:

| Method | Brings |
| --- | --- |
| `GetArtifactTypes()` | A type of artifact: what a new one starts from, its operations and checks, its upgrade from an older version, its skill, and optionally an editor shown beside the page. |
| `GetArtifactExporters()` | A format of export for the types it names. |
| `GetArtifactStores()` | A store: a place where artifacts are kept, with revisions and links. A store with accounts names its sign-in in its status (`AccountKey`) and writes only for the sign-in a write names. |

The page type and shared document exporters (`docx`, `pptx`, `pdf`, `html`, `png`, `artifact`) come with CodeAlta in the built-in plugin `artifacts`; the slides type comes in `slides`; the design system type and its exporters come in `design-system`; the two stores of this computer are part of CodeAlta itself; Google Drive and Microsoft 365 are in the built-in plugin `artifact-drives`. An artifact whose type is not installed is still listed, shown, packed and installed: its files are kept byte for byte.

### Composing artifacts with typed inputs

Artifact types compose through versioned data-only protocols rather than hard-coded type names:

- A **provider** type declares `OfferedProtocols` (such as `design.tokens/v1` or `design.deck-theme/v1`) and overrides `ProjectAsync(ArtifactProjectContext, CancellationToken)` to return validated, data-only files (`css`, `json`, `md`, fonts, images—never HTML or executable scripts).
- A **consumer** type declares `InputSlots` (`Slot`, `DisplayName`, `AcceptedProtocols`, `Required`, `MaxCount`). Slots are optional by default (`Required = false`), while types that genuinely depend on an input opt into `Required = true`.
- CodeAlta materializes each bound input into `inputs/<key>/` inside the consumer folder, pins its SHA-256 content digest in `artifact.json` (`uses`), and detects upstream drift without mutating existing consumers.

### Spatial artboards and studio editors

An artifact type can expose a multi-page spatial studio without duplicating host UI:

- Emit compiled outputs — including the compiled entry document (`generated/index.html`) and `generated/board.json` describing `pages`, `sections`, and `artboards` (relative HTML paths under the artifact folder) — under `generated/` rather than at the artifact root, and implement `IArtifactType.EnsureGeneratedAsync` to rebuild missing outputs on demand. Repositories can then exclude `artifacts/*/generated/` in their root `.gitignore` (never inside the artifact folder itself, where dotfiles are forbidden) and keep only canonical sources in Git. CodeAlta Desktop loads `generated/board.json` via the `artifacts.board` RPC and renders the shared `Board | Focus | Grid` spatial stage with cursor-anchored pan/zoom and off-screen viewport culling.
- Set `HotApply = true` on `ArtifactOperation` and return an inverse `ArtifactUndoOperation` on `ArtifactOperationResult` to update live CSS custom properties without tearing down the iframe and participate in the tab's per-gesture `Ctrl+Z` / `Ctrl+Shift+Z` stack.
- Implement `IArtifactDocumentSource` on your `IArtifactType` handler (returning `ArtifactCanvasPages`, `ArtifactPrintHtml`, or `ArtifactFlowEntry`) to inherit CodeAlta's shared Word (`.docx`), PowerPoint (`.pptx`), and PDF (`.pdf`) export engine without writing OpenXML or Chromium code.
- Declare `ViewActions` (`ArtifactViewAction`) on `ArtifactTypeContribution` and register handlers in your editor script via `useArtifactAction(name, handler)` so agents and Code Mode scripts can drive open tabs with `alta artifact view do <ref> <action>` (see the `artifact-type` plugin sample).
- Custom editor scripts can import the shared Blueprint v6 Inspector kit (`PropertyPanel`, `PropertySection`, `PropertyRow`, `ScrubNumericInput`, `TokenColorPicker`, `FontPicker`, `TokenMatrixTable`, `OutlineTree`, `SchemaPropertyPanel`, `usePropertyGesture`) and spatial stage helpers from the host's lent `codealta` module without widening Desktop's import-map CSP.

A plugin brings its types, its stores and its formats to the [spaces it is assigned to](../spaces.md#what-a-space-has), as it does everything else. In another space, its types are not offered (beside the prompt, in the catalog, by `alta artifact types` and `create`, and `/page` names no skill), and an artifact of one of them is as an artifact whose type is not installed: still listed, shown, packed and installed, without its operations and its editor. A session has what its own space has, whatever space the window shows; a command you run in a terminal has what every plugin brings.

## Code of an artifact

An artifact can carry C# code in `plugin/plugin.cs`, written as a plugin: it adds operations to this artifact (`GetArtifactOperations()`), which `alta artifact op` runs beside those of its type, and handlers its page calls (`GetArtifactPageHandlers()`). What the artifact asks for besides, such as the origins its page reaches, is in its manifest (`capabilities`), and a trust covers both.

A page is plain HTML in a sandbox: what needs a computer (a file to read, a computation, a service) is done in a handler, in C#. In CodeAlta Desktop the page calls one with an event and is answered with another:

```js
addEventListener("codealta:invoked", event => {
  const { id, ok, result, error } = event.detail;      // error: untrusted, unknown, busy, too_large, invalid, failed
  if (id === "rows" && ok) draw(result);
});
dispatchEvent(new CustomEvent("codealta:invoke", { detail: { id: "rows", handler: "rows", input: { from: 2024 } } }));
```

The input and the answer are JSON (256 KiB and 1 MiB at most), four calls of a page run at a time, and a handler has two minutes. A handler checks what it is sent as anything that comes from outside: a page that reaches the network shows what the network gave it. In a web browser or in an export nothing answers, so a page draws what it has without its plugin.

In an artifact of a project, the code runs as the code of the project does. In a copy from outside it is neither built nor run until the user [trusts it](readme.md#copies-from-outside). The code gets no service of the application and is built outside the folder of the artifact. When one byte of it changes, it is not used again: the trust is checked each time the code is asked for. `CODEALTA_DISABLE_PLUGINS=1` turns it off with the other plugins, as `--no-plugins` does for `altatui` and `altacli`.

## How a page is kept apart

Each artifact is shown in a frame of its own origin, which nothing else shares: it cannot read the window, another artifact, or your files. It reaches no network but the origins its manifest names (on Windows, a peer connection is not blocked: see [copies from outside](readme.md#copies-from-outside)), and its code, its review and the files an artifact may not carry are never served to it. In a web browser, the page runs in a sandboxed frame of a local address, without storage. These rules hold for every artifact; the trust of a copy only adds what its manifest asks for.
