using System.Runtime.CompilerServices;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Plugins;

/// <summary>
/// A source plugin that was built and loaded apart from the plugins of the application: it has an instance, and
/// nothing it contributes is registered anywhere. Its owner reads what it wants of it, and disposes it to stop it and
/// unload its code.
/// </summary>
public sealed class DetachedPlugin : IAsyncDisposable
{
    private PluginBase? _instance;
    private PluginRuntimeContext? _context;
    private PluginAssemblyLoadContext? _loadContext;
    private CancellationTokenSource? _lifetime;

    internal DetachedPlugin(PluginBase? instance, PluginRuntimeContext? context, PluginAssemblyLoadContext? loadContext, CancellationTokenSource? lifetime, IReadOnlyList<string> problems)
    {
        (_instance, _context, _loadContext, _lifetime, Problems) = (instance, context, loadContext, lifetime, problems);
    }

    /// <summary>Gets the plugin; null when it could not be built or loaded, and after it was disposed.</summary>
    public PluginBase? Instance => _instance;

    /// <summary>Gets why the plugin could not be built or loaded; empty when it was.</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>Gets a value indicating whether the code of the plugin was unloaded when it was disposed.</summary>
    public bool Unloaded { get; private set; }

    /// <summary>Stops the plugin and unloads its code.</summary>
    /// <returns>A task that ends when the plugin is stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _instance, null) is { } instance)
        {
            try
            {
                await instance.OnDeactivatingAsync(CancellationToken.None).ConfigureAwait(false);
                await instance.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A plugin that fails as it stops is stopped all the same.
            }
        }

        Interlocked.Exchange(ref _context, null)?.Invalidate();
        if (Interlocked.Exchange(ref _lifetime, null) is { } lifetime)
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            lifetime.Dispose();
        }

        // The frame that waits for the collection holds no reference to the context it waits for.
        if (Detach() is { } weak) Unloaded = PluginAssemblyLoader.VerifyUnload(weak);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference? Detach()
        => Interlocked.Exchange(ref _loadContext, null) is { } loadContext ? PluginAssemblyLoader.CreateUnloadWeakReference(loadContext) : null;
}

public sealed partial class PluginRuntimeManager
{
    /// <summary>Gets the version of the API this application gives its plugins.</summary>
    public static Version HostApiVersion { get; } = Version.Parse(PluginAuthoringPolicy.HostApiVersion);

    /// <summary>
    /// Builds one source plugin from a folder its caller prepared, loads it in a context of its own and creates its
    /// instance, with the build settings the plugins of this application get. Nothing the plugin contributes is
    /// registered: its caller reads what it wants of the instance. The plugin gets no service of the application.
    /// </summary>
    /// <param name="rootPath">
    /// The folder that holds the package folder. The build files of CodeAlta are written in it: it is a folder of the
    /// caller, used for this alone.
    /// </param>
    /// <param name="packageId">The name of the package folder under <paramref name="rootPath"/>.</param>
    /// <param name="entryFile">The source to build, as a path relative to the package folder, such as <c>plugin.cs</c>.</param>
    /// <param name="cancellationToken">A token to cancel the build.</param>
    /// <returns>The plugin, or why it could not be built or loaded. Its owner disposes it.</returns>
    /// <exception cref="OperationCanceledException">The build or the start of the plugin was canceled.</exception>
    /// <remarks>
    /// It starts <c>dotnet</c>. Whoever calls it has decided that the source may be built and run: this method checks
    /// only that plugins are not turned off for this run.
    /// </remarks>
    public async ValueTask<DetachedPlugin> LoadDetachedAsync(string rootPath, string packageId, string entryFile, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        ArgumentException.ThrowIfNullOrEmpty(entryFile);
        PluginRuntimeManagerOptions? options;
        PluginHostInfo? hostInfo;
        lock (_lock)
        {
            options = _options;
            hostInfo = _hostInfo;
        }

        if (options is null || hostInfo is null) return Failed("The plugins of this run of CodeAlta were not started.");
        if (options.SafeMode) return Failed("Plugins are turned off for this run of CodeAlta.");

        var root = new PluginRoot { RootPath = Path.GetFullPath(rootPath), Scope = PluginScope.Global };
        var generation = await new PluginRootBuildFileGenerator().GenerateAsync(root, CreateBuildFileOptions(options), cancellationToken).ConfigureAwait(false);
        if (!generation.Succeeded) return Failed([.. generation.Diagnostics.Select(static diagnostic => diagnostic.Message)]);
        var directory = Path.Combine(root.RootPath, packageId);
        var package = new SourcePluginPackage { PackageId = packageId, Root = root, PackageDirectory = directory, EntryFilePath = Path.Combine(directory, entryFile) };
        var manifests = new PluginBuildManifestStore(Path.Combine(options.GlobalRoot, "cache"), ResolveCodeAltaBuildIdentity(), ResolveSdkIdentity());
        var build = await new PluginBuildService(manifests).BuildAsync(new PluginBuildRequest { Package = package }, cancellationToken).ConfigureAwait(false);
        if (!build.Succeeded || build.OutputAssemblyPath is null)
        {
            string[] reasons = [.. build.Diagnostics.Where(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Error).Select(static diagnostic => diagnostic.File is null
                    ? diagnostic.Message
                    : $"{Path.GetFileName(diagnostic.File)}({diagnostic.LineNumber}): {diagnostic.Message}")
                .Concat(build.RuntimeDiagnostics.Select(static diagnostic => diagnostic.Message)).Take(20)];
            return Failed(reasons.Length > 0 ? reasons : ["The source did not build."]);
        }

        var load = new PluginAssemblyLoader(options.AuthoringProfile).Load(build);
        if (!load.Succeeded || load.Assembly is null || load.LoadContext is null) return Failed([.. load.Diagnostics.Select(static diagnostic => diagnostic.Message).DefaultIfEmpty("The built source could not be loaded.")]);
        var discovered = new PluginTypeDiscoveryService().DiscoverWithDiagnostics(load.Assembly, directory).Plugins;
        if (discovered.Count != 1)
        {
            PluginAssemblyLoader.UnloadAndVerify(load.LoadContext);
            return Failed(discovered.Count == 0 ? "The source declares no plugin: a public class that derives from PluginBase." : "The source declares several plugins: one is expected.");
        }

        var lifetime = new CancellationTokenSource();
        var logger = LogManager.GetLogger($"CodeAlta.Plugin.{discovered[0].Descriptor.RuntimeKey}");
        var context = new PluginRuntimeContext
        {
            Plugin = discovered[0].Descriptor,
            Host = hostInfo,
            Logger = logger,
            Services = new NoopPluginServices(logger),
            PackageDirectory = directory,
            LifetimeCancellationToken = lifetime.Token,
        };
        PluginBase? instance = null;
        try
        {
            instance = (PluginBase)Activator.CreateInstance(discovered[0].Type)!;
            instance.AttachRuntimeContext(context);
            await instance.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return new DetachedPlugin(instance, context, load.LoadContext, lifetime, []);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // What it started before it failed is stopped with it.
            await new DetachedPlugin(instance, context, load.LoadContext, lifetime, []).DisposeAsync().ConfigureAwait(false);
            // A start that its caller stopped is not a plugin that cannot start.
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            return Failed($"The plugin could not be started: {exception.GetBaseException().Message}");
        }

        static DetachedPlugin Failed(params string[] problems) => new(null, null, null, null, problems);
    }
}
