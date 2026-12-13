using System.Text;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins;

// Called inside the runtime change gate. Never acquire an installation lock under the
// state writer, or hold either across Git, presence confirmation or activation callbacks.
internal sealed class ExternalPluginPublication : IDisposable
{
    private readonly List<FileStream> _locks = [];

    internal async Task AcquireAsync(IEnumerable<PluginInstallation> owners, CancellationToken token)
    {
        foreach (var owner in owners.Distinct().OrderBy(o => o.Root, StringComparer.Ordinal).ThenBy(o => o.Scope).ThenBy(o => o.Id, StringComparer.Ordinal))
        {
            var path = Path.Combine(ExternalPluginGenerations.Store(owner.Profile), "locks", owner.Fingerprint() + ".lock");
            ExternalPluginPaths.CreateDirectory(Path.GetDirectoryName(path)!);
            ExternalPluginPaths.Check(path);
            _locks.Add(await LockFile.AcquireAsync(path, TimeSpan.FromSeconds(30), token).ConfigureAwait(false));
        }
    }

    public void Dispose()
    {
        foreach (var held in _locks) held.Dispose();
    }

    // A crash between files must not let restoring a previous config resurrect an old
    // approval. Fence the old generation before writing. A matching new generation proves
    // the state write completed, even if a process died before removing the fence.
    private static string Fence(PluginInstallation owner)
        => Path.Combine(ExternalPluginGenerations.Store(owner.Profile), "locks", owner.Fingerprint() + ".pending");

    internal static bool Interrupted(PluginInstallation owner, ExternalPluginApproval? current)
    {
        var path = Fence(owner);
        ExternalPluginPaths.Check(path);
        using var file = StagedFileReplacement.OpenReplacedFile(path);
        if (file is null) return false;
        if (file.Length > 32) return true;
        using var reader = new StreamReader(file);
        return reader.ReadToEnd() != (current?.Generation ?? "removed");
    }

    internal bool ConfigPublished { get; private set; }

    internal async Task ReplaceAsync(ExternalPluginApprovalStore state, IReadOnlyList<PluginApprovalChange> changes,
        Action validate, Func<bool>? edit, Action? afterConfig, CancellationToken token)
    {
        var fences = new List<string>();
        var completed = false;
        try
        {
            await state.ReplaceAsync(changes, token, () =>
            {
                validate();
                token.ThrowIfCancellationRequested();
                if (edit is null) return;
                foreach (var change in changes)
                {
                    var path = Fence(change.Owner);
                    ExternalPluginPaths.Check(path);
                    if (!File.Exists(path)) fences.Add(path);
                    SafeFile.WriteAllBytes(path, Encoding.ASCII.GetBytes(change.Replacement?.Generation ?? "removed"));
                }
                token.ThrowIfCancellationRequested();
                ConfigPublished = edit();
                if (ConfigPublished) afterConfig?.Invoke();
            }).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            if (completed || !ConfigPublished)
            {
                foreach (var path in completed ? changes.Select(change => Fence(change.Owner)) : fences)
                {
                    try { File.Delete(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }
}
