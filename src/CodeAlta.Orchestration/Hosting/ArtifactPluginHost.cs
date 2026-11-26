using CodeAlta.Artifacts;
using CodeAlta.Core.IO;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Orchestration.Hosting;

/// <summary>
/// Builds and runs the code an artifact carries, with the plugin runtime of the host. The service of artifacts calls it
/// only for code that may run, and gives it what it judged: this host builds a copy of exactly those files, kept in the
/// cache of the user, so that the folder of the artifact gets no build file and what is built is what was judged.
/// </summary>
/// <remarks>
/// <para>
/// The copy is compared with what was judged every time code is loaded, not only when it is made: a copy whose sources
/// are no longer the judged ones is made again. The cache is the user's, as the record of what they trusted is: this
/// check is against a copy that was damaged, not against whoever can write in the folder of the user. Two CodeAlta of
/// one user share that cache: a lock file beside a copy lets one of them prepare and build it at a time.
/// </para>
/// <para>
/// The plugin of an artifact brings operations of that artifact and what its page can ask. Whatever else it declares
/// (a command, a tool, a hook, a canvas, a type of artifact) is not registered: opening an artifact changes nothing of
/// what the application or its sessions can do. It gets no service of the application.
/// </para>
/// </remarks>
public sealed class ArtifactPluginHost : IArtifactCodeHost, IAsyncDisposable
{
    private readonly PluginRuntimeManager _runtime;
    private readonly string _stagingRoot;
    private static readonly TimeSpan BuildLockTimeout = TimeSpan.FromMinutes(5);
    // One build at a time in this process; what is loaded is read and changed under a lock of its own, which no build holds.
    private readonly SemaphoreSlim _building = new(1, 1);
    private readonly Lock _sync = new();
    // Two folders that differ by the case of their letters only, where the system tells them apart, share what is
    // loaded: it is the same code, since the hash is compared, and whether it runs for a folder is decided before this
    // host is asked.
    private readonly Dictionary<string, Loaded> _loaded = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<Task> _stopping = [];

    /// <summary>
    /// Gets or sets how long code that did not build is not built again. A build that fails for a reason that passes
    /// (a package that cannot be fetched, a locked file) is tried again after it, and code that does not compile is
    /// not built at every call.
    /// </summary>
    internal TimeSpan RetryFailedAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Creates the host.</summary>
    /// <param name="runtime">The plugin runtime of the host, whose build settings the code of an artifact gets.</param>
    /// <param name="globalRoot">The folder of the user (<c>~/.alta</c>): the copies that are built are under its <c>cache/artifact-plugins</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="runtime"/> is null.</exception>
    public ArtifactPluginHost(PluginRuntimeManager runtime, string globalRoot)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrEmpty(globalRoot);
        _runtime = runtime;
        _stagingRoot = Path.Combine(Path.GetFullPath(globalRoot), "cache", "artifact-plugins");
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactCode> LoadAsync(ArtifactCodeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Subject.Hash is not { } hash || !request.Subject.CanBeTrusted) return Problem("code.refused", "The code of this artifact cannot be built: what would be built is not what a trust covers.");
        var source = ArtifactTrust.EntryOf(request.Manifest);
        // Files beside the code without the source that is built: there is nothing to build.
        if (!request.Subject.PluginFiles.Contains(source, StringComparer.Ordinal)) return ArtifactCode.None;
        lock (_sync)
        {
            if (_loaded.TryGetValue(request.Folder, out var known) && IsCurrent(known, hash)) return known.Code;
        }

        await _building.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DetachedPlugin? replaced = null;
            lock (_sync)
            {
                if (_loaded.TryGetValue(request.Folder, out var loaded))
                {
                    if (IsCurrent(loaded, hash)) return loaded.Code;
                    // Other code than the one that runs: that one stops first.
                    _loaded.Remove(request.Folder);
                    replaced = loaded.Plugin;
                }
            }

            if (replaced is not null) await replaced.DisposeAsync().ConfigureAwait(false);
            var code = await BuildAsync(request, hash, source, cancellationToken).ConfigureAwait(false);
            // Kept also when it did not build, for a while: the same code is not built again at every call.
            lock (_sync) _loaded[request.Folder] = new(hash, code.Plugin, code.Code, Environment.TickCount64);
            return code.Code;
        }
        finally
        {
            _building.Release();
        }
    }

    private bool IsCurrent(Loaded loaded, string hash)
        => loaded.Hash == hash && (loaded.Plugin is not null || Environment.TickCount64 - loaded.At < RetryFailedAfter.TotalMilliseconds);

    private async ValueTask<(DetachedPlugin? Plugin, ArtifactCode Code)> BuildAsync(ArtifactCodeRequest request, string hash, string source, CancellationToken cancellationToken)
    {
        if (request.Manifest.Plugin?.MinHostApiVersion is { } asked && Version.TryParse(asked, out var needed) && needed > PluginRuntimeManager.HostApiVersion)
        {
            return (null, Problem("code.hostVersion", $"The code of this artifact needs the plugin API {needed} of CodeAlta, and this one has {PluginRuntimeManager.HostApiVersion}: update CodeAlta."));
        }

        var stage = Path.Combine(_stagingRoot, Segment(request.Manifest.Id), hash);
        Directory.CreateDirectory(Path.GetDirectoryName(stage)!);
        try
        {
            // Another CodeAlta of this user may prepare and build the same copy: one at a time.
            await using var held = await LockFile.AcquireAsync(stage + ".lock", BuildLockTimeout, cancellationToken).ConfigureAwait(false);
            if (Stage(request, stage) is { } notStaged) return (null, Problem("code.changed", notStaged));
            var plugin = await _runtime.LoadDetachedAsync(stage, ArtifactTrust.PluginFolder, source[(ArtifactTrust.PluginFolder.Length + 1)..], cancellationToken).ConfigureAwait(false);
            return plugin.Instance is { } instance
                ? (plugin, Read(instance))
                : (null, new ArtifactCode([], [], [.. plugin.Problems.Select(static problem => new ArtifactProblem("code.build", problem))]));
        }
        catch (TimeoutException)
        {
            return (null, Problem("code.build", "Another CodeAlta has been building the code of this artifact for a long time: run it again later."));
        }
    }

    /// <inheritdoc />
    public void Unload(string folder)
    {
        Loaded? loaded;
        lock (_sync)
        {
            if (!_loaded.Remove(folder, out loaded)) return;
        }

        // Stopped behind its caller, which holds the lock of the artifact: no handler of this code is called again.
        // The host waits for it when it stops itself.
        if (loaded.Plugin is not { } plugin) return;
        var stopping = Task.Run(async () => await plugin.DisposeAsync().ConfigureAwait(false));
        lock (_stopping) _stopping.Add(stopping);
        _ = stopping.ContinueWith(
            ended =>
            {
                lock (_stopping) _stopping.Remove(ended);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Stops the code of every artifact.</summary>
    /// <returns>A task that ends when all of it is stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        Loaded[] all;
        lock (_sync)
        {
            all = [.. _loaded.Values];
            _loaded.Clear();
        }

        foreach (var loaded in all)
        {
            if (loaded.Plugin is not null) await loaded.Plugin.DisposeAsync().ConfigureAwait(false);
        }

        Task[] stopping;
        lock (_stopping) stopping = [.. _stopping];
        // The code that was being stopped when the host stops: it is stopped when this returns.
        await Task.WhenAll(stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // Copies the files a trust covers into the folder that is built, and checks that the copy has the hash that was
    // judged: a file that changed between the judgment and the copy is not built. A copy made before is kept, with
    // what its build left beside it, only as long as its sources are still the judged ones and nothing was added to
    // them. Returns why the copy is refused, or null.
    private static string? Stage(ArtifactCodeRequest request, string stage)
    {
        if (Directory.Exists(Path.Combine(stage, ArtifactTrust.PluginFolder)) && IsWhatWasJudged(request, stage)) return null;
        if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        Directory.CreateDirectory(stage);
        foreach (var file in request.Subject.PluginFiles)
        {
            var target = ArtifactPath.Combine(stage, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(ArtifactPath.Combine(request.Folder, file), target);
        }

        if (IsWhatWasJudged(request, stage)) return null;
        Directory.Delete(stage, recursive: true);
        return "The code of the artifact changed while it was being prepared: nothing was built. Run it again.";
    }

    // Whether the sources of a copy are exactly the judged ones: the same hash, and no file beside them a build could read.
    private static bool IsWhatWasJudged(ArtifactCodeRequest request, string stage)
    {
        try
        {
            var staged = ArtifactTrust.Describe(stage, request.Manifest);
            return staged.CanBeTrusted && staged.Hash == request.Subject.Hash;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // What an artifact may bring of its plugin, each checked; and what it declares beside, which is named and left.
    internal static ArtifactCode Read(PluginBase plugin)
    {
        var diagnostics = new List<ArtifactProblem>();
        var operations = new List<ArtifactOperation>();
        var handlers = new List<ArtifactPageHandler>();
        Collect(plugin.GetArtifactOperations, "operation", static operation => (operation.Name, operation.Validate()), operations);
        Collect(plugin.GetArtifactPageHandlers, "handler of a page", static handler => (handler.Name, handler.Validate()), handlers);
        Ignored(plugin.GetCommands, "commands");
        Ignored(plugin.GetAgentTools, "agent tools");
        Ignored(plugin.GetAltaCommands, "commands of `alta`");
        Ignored(plugin.GetCanvases, "canvases");
        Ignored(plugin.GetModelProviders, "model providers");
        Ignored(plugin.GetCredentialProviders, "credential providers");
        Ignored(plugin.GetArtifactTypes, "types of artifact");
        Ignored(plugin.GetArtifactStores, "stores of artifacts");
        Ignored(plugin.GetArtifactExporters, "export formats");
        Ignored(plugin.GetSettings, "settings");
        return new(operations, handlers, diagnostics);

        void Collect<T>(Func<IEnumerable<T>> get, string kind, Func<T, (string Name, string? Problem)> check, List<T> kept)
        {
            try
            {
                foreach (var item in get() ?? [])
                {
                    var (name, problem) = check(item);
                    if (problem is not null) diagnostics.Add(new("code.invalid", $"The {kind} `{name}` {problem}: it is left out."));
                    else if (kept.Any(other => check(other).Name == name)) diagnostics.Add(new("code.duplicate", $"The {kind} `{name}` is declared twice: the first one is kept."));
                    else kept.Add(item);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                diagnostics.Add(new("code.failed", $"The code of the artifact failed while it declared its {kind}s: {exception.GetBaseException().Message}"));
            }
        }

        void Ignored<T>(Func<IEnumerable<T>> get, string kind)
        {
            try
            {
                if ((get() ?? []).Any()) diagnostics.Add(new("code.ignored", $"The code of the artifact declares {kind}: an artifact brings operations and handlers of its page only, and they are left out."));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // What is left out anyway is not a failure of the artifact.
            }
        }
    }

    private static ArtifactCode Problem(string code, string message) => new([], [], [new(code, message)]);

    // The id of an artifact as the name of a folder: an id that is not one names a folder all the same.
    private static string Segment(string? id)
        => id is { Length: > 0 and <= 64 } && id.All(static character => char.IsAsciiLetterOrDigit(character) || character == '-') ? id : "artifact";

    private sealed record Loaded(string Hash, DetachedPlugin? Plugin, ArtifactCode Code, long At);
}
