using System.Diagnostics;
using System.Text;
using CodeAlta.Core.Processes;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>
/// Wires a locally staged CodeAlta tool version into the .NET global tool store once the running application
/// exits, then launches the new version immediately. Because packages are already downloaded and unpacked by
/// <see cref="DesktopUpdateStager"/> before exit, the post-exit helper only renames the staged version folder,
/// swaps the launcher, cleans up the previous version, and starts CodeAlta again.
/// </summary>
internal static class DesktopUpdateInstaller
{
    // How long the script waits for the application to end before giving up, in seconds.
    private const int WaitSeconds = 900;

    /// <summary>The <c>dotnet</c> of the installation this process runs on; null when it cannot be found.</summary>
    internal static string? DotnetPath()
    {
        var root = DesktopIntegration.DotnetRoot();
        if (root is null) return null;
        var path = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// The Windows rewire script. It stops without touching the installed tool when the application is still
    /// running after the wait, or when <paramref name="cancel"/> appears (the user canceled exit).
    /// </summary>
    internal static string WindowsApplyScript(int processId, StagedDesktopUpdate staged, string log, string result, string cancel)
        => WindowsApplyScript(processId, staged, log, result, cancel, relaunch: []);

    // relaunch: the arguments the application is started again with, those that select its profile (--profile).
    internal static string WindowsApplyScript(int processId, StagedDesktopUpdate staged, string log, string result, string cancel,
        IReadOnlyList<string> relaunch)
    {
        ArgumentNullException.ThrowIfNull(staged);
        var script = new StringBuilder();
        script.Append("@echo off\r\n");
        // The script is UTF-8: paths keep their characters whatever the console's code page.
        script.Append("chcp 65001 >nul\r\n");
        script.Append("setlocal enableextensions\r\n");
        script.Append("set /a tries=0\r\n");
        script.Append(":wait\r\n");
        script.Append("if exist ").Append(BatchQuote(cancel)).Append(" exit /b 3\r\n");
        script.Append("tasklist /FI \"PID eq ").Append(processId).Append("\" /NH 2>nul | find \" ").Append(processId).Append(" \" >nul\r\n");
        script.Append("if errorlevel 1 goto apply\r\n");
        script.Append("set /a tries+=1\r\n");
        script.Append("if %tries% geq ").Append(WaitSeconds).Append(" exit /b 2\r\n");
        // A wait of about a second that needs no console.
        script.Append("ping -n 2 127.0.0.1 >nul\r\n");
        script.Append("goto wait\r\n");
        script.Append(":apply\r\n");
        script.Append("if exist ").Append(BatchQuote(cancel)).Append(" exit /b 3\r\n");
        var quotedLog = BatchQuote(log);
        var quotedTarget = BatchQuote(staged.TargetVersionDirectory);
        var quotedStaged = BatchQuote(staged.StagedVersionDirectory);
        var quotedStagedLauncher = BatchQuote(staged.StagedLauncherPath);
        var quotedLauncher = BatchQuote(staged.LauncherPath);
        script.Append("> ").Append(quotedLog).Append(" echo Applying CodeAlta ").Append(staged.Version.Replace("%", "%%", StringComparison.Ordinal)).Append("\r\n");
        script.Append("if exist ").Append(quotedTarget).Append(" rmdir /s /q ").Append(quotedTarget).Append(" >> ").Append(quotedLog).Append(" 2>&1\r\n");
        script.Append("move ").Append(quotedStaged).Append(' ').Append(quotedTarget).Append(" >> ").Append(quotedLog).Append(" 2>&1\r\n");
        script.Append("if errorlevel 1 goto failed\r\n");
        script.Append("copy /y ").Append(quotedStagedLauncher).Append(' ').Append(quotedLauncher).Append(" >> ").Append(quotedLog).Append(" 2>&1\r\n");
        script.Append("if errorlevel 1 goto rollback\r\n");
        script.Append("> ").Append(BatchQuote(result)).Append(" echo 0\r\n");
        if (!string.IsNullOrWhiteSpace(staged.PreviousVersionDirectory))
        {
            var quotedOld = BatchQuote(staged.PreviousVersionDirectory);
            script.Append("if exist ").Append(quotedOld).Append(" rmdir /s /q ").Append(quotedOld).Append(" >> ").Append(quotedLog).Append(" 2>&1\r\n");
        }
        var quotedStageRoot = BatchQuote(staged.StageRoot);
        script.Append("if exist ").Append(quotedStageRoot).Append(" rmdir /s /q ").Append(quotedStageRoot).Append(" >> ").Append(quotedLog).Append(" 2>&1\r\n");
        script.Append("goto relaunch\r\n");
        script.Append(":rollback\r\n");
        script.Append("move ").Append(quotedTarget).Append(' ').Append(quotedStaged).Append(" >> ").Append(quotedLog).Append(" 2>&1\r\n");
        script.Append(":failed\r\n");
        script.Append("> ").Append(BatchQuote(result)).Append(" echo 1\r\n");
        script.Append(":relaunch\r\n");
        // The launcher is the SDK's script for the installed version. The helper becomes it (no call, so
        // nothing returns here): it runs in this console, which has no window, until the application's window
        // is shown (see DesktopTerminalStart).
        script.Append(quotedLauncher);
        foreach (var argument in relaunch) script.Append(' ').Append(BatchArgument(argument));
        script.Append("\r\n");
        return script.ToString();
    }

    /// <summary>
    /// The macOS and Linux rewire script; on macOS the application is started again through its bundle. On macOS the
    /// script runs in <see cref="MacHelperInfoPlist"/>'s bundle, a job of its own for launchd: what it leaves
    /// behind ends with it, so it becomes the launcher instead of starting it in the background. The bundle of
    /// the application starts the version <paramref name="appLink"/> names (<see cref="DesktopMacBundle"/>):
    /// the script points it at the version the launcher now starts before it opens the bundle.
    /// </summary>
    internal static string UnixApplyScript(int processId, StagedDesktopUpdate staged, string log, string result, string cancel, string? bundle, string? appLink, bool macOS)
        => UnixApplyScript(processId, staged, log, result, cancel, bundle, appLink, macOS, relaunch: []);

    // relaunch: the arguments the application is started again with, those that select its profile (--profile). The bundle
    // is then opened as a new instance with them: an instance of the bundle on another profile may run, which open would
    // only bring to the front.
    internal static string UnixApplyScript(int processId, StagedDesktopUpdate staged, string log, string result, string cancel, string? bundle,
        string? appLink, bool macOS, IReadOnlyList<string> relaunch)
    {
        ArgumentNullException.ThrowIfNull(staged);
        var script = new StringBuilder();
        var quotedCancel = DesktopIntegration.ShellQuote(cancel);
        var quotedLog = DesktopIntegration.ShellQuote(log);
        var quotedResult = DesktopIntegration.ShellQuote(result);
        var quotedTarget = DesktopIntegration.ShellQuote(staged.TargetVersionDirectory);
        var quotedStaged = DesktopIntegration.ShellQuote(staged.StagedVersionDirectory);
        var quotedStagedLauncher = DesktopIntegration.ShellQuote(staged.StagedLauncherPath);
        var quotedLauncher = DesktopIntegration.ShellQuote(staged.LauncherPath);
        var quotedStageRoot = DesktopIntegration.ShellQuote(staged.StageRoot);

        script.Append("#!/bin/sh\n");
        script.Append("tries=0\n");
        script.Append("while kill -0 ").Append(processId).Append(" 2>/dev/null; do\n");
        script.Append("  [ -e ").Append(quotedCancel).Append(" ] && exit 3\n");
        script.Append("  tries=$((tries + 1))\n");
        script.Append("  [ \"$tries\" -ge ").Append(WaitSeconds).Append(" ] && exit 2\n");
        // Poll quickly right after exit so restart feels immediate, then fall back to 1s while a dialog is open.
        script.Append("  if [ \"$tries\" -le 10 ]; then sleep 0.2 2>/dev/null || sleep 1; else sleep 1; fi\n");
        script.Append("done\n");
        script.Append("[ -e ").Append(quotedCancel).Append(" ] && exit 3\n");
        script.Append("rc=0\n");
        script.Append("{\n");
        script.Append("  if [ -e ").Append(quotedTarget).Append(" ]; then rm -rf ").Append(quotedTarget).Append("; fi\n");
        script.Append("  mv ").Append(quotedStaged).Append(' ').Append(quotedTarget).Append(" || rc=$?\n");
        script.Append("  if [ \"$rc\" -eq 0 ]; then\n");
        var moveLauncher = macOS ? "/bin/mv -fh " : "mv -f ";
        script.Append("    ").Append(moveLauncher).Append(quotedStagedLauncher).Append(' ').Append(quotedLauncher).Append(" || rc=$?\n");
        script.Append("    if [ \"$rc\" -ne 0 ]; then\n");
        script.Append("      mv ").Append(quotedTarget).Append(' ').Append(quotedStaged).Append(" 2>/dev/null || true\n");
        script.Append("    fi\n");
        script.Append("  fi\n");
        script.Append("} > ").Append(quotedLog).Append(" 2>&1\n");
        script.Append("echo \"$rc\" > ").Append(quotedResult).Append('\n');
        script.Append("if [ \"$rc\" -eq 0 ]; then\n");
        if (!string.IsNullOrWhiteSpace(staged.PreviousVersionDirectory))
            script.Append("  rm -rf ").Append(DesktopIntegration.ShellQuote(staged.PreviousVersionDirectory)).Append(" >> ").Append(quotedLog).Append(" 2>&1 || true\n");
        script.Append("  rm -rf ").Append(quotedStageRoot).Append(" >> ").Append(quotedLog).Append(" 2>&1 || true\n");
        script.Append("fi\n");

        var linked = "true";
        if (appLink is not null)
        {
            // The launcher is a link to the host of the installed version, beside the application.
            var link = DesktopIntegration.ShellQuote(appLink);
            script.Append("if [ -L ").Append(link).Append(" ] && target=$(/usr/bin/readlink ").Append(quotedLauncher).Append("); then\n");
            // The paths of the script are the system's own, with `/` whatever system writes the script.
            script.Append("  case \"$target\" in /*) ;; *) target=").Append(DesktopIntegration.ShellQuote(UnixDirectory(staged.LauncherPath))).Append("/\"$target\" ;; esac\n");
            // Like RefreshAppLink, replace the symlink in one rename. ln -f unlinks it first, leaving a gap
            // for a concurrent launch. macOS mv -h replaces the link rather than moving into its target.
            script.Append("  next=").Append(link).Append(".update.$$\n");
            script.Append("  if /bin/ln -sh \"$(/usr/bin/dirname \"$target\")\" \"$next\"; then\n");
            script.Append("    /bin/mv -fh \"$next\" ").Append(link).Append(" || /bin/rm -f \"$next\"\n  fi\n");
            script.Append("fi\n");
            // A bundle whose link names no application would start nothing.
            linked = "{ [ ! -L " + link + " ] || [ -e " + DesktopIntegration.ShellQuote(appLink.TrimEnd('/') + "/" + typeof(DesktopUpdateInstaller).Assembly.GetName().Name + ".dll") + " ]; }";
        }
        var words = string.Concat(relaunch.Select(static argument => " " + DesktopIntegration.ShellQuote(argument)));
        if (bundle is not null)
        {
            // The bundle keeps the icon and the place of the application in the Dock; the launcher when it does not open.
            var open = relaunch.Count == 0 ? DesktopIntegration.ShellQuote(bundle) : "-n " + DesktopIntegration.ShellQuote(bundle) + " --args" + words;
            script.Append("if [ -d ").Append(DesktopIntegration.ShellQuote(bundle)).Append(" ] && ").Append(linked).Append(" && /usr/bin/open ").Append(open).Append("; then exit 0; fi\n");
        }
        if (macOS) script.Append("exec ").Append(quotedLauncher).Append(words).Append(" >/dev/null 2>&1\n");
        else script.Append("nohup ").Append(quotedLauncher).Append(words).Append(" >/dev/null 2>&1 &\n");
        return script.ToString();
    }

    // The folder of a path of macOS or Linux: what `dirname` gives.
    private static string UnixDirectory(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash > 0 ? trimmed[..slash] : "/";
    }

    /// <summary>
    /// The <c>Info.plist</c> of the bundle the macOS script runs as. launchd ends every process an application
    /// started once that application exits, a detached one too: the script, started by CodeAlta, died with it
    /// in the middle of the update. Opened as an application of its own, it outlives CodeAlta. It runs in the
    /// background: no icon in the Dock, no menu bar.
    /// </summary>
    internal static string MacHelperInfoPlist() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>CFBundleName</key><string>CodeAlta Update</string>
          <key>CFBundleIdentifier</key><string>{DesktopIntegration.MacBundleIdentifier}.update</string>
          <key>CFBundleExecutable</key><string>{MacHelperExecutable}</string>
          <key>CFBundlePackageType</key><string>APPL</string>
          <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
          <key>LSMinimumSystemVersion</key><string>11.0</string>
          <key>LSBackgroundOnly</key><true/>
        </dict>
        </plist>

        """.ReplaceLineEndings("\n");

    /// <summary>
    /// The executable of the macOS helper bundle: it runs <paramref name="script"/>, written beside the bundle
    /// for each update, so that the bundle itself is written once and never changes after it was opened.
    /// </summary>
    internal static string MacHelperScript(string script) => "#!/bin/sh\nexec /bin/sh " + DesktopIntegration.ShellQuote(script) + "\n";

    // The executable of the macOS helper bundle.
    private const string MacHelperExecutable = "update";

    // How long the start of the macOS helper may take before the update is reported as not started.
    private static readonly TimeSpan OpenPatience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Starts the rewire-and-relaunch helper for <paramref name="staged"/>. The swap happens once the
    /// application has exited; until then <see cref="Cancel"/> calls it off while keeping the staged files.
    /// </summary>
    /// <param name="dataRoot">The data of the window of this instance, where the script and its outcome are kept.</param>
    /// <param name="integrationRoot">The root of the entry of the desktop, one for the computer, whose application link is refreshed on macOS.</param>
    /// <param name="staged">The locally staged update ready to be wired in.</param>
    /// <param name="relaunch">The arguments the application is started again with: those that select its profile.</param>
    /// <returns>True when the helper script is running.</returns>
    internal static bool StartApply(string dataRoot, string integrationRoot, StagedDesktopUpdate staged, IReadOnlyList<string> relaunch)
    {
        ArgumentNullException.ThrowIfNull(staged);
        if (!staged.ExistsOnDisk()) return false;
        try
        {
            var folder = Folder(dataRoot);
            Directory.CreateDirectory(folder);
            var (log, result, cancel) = (Path.Combine(folder, "update.log"), Path.Combine(folder, "result.txt"), Path.Combine(folder, "cancel"));
            foreach (var stale in new[] { result, cancel }) File.Delete(stale);
            var start = new ProcessStartInfo { CreateNoWindow = true, WorkingDirectory = folder };
            if (OperatingSystem.IsWindows())
            {
                var script = Path.Combine(folder, "update.cmd");
                File.WriteAllText(script, WindowsApplyScript(Environment.ProcessId, staged, log, result, cancel, relaunch), new UTF8Encoding(false));
                start.FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } shell ? shell : "cmd.exe";
                start.ArgumentList.Add("/d");
                start.ArgumentList.Add("/c");
                start.ArgumentList.Add(script);
            }
            else if (OperatingSystem.IsMacOS())
            {
                var script = Path.Combine(folder, "update.sh");
                File.WriteAllText(script, UnixApplyScript(Environment.ProcessId, staged, log, result, cancel,
                    DesktopIntegration.EntryPath(), DesktopMacBundle.AppLink(integrationRoot), macOS: true, relaunch), new UTF8Encoding(false));
                var helper = Path.Combine(folder, "CodeAlta Update.app");
                var contents = Path.Combine(helper, "Contents");
                var executable = Path.Combine(contents, "MacOS", MacHelperExecutable);
                Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
                WriteChanged(Path.Combine(contents, "Info.plist"), MacHelperInfoPlist());
                if (WriteChanged(executable, MacHelperScript(script)))
                    File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                start.FileName = "/usr/bin/open";
                // A new instance, in the background: the window keeps the focus until it closes.
                start.ArgumentList.Add("-n");
                start.ArgumentList.Add("-g");
                start.ArgumentList.Add(helper);
                var opening = ProcessRunner.Run(start, OpenPatience);
                if (opening.Status == ProcessRunStatus.NotStarted) throw new System.ComponentModel.Win32Exception(opening.StartFailure);
                if (opening.Succeeded) return true;
                LogManager.GetLogger("CodeAlta.Desktop").Warn($"The update could not be started: {start.FileName} did not open {helper}.");
                // A helper that started all the same must not update once the application exits later.
                Cancel(dataRoot);
                return false;
            }
            else
            {
                var script = Path.Combine(folder, "update.sh");
                File.WriteAllText(script, UnixApplyScript(Environment.ProcessId, staged, log, result, cancel, bundle: null, appLink: null, macOS: false, relaunch),
                    new UTF8Encoding(false));
                start.FileName = "/bin/sh";
                start.ArgumentList.Add(script);
                // Detached from this process, which is about to end.
                start.StartDetached = true;
            }
            ProcessLauncher.Start(start);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            LogManager.GetLogger("CodeAlta.Desktop").Warn($"The update could not be started: {exception.Message}");
            return false;
        }
    }

    /// <summary>Calls a started restart helper off: the script ends without touching the installed tool.</summary>
    internal static void Cancel(string dataRoot)
    {
        try
        {
            var folder = Folder(dataRoot);
            if (Directory.Exists(folder)) File.WriteAllText(Path.Combine(folder, "cancel"), string.Empty);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The script gives up after its wait. */ }
    }

    /// <summary>
    /// How the update of the previous run went, read once: <c>ok</c>, <c>failed</c>, or null when no update
    /// ran. The record is removed, so the next start says nothing.
    /// </summary>
    internal static string? ConsumeResult(string dataRoot)
    {
        try
        {
            var path = Path.Combine(Folder(dataRoot), "result.txt");
            if (!File.Exists(path)) return null;
            var code = File.ReadAllText(path).Trim();
            File.Delete(path);
            return code == "0" ? "ok" : "failed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Best-effort startup cleanup of abandoned update downloads, leftover <c>.store/.stage/codealta-*</c>
    /// folders, and unlocked older versions left behind when another profile kept them open during an update.
    /// Never removes the running version or the version currently targeted by <paramref name="launcherPath"/>.
    /// </summary>
    internal static void CleanupStaleArtifacts(string dataRoot, string? launcherPath, string? runningVersionDirectory, string packageId = "CodeAlta")
    {
        try
        {
            DesktopUpdateStager.SafeDeleteDirectory(Path.Combine(Folder(dataRoot), "staged"));
            if (string.IsNullOrWhiteSpace(launcherPath) || Path.GetDirectoryName(launcherPath) is not { Length: > 0 } toolsDir)
                return;

            var packageIdLower = packageId.ToLowerInvariant();
            var stageRoot = Path.Combine(toolsDir, ".store", ".stage");
            if (Directory.Exists(stageRoot))
            {
                var prefix = packageIdLower + "-";
                foreach (var dir in Directory.EnumerateDirectories(stageRoot))
                {
                    if (Path.GetFileName(dir).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        DesktopUpdateStager.SafeDeleteDirectory(dir);
                }
            }

            // Only prune sibling versions when we positively know both the running version and the launcher's target.
            var launcherVersionDir = LauncherTargetVersionDirectory(launcherPath, packageId, OperatingSystem.IsWindows());
            if (string.IsNullOrWhiteSpace(runningVersionDirectory) || string.IsNullOrWhiteSpace(launcherVersionDir))
                return;

            var packageStore = Path.Combine(toolsDir, ".store", packageIdLower);
            if (!Directory.Exists(packageStore)) return;
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var keepRunning = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runningVersionDirectory));
            var keepLauncher = Path.TrimEndingDirectorySeparator(Path.GetFullPath(launcherVersionDir));

            foreach (var dir in Directory.EnumerateDirectories(packageStore))
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                if (string.Equals(full, keepRunning, comparison) || string.Equals(full, keepLauncher, comparison))
                    continue;
                DesktopUpdateStager.SafeDeleteDirectory(full);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Best-effort cleanup at startup.
        }
    }

    /// <summary>
    /// Resolves the tool version directory (<c>&lt;tools&gt;/.store/&lt;packageId&gt;/&lt;version&gt;</c>)
    /// referenced by <paramref name="launcherPath"/>, or null if the launcher cannot be parsed.
    /// </summary>
    internal static string? LauncherTargetVersionDirectory(string launcherPath, string packageId, bool windows)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(launcherPath) || Path.GetDirectoryName(launcherPath) is not { Length: > 0 } toolsDir)
                return null;

            string? targetPath;
            if (windows)
            {
                if (!File.Exists(launcherPath)) return null;
                var content = File.ReadAllText(launcherPath);
                const string prefix = "%~dp0";
                var start = content.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (start < 0) return null;
                start += prefix.Length;
                var end = content.IndexOf('"', start);
                if (end < 0) end = content.IndexOfAny(['\r', '\n', ' '], start);
                var relative = (end < 0 ? content[start..] : content[start..end]).Trim();
                if (relative.Length == 0) return null;
                targetPath = Path.Combine(toolsDir, relative);
            }
            else
            {
                var linkTarget = new FileInfo(launcherPath).LinkTarget;
                if (string.IsNullOrWhiteSpace(linkTarget)) return null;
                targetPath = Path.IsPathRooted(linkTarget) ? linkTarget : Path.Combine(toolsDir, linkTarget);
            }

            return DesktopUpdateStager.InstalledVersionDirectory(targetPath, packageId, windows);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string Folder(string dataRoot) => Path.Combine(dataRoot, "update");

    // Writes a file of the helper bundle only when its content changed. Returns whether it was written.
    private static bool WriteChanged(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content) return false;
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return true;
    }

    // A quoted batch word; a percent sign would otherwise start a variable.
    internal static string BatchQuote(string value) => "\"" + value.Replace("%", "%%", StringComparison.Ordinal) + "\"";

    // An argument the launcher passes on to the application, quoted as a batch word and as the application reads its
    // command line: backslashes before a quote are doubled, so that D:\ or \\server\share\ does not escape the closing quote.
    internal static string BatchArgument(string value)
    {
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            // Backslashes before a quote of the value are doubled, and the quote escaped.
            quoted.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
            backslashes = 0;
            quoted.Append(character == '%' ? "%%" : character.ToString());
        }

        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }
}
