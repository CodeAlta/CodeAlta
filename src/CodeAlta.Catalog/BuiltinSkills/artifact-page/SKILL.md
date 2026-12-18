---
name: artifact-page
description: Use this skill to create or change a page artifact in CodeAlta - a report, a comparison, a diagram, a dashboard or a small interactive tool, kept as a folder of the project with plain HTML, CSS and JavaScript, or Markdown - with `alta artifact` - create it, write its files, check it, set its card, and answer the comments of its review.
---

# Write a page artifact

A page artifact is a folder of the project, by default `artifacts/<name>/`, that holds a manifest `artifact.json`, the page that opens (`index.html`, or `index.md`) and the files the page uses beside it. Its project declares it in its map, `.alta/projects.toml`, so the user finds it in CodeAlta like a sub-project, opens it, comments it and shares it.

Each `alta artifact` command answers with JSON records; `alta artifact <command> --help` gives its options. `<ref>` is the `id` of an artifact, its key (its name), or the path of its folder.

## 1. Create it

```text
alta artifact create q4-metrics --type page --title "Q4 metrics" --description "Revenue and churn of the quarter."
```

- The name is the name of the folder: 1 to 64 lower-case letters, digits and `-`. The title is free text.
- The answer gives `path` (the folder), `id` and `revision`. A session that works in a git worktree creates the artifact there.
- `--stdin` with `{"format":"markdown","content":"# Title\n..."}` starts a Markdown page (`index.md`) instead of an HTML one, or gives the first content of either.
- To start from an artifact that exists, copy it: `alta artifact remix <ref> --name <new name> --title "..."`.
- `--scratch` keeps the artifact apart, with your session, instead of adding it to the project: for a draft, or for a page the user did not ask to add. It goes when the session does; `alta artifact keep <id>`, with the `id` the creation gave, moves it into the project. Its folder is outside the project: write its files with `alta artifact op <id> write-file`, not with your file tools.

## 2. Write the page

The files of an artifact of the project are files of the project: write them in `path` with your file tools. `alta artifact op <ref> write-file --stdin` (`{"path":"index.html","content":"..."}`) does the same with the checks of the type, and `delete-file` removes one.

- Change the card with `alta artifact update <ref> --title ... --description ... --icon ... --color "#2d72d2" --label ...`, not by editing `artifact.json`.
- `alta artifact op <ref> set-entry --stdin` (`{"path":"overview.html"}`) makes another `.html` or `.md` file the page that opens.
- After reading an artifact with `alta artifact show <ref>`, give its `revision` to `alta artifact op --expected-revision`: the change is refused with `artifact.conflict` when someone changed the artifact in between. Read it again, and make the change again.
- **Batch with Code Mode (`exec`):** Every `alta artifact` command is available as `alta.artifact.*` (`create`, `open`, `op`, `update`, `check`, `export`, `inputs.*`, `comment.*`), and `stdin` accepts a plain JS object directly. Group multi-file writes (`tools.write_file` or `alta.artifact.op`), card/library updates, tweaks, checks, and review replies into one `exec` script — chaining mutating `alta.artifact.*` calls sequentially with `expectedRevision: rev`, and running read-only reads/checks in parallel.

## What a page is made of

- **Plain HTML, CSS and JavaScript.** No build step, no package to install, no framework to compile: the files of the folder are the page. A complete document: `<!doctype html>`, `<html lang="...">`, `<meta charset="utf-8">`, `<meta name="viewport" content="width=device-width, initial-scale=1">`, a `<title>`.
- **No network.** The page is shown without access to the network: no CDN, no remote font, image, style or script, no request to a server. Put what the page needs in its folder: styles and scripts as files or inline, pictures as SVG or image files, data as a `.json` file or in a `<script type="application/json">`. For custom typography, search 2,100+ open-source Fontsource / Google Fonts with `alta artifact font search [query] [--category sans-serif|serif|display|monospace|handwriting]` and bundle them offline with `alta artifact font install <ref> <font-id> [--weights 400,600,700]` — it writes `.woff2` files under `assets/fonts/`, catalogs them in `assets/catalog.json`, and returns their paths and CSS `stack` for `@font-face`.
- **Libraries CodeAlta gives.** For a chart, a formula, colored code or Markdown, a page loads a library of CodeAlta instead of a copy of it: name it with `alta artifact update <ref> --library echarts@6`, then load it with a path from the root of the artifact, `<script src="_codealta/lib/echarts@6/echarts.min.js">` (`../_codealta/lib/...` from a page in a folder). The set: `echarts@6/echarts.min.js`, `vega@6/vega.min.js` with `vega-lite@6/vega-lite.min.js` and `vega-interpreter@2/vega-interpreter.min.js`, `katex@0/katex.min.js` with `katex.min.css`, `highlight.js@11/highlight.min.js` with `github.min.css` and `github-dark.min.css`, `markdown-it@15/markdown-it.min.js`, `dompurify@3/purify.min.js`. A page runs no text as code (no `eval`, no `new Function`): give Vega its interpreter, `new vega.View(vega.parse(spec, null, { ast: true }), { expr: vegaInterpreter })`, where `spec` is a Vega specification or `vegaLite.compile(...).spec`. A library that is not in the set goes in the folder, as a file of the page. A library the artifact carries in `vendor/<name>@<major>/` is loaded from there whole, never mixed with the one of CodeAlta. A `.md` file needs none of this: it is shown as a rendered page.
- **Tweaks.** What the reader may want to adjust (an accent color, a density, a caption) is a tweak: declare the controls with `alta artifact op <ref> set-tweaks --stdin` (`{"tweaks":[{"id":"accent","label":"Accent","kind":"color","default":"#2d72d2"},{"id":"gap","label":"Gap","kind":"number","default":8,"min":0,"max":48,"step":4}]}`; `kind` is `number`, `boolean`, `select` with `options`, `color` or `text`). CodeAlta shows them beside the page and gives each value to the page as a custom property, `--tweak-<id>`: read it with its default as the fallback, `color: var(--tweak-accent, #2d72d2)`, `gap: calc(var(--tweak-gap, 8) * 1px)`, so that the page is right where nobody sets it. A script that needs the values listens to `codealta:tweaks` on `window` (`event.detail.values`, texts by id). Declare a tweak in the manifest when its value is worth keeping: only the reader changes it, in the panel of CodeAlta, and a page cannot. A control that only matters while the page runs can be declared by the page itself, all of them at once and in the same form, `window.dispatchEvent(new CustomEvent("codealta:tweaks-register", { detail: { tweaks: [...] } }))`: its value is tried in the tab and saved by nothing. For such a control, a page that has a control of its own (a slider in the page) tells CodeAlta the value the reader set, `new CustomEvent("codealta:tweaks-change", { detail: { values: { gap: 12 } } })`: CodeAlta keeps it when the control allows it, and gives the page what it has.
- **One folder.** Link its files with relative paths and forward slashes (`data/q4.json`, `img/chart.svg`). Nothing outside the folder is part of it: no `../`, no absolute path, no link to a file of the project.
- **Made to be shared.** Never put a token, a key, a password or a private path in it, and no personal data the user did not ask to show. What the page shows is what the reader gets.
- **Readable everywhere.** Follow the light and the dark theme (`color-scheme: light dark`, `prefers-color-scheme`), fit a narrow and a wide window, give pictures an `alt`, keep the contrast, and make what is interactive work with the keyboard. Add `@media print` rules for PDF exports: hide sticky toolbars, interactive controls, and dialogs; set `print-color-adjust: exact`; add `break-inside: avoid` on cards and sections; and use `object-fit: contain` on media so images are not cropped or split across page breaks.
- **Single-HTML export compatibility.** If a page renders local images or media from JavaScript data arrays and may be exported as a single standalone `.html` file, avoid `loading="lazy"` and keep real `<img src="...">` elements in `index.html` (or CSS `url(...)`) so static single-file bundling can inline them as `data:` URIs.

What an artifact never holds, and `alta artifact check` refuses: a file or a folder whose name starts with a dot; a file agents read as instructions (`AGENTS.md`, `CLAUDE.md`, ...); the files of a .NET build or project (`Directory.Build.props`, `global.json`, a `.csproj`, ...); a key or a certificate (`.pem`, `.key`, `.pfx`, ...); a program or a system script (`.exe`, `.dll`, `.sh`, `.ps1`, ...). A file holds 32 MiB at most, and an artifact 2000 files and 128 MiB.

Some folders have a meaning: `card/` holds the pictures of the card (an icon, a banner) — capture `card/banner.jpg` directly from the rendered page with `alta artifact banner <ref>` instead of inventing a synthetic image, or write custom assets there with your file tools, not with `write-file`; `review/` holds the comments, which you change only with `alta artifact comment`; `inputs/` holds pinned snapshots of bound input artifacts (such as a design system bound with `--use theme=<ref>` or `alta artifact inputs bind <ref> theme <ds-ref>` — see `samples/meridian` in the `artifact-design-system` skill for a complete `design.tokens/v1` reference), which you read from (for example `<link rel="stylesheet" href="inputs/theme/tokens.css">` and `inputs/theme/DESIGN.md`) and update only via `alta artifact inputs`. Leave `plugin/`, `vendor/`, `inputs/` and `_codealta/` alone when editing page files directly.

## 3. Check it

```text
alta artifact banner q4-metrics
alta artifact check q4-metrics
```

Capture the card thumbnail with `alta artifact banner <ref>` whenever you create or visually change the page so its card in the Artifacts gallery shows the rendered page itself (`card/banner.jpg`, optional `--target <path>`, `--width`, `--height`). Do not use an AI image generator for the card banner unless the user explicitly asks for custom artwork.

The answer of `alta artifact check` has `valid`, blocking `errors`, and non-blocking `warnings` (each with `code`, `severity: "warning" | "info"`, `message`, optional `path`, and optional `hint` — covering forbidden/oversized files, external CDN URLs blocked by the offline CSP, missing local asset links, and overlapping spatial artboards). Mutating `alta artifact op` calls also include `warnings` (and `errors` if any) when issues are present, capped at 20 per severity group with `warningCount`/`errorCount` when truncated (clean operations omit them; run `alta artifact check` for the full list). Fix all `errors` and `warning`-severity items (and review any advisory `info` items), then check again until `valid` is `true` and `warnings` is clean. Read the page once more as its reader would: every link and every file it names exists in the folder.

## 4. Answer its review

The user comments an artifact in CodeAlta; each comment opens a thread.

```text
alta artifact comment list q4-metrics --status open
alta artifact comment reply q4-metrics <thread> --body "Fixed the legend."
alta artifact comment address q4-metrics <thread>
```

Do what a thread asks, reply to it with what you did, then mark it addressed. Only the user resolves a thread. To ask the user something about a part of the page, open a thread: `alta artifact comment add <ref> --page index.html --selector "#churn" --body "..."`.

## Finish

- Show it to the user: `alta artifact open <ref>` opens its page in a tab of CodeAlta, which follows the files as you edit them; where there is no window, or with `--browser`, it opens in the web browser of the computer, at the `url` of the answer. Where the command is not listed (`alta artifact --help`), tell the user where the folder is.
- For an artifact of the project (`scope: repo` in its record), tell the user its name and its folder, and that the folder and the map `.alta/projects.toml` are files of the repository to review in Changes and commit. For one kept apart (`scope: scratch`), nothing of the repository changed: tell the user it is a draft of this session, and offer to keep it.
- `state: needsUpgrade` in `alta artifact show` means an older version wrote the artifact: `alta artifact upgrade <ref>` rewrites it. `state: newer` means a newer CodeAlta wrote it: it is read, not changed.
- To give an artifact to somebody else, pack it: `alta artifact pack <ref> --out <name>.alta-artifact.zip`. The zip is scanned first; when a secret is found, nothing is written and the answer says where it is: remove it. `alta artifact unpack <zip>` installs a zip somebody gave, as a copy from outside that you read and copy (`alta artifact remix`), and do not change. Whether the code of such a copy runs is for the user to decide; they can first ask a model what it does (`alta artifact analyze <ref> --model <provider>:<model>`, a command of the user alone), and `alta artifact show` then gives its `analysis`.
- To keep an artifact where the user shares files, write it in a store: `alta artifact stores` lists them with the places the user connected (only the user connects one), `alta artifact push <ref> --store <id>` writes it there after the same scan, and `alta artifact push <ref>` writes it there again. `artifact.conflict` means somebody else saved a newer revision: never write over it. Install that revision as a copy (`alta artifact pull <store>:<reference>`), bring the changes together, then push with `--base-revision`. `alta artifact revisions <ref>` and `alta artifact link <ref>` give its history and its address in the store.
- Delete an artifact only when the user asks: `alta artifact delete <ref>` takes it out of the map, `--delete-files` removes its folder too.
