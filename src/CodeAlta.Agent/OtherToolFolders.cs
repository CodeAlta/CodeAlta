namespace CodeAlta.Agent;

/// <summary>A user configuration folder and the resources CodeAlta may read there.</summary>
public sealed record OtherToolFolder(string? Folder, bool Skills, bool Agents = false, bool Instructions = false, bool Mcp = false)
{
    /// <summary>Gets the folder of skills when enabled.</summary>
    public string? SkillsRoot => Skills && Folder is not null ? Path.Combine(Folder, "skills") : null;

    /// <summary>Gets the folder of agents when enabled.</summary>
    public string? AgentsRoot => Agents && Folder is not null ? Path.Combine(Folder, "agents") : null;

    /// <summary>Gets the root of user instructions and imports when enabled.</summary>
    public string? InstructionsRoot => Instructions ? Folder : null;
}

/// <summary>Sources outside CodeAlta. A null home is an isolated profile, not the current user's home.</summary>
public sealed record OtherToolFolders(OtherToolFolder Claude, OtherToolFolder Copilot, OtherToolFolder Shared)
{
    /// <summary>Builds the user sources with the global switches, all on unless explicitly disabled.</summary>
    public static OtherToolFolders Resolve(string? home, bool claudeSkills = true, bool claudeAgents = true, bool claudeInstructions = true,
        bool copilotSkills = true, bool copilotAgents = true, bool copilotInstructions = true, bool copilotMcp = true, bool sharedSkills = true)
    {
        string? Folder(string name) => string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, name);
        return new(new(Folder(".claude"), claudeSkills, claudeAgents, claudeInstructions),
            new(Folder(".copilot"), copilotSkills, copilotAgents, copilotInstructions, copilotMcp),
            new(Folder(".agents"), sharedSkills));
    }
}
