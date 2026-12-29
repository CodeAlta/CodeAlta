using System.Text;

namespace CodeAlta.Plugin.Mcp;

// What the variables of a file of another tool stand for.
internal readonly record struct McpExternalContext(string? ProjectDirectory, string UserHome);

// The variables other tools accept in their MCP files, brought to what CodeAlta resolves when it starts a server:
// ${NAME} and ${NAME:-default} for an environment variable. The folders are resolved here; a value only another
// tool can give (${input:...} of Visual Studio Code) leaves the server out.
internal static class McpExternalVariables
{
    private const int MaximumNameLength = 64;

    public static bool TryNormalize(
        McpServerDefinition definition,
        McpExternalContext context,
        out McpServerDefinition normalized,
        out McpSkipReason reason,
        out string message)
        => TryNormalize(definition, context, fixedWorkspaceDirectory: null, out normalized, out reason, out message);

    public static bool TryNormalize(
        McpServerDefinition definition,
        McpExternalContext context,
        string? fixedWorkspaceDirectory,
        out McpServerDefinition normalized,
        out McpSkipReason reason,
        out string message)
    {
        var state = new State(definition, context, expandFolders: true);
        var command = state.Normalize(definition.Command);
        var args = definition.Args.Count == 0 ? definition.Args : definition.Args.Select(arg => state.Normalize(arg)!).ToArray();
        var cwd = state.Normalize(definition.Cwd);
        var url = state.Normalize(definition.Url);
        var env = state.Normalize(definition.Env);
        var headers = state.Normalize(definition.Headers);
        if (state.Variable is { } variable)
        {
            normalized = definition;
            reason = state.Reason;
            message = state.Reason == McpSkipReason.InputVariable
                ? $"MCP server '{definition.Key}' uses '${{{variable}}}', a value Visual Studio Code asks for."
                : $"MCP server '{definition.Key}' uses the variable '${{{variable}}}', which CodeAlta does not resolve.";
            return false;
        }

        // Keep a parallel template with folder placeholders intact so runtime expands folder + env/secret references in a single pass.
        var templateState = new State(definition, context, expandFolders: false);
        var template = new McpExternalTemplate
        {
            Command = templateState.Normalize(definition.Command),
            Args = definition.Args.Count == 0 ? definition.Args : definition.Args.Select(arg => templateState.Normalize(arg)!).ToArray(),
            Cwd = templateState.Normalize(definition.Cwd),
            Url = templateState.Normalize(definition.Url),
            Env = templateState.Normalize(definition.Env),
            Headers = templateState.Normalize(definition.Headers),
            FixedWorkspaceDirectory = fixedWorkspaceDirectory,
        };

        normalized = definition with
        {
            Command = command,
            Args = args,
            Cwd = ResolveWorkingDirectory(definition, cwd, context),
            Url = url,
            Env = env,
            Headers = headers,
            UsesWorkspaceFolder = state.UsesWorkspaceFolder,
            ExternalTemplate = template,
        };
        reason = default;
        message = string.Empty;
        return true;
    }

    // Without a home of other tools (a separate profile), ${userHome} stays the home of the user the servers run as.
    internal static string UserHomeOf(McpHome home)
        => home.OtherToolsHome ?? McpConfigDiscovery.GetUserHome(null);

    internal static bool IsWorkspacePlaceholder(ReadOnlySpan<char> name)
        => name is "workspaceFolder" or "workspaceFolderBasename";

    internal static bool IsFolderPlaceholder(ReadOnlySpan<char> name)
        => name is "workspaceFolder" or "workspaceFolderBasename" or "userHome" or "pathSeparator" or "/";

    internal static bool TryResolveFolderPlaceholder(
        ReadOnlySpan<char> name,
        string? workspaceDirectory,
        string userHome,
        out string? value,
        out bool requiresWorkspace)
    {
        requiresWorkspace = false;
        switch (name)
        {
            case "workspaceFolder":
                if (workspaceDirectory is null)
                {
                    value = null;
                    requiresWorkspace = true;
                    return false;
                }

                value = workspaceDirectory;
                return true;
            case "workspaceFolderBasename":
                if (workspaceDirectory is null)
                {
                    value = null;
                    requiresWorkspace = true;
                    return false;
                }

                value = Path.GetFileName(Path.TrimEndingDirectorySeparator(workspaceDirectory));
                return true;
            case "userHome":
                value = userHome;
                return true;
            case "pathSeparator" or "/":
                value = Path.DirectorySeparatorChar.ToString();
                return true;
            default:
                value = null;
                return false;
        }
    }

    internal static bool UsesWorkspaceFolder(McpServerDefinition definition)
        => definition.UsesWorkspaceFolder
           || ContainsWorkspacePlaceholder(definition.Command)
           || definition.Args.Any(ContainsWorkspacePlaceholder)
           || ContainsWorkspacePlaceholder(definition.Cwd)
           || ContainsWorkspacePlaceholder(definition.Url)
           || definition.Env.Values.Any(ContainsWorkspacePlaceholder)
           || definition.Headers.Values.Any(ContainsWorkspacePlaceholder);

    /// <summary>
    /// Returns the definition whose fields should be used as input to single-pass folder/variable expansion: for external
    /// files, the normalized template with folder placeholders intact; for CodeAlta files, the definition itself.
    /// </summary>
    internal static (McpServerDefinition Source, bool ResolveFolders, string? EffectiveWorkspace) PrepareForExpansion(
        McpServerDefinition definition,
        string? workspaceDirectory)
    {
        if (definition.ExternalTemplate is { } template)
        {
            var source = definition with
            {
                Command = template.Command,
                Args = template.Args,
                Cwd = template.Cwd,
                Url = template.Url,
                Env = template.Env,
                Headers = template.Headers,
            };
            return (source, true, template.FixedWorkspaceDirectory ?? workspaceDirectory);
        }

        return (definition, definition.SourceOrigin == McpConfigOrigin.CodeAlta, workspaceDirectory);
    }

    /// <summary>
    /// Resolves folder variables (<c>${workspaceFolder}</c>, <c>${workspaceFolderBasename}</c>, <c>${userHome}</c>,
    /// <c>${pathSeparator}</c> and <c>${/}</c>) on a server definition, and optionally applies the project default working
    /// directory for project-scoped stdio servers. Every other <c>${...}</c> stays as written so that the file keeps what it
    /// says and environment/secret references resolve when the server starts.
    /// </summary>
    internal static McpServerDefinition ResolveFolders(McpServerDefinition definition, string? workspaceDirectory, string userHome, bool resolveWorkingDirectory = true)
    {
        var (source, resolveFolders, effectiveWorkspace) = PrepareForExpansion(definition, workspaceDirectory);
        if (!resolveFolders)
        {
            return definition;
        }

        string? Folders(string? value) => ReplaceFolders(value, effectiveWorkspace, userHome);
        var cwd = Folders(source.Cwd);
        return source with
        {
            Command = Folders(source.Command),
            Args = source.Args.Count == 0 ? source.Args : source.Args.Select(arg => Folders(arg)!).ToArray(),
            Cwd = resolveWorkingDirectory ? ResolveWorkingDirectory(source, cwd, new McpExternalContext(effectiveWorkspace, userHome)) : cwd,
            Url = Folders(source.Url),
            Env = source.Env.Count == 0 ? source.Env : source.Env.ToDictionary(static pair => pair.Key, pair => Folders(pair.Value)!, StringComparer.Ordinal),
            Headers = source.Headers.Count == 0 ? source.Headers : source.Headers.ToDictionary(static pair => pair.Key, pair => Folders(pair.Value)!, StringComparer.Ordinal),
        };
    }

    internal static IReadOnlyDictionary<string, string> ResolveFolderValues(
        IReadOnlyDictionary<string, string> values,
        bool resolveFolders,
        string? workspaceDirectory,
        string userHome)
    {
        if (!resolveFolders || values.Count == 0)
        {
            return values;
        }

        return values.ToDictionary(static pair => pair.Key, pair => ReplaceFolders(pair.Value, workspaceDirectory, userHome)!, StringComparer.Ordinal);
    }

    // The folder variables of a value, resolved; anything else between ${ and } is kept as it is written.
    private static string? ReplaceFolders(string? value, string? workspaceDirectory, string userHome)
    {
        if (value is null || !value.Contains("${", StringComparison.Ordinal))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        var offset = 0;
        for (var start = value.IndexOf("${", StringComparison.Ordinal); start >= 0; start = value.IndexOf("${", offset, StringComparison.Ordinal))
        {
            var end = value.IndexOf('}', start + 2);
            if (end < 0)
            {
                break;
            }

            var resolved = TryResolveFolderPlaceholder(value.AsSpan(start + 2, end - start - 2), workspaceDirectory, userHome, out var folder, out _)
                ? folder
                : null;
            builder.Append(value, offset, start - offset).Append(resolved ?? value.Substring(start, end - start + 1));
            offset = end + 1;
        }

        return builder.Append(value, offset, value.Length - offset).ToString();
    }

    private static bool ContainsWorkspacePlaceholder(string? value)
    {
        if (value is null || !value.Contains("${", StringComparison.Ordinal))
        {
            return false;
        }

        var offset = 0;
        for (var start = value.IndexOf("${", StringComparison.Ordinal); start >= 0; start = value.IndexOf("${", offset, StringComparison.Ordinal))
        {
            var end = value.IndexOf('}', start + 2);
            if (end < 0)
            {
                break;
            }

            if (IsWorkspacePlaceholder(value.AsSpan(start + 2, end - start - 2)))
            {
                return true;
            }

            offset = end + 1;
        }

        return false;
    }

    // A server of a project starts in the folder of the project, as it does in the tool the file is written for.
    private static string? ResolveWorkingDirectory(McpServerDefinition definition, string? cwd, McpExternalContext context)
    {
        if (definition.Transport != McpTransportKind.Stdio || definition.SourceScope != McpConfigScope.Project || context.ProjectDirectory is not { } project)
        {
            return cwd;
        }

        if (string.IsNullOrWhiteSpace(cwd))
        {
            return project;
        }

        return cwd.Contains("${", StringComparison.Ordinal) || Path.IsPathRooted(cwd) ? cwd : Path.GetFullPath(Path.Combine(project, cwd));
    }

    private static bool IsEnvironmentReference(ReadOnlySpan<char> name)
    {
        var separator = name.IndexOf(":-", StringComparison.Ordinal);
        var variable = separator < 0 ? name : name[..separator];
        return variable.Length > 0 && variable.IndexOf(':') < 0 && !variable.ContainsAny(' ', '\t');
    }

    private sealed class State(McpServerDefinition definition, McpExternalContext context, bool expandFolders)
    {
        public string? Variable { get; private set; }

        public McpSkipReason Reason { get; private set; }

        public bool UsesWorkspaceFolder { get; private set; }

        public IReadOnlyDictionary<string, string> Normalize(IReadOnlyDictionary<string, string> values)
        {
            if (values.Count == 0)
            {
                return values;
            }

            var result = new Dictionary<string, string>(values.Count, StringComparer.Ordinal);
            foreach (var (key, value) in values)
            {
                result[key] = Normalize(value)!;
            }

            return result;
        }

        public string? Normalize(string? value)
        {
            if (value is null || Variable is not null)
            {
                return value;
            }

            var start = value.IndexOf("${", StringComparison.Ordinal);
            if (start < 0)
            {
                return value;
            }

            var builder = new StringBuilder(value.Length);
            var offset = 0;
            while (start >= 0)
            {
                var end = value.IndexOf('}', start + 2);
                if (end < 0)
                {
                    break;
                }

                builder.Append(value, offset, start - offset);
                var name = value.AsSpan(start + 2, end - start - 2);
                if (!TryResolve(name, builder))
                {
                    Variable = name.Length <= MaximumNameLength ? name.ToString() : string.Concat(name[..MaximumNameLength], "...");
                    return value;
                }

                offset = end + 1;
                start = value.IndexOf("${", offset, StringComparison.Ordinal);
            }

            return builder.Append(value, offset, value.Length - offset).ToString();
        }

        private bool TryResolve(ReadOnlySpan<char> name, StringBuilder builder)
        {
            if (name.StartsWith("input:", StringComparison.Ordinal))
            {
                Reason = McpSkipReason.InputVariable;
                return false;
            }

            Reason = McpSkipReason.UnknownVariable;
            // A secret or a variable of the store of this machine: resolved where the server starts, as ${NAME} is.
            if ((name.StartsWith("secret:", StringComparison.Ordinal) || name.StartsWith("var:", StringComparison.Ordinal))
                && CodeAlta.Catalog.Secrets.LocalSecretStore.IsName(name[(name.IndexOf(':') + 1)..].ToString()))
            {
                builder.Append("${").Append(name).Append('}');
                return true;
            }

            if (name.StartsWith("env:", StringComparison.Ordinal))
            {
                var variable = name[4..];
                if (!IsEnvironmentReference(variable))
                {
                    return false;
                }

                // Preserve the explicit env: prefix when the variable name collides with a reserved folder placeholder
                // (e.g. ${env:workspaceFolder}) so runtime reads the environment variable rather than treating it as a folder token.
                var separator = variable.IndexOf(":-", StringComparison.Ordinal);
                var baseName = separator < 0 ? variable : variable[..separator];
                if (IsFolderPlaceholder(baseName))
                {
                    builder.Append("${env:").Append(variable).Append('}');
                }
                else
                {
                    builder.Append("${").Append(variable).Append('}');
                }

                return true;
            }

            if (IsWorkspacePlaceholder(name))
            {
                UsesWorkspaceFolder = true;
            }

            if (IsFolderPlaceholder(name))
            {
                if (!expandFolders)
                {
                    if (context.ProjectDirectory is null && IsWorkspacePlaceholder(name) && definition.SourceScope != McpConfigScope.Global)
                    {
                        return false;
                    }

                    builder.Append("${").Append(name).Append('}');
                    return true;
                }

                if (TryResolveFolderPlaceholder(name, context.ProjectDirectory, context.UserHome, out var folder, out var requiresWorkspace))
                {
                    builder.Append(folder);
                    return true;
                }

                // A global definition that references ${workspaceFolder} or ${workspaceFolderBasename} stays visible
                // when inspected outside a project; the runtime reports workspace_folder_required if started without one.
                if (requiresWorkspace && definition.SourceScope == McpConfigScope.Global)
                {
                    builder.Append("${").Append(name).Append('}');
                    return true;
                }

                return false;
            }

            if (name.Length == 0)
            {
                builder.Append("${}");
                return true;
            }

            // Visual Studio Code names an environment variable ${env:NAME}: a bare name is one of its own variables there.
            if (definition.SourceFlavor == McpConfigFlavor.Vscode || !IsEnvironmentReference(name))
            {
                return false;
            }

            builder.Append("${").Append(name).Append('}');
            return true;
        }
    }
}
