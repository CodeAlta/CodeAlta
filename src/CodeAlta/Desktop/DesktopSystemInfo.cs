using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using CodeAlta.ModelServers;
using CodeAlta.ModelServers.Hardware;
using NeoAstra;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>One fact of the system CodeAlta runs on.</summary>
/// <param name="Label">What it is, in English: a report is read by others than the user. The page has it in the language of the user.</param>
/// <param name="Value">What was read, for people.</param>
internal sealed record DesktopSystemFact(string Label, string Value);

/// <summary>
/// What a problem depends on and that a report of it should say: CodeAlta and its .NET, the system, the processor and the GPU,
/// the screens, the power mode, the web view and what changes how it draws. The log of each start, Settings → About and
/// what is copied there say the same. It names no computer, account or project: the home folder is <c>~</c>, and only the
/// names of the start options are told. The plugins of the user are told by their names. What cannot be read is left out.
/// </summary>
internal sealed class DesktopSystemInfo
{
    /// <summary>The variables that change how GTK and WebKit draw, set by the user or by NeoAstra for a faulty driver.</summary>
    private static readonly string[] DrawingVariables = ["WEBKIT_DISABLE_DMABUF_RENDERER", "WEBKIT_DMABUF_RENDERER_FORCE_SHM", "WEBKIT_DISABLE_COMPOSITING_MODE", "WEBKIT_SKIA_ENABLE_CPU_RENDERING",
        "GSK_RENDERER", "GDK_BACKEND", "GDK_DEBUG", "GDK_DISABLE", "GDK_SCALE", "GDK_DPI_SCALE"];

    /// <summary>How long a report waits for the hardware, which the host reads while it starts.</summary>
    private static readonly TimeSpan HardwareLimit = TimeSpan.FromSeconds(20);

    private readonly Func<CancellationToken, Task<HardwareInventory>> _readHardware;

    /// <summary>Creates the facts of this computer.</summary>
    /// <param name="readHardware">Gives the hardware: what the host has read at its start, where it runs model servers.</param>
    internal DesktopSystemInfo(Func<CancellationToken, Task<HardwareInventory>> readHardware) => _readHardware = readHardware;

    /// <summary>Runs the tools that tell the power mode; its tests choose it.</summary>
    internal ProgramRunner Run { get; init; } = HardwareProbe.RunProgramAsync;

    /// <summary>The web view and its version; null when it is not known.</summary>
    internal string? WebView { get; init; }

    /// <summary>Reads the displays, on the thread it needs.</summary>
    internal Func<Task<IReadOnlyList<NeoDisplay>>>? Displays { get; init; }

    /// <summary>The plugins that run, each with its version when it is not one of CodeAlta's own.</summary>
    internal Func<IEnumerable<string>>? Plugins { get; init; }

    /// <summary>The arguments of the process, without the program.</summary>
    internal IReadOnlyList<string> Arguments { get; init; } = Environment.GetCommandLineArgs()[1..];

    /// <summary>The home folder of the user, written <c>~</c>.</summary>
    internal string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Reads an environment variable of the desktop session on Linux.</summary>
    internal Func<string, string?> Variable { get; init; } = DesktopGtk.GetEnvironmentVariable;

    /// <summary>Reads the facts, in the order they are shown.</summary>
    internal async Task<IReadOnlyList<DesktopSystemFact>> ReadAsync(CancellationToken cancellationToken)
    {
        var facts = new List<DesktopSystemFact>();
        void Add(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 32_768
                || value.Any(static c => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')) return;
            facts.Add(new(label, ShortenHome(value.Trim(), Home)));
        }

        Add("CodeAlta", DesktopCommandLine.Version);
        Add(".NET runtime", RuntimeInformation.FrameworkDescription);
        Add("Runtime folder", Path.GetDirectoryName(typeof(object).Assembly.Location));
        Add(".NET installation", DesktopIntegration.DotnetRoot());
        Add("Executable", Environment.ProcessPath);
        Add("Operating system", OperatingSystemName());
        var hardware = await TryAsync(async () => await _readHardware(cancellationToken).WaitAsync(HardwareLimit, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Add("Processor", string.Join(", ", new[] { hardware?.CpuName, RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() }.Where(static part => !string.IsNullOrWhiteSpace(part))));
        if (hardware?.MemoryBytes is { } memory) Add("Installed memory", Gibibytes(memory));
        Add("GPU", string.Join("; ", (hardware?.Gpus ?? []).Select(DescribeGpu)));
        Add("Monitors", await TryAsync(async () => Displays is null ? null : DescribeDisplays(await Displays().WaitAsync(cancellationToken).ConfigureAwait(false))).ConfigureAwait(false));
        Add("Power mode", await TryAsync(() => PowerModeAsync(cancellationToken)).ConfigureAwait(false));
        Add("Language", CultureInfo.CurrentUICulture.Name is { Length: > 0 } language ? language : "invariant");
        Add("Web view", WebView);
        if (OperatingSystem.IsLinux())
        {
            Add("GTK", DesktopGtk.Version?.ToString());
            Add("Desktop session", string.Join(", ", new[] { Variable("XDG_CURRENT_DESKTOP"), Variable("XDG_SESSION_TYPE") }.Where(static part => !string.IsNullOrEmpty(part))));
            Add("Drawing variables", string.Join(" ", DrawingVariables.Select(name => (Name: name, Value: Variable(name))).Where(static pair => pair.Value is { Length: > 0 }).Select(static pair => $"{pair.Name}={pair.Value}")));
        }

        Add("Start options", StartOptions(Arguments));
        Add("Plugins", Plugins is null ? null : string.Join(", ", Plugins()));
        return facts;
    }

    /// <summary>The facts as text for the log.</summary>
    internal static string Describe(IReadOnlyList<DesktopSystemFact> facts, string separator) => string.Join(separator, facts.Select(static fact => $"{fact.Label}: {fact.Value}"));

    /// <summary>Writes the facts to the log. Never throws.</summary>
    internal async Task LogAsync()
    {
        var logger = LogManager.GetLogger("CodeAlta.Desktop");
        try { logger.Info(Describe(await ReadAsync(CancellationToken.None).ConfigureAwait(false), "; ")); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { logger.Warn(exception, "What CodeAlta runs on could not be read."); }
    }

    /// <summary>A text with the home folder of the user, which holds the name of their account, as <c>~</c>.</summary>
    internal static string ShortenHome(string text, string home)
    {
        home = home.TrimEnd('/', '\\');
        // Only whole: /home/benjamin is not the home folder /home/ben.
        return home.Length == 0 ? text
            : Regex.Replace(text, Regex.Escape(home) + @"(?![\w.-])", "~", OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant : RegexOptions.None);
    }

    /// <summary>The names of the start options, without what they were given: a path or a name is the user's own.</summary>
    internal static string? StartOptions(IReadOnlyList<string> arguments)
    {
        var names = new List<string>();
        for (var index = 0; index < arguments.Count && arguments[index] != "--"; index++)
        {
            if (arguments[index].StartsWith('-')) names.Add(arguments[index].Split('=', 2)[0]);
            if (DesktopCommandLine.TakesValue(arguments[index])) index++;
        }

        return names.Count == 0 ? null : string.Join(" ", names);
    }

    /// <summary>The displays: the size, the exact refresh rate (one of 164.958 Hz is not one of 165 Hz to a web view) and the scale of each.</summary>
    internal static string DescribeDisplays(IReadOnlyList<NeoDisplay> displays)
        => string.Join("; ", displays.Select(static display => DescribeDisplay(display.Bounds.Width, display.Bounds.Height, display.RefreshRate, display.ScaleFactor)));

    /// <summary>One display, as <see cref="DescribeDisplays"/> writes it.</summary>
    internal static string DescribeDisplay(double width, double height, double? rate, double scale)
        => string.Create(CultureInfo.InvariantCulture, $"{width:0}x{height:0}{(rate is > 0 ? string.Create(CultureInfo.InvariantCulture, $" at {rate:0.###} Hz") : "")}, scale {scale:0.##}");

    /// <summary>The text in an answer of <c>busctl call</c> that gives a property (<c>v s "power-saver"</c>); null for another answer.</summary>
    internal static string? BusString(string? answer)
        => answer?.Trim() is ['v', ' ', 's', ' ', '"', .. var value, '"'] && value.Length > 0 ? value : null;

    /// <summary>Whether macOS says it is in its low power mode, from <c>pmset -g</c>; null when it does not say it.</summary>
    internal static bool? LowPowerMode(string? settings)
    {
        foreach (var line in (settings ?? "").AsSpan().EnumerateLines())
            if (line.Trim().StartsWith("lowpowermode", StringComparison.Ordinal)) return line.Trim().EndsWith("1", StringComparison.Ordinal);
        return null;
    }

    /// <summary>The web view and the NeoAstra that runs it, whose version is the one of its package.</summary>
    internal static string DescribeWebView(string name, string? version)
        => $"{name} {version} (NeoAstra {typeof(NeoDisplay).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]})";

    private static string DescribeGpu(GpuInfo gpu)
    {
        var details = new[] { gpu.PciId, gpu.Integrated ? "integrated" : gpu.MemoryBytes is { } bytes ? Gibibytes(bytes) : null }.Where(static detail => detail is not null).ToArray();
        return details.Length == 0 ? gpu.Name : $"{gpu.Name} ({string.Join(", ", details)})";
    }

    private static string Gibibytes(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024 * 1024):0.#} GiB");

    // .NET names the distribution on Linux and the build on Windows; on macOS only the kernel, and not the kernel on Linux.
    private static string OperatingSystemName()
        => OperatingSystem.IsMacOS() ? $"macOS {Environment.OSVersion.Version}"
            : OperatingSystem.IsLinux() ? $"{RuntimeInformation.OSDescription} (Linux {Environment.OSVersion.Version})"
            : RuntimeInformation.OSDescription;

    private async Task<string?> PowerModeAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows()) return GetSystemPowerStatus(out var status) ? status.SystemStatusFlag == 1 ? "energy saver on" : "energy saver off" : null;
        if (OperatingSystem.IsMacOS())
            return LowPowerMode(await Run("pmset", ["-g"], cancellationToken).ConfigureAwait(false)) is { } low ? low ? "low power mode on" : "low power mode off" : null;
        // The daemon of the desktops (power-profiles-daemon, or tuned in its place), by its name and by that it had before.
        // One the user stopped is not started for this: busctl heeds --auto-start=no in a call, and not in get-property.
        foreach (var (name, path) in new[] { ("org.freedesktop.UPower.PowerProfiles", "/org/freedesktop/UPower/PowerProfiles"), ("net.hadess.PowerProfiles", "/net/hadess/PowerProfiles") })
            if (BusString(await Run("busctl", ["--system", "--auto-start=no", "call", name, path, "org.freedesktop.DBus.Properties", "Get", "ss", name, "ActiveProfile"], cancellationToken).ConfigureAwait(false)) is { } profile) return profile;
        return null;
    }

    // A fact that cannot be read is left out: the others are still worth telling.
    private static async Task<T?> TryAsync<T>(Func<Task<T>> read)
    {
        try { return await read().ConfigureAwait(false); }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException)) { return default; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
