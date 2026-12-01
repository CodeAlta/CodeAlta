using System.Net;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// The page: the plain type of artifact. It is an HTML page, or a Markdown one, with the files it uses beside it, and
/// nothing a build step would make. Every other type is a page too, with a structure of its own on top.
/// </summary>
public sealed class PageArtifactType : IArtifactType
{
    /// <summary>The id of the type.</summary>
    public const string TypeId = "page";

    /// <summary>The largest file an operation writes, in bytes: the limit of a file of an artifact.</summary>
    public static readonly long MaximumFileBytes = ArtifactArchiveLimits.Default.MaximumFileBytes;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Gets the contribution of the type.</summary>
    public static ArtifactTypeContribution Contribution { get; } = new()
    {
        Id = TypeId,
        DisplayName = "Page",
        Description = "A page of plain HTML, CSS and JavaScript, or of Markdown, with its files beside it: a report, a comparison, a diagram, a small interactive tool.",
        Icon = "panel-top",
        Color = "#2d72d2",
        SkillName = "artifact-page",
        AgentPromptName = "artifact-page",
        CreateInputSchema = """{"type":"object","properties":{"format":{"type":"string","enum":["html","markdown"],"description":"What the page is written in; html by default."},"content":{"type":"string","description":"The text of the page; without it the page starts with its title."}},"additionalProperties":false}""",
        InputSlots =
        [
            new()
            {
                Slot = "theme",
                DisplayName = "Design system",
                Description = "Optional design tokens and styling mounted at inputs/theme/ (tokens.css, DESIGN.md).",
                AcceptedProtocols = ["design.tokens/v1"],
                Required = false,
                MaxCount = 4,
            },
            new()
            {
                Slot = "partner",
                DisplayName = "Secondary design system",
                Description = "Optional secondary or co-brand design system mounted at inputs/partner/ with --ds-partner-* tokens.",
                AcceptedProtocols = ["design.tokens/v1"],
                Required = false,
                MaxCount = 1,
            },
        ],
        Handler = new PageArtifactType(),
    };

    /// <inheritdoc />
    public IReadOnlyList<ArtifactOperation> Operations { get; } =
    [
        new()
        {
            Name = "write-file",
            Description = "Writes one file of the page, creating or replacing it: its text, or its bytes in base64.",
            InputSchema = """{"type":"object","properties":{"path":{"type":"string","description":"The path of the file, relative to the artifact, with forward slashes."},"content":{"type":"string","description":"The text of the file."},"contentBase64":{"type":"string","description":"The bytes of the file in base64, in place of content."}},"required":["path"],"additionalProperties":false}""",
            Handler = WriteFileAsync,
        },
        new()
        {
            Name = "delete-file",
            Description = "Removes one file of the page.",
            InputSchema = """{"type":"object","properties":{"path":{"type":"string","description":"The path of the file, relative to the artifact."}},"required":["path"],"additionalProperties":false}""",
            Handler = DeleteFileAsync,
        },
        new()
        {
            Name = "set-entry",
            Description = "Makes another .html or .md file of the artifact the page that opens.",
            InputSchema = """{"type":"object","properties":{"path":{"type":"string","description":"The path of the page, relative to the artifact."}},"required":["path"],"additionalProperties":false}""",
            Handler = SetEntryAsync,
        },
        new()
        {
            Name = "set-tweaks",
            Description = "Declares the controls of the tweaks of the page, replacing those it declared.",
            InputSchema = """{"type":"object","properties":{"tweaks":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"label":{"type":"string"},"kind":{"type":"string"},"default":{},"min":{"type":"number"},"max":{"type":"number"},"step":{"type":"number"},"options":{"type":"array"}},"required":["id","label","kind"]}}},"required":["tweaks"],"additionalProperties":false}""",
            Handler = SetTweaksAsync,
        },
    ];

    /// <inheritdoc />
    /// <remarks>
    /// The input, when there is one, is an object with <c>format</c> (<c>html</c>, the default, or <c>markdown</c>) and
    /// <c>content</c>, the text of the page; without content the page starts with its title.
    /// </remarks>
    /// <exception cref="ArgumentException">The input is not such an object.</exception>
    public async ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var input = context.Input;
        if (input is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) }) throw new ArgumentException("The input of a new page is an object with `format` and `content`.", nameof(context));
        var format = Text(input, "format") ?? "html";
        if (format is not ("html" or "markdown")) throw new ArgumentException($"The format of a page is `html` or `markdown`, not `{format}`.", nameof(context));
        var title = context.Manifest.Card?.Title ?? "Untitled";
        var entry = format == "html" ? "index.html" : "index.md";
        var themeLinks = format == "html" ? ThemeStylesheetLinks(context.Folder, context.Manifest.Uses) : [];
        var content = Text(input, "content") ?? (format == "html" ? Skeleton(title, themeLinks) : "# " + title + "\n");
        await SafeFile.WriteAllBytesAsync(ArtifactPath.Combine(context.Folder, entry), Utf8.GetBytes(content), cancellationToken).ConfigureAwait(false);
        return context.Manifest with { Entry = entry };
    }

    /// <inheritdoc />
    public ValueTask<string?> DescribeAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var paths = ArtifactArchive.ListContent(context.Folder, includeReview: false, []).Where(static path => !ArtifactPath.IsReserved(path)).ToArray();
        var builder = new StringBuilder();
        builder.Append("The page opens on `").Append(context.Manifest.Entry).Append("`. Its files");
        if (paths.Length > 40) builder.Append(" (the first 40 of ").Append(paths.Length).Append(')');
        builder.Append(":\n");
        foreach (var path in paths.Take(40))
        {
            builder.Append("- `").Append(path).Append("` (").Append(new FileInfo(Path.Combine(context.Folder, path.Replace('/', Path.DirectorySeparatorChar))).Length).Append(" bytes)\n");
        }

        return new(builder.ToString());
    }

    private static async ValueTask<ArtifactOperationResult> WriteFileAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var path = PagePath(context);
        var text = Text(context.Input, "content");
        var base64 = Text(context.Input, "contentBase64");
        if (text is null == base64 is null) throw new ArgumentException("A file is written from `content` or from `contentBase64`, one of the two.", nameof(context));
        byte[] bytes;
        try
        {
            bytes = text is not null ? Utf8.GetBytes(text) : Convert.FromBase64String(base64!);
        }
        catch (FormatException)
        {
            throw new ArgumentException("`contentBase64` is not base64.", nameof(context));
        }

        if (bytes.LongLength > MaximumFileBytes) throw new ArgumentException($"A file of an artifact holds at most {MaximumFileBytes / (1024 * 1024)} MiB.", nameof(context));
        var file = ArtifactPath.Combine(context.Folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await SafeFile.WriteAllBytesAsync(file, bytes, cancellationToken).ConfigureAwait(false);
        return new() { Changed = [path] };
    }

    private static ValueTask<ArtifactOperationResult> DeleteFileAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var path = PagePath(context);
        if (string.Equals(path, context.Manifest.Entry, StringComparison.Ordinal)) throw new ArgumentException("The page that opens is not removed: make another page the entry first.", nameof(context));
        var file = ArtifactPath.Combine(context.Folder, path);
        if (!File.Exists(file)) throw new FileNotFoundException($"The artifact has no file '{path}'.", path);
        File.Delete(file);
        return new(new ArtifactOperationResult { Changed = [path] });
    }

    private static ValueTask<ArtifactOperationResult> SetEntryAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var path = PagePath(context);
        if (!path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The page that opens is an .html or .md file.", nameof(context));
        if (!File.Exists(ArtifactPath.Combine(context.Folder, path))) throw new FileNotFoundException($"The artifact has no file '{path}'.", path);
        return new(new ArtifactOperationResult { Manifest = context.Manifest with { Entry = path } });
    }

    private static ValueTask<ArtifactOperationResult> SetTweaksAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        if (context.Input is not { ValueKind: JsonValueKind.Object } input || !input.TryGetProperty("tweaks", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("The input is an object with `tweaks`, a list of controls.", nameof(context));
        var tweaks = new List<ArtifactTweak>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("A control of a tweak is an object.", nameof(context));
            tweaks.Add(new ArtifactTweak
            {
                Id = Text(item, "id"),
                Label = Text(item, "label"),
                Kind = Text(item, "kind"),
                Default = item.TryGetProperty("default", out var value) ? value.Clone() : null,
                Min = Number(item, "min"),
                Max = Number(item, "max"),
                Step = Number(item, "step"),
                Options = item.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array ? [.. options.EnumerateArray().Select(static option => option.Clone())] : null,
                // What a later version, or a plugin, wrote in a control stays in it.
                Extra = item.EnumerateObject().Where(static member => member.Name is not ("id" or "label" or "kind" or "default" or "min" or "max" or "step" or "options"))
                    .ToDictionary(static member => member.Name, static member => member.Value.Clone(), StringComparer.Ordinal) is { Count: > 0 } extra ? extra : null,
            });
        }

        return new(new ArtifactOperationResult { Manifest = context.Manifest with { Tweaks = tweaks } });
    }

    // The path an operation names: a file of the page, never one the core keeps and never one an artifact cannot carry.
    private static string PagePath(ArtifactOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var path = Text(context.Input, "path");
        if (!ArtifactPath.IsSafe(path)) throw new ArgumentException($"'{path}' is not a path inside the artifact: relative, with forward slashes.", nameof(context));
        if (ArtifactPath.IsReserved(path!)) throw new ArgumentException($"'{path}' is kept by CodeAlta (the manifest, the card, the review, the plugin, the vendored libraries): it is not a file of the page.", nameof(context));
        return ArtifactPath.ForbiddenReason(path!) is { } reason ? throw new ArgumentException($"'{path}' cannot be a file of an artifact: {reason}", nameof(context)) : path!;
    }

    private static string? Text(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static double? Number(JsonElement element, string name)
        => element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number ? property.GetDouble() : null;

    private static IReadOnlyList<string> ThemeStylesheetLinks(string folder, IReadOnlyList<ArtifactInputBinding>? uses)
    {
        if (uses is not { Count: > 0 }) return [];
        var links = new List<string>();
        foreach (var binding in uses)
        {
            var mount = (binding.Lock?.Path ?? $"{ArtifactPath.InputsFolder}/{binding.EffectiveKey}/").TrimEnd('/');
            var cssRel = $"{mount}/tokens.css";
            if (File.Exists(ArtifactPath.Combine(folder, cssRel))) links.Add(cssRel);
        }

        return links;
    }

    // The page a new artifact starts with: its title, readable in the light and in the dark theme of who opens it: the
    // theme of the window that shows it (`data-codealta-theme`, which the helper of the host sets), else the one of the system.
    private static string Skeleton(string title, IReadOnlyList<string> themeLinks)
    {
        var encoded = WebUtility.HtmlEncode(title);
        var links = themeLinks.Count == 0
            ? string.Empty
            : "\n" + string.Join('\n', themeLinks.Select(static href => $"  <link rel=\"stylesheet\" href=\"{WebUtility.HtmlEncode(href)}\">"));
        var themedBody = themeLinks.Count == 0
            ? "body { margin: 2rem; font: 16px/1.5 system-ui, sans-serif; }"
            : "body { margin: 2rem; font-family: var(--ds-font-body, system-ui, sans-serif); background: var(--ds-color-surface, Canvas); color: var(--ds-color-ink, CanvasText); line-height: 1.5; }";
        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>{{encoded}}</title>{{links}}
              <style>
                :root { color-scheme: light dark; }
                :root[data-codealta-theme="light"] { color-scheme: light; }
                :root[data-codealta-theme="dark"] { color-scheme: dark; }
                {{themedBody}}
              </style>
            </head>
            <body>
              <h1>{{encoded}}</h1>
            </body>
            </html>

            """;
    }
}
