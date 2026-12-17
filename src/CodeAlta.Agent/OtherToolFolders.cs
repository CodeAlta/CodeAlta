using CodeAlta.Core.IO;

namespace CodeAlta.Agent;

/// <summary>Where the user folder of another tool came from.</summary>
public enum OtherToolFolderOrigin
{
    /// <summary>The conventional folder under the user's home.</summary>
    Default,
    /// <summary>The environment inherited by CodeAlta at startup.</summary>
    Variable,
    /// <summary>The user's explicit choice in Settings.</summary>
    Setting,
}

/// <summary>Startup values, never those of a session, provider or shell.</summary>
public sealed record OtherToolEnvironment(string? Claude, string? Copilot)
{
    /// <summary>The environment of the host, captured once.</summary>
    public static OtherToolEnvironment Process => Startup.Value;

    private static class Startup
    {
        internal static readonly OtherToolEnvironment Value = new(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"), Environment.GetEnvironmentVariable("COPILOT_HOME"));
    }

    /// <summary>An owned discovery home or an isolated profile.</summary>
    public static OtherToolEnvironment Empty { get; } = new(null, null);
}

/// <summary>A user configuration folder and the resources CodeAlta may read there.</summary>
public sealed record OtherToolFolder(string? Folder, bool Skills, bool Agents = false, bool Instructions = false, bool Mcp = false)
{
    /// <summary>Gets whether the conventional home-relative label describes this folder.</summary>
    public bool IsDefaultFolder { get; init; } = true;

    /// <summary>Gets the origin of the selected folder.</summary>
    public OtherToolFolderOrigin Origin { get; init; }

    /// <summary>Gets the reason the selected path is invalid, or null.</summary>
    public string? Error { get; init; }

    /// <summary>Gets whether the valid folder exists.</summary>
    public bool Exists => Folder is not null && Error is null && Directory.Exists(Folder);

    /// <summary>Gets the folder of skills when enabled.</summary>
    public string? SkillsRoot => Skills && Error is null && Folder is not null ? Path.Combine(Folder, "skills") : null;

    /// <summary>Gets the folder of agents when enabled.</summary>
    public string? AgentsRoot => Agents && Error is null && Folder is not null ? Path.Combine(Folder, "agents") : null;

    /// <summary>Gets the root of user instructions and imports when enabled.</summary>
    public string? InstructionsRoot => Instructions && Error is null ? Folder : null;
}

/// <summary>Sources outside CodeAlta. A null home is an isolated profile, not the current user's home.</summary>
public sealed record OtherToolFolders(OtherToolFolder Claude, OtherToolFolder Copilot, OtherToolFolder Shared)
{
    /// <summary>Builds the user sources with the global switches, all on unless explicitly disabled.</summary>
    public static OtherToolFolders Resolve(string? home, bool claudeSkills = true, bool claudeAgents = true, bool claudeInstructions = true,
        bool copilotSkills = true, bool copilotAgents = true, bool copilotInstructions = true, bool copilotMcp = true, bool sharedSkills = true,
        string? claudeFolder = null, string? copilotFolder = null, OtherToolEnvironment? environment = null)
    {
        var resolvedHome = new ResolvedHome(home);
        return new(Select(home, ".claude", claudeFolder, environment?.Claude, new(null, claudeSkills, claudeAgents, claudeInstructions), ref resolvedHome),
            Select(home, ".copilot", copilotFolder, environment?.Copilot, new(null, copilotSkills, copilotAgents, copilotInstructions, copilotMcp), ref resolvedHome),
            Select(home, ".agents", null, null, new(null, sharedSkills), ref resolvedHome));
    }

    private struct ResolvedHome(string? home)
    {
        private bool _resolved;
        private string? _realHome;
        private string? _realAlta;
        private Exception? _error;

        public (string RealHome, string RealAlta) Get()
        {
            if (!_resolved)
            {
                _resolved = true;
                try
                {
                    _realHome = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(home!));
                    _realAlta = Path.TrimEndingDirectorySeparator(PhysicalPath.ResolveChild(_realHome, ".alta", out _));
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
                {
                    _error = ex;
                }
            }

            if (_error is not null) throw _error;
            return (_realHome!, _realAlta!);
        }
    }

    private static OtherToolFolder Select(string? home, string name, string? setting, string? variable, OtherToolFolder tool, ref ResolvedHome resolvedHome)
    {
        if (string.IsNullOrWhiteSpace(home)) return tool;
        var origin = !string.IsNullOrWhiteSpace(setting) ? OtherToolFolderOrigin.Setting
            : !string.IsNullOrWhiteSpace(variable) ? OtherToolFolderOrigin.Variable : OtherToolFolderOrigin.Default;
        var value = origin switch
        {
            OtherToolFolderOrigin.Setting => setting!,
            OtherToolFolderOrigin.Variable => variable!,
            _ => Path.Combine(home, name),
        };
        tool = tool with { Folder = value, Origin = origin };
        try
        {
            var path = ConfigurationFolder.ExpandHome(value, home);
            if (!Path.IsPathFullyQualified(path)) return tool with { Error = "Use an absolute path." };
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var isDefaultFolder = path.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(home, name))), comparison);
            tool = tool with { Folder = path, IsDefaultFolder = isDefaultFolder };
            if (File.Exists(path)) return tool with { Error = "This is a file, not a folder." };
            string real;
            string realHome;
            string realAlta;
            if (isDefaultFolder)
            {
                (realHome, realAlta) = resolvedHome.Get();
                real = Path.TrimEndingDirectorySeparator(PhysicalPath.ResolveChild(realHome, name, out _));
                if (Path.GetPathRoot(real) == real) return tool with { Error = "Choose a folder below the disk root." };
            }
            else
            {
                real = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(path));
                if (Path.GetPathRoot(real) == real) return tool with { Error = "Choose a folder below the disk root." };
                (realHome, realAlta) = resolvedHome.Get();
            }
            if (real.Equals(realHome, comparison)) return tool with { Error = "Choose a folder other than your home folder." };
            if (real.Equals(realAlta, comparison)) return tool with { Error = "Choose a folder other than ~/.alta." };
            return tool;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return tool with { Error = "Invalid or inaccessible folder." };
        }
    }
}
