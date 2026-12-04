using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>
/// Generic artifact input bindings (status, provider discovery, dry-run preview, atomic bind/update/detach,
/// reverse dependents) and host-mediated binary asset import (bypassing the 1 MiB JSON operation limit).
/// </content>
internal sealed partial class ArtifactsService
{
    private const int MaximumBoardJsonBytes = 1024 * 1024;

    /// <summary>
    /// Reads a bounded, link-safe <c>generated/board.json</c> manifest for an open artifact view via RPC so the host
    /// window can render multi-page Board View without widening Desktop's <c>connect-src</c> CSP to <c>artifact://</c>.
    /// </summary>
    [NeoRpcMethod("board")]
    public ArtifactBoardResponse Board(ArtifactViewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        try
        {
            var full = ArtifactPath.Combine(view.Folder, "generated/board.json");
            var info = new FileInfo(full);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return new("not_found");
            if (info.Length is <= 0 or > MaximumBoardJsonBytes)
                return new("invalid");
            var text = File.ReadAllText(full, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new("invalid");
            return new("ok", text);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return new("invalid");
        }
    }

    private static readonly FrozenDictionary<string, (string Kind, string Subfolder)> AllowedAssetExtensions =
        new Dictionary<string, (string Kind, string Subfolder)>(StringComparer.OrdinalIgnoreCase)
        {
            [".woff2"] = ("font", "assets/fonts"),
            [".woff"] = ("font", "assets/fonts"),
            [".ttf"] = ("font", "assets/fonts"),
            [".otf"] = ("font", "assets/fonts"),
            [".svg"] = ("logo", "assets/images"),
            [".png"] = ("image", "assets/images"),
            [".jpg"] = ("image", "assets/images"),
            [".jpeg"] = ("image", "assets/images"),
            [".webp"] = ("image", "assets/images"),
            [".gif"] = ("image", "assets/images"),
            [".mp4"] = ("video", "assets/video"),
            [".webm"] = ("video", "assets/video"),
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private ArtifactReferenceService? CreateReferences(string? space)
        => _artifacts is null || Projects is null ? null : new ArtifactReferenceService(_artifacts.InSpace(space), Projects);

    /// <summary>Lists declared input slots, pinned bindings, and upstream drift status for an open artifact view.</summary>
    [NeoRpcMethod("inputsStatus")]
    public async Task<ArtifactInputsStatusResponse> InputsStatusAsync(ArtifactViewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status, []);
        if (CreateReferences(view.Space) is not { } refs) return new("unavailable", []);
        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            var slots = await refs.GetInputStatusesAsync(view.Folder, place.Repository?.ProjectPath, cancellationToken).ConfigureAwait(false);
            var dtoSlots = slots.Select(static slot => new ArtifactInputSlotStatusDto(
                slot.Slot,
                slot.DisplayName,
                slot.Description,
                slot.Required,
                slot.MaxCount,
                slot.Accepts,
                [.. slot.Bindings.Select(static b => new ArtifactInputBindingStatusDto(
                    b.Binding.Slot ?? string.Empty,
                    b.Binding.EffectiveKey,
                    b.Binding.Protocol ?? string.Empty,
                    b.Binding.Source?.Id ?? string.Empty,
                    b.ProviderTitle ?? b.Binding.Source?.Name ?? b.Binding.Source?.Id ?? string.Empty,
                    b.ProviderProjectSlug ?? b.Binding.Source?.Project,
                    b.ProviderKey ?? b.Binding.Source?.Key,
                    b.Binding.Lock?.Path ?? $"{ArtifactPath.InputsFolder}/{b.Binding.EffectiveKey}",
                    b.Binding.Lock?.Digest,
                    b.UpstreamDigest,
                    b.UpstreamFolder,
                    b.State.ToString(),
                    b.HasUpstreamUpdate))])).ToArray();
            return new("ok", dtoSlots);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "Failed to read artifact input statuses.");
            return new("failed", []);
        }
    }

    /// <summary>Lists compatible provider artifacts (same-project first) offering any of the accepted protocols.</summary>
    [NeoRpcMethod("inputsProviders")]
    public async Task<ArtifactInputsProvidersResponse> InputsProvidersAsync(ArtifactInputsProvidersRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || Projects is null) return new("unavailable", []);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", []);
        if (!IsSpace(request.Space) || request.AcceptedProtocols is not { Count: > 0 }) return new("invalid", []);

        try
        {
            string? consumerProjectPath = null;
            if (!string.IsNullOrWhiteSpace(request.ProjectId))
            {
                var all = await Projects.LoadAsync(cancellationToken).ConfigureAwait(false);
                consumerProjectPath = all.FirstOrDefault(p => string.Equals(p.Id, request.ProjectId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Slug, request.ProjectId, StringComparison.OrdinalIgnoreCase))?.ProjectPath;
            }
            else if (!string.IsNullOrWhiteSpace(request.ProjectPath) && Path.IsPathFullyQualified(request.ProjectPath))
            {
                consumerProjectPath = Path.GetFullPath(request.ProjectPath);
            }

            var refs = new ArtifactReferenceService(_artifacts.InSpace(request.Space), Projects);
            var providers = await refs.FindProvidersAsync(consumerProjectPath, request.AcceptedProtocols, cancellationToken).ConfigureAwait(false);
            var cards = providers.Select(static p => new ArtifactProviderCardDto(
                p.Folder,
                p.Id,
                p.Title,
                p.Description,
                p.Type,
                p.Key,
                p.ProjectId,
                p.ProjectSlug,
                p.ProjectName,
                p.SameProject,
                p.OfferedProtocols,
                p.Color,
                p.Icon,
                ReadPreviewSwatches(p.Folder))).ToArray();
            return new("ok", cards);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "Failed to discover input providers.");
            return new("failed", []);
        }
    }

    /// <summary>Previews binding or updating an input slot on an open artifact view without writing to disk.</summary>
    [NeoRpcMethod("inputsPreview")]
    public async Task<ArtifactInputPreviewResponse> InputsPreviewAsync(ArtifactInputBindRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!ArtifactName.IsValid(request.Slot) || string.IsNullOrWhiteSpace(request.ProviderFolder) || !Path.IsPathFullyQualified(request.ProviderFolder))
            return new("invalid");

        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            var providerPlace = await _places.LocateAsync(request.ProviderFolder, cancellationToken).ConfigureAwait(false);
            var preview = await Of(view).PreviewInputAsync(view.Folder, new ArtifactInputBindingRequest
            {
                Slot = request.Slot,
                Key = request.Key,
                Protocol = request.Protocol,
                ProviderFolder = providerPlace.Folder,
                ProviderProject = providerPlace.Repository?.Slug ?? providerPlace.Repository?.Id,
                ProviderKey = request.ProviderKey,
                ProviderProjectPath = providerPlace.Repository?.ProjectPath,
            }, place.Repository?.ProjectPath, cancellationToken).ConfigureAwait(false);
            return new("ok", ToPreviewDto(preview));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or ArtifactOperationException or IOException)
        {
            return new("refused", Error: OneLine(exception.Message, 400));
        }
    }

    /// <summary>Atomically binds a provider artifact to an input slot on an open artifact view.</summary>
    [NeoRpcMethod("inputsBind")]
    public async Task<ArtifactInputMutateResponse> InputsBindAsync(ArtifactInputBindRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!ArtifactName.IsValid(request.Slot) || string.IsNullOrWhiteSpace(request.ProviderFolder) || !Path.IsPathFullyQualified(request.ProviderFolder))
            return new("invalid");

        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            if (place.FromOutside) return new("read_only");
            var providerPlace = await _places.LocateAsync(request.ProviderFolder, cancellationToken).ConfigureAwait(false);
            var outcome = await Of(view).BindInputAsync(view.Folder, new ArtifactInputBindingRequest
            {
                Slot = request.Slot,
                Key = request.Key,
                Protocol = request.Protocol,
                ProviderFolder = providerPlace.Folder,
                ProviderProject = providerPlace.Repository?.Slug ?? providerPlace.Repository?.Id,
                ProviderKey = request.ProviderKey,
                ProviderProjectPath = providerPlace.Repository?.ProjectPath,
            }, request.ExpectedRevision, place.Repository?.ProjectPath, cancellationToken).ConfigureAwait(false);
            return new("ok", outcome.Artifact.Revision, ToPreviewDto(outcome.Preview));
        }
        catch (ArtifactConflictException conflict)
        {
            return new("changed", conflict.CurrentRevision);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or ArtifactOperationException or IOException)
        {
            return new("refused", Error: OneLine(exception.Message, 400));
        }
    }

    /// <summary>Atomically updates an existing pinned input slot from its resolved upstream provider.</summary>
    [NeoRpcMethod("inputsUpdate")]
    public async Task<ArtifactInputMutateResponse> InputsUpdateAsync(ArtifactInputSlotRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!ArtifactName.IsValid(request.Slot)) return new("invalid");
        if (CreateReferences(view.Space) is not { } refs) return new("unavailable");

        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            if (place.FromOutside) return new("read_only");
            var outcome = await refs.UpdateInputAsync(view.Folder, request.Slot, request.Key, request.ExpectedRevision, place.Repository?.ProjectPath, cancellationToken).ConfigureAwait(false);
            return new("ok", outcome.Artifact.Revision, ToPreviewDto(outcome.Preview));
        }
        catch (ArtifactConflictException conflict)
        {
            return new("changed", conflict.CurrentRevision);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or ArtifactOperationException or KeyNotFoundException or DirectoryNotFoundException or IOException)
        {
            return new("refused", Error: OneLine(exception.Message, 400));
        }
    }

    /// <summary>Atomically detaches an optional input slot from an open artifact view.</summary>
    [NeoRpcMethod("inputsDetach")]
    public async Task<ArtifactInputMutateResponse> InputsDetachAsync(ArtifactInputSlotRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!ArtifactName.IsValid(request.Slot)) return new("invalid");

        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            if (place.FromOutside) return new("read_only");
            var (artifact, _) = await Of(view).DetachInputAsync(view.Folder, request.Slot, request.Key, request.ExpectedRevision, place.Repository?.ProjectPath, cancellationToken).ConfigureAwait(false);
            return new("ok", artifact.Revision);
        }
        catch (ArtifactConflictException conflict)
        {
            return new("changed", conflict.CurrentRevision);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or ArtifactOperationException or KeyNotFoundException or IOException)
        {
            return new("refused", Error: OneLine(exception.Message, 400));
        }
    }

    /// <summary>Lists all artifacts in registered projects that depend on a given provider artifact UUID ("Used by N").</summary>
    [NeoRpcMethod("inputsDependents")]
    public async Task<ArtifactDependentsResponse> InputsDependentsAsync(ArtifactDependentsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_artifacts is null || Projects is null) return new("unavailable", []);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", []);
        if (string.IsNullOrWhiteSpace(request.ProviderId)) return new("invalid", []);

        try
        {
            var refs = new ArtifactReferenceService(_artifacts, Projects);
            var deps = await refs.FindDependentsAsync(request.ProviderId, cancellationToken).ConfigureAwait(false);
            return new("ok", [.. deps.Select(static d => new ArtifactDependentDto(d.Folder, d.Id, d.Title, d.Type, d.Slot, d.Key, d.ProjectSlug))]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new("failed", []);
        }
    }

    /// <summary>
    /// Host-mediated binary asset import (fonts, SVG logos, raster images) bypassing the 1 MiB JSON operation cap.
    /// Validates extension, magic bytes, <see cref="ArtifactArchiveLimits"/>, and <see cref="ArtifactPath.ForbiddenReason"/>,
    /// copies into <c>assets/</c>, and records redistribution rights in <c>assets/catalog.json</c>.
    /// </summary>
    [NeoRpcMethod("importAsset")]
    public async Task<ArtifactImportAssetResponse> ImportAssetAsync(ArtifactImportAssetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);

        string? sourceFull = null;
        string displayFileName;
        byte[]? inlineBytes = null;
        if (!string.IsNullOrWhiteSpace(request.SourcePath))
        {
            if (!Path.IsPathFullyQualified(request.SourcePath)) return new("invalid");
            sourceFull = Path.GetFullPath(request.SourcePath);
            if (!File.Exists(sourceFull)) return new("not_found");
            displayFileName = Path.GetFileName(sourceFull);
        }
        else if (!string.IsNullOrWhiteSpace(request.FileName) && !string.IsNullOrWhiteSpace(request.ContentBase64))
        {
            displayFileName = Path.GetFileName(request.FileName.Trim());
            if (string.IsNullOrWhiteSpace(displayFileName)) return new("invalid");
            // Bound base64 input before decoding (~4/3 of 32 MiB).
            if (request.ContentBase64.Length > 45 * 1024 * 1024)
                return new("refused", Error: "Asset file must be between 1 byte and 32 MiB.");
            try
            {
                inlineBytes = Convert.FromBase64String(request.ContentBase64);
            }
            catch (FormatException)
            {
                return new("invalid", Error: "Asset content is not valid base64.");
            }
            if (inlineBytes.Length is 0 or > 32 * 1024 * 1024)
                return new("refused", Error: "Asset file must be between 1 byte and 32 MiB.");
        }
        else
        {
            return new("invalid");
        }

        var ext = Path.GetExtension(displayFileName);
        if (!AllowedAssetExtensions.TryGetValue(ext, out var spec))
            return new("refused", Error: $"Unsupported asset file type `{ext}`. Supported: .woff2, .woff, .ttf, .otf, .svg, .png, .jpg, .webp, .gif, .mp4, .webm.");

        if (sourceFull is not null)
        {
            var fileInfo = new FileInfo(sourceFull);
            if (fileInfo.Length is 0 or > 32 * 1024 * 1024)
                return new("refused", Error: "Asset file must be between 1 byte and 32 MiB.");
        }

        var baseSlug = SanitizeAssetFileName(Path.GetFileNameWithoutExtension(displayFileName));
        var extLower = ext.ToLowerInvariant();
        var relPath = $"{spec.Subfolder}/{baseSlug}{extLower}";
        if (!ArtifactPath.IsSafe(relPath) || ArtifactPath.IsReserved(relPath) || ArtifactPath.ForbiddenReason(relPath) is not null)
            return new("refused", Error: $"Asset target path `{relPath}` is not allowed.");

        var rights = request.Rights is "redistributable" or "internal-only" or "unknown" ? request.Rights : "unknown";

        try
        {
            var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
            if (place.FromOutside) return new("read_only");
            var bytes = inlineBytes ?? await File.ReadAllBytesAsync(sourceFull!, cancellationToken).ConfigureAwait(false);
            if (!MatchesMagicBytes(ext, bytes))
                return new("refused", Error: $"File bytes do not match expected `{ext}` format.");

            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var finalRelPath = relPath;
            var deduplicated = false;
            string? existingRevision = null;

            var snap = await Of(view).WriteFilesAtomicallyAsync(view.Folder, async (lockedFolder, ct) =>
            {
                // Validate and read assets/catalog.json BEFORE writing any files so malformed JSON never leaves an orphaned binary.
                var catalogPath = ArtifactPath.Combine(lockedFolder, "assets/catalog.json");
                JsonObject catalogRoot;
                if (File.Exists(catalogPath))
                {
                    var existingInfo = new FileInfo(catalogPath);
                    if (existingInfo.LinkTarget is not null || (existingInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("assets/catalog.json must not be a symbolic link.");
                    var parsedNode = JsonNode.Parse(await File.ReadAllTextAsync(catalogPath, Encoding.UTF8, ct).ConfigureAwait(false));
                    if (parsedNode is not JsonObject obj)
                        throw new InvalidDataException("assets/catalog.json root must be a JSON object.");
                    catalogRoot = obj;
                }
                else
                {
                    catalogRoot = new JsonObject { ["schemaVersion"] = 1, ["assets"] = new JsonArray() };
                }

                var assetsArr = catalogRoot["assets"] as JsonArray ?? new JsonArray();
                catalogRoot["assets"] = assetsArr;

                // 1. Immutable SHA-256 deduplication: verify candidate bytes on disk AND expected asset directory/type
                // under the lock so manually replaced files or wrong asset categories are never misidentified as duplicates,
                // and existing redistribution rights are always preserved untouched.
                var expectedPrefix = spec.Subfolder + "/";
                foreach (var node in assetsArr)
                {
                    if (node is JsonObject existing
                        && string.Equals(existing["sha256"]?.GetValue<string>(), sha256, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing["kind"]?.GetValue<string>(), spec.Kind, StringComparison.OrdinalIgnoreCase)
                        && existing["path"]?.GetValue<string>() is { Length: > 0 } existingPath
                        && existingPath.StartsWith(expectedPrefix, StringComparison.Ordinal)
                        && ArtifactPath.IsSafe(existingPath))
                    {
                        var existingFull = ArtifactPath.Combine(lockedFolder, existingPath);
                        var existingInfo = new FileInfo(existingFull);
                        if (!existingInfo.Exists || existingInfo.LinkTarget is not null || (existingInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;
                        var existingBytes = await File.ReadAllBytesAsync(existingFull, ct).ConfigureAwait(false);
                        if (string.Equals(Convert.ToHexStringLower(SHA256.HashData(existingBytes)), sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            finalRelPath = existingPath;
                            deduplicated = true;
                            return Array.Empty<(string, byte[])>();
                        }
                    }
                }

                // 2. Collision-safe naming: probe every candidate path until we find either an unused path or an
                // existing non-symlink file with identical bytes (preserving existing rights). Never overwrite an unrelated file.
                string? chosenRelPath = null;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    var candidate = attempt switch
                    {
                        0 => relPath,
                        1 => $"{spec.Subfolder}/{baseSlug}-{sha256[..8]}{extLower}",
                        _ => $"{spec.Subfolder}/{baseSlug}-{sha256[..8]}-{attempt}{extLower}",
                    };
                    if (!ArtifactPath.IsSafe(candidate) || ArtifactPath.IsReserved(candidate) || ArtifactPath.ForbiddenReason(candidate) is not null)
                        throw new InvalidDataException($"Collision-safe asset path `{candidate}` is not allowed.");

                    var candidateFull = ArtifactPath.Combine(lockedFolder, candidate);
                    var candidateInfo = new FileInfo(candidateFull);
                    if (!candidateInfo.Exists)
                    {
                        chosenRelPath = candidate;
                        break;
                    }

                    if (candidateInfo.LinkTarget is not null || (candidateInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    var diskBytes = await File.ReadAllBytesAsync(candidateFull, ct).ConfigureAwait(false);
                    var diskHash = Convert.ToHexStringLower(SHA256.HashData(diskBytes));
                    if (string.Equals(diskHash, sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        finalRelPath = candidate;
                        deduplicated = true;
                        return Array.Empty<(string, byte[])>();
                    }
                }

                if (chosenRelPath is null)
                    throw new InvalidDataException("Could not allocate a unique collision-safe asset path.");
                finalRelPath = chosenRelPath;

                var entry = new JsonObject
                {
                    ["path"] = finalRelPath,
                    ["kind"] = spec.Kind,
                    ["rights"] = rights,
                    ["sha256"] = sha256,
                };
                if (!string.IsNullOrWhiteSpace(request.Family)) entry["family"] = request.Family.Trim();
                if (!string.IsNullOrWhiteSpace(request.Weight)) entry["weight"] = request.Weight.Trim();
                if (!string.IsNullOrWhiteSpace(request.License)) entry["license"] = request.License.Trim();
                assetsArr.Add(entry);

                var catalogBytes = Encoding.UTF8.GetBytes(catalogRoot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
                return [(finalRelPath, bytes), ("assets/catalog.json", catalogBytes)];
            }, place.Repository?.ProjectPath, cancellationToken).ConfigureAwait(false);

            existingRevision = snap.Revision;
            _ = deduplicated;
            return new("ok", finalRelPath, existingRevision);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "Failed to import artifact binary asset.");
            return new("failed", Error: OneLine(exception.Message, 300));
        }
    }

    private static ArtifactInputPreviewDto ToPreviewDto(ArtifactInputPreview p)
        => new(p.Slot, p.Key, p.Protocol, p.MountPath, p.ProviderId, p.ProviderName, p.CurrentDigest, p.NewDigest, p.HasChanges, p.Added, p.Changed, p.Removed, (int)Math.Min(p.ProjectedBytes, int.MaxValue), p.Warnings, p.Release);

    private static IReadOnlyList<string>? ReadPreviewSwatches(string folder)
    {
        try
        {
            var basePath = ArtifactPath.Combine(folder, "tokens/base.tokens.json");
            if (!File.Exists(basePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(basePath));
            if (!doc.RootElement.TryGetProperty("color", out var colorObj) || colorObj.ValueKind != JsonValueKind.Object) return null;
            var swatches = new List<string>(5);
            foreach (var key in new[] { "surface", "ink", "accent", "secondary", "danger" })
            {
                if (colorObj.TryGetProperty(key, out var tok) && tok.ValueKind == JsonValueKind.Object
                    && tok.TryGetProperty("$value", out var val) && val.ValueKind == JsonValueKind.String
                    && val.GetString() is { Length: > 0 } s && s.StartsWith('#'))
                {
                    swatches.Add(s);
                }
            }

            return swatches.Count > 0 ? swatches : null;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeAssetFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (ch is '-' or '_' or ' ') sb.Append('-');
        }

        var cleaned = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "asset" : cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    private static bool MatchesMagicBytes(string ext, byte[] bytes)
    {
        if (bytes.Length < 4) return false;
        return ext.ToLowerInvariant() switch
        {
            ".woff2" => bytes[0] == 'w' && bytes[1] == 'O' && bytes[2] == 'F' && bytes[3] == '2',
            ".woff" => bytes[0] == 'w' && bytes[1] == 'O' && bytes[2] == 'F' && bytes[3] == 'F',
            ".ttf" => (bytes[0] == 0x00 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00) || (bytes[0] == 't' && bytes[1] == 'r' && bytes[2] == 'u' && bytes[3] == 'e'),
            ".otf" => bytes[0] == 'O' && bytes[1] == 'T' && bytes[2] == 'T' && bytes[3] == 'O',
            ".png" => bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 'P' && bytes[2] == 'N' && bytes[3] == 'G' && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A,
            ".jpg" or ".jpeg" => bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
            ".webp" => bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P',
            ".gif" => bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8' && (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a',
            ".mp4" => bytes.Length >= 12 && bytes[4] == 'f' && bytes[5] == 't' && bytes[6] == 'y' && bytes[7] == 'p',
            ".webm" => bytes.Length >= 4 && bytes[0] == 0x1A && bytes[1] == 0x45 && bytes[2] == 0xDF && bytes[3] == 0xA3,
            ".svg" => IsSafeBoundedSvg(bytes),
            _ => false,
        };
    }

    private static bool IsSafeBoundedSvg(byte[] bytes)
    {
        if (bytes.Length is 0 or > 2 * 1024 * 1024) return false;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 2 * 1024 * 1024,
                IgnoreComments = true,
                IgnoreProcessingInstructions = false,
            };
            using var reader = XmlReader.Create(ms, settings);
            var sawRoot = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.ProcessingInstruction) return false;
                if (reader.NodeType != XmlNodeType.Element) continue;
                var local = reader.LocalName;
                if (!sawRoot)
                {
                    if (!string.Equals(local, "svg", StringComparison.OrdinalIgnoreCase)) return false;
                    sawRoot = true;
                }

                // Restrict to a self-contained static SVG subset: no scripts, embedded HTML, inline stylesheets, or external image embeds.
                if (string.Equals(local, "script", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(local, "foreignObject", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(local, "style", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(local, "iframe", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(local, "object", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(local, "embed", StringComparison.OrdinalIgnoreCase))
                    return false;

                if (reader.HasAttributes)
                {
                    while (reader.MoveToNextAttribute())
                    {
                        var attrName = reader.LocalName;
                        var attrVal = reader.Value.Trim();
                        if (attrName.StartsWith("on", StringComparison.OrdinalIgnoreCase)) return false;
                        if (attrVal.Contains("javascript:", StringComparison.OrdinalIgnoreCase)
                            || attrVal.Contains("vbscript:", StringComparison.OrdinalIgnoreCase)
                            || attrVal.Contains("@import", StringComparison.OrdinalIgnoreCase))
                            return false;
                        // Only local fragment references (#id) are permitted in href / xlink:href so exported logos never fetch external resources.
                        if (string.Equals(attrName, "href", StringComparison.OrdinalIgnoreCase) && !attrVal.StartsWith('#'))
                            return false;
                        // Reject external url(...) references inside presentation/style attributes; allow only local url(#id).
                        if (HasExternalCssUrl(attrVal))
                            return false;
                    }

                    reader.MoveToElement();
                }
            }

            return sawRoot;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static bool HasExternalCssUrl(string value)
    {
        var idx = 0;
        while ((idx = value.IndexOf("url(", idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            idx += 4;
            while (idx < value.Length && char.IsWhiteSpace(value[idx])) idx++;
            if (idx < value.Length && (value[idx] == '\'' || value[idx] == '"')) idx++;
            while (idx < value.Length && char.IsWhiteSpace(value[idx])) idx++;
            if (idx >= value.Length || value[idx] != '#') return true;
        }

        return false;
    }
}

/// <summary>Response for <c>artifacts.board</c>.</summary>
internal sealed record ArtifactBoardResponse(string Status, string? BoardJson = null);

/// <summary>Live status of one bound input on a consumer artifact.</summary>
internal sealed record ArtifactInputBindingStatusDto(
    string Slot,
    string Key,
    string Protocol,
    string ProviderId,
    string ProviderName,
    string? ProviderProject,
    string? ProviderKey,
    string MountPath,
    string? PinnedDigest,
    string? UpstreamDigest,
    string? UpstreamFolder,
    string State,
    bool HasUpstreamUpdate);

/// <summary>Live status of one input slot on a consumer artifact.</summary>
internal sealed record ArtifactInputSlotStatusDto(
    string Slot,
    string DisplayName,
    string? Description,
    bool Required,
    int MaxCount,
    IReadOnlyList<string> Accepts,
    IReadOnlyList<ArtifactInputBindingStatusDto> Bindings);

/// <summary>Response for <c>artifacts.inputsStatus</c>.</summary>
internal sealed record ArtifactInputsStatusResponse(string Status, IReadOnlyList<ArtifactInputSlotStatusDto> Slots);

/// <summary>Request for <c>artifacts.inputsProviders</c>.</summary>
internal sealed record ArtifactInputsProvidersRequest(string ExpectedEpoch, IReadOnlyList<string> AcceptedProtocols, string? ProjectId = null, string? ProjectPath = null, string? Space = null);

/// <summary>Provider card returned by <c>artifacts.inputsProviders</c>.</summary>
internal sealed record ArtifactProviderCardDto(
    string Folder,
    string Id,
    string Title,
    string? Description,
    string Type,
    string? Key,
    string? ProjectId,
    string? ProjectSlug,
    string? ProjectName,
    bool SameProject,
    IReadOnlyList<string> OfferedProtocols,
    string? Color,
    string? Icon,
    IReadOnlyList<string>? Swatches);

/// <summary>Response for <c>artifacts.inputsProviders</c>.</summary>
internal sealed record ArtifactInputsProvidersResponse(string Status, IReadOnlyList<ArtifactProviderCardDto> Providers);

/// <summary>Request for <c>artifacts.inputsPreview</c> and <c>artifacts.inputsBind</c>.</summary>
internal sealed record ArtifactInputBindRpcRequest(
    string ExpectedEpoch,
    string Token,
    string Slot,
    string ProviderFolder,
    string? Key = null,
    string? Protocol = null,
    string? ProviderKey = null,
    string? ExpectedRevision = null);

/// <summary>Request for <c>artifacts.inputsUpdate</c> and <c>artifacts.inputsDetach</c>.</summary>
internal sealed record ArtifactInputSlotRpcRequest(string ExpectedEpoch, string Token, string Slot, string? Key = null, string? ExpectedRevision = null);

/// <summary>Diff preview payload for binding or updating an input.</summary>
internal sealed record ArtifactInputPreviewDto(
    string Slot,
    string Key,
    string Protocol,
    string MountPath,
    string ProviderId,
    string ProviderName,
    string? CurrentDigest,
    string NewDigest,
    bool HasChanges,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Changed,
    IReadOnlyList<string> Removed,
    int ProjectedBytes,
    IReadOnlyList<string> Warnings,
    string? Release);

/// <summary>Response for <c>artifacts.inputsPreview</c>.</summary>
internal sealed record ArtifactInputPreviewResponse(string Status, ArtifactInputPreviewDto? Preview = null, string? Error = null);

/// <summary>Response for <c>artifacts.inputsBind</c>, <c>inputsUpdate</c>, and <c>inputsDetach</c>.</summary>
internal sealed record ArtifactInputMutateResponse(string Status, string? Revision = null, ArtifactInputPreviewDto? Preview = null, string? Error = null);

/// <summary>Request for <c>artifacts.inputsDependents</c>.</summary>
internal sealed record ArtifactDependentsRequest(string ExpectedEpoch, string ProviderId);

/// <summary>Dependent consumer summary.</summary>
internal sealed record ArtifactDependentDto(string Folder, string Id, string Title, string Type, string Slot, string Key, string? ProjectSlug);

/// <summary>Response for <c>artifacts.inputsDependents</c>.</summary>
internal sealed record ArtifactDependentsResponse(string Status, IReadOnlyList<ArtifactDependentDto> Dependents);

/// <summary>Request for <c>artifacts.importAsset</c>.</summary>
internal sealed record ArtifactImportAssetRequest(
    string ExpectedEpoch,
    string Token,
    string? SourcePath = null,
    string Rights = "unknown",
    string? Family = null,
    string? Weight = null,
    string? License = null,
    string? FileName = null,
    string? ContentBase64 = null);

/// <summary>Response for <c>artifacts.importAsset</c>.</summary>
internal sealed record ArtifactImportAssetResponse(string Status, string? Path = null, string? Revision = null, string? Error = null);
