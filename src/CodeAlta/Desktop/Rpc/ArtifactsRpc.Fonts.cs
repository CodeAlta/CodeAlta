using CodeAlta.Artifacts;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>
/// Host-mediated remote/cached font catalog browsing, live WOFF2 previews, and one-click artifact font installation
/// so every artifact type (existing and future) can offer rich typography without widening Desktop or artifact CSPs.
/// </content>
internal sealed partial class ArtifactsService
{
    /// <summary>Gets the shared host font catalog and installer service; null when fonts are unavailable.</summary>
    internal ArtifactFontService? Fonts { get; init; }

    /// <summary>Searches or browses the Fontsource open-source font catalog (and optionally lists fonts already bundled in an open artifact view).</summary>
    [NeoRpcMethod("fontCatalog", TimeoutMilliseconds = 20_000)]
    public async Task<ArtifactFontCatalogResponse> FontCatalogAsync(ArtifactFontCatalogRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || Fonts is null) return new("unavailable", [], 0, "none", false, []);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", [], 0, "none", false, []);

        IReadOnlyList<string> localFonts = [];
        if (!string.IsNullOrWhiteSpace(request.Token) && _views?.Find(request.Token) is { Document: null } view)
        {
            localFonts = ArtifactFontCss.ListFontFamilies(view.Folder);
        }

        try
        {
            var limit = request.Limit is > 0 ? Math.Clamp(request.Limit.Value, 1, 200) : 60;
            var result = await Fonts.SearchCatalogAsync(request.Query, request.Category, limit, request.CuratedOnly, cancellationToken).ConfigureAwait(false);
            var dtos = result.Fonts.Select(static f => new ArtifactFontCatalogItemDto(
                f.Id,
                f.Family,
                f.Category,
                f.Weights,
                f.Styles,
                f.Subsets,
                f.DefSubset,
                f.Variable,
                f.License,
                f.Curated)).ToArray();
            return new("ok", dtos, result.TotalCount, result.Source, result.Offline, localFonts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException { } && !cancellationToken.IsCancellationRequested)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(ex, "Could not load artifact font catalog.");
            return new("failed", [], 0, "none", true, localFonts);
        }
    }

    /// <summary>Returns a cached/downloaded WOFF2 preview payload (base64) for one Fontsource font family.</summary>
    [NeoRpcMethod("fontPreview", TimeoutMilliseconds = 20_000)]
    public async Task<ArtifactFontPreviewResponse> FontPreviewAsync(ArtifactFontPreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Fonts is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        if (!ArtifactFontService.IsValidFontId(request.FontId)) return new("invalid");

        try
        {
            var preview = await Fonts.GetPreviewAsync(request.FontId, cancellationToken).ConfigureAwait(false);
            return preview is null
                ? new("not_found")
                : new("ok", preview.FontId, preview.Family, preview.Format, preview.DataBase64, preview.FromCache);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(ex, $"Could not fetch preview for font '{request.FontId}'.");
            return new("failed");
        }
    }

    /// <summary>
    /// Downloads and installs a Fontsource font family into the open artifact's <c>assets/fonts/</c> and <c>assets/catalog.json</c>,
    /// triggering <c>sync</c> when the artifact type defines it so compiled outputs immediately include local <c>@font-face</c> rules.
    /// </summary>
    [NeoRpcMethod("installFont", TimeoutMilliseconds = 60_000)]
    public async Task<ArtifactInstallFontResponse> InstallFontAsync(ArtifactInstallFontRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (Fonts is null) return new("unavailable");
        if (!ArtifactFontService.IsValidFontId(request.FontId)) return new("invalid", Error: "Invalid font id.");

        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            if (place.FromOutside) return new("read_only", Error: "External artifacts are read-only.");

            var installed = await Fonts.InstallIntoArtifactAsync(
                Of(view),
                view.Folder,
                request.FontId,
                request.Weights,
                request.Styles,
                request.Subsets,
                place.Repository?.ProjectPath,
                cancellationToken).ConfigureAwait(false);

            var nextStamp = EditorStampOf(StampOf(ArtifactService.GetStamp(view.Folder), Of(view).GetTrust(view.Folder, place.OfProject)), view);
            var localFonts = ArtifactFontCss.ListFontFamilies(view.Folder);
            return new(
                "ok",
                FontId: installed.FontId,
                Family: installed.Family,
                Category: installed.Category,
                Stack: installed.Stack,
                License: installed.License,
                Rights: installed.Rights,
                Files: installed.Files,
                Revision: installed.Revision,
                Stamp: nextStamp,
                LocalFonts: localFonts,
                Synced: installed.Synced,
                SyncWarning: installed.SyncWarning);
        }
        catch (KeyNotFoundException ex)
        {
            return new("not_found", Error: OneLine(ex.Message, 300));
        }
        catch (ArgumentException ex)
        {
            return new("invalid", Error: OneLine(ex.Message, 300));
        }
        catch (InvalidOperationException ex)
        {
            return new("read_only", Error: OneLine(ex.Message, 300));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(ex, $"Could not install font '{request.FontId}'.");
            return new("failed", Error: OneLine(ex.Message, 300));
        }
    }
}

/// <summary>Request for <c>artifacts.fontCatalog</c>.</summary>
internal sealed record ArtifactFontCatalogRequest(
    string ExpectedEpoch,
    string? Token = null,
    string? Query = null,
    string? Category = null,
    int? Limit = null,
    bool CuratedOnly = false);

/// <summary>Catalog entry DTO returned by <c>artifacts.fontCatalog</c>.</summary>
internal sealed record ArtifactFontCatalogItemDto(
    string Id,
    string Family,
    string Category,
    IReadOnlyList<int> Weights,
    IReadOnlyList<string> Styles,
    IReadOnlyList<string> Subsets,
    string DefSubset,
    bool Variable,
    string License,
    bool Curated);

/// <summary>Response for <c>artifacts.fontCatalog</c>.</summary>
internal sealed record ArtifactFontCatalogResponse(
    string Status,
    IReadOnlyList<ArtifactFontCatalogItemDto> Fonts,
    int TotalCount,
    string Source,
    bool Offline,
    IReadOnlyList<string> LocalFonts);

/// <summary>Request for <c>artifacts.fontPreview</c>.</summary>
internal sealed record ArtifactFontPreviewRequest(string ExpectedEpoch, string FontId);

/// <summary>Response for <c>artifacts.fontPreview</c>.</summary>
internal sealed record ArtifactFontPreviewResponse(
    string Status,
    string? FontId = null,
    string? Family = null,
    string? Format = null,
    string? DataBase64 = null,
    bool FromCache = false);

/// <summary>Request for <c>artifacts.installFont</c>.</summary>
internal sealed record ArtifactInstallFontRequest(
    string ExpectedEpoch,
    string Token,
    string FontId,
    IReadOnlyList<int>? Weights = null,
    IReadOnlyList<string>? Styles = null,
    IReadOnlyList<string>? Subsets = null);

/// <summary>Response for <c>artifacts.installFont</c>.</summary>
internal sealed record ArtifactInstallFontResponse(
    string Status,
    string? FontId = null,
    string? Family = null,
    string? Category = null,
    string? Stack = null,
    string? License = null,
    string? Rights = null,
    IReadOnlyList<string>? Files = null,
    string? Revision = null,
    string? Stamp = null,
    IReadOnlyList<string>? LocalFonts = null,
    bool Synced = false,
    string? SyncWarning = null,
    string? Error = null);
