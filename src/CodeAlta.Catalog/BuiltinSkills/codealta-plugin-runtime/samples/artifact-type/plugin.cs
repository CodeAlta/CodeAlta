using System.Net;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

// A custom artifact type (`acme.checklist`) with structured operations, undo support, a Blueprint v6 editor script,
// a live view action (`checklist.filter`), automatic Word/PowerPoint/PDF export via IArtifactDocumentSource, and a
// type-specific CSV exporter.
[Plugin("acme-checklist", DisplayName = "Acme Checklist", Description = "Adds the acme.checklist artifact type with unified docx/pptx/pdf export, a CSV exporter, and a live Inspector.")]
public sealed class AcmeChecklistPlugin : PluginBase
{
    internal const string TypeId = "acme.checklist";
    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly ChecklistArtifactType TypeHandler = new();

    public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes()
    {
        yield return new ArtifactTypeContribution
        {
            Id = TypeId,
            DisplayName = "Checklist",
            Description = "Structured release or review checklist with status tracking, live filtering, and Word/PowerPoint/PDF/CSV export.",
            Icon = "check-square",
            Color = "#0ea5e9",
            Editor = PluginScript.File("ui/editor.js"),
            ViewActions =
            [
                new ArtifactViewAction
                {
                    Name = "checklist.filter",
                    Description = "Filter the items shown in the Checklist Inspector ('all', 'open', or 'done').",
                    InputSchema = """{"type":"object","properties":{"status":{"type":"string","enum":["all","open","done"]}},"required":["status"],"additionalProperties":false}""",
                },
            ],
            Handler = TypeHandler,
        };
    }

    public override IEnumerable<ArtifactExporterContribution> GetArtifactExporters()
    {
        yield return new ArtifactExporterContribution
        {
            Id = "acme.csv",
            DisplayName = "CSV checklist",
            Description = "Exports checklist items as UTF-8 CSV.",
            FileExtension = ".csv",
            MediaType = "text/csv",
            Types = [TypeId],
            OptionsSchema = """{"type":"object","properties":{"includeDone":{"type":"boolean","description":"Include completed items (default true)."}},"additionalProperties":false}""",
            Handler = new ChecklistCsvExporter(),
        };
    }

    internal sealed record ChecklistItem(string Id, string Title, bool Done);

    internal static List<ChecklistItem> ReadItems(string folder)
    {
        var path = Path.Combine(folder, "items.json");
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<List<ChecklistItem>>(File.ReadAllText(path, Utf8), JsonOptions) ?? [];
    }

    internal const string GeneratedIndexPath = "generated/index.html";

    internal static void WriteItemsAndHtml(string folder, string title, IReadOnlyList<ChecklistItem> items)
    {
        File.WriteAllText(Path.Combine(folder, "items.json"), JsonSerializer.Serialize(items, JsonOptions), Utf8);
        var indexPath = ArtifactPath.Combine(folder, GeneratedIndexPath);
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        File.WriteAllText(indexPath, RenderHtml(title, items), Utf8);
    }

    internal static string RenderHtml(string title, IReadOnlyList<ChecklistItem> items)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8" />
            <style>
              body { margin: 0; width: 1920px; height: 1080px; box-sizing: border-box; padding: 84px 96px; background: #0f172a; color: #f8fafc; font: 32px/1.45 system-ui, sans-serif; }
              h1 { margin: 0 0 36px; font-size: 64px; letter-spacing: -0.02em; }
              ul { list-style: none; padding: 0; margin: 0; display: grid; gap: 18px; }
              li { display: flex; align-items: center; gap: 20px; padding: 20px 26px; border-radius: 14px; background: #1e293b; border: 1px solid #334155; }
              li[data-done="true"] { opacity: 0.72; text-decoration: line-through; }
              .badge { font-size: 20px; font-weight: 700; padding: 4px 14px; border-radius: 999px; background: #0284c7; color: #fff; }
              li[data-done="true"] .badge { background: #16a34a; }
            </style>
            </head>
            <body>
            """);
        sb.Append("<h1>").Append(WebUtility.HtmlEncode(title)).Append("</h1><ul>");
        foreach (var item in items)
        {
            sb.Append("<li data-alta-id=\"").Append(WebUtility.HtmlEncode(item.Id))
              .Append("\" data-done=\"").Append(item.Done ? "true" : "false").Append("\">")
              .Append("<span class=\"badge\">").Append(item.Done ? "DONE" : "OPEN").Append("</span>")
              .Append("<span>").Append(WebUtility.HtmlEncode(item.Title)).Append("</span></li>");
        }
        sb.Append("</ul></body></html>");
        return sb.ToString();
    }

    private sealed class ChecklistArtifactType : IArtifactType, IArtifactDocumentSource
    {
        public IReadOnlyList<ArtifactOperation> Operations { get; }

        public ChecklistArtifactType()
        {
            Operations =
            [
                new ArtifactOperation
                {
                    Name = "list-items",
                    Description = "Returns all checklist items.",
                    ReadOnly = true,
                    Handler = ListItemsAsync,
                },
                new ArtifactOperation
                {
                    Name = "add-item",
                    Description = "Adds a checklist item and recompiles generated/index.html.",
                    Staged = true,
                    InputSchema = """{"type":"object","properties":{"title":{"type":"string"},"done":{"type":"boolean"}},"required":["title"],"additionalProperties":false}""",
                    Handler = AddItemAsync,
                },
                new ArtifactOperation
                {
                    Name = "remove-item",
                    Description = "Removes a checklist item by id and recompiles generated/index.html.",
                    Staged = true,
                    InputSchema = """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""",
                    Handler = RemoveItemAsync,
                },
            ];
        }

        public ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
        {
            var title = context.Manifest.Card?.Title ?? "Checklist";
            WriteItemsAndHtml(context.Folder, title,
            [
                new ChecklistItem("item-1", "Verify build & automated tests", false),
                new ChecklistItem("item-2", "Review release notes", false),
            ]);
            return ValueTask.FromResult(context.Manifest with { Entry = GeneratedIndexPath });
        }

        public ValueTask<bool> EnsureGeneratedAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
        {
            var indexPath = ArtifactPath.Combine(context.Folder, GeneratedIndexPath);
            if (File.Exists(indexPath)) return ValueTask.FromResult(false);
            Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
            File.WriteAllText(indexPath, RenderHtml(context.Manifest.Card?.Title ?? "Checklist", ReadItems(context.Folder)), Utf8);
            return ValueTask.FromResult(true);
        }

        public ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
        {
            var problems = new List<ArtifactProblem>();
            if (!File.Exists(Path.Combine(context.Folder, "items.json")))
                problems.Add(new ArtifactProblem("checklist.missingData", "Missing items.json data file.", "items.json"));
            return ValueTask.FromResult<IReadOnlyList<ArtifactProblem>>(problems);
        }

        public ValueTask<string?> DescribeAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
        {
            var items = ReadItems(context.Folder);
            var done = items.Count(static i => i.Done);
            return ValueTask.FromResult<string?>($"Checklist with {items.Count} item(s) ({done} done, {items.Count - done} open).");
        }

        // Implement IArtifactDocumentSource to inherit CodeAlta's shared docx, pptx, and pdf exporters automatically!
        public ArtifactDocumentFormatInfo? Describe(ArtifactDocumentFormat format) => format switch
        {
            ArtifactDocumentFormat.Docx => new ArtifactDocumentFormatInfo { DisplayName = "Word document (Checklist)", Description = "Exports the checklist canvas to Word (.docx)." },
            ArtifactDocumentFormat.Pptx => new ArtifactDocumentFormatInfo { DisplayName = "PowerPoint slide (Checklist)", Description = "Exports the checklist as an editable 16:9 PowerPoint slide." },
            ArtifactDocumentFormat.Pdf => new ArtifactDocumentFormatInfo { DisplayName = "PDF checklist", Description = "Exports the checklist as a 16:9 vector PDF." },
            _ => null,
        };

        public ValueTask<ArtifactExportDocument> PrepareAsync(ArtifactDocumentFormat format, ArtifactExportContext context, CancellationToken cancellationToken)
        {
            var title = context.Manifest.Card?.Title ?? "Checklist";
            var html = Utf8.GetBytes(RenderHtml(title, ReadItems(context.Folder)));
            return ValueTask.FromResult<ArtifactExportDocument>(new ArtifactCanvasPages(
                Size: new ArtifactCanvasSize(1920, 1080),
                Pages: [new ArtifactHtmlPage("checklist", html) { Title = title }])
            {
                Title = title,
                Lang = "en-US",
            });
        }

        private static ValueTask<ArtifactOperationResult> ListItemsAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
        {
            var items = ReadItems(context.Folder);
            return ValueTask.FromResult(new ArtifactOperationResult { Output = JsonSerializer.SerializeToElement(new { items }, JsonOptions) });
        }

        private static ValueTask<ArtifactOperationResult> AddItemAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
        {
            var title = context.Input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("title", out var t) ? t.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(title))
                throw new ArtifactOperationException("checklist.missingTitle", "A non-empty item title is required.");
            var done = context.Input is { ValueKind: JsonValueKind.Object } dObj && dObj.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True;

            var items = ReadItems(context.Folder);
            var id = $"item-{Guid.NewGuid().ToString("N")[..6]}";
            items.Add(new ChecklistItem(id, title, done));
            WriteItemsAndHtml(context.Folder, context.Manifest.Card?.Title ?? "Checklist", items);

            return ValueTask.FromResult(new ArtifactOperationResult
            {
                Changed = ["items.json", GeneratedIndexPath],
                Output = JsonSerializer.SerializeToElement(new { id, count = items.Count }, JsonOptions),
                Undo = new ArtifactUndoOperation("remove-item", JsonSerializer.SerializeToElement(new { id }, JsonOptions), $"Add '{title}'"),
            });
        }

        private static ValueTask<ArtifactOperationResult> RemoveItemAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
        {
            var id = context.Input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("id", out var prop) ? prop.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
                throw new ArtifactOperationException("checklist.missingId", "An item id is required.");
            var items = ReadItems(context.Folder);
            if (items.RemoveAll(i => string.Equals(i.Id, id, StringComparison.Ordinal)) == 0)
                throw new ArtifactOperationException("checklist.notFound", $"Item '{id}' was not found.");
            WriteItemsAndHtml(context.Folder, context.Manifest.Card?.Title ?? "Checklist", items);
            return ValueTask.FromResult(new ArtifactOperationResult
            {
                Changed = ["items.json", GeneratedIndexPath],
                Output = JsonSerializer.SerializeToElement(new { removed = id, count = items.Count }, JsonOptions),
            });
        }
    }

    private sealed class ChecklistCsvExporter : IArtifactExporter
    {
        public ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            var includeDone = context.Options is not { ValueKind: JsonValueKind.Object } obj
                || !obj.TryGetProperty("includeDone", out var prop)
                || prop.ValueKind != JsonValueKind.False;

            context.ReportProgress?.Invoke(new ArtifactExportProgress("Writing CSV rows…", 1, 2));
            var items = ReadItems(context.Folder);
            var losses = new List<ArtifactProblem>();
            var sb = new StringBuilder("id,title,done\n");
            foreach (var item in items)
            {
                if (!includeDone && item.Done)
                {
                    losses.Add(new ArtifactProblem("checklist.csv.omittedDone", $"Omitted completed item `{item.Id}` because includeDone=false.", "items.json", ArtifactProblemSeverity.Info));
                    continue;
                }
                sb.Append(item.Id).Append(",\"").Append(item.Title.Replace("\"", "\"\"")).Append("\",").Append(item.Done ? "true" : "false").Append('\n');
            }
            var bytes = Utf8.GetBytes(sb.ToString());
            output.Write(bytes, 0, bytes.Length);
            context.ReportProgress?.Invoke(new ArtifactExportProgress("Done", 2, 2));
            return ValueTask.FromResult<IReadOnlyList<ArtifactProblem>>(losses);
        }
    }
}
