using CodeAlta.Artifacts;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Orchestration.Hosting;

/// <summary>
/// Builds and runs the code an artifact carries, with the plugin runtime of the host. The service of artifacts calls it
/// only for code that may run, and gives it what it judged: this host builds a copy of exactly those files, kept in the
/// cache of the user, so that the folder of the artifact gets no build file and what is built is what was judged.
/// </summary>
/// <remarks>
/// The plugin of an artifact brings operations of that artifact and what its page can ask. Whatever else it declares
/// (a command, a tool, a hook, a canvas, a type of artifact) is not registered: opening an artifact changes nothing of
/// what the application or its sessions can do. It gets no service of the application.
/// </remarks>
public sealed class ArtifactPluginHost : IArtifactCodeHost, IAsyncDisposable
{
    private const string VerifiedMark = ".verified";
    private readonly PluginRuntimeManager _runtime;
    private readonly string _stagingRoot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Loaded> _loaded = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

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
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded.TryGetValue(request.Folder, out var loaded))
            {
                if (loaded.Hash == hash) return loaded.Code;
                // Other code than the one that runs: that one stops first.
                _loaded.Remove(request.Folder);
                if (loaded.Plugin is not null) await loaded.Plugin.DisposeAsync().ConfigureAwait(false);
            }

            var stage = Path.Combine(_stagingRoot, Segment(request.Manifest.Id), hash);
            if (Stage(request, stage) is { } notStaged) return Problem("code.changed", notStaged);
            var entry = request.Manifest.Plugin?.Entry is { } named && ArtifactPath.IsUnder(named, ArtifactTrust.PluginFolder) ? named[(ArtifactTrust.PluginFolder.Length + 1)..] : "plugin.cs";
            var plugin = await _runtime.LoadDetachedAsync(stage, ArtifactTrust.PluginFolder, entry, cancellationToken).ConfigureAwait(false);
            var code = plugin.Instance is { } instance
                ? Read(instance)
                : new ArtifactCode([], [], [.. plugin.Problems.Select(static problem => new ArtifactProblem("code.build", problem))]);
            // Kept also when it did not build: the same code is not built again at every call.
            _loaded[request.Folder] = new(hash, plugin.Instance is null ? null : plugin, code);
            return code;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Unload(string folder)
    {
        Loaded? loaded;
        _gate.Wait();
        try
        {
            if (!_loaded.Remove(folder, out loaded)) return;
        }
        finally
        {
            _gate.Release();
        }

        // Stopped behind its caller, which holds the lock of the artifact: no handler of this code is called again.
        if (loaded.Plugin is { } plugin) _ = Task.Run(async () => await plugin.DisposeAsync().ConfigureAwait(false));
    }

    /// <summary>Stops the code of every artifact.</summary>
    /// <returns>A task that ends when all of it is stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        Loaded[] all;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            all = [.. _loaded.Values];
            _loaded.Clear();
        }
        finally
        {
            _gate.Release();
        }

        foreach (var loaded in all)
        {
            if (loaded.Plugin is not null) await loaded.Plugin.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Copies the files a trust covers into the folder that is built, and checks that the copy has the hash that was
    // judged: a file that changed between the judgment and the copy is not built. A copy that was checked before is
    // kept, with what its build left. Returns why the copy is refused, or null.
    private static string? Stage(ArtifactCodeRequest request, string stage)
    {
        if (File.Exists(Path.Combine(stage, VerifiedMark))) return null;
        if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        Directory.CreateDirectory(stage);
        foreach (var file in request.Subject.PluginFiles)
        {
            var target = ArtifactPath.Combine(stage, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(ArtifactPath.Combine(request.Folder, file), target);
        }

        if (ArtifactTrust.Describe(stage, request.Manifest).Hash != request.Subject.Hash)
        {
            Directory.Delete(stage, recursive: true);
            return "The code of the artifact changed while it was being prepared: nothing was built. Run it again.";
        }

        File.WriteAllText(Path.Combine(stage, VerifiedMark), request.Subject.Hash);
        return null;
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

    private sealed record Loaded(string Hash, DetachedPlugin? Plugin, ArtifactCode Code);
}
