using System.Collections.Frozen;
using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.IO;
using CodeAlta.Core.Security;

namespace CodeAlta.Catalog.Memory;

/// <summary>
/// File-backed, owner-private, concurrency-safe store for CodeAlta's glass-box memories under
/// <c>~/.alta/memory/{user,spaces/&lt;id&gt;,projects/&lt;key&gt;}/</c>.
/// </summary>
public sealed class MemoryStore
{
    /// <summary>Maximum UTF-8 bytes for a single memory topic file (16 KiB).</summary>
    public const int MaxFileBytes = 16 * 1024;

    /// <summary>Maximum number of topic files per scope bucket.</summary>
    public const int MaxFilesPerScope = 500;

    /// <summary>Maximum combined bytes of topic files per scope bucket (2 MiB).</summary>
    public const int MaxTotalBytesPerScope = 2 * 1024 * 1024;

    /// <summary>Maximum characters for a memory title (<c>name</c>).</summary>
    public const int MaxNameLength = 80;

    /// <summary>Maximum characters for a memory summary (<c>description</c>).</summary>
    public const int MaxDescriptionLength = 160;

    /// <summary>Days before soft-deleted <c>.trash/</c> files are eligible for automatic cleanup.</summary>
    public const int TrashRetentionDays = 30;

    /// <summary>Static overflow notice appended when active memories exceed the prompt snapshot budget.</summary>
    public const string OverflowNotice = "Additional memories exist; use `alta memory search` to find them.";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly FrozenSet<string> ReservedDeviceNames = new[]
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly string _memoryRoot;
    private readonly Func<IReadOnlyCollection<string>>? _readKnownSecrets;
    private readonly FilePathLocks _locks = new();
    private readonly Action<string>? _onScopeChanged;

    /// <summary>Creates a store rooted at <paramref name="memoryRoot"/> (typically <c>Path.Combine(globalRoot, "memory")</c>).</summary>
    /// <param name="memoryRoot">Root directory for memory scopes.</param>
    /// <param name="readKnownSecrets">Optional fail-closed provider of known machine secret values.</param>
    /// <param name="onScopeChanged">Optional callback invoked with canonical scope key after any mutation.</param>
    public MemoryStore(
        string memoryRoot,
        Func<IReadOnlyCollection<string>>? readKnownSecrets = null,
        Action<string>? onScopeChanged = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memoryRoot);
        _memoryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(memoryRoot));
        _readKnownSecrets = readKnownSecrets;
        _onScopeChanged = onScopeChanged;
        ProjectKeys = new MemoryProjectKeyResolver(_memoryRoot);
    }

    /// <summary>Gets the root folder (<c>~/.alta/memory</c>).</summary>
    public string MemoryRoot => _memoryRoot;

    /// <summary>Gets the project key resolver for this memory root.</summary>
    public MemoryProjectKeyResolver ProjectKeys { get; }

    /// <summary>Returns the physical directory for a given scope (validating scope identifiers).</summary>
    public string GetScopeDirectory(MemoryScope scope, string? scopeIdentifier)
    {
        return scope switch
        {
            MemoryScope.User => Path.Combine(_memoryRoot, "user"),
            MemoryScope.Space => Path.Combine(_memoryRoot, "spaces", ValidateScopeSegment(scopeIdentifier, nameof(scopeIdentifier))),
            MemoryScope.Project => Path.Combine(_memoryRoot, "projects", ValidateScopeSegment(scopeIdentifier, nameof(scopeIdentifier))),
            _ => throw new ArgumentOutOfRangeException(nameof(scope)),
        };
    }

    /// <summary>Lists memories across all scopes authorized by <paramref name="principal"/>.</summary>
    public Task<MemoryListResult> ListAsync(
        MemoryPrincipal principal,
        MemoryScope? scopeFilter = null,
        MemoryType? typeFilter = null,
        MemoryBucket bucket = MemoryBucket.Active,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.EffectiveMode == MemoryMode.Off)
        {
            return Task.FromResult(new MemoryListResult([], []));
        }

        // Only a person (or pending-check UI) lists Trash; agents only inspect Active or Pending summary.
        if (bucket == MemoryBucket.Trash && !principal.IsPerson)
        {
            return Task.FromResult(new MemoryListResult([], []));
        }

        var knownSecrets = TryReadKnownSecretsForRead(out var secretProbeFailed);
        var items = new List<MemoryRecord>();
        var diagnostics = new List<MemoryDiagnostic>();
        if (secretProbeFailed)
        {
            diagnostics.Add(new("secret_store_unavailable", "Known secret store could not be read; memories are withheld fail-closed.", _memoryRoot));
            return Task.FromResult(new MemoryListResult([], diagnostics));
        }

        foreach (var (scope, scopeId) in EnumerateAuthorizedScopes(principal, scopeFilter))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadScopeBucket(scope, scopeId, bucket, typeFilter, knownSecrets, items, diagnostics);
        }

        var ordered = OrderDeterministically(items);
        return Task.FromResult(new MemoryListResult(ordered, diagnostics));
    }

    /// <summary>Reads a single memory record by ID (strictly read-only; never mutates the file).</summary>
    public Task<MemoryRecord?> ReadAsync(
        MemoryPrincipal principal,
        string id,
        MemoryScope? scopeHint = null,
        MemoryBucket bucket = MemoryBucket.Active,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.EffectiveMode == MemoryMode.Off || !IsValidId(id))
        {
            return Task.FromResult<MemoryRecord?>(null);
        }

        if (bucket == MemoryBucket.Trash && !principal.IsPerson)
        {
            return Task.FromResult<MemoryRecord?>(null);
        }

        var knownSecrets = TryReadKnownSecretsForRead(out var secretProbeFailed);
        if (secretProbeFailed) return Task.FromResult<MemoryRecord?>(null);

        var normalizedId = id.Trim();
        foreach (var (scope, scopeId) in EnumerateAuthorizedScopes(principal, scopeHint))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetBucketDirectory(scope, scopeId, bucket, out var dir, out var physicalRoot)) continue;
            var filePath = Path.Combine(dir, normalizedId + ".md");
            if (!File.Exists(filePath)) continue;
            var diagnostics = new List<MemoryDiagnostic>();
            var record = TryReadTopicFile(filePath, physicalRoot, scope, scopeId, bucket, knownSecrets, diagnostics);
            if (record is not null)
            {
                return Task.FromResult<MemoryRecord?>(record);
            }
        }

        return Task.FromResult<MemoryRecord?>(null);
    }

    /// <summary>Reads a memory by its canonical search ref (<c>memory:&lt;scope-key&gt;/&lt;id&gt;</c>) with full principal authorization.</summary>
    public Task<MemoryRecord?> ReadByRefAsync(MemoryPrincipal principal, string reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var scopeKey = MemoryTaxonomy.TryExtractScopeKeyFromRef(reference);
        if (scopeKey is null || !principal.AuthorizedReadScopeKeys().Contains(scopeKey))
        {
            return Task.FromResult<MemoryRecord?>(null);
        }

        var slash = reference.IndexOf('/', "memory:".Length);
        var id = reference[(slash + 1)..];
        var scope = scopeKey == "user" ? MemoryScope.User
            : scopeKey.StartsWith("space:", StringComparison.Ordinal) ? MemoryScope.Space
            : scopeKey.StartsWith("project:", StringComparison.Ordinal) ? MemoryScope.Project
            : (MemoryScope?)null;
        return scope is null ? Task.FromResult<MemoryRecord?>(null) : ReadAsync(principal, id, scope, MemoryBucket.Active, cancellationToken);
    }

    /// <summary>
    /// Validates, secret-scans, authorizes, and atomically saves a memory (routing to <c>pending/</c> whenever required
    /// by the Actor × Scope × Mode authority matrix).
    /// </summary>
    public async Task<MemorySaveResult> SaveAsync(
        MemoryPrincipal principal,
        MemorySaveRequest request,
        MemoryOrigin? internalOrigin = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(request);

        var scopeId = ResolveScopeIdentifier(principal, request.Scope, request.ScopeIdentifier);
        var (allowed, mustBePending, assignedOrigin, refusal) = principal.AuthorizeSave(request.Scope, scopeId, internalOrigin);
        if (!allowed)
        {
            return new MemorySaveResult(false, null, false, "unauthorized", refusal);
        }

        var validationError = ValidateFields(request.Name, request.Description, request.Body);
        if (validationError is not null)
        {
            return new MemorySaveResult(false, null, false, "invalid", validationError);
        }

        // Fail-closed secret check before touching disk.
        if (!TryReadKnownSecretsForWrite(out var knownSecrets, out var secretError))
        {
            return new MemorySaveResult(false, null, false, "secret_store_unavailable", secretError);
        }

        var name = NormalizeSingleLine(request.Name);
        var description = NormalizeSingleLine(request.Description);
        var body = request.Body.Trim();

        if (ScanForSecrets(name, description, body, knownSecrets) is { } matchedRule)
        {
            return new MemorySaveResult(false, null, false, "secret_detected",
                $"Refused to save memory because secret scanner matched rule '{matchedRule}'. Remove credentials, keys, or tokens and try again.");
        }

        var scopeDir = GetScopeDirectory(request.Scope, scopeId);
        if (!EnsureSafeDirectory(scopeDir, out var dirError))
        {
            return new MemorySaveResult(false, null, false, "unsafe_path", dirError);
        }

        var targetBucket = mustBePending ? MemoryBucket.Pending : MemoryBucket.Active;
        var bucketDir = targetBucket == MemoryBucket.Pending ? Path.Combine(scopeDir, "pending") : scopeDir;
        if (!EnsureSafeDirectory(bucketDir, out dirError))
        {
            return new MemorySaveResult(false, null, false, "unsafe_path", dirError);
        }

        var lockPath = Path.Combine(scopeDir, ".scope.lock");
        using var processLock = await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
        await using var fileLock = await LockFile.AcquireAsync(lockPath, LockTimeout, cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var id = string.IsNullOrWhiteSpace(request.Id) ? GenerateAvailableId(name, scopeDir) : request.Id.Trim();
        if (!IsValidId(id))
        {
            return new MemorySaveResult(false, null, false, "invalid_id", "Memory id may contain only ASCII letters, digits, '-' and '_' (max 80 characters).");
        }

        if (SecretTextScanner.ScanName(id, knownSecrets) is { Count: > 0 } idFindings)
        {
            return new MemorySaveResult(false, null, false, "secret_detected",
                $"Refused to save memory because its id matched secret rule '{idFindings[0].Rule}'.");
        }

        var filePath = Path.Combine(bucketDir, id + ".md");
        var activeFilePath = Path.Combine(scopeDir, id + ".md");
        if (new FileInfo(filePath).LinkTarget is not null)
        {
            return new MemorySaveResult(false, null, false, "unsafe_path", "Refused to overwrite a symbolic link.");
        }

        // If updating an existing record, enforce origin protection and optimistic revision check under the scope lock.
        MemoryRecord? existing = null;
        var targetExistsOnDisk = File.Exists(filePath);
        if (targetExistsOnDisk)
        {
            var diags = new List<MemoryDiagnostic>();
            existing = TryReadTopicFile(filePath, PhysicalPath.Resolve(scopeDir), request.Scope, scopeId, targetBucket, knownSecrets, diags);
            // Non-person callers must NEVER overwrite an existing file whose provenance cannot be verified (quarantined/unreadable).
            if (existing is null && !principal.IsPerson && targetBucket == MemoryBucket.Active)
            {
                return new MemorySaveResult(false, null, false, "unverifiable_existing",
                    "Cannot overwrite an existing memory file whose provenance could not be verified.");
            }
        }
        else if (targetBucket == MemoryBucket.Pending && File.Exists(activeFilePath))
        {
            var diags = new List<MemoryDiagnostic>();
            existing = TryReadTopicFile(activeFilePath, PhysicalPath.Resolve(scopeDir), request.Scope, scopeId, MemoryBucket.Active, knownSecrets, diags);
        }

        if (existing is not null)
        {
            if (!principal.IsPerson && existing.Origin == MemoryOrigin.User && targetBucket == MemoryBucket.Active)
            {
                return new MemorySaveResult(false, null, false, "user_origin_protected",
                    "Agent sessions cannot overwrite a user-created memory directly; save as a new topic or ask the user to update it.");
            }

            if (!string.IsNullOrWhiteSpace(request.ExpectedRevision) &&
                !string.Equals(existing.Revision, request.ExpectedRevision, StringComparison.Ordinal))
            {
                return new MemorySaveResult(false, null, false, "revision_conflict",
                    "Memory changed on disk since it was loaded; reload and retry.");
            }
        }
        else
        {
            // Enforce per-scope count & byte caps for new files.
            var (count, totalBytes) = MeasureBucket(bucketDir);
            if (count >= MaxFilesPerScope)
            {
                return new MemorySaveResult(false, null, false, "scope_limit", $"Scope reached the maximum of {MaxFilesPerScope} memories.");
            }

            if (totalBytes >= MaxTotalBytesPerScope)
            {
                return new MemorySaveResult(false, null, false, "scope_limit", $"Scope reached the maximum size of {MaxTotalBytesPerScope / (1024 * 1024)} MiB.");
            }
        }

        var sessions = new List<string>(existing?.SourceSessions ?? []);
        if (!string.IsNullOrWhiteSpace(principal.SessionId) && !sessions.Contains(principal.SessionId, StringComparer.Ordinal))
        {
            sessions.Add(principal.SessionId);
        }

        var created = existing?.Created ?? now;
        var (effectiveTier, effectiveReason) = targetBucket == MemoryBucket.Pending
            ? ComputePendingReviewTier(principal, request, existing)
            : (MemoryReviewTier.Routine, (string?)null);
        var markdown = FormatTopicFile(
            name, description, request.Type, assignedOrigin, created, sessions,
            request.PromotedTo ?? existing?.PromotedTo,
            targetBucket == MemoryBucket.Pending ? effectiveTier : null,
            targetBucket == MemoryBucket.Pending ? effectiveReason : null,
            body);
        var bytes = Utf8NoBom.GetBytes(markdown);
        if (bytes.Length > MaxFileBytes)
        {
            return new MemorySaveResult(false, null, false, "too_large", $"Memory file exceeds the {MaxFileBytes} byte limit.");
        }

        // Final scan on the exact serialized bytes before disk write.
        if (SecretTextScanner.ScanBytes(bytes, knownSecrets) is { Count: > 0 } finalFindings)
        {
            return new MemorySaveResult(false, null, false, "secret_detected",
                $"Refused to save memory because secret scanner matched rule '{finalFindings[0].Rule}'.");
        }

        await SafeFile.WritePrivateBytesAsync(filePath, bytes, hideOnWindows: false, cancellationToken).ConfigureAwait(false);
        var revision = ComputeRevision(bytes);
        var saved = new MemoryRecord(
            id, request.Scope, scopeId, targetBucket, request.Type, assignedOrigin,
            name, description, body, created, now, revision, filePath, sessions,
            request.PromotedTo ?? existing?.PromotedTo,
            effectiveTier,
            effectiveReason);

        if (targetBucket == MemoryBucket.Active)
        {
            _onScopeChanged?.Invoke(saved.ScopeKey);
        }

        return new MemorySaveResult(true, saved, mustBePending);
    }

    /// <summary>Soft-deletes a memory by moving it into <c>.trash/</c> (reversible by a person).</summary>
    public async Task<(bool Succeeded, string? ErrorMessage)> DeleteAsync(
        MemoryPrincipal principal,
        string id,
        MemoryScope? scopeHint = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (!IsValidId(id)) return (false, "Invalid memory id.");

        var existing = await ReadAsync(principal, id, scopeHint, MemoryBucket.Active, cancellationToken).ConfigureAwait(false);
        if (existing is null) return (false, $"Memory '{id}' was not found in authorized scopes.");

        var (allowed, refusal) = principal.AuthorizeDelete(existing);
        if (!allowed) return (false, refusal);

        var scopeDir = GetScopeDirectory(existing.Scope, existing.ScopeIdentifier);
        var trashDir = Path.Combine(scopeDir, ".trash");
        if (!EnsureSafeDirectory(trashDir, out var dirError)) return (false, dirError);

        var lockPath = Path.Combine(scopeDir, ".scope.lock");
        using var processLock = await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
        await using var fileLock = await LockFile.AcquireAsync(lockPath, LockTimeout, cancellationToken).ConfigureAwait(false);

        if (!File.Exists(existing.FilePath)) return (false, $"Memory '{id}' was already removed.");
        // Re-verify provenance under the scope lock so a concurrent promotion/edit to User origin cannot be bypassed.
        var knownSecrets = TryReadKnownSecretsForRead(out var secretProbeFailed);
        if (secretProbeFailed && !principal.IsPerson) return (false, "Secret store unavailable.");
        var lockedDiags = new List<MemoryDiagnostic>();
        var lockedRecord = TryReadTopicFile(existing.FilePath, PhysicalPath.Resolve(scopeDir), existing.Scope, existing.ScopeIdentifier, MemoryBucket.Active, knownSecrets, lockedDiags);
        if (lockedRecord is not null)
        {
            var (stillAllowed, lockedRefusal) = principal.AuthorizeDelete(lockedRecord);
            if (!stillAllowed) return (false, lockedRefusal);
        }
        else if (!principal.IsPerson)
        {
            return (false, "Cannot delete a memory whose provenance could not be verified under lock.");
        }

        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var trashPath = AllocateTrashPath(trashDir, stamp, existing.Id);
        File.Move(existing.FilePath, trashPath, overwrite: false);
        _onScopeChanged?.Invoke(existing.ScopeKey);
        return (true, null);
    }

    /// <summary>Accepts a <c>pending/</c> memory into the active scope with <see cref="MemoryOrigin.User"/> (person-only), atomically checking <paramref name="expectedRevision"/> under the scope lock.</summary>
    public async Task<MemorySaveResult> AcceptPendingAsync(
        MemoryPrincipal principal,
        MemoryScope scope,
        string? scopeIdentifier,
        string id,
        MemorySaveRequest? edits = null,
        string? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (!principal.IsPerson) return new(false, null, false, "unauthorized", "Only a person can accept pending memories.");
        if (principal.EffectiveMode != MemoryMode.ReadWrite) return new(false, null, false, "unauthorized", "Host or memory scope is read-only.");
        if (!IsValidId(id)) return new(false, null, false, "invalid_id", "Invalid memory id.");

        var scopeId = ResolveScopeIdentifier(principal, scope, scopeIdentifier);
        if (!principal.CanReadScope(scope, scopeId)) return new(false, null, false, "unauthorized", "Not authorized for scope.");

        if (!TryReadKnownSecretsForWrite(out var knownSecrets, out var secretError))
        {
            return new(false, null, false, "secret_store_unavailable", secretError);
        }

        var scopeDir = GetScopeDirectory(scope, scopeId);
        if (!EnsureSafeDirectory(scopeDir, out var dirError))
        {
            return new(false, null, false, "unsafe_path", dirError);
        }

        var lockPath = Path.Combine(scopeDir, ".scope.lock");
        using var processLock = await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
        await using var fileLock = await LockFile.AcquireAsync(lockPath, LockTimeout, cancellationToken).ConfigureAwait(false);

        var pendingPath = Path.Combine(scopeDir, "pending", id.Trim() + ".md");
        if (!File.Exists(pendingPath)) return new(false, null, false, "not_found", $"Pending memory '{id}' was not found.");

        var physicalScopeDir = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(scopeDir));
        var diags = new List<MemoryDiagnostic>();
        var pending = TryReadTopicFile(pendingPath, physicalScopeDir, scope, scopeId, MemoryBucket.Pending, knownSecrets, diags);
        if (pending is null)
        {
            return new(false, null, false, "unreadable", $"Pending memory '{id}' could not be verified safely.");
        }

        if (!string.IsNullOrWhiteSpace(expectedRevision) &&
            !string.Equals(pending.Revision, expectedRevision, StringComparison.Ordinal))
        {
            return new(false, null, false, "revision_conflict", "Pending memory changed since it was shown; reload and review again.");
        }

        var req = edits is not null
            ? edits with { Scope = scope, ScopeIdentifier = scopeId, Id = id }
            : new MemorySaveRequest(scope, scopeId, pending.Type, pending.Name, pending.Description, pending.Body, Id: id);

        var validationError = ValidateFields(req.Name, req.Description, req.Body);
        if (validationError is not null) return new(false, null, false, "invalid", validationError);

        var name = NormalizeSingleLine(req.Name);
        var description = NormalizeSingleLine(req.Description);
        var body = req.Body.Trim();
        if (ScanForSecrets(name, description, body, knownSecrets) is { } matchedRule)
        {
            return new(false, null, false, "secret_detected",
                $"Refused to accept memory because secret scanner matched rule '{matchedRule}'.");
        }

        var activePath = Path.Combine(scopeDir, id.Trim() + ".md");
        if (new FileInfo(activePath).LinkTarget is not null)
        {
            return new(false, null, false, "unsafe_path", "Refused to overwrite a symbolic link.");
        }

        var now = DateTimeOffset.UtcNow;
        var markdown = FormatTopicFile(name, description, req.Type, MemoryOrigin.User, pending.Created, pending.SourceSessions, req.PromotedTo ?? pending.PromotedTo, null, null, body);
        var bytes = Utf8NoBom.GetBytes(markdown);
        if (bytes.Length > MaxFileBytes)
        {
            return new(false, null, false, "too_large", $"Memory file exceeds the {MaxFileBytes} byte limit.");
        }

        if (SecretTextScanner.ScanBytes(bytes, knownSecrets) is { Count: > 0 } finalFindings)
        {
            return new(false, null, false, "secret_detected",
                $"Refused to accept memory because secret scanner matched rule '{finalFindings[0].Rule}'.");
        }

        await SafeFile.WritePrivateBytesAsync(activePath, bytes, hideOnWindows: false, cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(pendingPath)) File.Delete(pendingPath);
        }
        catch (IOException)
        {
        }

        var saved = new MemoryRecord(
            id.Trim(), scope, scopeId, MemoryBucket.Active, req.Type, MemoryOrigin.User,
            name, description, body, pending.Created, now, ComputeRevision(bytes), activePath,
            pending.SourceSessions, req.PromotedTo ?? pending.PromotedTo);
        _onScopeChanged?.Invoke(saved.ScopeKey);
        return new(true, saved, false);
    }

    /// <summary>Rejects and removes a <c>pending/</c> memory (person-only).</summary>
    public async Task<(bool Succeeded, string? ErrorMessage)> RejectPendingAsync(
        MemoryPrincipal principal,
        MemoryScope scope,
        string? scopeIdentifier,
        string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (!principal.IsPerson) return (false, "Only a person can reject pending memories.");
        if (principal.EffectiveMode != MemoryMode.ReadWrite) return (false, "Host or memory scope is read-only.");
        if (!IsValidId(id)) return (false, "Invalid memory id.");

        var scopeId = ResolveScopeIdentifier(principal, scope, scopeIdentifier);
        if (!principal.CanReadScope(scope, scopeId)) return (false, "Not authorized for scope.");

        var scopeDir = GetScopeDirectory(scope, scopeId);
        var pendingPath = Path.Combine(scopeDir, "pending", id + ".md");
        var lockPath = Path.Combine(scopeDir, ".scope.lock");
        if (!Directory.Exists(scopeDir)) return (false, "Pending memory was not found.");

        using var processLock = await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
        await using var fileLock = await LockFile.AcquireAsync(lockPath, LockTimeout, cancellationToken).ConfigureAwait(false);

        if (!File.Exists(pendingPath)) return (false, $"Pending memory '{id}' was not found.");
        File.Delete(pendingPath);
        return (true, null);
    }

    /// <summary>Restores a soft-deleted memory from <c>.trash/</c> back into the active scope (person-only).</summary>
    public async Task<(bool Succeeded, string? ErrorMessage)> RestoreFromTrashAsync(
        MemoryPrincipal principal,
        MemoryScope scope,
        string? scopeIdentifier,
        string trashFileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (!principal.IsPerson) return (false, "Only a person can restore trashed memories.");
        if (principal.EffectiveMode != MemoryMode.ReadWrite) return (false, "Host or memory scope is read-only.");
        if (!TryParseTrashFileId(trashFileId, out var restoredBaseId)) return (false, "Invalid trash file id.");

        var scopeId = ResolveScopeIdentifier(principal, scope, scopeIdentifier);
        if (!principal.CanReadScope(scope, scopeId)) return (false, "Not authorized for scope.");

        var scopeDir = GetScopeDirectory(scope, scopeId);
        var trashPath = Path.Combine(scopeDir, ".trash", trashFileId.Trim() + ".md");
        if (!File.Exists(trashPath)) return (false, "Trashed memory was not found.");

        var lockPath = Path.Combine(scopeDir, ".scope.lock");
        using var processLock = await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
        await using var fileLock = await LockFile.AcquireAsync(lockPath, LockTimeout, cancellationToken).ConfigureAwait(false);

        if (!File.Exists(trashPath)) return (false, "Trashed memory was not found.");
        var restoredId = GenerateAvailableIdFromStem(restoredBaseId, scopeDir);
        var activePath = Path.Combine(scopeDir, restoredId + ".md");
        File.Move(trashPath, activePath, overwrite: false);
        _onScopeChanged?.Invoke(MemoryTaxonomy.ScopeKey(scope, scopeId));
        return (true, null);
    }

    /// <summary>Accepts multiple pending memories in one call (optionally restricted to <see cref="MemoryReviewTier.Routine"/> items).</summary>
    public Task<MemoryBatchActionResult> AcceptPendingBatchAsync(
        MemoryPrincipal principal,
        IReadOnlyList<(MemoryScope Scope, string? ScopeIdentifier, string Id)> items,
        bool routineOnly = false,
        CancellationToken cancellationToken = default)
        => AcceptPendingBatchAsync(
            principal,
            [.. items.Select(static x => (x.Scope, x.ScopeIdentifier, x.Id, (string?)null))],
            routineOnly,
            cancellationToken);

    /// <summary>Accepts multiple pending memories in one call with per-item revision verification.</summary>
    public async Task<MemoryBatchActionResult> AcceptPendingBatchAsync(
        MemoryPrincipal principal,
        IReadOnlyList<(MemoryScope Scope, string? ScopeIdentifier, string Id, string? ExpectedRevision)> items,
        bool routineOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(items);
        var succeeded = new List<string>();
        var errors = new List<MemoryBatchItemError>();

        foreach (var (scope, scopeIdentifier, id, expectedRevision) in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (routineOnly)
            {
                var pending = await ReadAsync(principal, id, scope, MemoryBucket.Pending, cancellationToken).ConfigureAwait(false);
                if (pending is null)
                {
                    errors.Add(new(MemoryTaxonomy.FormatScope(scope), id, "Pending memory was not found."));
                    continue;
                }

                if (pending.ReviewTier != MemoryReviewTier.Routine)
                {
                    errors.Add(new(MemoryTaxonomy.FormatScope(scope), id, pending.ReviewReason ?? "Requires individual validation."));
                    continue;
                }
            }

            var res = await AcceptPendingAsync(principal, scope, scopeIdentifier, id, edits: null, expectedRevision: expectedRevision, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (res.Succeeded) succeeded.Add(id);
            else errors.Add(new(MemoryTaxonomy.FormatScope(scope), id, res.ErrorMessage ?? "Could not accept pending memory."));
        }

        return new(succeeded.Count, errors.Count, succeeded, errors);
    }

    /// <summary>Rejects and removes multiple pending memories in one call (person-only).</summary>
    public async Task<MemoryBatchActionResult> RejectPendingBatchAsync(
        MemoryPrincipal principal,
        IReadOnlyList<(MemoryScope Scope, string? ScopeIdentifier, string Id)> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(items);
        var succeeded = new List<string>();
        var errors = new List<MemoryBatchItemError>();

        foreach (var (scope, scopeIdentifier, id) in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (ok, err) = await RejectPendingAsync(principal, scope, scopeIdentifier, id, cancellationToken).ConfigureAwait(false);
            if (ok) succeeded.Add(id);
            else errors.Add(new(MemoryTaxonomy.FormatScope(scope), id, err ?? "Could not reject pending memory."));
        }

        return new(succeeded.Count, errors.Count, succeeded, errors);
    }

    /// <summary>Soft-deletes multiple active memories into <c>.trash/</c> in one call.</summary>
    public async Task<MemoryBatchActionResult> DeleteBatchAsync(
        MemoryPrincipal principal,
        IReadOnlyList<(MemoryScope Scope, string Id)> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(items);
        var succeeded = new List<string>();
        var errors = new List<MemoryBatchItemError>();

        foreach (var (scope, id) in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (ok, err) = await DeleteAsync(principal, id, scope, cancellationToken).ConfigureAwait(false);
            if (ok) succeeded.Add(id);
            else errors.Add(new(MemoryTaxonomy.FormatScope(scope), id, err ?? "Could not delete memory."));
        }

        return new(succeeded.Count, errors.Count, succeeded, errors);
    }

    /// <summary>Restores multiple soft-deleted memories from <c>.trash/</c> in one call (person-only).</summary>
    public async Task<MemoryBatchActionResult> RestoreFromTrashBatchAsync(
        MemoryPrincipal principal,
        IReadOnlyList<(MemoryScope Scope, string? ScopeIdentifier, string Id)> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(items);
        var succeeded = new List<string>();
        var errors = new List<MemoryBatchItemError>();

        foreach (var (scope, scopeIdentifier, id) in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (ok, err) = await RestoreFromTrashAsync(principal, scope, scopeIdentifier, id, cancellationToken).ConfigureAwait(false);
            if (ok) succeeded.Add(id);
            else errors.Add(new(MemoryTaxonomy.FormatScope(scope), id, err ?? "Could not restore memory."));
        }

        return new(succeeded.Count, errors.Count, succeeded, errors);
    }

    /// <summary>
    /// Mechanically removes active memories whose sole provenance is <paramref name="sessionId"/> (explicit user action).
    /// Memories with additional source sessions or <see cref="MemoryOrigin.User"/> without explicit inclusion are preserved.
    /// </summary>
    public async Task<int> ForgetBySessionAsync(
        MemoryPrincipal principal,
        string sessionId,
        bool permanent = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!principal.IsPerson || principal.EffectiveMode != MemoryMode.ReadWrite) return 0;

        var listed = await ListAsync(principal, bucket: MemoryBucket.Active, cancellationToken: cancellationToken).ConfigureAwait(false);
        var removed = 0;
        foreach (var record in listed.Items)
        {
            if (record.SourceSessions.Count != 1 || !string.Equals(record.SourceSessions[0], sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            if (permanent)
            {
                var scopeDir = GetScopeDirectory(record.Scope, record.ScopeIdentifier);
                var lockPath = Path.Combine(scopeDir, ".scope.lock");
                using var processLock = await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
                await using var fileLock = await LockFile.AcquireAsync(lockPath, LockTimeout, cancellationToken).ConfigureAwait(false);
                if (File.Exists(record.FilePath))
                {
                    File.Delete(record.FilePath);
                    _onScopeChanged?.Invoke(record.ScopeKey);
                    removed++;
                }
            }
            else
            {
                var (ok, _) = await DeleteAsync(principal, record.Id, record.Scope, cancellationToken).ConfigureAwait(false);
                if (ok) removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// Fast tokenized fallback search over authorized scopes when <c>CodeAlta.Search</c> is disabled or unavailable
    /// (for example in the TUI, CLI, or Node).
    /// </summary>
    public async Task<IReadOnlyList<MemoryRecord>> SearchFallbackAsync(
        MemoryPrincipal principal,
        string query,
        MemoryScope? scopeFilter = null,
        MemoryType? typeFilter = null,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.EffectiveMode == MemoryMode.Off || string.IsNullOrWhiteSpace(query)) return [];

        var listed = await ListAsync(principal, scopeFilter, typeFilter, MemoryBucket.Active, cancellationToken).ConfigureAwait(false);
        var terms = query.Split([' ', '\t', '\r', '\n', ',', ';', '.', '/', '\\', '-', '_'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static t => t.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (terms.Length == 0) return [];

        var scored = new List<(MemoryRecord Record, int Score)>();
        foreach (var item in listed.Items)
        {
            var score = 0;
            var nameLower = item.Name.ToLowerInvariant();
            var descLower = item.Description.ToLowerInvariant();
            var bodyLower = item.Body.ToLowerInvariant();
            foreach (var term in terms)
            {
                if (nameLower.Contains(term, StringComparison.Ordinal)) score += 6;
                if (descLower.Contains(term, StringComparison.Ordinal)) score += 4;
                if (bodyLower.Contains(term, StringComparison.Ordinal)) score += 2;
            }

            if (score > 0) scored.Add((item, score));
        }

        return [.. scored
            .OrderByDescending(static s => s.Score)
            .ThenBy(static s => s.Record.Origin == MemoryOrigin.User ? 0 : 1)
            .ThenByDescending(static s => s.Record.Created)
            .ThenBy(static s => s.Record.Id, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 50))
            .Select(static s => s.Record)];
    }

    /// <summary>
    /// Builds a deterministic, cache-stable bounded prompt index snapshot from active memories grouped once by
    /// scope and type so per-line prefixes are never duplicated. Priority selection depends strictly on immutable
    /// metadata (<see cref="MemoryOrigin.User"/> first, then <see cref="MemoryRecord.Created"/> desc, then
    /// <see cref="MemoryRecord.Id"/> ordinal) — never read counts or wall-clock time.
    /// </summary>
    public static MemoryIndexProjection BuildIndexProjection(
        IReadOnlyList<MemoryRecord> activeRecords,
        int maxLines = MemorySettings.DefaultIndexMaxLines,
        int maxBytes = MemorySettings.DefaultIndexMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(activeRecords);
        if (activeRecords.Count == 0 || maxLines <= 0 || maxBytes <= 0)
        {
            return new MemoryIndexProjection(string.Empty, 0, activeRecords.Count, 0, 0, activeRecords.Count > 0);
        }

        var ordered = OrderDeterministically(activeRecords);

        // Test the full non-truncated index first (without OverflowNotice) before binary-searching
        // strictly over truncated prefixes (where appending OverflowNotice is monotonic in takeCount).
        var (fullMarkdown, fullLines, fullBytes) = RenderGroupedIndex(ordered, ordered.Count, appendOverflowNotice: false);
        if (fullLines <= maxLines && fullBytes <= maxBytes)
        {
            return new MemoryIndexProjection(fullMarkdown, ordered.Count, ordered.Count, fullLines, fullBytes, Truncated: false);
        }

        var low = 0;
        var high = ordered.Count - 1;
        var bestCount = 0;
        string bestMarkdown = string.Empty;
        var bestLines = 0;
        var bestBytes = 0;

        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var (markdown, lineCount, byteCount) = RenderGroupedIndex(ordered, mid, appendOverflowNotice: true);
            if (lineCount <= maxLines && byteCount <= maxBytes)
            {
                bestCount = mid;
                bestMarkdown = markdown;
                bestLines = lineCount;
                bestBytes = byteCount;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (bestCount == 0 && string.IsNullOrEmpty(bestMarkdown))
        {
            var noticeBytes = Utf8NoBom.GetByteCount(OverflowNotice);
            if (maxLines >= 1 && noticeBytes <= maxBytes)
            {
                bestMarkdown = OverflowNotice;
                bestLines = 1;
                bestBytes = noticeBytes;
            }
        }

        return new MemoryIndexProjection(bestMarkdown, bestCount, ordered.Count, bestLines, bestBytes, Truncated: true);
    }

    private static (string Markdown, int LineCount, int ByteCount) RenderGroupedIndex(
        IReadOnlyList<MemoryRecord> ordered,
        int takeCount,
        bool appendOverflowNotice)
    {
        var sb = new StringBuilder();
        var lineCount = 0;

        if (takeCount > 0)
        {
            var groups = new SortedDictionary<(int ScopeRank, int TypeRank), List<MemoryRecord>>();
            for (var i = 0; i < takeCount; i++)
            {
                var record = ordered[i];
                var key = (ScopeRank(record.Scope), TypeRank(record.Type));
                if (!groups.TryGetValue(key, out var list))
                {
                    list = [];
                    groups[key] = list;
                }

                list.Add(record);
            }

            foreach (var (_, items) in groups)
            {
                var first = items[0];
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append("## ")
                    .Append(FormatScopeHeading(first.Scope))
                    .Append(" (")
                    .Append(MemoryTaxonomy.FormatType(first.Type))
                    .Append(')');
                lineCount++;

                foreach (var record in items)
                {
                    var safeName = EscapePromptInline(record.Name);
                    var safeDesc = EscapePromptInline(record.Description);
                    sb.Append("\n- `")
                        .Append(record.Id)
                        .Append("` — ")
                        .Append(safeName)
                        .Append(": ")
                        .Append(safeDesc);
                    lineCount++;
                }
            }
        }

        if (appendOverflowNotice)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(OverflowNotice);
            lineCount++;
        }

        var markdown = sb.ToString();
        return (markdown, lineCount, Utf8NoBom.GetByteCount(markdown));
    }

    private static int ScopeRank(MemoryScope scope) => scope switch
    {
        MemoryScope.Project => 0,
        MemoryScope.Space => 1,
        MemoryScope.User => 2,
        _ => 3,
    };

    private static int TypeRank(MemoryType type) => type switch
    {
        MemoryType.Feedback => 0,
        MemoryType.Project => 1,
        MemoryType.Reference => 2,
        MemoryType.User => 3,
        _ => 4,
    };

    private static string FormatScopeHeading(MemoryScope scope) => scope switch
    {
        MemoryScope.Project => "Project",
        MemoryScope.Space => "Space",
        MemoryScope.User => "User",
        _ => "Project",
    };

    private static List<MemoryRecord> OrderDeterministically(IEnumerable<MemoryRecord> items)
        => [.. items
            .OrderBy(static r => r.Origin == MemoryOrigin.User ? 0 : 1)
            .ThenByDescending(static r => r.Created)
            .ThenBy(static r => r.Id, StringComparer.Ordinal)];

    private IEnumerable<(MemoryScope Scope, string? ScopeId)> EnumerateAuthorizedScopes(MemoryPrincipal principal, MemoryScope? filter)
    {
        if ((filter is null or MemoryScope.Project) && !string.IsNullOrWhiteSpace(principal.ProjectKey) && principal.CanReadScope(MemoryScope.Project, principal.ProjectKey))
        {
            yield return (MemoryScope.Project, principal.ProjectKey);
        }

        if ((filter is null or MemoryScope.Space) && !string.IsNullOrWhiteSpace(principal.SpaceId) && principal.CanReadScope(MemoryScope.Space, principal.SpaceId))
        {
            yield return (MemoryScope.Space, principal.SpaceId);
        }

        if ((filter is null or MemoryScope.User) && principal.CanReadScope(MemoryScope.User, null))
        {
            yield return (MemoryScope.User, null);
        }
    }

    private void ReadScopeBucket(
        MemoryScope scope,
        string? scopeId,
        MemoryBucket bucket,
        MemoryType? typeFilter,
        IReadOnlyCollection<string> knownSecrets,
        List<MemoryRecord> items,
        List<MemoryDiagnostic> diagnostics)
    {
        if (!TryGetBucketDirectory(scope, scopeId, bucket, out var dir, out var physicalRoot)) return;
        string[] files;
        try
        {
            files = Directory.GetFiles(dir, "*.md", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            diagnostics.Add(new("unreadable_memory_folder", $"Could not list memory folder: {ex.Message}", dir));
            return;
        }

        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(file);
            if (string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase)) continue;
            var record = TryReadTopicFile(file, physicalRoot, scope, scopeId, bucket, knownSecrets, diagnostics);
            if (record is null) continue;
            if (typeFilter is { } filter && record.Type != filter) continue;
            items.Add(record);
        }
    }

    private MemoryRecord? TryReadTopicFile(
        string filePath,
        string physicalScopeRoot,
        MemoryScope scope,
        string? scopeId,
        MemoryBucket bucket,
        IReadOnlyCollection<string> knownSecrets,
        List<MemoryDiagnostic> diagnostics)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                diagnostics.Add(new("symlink_rejected", $"Skipped symbolic link '{info.Name}'.", filePath));
                return null;
            }

            var id = Path.GetFileNameWithoutExtension(info.Name);
            var validId = bucket == MemoryBucket.Trash ? TryParseTrashFileId(id, out _) : IsValidId(id);
            if (!validId)
            {
                diagnostics.Add(new("invalid_memory_id", $"Skipped memory '{info.Name}': filename is not a valid memory id.", filePath));
                return null;
            }

            if (SecretTextScanner.ScanName(id, knownSecrets) is { Count: > 0 } idFindings)
            {
                diagnostics.Add(new("secret_quarantined", $"Quarantined memory '{info.Name}': id matched secret rule '{idFindings[0].Rule}'.", filePath));
                return null;
            }

            // Single-open handle-verified bounded read (no pathname TOCTOU, no unbounded read).
            byte[] bytes;
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                var openedPhysical = PhysicalPath.PathOf(stream.SafeFileHandle) ?? PhysicalPath.Resolve(info.FullName);
                if (string.IsNullOrWhiteSpace(openedPhysical) || !IsPathInside(Path.TrimEndingDirectorySeparator(openedPhysical), physicalScopeRoot))
                {
                    diagnostics.Add(new("path_escape", $"Skipped memory file escaping scope folder: '{info.Name}'.", filePath));
                    return null;
                }

                if (stream.CanSeek && stream.Length > MaxFileBytes)
                {
                    diagnostics.Add(new("oversized_memory", $"Skipped memory '{info.Name}': exceeds {MaxFileBytes} byte limit.", filePath));
                    return null;
                }

                using var ms = new MemoryStream();
                var buffer = new byte[4096];
                var totalRead = 0;
                while (true)
                {
                    var remaining = (MaxFileBytes + 1) - totalRead;
                    var read = stream.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                    if (read == 0) break;
                    totalRead += read;
                    if (totalRead > MaxFileBytes)
                    {
                        diagnostics.Add(new("oversized_memory", $"Skipped memory '{info.Name}': exceeds {MaxFileBytes} byte limit.", filePath));
                        return null;
                    }

                    ms.Write(buffer, 0, read);
                }

                bytes = ms.ToArray();
            }

            if (SecretTextScanner.ScanBytes(bytes, knownSecrets) is { Count: > 0 } findings)
            {
                diagnostics.Add(new("secret_quarantined", $"Quarantined memory '{info.Name}': secret scanner matched rule '{findings[0].Rule}'.", filePath));
                return null;
            }

            var text = Utf8NoBom.GetString(bytes);
            var (frontmatter, body) = PromptFileFormat.SplitFrontmatter(text);
            if (!frontmatter.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name) ||
                !frontmatter.TryGetValue("description", out var description) || string.IsNullOrWhiteSpace(description) ||
                !frontmatter.TryGetValue("type", out var typeStr) || MemoryTaxonomy.ParseType(typeStr) is not { } type)
            {
                diagnostics.Add(new("malformed_memory", $"Skipped memory '{info.Name}': missing required frontmatter (name, description, type).", filePath));
                return null;
            }

            var origin = frontmatter.TryGetValue("origin", out var originStr) ? MemoryTaxonomy.ParseOrigin(originStr) : MemoryOrigin.Agent;
            var created = frontmatter.TryGetValue("created", out var createdStr) && DateTimeOffset.TryParse(createdStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedCreated)
                ? parsedCreated.ToUniversalTime()
                : new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero);
            var modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            var sessions = ParseSessionList(frontmatter.TryGetValue("source_sessions", out var sessionsStr) ? sessionsStr : null);
            frontmatter.TryGetValue("promoted_to", out var promotedTo);
            var reviewTier = bucket == MemoryBucket.Pending
                ? (frontmatter.TryGetValue("review_tier", out var tierStr) && MemoryTaxonomy.TryParseReviewTier(tierStr, out var parsedTier)
                    ? parsedTier
                    : MemoryReviewTier.NeedsReview)
                : MemoryReviewTier.Routine;
            frontmatter.TryGetValue("review_reason", out var reviewReason);

            return new MemoryRecord(
                id, scope, scopeId, bucket, type, origin,
                NormalizeSingleLine(name),
                NormalizeSingleLine(description),
                body.Trim(),
                created,
                modified,
                ComputeRevision(bytes),
                filePath,
                sessions,
                string.IsNullOrWhiteSpace(promotedTo) ? null : promotedTo.Trim(),
                reviewTier,
                bucket == MemoryBucket.Pending && !string.IsNullOrWhiteSpace(reviewReason) ? NormalizeSingleLine(reviewReason) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            diagnostics.Add(new("unreadable_memory", $"Could not read memory file: {ex.Message}", filePath));
            return null;
        }
    }

    /// <summary>
    /// Validates, secret-scans, and parses a single active memory file for indexing into <c>CodeAlta.Search</c>.
    /// Returns <see langword="null"/> for symlinks, <c>MEMORY.md</c>, malformed files, secret-bearing files, or
    /// when the known-secret store cannot be read (fail-closed).
    /// </summary>
    public MemoryRecord? TryReadForIndexing(string filePath, MemoryScope scope, string? scopeIdentifier)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        if (string.Equals(Path.GetFileName(filePath), "MEMORY.md", StringComparison.OrdinalIgnoreCase)) return null;
        var knownSecrets = TryReadKnownSecretsForRead(out var secretProbeFailed);
        if (secretProbeFailed) return null;
        if (!TryGetBucketDirectory(scope, scopeIdentifier, MemoryBucket.Active, out _, out var physicalRoot)) return null;
        var diagnostics = new List<MemoryDiagnostic>();
        return TryReadTopicFile(filePath, physicalRoot, scope, scopeIdentifier, MemoryBucket.Active, knownSecrets, diagnostics);
    }

    /// <summary>Lists all existing scope directories under this memory root for background indexing.</summary>
    public IReadOnlyList<(MemoryScope Scope, string? ScopeIdentifier, string ScopeKey, string Directory)> EnumerateExistingScopes()
    {
        var scopes = new List<(MemoryScope, string?, string, string)>();
        if (!Directory.Exists(_memoryRoot)) return scopes;
        try
        {
            if (new DirectoryInfo(_memoryRoot).LinkTarget is not null) return scopes;
            var userDir = Path.Combine(_memoryRoot, "user");
            if (Directory.Exists(userDir) && new DirectoryInfo(userDir).LinkTarget is null)
            {
                scopes.Add((MemoryScope.User, null, MemoryTaxonomy.ScopeKey(MemoryScope.User, null), userDir));
            }

            var spacesRoot = Path.Combine(_memoryRoot, "spaces");
            if (Directory.Exists(spacesRoot) && new DirectoryInfo(spacesRoot).LinkTarget is null)
            {
                foreach (var dir in Directory.EnumerateDirectories(spacesRoot).Order(StringComparer.Ordinal))
                {
                    if (new DirectoryInfo(dir).LinkTarget is not null) continue;
                    var id = Path.GetFileName(dir);
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        scopes.Add((MemoryScope.Space, id, MemoryTaxonomy.ScopeKey(MemoryScope.Space, id), dir));
                    }
                }
            }

            var projectsRoot = Path.Combine(_memoryRoot, "projects");
            if (Directory.Exists(projectsRoot) && new DirectoryInfo(projectsRoot).LinkTarget is null)
            {
                foreach (var dir in Directory.EnumerateDirectories(projectsRoot).Order(StringComparer.Ordinal))
                {
                    if (new DirectoryInfo(dir).LinkTarget is not null) continue;
                    var key = Path.GetFileName(dir);
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        scopes.Add((MemoryScope.Project, key, MemoryTaxonomy.ScopeKey(MemoryScope.Project, key), dir));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
        }

        return scopes;
    }

    private bool TryGetBucketDirectory(MemoryScope scope, string? scopeId, MemoryBucket bucket, out string dir, out string physicalRoot)
    {
        dir = string.Empty;
        physicalRoot = string.Empty;
        var scopeDir = GetScopeDirectory(scope, scopeId);
        if (!Directory.Exists(scopeDir)) return false;
        try
        {
            if (new DirectoryInfo(_memoryRoot).LinkTarget is not null || new DirectoryInfo(scopeDir).LinkTarget is not null)
            {
                return false;
            }

            physicalRoot = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(scopeDir));
            dir = bucket switch
            {
                MemoryBucket.Active => scopeDir,
                MemoryBucket.Pending => Path.Combine(scopeDir, "pending"),
                MemoryBucket.Trash => Path.Combine(scopeDir, ".trash"),
                _ => scopeDir,
            };

            if (!Directory.Exists(dir)) return false;
            if (new DirectoryInfo(dir).LinkTarget is not null) return false;
            var physicalBucket = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(dir));
            return IsPathInside(physicalBucket, physicalRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private bool EnsureSafeDirectory(string path, out string? error)
    {
        error = null;
        try
        {
            if (Directory.Exists(_memoryRoot))
            {
                var rootInfo = new DirectoryInfo(_memoryRoot);
                if (rootInfo.LinkTarget is not null || rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    error = "Memory root cannot be a symbolic link.";
                    return false;
                }
            }

            // Check intermediate path components between _memoryRoot and path before creating or descending.
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_memoryRoot));
            var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (HasLinkedAncestorWithin(fullRoot, fullTarget))
            {
                error = "Memory scope path contains a symbolic link or reparse point.";
                return false;
            }

            Directory.CreateDirectory(fullTarget);
            var targetInfo = new DirectoryInfo(fullTarget);
            if (targetInfo.LinkTarget is not null || targetInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                error = "Memory scope folder cannot be a symbolic link.";
                return false;
            }

            var physicalRoot = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(fullRoot));
            var physicalDir = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(fullTarget));
            if (!IsPathInside(physicalDir, physicalRoot))
            {
                error = "Memory folder resolved outside the memory root.";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            error = $"Could not prepare memory folder: {ex.Message}";
            return false;
        }
    }

    internal bool TryGetSafeScopeDirectory(
        MemoryScope scope,
        string? scopeIdentifier,
        bool createIfMissing,
        out string scopeDir,
        out string physicalScopeDir,
        out string? error)
    {
        scopeDir = GetScopeDirectory(scope, scopeIdentifier);
        physicalScopeDir = string.Empty;
        error = null;
        try
        {
            if (createIfMissing)
            {
                if (!EnsureSafeDirectory(scopeDir, out error)) return false;
            }
            else
            {
                if (!Directory.Exists(_memoryRoot) || !Directory.Exists(scopeDir))
                {
                    return false;
                }

                var rootInfo = new DirectoryInfo(_memoryRoot);
                if (rootInfo.LinkTarget is not null || rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    error = "Memory root cannot be a symbolic link.";
                    return false;
                }

                var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_memoryRoot));
                var fullScope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scopeDir));
                if (HasLinkedAncestorWithin(fullRoot, fullScope))
                {
                    error = "Memory scope path contains a symbolic link or reparse point.";
                    return false;
                }

                var physicalRoot = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(fullRoot));
                var physicalCandidate = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(fullScope));
                if (!IsPathInside(physicalCandidate, physicalRoot))
                {
                    error = "Memory folder resolved outside the memory root.";
                    return false;
                }
            }

            physicalScopeDir = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(scopeDir));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            error = $"Could not verify memory folder: {ex.Message}";
            return false;
        }
    }

    internal static bool IsSafeContainedFile(string filePath, string physicalScopeDir)
    {
        try
        {
            if (File.Exists(filePath))
            {
                var info = new FileInfo(filePath);
                if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return false;
                }

                var physicalFile = PhysicalPath.Resolve(filePath);
                return IsPathInside(physicalFile, physicalScopeDir);
            }

            var parent = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent)) return false;
            var physicalParent = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(parent));
            return IsPathInside(physicalParent, physicalScopeDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static bool HasLinkedAncestorWithin(string fullRoot, string fullTarget)
    {
        var current = fullTarget;
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, fullRoot, PathComparison))
        {
            if (Directory.Exists(current))
            {
                var info = new DirectoryInfo(current);
                if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return true;
                }
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison)) break;
            current = parent;
        }

        return false;
    }

    private IReadOnlyCollection<string> TryReadKnownSecretsForRead(out bool failed)
    {
        failed = false;
        if (_readKnownSecrets is null) return [];
        try
        {
            return _readKnownSecrets();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failed = true;
            return [];
        }
    }

    private bool TryReadKnownSecretsForWrite(out IReadOnlyCollection<string> knownSecrets, out string? error)
    {
        knownSecrets = [];
        error = null;
        if (_readKnownSecrets is null) return true;
        try
        {
            knownSecrets = _readKnownSecrets();
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = $"Could not read known secrets to verify safety before saving memory: {ex.Message}";
            return false;
        }
    }

    private static string? ScanForSecrets(string name, string description, string body, IReadOnlyCollection<string> knownSecrets)
    {
        foreach (var text in new[] { name, description, body })
        {
            var findings = SecretTextScanner.ScanText(text, knownSecrets);
            if (findings.Count > 0) return findings[0].Rule;
        }

        return null;
    }

    private static string? ValidateFields(string name, string description, string body)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Memory name is required.";
        if (string.IsNullOrWhiteSpace(description)) return "Memory description is required.";
        if (string.IsNullOrWhiteSpace(body)) return "Memory content is required.";

        var cleanName = NormalizeSingleLine(name);
        var cleanDesc = NormalizeSingleLine(description);
        if (cleanName.Length > MaxNameLength) return $"Memory name must be at most {MaxNameLength} characters.";
        if (cleanDesc.Length > MaxDescriptionLength) return $"Memory description must be at most {MaxDescriptionLength} characters.";
        if (string.Equals(cleanName, cleanDesc, StringComparison.OrdinalIgnoreCase))
        {
            return "Memory description must add concrete context beyond repeating the name.";
        }

        if (body.Contains('\0')) return "Memory body cannot contain binary NUL bytes.";
        return null;
    }

    /// <summary>
    /// Host-enforced fail-closed review triage classifier for pending memories. Untrusted/tainted, sandboxed,
    /// cross-project, or colliding items ALWAYS require individual validation regardless of caller proposal.
    /// </summary>
    private static (MemoryReviewTier Tier, string Reason) ComputePendingReviewTier(
        MemoryPrincipal principal,
        MemorySaveRequest request,
        MemoryRecord? existing)
    {
        if (principal.IsTainted && principal.IgnoreExternalContext)
        {
            return (MemoryReviewTier.NeedsReview, "Session accessed external web/MCP/browser context; validate individually.");
        }

        if (principal.IsSandboxed)
        {
            return (MemoryReviewTier.NeedsReview, "Submitted from a sandboxed session; validate individually.");
        }

        if (request.Scope != MemoryScope.Project)
        {
            return (MemoryReviewTier.NeedsReview, $"Applies across projects ({MemoryTaxonomy.FormatScope(request.Scope)} scope).");
        }

        if (existing is not null)
        {
            return (MemoryReviewTier.NeedsReview, "Updates an existing memory rather than adding a new note.");
        }

        if (request.ProposedReviewTier == MemoryReviewTier.NeedsReview)
        {
            var reason = string.IsNullOrWhiteSpace(request.ProposedReviewReason)
                ? "Flagged by agent for individual validation."
                : NormalizeSingleLine(request.ProposedReviewReason);
            if (reason.Length > 160) reason = reason[..160].TrimEnd();
            return (MemoryReviewTier.NeedsReview, reason);
        }

        var routineReason = string.IsNullOrWhiteSpace(request.ProposedReviewReason)
            ? "Additive project note from a clean session."
            : NormalizeSingleLine(request.ProposedReviewReason);
        if (routineReason.Length > 160) routineReason = routineReason[..160].TrimEnd();
        return (MemoryReviewTier.Routine, routineReason);
    }

    private static string FormatTopicFile(
        string name,
        string description,
        MemoryType type,
        MemoryOrigin origin,
        DateTimeOffset created,
        IReadOnlyList<string> sourceSessions,
        string? promotedTo,
        MemoryReviewTier? reviewTier,
        string? reviewReason,
        string body)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(QuoteYamlScalar(name));
        sb.Append("description: ").AppendLine(QuoteYamlScalar(description));
        sb.Append("type: ").AppendLine(MemoryTaxonomy.FormatType(type));
        sb.Append("origin: ").AppendLine(MemoryTaxonomy.FormatOrigin(origin));
        sb.Append("created: ").AppendLine(created.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        if (sourceSessions.Count > 0)
        {
            sb.Append("source_sessions: [").Append(string.Join(", ", sourceSessions)).AppendLine("]");
        }

        if (!string.IsNullOrWhiteSpace(promotedTo))
        {
            sb.Append("promoted_to: ").AppendLine(QuoteYamlScalar(promotedTo.Trim()));
        }

        if (reviewTier is { } tier)
        {
            sb.Append("review_tier: ").AppendLine(MemoryTaxonomy.FormatReviewTier(tier));
        }

        if (!string.IsNullOrWhiteSpace(reviewReason))
        {
            sb.Append("review_reason: ").AppendLine(QuoteYamlScalar(reviewReason.Trim()));
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(body.Trim());
        return sb.ToString();
    }

    private static string QuoteYamlScalar(string value)
    {
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static IReadOnlyList<string> ParseSessionList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2) trimmed = trimmed[1..^1];
        return [.. trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static s => s.Trim('"', '\''))
            .Where(static s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)];
    }

    private static string? ResolveScopeIdentifier(MemoryPrincipal principal, MemoryScope scope, string? explicitId) => scope switch
    {
        MemoryScope.User => null,
        MemoryScope.Space => !string.IsNullOrWhiteSpace(explicitId) ? explicitId.Trim() : principal.SpaceId,
        MemoryScope.Project => !string.IsNullOrWhiteSpace(explicitId) ? explicitId.Trim() : principal.ProjectKey,
        _ => null,
    };

    private static string ValidateScopeSegment(string? segment, string paramName)
    {
        if (string.IsNullOrWhiteSpace(segment)) throw new ArgumentException("Scope identifier is required.", paramName);
        var trimmed = segment.Trim();
        if (trimmed.Length > 120 || trimmed is "." or ".." || trimmed.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            trimmed.Any(char.IsControl) || ReservedDeviceNames.Contains(trimmed))
        {
            throw new ArgumentException($"Invalid memory scope identifier '{trimmed}'.", paramName);
        }

        return trimmed;
    }

    /// <summary>Checks whether <paramref name="id"/> is a safe opaque memory file stem.</summary>
    public static bool IsValidId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var trimmed = id.Trim();
        if (trimmed.Length is 0 or > 80) return false;
        if (ReservedDeviceNames.Contains(trimmed)) return false;
        if (string.Equals(trimmed, "memory", StringComparison.OrdinalIgnoreCase)) return false;
        if (!char.IsAsciiLetterOrDigit(trimmed[0])) return false;
        return trimmed.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    }

    /// <summary>
    /// Validates a trash entry identifier (<c>yyyyMMddHHmmss[_N]-&lt;memory-id&gt;</c> or legacy <c>&lt;memory-id&gt;</c>)
    /// separately from the enclosed memory ID so long active IDs round-trip cleanly through <c>.trash/</c>.
    /// </summary>
    internal static bool TryParseTrashFileId(string? trashFileId, out string enclosedId)
    {
        enclosedId = string.Empty;
        if (string.IsNullOrWhiteSpace(trashFileId)) return false;
        var trimmed = trashFileId.Trim();
        if (trimmed.Length > 120) return false;

        if (trimmed.Length > 15 && trimmed[..14].All(char.IsAsciiDigit))
        {
            if (trimmed[14] == '-')
            {
                var rest = trimmed[15..];
                if (IsValidId(rest))
                {
                    enclosedId = rest;
                    return true;
                }

                return false;
            }

            // Collision counter envelope when multiple deletes happen within the same second: yyyyMMddHHmmss_<suffix>-<id>.
            if (trimmed[14] == '_')
            {
                var dash = trimmed.IndexOf('-', 15);
                if (dash > 15 && dash <= 28 && trimmed[15..dash].All(char.IsAsciiLetterOrDigit) && trimmed.Length > dash + 1)
                {
                    var rest = trimmed[(dash + 1)..];
                    if (IsValidId(rest))
                    {
                        enclosedId = rest;
                        return true;
                    }
                }

                return false;
            }
        }

        if (IsValidId(trimmed))
        {
            enclosedId = trimmed;
            return true;
        }

        return false;
    }

    private static string AllocateTrashPath(string trashDir, string stamp, string id)
    {
        var candidate = Path.Combine(trashDir, $"{stamp}-{id}.md");
        if (!File.Exists(candidate)) return candidate;
        for (var suffix = 1; suffix < 10_000; suffix++)
        {
            candidate = Path.Combine(trashDir, $"{stamp}_{suffix.ToString(CultureInfo.InvariantCulture)}-{id}.md");
            if (!File.Exists(candidate)) return candidate;
        }

        Span<byte> fallback = stackalloc byte[3];
        RandomNumberGenerator.Fill(fallback);
        return Path.Combine(trashDir, $"{stamp}_{Convert.ToHexStringLower(fallback)}-{id}.md");
    }

    /// <summary>Builds a plain, human-readable ASCII kebab-case slug from a memory title (no type prefix or random hash).</summary>
    internal static string BuildSlugStem(string name)
    {
        const int maxStemLength = 64;
        var sb = new StringBuilder(maxStemLength);
        var lastDash = true;
        foreach (var ch in name.ToLowerInvariant())
        {
            if (sb.Length >= maxStemLength) break;
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        var stem = sb.ToString().TrimEnd('-');
        if (string.IsNullOrEmpty(stem))
        {
            stem = "note";
        }
        else if (ReservedDeviceNames.Contains(stem) || string.Equals(stem, "memory", StringComparison.OrdinalIgnoreCase))
        {
            stem += "-note";
        }

        return stem;
    }

    private static string GenerateAvailableId(string name, string scopeDir)
        => GenerateAvailableIdFromStem(BuildSlugStem(name), scopeDir);

    private static string GenerateAvailableIdFromStem(string stem, string scopeDir)
    {
        var pendingDir = Path.Combine(scopeDir, "pending");
        if (!IdExistsInScope(stem, scopeDir, pendingDir))
        {
            return stem;
        }

        for (var suffix = 1; suffix < 10_000; suffix++)
        {
            var suffixText = "-" + suffix.ToString(CultureInfo.InvariantCulture);
            var trimmedStem = stem.Length + suffixText.Length <= 80 ? stem : stem[..(80 - suffixText.Length)].TrimEnd('-');
            if (string.IsNullOrEmpty(trimmedStem) || string.Equals(trimmedStem, "memory", StringComparison.OrdinalIgnoreCase)) trimmedStem = "note";
            var candidate = trimmedStem + suffixText;
            if (!IdExistsInScope(candidate, scopeDir, pendingDir))
            {
                return candidate;
            }
        }

        Span<byte> fallback = stackalloc byte[3];
        RandomNumberGenerator.Fill(fallback);
        return $"{stem[..Math.Min(stem.Length, 70)].TrimEnd('-')}-{Convert.ToHexStringLower(fallback)}";
    }

    private static bool IdExistsInScope(string id, string scopeDir, string pendingDir)
        => File.Exists(Path.Combine(scopeDir, id + ".md")) || File.Exists(Path.Combine(pendingDir, id + ".md"));

    private static (int Count, long TotalBytes) MeasureBucket(string dir)
    {
        var count = 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
            {
                count++;
                total += new FileInfo(file).Length;
            }
        }
        catch (IOException)
        {
        }

        return (count, total);
    }

    private static string ComputeRevision(ReadOnlySpan<byte> bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes))[..16];

    private static string NormalizeSingleLine(string value)
    {
        var sb = new StringBuilder(value.Length);
        var prevSpace = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsControl(ch)) continue;
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }

                continue;
            }

            sb.Append(ch);
            prevSpace = false;
        }

        return sb.ToString().Trim();
    }

    private static string EscapePromptInline(string value)
        => NormalizeSingleLine(value)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("`", "'", StringComparison.Ordinal);

    private static bool IsPathInside(string candidate, string root)
    {
        if (string.Equals(candidate, root, PathComparison)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, PathComparison);
    }
}
