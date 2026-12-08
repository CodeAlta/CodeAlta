using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>
/// Type-agnostic static checks for spatial artboard manifests (<c>generated/board.json</c> or <c>board.json</c>):
/// validates viewer contract (256 KiB limit, safe ids/file paths, clamped dimensions) and detects overlapping
/// artboards (including title-bar headroom) and section-label collisions at reference zoom 1.0.
/// </summary>
internal static partial class ArtifactBoardCheck
{
    // Matches Desktop RPC limit in ArtifactsRpc.Inputs.cs (256 KiB).
    private const int MaximumBoardBytes = 256 * 1024;
    private const int MaximumOverlapWarnings = 24;

    // Matches Desktop stage viewer bounds in boardModel.ts and stage.css at reference zoom 1.0 (--stage-inv-zoom: 1).
    private const double MinArtboardWidth = 200.0;
    private const double MaxArtboardWidth = 4096.0;
    private const double MinArtboardHeight = 160.0;
    private const double MaxArtboardHeight = 16384.0;
    private const double HeaderHeadroom = 40.0;
    private const double ArtboardTitleHeight = 28.0;
    private const double RecommendedVerticalGap = 80.0;
    private const double RecommendedHorizontalGap = 64.0;

    // In stage.css, `.stage-section-label` sits immediately above its anchor (`transform: translateY(calc(-100% - 4px))`)
    // with font-size capped at `14px * 1.8` (~30.2px tall -> max 34.2px above sec.Y even in zoomed-out Fit view).
    // Reserve 40px above sec.Y (matching HeaderHeadroom) so labels never clip into an upper artboard at any zoom level.
    private const double SectionLabelWidth = 320.0;
    private const double SectionLabelTopOffset = 40.0;
    private const double SectionLabelBottomOffset = 4.0;

    private static readonly string[] CandidateBoardPaths = ["generated/board.json", "board.json"];

    private sealed record BoardSectionEntry(string Id, string Page, string Title, double X, double Y);

    private sealed record BoardArtboardEntry(string Id, string Page, string Title, string File, double X, double Y, double Width, double Height);

    public static void Run(string root, IReadOnlySet<string> paths, List<ArtifactProblem> problems)
    {
        foreach (var candidate in CandidateBoardPaths)
        {
            if (!paths.Contains(candidate)) continue;
            CheckBoardFile(root, candidate, paths, problems);
        }
    }

    private static void CheckBoardFile(string root, string boardPath, IReadOnlySet<string> paths, List<ArtifactProblem> problems)
    {
        var full = Path.Combine(root, boardPath.Replace('/', Path.DirectorySeparatorChar));
        var info = new FileInfo(full);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            return;

        if (info.Length > MaximumBoardBytes)
        {
            problems.Add(new(
                "board.tooLarge",
                $"Board manifest `{boardPath}` is {info.Length / 1024} KiB, exceeding the {MaximumBoardBytes / 1024} KiB viewer limit.",
                boardPath,
                ArtifactProblemSeverity.Warning,
                "Reduce the number of artboards or extraneous fields in the board manifest so it fits under 256 KiB."));
            return;
        }

        var bytes = SafeFile.ReadAllBytes(full);
        if (bytes is null || bytes.Length == 0)
        {
            problems.Add(new(
                "board.invalid",
                $"Board manifest `{boardPath}` is empty.",
                boardPath,
                ArtifactProblemSeverity.Warning,
                "Regenerate or fix the board manifest JSON."));
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes);
        }
        catch (JsonException ex)
        {
            problems.Add(new(
                "board.invalid",
                $"Board manifest `{boardPath}` is not valid JSON: {ex.Message}",
                boardPath,
                ArtifactProblemSeverity.Warning,
                "Run `sync` or repair the JSON syntax in the board manifest."));
            return;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                problems.Add(new("board.invalid", $"Board manifest `{boardPath}` must be a JSON object.", boardPath, ArtifactProblemSeverity.Warning));
                return;
            }

            var pageIds = new HashSet<string>(StringComparer.Ordinal);
            if (doc.RootElement.TryGetProperty("pages", out var pagesEl) && pagesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var pageEl in pagesEl.EnumerateArray())
                {
                    if (pageEl.ValueKind != JsonValueKind.Object) continue;
                    var id = GetString(pageEl, "id");
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    if (!pageIds.Add(id))
                    {
                        problems.Add(new(
                            "board.duplicatePage",
                            $"Board manifest `{boardPath}` declares duplicate page id `{id}`.",
                            boardPath,
                            ArtifactProblemSeverity.Warning,
                            $"Keep a single page entry for `{id}`."));
                    }
                }
            }

            var sections = new List<BoardSectionEntry>();
            if (doc.RootElement.TryGetProperty("sections", out var sectionsEl) && sectionsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var secEl in sectionsEl.EnumerateArray())
                {
                    if (secEl.ValueKind != JsonValueKind.Object) continue;
                    var id = GetString(secEl, "id") ?? string.Empty;
                    var page = GetString(secEl, "page") ?? string.Empty;
                    var title = GetString(secEl, "title") ?? id;
                    if (!IsSafeBoardId(id) || !IsSafeBoardId(page)) continue;
                    if (TryGetFiniteDouble(secEl, "x", out var sx) && TryGetFiniteDouble(secEl, "y", out var sy))
                    {
                        sections.Add(new(id, page, title, sx, sy));
                    }
                }
            }

            if (!doc.RootElement.TryGetProperty("artboards", out var boardsEl) || boardsEl.ValueKind != JsonValueKind.Array)
                return;

            var artboardIds = new HashSet<string>(StringComparer.Ordinal);
            var validArtboards = new List<BoardArtboardEntry>();
            var index = 0;
            foreach (var bEl in boardsEl.EnumerateArray())
            {
                var entryIndex = index++;
                if (bEl.ValueKind != JsonValueKind.Object)
                {
                    problems.Add(new(
                        "board.invalidArtboard",
                        $"Artboard entry #{entryIndex} in `{boardPath}` is not a JSON object and will be ignored by the viewer.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        "Remove or fix the malformed entry in the `artboards` array."));
                    continue;
                }

                var id = GetString(bEl, "id") ?? string.Empty;
                var page = GetString(bEl, "page") ?? string.Empty;
                var title = GetString(bEl, "title") ?? (string.IsNullOrWhiteSpace(id) ? $"#{entryIndex}" : id);
                var file = GetString(bEl, "file") ?? string.Empty;

                if (!IsSafeBoardId(id))
                {
                    problems.Add(new(
                        "board.invalidArtboard",
                        $"Artboard entry #{entryIndex} in `{boardPath}` has a missing or invalid id (`{id}`), so the viewer will drop it.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        "Give every artboard a lowercase slug id matching `^[a-z0-9][a-z0-9-_]{0,63}$`."));
                    continue;
                }

                if (!IsSafeBoardId(page))
                {
                    problems.Add(new(
                        "board.invalidArtboard",
                        $"Artboard `{id}` in `{boardPath}` has a missing or invalid page id (`{page}`), so the viewer will drop it.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        $"Assign artboard `{id}` to a valid page id matching `^[a-z0-9][a-z0-9-_]{{0,63}}$`."));
                    continue;
                }

                if (!artboardIds.Add(id))
                {
                    problems.Add(new(
                        "board.duplicateArtboard",
                        $"Board manifest `{boardPath}` declares duplicate artboard id `{id}`.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        $"Rename or remove the duplicate artboard `{id}`."));
                }

                if (pageIds.Count > 0 && !pageIds.Contains(page))
                {
                    problems.Add(new(
                        "board.unknownPage",
                        $"Artboard `{id}` references page `{page}` which is not declared in `{boardPath}`.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        $"Add page `{page}` or move artboard `{id}` onto an existing page."));
                }

                if (string.IsNullOrWhiteSpace(file)
                    || !ArtifactPath.IsSafe(file)
                    || !file.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add(new(
                        "board.invalidFile",
                        $"Artboard `{id}` (`{title}`) has a missing or unsafe HTML file path (`{file}`), so the viewer will drop it.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        $"Point artboard `{id}` to a relative `.html` file inside the artifact folder."));
                }
                else if (!paths.Contains(file))
                {
                    problems.Add(new(
                        "board.missingFile",
                        $"Artboard `{id}` (`{title}`) points to missing file `{file}`.",
                        file,
                        ArtifactProblemSeverity.Warning,
                        "Run `sync` or generate the referenced artboard HTML file."));
                }

                if (!TryGetFiniteDouble(bEl, "x", out var x)
                    || !TryGetFiniteDouble(bEl, "y", out var y)
                    || !TryGetFiniteDouble(bEl, "width", out var width)
                    || !TryGetFiniteDouble(bEl, "height", out var height)
                    || width <= 0
                    || height <= 0)
                {
                    problems.Add(new(
                        "board.invalidSize",
                        $"Artboard `{id}` (`{title}`) has invalid coordinates or dimensions.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        $"Set finite coordinates and dimensions (width {MinArtboardWidth:0}–{MaxArtboardWidth:0}, height {MinArtboardHeight:0}–{MaxArtboardHeight:0}) for `{id}`."));
                    continue;
                }

                if (width < MinArtboardWidth || width > MaxArtboardWidth || height < MinArtboardHeight || height > MaxArtboardHeight)
                {
                    problems.Add(new(
                        "board.invalidSize",
                        $"Artboard `{id}` (`{title}`) size {width:0}×{height:0} px is outside the viewer range ({MinArtboardWidth:0}–{MaxArtboardWidth:0} × {MinArtboardHeight:0}–{MaxArtboardHeight:0} px) and will be clamped.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        $"Set `{id}` width within {MinArtboardWidth:0}–{MaxArtboardWidth:0} px and height within {MinArtboardHeight:0}–{MaxArtboardHeight:0} px."));
                }

                // Use viewer-clamped dimensions for overlap detection so layout checks match what Desktop actually renders.
                var renderedWidth = Math.Clamp(width, MinArtboardWidth, MaxArtboardWidth);
                var renderedHeight = Math.Clamp(height, MinArtboardHeight, MaxArtboardHeight);
                validArtboards.Add(new(id, page, title, file, x, y, renderedWidth, renderedHeight));
            }

            CheckOverlaps(boardPath, validArtboards, sections, problems);
        }
    }

    private static void CheckOverlaps(
        string boardPath,
        List<BoardArtboardEntry> artboards,
        List<BoardSectionEntry> sections,
        List<ArtifactProblem> problems)
    {
        var overlapCount = 0;

        foreach (var pageGroup in artboards.GroupBy(static b => b.Page, StringComparer.Ordinal))
        {
            var ordered = pageGroup.OrderBy(static b => b.Y).ThenBy(static b => b.X).ThenBy(static b => b.Id, StringComparer.Ordinal).ToArray();
            for (var i = 0; i < ordered.Length && overlapCount < MaximumOverlapWarnings; i++)
            {
                var upper = ordered[i];
                for (var j = i + 1; j < ordered.Length && overlapCount < MaximumOverlapWarnings; j++)
                {
                    var lower = ordered[j];
                    var horizOverlap = Math.Min(upper.X + upper.Width, lower.X + lower.Width) - Math.Max(upper.X, lower.X);
                    if (horizOverlap <= 0) continue;

                    var bodyOverlapY = Math.Min(upper.Y + upper.Height, lower.Y + lower.Height) - Math.Max(upper.Y, lower.Y);
                    var gapY = lower.Y - (upper.Y + upper.Height);
                    var isBodyOverlap = bodyOverlapY > 0;
                    var isHeaderCollision = !isBodyOverlap && gapY < HeaderHeadroom;
                    if (!isBodyOverlap && !isHeaderCollision) continue;

                    overlapCount++;
                    var suggestedY = Math.Ceiling(upper.Y + upper.Height + RecommendedVerticalGap);
                    var suggestedX = Math.Ceiling(upper.X + upper.Width + RecommendedHorizontalGap);
                    var message = isBodyOverlap
                        ? $"Artboards `{upper.Id}` ({upper.Title}) and `{lower.Id}` ({lower.Title}) overlap on page `{upper.Page}` by {Math.Round(horizOverlap):0}×{Math.Round(bodyOverlapY):0} px."
                        : $"Artboard `{lower.Id}` ({lower.Title}) header collides with `{upper.Id}` ({upper.Title}) on page `{upper.Page}` (vertical gap is {Math.Round(gapY):0} px; needs at least {HeaderHeadroom:0} px).";
                    var hint = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Move artboard `{lower.Id}` to y >= {suggestedY:0} (or x >= {suggestedX:0}) on page `{upper.Page}`.");
                    problems.Add(new("board.overlap", message, boardPath, ArtifactProblemSeverity.Warning, hint));
                }
            }

            foreach (var sec in sections.Where(s => string.Equals(s.Page, pageGroup.Key, StringComparison.Ordinal)))
            {
                // At reference zoom 1.0, `.stage-section-label` is translated upward by 26px: vertical bounds [sec.Y - 26, sec.Y - 6].
                var secLeft = sec.X;
                var secRight = sec.X + SectionLabelWidth;
                var secTop = sec.Y - SectionLabelTopOffset;
                var secBottom = sec.Y - SectionLabelBottomOffset;

                foreach (var b in ordered)
                {
                    if (overlapCount >= MaximumOverlapWarnings) break;
                    // Artboard rendered box includes its title header above b.Y: [b.Y - 28, b.Y + b.Height].
                    var boardTop = b.Y - ArtboardTitleHeight;
                    var boardBottom = b.Y + b.Height;
                    var overlapsX = b.X < secRight && b.X + b.Width > secLeft;
                    var overlapsY = boardTop < secBottom && boardBottom > secTop;
                    if (!overlapsX || !overlapsY) continue;

                    overlapCount++;
                    var suggestedY = Math.Ceiling(sec.Y + 56.0);
                    problems.Add(new(
                        "board.sectionOverlap",
                        $"Artboard `{b.Id}` ({b.Title}) overlaps section label `{sec.Title}` on page `{b.Page}`.",
                        boardPath,
                        ArtifactProblemSeverity.Warning,
                        string.Create(CultureInfo.InvariantCulture, $"Move artboard `{b.Id}` to y >= {suggestedY:0} (or reposition section `{sec.Id}`).")));
                }
            }
        }
    }

    private static bool IsSafeBoardId(string? value)
        => !string.IsNullOrWhiteSpace(value) && SafeBoardIdRegex().IsMatch(value);

    private static string? GetString(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryGetFiniteDouble(JsonElement obj, string property, out double value)
    {
        if (obj.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out value) && double.IsFinite(value))
            return true;
        value = 0;
        return false;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeBoardIdRegex();
}
