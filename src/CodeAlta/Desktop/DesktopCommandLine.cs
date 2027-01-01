using System.Globalization;
using System.Net;
using System.Reflection;
using CodeAlta.Hosting;
using CodeAlta.Plugin.Mcp;

namespace CodeAlta.Desktop;

internal sealed record DesktopLaunchOptions(string DataRoot, string CatalogRoot, OwnedDesktopRoots Owned)
{
    /// <summary>The root of the state this instance alone writes; null keeps it in the catalog root.</summary>
    internal string? StateRoot { get; init; }

    /// <summary>Whether this is the developer instance, running beside the normal one on the same profile.</summary>
    internal bool Developer { get; init; }

    /// <summary>
    /// This start only asks the CodeAlta already running with this profile to exit (it may be running with
    /// its window closed), and starts nothing itself.
    /// </summary>
    internal bool ExitRunning { get; init; }

    /// <summary>
    /// Stay with what started this process until the application exits, instead of giving a terminal its
    /// prompt back (see <see cref="DesktopTerminalStart"/>).
    /// </summary>
    internal bool Wait { get; init; }

    /// <summary>
    /// The application was started by another program (<c>--automated</c>, <c>CODEALTA_AUTOMATED</c>), which also exits
    /// it: closing the window, <c>alta --exit</c> and SIGTERM ask nothing, and the application exits once no session is
    /// at work.
    /// </summary>
    internal bool Automated { get; init; }

    /// <summary>The token of the start that waits for this application's window; null when none does.</summary>
    internal string? StartToken { get; init; }

    /// <summary>
    /// The proxy of the process, applied from the configuration before the first HTTP request.
    /// The settings change it while the application runs.
    /// </summary>
    internal CodeAltaNetwork? Network { get; init; }
    internal bool ReviewOwnedCommandPermissions { get; init; }
    internal bool EnableOwnedUserInput { get; init; }

    /// <summary>
    /// The address the MCP server listens on: <c>localhost</c>, an IP address or a host name; null for the loopback
    /// address.
    /// </summary>
    internal string? McpHost { get; init; }

    /// <summary>The port the MCP server listens on, 0 for a free one; null for the port of this kind of instance.</summary>
    internal int? McpPort { get; init; }

    /// <summary>
    /// The folders this start adds as projects (<c>alta .</c>, <c>alta &lt;folder&gt;...</c>), as full paths, in their
    /// order: the running application adds them and shows the first one. Empty for none.
    /// </summary>
    internal IReadOnlyList<string> Projects { get; init; } = [];

    /// <summary>The spaces the folders of <see cref="Projects"/> join (<c>--space</c>): ids, starts of ids or names. Empty for none.</summary>
    internal IReadOnlyList<string> Spaces { get; init; } = [];

    /// <summary>An incoming <c>codealta://</c> deep link passed via the OS URL handler or CLI; null for none.</summary>
    internal string? DeepLinkUrl { get; init; }

    /// <summary>A prompt passed via <c>--prompt</c> to prefill in a new session composer (never auto-sent); null for none.</summary>
    internal string? Prompt { get; init; }

    /// <summary>Safe-start switch (<c>--no-scenes</c>) that disables session scenes unconditionally for this launch.</summary>
    internal bool NoScenes { get; init; }

    /// <summary>Safe-start switch (<c>--no-gpu</c>, Linux) that draws the windows without the GPU for this launch.</summary>
    internal bool NoGpu { get; init; }

    /// <summary>
    /// The folder of a separate profile (<c>--profile</c>, <c>CODEALTA_HOME</c>), as a full path: its own configuration,
    /// sessions and window data, in place of <c>~/.alta</c>. Null for the profile of the user.
    /// </summary>
    internal string? Profile { get; init; }

    /// <summary>
    /// The root of the entry of the desktop (the shortcut, the application of macOS), which is one for the computer: the
    /// data root of the normal instance, also for a separate profile. Null for <see cref="DataRoot"/>.
    /// </summary>
    internal string? IntegrationRoot { get; init; }

    /// <summary>
    /// Where the MCP files are (<c>mcp.json</c>, the policy, the OAuth tokens, the caches): the folder of a separate
    /// profile, which reads none of the MCP configurations other tools keep in the home of the user, as
    /// <c>altacli --profile</c>; else the home the roots own, or the one of the user.
    /// </summary>
    internal McpHome McpHome
    {
        get
        {
            if (Profile is { } profile) return new McpHome(null, profile);
            var store = new Catalog.CodeAltaConfigStore(new Catalog.CatalogOptions { GlobalRoot = CatalogRoot, OtherToolEnvironment = ToolEnvironment });
            return new McpHome(Owned.Home, null) { ResolveCopilotFolder = () => store.CopilotMcpFolder(OtherToolsHome) };
        }
    }

    /// <summary>
    /// The home whose skills, agents and instructions of other tools (<c>~/.agents</c>, <c>~/.copilot</c>, <c>~/.claude</c>)
    /// the sessions and the window read: none for a separate profile, as <c>altacli --profile</c>; else the home the roots
    /// own, or the one of the user.
    /// </summary>
    internal string? OtherToolsHome => Profile is not null ? null : Owned.Home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal string? CopilotUserFolder()
        => new Catalog.CodeAltaConfigStore(new Catalog.CatalogOptions { GlobalRoot = CatalogRoot, OtherToolEnvironment = ToolEnvironment }).CopilotUserFolder(OtherToolsHome);

    internal Agent.OtherToolEnvironment ToolEnvironment => Profile is null && Owned.Home is null
        ? Agent.OtherToolEnvironment.Process : Agent.OtherToolEnvironment.Empty;
}
internal sealed record OwnedDesktopRoots(string Project, string? Home, string? Instructions, string? Builtin);

internal static class DesktopCommandLine
{
    /// <summary>Asks the running instance to exit instead of starting one.</summary>
    internal const string ExitOption = "--exit";

    /// <summary>Keeps the terminal until the application exits.</summary>
    internal const string WaitOption = "--wait";

    /// <summary>Names the address the MCP server listens on.</summary>
    internal const string McpHostOption = "--mcp-host";

    /// <summary>Names the port the MCP server listens on.</summary>
    internal const string McpPortOption = "--mcp-port";

    /// <summary>Names a space the folders given join.</summary>
    internal const string SpaceOption = "--space";

    /// <summary>Opens a <c>codealta://</c> deep link (used by OS URL scheme registration and CLI).</summary>
    internal const string OpenUrlOption = "--open-url";

    /// <summary>Prefills a prompt in a new session composer without sending it.</summary>
    internal const string PromptOption = "--prompt";

    /// <summary>The longest text <see cref="PromptOption"/> takes: what the start passes on to a running CodeAlta in one piece.</summary>
    internal const int MaximumPromptLength = DesktopDeepLink.MaxUrlLength;

    /// <summary>Names the folder of a separate profile, in place of <c>~/.alta</c>.</summary>
    internal const string ProfileOption = "--profile";

    /// <summary>The environment variable that does what <see cref="ProfileOption"/> does, as for <c>altacli</c>.</summary>
    internal const string HomeVariable = "CODEALTA_HOME";

    /// <summary>The folder of a separate profile that holds the data of the window (the web view, its logs), in place of the local application data.</summary>
    internal const string ProfileDataFolder = "desktop";

    /// <summary>Says that another program started the application and exits it (see <see cref="DesktopLaunchOptions.Automated"/>).</summary>
    internal const string AutomatedOption = "--automated";

    /// <summary>Safe-start switch that disables session scenes unconditionally for this launch.</summary>
    internal const string NoScenesOption = "--no-scenes";

    /// <summary>Draws the windows without the GPU for this launch, on Linux.</summary>
    internal const string NoGpuOption = "--no-gpu";

    /// <summary>The environment variable that does what <see cref="AutomatedOption"/> does.</summary>
    internal const string AutomatedVariable = "CODEALTA_AUTOMATED";

    /// <summary>Largest number of folders one start adds.</summary>
    internal const int MaximumProjects = 64;

    private const string InvalidOptions = "Unknown or invalid options. Run alta without options to start CodeAlta Desktop, or alta --help to list the options.";

    private const string HelpText = """
        CodeAlta Desktop

        Usage:
          alta                Start CodeAlta Desktop for the current folder.
          alta <folder>...    Add the folders as projects and show the first one.
          alta . --space <s>  Add the current folder as a project and put it in a space.
          alta <folder> --prompt <text>
                              Open a new session in the folder with <text> prefilled (not sent).
          alta "codealta://session/new?..."
                              Open a new session from a codealta:// deep link.
          alta --dev          Start the developer instance beside the normal one.
          alta --no-scenes    Start without session scenes (safe start).
          alta --no-gpu       Start without GPU rendering, when the window freezes (Linux).
          alta --profile <f>  Use the profile in the folder <f> instead of ~/.alta.
          alta --wait         Start it and keep the terminal until it exits.
          alta --exit         Ask the running CodeAlta Desktop to exit.
          alta --version      Print the version.
          alta --help, -h     Print this help.

        alta opens the current folder as a project and uses the ~/.alta profile, which it shares
        with CodeAlta TUI (altatui). It runs the built-in plugins (MCP, Git, Statistics) and the
        source plugins of ~/.alta/plugins and of the current project. Set CODEALTA_DISABLE_PLUGINS=1
        to start without plugins. When CodeAlta Desktop is already running, alta shows its window.

        alta . adds the current folder as a project, and alta <folder>... the folders named, whether
        CodeAlta Desktop is running or not; the window then shows the first one. A folder that is
        already a project is shown. --space <space> (an id, the start of an id or a name; repeat it
        for several) puts the folders in that space too. Every project is in the default space.

        In a terminal, alta gives the prompt back once the window is shown. --wait keeps the
        terminal instead, alone or with --dev.

        --dev runs a second instance on the same profile. It shares configuration, providers,
        credentials, prompts, skills and projects, and keeps its own sessions under ~/.alta/dev.

        --profile <folder>, or the CODEALTA_HOME environment variable, runs CodeAlta Desktop on a
        separate profile in that folder, created when missing: its own configuration, providers,
        credentials, sessions and projects, and the data of its window in its desktop folder. It
        runs beside an instance on another profile, and the sessions it starts get CODEALTA_HOME,
        so that altacli uses the same profile. It does not combine with --dev.

        --exit asks first when files have unsaved edits or sessions are running. Use
        alta --dev --exit for the developer instance. Exit before updating with
        dotnet tool update -g CodeAlta.

        --automated, or CODEALTA_AUTOMATED=1, is for a program that starts and exits CodeAlta
        Desktop by itself. Closing its window, alta --exit and SIGTERM then ask nothing: it
        exits once no session is at work, and unsaved edits are lost.

        CodeAlta Desktop runs an MCP server on this computer for the applications that drive it,
        at http://127.0.0.1:2582/mcp (port 2583 with --dev). Settings shows the address and turns
        the server off. Any start that opens the window can say where it listens:
          --mcp-port <port>      The port; 0 takes a free one.
          --mcp-host <address>   localhost, an IP address or a host name of this computer, such
                                 as its Tailscale name. An address other computers can reach
                                 asks for the access token that Settings shows.

        Isolated roots, for tests and development. The ~/.alta profile is not used, and every
        directory is an absolute path outside .alta:
          alta --data-root <new directory> --catalog-root <catalog copy> --allow-catalog-cache
               --allow-owned-host --project-root <directory> --discovery-home <directory>
               --instruction-root <project ancestor> --builtin-skill-root <directory>
              Start a host on the catalog copy. The copy can be written; plugins are not started.
          ... --review-owned-command-permissions
              Review each command request (Allow once / Deny / Cancel).
          ... --enable-owned-user-input
              Answer provider input forms. Do not enter secrets in them.

        Documentation: https://codealta.io
        """;

    internal static string Version => typeof(DesktopCommandLine).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "development";

    internal static int Run(string[] args, TextWriter output, TextWriter error, Func<DesktopLaunchOptions, int> startNative)
    {
        if (args is ["--help"] or ["-h"])
        {
            output.WriteLine(HelpText);
            return 0;
        }

        if (args is ["--version"])
        {
            output.WriteLine($"alta {Version}");
            return 0;
        }

        try
        {
            if (!TryParse(args, Directory.Exists, File.Exists, Environment.GetEnvironmentVariable(HomeVariable), out var options, out var message))
            {
                error.WriteLine(message);
                return 2;
            }

            if (IsAutomated(Environment.GetEnvironmentVariable(AutomatedVariable))) options = options! with { Automated = true };
            // What the sessions start (altacli, a terminal, the plugins) uses the same profile.
            if (options!.Profile is { } profile) Environment.SetEnvironmentVariable(HomeVariable, profile);
            return startNative(options!);
        }
        catch (Exception exception)
        {
            error.WriteLine(exception.Message);
            return 1;
        }
    }

    /// <summary>
    /// Whether the value of <see cref="AutomatedVariable"/> turns the automated start on: any value but an empty one,
    /// <c>0</c> or <c>false</c>.
    /// </summary>
    internal static bool IsAutomated(string? value)
    {
        var trimmed = value?.Trim();
        return !string.IsNullOrEmpty(trimmed) && trimmed != "0" && !trimmed.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    // Mandatory CLI seam. Tests supply existence facts without opening any storage or native services.
    internal static bool TryParse(string[] args, Func<string, bool> directoryExists, Func<string, bool> fileExists,
        out DesktopLaunchOptions? options, out string? error)
        => TryParse(args, directoryExists, fileExists, home: null, out options, out error);

    // home: the value of CODEALTA_HOME, the profile of a start that names none with --profile.
    internal static bool TryParse(string[] args, Func<string, bool> directoryExists, Func<string, bool> fileExists, string? home,
        out DesktopLaunchOptions? options, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(directoryExists);
        ArgumentNullException.ThrowIfNull(fileExists);
        options = null;
        error = InvalidOptions;
        // An automated start goes with any start, alta --exit included, where it changes nothing: the running
        // application decides how it exits.
        if (!TryTakeStartOptions(ref args, out var automated, out var noScenes, out var noGpu, out var mcpHost, out var mcpPort)) return false;
        if (noGpu && !OperatingSystem.IsLinux())
        {
            error = $"{NoGpuOption} is for Linux.";
            return false;
        }
        if (!TryParseStart(args, directoryExists, fileExists, home, out options, out error)) return false;
        if (options!.ExitRunning && (mcpHost is not null || mcpPort is not null || noScenes || noGpu))
        {
            options = null;
            error = InvalidOptions;
            return false;
        }
        options = options with { Automated = automated, NoScenes = noScenes, NoGpu = noGpu, McpHost = mcpHost, McpPort = mcpPort };
        return true;
    }

    private static bool TryParseStart(string[] args, Func<string, bool> directoryExists, Func<string, bool> fileExists, string? profileVariable,
        out DesktopLaunchOptions? options, out string? error)
    {
        options = null;
        error = InvalidOptions;
        if (TryParseNormalStart(args, directoryExists, fileExists, profileVariable, out options, out error) is { } normal) return normal;
        error = InvalidOptions;
        string? data = null;
        string? catalog = null;
        var allowCache = false;
        var allowOwned = false;
        var reviewCommands = false;
        var enableUserInput = false;
        string? project = null, home = null, instructions = null, builtin = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data-root" when data is null && i + 1 < args.Length:
                    data = args[++i];
                    break;
                case "--catalog-root" when catalog is null && i + 1 < args.Length:
                    catalog = args[++i];
                    break;
                case "--allow-catalog-cache" when !allowCache:
                    allowCache = true;
                    break;
                case "--allow-owned-host" when !allowOwned: allowOwned = true; break;
                case "--review-owned-command-permissions" when !reviewCommands: reviewCommands = true; break;
                case "--enable-owned-user-input" when !enableUserInput: enableUserInput = true; break;
                case "--project-root" when project is null && i + 1 < args.Length: project = args[++i]; break;
                case "--discovery-home" when home is null && i + 1 < args.Length: home = args[++i]; break;
                case "--instruction-root" when instructions is null && i + 1 < args.Length: instructions = args[++i]; break;
                case "--builtin-skill-root" when builtin is null && i + 1 < args.Length: builtin = args[++i]; break;
                default: return false;
            }
        }
        if (string.IsNullOrWhiteSpace(data) || !Path.IsPathFullyQualified(data)) return false;
        if (!allowOwned)
        {
            error = "Isolated roots require --allow-owned-host. Run alta --help for the required options.";
            return false;
        }
        if (!allowCache || string.IsNullOrWhiteSpace(catalog) || !Path.IsPathFullyQualified(catalog)) return false;
        if (ContainsAlta(data) || ContainsAlta(catalog)) return false;
        data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(data));
        catalog = Path.TrimEndingDirectorySeparator(Path.GetFullPath(catalog));
        if (ContainsAlta(data) || ContainsAlta(catalog) || Overlap(data, catalog)) return false;
        if (directoryExists(data) || fileExists(data)) return false;
        if (fileExists(catalog) || !directoryExists(catalog)) return false;
        var roots = new[] { project, home, instructions, builtin };
        if (roots.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || ContainsAlta(path))) return false;
        var normalized = roots.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!))).ToArray();
        if (normalized.Any(path => ContainsAlta(path) || !directoryExists(path) || fileExists(path))) return false;
        if (new[] { normalized[0], normalized[1], normalized[3] }.Any(path => Overlap(data, path))) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var ancestor = Path.EndsInDirectorySeparator(normalized[2]) ? normalized[2] : normalized[2] + Path.DirectorySeparatorChar;
        if (!string.Equals(normalized[0], normalized[2], comparison) && !normalized[0].StartsWith(ancestor, comparison)) return false;
        options = new DesktopLaunchOptions(data, catalog, new(normalized[0], normalized[1], normalized[2], normalized[3]))
        {
            ReviewOwnedCommandPermissions = reviewCommands,
            EnableOwnedUserInput = enableUserInput,
        };
        error = null;
        return true;
    }

    // A start on the ~/.alta profile, or on a separate one (--profile, CODEALTA_HOME): --dev, --wait or --exit, and the
    // folders it adds as projects with the spaces they join. Null when the arguments are not those of such a start (the
    // isolated roots, an unknown option).
    private static bool? TryParseNormalStart(string[] args, Func<string, bool> directoryExists, Func<string, bool> fileExists, string? home,
        out DesktopLaunchOptions? options, out string? error)
    {
        options = null;
        error = InvalidOptions;
        for (var check = 0; check < args.Length; check++)
        {
            var token = args[check];
            if (token == "--") break;
            if (token is SpaceOption or ProfileOption or OpenUrlOption or PromptOption)
            {
                check++; // Skip option value (which may start with '-' for --prompt).
                continue;
            }
            if (token.StartsWith('-') && token is not (CodeAltaInstanceProfile.DeveloperOption or ExitOption or WaitOption))
                return null;
        }
        bool developer = false, exit = false, wait = false, folders = false;
        string? profile = null;
        string? deepLinkUrl = null;
        string? prompt = null;
        var projects = new List<string>();
        var spaces = new List<string>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!folders)
            {
                switch (arg)
                {
                    case "--": folders = true; continue;
                    case CodeAltaInstanceProfile.DeveloperOption when !developer: developer = true; continue;
                    case ExitOption when !exit: exit = true; continue;
                    case WaitOption when !wait: wait = true; continue;
                    case SpaceOption when i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith('-'):
                        spaces.Add(args[++i].Trim());
                        continue;
                    case ProfileOption when profile is null && i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith('-'):
                        profile = args[++i];
                        continue;
                    case OpenUrlOption when deepLinkUrl is null && i + 1 < args.Length:
                        var candidateUrl = args[++i];
                        if (!DesktopDeepLink.IsDeepLinkUrl(candidateUrl))
                        {
                            error = "--open-url requires a codealta:// URL.";
                            return false;
                        }
                        if (candidateUrl.Length > DesktopDeepLink.MaxUrlLength)
                        {
                            error = $"The codealta:// URL exceeds the maximum length of {DesktopDeepLink.MaxUrlLength} characters.";
                            return false;
                        }
                        deepLinkUrl = candidateUrl;
                        continue;
                    case PromptOption when prompt is null && i + 1 < args.Length:
                        if (args[i + 1].Length > MaximumPromptLength)
                        {
                            error = $"--prompt takes at most {MaximumPromptLength} characters.";
                            return false;
                        }
                        prompt = args[++i];
                        continue;
                    case CodeAltaInstanceProfile.DeveloperOption or ExitOption or WaitOption or SpaceOption or ProfileOption or OpenUrlOption or PromptOption:
                        return false;
                }
            }

            if (!folders && DesktopDeepLink.IsDeepLinkUrl(arg))
            {
                if (deepLinkUrl is not null)
                {
                    error = "Only one codealta:// URL can be opened at a time.";
                    return false;
                }
                if (arg.Length > DesktopDeepLink.MaxUrlLength)
                {
                    error = $"The codealta:// URL exceeds the maximum length of {DesktopDeepLink.MaxUrlLength} characters.";
                    return false;
                }
                deepLinkUrl = arg;
                continue;
            }

            // A folder, read from the folder this start runs in.
            string path;
            try
            {
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(arg));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                error = $"'{arg}' is not the path of a folder.";
                return false;
            }

            if (!directoryExists(path))
            {
                error = $"The folder '{arg}' does not exist.";
                return false;
            }

            if (!projects.Contains(path, comparer)) projects.Add(path);
        }

        if (exit && (wait || projects.Count > 0 || spaces.Count > 0 || deepLinkUrl is not null || prompt is not null)) return false;
        if (deepLinkUrl is not null && (projects.Count > 0 || spaces.Count > 0 || prompt is not null))
        {
            error = "A codealta:// URL cannot be combined with folders, --space, or --prompt.";
            return false;
        }
        var named = profile is not null;
        profile ??= string.IsNullOrWhiteSpace(home) ? null : home;
        if (profile is not null)
        {
            if (developer)
            {
                error = named ? "--dev uses the developer instance of ~/.alta: it does not combine with --profile."
                    : $"--dev uses the developer instance of ~/.alta: it does not combine with the profile of {HomeVariable}.";
                return false;
            }

            try
            {
                profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.Trim()));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                error = $"'{profile}' is not the path of a profile folder.";
                return false;
            }

            if (fileExists(profile))
            {
                error = $"The profile '{profile}' is a file, not a folder.";
                return false;
            }
        }

        if (spaces.Count > 0 && projects.Count == 0)
        {
            error = "--space puts the folders given in a space: name a folder too, as in alta . --space work.";
            return false;
        }

        if (projects.Count > MaximumProjects || spaces.Count > MaximumProjects)
        {
            error = $"alta adds at most {MaximumProjects} folders or spaces at once.";
            return false;
        }

        options = (profile is null ? CreateDefaultOptions(developer, projects.FirstOrDefault()) : CreateProfileOptions(profile, projects.FirstOrDefault()))
            with { ExitRunning = exit, Wait = wait, Projects = projects, Spaces = spaces, DeepLinkUrl = deepLinkUrl, Prompt = prompt };
        error = null;
        return true;
    }

    internal static DesktopLaunchOptions CreateDefaultOptions() => CreateDefaultOptions(developer: false);

    internal static DesktopLaunchOptions CreateDefaultOptions(bool developer) => CreateDefaultOptions(developer, null);

    // The folder the application starts on: the first folder given, else the current one.
    private static DesktopLaunchOptions CreateDefaultOptions(bool developer, string? project)
    {
        var userProfile = UserProfile();
        var profile = CodeAltaInstanceProfile.Create(Path.Combine(userProfile, ".alta"), developer);
        return new DesktopLaunchOptions(
            // The developer instance has its own WebView profile: its own tabs and drafts, and its own
            // remote debugging port when one is requested.
            DefaultDataRoot(userProfile, developer),
            profile.GlobalRoot,
            // Match the TUI's normal startup: current project, standard profile, and the
            // built-in discovery defaults rather than the restricted explicit-root scope.
            new(project ?? Path.GetFullPath(Environment.CurrentDirectory), null, null, null))
        {
            StateRoot = developer ? profile.StateRoot : null,
            Developer = developer,
        };
    }

    /// <summary>
    /// The arguments that start the application again on the profile of a start (an update that starts it again): the
    /// <c>--profile</c> of a separate profile, which an inherited <c>CODEALTA_HOME</c> may not name; none for <c>~/.alta</c>.
    /// </summary>
    /// <param name="options">The options of the start.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    internal static IReadOnlyList<string> RelaunchArguments(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Profile is { } profile ? [ProfileOption, profile] : [];
    }

    /// <summary>The command that exits the running instance a start stands for: the normal one, the developer one or the one of a profile.</summary>
    /// <param name="options">The options of the start.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    internal static string ExitCommand(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var instance = options.Developer ? $" {CodeAltaInstanceProfile.DeveloperOption}" : options.Profile is { } profile ? $" {ProfileOption} \"{profile}\"" : "";
        return $"alta{instance} {ExitOption}";
    }

    // A separate profile keeps all of its data in its folder, the data of the window too: a profile is moved off the home
    // folder of the user (where it may not be trusted) as a whole.
    private static DesktopLaunchOptions CreateProfileOptions(string profile, string? project) =>
        new(Path.Combine(profile, ProfileDataFolder), profile, new(project ?? Path.GetFullPath(Environment.CurrentDirectory), null, null, null))
        {
            Profile = profile,
            IntegrationRoot = DefaultDataRoot(UserProfile(), developer: false),
        };

    private static string UserProfile()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
            throw new InvalidOperationException("Unable to determine the user profile directory for CodeAlta.");
        return userProfile;
    }

    private static string DefaultDataRoot(string userProfile, bool developer)
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            localData = Path.Combine(userProfile, ".local", "share");
        return Path.Combine(localData, "CodeAlta", developer ? "desktop-dev" : "desktop");
    }

    // Scan once, respecting option values and the end-of-options marker. In particular, a prompt can
    // literally be "--automated". Reject extra arguments after a handler URL before probing any paths.
    private static bool TryTakeStartOptions(ref string[] args, out bool automated, out bool noScenes, out bool noGpu, out string? host, out int? port)
    {
        automated = false;
        noScenes = false;
        noGpu = false;
        host = null;
        port = null;
        var rest = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--":
                    rest.AddRange(args[i..]);
                    args = [.. rest];
                    return true;
                case OpenUrlOption:
                    if (i != args.Length - 2 || !DesktopDeepLink.IsDeepLinkUrl(args[i + 1])) return false;
                    rest.Add(args[i]);
                    rest.Add(args[++i]);
                    break;
                case PromptOption or ProfileOption or SpaceOption:
                    if (i + 1 == args.Length) return false;
                    rest.Add(args[i]);
                    rest.Add(args[++i]);
                    break;
                case var url when url.StartsWith(DesktopDeepLink.SchemePrefix, StringComparison.OrdinalIgnoreCase):
                    if (i != args.Length - 1 || !DesktopDeepLink.IsDeepLinkUrl(url)) return false;
                    rest.Add(url);
                    break;
                case AutomatedOption:
                    if (automated) return false;
                    automated = true;
                    break;
                case NoScenesOption:
                    if (noScenes) return false;
                    noScenes = true;
                    break;
                case NoGpuOption:
                    if (noGpu) return false;
                    noGpu = true;
                    break;
                case McpHostOption when host is null && i + 1 < args.Length && IsMcpHost(args[i + 1]):
                    host = args[++i];
                    break;
                case McpPortOption when port is null && i + 1 < args.Length
                    && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= IPEndPoint.MaxPort:
                    port = value;
                    i++;
                    break;
                case McpHostOption or McpPortOption:
                    return false;
                default:
                    rest.Add(args[i]);
                    break;
            }
        }

        args = [.. rest];
        return true;
    }

    /// <summary>
    /// Whether <paramref name="host"/> names an address a server can listen on: <c>localhost</c>, an IP address or
    /// the host name of this computer.
    /// </summary>
    internal static bool IsMcpHost(string? host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        // An IPv4 address is written with its four parts: a number alone also parses as one.
        (host is { Length: > 0 } && !host.Contains('%') && IPAddress.TryParse(host, out var address) &&
            (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 || host.Count(static c => c == '.') == 3)) ||
        IsHostName(host);

    // A DNS name, such as the name of the computer on a Tailscale network: labels of letters, digits and hyphens,
    // with a letter somewhere so that it is not an address written another way.
    private static bool IsHostName(string? host)
    {
        if (host is not { Length: > 0 and <= 253 } || !host.Any(char.IsAsciiLetter)) return false;
        foreach (var label in host.TrimEnd('.').Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            if (!label.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        }

        return true;
    }

    private static bool ContainsAlta(string path) => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        .Any(part => part.TrimEnd(' ', '.').Equals(".alta", StringComparison.OrdinalIgnoreCase));

    private static bool Overlap(string first, string second)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(first, second, comparison) ||
            first.StartsWith(Path.EndsInDirectorySeparator(second) ? second : second + Path.DirectorySeparatorChar, comparison) ||
            second.StartsWith(Path.EndsInDirectorySeparator(first) ? first : first + Path.DirectorySeparatorChar, comparison);
    }
}
