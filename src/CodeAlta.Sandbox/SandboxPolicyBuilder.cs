using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CodeAlta.Core.IO;

namespace CodeAlta.Sandbox;

/// <summary>Builds the policy of a session from its profile, its folders and the computer.</summary>
public static class SandboxPolicyBuilder
{
    // The entries of a working tree that other programs read as code or settings: git runs hooks and reads
    // commands from its configuration (core.fsmonitor, core.hooksPath, filters), CodeAlta builds plugins and starts
    // MCP servers from `.alta`, editors and coding agents run tasks and hooks from their folders.
    private static readonly string[] ProtectedEntries =
    [
        ".vscode", ".claude", ".codex", ".copilot", ".gemini", ".cursor", ".mcp.json", Path.Combine(".github", "mcp.json"),
        Path.Combine(".alta", "config.toml"), Path.Combine(".alta", "mcp.json"), Path.Combine(".alta", "plugins"),
        Path.Combine(".alta", "skills"), Path.Combine(".alta", "prompts"), Path.Combine(".alta", "plugin-data"),
        Path.Combine(".alta", "local"), Path.Combine(".alta", "issues.toml"), Path.Combine(".alta", "projects.toml"),
        // The artifacts that came from outside: a session reaches one through `alta artifact`, or works in its folder.
        Path.Combine(".alta", "artifacts"),
    ];

    // Below the home folder: what holds secrets of CodeAlta, of tools and of the user. They are outside every
    // grant by default; they are denied when a profile grants a folder that holds them.
    private static readonly string[] HomeSecrets =
    [
        ".alta", ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", Path.Combine(".config", "gh"), Path.Combine(".config", "git", "credentials"),
        ".claude", ".codex", ".copilot", ".gemini", ".cursor", ".grok", Path.Combine("AppData", "Roaming", "Cursor"), Path.Combine(".config", "cursor"), ".npmrc", ".yarnrc", ".pypirc", ".netrc", "_netrc", ".git-credentials",
        ".bash_history", ".zsh_history", Path.Combine(".local", "share", "keyrings"), Path.Combine("Library", "Keychains"),
        Path.Combine("AppData", "Roaming", "NuGet"), Path.Combine("AppData", "Roaming", "Microsoft", "Credentials"),
        Path.Combine("AppData", "Local", "Microsoft", "Credentials"), Path.Combine("AppData", "Roaming", "Microsoft", "Windows", "PowerShell", "PSReadLine"),
        Path.Combine("AppData", "Local", "Google", "Chrome", "User Data"), Path.Combine("AppData", "Local", "Microsoft", "Edge", "User Data"),
        Path.Combine("AppData", "Roaming", "Mozilla"),
    ];

    // The variables of the application a program needs to start and find its tools; nothing else of the
    // application's environment reaches the sandbox unless the profile names it.
    private static readonly string[] WindowsPassedVariables =
    [
        "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATH", "PATHEXT", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData",
        "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE",
        "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION", "OS", "DOTNET_ROOT", "DOTNET_ROOT(x86)",
    ];

    private static readonly string[] UnixPassedVariables = ["PATH", "LANG", "LANGUAGE", "LC_ALL", "LC_CTYPE", "TERM", "TZ", "USER", "LOGNAME", "DOTNET_ROOT"];

    // Parts of a variable name that say it holds a secret: such a variable of the session is passed on only when
    // the profile names it.
    private static readonly string[] SecretNameParts = ["TOKEN", "SECRET", "PASSWORD", "PASSWD", "CREDENTIAL", "API_KEY", "APIKEY", "PRIVATE_KEY", "ACCESS_KEY"];

    /// <summary>The variable every program of a sandbox gets, with the name of its profile.</summary>
    public const string SandboxVariableName = "CODEALTA_SANDBOX";

    /// <summary>Builds the policy of one session.</summary>
    /// <param name="profile">The profile of the session.</param>
    /// <param name="folders">The folders the session works in.</param>
    /// <param name="host">What the computer gives the sandbox.</param>
    /// <param name="sessionEnvironment">
    /// The variables the session gives its processes (its identity, its markers); those named like a secret are dropped unless
    /// the profile names them or they hold a secret of the project (<see cref="SandboxSessionFolders.ProjectSecrets"/>).
    /// </param>
    /// <param name="sessionKey">A key of the session, for its private temporary folder.</param>
    /// <returns>The policy.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The working directory is not a full path.</exception>
    public static SandboxPolicy Build(ResolvedSandboxProfile profile, SandboxSessionFolders folders, SandboxHost host,
        IEnumerable<KeyValuePair<string, string>> sessionEnvironment, string sessionKey)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(sessionEnvironment);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        if (!Path.IsPathFullyQualified(folders.WorkingDirectory)) throw new ArgumentException("The working directory must be a full path.", nameof(folders));

        var comparer = PathComparer;
        var home = Full(host.HomeDirectory);
        var workingDirectory = Full(folders.WorkingDirectory);
        var profileRoot = Path.Combine(Full(host.DataRoot), "profiles", SafeName(profile.Name));
        var ownRoot = folders.OwnHome is { } ownHome ? Path.Combine(Full(host.DataRoot), "agents", SafeName(ownHome)) : null;
        // A session that gets secrets of its project writes a home folder and caches of that project alone: what a session
        // of another project leaves in its own (a startup file of a shell, a package in a cache) never runs with them.
        var projectSecrets = folders.ProjectSecrets is { Variables.Count: > 0 } given ? given : null;
        if (projectSecrets is not null)
        {
            var project = Path.Combine("projects", SafeName(projectSecrets.Project));
            profileRoot = Path.Combine(profileRoot, project);
            if (ownRoot is not null) ownRoot = Path.Combine(ownRoot, project);
        }

        var sandboxHome = Path.Combine(ownRoot ?? profileRoot, "home");
        var caches = Path.Combine(profileRoot, "caches");
        var sessionRoot = Path.Combine(Full(host.DataRoot), "sessions", SafeName(sessionKey));
        var temp = Path.Combine(sessionRoot, "temp");
        var secrets = HomeSecrets.Select(entry => Path.Combine(home, entry)).Concat(host.SecretFolders.Select(Full)).ToList();
        secrets.AddRange(host.OtherToolFolders.Select(Full));
        // A grant of Claude skills must not include the multi-account sync cache, even through a link.
        var synced = Path.Combine(host.ClaudeFolder ?? Path.Combine(home, ".claude"), "skills", "synced");
        secrets.Add(synced);
        if (RealPath(synced) is { } realSynced && !comparer.Equals(realSynced, synced)) secrets.Add(realSynced);
        // A working directory in a folder of secrets is not granted: a global session works in the folder of CodeAlta,
        // and works in a folder of its own in the sandbox. The worktrees CodeAlta keeps there are the exception.
        var codeAltaRoots = host.SecretFolders.Select(Full).Append(Path.Combine(home, ".alta")).Distinct(comparer).ToArray();
        var privatePlugins = new PrivatePluginPaths(codeAltaRoots);
        // A tool folder nested in a CodeAlta worktree does not share the worktree exception.
        if (!privatePlugins.Allows(workingDirectory) || host.OtherToolFolders.Any(folder => IsInside(folder, workingDirectory))
            || (secrets.Any(secret => IsInside(secret, workingDirectory))
                && !codeAltaRoots.Any(root => IsInside(Path.Combine(root, "worktrees"), workingDirectory) && !comparer.Equals(Path.Combine(root, "worktrees"), workingDirectory))))
        {
            workingDirectory = Path.Combine(sessionRoot, "work");
        }

        // A more specific grant overrides a parent deny. Check direct grants, not just HomeSecrets.
        if (folders.Repositories.Any(path => !privatePlugins.Allows(path)))
            throw new SandboxUnavailableException("A repository overlaps private plugin files.");
        var readWrite = new List<string> { workingDirectory };
        var gitFolders = GitFolders(workingDirectory, folders.Repositories.Select(Full).ToList());
        // The common folder of a worktree holds its own git folder: that one is not granted by itself.
        readWrite.AddRange(gitFolders.Take(1).Where(folder => !IsInside(workingDirectory, folder)));
        readWrite.AddRange(folders.Writable.Select(Full));
        if (folders.Scratchpad is { } scratchpad) readWrite.Add(Full(scratchpad));
        var profileWrite = profile.Write.Select(path => Expand(path, home)).ToList();
        readWrite.AddRange(profileWrite);
        readWrite.AddRange([sandboxHome, caches, temp]);

        var readOnly = new List<string>();
        readOnly.AddRange(host.ToolFolders.Select(Full));
        readOnly.AddRange(host.ProgramFolders.Select(Full));
        readOnly.AddRange(profile.Read.Select(path => Expand(path, home)));
        // The session's own attachments: a grant inside CodeAlta's folder reaches only the granted folder.
        readOnly.AddRange(folders.Readable.Select(Full));
        var userGitConfig = Path.Combine(home, ".gitconfig");
        if (File.Exists(userGitConfig)) readOnly.Add(userGitConfig);
        var userPackages = Path.Combine(home, ".nuget", "packages");
        if (Directory.Exists(userPackages)) readOnly.Add(userPackages);

        var protectedEntries = folders.Protected.Select(Full).ToList();
        // The folders of skills: read, never written. One inside what the session writes is protected, whether it exists
        // or not: a skill the sandbox put there would be read later by sessions that are not sandboxed.
        var (skillReads, skillProtected) = SkillFolderGrants(folders.SkillFolders, home, secrets, privatePlugins,
            [.. readWrite, .. folders.Repositories.Select(Full), .. folders.UntrustedSkillBoundaries.Select(Full)], path => readWrite.Any(grant => IsInside(grant, path)));
        readOnly.AddRange(skillReads);
        protectedEntries.AddRange(skillProtected);

        var roots = readWrite.Take(1).Concat(folders.Writable.Select(Full)).Concat(profileWrite).Distinct(comparer).ToList();
        foreach (var root in roots)
        {
            protectedEntries.AddRange(ProtectedEntries.Select(entry => Path.Combine(root, entry)));
        }

        // The other projects inside what the session writes keep their settings as its own folder does: a session of the
        // root of a monorepo, or of a sub-project that writes the repository, does not change those of a sub-project.
        var projectGitFolders = new List<string>();
        foreach (var project in folders.ProjectFolders.Select(Full).Distinct(comparer).Where(project => roots.Any(root => IsInside(root, project))))
        {
            protectedEntries.AddRange(ProtectedEntries.Select(entry => Path.Combine(project, entry)));
            var dotGit = Path.Combine(project, ".git");
            if (Directory.Exists(dotGit))
            {
                projectGitFolders.Add(dotGit);
            }
            else if (File.Exists(dotGit))
            {
                // A git submodule: its `.git` file, which names its git folder, and that folder when the session writes it.
                protectedEntries.Add(dotGit);
                if (NamedGitFolder(dotGit, project) is { } named && readWrite.Any(grant => IsInside(grant, named))) projectGitFolders.Add(named);
            }
        }

        // The git folder of each writable root is protected as it is found, whatever a `.git` file names.
        var emptyFiles = new List<string>();
        foreach (var gitFolder in gitFolders.Concat(roots.Select(static root => Path.Combine(root, ".git")).Where(Directory.Exists)).Concat(projectGitFolders).Distinct(comparer))
        {
            protectedEntries.Add(Path.Combine(gitFolder, "hooks"));
            protectedEntries.Add(Path.Combine(gitFolder, "config"));
            var worktreeConfig = Path.Combine(gitFolder, "config.worktree");
            protectedEntries.Add(worktreeConfig);
            // Git fails on a configuration of the worktree it reads and is denied: one that is missing is made empty.
            if (!File.Exists(worktreeConfig) && !Directory.Exists(worktreeConfig) && ReadsWorktreeConfig(gitFolder)) emptyFiles.Add(worktreeConfig);
        }

        var granted = readWrite.Concat(readOnly).ToList();
        var denied = profile.Deny.Select(path => Expand(path, home)).ToList();
        // A secret is denied where a grant would reach it; the session's own folders (a worktree under ~/.alta)
        // stay granted, since a granted child of a denied folder keeps its grant.
        denied.AddRange(secrets.Where(secret => granted.Any(grant => IsInside(grant, secret) && !comparer.Equals(grant, secret))));

        foreach (var grant in granted)
        {
            if (privatePlugins.Allows(grant)) continue;
            // A broad read of the home directory keeps the complete profile deny. No grant under it
            // (including the cache parent), redirected grant or attachment may use this exception.
            if (profile.Read.Any(path => comparer.Equals(Expand(path, home), grant)) && comparer.Equals(grant, home)
                && denied.Contains(Path.Combine(home, ".alta"), comparer) && !readWrite.Contains(grant, comparer)
                && privatePlugins.CoveredByDenies(home, denied)) continue;
            throw new SandboxUnavailableException("A sandbox folder overlaps private plugin files.");
        }

        return new SandboxPolicy
        {
            ProfileName = profile.Name,
            WorkingDirectory = workingDirectory,
            ReadWrite = Distinct(readWrite),
            ProfileWrite = Distinct(profileWrite),
            ReadOnly = Distinct(readOnly.Where(path => !readWrite.Any(grant => comparer.Equals(grant, path)))),
            Denied = Distinct(denied),
            Protected = Distinct(protectedEntries),
            EmptyFiles = Distinct(emptyFiles),
            Network = profile.Network,
            Hosts = profile.Hosts,
            LocalPorts = profile.LocalPorts,
            Environment = Environment(profile, host, sessionEnvironment, projectSecrets?.Variables ?? [], folders.WithheldVariables, sandboxHome, caches, temp, userGitConfig,
                userPackages),
            Temp = temp,
            Home = sandboxHome,
            DataRoot = Full(host.DataRoot),
            McpServers = profile.McpServers,
            Outside = profile.Outside,
        };
    }

    /// <summary>Gets whether a variable name says that it holds a secret.</summary>
    /// <param name="name">The name.</param>
    /// <returns>True for a name such as <c>GITHUB_TOKEN</c> or <c>OPENAI_API_KEY</c>.</returns>
    public static bool IsSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var upper = name.ToUpperInvariant();
        return SecretNameParts.Any(upper.Contains) || upper.EndsWith("_KEY", StringComparison.Ordinal) || IsVaultSessionName(name);
    }

    /// <summary>
    /// Gets whether a variable holds the session of a vault, which opens the whole vault: <c>BW_SESSION</c> of Bitwarden,
    /// <c>OP_SESSION_*</c> of 1Password. Such a variable never enters a sandbox, even when its profile names it.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns>True for the session of a vault.</returns>
    public static bool IsVaultSessionName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var upper = name.ToUpperInvariant();
        return upper is "BW_SESSION" or "OP_SERVICE_ACCOUNT_TOKEN" or "OP_CONNECT_TOKEN" or "BWS_ACCESS_TOKEN" || upper.StartsWith("OP_SESSION_", StringComparison.Ordinal);
    }

    // The variables that load code into a process as it starts (a startup hook of .NET, a profiler, a preloaded
    // library): a variable of the session, which a repository can set, never puts code into the worker this way.
    private static bool IsLoaderName(string name)
    {
        var upper = name.ToUpperInvariant();
        return upper is "DOTNET_STARTUP_HOOKS" or "DOTNET_ADDITIONAL_DEPS" or "DOTNET_SHARED_STORE" or "DOTNET_HOST_PATH" or "NODE_OPTIONS"
               || upper.StartsWith("CORECLR_", StringComparison.Ordinal) || upper.StartsWith("COR_", StringComparison.Ordinal)
               || upper.StartsWith("LD_", StringComparison.Ordinal) || upper.StartsWith("DYLD_", StringComparison.Ordinal);
    }

    private static IReadOnlyDictionary<string, string> Environment(ResolvedSandboxProfile profile, SandboxHost host,
        IEnumerable<KeyValuePair<string, string>> sessionEnvironment, IReadOnlyList<string> projectSecrets, IReadOnlyList<string> withheldVariables, string sandboxHome,
        string caches, string temp, string userGitConfig, string userPackages)
    {
        var names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var environment = new Dictionary<string, string>(names);
        foreach (var name in OperatingSystem.IsWindows() ? WindowsPassedVariables : UnixPassedVariables)
        {
            if (Lookup(host.Environment, name) is { } value) environment[name] = value;
        }

        // The session's own variables (its identity, CODEALTA_SESSION_ID...), but none named like a secret, nor one that
        // carries a secret of the application under another name (an identity that sets `LEAK = "${env:OPENAI_API_KEY}"`),
        // nor one that carries a secret of the machine, whatever its name (`LEAK = "${secret:DEPLOY_KEY}"`): the runtime
        // names those its identity assigns from a secret, and the host the values of the secrets kept in vaults.
        // A variable that holds a secret of the project passes, whatever its name and wherever the secret is kept: the user
        // limited that secret to the project. It never carries the session of a vault, nor code into the worker.
        var secretValues = host.Environment.Where(static pair => IsSecretName(pair.Key) && pair.Value.Length >= 6).Select(static pair => pair.Value).ToList();
        var withheld = host.WithheldValues.Where(static value => value.Length > 0).ToList();
        foreach (var (name, value) in sessionEnvironment)
        {
            if (IsLoaderName(name) || withheldVariables.Contains(name, names)) continue;
            if (projectSecrets.Contains(name, names) ? !IsVaultSessionName(name)
                : !IsSecretName(name) && !secretValues.Any(secret => value.Contains(secret, StringComparison.Ordinal))
                  && !withheld.Any(secret => value.Contains(secret, StringComparison.Ordinal))) environment[name] = value;
        }

        // What the profile passes on by name, secrets included, and what it sets (`NAME=value`): the user named them. A
        // later entry of the same name wins, so a profile changes what the one it extends gives.
        // A session of a vault never enters a sandbox, even named: it opens the whole vault.
        foreach (var entry in profile.Env)
        {
            var name = SandboxVariable.NameOf(entry);
            if (name.Length == 0 || IsVaultSessionName(name)) continue;
            if (SandboxVariable.TryGetValue(entry, out var set)) environment[name] = set;
            else if (Lookup(host.Environment, name) is { } value) environment[name] = value;
        }

        environment["HOME"] = sandboxHome;
        environment["TEMP"] = temp;
        environment["TMP"] = temp;
        environment["TMPDIR"] = temp;
        if (OperatingSystem.IsWindows())
        {
            environment["USERPROFILE"] = sandboxHome;
            environment["APPDATA"] = Path.Combine(sandboxHome, "AppData", "Roaming");
            environment["LOCALAPPDATA"] = Path.Combine(sandboxHome, "AppData", "Local");
        }
        else
        {
            environment["XDG_CONFIG_HOME"] = Path.Combine(sandboxHome, ".config");
            environment["XDG_CACHE_HOME"] = Path.Combine(caches, "xdg");
            environment["XDG_DATA_HOME"] = Path.Combine(sandboxHome, ".local", "share");
        }

        // Caches of the sandbox: what it downloads never lands where the user's own builds read it. NuGet reads
        // the user's packages as a fallback, read-only.
        environment["NUGET_PACKAGES"] = Path.Combine(caches, "nuget");
        if (Directory.Exists(userPackages)) environment["NUGET_FALLBACK_PACKAGES"] = userPackages;
        environment["npm_config_cache"] = Path.Combine(caches, "npm");
        environment["YARN_CACHE_FOLDER"] = Path.Combine(caches, "yarn");
        environment["PIP_CACHE_DIR"] = Path.Combine(caches, "pip");
        environment["DOTNET_CLI_HOME"] = sandboxHome;
        environment["DOTNET_NOLOGO"] = "1";
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        // MSBuild and the compiler server of Roslyn put their pipes in `/tmp`, which a sandbox of macOS does not write:
        // the compiler then waits for its server before it compiles in the build. (The worker nodes of MSBuild need
        // `-m:1`, which the agent is told.)
        if (OperatingSystem.IsMacOS()) environment["UseSharedCompilation"] = "false";
        // Claude Code keeps its own temporary folder in `/tmp/claude-<uid>` whatever TMPDIR says, and does not start
        // without it on macOS: it is the temporary folder of the sandbox there.
        if (OperatingSystem.IsMacOS()) environment["CLAUDE_CODE_TMPDIR"] = temp;
        if (File.Exists(userGitConfig)) environment["GIT_CONFIG_GLOBAL"] = userGitConfig;
        environment[SandboxVariableName] = profile.Name;
        return environment;
    }

    // The git folders of a working tree: its own, or the common folder of a worktree first, then the folder of the
    // worktree in it. The `.git` file of a worktree is written by the sandbox: what it names is taken only when it is
    // the git folder of one of the repositories CodeAlta gives, and one of its worktrees; else nothing is.
    internal static IReadOnlyList<string> GitFolders(string workingDirectory, IReadOnlyList<string> repositories)
    {
        var dotGit = Path.Combine(workingDirectory, ".git");
        if (Directory.Exists(dotGit)) return [dotGit];
        if (!File.Exists(dotGit)) return [];
        try
        {
            var line = File.ReadLines(dotGit).FirstOrDefault(static text => text.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
            if (line is null) return [];
            var gitDir = Full(Path.GetFullPath(line["gitdir:".Length..].Trim(), workingDirectory));
            var commonFile = Path.Combine(gitDir, "commondir");
            if (!File.Exists(commonFile)) return [];
            var common = Full(Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir));
            var known = repositories.Select(static repository => Path.Combine(repository, ".git"))
                .Any(folder => PathComparer.Equals(folder, common) && Directory.Exists(folder));
            var worktrees = Path.Combine(common, "worktrees");
            return known && IsInside(worktrees, gitDir) && !PathComparer.Equals(worktrees, gitDir) ? [common, gitDir] : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    // The git folder a `.git` file names (`gitdir: <path>`, from the folder of the file); null when it names none. What a
    // file the session may have written names only adds what is protected: nothing is granted for it.
    internal static string? NamedGitFolder(string dotGitFile, string folder)
    {
        try
        {
            var line = File.ReadLines(dotGitFile).FirstOrDefault(static text => text.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
            return line is null ? null : Full(Path.GetFullPath(line["gitdir:".Length..].Trim(), folder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Whether git reads the configuration of each worktree in a git folder: `extensions.worktreeConfig` is on in the
    // configuration of its repository, in the common folder a worktree's folder names, or in the folder itself.
    internal static bool ReadsWorktreeConfig(string gitFolder)
    {
        try
        {
            var commonFile = Path.Combine(gitFolder, "commondir");
            var common = File.Exists(commonFile) ? Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitFolder) : gitFolder;
            var config = Path.Combine(common, "config");
            return File.Exists(config) && WorktreeConfigIsOn(File.ReadAllText(config));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    // Whether a git configuration turns `extensions.worktreeConfig` on, as git reads it: the last value in an
    // `[extensions]` section, names in any case, a key alone for true, comments and quotes. Includes are not followed.
    internal static bool WorktreeConfigIsOn(string config)
    {
        var on = false;
        var inExtensions = false;
        foreach (var rawLine in config.Split('\n'))
        {
            var line = WithoutComment(rawLine).Trim();
            if (line.StartsWith('['))
            {
                var end = line.IndexOf(']');
                inExtensions = end > 0 && line[1..end].Trim().Equals("extensions", StringComparison.OrdinalIgnoreCase);
                line = end > 0 ? line[(end + 1)..].Trim() : string.Empty;
            }

            if (!inExtensions || line.Length == 0) continue;
            var equals = line.IndexOf('=');
            if (!(equals < 0 ? line : line[..equals]).Trim().Equals("worktreeConfig", StringComparison.OrdinalIgnoreCase)) continue;
            if (equals < 0)
            {
                on = true;
                continue;
            }

            var value = line[(equals + 1)..].Trim().Replace("\"", string.Empty, StringComparison.Ordinal).Trim();
            on = value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                 || value.Equals("on", StringComparison.OrdinalIgnoreCase) || (int.TryParse(value, out var number) && number != 0);
        }

        return on;

        static string WithoutComment(string line)
        {
            var quoted = false;
            for (var index = 0; index < line.Length; index++)
            {
                if (line[index] == '"') quoted = !quoted;
                else if (!quoted && line[index] is '#' or ';') return line[..index];
            }

            return line;
        }
    }

    // The most entries of a folder of skills looked at for links to the folders of its skills.
    private const int MaximumSkillEntries = 256;

    // The folders of skills that are read, with the folders their links lead to, and those that are protected. A library
    // of skills is often linked into a folder of skills, the folder itself or each skill: what a link leads to is checked
    // where it is on the disk, never into a folder of secrets, and protected when the session writes there; the links of
    // its skills are followed only outside the folders the session writes and its projects, where no repository and no
    // sandbox made them. A folder of secrets is not granted whole, nor the home folder, a folder that holds it, or a disk:
    // what such a folder grants would reach far more than skills.
    internal static (IReadOnlyList<string> Read, IReadOnlyList<string> Protected) SkillFolderGrants(IEnumerable<string> folders, string home,
        IReadOnlyList<string> secrets, PrivatePluginPaths privatePlugins, IReadOnlyList<string> untrusted, Func<string, bool> written)
    {
        var read = new List<string>();
        var protectedFolders = new List<string>();
        // The folders of secrets and the home folder where they are on the disk too, for what a link leads to.
        var homes = new[] { home, RealPath(home) ?? home };
        var allSecrets = secrets.Concat(secrets.Select(static secret => RealPath(secret) ?? secret)).ToList();
        foreach (var folder in folders)
        {
            string full;
            try
            {
                full = Full(folder);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!privatePlugins.Allows(full)) continue;
            if (written(full))
            {
                Protect(full);
                continue;
            }

            if (!Grantable(full) || !Directory.Exists(full) || RealPath(full) is not { } real) continue;
            var fromUntrusted = untrusted.Any(root => IsInside(root, full));
            if (!PathComparer.Equals(real, full))
            {
                // A skill root inside an untrusted repository cannot use a link on itself or an ancestor to escape that repository.
                if (fromUntrusted && !untrusted.Any(root => IsInside(root, full) && IsInside(root, real))) continue;
                // The folder, or a folder above it, is a link: what it leads to is checked as the target of a link.
                if (!Grantable(real) || InSecret(real)) continue;
                if (written(real))
                {
                    Protect(real);
                    continue;
                }

                Add(real);
            }

            Add(full);
            if (fromUntrusted || untrusted.Any(root => IsInside(root, real))) continue;
            foreach (var target in SkillLinkTargets(real))
            {
                // A link that leads into a folder of secrets reads none of it; one that leads where the session writes is protected.
                if (!privatePlugins.Allows(target) || !Grantable(target) || InSecret(target)) continue;
                if (written(target)) Protect(target);
                else Add(target);
            }
        }

        return (read, protectedFolders);

        void Add(string path)
        {
            if (!read.Contains(path, PathComparer)) read.Add(path);
        }

        void Protect(string path)
        {
            if (!protectedFolders.Contains(path, PathComparer)) protectedFolders.Add(path);
        }

        bool InSecret(string path) => allSecrets.Any(secret => IsInside(secret, path));

        bool Grantable(string path)
            => !homes.Any(value => IsInside(path, value)) && !allSecrets.Any(secret => PathComparer.Equals(secret, path))
               && !(Path.GetPathRoot(path) is { Length: > 0 } root && PathComparer.Equals(Path.TrimEndingDirectorySeparator(root), path));
    }

    // Where the folders of the skills of a folder that are links are on the disk.
    private static List<string> SkillLinkTargets(string folder)
    {
        var targets = new List<string>();
        try
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateDirectories().Take(MaximumSkillEntries))
            {
                if (entry.LinkTarget is not null && RealPath(entry.FullName) is { } target && Directory.Exists(target)) targets.Add(target);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // What cannot be read is not granted.
        }

        return targets;
    }

    // Where a path is on the disk: each folder of it that is a link replaced by what it leads to. Null when a link cannot be
    // followed (broken, a loop, unreadable).
    internal static string? RealPath(string path, int depth = 0)
    {
        if (depth > 16) return null;
        try
        {
            var full = Full(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return full;
            var current = root;
            foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                var next = Path.Combine(current, part);
                var info = new DirectoryInfo(next);
                if (info.Exists && info.LinkTarget is not null)
                {
                    if (info.ResolveLinkTarget(returnFinalTarget: true) is not { } target) return null;
                    next = RealPath(target.FullName, depth + 1) ?? throw new IOException("A link cannot be followed.");
                }

                current = next;
            }

            return Full(current);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException
            or NotSupportedException)
        {
            return null;
        }
    }

    internal enum SandboxPlatform
    {
        Windows,
        MacOS,
        Linux,
    }

    internal static SandboxPlatform CurrentPlatform()
        => OperatingSystem.IsWindows() ? SandboxPlatform.Windows
            : OperatingSystem.IsMacOS() ? SandboxPlatform.MacOS
            : SandboxPlatform.Linux;

    /// <summary>
    /// Builds a browser's grants from scratch. In particular neither PATH, the profile's environment and mounts,
    /// nor the project's home and caches belong to a process that executes web content.
    /// </summary>
    /// <exception cref="SandboxUnavailableException">A grant would expose the project or a private folder.</exception>
    public static SandboxPolicy Browser(ResolvedSandboxProfile profile, SandboxSessionFolders folders, SandboxHost host,
        CodeAlta.Core.Processes.BrowserContainerLaunch launch)
        => Browser(profile, folders, host, launch, CurrentPlatform());

    internal static SandboxPolicy Browser(ResolvedSandboxProfile profile, SandboxSessionFolders folders, SandboxHost host,
        CodeAlta.Core.Processes.BrowserContainerLaunch launch, SandboxPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(launch);
        static string Resolve(string path) => RealPath(path) ?? throw new SandboxUnavailableException("A browser folder could not be resolved.");
        var executable = Path.GetFullPath(launch.Executable);
        if (Path.GetFileName(executable).Length == 0) throw new SandboxUnavailableException("A browser executable is required.");
        var install = Path.GetDirectoryName(executable)!;
        var macChromium = platform == SandboxPlatform.MacOS && !launch.Firefox;
        string? chromiumBundle = null;
        // macOS keeps the frameworks beside MacOS. Only Chromium needs NSBundle to read the .app itself.
        if (platform == SandboxPlatform.MacOS && Path.GetFileName(install) == "MacOS" &&
            Path.GetDirectoryName(install) is { } contents && Path.GetFileName(contents) == "Contents")
        {
            if (macChromium && Path.GetDirectoryName(contents) is { } bundle &&
                Path.GetFileName(bundle) is { Length: > 4 } bundleName && bundleName.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                // A link shaped like a bundle must not turn its target into a recursive grant.
                if (!PathComparer.Equals(Resolve(install), PhysicalPath.NormalizeSystemRoot(install)) ||
                    !File.Exists(executable) || new FileInfo(executable).LinkTarget is not null)
                    throw new SandboxUnavailableException("The browser app bundle or executable is missing or redirected.");
                chromiumBundle = bundle;
            }
            install = chromiumBundle ?? contents;
        }
        var read = Distinct([install, .. host.ProgramFolders]);
        var write = new List<string> { launch.Profile, launch.Uploads };
        string? customTemp = null;
        if (platform == SandboxPlatform.MacOS && !string.IsNullOrWhiteSpace(launch.TempDirectory))
        {
            if (!ContainedBrowserTemp.IsPrivateDirectory(launch.TempDirectory))
                throw new SandboxUnavailableException("The browser temporary folder must be a private per-launch directory.");
            customTemp = launch.TempDirectory;
            write.Add(customTemp);
        }

        var projects = new[] { folders.WorkingDirectory }.Concat(folders.ProjectFolders).Concat(folders.Repositories).Concat(folders.Writable).Select(Resolve).ToArray();
        var user = Resolve(host.HomeDirectory);
        var privateRoots = host.SecretFolders.Select(Resolve).Append(Path.Combine(user, ".alta")).Distinct(PathComparer).ToArray();
        var secrets = HomeSecrets.Where(static name => name != ".alta").Select(name => Path.Combine(user, name)).ToArray();
        bool OverlapsSecret(string path)
        {
            if (IsInside(path, user) || secrets.Any(secret => IsInside(path, secret) || IsInside(secret, path))) return true;
            if (privateRoots.Any(root => IsInside(path, root))) return true;
            // CodeAlta itself may run from a worktree. Only its runtime, the pinned browser cache and
            // this launch's temporary folders are allowed below its private roots.
            if (host.ProgramFolders.Contains(path, PathComparer)) return false;
            return privateRoots.Any(root => IsInside(root, path)) && !privateRoots.Any(root =>
                IsInside(Path.Combine(root, "cache", "chrome-for-testing"), path) || IsInside(Path.Combine(root, "browser", "temp"), path));
        }

        var privatePlugins = new PrivatePluginPaths(host.SecretFolders.Append(Path.Combine(host.HomeDirectory, ".alta")));
        foreach (var grant in read.Concat(write))
        {
            var real = Resolve(grant);
            if (!privatePlugins.Allows(grant) || projects.Any(project => IsInside(real, project) || IsInside(project, real)) ||
                OverlapsSecret(real) || (!PathComparer.Equals(real, Full(grant)) && platform != SandboxPlatform.MacOS))
                throw new SandboxUnavailableException("The browser or its relay overlaps the project or a private folder. Use an installation outside the project.");
        }

        var home = launch.Profile;
        string temp;
        if (platform == SandboxPlatform.Linux)
        {
            // Bubblewrap mounts a fresh per-container tmpfs at /tmp, isolated from the host's /tmp.
            // Pointing TMPDIR there keeps Chromium's ProcessSingleton socket well under Linux's 107-byte sun_path limit
            // without adding the host's /tmp to ReadWrite.
            temp = "/tmp";
        }
        else
        {
            temp = customTemp ?? home;
        }

        var environment = new Dictionary<string, string>
        {
            ["HOME"] = home, ["USERPROFILE"] = home, ["APPDATA"] = home, ["LOCALAPPDATA"] = home,
            ["TEMP"] = temp, ["TMP"] = temp, ["TMPDIR"] = temp, ["MOZ_CRASHREPORTER_DISABLE"] = "1",
            ["DOTNET_EnableDiagnostics"] = "0",
        };
        if (platform == SandboxPlatform.Windows)
        {
            var windows = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
            environment["SystemRoot"] = environment["windir"] = windows;
            environment["PATH"] = Path.Combine(windows, "System32");
            if (Lookup(host.Environment, "DOTNET_ROOT(x86)") is { } dotnetRootX86) environment["DOTNET_ROOT(x86)"] = dotnetRootX86;
        }
        else environment["PATH"] = "/usr/bin:/bin";
        if (Lookup(host.Environment, "DOTNET_ROOT") is { } dotnetRoot) environment["DOTNET_ROOT"] = dotnetRoot;

        // Chromium on macOS registers `<BaseBundleID>.MachPortRendezvousServer.<pid>` with bootstrap_check_in
        // and its helper processes look it up. BaseBundleID can be empty (`.MachPortRendezvousServer.<pid>`) or
        // the app bundle's CFBundleIdentifier; allow both prefixes and nothing broader.
        IReadOnlyList<string> seatbeltMachRegisters = [];
        if (macChromium)
        {
            // Keep any Crashpad database out of the user's Library/Application Support.
            environment["BREAKPAD_DUMP_LOCATION"] = Path.Combine(home, "Crashpad");
            var registers = new List<string> { ".MachPortRendezvousServer.*" };
            if (chromiumBundle is not null && ReadMacBundleIdentifier(chromiumBundle) is { } bundleId) registers.Add($"{bundleId}.MachPortRendezvousServer.*");
            seatbeltMachRegisters = registers;
        }

        return new SandboxPolicy
        {
            ProfileName = profile.Name, WorkingDirectory = home, ReadOnly = read, ReadWrite = Distinct(write), ExactGrants = true,
            SeatbeltMachRegisters = seatbeltMachRegisters,
            Home = home, Temp = temp, Environment = environment, Denied = [], Protected = [],
            // Even "on" must not use the Windows direct-internet policy. The session proxy already
            // knows the effective hosts (including none or all), local ports and live reservations.
            Network = SandboxNetwork.Hosts, Hosts = profile.Network == SandboxNetwork.Off ? [] : profile.Hosts, LocalPorts = profile.LocalPorts,
            Outside = SandboxOutside.Never, McpServers = [],
        };
    }

    private const long MaxInfoPlistBytes = 256 * 1024;

    internal static string? ReadMacBundleIdentifier(string bundle)
    {
        try
        {
            // Open without following links (including Contents), and never block on a FIFO.
            using var file = RegularFileHandles.OpenRegular(Path.Combine(bundle, "Contents", "Info.plist"), null, write: false);
            if (file.Length is 0 or > MaxInfoPlistBytes) return null;
            // Apple plists normally declare an external DTD. Do not fetch it or expand custom entities.
            using var reader = XmlReader.Create(file, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = MaxInfoPlistBytes,
            });
            var root = XDocument.Load(reader).Root;
            if (root is null || root.Name != "plist" || root.Elements().Take(2).ToArray() is not [var dict] || dict.Name != "dict") return null;

            string? id = null;
            using var entries = dict.Elements().GetEnumerator();
            while (entries.MoveNext())
            {
                var key = entries.Current;
                if (key.Name != "key" || key.HasElements || !entries.MoveNext()) return null;
                if (key.Value != "CFBundleIdentifier") continue;
                var value = entries.Current;
                if (id is not null || value.Name != "string" || value.HasElements || !IsSafeMacBundleIdentifier(value.Value)) return null;
                id = value.Value;
            }
            return id;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or XmlException)
        {
            return null;
        }
    }

    private static bool IsSafeMacBundleIdentifier(string id)
    {
        if (id.Length is 0 or > 255 || id[0] == '.' || id[^1] == '.' || id.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var ch in id)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-')) return false;
        }

        // Never emit anything MXC reserves for process cleanup or denies via keychain/clipboard settings.
        return id is not ("com.microsoft.mxc.run" or "com.apple.pasteboard")
               && !id.StartsWith("com.microsoft.mxc.run.", StringComparison.Ordinal)
               && !id.Equals("com.apple.SecurityServer", StringComparison.Ordinal)
               && !id.StartsWith("com.apple.securityd", StringComparison.Ordinal)
               && !id.StartsWith("com.apple.pasteboard.", StringComparison.Ordinal);
    }

    private static string? Lookup(IReadOnlyDictionary<string, string> environment, string name)
    {
        if (environment.TryGetValue(name, out var value)) return value;
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var (key, candidate) in environment)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase)) return candidate;
        }

        return null;
    }

    private static string Expand(string path, string home)
    {
        var trimmed = path.Trim();
        if (trimmed == "~") return home;
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal)) trimmed = Path.Combine(home, trimmed[2..]);
        return Full(trimmed);
    }

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string SafeName(string value)
    {
        if (value.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') && value.Length <= 64) return value;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();
    }

    private static IReadOnlyList<string> Distinct(IEnumerable<string> paths) => [.. paths.Distinct(PathComparer)];

    internal static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        // Only a complete ".." segment leaves the grant; "..tools" is a child like any other.
        return !Path.IsPathRooted(relative) && (!relative.StartsWith("..", StringComparison.Ordinal)
            || (relative.Length > 2 && relative[2] != Path.DirectorySeparatorChar && relative[2] != Path.AltDirectorySeparatorChar));
    }
}
