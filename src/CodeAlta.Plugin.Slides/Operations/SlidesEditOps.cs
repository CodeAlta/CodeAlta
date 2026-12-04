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

public sealed partial class SlidesArtifactType
{
    private static readonly HashSet<string> AllowedNodeStyleProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "color", "background", "background-color", "font-family", "font-size", "font-weight",
        "line-height", "letter-spacing", "text-align", "border", "border-radius", "opacity",
        "padding", "box-shadow", "object-fit",
    };

    private static ValueTask<ArtifactOperationResult> ReplaceTextAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var nodeId = GetRequiredString(context.Input, "nodeId");
        var beforeHash = GetRequiredString(context.Input, "beforeHash");
        var structuralGuard = GetString(context.Input, "structuralGuard");
        var markdown = TryGetRawString(context.Input, "markdown")
            ?? TryGetRawString(context.Input, "text")
            ?? throw new ArtifactOperationException("slides.invalidInput", "Required string property `markdown` (or `text`) is missing.");

        var patch = SlidesSourcePatcher.ReplaceTextSpan(ast, slideId, nodeId, beforeHash, structuralGuard, markdown);
        ApplyPatchToFolder(context.Folder, patch);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string>(patch.UpdatedFiles.Keys);
        changed.AddRange(compiled.WrittenFiles);

        var nextNode = FindNodeRecursive(compiled.Ast.Segments.FirstOrDefault(s => string.Equals(s.SlideId, slideId, StringComparison.Ordinal))?.Nodes, nodeId);
        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["nodeId"] = nodeId,
            ["afterHash"] = nextNode?.SpanSha256,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = patch.InverseUndo,
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> SetCellAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var tableId = GetRequiredString(context.Input, "tableId");
        var row = GetRequiredInt(context.Input, "row");
        var column = GetRequiredInt(context.Input, "column");
        var beforeHash = GetRequiredString(context.Input, "beforeHash");
        var structuralGuard = GetString(context.Input, "structuralGuard");
        var markdown = TryGetRawString(context.Input, "markdown")
            ?? TryGetRawString(context.Input, "text")
            ?? throw new ArtifactOperationException("slides.invalidInput", "Required string property `markdown` (or `text`) is missing.");

        var patch = SlidesSourcePatcher.SetTableCell(ast, slideId, tableId, row, column, beforeHash, markdown, structuralGuard);
        ApplyPatchToFolder(context.Folder, patch);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string>(patch.UpdatedFiles.Keys);
        changed.AddRange(compiled.WrittenFiles);

        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["tableId"] = tableId,
            ["row"] = row,
            ["column"] = column,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = patch.InverseUndo,
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> SetFramesAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        if (context.Input is not { ValueKind: JsonValueKind.Object } obj
            || ((!obj.TryGetProperty("frames", out var framesEl) && !obj.TryGetProperty("items", out framesEl))
                || framesEl.ValueKind != JsonValueKind.Array
                || framesEl.GetArrayLength() == 0))
        {
            throw new ArtifactOperationException("slides.invalidInput", "`frames` (or `items`) must be a non-empty array.");
        }

        var items = new List<FramePatchItem>(framesEl.GetArrayLength());
        foreach (var el in framesEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
                throw new ArtifactOperationException("slides.invalidInput", "Each frame patch item must be an object.");

            var nodeId = GetRequiredString(el, "nodeId");
            var beforeHash = GetString(el, "expectedOpeningLineSha256") ?? GetString(el, "beforeHash")
                ?? throw new ArtifactOperationException("slides.invalidInput", $"Frame `{nodeId}` requires `beforeHash` or `expectedOpeningLineSha256`.");
            items.Add(new FramePatchItem(
                NodeId: nodeId,
                ExpectedOpeningLineSha256: beforeHash,
                X: GetOptionalDouble(el, "x"),
                Y: GetOptionalDouble(el, "y"),
                Width: GetOptionalDouble(el, "w") ?? GetOptionalDouble(el, "width"),
                Height: GetOptionalDouble(el, "h") ?? GetOptionalDouble(el, "height"),
                Layer: GetOptionalInt(el, "layer"),
                Rotation: GetOptionalDouble(el, "rotation"),
                ExpectedStructuralGuard: GetString(el, "expectedStructuralGuard") ?? GetString(el, "structuralGuard"),
                RawOpeningLine: GetString(el, "rawOpeningLine")));
        }

        var patch = SlidesSourcePatcher.PatchFrameAttributes(ast, slideId, items);
        ApplyPatchToFolder(context.Folder, patch);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string>(patch.UpdatedFiles.Keys);
        changed.AddRange(compiled.WrittenFiles);

        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["updatedCount"] = items.Count,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = patch.InverseUndo,
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> InsertBlockAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var kind = (GetString(context.Input, "kind") ?? "text").Trim().ToLowerInvariant();
        var slot = GetString(context.Input, "slot");
        var customMarkdown = GetString(context.Input, "markdown");
        var src = GetString(context.Input, "src");
        var alt = GetString(context.Input, "alt") ?? "Slide media";
        var x = GetOptionalDouble(context.Input, "x") ?? 160;
        var y = GetOptionalDouble(context.Input, "y") ?? 240;
        var w = GetOptionalDouble(context.Input, "w") ?? 520;
        var h = GetOptionalDouble(context.Input, "h") ?? 220;

        var seg = ast.Segments[FindSegmentIndex(ast, slideId)];
        var existingNodeIds = CollectAllNodeIds(seg.Nodes);
        var requestedId = GetString(context.Input, "id");
        var nodeId = !string.IsNullOrWhiteSpace(requestedId) && SlidesMarkdownParser.SlideIdRegex().IsMatch(requestedId) && !existingNodeIds.Contains(requestedId)
            ? requestedId
            : MintUniqueSlideId(existingNodeIds, kind is "frame" or "shape" or "callout" or "shader" ? kind : "block");

        var eol = ast.DefaultLineEnding;
        var snippet = BuildInsertedBlockMarkdown(kind, nodeId, customMarkdown, src, alt, x, y, w, h, eol);
        if (!string.IsNullOrWhiteSpace(slot) && SlidesMarkdownParser.SlideIdRegex().IsMatch(slot) && kind is not "frame" and not "shader")
        {
            snippet = $"::: slot {{name={slot}}}{eol}{snippet}{eol}:::";
        }

        var srcBytes = ast.SourceFiles[seg.SourceFile];
        var insertOffset = seg.NotesSpan is { } notesSpan
            ? notesSpan.ByteOffset
            : seg.ContentSpan.ByteOffset + seg.ContentSpan.ByteLength;
        var needsLeadingBlank = insertOffset > 0 && srcBytes[insertOffset - 1] != (byte)'\n';
        var payload = Utf8.GetBytes((needsLeadingBlank ? eol + eol : eol) + snippet + eol + eol);
        var updatedBytes = SlidesSourcePatcher.SpliceBytes(srcBytes, insertOffset, 0, payload);
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updatedBytes);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        var undoJson = new JsonObject
        {
            ["slideId"] = slideId,
            ["nodeIds"] = new JsonArray(nodeId),
        };
        using var undoDoc = JsonDocument.Parse(undoJson.ToJsonString());
        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["nodeId"] = nodeId,
            ["kind"] = kind,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = new ArtifactUndoOperation("delete-nodes", undoDoc.RootElement.Clone(), $"Insert {kind}"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> DeleteNodesAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var nodeIds = GetStringArray(context.Input, "nodeIds");
        if (nodeIds.Count == 0)
            throw new ArtifactOperationException("slides.invalidInput", "At least one nodeId is required.");

        var seg = ast.Segments[FindSegmentIndex(ast, slideId)];
        var spans = new List<SourceSpan>(nodeIds.Count);
        foreach (var id in nodeIds.Distinct(StringComparer.Ordinal))
        {
            var node = FindNodeRecursive(seg.Nodes, id)
                ?? throw new ArtifactOperationException("slides.nodeNotFound", $"Node `{id}` was not found on slide `{slideId}`.");
            spans.Add(node.OuterSpan);
        }

        spans.Sort(static (a, b) => a.ByteOffset.CompareTo(b.ByteOffset));
        var srcBytes = ast.SourceFiles[seg.SourceFile];
        var updated = srcBytes;
        for (var i = spans.Count - 1; i >= 0; i--)
        {
            var sp = spans[i];
            var end = sp.ByteOffset + sp.ByteLength;
            while (end < updated.Length && (updated[end] == (byte)'\r' || updated[end] == (byte)'\n')) end++;
            updated = SlidesSourcePatcher.SpliceBytes(updated, sp.ByteOffset, end - sp.ByteOffset, []);
        }

        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updated);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["deletedCount"] = spans.Count,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> PromoteToFrameAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var nodeId = GetRequiredString(context.Input, "nodeId");
        var x = GetOptionalDouble(context.Input, "x") ?? 160;
        var y = GetOptionalDouble(context.Input, "y") ?? 220;
        var w = GetOptionalDouble(context.Input, "w") ?? 640;
        var h = GetOptionalDouble(context.Input, "h") ?? 240;
        var layer = GetOptionalInt(context.Input, "layer") ?? 2;

        var seg = ast.Segments[FindSegmentIndex(ast, slideId)];
        var node = FindNodeRecursive(seg.Nodes, nodeId)
            ?? throw new ArtifactOperationException("slides.nodeNotFound", $"Node `{nodeId}` was not found on slide `{slideId}`.");
        if (node.Kind == SlideNodeKind.Frame)
            throw new ArtifactOperationException("slides.alreadyAFrame", $"Node `{nodeId}` is already a `::: frame`.");

        var srcBytes = ast.SourceFiles[seg.SourceFile];
        var rawOuter = Encoding.UTF8.GetString(srcBytes, node.OuterSpan.ByteOffset, node.OuterSpan.ByteLength).TrimEnd('\r', '\n');
        var eol = ast.DefaultLineEnding;
        var fence = ComputeSafeColonFence(rawOuter);
        var wrapped = $"{fence} frame {{#{nodeId} x={FmtNum(x)} y={FmtNum(y)} w={FmtNum(w)} h={FmtNum(h)} layer={layer}}}{eol}{rawOuter}{eol}{fence}";
        var updated = SlidesSourcePatcher.SpliceBytes(srcBytes, node.OuterSpan.ByteOffset, node.OuterSpan.ByteLength, Utf8.GetBytes(wrapped));
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updated);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        using var undoDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = slideId, ["nodeId"] = nodeId }.ToJsonString());
        using var outDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = slideId, ["nodeId"] = nodeId }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = new ArtifactUndoOperation("return-to-flow", undoDoc.RootElement.Clone(), $"Promote {nodeId} to frame"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> ReturnToFlowAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var nodeId = GetRequiredString(context.Input, "nodeId");

        var seg = ast.Segments[FindSegmentIndex(ast, slideId)];
        var node = FindNodeRecursive(seg.Nodes, nodeId)
            ?? throw new ArtifactOperationException("slides.nodeNotFound", $"Frame `{nodeId}` was not found on slide `{slideId}`.");
        if (node.Kind != SlideNodeKind.Frame || node.Frame is not { } frame)
            throw new ArtifactOperationException("slides.notAFrame", $"Node `{nodeId}` is not a `::: frame`.");

        var srcBytes = ast.SourceFiles[seg.SourceFile];
        var rawOuter = Encoding.UTF8.GetString(srcBytes, node.OuterSpan.ByteOffset, node.OuterSpan.ByteLength);
        var lines = rawOuter.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var innerLines = lines.Length >= 3 ? lines[1..^1] : Array.Empty<string>();
        var unwrapped = string.Join(ast.DefaultLineEnding, innerLines).Trim();
        var updated = SlidesSourcePatcher.SpliceBytes(srcBytes, node.OuterSpan.ByteOffset, node.OuterSpan.ByteLength, Utf8.GetBytes(unwrapped));
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updated);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        using var undoDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["nodeId"] = nodeId,
            ["x"] = frame.X,
            ["y"] = frame.Y,
            ["w"] = frame.Width,
            ["h"] = frame.Height,
            ["layer"] = frame.Layer,
        }.ToJsonString());
        using var outDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = slideId, ["nodeId"] = nodeId }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = new ArtifactUndoOperation("promote-to-frame", undoDoc.RootElement.Clone(), $"Return {nodeId} to flow"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> SetNodeStyleAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var nodeId = GetRequiredString(context.Input, "nodeId");
        if (!SlidesMarkdownParser.SlideIdRegex().IsMatch(slideId) || !SlidesMarkdownParser.SlideIdRegex().IsMatch(nodeId))
            throw new ArtifactOperationException("slides.invalidInput", "slideId and nodeId must be valid identifiers.");
        _ = FindSegmentIndex(ast, slideId);

        var decls = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (context.Input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("styles", out var stylesEl) && stylesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in stylesEl.EnumerateObject())
            {
                if (!AllowedNodeStyleProperties.Contains(prop.Name))
                    throw new ArtifactOperationException("slides.invalidStyle", $"CSS property `{prop.Name}` is not allowed in `set-node-style`.");
                if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                var val = prop.Value.GetString()?.Trim();
                if (string.IsNullOrEmpty(val)) continue;
                if (val.Length > 160 || val.Contains(';') || val.Contains('{') || val.Contains('}') || val.Contains('<')
                    || val.Contains("url(", StringComparison.OrdinalIgnoreCase)
                    || val.Contains("@import", StringComparison.OrdinalIgnoreCase)
                    || val.Contains("expression(", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArtifactOperationException("slides.invalidStyle", $"Unsafe CSS value for `{prop.Name}`.");
                }
                decls[prop.Name.ToLowerInvariant()] = val;
            }
        }

        var cssPath = ArtifactPath.Combine(context.Folder, "deck.css");
        var existingCss = SlidesMarkdownParser.IsLinkFreeRelativePath(context.Folder, "deck.css", out var safeCssPath) && File.Exists(safeCssPath)
            ? File.ReadAllText(safeCssPath, Encoding.UTF8)
            : string.Empty;

        var startMarker = $"/* alta-node-start:{slideId}:{nodeId} */";
        var endMarker = $"/* alta-node-end:{slideId}:{nodeId} */";
        var previousStyles = ExtractPreviousNodeStyles(existingCss, startMarker, endMarker);

        string updatedCss;
        var startIdx = existingCss.IndexOf(startMarker, StringComparison.Ordinal);
        var endIdx = startIdx >= 0 ? existingCss.IndexOf(endMarker, startIdx, StringComparison.Ordinal) : -1;

        var newBlock = decls.Count == 0
            ? string.Empty
            : $"{startMarker}\n[data-slide-id=\"{slideId}\"] [data-alta-id=\"{nodeId}\"] {{\n"
              + string.Join('\n', decls.Select(static kv => $"  {kv.Key}: {kv.Value};"))
              + $"\n}}\n{endMarker}\n";

        if (startIdx >= 0 && endIdx > startIdx)
        {
            var afterEnd = endIdx + endMarker.Length;
            while (afterEnd < existingCss.Length && (existingCss[afterEnd] == '\r' || existingCss[afterEnd] == '\n')) afterEnd++;
            updatedCss = existingCss[..startIdx] + newBlock + existingCss[afterEnd..];
        }
        else if (newBlock.Length > 0)
        {
            var sep = existingCss.Length > 0 && !existingCss.EndsWith('\n') ? "\n\n" : existingCss.Length > 0 ? "\n" : "";
            updatedCss = existingCss + sep + newBlock;
        }
        else
        {
            updatedCss = existingCss;
        }

        File.WriteAllText(cssPath, updatedCss, Utf8);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { "deck.css" };
        changed.AddRange(compiled.WrittenFiles);

        var undoStyles = new JsonObject();
        foreach (var (k, v) in previousStyles) undoStyles[k] = v;
        using var undoDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["nodeId"] = nodeId,
            ["styles"] = undoStyles,
        }.ToJsonString());
        using var outDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = slideId, ["nodeId"] = nodeId, ["propertyCount"] = decls.Count }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = new ArtifactUndoOperation("set-node-style", undoDoc.RootElement.Clone(), $"Style {nodeId}"),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> SaveLayoutAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var name = GetRequiredString(context.Input, "name").Trim();
        if (!SlidesMarkdownParser.SlideIdRegex().IsMatch(name))
            throw new ArtifactOperationException("slides.invalidInput", $"Invalid layout name `{name}`.");
        var recipe = GetRequiredString(context.Input, "recipe").Trim();
        if (!SlideLayoutRecipes.AllIds.Contains(recipe, StringComparer.OrdinalIgnoreCase))
            throw new ArtifactOperationException("slides.invalidLayout", $"Unknown base recipe `{recipe}`.");

        // Hygiene: capture ONLY recipe base, tone, and chrome settings — NEVER sample slide text, notes, or review comments.
        var tone = GetString(context.Input, "tone") is { Length: > 0 } t && SlidesMarkdownParser.SlideIdRegex().IsMatch(t) ? t : "surface";
        var chrome = GetString(context.Input, "chrome") is "hide" or "inherit" or "show" ? GetString(context.Input, "chrome")! : "inherit";

        var rootBytes = ast.SourceFiles[ast.RootFile];
        var eol = ast.DefaultLineEnding;
        var entryLine = $"  {name}: {{ recipe: {recipe}, tone: {tone}, chrome: {chrome} }}";
        byte[] updatedRoot;

        if (ast.FrontmatterSpan is { } fmSpan)
        {
            var fmText = Encoding.UTF8.GetString(rootBytes, fmSpan.ByteOffset, fmSpan.ByteLength);
            var lines = fmText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
            var closingIdx = lines.FindLastIndex(static l => l == "---");
            if (closingIdx <= 0)
                throw new ArtifactOperationException("slides.unclosedFrontmatter", "Frontmatter closing delimiter was not found.");

            var layoutsIdx = lines.FindIndex(1, closingIdx - 1, static l => l.TrimEnd() == "layouts:");
            if (layoutsIdx >= 0)
            {
                var replaced = false;
                var scan = layoutsIdx + 1;
                while (scan < closingIdx && lines[scan].StartsWith("  ", StringComparison.Ordinal))
                {
                    if (lines[scan].TrimStart().StartsWith(name + ":", StringComparison.Ordinal))
                    {
                        lines[scan] = entryLine;
                        replaced = true;
                        break;
                    }
                    scan++;
                }

                if (!replaced) lines.Insert(scan, entryLine);
            }
            else
            {
                lines.Insert(closingIdx, "layouts:");
                lines.Insert(closingIdx + 1, entryLine);
            }

            updatedRoot = SlidesSourcePatcher.SpliceBytes(rootBytes, fmSpan.ByteOffset, fmSpan.ByteLength, Utf8.GetBytes(string.Join(eol, lines)));
        }
        else
        {
            var header = $"---{eol}slides: 1{eol}layouts:{eol}{entryLine}{eol}---{eol}{eol}";
            updatedRoot = SlidesSourcePatcher.SpliceBytes(rootBytes, ast.HasUtf8Bom ? 3 : 0, 0, Utf8.GetBytes(header));
        }

        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, ast.RootFile), updatedRoot);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { ast.RootFile };
        changed.AddRange(compiled.WrittenFiles);

        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["name"] = name,
            ["recipe"] = recipe,
            ["tone"] = tone,
            ["chrome"] = chrome,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static async ValueTask<ArtifactOperationResult> ApplyEditsAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        if (context.Input is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty("actions", out var actionsEl)
            || actionsEl.ValueKind != JsonValueKind.Array
            || actionsEl.GetArrayLength() == 0)
        {
            throw new ArtifactOperationException("slides.invalidInput", "`actions` must be a non-empty array.");
        }

        if (actionsEl.GetArrayLength() > 32)
            throw new ArtifactOperationException("slides.invalidInput", "`apply-edits` supports at most 32 actions per batch.");

        var dryRun = GetBool(context.Input, "dryRun") ?? false;
        var opLookup = Contribution.Handler!.Operations.ToDictionary(static o => o.Name, StringComparer.Ordinal);

        // Execute all actions against a temporary sandbox copy first so any mid-batch error leaves the real folder untouched.
        var tempStage = Directory.CreateTempSubdirectory("codealta-slides-batch-");
        try
        {
            CopyDirectoryContents(context.Folder, tempStage.FullName);
            var stepOutputs = new JsonArray();
            var allChanged = new HashSet<string>(StringComparer.Ordinal);

            foreach (var action in actionsEl.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (action.ValueKind != JsonValueKind.Object)
                    throw new ArtifactOperationException("slides.invalidInput", "Each batch action must be an object.");

                var opName = GetRequiredString(action, "operation");
                if (string.Equals(opName, "apply-edits", StringComparison.Ordinal))
                    throw new ArtifactOperationException("slides.invalidInput", "Nested `apply-edits` is not allowed.");
                if (!opLookup.TryGetValue(opName, out var opDef))
                    throw new ArtifactOperationException("slides.unknownOperation", $"Unknown slides operation `{opName}` in batch.");

                JsonElement? actionInput = action.TryGetProperty("input", out var inp) && inp.ValueKind != JsonValueKind.Null
                    ? inp.Clone()
                    : null;

                var stagedCtx = new ArtifactOperationContext(tempStage.FullName, context.Manifest, actionInput);
                var res = await opDef.Handler(stagedCtx, ct).ConfigureAwait(false);
                if (res.Changed is not null)
                {
                    foreach (var file in res.Changed) allChanged.Add(file);
                }
                stepOutputs.Add((JsonNode)new JsonObject
                {
                    ["operation"] = opName,
                    ["output"] = res.Output is { } o ? JsonNode.Parse(o.GetRawText()) : null,
                });
            }

            if (!dryRun)
            {
                // Copy updated source/generated files back from the validated staging directory.
                foreach (var rel in allChanged)
                {
                    if (!ArtifactPath.IsSafe(rel)) continue;
                    var srcFile = ArtifactPath.Combine(tempStage.FullName, rel);
                    var dstFile = ArtifactPath.Combine(context.Folder, rel);
                    if (File.Exists(srcFile))
                    {
                        var dir = Path.GetDirectoryName(dstFile);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        File.Copy(srcFile, dstFile, overwrite: true);
                    }
                    else if (File.Exists(dstFile))
                    {
                        File.Delete(dstFile);
                    }
                }
            }

            var finalCompiled = SlidesCompiler.Compile(dryRun ? tempStage.FullName : context.Folder, writeOutputs: !dryRun);
            if (!dryRun)
            {
                foreach (var f in finalCompiled.WrittenFiles) allChanged.Add(f);
            }

            using var outDoc = JsonDocument.Parse(new JsonObject
            {
                ["dryRun"] = dryRun,
                ["appliedCount"] = stepOutputs.Count,
                ["results"] = stepOutputs,
            }.ToJsonString());

            return new ArtifactOperationResult
            {
                Changed = dryRun ? [] : [.. allChanged],
                Output = outDoc.RootElement.Clone(),
                Diagnostics = finalCompiled.Diagnostics,
            };
        }
        finally
        {
            try { tempStage.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static string BuildInsertedBlockMarkdown(
        string kind,
        string nodeId,
        string? customMarkdown,
        string? src,
        string alt,
        double x,
        double y,
        double w,
        double h,
        string eol)
    {
        if (!string.IsNullOrWhiteSpace(customMarkdown))
            return customMarkdown.Trim();

        return kind switch
        {
            "heading" => $"## Section Heading {{#{nodeId}}}",
            "image" => $"![{alt.Replace("]", "", StringComparison.Ordinal)}]({(string.IsNullOrWhiteSpace(src) ? "assets/images/placeholder.png" : src)}) {{#{nodeId}}}",
            "video" => $"<video src=\"{(string.IsNullOrWhiteSpace(src) ? "assets/video/clip.mp4" : src)}\" controls></video>",
            "table" => $"| Metric | Baseline | Target |{eol}| --- | ---: | ---: |{eol}| Latency | 42 ms | 12 ms |{eol}| Throughput | 1.2k/s | 4.8k/s |",
            "shape" => $"::: frame {{#{nodeId} x={FmtNum(x)} y={FmtNum(y)} w={FmtNum(w)} h={FmtNum(h)} layer=2}}{eol}**Highlight**{eol}:::",
            "callout" or "frame" => $"::: frame {{#{nodeId} x={FmtNum(x)} y={FmtNum(y)} w={FmtNum(w)} h={FmtNum(h)} layer=2}}{eol}**Callout:** Key insight goes here.{eol}:::",
            "svg" => $"<svg viewBox=\"0 0 320 140\" width=\"320\" height=\"140\" xmlns=\"http://www.w3.org/2000/svg\">{eol}  <rect x=\"12\" y=\"12\" width=\"296\" height=\"116\" rx=\"16\" fill=\"rgba(56,189,248,0.16)\" stroke=\"#38bdf8\" stroke-width=\"2\" />{eol}  <text x=\"160\" y=\"76\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"20\" font-weight=\"600\">Diagram</text>{eol}</svg>",
            "math" => $"$${eol}E = mc^2{eol}$$",
            "shader" => $"::: shader {{#{nodeId} preset=aurora {(string.IsNullOrWhiteSpace(src) ? "" : $"image=\"{src}\" ")}speed=0.6 still=1500ms}}{eol}:::",
            _ => $"Key point goes here. {{#{nodeId}}}",
        };
    }

    private static SlideNodeAst? FindNodeRecursive(IReadOnlyList<SlideNodeAst>? nodes, string nodeId)
    {
        if (nodes is null) return null;
        foreach (var node in nodes)
        {
            if (string.Equals(node.NodeId, nodeId, StringComparison.Ordinal)) return node;
            if (node.Children is { Count: > 0 } children && FindNodeRecursive(children, nodeId) is { } found)
                return found;
        }
        return null;
    }

    private static HashSet<string> CollectAllNodeIds(IReadOnlyList<SlideNodeAst> nodes)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(IReadOnlyList<SlideNodeAst> list)
        {
            foreach (var n in list)
            {
                ids.Add(n.NodeId);
                if (n.Children is { Count: > 0 } children) Walk(children);
            }
        }
        Walk(nodes);
        return ids;
    }

    private static JsonArray BuildInspectNodesArray(IReadOnlyList<SlideNodeAst> nodes)
    {
        var arr = new JsonArray();
        void Walk(IReadOnlyList<SlideNodeAst> list)
        {
            foreach (var n in list)
            {
                var item = new JsonObject
                {
                    ["id"] = n.NodeId,
                    ["kind"] = n.Kind.ToString(),
                    ["slotName"] = n.SlotName,
                    ["markdown"] = n.MarkdownText,
                    ["spanSha256"] = n.SpanSha256,
                    ["structuralGuardSha256"] = n.StructuralGuardSha256,
                    ["textEditable"] = n.InnerTextSpan is not null,
                };
                if (n.Frame is { } f)
                {
                    item["frame"] = new JsonObject
                    {
                        ["x"] = f.X,
                        ["y"] = f.Y,
                        ["w"] = f.Width,
                        ["h"] = f.Height,
                        ["layer"] = f.Layer,
                        ["rotation"] = f.Rotation,
                    };
                }
                if (n.Motion is { } m)
                {
                    item["motion"] = new JsonObject
                    {
                        ["step"] = m.Step,
                        ["enter"] = m.Enter,
                        ["delay"] = m.Delay,
                        ["duration"] = m.Duration,
                        ["match"] = m.Match,
                        ["stillMs"] = m.StillMs,
                        ["poster"] = m.Poster,
                    };
                }
                if (n.Cells is { Count: > 0 } cells)
                {
                    var cellsArr = new JsonArray();
                    foreach (var c in cells)
                    {
                        cellsArr.Add((JsonNode)new JsonObject
                        {
                            ["row"] = c.Row,
                            ["column"] = c.Column,
                            ["text"] = c.MarkdownText,
                            ["spanSha256"] = c.SpanSha256,
                            ["structuralGuardSha256"] = c.StructuralGuardSha256,
                        });
                    }
                    item["cells"] = cellsArr;
                }
                arr.Add((JsonNode)item);
                if (n.Children is { Count: > 0 } children) Walk(children);
            }
        }
        Walk(nodes);
        return arr;
    }

    private static Dictionary<string, string> ExtractPreviousNodeStyles(string css, string startMarker, string endMarker)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var startIdx = css.IndexOf(startMarker, StringComparison.Ordinal);
        if (startIdx < 0) return result;
        var endIdx = css.IndexOf(endMarker, startIdx, StringComparison.Ordinal);
        if (endIdx <= startIdx) return result;
        var block = css[startIdx..endIdx];
        var openBrace = block.IndexOf('{');
        var closeBrace = block.LastIndexOf('}');
        if (openBrace < 0 || closeBrace <= openBrace) return result;
        foreach (var line in block[(openBrace + 1)..closeBrace].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var k = line[..colon].Trim();
            var v = line[(colon + 1)..].Trim().TrimEnd(';').Trim();
            if (AllowedNodeStyleProperties.Contains(k) && v.Length > 0) result[k] = v;
        }
        return result;
    }

    private static void CopyDirectoryContents(string sourceDir, string targetDir)
    {
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(targetDir, name), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith('.')) continue;
            var nextTarget = Path.Combine(targetDir, name);
            Directory.CreateDirectory(nextTarget);
            CopyDirectoryContents(dir, nextTarget);
        }
    }

    private static string GetRequiredString(JsonElement? input, string key)
        => GetString(input, key) is { Length: > 0 } v ? v : throw new ArtifactOperationException("slides.invalidInput", $"Required string property `{key}` is missing.");

    private static string? TryGetRawString(JsonElement? input, string key)
    {
        if (input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? string.Empty;
        return null;
    }

    private static int GetRequiredInt(JsonElement? input, string key)
        => GetOptionalInt(input, key) ?? throw new ArtifactOperationException("slides.invalidInput", $"Required integer property `{key}` is missing.");

    private static int? GetOptionalInt(JsonElement? input, string key)
    {
        if (input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v))
            return v;
        return null;
    }

    private static double? GetOptionalDouble(JsonElement? input, string key)
    {
        if (input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var v) && double.IsFinite(v))
            return v;
        return null;
    }

    private static string FmtNum(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static ValueTask<ArtifactOperationResult> DetachThemeKeepingLookAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var (changed, copiedAssets, warnings) = SlidesThemeBinding.SnapshotBoundThemeToDeck(context.Folder);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var allChanged = new List<string>(changed);
        allChanged.AddRange(compiled.WrittenFiles);
        var allDiagnostics = new List<ArtifactProblem>(warnings);
        allDiagnostics.AddRange(compiled.Diagnostics);

        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["copiedAssetCount"] = copiedAssets.Count,
            ["warningCount"] = warnings.Count,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = allChanged,
            Output = outDoc.RootElement.Clone(),
            Diagnostics = allDiagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> PreviewExportOpAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var format = GetRequiredString(context.Input, "format");
        JsonElement? opts = context.Input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Object
            ? o
            : null;
        var losses = Export.SlidesPptxExporter.PreviewLosses(context.Folder, format, opts);
        var lossesArr = new JsonArray();
        foreach (var l in losses)
        {
            lossesArr.Add((JsonNode)JsonValue.Create(l.Message)!);
        }
        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["format"] = format,
            ["lossCount"] = losses.Count,
            ["losses"] = lossesArr,
        }.ToJsonString());
        return new(new ArtifactOperationResult
        {
            Output = outDoc.RootElement.Clone(),
            Diagnostics = losses,
        });
    }

    private static string ComputeSafeColonFence(string body)
    {
        var maxRun = 2;
        foreach (var line in body.Split('\n'))
        {
            var trimmed = line.TrimStart();
            var run = 0;
            while (run < trimmed.Length && trimmed[run] == ':') run++;
            if (run > maxRun) maxRun = run;
        }
        return new string(':', maxRun + 1);
    }
}
