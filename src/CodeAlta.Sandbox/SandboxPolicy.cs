namespace CodeAlta.Sandbox;

/// <summary>The folders a session works in, as the runtime knows them.</summary>
public sealed record SandboxSessionFolders
{
    /// <summary>Gets the working directory of the session: its project folder or its worktree.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Gets more folders the session writes in (other roots of the session).</summary>
    public IReadOnlyList<string> Writable { get; init; } = [];

    /// <summary>
    /// Gets the repositories a worktree of the session may belong to, as CodeAlta knows them (its project folders): the
    /// git folder a worktree names is written only when it is the one of such a repository, since the <c>.git</c> file
    /// that names it is in the writable working tree.
    /// </summary>
    public IReadOnlyList<string> Repositories { get; init; } = [];

    /// <summary>Gets more files and folders that stay read-only, or are not created, inside what the session writes.</summary>
    public IReadOnlyList<string> Protected { get; init; } = [];

    /// <summary>
    /// Gets the folders of the other projects inside what the session may write (the declared sub-projects of a
    /// monorepo): their settings, the files of their coding agents and their git folder stay read-only as those of the
    /// working directory do. A folder outside what the session writes changes nothing.
    /// </summary>
    public IReadOnlyList<string> ProjectFolders { get; init; } = [];

    /// <summary>Gets the scratchpad folder of the session, or null.</summary>
    public string? Scratchpad { get; init; }

    /// <summary>
    /// Gets more folders the session reads and never writes: its attachment folder, where CodeAlta saves prompt
    /// attachments and long tool outputs. A folder is granted when it exists as the sandbox starts, with what is saved in it later.
    /// </summary>
    public IReadOnlyList<string> Readable { get; init; } = [];

    /// <summary>
    /// Gets the folders of skills the session sees outside of its project: those of the user (<c>~/.alta/skills</c>,
    /// <c>~/.agents/skills</c>...) and those the user added, so that the agent reads the files of a skill it activates.
    /// They are read and never written: one inside what the session writes is protected, even before it exists, since a
    /// skill planted there would be read later by sessions that are not sandboxed. The folders a link of a folder, or of
    /// one of its skills, leads to are granted with it, unless the folder is inside what the session writes or one of its
    /// repositories (where a repository or the sandbox could have made the link) or the link leads into a folder of
    /// secrets. A folder of secrets, the home folder, a folder that holds it and a whole disk are never granted this way,
    /// and the secrets inside a granted folder stay denied. A folder outside what the session writes that does not exist
    /// as the sandbox starts is not granted.
    /// </summary>
    public IReadOnlyList<string> SkillFolders { get; init; } = [];

    /// <summary>
    /// Gets untrusted repository roots that own inherited skill folders in <see cref="SkillFolders"/>. A skill folder
    /// under one of these roots cannot use a symbolic link on itself or an ancestor to escape its owning boundary.
    /// </summary>
    public IReadOnlyList<string> UntrustedSkillBoundaries { get; init; } = [];

    /// <summary>
    /// Gets the name of a home folder of its own, kept between sessions and profiles: the one of an agent that signs in
    /// there once and that no other process of a sandbox reaches; null for the home folder of the profile.
    /// </summary>
    public string? OwnHome { get; init; }

    /// <summary>
    /// Gets the secrets the project of the session gives it, which enter its sandbox; null for none. The home folder and
    /// the caches of the sandbox are then those of the project.
    /// </summary>
    public SandboxProjectSecrets? ProjectSecrets { get; init; }

    /// <summary>
    /// Gets the names of the variables of the session that never enter its sandbox, whatever they are named: those its
    /// identity assigns from a secret every project gets, which a repository can name in its own settings.
    /// </summary>
    public IReadOnlyList<string> WithheldVariables { get; init; } = [];
}

/// <summary>
/// The variables of a session that hold secrets only its project gets (a secret the user limited to the project, named
/// by the settings of the project or of its space). They enter the sandbox whatever their name, and the sandbox keeps a home folder and
/// caches for the project alone: in the ones every session of a profile shares, a session of another project could
/// leave what reads them later.
/// </summary>
/// <param name="Project">What names the project, the same for each of its sessions and for no other project: its id.</param>
/// <param name="Variables">The names of the variables.</param>
public sealed record SandboxProjectSecrets(string Project, IReadOnlyList<string> Variables);

/// <summary>What the computer gives a sandbox: where its data goes, the home folder, the environment and the tools.</summary>
public sealed record SandboxHost
{
    /// <summary>Gets the folder where the sandboxes keep their homes, temporary folders and caches.</summary>
    public required string DataRoot { get; init; }

    /// <summary>Gets the home folder of the user.</summary>
    public required string HomeDirectory { get; init; }

    /// <summary>Gets the environment of the application: where tools are found and what a profile may pass on.</summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    /// <summary>Gets the folders of the developer tools: those of <c>PATH</c> and of the variables tools are found with.</summary>
    public IReadOnlyList<string> ToolFolders { get; init; } = [];

    /// <summary>Gets the folders of the programs the sandbox runs itself: CodeAlta's install folder, the .NET runtime.</summary>
    public IReadOnlyList<string> ProgramFolders { get; init; } = [];

    /// <summary>Gets more folders that hold secrets of CodeAlta (its global and state roots when they are not <c>~/.alta</c>).</summary>
    public IReadOnlyList<string> SecretFolders { get; init; } = [];

    /// <summary>Gets private folders of other tools. Unlike CodeAlta roots these have no worktree exception.</summary>
    public IReadOnlyList<string> OtherToolFolders { get; init; } = [];

    /// <summary>Gets the folder of Claude Code, whose synced skills remain private.</summary>
    public string? ClaudeFolder { get; init; }

    /// <summary>
    /// Gets the values that never enter a sandbox, whatever the variable of the session that carries them: the secrets kept in
    /// vaults. It is read when a policy is built.
    /// </summary>
    public IReadOnlyCollection<string> WithheldValues { get; init; } = [];
}

/// <summary>
/// Everything the sandbox of one session allows, resolved: the worker of the session is started with it.
/// </summary>
/// <remarks>
/// Paths are full. <see cref="Protected"/> lists entries inside the writable folders that other programs run later
/// (git hooks and configuration, the settings of CodeAlta and of coding agents): the backend makes those that exist
/// read-only and denies those that do not, so that they cannot be created.
/// </remarks>
public sealed record SandboxPolicy
{
    /// <summary>Gets the name of the profile.</summary>
    public required string ProfileName { get; init; }

    /// <summary>Gets the working directory of the worker.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Gets the folders read and written.</summary>
    public required IReadOnlyList<string> ReadWrite { get; init; }

    /// <summary>
    /// Gets the folders of <see cref="ReadWrite"/> that the profile adds for the session to write (its <c>write</c>),
    /// as full paths: the file tools of the session write them as its commands do.
    /// </summary>
    public IReadOnlyList<string> ProfileWrite { get; init; } = [];

    /// <summary>Gets the folders and files read only.</summary>
    public required IReadOnlyList<string> ReadOnly { get; init; }

    // A browser has no build tools that walk up to the volume root. Never extend its grants to parents.
    internal bool ExactGrants { get; init; }

    // Mach service global names or trailing-'*' prefixes that a macOS Seatbelt container may register and look up
    // (such as Chromium's <bundleId>.MachPortRendezvousServer.<pid>). Always empty for normal session sandboxes.
    internal IReadOnlyList<string> SeatbeltMachRegisters { get; init; } = [];

    /// <summary>Gets the folders and files never reached, also inside the others.</summary>
    public required IReadOnlyList<string> Denied { get; init; }

    /// <summary>Gets the entries inside the writable folders that are read-only, or denied while they do not exist.</summary>
    public required IReadOnlyList<string> Protected { get; init; }

    /// <summary>
    /// Gets the files of <see cref="Protected"/> that are made empty before the sandbox starts, when they do not exist,
    /// so that they are read-only rather than denied: a program reads them, and fails on one it is denied where a
    /// missing one means no settings (the <c>config.worktree</c> git reads with <c>extensions.worktreeConfig</c>).
    /// </summary>
    public IReadOnlyList<string> EmptyFiles { get; init; } = [];

    /// <summary>Gets what the network reaches.</summary>
    public required SandboxNetwork Network { get; init; }

    /// <summary>Gets the hosts of <see cref="SandboxNetwork.Hosts"/>.</summary>
    public required IReadOnlyList<string> Hosts { get; init; }

    /// <summary>Gets the ports of this computer reached through the proxy.</summary>
    public required IReadOnlyList<int> LocalPorts { get; init; }

    /// <summary>Gets the whole environment of the worker and of the programs it starts.</summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    /// <summary>Gets the private temporary folder of the session.</summary>
    public required string Temp { get; init; }

    /// <summary>Gets the home folder the sandbox's programs see.</summary>
    public required string Home { get; init; }

    /// <summary>Gets the folder where the sandboxes keep their homes, temporary folders and caches, or null.</summary>
    public string? DataRoot { get; init; }

    /// <summary>Gets the MCP servers the session may use.</summary>
    public required IReadOnlyList<string> McpServers { get; init; }

    /// <summary>Gets whether a command may be asked to run outside the sandbox.</summary>
    public required SandboxOutside Outside { get; init; }

    /// <summary>
    /// Gets whether the network goes through a proxy of CodeAlta: the hosts of <see cref="SandboxNetwork.Hosts"/>, and
    /// on macOS and Linux every host of <see cref="SandboxNetwork.On"/>, where the container does not keep the local
    /// network out by itself (Seatbelt filters no address but this computer, and the rules of Bubblewrap leave no route).
    /// </summary>
    public bool ThroughProxy => Network == SandboxNetwork.Hosts || (Network == SandboxNetwork.On && !OperatingSystem.IsWindows());

    /// <summary>
    /// Makes the parent folders of the protected entries that are missing inside the writable folders: empty
    /// folders, which git does not track (an empty <c>.alta</c> lets <c>.alta/plans</c> be created while
    /// <c>.alta/plugins</c> stays denied). Makes the empty files of the policy, which are then read-only.
    /// </summary>
    public void PrepareFolders()
    {
        foreach (var folder in ReadWrite) Directory.CreateDirectory(folder);
        foreach (var file in EmptyFiles)
        {
            if (File.Exists(file) || Directory.Exists(file) || !Directory.Exists(Path.GetDirectoryName(file))) continue;
            try
            {
                using var _ = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Made by another program meanwhile, or not writable here: it is read-only, or denied, as it is found.
            }
        }

        foreach (var path in Protected)
        {
            if (Directory.Exists(path) || File.Exists(path) || Path.GetDirectoryName(path) is not { } parent || Directory.Exists(parent)) continue;
            if (ReadWrite.Any(root => SandboxPolicyBuilder.IsInside(root, parent))) Directory.CreateDirectory(parent);
        }
    }

    /// <summary>Gets the host patterns the proxy lets through: null for every host of the internet.</summary>
    public IReadOnlyList<string>? ProxyHosts => Network switch { SandboxNetwork.On => null, SandboxNetwork.Hosts => Hosts, _ => [] };
}
