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
    private static readonly System.Collections.Frozen.FrozenSet<string> AllowedNodeStyleProperties = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        "color", "background", "background-color", "font-family", "font-size", "font-weight",
        "line-height", "letter-spacing", "text-align", "border", "border-radius", "opacity",
        "padding", "box-shadow", "object-fit",
    ], StringComparer.OrdinalIgnoreCase);

    private static ValueTask<ArtifactOperationResult> ReplaceTextAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var nodeId = GetRequiredString(context.Input, "nodeId");
        var beforeHash = GetRequiredString(context.Input, "beforeHash");
        var structuralGuard = GetString(context.Input, "structuralGuard") ?? GetString(context.Input, "beforeStructureHash");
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
        var structuralGuard = GetString(context.Input, "structuralGuard") ?? GetString(context.Input, "beforeStructureHash");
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

        // Identify the actual parsed node ID inside the inserted byte range (handles table/video/SVG/math/raw Markdown).
        var resolvedNodeId = nodeId;
        var updatedSeg = compiled.Ast.Segments.FirstOrDefault(s => string.Equals(s.SlideId, slideId, StringComparison.Ordinal));
        if (updatedSeg is not null)
        {
            var foundInRange = FindFirstNodeInByteRange(updatedSeg.Nodes, insertOffset, insertOffset + payload.Length);
            if (foundInRange is not null) resolvedNodeId = foundInRange.NodeId;
        }

        // Guarded byte-exact inverse: removes exact inserted bytes (including any slot wrapper & whitespace) only if unchanged.
        var undo = CreatePatchSpanUndo(seg.SourceFile, insertOffset, payload.Length, payload, [], $"Insert {kind}");
        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["nodeId"] = resolvedNodeId,
            ["kind"] = kind,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = undo,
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
        var rawSpans = new List<SourceSpan>(nodeIds.Count);
        foreach (var id in nodeIds.Distinct(StringComparer.Ordinal))
        {
            var node = FindNodeRecursive(seg.Nodes, id)
                ?? throw new ArtifactOperationException("slides.nodeNotFound", $"Node `{id}` was not found on slide `{slideId}`.");
            rawSpans.Add(node.OuterSpan);
        }

        // Collapse contained child spans into their owning container span; reject partial overlaps.
        rawSpans.Sort(static (a, b) =>
        {
            var cmp = a.ByteOffset.CompareTo(b.ByteOffset);
            return cmp != 0 ? cmp : b.ByteLength.CompareTo(a.ByteLength);
        });
        var spans = new List<SourceSpan>(rawSpans.Count);
        foreach (var sp in rawSpans)
        {
            if (spans.Count > 0)
            {
                var prev = spans[^1];
                var prevEnd = prev.ByteOffset + prev.ByteLength;
                var spEnd = sp.ByteOffset + sp.ByteLength;
                if (sp.ByteOffset >= prev.ByteOffset && spEnd <= prevEnd)
                {
                    // Completely contained inside an already-selected ancestor container.
                    continue;
                }
                if (sp.ByteOffset < prevEnd)
                {
                    throw new ArtifactOperationException("slides.overlappingSelection", "Selected node spans partially overlap and cannot be deleted together.");
                }
            }
            spans.Add(sp);
        }

        var srcBytes = ast.SourceFiles[seg.SourceFile];
        var contentEndLimit = seg.NotesSpan is { } ns
            ? ns.ByteOffset
            : seg.ContentSpan.ByteOffset + seg.ContentSpan.ByteLength;

        // Compute the bounding range [minStart, maxEnd) so we can emit a single guarded byte-exact Undo/Redo patch-span.
        var deletionRanges = new List<(int Start, int End)>(spans.Count);
        for (var i = 0; i < spans.Count; i++)
        {
            var sp = spans[i];
            var end = sp.ByteOffset + sp.ByteLength;
            var upperBound = i + 1 < spans.Count ? spans[i + 1].ByteOffset : contentEndLimit;
            // Absorb at most one trailing line ending (CRLF or LF) belonging to the deleted block — never eat blank lines or `---`.
            if (end < upperBound && srcBytes[end] == (byte)'\r') end++;
            if (end < upperBound && srcBytes[end] == (byte)'\n') end++;
            deletionRanges.Add((sp.ByteOffset, end));
        }

        var minStart = deletionRanges[0].Start;
        var maxEnd = deletionRanges[^1].End;
        var originalRegion = srcBytes.AsSpan(minStart, maxEnd - minStart).ToArray();

        var updated = srcBytes;
        for (var i = deletionRanges.Count - 1; i >= 0; i--)
        {
            var (start, end) = deletionRanges[i];
            updated = SlidesSourcePatcher.SpliceBytes(updated, start, end - start, []);
        }

        var newRegionLen = updated.Length - (srcBytes.Length - originalRegion.Length);
        var newRegionBytes = updated.AsSpan(minStart, newRegionLen).ToArray();

        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updated);
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        var undo = CreatePatchSpanUndo(seg.SourceFile, minStart, newRegionLen, newRegionBytes, originalRegion, $"Delete {spans.Count} node(s)");
        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["deletedCount"] = spans.Count,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = undo,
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

        // Mint a distinct wrapper frame ID so the wrapper and its child NEVER collide on the same ID!
        var existingIds = CollectAllNodeIds(seg.Nodes);
        var frameId = MintUniqueSlideId(existingIds, "frame");

        var srcBytes = ast.SourceFiles[seg.SourceFile];
        var originalBytes = srcBytes.AsSpan(node.OuterSpan.ByteOffset, node.OuterSpan.ByteLength).ToArray();
        var rawOuter = Encoding.UTF8.GetString(originalBytes).TrimEnd('\r', '\n');
        var eol = ast.DefaultLineEnding;
        var fence = ComputeSafeColonFence(rawOuter);
        var wrapped = $"{fence} frame {{#{frameId} x={FmtNum(x)} y={FmtNum(y)} w={FmtNum(w)} h={FmtNum(h)} layer={layer}}}{eol}{rawOuter}{eol}{fence}";
        var wrappedBytes = Utf8.GetBytes(wrapped);
        var updated = SlidesSourcePatcher.SpliceBytes(srcBytes, node.OuterSpan.ByteOffset, node.OuterSpan.ByteLength, wrappedBytes);
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updated);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        var undo = CreatePatchSpanUndo(seg.SourceFile, node.OuterSpan.ByteOffset, wrappedBytes.Length, wrappedBytes, originalBytes, $"Promote {nodeId} to frame");
        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["slideId"] = slideId,
            ["nodeId"] = frameId,
            ["frameId"] = frameId,
            ["childNodeId"] = nodeId,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = undo,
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
        if (node.Kind != SlideNodeKind.Frame || node.Frame is null)
            throw new ArtifactOperationException("slides.notAFrame", $"Node `{nodeId}` is not a `::: frame`.");

        var srcBytes = ast.SourceFiles[seg.SourceFile];
        var originalFencedBytes = srcBytes.AsSpan(node.OuterSpan.ByteOffset, node.OuterSpan.ByteLength).ToArray();
        var rawOuter = Encoding.UTF8.GetString(originalFencedBytes);
        var lines = rawOuter.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var innerLines = lines.Length >= 3 ? lines[1..^1] : Array.Empty<string>();
        var unwrapped = string.Join(ast.DefaultLineEnding, innerLines).Trim();
        var unwrappedBytes = Utf8.GetBytes(unwrapped);
        var updated = SlidesSourcePatcher.SpliceBytes(srcBytes, node.OuterSpan.ByteOffset, node.OuterSpan.ByteLength, unwrappedBytes);
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updated);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        // Guarded byte-exact inverse restores the EXACT original fenced frame source (preserving #id, rotation, motion attrs).
        var undo = CreatePatchSpanUndo(seg.SourceFile, node.OuterSpan.ByteOffset, unwrappedBytes.Length, unwrappedBytes, originalFencedBytes, $"Return {nodeId} to flow");
        using var outDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = slideId, ["nodeId"] = nodeId }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = undo,
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> PatchSpanAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var sourceFile = GetRequiredString(context.Input, "sourceFile").Replace('\\', '/');
        if (!ArtifactPath.IsSafe(sourceFile)
            || (!string.Equals(sourceFile, SlidesMarkdownParser.RootFileName, StringComparison.Ordinal) && !sourceFile.StartsWith("slides/", StringComparison.Ordinal))
            || !SlidesMarkdownParser.IsLinkFreeRelativePath(context.Folder, sourceFile, out var fullPath)
            || !File.Exists(fullPath))
        {
            throw new ArtifactOperationException("slides.invalidInput", $"Source file `{sourceFile}` is not a valid deck Markdown file.");
        }

        var byteOffset = GetRequiredInt(context.Input, "byteOffset");
        var deleteLength = GetRequiredInt(context.Input, "deleteLength");
        var expectedSha = GetRequiredString(context.Input, "expectedSpanSha256");
        var replacementBase64 = TryGetRawString(context.Input, "replacementBase64")
            ?? throw new ArtifactOperationException("slides.invalidInput", "Required string property `replacementBase64` is missing.");
        var label = GetString(context.Input, "label") ?? "Restore span";

        byte[] replacementBytes;
        try
        {
            replacementBytes = Convert.FromBase64String(replacementBase64);
        }
        catch (FormatException)
        {
            throw new ArtifactOperationException("slides.invalidInput", "`replacementBase64` is not valid base64.");
        }

        var srcBytes = File.ReadAllBytes(fullPath);
        if (byteOffset < 0 || deleteLength < 0 || byteOffset + deleteLength > srcBytes.Length)
            throw new ArtifactOperationException("conflict.spanChanged", "Target byte span is no longer valid in the current source file.");

        var currentSlice = srcBytes.AsSpan(byteOffset, deleteLength).ToArray();
        var currentSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(currentSlice));
        if (!string.Equals(currentSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            throw new ArtifactOperationException("conflict.spanChanged", "Target source span changed since the undo operation was recorded.");

        var updated = SlidesSourcePatcher.SpliceBytes(srcBytes, byteOffset, deleteLength, replacementBytes);
        File.WriteAllBytes(fullPath, updated);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        EnsureNoFatalRootErrors(compiled.Ast);

        var changed = new List<string> { sourceFile };
        changed.AddRange(compiled.WrittenFiles);

        var redo = CreatePatchSpanUndo(sourceFile, byteOffset, replacementBytes.Length, replacementBytes, currentSlice, label);
        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["sourceFile"] = sourceFile,
            ["byteOffset"] = byteOffset,
            ["writtenBytes"] = replacementBytes.Length,
        }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = redo,
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ArtifactUndoOperation CreatePatchSpanUndo(
        string sourceFile,
        int byteOffset,
        int deleteLength,
        byte[] postEditSliceBytes,
        byte[] restoreOriginalBytes,
        string label)
    {
        var expectedSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(postEditSliceBytes));
        using var undoDoc = JsonDocument.Parse(new JsonObject
        {
            ["sourceFile"] = sourceFile,
            ["byteOffset"] = byteOffset,
            ["deleteLength"] = deleteLength,
            ["expectedSpanSha256"] = expectedSha,
            ["replacementBase64"] = Convert.ToBase64String(restoreOriginalBytes),
            ["label"] = label,
        }.ToJsonString());
        return new ArtifactUndoOperation("patch-span", undoDoc.RootElement.Clone(), label);
    }

    /// <summary>The bytes of <c>deck.md</c> and of every included <c>slides/*.md</c> before a structural edit.</summary>
    private static Dictionary<string, byte[]> SnapshotSources(SlideDocumentAst ast)
        => new(ast.SourceFiles, StringComparer.Ordinal);

    /// <summary>
    /// Builds the guarded inverse of a structural edit: every source file the edit changed, created or removed goes
    /// back to its bytes of <paramref name="before"/>, and only while it still holds the bytes of <paramref name="after"/>.
    /// Null when the edit changed no source file.
    /// </summary>
    private static ArtifactUndoOperation? CreateRestoreSourcesUndo(
        IReadOnlyDictionary<string, byte[]> before,
        IReadOnlyDictionary<string, byte[]> after,
        string label)
    {
        var files = new JsonArray();
        foreach (var path in before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            before.TryGetValue(path, out var was);
            after.TryGetValue(path, out var now);
            if (was is not null && now is not null && was.AsSpan().SequenceEqual(now)) continue;
            files.Add((JsonNode)new JsonObject
            {
                ["path"] = path,
                ["expectedSha256"] = now is null ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(now)),
                ["contentBase64"] = was is null ? null : Convert.ToBase64String(was),
            });
        }

        if (files.Count == 0) return null;
        using var undoDoc = JsonDocument.Parse(new JsonObject { ["files"] = files, ["label"] = label }.ToJsonString());
        return new ArtifactUndoOperation("restore-sources", undoDoc.RootElement.Clone(), label);
    }

    private static ValueTask<ArtifactOperationResult> RestoreSourcesAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        if (context.Input is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty("files", out var filesEl)
            || filesEl.ValueKind != JsonValueKind.Array
            || filesEl.GetArrayLength() == 0)
        {
            throw new ArtifactOperationException("slides.invalidInput", "`files` must be a non-empty array.");
        }

        var label = GetString(context.Input, "label") ?? "Restore sources";
        var plan = new List<(string Path, string FullPath, byte[]? Current, byte[]? Restore)>(filesEl.GetArrayLength());
        foreach (var el in filesEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
                throw new ArtifactOperationException("slides.invalidInput", "Each restored file must be an object.");

            var path = GetRequiredString(el, "path").Replace('\\', '/');
            var isRoot = string.Equals(path, SlidesMarkdownParser.RootFileName, StringComparison.Ordinal);
            var isSlideFile = path.StartsWith("slides/", StringComparison.Ordinal) && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            // A path whose file is not there yet is still checked for links: only a missing component leaves its full path.
            var linkFree = SlidesMarkdownParser.IsLinkFreeRelativePath(context.Folder, path, out var fullPath);
            if ((!isRoot && !isSlideFile) || (!linkFree && fullPath.Length == 0))
                throw new ArtifactOperationException("slides.invalidInput", $"Source file `{path}` is not a valid deck Markdown file.");

            var current = linkFree && File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;
            var currentSha = current is null ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(current));
            if (!string.Equals(currentSha, GetString(el, "expectedSha256"), StringComparison.OrdinalIgnoreCase))
                throw new ArtifactOperationException("conflict.spanChanged", $"`{path}` changed since the undo operation was recorded.");

            byte[]? restore = null;
            if (TryGetRawString(el, "contentBase64") is { } base64)
            {
                try
                {
                    restore = Convert.FromBase64String(base64);
                }
                catch (FormatException)
                {
                    throw new ArtifactOperationException("slides.invalidInput", "`contentBase64` is not valid base64.");
                }
            }

            if (restore is null && isRoot)
                throw new ArtifactOperationException("slides.invalidInput", "`deck.md` cannot be removed.");
            plan.Add((path, fullPath, current, restore));
        }

        foreach (var (_, fullPath, _, restore) in plan)
        {
            if (restore is null)
            {
                if (File.Exists(fullPath)) File.Delete(fullPath);
                continue;
            }

            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(fullPath, restore);
        }

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        EnsureNoFatalRootErrors(compiled.Ast);

        var changed = new List<string>(plan.Select(static p => p.Path));
        changed.AddRange(compiled.WrittenFiles);
        var left = plan.Where(static p => p.Current is not null).ToDictionary(static p => p.Path, static p => p.Current!, StringComparer.Ordinal);
        var restored = plan.Where(static p => p.Restore is not null).ToDictionary(static p => p.Path, static p => p.Restore!, StringComparer.Ordinal);
        using var outDoc = JsonDocument.Parse(new JsonObject { ["restoredCount"] = plan.Count }.ToJsonString());

        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = CreateRestoreSourcesUndo(left, restored, label),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static SlideNodeAst? FindFirstNodeInByteRange(IReadOnlyList<SlideNodeAst> nodes, int start, int end)
    {
        foreach (var n in nodes)
        {
            if (n.OuterSpan.ByteOffset >= start && n.OuterSpan.ByteOffset + n.OuterSpan.ByteLength <= end)
                return n;
            if (n.Children is { Count: > 0 } children)
            {
                var found = FindFirstNodeInByteRange(children, start, end);
                if (found is not null) return found;
            }
        }
        return null;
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
                if (!IsValidNodeStyleValue(prop.Name, val))
                {
                    throw new ArtifactOperationException("slides.invalidStyle", $"Unsafe or invalid CSS value for `{prop.Name}`.");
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
                var layoutsIndent = CountLeadingSpaces(lines[layoutsIdx]);
                var replaced = false;
                var scan = layoutsIdx + 1;
                while (scan < closingIdx)
                {
                    var line = lines[scan];
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        scan++;
                        continue;
                    }
                    var indent = CountLeadingSpaces(line);
                    if (indent <= layoutsIndent) break;

                    var trimmed = line.TrimStart();
                    if (trimmed.StartsWith(name + ":", StringComparison.Ordinal))
                    {
                        // Remove the key line AND all nested multiline child lines belonging to this mapping entry!
                        var removeEnd = scan + 1;
                        while (removeEnd < closingIdx)
                        {
                            var childLine = lines[removeEnd];
                            if (string.IsNullOrWhiteSpace(childLine))
                            {
                                removeEnd++;
                                continue;
                            }
                            if (CountLeadingSpaces(childLine) <= indent) break;
                            removeEnd++;
                        }
                        lines.RemoveRange(scan, removeEnd - scan);
                        lines.Insert(scan, entryLine);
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
        var reparsed = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(reparsed);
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
            "chart" => $"::: chart {{#{nodeId} type=column title=\"Quarterly Growth\"}}{eol}| Quarter | Revenue | Target |{eol}| --- | ---: | ---: |{eol}| Q1 | 120 | 110 |{eol}| Q2 | 148 | 135 |{eol}| Q3 | 172 | 160 |{eol}| Q4 | 215 | 190 |{eol}:::",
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
                if (n.Shader is { } sh)
                {
                    item["shader"] = new JsonObject
                    {
                        ["preset"] = sh.Preset,
                        ["image"] = sh.Image,
                        ["poster"] = sh.Poster,
                        ["speed"] = sh.Speed,
                        ["intensity"] = sh.Intensity,
                        ["opacity"] = sh.Opacity,
                        ["stillMs"] = sh.StillMs,
                        ["hasCustomGlsl"] = !string.IsNullOrWhiteSpace(sh.CustomFragmentGlsl),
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
        // 1. Snapshot styles & affirmative-rights redistributable assets into deck.css + assets/theme/ BEFORE removal.
        var (changed, copiedAssets, warnings) = SlidesThemeBinding.SnapshotBoundThemeToDeck(context.Folder);
        var allChanged = new List<string>(changed);

        // 2. Atomically remove the `theme` binding from artifact.json and delete `inputs/theme/` inside this staged transaction.
        var manifestPath = ArtifactPath.Combine(context.Folder, ArtifactManifest.FileName);
        if (File.Exists(manifestPath))
        {
            var manifestNode = JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)) as JsonObject;
            if (manifestNode?["uses"] is JsonArray usesArr)
            {
                var remaining = new JsonArray();
                foreach (var entry in usesArr)
                {
                    if (entry is JsonObject obj && string.Equals(obj["slot"]?.GetValue<string>(), "theme", StringComparison.Ordinal))
                        continue;
                    if (entry is not null) remaining.Add(entry.DeepClone());
                }

                if (remaining.Count == 0) manifestNode.Remove("uses");
                else manifestNode["uses"] = remaining;

                File.WriteAllText(manifestPath, manifestNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", Utf8);
                allChanged.Add(ArtifactManifest.FileName);
            }
        }

        var themeDir = ArtifactPath.Combine(context.Folder, "inputs/theme");
        if (Directory.Exists(themeDir))
        {
            Directory.Delete(themeDir, recursive: true);
            allChanged.Add("inputs/theme");
        }
        var inputsDir = ArtifactPath.Combine(context.Folder, "inputs");
        if (Directory.Exists(inputsDir) && !Directory.EnumerateFileSystemEntries(inputsDir).Any())
        {
            Directory.Delete(inputsDir, recursive: false);
        }

        // 3. Recompile ONCE against the now-standalone deck!
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
        {
            throw new ArtifactOperationException(
                "slides.fatalCompileError",
                $"Could not detach theme because deck has fatal source errors: {compiled.Diagnostics[0].Message}");
        }

        allChanged.AddRange(compiled.WrittenFiles);
        var allDiagnostics = new List<ArtifactProblem>(warnings);
        allDiagnostics.AddRange(compiled.Diagnostics);

        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["detached"] = true,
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

    private static ValueTask<ArtifactOperationResult> SetMotionAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var slideId = GetRequiredString(context.Input, "slideId");
        var nodeId = GetRequiredString(context.Input, "nodeId");
        var seg = ast.Segments[FindSegmentIndex(ast, slideId)];
        var node = FindNodeRecursive(seg.Nodes, nodeId)
            ?? throw new ArtifactOperationException("slides.nodeNotFound", $"Node `{nodeId}` was not found on slide `{slideId}`.");

        if (node.OpeningLineSpan is not { } openSpan)
            throw new ArtifactOperationException("slides.notAContainer", $"Node `{nodeId}` must be a container (`::: block`, `::: frame`, or `::: shader`) to edit motion/shader attributes directly.");

        var srcBytes = ast.SourceFiles[seg.SourceFile];
        var origLineBytes = srcBytes.AsSpan(openSpan.ByteOffset, openSpan.ByteLength).ToArray();
        var origLine = Encoding.UTF8.GetString(origLineBytes);
        var eolSuffix = origLine.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : origLine.EndsWith('\n') ? "\n" : "";
        var cleanLine = origLine.TrimEnd('\r', '\n');

        var braceOpen = cleanLine.IndexOf('{');
        var braceClose = cleanLine.LastIndexOf('}');
        var prefix = braceOpen >= 0 ? cleanLine[..braceOpen].TrimEnd() : cleanLine.TrimEnd();

        var attrs = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (node.RawAttributes is not null)
        {
            foreach (var (k, v) in node.RawAttributes)
            {
                if (!string.Equals(k, "id", StringComparison.OrdinalIgnoreCase))
                    attrs[k] = v;
            }
        }

        void UpdateStringAttr(string inputKey, string attrKey, string[]? allowed = null)
        {
            if (context.Input is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(inputKey, out var prop)) return;
            if (prop.ValueKind == JsonValueKind.Null) { attrs.Remove(attrKey); return; }
            var val = prop.GetString()?.Trim();
            if (string.IsNullOrEmpty(val)) { attrs.Remove(attrKey); return; }
            if (allowed is not null && !allowed.Contains(val, StringComparer.OrdinalIgnoreCase))
                throw new ArtifactOperationException("slides.invalidInput", $"Invalid value `{val}` for `{inputKey}`.");
            attrs[attrKey] = val;
        }

        void UpdateNumAttr(string inputKey, string attrKey, string suffix = "")
        {
            if (context.Input is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(inputKey, out var prop)) return;
            if (prop.ValueKind == JsonValueKind.Null) { attrs.Remove(attrKey); return; }
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d) && double.IsFinite(d))
                attrs[attrKey] = FmtNum(d) + suffix;
        }

        UpdateStringAttr("enter", "enter", ["fade", "rise", "pop", "slide-in", "grow", "none"]);
        UpdateNumAttr("step", "step");
        if (context.Input is { ValueKind: JsonValueKind.Object } objDelay && objDelay.TryGetProperty("delay", out var delayEl))
        {
            if (delayEl.ValueKind == JsonValueKind.Null || string.IsNullOrWhiteSpace(delayEl.GetString())) attrs.Remove("delay");
            else if (SlidesMarkdownParser.TryNormalizeCssTimeMs(delayEl.GetString(), out var normDelay)) attrs["delay"] = normDelay;
            else throw new ArtifactOperationException("slides.invalidInput", "Invalid CSS time for `delay` (expected e.g. 150ms or 0.5s, 0..60000ms).");
        }
        if (context.Input is { ValueKind: JsonValueKind.Object } objDur && objDur.TryGetProperty("duration", out var durEl))
        {
            if (durEl.ValueKind == JsonValueKind.Null || string.IsNullOrWhiteSpace(durEl.GetString())) attrs.Remove("duration");
            else if (SlidesMarkdownParser.TryNormalizeCssTimeMs(durEl.GetString(), out var normDur)) attrs["duration"] = normDur;
            else throw new ArtifactOperationException("slides.invalidInput", "Invalid CSS time for `duration` (expected e.g. 450ms or 0.5s, 0..60000ms).");
        }
        UpdateStringAttr("match", "match");
        UpdateNumAttr("stillMs", "still", "ms");
        if (node.Kind == SlideNodeKind.Shader)
        {
            UpdateStringAttr("preset", "preset", [.. SlidesShaderRuntime.BuiltInPresets]);
            if (context.Input is { ValueKind: JsonValueKind.Object } objImg && objImg.TryGetProperty("image", out var imgEl))
            {
                if (imgEl.ValueKind == JsonValueKind.Null || string.IsNullOrWhiteSpace(imgEl.GetString())) attrs.Remove("image");
                else if (SlidesShaderRuntime.IsSafeShaderAssetPath(imgEl.GetString())) attrs["image"] = imgEl.GetString()!.Trim().Replace('\\', '/');
                else throw new ArtifactOperationException("slides.invalidInput", "Shader `image` must be a local `assets/...` path.");
            }
            if (context.Input is { ValueKind: JsonValueKind.Object } objPost && objPost.TryGetProperty("poster", out var postEl))
            {
                if (postEl.ValueKind == JsonValueKind.Null || string.IsNullOrWhiteSpace(postEl.GetString())) attrs.Remove("poster");
                else if (SlidesShaderRuntime.IsSafeShaderAssetPath(postEl.GetString())) attrs["poster"] = postEl.GetString()!.Trim().Replace('\\', '/');
                else throw new ArtifactOperationException("slides.invalidInput", "Shader `poster` must be a local `assets/...` path.");
            }
            UpdateNumAttr("speed", "speed");
            UpdateNumAttr("intensity", "intensity");
            UpdateNumAttr("opacity", "opacity");
        }

        var parts = new List<string>();
        // Never materialize an auto-generated anonymous node ID back into Markdown source, or subsequent anonymous nodes shift IDs.
        if (node.HasExplicitId)
            parts.Add($"#{node.NodeId}");
        foreach (var (k, v) in attrs)
        {
            var needsQuotes = v.Contains(' ') || v.Contains('/') || v.Contains(':');
            parts.Add(needsQuotes ? $"{k}=\"{v.Replace("\"", "", StringComparison.Ordinal)}\"" : $"{k}={v}");
        }

        var newLine = parts.Count > 0 ? $"{prefix} {{{string.Join(' ', parts)}}}{eolSuffix}" : $"{prefix}{eolSuffix}";
        var newLineBytes = Utf8.GetBytes(newLine);
        var updated = SlidesSourcePatcher.SpliceBytes(srcBytes, openSpan.ByteOffset, openSpan.ByteLength, newLineBytes);
        File.WriteAllBytes(ArtifactPath.Combine(context.Folder, seg.SourceFile), updated);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { seg.SourceFile };
        changed.AddRange(compiled.WrittenFiles);

        var undo = CreatePatchSpanUndo(seg.SourceFile, openSpan.ByteOffset, newLineBytes.Length, newLineBytes, origLineBytes, $"Update motion on {nodeId}");
        using var outDoc = JsonDocument.Parse(new JsonObject { ["slideId"] = slideId, ["nodeId"] = nodeId }.ToJsonString());
        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = undo,
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static async ValueTask<ArtifactOperationResult> DuplicateForMagicMoveAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var slideId = GetRequiredString(context.Input, "slideId");
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var seg = ast.Segments[FindSegmentIndex(ast, slideId)];

        // 1. Collect ALL existing match keys across the parsed deck snapshot so newly allocated keys never collide.
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        void CollectMatchKeys(IReadOnlyList<SlideNodeAst> list)
        {
            foreach (var n in list)
            {
                if (!string.IsNullOrWhiteSpace(n.Motion?.Match)) usedKeys.Add(n.Motion.Match);
                if (n.Children is { Count: > 0 } ch) CollectMatchKeys(ch);
            }
        }
        foreach (var s in ast.Segments) CollectMatchKeys(s.Nodes);

        // Assign fresh match keys to unmatched top-level frames in reverse byte offset order from the single parsed snapshot.
        var matchCounter = 1;
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var unmatchedFrames = seg.Nodes
            .Where(static n => n.Kind == SlideNodeKind.Frame && string.IsNullOrWhiteSpace(n.Motion?.Match) && n.OpeningLineSpan is not null)
            .OrderByDescending(static n => n.OpeningLineSpan!.Value.ByteOffset)
            .ToList();
        if (unmatchedFrames.Count > 0)
        {
            var srcPath = ArtifactPath.Combine(context.Folder, seg.SourceFile);
            var srcBytes = File.ReadAllBytes(srcPath);
            foreach (var frame in unmatchedFrames)
            {
                string nextKey;
                do { nextKey = $"mm-{matchCounter++}"; } while (!usedKeys.Add(nextKey));
                var openSpan = frame.OpeningLineSpan!.Value;
                var origLine = Encoding.UTF8.GetString(srcBytes, openSpan.ByteOffset, openSpan.ByteLength);
                var eolSuffix = origLine.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : origLine.EndsWith('\n') ? "\n" : string.Empty;
                var cleanLine = origLine[..(origLine.Length - eolSuffix.Length)];
                var braceOpen = cleanLine.IndexOf('{');
                var braceClose = cleanLine.LastIndexOf('}');
                var updatedLine = (braceOpen >= 0 && braceClose > braceOpen)
                    ? $"{cleanLine[..braceClose].TrimEnd()} match={nextKey}}}{eolSuffix}"
                    : $"{cleanLine.TrimEnd()} {{match={nextKey}}}{eolSuffix}";
                srcBytes = SlidesSourcePatcher.SpliceBytes(srcBytes, openSpan.ByteOffset, openSpan.ByteLength, Utf8.GetBytes(updatedLine));
            }
            File.WriteAllBytes(srcPath, srcBytes);
            changed.Add(seg.SourceFile);
        }

        // 2. Duplicate the slide right after the source slide.
        using var dupIn = JsonDocument.Parse(new JsonObject { ["ids"] = new JsonArray((JsonNode)JsonValue.Create(slideId)!) }.ToJsonString());
        var dupRes = await DuplicateSlidesAsync(new ArtifactOperationContext(context.Folder, context.Manifest, dupIn.RootElement), ct).ConfigureAwait(false);
        foreach (var c in dupRes.Changed ?? []) changed.Add(c);
        var createdId = dupRes.Output!.Value.GetProperty("createdIds")[0].GetString()!;

        // 3. Set `transition="magic"` on the newly duplicated incoming slide.
        using var transIn = JsonDocument.Parse(new JsonObject { ["id"] = createdId, ["transition"] = "magic" }.ToJsonString());
        var transRes = await SetSlideAsync(new ArtifactOperationContext(context.Folder, context.Manifest, transIn.RootElement), ct).ConfigureAwait(false);
        foreach (var c in transRes.Changed ?? []) changed.Add(c);

        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["sourceSlideId"] = slideId,
            ["createdSlideId"] = createdId,
            ["transition"] = "magic",
        }.ToJsonString());

        return new ArtifactOperationResult
        {
            Changed = [.. changed],
            Output = outDoc.RootElement.Clone(),
            Diagnostics = transRes.Diagnostics,
        };
    }

    private static ValueTask<ArtifactOperationResult> SaveStoryboardAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        if (context.Input is not { ValueKind: JsonValueKind.Object } obj)
            throw new ArtifactOperationException("slides.invalidInput", "Object input is required.");

        var replaceAll = obj.TryGetProperty("replaceAll", out var raEl) && raEl.ValueKind == JsonValueKind.True;
        var removeFile = obj.TryGetProperty("removeFile", out var rmEl) && rmEl.ValueKind == JsonValueKind.True;
        var hasPositions = obj.TryGetProperty("positions", out var posEl) && posEl.ValueKind == JsonValueKind.Array;
        if (!removeFile && !hasPositions)
            throw new ArtifactOperationException("slides.invalidInput", "`positions` array is required.");

        var validSlideIds = new HashSet<string>(ast.Segments.Select(static s => s.SlideId), StringComparer.Ordinal);
        var sbPath = ArtifactPath.Combine(context.Folder, SlidesStoryboardYaml.FileName);
        if (File.Exists(sbPath) || Directory.Exists(sbPath))
        {
            if (!SlidesMarkdownParser.IsLinkFreeRelativePath(context.Folder, SlidesStoryboardYaml.FileName, out var safeSb))
                throw new ArtifactOperationException("slides.invalidPath", "storyboard.yaml cannot be a symbolic link or outside the artifact folder.");
            sbPath = safeSb;
        }

        var hadFileBefore = File.Exists(sbPath);
        var priorPositions = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
        if (hadFileBefore)
        {
            var existingText = File.ReadAllText(sbPath, Encoding.UTF8);
            if (!SlidesStoryboardYaml.TryRead(existingText, out priorPositions, out var parseErr))
                throw new ArtifactOperationException("slides.invalidStoryboard", parseErr ?? "Existing storyboard.yaml is malformed; refusing to overwrite.");
        }

        var merged = replaceAll
            ? new SortedDictionary<string, (int X, int Y)>(StringComparer.Ordinal)
            : new SortedDictionary<string, (int X, int Y)>(priorPositions.Where(kv => validSlideIds.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal), StringComparer.Ordinal);

        if (!removeFile && hasPositions)
        {
            foreach (var item in posEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = GetRequiredString(item, "id");
                if (!validSlideIds.Contains(id)) continue;
                var rawX = GetOptionalDouble(item, "x") ?? 0;
                var rawY = GetOptionalDouble(item, "y") ?? 0;
                if (!double.IsFinite(rawX) || !double.IsFinite(rawY))
                    throw new ArtifactOperationException("slides.invalidInput", "Storyboard coordinates must be finite numbers.");
                var x = (int)Math.Clamp(Math.Round(rawX), -100_000, 100_000);
                var y = (int)Math.Clamp(Math.Round(rawY), -100_000, 100_000);
                merged[id] = (x, y);
            }
        }

        if (removeFile)
        {
            if (File.Exists(sbPath)) File.Delete(sbPath);
        }
        else
        {
            File.WriteAllText(sbPath, SlidesStoryboardYaml.Serialize(merged), Utf8);
        }

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { SlidesStoryboardYaml.FileName };
        changed.AddRange(compiled.WrittenFiles);

        var priorArr = new JsonArray();
        foreach (var (id, (px, py)) in priorPositions)
        {
            priorArr.Add((JsonNode)new JsonObject { ["id"] = id, ["x"] = px, ["y"] = py });
        }
        var undoObj = hadFileBefore
            ? new JsonObject { ["positions"] = priorArr, ["replaceAll"] = true }
            : new JsonObject { ["positions"] = new JsonArray(), ["removeFile"] = true };
        using var undoDoc = JsonDocument.Parse(undoObj.ToJsonString());

        using var outDoc = JsonDocument.Parse(new JsonObject { ["savedCount"] = removeFile ? 0 : merged.Count }.ToJsonString());
        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = new ArtifactUndoOperation("save-storyboard", undoDoc.RootElement.Clone()),
            Diagnostics = compiled.Diagnostics,
        });
    }

    private static ValueTask<ArtifactOperationResult> ApplyStoryboardOrderAsync(ArtifactOperationContext context, CancellationToken ct)
    {
        var ast = SlidesMarkdownParser.Parse(context.Folder);
        EnsureNoFatalRootErrors(ast);
        var requested = GetStringArray(context.Input, "orderedIds");
        var dryRun = context.Input is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty("dryRun", out var dr)
            && dr.ValueKind == JsonValueKind.True;

        var beforeOrder = ast.Segments.Select(static s => s.SlideId).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var afterOrder = new List<string>(beforeOrder.Count);
        foreach (var id in requested)
        {
            if (beforeOrder.Contains(id, StringComparer.Ordinal) && seen.Add(id))
                afterOrder.Add(id);
        }
        foreach (var id in beforeOrder)
        {
            if (seen.Add(id)) afterOrder.Add(id);
        }

        var changedCount = 0;
        for (var i = 0; i < beforeOrder.Count; i++)
        {
            if (!string.Equals(beforeOrder[i], afterOrder[i], StringComparison.Ordinal)) changedCount++;
        }

        var beforeArr = new JsonArray();
        foreach (var id in beforeOrder) beforeArr.Add((JsonNode)JsonValue.Create(id)!);
        var afterArr = new JsonArray();
        foreach (var id in afterOrder) afterArr.Add((JsonNode)JsonValue.Create(id)!);

        if (dryRun || changedCount == 0)
        {
            using var dryDoc = JsonDocument.Parse(new JsonObject
            {
                ["dryRun"] = dryRun,
                ["changedCount"] = changedCount,
                ["beforeOrder"] = beforeArr,
                ["afterOrder"] = afterArr,
            }.ToJsonString());
            return new(new ArtifactOperationResult { Output = dryDoc.RootElement.Clone() });
        }

        var rootPath = ArtifactPath.Combine(context.Folder, SlidesMarkdownParser.RootFileName);
        var origDeckBytes = File.ReadAllBytes(rootPath);

        // Reorder deck.md cleanly in exact afterOrder sequence, preserving includes and separators.
        var entries = ExtractRootSegmentEntries(ast);
        var byId = new Dictionary<string, string>(ast.Segments.Count, StringComparer.Ordinal);
        for (var i = 0; i < ast.Segments.Count; i++)
        {
            byId[ast.Segments[i].SlideId] = entries[i];
        }
        var reorderedEntries = afterOrder.Select(id => byId[id]).ToList();
        WriteRootFromEntries(context.Folder, ast, reorderedEntries);
        var newDeckBytes = File.ReadAllBytes(rootPath);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        var changed = new List<string> { SlidesMarkdownParser.RootFileName };
        changed.AddRange(compiled.WrittenFiles);

        var undo = CreatePatchSpanUndo(
            SlidesMarkdownParser.RootFileName,
            0,
            newDeckBytes.Length,
            newDeckBytes,
            origDeckBytes,
            "Restore deck slide order");

        using var outDoc = JsonDocument.Parse(new JsonObject
        {
            ["dryRun"] = false,
            ["changedCount"] = changedCount,
            ["beforeOrder"] = beforeArr,
            ["afterOrder"] = afterArr,
        }.ToJsonString());
        return new(new ArtifactOperationResult
        {
            Changed = changed,
            Output = outDoc.RootElement.Clone(),
            Undo = undo,
            Diagnostics = compiled.Diagnostics,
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

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ') count++;
        return count;
    }

    private static bool IsValidNodeStyleValue(string propertyName, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 160) return false;
        // Reject CSS comments, backslash escapes, statement/block delimiters, HTML tags, at-rules, and resource functions.
        if (value.Contains("/*", StringComparison.Ordinal)
            || value.Contains("*/", StringComparison.Ordinal)
            || value.Contains('\\')
            || value.Contains(';')
            || value.Contains('{')
            || value.Contains('}')
            || value.Contains('<')
            || value.Contains('>')
            || value.Contains('@')
            || value.Contains('\r')
            || value.Contains('\n'))
        {
            return false;
        }

        // Only allow approved CSS functions (`var`, `rgb`, `rgba`, `hsl`, `hsla`, `oklch`, `oklab`, `color-mix`, `linear-gradient`, `calc`).
        foreach (Match m in CssFunctionCallRegex().Matches(value))
        {
            var fn = m.Groups[1].Value;
            if (!ApprovedCssFunctions.Contains(fn)) return false;
        }

        return propertyName.ToLowerInvariant() switch
        {
            "color" or "background-color" => CssColorValueRegex().IsMatch(value),
            "background" => CssBackgroundValueRegex().IsMatch(value),
            "font-size" or "line-height" or "letter-spacing" or "border-radius" or "padding" => CssLengthListRegex().IsMatch(value),
            "font-weight" => CssFontWeightRegex().IsMatch(value),
            "text-align" => value is "left" or "center" or "right" or "justify" or "start" or "end" or "inherit",
            "opacity" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var op) && op is >= 0 and <= 1,
            "object-fit" => value is "contain" or "cover" or "fill" or "none" or "scale-down",
            "font-family" => CssFontFamilyRegex().IsMatch(value),
            "border" or "box-shadow" => CssBorderOrShadowRegex().IsMatch(value),
            _ => false,
        };
    }

    private static readonly System.Collections.Frozen.FrozenSet<string> ApprovedCssFunctions = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        "var", "rgb", "rgba", "hsl", "hsla", "oklch", "oklab", "color-mix", "linear-gradient", "calc",
    ], StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"([a-zA-Z_-][a-zA-Z0-9_-]*)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex CssFunctionCallRegex();

    [GeneratedRegex(@"^(?:#[0-9a-fA-F]{3,8}|(?:transparent|currentcolor|inherit|white|black|none)|(?:var|rgb|rgba|hsl|hsla|oklch|oklab|color-mix)\([a-zA-Z0-9\s,.\-%#/()]+\))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssColorValueRegex();

    [GeneratedRegex(@"^(?:#[0-9a-fA-F]{3,8}|(?:transparent|currentcolor|inherit|white|black|none)|(?:var|rgb|rgba|hsl|hsla|oklch|oklab|color-mix|linear-gradient)\([a-zA-Z0-9\s,.\-%#/()]+\))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssBackgroundValueRegex();

    [GeneratedRegex(@"^(?:(?:0|-?\d+(?:\.\d+)?(?:px|em|rem|%|vw|vh|pt|ch)?|normal|inherit|auto|var\(--[a-zA-Z0-9_-]+(?:\s*,\s*[^()]+)?\)|calc\([0-9a-zA-Z\s.+\-*/%()]+\))(?:\s+|$)){1,4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssLengthListRegex();

    [GeneratedRegex(@"^(?:normal|bold|bolder|lighter|inherit|[1-9]00)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssFontWeightRegex();

    [GeneratedRegex(@"^(?:var\(--[a-zA-Z0-9_-]+\)|[a-zA-Z0-9\s,'""\-]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex CssFontFamilyRegex();

    [GeneratedRegex(@"^(?:none|inherit|[a-zA-Z0-9\s,.\-%#()]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex CssBorderOrShadowRegex();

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
