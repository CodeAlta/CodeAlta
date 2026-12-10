using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugin.Slides.Markdown;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Slides;

/// <summary>
/// Built-in <c>slides</c> artifact type implementation: creation, validation, description, and guarded
/// <c>artifact.operate</c> handlers over <c>deck.md</c> and optional <c>slides/*.md</c> includes.
/// </summary>
public sealed partial class SlidesArtifactType : IArtifactType, IArtifactDocumentSource
{
    /// <summary>The artifact type id (<c>slides</c>).</summary>
    public const string TypeId = "slides";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Gets the registered <see cref="ArtifactTypeContribution"/> for <c>slides</c>.</summary>
    public static ArtifactTypeContribution Contribution { get; } = new()
    {
        Id = TypeId,
        DisplayName = "Slides",
        Description = "Markdown-first presentation deck (`deck.md` + optional `slides/*.md`) with deterministic compilation, audience-safe presenting, and editable PPTX/PDF/HTML export.",
        Icon = "presentation",
        Color = "#0284c7",
        SlashCommand = "slides",
        SkillName = "artifact-slides",
        AgentPromptName = "artifact-slides",
        Editor = PluginScript.App("artifact-slides-editor"),
        InputSlots =
        [
            new ArtifactInputSlot
            {
                Slot = "theme",
                DisplayName = "Deck Theme",
                AcceptedProtocols = ["design.deck-theme/v1"],
                Required = false,
                MaxCount = 1,
                Description = "Optional design-system deck theme providing colors, typography, chart series, and slide master tokens.",
            },
        ],
        CreateInputSchema = """{"type":"object","properties":{"mode":{"type":"string","enum":["starter","blank"],"description":"Initial content template (default 'starter')."},"layoutMode":{"type":"string","enum":["single-file","multi-file"],"description":"Authoring layout: single `deck.md` or per-slide `slides/*.md` includes (default 'single-file')."},"theme":{"type":"string","enum":["editorial-dark","swiss-paper","midnight-tech","warm-canvas","high-contrast"],"description":"Standalone theme when no design-system is bound."},"title":{"type":"string","description":"Deck title."}},"additionalProperties":false}""",
        ViewActions = CreateSlidesViewActions(),
        Handler = new SlidesArtifactType(),
    };

    private static ArtifactViewAction[] CreateSlidesViewActions() =>
    [
        new() { Name = "slides.goto", Description = "Select and focus a slide in the editor by slide id, 1-based slide number, or 'next', 'previous', 'first', 'last'.", InputSchema = """{"type":"object","properties":{"slide":{"type":["string","integer"],"description":"Slide id, 1-based index, or 'next' | 'previous' | 'first' | 'last'."}},"required":["slide"],"additionalProperties":false}""" },
        new() { Name = "slides.notes", Description = "Open or close the speaker notes drawer in Focus view.", InputSchema = """{"type":"object","properties":{"open":{"type":"boolean","description":"True to expand the speaker notes drawer, false to collapse it."}},"required":["open"],"additionalProperties":false}""" },
        new() { Name = "slides.inspector", Description = "Switch the active tab of the Slides Inspector panel ('slide', 'element', 'motion', or 'deck').", InputSchema = """{"type":"object","properties":{"tab":{"type":"string","enum":["slide","element","motion","deck"]}},"required":["tab"],"additionalProperties":false}""" },
        new() { Name = "present.start", Description = "Start presenting the deck in full-tab Present mode, optionally jumping to a slide or opening a second-display Speaker View.", InputSchema = """{"type":"object","properties":{"from":{"type":["string","integer"],"description":"Optional starting slide id or 1-based slide number."},"speaker":{"type":"boolean","description":"True to also open the separate audience window for dual-display Speaker View."},"display":{"type":"string","description":"Optional display id from present.displays for the audience window."}},"additionalProperties":false}""" },
        new() { Name = "present.stop", Description = "Exit the active presentation show and close any separate audience window." },
        new() { Name = "present.restart", Description = "Rebuild and restart the active presentation show from the current saved deck revision." },
        new() { Name = "present.next", Description = "Advance the active presentation by one click build step or to the next slide." },
        new() { Name = "present.previous", Description = "Step the active presentation backward by one click build step or to the previous slide." },
        new() { Name = "present.goto", Description = "Jump the active presentation directly to a slide id or 1-based slide number (and optional build step).", InputSchema = """{"type":"object","properties":{"slide":{"type":["string","integer"],"description":"Slide id or 1-based slide number."},"step":{"type":"integer","minimum":0,"description":"Optional build step index."}},"required":["slide"],"additionalProperties":false}""" },
        new() { Name = "present.blackout", Description = "Toggle or explicitly set screen blackout during presentation.", InputSchema = """{"type":"object","properties":{"on":{"type":"boolean","description":"True to turn blackout on, false to turn it off; omit to toggle."}},"additionalProperties":false}""" },
        new() { Name = "present.pause", Description = "Toggle or explicitly pause/resume slide animations and shaders during presentation.", InputSchema = """{"type":"object","properties":{"paused":{"type":"boolean","description":"True to pause motion, false to resume; omit to toggle."}},"additionalProperties":false}""" },
        new() { Name = "present.speaker", Description = "Open the separate audience window for dual-display Speaker View during an active show.", InputSchema = """{"type":"object","properties":{"display":{"type":"string","description":"Optional target display id from present.displays."}},"additionalProperties":false}""" },
        new() { Name = "present.displays", Description = "List connected OS displays available for dual-display Speaker View.", ReadOnly = true },
        new() { Name = "present.timer", Description = "Pause, resume, or reset the presenter rehearsal timer.", InputSchema = """{"type":"object","properties":{"action":{"type":"string","enum":["pause","resume","reset"]}},"required":["action"],"additionalProperties":false}""" },
        new() { Name = "present.state", Description = "Read the current presentation state (active slide, build step, blackout, paused, speaker mode, elapsed timer; never speaker notes).", ReadOnly = true },
    ];

    /// <inheritdoc />
    public IReadOnlyList<ArtifactOperation> Operations { get; } =
    [
        new() { Name = "get-deck", Description = "Returns the compiled slide scene, sections, layouts, notes presence, and diagnostics.", ReadOnly = true, Handler = GetDeckAsync },
        new() { Name = "get-slide-source", Description = "Returns the exact Markdown source slice and 1-based line numbers for a single slide.", ReadOnly = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"}},"required":["slideId"],"additionalProperties":false}""", Handler = GetSlideSourceAsync },
        new() { Name = "set-slide-source", Description = "Replaces a single slide's Markdown source span with SHA-256 guard and exact undo.", Staged = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"markdown":{"type":"string"},"expectedSpanSha256":{"type":["string","null"]}},"required":["slideId","markdown"],"additionalProperties":false}""", Handler = SetSlideSourceAsync },
        new() { Name = "inspect", Description = "Returns inspector metadata for the selected slide (or deck master) including available layouts and themes.", ReadOnly = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"selection":{"type":"array","items":{"type":"string"}}},"additionalProperties":false}""", Handler = InspectAsync },
        new() { Name = "check-deck", Description = "Runs structural, syntax, unmapped-slot, and asset lint checks on the deck.", ReadOnly = true, InputSchema = """{"type":"object","properties":{"measureOverflow":{"type":"boolean","description":"Measure rendered slide canvas overflow in headless Chromium (default true)."}},"additionalProperties":false}""", Handler = CheckDeckAsync },
        new() { Name = "render-previews", Description = "Renders compiled slides to PNG images and labeled grid contact-sheet PNGs in a temporary directory for visual verification without modifying the deck.", ReadOnly = true, InputSchema = """{"type":"object","properties":{"slides":{"type":"array","items":{"type":"string"},"description":"Optional subset of slide IDs to render (default: all slides)."},"contactSheet":{"type":"boolean","description":"Compose labeled grid contact sheets (default: true)."},"columns":{"type":"integer","minimum":1,"maximum":4,"description":"Columns per contact sheet (default: 3)."},"perSheet":{"type":"integer","minimum":1,"maximum":16,"description":"Slides per contact sheet (default: 9)."},"scale":{"type":"number","minimum":0.25,"maximum":1.0,"description":"Render scale relative to canvas size (default: 0.5 for 960x540 thumbnails; use 1.0 for full 1920x1080)."},"stillMs":{"type":"number","minimum":0,"maximum":60000,"description":"Optional animation/shader seek position in milliseconds."}},"additionalProperties":false}""", Handler = RenderPreviewsAsync },
        new() { Name = "insert-slide", Description = "Inserts a new slide after the specified slideId (or at the end) with a fresh slide ID.", Staged = true, InputSchema = """{"type":"object","properties":{"after":{"type":["string","null"]},"layout":{"type":"string"},"title":{"type":"string"},"section":{"type":"string"},"id":{"type":"string"}},"additionalProperties":false}""", Handler = InsertSlideAsync },
        new() { Name = "duplicate-slides", Description = "Duplicates one or more slides immediately after the last selected slide, minting fresh slide and node IDs.", Staged = true, InputSchema = """{"type":"object","properties":{"ids":{"type":"array","items":{"type":"string"},"minItems":1},"magicPair":{"type":"boolean"}},"required":["ids"],"additionalProperties":false}""", Handler = DuplicateSlidesAsync },
        new() { Name = "move-slides", Description = "Reorders one or more slides in `deck.md` before `before` (or to the end when null), preserving slide IDs.", Staged = true, InputSchema = """{"type":"object","properties":{"ids":{"type":"array","items":{"type":"string"},"minItems":1},"before":{"type":["string","null"]},"section":{"type":["string","null"]}},"required":["ids"],"additionalProperties":false}""", Handler = MoveSlidesAsync },
        new() { Name = "set-slide", Description = "Updates header attributes (`layout`, `section`, `skip`, `transition`, `tone`, `chrome`, `mode`) on a slide.", Staged = true, InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"layout":{"type":["string","null"]},"section":{"type":["string","null"]},"skip":{"type":"boolean"},"transition":{"type":["string","null"]},"tone":{"type":["string","null"]},"chrome":{"type":["string","null"]},"mode":{"type":["string","null"]}},"required":["id"],"additionalProperties":false}""", Handler = SetSlideAsync },
        new() { Name = "change-layout", Description = "Changes a slide's layout recipe while preserving all authored blocks and unmapped `::: slot` containers verbatim.", Staged = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"layout":{"type":"string"}},"required":["slideId","layout"],"additionalProperties":false}""", Handler = ChangeLayoutAsync },
        new() { Name = "delete-slides", Description = "Deletes one or more slides from the deck (and removes orphaned included `slides/*.md` files).", Staged = true, InputSchema = """{"type":"object","properties":{"ids":{"type":"array","items":{"type":"string"},"minItems":1}},"required":["ids"],"additionalProperties":false}""", Handler = DeleteSlidesAsync },
        new() { Name = "extract-slide", Description = "Extracts an inline slide byte-identically into a new `slides/<name>.md` include file.", Staged = true, InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"path":{"type":"string"}},"required":["id"],"additionalProperties":false}""", Handler = ExtractSlideAsync },
        new() { Name = "inline-slide", Description = "Inlines an included `slides/*.md` file back into `deck.md` and removes the child file.", Staged = true, InputSchema = """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""", Handler = InlineSlideAsync },
        new() { Name = "split-deck", Description = "Extracts all inline slides into `slides/<id>.md` include files.", Staged = true, Handler = SplitDeckAsync },
        new() { Name = "merge-deck", Description = "Inlines all included `slides/*.md` files back into `deck.md`.", Staged = true, Handler = MergeDeckAsync },
        new() { Name = "set-notes", Description = "Updates or clears the top-level `::: notes` speaker notes block of a slide.", Staged = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"markdown":{"type":"string"}},"required":["slideId","markdown"],"additionalProperties":false}""", Handler = SetNotesAsync },
        new() { Name = "update-master", Description = "Updates deck frontmatter title, theme, chrome (`header`, `footer`, `logo`, `number`), defaults (`layout`, `transition`, `mode`), or deck fonts (`fontDisplay`, `fontBody`, `fontMono`).", Staged = true, InputSchema = """{"type":"object","properties":{"title":{"type":"string"},"theme":{"type":"string"},"header":{"type":["string","null"]},"footer":{"type":["string","null"]},"logo":{"type":["string","null"]},"number":{"type":"boolean"},"defaultLayout":{"type":"string"},"defaultTransition":{"type":"string"},"defaultMode":{"type":"string"},"fontDisplay":{"type":["string","null"]},"fontBody":{"type":["string","null"]},"fontMono":{"type":["string","null"]}},"additionalProperties":false}""", Handler = UpdateMasterAsync },
        new() { Name = "sync", Description = "Recompiles `deck.md` and included slides into `generated/`.", Staged = true, Handler = SyncAsync },
        // Slice 2 direct content, geometry, style, custom layout, and atomic batch operations.
        new() { Name = "replace-text", Description = "Replaces a node's inner Markdown text span after verifying `beforeHash` and optional `structuralGuard`.", Staged = true, HotApply = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"nodeId":{"type":"string"},"beforeHash":{"type":"string"},"structuralGuard":{"type":["string","null"]},"markdown":{"type":"string"},"text":{"type":"string"}},"required":["slideId","nodeId","beforeHash"],"additionalProperties":false}""", Handler = ReplaceTextAsync },
        new() { Name = "set-cell", Description = "Replaces a single pipe-table cell's Markdown text after verifying `beforeHash`.", Staged = true, HotApply = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"tableId":{"type":"string"},"row":{"type":"integer","minimum":0},"column":{"type":"integer","minimum":0},"beforeHash":{"type":"string"},"structuralGuard":{"type":["string","null"]},"markdown":{"type":"string"},"text":{"type":"string"}},"required":["slideId","tableId","row","column","beforeHash"],"additionalProperties":false}""", Handler = SetCellAsync },
        new() { Name = "set-frames", Description = "Updates geometry, layer, rotation, or motion attributes on one or more `::: frame` containers without touching inner bytes.", Staged = true, HotApply = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"frames":{"type":"array","minItems":1},"items":{"type":"array","minItems":1}},"required":["slideId"],"additionalProperties":false}""", Handler = SetFramesAsync },
        new() { Name = "insert-block", Description = "Inserts a new Markdown content block, frame, media, SVG, math, table, or shader background into a slide.", Staged = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"kind":{"type":"string"},"slot":{"type":["string","null"]},"markdown":{"type":["string","null"]},"src":{"type":["string","null"]},"alt":{"type":["string","null"]},"x":{"type":"number"},"y":{"type":"number"},"w":{"type":"number"},"h":{"type":"number"},"id":{"type":["string","null"]}},"required":["slideId"],"additionalProperties":false}""", Handler = InsertBlockAsync },
        new() { Name = "delete-nodes", Description = "Deletes one or more nodes by ID from a slide.", Staged = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"nodeIds":{"type":"array","items":{"type":"string"},"minItems":1}},"required":["slideId","nodeIds"],"additionalProperties":false}""", Handler = DeleteNodesAsync },
        new() { Name = "promote-to-frame", Description = "Promotes a flow node into an absolute `::: frame` container with x/y/w/h coordinates.", Staged = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"nodeId":{"type":"string"},"x":{"type":"number"},"y":{"type":"number"},"w":{"type":"number"},"h":{"type":"number"},"layer":{"type":"integer"}},"required":["slideId","nodeId"],"additionalProperties":false}""", Handler = PromoteToFrameAsync },
        new() { Name = "return-to-flow", Description = "Unwraps an absolute `::: frame` container back into flow content.", Staged = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"nodeId":{"type":"string"}},"required":["slideId","nodeId"],"additionalProperties":false}""", Handler = ReturnToFlowAsync },
        new() { Name = "set-node-style", Description = "Sets or resets scoped CSS style overrides for a node inside `deck.css`.", Staged = true, HotApply = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"nodeId":{"type":"string"},"styles":{"type":["object","null"]}},"required":["slideId","nodeId"],"additionalProperties":false}""", Handler = SetNodeStyleAsync },
        new() { Name = "save-layout", Description = "Saves a reusable custom layout variant (recipe, tone, chrome only — never sample content or notes) into `deck.md` frontmatter.", Staged = true, InputSchema = """{"type":"object","properties":{"name":{"type":"string"},"recipe":{"type":"string"},"tone":{"type":["string","null"]},"chrome":{"type":["string","null"]}},"required":["name","recipe"],"additionalProperties":false}""", Handler = SaveLayoutAsync },
        new() { Name = "apply-edits", Description = "Executes a batch of slide edit operations atomically with optional `dryRun` preview.", Staged = true, InputSchema = """{"type":"object","properties":{"actions":{"type":"array","minItems":1,"items":{"type":"object","properties":{"operation":{"type":"string"},"input":{"type":["object","null"]}},"required":["operation"]}},"dryRun":{"type":"boolean"}},"required":["actions"],"additionalProperties":false}""", Handler = ApplyEditsAsync },
        new() { Name = "patch-span", Description = "Applies a guarded byte-exact source span replacement (used for exact Undo/Redo of block inserts, deletions, and frame promotions).", Staged = true, InputSchema = """{"type":"object","properties":{"sourceFile":{"type":"string"},"byteOffset":{"type":"integer","minimum":0},"deleteLength":{"type":"integer","minimum":0},"expectedSpanSha256":{"type":"string"},"replacementBase64":{"type":"string"},"label":{"type":["string","null"]}},"required":["sourceFile","byteOffset","deleteLength","expectedSpanSha256","replacementBase64"],"additionalProperties":false}""", Handler = PatchSpanAsync },
        new() { Name = "restore-sources", Description = "Restores `deck.md` and `slides/*.md` files to recorded bytes when they still hold the bytes the edit left (the exact Undo/Redo of deleting, moving, splitting or merging slides and of deck settings).", Staged = true, InputSchema = """{"type":"object","properties":{"files":{"type":"array","minItems":1,"items":{"type":"object","properties":{"path":{"type":"string"},"expectedSha256":{"type":["string","null"]},"contentBase64":{"type":["string","null"]}},"required":["path"]}},"label":{"type":"string"}},"required":["files"],"additionalProperties":false}""", Handler = RestoreSourcesAsync },
        // Slice 3 theme detach & export preflight operations.
        new() { Name = "detach-theme-keeping-look", Description = "Snapshots used redistributable styles and assets from `inputs/theme/` into `deck.css` and `assets/theme/` and atomically detaches the `theme` slot.", Staged = true, Handler = DetachThemeKeepingLookAsync },
        new() { Name = "preview-export", Description = "Returns preflight export loss diagnostics for a format and options without writing any file.", ReadOnly = true, InputSchema = """{"type":"object","properties":{"format":{"type":"string"},"includeReview":{"type":"boolean"},"options":{"type":["object","null"]}},"required":["format"],"additionalProperties":false}""", Handler = PreviewExportOpAsync },
        // Slice 4 motion, shader & Magic Move operations.
        new() { Name = "set-motion", Description = "Updates motion attributes (`enter`, `step`, `delay`, `duration`, `match`, `still`) or shader background parameters (`preset`, `image`, `poster`, `speed`, `intensity`, `opacity`) on a container node.", Staged = true, HotApply = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"},"nodeId":{"type":"string"},"enter":{"type":["string","null"]},"step":{"type":["integer","null"]},"delay":{"type":["string","null"]},"duration":{"type":["string","null"]},"match":{"type":["string","null"]},"stillMs":{"type":["number","null"]},"preset":{"type":["string","null"]},"image":{"type":["string","null"]},"poster":{"type":["string","null"]},"speed":{"type":["number","null"]},"intensity":{"type":["number","null"]},"opacity":{"type":["number","null"]}},"required":["slideId","nodeId"],"additionalProperties":false}""", Handler = SetMotionAsync },
        new() { Name = "duplicate-for-magic-move", Description = "Duplicates a slide with `transition=\"magic\"` and assigns matching `match` keys on shared frames for Magic Move / PPTX Morph.", Staged = true, InputSchema = """{"type":"object","properties":{"slideId":{"type":"string"}},"required":["slideId"],"additionalProperties":false}""", Handler = DuplicateForMagicMoveAsync },
        // Slice 5 opt-in spatial storyboard operations.
        new() { Name = "save-storyboard", Description = "Persists opt-in Board spatial coordinates into `storyboard.yaml` without mutating `deck.md` presentation order.", Staged = true, HotApply = true, InputSchema = """{"type":"object","properties":{"positions":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"x":{"type":"number"},"y":{"type":"number"}},"required":["id","x","y"],"additionalProperties":false}},"replaceAll":{"type":"boolean"},"removeFile":{"type":"boolean"}},"additionalProperties":false}""", Handler = SaveStoryboardAsync },
        new() { Name = "apply-storyboard-order", Description = "Previews (`dryRun: true`) or applies an explicit slide sequence from the spatial storyboard to `deck.md`.", Staged = true, InputSchema = """{"type":"object","properties":{"orderedIds":{"type":"array","items":{"type":"string"},"minItems":1},"dryRun":{"type":"boolean"}},"required":["orderedIds"],"additionalProperties":false}""", Handler = ApplyStoryboardOrderAsync },
    ];

    /// <inheritdoc />
    public ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var title = GetString(context.Input, "title") ?? context.Manifest.Card?.Title ?? "Untitled Deck";
        var mode = GetString(context.Input, "mode") ?? "starter";
        var layoutMode = GetString(context.Input, "layoutMode") ?? "single-file";
        var theme = GetString(context.Input, "theme") ?? "editorial-dark";
        var themeDef = SlideThemes.Resolve(theme);

        var deckMd = mode == "blank"
            ? BuildBlankDeckMarkdown(title, themeDef)
            : BuildStarterDeckMarkdown(title, themeDef);

        File.WriteAllText(ArtifactPath.Combine(context.Folder, SlidesMarkdownParser.RootFileName), deckMd, Utf8);

        if (string.Equals(layoutMode, "multi-file", StringComparison.OrdinalIgnoreCase))
        {
            var ast = SlidesMarkdownParser.Parse(context.Folder);
            foreach (var seg in ast.Segments.ToList())
            {
                var current = SlidesMarkdownParser.Parse(context.Folder);
                var patch = SlidesSourcePatcher.ExtractSlide(current, seg.SlideId, $"slides/{seg.SlideId}.md");
                ApplyPatchToFolder(context.Folder, patch);
            }
        }

        SlidesCompiler.Compile(context.Folder, writeOutputs: true);

        var updatedManifest = context.Manifest with
        {
            Entry = SlidesCompiler.GeneratedIndexDocument,
            Card = (context.Manifest.Card ?? new ArtifactCard { Title = title }) with
            {
                Title = context.Manifest.Card?.Title ?? title,
                Description = context.Manifest.Card?.Description ?? "Markdown-first presentation deck.",
            },
        };
        return new(updatedManifest);
    }

    /// <inheritdoc />
    public ValueTask<bool> EnsureGeneratedAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(ArtifactPath.Combine(context.Folder, SlidesCompiler.GeneratedIndexDocument))
            && File.Exists(ArtifactPath.Combine(context.Folder, "generated/board.json"))
            && File.Exists(ArtifactPath.Combine(context.Folder, "generated/build.json")))
        {
            return new(false);
        }

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        return new(compiled.WrittenFiles.Count > 0);
    }

    /// <inheritdoc />
    public ValueTask OnInputsChangedAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
        {
            throw new ArtifactOperationException(
                "slides.fatalCompileError",
                $"Cannot apply input change while deck has fatal source errors: {compiled.Diagnostics[0].Message}");
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        return new(compiled.Diagnostics);
    }

    /// <inheritdoc />
    public ValueTask<string?> DescribeAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        var scene = compiled.Scene;
        var sb = new StringBuilder();
        sb.Append("## Slides Deck: ").Append(scene.Title).Append('\n');
        sb.Append("- **Canvas:** ").Append(scene.CanvasWidth).Append('×').Append(scene.CanvasHeight)
          .Append(" · **Theme:** `").Append(scene.ThemeId)
          .Append("` · **Slides:** ").Append(scene.Slides.Count)
          .Append(" (").Append(scene.Slides.Count(static s => !s.Skipped)).Append(" visible)\n");
        if (scene.Slides.Count > 0)
        {
            sb.Append("\n| # | ID | Layout | Section | Title | Notes |\n| -: | --- | --- | --- | --- | :-: |\n");
            for (var i = 0; i < scene.Slides.Count; i++)
            {
                var s = scene.Slides[i];
                sb.Append("| ").Append(i + 1)
                  .Append(" | `").Append(s.Id).Append("` | `").Append(s.Layout).Append("` | ")
                  .Append(s.Section ?? "—").Append(" | ")
                  .Append(s.Title.Replace("|", "\\|", StringComparison.Ordinal))
                  .Append(s.Skipped ? " *(skipped)*" : "")
                  .Append(" | ").Append(s.HasNotes ? "Yes" : "—").Append(" |\n");
            }
        }

        if (compiled.Diagnostics.Count > 0)
        {
            sb.Append("\n**Diagnostics:** ").Append(compiled.Diagnostics.Count).Append('\n');
            foreach (var d in compiled.Diagnostics.Take(5))
                sb.Append("- `").Append(d.Code).Append("`: ").Append(d.Message).Append('\n');
        }

        return new(sb.ToString());
    }

    private static ValueTask<ArtifactOperationResult> GetDeckAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(compiled.Scene, SlidesCompileJsonContext.Default.SlidesScene);
        using var doc = JsonDocument.Parse(bytes);
        return new(new ArtifactOperationResult { Output = doc.RootElement.Clone(), Diagnostics = compiled.Diagnostics });
    }

    private static ValueTask<ArtifactOperationResult> InspectAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        var scene = compiled.Scene;
        var slideId = GetString(context.Input, "slideId");
        if (string.IsNullOrWhiteSpace(slideId) && context.Input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("selection", out var sel) && sel.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sel.EnumerateArray())
            {
                var raw = item.GetString();
                if (raw is not null && raw.StartsWith("board:", StringComparison.Ordinal))
                {
                    slideId = raw[6..];
                    break;
                }
            }
        }

        var slide = !string.IsNullOrWhiteSpace(slideId)
            ? scene.Slides.FirstOrDefault(s => string.Equals(s.Id, slideId, StringComparison.Ordinal))
            : scene.Slides.FirstOrDefault();

        var resolvedTheme = SlideThemes.Resolve(scene.ThemeId);
        var (effectiveDisplay, effectiveBody, effectiveMono) = SlidesThemeBinding.ResolveEffectiveFonts(
            context.Folder,
            resolvedTheme,
            scene.Defaults.Mode,
            compiled.Ast.Frontmatter.Fonts);
        var payload = new JsonObject
        {
            ["title"] = scene.Title,
            ["themeId"] = scene.ThemeId,
            ["canvasWidth"] = scene.CanvasWidth,
            ["canvasHeight"] = scene.CanvasHeight,
            ["slideCount"] = scene.Slides.Count,
            ["defaultLayout"] = scene.Defaults.Layout,
            ["defaultTransition"] = scene.Defaults.Transition,
            ["defaultMode"] = scene.Defaults.Mode,
            ["header"] = scene.Chrome.Header,
            ["footer"] = scene.Chrome.Footer,
            ["logo"] = scene.Chrome.Logo,
            ["number"] = scene.Chrome.Number,
            // The layouts a slide can take: the built-in recipes, then the ones the deck saved under `layouts:`.
            ["availableLayouts"] = new JsonArray(SlideLayoutRecipes.AllIds
                .Concat(compiled.Ast.Frontmatter.Layouts.Keys.Where(static name => !SlideLayoutRecipes.AllIds.Contains(name, StringComparer.OrdinalIgnoreCase)))
                .Select(static id => (JsonNode)id).ToArray()),
            ["themeBound"] = SlidesMarkdownParser.IsLinkFreeRelativePath(context.Folder, "inputs/theme/tokens.css", out _)
                || SlidesMarkdownParser.IsLinkFreeRelativePath(context.Folder, "inputs/theme/slides.css", out _),
            ["availableThemes"] = new JsonArray(SlideThemes.AllIds.Select(static id => (JsonNode)id).ToArray()),
            ["fontDisplay"] = compiled.Ast.Frontmatter.Fonts?.Display,
            ["fontBody"] = compiled.Ast.Frontmatter.Fonts?.Body,
            ["fontMono"] = compiled.Ast.Frontmatter.Fonts?.Mono,
            ["effectiveFontDisplay"] = effectiveDisplay,
            ["effectiveFontBody"] = effectiveBody,
            ["effectiveFontMono"] = effectiveMono,
            ["localFonts"] = new JsonArray(ArtifactFontCss.ListFontFamilies(context.Folder).Select(static f => (JsonNode)f).ToArray()),
        };

        if (slide is not null)
        {
            var seg = compiled.Ast.Segments.FirstOrDefault(s => string.Equals(s.SlideId, slide.Id, StringComparison.Ordinal));
            payload["slide"] = new JsonObject
            {
                ["id"] = slide.Id,
                ["index"] = slide.Index,
                ["title"] = slide.Title,
                ["layout"] = slide.Layout,
                ["recipe"] = slide.Recipe,
                ["section"] = slide.Section,
                ["skipped"] = slide.Skipped,
                ["transition"] = slide.Transition,
                ["tone"] = slide.Tone,
                ["mode"] = slide.Mode,
                ["sourceFile"] = slide.SourceFile,
                ["startLine"] = seg is not null && compiled.Ast.SourceFiles.TryGetValue(seg.SourceFile, out var segSrcBytes) ? ComputeStartLine(segSrcBytes, seg.ContentSpan.ByteOffset, seg.ContentSpan.ByteLength) : 1,
                ["isIncluded"] = slide.IsIncluded,
                ["hasNotes"] = slide.HasNotes,
                ["notesMarkdown"] = slide.NotesMarkdown ?? string.Empty,
                ["unmappedSlots"] = new JsonArray(slide.UnmappedSlots.Select(static u => (JsonNode)u).ToArray()),
                ["nodes"] = seg is not null ? BuildInspectNodesArray(seg.Nodes) : new JsonArray(),
            };
        }

        using var doc = JsonDocument.Parse(payload.ToJsonString());
        return new(new ArtifactOperationResult { Output = doc.RootElement.Clone(), Diagnostics = compiled.Diagnostics });
    }

    private static async ValueTask<ArtifactOperationResult> CheckDeckAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        var diagnostics = new List<ArtifactProblem>(compiled.Diagnostics);
        var measureOverflow = GetBool(context.Input, "measureOverflow") ?? true;
        var overflowChecked = false;
        var overflowCount = 0;

        if (measureOverflow && compiled.Ast.Segments.Count > 0)
        {
            if (!CodeAlta.Browser.Tools.PageLayoutExtractor.IsAvailable)
            {
                diagnostics.Add(new ArtifactProblem(
                    "slides.chromiumAbsent",
                    "Local Chromium browser was not found; slide canvas overflow measurement was skipped.",
                    "deck.md"));
            }
            else if (compiled.CompiledFiles is { } files)
            {
                overflowChecked = true;
                var width = compiled.Scene.CanvasWidth;
                var height = compiled.Scene.CanvasHeight;
                var segments = new List<SlideSegmentAst>(compiled.Ast.Segments.Count);
                var docs = new List<ReadOnlyMemory<byte>>(compiled.Ast.Segments.Count);
                foreach (var seg in compiled.Ast.Segments)
                {
                    var relHtml = $"generated/slides/{seg.SlideId}.html";
                    if (!files.TryGetValue(relHtml, out var htmlBytes)) continue;
                    var (bundled, _, _) = SlidesHtmlBundler.BundleHtmlText(context.Folder, relHtml, Utf8.GetString(htmlBytes));
                    segments.Add(seg);
                    docs.Add(bundled);
                }

                if (docs.Count > 0)
                {
                    try
                    {
                        var measurements = await CodeAlta.Browser.Tools.PageLayoutExtractor.MeasureOverflowBatchAsync(
                            docs, width, height, ct, maxConcurrency: 4).ConfigureAwait(false);
                        for (var i = 0; i < Math.Min(segments.Count, measurements.Count); i++)
                        {
                            var m = measurements[i];
                            if (m.OverflowBottomPx > 2 || m.OverflowRightPx > 2)
                            {
                                var axes = new List<string>(2);
                                if (m.OverflowBottomPx > 2) axes.Add($"bottom by {(int)Math.Round(m.OverflowBottomPx)} px");
                                if (m.OverflowRightPx > 2) axes.Add($"right by {(int)Math.Round(m.OverflowRightPx)} px");
                                diagnostics.Add(new ArtifactProblem(
                                    "slides.contentOverflow",
                                    $"Slide `{segments[i].SlideId}` content overflows the {width}x{height} canvas ({string.Join(", ", axes)}). Split the slide or reduce content so nothing is clipped.",
                                    segments[i].SourceFile));
                                overflowCount++;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        // Non-fatal browser measurement failure does not block structural deck linting.
                    }
                }
            }
        }

        var issues = new JsonArray();
        foreach (var d in diagnostics)
        {
            issues.Add((JsonNode)new JsonObject
            {
                ["code"] = d.Code,
                ["severity"] = d.Severity.ToString().ToLowerInvariant(),
                ["message"] = d.Message,
                ["path"] = d.Path,
            });
        }

        var payload = new JsonObject
        {
            ["ok"] = diagnostics.Count == 0,
            ["slideCount"] = compiled.Scene.Slides.Count,
            ["diagnosticCount"] = diagnostics.Count,
            ["overflowChecked"] = overflowChecked,
            ["overflowCount"] = overflowCount,
            ["issues"] = issues,
        };
        using var doc = JsonDocument.Parse(payload.ToJsonString());
        return new ArtifactOperationResult { Output = doc.RootElement.Clone(), Diagnostics = diagnostics };
    }

    private static async ValueTask<ArtifactOperationResult> RenderPreviewsAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        if (!CodeAlta.Browser.Tools.PageLayoutExtractor.IsAvailable)
        {
            throw new ArtifactOperationException(
                "slides.chromiumAbsent",
                "No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer to render slide previews.");
        }

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
        {
            throw new ArtifactOperationException(
                "slides.fatalCompileError",
                $"Cannot render slide previews while the deck has fatal source errors: {compiled.Diagnostics[0].Message}");
        }

        var files = compiled.CompiledFiles ?? new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var requestedIds = GetStringArray(context.Input, "slides");
        var selectedModels = new List<CompiledSlideModel>();
        if (requestedIds.Count > 0)
        {
            var byId = compiled.Scene.Slides.ToDictionary(static s => s.Id, StringComparer.Ordinal);
            foreach (var id in requestedIds)
            {
                if (!byId.TryGetValue(id, out var found))
                    throw new ArtifactOperationException("slides.notFound", $"Slide `{id}` was not found.");
                selectedModels.Add(found);
            }
        }
        else
        {
            selectedModels.AddRange(compiled.Scene.Slides);
        }

        var buildContactSheets = GetBool(context.Input, "contactSheet") ?? true;
        var columns = Math.Clamp(GetInt(context.Input, "columns") ?? 3, 1, 4);
        var perSheet = Math.Clamp(GetInt(context.Input, "perSheet") ?? 9, 1, 16);
        var scale = Math.Clamp(GetDouble(context.Input, "scale") ?? 0.5, 0.25, 1.0);
        var stillMs = GetDouble(context.Input, "stillMs");

        var inputs = new List<CodeAlta.Browser.Tools.SlidePreviewDocument>(selectedModels.Count);
        foreach (var model in selectedModels)
        {
            if (!files.TryGetValue(model.HtmlFile, out var htmlBytes)) continue;
            var (bundled, _, _) = SlidesHtmlBundler.BundleHtmlText(context.Folder, model.HtmlFile, Utf8.GetString(htmlBytes));
            inputs.Add(new CodeAlta.Browser.Tools.SlidePreviewDocument(model.Id, model.Index, model.Title, bundled));
        }

        var batch = await CodeAlta.Browser.Tools.PageLayoutExtractor.RenderSlidePreviewsBatchAsync(
            inputs,
            new CodeAlta.Browser.Tools.SlidePreviewRenderOptions
            {
                ViewportWidth = compiled.Scene.CanvasWidth,
                ViewportHeight = compiled.Scene.CanvasHeight,
                Scale = scale,
                StillTimeMilliseconds = stillMs,
                BuildContactSheets = buildContactSheets,
                Columns = columns,
                PerSheet = perSheet,
                MaxConcurrency = 4,
            },
            ct).ConfigureAwait(false);

        var deckSlug = Regex.Replace(Path.GetFileName(context.Folder), @"[^A-Za-z0-9_-]+", "-").Trim('-');
        if (string.IsNullOrEmpty(deckSlug)) deckSlug = "deck";
        if (deckSlug.Length > 28) deckSlug = deckSlug[..28];
        var outDir = Path.Combine(Path.GetTempPath(), "codealta-slide-previews", $"{deckSlug}-{Guid.NewGuid():N}"[..(deckSlug.Length + 9)]);
        Directory.CreateDirectory(outDir);

        var slidesJson = new JsonArray();
        var renderedCount = 0;
        for (var i = 0; i < inputs.Count; i++)
        {
            var item = inputs[i];
            var png = i < batch.SlidePngs.Count ? batch.SlidePngs[i] : null;
            string? pngPath = null;
            if (png is { Length: > 0 })
            {
                var fileName = $"{(item.Index + 1).ToString("D2", CultureInfo.InvariantCulture)}-{item.Id}.png";
                pngPath = Path.Combine(outDir, fileName);
                await File.WriteAllBytesAsync(pngPath, png, ct).ConfigureAwait(false);
                renderedCount++;
            }

            slidesJson.Add((JsonNode)new JsonObject
            {
                ["index"] = item.Index + 1,
                ["id"] = item.Id,
                ["title"] = item.Title,
                ["path"] = pngPath,
            });
        }

        var sheetsJson = new JsonArray();
        foreach (var sheet in batch.ContactSheets)
        {
            var sheetPath = Path.Combine(outDir, $"sheet-{sheet.Index.ToString("D2", CultureInfo.InvariantCulture)}.png");
            await File.WriteAllBytesAsync(sheetPath, sheet.PngBytes, ct).ConfigureAwait(false);
            sheetsJson.Add((JsonNode)new JsonObject
            {
                ["index"] = sheet.Index,
                ["path"] = sheetPath,
                ["slideIds"] = new JsonArray(sheet.SlideIds.Select(static id => (JsonNode)id).ToArray()),
            });
        }

        var payload = new JsonObject
        {
            ["outDir"] = outDir,
            ["slideCount"] = compiled.Scene.Slides.Count,
            ["renderedCount"] = renderedCount,
            ["sheets"] = sheetsJson,
            ["slides"] = slidesJson,
        };
        using var doc = JsonDocument.Parse(payload.ToJsonString());
        return new ArtifactOperationResult { Output = doc.RootElement.Clone(), Diagnostics = compiled.Diagnostics };
    }

    private static ValueTask<ArtifactOperationResult> InsertSlideAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var afterId = GetString(context.Input, "after");
        var layout = RequireKnownLayout(ast, GetString(context.Input, "layout")) ?? ast.Frontmatter.Defaults.Layout;
        var title = SingleLine(GetString(context.Input, "title")) is { Length: > 0 } givenTitle ? givenTitle : "New Slide";
        var section = GetString(context.Input, "section");
        var requestedId = GetString(context.Input, "id");

        var existingIds = new HashSet<string>(ast.Segments.Select(static s => s.SlideId), StringComparer.OrdinalIgnoreCase);
        var newId = !string.IsNullOrWhiteSpace(requestedId) && SlidesMarkdownParser.SlideIdRegex().IsMatch(requestedId) && !existingIds.Contains(requestedId)
            ? requestedId
            : MintUniqueSlideId(existingIds, "slide");

        var headerAttrs = new StringBuilder("<!-- slide id=\"").Append(newId).Append("\" layout=\"").Append(layout).Append('"');
        if (!string.IsNullOrWhiteSpace(section)) headerAttrs.Append(" section=\"").Append(HeaderText(section)).Append('"');
        headerAttrs.Append(" -->");

        var eol = ast.DefaultLineEnding;
        var newSegmentRaw = $"{headerAttrs}{eol}# {title}{eol}{eol}Add your key points here.{eol}";

        // Byte-exact splice into deck.md so every untouched slide preserves exact bytes, indentation, and mixed EOL.
        var rootBytes = ast.SourceFiles[ast.RootFile];
        int insertIndex;
        int insertOffset;
        byte[] splicePayload;
        if (ast.Segments.Count == 0)
        {
            insertIndex = 0;
            insertOffset = rootBytes.Length;
            splicePayload = Utf8.GetBytes($"{eol}{newSegmentRaw}");
        }
        else if (!string.IsNullOrWhiteSpace(afterId))
        {
            var idx = FindSegmentIndex(ast, afterId);
            insertIndex = idx + 1;
            var seg = ast.Segments[idx];
            insertOffset = seg.RootDirectiveSpan.ByteOffset + seg.RootDirectiveSpan.ByteLength;
            var prefix = insertOffset > 0 && rootBytes[insertOffset - 1] == (byte)'\n' ? eol : eol + eol;
            splicePayload = Utf8.GetBytes($"{prefix}---{eol}{eol}{newSegmentRaw}{eol}");
        }
        else
        {
            insertIndex = ast.Segments.Count;
            insertOffset = rootBytes.Length;
            var prefix = insertOffset > 0 && rootBytes[insertOffset - 1] == (byte)'\n' ? eol : eol + eol;
            splicePayload = Utf8.GetBytes($"{prefix}---{eol}{eol}{newSegmentRaw}");
        }

        var updatedRoot = SlidesSourcePatcher.SpliceBytes(rootBytes, insertOffset, 0, splicePayload);
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, ast.RootFile), updatedRoot);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { SlidesMarkdownParser.RootFileName };
        changed.AddRange(compiled.WrittenFiles);

        var undoJson = new JsonObject { ["ids"] = new JsonArray(newId) };
        using var undoDoc = JsonDocument.Parse(undoJson.ToJsonString());
        using var outDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = newId, ["index"] = insertIndex }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = new ArtifactUndoOperation("delete-slides", undoDoc.RootElement.Clone(), $"Insert {newId}"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> DuplicateSlidesAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var ids = GetStringArray(context.Input, "ids");
        if (ids.Count == 0) throw new ArtifactOperationException("slides.invalidInput", "At least one slide id is required.");

        var indices = ids.Select(id => FindSegmentIndex(ast, id)).Distinct().OrderBy(static i => i).ToList();
        var existingIds = new HashSet<string>(ast.Segments.Select(static s => s.SlideId), StringComparer.OrdinalIgnoreCase);
        var eol = ast.DefaultLineEnding;
        var newIds = new List<string>(indices.Count);
        var insertedChunks = new StringBuilder();

        foreach (var idx in indices)
        {
            var seg = ast.Segments[idx];
            var srcBytes = ast.SourceFiles[seg.SourceFile];
            var rawText = Encoding.UTF8.GetString(srcBytes, seg.ContentSpan.ByteOffset, seg.ContentSpan.ByteLength).Trim();
            var freshId = MintUniqueSlideId(existingIds, seg.SlideId + "-copy");
            existingIds.Add(freshId);
            var rewritten = RewriteSlideIdAndFreshNodeIds(rawText, freshId, eol);
            insertedChunks.Append(eol).Append("---").Append(eol).Append(eol).Append(rewritten).Append(eol);
            newIds.Add(freshId);
        }

        var lastSeg = ast.Segments[indices[^1]];
        var rootBytes = ast.SourceFiles[ast.RootFile];
        var insertOffset = lastSeg.RootDirectiveSpan.ByteOffset + lastSeg.RootDirectiveSpan.ByteLength;
        var leadingSep = insertOffset >= 2 && rootBytes[insertOffset - 1] == (byte)'\n' && (rootBytes[insertOffset - 2] == (byte)'\n' || (insertOffset >= 3 && rootBytes[insertOffset - 2] == (byte)'\r' && rootBytes[insertOffset - 3] == (byte)'\n'))
            ? string.Empty
            : insertOffset >= 1 && rootBytes[insertOffset - 1] == (byte)'\n'
                ? eol
                : eol + eol;
        var trailingPadding = insertOffset < rootBytes.Length ? eol : string.Empty;
        var updatedRoot = SlidesSourcePatcher.SpliceBytes(rootBytes, insertOffset, 0, Utf8.GetBytes(leadingSep + insertedChunks.ToString().TrimStart('\r', '\n') + trailingPadding));
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, ast.RootFile), updatedRoot);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { SlidesMarkdownParser.RootFileName };
        changed.AddRange(compiled.WrittenFiles);

        var undoJson = new JsonObject { ["ids"] = new JsonArray(newIds.Select(static id => (JsonNode)id).ToArray()) };
        using var undoDoc = JsonDocument.Parse(undoJson.ToJsonString());
        using var outDoc = JsonDocument.Parse(new JsonObject { ["createdIds"] = new JsonArray(newIds.Select(static id => (JsonNode)id).ToArray()) }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = new ArtifactUndoOperation("delete-slides", undoDoc.RootElement.Clone(), "Duplicate slide(s)"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> MoveSlidesAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var ids = GetStringArray(context.Input, "ids");
        if (ids.Count == 0) throw new ArtifactOperationException("slides.invalidInput", "At least one slide id is required.");
        var beforeId = GetString(context.Input, "before");

        var movingSet = new HashSet<string>(ids, StringComparer.Ordinal);
        foreach (var id in ids) _ = FindSegmentIndex(ast, id);
        if (!string.IsNullOrWhiteSpace(beforeId) && !movingSet.Contains(beforeId))
            _ = FindSegmentIndex(ast, beforeId);

        var entries = ExtractRootSegmentEntries(ast);
        var paired = ast.Segments.Select((s, i) => (s.SlideId, Entry: entries[i])).ToList();
        var moving = paired.Where(p => movingSet.Contains(p.SlideId)).ToList();
        var remaining = paired.Where(p => !movingSet.Contains(p.SlideId)).ToList();

        var targetIdx = string.IsNullOrWhiteSpace(beforeId)
            ? remaining.Count
            : remaining.FindIndex(p => string.Equals(p.SlideId, beforeId, StringComparison.Ordinal));
        if (targetIdx < 0) targetIdx = remaining.Count;

        remaining.InsertRange(targetIdx, moving);
        if (remaining.Select(static p => p.SlideId).SequenceEqual(paired.Select(static p => p.SlideId), StringComparer.Ordinal))
            return new(new ArtifactOperationResult { Changed = [], Diagnostics = ast.Diagnostics });

        var before = SnapshotSources(ast);
        WriteRootFromEntries(context.Folder, ast, remaining.Select(static p => p.Entry).ToList());

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { SlidesMarkdownParser.RootFileName };
        changed.AddRange(compiled.WrittenFiles);

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Undo = CreateRestoreSourcesUndo(before, compiled.Ast.SourceFiles, ids.Count == 1 ? $"Move {ids[0]}" : $"Move {ids.Count} slides"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> SetSlideAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var id = GetString(context.Input, "id") ?? throw new ArtifactOperationException("slides.invalidInput", "`id` is required.");
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        var seg = ast.Segments[FindSegmentIndex(ast, id)];

        var updated = new SlideHeaderAttrs(
            Id: seg.SlideId,
            Layout: HasProperty(context.Input, "layout") ? RequireKnownLayout(ast, GetString(context.Input, "layout")) : seg.Header.Layout,
            Section: HasProperty(context.Input, "section") ? GetString(context.Input, "section") : seg.Header.Section,
            Skip: HasProperty(context.Input, "skip") ? (GetBool(context.Input, "skip") ?? seg.Header.Skip) : seg.Header.Skip,
            Transition: HasProperty(context.Input, "transition") ? RequireOneOf("transition", GetString(context.Input, "transition"), SlideTransitions) : seg.Header.Transition,
            Tone: HasProperty(context.Input, "tone") ? RequireOneOf("tone", GetString(context.Input, "tone"), SlideTones) : seg.Header.Tone,
            Chrome: HasProperty(context.Input, "chrome") ? RequireOneOf("chrome", GetString(context.Input, "chrome"), SlideChromeModes) : seg.Header.Chrome,
            Mode: HasProperty(context.Input, "mode") ? RequireOneOf("mode", GetString(context.Input, "mode"), SlideModes) : seg.Header.Mode);

        var writtenSource = WriteUpdatedSlideHeader(context.Folder, ast, seg, updated);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { writtenSource };
        changed.AddRange(compiled.WrittenFiles);

        var undoObj = new JsonObject
        {
            ["id"] = seg.SlideId,
            ["layout"] = seg.Header.Layout,
            ["section"] = seg.Header.Section,
            ["skip"] = seg.Header.Skip,
            ["transition"] = seg.Header.Transition,
            ["tone"] = seg.Header.Tone,
            ["chrome"] = seg.Header.Chrome,
            ["mode"] = seg.Header.Mode,
        };
        using var undoDoc = JsonDocument.Parse(undoObj.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Undo = new ArtifactUndoOperation("set-slide", undoDoc.RootElement.Clone(), $"Update {seg.SlideId}"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> ChangeLayoutAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var slideId = GetString(context.Input, "slideId") ?? throw new ArtifactOperationException("slides.invalidInput", "`slideId` is required.");
        var requestedLayout = GetString(context.Input, "layout") ?? throw new ArtifactOperationException("slides.invalidInput", "`layout` is required.");
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        var seg = ast.Segments[FindSegmentIndex(ast, slideId)];
        var layout = RequireKnownLayout(ast, requestedLayout)!;

        var updated = seg.Header with { Id = seg.SlideId, Layout = layout };
        var writtenSource = WriteUpdatedSlideHeader(context.Folder, ast, seg, updated);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { writtenSource };
        changed.AddRange(compiled.WrittenFiles);

        var prevLayout = seg.Header.Layout ?? ast.Frontmatter.Defaults.Layout;
        using var undoDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = slideId, ["layout"] = prevLayout }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Undo = new ArtifactUndoOperation("change-layout", undoDoc.RootElement.Clone(), $"Layout -> {layout}"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> DeleteSlidesAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var ids = GetStringArray(context.Input, "ids");
        if (ids.Count == 0) throw new ArtifactOperationException("slides.invalidInput", "At least one slide id is required.");

        var toDelete = new HashSet<string>(ids, StringComparer.Ordinal);
        foreach (var id in ids) _ = FindSegmentIndex(ast, id);
        if (toDelete.Count >= ast.Segments.Count)
            throw new ArtifactOperationException("slides.cannotDeleteLast", "A deck must keep at least one slide.");

        // Byte-exact removal from highest offset downward so untouched slides preserve every byte and mixed EOL.
        var before = SnapshotSources(ast);
        var rootBytes = ast.SourceFiles[ast.RootFile];
        var removedFiles = new List<string>();
        var deletingIndices = Enumerable.Range(0, ast.Segments.Count).Where(i => toDelete.Contains(ast.Segments[i].SlideId)).ToList();

        for (var k = deletingIndices.Count - 1; k >= 0; k--)
        {
            var idx = deletingIndices[k];
            var seg = ast.Segments[idx];
            if (seg.IsIncluded)
            {
                var full = ArtifactPath.Combine(context.Folder, seg.SourceFile);
                if (File.Exists(full)) File.Delete(full);
                removedFiles.Add(seg.SourceFile);
            }

            int startByte;
            int endByte;
            if (seg.LeadingDelimiterSpan is { } delim)
            {
                startByte = delim.ByteOffset;
                endByte = seg.RootDirectiveSpan.ByteOffset + seg.RootDirectiveSpan.ByteLength;
            }
            else if (idx + 1 < ast.Segments.Count && ast.Segments[idx + 1].LeadingDelimiterSpan is { } nextDelim)
            {
                startByte = seg.RootDirectiveSpan.ByteOffset;
                endByte = nextDelim.ByteOffset + nextDelim.ByteLength;
            }
            else
            {
                startByte = seg.RootDirectiveSpan.ByteOffset;
                endByte = seg.RootDirectiveSpan.ByteOffset + seg.RootDirectiveSpan.ByteLength;
            }

            rootBytes = SlidesSourcePatcher.SpliceBytes(rootBytes, startByte, Math.Max(0, endByte - startByte), []);
        }

        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, ast.RootFile), rootBytes);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { SlidesMarkdownParser.RootFileName };
        changed.AddRange(removedFiles);
        changed.AddRange(compiled.WrittenFiles);

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Undo = CreateRestoreSourcesUndo(before, compiled.Ast.SourceFiles, toDelete.Count == 1 ? $"Delete {ids[0]}" : $"Delete {toDelete.Count} slides"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> ExtractSlideAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var id = GetString(context.Input, "id") ?? GetString(context.Input, "slideId") ?? throw new ArtifactOperationException("slides.invalidInput", "`id` is required.");
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        var path = GetString(context.Input, "path") ?? $"slides/{id}.md";
        var patch = SlidesSourcePatcher.ExtractSlide(ast, id, path);
        ApplyPatchToFolder(context.Folder, patch);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = patch.UpdatedFiles.Keys.Concat(compiled.WrittenFiles).Distinct(StringComparer.Ordinal).ToList();
        return new(new ArtifactOperationResult { Changed = changed, Undo = patch.InverseUndo, Diagnostics = compiled.Diagnostics });
    }

    private static ValueTask<ArtifactOperationResult> InlineSlideAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var id = GetString(context.Input, "id") ?? GetString(context.Input, "slideId") ?? throw new ArtifactOperationException("slides.invalidInput", "`id` is required.");
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        var patch = SlidesSourcePatcher.InlineSlide(ast, id);
        ApplyPatchToFolder(context.Folder, patch);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = patch.UpdatedFiles.Keys.Concat(patch.RemovedFiles).Concat(compiled.WrittenFiles).Distinct(StringComparer.Ordinal).ToList();
        return new(new ArtifactOperationResult { Changed = changed, Undo = patch.InverseUndo, Diagnostics = compiled.Diagnostics });
    }

    private static ValueTask<ArtifactOperationResult> SplitDeckAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var initial = SlidesMarkdownParser.Parse(context.Folder);
        var before = SnapshotSources(initial);
        foreach (var seg in initial.Segments.Where(static s => !s.IsIncluded).ToList())
        {
            var current = SlidesMarkdownParser.Parse(context.Folder);
            var patch = SlidesSourcePatcher.ExtractSlide(current, seg.SlideId, $"slides/{seg.SlideId}.md");
            ApplyPatchToFolder(context.Folder, patch);
            foreach (var f in patch.UpdatedFiles.Keys) changed.Add(f);
        }

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        foreach (var f in compiled.WrittenFiles) changed.Add(f);
        return new(new ArtifactOperationResult
        {
            Changed = [.. changed],
            Undo = CreateRestoreSourcesUndo(before, compiled.Ast.SourceFiles, "Split deck into slides/"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> MergeDeckAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var initial = SlidesMarkdownParser.Parse(context.Folder);
        var before = SnapshotSources(initial);
        foreach (var seg in initial.Segments.Where(static s => s.IsIncluded).ToList())
        {
            var current = SlidesMarkdownParser.Parse(context.Folder);
            var patch = SlidesSourcePatcher.InlineSlide(current, seg.SlideId);
            ApplyPatchToFolder(context.Folder, patch);
            foreach (var f in patch.UpdatedFiles.Keys) changed.Add(f);
            foreach (var f in patch.RemovedFiles) changed.Add(f);
        }

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        foreach (var f in compiled.WrittenFiles) changed.Add(f);
        return new(new ArtifactOperationResult
        {
            Changed = [.. changed],
            Undo = CreateRestoreSourcesUndo(before, compiled.Ast.SourceFiles, "Merge slides into deck.md"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> SetNotesAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var slideId = GetString(context.Input, "slideId") ?? throw new ArtifactOperationException("slides.invalidInput", "`slideId` is required.");
        var markdown = GetString(context.Input, "markdown") ?? string.Empty;
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        var seg = ast.Segments[FindSegmentIndex(ast, slideId)];
        var sourceBytes = ast.SourceFiles[seg.SourceFile];
        var eol = ast.DefaultLineEnding;
        var trimmedNotes = markdown.Trim();
        var prevNotes = seg.NotesMarkdown ?? string.Empty;
        if (string.Equals(trimmedNotes.ReplaceLineEndings("\n"), prevNotes.Trim().ReplaceLineEndings("\n"), StringComparison.Ordinal))
            return new(new ArtifactOperationResult { Changed = [], Diagnostics = ast.Diagnostics });

        // Choose a colon fence strictly longer than any colon run at line start inside the notes body so
        // `:::` inside speaker notes can NEVER close the private block early and leak into audience slides.
        var fence = ChooseSafeColonFence(trimmedNotes);
        byte[] updatedBytes;
        if (seg.NotesSpan is { } existingSpan)
        {
            var replacement = trimmedNotes.Length == 0
                ? []
                : Utf8.GetBytes($"{fence} notes{eol}{trimmedNotes}{eol}{fence}");
            updatedBytes = SlidesSourcePatcher.SpliceBytes(sourceBytes, existingSpan.ByteOffset, existingSpan.ByteLength, replacement);
        }
        else if (trimmedNotes.Length > 0)
        {
            var insertAt = seg.ContentSpan.ByteOffset + seg.ContentSpan.ByteLength;
            var block = Utf8.GetBytes($"{eol}{fence} notes{eol}{trimmedNotes}{eol}{fence}{eol}");
            updatedBytes = SlidesSourcePatcher.SpliceBytes(sourceBytes, insertAt, 0, block);
        }
        else
        {
            updatedBytes = sourceBytes;
        }

        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updatedBytes);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        using var undoDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = slideId, ["markdown"] = prevNotes }.ToJsonString());
        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Undo = new ArtifactUndoOperation("set-notes", undoDoc.RootElement.Clone(), $"Notes on {slideId}"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> UpdateMasterAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        var fm = ast.Frontmatter;
        var newTitle = HasProperty(context.Input, "title") ? SingleLine(GetString(context.Input, "title")) : fm.Title;
        var newTheme = HasProperty(context.Input, "theme") ? GetString(context.Input, "theme") : fm.Theme;
        if (HasProperty(context.Input, "theme") && !string.IsNullOrWhiteSpace(newTheme) && !SlideThemes.AllIds.Contains(newTheme, StringComparer.OrdinalIgnoreCase))
            throw new ArtifactOperationException("slides.invalidInput", $"Unknown theme `{newTheme}`; expected one of {string.Join(", ", SlideThemes.AllIds)}.");
        var newLogo = HasProperty(context.Input, "logo") ? GetString(context.Input, "logo") : fm.Chrome.Logo;
        if (HasProperty(context.Input, "logo") && !string.IsNullOrWhiteSpace(newLogo) && !ArtifactPath.IsSafe(newLogo))
            throw new ArtifactOperationException("slides.invalidInput", "`logo` must be a path inside the artifact, such as `assets/mark.svg`.");
        var newChrome = new DeckChrome(
            Header: HasProperty(context.Input, "header") ? SingleLine(GetString(context.Input, "header")) : fm.Chrome.Header,
            Footer: HasProperty(context.Input, "footer") ? SingleLine(GetString(context.Input, "footer")) : fm.Chrome.Footer,
            Logo: newLogo,
            Number: HasProperty(context.Input, "number") ? (GetBool(context.Input, "number") ?? fm.Chrome.Number) : fm.Chrome.Number);
        var newDefaults = new DeckDefaults(
            Layout: HasProperty(context.Input, "defaultLayout") ? (RequireKnownLayout(ast, GetString(context.Input, "defaultLayout")) ?? fm.Defaults.Layout) : fm.Defaults.Layout,
            Transition: HasProperty(context.Input, "defaultTransition") ? (RequireOneOf("defaultTransition", GetString(context.Input, "defaultTransition"), SlideTransitions) ?? fm.Defaults.Transition) : fm.Defaults.Transition,
            Mode: HasProperty(context.Input, "defaultMode") ? (RequireOneOf("defaultMode", GetString(context.Input, "defaultMode"), SlideModes) ?? fm.Defaults.Mode) : fm.Defaults.Mode);

        string? ReadFontUpdate(string key, string? current)
        {
            if (!HasProperty(context.Input, key)) return current;
            var raw = GetString(context.Input, key);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return SlidesMarkdownParser.SanitizeFontStack(raw)
                ?? throw new ArtifactOperationException("slides.invalidInput", $"`{key}` is not a valid CSS font-family stack.");
        }

        var fontDisplay = ReadFontUpdate("fontDisplay", fm.Fonts?.Display);
        var fontBody = ReadFontUpdate("fontBody", fm.Fonts?.Body);
        var fontMono = ReadFontUpdate("fontMono", fm.Fonts?.Mono);
        var newFonts = fontDisplay is not null || fontBody is not null || fontMono is not null
            ? new DeckFonts(fontDisplay, fontBody, fontMono)
            : null;

        var updatedFm = fm with { Title = newTitle, Theme = newTheme, Chrome = newChrome, Defaults = newDefaults, Fonts = newFonts };
        var eol = ast.DefaultLineEnding;
        var rootBytes = ast.SourceFiles[ast.RootFile];
        byte[] updatedRoot;
        if (ast.FrontmatterSpan is { } span)
        {
            // Patch ONLY the requested keys in place inside the existing frontmatter so comments and unknown nested YAML survive untouched.
            var existingFmText = Encoding.UTF8.GetString(rootBytes, span.ByteOffset, span.ByteLength);
            var patchedFmText = PatchFrontmatterKeysInPlace(existingFmText, context.Input, updatedFm, eol);
            updatedRoot = SlidesSourcePatcher.SpliceBytes(rootBytes, span.ByteOffset, span.ByteLength, Utf8.GetBytes(patchedFmText));
        }
        else
        {
            var start = ast.HasUtf8Bom ? 3 : 0;
            var fmYaml = SerializeFrontmatter(updatedFm, eol);
            updatedRoot = SlidesSourcePatcher.SpliceBytes(rootBytes, start, 0, Utf8.GetBytes(fmYaml + eol));
        }

        // A field left as it was (an inspector that commits on blur) writes nothing and records no undo step.
        if (updatedRoot.AsSpan().SequenceEqual(rootBytes))
            return new(new ArtifactOperationResult { Changed = [], Diagnostics = ast.Diagnostics });

        var before = SnapshotSources(ast);
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, ast.RootFile), updatedRoot);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { ast.RootFile };
        changed.AddRange(compiled.WrittenFiles);

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Undo = CreateRestoreSourcesUndo(before, compiled.Ast.SourceFiles, "Deck settings"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> SyncAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string>(compiled.WrittenFiles);
        ArtifactManifest? updatedManifest = null;
        if (!SlidesCompiler.HasFatalCompileError(compiled.Diagnostics)
            && string.Equals(context.Manifest.Entry, ArtifactContent.IndexDocument, StringComparison.Ordinal))
        {
            updatedManifest = context.Manifest with { Entry = SlidesCompiler.GeneratedIndexDocument };
            var legacyIndex = ArtifactPath.Combine(context.Folder, ArtifactContent.IndexDocument);
            if (File.Exists(legacyIndex))
            {
                File.Delete(legacyIndex);
                changed.Add(ArtifactContent.IndexDocument);
            }
        }

        return new(new ArtifactOperationResult { Manifest = updatedManifest, Changed = changed, Diagnostics = compiled.Diagnostics });
    }

    private static string WriteUpdatedSlideHeader(string folder, SlideDocumentAst ast, SlideSegmentAst seg, SlideHeaderAttrs attrs)
    {
        var headerLine = FormatSlideHeader(attrs);
        var bytes = ast.SourceFiles[seg.SourceFile];
        byte[] updated;
        if (seg.HeaderCommentSpan is { } span)
        {
            updated = SlidesSourcePatcher.SpliceBytes(bytes, span.ByteOffset, span.ByteLength, Utf8.GetBytes(headerLine));
        }
        else
        {
            var insertAt = seg.ContentSpan.ByteOffset;
            updated = SlidesSourcePatcher.SpliceBytes(bytes, insertAt, 0, Utf8.GetBytes($"{ast.DefaultLineEnding}{headerLine}{ast.DefaultLineEnding}"));
        }

        File.WriteAllBytes(ArtifactPath.Combine(folder, seg.SourceFile), updated);
        return seg.SourceFile;
    }

    private static string FormatSlideHeader(SlideHeaderAttrs a)
    {
        var sb = new StringBuilder("<!-- slide");
        if (!string.IsNullOrWhiteSpace(a.Id)) sb.Append(" id=\"").Append(a.Id).Append('"');
        if (!string.IsNullOrWhiteSpace(a.Layout)) sb.Append(" layout=\"").Append(a.Layout).Append('"');
        if (!string.IsNullOrWhiteSpace(a.Section)) sb.Append(" section=\"").Append(HeaderText(a.Section)).Append('"');
        if (a.Skip) sb.Append(" skip=\"true\"");
        if (!string.IsNullOrWhiteSpace(a.Transition)) sb.Append(" transition=\"").Append(a.Transition).Append('"');
        if (!string.IsNullOrWhiteSpace(a.Tone)) sb.Append(" tone=\"").Append(a.Tone).Append('"');
        if (!string.IsNullOrWhiteSpace(a.Chrome)) sb.Append(" chrome=\"").Append(a.Chrome).Append('"');
        if (!string.IsNullOrWhiteSpace(a.Mode)) sb.Append(" mode=\"").Append(a.Mode).Append('"');
        sb.Append(" -->");
        return sb.ToString();
    }

    private static List<string> ExtractRootSegmentEntries(SlideDocumentAst ast)
    {
        var rootBytes = ast.SourceFiles[ast.RootFile];
        var entries = new List<string>(ast.Segments.Count);
        foreach (var seg in ast.Segments)
        {
            var raw = Encoding.UTF8.GetString(rootBytes, seg.RootDirectiveSpan.ByteOffset, seg.RootDirectiveSpan.ByteLength).Trim();
            entries.Add(raw + ast.DefaultLineEnding);
        }

        return entries;
    }

    private static void WriteRootFromEntries(string folder, SlideDocumentAst ast, List<string> entries)
    {
        var eol = ast.DefaultLineEnding;
        using var ms = new MemoryStream();
        if (ast.HasUtf8Bom) ms.Write(Encoding.UTF8.GetPreamble());
        if (ast.FrontmatterSpan is { } fmSpan)
        {
            ms.Write(ast.SourceFiles[ast.RootFile].AsSpan(fmSpan.ByteOffset, fmSpan.ByteLength));
            ms.Write(Utf8.GetBytes(eol));
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0) ms.Write(Utf8.GetBytes($"{eol}---{eol}{eol}"));
            ms.Write(Utf8.GetBytes(entries[i].TrimEnd('\r', '\n') + eol));
        }

        File.WriteAllBytes(ArtifactPath.Combine(folder, ast.RootFile), ms.ToArray());
    }

    private static string RewriteSlideIdAndFreshNodeIds(string rawText, string newSlideId, string eol)
    {
        var updated = rawText;
        if (SlideHeaderCommentLineRegex().Match(updated) is { Success: true } headerMatch)
        {
            var header = headerMatch.Value;
            var replacedHeader = SlideHeaderAnyIdAttrRegex().IsMatch(header)
                ? SlideHeaderAnyIdAttrRegex().Replace(header, m => $"{m.Groups["prefix"].Value}id=\"{newSlideId}\"", 1)
                : header.Replace("<!-- slide", $"<!-- slide id=\"{newSlideId}\"", StringComparison.Ordinal);
            updated = string.Concat(replacedHeader, updated.AsSpan(headerMatch.Length));
        }
        else
        {
            updated = $"<!-- slide id=\"{newSlideId}\" -->{eol}{updated}";
        }

        // Mint fresh node IDs ONLY inside `{... #id ...}` attribute braces, and never in code: a fenced block or an
        // inline span such as `{ color: #fff }` is the author's text, not an attribute list.
        var suffix = "-" + newSlideId;
        var result = new StringBuilder(updated.Length + 64);
        string? openFence = null;
        foreach (var line in updated.Split('\n'))
        {
            if (result.Length > 0) result.Append('\n');
            var trimmed = line.TrimStart();
            var fenceMatch = CodeFenceLineRegex().Match(trimmed);
            if (openFence is not null)
            {
                if (fenceMatch.Success && fenceMatch.Groups["fence"].Value[0] == openFence[0] && fenceMatch.Groups["fence"].Length >= openFence.Length
                    && fenceMatch.Groups["rest"].Value.Trim().Length == 0)
                    openFence = null;
                result.Append(line);
                continue;
            }

            if (fenceMatch.Success)
            {
                openFence = fenceMatch.Groups["fence"].Value;
                result.Append(line);
                continue;
            }

            result.Append(InlineCodeSpanOrOtherRegex().Replace(line, part => part.Groups["code"].Success
                ? part.Value
                : BraceAttrBlockRegex().Replace(part.Value, m =>
                    NodeIdInsideBracesRegex().Replace(m.Value, idMatch => $"#{idMatch.Groups["id"].Value}{suffix}"))));
        }

        return result.ToString();
    }

    private static readonly string[] SlideTones = ["surface", "surface-alt", "accent", "inverted"];
    private static readonly string[] SlideModes = ["dark", "light"];
    private static readonly string[] SlideTransitions = ["none", "fade", "push", "magic"];
    private static readonly string[] SlideChromeModes = ["inherit", "hide", "show"];

    /// <summary>Returns a header value when it is one of the values the compiler knows; null clears the attribute.</summary>
    private static string? RequireOneOf(string name, string? value, string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = allowed.FirstOrDefault(a => string.Equals(a, value.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new ArtifactOperationException("slides.invalidInput", $"`{name}` must be one of {string.Join(", ", allowed)}; got `{value}`.");
    }

    /// <summary>Returns a layout when it is a built-in recipe or a layout of the deck's <c>layouts:</c>; null keeps the default.</summary>
    private static string? RequireKnownLayout(SlideDocumentAst ast, string? layout)
    {
        if (string.IsNullOrWhiteSpace(layout)) return null;
        var name = layout.Trim();
        var custom = ast.Frontmatter.Layouts.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        if (custom is not null) return custom;
        var builtIn = SlideLayoutRecipes.AllIds.FirstOrDefault(id => string.Equals(id, name, StringComparison.OrdinalIgnoreCase));
        return builtIn ?? throw new ArtifactOperationException(
            "slides.invalidLayout",
            $"Unknown layout `{layout}`; expected one of {string.Join(", ", SlideLayoutRecipes.AllIds.Concat(ast.Frontmatter.Layouts.Keys))}.");
    }

    /// <summary>Free text of a slide header attribute: one line that can neither close its quotes nor the comment.</summary>
    private static string HeaderText(string value)
        => SingleLine(value)!.Replace("\"", "'", StringComparison.Ordinal).Replace("-->", "->", StringComparison.Ordinal);

    private static string? SingleLine(string? value)
        => value is null ? null : WhitespaceRunRegex().Replace(value, " ").Trim();

    private static string ChooseSafeColonFence(string notesBody)
    {
        var maxRun = 2;
        foreach (var rawLine in notesBody.Split('\n'))
        {
            var trimmed = rawLine.TrimStart(' ');
            var count = 0;
            while (count < trimmed.Length && trimmed[count] == ':') count++;
            if (count > maxRun) maxRun = count;
        }

        return new string(':', Math.Max(3, maxRun + 1));
    }

    private static void EnsureNoFatalRootErrors(SlideDocumentAst ast)
    {
        var fatal = ast.Diagnostics.FirstOrDefault(static d => d.Code is "slides.missingInclude" or "slides.invalidInclude" or "slides.duplicateInclude" or "slides.unclosedFrontmatter" or "slides.invalidFrontmatter");
        if (fatal is not null)
            throw new ArtifactOperationException(fatal.Code, $"Resolve source error before mutating deck structure: {fatal.Message}");
    }

    private static string PatchFrontmatterKeysInPlace(string existingFmBlock, JsonElement? input, DeckFrontmatter updatedFm, string eol)
    {
        var lines = existingFmBlock.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        // Keep trailing empty element if the block ended with EOL.
        var hadTrailingNewline = lines.Count > 0 && lines[^1].Length == 0;
        if (hadTrailingNewline) lines.RemoveAt(lines.Count - 1);

        var closingIdx = lines.FindLastIndex(static l => l.Trim() == "---");
        if (closingIdx <= 0) return SerializeFrontmatter(updatedFm, eol);

        void UpsertTopKey(string key, string? formattedValueLine)
        {
            var idx = -1;
            for (var i = 1; i < closingIdx; i++)
            {
                if (lines[i].StartsWith(key + ":", StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }

            if (idx >= 0)
            {
                // Remove any indented block continuation lines under this key before replacing.
                var end = idx + 1;
                while (end < closingIdx && lines[end].Length > 0 && (lines[end][0] == ' ' || lines[end][0] == '\t'))
                    end++;
                lines.RemoveRange(idx, end - idx);
                closingIdx -= (end - idx);
                if (formattedValueLine is not null)
                {
                    lines.Insert(idx, formattedValueLine);
                    closingIdx++;
                }
            }
            else if (formattedValueLine is not null)
            {
                lines.Insert(closingIdx, formattedValueLine);
                closingIdx++;
            }
        }

        if (HasProperty(input, "title"))
            UpsertTopKey("title", string.IsNullOrWhiteSpace(updatedFm.Title) ? null : $"title: {YamlQuote(updatedFm.Title)}");
        if (HasProperty(input, "theme"))
            UpsertTopKey("theme", string.IsNullOrWhiteSpace(updatedFm.Theme) ? null : $"theme: {updatedFm.Theme}");
        if (HasProperty(input, "defaultLayout") || HasProperty(input, "defaultTransition") || HasProperty(input, "defaultMode"))
            UpsertTopKey("defaults", $"defaults: {{ layout: {updatedFm.Defaults.Layout}, transition: {updatedFm.Defaults.Transition}, mode: {updatedFm.Defaults.Mode} }}");
        if (HasProperty(input, "header") || HasProperty(input, "footer") || HasProperty(input, "logo") || HasProperty(input, "number"))
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(updatedFm.Chrome.Header)) parts.Add($"header: {YamlQuote(updatedFm.Chrome.Header)}");
            if (!string.IsNullOrWhiteSpace(updatedFm.Chrome.Footer)) parts.Add($"footer: {YamlQuote(updatedFm.Chrome.Footer)}");
            if (!string.IsNullOrWhiteSpace(updatedFm.Chrome.Logo)) parts.Add($"logo: {YamlQuote(updatedFm.Chrome.Logo)}");
            if (updatedFm.Chrome.Number) parts.Add("number: true");
            UpsertTopKey("chrome", parts.Count == 0 ? null : $"chrome: {{ {string.Join(", ", parts)} }}");
        }
        if (HasProperty(input, "fontDisplay") || HasProperty(input, "fontBody") || HasProperty(input, "fontMono"))
        {
            var fp = new List<string>();
            if (!string.IsNullOrWhiteSpace(updatedFm.Fonts?.Display)) fp.Add($"display: {YamlQuote(updatedFm.Fonts.Display)}");
            if (!string.IsNullOrWhiteSpace(updatedFm.Fonts?.Body)) fp.Add($"body: {YamlQuote(updatedFm.Fonts.Body)}");
            if (!string.IsNullOrWhiteSpace(updatedFm.Fonts?.Mono)) fp.Add($"mono: {YamlQuote(updatedFm.Fonts.Mono)}");
            UpsertTopKey("fonts", fp.Count == 0 ? null : $"fonts: {{ {string.Join(", ", fp)} }}");
        }

        return string.Join(eol, lines) + (hadTrailingNewline ? eol : string.Empty);
    }

    private static string SerializeFrontmatter(DeckFrontmatter fm, string eol)
    {
        var sb = new StringBuilder();
        sb.Append("---").Append(eol);
        sb.Append("slides: ").Append(fm.SlidesSchemaVersion.ToString(CultureInfo.InvariantCulture)).Append(eol);
        if (!string.IsNullOrWhiteSpace(fm.Title)) sb.Append("title: ").Append(YamlQuote(fm.Title)).Append(eol);
        if (!string.IsNullOrWhiteSpace(fm.Lang)) sb.Append("lang: ").Append(fm.Lang).Append(eol);
        if (!string.IsNullOrWhiteSpace(fm.Theme)) sb.Append("theme: ").Append(fm.Theme).Append(eol);
        sb.Append("canvas: { width: ").Append(fm.Canvas.Width).Append(", height: ").Append(fm.Canvas.Height).Append(" }").Append(eol);
        sb.Append("defaults: { layout: ").Append(fm.Defaults.Layout).Append(", transition: ").Append(fm.Defaults.Transition).Append(", mode: ").Append(fm.Defaults.Mode).Append(" }").Append(eol);
        if (!string.IsNullOrWhiteSpace(fm.Chrome.Header) || !string.IsNullOrWhiteSpace(fm.Chrome.Footer) || !string.IsNullOrWhiteSpace(fm.Chrome.Logo) || fm.Chrome.Number)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(fm.Chrome.Header)) parts.Add($"header: {YamlQuote(fm.Chrome.Header)}");
            if (!string.IsNullOrWhiteSpace(fm.Chrome.Footer)) parts.Add($"footer: {YamlQuote(fm.Chrome.Footer)}");
            if (!string.IsNullOrWhiteSpace(fm.Chrome.Logo)) parts.Add($"logo: {YamlQuote(fm.Chrome.Logo)}");
            if (fm.Chrome.Number) parts.Add("number: true");
            sb.Append("chrome: { ").Append(string.Join(", ", parts)).Append(" }").Append(eol);
        }

        if (fm.Fonts is not null && (!string.IsNullOrWhiteSpace(fm.Fonts.Display) || !string.IsNullOrWhiteSpace(fm.Fonts.Body) || !string.IsNullOrWhiteSpace(fm.Fonts.Mono)))
        {
            var fp = new List<string>();
            if (!string.IsNullOrWhiteSpace(fm.Fonts.Display)) fp.Add($"display: {YamlQuote(fm.Fonts.Display)}");
            if (!string.IsNullOrWhiteSpace(fm.Fonts.Body)) fp.Add($"body: {YamlQuote(fm.Fonts.Body)}");
            if (!string.IsNullOrWhiteSpace(fm.Fonts.Mono)) fp.Add($"mono: {YamlQuote(fm.Fonts.Mono)}");
            sb.Append("fonts: { ").Append(string.Join(", ", fp)).Append(" }").Append(eol);
        }

        if (fm.Layouts.Count > 0)
        {
            sb.Append("layouts:").Append(eol);
            foreach (var (name, v) in fm.Layouts)
            {
                var lp = new List<string> { $"recipe: {v.Recipe}" };
                if (!string.IsNullOrWhiteSpace(v.Tone)) lp.Add($"tone: {v.Tone}");
                if (!string.IsNullOrWhiteSpace(v.Chrome)) lp.Add($"chrome: {v.Chrome}");
                sb.Append("  ").Append(name).Append(": { ").Append(string.Join(", ", lp)).Append(" }").Append(eol);
            }
        }

        foreach (var (k, v) in fm.UnknownTopLevelKeys)
        {
            sb.Append(k).Append(": ").Append(YamlQuote(v)).Append(eol);
        }

        sb.Append("---").Append(eol);
        return sb.ToString();
    }

    private static string YamlQuote(string value)
        => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string BuildBlankDeckMarkdown(string title, SlideThemeDefinition theme) =>
        $"---\nslides: 1\ntitle: {YamlQuote(title)}\nlang: en\ntheme: {theme.Id}\ncanvas: {{ width: 1920, height: 1080 }}\ndefaults: {{ layout: content, transition: fade, mode: {theme.DefaultMode} }}\n---\n\n<!-- slide id=\"intro\" layout=\"title\" -->\n# {title}\n";

    private static string BuildStarterDeckMarkdown(string title, SlideThemeDefinition theme) =>
        $"---\nslides: 1\ntitle: {YamlQuote(title)}\nlang: en\ntheme: {theme.Id}\ncanvas: {{ width: 1920, height: 1080 }}\ndefaults: {{ layout: content, transition: fade, mode: {theme.DefaultMode} }}\nchrome: {{ footer: {YamlQuote(title)}, number: true }}\n---\n\n" +
        $"<!-- slide id=\"intro\" layout=\"title\" section=\"Opening\" -->\n# {title}\n\nA Git-friendly, Markdown-first presentation.\n\n::: notes\nWelcome the audience and frame the core message in 30 seconds.\n:::\n\n---\n\n" +
        $"<!-- slide id=\"overview\" layout=\"two-column\" section=\"Key Points\" -->\n# Key Points\n\n::: slot {{name=left}}\n- Plain Markdown source in `deck.md`\n- Deterministic compilation and byte-span edits\n- Native `.pptx`, 16:9 `.pdf`, and offline `.html` exports\n:::\n\n::: slot {{name=right}}\n| Pillar | Outcome |\n| --- | --- |\n| Source | Clean Git diffs |\n| Delivery | Audience-safe presenting |\n:::\n\n---\n\n" +
        $"<!-- slide id=\"closing\" layout=\"section\" section=\"Wrap-up\" tone=\"accent\" -->\n# Next Steps\n\nReady to discuss questions and decisions.\n";

    private static void ApplyPatchToFolder(string folder, SourcePatchResult patch)
    {
        foreach (var (rel, bytes) in patch.UpdatedFiles)
        {
            var full = ArtifactPath.Combine(folder, rel);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(full, bytes);
        }

        foreach (var rel in patch.RemovedFiles)
        {
            var full = ArtifactPath.Combine(folder, rel);
            if (File.Exists(full)) File.Delete(full);
        }
    }

    private static int FindSegmentIndex(SlideDocumentAst ast, string slideId)
    {
        for (var i = 0; i < ast.Segments.Count; i++)
        {
            if (string.Equals(ast.Segments[i].SlideId, slideId, StringComparison.Ordinal))
                return i;
        }

        throw new ArtifactOperationException("slides.notFound", $"Slide `{slideId}` was not found.");
    }

    private static string MintUniqueSlideId(HashSet<string> existing, string baseName)
    {
        var clean = Regex.Replace(baseName, @"[^A-Za-z0-9_-]+", "-").Trim('-');
        if (clean.Length == 0 || !char.IsAsciiLetter(clean[0])) clean = "slide";
        if (clean.Length > 48) clean = clean[..48];
        if (!existing.Contains(clean)) return clean;
        for (var n = 2; n < 10_000; n++)
        {
            var candidate = $"{clean}-{n}";
            if (!existing.Contains(candidate)) return candidate;
        }

        return $"slide-{Guid.NewGuid().ToString("N")[..8]}";
    }

    private static bool HasProperty(JsonElement? input, string name)
        => input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out _);

    private static string? GetString(JsonElement? input, string name)
        => input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static ValueTask<ArtifactOperationResult> GetSlideSourceAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var slideId = GetString(context.Input, "slideId");
        if (string.IsNullOrWhiteSpace(slideId))
            throw new ArtifactOperationException("slides.invalidInput", "`slideId` is required.");

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        var seg = compiled.Ast.Segments.FirstOrDefault(s => string.Equals(s.SlideId, slideId, StringComparison.Ordinal))
            ?? throw new ArtifactOperationException("slides.notFound", $"Slide `{slideId}` was not found.");
        if (!compiled.Ast.SourceFiles.TryGetValue(seg.SourceFile, out var sourceBytes))
            throw new ArtifactOperationException("slides.notFound", $"Source file `{seg.SourceFile}` was not found.");

        var (editOffset, editLength) = ComputeEditableSlideSpan(sourceBytes, seg.ContentSpan.ByteOffset, seg.ContentSpan.ByteLength);
        var sliceBytes = sourceBytes.AsSpan(editOffset, editLength);
        var markdown = Utf8.GetString(sliceBytes);
        var startLine = CountLinesBefore(sourceBytes, editOffset);
        var endLine = startLine + CountNewlines(sliceBytes);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sliceBytes));

        var payload = new JsonObject
        {
            ["slideId"] = seg.SlideId,
            ["sourceFile"] = seg.SourceFile,
            ["isIncluded"] = seg.IsIncluded,
            ["startLine"] = startLine,
            ["endLine"] = endLine,
            ["byteOffset"] = editOffset,
            ["byteLength"] = editLength,
            ["spanSha256"] = sha,
            ["markdown"] = markdown,
        };
        using var doc = JsonDocument.Parse(payload.ToJsonString());
        return new(new ArtifactOperationResult { Output = doc.RootElement.Clone() });
    }

    private static ValueTask<ArtifactOperationResult> SetSlideSourceAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var slideId = GetString(context.Input, "slideId");
        if (string.IsNullOrWhiteSpace(slideId))
            throw new ArtifactOperationException("slides.invalidInput", "`slideId` is required.");
        if (context.Input is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty("markdown", out var mdProp)
            || mdProp.ValueKind != JsonValueKind.String)
        {
            throw new ArtifactOperationException("slides.invalidInput", "`markdown` string is required.");
        }

        var nextMarkdown = mdProp.GetString() ?? string.Empty;
        var expectedSha = GetString(context.Input, "expectedSpanSha256");
        if (string.IsNullOrWhiteSpace(expectedSha))
            throw new ArtifactOperationException("slides.invalidInput", "`expectedSpanSha256` is required.");

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        var seg = compiled.Ast.Segments.FirstOrDefault(s => string.Equals(s.SlideId, slideId, StringComparison.Ordinal))
            ?? throw new ArtifactOperationException("slides.notFound", $"Slide `{slideId}` was not found.");
        if (!compiled.Ast.SourceFiles.TryGetValue(seg.SourceFile, out var sourceBytes))
            throw new ArtifactOperationException("slides.notFound", $"Source file `{seg.SourceFile}` was not found.");

        var (editOffset, editLength) = ComputeEditableSlideSpan(sourceBytes, seg.ContentSpan.ByteOffset, seg.ContentSpan.ByteLength);
        var oldSlice = sourceBytes.AsSpan(editOffset, editLength).ToArray();
        var actualSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(oldSlice));
        if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            throw new ArtifactOperationException("conflict.spanChanged", "Slide source changed concurrently; reload before saving.");

        // Preserve target file's own line ending (important for included CRLF/LF files that differ from deck.md).
        var eol = DetectFileLineEnding(sourceBytes, compiled.Ast.DefaultLineEnding);
        // Leading/trailing blank separator lines around `---` stay outside [editOffset, editOffset + editLength)
        // so editing a slide cannot accidentally drop separator padding and merge neighboring slides.
        var normalized = nextMarkdown
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Trim('\n');
        if (string.IsNullOrWhiteSpace(normalized))
            throw new ArtifactOperationException("slides.invalidInput", "Slide Markdown cannot be empty.");
        if (eol == "\r\n")
            normalized = normalized.Replace("\n", "\r\n", StringComparison.Ordinal);

        var newSlice = Utf8.GetBytes(normalized);
        if (oldSlice.AsSpan().SequenceEqual(newSlice))
        {
            var unchangedPayload = new JsonObject
            {
                ["slideId"] = seg.SlideId,
                ["sourceFile"] = seg.SourceFile,
                ["spanSha256"] = actualSha,
                ["changed"] = false,
            };
            using var unchangedDoc = JsonDocument.Parse(unchangedPayload.ToJsonString());
            return new(new ArtifactOperationResult { Output = unchangedDoc.RootElement.Clone() });
        }

        var updatedBytes = new byte[sourceBytes.Length - editLength + newSlice.Length];
        Buffer.BlockCopy(sourceBytes, 0, updatedBytes, 0, editOffset);
        Buffer.BlockCopy(newSlice, 0, updatedBytes, editOffset, newSlice.Length);
        Buffer.BlockCopy(sourceBytes, editOffset + editLength, updatedBytes, editOffset + newSlice.Length, sourceBytes.Length - (editOffset + editLength));

        var fullPath = ArtifactPath.Combine(context.Folder, seg.SourceFile);
        var originalFileBytes = File.ReadAllBytes(fullPath);
        File.WriteAllBytes(fullPath, updatedBytes);
        SlidesCompileResult recompiled;
        try
        {
            recompiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
            // Reject any edit that collapses/absorbs neighboring slides (e.g. an unclosed fence or malformed header).
            if (recompiled.Ast.Segments.Count < compiled.Ast.Segments.Count)
            {
                File.WriteAllBytes(fullPath, originalFileBytes);
                throw new ArtifactOperationException("slides.invalidInput", "Slide edit would merge or drop a neighboring slide (check for unclosed code/container fences).");
            }
            recompiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        }
        catch (ArtifactOperationException)
        {
            throw;
        }
        catch
        {
            File.WriteAllBytes(fullPath, originalFileBytes);
            throw;
        }

        var newSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(newSlice));

        var inversePayload = new JsonObject
        {
            ["sourceFile"] = seg.SourceFile,
            ["byteOffset"] = editOffset,
            ["deleteLength"] = newSlice.Length,
            ["expectedSpanSha256"] = newSha,
            ["replacementBase64"] = Convert.ToBase64String(oldSlice),
            ["label"] = $"Undo edit slide {seg.SlideId}",
        };
        using var undoDoc = JsonDocument.Parse(inversePayload.ToJsonString());
        var undoOp = new ArtifactUndoOperation("patch-span", undoDoc.RootElement.Clone(), $"Undo edit slide {seg.SlideId}");

        var outPayload = new JsonObject
        {
            ["slideId"] = seg.SlideId,
            ["sourceFile"] = seg.SourceFile,
            ["spanSha256"] = newSha,
            ["changed"] = true,
        };
        using var outDoc = JsonDocument.Parse(outPayload.ToJsonString());
        return new(new ArtifactOperationResult
        {
            Changed = [seg.SourceFile],
            Output = outDoc.RootElement.Clone(),
            Undo = undoOp,
            Diagnostics = recompiled.Diagnostics,
        });
    }

    /// <summary>
    /// Computes the editable byte slice inside a slide's content span, keeping UTF-8 BOM and leading/trailing
    /// blank separator newlines around `---` boundaries outside the editable region so saving never breaks deck splitting.
    /// </summary>
    private static (int Offset, int Length) ComputeEditableSlideSpan(byte[] sourceBytes, int byteOffset, int byteLength)
    {
        var start = Math.Clamp(byteOffset, 0, sourceBytes.Length);
        var end = Math.Clamp(byteOffset + byteLength, start, sourceBytes.Length);
        // Preserve leading UTF-8 BOM outside the editable slice (common in standalone included slide files).
        if (start == 0 && end >= 3 && sourceBytes[0] == 0xEF && sourceBytes[1] == 0xBB && sourceBytes[2] == 0xBF)
            start = 3;
        while (start < end && (sourceBytes[start] == (byte)'\r' || sourceBytes[start] == (byte)'\n'))
            start++;
        while (end > start && (sourceBytes[end - 1] == (byte)'\r' || sourceBytes[end - 1] == (byte)'\n'))
            end--;
        return (start, end - start);
    }

    private static string DetectFileLineEnding(byte[] sourceBytes, string fallback)
    {
        for (var i = 0; i < sourceBytes.Length; i++)
        {
            if (sourceBytes[i] == (byte)'\n')
                return i > 0 && sourceBytes[i - 1] == (byte)'\r' ? "\r\n" : "\n";
        }
        return fallback;
    }

    private static int CountLinesBefore(byte[] sourceBytes, int byteOffset)
    {
        var pos = Math.Clamp(byteOffset, 0, sourceBytes.Length);
        var line = 1;
        for (var i = 0; i < pos; i++)
        {
            if (sourceBytes[i] == (byte)'\n') line++;
        }
        return line;
    }

    private static int ComputeStartLine(byte[] sourceBytes, int byteOffset, int byteLength)
    {
        var (start, _) = ComputeEditableSlideSpan(sourceBytes, byteOffset, byteLength);
        return CountLinesBefore(sourceBytes, start);
    }

    private static int CountNewlines(ReadOnlySpan<byte> slice)
    {
        var count = 0;
        for (var i = 0; i < slice.Length; i++)
        {
            if (slice[i] == (byte)'\n') count++;
        }
        return count;
    }

    private static bool? GetBool(JsonElement? input, string name)
        => input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    private static int? GetInt(JsonElement? input, string name)
        => input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v)
            ? v
            : null;

    private static double? GetDouble(JsonElement? input, string name)
        => input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var v) && double.IsFinite(v)
            ? v
            : null;

    private static List<string> GetStringArray(JsonElement? input, string name)
    {
        var result = new List<string>();
        if (input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    result.Add(s);
            }
        }

        return result;
    }

    [GeneratedRegex(@"^<!--\s*slide(?:\s+(?:(?!-->).)*?)?\s*-->", RegexOptions.Compiled)]
    private static partial Regex SlideHeaderCommentLineRegex();

    [GeneratedRegex(@"(?<prefix>\s)id=(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.Compiled)]
    private static partial Regex SlideHeaderAnyIdAttrRegex();

    [GeneratedRegex(@"\{[^}\r\n]+\}", RegexOptions.Compiled)]
    private static partial Regex BraceAttrBlockRegex();

    [GeneratedRegex(@"#(?<id>[A-Za-z][A-Za-z0-9_-]{0,40})", RegexOptions.Compiled)]
    private static partial Regex NodeIdInsideBracesRegex();

    [GeneratedRegex(@"^(?<fence>`{3,}|~{3,})(?<rest>.*)$", RegexOptions.Compiled)]
    private static partial Regex CodeFenceLineRegex();

    [GeneratedRegex(@"(?<code>(?<ticks>`+)(?:(?!\k<ticks>).)+\k<ticks>)|[^`]+|`+", RegexOptions.Compiled)]
    private static partial Regex InlineCodeSpanOrOtherRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRunRegex();
}
