using System.Collections.Frozen;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Search;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Hosting;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using NeoAstra;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

internal sealed class DesktopApplication(DesktopLaunchOptions options, DesktopLogCapture? logCapture, DesktopIntegration.DesktopEntryChange? preAppliedEntry)
{
    private CodeAltaSingleInstanceGuard? _lease;
    private Task<CodeAltaHost>? _hostCreation;
    // The line of the start-up screen: a start that fails after the window is shown says it there.
    private DesktopStartupStatus? _startupStatus;
    // The skills used most in the last days, for the prompts and for search: one ranking per day, kept by each session.
    private DesktopSkillUsage? _skillUsage;
    // The reading of the policy of the organizations of the Copilot accounts, which the host started and disposes.
    private CopilotManagedPolicySource? _copilotPolicies;
    // The models that find names in the documents of secure projects: the Pseudonymizer plugin and the window share them.
    private CodeAlta.Plugin.Pseudonymizer.PseudonymizerModelStore? _pseudonymizerModels;
    private Task? _hostDisposal;
    private Task? _closeFlow;
    private bool _nativeConfirmed;
    // Whether the window was shown: a failure before it is the user's to read, wherever the start came from.
    private bool _windowShown;
    private readonly List<Task> _diagnosticWaits = [];
    internal int ExitCode { get; private set; } = 1;

    internal static int Run(DesktopLaunchOptions options, string[] args, DesktopIntegration.DesktopEntryChange? preAppliedEntry)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(args);
        // A profile in use is a running CodeAlta, possibly with its window closed. This start asks it to show
        // its window and ends there, before touching anything the running one holds (its log file, say).
        if (ProfileInUse(options)) return ActivateRunningInstance(options);
        if (options.ExitRunning) return 0; // None is running: there is nothing to exit.
        // A start from a terminal gives the prompt back: the application runs in a process of its own.
        // A bundle re-exec through its fallback script now looks like the terminal tool, but keeps its PID.
        if (preAppliedEntry is null && DesktopTerminalStart.TryHandOver(options, Console.Error) is { } handedOver) return handedOver;
        // On macOS, rewriting CodeAlta.app while this process runs from its executable unlinks the live binary,
        // breaking proc_pidpath and SecCode lookups (such as 1Password CLI integration). Refresh the bundle
        // before initializing logging, locks or UI, and re-exec the new binary in place when it changed.
        preAppliedEntry ??= RefreshMacBundleBeforeStart(options, args);
        // The proxy of [network.proxy] before any HTTP client sends, and in the environment of every program started.
        options = options with { Network = CodeAltaNetwork.Start(options.CatalogRoot) };
        // The traces of the runs go to the OpenTelemetry collector the environment names, if any: the end sends the last ones.
        using var telemetry = CodeAltaTelemetry.StartFromEnvironment("alta");
        return RunWithCapture(options, (launch, capture) => RunOwned(launch, capture, preAppliedEntry));
    }

    private static DesktopIntegration.DesktopEntryChange? RefreshMacBundleBeforeStart(DesktopLaunchOptions options, string[] args)
    {
        if (!OperatingSystem.IsMacOS() || options.Developer || options.Owned.Home is not null) return null;
        var target = DesktopIntegration.EntryPath();
        if (!DesktopMacBundle.IsRunningFromBundle(Environment.ProcessPath, target)) return null;
        var change = DesktopIntegration.Ensure(options.IntegrationRoot ?? options.DataRoot, DesktopCommandLine.Version);
        var livePath = change.Written || change.Contended ? null : DesktopMacBundle.LiveProcessPath(Environment.ProcessId);
        if (DesktopMacBundle.NeedsReexec(change, livePath, target!, File.Exists(DesktopMacBundle.ExecutablePath(target!))))
            DesktopMacBundle.Reexec(target!, args, change.IconChanged);
        return change;
    }

    /// <summary>What the start-up screen says when the start failed: the reason, and where the log is.</summary>
    internal static string StartFailure(Exception failure, string logs)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var reason = (failure is AggregateException { InnerException: { } inner } ? inner : failure).Message.ReplaceLineEndings(" ").Trim();
        return $"CodeAlta could not start: {reason} The log is in {logs}.";
    }

    private static string LockPath(DesktopLaunchOptions options) => Path.Combine(options.StateRoot ?? options.CatalogRoot, "alta.lock");

    // What an alta command that failed said: the message of its first error record, else its first line.
    private static string FirstLine(string output)
    {
        var line = output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "The prompt was not sent.";
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(line);
            if (document.RootElement.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } text) line = text;
        }
        catch (System.Text.Json.JsonException)
        {
            // Not a record: the line as it is.
        }

        return line.Length <= 300 ? line : line[..300];
    }

    private static bool ProfileInUse(DesktopLaunchOptions options)
    {
        try
        {
            using var probe = CodeAltaSingleInstanceGuard.Acquire(LockPath(options));
            return false;
        }
        catch (CodeAltaAlreadyRunningException) { return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; } // The start itself reports it.
    }

    // Initialize before any host/provider acquisition. A failed/unconfirmed lifetime can still
    // own callbacks, so leave its logger available until process exit rather than breaking them.
    internal static int Run(DesktopLaunchOptions options, Func<DesktopLaunchOptions, int> run)
        => RunWithCapture(options, (launch, _) => run(launch));

    private static int RunWithCapture(DesktopLaunchOptions options, Func<DesktopLaunchOptions, DesktopLogCapture?, int> run)
    {
        // The secrets of the machine never land in the log: their values are masked in its file and its rows.
        var masker = new CodeAlta.Agent.Runtime.AgentSecretMasker(new CodeAlta.Catalog.Secrets.LocalSecretStore(options.CatalogRoot).GetSecretValues);
        var capture = DesktopLogging.Initialize(options.DataRoot, LoggingSettingsOf(options), masker, out var flushPending);
        var result = 1;
        try
        {
            result = run(options, capture);
            if (result != 0)
                DesktopLogging.ReportFailure(null, $"Desktop startup or native lifetime ended with exit code {result}; termination is not confirmed.");
            return result;
        }
        catch (Exception failure)
        {
            DesktopLogging.ReportFailure(failure, "Desktop startup or native lifetime failed");
            throw;
        }
        finally
        {
            if (capture is not null && result == 0) LogManager.Shutdown();
            else flushPending?.Invoke(); // Persist failures without invalidating retained callbacks' loggers.
        }
    }

    // The levels of the features of the log, from the configuration of the user, before the host reads it.
    private static Func<CodeAlta.Catalog.Logging.LoggingSettings> LoggingSettingsOf(DesktopLaunchOptions options)
        => () => new CodeAltaConfigStore(new CatalogOptions
        {
            GlobalRoot = options.CatalogRoot,
            StateRoot = options.StateRoot ?? options.CatalogRoot,
        }).LoadGlobalLoggingSettings();

    /// <summary>The start-up screen: the document the view shows while the host starts.</summary>
    internal static Uri StartupDocument { get; } = new("app://codealta/splash.html");

    /// <summary>The application's page.</summary>
    internal static Uri ApplicationDocument { get; } = new("app://codealta/index.html");

    internal static bool IsApplicationDocument(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == "app" && uri.Host == "codealta" && uri.Port == -1 &&
        string.IsNullOrEmpty(uri.UserInfo) && uri.AbsolutePath is "/index.html" or "/splash.html" && string.IsNullOrEmpty(uri.Query);

    /// <summary>
    /// Allows a navigation of the window to a document of the application, and a navigation of a frame to a document
    /// of an artifact under the token of an open view; cancels every other.
    /// </summary>
    /// <remarks>
    /// The view does not ask about its history: <see cref="DesktopWindowChrome.ViewOptions"/> turns history
    /// navigation off, so the back button of a mouse never brings the start-up screen again.
    /// </remarks>
    /// <param name="request">The navigation the view asks for.</param>
    internal static NeoNavigationDecision DecideNavigation(NeoNavigationRequest request) => DecideNavigation(request, null);

    /// <summary>Decides a navigation as <see cref="DecideNavigation(NeoNavigationRequest)"/> does, with the views of artifacts the window shows.</summary>
    /// <param name="request">The navigation the view asks for.</param>
    /// <param name="artifacts">The views of artifacts; null for none.</param>
    internal static NeoNavigationDecision DecideNavigation(NeoNavigationRequest request, Artifacts.DesktopArtifactViews? artifacts)
        => DecideNavigation(request, artifacts, null);

    /// <summary>Decides a navigation as <see cref="DecideNavigation(NeoNavigationRequest)"/> does, with the views of artifacts and MCP Apps the window shows.</summary>
    /// <param name="request">The navigation the view asks for.</param>
    /// <param name="artifacts">The views of artifacts; null for none.</param>
    /// <param name="mcpApps">The views of MCP Apps; null for none.</param>
    /// <remarks>
    /// A frame that shows an artifact or an MCP App loads its open view document (and, for an artifact, goes from one
    /// document of the artifact to another under the token of its view). The window itself never goes to a frame view,
    /// and a frame goes nowhere else.
    /// </remarks>
    internal static NeoNavigationDecision DecideNavigation(NeoNavigationRequest request, Artifacts.DesktopArtifactViews? artifacts, DesktopMcpAppViews? mcpApps)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IsMainFrame && IsApplicationDocument(request.Uri)) return NeoNavigationDecision.Allow;
        if (artifacts?.IsOfOpenView(request.Uri) != true && mcpApps?.IsOfOpenView(request.Uri) != true) return NeoNavigationDecision.Cancel;

        // WebKitGTK identifies the frame only when the response arrives. Let NeoAstra enforce the
        // subframe restriction then, so a view can load without ever replacing the application.
        if (!request.IsMainFrameKnown) return NeoNavigationDecision.AllowSubframe;
        return request.IsMainFrame ? NeoNavigationDecision.Cancel : NeoNavigationDecision.Allow;
    }

    /// <summary>
    /// Allows the microphone, for this request only, to a document of the application while speech to prompt is
    /// turned on, and the list of the installed fonts, which Settings → Appearance → Fonts offers for the code
    /// font, to a document of the application, and the reading of the clipboard, which the Paste of the editors'
    /// context menu needs (Ctrl+V needs none), and clipboard writes to a document of the application; denies every other permission.
    /// Nothing is kept in the profile of the view, so turning the feature off is enough to close the microphone.
    /// </summary>
    /// <param name="request">The permission the view asks for.</param>
    /// <param name="microphoneAllowed">Whether speech to prompt is turned on.</param>
    internal static NeoPermissionDecision DecidePermission(NeoPermissionRequest request, bool microphoneAllowed)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Every view says who asks (NeoAstra 1.4.0): a request without an origin is not one of the application.
        var own = request.Origin is { IsAbsoluteUri: true, Scheme: "app", Host: "codealta" };
        var allowed = request.Kind switch
        {
            NeoPermissionKind.Microphone => microphoneAllowed,
            NeoPermissionKind.LocalFonts => true,
            NeoPermissionKind.ClipboardRead => true,
            NeoPermissionKind.ClipboardWrite => true,
            _ => false,
        };
        return own && allowed ? NeoPermissionDecision.AllowOnce : NeoPermissionDecision.DenyOnce;
    }

    /// <summary>
    /// The identity under which running instances are found: one per profile, so the developer instance and
    /// an instance on explicit roots are never mistaken for the normal one.
    /// </summary>
    internal static string InstanceId(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var root = Path.GetFullPath(options.StateRoot ?? options.CatalogRoot);
        if (OperatingSystem.IsWindows()) root = root.ToUpperInvariant();
        return "org.codealta.desktop." + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(root)))[..24];
    }

    // The running instance listens for the next ones. Without this endpoint the application still runs; a
    // second start then only finds the profile in use.
    private static async ValueTask<IAsyncDisposable?> AcquireInstanceAsync(NeoApplication application, DesktopLaunchOptions options)
    {
        try
        {
            return await NeoSingleInstance.AcquireAsync(application, new NeoSingleInstanceOptions { ApplicationId = InstanceId(options) },
                new NeoLaunchEvent(NeoLaunchReason.SecondInstance));
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            LogManager.GetLogger("CodeAlta.Desktop").Warn($"Second starts cannot reach this instance: {exception.Message}");
            return null;
        }
    }

    internal static NeoApplicationOptions ApplicationOptions(DesktopLaunchOptions options) => new()
    {
        ApplicationName = "CodeAlta",
        ShutdownMode = NeoApplicationShutdownMode.Explicit,
        // The CLI has already consumed these arguments. NeoAstra's default Initial event re-parses them
        // as bounded single-line strings and its automation scan would treat prompt text as a switch.
        QueueInitialLaunchEvent = false,
        Automated = options.Automated || DesktopCommandLine.IsAutomated(Environment.GetEnvironmentVariable("NEOASTRA_AUTOMATED")),
    };

    // How long a bare start on macOS waits for the URL the system may deliver to it once it is ready.
    private static readonly TimeSpan OpenedUrlPatience = TimeSpan.FromSeconds(1);

    /// <summary>Asks the running CodeAlta to show its window and handle this start.</summary>
    private static int ActivateRunningInstance(DesktopLaunchOptions options)
    {
        var routed = false;
        var result = NeoApplication.Run(ApplicationOptions(options), async application =>
        {
            NeoSingleInstance? instance = null;
            var forwarding = false;
            try
            {
                // Routing happens inside the acquisition: this process is not the first one.
                // The running one exits, handles a deep link / CLI prompt, or adds the folders of this start as projects.
                string[]? arguments = options.ExitRunning ? [DesktopCommandLine.ExitOption]
                    : options.DeepLinkUrl is { } deepUrl ? DesktopDeepLinkIpc.FormatArguments(new DesktopDeepLinkLaunchPayload(DesktopDeepLinkLaunchPayload.KindDeepLink, Url: deepUrl))
                    : options.Prompt is { } promptText ? DesktopDeepLinkIpc.FormatArguments(new DesktopDeepLinkLaunchPayload(DesktopDeepLinkLaunchPayload.KindCliPrompt, Folders: [.. options.Projects], Spaces: [.. options.Spaces], Prompt: promptText))
                    : options.Projects.Count > 0 ? DesktopProjectOpening.Arguments(options.Projects, options.Spaces) : null;
                instance = await NeoSingleInstance.AcquireAsync(application, new NeoSingleInstanceOptions { ApplicationId = InstanceId(options) },
                    new NeoLaunchEvent(NeoLaunchReason.SecondInstance, arguments));
                routed = !instance.IsPrimary;
                // On macOS a codealta:// link opened while the running CodeAlta was started outside its bundle (from a
                // terminal) starts the bundle, that is this process, and gives it the URL as an OpenUrls event once this
                // application is ready, after this start-up: such a bare start stays a moment to pass the URL on.
                forwarding = routed && arguments is null && OperatingSystem.IsMacOS();
                if (forwarding) ForwardOpenedUrls(application, instance);
            }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
            {
                Console.Error.WriteLine($"The running CodeAlta could not be reached: {exception.Message}");
            }
            finally
            {
                if (!forwarding)
                {
                    if (instance is not null) await instance.DisposeAsync();
                    application.ForceShutdown();
                }
            }
        });
        if (!routed) Console.Error.WriteLine("CodeAlta is already running with this profile.");
        return result == 0 && routed ? 0 : 1;
    }

    // Passes the URLs the system delivers to this start on to the running CodeAlta, then ends this start: once
    // they came, or after OpenedUrlPatience when none does. NeoAstra delivers launch events only to a ready
    // application, so the wait begins once the start-up callback has returned.
    private static void ForwardOpenedUrls(NeoApplication application, NeoSingleInstance instance)
    {
        var forwarded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        application.LaunchReceived += async launch =>
        {
            if (launch.Reason != NeoLaunchReason.OpenUrls) return;
            foreach (var uri in launch.Urls.Take(4))
            {
                try
                {
                    var payload = new DesktopDeepLinkLaunchPayload(DesktopDeepLinkLaunchPayload.KindDeepLink, Url: uri.OriginalString);
                    await instance.RouteAsync(new NeoLaunchEvent(NeoLaunchReason.SecondInstance, DesktopDeepLinkIpc.FormatArguments(payload))).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException or UnauthorizedAccessException or ArgumentException or ObjectDisposedException)
                {
                    Console.Error.WriteLine($"The codealta:// link could not be passed to the running CodeAlta: {exception.Message}");
                }
            }
            forwarded.TrySetResult();
        };
        _ = Task.Run(async () =>
        {
            await Task.WhenAny(forwarded.Task, Task.Delay(OpenedUrlPatience)).ConfigureAwait(false);
            try { await instance.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { /* The pipe to the running one is closed either way. */ }
            application.ForceShutdown();
        });
    }

    private static int RunOwned(DesktopLaunchOptions options, DesktopLogCapture? capture, DesktopIntegration.DesktopEntryChange? preAppliedEntry)
    {
        DesktopThreadPool.Configure();
        var desktop = new DesktopApplication(options, capture, preAppliedEntry);
        try
        {
            // Only the normal instance is the installed application; the developer instance and one on explicit
            // roots stay apart from it in the taskbar and leave the desktop's entry alone.
            var installed = !options.Developer && options.Owned.Home is null;
            DesktopIntegration.IdentifyProcess(developer: !installed);
            try { desktop._lease = CodeAltaSingleInstanceGuard.Acquire(LockPath(options)); }
            catch (CodeAltaAlreadyRunningException) { return ActivateRunningInstance(options); } // Another start won the profile meanwhile.

            Directory.CreateDirectory(options.DataRoot);
            WarnOfSandbox(options);
            if (options.Network is { } network)
            {
                var logger = LogManager.GetLogger("CodeAlta.Desktop");
                if (network.Error is { } networkError) logger.Warn(networkError);
                logger.Info($"Network proxy: {CodeAlta.Catalog.Network.ProxySettings.NameOf(network.Proxy.Settings.Mode)}{(network.Sandboxed ? " (sandboxed)" : "")}");
            }
            var result = NeoApplication.Run(ApplicationOptions(options), desktop.RunOwnedAsync);
            // A native loop ending externally is NOT evidence that host work terminated.
            if (CanReleaseOwnedLease(desktop._hostCreation, desktop._hostDisposal, desktop._nativeConfirmed)) desktop._lease.Dispose();
            else Console.Error.WriteLine("Owned shutdown unconfirmed; the application did not release its lease.");
            return result == 0 ? desktop.ExitCode : result;
        }
        catch (Exception failure)
        {
            DesktopLogging.ReportFailure(failure, "Owned desktop startup or native lifetime failed; termination is not confirmed.");
            DesktopStartupFailure.Report(options, failure);
            return 1;
        }
        finally { GC.KeepAlive(desktop); } // Strong owner/lease lifetime across the synchronous native loop.
    }

    // WebKitGTK aborts the process when its sandbox cannot start, which no code catches: what is known of it is said
    // before. A start that waits in a terminal explains it once the application ended; others write it here.
    private static void WarnOfSandbox(DesktopLaunchOptions options)
    {
        if (!DesktopStartupFailure.SandboxRestricted()) return;
        var guidance = DesktopStartupFailure.SandboxGuidance(Environment.ProcessPath ?? "alta");
        LogManager.GetLogger("CodeAlta.Desktop").Warn($"Unprivileged user namespaces are restricted for this process: the window may not open.{Environment.NewLine}{guidance}");
        if (options.StartToken is null) Console.Error.WriteLine($"warning: if the window does not open, this is why.{Environment.NewLine}{guidance}");
    }

    /// <summary>
    /// Additional browser arguments for the main Windows WebView2 UI environment.
    /// Edge WebView2's OneAuth WAM integration otherwise runs ~1,600 background account-tracking tasks across every
    /// browser ThreadPool worker for several seconds during startup, starving navigation and font IPCs. CodeAlta's
    /// main UI WebView serves local <c>app://codealta</c> documents and does not use Edge browser account SSO.
    /// </summary>
    internal static string? WindowsWebViewBrowserArguments(string? environmentOverride)
        => string.IsNullOrWhiteSpace(environmentOverride)
            ? "--enable-features=msLazyLoadOneAuthInWebView --disable-features=msForceOneAuthWAM,msOneAuthWAM,msLoadOneAuthInBackground"
            : null;

    /// <summary>
    /// Whether no model provider is enabled, which is how a new profile starts: the page then opens the
    /// provider settings, as the terminal application does. A configuration that cannot be read asks nothing.
    /// </summary>
    internal static bool NeedsProviderSetup(CodeAltaConfigStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        try { return store.LoadGlobal().Providers?.Values.Any(static definition => definition.Enabled != false) != true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool CanReleaseOwnedLease(Task? creation, Task? disposal, bool nativeConfirmed)
        => nativeConfirmed && ((creation is null && disposal is null) ||
            (creation?.IsCompletedSuccessfully == true && disposal?.IsCompletedSuccessfully == true));

    private async Task AwaitOwnedAsync(Task task, NeoWindow window)
    {
        var diagnostic = task.WaitAsync(TimeSpan.FromSeconds(5));
        _diagnosticWaits.Add(diagnostic);
        try { await diagnostic; }
        catch (TimeoutException)
        {
            window.Title = "CodeAlta — owned work pending; lease retained";
            // The steps logged before this line say which one has not ended.
            LogManager.GetLogger("CodeAlta.Desktop").Warn("Owned work is still pending after 5 s; the window waits for it.");
        }
        await task; // The timeout above never substitutes for joining the actual work.
    }

    private sealed class OwnedDesktopState
    {
        public OwnedDesktopState(NeoApplication application, DesktopLaunchOptions options)
        {
            Application = application;
            Roots = options.Owned;
            Catalog = new CatalogOptions { GlobalRoot = options.CatalogRoot, OtherToolEnvironment = options.ToolEnvironment, StateRoot = options.StateRoot ?? options.CatalogRoot };
            PluginProviderTypes = new PluginModelProviderTypes(ToolEndpoints);
            // The views of artifacts, on a scheme of their own too (DesktopArtifactViews.Scheme). The secret their origins
            // are made from is read, or made, when the first one opens.
            // Read once it was read: a failure to read it (the file is held for a moment) is tried again by the next view.
            var artifactOrigins = new Lazy<byte[]>(() => CodeAlta.Artifacts.ArtifactOriginSecret.LoadOrCreate(options.CatalogRoot), LazyThreadSafetyMode.PublicationOnly);
            ArtifactViews = new Artifacts.DesktopArtifactViews(() => artifactOrigins.Value, Artifacts.DesktopArtifactViews.ShippedHelper(), CodeAlta.Artifacts.ArtifactLibraries.ShippedFolder());
        }

        public NeoApplication Application { get; }
        public OwnedDesktopRoots Roots { get; }
        public CatalogOptions Catalog { get; }
        // Created with the state, as the application starts: it keeps what the system gives then. The profile that
        // `alta --profile` chose stays, so that altacli in a terminal uses the same one.
        public CodeAlta.Core.Processes.SystemEnvironment SystemVariables { get; } = new([DesktopCommandLine.HomeVariable]);
        public DesktopSystemEnvironment? SystemEnvironment { get; set; }
        public System.Diagnostics.Stopwatch StartupClock { get; } = new();
        public TaskCompletionSource CloseRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Whether the host closes and what its close waits for: the page shows it, and offers to end the process.
        public DesktopClosing Closing { get; } = new();
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WorkspacePrepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool AllowClose;
        public bool ShutdownUnconfirmed;
        public bool HasWorkspaceBridge;
        public bool BodyFailed;

        // Where the providers reach the model servers (llama.cpp) of this computer and of the paired machines, filled once they run.
        public CodeAlta.Fleet.Client.FleetModelServerTransports ModelServerTransports { get; } = new();
        // The providers whose type a plugin runs (ACP agents), and the MCP endpoints that give them the tools of a session.
        public CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints ToolEndpoints { get; } = new(LogManager.GetLogger("CodeAlta.Desktop.ToolEndpoints"));
        public PluginModelProviderTypes PluginProviderTypes { get; }
        // The views of MCP Apps the window shows, on a scheme of their own (DesktopMcpAppViews.Scheme).
        public DesktopMcpAppViews McpAppViews { get; } = new();
        public Artifacts.DesktopArtifactViews ArtifactViews { get; }
        // The scene assets served on /_scenes/<token> with strict headers and SVG sanitization.
        public Scenes.DesktopSceneResources SceneResources { get; } = new();
        // The files dropped on the windows where the page does not get them.
        public DesktopFileDrops FileDrops { get; } = new();

        public string Assets = string.Empty;
        public NeoAssetManifest Manifest = null!;
        public DesktopAppearance Appearance = null!;
        public DesktopAppearanceKeeper Appearances = null!;
        public Ui.DesktopUiAutomation Ui = null!;
        public Ui.DesktopUiSessions UiSessions = null!;
        public CodeAlta.Core.IO.McpPortRecord McpPorts = null!;
        public CodeAlta.Plugin.Browser.BrowserPluginHost BrowserHost = null!;
        public Search.DesktopSearchRelay SearchRelay = null!;
        public NeoWindow? Window;
        public DesktopWindowState? WindowState;
        // The main window and the secondary ones, which hold the tabs moved out of it.
        public Windows.DesktopWindows? DesktopWindows;
        public DesktopShell Shell = null!;
        // The built-in browser of the sessions: native views above the pages of the windows.
        public Browser.DesktopBrowsers? Browsers;
        public Mcp.DesktopMcpTool? AltaTool;
        public IReadOnlyList<Mcp.DesktopMcpTool> WindowTools = [];
        public Mcp.DesktopMcpServer? Mcp;
        public DesktopProjectOpening ProjectOpening = null!;
        public DesktopDeepLinkCoordinator DeepLinks = null!;
        public Task RpcWarmup = Task.CompletedTask;
        public Speech.SherpaRuntime SherpaRuntime = null!;
        public ScratchpadStartupCleanup StartupScratchpadCleanup = null!;
        public PluginAltaServiceBridge? PluginAlta;
        public PluginsService PluginManagement = null!;
        public CodeAlta.Plugins.PrivateNetworks.PrivateNetworkRegistry PrivateNetworks = null!;
        public DesktopStartupStatus StartupStatus = null!;
        public SessionRetentionProtection RetentionProtection = null!;
        public DesktopPluginUi PluginUi = null!;
        public DesktopPluginIdentities PluginIdentities = null!;
        public DesktopPluginAsks PluginAsks = null!;
        public PluginPermissionServiceBridge PluginPermissions = null!;
        public Fleet.DesktopPluginMachines PluginMachines = null!;
        public PluginSettingsStore PluginSettingsStore = null!;
        public DesktopCanvases? Canvases;
        public ConfigRecoveryService ConfigRecovery = null!;
        public NeoEnvironment Environment = null!;
        public DesktopWindowChrome Chrome = null!;
        public global::NeoAstra.NeoAstra View = null!;

        // What models.dev knows of the models (limits, prices, what they take), as in the terminal application.
        public CodeAlta.Agent.ModelCatalog.ModelsDevCatalogService? ModelsDev;
        public AppUpdateService? AppUpdate;
        public SessionOperationsService? Operations;
        public SessionAsksService? Asks;
        public ReminderService? Reminders;
        public DesktopSessionRetention? Retention;
        public DesktopSessionArchivePolicies? ArchivePolicies;
        public DesktopBookmarks? BookmarkLife;
        public Fleet.DesktopFleet? Fleet;
        public ModelServers.DesktopModelServers? ModelServers;
        public Fleet.DesktopFleetServers? FleetServers;
        public Fleet.DesktopNode? DesktopNode;
        public Fleet.DesktopRemoteChildren? RemoteChildren;
        public Automations.AutomationService? Automations;
        public Automations.AutomationRunner? AutomationRunner;
        public Fleet.DesktopAutomationPlacement? Placement;
        public DesktopChangesView? ChangesView;
        public DesktopEditorView? EditorView;
        public Terminals.DesktopTerminals? Terminals;
        public GitIssuesService? GitIssues;
        public ModelCatalogService? Providers;
        public ProviderLoginService? ProviderLogin;
        public ProviderUsageService? ProviderUsage;
        public DiskUsageService? DiskUsage;
        public SpeechService? Speech;
        public ClaudeCliService? ClaudeCli;
        public Search.DesktopSearch? Search;
        public McpServersService? McpServers;
        public PluginUiService? PluginCommands;
        public WorkspaceService? Workspace;

        public string Epoch = string.Empty;
        public SessionHosts.SessionHostRegistry SessionHosts = null!;
        public DesktopStartupGate Shown = null!;
        public DesktopNotices Notices = null!;
        public DesktopUnreadSessions UnreadSessions = null!;
        public CodeAlta.Catalog.Bookmarks.BookmarkService Bookmarks = null!;
        public CodeAltaConfigStore WorktreeConfig = null!;
        public InstanceIdentity InstanceIdentity = null!;
        public CodeAlta.Catalog.Worktrees.GitWorktreeService Worktrees = null!;
        public CodeAlta.Catalog.Reviews.ReviewService ReviewService = null!;
        public DesktopSpaceView SpaceView = null!;
        public CodeAlta.Catalog.WorkItems.WorkItemService WorkItems = null!;
        public CodeAlta.Catalog.Documentation.ShippedDocumentation Documentation = null!;
        public DesktopDocumentationView DocumentationView = null!;
        public Artifacts.DesktopArtifactTabs ArtifactTabs = null!;
        public Scenes.DesktopSceneStore? SceneStore;
        public Settings.DesktopSettings DesktopSettings = null!;
        public Rpc.DesktopReleaseNotes ReleaseNotes = null!;
        public AltaCommandDispatcher AltaCommands = null!;
        public Action<string?> SignalPlanSources = null!;
        public Action? LoggingSaved;

        public DesktopKeepAwake? KeepAwake;
        public DesktopExitSignals? ExitSignals;
        public DesktopUiWatchdog? UiWatchdog;
        public DesktopSystemInfo? SystemInfo;
        public IDisposable? FileDropsLifetime;
        public IAsyncDisposable? EnvironmentLifetime, RpcLifetime, ViewLifetime, BindingLifetime, ChromeLifetime, InstanceLifetime;
        public IAsyncDisposable? UiLifetime;
        public IAsyncDisposable? BrowserViewsLifetime;
        public IAsyncDisposable? SessionTaskbarProgress;
        public IAsyncDisposable? SessionTurnAlerts;

        public IReadOnlyList<Mcp.DesktopMcpTool> McpTools()
            => Volatile.Read(ref AltaTool) is { } alta ? [.. WindowTools, alta] : WindowTools;

        public void Mark(string step)
            => LogManager.GetLogger("CodeAlta.Desktop").Info($"Startup: {step} at {StartupClock.ElapsedMilliseconds} ms");

        public void RememberAppearance(DesktopAppearance remembered)
            => RememberWindowAppearance(remembered, null, persist: true);

        public void RememberWindowAppearance(DesktopAppearance remembered, string? viewLabel, bool persist)
        {
            var isMain = string.IsNullOrEmpty(viewLabel) || string.Equals(viewLabel, Windows.DesktopWindows.MainLabel, StringComparison.Ordinal);
            if (persist && isMain) Appearances.Remember(remembered);
            var startedWindow = Window;
            var windows = DesktopWindows;
            Application.Dispatcher.Post(() =>
            {
                if (startedWindow is null || startedWindow.IsClosed || windows is null) return;
                // Route native title bar / frame updates only to the reporting window (or all when viewLabel is null).
                windows.ApplyAppearance(remembered, viewLabel);
            });
        }

        public void KeepNativeLifetimesAlive()
        {
            GC.KeepAlive(BindingLifetime);
            GC.KeepAlive(ViewLifetime);
            GC.KeepAlive(RpcLifetime);
            GC.KeepAlive(ChromeLifetime);
            GC.KeepAlive(EnvironmentLifetime);
            GC.KeepAlive(SessionTaskbarProgress);
            GC.KeepAlive(SessionTurnAlerts);
            GC.KeepAlive(Window);
            GC.KeepAlive(DesktopWindows);
        }
    }

    private async ValueTask RunOwnedAsync(NeoApplication application)
    {
        var state = new OwnedDesktopState(application, options);
        try
        {
            await InitializeWindowAndStartHostAsync(state);
            if (_hostCreation is null) await RunConfigRecoveryAsync(state);
            if (_hostCreation is not null) await AttachWorkspaceAndRpcAsync(state);
            else state.WorkspacePrepared.TrySetResult();
            await state.CloseRequested.Task;
        }
        catch (Exception failure)
        {
            state.WorkspacePrepared.TrySetResult();
            DesktopLogging.ReportFailure(failure, "Owned desktop initialization or application flow failed");
            // A web view that cannot start (no WebView2 Runtime, no display) is said where the user started CodeAlta.
            if (!_windowShown) DesktopStartupFailure.Report(options, failure);
            // Shown, the window still has the start-up screen: it says why instead of waiting for nothing.
            else if (_startupStatus is { } status) status.Text = StartFailure(failure, Path.Combine(options.DataRoot, "logs"));
            state.BodyFailed = true;
            state.Closing.Begin();
            state.CloseRequested.TrySetResult();
        }

        await ShutdownOwnedAsync(state);
    }

    private Task<DesktopIntegration.DesktopEntryChange> PrepareWindowAndShell(OwnedDesktopState state)
    {
        var application = state.Application;
        var roots = state.Roots;
        // Before anything is set up: the page's files, which Windows cannot read from too deep a folder.
        var assets = state.Assets = Path.Combine(AppContext.BaseDirectory, "assets");
        var manifest = state.Manifest = NeoAssetManifest.Load(Path.Combine(assets, "neoastra-assets.json"));
        DesktopAssetPaths.EnsureUsable(assets, manifest);
        var appearance = state.Appearance = DesktopAppearance.Load(options.DataRoot);
        // The tools that see and drive the window, for the sessions that ask for them and for the MCP server.
        // They are on before the view loads its first document: they then know the page from its first message.
        var ui = state.Ui = new Ui.DesktopUiAutomation(application, Path.Combine(options.DataRoot, "ui"));
        state.UiLifetime = ui;
        state.UiSessions = new Ui.DesktopUiSessions();
        // The web browsers sessions drive: what the browser plugin learns of a session comes once the host runs.
        // The MCP ports of the instances of this user, whatever their profile: this one records its own there, and its
        // browser and sandboxes keep away from all of them. An instance on explicit roots keeps a record of its own.
        var mcpPorts = state.McpPorts = new CodeAlta.Core.IO.McpPortRecord(roots.Home is null ? CodeAlta.Core.IO.McpPortRecord.DefaultFolder() : Path.Combine(options.DataRoot, "mcp-ports"));
        // A page never reads the files of the profile, wherever it is (--profile).
        var browserHost = state.BrowserHost = new CodeAlta.Plugin.Browser.BrowserPluginHost(options.StateRoot ?? options.CatalogRoot)
        {
            ChromeForTestingRoot = state.Catalog.ChromeForTestingRoot,
            AllowChromeDownload = roots.Home is null,
            SecretRoots = [options.CatalogRoot, options.StateRoot ?? options.CatalogRoot],
        };
        // The Search plugin exists before the host; the index it signals is created once the host runs.
        state.SearchRelay = new Search.DesktopSearchRelay();
        if (OperatingSystem.IsLinux()) DesktopInputMethod.Apply();
        var window = state.Window = application.CreateWindow(DesktopWindowChrome.WindowOptions(options.Developer, appearance));
        application.MainWindow = window;
        var windows = state.DesktopWindows = new Windows.DesktopWindows(application, options.DataRoot, options.Developer);
        // The built-in browser: its views are placed over the page of the window that shows the browser of their
        // session; its own browser data, no scheme and no bridge of the application.
        var browserViews = new Browser.NeoBrowserViews(application, window, Path.Combine(options.DataRoot, "webview-browser"),
            () => browserHost.ReservedPorts?.Invoke() ?? DesktopBrowser.ReservedPorts(Mcp.DesktopMcpEndpoint.For(options).Port, null, mcpPorts.Current()),
            () => browserHost.EmbeddedKeepsSignIns?.Invoke() == true);
        state.BrowserViewsLifetime = browserViews;
        var sessionBrowsers = new Browser.DesktopBrowsers(browserViews, new Browser.BrowserFileStore(Path.Combine(options.StateRoot ?? options.CatalogRoot!, "browser-tabs")));
        state.Browsers = sessionBrowsers;
        // The agents of the sessions drive the same tabs, when the built-in browser is the one chosen.
        CodeAlta.Browser.Drivers.IBrowserConnection embedded = new Browser.Embedded.EmbeddedBrowserConnection(sessionBrowsers);
        browserHost.Embedded = _ => ValueTask.FromResult(embedded);
        window.Closed += (_, _) => { state.Retention?.ProtectionRpc.InvalidatePage(); state.Closed.TrySetResult(); };
        // The application's shutdown starts once, from the window being closed without a tray to stay in,
        // from Exit in the tray or in the page, or from the end of the user's session.
        var shell = state.Shell = new DesktopShell(window, application.Dispatcher, options.DataRoot, () =>
        {
            state.Retention?.ProtectionRpc.InvalidatePage();
            // From now on a signal ends the process as it does by default: a close that lasts can be cut short.
            state.ExitSignals?.Dispose();
            state.Operations?.CloseAdmission();
            state.Asks?.CloseAdmission();
            state.Reminders?.CloseAdmission();
            state.Providers?.CloseAdmission();
            state.Closing.Begin();
            state.CloseRequested.TrySetResult();
            application.Dispatcher.Post(() => { if (!state.ShutdownUnconfirmed && !window.IsClosed) window.Title = "CodeAlta — shutdown pending; lease retained"; });
        })
        {
            Automated = options.Automated,
            NativeForceExitFallback = () => ShouldNativeCloseForceExit(state.ShutdownUnconfirmed, state.HasWorkspaceBridge) && ForceExit(state.Closing, DescribeCurrentHost),
        };
        // The program that started an automated CodeAlta may exit it with a signal: it then exits as alta --exit asks.
        if (options.Automated) state.ExitSignals = DesktopExitSignals.Start(shell.RequestUserExit);
        // The computer does not go to idle sleep while CodeAlta runs, its window shown or hidden, unless the user
        // turned it off: sessions, automations and reminders keep going. A system that refuses says so in the log.
        // The secondary windows hide and come back with the main one; a dialog opens over the window the user used last.
        shell.SecondaryWindowsVisible = windows.SetSecondaryVisible;
        shell.DialogOwner = () => windows.FocusedWindow;
        shell.FocusedLabel = () => windows.FocusedLabel;
        state.KeepAwake = new DesktopKeepAwake(DesktopKeepAwake.PlatformBackend(), static message => LogManager.GetLogger("CodeAlta.Desktop").Warn(message));
        shell.ApplyKeepAwake = state.KeepAwake.Set;
        state.KeepAwake.Set(shell.KeepAwake);
        // Every call of the page enters and leaves the host through the thread of the window: a stall of it is logged.
        state.UiWatchdog = new DesktopUiWatchdog(callback => application.Dispatcher.Post(callback));
        window.CloseRequested += request =>
        {
            // Closing the window hides it while the application stays in the tray; otherwise it exits,
            // after a question when sessions are running.
            if (!state.AllowClose)
            {
                if (ShouldNativeCloseForceExit(state.ShutdownUnconfirmed, state.HasWorkspaceBridge))
                {
                    request.Cancel();
                    ForceExit(state.Closing, DescribeCurrentHost);
                    return ValueTask.CompletedTask;
                }

                shell.Close(request);
            }
            return ValueTask.CompletedTask; // Never await host cleanup inside the native deadline.
        };
        // The MCP server other applications drive the window through. It listens from now on, with the tools
        // of the window; `alta` joins them once the host runs. A client saves a file in the folder of the
        // tools or in a project.
        state.WindowTools = Mcp.DesktopMcpTools.Window(ui, async token =>
        {
            var folders = new List<string> { ui.FilesDirectory };
            if (_hostCreation is { IsCompletedSuccessfully: true } created)
            {
                try
                {
                    var projects = await created.Result.ProjectCatalog.LoadAsync(token).ConfigureAwait(false);
                    folders.AddRange(projects.Where(static project => !project.Archived && Directory.Exists(project.ProjectPath)).Select(static project => project.ProjectPath));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // The catalog cannot be read: a file is saved in the folder of the tools only.
                }
            }

            return new Ui.DesktopUiFiles(ui.FilesDirectory, folders, $"the folder of a project of CodeAlta, or {ui.FilesDirectory}");
        });
        // The browser built into the window shows its tab beside the session it belongs to, when it opens.
        browserHost.ShowEmbedded = sessionId => shell.ShowBrowser(Windows.DesktopWindows.LabelOf(windows.WindowOfSession(sessionId) ?? Windows.DesktopWindows.MainId), sessionId);
        browserHost.CloseEmbedded = sessionId => shell.HideBrowser(Windows.DesktopWindows.LabelOf(windows.OwnerOf("browser:" + sessionId) ?? Windows.DesktopWindows.MainId), sessionId);
        sessionBrowsers.ShortcutTaken = shell.PressShortcut;
        browserHost.EmbeddedShown = sessionId => sessionBrowsers.Peek(sessionId) is { Window: not null, Pages.Count: > 0 };
        // The Tailscale network is a choice of Settings, unless the start named the address.
        var tailnet = options.McpHost is null ? new Mcp.DesktopTailnetChoice(shell.McpTailnet, shell.SetMcpTailnet, Mcp.DesktopTailnet.FindAsync) : null;
        var mcp = state.Mcp = new Mcp.DesktopMcpServer(Mcp.DesktopMcpEndpoint.For(options), state.McpTools, options.StateRoot ?? options.CatalogRoot,
            DesktopCommandLine.Version, shell.McpServer, shell.SetMcpServer, tailnet) { Ports = mcpPorts };
        // A server that cannot listen says so in Settings: the application does not wait for it. Nothing in its start waits on a
        // loopback address, so it would build and start its web host on this thread, before the window is shown.
        _ = Task.Run(mcp.StartAsync);
        // The installed tool becomes an application of this desktop; the page says so the first time.
        var managesOsIntegration = !options.Developer && roots.Home is null;
        if (managesOsIntegration && options.Profile is null)
        {
            var integrationRoot = options.IntegrationRoot ?? options.DataRoot;
            shell.ApplyDeepLinks = enabled => DesktopProtocolRegistration.SyncForInstalledTool(enabled, integrationRoot);
        }
        var entry = !managesOsIntegration ? Task.FromResult(default(DesktopIntegration.DesktopEntryChange))
            : preAppliedEntry is { } preApplied ? Task.FromResult(preApplied)
            : Task.Run(() =>
            {
                var change = DesktopIntegration.Ensure(options.IntegrationRoot ?? options.DataRoot, DesktopCommandLine.Version);
                var bundle = OperatingSystem.IsMacOS() ? DesktopIntegration.MacRunningBundleIdentifier() : null;
                if (DesktopIntegration.AnnouncesEntry(change.Added, OperatingSystem.IsMacOS(), bundle)) shell.NotifyEntryAdded();
                return change;
            });
        // The folders an alta names become projects (`alta .`), at this start or a later one, once the commands run.
        var projectOpening = state.ProjectOpening = new DesktopProjectOpening(shell.ShowProject,
            static message => LogManager.GetLogger("CodeAlta.Desktop").Warn(message));
        // Incoming codealta:// deep links and CLI --prompt starts wait for the host and run serially.
        var deepLinks = state.DeepLinks = new DesktopDeepLinkCoordinator(
            shell.OpenNewSession, shell.ConfirmDeepLinkFolder, shell.RejectDeepLink,
            static message => LogManager.GetLogger("CodeAlta.Desktop").Warn(message));
        if (options.DeepLinkUrl is { } initialDeepLink) deepLinks.RequestUrl(initialDeepLink);
        else if (options.Prompt is { } initialPrompt) deepLinks.RequestCliPrompt(options.Projects, options.Spaces, initialPrompt);
        else projectOpening.Request(options.Projects, options.Spaces);
        // Starting CodeAlta again, selecting it in the Dock, or opening a codealta:// link reaches the running instance.
        application.LaunchReceived += launch =>
        {
            if (launch.Reason == NeoLaunchReason.SecondInstance && launch.Arguments is [DesktopCommandLine.ExitOption]) shell.RequestUserExit();
            else if (launch.Reason == NeoLaunchReason.SecondInstance && DesktopDeepLinkIpc.TryRead(launch.Arguments, out var deepPayload) && deepPayload is not null)
            {
                shell.Show();
                deepLinks.Request(deepPayload);
            }
            else if (launch.Reason == NeoLaunchReason.OpenUrls)
            {
                shell.Show();
                foreach (var uri in launch.Urls.Take(4)) deepLinks.RequestUrl(uri.OriginalString);
            }
            else if (launch.Reason == NeoLaunchReason.SecondInstance && DesktopProjectOpening.TryRead(launch.Arguments, out var folders, out var spaces))
            {
                shell.Show();
                projectOpening.Request(folders, spaces);
            }
            else if (launch.Reason is NeoLaunchReason.Activated or NeoLaunchReason.SecondInstance) shell.Show();
            return ValueTask.CompletedTask;
        };
        // The window is shown once its view has the start-up screen (see below): a window without a view
        // is a white rectangle, whatever the theme.
        state.StartupClock.Start();
        // Warm DesktopJsonContext metadata in parallel while WebView2 and the host initialize.
        state.RpcWarmup = DesktopRpcWarmup.Start();
        // The native libraries speech, search by meaning and the Pseudonymizer run on: one owner, so that one download serves them all.
        state.SherpaRuntime = new Speech.SherpaRuntime(state.Catalog.RuntimeRoot, state.Catalog.SpeechRoot, Speech.SpeechModelCatalog.FindEngine(Speech.SpeechModelCatalog.CurrentRuntimeIdentifier()), handler: null);
        state.StartupScratchpadCleanup = new ScratchpadStartupCleanup(
            CodeAltaInstanceProfile.Create(options.CatalogRoot, options.Developer), _lease);
        // Plugins read the user's profile (the MCP servers and their sign-ins, the provider CLIs): they
        // run in the normal launch and stay off when the roots are explicit.
        var pluginAlta = state.PluginAlta = roots.Home is null ? new PluginAltaServiceBridge() : null;
        // The private networks of this computer (Tailscale, Dev Tunnels) and those of the active plugins: the page of the phones is
        // published through one, and the fleet names this computer by one in its pairing links.
        state.PrivateNetworks = new CodeAlta.Plugins.PrivateNetworks.PrivateNetworkRegistry(
            () => _hostCreation is { IsCompletedSuccessfully: true } created ? created.Result.PluginRuntime.ActivePlugins.Select(static plugin => (object?)plugin.Instance) : []);
        state.StartupStatus = _startupStatus = new DesktopStartupStatus();
        var retentionProtection = state.RetentionProtection = DesktopSessionRetention.CreateProtection();
        var pluginUi = state.PluginUi = new DesktopPluginUi(retentionProtection);
        state.PluginIdentities = new DesktopPluginIdentities();
        state.PluginAsks = new DesktopPluginAsks();
        state.PluginPermissions = new PluginPermissionServiceBridge();
        state.PluginMachines = new Fleet.DesktopPluginMachines();
        // The values of the settings plugins declare, in config.toml: a setting of each project is in the file of its project.
        var settingsProjects = new ProjectCatalog(state.Catalog);
        state.PluginSettingsStore = new PluginSettingsStore(state.Catalog.ConfigPath,
            projectId => settingsProjects.GetByIdAsync(projectId).GetAwaiter().GetResult() is { Archived: false } project ? project.ProjectPath : null);
        // The tabs that plugins provide: created with the plugins, which start before the window has a page, and attached to their runtime once it exists.
        state.Canvases = pluginAlta is null ? null : new DesktopCanvases(pluginUi);
        pluginUi.Modules = state.Canvases?.Modules;
        // What plugins ask goes to one window: the one of the session, the one the command came from, the one used last.
        pluginUi.SessionWindow = session => windows.WindowOfSession(session) is { } owner ? Windows.DesktopWindows.LabelOf(owner) : null;
        pluginUi.FocusedWindow = () => windows.FocusedLabel;
        pluginUi.WindowOpen = label => windows.Current(label) is not null;
        windows.Changed += pluginUi.WindowsChanged;
        // A configuration file that cannot be loaded is repaired in the window before anything reads it: the
        // host would fail on it. A missing file is created with the defaults.
        state.ConfigRecovery = new ConfigRecoveryService(options.CatalogRoot, new TextFileCodec());
        state.ConfigRecovery.Reload();
        return entry;
    }

    private async ValueTask InitializeWindowAndStartHostAsync(OwnedDesktopState state)
    {
        var application = state.Application;
        var entry = PrepareWindowAndShell(state);
        if (state.ConfigRecovery.IsReady) StartHost(state);

        // The window's own parts do not wait for the host: the view exists and shows the start-up screen
        // (the logo on the window's theme) as soon as the browser is ready.
        var environment = await application.CreateEnvironmentAsync(new NeoEnvironmentOptions
        {
            UserDataRoot = Path.Combine(options.DataRoot, "webview"),
            BrowserArguments = OperatingSystem.IsWindows()
                ? WindowsWebViewBrowserArguments(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"))
                : null,
            CustomSchemes =
            [
                NeoCustomScheme.Application("app", new DesktopStartupResources(new NeoManifestResourceProvider(state.Assets, state.Manifest), state.StartupStatus, state.Canvases?.Modules, state.SceneResources)),
                // Not the application: each origin of the scheme is one of its own, which the bridge does not trust.
                NeoCustomScheme.Create(DesktopMcpAppViews.Scheme, state.McpAppViews),
                NeoCustomScheme.Create(Artifacts.DesktopArtifactViews.Scheme, state.ArtifactViews),
            ],
        });
        state.Mark("environment created");
        state.Environment = environment;
        state.EnvironmentLifetime = environment;

        var chrome = await DesktopWindowChrome.StartAsync(application, options.DataRoot);
        state.Chrome = chrome;
        state.ChromeLifetime = chrome;
        var window = state.Window!;
        var shell = state.Shell;
        var windows = state.DesktopWindows!;
        // On macOS the icon depends on what the start did to the bundle, a few files written by now; the
        // other desktops do not wait for their entry.
        await chrome.ApplyWindowIconAsync(window, OperatingSystem.IsMacOS() && (await entry).IconChanged);
        shell.Dialogs = chrome.Services.Dialogs;
        // Where NeoAstra takes the files dropped from the file manager away from the page, the page is told of them.
        state.FileDropsLifetime = state.FileDrops.Follow(chrome.Services.DragDrop, shell.NotifyDrop, DesktopFileDrops.PageGetsDrops,
            label => OperatingSystem.IsWindows() && application.TryGetView(label, out var dropped) && dropped?.Window is { } owner ? owner.ScaleFactor : 1,
            () => shell.Zoom / 100d);
        await shell.StartTrayAsync(chrome.Services, options.Developer);
        await shell.StartApplicationMenuAsync(chrome.Services, options.Developer);
        state.InstanceLifetime = await AcquireInstanceAsync(application, options);

        var view = await environment.CreateWebViewAsync(NeoAstraHost.FillWindow(window), DesktopWindowChrome.ViewOptions());
        state.Mark("view created");
        state.View = view;
        state.ViewLifetime = view;
        // The window gives the keyboard to its page when it is first shown, which NeoAstra does not do for a view
        // created while its window was hidden, and when it is used again.
        DesktopWindowFocus.Follow(window, view, application.Dispatcher);
        windows.AttachMain(window, view);
        // A window on a display that is gone goes to the primary one; one pinned to a display that came back goes to it.
        application.DisplaysChanged += (_, changed) => windows.OnDisplaysChanged(changed.Displays);
        // The kept zoom, before the first document: the window never shows at another one. Every window has the same.
        view.ZoomFactor = shell.Zoom / 100d;
        shell.ApplyZoom = windows.ApplyZoom;
        view.NavigationRequested = request =>
        {
            if (request.IsMainFrame && IsApplicationDocument(request.Uri)) state.Retention?.BeforeMainFrameNavigation(request.Uri);
            return ValueTask.FromResult(DecideNavigation(request, state.ArtifactViews, state.McpAppViews));
        };
        view.ProcessFailed += (_, _) => state.Retention?.ProtectionRpc.InvalidatePage();
        DesktopPageRecovery.Follow(view, application.Dispatcher);
        view.NewWindowRequested = static _ => ValueTask.FromResult(new NeoNewWindowDecision(NeoDecisionAction.Cancel));
        // The files attached to a prompt are chosen with the dialog of the system.
        view.FileChooserRequested = request => DesktopFileChooser.ChooseAsync(window, shell.Dialogs, request,
            problem => shell.NotifyDialogProblem(Windows.DesktopWindows.MainLabel, "files", problem));
        // The page records the microphone for speech to prompt, and only while that is turned on.
        view.PermissionRequested = request => ValueTask.FromResult(DecidePermission(request, state.Speech?.IsMicrophoneAllowed() == true));
        // The start-up screen first, then the window: it appears with the logo on its theme, never empty.
        // The browser draws into a shown window only, so the window is shown out of sight until the
        // document is there and has had a moment to be drawn. A view that does not report the document
        // does not keep the window out of sight.
        var startupShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.NavigationCompleted += (_, _) => startupShown.TrySetResult();
        // Where the window was when the application last ended, and whether it was maximized: given back
        // while the window is hidden, so that it appears there and not in its default place first.
        // A monitor the main window is pinned to, in Settings > Windows, wins when it is connected.
        state.WindowState = await DesktopWindowState.StartAsync(application, window, options.DataRoot, windows.MainPinnedDisplayId, chrome.Services.SystemInfo);
        var cloaked = DesktopWindowReveal.ShowCloaked(window);
        await view.NavigateAsync(StartupDocument);
        await Task.WhenAny(startupShown.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        if (cloaked)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(80));
            DesktopWindowReveal.Reveal(window);
        }
        state.Mark("window shown with the start-up screen");
        // This method runs for the whole life of the application: say now that it is ready, or the launches
        // routed to it (a second start, the Dock) would wait for it to return.
        application.NotifyReady();
        // So does the start that waits in a terminal for this window.
        DesktopTerminalStart.NotifyShown(options.StartToken);
        _windowShown = true;
        // The page's theme: kept for the next start, and the window controls and background follow it now.
        // Two reports may cross: the window takes the one kept last, whichever posted first.
        state.Appearances = new DesktopAppearanceKeeper(options.DataRoot, state.Appearance);
    }

    // Off the window's thread: the host reads the catalog and the configuration and starts the plugins
    // while the window creates its view and shows the start-up screen.
    private void StartHost(OwnedDesktopState state)
    {
        _skillUsage = new DesktopSkillUsage(() => _hostCreation is { IsCompletedSuccessfully: true } created ? created.Result : null);
        _hostCreation = Task.Run(() => CreateOwnedHostAsync(state));
        // The retained application flow reacts even while a native acquisition is awaiting.
        // No native callback awaits this work; a close during host creation waits its actual result.
        _closeFlow = CloseOwnedHostWhenRequestedAsync(state.CloseRequested.Task, _hostCreation, state.Closing,
            state.StartupStatus, () => CloseOwnedServicesAsync(state), () => CloseOwnedPostHostServicesAsync(state));
    }

    private async Task<CodeAltaHost> CreateOwnedHostAsync(OwnedDesktopState state)
    {
        var roots = state.Roots;
        var catalog = state.Catalog;
        var skillUsage = _skillUsage!;
        // Read from its cache or the snapshot of the build in parallel with DB, project and plugin startup.
        // An instance on explicit roots is automation and stays off the network: it does not refresh it.
        var modelsDevTask = Task.Run(() =>
        {
            var loaded = new CodeAlta.Agent.ModelCatalog.ModelsDevCatalogService(new CodeAlta.Agent.ModelCatalog.ModelsDevCatalogServiceOptions
            {
                CacheFilePath = Path.Combine(options.CatalogRoot, "cache", "model-catalog", "models_dev_db.json"),
            });
            if (roots.Home is null) loaded.StartBackgroundRefresh();
            return loaded;
        });
        try
        {
            var createdHost = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                GlobalRoot = options.CatalogRoot, StateRoot = options.StateRoot, CurrentProjectPath = roots.Project,
                StartupScratchpadCleanup = state.StartupScratchpadCleanup,
                // The start-up screen names the step the host is at.
                StartupStep = step => state.StartupStatus.Text = step,
                // The closing notice names each stage of host disposal.
                ShutdownStep = step => state.Closing.Step(step),
                RetentionProtection = state.RetentionProtection,
                DiscoveryScope = roots.Home is null || roots.Instructions is null
                    ? null
                    : new SessionDiscoveryScope(roots.Home, roots.Instructions),
                // A separate profile reads none of the user's home: not the skills, agents and instructions other tools
                // keep there, as altacli --profile.
                ReadsUserHome = options.OtherToolsHome is not null,
                BuiltInSkillRoot = roots.Builtin,
                // Desktop-only built-in skills (such as codealta-scenes) ship beside the desktop executable.
                AdditionalBuiltInSkillRoots = roots.Builtin is null && Scenes.DesktopSceneStore.ResolveDesktopBuiltInSkillsRoot() is { } desktopSkillRoot
                    ? [desktopSkillRoot]
                    : [],
                ModelServerTransports = state.ModelServerTransports.Resolve,
                PluginEnvironment = FrozenDictionary<string, string?>.Empty,
                ReviewOwnedCommandPermissions = options.ReviewOwnedCommandPermissions,
                // No sandbox reaches the MCP servers of the instances of this user, as they record them.
                McpPorts = state.McpPorts,
                // Nor the MCP server of the window, on whatever port it listens, before it is recorded.
                // Nor the page of the phones: a session that reached it could sign in as a phone and answer its own requests.
                ReservedLocalPorts = () =>
                {
                    IReadOnlyCollection<int> ports = state.Mcp?.ListeningPort is { } listening
                        ? [listening, .. state.BrowserHost.DebuggingPorts] : state.BrowserHost.DebuggingPorts;
                    return _hostCreation is { IsCompletedSuccessfully: true } created
                        && created.Result.PluginRuntime.ActivePlugins.Select(static plugin => plugin.Instance).OfType<CodeAlta.Plugin.Mobile.IMobileHostControl>().FirstOrDefault()?.ListeningPort is { } phones
                        ? [phones, .. ports] : ports;
                },
                // The normal instance asks a locked vault to unlock; the developer instance never does, beside the one the user works in.
                CredentialPrompts = !options.Developer,
                // The developer instance asks a vault to unlock on a click, once the user lets it in Settings › Secrets.
                CredentialsDeveloperInstance = options.Developer,
                // A provider whose key waits for a vault stays listed, and a session that uses it asks the vault to unlock.
                WaitForVaultProviders = true,
                // Read vaults asynchronously in the background: waiting providers activate via credentials.Changed as soon as ready.
                DeferVaultRefresh = true,
                // Windows Hello opens over the window of CodeAlta; Touch ID needs no window.
                UserPresenceVerifier = CodeAlta.Credentials.SystemUserPresence.ForThisSystem(() => state.Window is { IsClosed: false } shown && OperatingSystem.IsWindows()
                    ? shown.GetNativeHandle(NeoNativeHandleKind.Win32Hwnd).Value : 0),
                AutoApproveOwnedPermissions = !options.ReviewOwnedCommandPermissions,
                // The user's setting decides, read at every send. The launch flag of the isolated-roots mode
                // still forces the review on for a host started with it.
                ReviewOwnedPermissionsPolicy = () => options.ReviewOwnedCommandPermissions || state.Shell.ReviewPermissions,
                // The mode chosen for a session comes first; a host started with that flag reviews every session.
                SessionPermissionModes = !options.ReviewOwnedCommandPermissions,
                // The prompt of a session shows what its provider suggests.
                ShowsPromptSuggestions = true,
                // A session works under the Git, GitHub and Jira identity of its space.
                AppliesSpaceIdentities = true,
                // The prompt lists many skills in a short form, which sends agents to alta search, once the index exists.
                SkillCatalogSettings = (project, spaceId) => state.Search?.SkillCatalogSettingsFor(project, spaceId)
                    ?? SearchSettings.Default with { PromptCatalog = SearchSettings.PromptCatalogFull },
                // The skills used most in the last days come first in the prompt: one ranking per day, kept by each session.
                PreferredSkills = skillUsage.PreferredFor,
                // A session an agent creates does not ask, unless the user chose that it asks what its creator asks.
                InheritPermissionModePolicy = () => state.Shell.InheritPermissions,
                EnableOwnedAsks = true,
                EnableOwnedUserInput = options.EnableOwnedUserInput,
                // A Claude Code conversation open in VS Code or a terminal: the window asks what to do.
                AskWhenConversationHeld = true,
                // The sessions this window runs or has a tab of are leased: the command line cannot run them meanwhile. The
                // sessions it writes into the sessions folder are listed, and followed while it runs them.
                SessionLeaseOwner = CodeAlta.Catalog.SessionLeaseOwner.DesktopKind,
                FollowExternalSessions = true,
                // Source plugins are the same build as in the terminal application; the start-up screen
                // names the ones being built.
                StartPlugins = state.PluginAlta is not null, OwnsLogging = false, IsHeadless = false, HasInteractiveUi = true,
                IsDeveloper = options.Developer,
                PluginFrontend = PluginFrontends.Desktop, PluginAuthoringProfile = PluginAuthoringProfile.Terminal,
                PluginStartupFeedback = new DesktopPluginStartupFeedback(state.StartupStatus),
                PluginBuiltIns = DesktopPlugins.ForWindow(state.Ui, state.UiSessions, options.ReviewOwnedCommandPermissions,
                    DesktopPlugins.CreateJournalCatalog(catalog), new StatisticsArchiveStore(catalog.StateRoot), state.SearchRelay, state.BrowserHost, options.Profile,
                    _pseudonymizerModels ??= new CodeAlta.Plugin.Pseudonymizer.PseudonymizerModelStore(new DesktopPseudonymizerModels(catalog, state.SherpaRuntime)), options), PluginSafeMode = DesktopPlugins.SafeMode,
                PluginServices = state.PluginAlta is null ? null : new DesktopPluginServices(state.PluginAlta, state.PluginUi, state.Canvases, state.PluginIdentities, new DesktopPluginAppFiles(state.Assets, state.Manifest), state.PluginAsks, state.PluginPermissions, state.PluginSettingsStore,
                    state.PrivateNetworks, state.PluginMachines, () => Volatile.Read(ref state.ProviderUsage)),
                // With the provider types of the plugins, which start later: their providers wait for them, as the log says.
                ConfigureModelProviders = registry =>
                {
                    var loadedCatalog = modelsDevTask.GetAwaiter().GetResult();
                    state.ModelsDev = loadedCatalog;
                    // The models of the agents of plugins are described by it too.
                    state.PluginProviderTypes.ModelCatalog = loadedCatalog;
                    ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(
                        registry, new CodeAltaConfigStore(catalog), options.CatalogRoot, loadedCatalog, state.PluginProviderTypes);
                },
                ConfigurePluginModelProviders = (registry, runtime) =>
                {
                    state.PluginProviderTypes.Attach(runtime.GetModelProviderTypes);
                    state.PluginProviderTypes.RegisterOrReplace(registry, new CodeAltaConfigStore(catalog), options.CatalogRoot, includeDisabled: false);
                },
                // The policy the organization of a Copilot account of this computer sets narrows every session.
                // The developer instance can take a managed-settings.json as the policy of every Copilot account
                // (CODEALTA_DEV_COPILOT_MANAGED_SETTINGS), to check the window without an enterprise.
                StartManagedPolicies = stateValue => _copilotPolicies = CopilotManagedPolicySource.Start(stateValue, options.CatalogRoot, new CodeAltaConfigStore(catalog),
                    options.Developer ? Environment.GetEnvironmentVariable("CODEALTA_DEV_COPILOT_MANAGED_SETTINGS") : null),
            }, CancellationToken.None).ConfigureAwait(false);
            state.ModelsDev ??= await modelsDevTask.ConfigureAwait(false);
            return createdHost;
        }
        catch
        {
            if (state.ModelsDev is null)
            {
                try { state.ModelsDev = await modelsDevTask.ConfigureAwait(false); }
                catch { /* Host creation failure takes precedence. */ }
            }
            throw;
        }
    }

    private async Task CloseOwnedServicesAsync(OwnedDesktopState state)
    {
        await state.WorkspacePrepared.Task;
        LogManager.GetLogger("CodeAlta.Desktop").Info("Closing the host.");
        var closing = state.Closing;
        // Each step is logged and runs whatever the one before did: a step that fails must not leave the
        // host half closed, its services disposed while the process and its window stay.
        (string Name, Func<ValueTask> Step)[] steps =
        [
            ("MCP server", async () => { if (state.Mcp is not null) await state.Mcp.DisposeAsync(); }), // No client starts a command on a host that is closing.
            ("session retention", async () => { if (state.Retention is not null) await state.Retention.DisposeAsync(); }), // Join original archive/retirement work before releasing its owners.
            ("session archive policies", async () => { if (state.ArchivePolicies is not null) await state.ArchivePolicies.DisposeAsync(); }), // A pass archives nothing once the host closes.
            ("bookmarks", () => { state.BookmarkLife?.Dispose(); return ValueTask.CompletedTask; }),
            ("placed automations", async () => { if (state.Placement is not null) await state.Placement.DisposeAsync(); }), // What was copied runs on its machines.
            ("remote children", async () => { if (state.RemoteChildren is not null) await state.RemoteChildren.DisposeAsync(); }), // Their answers wait on their machines.
            ("model servers", async () => { if (state.ModelServers is not null) await state.ModelServers.DisposeAsync(); }), // Those kept running are taken back at the next start.
            ("paired machines", async () => { if (state.Fleet is not null) await state.Fleet.DisposeAsync(); }), // Their channels close; their sessions go on where they run.
            ("paired computers", async () => { if (state.DesktopNode is not null) await state.DesktopNode.DisposeAsync(); }), // The computers paired with this one see it offline.
            ("servers", async () => { if (state.FleetServers is not null) await state.FleetServers.DisposeAsync(); }), // Their control connections close; the servers see this computer offline.
            ("disk usage", async () => { if (state.DiskUsage is not null) await state.DiskUsage.DisposeAsync(); }), // A measurement stops; what it measured is not kept.
            ("sessions", async () => { if (state.Workspace is not null) await Task.WhenAll(state.Workspace.CloseImportsAsync(), state.Workspace.CloseSessionsAsync()); }),
            ("automations", async () => { if (state.Automations is not null) await state.Automations.DisposeAsync(); }), // Nothing more is started; sessions end with the host.
            ("terminals", async () => { if (state.Terminals is not null) await state.Terminals.CloseAsync(); }), // The programs of the terminals end with the application.
            ("plugin reviews", () => { state.PluginManagement?.CloseReviews(); return ValueTask.CompletedTask; }),
            ("reminders", async () => { if (state.Reminders is not null) await state.Reminders.DisposeAsync(); }),
            ("providers", async () => { if (state.Providers is not null) await state.Providers.DrainAsync(); }),
            ("pseudonymizer models", () => { _pseudonymizerModels?.Dispose(); return ValueTask.CompletedTask; }), // A download stops; the workers of the models end.
            ("provider sign-in", async () => { if (state.ProviderLogin is not null) await state.ProviderLogin.CloseAsync(); }), // A running sign-in is canceled and joined.
            ("speech", async () => { if (state.Speech is not null) await state.Speech.CloseAsync(); }), // A download of a speech model stops, and the speech worker ends.
            ("Claude Code CLI", async () => { if (state.ClaudeCli is not null) await state.ClaudeCli.CloseAsync(); }), // So does a download of the Claude Code CLI.
            ("search", async () => { if (state.Search is not null) await state.Search.DisposeAsync(); }), // The indexer stops at the end of a line, and the index is closed.
            ("native runtime", async () => await state.SherpaRuntime.CloseAsync()), // Its download stops once speech, search and the Pseudonymizer no longer wait for it.
            ("MCP servers", async () => { if (state.McpServers is not null) await state.McpServers.CloseAsync(); }), // So is a running MCP authorization.
            ("plugin commands", async () => { if (state.PluginCommands is not null) await state.PluginCommands.CloseAsync(); }), // Plugin commands still waiting in a dialog end.
            ("canvases", () => { state.Canvases?.Dispose(); return ValueTask.CompletedTask; }), // The tabs of plugins end with the application.
        ];
        foreach (var (name, step) in steps)
        {
            await CloseStepAsync(closing, name, step);
        }
    }

    // Disposes services that active host sessions and provider runtimes still borrow during host disposal.
    private static async Task CloseOwnedPostHostServicesAsync(OwnedDesktopState state)
    {
        var closing = state.Closing;
        (string Name, Func<ValueTask> Step)[] steps =
        [
            ("provider usage", () => { Interlocked.Exchange(ref state.ProviderUsage, null)?.Dispose(); return ValueTask.CompletedTask; }),
            ("tool endpoints", () => state.ToolEndpoints.DisposeAsync()),
            ("models.dev catalog", async () => { if (state.ModelsDev is not null) await state.ModelsDev.DisposeAsync(); }),
        ];
        foreach (var (name, step) in steps)
        {
            await CloseStepAsync(closing, name, step);
        }
    }

    // Look for a newer version at startup and periodically while the desktop runs. An instance
    // on explicit roots is automation and stays off the network.
    // Only an installed tool can replace itself: packages are downloaded with progress and installed
    // locally before exiting, so restart only rewires the staged folder and relaunches immediately.
    private AppUpdateService StartAppUpdate(OwnedDesktopState state)
    {
        var shell = state.Shell;
        var updateLauncher = options.Developer ? null : DesktopIntegration.InstalledLauncher(AppContext.BaseDirectory, OperatingSystem.IsWindows());
        var updateDotnet = DesktopUpdateInstaller.DotnetPath();
        var runningVersionDir = updateLauncher is null ? null
            : DesktopUpdateStager.InstalledVersionDirectory(AppContext.BaseDirectory, AppUpdateService.PackageId, OperatingSystem.IsWindows());
        var selfUpdate = updateLauncher is not null && updateDotnet is not null && File.Exists(updateLauncher);
        if (state.Roots.Home is null && !options.Developer)
            _ = Task.Run(() => DesktopUpdateInstaller.CleanupStaleArtifacts(options.DataRoot, updateLauncher, runningVersionDir, AppUpdateService.PackageId));
        var stager = !selfUpdate ? null : new DesktopUpdateStager(AppUpdateService.PackageId, options.DataRoot, updateLauncher!, updateDotnet!, runningVersionDir);
        var service = state.Roots.Home is not null ? new AppUpdateService() : new AppUpdateService(DesktopCommandLine.Version)
        {
            Installed = DesktopUpdateInstaller.ConsumeResult(options.DataRoot),
            Prepare = stager is null ? null : stager.StageAsync,
            ApplyStaged = !selfUpdate ? null : staged =>
            {
                // The entry of the desktop is one for the computer; the application starts again on its profile.
                if (!DesktopUpdateInstaller.StartApply(options.DataRoot, options.IntegrationRoot ?? options.DataRoot, staged,
                    DesktopCommandLine.RelaunchArguments(options))) return false;
                // The workspace exits in its own way, with its questions; the configuration editor has none to ask.
                if (shell.HasWorkspace) shell.RequestUserExit();
                else shell.RequestExit(confirmed: true);
                return true;
            },
            CancelApply = () => DesktopUpdateInstaller.Cancel(options.DataRoot),
        };
        service.Start();
        return service;
    }

    private async ValueTask RunConfigRecoveryAsync(OwnedDesktopState state)
    {
        // No host yet: the page gets the configuration editor alone. Saving a valid file starts the
        // application as if it had been valid from the start; leaving closes the window.
        state.Mark("configuration recovery");
        var repaired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryBuilder = new NeoRpcBuilder(state.Chrome.Authorize(new NeoRpcOptions
        {
            ContractHash = NeoRpcGeneratedContract.Hash, Release = true,
            DiagnosticSink = new DesktopRpcDiagnostics(), ErrorMappers = [new DesktopRpcExceptionLog()], InvocationTimeout = DesktopRpcDiagnostics.InvocationTimeout,
        }));
        state.Chrome.AddHandlers(recoveryBuilder);
        recoveryBuilder.AddBootService(new BootService(developer: options.Developer) { Masker = logCapture?.Masker, RememberAppearance = state.RememberAppearance, RememberWindowAppearance = state.RememberWindowAppearance, ScenesDisabled = options.NoScenes });
        recoveryBuilder.AddStartupConfigService(new StartupConfigService(state.ConfigRecovery)
        {
            Continue = () => repaired.TrySetResult(), Exit = () => state.Shell.RequestExit(confirmed: true),
        });
        recoveryBuilder.AddDesktopShellService(new DesktopShellService(state.Shell));
        // The configuration editor is in the main window alone.
        recoveryBuilder.AddWindowsService(new WindowsService());
        recoveryBuilder.AddColorSchemesService(new ColorSchemesService(options.CatalogRoot));
        // A file written by a newer version is the usual reason an installed one cannot read it: the
        // editor says when a newer version is published, and can install it.
        state.AppUpdate = StartAppUpdate(state);
        recoveryBuilder.AddAppUpdateService(state.AppUpdate);
        await using (var recoveryRpc = recoveryBuilder.Build())
        {
            await using (NeoRpcViewBinding.Bind(recoveryRpc, state.View))
            {
                await state.View.NavigateAsync(ApplicationDocument);
                await Task.WhenAny(repaired.Task, state.CloseRequested.Task);
                // Back to the start-up screen while the host starts: the editor is gone before its bridge is.
                if (!state.CloseRequested.Task.IsCompleted)
                {
                    await state.View.NavigateAsync(StartupDocument);
                }
            }
        }
        if (!state.CloseRequested.Task.IsCompleted) StartHost(state);
    }

    private async ValueTask AttachWorkspaceAndRpcAsync(OwnedDesktopState state)
    {
        await AwaitOwnedAsync(_hostCreation!, state.Window!);
        var host = await _hostCreation!;
        state.Mark("host created");
        state.StartupStatus.Text = "Preparing the window…";
        AttachHostAlertsAndLifecycle(state, host);
        if (!state.CloseRequested.Task.IsCompleted)
        {
            await ConfigureWorkspaceServicesAsync(state, host);
            // Wait briefly for parallel JSON metadata warmup if still finishing so UI-thread RPC registration stays instant.
            await state.RpcWarmup;
            var rpc = BuildWorkspaceRpc(state, host);
            await BindWorkspaceViewAsync(state, host, rpc);
        }
        else state.WorkspacePrepared.TrySetResult();
    }

    private static ValueTask<IReadOnlyList<string>> SessionsWaitingAsync(CodeAltaHost host)
        => host.ListSessionsWaitingForPersonAsync();

    private void AttachHostAlertsAndLifecycle(OwnedDesktopState state, CodeAltaHost host)
    {
        var window = state.Window!;
        var windows = state.DesktopWindows!;
        var shell = state.Shell;
        var chrome = state.Chrome;
        var sessionBrowsers = state.Browsers!;

        DesktopPlugins.LogStartupDiagnostics(host.PluginRuntime);
        if (host.PluginRuntime.LastInventory is { } inventory)
            state.PluginUi.NotifyPendingApprovals(inventory.Entries.Count(entry => entry.Admission is
                ExternalPluginAdmission.ApprovalRequired or ExternalPluginAdmission.ConfiguredRevisionChanged
                or ExternalPluginAdmission.Modified or ExternalPluginAdmission.Interrupted));
        if (DesktopPlugins.DescribeStartupFailures(host.PluginRuntime.Diagnostics) is { } pluginFailures) state.PluginUi.NotifyProblem(pluginFailures);
        // A session whose background job runs is at work too: exiting ends the command.
        shell.RunningSessions = host.RuntimeService.CountSessionsAtWork;
        void ForgetMcpActivity(string sessionId)
            => host.PluginRuntime.ActivePlugins.Select(static item => item.Instance).OfType<CodeAlta.Plugin.Mcp.McpPlugin>()
                .FirstOrDefault()?.ForgetSessionActivity(sessionId);
        host.RuntimeService.SessionRewound += ForgetMcpActivity;
        host.RuntimeService.SessionDeleted += ForgetMcpActivity;
        // A session that is deleted takes its browser tabs and UI tools with it.
        host.RuntimeService.SessionDeleted += sessionId =>
        {
            state.BrowserHost.ReleaseTools(sessionId);
            state.UiSessions.Forget(sessionId);
            _ = sessionBrowsers.ForgetAsync(sessionId);
        };
        // What the browsers of sessions that are gone kept, deleted while CodeAlta did not run or by their retention.
        _ = SweepBrowsersAsync(host.AgentSessionCatalog, sessionBrowsers);
        state.SessionTaskbarProgress = DesktopWindowsTaskbarProgress.StartIfAvailable(window, chrome.Services.WindowPolish, host.RuntimeService);
        // A session that is done or waits for the user while the application is in the background: a notification,
        // which opens the session, and the mark of the application, until a window has the focus again.
        var alertSurface = new DesktopTurnAlertSurface(window, chrome.Services, host.RuntimeService,
            async _ => await SessionsWaitingAsync(host), () => shell.TurnAlerts, () => windows.AnyFocused,
            DesktopTurnAlertSurface.CanNotify(OperatingSystem.IsMacOS() ? DesktopIntegration.MacRunningBundleIdentifier() : null));
        // A session whose turn ended while the user looked elsewhere is marked in the Explorer until its tab is in front
        // of a pane of a window that has the focus.
        var unreadSessions = state.UnreadSessions = new DesktopUnreadSessions(windows.SessionsInView);
        windows.ViewChanged += unreadSessions.Look;
        state.SessionTurnAlerts = new DesktopTurnAlerts(alertSurface, DesktopTurnAlerts.Period, unreadSessions);
        // What an automation whose run ended, a plugin or a script tells the user goes the same way: a notification of the
        // system while the application is in the background, a notice in the window otherwise.
        var notices = state.Notices = new DesktopNotices(alertSurface, state.PluginUi.ShowNotice);
        state.PluginUi.Notices = notices;
        // An error of the log marks Settings in the window.
        if (logCapture is not null) logCapture.UnseenErrorChanged += shell.NotifyLogErrors;
        // A use of a secret that asks before use waits for the user while the application is in the background: a notification,
        // which brings the window and its prompt back.
        // The prompt of the page reads them again at each change.
        _ = host.Credentials is { } promptedCredentials ? new DesktopSecretPrompts(alertSurface, promptedCredentials) : null;
        if (host.Credentials is { } watchedCredentials) watchedCredentials.PendingUsesChanged += (_, _) => shell.NotifySecretsPending();
        chrome.Services.Notifications.Activated += (_, activation) =>
        {
            if (DesktopTurnAlerts.SessionOf(activation) is { } notifiedSession) shell.ShowSession(notifiedSession);
            else if (DesktopSecretPrompts.IsPrompt(activation, out var askingSession) || DesktopNotices.IsNotice(activation, out askingSession))
            {
                if (askingSession is not null) shell.ShowSession(askingSession);
                else shell.Show();
            }
        };
        shell.HasWorkspace = true;
    }

    private async ValueTask ConfigureWorkspaceServicesAsync(OwnedDesktopState state, CodeAltaHost host)
    {
        var roots = state.Roots;
        var windows = state.DesktopWindows!;
        var shell = state.Shell;
        var ui = state.Ui;
        var uiSessions = state.UiSessions;
        var browserHost = state.BrowserHost;
        var browsers = state.Browsers;

        var epoch = state.Epoch = Guid.NewGuid().ToString("D");
        var usage = new ProviderUsageService(new CodeAltaConfigStore(state.Catalog), options.CatalogRoot, epoch,
            host.ModelProviderRegistry.SecretIssued, host.ModelProviderRegistry.BoundSecrets)
        {
            RegisteredProviders = () => host.ModelProviderRegistry.ListProviders(),
        };
        Volatile.Write(ref state.ProviderUsage, usage);
        // The hosts of the sessions the window shows: the host of this process, and one per paired machine, which the
        // fleet of the instance adds and removes.
        var sessionHosts = state.SessionHosts = new SessionHosts.SessionHostRegistry(new SessionHosts.LocalSessionHost(host));
        // The paired machines, the sessions agents start on them and the CodeAlta Servers of this instance: wired here,
        // started once the window shows the application, with no key and no network for a profile that stays local.
        // The model host of this computer: its node API offers its servers to the paired computers too. An instance on
        // explicit roots (automation, tests) runs none and downloads nothing.
        var localModelHost = roots.Home is null ? CodeAlta.Fleet.FleetModelHosts.Create(host.CatalogOptions, serversOutliveHost: false) : null;
        var fleetStartup = Fleet.DesktopFleetStartup.Create(host, sessionHosts, Environment.MachineName, DesktopCommandLine.Version, privateNetworks: state.PrivateNetworks,
            modelServers: localModelHost);
        var fleet = state.Fleet = fleetStartup.Fleet;
        state.PluginMachines.Attach(fleet, host);
        state.RemoteChildren = fleetStartup.RemoteChildren;
        var fleetServers = state.FleetServers = fleetStartup.Servers;
        var desktopNode = state.DesktopNode = fleetStartup.Node;
        // The model servers of this computer, and those of the paired machines. An instance on explicit roots
        // (automation, tests) runs none and downloads nothing.
        var modelServers = state.ModelServers = new ModelServers.DesktopModelServers(localModelHost, fleet, state.ModelServerTransports, new CodeAlta.Fleet.ModelServerProviderRefresh(host, null));
        modelServers.SaveLocalProvider = async (key, name, server, token) =>
        {
            var store = new CodeAltaConfigStore(host.CatalogOptions);
            ModelServers.DesktopModelServers.SaveLocalProviderDefinition(store, key, name, server);
            GlobalConfigService.ApplyProviders(store, host.ModelProviderRegistry, options.CatalogRoot, state.PluginProviderTypes, state.ModelsDev);
            await host.ModelProviderInitializationService.RefreshProviderAfterChangeAsync(new CodeAlta.Agent.ModelProviderId(key), token).ConfigureAwait(false);
        };
        _ = Task.Run(async () =>
        {
            try { await modelServers.StartAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        });
        // What a report of a problem needs to know of this computer: in the log of each start, and on Settings → About.
        var runtime = state.Environment.RuntimeInfo;
        var systemInfo = state.SystemInfo = new DesktopSystemInfo(localModelHost is null ? new CodeAlta.ModelServers.Hardware.HardwareProbe().ProbeAsync : localModelHost.GetHardwareAsync)
        {
            WebView = DesktopSystemInfo.DescribeWebView(runtime.BackendName, DesktopGtk.WebKitVersion?.ToString() ?? runtime.BrowserVersion), Displays = windows.DisplaysAsync,
            Plugins = () => host.PluginRuntime.ActivePlugins.OrderBy(static plugin => plugin.Origin == PluginOrigin.BuiltIn).Select(static plugin =>
                $"{plugin.Descriptor.DisplayName ?? plugin.Descriptor.RuntimeKey}{(plugin.Origin == PluginOrigin.BuiltIn ? "" : $" {plugin.Descriptor.Version ?? "(no version)"}")}"),
        };
        _ = systemInfo.LogAsync();
        // The bookmarks of the sessions of this instance, in its database. A bookmarked session is kept by the
        // retention of sessions, which deletes nothing before the bookmarks were read.
        var bookmarks = state.Bookmarks = new CodeAlta.Catalog.Bookmarks.BookmarkService(host.ApplicationDatabase,
            new CodeAlta.Catalog.Bookmarks.SessionJournalBookmarks(host.SessionViewCatalog.JournalStore.CreateSessionStore()));
        state.BookmarkLife = new DesktopBookmarks(bookmarks, host.RetentionProtection, host.RuntimeService);
        var retention = state.Retention = new DesktopSessionRetention(host, epoch);
        // The git worktrees sessions can work in: created with a session, listed and removed from the changes of a project.
        var worktreeConfig = state.WorktreeConfig = new CodeAltaConfigStore(host.CatalogOptions);
        var worktrees = state.Worktrees = new CodeAlta.Catalog.Worktrees.GitWorktreeService(host.CatalogOptions, worktreeConfig);
        var workspace = state.Workspace = new WorkspaceService(sessionHosts, host, epoch, worktrees, fleet.Locations);
        // The work the first page does not need waits until the window shows the application.
        var shown = state.Shown = new DesktopStartupGate();
        workspace.Served = shown.WorkspaceServed;
        // Until then, a list of sessions rebuilt from the journals (the first start, after a repair) is counted on the start-up screen.
        var journalStore = host.SessionViewCatalog.JournalStore;
        journalStore.RebuildProgress = (done, total) => state.StartupStatus.Text = $"Rebuilding the session list… {done:N0} of {total:N0}";
        _ = shown.Shown.ContinueWith(_ =>
        {
            journalStore.RebuildProgress = null;
            state.Mark("application shown, the work after the start begins");
        }, TaskScheduler.Default);
        // The paired machines are reached once the window shows the application.
        _ = shown.Shown.ContinueWith(_ => fleetStartup.StartRemoteChildren(), TaskScheduler.Default);
        _ = shown.Shown.ContinueWith(_ => fleetStartup.StartAsync(CancellationToken.None), TaskScheduler.Default).Unwrap();
        state.Operations = new SessionOperationsService(sessionHosts, host.Commands, epoch) { RemoteControlChanged = shell.NoteRemoteControl };
        if (shell.ReconnectRemoteControl) DesktopRemoteControl.Reconnect(host.Commands, shell);
        // The reviews of the user: comments on plans, files and changes, kept per checkout in the state folder.
        var reviewService = state.ReviewService = new CodeAlta.Catalog.Reviews.ReviewService(host.CatalogOptions.StateRoot);
        workspace.ProjectDeleted = projectId => reviewService.DeleteProject(projectId);
        // A session that reviews before commit may commit the work tree its last review approved.
        host.RuntimeService.Reviews = reviewService;
        var asks = state.Asks = new SessionAsksService(sessionHosts, epoch, reviewService, host.ProjectCatalog);
        state.PluginAsks.Attach(host.Commands.Asks, asks, epoch);
        state.PluginPermissions.Attach(host.RuntimeService.Permissions);
        var reminders = state.Reminders = new ReminderService(host.WorkspaceReads, host.Commands, host.RuntimeService, epoch, host.RetentionProtection);
        var changesView = state.ChangesView = new DesktopChangesView();
        // The space the window shows, and what a command asks of it. A catalog that never had spaces
        // gets its first ones before the page reads them.
        var spaceView = state.SpaceView = new DesktopSpaceView();
        state.Operations.SubAgentsStopped = spaceView.NotifySessionsChanged;
        try { await host.SpaceCatalog.SeedAsync(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The window then has the default space alone. */ }
        var editorView = state.EditorView = new DesktopEditorView();
        // A request goes to the window that has its tab, else to the one of the session that asked, else to the main one.
        changesView.Router = (tab, session) => windows.Route(tab, null, session);
        editorView.Router = windows.Route;
        // Each window shows its space; what is "the space the window shows" is the one of the window used last.
        spaceView.FocusedLabel = () => windows.FocusedLabel;
        spaceView.ShownChanged += windows.SetShownSpace;
        // The sessions of the tabs of the secondary windows are protected before their pages claim them.
        retention.ProtectionRpc.HostHeld = windows.SecondarySessions;
        // A session open in a tab holds its lease; one no tab shows lets it go once it is idle.
        spaceView.OpenSessionsChanged += host.RuntimeService.SetShownSessions;
        // A session another process wrote, runs or released: the windows read the sessions again.
        if (host.ExternalSessions is { } externalSessions) externalSessions.Changed += (_, _) => spaceView.NotifySessionsChanged();
        // A paired machine that changes its sessions or its state: the windows read the sessions again.
        fleet.Changed += spaceView.NotifySessionsChanged;
        // A session that got or lost its unread mark: the windows read what the sessions do again.
        state.UnreadSessions.Changed += spaceView.NotifyActivityChanged;
        host.RuntimeService.SessionDeleted += state.UnreadSessions.Forget;
        state.Canvases?.Attach(host.PluginRuntime, () => spaceView.ShownSpaceId);
        // The project the catalog lists for a folder; null for none.
        async Task<string?> ProjectIdOfAsync(string projectPath, CancellationToken token)
        {
            var full = Path.GetFullPath(projectPath);
            return (await host.ProjectCatalog.LoadAsync(token).ConfigureAwait(false))
                .FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate.ProjectPath)
                    && string.Equals(Path.GetFullPath(candidate.ProjectPath), full, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        // A plugin works for a session under the identity of its space, and for the window under the one shown,
        // with the CLI profiles of the project it works on.
        state.PluginIdentities.Attach(
            (sessionId, token) => sessionId is null
                ? host.Identities.ResolveSpaceAsync(spaceView.ShownSpaceId ?? CodeAlta.Catalog.SpaceDescriptor.DefaultId, token)
                : host.RuntimeService.GetSessionIdentityAsync(sessionId, token),
            async (projectPath, token) => await host.Identities.ResolveAsync(null, await ProjectIdOfAsync(projectPath, token).ConfigureAwait(false), token).ConfigureAwait(false),
            async (projectPath, token) => await host.Identities.ResolveAsync(spaceView.ShownSpaceId ?? CodeAlta.Catalog.SpaceDescriptor.DefaultId,
                await ProjectIdOfAsync(projectPath, token).ConfigureAwait(false), token).ConfigureAwait(false));
        Action<IDictionary<string, string>>? applyProxy = options.Network is { Sandboxed: false } network ? network.Proxy.ApplyTo : null;
        state.SystemEnvironment = new DesktopSystemEnvironment(state.SystemVariables, applyProxy, host.RuntimeService.ChangeProcessEnvironment);
        var terminals = state.Terminals = new Terminals.DesktopTerminals(DesktopCommandLine.Version, Path.Combine(options.DataRoot, "terminal"))
        {
            Network = applyProxy,
            SystemVariables = state.SystemVariables,
            // A terminal of the window has the identity of the space it shows, with the CLI profiles of the project it
            // is listed under; one a session opens, the environment of the session's commands.
            Identity = request => request.Agent && request.SessionId is { } owner
                ? host.RuntimeService.GetSessionProcessEnvironmentAsync(owner).GetAwaiter().GetResult()
                : host.Identities.ResolveAsync(spaceView.ShownSpaceId ?? CodeAlta.Catalog.SpaceDescriptor.DefaultId, request.ProjectId).GetAwaiter().GetResult().Environment,
        };
        shell.BusyTerminals = () => terminals.Busy;
        // The definitions are shared with every instance; what ran is this instance's. The developer
        // instance starts paused, so that it does not run again what the normal one already runs.
        var automationRunner = state.AutomationRunner = new Automations.AutomationRunner(host);
        var automations = state.Automations = new Automations.AutomationService(host.CatalogOptions.ConfigPath, token => host.ProjectCatalog.LoadAsync(token),
            new Automations.AutomationStateStore(Path.Combine(host.CatalogOptions.StateRoot, "automations.json"), pausedByDefault: options.Developer),
            automationRunner, TimeProvider.System, TimeZoneInfo.Local, new Automations.GitAutomationFeed(),
            () => [.. (host.PluginRuntime?.ActivePlugins ?? []).Select(static plugin => plugin.Instance).OfType<CodeAlta.Plugins.Abstractions.IIssueEventSource>()],
            // A command runs with the identity of the space its runs go to (AutomationRunner): the space of its project.
            new Automations.ShellAutomationCommands(projectId => host.Identities.ResolveAsync(null, projectId).GetAwaiter().GetResult().Environment),
            // An automation that runs a script is allowed with the script as the library holds it.
            entry => entry.Definition.Script is { } script ? host.CodeModeScripts.FindHash(script, entry.ProjectPath) : null)
        {
            // Jira and Slack, with the secrets of this computer, while the desktop runs; the hooks of a server go to its machines.
            Integrations = Automations.AutomationIntegrationOptions.ForHost(host.CatalogOptions.GlobalRoot, host.Credentials, host.ProjectCatalog.GetProjectSecretScope),
            // A run that ends tells the user when its automation asks for it.
            Notifications = state.Notices,
        };
        // The triggers of CodeAlta, and those the plugins give, as they run now.
        Automations.AutomationBuiltInSources.AddProjectTrigger(automations, host.ProjectCatalog);
        automations.Sources.Plugins = () => host.PluginRuntime?.GetAutomationTriggers() ?? [];
        // The archive policies of sessions, by their labels or by the automation that started them: a policy names an
        // automation by its id or its name, as the automations are now.
        state.ArchivePolicies = new DesktopSessionArchivePolicies(host, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
            automations.Snapshot.Entries.GroupBy(static entry => entry.Id, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.First().Definition.Name, StringComparer.Ordinal)),
            static line => LogManager.GetLogger("CodeAlta.Sessions").Info(line));
        // An automation of the user can run on a paired machine: it is copied there, and runs there while this
        // computer is closed. A profile that placed none makes no call and creates no key.
        // A machine of an organization this computer is not paired with gets it through its server, sealed for it.
        var placement = state.Placement = new Fleet.DesktopAutomationPlacement(automations, fleet.Find, host.CatalogOptions.FleetRoot, () => fleet.DeviceId, fleet.SignAutomation)
        {
            ServerRoute = fleetServers is null ? null : fleetServers.AutomationRoute,
            // An automation that runs on the machines with some tags is given to every node of its server that has them.
            PoolMachines = fleetServers is null ? null : fleetServers.PoolMachines,
            SignRun = fleet.SignAutomationRun,
            // Pausing every automation pauses those on machines too; a developer instance starts paused and leaves them.
            PausesPlaced = !options.Developer,
        };
        automations.Placement = placement;
        // An automation of a team another maintainer gave is opened here in the editor, recorded as given at its version.
        if (fleetServers is not null) fleetServers.Handover = new Fleet.DesktopAutomationHandover(automations, token => host.ProjectCatalog.LoadAsync(token)) { Placement = placement };
        fleet.Changed += placement.Poke;
        if (fleetServers is not null) fleetServers.Changed += placement.Poke;
        // A host that has the user review the commands of its sessions lets no session type in a terminal, nor
        // give an automation a command to run.
        // A host that started its plugins builds one again while it runs, and tells the page when it did. Building
        // and loading a plugin runs code: a host that has the user review the commands of its sessions does not let
        // a session do it with an alta command.
        if (state.PluginAlta is not null) host.PluginRuntime.Changed += (_, _) => shell.NotifyPluginsChanged();
        var management = state.PluginManagement = new PluginsService(host.ProjectCatalog, epoch, host.PluginRuntime)
        {
            ProviderTypes = state.PluginProviderTypes,
            Sessions = host.RuntimeService.ListOverview,
            Verifier = host.Credentials?.Verifier,
            ShowReview = session => state.DesktopSettings.Open("plugins", null, session),
            Notify = shell.NotifyPluginsChanged,
        };
        var pluginWorkshop = state.PluginAlta is null || options.ReviewOwnedCommandPermissions ? null : DesktopPlugins.Workshop(host.PluginRuntime, editorView, management);
        // The tasks and the plans of the projects: files of each project, and the sessions of this instance that proposed or run them.
        var workItems = state.WorkItems = new CodeAlta.Catalog.WorkItems.WorkItemService(worktreeConfig, host.CatalogOptions.StateRoot);
        // A plan that is deleted takes its review with it.
        workItems.PlanDeleted += (project, folder, path) => ReviewsService.ForgetPlan(reviewService, host.Commands.Asks, project, folder, path);
        // The user guide that ships beside the application: the Documentation tab shows it, and agents read it.
        var documentation = state.Documentation = new CodeAlta.Catalog.Documentation.ShippedDocumentation(
            new CodeAlta.Orchestration.Runtime.SystemPrompts.FileSystemPromptContentLocator().GetRoots(new()).ShippedUserGuideRoot);
        var documentationView = state.DocumentationView = new DesktopDocumentationView { Router = (tab, session) => windows.Route(tab, null, session) };
        // `alta artifact open`: the tab of an artifact, in the window of the session that asks.
        var artifactTabs = state.ArtifactTabs = new Artifacts.DesktopArtifactTabs
        {
            Router = (tab, session) => windows.Route(tab, null, session),
            CallerSpaceOf = async (sessionId, token) => sessionId is null
                ? null
                : await host.RuntimeService.GetSessionSpaceIdAsync(sessionId, token).ConfigureAwait(false),
            IsViewLive = token => state.ArtifactViews.Find(token) is not null,
        };
        // The local search of the window: the sessions of this instance, the guide, the skills, the tools and the plugins.
        // Its indexer waits a little before its first pass, so it does not slow the start.
        var search = state.Search = Search.DesktopSearch.Start(host, state.SearchRelay, DesktopPlugins.CreateJournalCatalog(host.CatalogOptions), documentation,
            options.OtherToolsHome,
            DesktopPlugins.ForWindow(ui, uiSessions, options.ReviewOwnedCommandPermissions, search: state.SearchRelay, browser: browserHost, launch: options),
            options.ReviewOwnedCommandPermissions ? null : () => [.. ui.Tools.Select(static tool => (tool.Name, tool.Description))],
            static line => LogManager.GetLogger("CodeAlta.Search").Info(line), skillUsage: _skillUsage, mcpHome: options.McpHome);
        // When the global or a project's plans folder changes, refresh only the affected plan search source(s).
        void SignalPlanSources(string? projectId)
        {
            if (projectId is not null)
            {
                search.Indexer.Signal("plans:" + projectId);
                return;
            }

            foreach (var source in search.Sources.List())
            {
                if (source.Key.StartsWith("plans:", StringComparison.Ordinal))
                {
                    search.Indexer.Signal(source.Key);
                }
            }
        }
        state.SignalPlanSources = SignalPlanSources;
        workItems.PlansFolderChanged += SignalPlanSources;
        // Search by meaning: a model downloaded once the user turns it on, run in a worker process of its own. An
        // instance on explicit roots is automation and stays off the network: it has keyword search alone.
        if (roots.Home is null)
        {
            var searchLog = static (string line) => LogManager.GetLogger("CodeAlta.Search").Info(line);
            var embeddingInstaller = new Search.Embedding.EmbeddingInstaller(host.CatalogOptions.SearchCacheRoot, state.SherpaRuntime, handler: null);
            var workerFolder = Directory.CreateDirectory(host.CatalogOptions.SearchCacheRoot).FullName;
            search.AttachMeaning(new Search.DesktopSearchMeaning(search.Host, search.Indexer, embeddingInstaller, new Search.StoreMeaningVectors(search.Store, searchLog),
                load => new Search.Embedding.EmbeddingClient(() =>
                {
                    var worker = CodeAlta.NativeEngines.WorkerProcess.Start(Search.Embedding.EmbeddingWorker.Option, workerFolder, line => searchLog($"embedding worker: {line}"));
                    // The indexing is background work: the window, the sessions and a dictation go first.
                    worker.LowerPriority();
                    return worker;
                }, load), searchLog));
        }
        // The runs of scripts are kept with the results of their steps: one CodeAlta ended during is resumed from its card.
        _ = host.KeepCodeModeRunsAsync();
        // A session recorded for a project in a folder that is gone follows the project to its new folder (its file names it).
        host.FollowMovedProjectFolders();
        // The settings of the plugins: their values in config.toml, their changes told to them.
        var pluginSettings = new Settings.DesktopPluginSettings(() => host.PluginRuntime.ActivePlugins, state.PluginSettingsStore);
        host.PluginRuntime.Changed += (_, _) => pluginSettings.OnPluginsChanged();
        // Who this instance is to the others that share a repository.
        var instanceIdentity = state.InstanceIdentity = new InstanceIdentity(new CodeAltaConfigStore(host.CatalogOptions));
        // Under that id, the ready triggers take issues of GitHub and GitLab, and work items of Azure DevOps, with the account of the space of their runs.
        automations.Work = new Automations.RepositoryAutomationWork(() => instanceIdentity.InstanceId, automationRunner.EnvironmentAsync);
        var desktopSettings = state.DesktopSettings = new Settings.DesktopSettings(Settings.DesktopSettingsCatalog.Load(), Settings.DesktopSettingBindings.Create(new Settings.DesktopSettingSources
        {
            Config = new CodeAltaConfigStore(host.CatalogOptions), Shell = shell, Windows = windows, Search = search.Host, WorkItems = workItems, Instance = instanceIdentity,
            Credentials = host.Credentials, FleetMoves = fleet?.Moves, FleetNode = desktopNode,
            LoggingSaved = () => state.LoggingSaved?.Invoke(),
            ProxySaved = options.Network is { Sandboxed: false } savedNetwork ? () => savedNetwork.Refresh() : null,
        }))
        {
            // Settings is in the main window: a request brings it to the front.
            Router = _ => { shell.Show(); return Windows.DesktopWindows.MainLabel; },
            Log = static line => LogManager.GetLogger("CodeAlta.Settings").Info(line),
            Plugins = pluginSettings,
        };
        // Session scenes: catalog, hardened asset tokens, scoped preferences, trust store, and preview capture.
        var sceneStore = state.SceneStore = new Scenes.DesktopSceneStore(
            host.CatalogOptions,
            worktreeConfig,
            host.ProjectCatalog,
            host.SpaceCatalog,
            host.RuntimeService.SkillCatalog,
            shell,
            state.SceneResources,
            scenesDisabled: options.NoScenes,
            otherToolsHome: options.OtherToolsHome);
        if (!sceneStore.ScenesDisabled)
            await sceneStore.InitializeConfiguredHintAsync(CancellationToken.None);
        shell.ScenePreferencesChanged += sceneStore.NotifyPreferencesChanged;
        host.RuntimeService.SessionDeleted += sceneStore.ForgetSession;
        // The release notes of CodeAlta, read from GitHub for the life of the application: the window shows them, and
        // `alta release-notes` reads them; the dialog opens through the requests of Settings to the page.
        var releaseNotes = state.ReleaseNotes = new Rpc.DesktopReleaseNotes(new CodeAltaReleaseNotes(DesktopCommandLine.Version), DesktopCommandLine.Version, desktopSettings);
        var altaCommands = state.AltaCommands = DesktopAltaTools.Attach(host, reminders.Reminders, state.PluginAlta, changesView, editorView,
            new DesktopAltaTerminals(terminals, desktopSettings, acceptsInput: !options.ReviewOwnedCommandPermissions),
            new DesktopAltaAutomations(automations, host.ProjectCatalog, acceptsCommands: !options.ReviewOwnedCommandPermissions, placement,
                fleetServers is { } waitingServers ? waitingServers.WaitingRunsAsync : null), worktrees, pluginWorkshop, workItems, new DesktopAltaAppearance(shell), spaceView,
            // A command a session starts in the background, what it types in a terminal, the command it gives an
            // automation and the plugin it builds are reviewed by nobody: only a session whose requests are all
            // approved does any of it. A caller that is no session (a client of the MCP server) has the policy
            // of the application.
            new AltaCommandReviewPolicy(AcceptsCommands: !options.ReviewOwnedCommandPermissions)
            {
                AcceptsCommandsOf = sessionId => host.RuntimeService.GetPermissionPolicy(sessionId ?? string.Empty) == SessionPermissionPolicy.Approve,
            },
            // The tabs plugins provide: only a host that started its plugins has them.
            state.Canvases is null ? null : new DesktopAltaCanvases(state.Canvases), documentation, documentationView, bookmarks, search, reviewService,
            new RuntimeAltaReviewPolicy(host.RuntimeService), new Windows.DesktopAltaWindows(windows), desktopSettings,
            // `alta session move`: the sessions of this computer and of its paired machines go from one to another.
            fleet?.Moves is { } fleetMoves ? new Fleet.DesktopAltaMachineMoves(fleetMoves, fleet, host) : null,
            // `alta fleet`: the machines, the servers, the moves and where the automations run, as the window shows them.
            fleet is null ? null : new Fleet.DesktopAltaFleet(fleet, fleet.Moves?.MachineName ?? Environment.MachineName, DesktopCommandLine.Version)
            {
                Servers = fleetServers, Moves = fleet.Moves, Automations = automations, Placement = placement, Host = host,
            }, releaseNotes,
            // `alta llama`: the llama.cpp servers of this computer and of the machines it manages.
            modelServers is null ? null : ModelServers.DesktopAltaModelServers.Of(modelServers, host.RuntimeService),
            // `alta provider refresh`: the providers of config.toml, applied again as Save and apply does.
            new DesktopAltaProviderConfiguration(new CodeAltaConfigStore(host.CatalogOptions), host.ModelProviderRegistry, options.CatalogRoot,
                state.PluginProviderTypes, state.ModelsDev, () => _copilotPolicies?.RefreshSoon()), state.Notices, artifactTabs,
            new Scenes.DesktopAltaScenes(sceneStore), usage, state.SystemEnvironment);
        // A script of an automation without a model runs with these commands, as the automation allows them.
        // The person's other computers read the sessions of this one with its alta commands (sessions.read of the node API).
        desktopNode?.AttachAlta(async (args, maxBytes, token) =>
        {
            var (exitCode, jsonl, truncated, error) = await AltaPersonCommands.RunAsync(altaCommands, args, maxBytes, token).ConfigureAwait(false);
            return new CodeAlta.Fleet.NodeApi.FleetNodeAltaResult(exitCode, jsonl, truncated, error);
        });
        automationRunner.Unattended = DesktopUnattendedScripts.Create(altaCommands, host, state.Notices);
        search.AttachCommands(altaCommands);
        search.AttachSettings(desktopSettings);
        state.ProjectOpening.Attach(async arguments => await altaCommands.InvokeAsync(arguments).ConfigureAwait(false));
        shell.DeepLinksPolicyBlockedBy = () => fleetServers?.DeepLinksBlockedBy();
        // Do not register before the policy reader is ready. Joining/leaving a server or revocation
        // also changes the effective policy, even without receiving a new signed document.
        shell.DeepLinksDisabled = state.DeepLinks.InvalidateExternalRequests;
        if (fleetServers is not null) fleetServers.Changed += () => _ = Task.Run(shell.SyncDeepLinksRegistration);
        _ = Task.Run(shell.SyncDeepLinksRegistration);
        state.DeepLinks.Attach(new DesktopDeepLinkHost
        {
            IsEnabled = () => shell.DeepLinks,
            PolicyBlockedBy = () => fleetServers?.DeepLinksBlockedBy(),
            LoadProjects = host.ProjectCatalog.LoadAsync,
            LoadSpaces = host.SpaceCatalog.LoadAsync,
            ProjectLastUsedUtc = async token =>
            {
                var snapshot = await host.WorkspaceReads.ReadSnapshotAsync(token).ConfigureAwait(false);
                var latest = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
                foreach (var session in snapshot.Sessions)
                {
                    var recordedProjectId = snapshot.SessionHeaders.TryGetValue(session.SessionId, out var header) ? header.ProjectRef : null;
                    if (ProjectCatalog.ResolveSessionProject(recordedProjectId, session.WorkspacePath, snapshot.Projects) is not { } owner) continue;
                    if (!latest.TryGetValue(owner.Id, out var current) || session.UpdatedAt > current) latest[owner.Id] = session.UpdatedAt;
                }
                return latest;
            },
            ReadRepositoryKey = CodeAlta.Catalog.SessionMoves.RepositoryKey.ReadAsync,
            InvokeAlta = async arguments => await altaCommands.InvokeAsync(arguments).ConfigureAwait(false),
        });
        // The clients of the MCP server run the same commands, as callers that belong to no session.
        Volatile.Write(ref state.AltaTool, Mcp.DesktopMcpTools.Alta(altaCommands, roots.Project, shell.NotifySessionsChanged));
        uiSessions.WorkFolder = (sessionId, token) => SessionFolderAsync(host, sessionId, token);
        // A session whose commands the user reviews does not drive the window, where the review is answered.
        uiSessions.Reviewed = sessionId => host.RuntimeService.GetPermissionPolicy(sessionId) != SessionPermissionPolicy.Approve;
        // Nor does a session without the shell: the window has terminals and the settings that turn the shell back on.
        uiSessions.ShellTurnedOff = async (sessionId, token) =>
            (await host.RuntimeService.GetDisabledToolsAsync(sessionId, token).ConfigureAwait(false)).Contains(CodeAlta.Orchestration.Runtime.SystemPrompts.PromptToolConditions.ShellCommand);
        // Nor does a sandboxed session: the window is outside its sandbox.
        uiSessions.Sandboxed = async (sessionId, token) => (await host.RuntimeService.GetSessionSandboxAsync(sessionId, token).ConfigureAwait(false)).IsSandboxed;
        // Nor does a confidential or external-context-tainted session: it must not operate person-only memory/approval controls.
        uiSessions.ConfidentialOrTainted = async (sessionId, token) =>
        {
            var session = await host.RuntimeService.TryGetResumableSessionAsync(sessionId, token).ConfigureAwait(false);
            if (session is null) return false;
            var principal = await host.RuntimeService.ResolveSessionMemoryPrincipalAsync(session, null, token).ConfigureAwait(false);
            return principal.IsConfidential || principal.IsTainted;
        };
        // Only sessions that are actively running right now block person-only memory actions; idle sessions keep
        // their UI tools for later turns without blocking the user.
        uiSessions.SessionRunning = sessionId => (host.RuntimeService.IsSessionActivelyRunning(sessionId, out var title), title);
        // The browser of a session works in its folder, keeps to its sandbox, asks its user on its card, and never
        // reaches the ports of CodeAlta.
        browserHost.WorkFolder = (sessionId, token) => SessionFolderAsync(host, sessionId, token);
        browserHost.Sandbox = async (sessionId, token) => DesktopBrowser.Sandbox(await host.RuntimeService.GetSandboxReachAsync(sessionId, token).ConfigureAwait(false));
        // The built-in browser has no way to keep to the network of a sandbox: a sandboxed session gets no view of it.
        if (browsers is not null) browsers.Sandboxed = async (sessionId, token) => (await host.RuntimeService.GetSessionSandboxAsync(sessionId, token).ConfigureAwait(false)).IsSandboxed;
        browserHost.RequestPermission = async (sessionId, request, token) => await host.RuntimeService.Permissions.RequestForSessionAsync(sessionId, request, token).ConfigureAwait(false);
        // fill_login types a sign-in the user shared for the site of the tab, after the card of the session.
        browserHost.SignIn = (sessionId, origin, signInId, token) =>
            DesktopSignIns.FillAsync(host.Credentials, host.RuntimeService.Permissions.RequestForSessionAsync, sessionId, origin, signInId, token);
        var mcpPort = Mcp.DesktopMcpEndpoint.For(options).Port;
        // The port it listens on is read at each check: it is another one when the one asked for was taken, and
        // after a restart of the server.
        browserHost.ReservedPorts = () => DesktopBrowser.ReservedPorts(mcpPort, state.Mcp?.ListeningPort, [.. state.McpPorts.Current(), .. browserHost.DebuggingPorts]);
        // The UI tools and the browser tools have the same names: a session has one set or the other.
        browserHost.Activated = sessionId => uiSessions.Set(sessionId, active: false);
        uiSessions.Activated = browserHost.ReleaseTools;
        host.RuntimeService.IsDesktopUiActive = uiSessions.IsActive;
        automations.Start();
        placement.Start();
        state.WorkspacePrepared.TrySetResult();
    }

    private NeoRpcHost BuildWorkspaceRpc(OwnedDesktopState state, CodeAltaHost host)
    {
        var application = state.Application;
        var roots = state.Roots;
        var catalog = state.Catalog;
        var chrome = state.Chrome;
        var shell = state.Shell;
        var windows = state.DesktopWindows!;
        var epoch = state.Epoch;
        var sessionHosts = state.SessionHosts;
        var fleet = state.Fleet;
        var fleetServers = state.FleetServers;
        var spaceView = state.SpaceView;
        var workItems = state.WorkItems;
        var worktrees = state.Worktrees;
        var search = state.Search!;
        var altaCommands = state.AltaCommands;

        // Leave room for ordinary pasted images and their base64/JSON overhead.
        // Owned-only host-wide inbound UTF-8 framing cap, not a per-image/response limit.
        var builder = new NeoRpcBuilder(chrome.Authorize(new NeoRpcOptions
        {
            ContractHash = NeoRpcGeneratedContract.Hash, Release = true, MaximumFrameBytes = 128 * 1024 * 1024,
            // A channel the limit refuses is refused after its handler ran, so the page cannot send it again:
            // the limit is far above what the page opens (the panes, the observations, the retention lifetime).
            // Two items wait for the page's acknowledgement at most: a slow page holds its stream back
            // instead of letting the items pile up in the host.
            MaximumChannelsPerSession = 512, MaximumUnacknowledgedChannelItems = 2,
            // The page waits for every call, so the calls it makes while the host is busy add up instead of
            // timing out: up to 32 open session panes and their observations must all wait, never be refused.
            MaximumConcurrentInvocations = 4096, MaximumConcurrentInvocationsPerSession = 2048,
            // Every pane reads the same commands: a command is not held to the eight calls at once NeoAstra
            // gives one by default, which a busy host with many tabs passes.
            DefaultCommandMaximumConcurrency = 1024,
            // The page is the application's own: when a busy host runs again, the frames it queued meanwhile are
            // admitted at once. The bounds that protect from a page that floods would refuse them, and close the
            // session of the page after enough refusals.
            RequestRatePerSecond = 100_000, RequestRateBurst = 1_000_000, AbuseClosureThreshold = 10_000,
            DiagnosticSink = new DesktopRpcDiagnostics(),
            // The exception of a command that failed is logged: the page only gets internal_error.
            ErrorMappers = [new DesktopRpcExceptionLog()], InvocationTimeout = DesktopRpcDiagnostics.InvocationTimeout,
        }));
        chrome.AddHandlers(builder);
        var configStore = new CodeAltaConfigStore(catalog);
        builder.AddStorageService(new StorageService(catalog, epoch, host.StartupScratchpadCleanup, state.Retention!.Service, host.ProjectCatalog));
        // The proxy: saved, applied at once, and checked through settings not saved yet.
        builder.AddNetworkService(options.Network is { Sandboxed: false } ownedNetwork
            ? new NetworkService(catalog, ownedNetwork, epoch)
            {
                SecretChanged = () => host.AgentHub.SecretMasker?.Refresh(), RestartAdvised = () => ownedNetwork.Proxy.RestartAdvised,
            }
            : new NetworkService());
        // The window can always answer a request: the setting changes while the host runs, and a send
        // started with it on goes on asking after it is turned off.
        builder.AddBootService(new BootService(epoch, commandReview: true, options.EnableOwnedUserInput, options.Developer)
        {
            RememberAppearance = state.RememberAppearance, RememberWindowAppearance = state.RememberWindowAppearance, ProviderSetup = NeedsProviderSetup(configStore), Closing = state.Closing,
            ScenesDisabled = options.NoScenes,
            ScenesDisabledProvider = () => state.SceneStore?.ScenesDisabled ?? options.NoScenes,
            ScenesConfiguredProvider = () => state.SceneStore?.HasConfiguredScenes() ?? false,
            SystemInfo = state.SystemInfo, Masker = logCapture?.Masker,
        });
        builder.AddDesktopShellService(new DesktopShellService(shell)
        {
            ForceExitHost = () => ForceExit(state.Closing, DescribeCurrentHost),
            Drops = state.FileDrops,
            // Only WebKitGTK needs the file-list fallback (both Wayland and X11). Keep native clipboard
            // reads unavailable to the page on platforms where the paste event already carries the files.
            Clipboard = OperatingSystem.IsLinux() ? chrome.Services.Clipboard : null,
            ResolveDeepLinkFolder = state.DeepLinks.ResolveFolderConfirmationAsync,
        });
        // The windows: which one a page is, the tabs it holds, the tabs it moves or drags to another one.
        builder.AddWindowsService(new WindowsService(windows, () => application.GetWindowCapability(NeoWindowCapability.Placement).IsSupported));
        builder.AddColorSchemesService(new ColorSchemesService(options.CatalogRoot));
        // The one of the configuration editor when the application started with it.
        state.AppUpdate ??= StartAppUpdate(state);
        builder.AddAppUpdateService(state.AppUpdate);
        builder.AddWorkspaceService(state.Workspace!);
        var machinesService = fleet is null ? new MachinesService() : MachinesService.Create(fleet, epoch, host.ProjectCatalog, host.ArtifactBrowser, host.WebPreviews);
        // This computer as a machine of the person's other computers: visible to them, its pairing links and its paired computers.
        machinesService.Node = state.DesktopNode;
        if (fleet is not null && fleetServers is not null)
        {
            // A machine this computer manages joins a server this computer owns, and is approved here.
            machinesService.ServerAddress = linkId => fleetServers.Connections.FirstOrDefault(connection => connection.Link.Id == linkId)?.Link.ShareableUrl;
            // A paired machine that is not on a server of this computer yet joins it from its page, or at the end of a setup over SSH.
            machinesService.ServersToJoin = fleetServers.ServersToJoin;
            // A machine of a team or of the organization lets in who its signed access document names.
            machinesService.OwnerOfMachine = fleetServers.OwnerOfMachineAsync;
            // The names of the people a machine lets in, from the servers this computer is linked to.
            machinesService.PersonNames = async token =>
            {
                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var connection in fleetServers.Connections)
                {
                    var people = await fleetServers.AccessCallAsync(connection.Link.Id, static (client, inner) => client.ListPeopleAsync(inner), token).ConfigureAwait(false);
                    foreach (var person in people.Items.Where(static person => person.Status == CodeAlta.Fleet.Protocol.FleetPersonStatuses.Active))
                        names[person.Id] = person.DisplayName;
                }

                return names;
            };
            machinesService.CreateJoinCode = async (linkId, token) => (await fleetServers.CreateEnrollmentTokenAsync(linkId, TimeSpan.FromMinutes(10),
                "Added from CodeAlta Desktop", token).ConfigureAwait(false)).Token;
            machinesService.ApproveDevice = async (linkId, machine, token) => await fleetServers.ApproveMachineAsync(linkId, machine, token).ConfigureAwait(false);
        }

        builder.AddMachinesService(machinesService);
        builder.AddModelServersService(state.ModelServers is null ? new ModelServersService() : new ModelServersService(state.ModelServers, epoch));
        // A secret set here is masked at once in the sessions of the host.
        builder.AddSecretsService(new SecretsService(new CodeAlta.Catalog.Secrets.LocalSecretStore(host.CatalogOptions.GlobalRoot), epoch,
            () => host.AgentHub.SecretMasker?.Refresh())
        {
            Credentials = host.Credentials,
            Spaces = host.SpaceCatalog,
            Config = new CodeAltaConfigStore(host.CatalogOptions),
            McpHome = options.McpHome,
            SystemEnvironment = state.SystemEnvironment,
        });
        builder.AddFleetServerService(fleetServers is null ? new FleetServerService() : new FleetServerService(fleetServers, epoch)
        {
            Spaces = host.SpaceCatalog, IsPaired = machineId => fleet?.Find(machineId) is { IsPaired: true },
            IsReachable = machineId => fleet?.Find(machineId) is not null, Fleet = fleet,
            PersonName = CodeAlta.Desktop.Fleet.PersonName.ReadOnce(),
            PrivateNetworks = state.PrivateNetworks,
            ChooseSavePath = shell.ChooseSavePathAsync,
        });
        builder.AddConfigurationService(new ConfigurationService(host.ModelProviderRegistry, host.PluginRuntime, new DesktopDefaultProvider(host.CatalogOptions), host.CatalogOptions)
        {
            PluginProviderTypes = state.PluginProviderTypes,
        });
        var applicationLogs = new ApplicationLogsService(logCapture, configStore, epoch);
        state.LoggingSaved = applicationLogs.Reload;
        builder.AddSettingsService(new SettingsService(state.DesktopSettings, epoch) { ResolveOtherTools = () => configStore.LoadOtherTools(options.OtherToolsHome) });
        builder.AddReleaseNotesService(new ReleaseNotesService(state.ReleaseNotes));
        var globalConfig = new GlobalConfigService(configStore, host.ModelProviderRegistry, options.CatalogRoot, epoch)
        {
            // The file may change the levels of the log or the plans folder: they are taken at once.
            // A provider added, removed or changed in the file can change the policy that applies.
            Saved = () => { applicationLogs.Reload(); _copilotPolicies?.RefreshSoon(); workItems.NotifyChanged(); state.SignalPlanSources(null); },
            ProvidersChanged = () => _copilotPolicies?.RefreshSoon(),
            SecretChanged = () => host.AgentHub.SecretMasker?.Refresh(),
            ProviderStates = () => host.ModelProviderInitializationService.CurrentStates,
            Spaces = host.SpaceCatalog,
            SessionSpace = (sessionId, token) => host.RuntimeService.GetSessionSpaceAsync(sessionId, token),
            PluginProviderTypes = state.PluginProviderTypes,
            AbortProviderRuns = host.RuntimeService.AbortRunsOfProvidersAsync,
            ModelCatalog = state.ModelsDev,
            RefreshProviderAfterSignIn = (key, token) =>
                host.ModelProviderInitializationService.RefreshProviderAfterChangeAsync(new CodeAlta.Agent.ModelProviderId(key), token),
        };
        // A plugin that starts, stops or is built again brings or takes its provider types: the running turns
        // of the providers that stop are stopped, then the providers are registered again.
        host.PluginRuntime.Changed += (_, _) => _ = globalConfig.ApplyPluginProviderChangesAsync();
        if (host.Credentials is { } credentials)
        {
            // A secret kept in a vault that can be given now (a vault unlocked, a secret bound, a use confirmed)
            // brings the providers that were left out for want of it.
            credentials.Changed += (_, change) => _ = globalConfig.ApplySecretsChangedAsync(change.Names);
            // If the deferred initial vault refresh finished before this handler attached, apply any newly read secrets once.
            if (host.InitialCredentialsRefresh.IsCompleted) _ = globalConfig.ApplySecretsChangedAsync([]);
            // A plugin that starts can bring the type of a provider: the vaults are read again.
            host.PluginRuntime.Changed += (_, _) => _ = credentials.RefreshAsync();
            // The vaults that are locked are asked to unlock once, after the window is shown and the initial read
            // settled, in the normal instance only.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                await host.InitialCredentialsRefresh.ConfigureAwait(false);
                try
                {
                    await credentials.UnlockAtStartAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    LogManager.GetLogger("CodeAlta.Credentials").Warn($"The vaults were not unlocked at start: {exception.Message}");
                }
            });
        }
        builder.AddGlobalConfigService(globalConfig);
        // The policy of the organization of a Copilot account is read again once it signs in or out.
        state.ProviderLogin = new ProviderLoginService(configStore, globalConfig, options.CatalogRoot, epoch, _ => _copilotPolicies?.RefreshSoon());
        builder.AddProviderLoginService(state.ProviderLogin);
        builder.AddProviderUsageService(state.ProviderUsage!);
        builder.AddManagedPolicyService(new ManagedPolicyService(host.RuntimeService.ManagedPolicies, _copilotPolicies, epoch));
        builder.AddSandboxSettingsService(new SandboxSettingsService(configStore, host.RuntimeService, host.Commands, host.ProjectCatalog, host.SpaceCatalog, epoch));
        // An instance on explicit roots is automation and stays off the network: it downloads no model.
        state.Speech = roots.Home is not null ? new SpeechService() : new SpeechService(catalog, epoch, state.SherpaRuntime);
        state.Speech.DictatingChanged += dictating => search.Meaning?.SetDictating(dictating);
        builder.AddSpeechService(state.Speech);
        builder.AddPseudonymizerService(roots.Home is null && _pseudonymizerModels is { } pseudonymizerModels ? new PseudonymizerService(pseudonymizerModels, epoch) : new PseudonymizerService());
        // On explicit roots the state is read and checked, and nothing is downloaded.
        state.ClaudeCli = new ClaudeCliService(catalog, epoch)
        {
            FindProvider = key => configStore.LoadGlobalProviderDefinitions(includeDisabled: true)
                .FirstOrDefault(definition => string.Equals(definition.ProviderKey, key, StringComparison.OrdinalIgnoreCase)) is { } definition
                ? new ClaudeCliProvider(definition.ProviderType, definition.Command, definition.ConfigDir) : null,
            DownloadAllowed = roots.Home is null,
        };
        builder.AddClaudeCliService(state.ClaudeCli);
        // A test or an authorization of a server starts it with the secrets a session gives it, and what fails is masked as the sessions are.
        state.McpServers = new McpServersService(host.ProjectCatalog, epoch, options.McpHome,
            new McpHostSecrets(host.ModelProviderRegistry.SecretIssued, host.ModelProviderRegistry.BoundSecrets, host.AgentHub.SecretMasker is { } hostMasker ? hostMasker.MaskText : null));
        builder.AddMcpServersService(state.McpServers);
        var agentPrompts = new AgentPromptsService(host.ProjectCatalog, epoch, userProfileRoot: options.OtherToolsHome);
        builder.AddAgentPromptsService(agentPrompts);
        // The standard launch has no explicit discovery home: common skills come from the profile, like the TUI. A
        // separate profile reads none of the home.
        var skills = new SkillsService(host.ProjectCatalog, host.SkillCatalog, options.OtherToolsHome, epoch)
        {
            // The skills MCP servers publish, beside the local ones.
            Mcp = () => host.PluginRuntime?.ActivePlugins.Select(static plugin => plugin.Instance).OfType<CodeAlta.Plugin.Mcp.McpPlugin>().FirstOrDefault(),
            McpHome = options.McpHome,
            Spaces = host.SpaceCatalog,
            // The skills a prompt names, as the runtime that sends it reads them.
            PromptSkills = host.RuntimeService.ListPromptSkillsAsync,
            PromptSkillAliases = host.RuntimeService.PromptSkillAliasesOf,
            SkillUses = spaceId => _skillUsage?.UsesFor(spaceId) ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
        };
        builder.AddSkillsService(skills);
        builder.AddPluginsService(state.PluginManagement);
        builder.AddApplicationLogsService(applicationLogs);
        state.Providers = new ModelCatalogService(host.ModelProviderRegistry, host.ModelProviderInitializationService, epoch, new DesktopDefaultProvider(host.CatalogOptions), state.ModelsDev);
        _ = state.Providers.StartInitialization(state.Shown.Shown); // Retained and joined by providers.DrainAsync.
        builder.AddModelCatalogService(state.Providers);
        builder.AddReminderService(state.Reminders!);
        builder.AddSessionRetentionProtectionService(state.Retention.ProtectionRpc);
        builder.AddAutomationsService(new AutomationsService(state.Automations!, host.ProjectCatalog, epoch, host.CodeModeScripts, state.Placement)
        {
            PublishTargets = fleetServers is { } publishing ? publishing.PublishTargetsAsync : null,
            TeamAutomations = fleetServers is { } teams ? teams.TeamAutomationsAsync : null,
            OpenTeamAutomation = fleetServers is { } opening ? opening.OpenTeamAutomationAsync : null,
        });
        var pullRequestPrompts = new CodeAlta.Catalog.PullRequests.PullRequestPromptCatalog(host.CatalogOptions);
        builder.AddPullRequestPromptsService(new PullRequestPromptsService(pullRequestPrompts, host.ProjectCatalog, epoch));
        var startPrompts = new CodeAlta.Catalog.StartPrompts.StartPromptCatalog(host.CatalogOptions);
        builder.AddStartPromptsService(new StartPromptsService(startPrompts, host.ProjectCatalog, epoch));
        builder.AddSnippetsService(new SnippetsService(host.SnippetCatalog, host.ProjectCatalog, host.SpaceCatalog, epoch));
        builder.AddScenesService(state.SceneStore is { } registeredScenes ? new ScenesService(registeredScenes, epoch) : new ScenesService());
        builder.AddSpacesService(new SpacesService(host.SpaceCatalog, spaceView, host.RuntimeService.ListOverview, () => SessionsWaitingAsync(host), epoch, id => host.Commands.MoveSpaceChatsAsync(id, CodeAlta.Catalog.SpaceDescriptor.DefaultId))
        {
            Fallbacks = () => host.Commands.LastFallbacks,
            MoveProjectSessions = host.Commands.MoveProjectSessionsAsync,
            HeldElsewhere = () => host.ExternalSessions?.Held ?? [],
            Unread = () => state.UnreadSessions.Sessions,
            RemoteSessions = () => fleet is { } machines ? [.. machines.Hosts.SelectMany(static machine => machine.Listing.Sessions.Select(session => (machine.MachineId!, session)))] : [],
            ConfigStore = new CodeAltaConfigStore(host.CatalogOptions),
            SessionResources = new DesktopSessionResources(host, options.McpHome, DesktopPlugins.ForWindow(state.Ui, state.UiSessions, options.ReviewOwnedCommandPermissions, search: state.SearchRelay, browser: state.BrowserHost, launch: options)).ReadAsync,
            CountSpaceScenes = spaceId => CodeAlta.Catalog.Scenes.SceneCatalog.CountScenesInFolder(host.CatalogOptions.SpaceScenesRoot(spaceId)),
            SpaceDeleted = _ => state.SceneStore?.NotifyPreferencesChanged(),
        });
        builder.AddLabelsService(new LabelsService(host.SpaceCatalog.Labels, spaceView, epoch)
        {
            AssignSession = (sessionId, add, remove, token) => host.RuntimeService.SetSessionLabelsAsync(sessionId, add, remove, token),
        });
        builder.AddSubProjectsService(new SubProjectsService(host.ProjectCatalog, spaceView, epoch));
        builder.AddSpaceIdentityService(new SpaceIdentityService(host.SpaceCatalog, (sessionId, token) => host.RuntimeService.GetSessionIdentityAsync(sessionId, token), epoch,
            new Spaces.SpaceIdentityChecks(host.SpaceCatalog.Projects.Options.GlobalRoot, host.Credentials)));
        var sessionStarter = new WorkItems.SessionStarter(host, worktrees, () => spaceView.ShownSpaceId);
        builder.AddWorkItemsService(new WorkItemsService(workItems, host.ProjectCatalog, new WorkItems.WorkItemRunner(sessionStarter, workItems), epoch));
        // A round the user submits on their own goes to a session as a prompt, queued when the session is busy.
        builder.AddReviewsService(new ReviewsService(state.ReviewService, host.ProjectCatalog, host.Commands.Asks, async (sessionId, text, token) =>
        {
            // A round of the review of the user: the session records it as such, sent or queued.
            var sent = await altaCommands.InvokeAsync(["session", "send", sessionId, "--stdin", "--queue-if-busy"], stdin: text,
                caller: AltaCallerIdentity.Host with { PromptProvenance = CodeAlta.Agent.AgentPromptProvenance.UserReview }, cancellationToken: token).ConfigureAwait(false);
            return sent.ExitCode == 0 ? null : FirstLine(sent.Stderr.Length > 0 ? sent.Stderr : sent.Stdout);
        }, sessionStarter, epoch, project => workItems.GetPlansFolder(project)));
        // The Workflows tab: a script runs in a new session started from the window; Save as script asks the session of a run.
        builder.AddWorkflowsService(new WorkflowsService(host.CodeModeScripts, host.CodeModeRuns, host.ProjectCatalog, sessionStarter, async (sessionId, text, token) =>
        {
            // The answer comes once the prompt is accepted, not when the turn it starts ends; a session at work gets it queued.
            var admission = host.Commands.AdmitSend(new CodeAlta.Orchestration.Runtime.OwnedTextSendRequest("workflow-save:" + Guid.NewGuid().ToString("N"), sessionId, text),
                CancellationToken.None);
            if (admission.Kind is CodeAlta.Orchestration.Runtime.OwnedSessionCommandAdmissionKind.Accepted or CodeAlta.Orchestration.Runtime.OwnedSessionCommandAdmissionKind.Replay)
                return null;
            if (admission.Kind is not CodeAlta.Orchestration.Runtime.OwnedSessionCommandAdmissionKind.Busy)
                return $"The prompt was not accepted ({admission.Kind.ToString().ToLowerInvariant()}).";
            var queued = await altaCommands.InvokeAsync(["session", "send", sessionId, "--stdin", "--queue-if-busy"], stdin: text,
                caller: AltaCallerIdentity.Host, cancellationToken: token).ConfigureAwait(false);
            return queued.ExitCode == 0 ? null : FirstLine(queued.Stderr.Length > 0 ? queued.Stderr : queued.Stdout);
        }, epoch, (project, token) => host.RuntimeService.GetSpaceFilterAsync(spaceView.ShownSpaceId, project, token))
        {
            // The tab of a run reads the journal of its session once for both its workflow records and its nested tool calls.
            ReadHistory = async (sessionId, token) =>
                await host.RuntimeService.TryGetResumableSessionAsync(sessionId, token).ConfigureAwait(false) is { } session
                    ? await host.RuntimeService.TryReadStoredHistoryAsync(session, token).ConfigureAwait(false)
                    : null,
        });
        // The local search: the queries of the search window and of the Search canvas, in the space the window shows.
        builder.AddLocalSearchService(new LocalSearchService(search,
            async (spaceId, token) => await host.RuntimeService.GetSpaceFilterAsync(spaceId, null, token).ConfigureAwait(false),
            async (spaceId, token) => (await host.ProjectCatalog.LoadAsync(token).ConfigureAwait(false))
                .Where(project => project.Spaces.Contains(spaceId, StringComparer.Ordinal)).Select(static project => project.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
            new CodeAlta.Catalog.Bookmarks.SessionJournalBookmarks(host.SessionViewCatalog.JournalStore.CreateSessionStore()), epoch));
        builder.AddBookmarksService(new BookmarksService(state.Bookmarks,
            BookmarksService.Sessions(host.WorkspaceReads), epoch, host.RetentionProtection));
        // The trackers are the ones of the plugins that are active when the page asks: the Git plugin for the
        // repository of a project, and plugins such as Jira for trackers that are elsewhere.
        var pluginRuntime = host.PluginRuntime;
        builder.AddIssuesService(new IssuesService(
            () => [.. (pluginRuntime?.ActivePlugins ?? []).Select(static plugin => plugin.Instance).OfType<CodeAlta.Plugins.Abstractions.IIssueTrackerSource>()],
            host.ProjectCatalog, sessionStarter, epoch)
        {
            Views = new CodeAlta.Catalog.Issues.IssueViewStore(),
            StartPrompts = startPrompts,
        });
        state.GitIssues = new GitIssuesService(host.ProjectCatalog, epoch,
            async (projectId, token) => (await host.Identities.ResolveAsync(spaceView.ShownSpaceId ?? CodeAlta.Catalog.SpaceDescriptor.DefaultId, projectId, token)
                .ConfigureAwait(false)).Environment);
        builder.AddGitIssuesService(state.GitIssues);
        builder.AddSessionOperationsService(state.Operations!);
        builder.AddSessionAsksService(state.Asks!);
        builder.AddSessionNotesService(new SessionNotesService(host.WorkspaceReads, host.RuntimeService, epoch));
        builder.AddMemoryService(new MemoryService(
            host,
            epoch,
            () => [.. state.UiSessions.GetBlockingSessions().Select(static s => new MemoryUiAutomationBlocker(s.SessionId, s.Title))],
            state.UiSessions.TryReleaseAll));
        builder.AddSideQuestionService(new SideQuestionService(host.RuntimeService, host.Commands, epoch));
        // A command of a session runs in its folder with the variables of its commands; one of the session to start,
        // in the folder of its project with the identity of the space the window shows, as a terminal of the window.
        builder.AddShellCommandsService(new ShellCommandsService(async (target, token) =>
        {
            if (target.SessionId is { } sessionId)
                return await SessionFolderAsync(host, sessionId, token).ConfigureAwait(false) is { } folder
                    ? new ShellCommandPlace(folder, await host.RuntimeService.GetSessionProcessEnvironmentAsync(sessionId, token).ConfigureAwait(false)) : null;
            if (await host.ProjectCatalog.GetByIdAsync(target.ProjectId!, token).ConfigureAwait(false) is not { Archived: false } project) return null;
            var identity = await host.Identities.ResolveAsync(spaceView.ShownSpaceId ?? CodeAlta.Catalog.SpaceDescriptor.DefaultId, project.Id, token).ConfigureAwait(false);
            return new ShellCommandPlace(project.ProjectPath, identity.Environment);
        }, epoch));
        builder.AddSessionPluginEventsService(new SessionPluginEventsService(host.WorkspaceReads, host.ProjectCatalog, epoch, host.PluginRuntime, state.Canvases?.Modules)
        {
            IsUnrestrictedSession = async (id, token) => await host.RuntimeService.TryGetSessionSandboxAsync(id, token).ConfigureAwait(false) is { IsSandboxed: false },
            SessionSpace = async (id, token) => (await host.RuntimeService.GetSessionSpaceAsync(id, token).ConfigureAwait(false))?.SpaceId,
        });
        // The code editor also opens on the folder of a skill that the Skills page names, and on the
        // folder of a file that a link names when no project has it.
        var diskFolders = new DiskFolders();
        // The editors of the machine are looked for when the page first asks for them, not at start.
        var externalEditors = new ExternalEditors(() => shell.ExternalEditor);
        builder.AddExternalEditorsService(new ExternalEditorsService(externalEditors, shell.SetExternalEditor, host.ProjectCatalog, epoch,
            async (sessionId, token) => await SessionFolderAsync(host, sessionId, token).ConfigureAwait(false)));
        var projectFiles = new ProjectFilesService(host.ProjectCatalog, epoch, host.ProjectFileSearchService, state.EditorView!, skills: skills.Folders, folders: diskFolders)
        {
            ExternalEditors = externalEditors,
        };
        builder.AddProjectFilesService(projectFiles);
        // The files and the folders the pages of Settings read: the page names one, the host finds and opens it.
        builder.AddSettingsFilesService(new SettingsFilesService(host.ProjectCatalog, epoch, diskFolders, state.EditorView!, agentPrompts, skills, state.McpServers, pullRequestPrompts)
        {
            StartPrompts = startPrompts,
            Snippets = host.SnippetCatalog,
        });
        // A link of the Markdown that the window shows: an address of the web for the system browser, a
        // file for the code editor. A relative path starts from the folder the session works in.
        // An address opens in the browser and the profile the space of the session or the window sets, or the project over it.
        var linkBrowsers = new CodeAlta.Browser.Links.LinkBrowsers();
        var linkConfig = new CodeAltaConfigStore(host.CatalogOptions);
        var linkOpener = new DesktopLinkOpener(host.SpaceCatalog, (folder, _) => Task.FromResult(linkConfig.LoadProjectLinks(folder)),
            (sessionId, projectId, originLabel, token) => LinkOriginAsync(host, spaceView, sessionId, projectId, originLabel, token), linkBrowsers.Plan);
        builder.AddSpaceLinksService(new SpaceLinksService(host.SpaceCatalog, linkBrowsers.Find, epoch));
        builder.AddMarkdownLinksService(new MarkdownLinksService(epoch, DesktopLinks.Open, new DesktopFileLinks(host.ProjectCatalog, diskFolders, state.EditorView!,
            (sessionId, token) => SessionFolderAsync(host, sessionId, token), projectFiles.RootAsync, DesktopLinks.Open,
            roots.Home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
        {
            GuidePage = (file, anchor) => state.Documentation.FindPage(file) is { } page && state.DocumentationView.Show(page, anchor),
            ExternalEditors = externalEditors,
        })
        {
            OpenFrom = linkOpener.OpenAsync,
        });
        builder.AddProjectGitService(new ProjectGitService(host.ProjectCatalog, epoch, state.ChangesView!) { BusySessions = host.RuntimeService.ListBusySessionFolders });
        // The window of the worktrees also names the sessions that record each checkout, and opens the code editor on one.
        builder.AddWorktreesService(new WorktreesService(worktrees, host.ProjectCatalog, state.WorktreeConfig, host.RuntimeService.ListBusySessionFolders, epoch,
            async token => (await host.WorkspaceReads.ReadSnapshotAsync(token).ConfigureAwait(false)).Sessions, diskFolders, state.EditorView!)
        {
            ExternalEditors = externalEditors,
        });
        // The disk usage of the projects, their checkouts and sessions: the same join of sessions to checkouts.
        state.DiskUsage = new DiskUsageService(host.CatalogOptions, worktrees, host.RuntimeService.ListBusySessionFolders, host.RuntimeService.ListWorkingSessionFolders,
            token => host.WorkspaceReads.ReadSnapshotAsync(token), epoch);
        builder.AddDiskUsageService(state.DiskUsage);
        // A terminal opened from a session starts in the folder that session works in: its worktree
        // while that folder is there, the folder of its project otherwise.
        builder.AddTerminalsService(new TerminalsService(state.Terminals!, host.ProjectCatalog, epoch,
            async (sessionId, token) => await SessionFolderAsync(host, sessionId, token).ConfigureAwait(false)));
        // The built-in browser of the sessions, where this system has one.
        builder.AddBrowserService(state.Browsers is not null ? new BrowserService(state.Browsers, epoch) : new BrowserService());
        // The cloud sessions of Claude Code: started in a terminal of the window, which is shown when Claude Code asks.
        builder.AddCloudSessionsService(new CloudSessionsService(host.Commands, host.ProjectCatalog, host.ModelProviderRegistry,
            () => host.ModelProviderInitializationService.CurrentStates, state.Terminals!, worktrees, epoch));
        builder.AddMcpHostService(new McpHostService(state.Mcp!, state.McpTools, epoch));
        builder.AddPromptImagesService(new PromptImagesService(sessionHosts, epoch));
        builder.AddToolCallsService(new ToolCallsService(sessionHosts, epoch));
        // A run of a session is told which artifact the user has open beside it.
        var artifactContexts = new Artifacts.DesktopArtifactContexts(host.Artifacts, state.ArtifactViews);
        host.RuntimeService.ArtifactViewContext = artifactContexts.Describe;
        host.RuntimeService.SessionDeleted += artifactContexts.Forget;
        // The comments of the person on an artifact go to a session as a prompt of theirs, queued when the session is busy.
        builder.AddArtifactsService(new ArtifactsService(host.Artifacts, host.ArtifactPlaces, state.ArtifactViews, epoch, state.ArtifactTabs, host.ArtifactBrowser, async (sessionId, text, token) =>
        {
            var sent = await altaCommands.InvokeAsync(["session", "send", sessionId, "--stdin", "--queue-if-busy"], stdin: text,
                caller: AltaCallerIdentity.Host with { PromptProvenance = CodeAlta.Agent.AgentPromptProvenance.UserReview }, cancellationToken: token).ConfigureAwait(false);
            return sent.ExitCode == 0 ? null : FirstLine(sent.Stderr.Length > 0 ? sent.Stderr : sent.Stdout);
        }, artifactContexts, windows)
        {
            Projects = host.ProjectCatalog,
            Fonts = host.ArtifactFonts,
            RunAlta = async (arguments, stdin, token) =>
            {
                var result = await altaCommands.InvokeAsync(arguments, stdin: stdin, caller: AltaCallerIdentity.Host, cancellationToken: token).ConfigureAwait(false);
                return (result.ExitCode, result.Stdout, result.Stderr);
            },
            ChooseSavePath = shell.ChooseSavePathAsync, PublishEditor = state.Canvases is null ? null : state.Canvases.PublishScriptOf,
            // A picture of what the person points at in the page of an artifact, or its automatic preview
            // thumbnail: captured from the full viewport without CDP `clip` and cropped in memory so
            // WebView2 never flashes the clipped region at (0, 0).
            CapturePicture = (label, x, y, width, height, viewportWidth, viewportHeight, token) =>
                ArtifactRegionCapture.CaptureAsync(application, label, x, y, width, height, viewportWidth, viewportHeight, SkiaSharp.SKEncodedImageFormat.Png, 100, maxWidth: 0, token),
            CaptureBannerPicture = (label, x, y, width, height, viewportWidth, viewportHeight, token) =>
                ArtifactRegionCapture.CaptureAsync(application, label, x, y, width, height, viewportWidth, viewportHeight, SkiaSharp.SKEncodedImageFormat.Jpeg, 82, ArtifactRegionCapture.MaximumBannerWidth, token),
        });
        builder.AddMcpAppsService(new McpAppsService(host.WorkspaceReads.ReadHistoryRecordAsync,
            () => host.PluginRuntime?.ActivePlugins.Select(static plugin => plugin.Instance).OfType<CodeAlta.Plugin.Mcp.McpPlugin>().FirstOrDefault(), state.McpAppViews, epoch)
        {
            SessionFolder = (sessionId, token) => SessionFolderAsync(host, sessionId, token),
            SessionSpace = async (sessionId, token) => await host.RuntimeService.GetSessionSpaceIdAsync(sessionId, token).ConfigureAwait(false),
        });
        builder.AddComposerStatusService(new ComposerStatusService(host.ProjectCatalog, epoch, options.McpHome, host.PluginRuntime)
        {
            SessionSpace = async (sessionId, token) => await host.RuntimeService.GetSessionSpaceIdAsync(sessionId, token).ConfigureAwait(false),
            SessionSpaceFilter = (sessionId, token) => host.RuntimeService.GetSessionSpaceFilterAsync(sessionId, token),
            // A new session is created in the space the window shows, as the page asks for it.
            NewSessionSpaceFilter = async (projectId, token) => await host.RuntimeService.GetSpaceFilterAsync(spaceView.ShownSpaceId,
                projectId is null ? null : await host.ProjectCatalog.GetByIdAsync(projectId, token).ConfigureAwait(false), token).ConfigureAwait(false),
            SessionSandboxServers = host.RuntimeService.GetSandboxMcpServersAsync,
            SessionWorkspaceDirectory = (sessionId, token) => SessionFolderAsync(host, sessionId, token),
            SessionMcpActivity = async (sessionId, token) =>
            {
                var activity = await host.RuntimeService.GetSessionToolActivityAsync(sessionId, token).ConfigureAwait(false);
                return new CodeAlta.Plugin.Mcp.McpSessionObservedActivity(activity.LoadedTools, activity.DeferredLoadedToolNames, activity.CalledToolNames);
            },
        });
        state.PluginCommands = state.PluginAlta is null ? new PluginUiService() : new PluginUiService(host.ProjectCatalog, host.PluginRuntime, state.PluginUi, epoch, state.Canvases)
        {
            ShownSpace = () => spaceView.ShownSpaceId,
            SessionSpace = async (sessionId, token) => await host.RuntimeService.GetSessionSpaceIdAsync(sessionId, token).ConfigureAwait(false),
        };
        builder.AddPluginUiService(state.PluginCommands);
        builder.AddCanvasesService(state.Canvases is null ? new CanvasesService() : new CanvasesService(state.Canvases, epoch));
        builder.AddDocumentationService(new DocumentationService(state.Documentation, epoch, state.DocumentationView, new DocumentationAsker(host, state.Documentation, () => spaceView.ShownSpaceId), shell.NotifySessionsChanged));
        builder.AddSessionUserInputService(new SessionUserInputService(sessionHosts, epoch, options.EnableOwnedUserInput));
        builder.AddSessionDisplayService(new SessionDisplayService(sessionHosts, epoch));
        builder.AddSessionRuntimeStateService(new SessionRuntimeStateService(sessionHosts, epoch));
        builder.AddSessionUsageService(new SessionUsageService(host.RuntimeService, host.WorkspaceReads, epoch));
        // A request exists only for a send that was reviewed: it stays readable and answerable after the
        // setting is turned off, until that send ends.
        builder.AddSessionPermissionsService(new SessionPermissionsService(sessionHosts, epoch, static () => true)
        {
            // The skill of an MCP server a session asks to load, read for the user on the connection of that session.
            ReadSkill = async (sessionId, server, uri, token) =>
            {
                if (host.PluginRuntime?.ActivePlugins.Select(static plugin => plugin.Instance).OfType<CodeAlta.Plugin.Mcp.McpPlugin>().FirstOrDefault() is not { } plugin)
                    return (null, false, "The MCP plugin does not run.");
                var content = await plugin.ReadSkillContentAsync(new CodeAlta.Plugin.Mcp.McpSkillsRequest(null, null, sessionId), server, uri, token).ConfigureAwait(false);
                return (content.Text, content.Verified, content.Error);
            },
        });
        // A Claude Code conversation open in VS Code or a terminal: what the run waits for the user to choose.
        builder.AddConversationHeldService(new ConversationHeldService(host.RuntimeService.ConversationHolds, epoch));
        return builder.Build();
    }

    private async ValueTask BindWorkspaceViewAsync(OwnedDesktopState state, CodeAltaHost host, NeoRpcHost rpc)
    {
        state.RpcLifetime = rpc;
        // All session-work producers now share the original admission registry. This does
        // not qualify desktop restoration: its authenticated lifetime/inventory handshake
        // is still unknown until the application document has completed it.
        DesktopSessionRetention.CompleteExternalRegistration(host, state.RetentionProtection);
        if (state.CloseRequested.Task.IsCompleted) return;

        state.BindingLifetime = NeoRpcViewBinding.Bind(rpc, state.View);
        state.HasWorkspaceBridge = true;
        // What the application document shows below the progress bar until the page has its workspace.
        state.StartupStatus.Text = "Loading the projects and sessions…";
        await state.View.NavigateAsync(ApplicationDocument);
        state.Mark("application loading");
        state.Shown.ApplicationLoading();
        // From now on windows can be opened: the secondary ones are made as the main one is, and bound to the same host.
        void ConfigureSecondaryView(NeoWindow secondary, global::NeoAstra.NeoAstra secondaryView)
        {
            DesktopWindowFocus.Follow(secondary, secondaryView, state.Application.Dispatcher);
            DesktopPageRecovery.Follow(secondaryView, state.Application.Dispatcher);
            secondaryView.NavigationRequested = request => ValueTask.FromResult(DecideNavigation(request, state.ArtifactViews, state.McpAppViews));
            secondaryView.NewWindowRequested = static _ => ValueTask.FromResult(new NeoNewWindowDecision(NeoDecisionAction.Cancel));
            secondaryView.FileChooserRequested = request => DesktopFileChooser.ChooseAsync(secondary, state.Shell.Dialogs, request,
                problem => state.Shell.NotifyDialogProblem(secondaryView.ViewLabel ?? Windows.DesktopWindows.MainLabel, "files", problem));
            secondaryView.PermissionRequested = request => ValueTask.FromResult(DecidePermission(request, state.Speech?.IsMicrophoneAllowed() == true));
        }
        state.DesktopWindows!.Attach(new Windows.DesktopWindowServices(state.Environment, state.Chrome, rpc, () => state.Appearances.Latest, () => state.Shell.Zoom / 100d, ConfigureSecondaryView));
        // The secondary windows that were open when the application last ended come back where they were.
        _ = state.DesktopWindows.RestoreAsync();
    }

    private async ValueTask ShutdownOwnedAsync(OwnedDesktopState state)
    {
        var window = state.Window;
        state.Retention?.ProtectionRpc.InvalidatePage();
        state.Operations?.CloseAdmission();
        state.Asks?.CloseAdmission();
        state.Reminders?.CloseAdmission();
        state.Providers?.CloseAdmission();
        // This application's own timer must stop even if later host/native cleanup is unconfirmed.
        if (state.AppUpdate is not null)
        {
            try { await state.AppUpdate.DisposeAsync(); }
            catch (Exception failure)
            {
                state.BodyFailed = true;
                LogManager.GetLogger("CodeAlta.Desktop").Error(failure, "The update check did not stop cleanly");
            }
        }
        if (_closeFlow is not null)
        {
            try
            {
                if (window is not null) await AwaitOwnedAsync(_closeFlow, window);
                else await _closeFlow;
            }
            catch (Exception) { state.BodyFailed = true; }
        }
        if (state.Mcp is not null)
        {
            // Whatever became of the host: nothing answers a client any more.
            try { await state.Mcp.DisposeAsync(); }
            catch (Exception failure) { LogManager.GetLogger("CodeAlta.Desktop").Error(failure, "The MCP server did not stop"); }
        }
        var hostConfirmed = _hostCreation is null ||
            (_hostCreation.IsCompletedSuccessfully && _hostDisposal?.IsCompletedSuccessfully == true);
        if (!hostConfirmed)
        {
            state.ShutdownUnconfirmed = true;
            state.Closing.Fail();
            if (window is not null)
            {
                window.Title = state.HasWorkspaceBridge
                    ? "CodeAlta — shutdown unconfirmed; native resources and lease retained"
                    : "CodeAlta — shutdown unconfirmed; close window to force exit (lease retained)";
            }
            Console.Error.WriteLine("Owned host termination is unconfirmed. Admission is closed; ordinary close is blocked. External termination is not confirmed cleanup.");
            if (window is not null) await state.Closed.Task;
            state.KeepNativeLifetimesAlive();
            return; // No native-resource disposal, lease release or ForceShutdown on this path.
        }
        if (_hostCreation is null)
        {
            try { await state.ToolEndpoints.DisposeAsync(); }
            catch (Exception) { state.BodyFailed = true; }
            if (state.ModelsDev is not null)
            {
                try { await state.ModelsDev.DisposeAsync(); }
                catch (Exception) { state.BodyFailed = true; }
            }
        }
        // The host has ended: nothing runs that needs the computer awake.
        state.KeepAwake?.Dispose();
        state.ExitSignals?.Dispose();
        state.UiWatchdog?.Dispose();
        state.FileDropsLifetime?.Dispose();
        // The secondary windows are kept for the next start, then closed without asking their pages: their views and
        // bindings end before the RPC host does.
        if (state.DesktopWindows is not null) await state.DesktopWindows.SaveAndCloseForExitAsync();
        // The placement of the window for the next start, written while the window is still there.
        if (state.WindowState is not null) await state.WindowState.DisposeAsync();
        var nativeFailed = false;
        // The browser tabs of the sessions end before the views of the windows they lie over.
        if (state.Browsers is not null)
        {
            try { await state.Browsers.DisposeAsync(); }
            catch (Exception) { state.BodyFailed = true; }
        }

        state.HasWorkspaceBridge = false;
        foreach (var resource in new[] { state.UiLifetime, state.BrowserViewsLifetime, state.BindingLifetime, state.ViewLifetime, state.RpcLifetime, state.InstanceLifetime, state.SessionTaskbarProgress, state.SessionTurnAlerts, state.ChromeLifetime, state.EnvironmentLifetime })
        {
            if (resource is null) continue;
            try { await resource.DisposeAsync(); }
            catch (Exception) { nativeFailed = true; }
        }
        if (nativeFailed)
        {
            state.ShutdownUnconfirmed = true;
            state.Closing.Fail("native resources");
            if (window is not null) window.Title = "CodeAlta — native shutdown unconfirmed; close window to force exit (lease retained)";
            Console.Error.WriteLine("Native resource cleanup failed after host joining; lease release is not confirmed.");
            if (window is not null) await state.Closed.Task;
            state.KeepNativeLifetimesAlive();
            return;
        }
        state.GitIssues?.Dispose(); // Its RPC host is gone: no lookup can still use the HTTP client.
        if (state.DesktopWindows is not null) await state.DesktopWindows.DisposeAsync();
        if (window is not null)
        {
            state.AllowClose = true;
            window.Close();
            await state.Closed.Task;
            try { await window.DisposeAsync(); }
            catch (Exception) { Console.Error.WriteLine("Native window disposal failed; lease retained."); return; }
        }
        ExitCode = state.BodyFailed ? 1 : 0;
        _nativeConfirmed = true;
        state.Application.ForceShutdown(); // Only after confirmed host and native-resource disposal.
    }

    // Where a link was followed: the space of the session, else the space its window shows when the project of the
    // document is in it, else the space of that project, and the folder whose configuration may set where its links open.
    private static Task<DesktopLinkOrigin?> LinkOriginAsync(CodeAltaHost host, DesktopSpaceView spaceView, string? sessionId, string? projectId, string? originLabel, CancellationToken cancellationToken)
        => LinkOriginAsync(host.SpaceCatalog, host.ProjectCatalog,
            async (id, token) => await host.RuntimeService.GetSessionSpaceAsync(id, token).ConfigureAwait(false) is { } record ? (record.SpaceId, record.ProjectId) : null,
            (id, token) => SessionFolderAsync(host, id, token), spaceView, sessionId, projectId, originLabel, cancellationToken);

    internal static async Task<DesktopLinkOrigin?> LinkOriginAsync(
        CodeAlta.Catalog.SpaceCatalog spaceCatalog,
        CodeAlta.Catalog.ProjectCatalog projectCatalog,
        Func<string, CancellationToken, ValueTask<(string? SpaceId, string? ProjectId)?>> sessionSpace,
        Func<string, CancellationToken, ValueTask<string?>> sessionFolder,
        DesktopSpaceView spaceView,
        string? sessionId,
        string? projectId,
        string? originLabel,
        CancellationToken cancellationToken)
    {
        string? spaceId = null, folder = null;
        if (sessionId is not null)
        {
            if (await sessionSpace(sessionId, cancellationToken).ConfigureAwait(false) is not { } record) return null;
            (spaceId, projectId) = record;
            folder = await sessionFolder(sessionId, cancellationToken).ConfigureAwait(false);
        }

        var project = projectId is null || folder is not null ? null
            : (await projectCatalog.LoadAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(candidate => string.Equals(candidate.Id, projectId, StringComparison.OrdinalIgnoreCase));
        if (sessionId is null)
        {
            // The window chooses among the spaces of the project, or alone for a document of no project. A space the
            // project is not in (the default space shows the projects of the others) leaves it to the space of the project.
            var shown = (originLabel is null ? null : spaceView.ShownSpaceOf(originLabel)) ?? spaceView.ShownSpaceId;
            if (projectId is null || project?.Spaces.Contains(shown ?? string.Empty, StringComparer.Ordinal) == true) spaceId = shown;
        }

        if (projectId is null && spaceId is null) return null;
        folder ??= project?.ProjectPath;
        var space = await spaceCatalog.ResolveSessionSpaceAsync(spaceId, projectId, cancellationToken).ConfigureAwait(false);
        return new DesktopLinkOrigin(space.Id, folder);
    }

    // The folder a session works in: its git worktree while that folder is there, the folder of its project otherwise.
    private static async ValueTask<string?> SessionFolderAsync(CodeAltaHost host, string sessionId, CancellationToken cancellationToken)
        => (await host.WorkspaceReads.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)).Sessions
            .FirstOrDefault(session => string.Equals(session.SessionId, sessionId, StringComparison.Ordinal)) is { } session
            ? !string.IsNullOrWhiteSpace(session.WorktreePath) && Directory.Exists(session.WorktreePath) ? session.WorktreePath : session.WorkspacePath
            : null;

    // Removes the browser data of the sessions the catalog no longer has. A catalog that cannot be read sweeps nothing.
    private static async Task SweepBrowsersAsync(CodeAlta.Agent.IAgentSessionCatalog catalog, Browser.DesktopBrowsers browsers)
    {
        try
        {
            var sessions = new List<string>();
            await foreach (var session in catalog.ListSessionsAsync().ConfigureAwait(false)) sessions.Add(session.SessionId);
            await browsers.SweepAsync(sessions).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogManager.GetLogger("CodeAlta.Desktop").Warn(exception, "The browser data of deleted sessions could not be swept.");
        }
    }

    internal static bool ShouldNativeCloseForceExit(bool shutdownUnconfirmed, bool hasWorkspaceBridge)
        => shutdownUnconfirmed && !hasWorkspaceBridge;

    private string? DescribeCurrentHost()
        => _hostCreation is { IsCompletedSuccessfully: true } created ? created.Result.DescribeShutdownState() : null;

    private static string? TryDescribe(Func<string?>? describe)
    {
        if (describe is null) return null;
        try { return describe(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"diagnostics unavailable: {exception.GetType().Name}";
        }
    }

    private async Task CloseOwnedHostWhenRequestedAsync(Task closeRequested, Task<CodeAltaHost> creation, DesktopClosing closing,
        DesktopStartupStatus startupStatus, Func<Task> closeImports, Func<Task> closeAfterHost)
    {
        // The close runs off the thread of the window: a step that waits must not hold the thread through which the
        // page is told of the close and asks to force it.
        await closeRequested.ConfigureAwait(false);
        closing.Begin();
        CodeAltaHost host;
        try
        {
            host = await creation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            closing.Fail("host startup");
            startupStatus.Text = "CodeAlta could not finish closing (host startup). Close the window to force exit.";
            LogManager.GetLogger("CodeAlta.Desktop").Error(exception, "Host creation failed before shutdown could close it.");
            throw;
        }
        await closeImports();
        closing.Step("host");
        _hostDisposal = host.DisposeAsync().AsTask();
        try
        {
            await LogWhilePendingAsync(_hostDisposal, "the host", host.DescribeShutdownState);
            LogManager.GetLogger("CodeAlta.Desktop").Info("The host is closed.");
        }
        catch (Exception exception)
        {
            closing.Fail(host.FailedShutdownStage);
            var detail = TryDescribe(host.DescribeShutdownState);
            var suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" ({detail})";
            LogManager.GetLogger("CodeAlta.Desktop").Error(exception, $"The host could not be closed{suffix}.");
            throw;
        }

        await closeAfterHost();
        closing.Step(null);
    }

    // A step of the close that lasts is logged every 15 seconds while it waits: the log says what a close that never
    // ends waits for.
    internal static async Task LogWhilePendingAsync(Task work, string name, Func<string?>? describeDetail = null, TimeSpan? interval = null)
    {
        var wait = interval ?? TimeSpan.FromSeconds(15);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (await Task.WhenAny(work, Task.Delay(wait)) != work)
        {
            var detail = TryDescribe(describeDetail);
            var suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" ({detail})";
            if (LogManager.IsInitialized)
            {
                try
                {
                    LogManager.GetLogger("CodeAlta.Desktop").Warn($"Closing the host: still waiting for {name} after {(int)clock.Elapsed.TotalSeconds} s{suffix}.");
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        await work;
    }

    // The page asked to end the process of a host whose close lasts: what it waits for is logged and written to the
    // file, then the process ends at once, as it does when the user ends it from outside. The operating system releases
    // the lease and the native resources; an ordinary close keeps them until its host is confirmed closed.
    private static bool ForceExit(DesktopClosing closing, Func<string?>? describeHost = null)
    {
        if (!closing.CanForceExit) return false;
        var state = closing.Snapshot();
        try
        {
            var detail = TryDescribe(describeHost);
            var detailSuffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" [{detail}]";
            var mode = state?.Failed == true ? "after close failure at" : "waiting for";
            LogManager.GetLogger("CodeAlta.Desktop").Warn(
                $"Force exit asked after {state?.Seconds} s of close, {mode} {state?.Step ?? "nothing"}{detailSuffix}: the process ends.");
            LogManager.Shutdown();
        }
        catch
        {
            // Nothing stops a force exit.
        }

        System.Diagnostics.Process.GetCurrentProcess().Kill();
        return true;
    }

    // One step of the close of the host: logged with its time, and its failure logged instead of ending the close.
    private static async Task CloseStepAsync(DesktopClosing closing, string name, Func<ValueTask> step)
    {
        var logger = LogManager.GetLogger("CodeAlta.Desktop");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        closing.Step(name);
        try
        {
            await LogWhilePendingAsync(step().AsTask(), name);
            logger.Info($"Closing the host: {name} closed in {clock.ElapsedMilliseconds} ms.");
        }
        catch (Exception exception)
        {
            logger.Error(exception, $"Closing the host: {name} failed after {clock.ElapsedMilliseconds} ms; the close goes on.");
        }
    }
}
