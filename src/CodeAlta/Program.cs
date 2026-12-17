using CodeAlta.Desktop;

namespace CodeAlta;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // The speech worker is this executable too: it has no window and answers on its standard streams.
        if (args is [Desktop.Speech.SpeechWorker.Option]) return Desktop.Speech.SpeechWorker.RunProcess();
        // So is the embedding worker of search by meaning.
        if (args is [Desktop.Search.Embedding.EmbeddingWorker.Option]) return Desktop.Search.Embedding.EmbeddingWorker.RunProcess();
        // So is the worker of the models that find names for the pseudonymization of confidential sessions.
        if (args is [CodeAlta.Pseudonymization.Ner.NerWorker.Option]) return CodeAlta.Pseudonymization.Ner.NerWorker.RunProcess();
        // So is the worker of a sandboxed session, which runs its tools inside the sandbox.
        if (args is [CodeAlta.Sandbox.Worker.SandboxWorker.Option]) return CodeAlta.Sandbox.Worker.SandboxWorker.RunAsync().GetAwaiter().GetResult();
        // Started by the system as CodeAlta.app, this process starts again through the user's login shell for
        // the PATH of a terminal; it returns here only when it was started in another way, or has been already.
        DesktopIntegration.DesktopEntryChange? refreshed = null;
        if (OperatingSystem.IsMacOS())
        {
            if (DesktopMacBundle.ConsumeReexec(out var iconChanged))
                refreshed = new DesktopIntegration.DesktopEntryChange(Added: false, IconChanged: iconChanged) { Written = true };
            else DesktopMacBundle.EnterLoginShell(args);
        }
        // A child command-line tool CodeAlta starts (an ACP agent, the Claude Code CLI, …) shares this process
        // group, and some send SIGHUP to it when they stop; the default action would end this windowed
        // application with them, so the hangup is ignored. Children reset it to the default on exec.
        if (!OperatingSystem.IsWindows()) DesktopProcessSignals.IgnoreHangup();
        // Started by an alta typed in a terminal, this process is the application: it leaves that terminal
        // before anything is written or started.
        var token = DesktopTerminalStart.Adopt();
        // The window names itself to the desktop of Linux by this, before the toolkit starts.
        if (OperatingSystem.IsLinux()) DesktopIntegration.SetLinuxApplicationId();
        return DesktopCommandLine.Run(args, Console.Out, Console.Error,
            options => DesktopApplication.Run(token is null ? options : options with { StartToken = token }, args, refreshed));
    }
}
