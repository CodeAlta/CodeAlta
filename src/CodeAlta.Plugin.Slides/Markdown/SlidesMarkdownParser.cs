using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Compile;
using Markdig;
using Markdig.Extensions.CustomContainers;
using Markdig.Extensions.GenericAttributes;
using Markdig.Extensions.Tables;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using SharpYaml.Model;

namespace CodeAlta.Plugin.Slides.Markdown;

/// <summary>
/// Pure UTF-8 byte-span parser for <c>deck.md</c> and included <c>slides/*.md</c> files using Markdig and SharpYaml
/// without reflection. Preserves exact UTF-8 byte offsets across BOM, mixed line endings, and astral Unicode.
/// </summary>
public static partial class SlidesMarkdownParser
{
    /// <summary>Default root Markdown filename for a slides artifact.</summary>
    public const string RootFileName = "deck.md";

    private const int MaxYamlDepth = 16;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseCustomContainers()
        .UseGenericAttributes()
        .UsePreciseSourceLocation()
        .Build();

    /// <summary>Parses a slides artifact folder starting from <c>deck.md</c> and resolving any <c>slides/*.md</c> includes.</summary>
    /// <param name="artifactFolder">Full path to the artifact folder.</param>
    /// <returns>The parsed <see cref="SlideDocumentAst"/> including exact byte spans and any diagnostics.</returns>
    public static SlideDocumentAst Parse(string artifactFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactFolder);
        var fullFolder = System.IO.Path.GetFullPath(artifactFolder);
        if (!IsLinkFreeRelativePath(fullFolder, RootFileName, out var deckPath) || !File.Exists(deckPath))
        {
            return new SlideDocumentAst(
                fullFolder,
                RootFileName,
                HasUtf8Bom: false,
                DefaultLineEnding: "\n",
                FrontmatterSpan: null,
                Frontmatter: DefaultFrontmatter(),
                Segments: [],
                SourceFiles: new Dictionary<string, byte[]>(StringComparer.Ordinal),
                Diagnostics: [new ArtifactProblem("slides.missingDeck", $"Required root deck file `{RootFileName}` was not found or is a symbolic link.", RootFileName)]);
        }

        var rootBytes = File.ReadAllBytes(deckPath);
        return ParseBytes(fullFolder, rootBytes, relPath =>
        {
            if (!IsLinkFreeRelativePath(fullFolder, relPath, out var resolved) || !File.Exists(resolved))
                return null;
            return File.ReadAllBytes(resolved);
        });
    }

    /// <summary>
    /// Validates that <paramref name="relPath"/> resolves strictly inside <paramref name="rootFolder"/> and that
    /// neither the target file nor any intermediate directory component is a symbolic link or reparse point.
    /// </summary>
    internal static bool IsLinkFreeRelativePath(string rootFolder, string relPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relPath) || !ArtifactPath.IsSafe(relPath))
            return false;

        try
        {
            var normalizedRoot = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(rootFolder));
            var combined = ArtifactPath.Combine(normalizedRoot, relPath);
            var resolvedFull = System.IO.Path.GetFullPath(combined);
            if (!resolvedFull.StartsWith(normalizedRoot + System.IO.Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return false;
            }

            var current = normalizedRoot;
            var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                current = System.IO.Path.Combine(current, parts[i]);
                var isLast = i == parts.Length - 1;
                FileSystemInfo info = isLast ? new FileInfo(current) : new DirectoryInfo(current);
                if (!info.Exists)
                {
                    fullPath = resolvedFull;
                    return false;
                }

                if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            }

            fullPath = resolvedFull;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Parses a deck from raw UTF-8 bytes and an optional child-file resolver (ideal for in-memory tests).</summary>
    internal static SlideDocumentAst ParseBytes(
        string artifactFolder,
        byte[] rootBytes,
        Func<string, byte[]?>? resolveIncludeBytes = null)
    {
        var diagnostics = new List<ArtifactProblem>();
        var sourceFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [RootFileName] = rootBytes,
        };

        var hasBom = HasUtf8Bom(rootBytes);
        var bomLength = hasBom ? 3 : 0;
        var defaultEol = DetectDefaultLineEnding(rootBytes.AsSpan(bomLength));
        var lines = ScanLines(rootBytes, bomLength);

        var bodyStartLineIndex = 0;
        SourceSpan? frontmatterSpan = null;
        var frontmatter = DefaultFrontmatter();

        if (lines.Count > 0 && IsExactDashDelimiter(rootBytes, lines[0]))
        {
            var closingIdx = -1;
            for (var i = 1; i < lines.Count; i++)
            {
                if (IsExactDashDelimiter(rootBytes, lines[i]))
                {
                    closingIdx = i;
                    break;
                }
            }

            if (closingIdx > 0)
            {
                var fmStart = lines[0].ByteOffset;
                var fmEnd = lines[closingIdx].EndWithEol;
                frontmatterSpan = new SourceSpan(RootFileName, fmStart, fmEnd - fmStart, 1, closingIdx + 1);
                var yamlStart = lines[0].EndWithEol;
                var yamlLen = Math.Max(0, lines[closingIdx].ByteOffset - yamlStart);
                var yamlText = Encoding.UTF8.GetString(rootBytes, yamlStart, yamlLen);
                frontmatter = ParseFrontmatter(yamlText, diagnostics);
                bodyStartLineIndex = closingIdx + 1;
            }
            else
            {
                diagnostics.Add(new ArtifactProblem("slides.unclosedFrontmatter", "Frontmatter starting at line 1 of `deck.md` has no closing `---` delimiter.", RootFileName));
            }
        }

        // Split remaining lines into top-level slide segments using a grammar-aware line scanner.
        var rawSegments = SplitTopLevelSegments(rootBytes, lines, bodyStartLineIndex);
        var segments = new List<SlideSegmentAst>(rawSegments.Count);
        var seenSlideIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIncludes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rawSegments.Count; i++)
        {
            var raw = rawSegments[i];
            var segText = Encoding.UTF8.GetString(rootBytes, raw.ByteOffset, raw.ByteLength);
            var trimmed = segText.Trim();
            if (trimmed.Length == 0 && rawSegments.Count == 1 && raw.LeadingDelimiterSpan is null)
            {
                continue;
            }

            var rootDirectiveSpan = new SourceSpan(RootFileName, raw.ByteOffset, raw.ByteLength, raw.StartLine, raw.EndLine);
            var includeMatch = IncludeDirectiveRegex().Match(trimmed);
            if (includeMatch.Success)
            {
                var includeRel = includeMatch.Groups["src"].Value.Trim();
                if (!ValidateIncludePath(includeRel, seenIncludes, diagnostics, raw.StartLine))
                {
                    continue;
                }

                seenIncludes.Add(includeRel);
                var childBytes = resolveIncludeBytes?.Invoke(includeRel);
                if (childBytes is null)
                {
                    diagnostics.Add(new ArtifactProblem("slides.missingInclude", $"Included slide file `{includeRel}` does not exist or is a symbolic link.", includeRel));
                    continue;
                }

                sourceFiles[includeRel] = childBytes;
                var childBom = HasUtf8Bom(childBytes) ? 3 : 0;
                var childSpan = new SourceSpan(includeRel, childBom, childBytes.Length - childBom, 1, CountLines(childBytes, childBom));
                var childSegment = ParseSingleSlideSegment(
                    index: segments.Count,
                    sourceFile: includeRel,
                    isIncluded: true,
                    rootDirectiveSpan: rootDirectiveSpan,
                    leadingDelimiterSpan: raw.LeadingDelimiterSpan,
                    fileBytes: childBytes,
                    contentSpan: childSpan,
                    defaultLayout: frontmatter.Defaults.Layout,
                    seenSlideIds: seenSlideIds,
                    diagnostics: diagnostics);
                segments.Add(childSegment);
            }
            else
            {
                var segment = ParseSingleSlideSegment(
                    index: segments.Count,
                    sourceFile: RootFileName,
                    isIncluded: false,
                    rootDirectiveSpan: rootDirectiveSpan,
                    leadingDelimiterSpan: raw.LeadingDelimiterSpan,
                    fileBytes: rootBytes,
                    contentSpan: rootDirectiveSpan,
                    defaultLayout: frontmatter.Defaults.Layout,
                    seenSlideIds: seenSlideIds,
                    diagnostics: diagnostics);
                segments.Add(segment);
            }
        }

        return new SlideDocumentAst(
            artifactFolder,
            RootFileName,
            hasBom,
            defaultEol,
            frontmatterSpan,
            frontmatter,
            segments,
            sourceFiles,
            diagnostics);
    }

    private static SlideSegmentAst ParseSingleSlideSegment(
        int index,
        string sourceFile,
        bool isIncluded,
        SourceSpan rootDirectiveSpan,
        SourceSpan? leadingDelimiterSpan,
        byte[] fileBytes,
        SourceSpan contentSpan,
        string defaultLayout,
        HashSet<string> seenSlideIds,
        List<ArtifactProblem> diagnostics)
    {
        var sliceBytes = fileBytes.AsSpan(contentSpan.ByteOffset, contentSpan.ByteLength);
        var sliceText = Encoding.UTF8.GetString(sliceBytes);
        var contentHash = ComputeSha256Hex(sliceBytes);

        // Guard against nested includes inside child files.
        if (isIncluded && IncludeDirectiveRegex().IsMatch(sliceText.Trim()))
        {
            diagnostics.Add(new ArtifactProblem("slides.nestedInclude", $"Nested include directives are forbidden inside `{sourceFile}`.", sourceFile));
        }

        // Check for optional per-slide header comment on the first non-blank line.
        SlideHeaderAttrs header = new();
        SourceSpan? headerCommentSpan = null;
        var utf16ToUtf8 = BuildUtf16ToUtf8Map(sliceText);
        var parseStartChar = 0;

        var firstLineInfo = FindFirstNonBlankLine(sliceText);
        if (firstLineInfo is { } first)
        {
            var lineTrimmed = sliceText.AsSpan(first.StartChar, first.LengthChar).Trim().ToString();
            var headerMatch = SlideHeaderRegex().Match(lineTrimmed);
            if (headerMatch.Success)
            {
                header = ParseSlideHeaderAttributes(headerMatch.Groups["attrs"].Value);
                var headerStartByte = contentSpan.ByteOffset + utf16ToUtf8[first.StartChar];
                var headerEndByte = contentSpan.ByteOffset + utf16ToUtf8[first.StartChar + first.LengthChar];
                var headerLine = contentSpan.StartLine + first.LineOffset;
                headerCommentSpan = new SourceSpan(sourceFile, headerStartByte, headerEndByte - headerStartByte, headerLine, headerLine);
                parseStartChar = first.NextLineStartChar;
            }
        }

        var hasExplicitId = !string.IsNullOrWhiteSpace(header.Id);
        var slideId = hasExplicitId ? header.Id! : $"slide-{index + 1}";
        if (hasExplicitId && !SlideIdRegex().IsMatch(slideId))
        {
            diagnostics.Add(new ArtifactProblem("slides.invalidSlideId", $"Slide id `{slideId}` does not match `^[A-Za-z][A-Za-z0-9_-]{{0,63}}$`.", sourceFile));
            slideId = $"slide-{index + 1}";
            hasExplicitId = false;
        }
        else if (ArtifactPath.ForbiddenReason($"generated/slides/{slideId}.html") is { } forbidden)
        {
            diagnostics.Add(new ArtifactProblem("slides.reservedSlideId", $"Slide id `{slideId}` is not portable: {forbidden}.", sourceFile));
        }

        if (!seenSlideIds.Add(slideId))
        {
            diagnostics.Add(new ArtifactProblem("slides.duplicateSlideId", $"Duplicate slide id `{slideId}` (IDs must be unique case-insensitively).", sourceFile));
        }

        // Parse the slide body with Markdig preserving exact source locations.
        var mdText = sliceText.Substring(parseStartChar);
        var mdStartLineOffset = CountNewlines(sliceText.AsSpan(0, parseStartChar));
        var doc = Markdig.Markdown.Parse(mdText, Pipeline);

        var nodes = new List<SlideNodeAst>();
        SourceSpan? notesSpan = null;
        string? notesMarkdown = null;
        var seenNotes = false;
        var anonCounter = 0;

        var effectiveLayout = string.IsNullOrWhiteSpace(header.Layout) ? defaultLayout : header.Layout!;
        var siblingIndex = 0;
        var topCount = doc.Count;
        foreach (var block in doc)
        {
            if (block is CustomContainer container && string.Equals(container.Info, "notes", StringComparison.OrdinalIgnoreCase))
            {
                if (seenNotes)
                {
                    diagnostics.Add(new ArtifactProblem("slides.duplicateNotes", $"Slide `{slideId}` has more than one top-level `::: notes` block.", sourceFile));
                    siblingIndex++;
                    continue;
                }

                seenNotes = true;
                var outerSpan = MapMarkdigSpan(sourceFile, contentSpan, utf16ToUtf8, parseStartChar, mdStartLineOffset, sliceText, block.Span);
                notesSpan = outerSpan;
                notesMarkdown = ExtractContainerInnerText(mdText, container);
                siblingIndex++;
                continue;
            }

            var node = ConvertBlock(
                block,
                slideId,
                effectiveLayout,
                parentSlot: null,
                parentKey: slideId,
                siblingIndex: siblingIndex,
                siblingCount: topCount,
                sourceFile,
                contentSpan,
                utf16ToUtf8,
                parseStartChar,
                mdStartLineOffset,
                sliceText,
                mdText,
                fileBytes,
                ref anonCounter,
                diagnostics);
            if (node is not null)
            {
                nodes.Add(node);
            }

            siblingIndex++;
        }

        // Normalize slide-header `shader="..."` shorthand into the same AST Shader node as `::: shader`.
        if (!string.IsNullOrWhiteSpace(header.Shader)
            && !nodes.Any(static n => n.Kind == SlideNodeKind.Shader)
            && headerCommentSpan is { } hdrSpan)
        {
            var shaderMeta = new ShaderMetadata(
                Preset: header.Shader.Trim().ToLowerInvariant(),
                Image: header.ShaderImage,
                Poster: header.ShaderPoster,
                Speed: header.ShaderSpeed ?? 0.6,
                Intensity: header.ShaderIntensity ?? 0.5,
                Opacity: 1.0,
                StillMs: header.ShaderStillMs ?? 1500.0,
                CustomFragmentGlsl: null);
            nodes.Insert(0, new SlideNodeAst(
                NodeId: $"{slideId}-shader",
                HasExplicitId: false,
                Kind: SlideNodeKind.Shader,
                SlotName: null,
                Frame: null,
                Motion: null,
                OuterSpan: hdrSpan,
                InnerTextSpan: null,
                OpeningLineSpan: hdrSpan,
                MarkdownText: string.Empty,
                SpanSha256: ComputeSha256Hex(Encoding.UTF8.GetBytes(header.Shader)),
                StructuralGuardSha256: ComputeSha256Hex(Encoding.UTF8.GetBytes($"shader:{slideId}:{header.Shader}")),
                Shader: shaderMeta));
        }

        return new SlideSegmentAst(
            Index: index,
            SlideId: slideId,
            HasExplicitId: hasExplicitId,
            SourceFile: sourceFile,
            IsIncluded: isIncluded,
            RootDirectiveSpan: rootDirectiveSpan,
            ContentSpan: contentSpan,
            LeadingDelimiterSpan: leadingDelimiterSpan,
            HeaderCommentSpan: headerCommentSpan,
            Header: header,
            Nodes: nodes,
            NotesSpan: notesSpan,
            NotesMarkdown: notesMarkdown,
            ContentSha256: contentHash);
    }

    private static SlideNodeAst? ConvertBlock(
        Block block,
        string slideId,
        string effectiveLayout,
        string? parentSlot,
        string parentKey,
        int siblingIndex,
        int siblingCount,
        string sourceFile,
        SourceSpan contentSpan,
        int[] utf16ToUtf8,
        int parseStartChar,
        int mdStartLineOffset,
        string sliceText,
        string mdText,
        byte[] fileBytes,
        ref int anonCounter,
        List<ArtifactProblem> diagnostics)
    {
        var outerSpan = MapMarkdigSpan(sourceFile, contentSpan, utf16ToUtf8, parseStartChar, mdStartLineOffset, sliceText, block.Span);
        if (outerSpan.ByteLength <= 0) return null;

        var rawBytes = fileBytes.AsSpan(outerSpan.ByteOffset, outerSpan.ByteLength);
        var rawMarkdown = Encoding.UTF8.GetString(rawBytes);

        if (block is CustomContainer container)
        {
            var info = (container.Info ?? string.Empty).Trim().ToLowerInvariant();
            if (info == "notes")
            {
                // Private speaker notes are NEVER permitted inside nested containers and must NEVER leak into audience nodes.
                diagnostics.Add(new ArtifactProblem("slides.nestedNotes", $"Slide `{slideId}` contains a nested `::: notes` container; speaker notes are only allowed at the top level of a slide and were excluded.", sourceFile));
                return null;
            }

            var attrs = ParseContainerAttributes(container, out var containerClasses);
            var explicitId = attrs.TryGetValue("id", out var idVal) && SlideIdRegex().IsMatch(idVal) ? idVal : null;
            var nodeId = explicitId ?? $"{slideId}-n{++anonCounter}";
            var openingLineSpan = ComputeFirstLineSpan(fileBytes, outerSpan);

            var kind = info switch
            {
                "slot" => SlideNodeKind.Slot,
                "frame" => SlideNodeKind.Frame,
                "block" => SlideNodeKind.Block,
                "steps" => SlideNodeKind.Steps,
                "chart" => SlideNodeKind.Chart,
                "shader" => SlideNodeKind.Shader,
                _ => SlideNodeKind.Block,
            };

            var slotName = kind == SlideNodeKind.Slot
                ? (attrs.TryGetValue("name", out var n) ? n : "default")
                : parentSlot;

            FrameGeometry? frame = kind == SlideNodeKind.Frame ? ParseFrameGeometry(attrs) : null;
            MotionMetadata? motion = ParseMotionMetadata(attrs);
            ShaderMetadata? shader = kind == SlideNodeKind.Shader ? ParseShaderMetadata(attrs, rawMarkdown, slideId, sourceFile, diagnostics) : null;

            var children = new List<SlideNodeAst>();
            if (kind != SlideNodeKind.Shader)
            {
                var childIdx = 0;
                foreach (var child in container)
                {
                    var converted = ConvertBlock(
                        child, slideId, effectiveLayout, slotName, $"{parentKey}/{nodeId}",
                        childIdx++, container.Count,
                        sourceFile, contentSpan, utf16ToUtf8, parseStartChar, mdStartLineOffset,
                        sliceText, mdText, fileBytes, ref anonCounter, diagnostics);
                    if (converted is not null) children.Add(converted);
                }
            }

            var openingHash = ComputeSha256Hex(fileBytes.AsSpan(openingLineSpan.ByteOffset, openingLineSpan.ByteLength));
            var structuralGuard = ComputeSha256Hex(Encoding.UTF8.GetBytes($"{effectiveLayout}|{parentKey}|{kind}|{slotName}|{siblingIndex}/{siblingCount}|{children.Count}"));

            return new SlideNodeAst(
                NodeId: nodeId,
                HasExplicitId: explicitId is not null,
                Kind: kind,
                SlotName: slotName,
                Frame: frame,
                Motion: motion,
                OuterSpan: outerSpan,
                InnerTextSpan: null,
                OpeningLineSpan: openingLineSpan,
                MarkdownText: rawMarkdown,
                SpanSha256: openingHash,
                StructuralGuardSha256: structuralGuard,
                Children: children,
                RawAttributes: attrs,
                Shader: shader,
                Classes: containerClasses);
        }

        if (block is HeadingBlock heading)
        {
            var htmlAttrs = heading.TryGetAttributes();
            var explicitId = !string.IsNullOrWhiteSpace(htmlAttrs?.Id) && SlideIdRegex().IsMatch(htmlAttrs.Id) ? htmlAttrs.Id : null;
            var nodeId = explicitId ?? $"{slideId}-n{++anonCounter}";
            var innerSpan = ComputeHeadingInnerTextSpan(sourceFile, contentSpan, utf16ToUtf8, parseStartChar, mdStartLineOffset, sliceText, mdText, heading, outerSpan);
            var innerBytes = fileBytes.AsSpan(innerSpan.ByteOffset, innerSpan.ByteLength);
            var innerText = Encoding.UTF8.GetString(innerBytes);
            var guard = ComputeSha256Hex(Encoding.UTF8.GetBytes($"{effectiveLayout}|{parentKey}|Heading|{parentSlot}|{siblingIndex}/{siblingCount}|{heading.Level}"));

            return new SlideNodeAst(
                NodeId: nodeId,
                HasExplicitId: explicitId is not null,
                Kind: SlideNodeKind.Heading,
                SlotName: parentSlot,
                Frame: null,
                Motion: null,
                OuterSpan: outerSpan,
                InnerTextSpan: innerSpan,
                OpeningLineSpan: null,
                MarkdownText: innerText,
                SpanSha256: ComputeSha256Hex(innerBytes),
                StructuralGuardSha256: guard,
                Classes: ExtractSafeClasses(htmlAttrs, null));
        }

        if (block is Table table)
        {
            var htmlAttrs = table.TryGetAttributes();
            var explicitId = !string.IsNullOrWhiteSpace(htmlAttrs?.Id) && SlideIdRegex().IsMatch(htmlAttrs.Id) ? htmlAttrs.Id : null;
            var nodeId = explicitId ?? $"{slideId}-n{++anonCounter}";
            var cells = ExtractTableCells(sourceFile, contentSpan, utf16ToUtf8, parseStartChar, mdStartLineOffset, sliceText, fileBytes, table, effectiveLayout, parentKey, nodeId);
            var guard = ComputeSha256Hex(Encoding.UTF8.GetBytes($"{effectiveLayout}|{parentKey}|Table|{parentSlot}|{siblingIndex}/{siblingCount}|{cells.Count}"));

            return new SlideNodeAst(
                NodeId: nodeId,
                HasExplicitId: explicitId is not null,
                Kind: SlideNodeKind.Table,
                SlotName: parentSlot,
                Frame: null,
                Motion: null,
                OuterSpan: outerSpan,
                InnerTextSpan: outerSpan,
                OpeningLineSpan: null,
                MarkdownText: rawMarkdown,
                SpanSha256: ComputeSha256Hex(rawBytes),
                StructuralGuardSha256: guard,
                Cells: cells,
                Classes: ExtractSafeClasses(htmlAttrs, null));
        }

        if (block is HtmlBlock htmlBlock)
        {
            var trimmedHtml = rawMarkdown.TrimStart();
            if (trimmedHtml.StartsWith("<!--", StringComparison.Ordinal))
            {
                return null;
            }

            var isSvg = trimmedHtml.StartsWith("<svg", StringComparison.OrdinalIgnoreCase);
            var nodeId = $"{slideId}-n{++anonCounter}";
            var guard = ComputeSha256Hex(Encoding.UTF8.GetBytes($"{effectiveLayout}|{parentKey}|{(isSvg ? "SvgIsland" : "Html")}|{parentSlot}|{siblingIndex}/{siblingCount}"));
            return new SlideNodeAst(
                NodeId: nodeId,
                HasExplicitId: false,
                Kind: isSvg ? SlideNodeKind.SvgIsland : SlideNodeKind.Html,
                SlotName: parentSlot,
                Frame: null,
                Motion: null,
                OuterSpan: outerSpan,
                InnerTextSpan: outerSpan,
                OpeningLineSpan: null,
                MarkdownText: rawMarkdown,
                SpanSha256: ComputeSha256Hex(rawBytes),
                StructuralGuardSha256: guard);
        }

        if (block is ParagraphBlock paragraph)
        {
            var htmlAttrs = paragraph.TryGetAttributes();
            var explicitId = !string.IsNullOrWhiteSpace(htmlAttrs?.Id) && SlideIdRegex().IsMatch(htmlAttrs.Id) ? htmlAttrs.Id : null;
            var nodeId = explicitId ?? $"{slideId}-n{++anonCounter}";
            var trimmedPara = rawMarkdown.Trim();
            var isSvg = trimmedPara.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) && trimmedPara.EndsWith("</svg>", StringComparison.OrdinalIgnoreCase);
            var isImage = !isSvg && trimmedPara.StartsWith("![", StringComparison.Ordinal) && !trimmedPara.Contains('\n');
            var kind = isSvg ? SlideNodeKind.SvgIsland : isImage ? SlideNodeKind.Image : SlideNodeKind.Paragraph;
            string? trailingAttrText = null;
            var innerSpan = isSvg ? outerSpan : StripTrailingAttributeSpan(fileBytes, outerSpan, out trailingAttrText);
            var innerBytes = fileBytes.AsSpan(innerSpan.ByteOffset, innerSpan.ByteLength);
            var guard = ComputeSha256Hex(Encoding.UTF8.GetBytes($"{effectiveLayout}|{parentKey}|{kind}|{parentSlot}|{siblingIndex}/{siblingCount}"));
            var paraClasses = ExtractSafeClasses(htmlAttrs, trailingAttrText);

            return new SlideNodeAst(
                NodeId: nodeId,
                HasExplicitId: explicitId is not null,
                Kind: kind,
                SlotName: parentSlot,
                Frame: null,
                Motion: null,
                OuterSpan: outerSpan,
                InnerTextSpan: innerSpan,
                OpeningLineSpan: null,
                MarkdownText: Encoding.UTF8.GetString(innerBytes),
                SpanSha256: ComputeSha256Hex(innerBytes),
                StructuralGuardSha256: guard,
                Classes: paraClasses);
        }

        var genericKind = block switch
        {
            ListBlock => SlideNodeKind.List,
            FencedCodeBlock or CodeBlock => SlideNodeKind.Code,
            QuoteBlock => SlideNodeKind.BlockQuote,
            _ => SlideNodeKind.Paragraph,
        };
        var genericHtmlAttrs = block.TryGetAttributes();
        var genericExplicitId = !string.IsNullOrWhiteSpace(genericHtmlAttrs?.Id) && SlideIdRegex().IsMatch(genericHtmlAttrs.Id) ? genericHtmlAttrs.Id : null;
        var genericId = genericExplicitId ?? $"{slideId}-n{++anonCounter}";
        var genericGuard = ComputeSha256Hex(Encoding.UTF8.GetBytes($"{effectiveLayout}|{parentKey}|{genericKind}|{parentSlot}|{siblingIndex}/{siblingCount}"));

        return new SlideNodeAst(
            NodeId: genericId,
            HasExplicitId: genericExplicitId is not null,
            Kind: genericKind,
            SlotName: parentSlot,
            Frame: null,
            Motion: null,
            OuterSpan: outerSpan,
            InnerTextSpan: outerSpan,
            OpeningLineSpan: null,
            MarkdownText: rawMarkdown,
            SpanSha256: ComputeSha256Hex(rawBytes),
            StructuralGuardSha256: genericGuard,
            Classes: ExtractSafeClasses(genericHtmlAttrs, null));
    }

    private static List<SlideTableCellAst> ExtractTableCells(
        string sourceFile,
        SourceSpan contentSpan,
        int[] utf16ToUtf8,
        int parseStartChar,
        int mdStartLineOffset,
        string sliceText,
        byte[] fileBytes,
        Table table,
        string effectiveLayout,
        string parentKey,
        string tableId)
    {
        var cells = new List<SlideTableCellAst>();
        var totalRows = table.Count(static c => c is TableRow);
        var rowIndex = 0;
        foreach (var child in table)
        {
            if (child is not TableRow row) continue;
            var colCount = row.Count(static c => c is TableCell);
            var colIndex = 0;
            foreach (var cellChild in row)
            {
                if (cellChild is not TableCell cell) continue;
                var cellOuter = MapMarkdigSpan(sourceFile, contentSpan, utf16ToUtf8, parseStartChar, mdStartLineOffset, sliceText, cell.Span);
                // Trim leading/trailing pipe and surrounding spaces to isolate the editable cell text span.
                var start = cellOuter.ByteOffset;
                var end = cellOuter.ByteOffset + cellOuter.ByteLength;
                if (start < end && fileBytes[start] == (byte)'|') start++;
                if (end > start && fileBytes[end - 1] == (byte)'|') end--;
                while (start < end && (fileBytes[start] == (byte)' ' || fileBytes[start] == (byte)'\t')) start++;
                while (end > start && (fileBytes[end - 1] == (byte)' ' || fileBytes[end - 1] == (byte)'\t')) end--;

                var innerSpan = new SourceSpan(sourceFile, start, Math.Max(0, end - start), cellOuter.StartLine, cellOuter.EndLine);
                var cellBytes = fileBytes.AsSpan(innerSpan.ByteOffset, innerSpan.ByteLength);
                var cellGuard = ComputeSha256Hex(Encoding.UTF8.GetBytes($"{effectiveLayout}|{parentKey}|{tableId}|{rowIndex}/{totalRows}|{colIndex}/{colCount}|{row.IsHeader}"));
                cells.Add(new SlideTableCellAst(
                    Row: rowIndex,
                    Column: colIndex,
                    IsHeader: row.IsHeader,
                    MarkdownText: Encoding.UTF8.GetString(cellBytes),
                    InnerTextSpan: innerSpan,
                    SpanSha256: ComputeSha256Hex(cellBytes),
                    StructuralGuardSha256: cellGuard));
                colIndex++;
            }

            rowIndex++;
        }

        return cells;
    }

    private static SourceSpan ComputeHeadingInnerTextSpan(
        string sourceFile,
        SourceSpan contentSpan,
        int[] utf16ToUtf8,
        int parseStartChar,
        int mdStartLineOffset,
        string sliceText,
        string mdText,
        HeadingBlock heading,
        SourceSpan outerSpan)
    {
        if (heading.Inline is { Span.Length: > 0 } inline)
        {
            var mapped = MapMarkdigSpan(sourceFile, contentSpan, utf16ToUtf8, parseStartChar, mdStartLineOffset, sliceText, inline.Span);
            return mapped;
        }

        var raw = mdText.Substring(heading.Span.Start, Math.Min(heading.Span.Length, mdText.Length - heading.Span.Start));
        var offset = 0;
        while (offset < raw.Length && raw[offset] == '#') offset++;
        while (offset < raw.Length && (raw[offset] == ' ' || raw[offset] == '\t')) offset++;
        var byteShift = Encoding.UTF8.GetByteCount(raw.AsSpan(0, offset));
        var span = new SourceSpan(sourceFile, outerSpan.ByteOffset + byteShift, Math.Max(0, outerSpan.ByteLength - byteShift), outerSpan.StartLine, outerSpan.EndLine);
        return span;
    }

    private static SourceSpan StripTrailingAttributeSpan(byte[] fileBytes, SourceSpan span, out string? trailingAttrContent)
    {
        trailingAttrContent = null;
        var text = Encoding.UTF8.GetString(fileBytes, span.ByteOffset, span.ByteLength);
        var match = TrailingGenericAttrRegex().Match(text);
        if (!match.Success) return span;
        var rawAttr = match.Value.Trim();
        if (rawAttr.StartsWith('{') && rawAttr.EndsWith('}'))
            trailingAttrContent = rawAttr[1..^1].Trim();
        var trimmedBytes = Encoding.UTF8.GetByteCount(text.AsSpan(0, match.Index));
        return span with { ByteLength = trimmedBytes };
    }

    private static SourceSpan ComputeFirstLineSpan(byte[] fileBytes, SourceSpan outerSpan)
    {
        var slice = fileBytes.AsSpan(outerSpan.ByteOffset, outerSpan.ByteLength);
        var lf = slice.IndexOf((byte)'\n');
        var len = lf < 0 ? slice.Length : lf;
        if (len > 0 && slice[len - 1] == (byte)'\r') len--;
        return new SourceSpan(outerSpan.File, outerSpan.ByteOffset, len, outerSpan.StartLine, outerSpan.StartLine);
    }

    private static string ExtractContainerInnerText(string mdText, CustomContainer container)
    {
        if (container.Count == 0) return string.Empty;
        var first = container[0].Span.Start;
        var last = container[container.Count - 1].Span.End;
        if (first < 0 || last < first || last >= mdText.Length) return string.Empty;
        return mdText.Substring(first, last - first + 1).Trim();
    }

    private static Dictionary<string, string> ParseContainerAttributes(CustomContainer container, out IReadOnlyList<string>? classes)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var classList = new List<string>();
        var htmlAttrs = container.TryGetAttributes();
        if (!string.IsNullOrWhiteSpace(htmlAttrs?.Id)) result["id"] = htmlAttrs.Id;
        if (htmlAttrs?.Classes is { Count: > 0 } htmlClasses)
        {
            foreach (var c in htmlClasses)
            {
                // Markdig CustomContainerExtension automatically adds container.Info (e.g. "slot", "block", "frame") to Classes.
                if (!string.IsNullOrWhiteSpace(container.Info) && string.Equals(c, container.Info, StringComparison.OrdinalIgnoreCase))
                    continue;
                AddSafeClassToken(c, classList);
            }
        }
        if (htmlAttrs?.Properties is { } props)
        {
            foreach (var (k, v) in props)
            {
                if (string.IsNullOrWhiteSpace(k)) continue;
                if (string.Equals(k, "class", StringComparison.OrdinalIgnoreCase))
                    AddSafeClassList(v, classList);
                else
                    result[k] = v ?? string.Empty;
            }
        }

        // Also parse Markdig CustomContainer.Arguments (e.g., "{#callout .glass x=1180 y=780 ...}") directly so
        // attributes and CSS classes work consistently across Markdig versions.
        if (!string.IsNullOrWhiteSpace(container.Arguments))
        {
            var argText = container.Arguments.Trim();
            if (argText.StartsWith('{') && argText.EndsWith('}'))
                argText = argText[1..^1].Trim();
            ParseBraceAttributeTokens(argText, result, classList);
        }

        if (result.TryGetValue("class", out var rawClassAttr))
        {
            AddSafeClassList(rawClassAttr, classList);
        }

        classes = classList.Count > 0 ? classList : null;
        return result;
    }

    private static IReadOnlyList<string>? ExtractSafeClasses(HtmlAttributes? htmlAttrs, string? trailingBraceContent)
    {
        var list = new List<string>();
        if (htmlAttrs?.Classes is { Count: > 0 } htmlClasses)
        {
            foreach (var c in htmlClasses) AddSafeClassToken(c, list);
        }
        if (htmlAttrs?.Properties is { } props)
        {
            foreach (var (k, v) in props)
            {
                if (string.Equals(k, "class", StringComparison.OrdinalIgnoreCase))
                    AddSafeClassList(v, list);
            }
        }
        if (!string.IsNullOrWhiteSpace(trailingBraceContent))
        {
            var dummy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ParseBraceAttributeTokens(trailingBraceContent, dummy, list);
            if (dummy.TryGetValue("class", out var classVal))
                AddSafeClassList(classVal, list);
        }

        return list.Count > 0 ? list : null;
    }

    private static void AddSafeClassList(string? raw, List<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        foreach (var token in raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            AddSafeClassToken(token, target);
    }

    private static void AddSafeClassToken(string? raw, List<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var clean = raw.Trim().TrimStart('.');
        if (CssClassTokenRegex().IsMatch(clean) && !target.Contains(clean, StringComparer.Ordinal))
            target.Add(clean);
    }

    private static void ParseBraceAttributeTokens(string text, Dictionary<string, string> target, List<string>? classes = null)
    {
        foreach (Match m in AttributeTokenRegex().Matches(text))
        {
            if (m.Groups["id"].Success)
            {
                target["id"] = m.Groups["id"].Value;
            }
            else if (m.Groups["cls"].Success)
            {
                if (classes is not null)
                    AddSafeClassToken(m.Groups["cls"].Value, classes);
            }
            else if (m.Groups["key"].Success)
            {
                var key = m.Groups["key"].Value;
                var val = m.Groups["qval"].Success ? m.Groups["qval"].Value
                    : m.Groups["sval"].Success ? m.Groups["sval"].Value
                    : m.Groups["uval"].Value;
                target[key] = val;
            }
        }
    }

    private static FrameGeometry ParseFrameGeometry(IReadOnlyDictionary<string, string> attrs)
        => new(
            X: TryParseDouble(attrs, "x", 96),
            Y: TryParseDouble(attrs, "y", 96),
            Width: TryParseDouble(attrs, "w", 480),
            Height: TryParseDouble(attrs, "h", 240),
            Layer: (int)TryParseDouble(attrs, "layer", 0),
            Rotation: TryParseDouble(attrs, "rotate", 0));

    /// <summary>
    /// Parses a finite, bounded CSS time value (<c>0..60000ms</c> or <c>0..60s</c>) and returns canonical numeric
    /// <c>&lt;N&gt;ms</c> text to prevent CSS declaration or resource injection.
    /// </summary>
    internal static bool TryNormalizeCssTimeMs(string? raw, out string canonicalMs)
    {
        canonicalMs = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length > 24) return false;
        double ms;
        if (trimmed.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            if (!double.TryParse(trimmed[..^2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out ms))
                return false;
        }
        else if (trimmed.EndsWith("s", StringComparison.OrdinalIgnoreCase))
        {
            if (!double.TryParse(trimmed[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var sec))
                return false;
            ms = sec * 1000.0;
        }
        else
        {
            if (!double.TryParse(trimmed, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out ms))
                return false;
        }

        if (!double.IsFinite(ms) || ms < 0 || ms > 60_000) return false;
        canonicalMs = $"{Math.Round(ms).ToString(CultureInfo.InvariantCulture)}ms";
        return true;
    }

    private static MotionMetadata? ParseMotionMetadata(IReadOnlyDictionary<string, string> attrs)
    {
        int? step = attrs.TryGetValue("step", out var stepRaw) && int.TryParse(stepRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s >= 0 ? s : null;
        attrs.TryGetValue("enter", out var enter);
        string? delay = attrs.TryGetValue("delay", out var delayRaw) && TryNormalizeCssTimeMs(delayRaw, out var normDelay) ? normDelay : null;
        string? duration = attrs.TryGetValue("duration", out var durRaw) && TryNormalizeCssTimeMs(durRaw, out var normDur) ? normDur : null;
        attrs.TryGetValue("match", out var match);
        attrs.TryGetValue("poster", out var poster);
        double? stillMs = null;
        if (attrs.TryGetValue("still", out var stillRaw) && TryNormalizeCssTimeMs(stillRaw, out var normStill) && normStill.EndsWith("ms", StringComparison.Ordinal))
        {
            if (double.TryParse(normStill[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
                stillMs = ms;
        }

        if (step is null && enter is null && delay is null && duration is null && match is null && stillMs is null && poster is null)
            return null;

        return new MotionMetadata(step, enter, delay, duration, match, stillMs, poster);
    }

    private static double TryParseDouble(IReadOnlyDictionary<string, string> attrs, string key, double fallback)
        => attrs.TryGetValue(key, out var raw) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : fallback;

    private static SlideHeaderAttrs ParseSlideHeaderAttributes(string attrText)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ParseBraceAttributeTokens(attrText, map);
        double? shaderStill = null;
        if (map.TryGetValue("shader-still", out var ssRaw) && TryNormalizeCssTimeMs(ssRaw, out var ssNorm) && double.TryParse(ssNorm[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ssVal))
            shaderStill = ssVal;
        return new SlideHeaderAttrs(
            Id: map.GetValueOrDefault("id"),
            Layout: map.GetValueOrDefault("layout"),
            Section: map.GetValueOrDefault("section"),
            Skip: map.TryGetValue("skip", out var skipRaw) && string.Equals(skipRaw, "true", StringComparison.OrdinalIgnoreCase),
            Transition: map.GetValueOrDefault("transition"),
            Tone: map.GetValueOrDefault("tone"),
            Chrome: map.GetValueOrDefault("chrome"),
            Mode: map.GetValueOrDefault("mode"),
            Shader: map.GetValueOrDefault("shader"),
            ShaderImage: map.GetValueOrDefault("shader-image"),
            ShaderPoster: map.GetValueOrDefault("shader-poster"),
            ShaderSpeed: map.ContainsKey("shader-speed") ? TryParseDouble(map, "shader-speed", 0.6) : null,
            ShaderIntensity: map.ContainsKey("shader-intensity") ? TryParseDouble(map, "shader-intensity", 0.5) : null,
            ShaderStillMs: shaderStill);
    }

    private static bool ValidateIncludePath(string relPath, HashSet<string> seenIncludes, List<ArtifactProblem> diagnostics, int line)
    {
        if (string.IsNullOrWhiteSpace(relPath)
            || !relPath.StartsWith("slides/", StringComparison.Ordinal)
            || !relPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || relPath.Contains('*')
            || relPath.Contains('?')
            || relPath.Contains("://", StringComparison.Ordinal)
            || !ArtifactPath.IsSafe(relPath))
        {
            diagnostics.Add(new ArtifactProblem("slides.invalidInclude", $"Line {line}: include path `{relPath}` must be a safe relative `.md` path under `slides/`.", RootFileName));
            return false;
        }

        if (ArtifactPath.ForbiddenReason(relPath) is { } reason)
        {
            diagnostics.Add(new ArtifactProblem("slides.invalidInclude", $"Line {line}: include path `{relPath}` is forbidden: {reason}.", RootFileName));
            return false;
        }

        if (seenIncludes.Contains(relPath))
        {
            diagnostics.Add(new ArtifactProblem("slides.duplicateInclude", $"Line {line}: slide file `{relPath}` is included more than once.", RootFileName));
            return false;
        }

        return true;
    }

    private static DeckFrontmatter DefaultFrontmatter()
        => new(1, null, null, null, new DeckCanvasSize(), new DeckDefaults(), new DeckChrome(),
            new Dictionary<string, DeckLayoutVariant>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal));

    private static DeckFrontmatter ParseFrontmatter(string yamlText, List<ArtifactProblem> diagnostics)
    {
        var fallback = DefaultFrontmatter();
        if (string.IsNullOrWhiteSpace(yamlText)) return fallback;

        YamlStream stream;
        try
        {
            stream = YamlStream.Load(new StringReader(yamlText));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            diagnostics.Add(new ArtifactProblem("slides.invalidFrontmatter", $"Invalid YAML frontmatter: {ex.Message}", RootFileName));
            return fallback;
        }

        if (stream.Count != 1 || stream[0].Contents is not YamlMapping root)
        {
            diagnostics.Add(new ArtifactProblem("slides.invalidFrontmatter", "Deck frontmatter must be a single YAML mapping.", RootFileName));
            return fallback;
        }

        if (!ValidateYamlTree(root, depth: 0, diagnostics))
        {
            return fallback;
        }

        var schemaVersion = 1;
        string? title = null, lang = null, theme = null;
        var canvas = new DeckCanvasSize();
        var defaults = new DeckDefaults();
        var chrome = new DeckChrome();
        DeckFonts? fonts = null;
        var layouts = new Dictionary<string, DeckLayoutVariant>(StringComparer.Ordinal);
        var unknown = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var entry in root)
        {
            if (entry.Key is not YamlValue keyVal || string.IsNullOrEmpty(keyVal.Value)) continue;
            var key = keyVal.Value;
            switch (key)
            {
                case "slides":
                    if (entry.Value is YamlValue sv && int.TryParse(sv.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedVer))
                        schemaVersion = parsedVer;
                    break;
                case "title":
                    title = (entry.Value as YamlValue)?.Value;
                    break;
                case "lang":
                    lang = (entry.Value as YamlValue)?.Value;
                    break;
                case "theme":
                    theme = (entry.Value as YamlValue)?.Value;
                    break;
                case "canvas":
                    if (entry.Value is YamlMapping cm)
                    {
                        var w = TryReadInt(cm, "width", 1920);
                        var h = TryReadInt(cm, "height", 1080);
                        canvas = new DeckCanvasSize(Math.Clamp(w, 320, 4096), Math.Clamp(h, 240, 4096));
                    }
                    break;
                case "defaults":
                    if (entry.Value is YamlMapping dm)
                    {
                        defaults = new DeckDefaults(
                            Layout: TryReadString(dm, "layout") ?? "content",
                            Transition: TryReadString(dm, "transition") ?? "fade",
                            Mode: TryReadString(dm, "mode") ?? "dark");
                    }
                    break;
                case "chrome":
                    if (entry.Value is YamlMapping chm)
                    {
                        chrome = new DeckChrome(
                            Header: TryReadString(chm, "header"),
                            Footer: TryReadString(chm, "footer"),
                            Logo: TryReadString(chm, "logo"),
                            Number: string.Equals(TryReadString(chm, "number"), "true", StringComparison.OrdinalIgnoreCase));
                    }
                    break;
                case "fonts":
                    if (entry.Value is YamlMapping fm)
                    {
                        var disp = SanitizeFontStack(TryReadString(fm, "display"));
                        var body = SanitizeFontStack(TryReadString(fm, "body"));
                        var mono = SanitizeFontStack(TryReadString(fm, "mono"));
                        if (disp is not null || body is not null || mono is not null)
                            fonts = new DeckFonts(disp, body, mono);
                    }
                    break;
                case "layouts":
                    if (entry.Value is YamlMapping lm)
                    {
                        foreach (var le in lm)
                        {
                            if (le.Key is YamlValue lk && !string.IsNullOrWhiteSpace(lk.Value) && le.Value is YamlMapping lv)
                            {
                                layouts[lk.Value] = new DeckLayoutVariant(
                                    Name: lk.Value,
                                    Recipe: TryReadString(lv, "recipe") ?? "content",
                                    Tone: TryReadString(lv, "tone"),
                                    Chrome: TryReadString(lv, "chrome"));
                            }
                        }
                    }
                    break;
                default:
                    if (entry.Value is YamlValue uv && uv.Value is not null)
                        unknown[key] = uv.Value;
                    break;
            }
        }

        return new DeckFrontmatter(schemaVersion, title, lang, theme, canvas, defaults, chrome, layouts, unknown, fonts);
    }

    internal static string? SanitizeFontStack(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length > 256) return null;
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || ch is ';' or '{' or '}' or '<' or '>')
                return null;
        }

        return trimmed;
    }

    private static bool ValidateYamlTree(YamlElement element, int depth, List<ArtifactProblem> diagnostics)
    {
        if (depth > MaxYamlDepth)
        {
            diagnostics.Add(new ArtifactProblem("slides.yamlDepth", $"YAML frontmatter exceeds maximum nesting depth ({MaxYamlDepth}).", RootFileName));
            return false;
        }

        if (!string.IsNullOrEmpty(element.Anchor))
        {
            diagnostics.Add(new ArtifactProblem("slides.yamlAnchor", "YAML anchors and aliases are not permitted in deck frontmatter.", RootFileName));
            return false;
        }

        if (element is YamlMapping mapping)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in mapping)
            {
                if (entry.Key is not YamlValue key || string.IsNullOrEmpty(key.Value))
                {
                    diagnostics.Add(new ArtifactProblem("slides.yamlKey", "YAML frontmatter keys must be scalar strings.", RootFileName));
                    return false;
                }

                if (!string.IsNullOrEmpty(key.Anchor) || key.Value == "<<")
                {
                    diagnostics.Add(new ArtifactProblem("slides.yamlAlias", "YAML merge keys and aliases are not permitted in deck frontmatter.", RootFileName));
                    return false;
                }

                if (!keys.Add(key.Value))
                {
                    diagnostics.Add(new ArtifactProblem("slides.yamlDuplicateKey", $"Duplicate YAML frontmatter key `{key.Value}`.", RootFileName));
                    return false;
                }

                if (entry.Value is not null && !ValidateYamlTree(entry.Value, depth + 1, diagnostics))
                    return false;
            }
        }
        else if (element is YamlSequence seq)
        {
            foreach (var item in seq)
            {
                if (item is not null && !ValidateYamlTree(item, depth + 1, diagnostics))
                    return false;
            }
        }

        return true;
    }

    private static string? TryReadString(YamlMapping mapping, string key)
    {
        foreach (var entry in mapping)
        {
            if (entry.Key is YamlValue k && string.Equals(k.Value, key, StringComparison.Ordinal))
                return (entry.Value as YamlValue)?.Value;
        }

        return null;
    }

    private static int TryReadInt(YamlMapping mapping, string key, int fallback)
        => TryReadString(mapping, key) is { } s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private readonly record struct ByteLine(int LineNumber, int ByteOffset, int ContentLength, int EndWithEol);
    private readonly record struct RawSegment(int ByteOffset, int ByteLength, int StartLine, int EndLine, SourceSpan? LeadingDelimiterSpan);

    private static List<ByteLine> ScanLines(byte[] bytes, int startOffset)
    {
        var lines = new List<ByteLine>();
        var pos = startOffset;
        var lineNumber = 1;
        while (pos < bytes.Length)
        {
            var lineStart = pos;
            while (pos < bytes.Length && bytes[pos] != (byte)'\n') pos++;
            var contentEnd = pos;
            if (contentEnd > lineStart && bytes[contentEnd - 1] == (byte)'\r') contentEnd--;
            var endWithEol = pos < bytes.Length ? pos + 1 : pos;
            lines.Add(new ByteLine(lineNumber++, lineStart, contentEnd - lineStart, endWithEol));
            pos = endWithEol;
        }

        return lines;
    }

    private static List<RawSegment> SplitTopLevelSegments(byte[] bytes, List<ByteLine> lines, int startLineIndex)
    {
        var segments = new List<RawSegment>();
        if (startLineIndex >= lines.Count) return segments;

        var segStartLineIdx = startLineIndex;
        SourceSpan? pendingDelimiter = null;

        char fenceChar = '\0';
        var fenceLen = 0;
        var containerDepth = 0;
        var inHtmlComment = false;
        var prevLineBlank = true;

        for (var i = startLineIndex; i < lines.Count; i++)
        {
            var line = lines[i];
            var text = Encoding.UTF8.GetString(bytes, line.ByteOffset, line.ContentLength);
            var isBlank = string.IsNullOrWhiteSpace(text);

            // Track multiline HTML comments.
            if (inHtmlComment)
            {
                if (text.Contains("-->", StringComparison.Ordinal)) inHtmlComment = false;
                prevLineBlank = isBlank;
                continue;
            }

            // Track fenced code blocks (``` or ~~~).
            if (fenceChar != '\0')
            {
                if (IsClosingFence(text, fenceChar, fenceLen))
                {
                    fenceChar = '\0';
                    fenceLen = 0;
                }

                prevLineBlank = isBlank;
                continue;
            }

            // Detect opening fenced code block (up to 3 leading spaces).
            if (TryMatchOpeningFence(text, out var openedChar, out var openedLen))
            {
                fenceChar = openedChar;
                fenceLen = openedLen;
                prevLineBlank = false;
                continue;
            }

            // Detect nested ::: fenced containers (including ::: notes).
            if (TryMatchContainerFence(text, out var isOpeningContainer))
            {
                if (isOpeningContainer) containerDepth++;
                else if (containerDepth > 0) containerDepth--;
                prevLineBlank = false;
                continue;
            }

            // Detect block-level multiline HTML comment start (CommonMark HTML block type 2: 0-3 leading spaces
            // before `<!--`). Literal `<!--` inside prose or inline code spans must NEVER start a comment block.
            if (containerDepth == 0 && StartsMultilineHtmlCommentBlock(text))
            {
                inHtmlComment = true;
                prevLineBlank = false;
                continue;
            }

            // Top-level slide delimiter: exact unindented `---` surrounded by blank lines (or boundary),
            // never inside fences, containers, comments, or immediately under text (Setext heading).
            var nextLineBlank = i + 1 >= lines.Count || IsBlankLine(bytes, lines[i + 1]);
            if (containerDepth == 0 && prevLineBlank && nextLineBlank && IsExactDashDelimiter(bytes, line))
            {
                var segStartByte = lines[segStartLineIdx].ByteOffset;
                var segEndByte = line.ByteOffset;
                var segEndLine = i > segStartLineIdx ? lines[i - 1].LineNumber : lines[segStartLineIdx].LineNumber;
                segments.Add(new RawSegment(segStartByte, Math.Max(0, segEndByte - segStartByte), lines[segStartLineIdx].LineNumber, segEndLine, pendingDelimiter));
                pendingDelimiter = new SourceSpan(RootFileName, line.ByteOffset, line.EndWithEol - line.ByteOffset, line.LineNumber, line.LineNumber);
                segStartLineIdx = i + 1;
                prevLineBlank = true;
                continue;
            }

            prevLineBlank = isBlank;
        }

        if (segStartLineIdx < lines.Count)
        {
            var startByte = lines[segStartLineIdx].ByteOffset;
            var endByte = lines[^1].EndWithEol;
            segments.Add(new RawSegment(startByte, endByte - startByte, lines[segStartLineIdx].LineNumber, lines[^1].LineNumber, pendingDelimiter));
        }

        return segments;
    }

    private static bool IsExactDashDelimiter(byte[] bytes, ByteLine line)
        => line.ContentLength == 3 && bytes[line.ByteOffset] == (byte)'-' && bytes[line.ByteOffset + 1] == (byte)'-' && bytes[line.ByteOffset + 2] == (byte)'-';

    private static bool IsBlankLine(byte[] bytes, ByteLine line)
    {
        for (var i = 0; i < line.ContentLength; i++)
        {
            var b = bytes[line.ByteOffset + i];
            if (b != (byte)' ' && b != (byte)'\t') return false;
        }

        return true;
    }

    private static bool TryMatchOpeningFence(string line, out char ch, out int len)
    {
        ch = '\0';
        len = 0;
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        if (indent >= 4 || indent >= line.Length) return false;
        var c = line[indent];
        if (c is not ('`' or '~')) return false;
        var count = 0;
        while (indent + count < line.Length && line[indent + count] == c) count++;
        if (count < 3) return false;
        if (c == '`' && line.AsSpan(indent + count).Contains('`')) return false;
        ch = c;
        len = count;
        return true;
    }

    private static bool IsClosingFence(string line, char fenceChar, int minLen)
    {
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        if (indent >= 4 || indent >= line.Length) return false;
        var count = 0;
        while (indent + count < line.Length && line[indent + count] == fenceChar) count++;
        if (count < minLen) return false;
        return string.IsNullOrWhiteSpace(line.Substring(indent + count));
    }

    private static ShaderMetadata ParseShaderMetadata(
        IReadOnlyDictionary<string, string> attrs,
        string rawMarkdown,
        string slideId,
        string sourceFile,
        List<ArtifactProblem> diagnostics)
    {
        var preset = attrs.TryGetValue("preset", out var p) && !string.IsNullOrWhiteSpace(p) ? p.Trim().ToLowerInvariant() : "aurora";
        if (!SlidesShaderRuntime.BuiltInPresets.Contains(preset, StringComparer.OrdinalIgnoreCase))
        {
            diagnostics.Add(new ArtifactProblem("slides.unknownShaderPreset", $"Slide `{slideId}` uses unknown shader preset `{preset}`; falling back to `aurora`.", sourceFile));
            preset = "aurora";
        }

        string? image = null;
        if (attrs.TryGetValue("image", out var img) && !string.IsNullOrWhiteSpace(img))
        {
            if (SlidesShaderRuntime.IsSafeShaderAssetPath(img)) image = img.Trim().Replace('\\', '/');
            else diagnostics.Add(new ArtifactProblem("slides.invalidShaderAsset", $"Slide `{slideId}` shader `image` must be a local `assets/...` path.", sourceFile));
        }

        string? poster = null;
        if (attrs.TryGetValue("poster", out var pst) && !string.IsNullOrWhiteSpace(pst))
        {
            if (SlidesShaderRuntime.IsSafeShaderAssetPath(pst)) poster = pst.Trim().Replace('\\', '/');
            else diagnostics.Add(new ArtifactProblem("slides.invalidShaderAsset", $"Slide `{slideId}` shader `poster` must be a local `assets/...` path.", sourceFile));
        }

        var speed = attrs.TryGetValue("speed", out var sp) && double.TryParse(sp, NumberStyles.Float, CultureInfo.InvariantCulture, out var sv) && double.IsFinite(sv) ? Math.Clamp(sv, 0.0, 4.0) : 0.6;
        var intensity = attrs.TryGetValue("intensity", out var it) && double.TryParse(it, NumberStyles.Float, CultureInfo.InvariantCulture, out var iv) && double.IsFinite(iv) ? Math.Clamp(iv, 0.0, 2.0) : 0.5;
        var opacity = attrs.TryGetValue("opacity", out var op) && double.TryParse(op, NumberStyles.Float, CultureInfo.InvariantCulture, out var ov) && double.IsFinite(ov) ? Math.Clamp(ov, 0.05, 1.0) : 1.0;
        var stillMs = 1500.0;
        if (attrs.TryGetValue("still", out var st) && !string.IsNullOrWhiteSpace(st))
        {
            var trimmed = st.Trim();
            if (trimmed.EndsWith("ms", StringComparison.OrdinalIgnoreCase) && double.TryParse(trimmed[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && double.IsFinite(ms))
                stillMs = Math.Clamp(ms, 0.0, 60_000.0);
            else if (trimmed.EndsWith('s') && double.TryParse(trimmed[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) && double.IsFinite(sec))
                stillMs = Math.Clamp(sec * 1000.0, 0.0, 60_000.0);
            else if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var rawMs) && double.IsFinite(rawMs))
                stillMs = Math.Clamp(rawMs, 0.0, 60_000.0);
        }

        // Extract optional inline GLSL fragment shader from inner body (stripping outer ::: and optional ```glsl fences).
        string? customGlsl = null;
        var lines = rawMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length >= 3)
        {
            var inner = string.Join('\n', lines[1..^1]).Trim();
            if (inner.StartsWith("```", StringComparison.Ordinal))
            {
                var innerLines = inner.Split('\n');
                if (innerLines.Length >= 3 && innerLines[^1].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inner = string.Join('\n', innerLines[1..^1]).Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(inner))
            {
                if (SlidesShaderRuntime.TryValidateCustomGlsl(inner, out var glslErr))
                {
                    customGlsl = inner;
                }
                else
                {
                    diagnostics.Add(new ArtifactProblem("slides.invalidShaderGlsl", $"Slide `{slideId}` custom shader was ignored: {glslErr}", sourceFile));
                }
            }
        }

        return new ShaderMetadata(preset, image, poster, speed, intensity, opacity, stillMs, customGlsl);
    }

    private static bool StartsMultilineHtmlCommentBlock(string line)
    {
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        if (indent >= 4 || !line.AsSpan(indent).StartsWith("<!--", StringComparison.Ordinal)) return false;
        return line.IndexOf("-->", indent + 4, StringComparison.Ordinal) < 0;
    }

    private static bool TryMatchContainerFence(string line, out bool isOpening)
    {
        isOpening = false;
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        if (indent >= 4 || indent + 3 > line.Length) return false;
        var count = 0;
        while (indent + count < line.Length && line[indent + count] == ':') count++;
        if (count < 3) return false;
        var rest = line.AsSpan(indent + count).Trim();
        isOpening = rest.Length > 0;
        return true;
    }

    private static SourceSpan MapMarkdigSpan(
        string sourceFile,
        SourceSpan contentSpan,
        int[] utf16ToUtf8,
        int parseStartChar,
        int mdStartLineOffset,
        string sliceText,
        Markdig.Syntax.SourceSpan mdSpan)
    {
        var startChar = Math.Clamp(parseStartChar + mdSpan.Start, 0, sliceText.Length);
        var endChar = Math.Clamp(parseStartChar + mdSpan.End + 1, startChar, sliceText.Length);
        var startByte = contentSpan.ByteOffset + utf16ToUtf8[startChar];
        var endByte = contentSpan.ByteOffset + utf16ToUtf8[endChar];
        var startLine = contentSpan.StartLine + mdStartLineOffset + CountNewlines(sliceText.AsSpan(parseStartChar, Math.Max(0, startChar - parseStartChar)));
        var endLine = startLine + CountNewlines(sliceText.AsSpan(startChar, Math.Max(0, endChar - startChar)));
        return new SourceSpan(sourceFile, startByte, Math.Max(0, endByte - startByte), startLine, endLine);
    }

    private static int[] BuildUtf16ToUtf8Map(string text)
    {
        var map = new int[text.Length + 1];
        var bytePos = 0;
        for (var i = 0; i < text.Length; i++)
        {
            map[i] = bytePos;
            var ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                bytePos += 4;
                map[i + 1] = bytePos;
                i++;
            }
            else if (ch <= 0x7F) bytePos += 1;
            else if (ch <= 0x7FF) bytePos += 2;
            else bytePos += 3;
        }

        map[text.Length] = bytePos;
        return map;
    }

    private readonly record struct FirstLineInfo(int StartChar, int LengthChar, int LineOffset, int NextLineStartChar);

    private static FirstLineInfo? FindFirstNonBlankLine(string text)
    {
        var pos = 0;
        var lineOffset = 0;
        while (pos < text.Length)
        {
            var start = pos;
            while (pos < text.Length && text[pos] != '\n') pos++;
            var contentEnd = pos > start && text[pos - 1] == '\r' ? pos - 1 : pos;
            var nextStart = pos < text.Length ? pos + 1 : pos;
            if (!text.AsSpan(start, contentEnd - start).IsWhiteSpace())
            {
                return new FirstLineInfo(start, contentEnd - start, lineOffset, nextStart);
            }

            lineOffset++;
            pos = nextStart;
        }

        return null;
    }

    private static bool HasUtf8Bom(byte[] bytes)
        => bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    private static string DetectDefaultLineEnding(ReadOnlySpan<byte> bytes)
    {
        var lf = bytes.IndexOf((byte)'\n');
        return lf > 0 && bytes[lf - 1] == (byte)'\r' ? "\r\n" : "\n";
    }

    private static int CountLines(byte[] bytes, int startOffset)
    {
        var count = 1;
        for (var i = startOffset; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n') count++;
        }

        return count;
    }

    private static int CountNewlines(ReadOnlySpan<char> span)
    {
        var count = 0;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] == '\n') count++;
        }

        return count;
    }

    internal static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [GeneratedRegex(@"^<!--\s*include\s+src=""(?<src>[^""]+)""\s*-->$", RegexOptions.Compiled)]
    private static partial Regex IncludeDirectiveRegex();

    [GeneratedRegex(@"^<!--\s*slide(?:\s+(?<attrs>(?:(?!-->).)*?))?\s*-->$", RegexOptions.Compiled)]
    private static partial Regex SlideHeaderRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]{0,63}$", RegexOptions.Compiled)]
    internal static partial Regex SlideIdRegex();

    [GeneratedRegex(@"#(?<id>[A-Za-z][A-Za-z0-9_-]{0,63})|(?<=^|[\s{])\.(?<cls>[A-Za-z_-][A-Za-z0-9_-]{0,63})|(?<key>[A-Za-z][A-Za-z0-9_-]*)=(?:""(?<qval>[^""]*)""|'(?<sval>[^']*)'|(?<uval>[^\s}]+))", RegexOptions.Compiled)]
    private static partial Regex AttributeTokenRegex();

    [GeneratedRegex(@"^[A-Za-z_-][A-Za-z0-9_-]{0,63}$", RegexOptions.Compiled)]
    private static partial Regex CssClassTokenRegex();

    [GeneratedRegex(@"\s+\{[^}]*\}\s*$", RegexOptions.Compiled)]
    private static partial Regex TrailingGenericAttrRegex();
}
