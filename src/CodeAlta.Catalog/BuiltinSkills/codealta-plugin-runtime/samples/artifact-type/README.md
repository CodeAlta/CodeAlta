# Artifact type sample

A complete source plugin that adds a custom artifact type (`acme.checklist`) with:

- **Creation, operations, and validation** (`IArtifactType`): `CreateAsync` scaffolds `items.json` and `generated/index.html` (with `EnsureGeneratedAsync` rebuilding `generated/index.html` on demand when `generated/` is gitignored); `list-items` (read-only) and `add-item` (staged, returning an `ArtifactUndoOperation` payload) let both agents (`alta artifact op`) and the desktop editor mutate the artifact with optimistic revision checks; `ValidateAsync` checks schema and file integrity.
- **Unified Word, PowerPoint, and PDF export with zero OpenXML code** (`IArtifactDocumentSource`): `Describe` and `PrepareAsync` return `ArtifactCanvasPages`, so CodeAlta's shared export engine automatically provides `docx`, `pptx`, and `pdf` for every `acme.checklist` artifact.
- **A type-specific exporter** (`GetArtifactExporters()`): adds an `acme.csv` export format scoped to `Types = ["acme.checklist"]` with an `OptionsSchema`, progress reporting (`ReportProgress`), and non-fatal export losses.
- **A Blueprint v6 Inspector script + live view action** (`Editor = PluginScript.File("ui/editor.js")` and `ViewActions`): `ui/editor.js` subscribes to `artifact.state`, invokes `artifact.operate`, and registers `checklist.filter` via `useArtifactAction` so agents and Code Mode scripts can drive the open tab (`alta artifact view do <ref> checklist.filter --input '{"status":"open"}'`).

## Try it

1. Copy this folder to `~/.alta/plugins/artifact-type/` (or `<project>/.alta/plugins/artifact-type/`).
2. Run `alta plugin reload artifact-type`.
3. Create and open an artifact of the new type:
   ```sh
   alta artifact create release-gate --type acme.checklist --title "Release Gate"
   alta artifact open release-gate --wait
   alta artifact op release-gate add-item --stdin <<< '{"title":"Sign binaries","done":false}'
   alta artifact view do release-gate checklist.filter --input '{"status":"open"}'
   alta artifact export release-gate --format docx --out release-gate.docx
   alta artifact export release-gate --format pptx --out release-gate.pptx
   alta artifact export release-gate --format pdf --out release-gate.pdf
   alta artifact export release-gate --format acme.csv --out release-gate.csv
   ```
