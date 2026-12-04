using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>What is asked to bind a provider artifact into an input slot of a consumer artifact.</summary>
public sealed record ArtifactInputBindingRequest
{
    /// <summary>Gets the slot name declared on the consumer type (for example <c>theme</c>, <c>partner</c>, <c>dataset</c>).</summary>
    public required string Slot { get; init; }

    /// <summary>Gets the folder of the provider artifact to project.</summary>
    public required string ProviderFolder { get; init; }

    /// <summary>
    /// Gets the instance key for multi-instance slots (<see cref="ArtifactInputSlot.MaxCount"/> &gt; 1); null to use
    /// <see cref="Slot"/>. The binding is materialized under <c>inputs/&lt;key&gt;/</c>.
    /// </summary>
    public string? Key { get; init; }

    /// <summary>Gets the protocol id to negotiate; null to pick the first protocol accepted by the slot and offered by the provider.</summary>
    public string? Protocol { get; init; }

    /// <summary>Gets the symbolic project id or slug of the provider, recorded as a hint in <see cref="ArtifactInputSource.Project"/>; null for none.</summary>
    public string? ProviderProject { get; init; }

    /// <summary>Gets the declared key of the provider in its project map, recorded as a hint in <see cref="ArtifactInputSource.Key"/>; null for none.</summary>
    public string? ProviderKey { get; init; }

    /// <summary>Gets the folder of the provider's project (for resolving project-scoped plugin types); null for none.</summary>
    public string? ProviderProjectPath { get; init; }
}

/// <summary>What projecting a provider artifact into an input slot produces before or during a bind/update.</summary>
/// <param name="Slot">The slot name.</param>
/// <param name="Key">The mount key (<c>inputs/&lt;key&gt;/</c>).</param>
/// <param name="Protocol">The negotiated protocol id.</param>
/// <param name="MountPath">The relative mount folder inside the consumer (<c>inputs/&lt;key&gt;/</c>).</param>
/// <param name="ProviderId">The UUID of the provider artifact.</param>
/// <param name="ProviderName">The display title of the provider artifact.</param>
/// <param name="CurrentDigest">The digest currently pinned in the consumer for this slot/key; null when not yet bound.</param>
/// <param name="NewDigest">The deterministic content payload digest of the projected files.</param>
/// <param name="Added">Relative file paths that would be added under <paramref name="MountPath"/>.</param>
/// <param name="Changed">Relative file paths whose bytes would change under <paramref name="MountPath"/>.</param>
/// <param name="Removed">Relative file paths that would be removed from <paramref name="MountPath"/>.</param>
/// <param name="ProjectedBytes">Total uncompressed size in bytes of the projected files.</param>
/// <param name="Warnings">Non-fatal conversion, rights, or deprecation warnings from the provider projection.</param>
/// <param name="Release">Optional provider release string.</param>
public sealed record ArtifactInputPreview(
    string Slot,
    string Key,
    string Protocol,
    string MountPath,
    string ProviderId,
    string ProviderName,
    string? CurrentDigest,
    string NewDigest,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Changed,
    IReadOnlyList<string> Removed,
    long ProjectedBytes,
    IReadOnlyList<string> Warnings,
    string? Release = null)
{
    /// <summary>Gets whether applying this preview would change any file or digest in the consumer.</summary>
    public bool HasChanges => !string.Equals(CurrentDigest, NewDigest, StringComparison.Ordinal) || Added.Count > 0 || Changed.Count > 0 || Removed.Count > 0;
}

/// <summary>What binding or updating an input slot on a consumer artifact produced.</summary>
/// <param name="Artifact">The updated consumer artifact snapshot.</param>
/// <param name="Binding">The binding entry recorded in <see cref="ArtifactManifest.Uses"/>.</param>
/// <param name="Preview">The diff that was applied.</param>
public sealed record ArtifactInputBindOutcome(ArtifactSnapshot Artifact, ArtifactInputBinding Binding, ArtifactInputPreview Preview);

public sealed partial class ArtifactService
{
    private sealed record PreparedInput(ArtifactInputBinding Binding, string MountPath, IReadOnlyList<ArtifactProjectedFile> Files, ArtifactInputPreview Preview);

    /// <summary>
    /// Computes the deterministic <c>sha256:&lt;hex&gt;</c> content payload digest of a set of projected files: sorted
    /// by relative path, hashing path length, UTF-8 path, and file bytes, with zero timestamps or host metadata.
    /// </summary>
    /// <param name="files">The projected files.</param>
    /// <returns>The digest string prefixed with <c>sha256:</c>.</returns>
    public static string ComputeProjectionDigest(IReadOnlyList<ArtifactProjectedFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> fileHash = stackalloc byte[SHA256.HashSizeInBytes];
        foreach (var file in files.OrderBy(static entry => entry.RelativePath, StringComparer.Ordinal))
        {
            SHA256.HashData(file.Content, fileHash);
            var name = Encoding.UTF8.GetBytes(file.RelativePath);
            hash.AppendData(Encoding.UTF8.GetBytes(name.Length + ":"));
            hash.AppendData(name);
            hash.AppendData(fileHash);
        }

        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// Computes the deterministic <c>sha256:&lt;hex&gt;</c> digest of the files currently materialized inside a consumer's
    /// mount folder (for example <c>inputs/theme/</c>), using the exact same algorithm as <see cref="ComputeProjectionDigest"/>.
    /// </summary>
    /// <param name="consumerFolder">The folder of the consumer artifact.</param>
    /// <param name="mountPath">The mount folder relative to the consumer (for example <c>inputs/theme/</c>).</param>
    /// <returns>The digest string, or <see langword="null"/> when the mount folder does not exist.</returns>
    public static string? ComputeMountedDigest(string consumerFolder, string mountPath)
    {
        var mountFull = ResolveMountDirectory(consumerFolder, mountPath);
        if (!Directory.Exists(mountFull)) return null;
        var files = ReadMountedFiles(mountFull);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> fileHash = stackalloc byte[SHA256.HashSizeInBytes];
        foreach (var (path, bytes) in files.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            SHA256.HashData(bytes, fileHash);
            var name = Encoding.UTF8.GetBytes(path);
            hash.AppendData(Encoding.UTF8.GetBytes(name.Length + ":"));
            hash.AppendData(name);
            hash.AppendData(fileHash);
        }

        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// Projects a provider artifact through its <see cref="IArtifactType.ProjectAsync"/> implementation for a specific
    /// protocol and slot mount key, validating every emitted file path and size limit without modifying either artifact.
    /// </summary>
    /// <param name="providerFolder">The folder of the provider artifact.</param>
    /// <param name="protocol">The versioned protocol id to project.</param>
    /// <param name="slotKey">The consumer mount key (for namespacing emitted CSS variables or assets).</param>
    /// <param name="providerProjectPath">The folder of the provider's project; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the projection.</param>
    /// <returns>The validated projection, its deterministic digest, and the provider's manifest.</returns>
    public async ValueTask<(ArtifactManifest ProviderManifest, ArtifactProjectionResult Projection, string Digest)> ProjectProviderAsync(
        string providerFolder, string protocol, string slotKey, string? providerProjectPath, CancellationToken cancellationToken)
    {
        var full = FullPath(providerFolder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        return await ProjectProviderLockedAsync(full, protocol, slotKey, providerProjectPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Previews binding or updating a consumer artifact's input slot from a provider artifact without writing to disk.
    /// </summary>
    /// <param name="consumerFolder">The folder of the consumer artifact.</param>
    /// <param name="request">The slot and provider to preview.</param>
    /// <param name="consumerProjectPath">The folder of the consumer's project; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the preview.</param>
    /// <returns>The diff, digest, size, and warnings.</returns>
    public async ValueTask<ArtifactInputPreview> PreviewInputAsync(
        string consumerFolder, ArtifactInputBindingRequest request, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var consumer = FullPath(consumerFolder);
        var provider = FullPath(request.ProviderFolder);
        if (string.Equals(consumer, provider, PathComparison))
            throw new ArgumentException("An artifact cannot bind itself as an input.", nameof(request));
        using var held = await AcquireBothAsync(consumer, provider, cancellationToken).ConfigureAwait(false);
        var consumerSnapshot = Read(consumer, consumerProjectPath);
        var (consumerManifest, consumerType) = Writable(consumerSnapshot);
        var prepared = await PrepareBindingLockedAsync(consumer, consumerManifest, consumerType.Contribution, request, provider, consumerProjectPath, cancellationToken).ConfigureAwait(false);
        return prepared.Preview;
    }

    /// <summary>
    /// Atomically binds or updates a consumer artifact's input slot from a provider artifact, materializing the
    /// validated data-only projection into <c>inputs/&lt;key&gt;/</c> and updating <see cref="ArtifactManifest.Uses"/>.
    /// </summary>
    /// <param name="consumerFolder">The folder of the consumer artifact.</param>
    /// <param name="request">The slot and provider to bind.</param>
    /// <param name="expectedRevision">The consumer revision the caller read; null to run against current revision.</param>
    /// <param name="consumerProjectPath">The folder of the consumer's project; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the bind.</param>
    /// <returns>The updated consumer snapshot, binding entry, and applied diff.</returns>
    public async ValueTask<ArtifactInputBindOutcome> BindInputAsync(
        string consumerFolder, ArtifactInputBindingRequest request, string? expectedRevision, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var consumer = FullPath(consumerFolder);
        var provider = FullPath(request.ProviderFolder);
        if (string.Equals(consumer, provider, PathComparison))
            throw new ArgumentException("An artifact cannot bind itself as an input.", nameof(request));
        using var held = await AcquireBothAsync(consumer, provider, cancellationToken).ConfigureAwait(false);
        var consumerSnapshot = Read(consumer, consumerProjectPath);
        var (consumerManifest, consumerType) = Writable(consumerSnapshot);
        if (expectedRevision is not null && expectedRevision != consumerSnapshot.Revision)
            throw new ArtifactConflictException(consumerSnapshot.Revision);

        var prepared = await PrepareBindingLockedAsync(consumer, consumerManifest, consumerType.Contribution, request, provider, consumerProjectPath, cancellationToken).ConfigureAwait(false);
        var updatedUses = UpsertBinding(consumerManifest.Uses, prepared.Binding);
        var updatedManifest = consumerManifest with { Uses = updatedUses };
        if (ArtifactManifestValidator.Validate(updatedManifest) is { Count: > 0 } invalid)
            throw new ArgumentException(Reasons("The input binding is refused", invalid), nameof(request));

        await ArtifactFolderChange.ApplyAsync(consumer, async (copy, token) =>
        {
            await MaterializeProjectedFilesAsync(copy, prepared.MountPath, prepared.Files, token).ConfigureAwait(false);
            WriteManifest(copy, updatedManifest);
            await consumerType.Contribution.Handler.OnInputsChangedAsync(new ArtifactTypeContext(copy, updatedManifest), token).ConfigureAwait(false);
            RefuseIfChangedSince(consumer, consumerSnapshot.Revision);
        }, cancellationToken).ConfigureAwait(false);

        return new(Read(consumer, consumerProjectPath), prepared.Binding, prepared.Preview);
    }

    /// <summary>
    /// Atomically removes an optional input binding and its materialized <c>inputs/&lt;key&gt;/</c> folder from a
    /// consumer artifact. Refuses with <see cref="ArtifactOperationException"/> (<c>inputRequired</c>) if detaching
    /// would leave a required slot empty.
    /// </summary>
    /// <param name="consumerFolder">The folder of the consumer artifact.</param>
    /// <param name="slot">The slot name to detach.</param>
    /// <param name="key">The instance key to detach when a slot has multiple bindings; null when unambiguous.</param>
    /// <param name="expectedRevision">The consumer revision the caller read; null to run against current revision.</param>
    /// <param name="consumerProjectPath">The folder of the consumer's project; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the detach.</param>
    /// <returns>The updated consumer snapshot and the detached binding.</returns>
    public async ValueTask<(ArtifactSnapshot Artifact, ArtifactInputBinding Detached)> DetachInputAsync(
        string consumerFolder, string slot, string? key, string? expectedRevision, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(slot);
        var consumer = FullPath(consumerFolder);
        using var held = await _options.Locks.AcquireAsync(consumer, cancellationToken).ConfigureAwait(false);
        var consumerSnapshot = Read(consumer, consumerProjectPath);
        var (consumerManifest, consumerType) = Writable(consumerSnapshot);
        if (expectedRevision is not null && expectedRevision != consumerSnapshot.Revision)
            throw new ArtifactConflictException(consumerSnapshot.Revision);

        var existing = consumerManifest.Uses ?? [];
        var matches = existing.Where(b => string.Equals(b.Slot, slot, StringComparison.Ordinal)
            && (key is null || string.Equals(b.EffectiveKey, key, StringComparison.Ordinal))).ToArray();
        if (matches.Length == 0)
            throw new KeyNotFoundException(key is null ? $"No input is bound in slot `{slot}`." : $"No input is bound in slot `{slot}` with key `{key}`.");
        if (matches.Length > 1)
            throw new ArgumentException($"Slot `{slot}` has {matches.Length} bindings: specify the binding key to detach.", nameof(key));

        var target = matches[0];
        var declaredSlot = consumerType.Contribution.InputSlots.FirstOrDefault(s => string.Equals(s.Slot, slot, StringComparison.Ordinal));
        var remainingInSlot = existing.Count(b => string.Equals(b.Slot, slot, StringComparison.Ordinal) && !ReferenceEquals(b, target));
        if (declaredSlot is { Required: true } && remainingInSlot == 0)
        {
            throw new ArtifactOperationException("inputRequired",
                $"Slot `{slot}` is required by type `{consumerType.Contribution.Id}` and cannot be detached. Bind another provider to replace it instead.");
        }

        var remaining = existing.Where(b => !ReferenceEquals(b, target)).ToArray();
        var updatedManifest = consumerManifest with { Uses = remaining.Length == 0 ? null : remaining };
        var mountPath = target.Lock?.Path ?? $"{ArtifactPath.InputsFolder}/{target.EffectiveKey}";

        await ArtifactFolderChange.ApplyAsync(consumer, async (copy, token) =>
        {
            var mountDir = ResolveMountDirectory(copy, mountPath);
            if (Directory.Exists(mountDir)) Directory.Delete(mountDir, recursive: true);
            var inputsRoot = Path.Combine(copy, ArtifactPath.InputsFolder);
            if (Directory.Exists(inputsRoot) && !Directory.EnumerateFileSystemEntries(inputsRoot).Any())
                Directory.Delete(inputsRoot);
            WriteManifest(copy, updatedManifest);
            await consumerType.Contribution.Handler.OnInputsChangedAsync(new ArtifactTypeContext(copy, updatedManifest), token).ConfigureAwait(false);
            RefuseIfChangedSince(consumer, consumerSnapshot.Revision);
        }, cancellationToken).ConfigureAwait(false);

        return (Read(consumer, consumerProjectPath), target);
    }

    // Prepares inputs before CreateAsync writes any files so missing required slots fail cleanly with zero disk writes.
    private async ValueTask<IReadOnlyList<PreparedInput>> PrepareInputsForCreateAsync(
        ArtifactTypeContribution consumerType, IReadOnlyList<ArtifactInputBindingRequest>? requestedInputs,
        string targetFolder, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        var requests = requestedInputs ?? [];
        var requiredSlots = consumerType.InputSlots.Where(static slot => slot.Required).ToArray();
        foreach (var required in requiredSlots)
        {
            if (!requests.Any(req => string.Equals(req.Slot, required.Slot, StringComparison.Ordinal)))
            {
                throw new ArtifactOperationException("inputRequired",
                    $"Type `{consumerType.Id}` requires an input for slot `{required.Slot}` (accepts: {string.Join(", ", required.AcceptedProtocols)}). Supply `--use {required.Slot}=<provider>`.");
            }
        }

        if (requests.Count == 0) return [];

        var prepared = new List<PreparedInput>(requests.Count);
        var perSlotCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        var syntheticConsumer = new ArtifactManifest { Id = string.Empty, Type = consumerType.Id, Uses = [] };
        foreach (var request in requests)
        {
            var provider = FullPath(request.ProviderFolder);
            if (string.Equals(provider, targetFolder, PathComparison))
                throw new ArgumentException("An artifact cannot bind itself as an input.", nameof(requestedInputs));

            // Provider locks were already acquired in canonical sorted order by CreateAsync alongside targetFolder.
            var slot = FindDeclaredSlot(consumerType, request.Slot);
            var mountKey = ResolveMountKey(slot, request.Key);
            if (!usedKeys.Add(mountKey))
                throw new ArgumentException($"Input mount key `{mountKey}` is bound more than once.", nameof(requestedInputs));
            perSlotCount[slot.Slot] = perSlotCount.TryGetValue(slot.Slot, out var count) ? count + 1 : 1;
            if (perSlotCount[slot.Slot] > slot.MaxCount)
                throw new ArgumentException($"Slot `{slot.Slot}` accepts at most {slot.MaxCount} binding(s).", nameof(requestedInputs));

            var item = await PrepareBindingWithProviderLockedAsync(null, syntheticConsumer, slot, mountKey, request, provider, consumerProjectPath, cancellationToken).ConfigureAwait(false);
            prepared.Add(item);
        }

        return prepared;
    }

    private async ValueTask<PreparedInput> PrepareBindingLockedAsync(
        string consumerFolder, ArtifactManifest consumerManifest, ArtifactTypeContribution consumerType,
        ArtifactInputBindingRequest request, string providerFolder, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        var slot = FindDeclaredSlot(consumerType, request.Slot);
        var mountKey = ResolveMountKey(slot, request.Key);
        var existing = consumerManifest.Uses ?? [];
        var replacing = existing.Any(b => string.Equals(b.Slot, slot.Slot, StringComparison.Ordinal) && string.Equals(b.EffectiveKey, mountKey, StringComparison.Ordinal));
        if (!replacing)
        {
            if (existing.Any(b => string.Equals(b.EffectiveKey, mountKey, StringComparison.Ordinal)))
                throw new ArgumentException($"Mount key `{mountKey}` is already used by another slot.", nameof(request));
            var countInSlot = existing.Count(b => string.Equals(b.Slot, slot.Slot, StringComparison.Ordinal));
            if (countInSlot >= slot.MaxCount)
                throw new ArgumentException($"Slot `{slot.Slot}` accepts at most {slot.MaxCount} binding(s).", nameof(request));
        }

        return await PrepareBindingWithProviderLockedAsync(consumerFolder, consumerManifest, slot, mountKey, request, providerFolder, consumerProjectPath, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<PreparedInput> PrepareBindingWithProviderLockedAsync(
        string? consumerFolder, ArtifactManifest consumerManifest, ArtifactInputSlot slot, string mountKey,
        ArtifactInputBindingRequest request, string providerFolder, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        var providerProjectScope = request.ProviderProjectPath ?? consumerProjectPath;
        var providerSnapshot = Read(providerFolder, providerProjectScope);
        if (providerSnapshot.Manifest is not { State: not ArtifactManifestState.Invalid, Manifest: { } providerManifest })
            throw new InvalidOperationException($"The provider artifact at '{request.ProviderFolder}' has an invalid manifest and cannot be bound.");
        if (!string.IsNullOrEmpty(consumerManifest.Id) && string.Equals(providerManifest.Id, consumerManifest.Id, StringComparison.Ordinal))
            throw new ArgumentException("An artifact cannot bind itself as an input.", nameof(request));
        if (!string.IsNullOrEmpty(consumerManifest.Id) && providerManifest.Uses?.Any(u => string.Equals(u.Source?.Id, consumerManifest.Id, StringComparison.Ordinal)) == true)
            throw new ArtifactOperationException("inputCycle", $"Circular input dependency detected: `{providerManifest.Card?.Title ?? providerManifest.Id}` already depends on this artifact.");

        var providerType = providerSnapshot.Type
            ?? throw new InvalidOperationException($"No running plugin brings the type `{providerManifest.Type}` of provider `{providerManifest.Card?.Title ?? providerManifest.Id}`.");

        var protocol = NegotiateProtocol(slot, providerType.Contribution, request.Protocol);
        var (_, projection, digest) = await ProjectProviderLockedAsync(providerFolder, protocol, mountKey, providerProjectScope, cancellationToken).ConfigureAwait(false);

        var mountPath = $"{ArtifactPath.InputsFolder}/{mountKey}";
        var currentBinding = consumerManifest.Uses?.FirstOrDefault(b => string.Equals(b.Slot, slot.Slot, StringComparison.Ordinal) && string.Equals(b.EffectiveKey, mountKey, StringComparison.Ordinal));
        var existingFiles = consumerFolder is not null && Directory.Exists(ResolveMountDirectory(consumerFolder, mountPath))
            ? ReadMountedFiles(ResolveMountDirectory(consumerFolder, mountPath))
            : new Dictionary<string, byte[]>(StringComparer.Ordinal);

        var (added, changed, removed, totalBytes) = DiffProjection(existingFiles, projection.Files);
        var binding = new ArtifactInputBinding
        {
            Slot = slot.Slot,
            Key = string.Equals(mountKey, slot.Slot, StringComparison.Ordinal) ? null : mountKey,
            Protocol = protocol,
            Source = new ArtifactInputSource
            {
                Id = providerManifest.Id,
                Name = providerManifest.Card?.Title ?? providerManifest.Id,
                Project = request.ProviderProject,
                Key = request.ProviderKey,
            },
            Policy = ArtifactInputBinding.PinnedPolicy,
            Lock = new ArtifactInputLock
            {
                Digest = digest,
                Path = mountPath,
                Release = projection.Release,
            },
        };

        var preview = new ArtifactInputPreview(
            Slot: slot.Slot,
            Key: mountKey,
            Protocol: protocol,
            MountPath: mountPath,
            ProviderId: providerManifest.Id ?? string.Empty,
            ProviderName: providerManifest.Card?.Title ?? providerManifest.Id ?? string.Empty,
            CurrentDigest: currentBinding?.Lock?.Digest,
            NewDigest: digest,
            Added: added,
            Changed: changed,
            Removed: removed,
            ProjectedBytes: totalBytes,
            Warnings: projection.Warnings,
            Release: projection.Release);

        return new PreparedInput(binding, mountPath, projection.Files, preview);
    }

    private async ValueTask<(ArtifactManifest ProviderManifest, ArtifactProjectionResult Projection, string Digest)> ProjectProviderLockedAsync(
        string providerFolder, string protocol, string slotKey, string? providerProjectPath, CancellationToken cancellationToken)
    {
        var snapshot = Read(providerFolder, providerProjectPath);
        if (snapshot.Manifest is not { State: not ArtifactManifestState.Invalid, Manifest: { } manifest })
            throw new InvalidOperationException($"The provider artifact at '{providerFolder}' cannot be read.");
        var type = snapshot.Type
            ?? throw new InvalidOperationException($"No running plugin brings the type `{manifest.Type}` of the provider artifact.");
        if (!type.Contribution.OfferedProtocols.Any(p => string.Equals(p.Protocol, protocol, StringComparison.Ordinal)))
            throw new ArgumentException($"The provider type `{type.Contribution.Id}` does not offer protocol `{protocol}`.", nameof(protocol));

        var projection = await type.Contribution.Handler
            .ProjectAsync(new ArtifactProjectContext(providerFolder, Clone(manifest), protocol, slotKey), cancellationToken)
            .ConfigureAwait(false) ?? ArtifactProjectionResult.Empty;

        ValidateProjection(projection);
        var digest = ComputeProjectionDigest(projection.Files);
        return (manifest, projection, digest);
    }

    // Active/executable extensions that are strictly forbidden inside data-only materialized `inputs/` mounts.
    private static readonly FrozenSet<string> ActiveProjectedExtensions = FrozenSet.ToFrozenSet(
    [
        ".html", ".htm", ".xhtml", ".shtml", ".mhtml",
        ".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx",
        ".cs", ".csx", ".vb", ".fs", ".dll", ".exe", ".com", ".msi", ".scr", ".pif",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".sh", ".bash", ".zsh", ".vbs", ".wsf", ".hta",
        ".wasm", ".jar", ".py", ".rb", ".php", ".pl",
    ], StringComparer.OrdinalIgnoreCase);

    private async ValueTask<IDisposable> AcquireAllOrderedAsync(IEnumerable<string> folders, CancellationToken cancellationToken)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var ordered = folders.Distinct(comparer).OrderBy(static p => p, comparer).ToArray();
        var acquired = new List<IDisposable>(ordered.Length);
        try
        {
            foreach (var path in ordered)
            {
                acquired.Add(await _options.Locks.AcquireAsync(path, cancellationToken).ConfigureAwait(false));
            }

            return new MultiLockLease(acquired);
        }
        catch
        {
            for (var i = acquired.Count - 1; i >= 0; i--) acquired[i].Dispose();
            throw;
        }
    }

    private sealed class MultiLockLease(List<IDisposable> leases) : IDisposable
    {
        public void Dispose()
        {
            for (var i = leases.Count - 1; i >= 0; i--) leases[i].Dispose();
        }
    }

    private static void ValidateProjection(ArtifactProjectionResult projection)
    {
        var limits = ArtifactArchiveLimits.Default;
        if (projection.Files.Count > limits.MaximumEntries)
            throw new InvalidDataException($"A provider projection may emit at most {limits.MaximumEntries} files.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in projection.Files)
        {
            if (file is null || !ArtifactPath.IsSafe(file.RelativePath))
                throw new InvalidDataException($"A provider projection emitted an unsafe file path '{file?.RelativePath}'.");
            if (ArtifactPath.IsReserved(file.RelativePath))
                throw new InvalidDataException($"A provider projection cannot emit reserved artifact path '{file.RelativePath}'.");
            if (ArtifactPath.ForbiddenReason(file.RelativePath) is { } forbidden)
                throw new InvalidDataException($"A provider projection emitted a forbidden path '{file.RelativePath}': {forbidden}");
            var ext = Path.GetExtension(file.RelativePath);
            if (!string.IsNullOrEmpty(ext) && ActiveProjectedExtensions.Contains(ext))
                throw new InvalidDataException($"A provider projection emitted active/executable file '{file.RelativePath}': pinned inputs must be data-only.");
            if (!seen.Add(file.RelativePath))
                throw new InvalidDataException($"A provider projection emitted duplicate path '{file.RelativePath}'.");
            if (file.Content.Length > limits.MaximumFileBytes)
                throw new InvalidDataException($"Projected file '{file.RelativePath}' exceeds the maximum artifact file size.");
            total += file.Content.Length;
            if (total > limits.MaximumTotalBytes)
                throw new InvalidDataException("The projected input exceeds the maximum artifact size.");
        }
    }

    private static ArtifactInputSlot FindDeclaredSlot(ArtifactTypeContribution consumerType, string slotName)
    {
        var slot = consumerType.InputSlots.FirstOrDefault(s => string.Equals(s.Slot, slotName, StringComparison.Ordinal));
        if (slot is not null) return slot;
        var available = consumerType.InputSlots.Count == 0
            ? "none"
            : string.Join(", ", consumerType.InputSlots.Select(static s => $"`{s.Slot}`"));
        throw new ArgumentException($"Type `{consumerType.Id}` has no input slot `{slotName}` (declared slots: {available}).", nameof(slotName));
    }

    private static string ResolveMountKey(ArtifactInputSlot slot, string? requestedKey)
    {
        var key = string.IsNullOrWhiteSpace(requestedKey) ? slot.Slot : requestedKey.Trim();
        if (!ArtifactName.IsValid(key))
            throw new ArgumentException($"Input key `{key}` must be 1 to {ArtifactName.MaximumLength} lower-case letters, digits and `-`.", nameof(requestedKey));
        if (slot.MaxCount == 1 && !string.Equals(key, slot.Slot, StringComparison.Ordinal))
            throw new ArgumentException($"Single-instance slot `{slot.Slot}` uses mount key `{slot.Slot}`, not `{key}`.", nameof(requestedKey));
        return key;
    }

    private static string NegotiateProtocol(ArtifactInputSlot slot, ArtifactTypeContribution providerType, string? requestedProtocol)
    {
        if (requestedProtocol is not null)
        {
            if (!slot.AcceptedProtocols.Contains(requestedProtocol, StringComparer.Ordinal))
                throw new ArgumentException($"Slot `{slot.Slot}` does not accept protocol `{requestedProtocol}` (accepts: {string.Join(", ", slot.AcceptedProtocols)}).", nameof(requestedProtocol));
            if (!providerType.OfferedProtocols.Any(p => string.Equals(p.Protocol, requestedProtocol, StringComparison.Ordinal)))
                throw new ArgumentException($"Provider type `{providerType.Id}` does not offer protocol `{requestedProtocol}`.", nameof(requestedProtocol));
            return requestedProtocol;
        }

        foreach (var accepted in slot.AcceptedProtocols)
        {
            if (providerType.OfferedProtocols.Any(p => string.Equals(p.Protocol, accepted, StringComparison.Ordinal)))
                return accepted;
        }

        var offered = providerType.OfferedProtocols.Count == 0
            ? "none"
            : string.Join(", ", providerType.OfferedProtocols.Select(static p => $"`{p.Protocol}`"));
        throw new ArgumentException(
            $"Provider type `{providerType.Id}` (offers: {offered}) is not compatible with slot `{slot.Slot}` (accepts: {string.Join(", ", slot.AcceptedProtocols.Select(static a => $"`{a}`"))}).");
    }

    private static IReadOnlyList<ArtifactInputBinding> UpsertBinding(IReadOnlyList<ArtifactInputBinding>? existing, ArtifactInputBinding binding)
    {
        var list = existing is null ? new List<ArtifactInputBinding>() : [.. existing];
        var index = list.FindIndex(b => string.Equals(b.Slot, binding.Slot, StringComparison.Ordinal)
            && string.Equals(b.EffectiveKey, binding.EffectiveKey, StringComparison.Ordinal));
        if (index >= 0) list[index] = binding;
        else list.Add(binding);
        return list;
    }

    private static async ValueTask MaterializeProjectedFilesAsync(
        string consumerFolder, string mountPath, IReadOnlyList<ArtifactProjectedFile> files, CancellationToken cancellationToken)
    {
        var mountDir = ResolveMountDirectory(consumerFolder, mountPath);
        if (Directory.Exists(mountDir)) Directory.Delete(mountDir, recursive: true);
        Directory.CreateDirectory(mountDir);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ArtifactPath.Combine(mountDir, file.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await SafeFile.WriteAllBytesAsync(target, file.Content, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string ResolveMountDirectory(string consumerFolder, string mountPath)
    {
        var trimmed = mountPath.TrimEnd('/');
        if (!ArtifactPath.IsSafe(trimmed) || !ArtifactPath.IsUnder(trimmed, ArtifactPath.InputsFolder))
            throw new InvalidDataException($"Input mount path '{mountPath}' must stay inside `{ArtifactPath.InputsFolder}/`.");
        return ArtifactPath.Combine(consumerFolder, trimmed);
    }

    private static Dictionary<string, byte[]> ReadMountedFiles(string mountDir)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        Walk(mountDir, string.Empty);
        return result;

        void Walk(string directory, string prefix)
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null) continue;
                var rel = prefix + entry.Name;
                if (entry is DirectoryInfo) Walk(entry.FullName, rel + "/");
                else if (entry is FileInfo) result[rel] = File.ReadAllBytes(entry.FullName);
            }
        }
    }

    private static (IReadOnlyList<string> Added, IReadOnlyList<string> Changed, IReadOnlyList<string> Removed, long TotalBytes) DiffProjection(
        Dictionary<string, byte[]> existingFiles, IReadOnlyList<ArtifactProjectedFile> nextFiles)
    {
        var added = new List<string>();
        var changed = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var file in nextFiles.OrderBy(static f => f.RelativePath, StringComparer.Ordinal))
        {
            seen.Add(file.RelativePath);
            total += file.Content.Length;
            if (!existingFiles.TryGetValue(file.RelativePath, out var current)) added.Add(file.RelativePath);
            else if (!current.AsSpan().SequenceEqual(file.Content)) changed.Add(file.RelativePath);
        }

        var removed = existingFiles.Keys.Where(k => !seen.Contains(k)).Order(StringComparer.Ordinal).ToArray();
        return (added, changed, removed, total);
    }

    // Validates required slots, max counts, and materialized mounts under `inputs/`.
    private static IReadOnlyList<ArtifactProblem> CheckInputs(string folder, ArtifactManifest? manifest, ArtifactTypeContribution? type)
    {
        if (manifest is null) return [];
        var problems = new List<ArtifactProblem>();
        var uses = manifest.Uses ?? [];

        if (type is not null)
        {
            foreach (var slot in type.InputSlots)
            {
                var count = uses.Count(b => string.Equals(b.Slot, slot.Slot, StringComparison.Ordinal));
                if (slot.Required && count == 0)
                {
                    problems.Add(new("manifest.uses.missingRequired",
                        $"Required input slot `{slot.Slot}` (accepts {string.Join(", ", slot.AcceptedProtocols)}) is not bound.",
                        $"uses.{slot.Slot}"));
                }

                if (count > slot.MaxCount)
                {
                    problems.Add(new("manifest.uses.tooMany",
                        $"Input slot `{slot.Slot}` allows at most {slot.MaxCount} binding(s), found {count}.",
                        $"uses.{slot.Slot}"));
                }
            }
        }

        foreach (var binding in uses)
        {
            if (binding.Lock?.Path is not { } mountPath || !ArtifactPath.IsSafe(mountPath.TrimEnd('/')) || !ArtifactPath.IsUnder(mountPath.TrimEnd('/'), ArtifactPath.InputsFolder))
                continue;
            var mountDir = ResolveMountDirectory(folder, mountPath);
            if (!Directory.Exists(mountDir))
            {
                problems.Add(new("manifest.uses.missingMount",
                    $"Pinned input folder `{mountPath}` for slot `{binding.Slot}` is missing.",
                    mountPath));
                continue;
            }

            var actualDigest = ComputeMountedDigest(folder, mountPath);
            if (binding.Lock.Digest is { } expected && !string.Equals(actualDigest, expected, StringComparison.Ordinal))
            {
                problems.Add(new("manifest.uses.digestMismatch",
                    $"Pinned input folder `{mountPath}` for slot `{binding.Slot}` was modified (expected `{expected}`, found `{actualDigest}`). Run `alta artifact inputs update` to re-pin.",
                    mountPath));
            }
        }

        return problems;
    }

    /// <summary>
    /// Atomically writes one or more validated relative files inside an artifact folder under the artifact lock using
    /// <see cref="ArtifactFolderChange.ApplyAsync"/> (used by host-mediated binary asset import so binary bytes and
    /// <c>assets/catalog.json</c> commit together or roll back cleanly).
    /// </summary>
    /// <param name="folder">The artifact folder.</param>
    /// <param name="prepareFiles">Callback invoked under the artifact lock receiving the folder path and returning files to write atomically.</param>
    /// <param name="projectPath">The project folder containing the artifact, if any.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>The updated artifact snapshot.</returns>
    public async ValueTask<ArtifactSnapshot> WriteFilesAtomicallyAsync(
        string folder,
        Func<string, CancellationToken, ValueTask<IReadOnlyList<(string RelativePath, byte[] Content)>>> prepareFiles,
        string? projectPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prepareFiles);
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var before = Read(full, projectPath);
        if (before.Manifest is not { IsWritable: true }) throw new InvalidOperationException(NotWritable(before));
        var files = await prepareFiles(full, cancellationToken).ConfigureAwait(false);
        foreach (var (rel, _) in files)
        {
            if (!ArtifactPath.IsSafe(rel) || ArtifactPath.IsReserved(rel) || ArtifactPath.ForbiddenReason(rel) is not null)
                throw new InvalidDataException($"File path '{rel}' is not allowed inside an artifact.");
        }

        await ArtifactFolderChange.ApplyAsync(full, async (copy, token) =>
        {
            foreach (var (rel, content) in files)
            {
                var dest = ArtifactPath.Combine(copy, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await SafeFile.WriteAllBytesAsync(dest, content, token).ConfigureAwait(false);
            }

            RefuseIfChangedSince(full, before.Revision);
        }, cancellationToken).ConfigureAwait(false);

        return Read(full, projectPath);
    }
}
