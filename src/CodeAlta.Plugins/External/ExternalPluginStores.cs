using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins;

internal sealed record PluginInstallation(string Profile, ScopeKind Scope, string Root, string Id)
{
    internal static PluginInstallation Of(string profile, PluginSourceDeclaration declaration)
    {
        var owner = declaration.Owner;
        ExternalPluginPaths.Check(owner.ConfigPath);
        var key = new PluginInstallation(ExternalPluginPaths.PhysicalDirectory(profile), owner.Scope,
            ExternalPluginPaths.PhysicalDirectory(owner.Root), declaration.PackageId.ToUpperInvariant());
        if (!key.Valid) throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        return key;
    }

    [JsonIgnore]
    internal bool Valid => Path.IsPathFullyQualified(Profile) && Path.IsPathFullyQualified(Root)
        && (Scope == ScopeKind.Project || Scope == ScopeKind.Global && Root == Profile)
        && PluginSourceSpec.IsValidPackageId(Id) && Id == Id.ToUpperInvariant();

    internal string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, ExternalPluginJson.Default.PluginInstallation)));
}

// Repository is the hash of the canonical URL AND the host auth identity. A null selector
// and/or configured pin is part of the binding, not permission to match any value.
internal sealed record PluginApprovalSource(string Repository, string Path, string? Branch, string? Tag, string? Pin)
{
    internal static PluginApprovalSource Of(ExternalPluginGit git, PluginSourceSpec source)
        => new(git.RepositoryKey(source), source.Path, source.Branch, source.Tag, source.Commit);
}

internal sealed record ExternalPluginApproval(PluginInstallation Owner, PluginApprovalSource Source, string Commit,
    string? DefaultBranch, string Tree, string Digest, string Generation, DateTimeOffset ApprovedAt)
{
    internal static string NewGeneration() => Guid.NewGuid().ToString("N");

    internal string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, ExternalPluginJson.Default.ExternalPluginApproval)));

    internal bool IsValid()
    {
        if (Owner is null || Source is null || Source.Path is null || !Owner.Valid || !Hash(Source.Repository) || !PluginGitRefs.IsId(Commit) || !PluginGitRefs.IsId(Tree)
            || Source.Pin is not null && Source.Pin != Commit || Digest is null || !Digest.StartsWith("v1:", StringComparison.Ordinal) || !Hash(Digest[3..])
            || !Guid.TryParseExact(Generation, "N", out _) || Generation.Length != 32 || !Generation.All(char.IsAsciiHexDigitLower)
            || ApprovedAt == default) return false;
        // Reuse the Catalog grammar, without persisting a second copy of the remote.
        _ = new PluginSourceSpec("https://host/repo", Source.Path, Source.Branch, Source.Tag, Source.Pin);
        if (DefaultBranch is not null)
        {
            if (Source.Branch is not null || Source.Tag is not null || Source.Pin is not null) return false;
            _ = new PluginSourceSpec("https://host/repo", branch: DefaultBranch);
        }
        return true;
    }

    internal static bool Hash(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    // Verify against the live declaration and host context, not paths provided by a cache record.
    // The publication/admission path can use this same Git-free check before a build or load.
    internal ExternalPluginSnapshot Verify(ExternalPluginGit git, PluginSourceDeclaration declaration, CancellationToken token)
    {
        if (declaration.Spec is not { } spec || Owner != PluginInstallation.Of(git.GlobalRoot, declaration)
            || Source != PluginApprovalSource.Of(git, spec)) throw new ExternalPluginException(ExternalPluginProblem.TargetChanged);

        return ReadInstalled(declaration.PackageId, token);
    }

    internal ExternalPluginSnapshot ReadInstalled(string packageId, CancellationToken token)
    {
        using var lease = ExternalPluginGenerations.Lease(Owner.Profile, Generation);
        var folder = Path.Combine(Owner.Profile, "external-plugins", "packages", Generation);
        if (!PluginInventory.ValidGeneration(folder, packageId)) throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
        var snapshot = ExternalPluginSnapshot.ReadDisk(Path.Combine(folder, packageId), Tree, token);
        if (snapshot.Digest != Digest) throw new ExternalPluginException(ExternalPluginProblem.InvalidPackage);
        return snapshot;
    }
}

internal sealed record PluginApprovalFile(int SchemaVersion, List<ExternalPluginApproval> Approvals);
internal sealed record PluginApprovalChange(PluginInstallation Owner, ExternalPluginApproval? Expected, ExternalPluginApproval? Replacement);

internal sealed class ExternalPluginApprovalStore(string globalRoot)
{
    private readonly ExternalPluginFile<PluginApprovalFile> _file = new(Path.Combine(globalRoot, "external-plugins", "state.json"),
        new FilePathLocks(), ExternalPluginJson.Default.PluginApprovalFile, static state =>
        {
            var owners = new HashSet<PluginInstallation>();
            var generations = new HashSet<string>();
            return state.SchemaVersion == 1 && state.Approvals is not null && state.Approvals.All(entry => entry is not null && entry.IsValid()
                && owners.Add(entry.Owner) && generations.Add(entry.Generation));
        });

    // A caller can distinguish no installation from a damaged file. Neither permits admission.
    internal IReadOnlyDictionary<PluginInstallation, ExternalPluginApproval> Read()
        => (_file.Read()?.Approvals ?? []).ToDictionary(entry => entry.Owner);

    // Called only by the publication path, after presence confirmation. Fail closed even
    // on write: damaged and newer files are left untouched for explicit repair.
    internal Task ReplaceAsync(IReadOnlyList<PluginApprovalChange> changes, CancellationToken token, Action? editConfig = null)
        => _file.ChangeAsync(state =>
        {
            var entries = (state?.Approvals ?? []).ToDictionary(entry => entry.Owner);
            var profile = ExternalPluginPaths.PhysicalDirectory(globalRoot);
            var touched = new HashSet<PluginInstallation>();
            foreach (var change in changes)
            {
                if (!touched.Add(change.Owner) || change.Owner.Profile != profile
                    || entries.GetValueOrDefault(change.Owner) != change.Expected)
                    throw new ExternalPluginException(ExternalPluginProblem.TargetChanged);

                if (change.Replacement is { } next)
                {
                    if (next.Owner != change.Owner || next.Owner.Root != ExternalPluginPaths.PhysicalDirectory(next.Owner.Root))
                        throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
                    entries[next.Owner] = next;
                }
                else entries.Remove(change.Owner);
            }
            return new(1, [.. entries.Values]);
        }, token, editConfig);
}

internal sealed class ExternalPluginCheckStore(string globalRoot)
{
    private readonly FilePathLocks _locks = new();

    // One small file per owner/ID, outside the durable store. No URLs or Git errors are stored.
    private ExternalPluginFile<PluginCheckRecord> FileOf(PluginInstallation owner)
        => new(Path.Combine(globalRoot, "cache", "plugins", "checks", owner.Fingerprint() + ".json"),
            _locks, ExternalPluginJson.Default.PluginCheckRecord, static record => record.IsValid());

    internal PluginCheckRecord? Read(ExternalPluginApproval approval)
    {
        try
        {
            var row = FileOf(approval.Owner).Read();
            return row?.Fingerprint == approval.Fingerprint() ? row : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal Task SaveAsync(PluginInstallation owner, PluginCheckRecord result, CancellationToken token)
        => FileOf(owner).ChangeAsync(current => current is not null && current.StartedAt >= result.StartedAt ? null : result, token);
}

internal sealed class ExternalPluginFile<T>(string path, FilePathLocks locks, JsonTypeInfo<T> type, Func<T, bool> valid) where T : class
{
    private const int MaxBytes = 8 * 1024 * 1024;

    internal T? Read()
    {
        ExternalPluginPaths.Check(path);
        using var stream = StagedFileReplacement.OpenReplacedFile(path);
        if (stream is null) return null;
        if (stream.Length > MaxBytes) throw Damaged();
        try
        {
            var state = JsonSerializer.Deserialize(stream, type);
            return state is not null && valid(state) ? state : throw Damaged();
        }
        catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException)
        {
            throw Damaged();
        }
    }

    internal async Task ChangeAsync(Func<T?, T?> change, CancellationToken token, Action? editConfig = null)
    {
        using var local = await locks.AcquireAsync(path, token).ConfigureAwait(false);
        ExternalPluginPaths.CreateDirectory(Path.GetDirectoryName(path)!);
        ExternalPluginPaths.Check(path + ".lock");
        await using var held = await LockFile.AcquireAsync(path + ".lock", TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        if (change(Read()) is not { } state) return;
        if (!valid(state)) throw Damaged();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, type);
        if (bytes.Length > MaxBytes) throw new ExternalPluginException(ExternalPluginProblem.Limit);
        token.ThrowIfCancellationRequested();
        editConfig?.Invoke();
        // Once the synchronous config edit has succeeded the second write must finish.
        await SafeFile.WriteAllBytesAsync(path, bytes, editConfig is null ? token : CancellationToken.None).ConfigureAwait(false);
    }

    private static ExternalPluginException Damaged() => new(ExternalPluginProblem.InvalidState);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PluginApprovalFile))]
[JsonSerializable(typeof(ExternalPluginBatchEntry[]))]
[JsonSerializable(typeof(PluginCheckRecord))]
internal sealed partial class ExternalPluginJson : JsonSerializerContext;
