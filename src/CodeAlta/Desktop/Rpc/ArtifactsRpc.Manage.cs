using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>
/// Shell-level artifact management: creating an artifact in a chosen project folder, renaming or deleting an artifact,
/// listing existing artifact parent folders in a project, and reading a safe visual/text preview for catalog cards.
/// </content>
internal sealed partial class ArtifactsService
{
    private const int MaximumBannerPreviewBytes = 1024 * 1024;
    private const int MaximumExcerptReadBytes = 16 * 1024;
    private const int MaximumPreviewLines = 5;
    private const int MaximumPreviewLineLength = 120;

    /// <summary>Gets the project catalog used to resolve projects and sub-projects for artifact creation and folder suggestions.</summary>
    internal ProjectCatalog? Projects { get; init; }

    /// <summary>
    /// Gets the callback that runs a host-initiated <c>alta</c> command on behalf of the user (for create, rename, and delete),
    /// returning its exit code, stdout JSONL, and stderr.
    /// </summary>
    internal Func<IReadOnlyList<string>, string?, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? RunAlta { get; init; }

    /// <summary>Creates a new artifact in a project, optionally at a custom project-relative path.</summary>
    [NeoRpcMethod("create")]
    public async Task<ArtifactCreateResponse> CreateAsync(ArtifactCreateRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || RunAlta is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (!ValidSingleLine(request.ProjectId, 256) || !ArtifactName.IsValid(request.Name) || !ArtifactManifest.IsTypeId(request.Type))
            return new("invalid");
        if (request.Title is not null && !ValidSingleLine(request.Title, ArtifactCard.MaximumTitleLength)) return new("invalid");
        if (request.Description is not null && !ValidSingleLine(request.Description, ArtifactCard.MaximumDescriptionLength)) return new("invalid");
        var relativePath = string.IsNullOrWhiteSpace(request.Path) ? null : request.Path.Trim().Replace('\\', '/').Trim('/');
        if (relativePath is not null && !ArtifactPath.IsSafe(relativePath)) return new("invalid");

        var arguments = new List<string> { "artifact", "create", request.Name, "--type", request.Type, "--project", request.ProjectId.Trim() };
        if (relativePath is not null) arguments.AddRange(["--path", relativePath]);
        if (!string.IsNullOrWhiteSpace(request.Title)) arguments.AddRange(["--title", request.Title.Trim()]);
        if (!string.IsNullOrWhiteSpace(request.Description)) arguments.AddRange(["--description", request.Description.Trim()]);
        if (request.Uses is { Count: > 0 } uses)
        {
            foreach (var binding in uses)
            {
                if (!ArtifactName.IsValid(binding.Slot) || string.IsNullOrWhiteSpace(binding.ProviderRef) || binding.ProviderRef.Any(char.IsControl))
                    return new("invalid");
                if (binding.Key is not null && !ArtifactName.IsValid(binding.Key)) return new("invalid");
                var spec = binding.Key is null ? $"{binding.Slot}={binding.ProviderRef.Trim()}" : $"{binding.Slot}:{binding.Key}={binding.ProviderRef.Trim()}";
                arguments.AddRange(["--use", spec]);
            }
        }

        string? createStdin = null;
        if (!string.IsNullOrWhiteSpace(request.InputJson))
        {
            if (request.InputJson.Length > 65536) return new("invalid");
            try
            {
                using var parsed = JsonDocument.Parse(request.InputJson);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object) return new("invalid");
            }
            catch (JsonException)
            {
                return new("invalid");
            }

            createStdin = request.InputJson;
            arguments.Add("--stdin");
        }

        try
        {
            var (exitCode, stdout, stderr) = await RunAlta(arguments, createStdin, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                return new("failed", Error: ExtractAltaError(stdout, stderr));
            }

            string? folder = null;
            string? id = null;
            string? title = null;
            string? subProjectId = null;
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var kind) && kind.GetString() == "alta.artifact.created")
                    {
                        folder = ReadString(root, "path");
                        id = ReadString(root, "id");
                        title = ReadString(root, "title");
                        subProjectId = ReadString(root, "projectId");
                        break;
                    }
                }
                catch (JsonException)
                {
                    // Ignore non-JSON lines.
                }
            }

            if (folder is null) return new("failed", Error: "The artifact was created, but its folder could not be read.");
            if (subProjectId is null && Projects is not null)
            {
                var allProjects = await Projects.LoadAsync(cancellationToken).ConfigureAwait(false);
                var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                subProjectId = allProjects.FirstOrDefault(p => p.Kind == ProjectKind.Artifact
                    && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.ProjectPath)), normalized, comparison))?.Id;
            }

            return new("ok", Folder: folder, Id: id, Title: title, SubProjectId: subProjectId, SessionKind: $"artifact/{request.Type}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "Could not create artifact via RPC.");
            return new("failed", Error: "The artifact could not be created.");
        }
    }

    /// <summary>Renames an artifact (updates its card title and optionally its description).</summary>
    [NeoRpcMethod("rename")]
    public async Task<ArtifactRenameResponse> RenameAsync(ArtifactRenameRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || RunAlta is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (request.Folder is not { Length: > 0 and <= MaximumPathUnits } folder || !Path.IsPathFullyQualified(folder)) return new("invalid");
        if (!ValidSingleLine(request.Title, ArtifactCard.MaximumTitleLength)) return new("invalid");
        if (request.Description is not null && (request.Description.Length > ArtifactCard.MaximumDescriptionLength || request.Description.Any(char.IsControl))) return new("invalid");

        var title = request.Title.Trim();
        var arguments = new List<string> { "artifact", "update", folder, "--title", title };
        if (request.Description is not null) arguments.AddRange(["--description", request.Description.Trim()]);

        try
        {
            var (exitCode, stdout, stderr) = await RunAlta(arguments, null, cancellationToken).ConfigureAwait(false);
            return exitCode == 0
                ? new("ok", Title: title)
                : new("failed", Error: ExtractAltaError(stdout, stderr));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "Could not rename artifact via RPC.");
            return new("failed", Error: "The artifact could not be renamed.");
        }
    }

    /// <summary>Deletes an artifact from its project map, optionally deleting its folder on disk as well.</summary>
    [NeoRpcMethod("delete")]
    public async Task<ArtifactDeleteResponse> DeleteAsync(ArtifactDeleteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || RunAlta is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (request.Folder is not { Length: > 0 and <= MaximumPathUnits } folder || !Path.IsPathFullyQualified(folder)) return new("invalid");

        var arguments = request.DeleteFiles
            ? (IReadOnlyList<string>)["artifact", "delete", folder, "--delete-files"]
            : ["artifact", "delete", folder];

        try
        {
            var (exitCode, stdout, stderr) = await RunAlta(arguments, null, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0) return new("failed", Error: ExtractAltaError(stdout, stderr));
            _views?.CloseFolder(folder);
            return new("ok");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "Could not delete artifact via RPC.");
            return new("failed", Error: "The artifact could not be deleted.");
        }
    }

    /// <summary>
    /// Suggests folders inside a project for placing a new artifact: existing parent folders that already hold
    /// artifacts in that project, plus common top-level folders (such as <c>artifacts</c> or <c>docs</c>).
    /// </summary>
    [NeoRpcMethod("projectFolders")]
    public async Task<ArtifactProjectFoldersResponse> ProjectFoldersAsync(ArtifactProjectFoldersRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Projects is null) return new("unavailable", "artifacts", [], []);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", "artifacts", [], []);
        if (!ValidSingleLine(request.ProjectId, 256)) return new("invalid", "artifacts", [], []);

        try
        {
            var all = await Projects.LoadAsync(cancellationToken).ConfigureAwait(false);
            var project = all.FirstOrDefault(p => string.Equals(p.Id, request.ProjectId.Trim(), StringComparison.Ordinal) && p.Kind == ProjectKind.Project && !p.Archived);
            if (project is null) return new("not_found", "artifacts", [], []);

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.ProjectPath));
            var artifactFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sub in all.Where(p => p.Kind == ProjectKind.Artifact && !p.Archived && !p.Installed && string.Equals(p.ParentId, project.Id, StringComparison.Ordinal)))
            {
                var rel = Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(sub.ProjectPath))).Replace('\\', '/');
                if (rel.StartsWith("..", StringComparison.Ordinal) || rel == ".") continue;
                var slash = rel.LastIndexOf('/');
                var parent = slash > 0 ? rel[..slash] : string.Empty;
                if (parent.Length > 0 && ArtifactPath.IsSafe(parent)) artifactFolders.Add(parent);
            }

            var topFolders = new List<string>();
            if (Directory.Exists(root))
            {
                foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(static d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(name) || name.StartsWith('.') || name is "node_modules" or "bin" or "obj" or "dist" or "build" or "tmp") continue;
                    if (ArtifactPath.IsSafe(name)) topFolders.Add(name);
                    if (topFolders.Count >= 40) break;
                }
            }

            var orderedExisting = artifactFolders.OrderBy(static folder => folder, StringComparer.OrdinalIgnoreCase).ToArray();
            return new("ok", "artifacts", orderedExisting, topFolders);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new("failed", "artifacts", [], []);
        }
    }

    /// <summary>
    /// Reads a safe, lightweight preview for a catalog card: the artifact's <c>card/banner.*</c> image (when present and
    /// small enough) or a sanitized plain-text heading and excerpt from its entry document.
    /// </summary>
    [NeoRpcMethod("cardPreview")]
    public ArtifactCardPreviewResponse CardPreview(ArtifactCardPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (request.Folder is not { Length: > 0 and <= MaximumPathUnits } folder || !Path.IsPathFullyQualified(folder)) return new("invalid");

        try
        {
            if (!File.Exists(Path.Combine(folder, ArtifactManifest.FileName))) return new("not_found");
            var read = ArtifactService.ReadManifest(folder);
            if (read.Manifest is not { } manifest || read.State == ArtifactManifestState.Invalid) return new("invalid");

            string? bannerDataUrl = null;
            string? candidateBanner = manifest.Card?.Banner is { Length: > 0 } declared && ArtifactPath.IsSafe(declared)
                ? declared
                : File.Exists(Path.Combine(folder, "card", "banner.jpg"))
                    ? ArtifactService.AutoBannerPath
                    : File.Exists(Path.Combine(folder, "card", "banner.png"))
                        ? "card/banner.png"
                        : File.Exists(Path.Combine(folder, "card", "banner.webp"))
                            ? "card/banner.webp"
                            : null;
            if (candidateBanner is not null)
            {
                if (ArtifactContent.Resolve(folder, candidateBanner, plain: false) is { } bannerFile
                    && bannerFile.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    && !bannerFile.ContentType.Contains("svg", StringComparison.OrdinalIgnoreCase))
                {
                    var info = new FileInfo(bannerFile.FullPath);
                    if (info.Exists && info.Length > 0 && info.Length <= MaximumBannerPreviewBytes
                        && ArtifactContent.Read(folder, bannerFile) is { } bytes
                        && ArtifactBannerRenderer.HasValidImageSignature(bytes, bannerFile.ContentType))
                    {
                        bannerDataUrl = $"data:{bannerFile.ContentType};base64,{Convert.ToBase64String(bytes)}";
                    }
                }
            }

            var entry = manifest.Entry ?? ArtifactContent.IndexDocument;
            var format = entry.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? "markdown" : "html";
            string? heading = null;
            var lines = new List<string>();
            if (ArtifactContent.Resolve(folder, entry, plain: false) is { } entryFile && File.Exists(entryFile.FullPath))
            {
                var bytes = ReadPrefix(entryFile.FullPath, MaximumExcerptReadBytes);
                if (bytes.Length > 0 && ArtifactSecretScanner.Scan(entry, bytes, _artifacts.GetKnownSecrets()).Count == 0)
                {
                    var text = Encoding.UTF8.GetString(bytes);
                    (heading, lines) = format == "markdown" ? ExtractMarkdownPreview(text) : ExtractHtmlPreview(text);
                }
            }

            return new("ok", BannerDataUrl: bannerDataUrl, Format: format, Heading: heading, Lines: lines);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new("failed");
        }
    }

    private static byte[] ReadPrefix(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = (int)Math.Min(stream.Length, maxBytes);
        if (length <= 0) return [];
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var chunk = stream.Read(buffer, read, length - read);
            if (chunk == 0) break;
            read += chunk;
        }
        return read == length ? buffer : buffer[..read];
    }

    private static (string? Heading, List<string> Lines) ExtractMarkdownPreview(string text)
    {
        string? heading = null;
        var lines = new List<string>(MaximumPreviewLines);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)) continue;
            if (heading is null && line.StartsWith('#'))
            {
                heading = TrimPreview(line.TrimStart('#', ' '));
                continue;
            }
            var cleaned = TrimPreview(MarkdownSyntax().Replace(line, "$1"));
            if (cleaned.Length > 0)
            {
                lines.Add(cleaned);
                if (lines.Count >= MaximumPreviewLines) break;
            }
        }
        return (heading, lines);
    }

    internal static (string? Heading, List<string> Lines) ExtractHtmlPreview(string html)
    {
        var stripped = ScriptStyleBlock().Replace(html, "\n");
        // If ReadPrefix truncated inside an open <style>, <script>, <svg>, <noscript>, or <head> block, drop the unclosed tail so raw CSS/JS never leaks into card text.
        stripped = UnclosedScriptStyleBlock().Replace(stripped, "\n");
        string? heading = null;
        if (HeadingTag().Match(stripped) is { Success: true } match)
        {
            heading = TrimPreview(WebUtility.HtmlDecode(HtmlTag().Replace(match.Groups[1].Value, " ")));
        }

        var body = BodyTag().Match(stripped) is { Success: true } bodyMatch ? bodyMatch.Groups[1].Value : stripped;
        body = BlockBreakTag().Replace(body, "\n");
        var plain = WebUtility.HtmlDecode(HtmlTag().Replace(body, " "));
        var lines = new List<string>(MaximumPreviewLines);
        foreach (var raw in plain.Split('\n'))
        {
            var cleaned = TrimPreview(raw);
            if (cleaned.Length == 0) continue;
            if (heading is not null && string.Equals(cleaned, heading, StringComparison.OrdinalIgnoreCase)) continue;
            lines.Add(cleaned);
            if (lines.Count >= MaximumPreviewLines) break;
        }
        return (heading, lines);
    }

    private static string TrimPreview(string value)
    {
        var normalized = WhitespaceRun().Replace(value, " ").Trim();
        return normalized.Length <= MaximumPreviewLineLength ? normalized : normalized[..(MaximumPreviewLineLength - 1)].TrimEnd() + "…";
    }

    private static bool ValidSingleLine(string? value, int maximum)
        => !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= maximum && !value.Any(char.IsControl);

    private static string? ReadString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static string ExtractAltaError(string stdout, string stderr)
    {
        foreach (var stream in new[] { stderr, stdout })
        {
            foreach (var line in stream.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && ReadString(doc.RootElement, "message") is { } message)
                        return OneLine(message, 400);
                }
                catch (JsonException)
                {
                    // Fall through to plain text line.
                }
            }
        }
        var fallback = stderr.Length > 0 ? stderr : stdout;
        return fallback.Length > 0 ? OneLine(fallback, 400) : "The operation failed.";
    }

    [GeneratedRegex(@"<(?:script|style|svg|noscript|head)\b[^>]*>[\s\S]*?</(?:script|style|svg|noscript|head)>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptStyleBlock();

    [GeneratedRegex(@"<(?:script|style|svg|noscript|head)\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase)]
    private static partial Regex UnclosedScriptStyleBlock();

    [GeneratedRegex(@"<h[1-3]\b[^>]*>([\s\S]*?)</h[1-3]>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingTag();

    [GeneratedRegex(@"<body\b[^>]*>([\s\S]*?)</body>", RegexOptions.IgnoreCase)]
    private static partial Regex BodyTag();

    [GeneratedRegex(@"</?(?:p|div|li|tr|br|h[1-6]|section|article|header|footer|aside|blockquote|pre)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreakTag();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"[*_`]+([^`*_]+)[*_`]+")]
    private static partial Regex MarkdownSyntax();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();
}

/// <summary>One input slot binding passed when creating an artifact.</summary>
internal sealed record ArtifactCreateUseBinding(string Slot, string ProviderRef, string? Key = null);

/// <summary>Creates a new artifact in a project, optionally at a custom project-relative path, with bound input artifacts, and optional JSON create input.</summary>
internal sealed record ArtifactCreateRpcRequest(string ExpectedEpoch, string ProjectId, string Type, string Name, string? Title = null, string? Description = null, string? Path = null, IReadOnlyList<ArtifactCreateUseBinding>? Uses = null, string? InputJson = null);

/// <summary>Result of creating an artifact.</summary>
internal sealed record ArtifactCreateResponse(string Status, string? Folder = null, string? Id = null, string? Title = null, string? SubProjectId = null, string? Error = null, string? SessionKind = null);

/// <summary>Renames an artifact (title and optional description).</summary>
internal sealed record ArtifactRenameRequest(string ExpectedEpoch, string Folder, string Title, string? Description = null);

/// <summary>Result of renaming an artifact.</summary>
internal sealed record ArtifactRenameResponse(string Status, string? Title = null, string? Error = null);

/// <summary>Deletes an artifact from its project map, optionally deleting its folder from disk.</summary>
internal sealed record ArtifactDeleteRequest(string ExpectedEpoch, string Folder, bool DeleteFiles = false);

/// <summary>Result of deleting an artifact.</summary>
internal sealed record ArtifactDeleteResponse(string Status, string? Error = null);

/// <summary>Requests suggested parent folders inside a project for placing a new artifact.</summary>
internal sealed record ArtifactProjectFoldersRequest(string ExpectedEpoch, string ProjectId);

/// <summary>Suggested folders inside a project for placing a new artifact.</summary>
internal sealed record ArtifactProjectFoldersResponse(string Status, string DefaultFolder, IReadOnlyList<string> ExistingArtifactFolders, IReadOnlyList<string> TopFolders);

/// <summary>Requests a lightweight visual/text preview for an artifact catalog card.</summary>
internal sealed record ArtifactCardPreviewRequest(string ExpectedEpoch, string Folder);

/// <summary>Lightweight preview of an artifact card (banner image or sanitized text excerpt).</summary>
internal sealed record ArtifactCardPreviewResponse(string Status, string? BannerDataUrl = null, string? Format = null, string? Heading = null, IReadOnlyList<string>? Lines = null);
