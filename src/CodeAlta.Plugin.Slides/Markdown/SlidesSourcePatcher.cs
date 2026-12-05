using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Slides.Markdown;

/// <summary>
/// Byte-exact UTF-8 source patcher for <c>deck.md</c> and <c>slides/*.md</c>. Splices only the targeted byte span,
/// preserving UTF-8 BOM, uniform or mixed line endings, trailing newlines, astral Unicode, and all untouched siblings.
/// </summary>
public static partial class SlidesSourcePatcher
{
    /// <summary>Replaces the inner editable Markdown text span of a node after verifying optimistic-concurrency hashes.</summary>
    public static SourcePatchResult ReplaceTextSpan(
        SlideDocumentAst ast,
        string slideId,
        string nodeId,
        string expectedBeforeHash,
        string? expectedStructuralGuard,
        string newMarkdown)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentException.ThrowIfNullOrWhiteSpace(slideId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedBeforeHash);
        ArgumentNullException.ThrowIfNull(newMarkdown);

        var segment = FindSegment(ast, slideId);
        var node = FindNode(segment.Nodes, nodeId)
            ?? throw new ArtifactOperationException("slides.nodeNotFound", $"Node `{nodeId}` was not found on slide `{slideId}`.");

        if (node.InnerTextSpan is not { } span)
            throw new ArtifactOperationException("slides.notTextEditable", $"Node `{nodeId}` on slide `{slideId}` does not have a directly editable text span.");

        if (!string.Equals(node.SpanSha256, expectedBeforeHash, StringComparison.OrdinalIgnoreCase))
            throw new ArtifactOperationException("conflict.spanChanged", $"Node `{nodeId}` on slide `{slideId}` changed since you started editing.");

        if (expectedStructuralGuard is not null && !string.Equals(node.StructuralGuardSha256, expectedStructuralGuard, StringComparison.OrdinalIgnoreCase))
            throw new ArtifactOperationException("conflict.structureChanged", $"The surrounding layout or parent of `{nodeId}` on slide `{slideId}` changed since you started editing.");

        var originalBytes = GetSourceBytes(ast, span.File);
        var oldSliceBytes = originalBytes.AsSpan(span.ByteOffset, span.ByteLength);
        var oldMarkdown = Encoding.UTF8.GetString(oldSliceBytes);
        var replacementBytes = Encoding.UTF8.GetBytes(newMarkdown);
        var updatedBytes = SpliceBytes(originalBytes, span.ByteOffset, span.ByteLength, replacementBytes);
        var postEditHash = SlidesMarkdownParser.ComputeSha256Hex(replacementBytes);

        var undoPayload = new ReplaceTextUndoInput(slideId, nodeId, postEditHash, node.StructuralGuardSha256, oldMarkdown);
        var undo = new ArtifactUndoOperation(
            "replace-text",
            SlidesJsonContext.ToElement(undoPayload, SlidesJsonContext.Default.ReplaceTextUndoInput),
            $"Edit {nodeId}");

        return new SourcePatchResult(
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { [span.File] = updatedBytes },
            RemovedFiles: [],
            InverseUndo: undo);
    }

    /// <summary>Replaces the Markdown text inside a single pipe-table cell after verifying its byte-span and structural hashes.</summary>
    public static SourcePatchResult SetTableCell(
        SlideDocumentAst ast,
        string slideId,
        string tableId,
        int row,
        int column,
        string expectedBeforeHash,
        string newMarkdown,
        string? expectedStructuralGuard = null)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentException.ThrowIfNullOrWhiteSpace(slideId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedBeforeHash);
        ArgumentNullException.ThrowIfNull(newMarkdown);

        if (newMarkdown.Contains('\n') || newMarkdown.Contains('\r'))
            throw new ArtifactOperationException("slides.invalidCellText", "Pipe-table cells cannot contain raw newline characters; edit the source Markdown directly for multi-line content.");

        var segment = FindSegment(ast, slideId);
        var table = FindNode(segment.Nodes, tableId)
            ?? throw new ArtifactOperationException("slides.nodeNotFound", $"Table `{tableId}` was not found on slide `{slideId}`.");

        if (table.Kind != SlideNodeKind.Table || table.Cells is null)
            throw new ArtifactOperationException("slides.notATable", $"Node `{tableId}` on slide `{slideId}` is not a pipe table.");

        var cell = table.Cells.FirstOrDefault(c => c.Row == row && c.Column == column)
            ?? throw new ArtifactOperationException("slides.cellNotFound", $"Cell ({row}, {column}) was not found in table `{tableId}`.");

        if (!string.Equals(cell.SpanSha256, expectedBeforeHash, StringComparison.OrdinalIgnoreCase))
            throw new ArtifactOperationException("conflict.spanChanged", $"Cell ({row}, {column}) in table `{tableId}` changed since you started editing.");

        if (expectedStructuralGuard is not null && !string.Equals(cell.StructuralGuardSha256, expectedStructuralGuard, StringComparison.OrdinalIgnoreCase))
            throw new ArtifactOperationException("conflict.structureChanged", $"The layout or structure of table `{tableId}` changed since you started editing.");

        var span = cell.InnerTextSpan;
        var originalBytes = GetSourceBytes(ast, span.File);
        var oldMarkdown = Encoding.UTF8.GetString(originalBytes, span.ByteOffset, span.ByteLength);
        var replacementBytes = Encoding.UTF8.GetBytes(newMarkdown);
        var updatedBytes = SpliceBytes(originalBytes, span.ByteOffset, span.ByteLength, replacementBytes);
        var postEditHash = SlidesMarkdownParser.ComputeSha256Hex(replacementBytes);

        var undoPayload = new SetTableCellUndoInput(slideId, tableId, row, column, postEditHash, cell.StructuralGuardSha256, oldMarkdown);
        var undo = new ArtifactUndoOperation(
            "set-cell",
            SlidesJsonContext.ToElement(undoPayload, SlidesJsonContext.Default.SetTableCellUndoInput),
            $"Edit cell ({row + 1}, {column + 1})");

        return new SourcePatchResult(
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { [span.File] = updatedBytes },
            RemovedFiles: [],
            InverseUndo: undo);
    }

    /// <summary>
    /// Updates only the opening attribute fence line of one or more <c>::: frame</c> containers without modifying any
    /// inner SVG, text, caption, or sibling bytes. Rejects duplicate/overlapping targets and records exact original
    /// opening-line bytes in the guarded <see cref="ArtifactUndoOperation"/>.
    /// </summary>
    public static SourcePatchResult PatchFrameAttributes(
        SlideDocumentAst ast,
        string slideId,
        IReadOnlyList<FramePatchItem> items)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentException.ThrowIfNullOrWhiteSpace(slideId);
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            throw new ArtifactOperationException("slides.emptyPatch", "At least one frame patch item is required.");

        var segment = FindSegment(ast, slideId);
        var edits = new List<(SourceSpan Span, byte[] Replacement, FramePatchItem Inverse)>(items.Count);
        var seenNodes = new HashSet<string>(StringComparer.Ordinal);
        string? targetFile = null;

        foreach (var item in items)
        {
            if (!seenNodes.Add(item.NodeId))
                throw new ArtifactOperationException("slides.duplicateFramePatch", $"Frame `{item.NodeId}` appears more than once in the same patch batch.");

            var node = FindNode(segment.Nodes, item.NodeId)
                ?? throw new ArtifactOperationException("slides.nodeNotFound", $"Frame `{item.NodeId}` was not found on slide `{slideId}`.");

            if (node.Kind != SlideNodeKind.Frame || node.OpeningLineSpan is not { } lineSpan || node.Frame is null)
                throw new ArtifactOperationException("slides.notAFrame", $"Node `{item.NodeId}` on slide `{slideId}` is not a `::: frame` container.");

            if (!string.Equals(node.SpanSha256, item.ExpectedOpeningLineSha256, StringComparison.OrdinalIgnoreCase))
                throw new ArtifactOperationException("conflict.spanChanged", $"Frame `{item.NodeId}` changed since the gesture began.");

            if (item.ExpectedStructuralGuard is not null && !string.Equals(node.StructuralGuardSha256, item.ExpectedStructuralGuard, StringComparison.OrdinalIgnoreCase))
                throw new ArtifactOperationException("conflict.structureChanged", $"The layout or parent of frame `{item.NodeId}` changed since the gesture began.");

            targetFile ??= lineSpan.File;
            if (!string.Equals(targetFile, lineSpan.File, StringComparison.Ordinal))
                throw new ArtifactOperationException("slides.crossFileFramePatch", "All frames patched in one slide must belong to the same source file.");

            var sourceBytes = GetSourceBytes(ast, lineSpan.File);
            var oldLine = Encoding.UTF8.GetString(sourceBytes, lineSpan.ByteOffset, lineSpan.ByteLength);
            var newLine = item.RawOpeningLine is not null
                ? ValidateRawOpeningLine(item.RawOpeningLine)
                : RewriteFrameOpeningLine(oldLine, item);
            var newLineBytes = Encoding.UTF8.GetBytes(newLine);
            var postEditHash = SlidesMarkdownParser.ComputeSha256Hex(newLineBytes);

            // Store the exact original opening-line bytes so Undo restores quoted values, absent keys, and formatting byte-identically.
            var inverse = new FramePatchItem(
                NodeId: item.NodeId,
                ExpectedOpeningLineSha256: postEditHash,
                ExpectedStructuralGuard: node.StructuralGuardSha256,
                RawOpeningLine: oldLine);

            edits.Add((lineSpan, newLineBytes, inverse));
        }

        // Sort ascending to verify zero overlapping spans before applying from highest byte offset downward.
        edits.Sort(static (a, b) => a.Span.ByteOffset.CompareTo(b.Span.ByteOffset));
        for (var i = 1; i < edits.Count; i++)
        {
            var prevEnd = edits[i - 1].Span.ByteOffset + edits[i - 1].Span.ByteLength;
            if (edits[i].Span.ByteOffset < prevEnd)
                throw new ArtifactOperationException("slides.overlappingPatch", "Frame patch batch contains overlapping source spans.");
        }

        var updatedBytes = GetSourceBytes(ast, targetFile!);
        for (var i = edits.Count - 1; i >= 0; i--)
        {
            var edit = edits[i];
            updatedBytes = SpliceBytes(updatedBytes, edit.Span.ByteOffset, edit.Span.ByteLength, edit.Replacement);
        }

        var inverseItems = edits.Select(static e => e.Inverse).ToArray();
        var undoPayload = new PatchFramesUndoInput(slideId, inverseItems);
        var undo = new ArtifactUndoOperation(
            "set-frames",
            SlidesJsonContext.ToElement(undoPayload, SlidesJsonContext.Default.PatchFramesUndoInput),
            "Move/resize frame");

        return new SourcePatchResult(
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { [targetFile!] = updatedBytes },
            RemovedFiles: [],
            InverseUndo: undo);
    }

    /// <summary>Extracts an inline slide segment byte-identically into a child <c>slides/*.md</c> file (create-only destination).</summary>
    public static SourcePatchResult ExtractSlide(SlideDocumentAst ast, string slideId, string targetRelativePath)
    {
        ArgumentNullException.ThrowIfNull(ast);
        var segment = FindSegment(ast, slideId);
        if (segment.IsIncluded)
            throw new ArtifactOperationException("slides.alreadyExtracted", $"Slide `{slideId}` is already extracted in `{segment.SourceFile}`.");

        if (!targetRelativePath.StartsWith("slides/", StringComparison.Ordinal)
            || !targetRelativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || !ArtifactPath.IsSafe(targetRelativePath)
            || ArtifactPath.ForbiddenReason(targetRelativePath) is not null)
        {
            throw new ArtifactOperationException("slides.invalidInclude", $"Target path `{targetRelativePath}` must be a safe `.md` path under `slides/`.");
        }

        if (ast.SourceFiles.Keys.Any(k => string.Equals(k, targetRelativePath, StringComparison.OrdinalIgnoreCase)))
            throw new ArtifactOperationException("slides.includeExists", $"Target path `{targetRelativePath}` already exists in this deck.");

        if (Directory.Exists(ast.ArtifactFolder))
        {
            var diskTarget = ArtifactPath.Combine(ast.ArtifactFolder, targetRelativePath);
            if (File.Exists(diskTarget))
                throw new ArtifactOperationException("slides.includeExists", $"Target path `{targetRelativePath}` already exists on disk; choose a new filename.");
        }

        var rootBytes = GetSourceBytes(ast, ast.RootFile);
        var slideBytes = rootBytes.AsSpan(segment.ContentSpan.ByteOffset, segment.ContentSpan.ByteLength).ToArray();
        var directive = $"{ast.DefaultLineEnding}<!-- include src=\"{targetRelativePath}\" -->{ast.DefaultLineEnding}{ast.DefaultLineEnding}";
        var directiveBytes = Encoding.UTF8.GetBytes(directive);
        var updatedRoot = SpliceBytes(rootBytes, segment.RootDirectiveSpan.ByteOffset, segment.RootDirectiveSpan.ByteLength, directiveBytes);

        var undoPayload = new ExtractSlideUndoInput(slideId);
        var undo = new ArtifactUndoOperation(
            "inline-slide",
            SlidesJsonContext.ToElement(undoPayload, SlidesJsonContext.Default.ExtractSlideUndoInput),
            $"Inline {slideId}");

        return new SourcePatchResult(
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [ast.RootFile] = updatedRoot,
                [targetRelativePath] = slideBytes,
            },
            RemovedFiles: [],
            InverseUndo: undo);
    }

    /// <summary>
    /// Inlines an included <c>slides/*.md</c> file back into <c>deck.md</c>, preserving byte-identity for extracted
    /// slides and ensuring blank-line separation from adjacent <c>---</c> delimiters for hand-authored child files.
    /// </summary>
    public static SourcePatchResult InlineSlide(SlideDocumentAst ast, string slideId)
    {
        ArgumentNullException.ThrowIfNull(ast);
        var segment = FindSegment(ast, slideId);
        if (!segment.IsIncluded)
            throw new ArtifactOperationException("slides.alreadyInline", $"Slide `{slideId}` is already inline in `{ast.RootFile}`.");

        var rootBytes = GetSourceBytes(ast, ast.RootFile);
        var childBytes = GetSourceBytes(ast, segment.SourceFile);
        var childSlice = childBytes.AsSpan(segment.ContentSpan.ByteOffset, segment.ContentSpan.ByteLength).ToArray();

        // Ensure blank-line separation from neighboring `---` delimiters when inlining a hand-authored child file
        // that omits leading or trailing blank lines (without altering bytes that already have clean separation).
        var eolBytes = Encoding.UTF8.GetBytes(ast.DefaultLineEnding);
        var hasLeadingBoundary = segment.LeadingDelimiterSpan is not null || ast.FrontmatterSpan is not null;
        var hasTrailingBoundary = segment.RootDirectiveSpan.ByteOffset + segment.RootDirectiveSpan.ByteLength < rootBytes.Length;

        var needsLeadingBlank = hasLeadingBoundary && !StartsWithLineBreak(childSlice);
        var needsTrailingNewline = hasTrailingBoundary && !EndsWithLineBreak(childSlice);
        var needsTrailingBlank = hasTrailingBoundary && !EndsWithBlankLine(childSlice);

        byte[] splicedChild;
        if (!needsLeadingBlank && !needsTrailingNewline && !needsTrailingBlank)
        {
            splicedChild = childSlice;
        }
        else
        {
            using var ms = new MemoryStream(childSlice.Length + 8);
            if (needsLeadingBlank) ms.Write(eolBytes);
            ms.Write(childSlice);
            if (needsTrailingNewline) ms.Write(eolBytes);
            if (needsTrailingBlank) ms.Write(eolBytes);
            splicedChild = ms.ToArray();
        }

        var updatedRoot = SpliceBytes(rootBytes, segment.RootDirectiveSpan.ByteOffset, segment.RootDirectiveSpan.ByteLength, splicedChild);

        var undoPayload = new InlineSlideUndoInput(slideId, segment.SourceFile);
        var undo = new ArtifactUndoOperation(
            "extract-slide",
            SlidesJsonContext.ToElement(undoPayload, SlidesJsonContext.Default.InlineSlideUndoInput),
            $"Extract {slideId}");

        return new SourcePatchResult(
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { [ast.RootFile] = updatedRoot },
            RemovedFiles: [segment.SourceFile],
            InverseUndo: undo);
    }

    private static string ValidateRawOpeningLine(string rawLine)
    {
        if (rawLine.Contains('\n') || rawLine.Contains('\r') || !rawLine.TrimStart().StartsWith(":::", StringComparison.Ordinal))
            throw new ArtifactOperationException("slides.invalidOpeningLine", "Frame opening line must be a single `::: frame` fence line.");
        return rawLine;
    }

    private static bool StartsWithLineBreak(ReadOnlySpan<byte> bytes)
        => bytes.Length > 0 && (bytes[0] == (byte)'\n' || (bytes[0] == (byte)'\r' && bytes.Length > 1 && bytes[1] == (byte)'\n'));

    private static bool EndsWithLineBreak(ReadOnlySpan<byte> bytes)
        => bytes.Length > 0 && bytes[^1] == (byte)'\n';

    private static bool EndsWithBlankLine(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2 || bytes[^1] != (byte)'\n') return false;
        var prev = bytes.Length >= 2 && bytes[^2] == (byte)'\r' ? bytes.Length - 3 : bytes.Length - 2;
        return prev >= 0 && bytes[prev] == (byte)'\n';
    }

    private static string RewriteFrameOpeningLine(string line, FramePatchItem item)
    {
        var braceStart = line.IndexOf('{');
        var braceEnd = line.LastIndexOf('}');
        if (braceStart < 0 || braceEnd <= braceStart)
        {
            var sb = new StringBuilder(line.TrimEnd()).Append(" {");
            AppendNumericAttr(sb, "x", item.X);
            AppendNumericAttr(sb, "y", item.Y);
            AppendNumericAttr(sb, "w", item.Width);
            AppendNumericAttr(sb, "h", item.Height);
            AppendIntAttr(sb, "layer", item.Layer);
            AppendNumericAttr(sb, "rotate", item.Rotation);
            sb.Append('}');
            return sb.ToString();
        }

        var inner = line.Substring(braceStart + 1, braceEnd - braceStart - 1);
        if (item.X.HasValue) inner = UpsertAttribute(inner, "x", FormatNumber(item.X.Value));
        if (item.Y.HasValue) inner = UpsertAttribute(inner, "y", FormatNumber(item.Y.Value));
        if (item.Width.HasValue) inner = UpsertAttribute(inner, "w", FormatNumber(item.Width.Value));
        if (item.Height.HasValue) inner = UpsertAttribute(inner, "h", FormatNumber(item.Height.Value));
        if (item.Layer.HasValue) inner = UpsertAttribute(inner, "layer", item.Layer.Value.ToString(CultureInfo.InvariantCulture));
        if (item.Rotation.HasValue) inner = UpsertAttribute(inner, "rotate", FormatNumber(item.Rotation.Value));

        return string.Concat(line.AsSpan(0, braceStart + 1), inner, line.AsSpan(braceEnd));
    }

    private static string UpsertAttribute(string inner, string key, string value)
    {
        var pattern = new Regex($@"(?<prefix>(?:^|\s)){Regex.Escape(key)}=(?:""[^""]*""|'[^']*'|[^\s}}]+)", RegexOptions.CultureInvariant);
        if (pattern.IsMatch(inner))
        {
            return pattern.Replace(inner, m => $"{m.Groups["prefix"].Value}{key}={value}", 1);
        }

        return inner.Length == 0 ? $"{key}={value}" : $"{inner} {key}={value}";
    }

    private static void AppendNumericAttr(StringBuilder sb, string key, double? value)
    {
        if (!value.HasValue) return;
        if (sb[^1] != '{') sb.Append(' ');
        sb.Append(key).Append('=').Append(FormatNumber(value.Value));
    }

    private static void AppendIntAttr(StringBuilder sb, string key, int? value)
    {
        if (!value.HasValue) return;
        if (sb[^1] != '{') sb.Append(' ');
        sb.Append(key).Append('=').Append(value.Value.ToString(CultureInfo.InvariantCulture));
    }

    private static string FormatNumber(double value)
        => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);

    private static SlideSegmentAst FindSegment(SlideDocumentAst ast, string slideId)
        => ast.Segments.FirstOrDefault(s => string.Equals(s.SlideId, slideId, StringComparison.Ordinal))
            ?? throw new ArtifactOperationException("slides.notFound", $"Slide `{slideId}` was not found.");

    private static SlideNodeAst? FindNode(IReadOnlyList<SlideNodeAst> nodes, string nodeId)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.NodeId, nodeId, StringComparison.Ordinal)) return node;
            if (node.Children is { Count: > 0 } children && FindNode(children, nodeId) is { } found)
                return found;
        }

        return null;
    }

    private static byte[] GetSourceBytes(SlideDocumentAst ast, string file)
        => ast.SourceFiles.TryGetValue(file, out var bytes)
            ? bytes
            : throw new ArtifactOperationException("slides.fileNotFound", $"Source file `{file}` was not loaded in the deck AST.");

    internal static byte[] SpliceBytes(byte[] source, int offset, int length, ReadOnlySpan<byte> replacement)
    {
        var result = new byte[source.Length - length + replacement.Length];
        source.AsSpan(0, offset).CopyTo(result);
        replacement.CopyTo(result.AsSpan(offset));
        source.AsSpan(offset + length).CopyTo(result.AsSpan(offset + replacement.Length));
        return result;
    }
}
