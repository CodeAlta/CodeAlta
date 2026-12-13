using System.Text.Json.Serialization;
using CodeAlta.Catalog;

namespace CodeAlta.Plugins;

internal enum PluginUpdateStatus
{
    Invalid, ApprovalRequired, UpdateConfigured, Missing, Modified, Pinned, Current, UnchangedPath,
    Available, ReviewRequired, MissingRef, MissingPath, InvalidPackage, Incomplete,
}

internal enum PluginUpdateWarning { None, MovedTag, MissingTag, DefaultChanged }

internal sealed record PluginCheckResult(PluginUpdateStatus Status, string? Target = null, string? Tag = null,
    string? DefaultBranch = null, PluginUpdateWarning Warning = PluginUpdateWarning.None,
    PluginHistory History = PluginHistory.Unknown, PluginFileDelta? Delta = null, ExternalPluginProblem Error = ExternalPluginProblem.None)
{
    [JsonIgnore]
    internal bool BulkEligible => Status == PluginUpdateStatus.Available && Target is not null
        && Warning == PluginUpdateWarning.None && History == PluginHistory.FastForward && Error == ExternalPluginProblem.None;
}

internal sealed record PluginCheckRecord(int SchemaVersion, string Fingerprint, DateTimeOffset StartedAt,
    DateTimeOffset CheckedAt, PluginCheckResult Result)
{
    internal bool IsValid()
    {
        if (SchemaVersion != 1 || !ExternalPluginApproval.Hash(Fingerprint) || StartedAt == default || CheckedAt < StartedAt
            || !Enum.IsDefined(Result.Status) || !Enum.IsDefined(Result.Warning) || !Enum.IsDefined(Result.History)
            || !Enum.IsDefined(Result.Error) || Result.Target is not null && !PluginGitRefs.IsId(Result.Target)) return false;
        if (Result.Tag is not null || Result.DefaultBranch is not null)
            _ = new PluginSourceSpec("https://host/repo", branch: Result.DefaultBranch, tag: Result.Tag);
        return Result.Delta is not { } delta || delta is { Added: >= 0 and <= 512, Removed: >= 0 and <= 512, Changed: >= 0 and <= 512 }
            && delta.Paths.Length <= 32 && delta.Paths.All(path => path is { Length: > 0 and <= 4096 }
                && path.Split('/').All(PluginSourceSpec.IsPortableName));
    }
}
