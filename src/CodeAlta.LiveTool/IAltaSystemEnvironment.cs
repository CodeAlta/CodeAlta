using CodeAlta.Core.Processes;

namespace CodeAlta.LiveTool;

/// <summary>The environment variables of the system, for <c>alta environment reload</c>.</summary>
public interface IAltaSystemEnvironment
{
    /// <summary>Applies the variables the system has now to the application, and to the open sessions at their next prompt.</summary>
    /// <returns>What changed, by name.</returns>
    SystemEnvironmentReload Reload();
}
