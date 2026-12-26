using CodeAlta.Core.Processes;
using CodeAlta.LiveTool;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>
/// Reloads the environment variables of the system into the application, for the button of Settings and for
/// <c>alta environment reload</c>, and has the open sessions take them at their next prompt.
/// </summary>
/// <param name="system">The variables of the system.</param>
/// <param name="network">Sets the proxy of the settings in the variables, which a saved one does not replace; null for none.</param>
/// <param name="changed">Called after a reload that changed something.</param>
internal sealed class DesktopSystemEnvironment(SystemEnvironment system, Action<IDictionary<string, string>>? network, Action changed) : IAltaSystemEnvironment
{
    /// <summary>Gets whether the variables of the system can be read again here.</summary>
    public bool IsSupported => system.IsSupported;

    /// <inheritdoc />
    public SystemEnvironmentReload Reload()
    {
        var result = system.Reload(network);
        if (!result.HasChanges) return result;
        changed();
        // The names only: a value can be a secret.
        LogManager.GetLogger("CodeAlta.Desktop").Info($"Environment variables reloaded. Updated: {string.Join(", ", result.Updated)}. Removed: {string.Join(", ", result.Removed)}.");
        return result;
    }
}
