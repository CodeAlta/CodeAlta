using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugin.Mcp;

/// <summary>An argument of a cached tool: its name and what it is for, never its schema.</summary>
/// <param name="Name">The name.</param>
/// <param name="Description">What it is for, or null.</param>
public sealed record McpCachedArgument(string Name, string? Description);

/// <summary>A tool of an MCP server as CodeAlta last listed it.</summary>
/// <param name="Name">Its name on the server.</param>
/// <param name="Alias">The name a session calls it by (<c>mcp__server__tool</c>).</param>
/// <param name="Title">Its title, or null.</param>
/// <param name="Description">What it does, or null.</param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="SchemaHash">The SHA-256 of its input schema, to tell when it changed.</param>
/// <param name="Enabled">Whether the policy lets a session call it.</param>
public sealed record McpCachedTool(string Name, string Alias, string? Title, string? Description, IReadOnlyList<McpCachedArgument> Arguments, string SchemaHash, bool Enabled)
{
    /// <summary>Gets its input schema as the server listed it, so that it can be declared or described without starting the server; null in a list of an older version.</summary>
    public JsonElement? InputSchema { get; init; }

    /// <summary>Gets its output schema, or null when the server gave none or the list predates it.</summary>
    public JsonElement? OutputSchema { get; init; }

    /// <summary>Gets whether the server marked it read-only, or null in an older list. This says nothing about replaying a call.</summary>
    public bool? ReadOnly { get; init; }

    /// <summary>Gets the <c>ui://</c> resource of the view its server shows for its calls (MCP Apps), or null.</summary>
    public string? UiResourceUri { get; init; }

    /// <summary>Gets who may call it, <c>model</c>, <c>app</c> or both; null when the server does not say, which is both.</summary>
    public IReadOnlyList<string>? Visibility { get; init; }

    /// <summary>Gets whether the tool may be offered to the model, not just to its server's view.</summary>
    [JsonIgnore]
    public bool IsVisibleToModel => McpApps.IsVisibleToModel(Visibility);
}

/// <summary>The tools of one MCP server, as CodeAlta last listed them.</summary>
/// <param name="Server">The key of the server.</param>
/// <param name="Fingerprint">The fingerprint of its definition when it was listed (<see cref="McpToolListCache.Fingerprint(string?, IReadOnlyList{string}, string?, string?, IEnumerable{string})"/>).</param>
/// <param name="ListedAt">When.</param>
/// <param name="Tools">Its tools.</param>
public sealed record McpCachedToolList(string Server, string Fingerprint, DateTimeOffset ListedAt, IReadOnlyList<McpCachedTool> Tools)
{
    /// <summary>
    /// Gets the hash of everything the server was started with (the values of its variables and headers, and the variables of
    /// the session), which says whether the list answers for a start with the same values. Only a hash is kept, never a value.
    /// </summary>
    public string? Variant { get; init; }

    /// <summary>Gets the version the server gave of itself when it listed them; null when it gave none.</summary>
    public string? ServerVersion { get; init; }

    /// <summary>Gets the single-line title the server supplied at initialization, if any.</summary>
    public string? ServerTitle { get; init; }

    /// <summary>Gets the single-line description the server supplied at initialization, if any.</summary>
    public string? ServerDescription { get; init; }

    /// <summary>
    /// Gets the instructions the server published for the model when it listed them (<see cref="McpServerInstructions"/>);
    /// null when it gave none, and in a list of an older version.
    /// </summary>
    public string? Instructions { get; init; }

    /// <summary>
    /// Gets the scope of the server title, description and instructions: a hash of the file that defines the server and of the identity it
    /// was started with. A session of another project or identity whose server has the same key and the same
    /// <see cref="Fingerprint"/> is not given them.
    /// </summary>
    public string? InstructionsScope { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false)]
[JsonSerializable(typeof(McpCachedToolList))]
internal sealed partial class McpToolListCacheJsonContext : JsonSerializerContext;

/// <summary>
/// The tool lists of the MCP servers, kept on disk each time CodeAlta lists the tools of a server (an activation, a
/// test, a search of tools, a run), so that search finds the tools of a server without starting it. A list is kept with
/// the fingerprint of the definition it was listed with, which leaves out the values of the variables and the headers:
/// a list whose fingerprint is not the one of the definition now is stale and not used. Nothing here starts a server.
/// </summary>
public sealed class McpToolListCache
{
    private const int MaximumBytes = 4 * 1024 * 1024;

    /// <summary>Creates the cache of a folder.</summary>
    /// <param name="folder">The folder of the lists.</param>
    public McpToolListCache(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        Folder = Path.GetFullPath(folder);
    }

    /// <summary>Gets the folder of the lists.</summary>
    public string Folder { get; }

    /// <summary>Gets the folder of the lists of a profile: <c>~/.alta/cache/mcp/tools</c>.</summary>
    /// <param name="userHomeDirectory">The folder of the user, or null for the profile of the process.</param>
    public static string FolderOf(string? userHomeDirectory)
        => FolderOf(new McpHome(userHomeDirectory, null));

    /// <summary>The folder of the lists under the CodeAlta root of a home: <c>cache/mcp/tools</c>.</summary>
    /// <param name="home">The home.</param>
    /// <returns>The folder.</returns>
    public static string FolderOf(McpHome home)
        => Path.Combine(home.Root, "cache", "mcp", "tools");

    /// <summary>
    /// Gets the fingerprint of the definition of a server: its command, its arguments, its folder, its address and the
    /// names of its variables. The values of the variables and the headers, which may be secrets, are left out.
    /// </summary>
    public static string Fingerprint(string? command, IReadOnlyList<string> args, string? cwd, string? url, IEnumerable<string> variableNames)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(variableNames);
        var text = string.Join('\0', command ?? string.Empty, string.Join('\u0001', args), cwd ?? string.Empty, url ?? string.Empty,
            string.Join('\u0001', variableNames.Order(StringComparer.Ordinal)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    internal static string Fingerprint(McpServerDefinition definition)
        => Fingerprint(definition.Command, definition.Args, definition.Cwd, definition.Url, definition.Env.Keys);

    /// <summary>
    /// Gets the fingerprint of a definition as resolved for a workspace folder and home: folder placeholders in the
    /// command, arguments, working directory and URL are resolved without modifying an unset working directory, and any
    /// definition that references a workspace placeholder (<c>${workspaceFolder}</c> or <c>${workspaceFolderBasename}</c>)
    /// also scopes its fingerprint to the full workspace path so different projects, worktrees, or same-basename folders
    /// never share or overwrite each other's cache.
    /// </summary>
    internal static string Fingerprint(McpServerDefinition definition, string? workspaceDirectory, McpHome home)
    {
        var workspace = string.IsNullOrWhiteSpace(workspaceDirectory) ? null : Path.GetFullPath(workspaceDirectory);
        var (_, _, effectiveWorkspace) = McpExternalVariables.PrepareForExpansion(definition, workspace);
        var resolved = McpExternalVariables.ResolveFolders(definition, workspace, McpExternalVariables.UserHomeOf(home), resolveWorkingDirectory: false);
        var text = string.Join('\0', resolved.Command ?? string.Empty, string.Join('\u0001', resolved.Args), resolved.Cwd ?? string.Empty, resolved.Url ?? string.Empty,
            string.Join('\u0001', resolved.Env.Keys.Order(StringComparer.Ordinal)));
        if (effectiveWorkspace is not null && McpExternalVariables.UsesWorkspaceFolder(definition))
        {
            text = string.Concat(text, "\0", effectiveWorkspace);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    /// <summary>Reads the list of a server when it was listed with this fingerprint.</summary>
    /// <returns>The list, or null when there is none or it is stale.</returns>
    public McpCachedToolList? Read(string server, string fingerprint)
    {
        ArgumentException.ThrowIfNullOrEmpty(server);
        if (fingerprint is not { Length: 32 } || !fingerprint.All(char.IsAsciiHexDigit)) return null;
        return ReadAt(PathOf(server, fingerprint), server, fingerprint)
            ?? ReadAt(PathOf(server, fingerprint: null), server, fingerprint);
    }

    private static McpCachedToolList? ReadAt(string path, string server, string fingerprint)
    {
        try
        {
            // A list that is being replaced is read once it is: a read in that gap would make a listed server look unlisted.
            using var stream = StagedFileReplacement.OpenReplacedFile(path);
            if (stream is null || stream.Length > MaximumBytes) return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var list = JsonSerializer.Deserialize(bytes, McpToolListCacheJsonContext.Default.McpCachedToolList);
            return list is not null && string.Equals(list.Server, server, StringComparison.Ordinal) && string.Equals(list.Fingerprint, fingerprint, StringComparison.Ordinal) ? list : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Gets the stamp of the folder: the names, sizes and times of its files, so that a reader knows when a list changed.</summary>
    public string Stamp()
    {
        try
        {
            if (!Directory.Exists(Folder)) return string.Empty;
            var stamp = new StringBuilder();
            foreach (var file in Directory.EnumerateFiles(Folder, "*.json").Order(StringComparer.Ordinal))
            {
                var info = new FileInfo(file);
                stamp.Append(info.Name).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append(';');
            }

            return stamp.ToString();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    internal void Write(McpServerDefinition definition, IReadOnlyList<McpRuntimeTool> tools, string? variant = null, string? instructions = null, string? instructionsScope = null,
        string? serverTitle = null, string? serverDescription = null)
        => Write(definition.Key, Fingerprint(definition), tools, variant, instructions, instructionsScope, serverTitle, serverDescription);

    internal void Write(string serverKey, string fingerprint, IReadOnlyList<McpRuntimeTool> tools, string? variant = null, string? instructions = null, string? instructionsScope = null,
        string? serverTitle = null, string? serverDescription = null)
    {
        if (instructions is null && serverTitle is null && serverDescription is null) instructionsScope = null;
        var list = new McpCachedToolList(serverKey, fingerprint, DateTimeOffset.UtcNow,
            [.. tools.Select(static tool => new McpCachedTool(tool.Name, tool.Alias, tool.Title, tool.Description, ArgumentsOf(tool.InputSchema),
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tool.InputSchema.GetRawText())))[..32], tool.Enabled)
                {
                    InputSchema = tool.InputSchema.Clone(), OutputSchema = tool.OutputSchema?.Clone(), ReadOnly = tool.ReadOnly,
                    UiResourceUri = tool.UiResourceUri, Visibility = tool.Visibility,
                })])
        {
            Variant = variant, ServerVersion = tools.FirstOrDefault()?.ServerVersion, ServerTitle = serverTitle, ServerDescription = serverDescription,
            Instructions = instructions, InstructionsScope = instructionsScope,
        };
        var path = PathOf(serverKey, list.Fingerprint);
        // A list with the same tools is not written again: its time would only wake the readers for nothing.
        if (ReadAt(path, serverKey, list.Fingerprint) is { } previous && previous.Variant == variant && previous.ServerVersion == list.ServerVersion
            && previous.ServerTitle == serverTitle && previous.ServerDescription == serverDescription
            && previous.Instructions == instructions && previous.InstructionsScope == instructionsScope
            && previous.Tools.SequenceEqual(list.Tools, ToolComparer.Instance)) return;
        Directory.CreateDirectory(Folder);
        SafeFile.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(list, McpToolListCacheJsonContext.Default.McpCachedToolList));
    }

    /// <summary>Gets the variant of a start: a hash of its whole key, so that no value of it is kept.</summary>
    internal static string VariantOf(string startKey) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(startKey)))[..32];

    private string PathOf(string server, string? fingerprint)
    {
        // Leave space in a 255-character component for both hashes and SafeFile's staged suffix.
        // Legacy names used the full key and allowed dots (including Windows device names like CON.x).
        var legacy = fingerprint is null;
        var length = legacy ? server.Length : Math.Min(server.Length, 160);
        var name = new StringBuilder(length);
        foreach (var c in server.AsSpan(0, length))
            name.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || legacy && c == '.' ? c : '_');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(server)))[..8];
        return Path.Combine(Folder, fingerprint is null ? $"{name}-{hash}.json" : $"{name}-{hash}-{fingerprint[..12]}.json");
    }

    private static IReadOnlyList<McpCachedArgument> ArgumentsOf(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) return [];
        return [.. properties.EnumerateObject().Select(static property => new McpCachedArgument(property.Name,
            property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String
                ? description.GetString() : null))];
    }

    private sealed class ToolComparer : IEqualityComparer<McpCachedTool>
    {
        public static ToolComparer Instance { get; } = new();

        public bool Equals(McpCachedTool? left, McpCachedTool? right)
            => left is not null && right is not null && left.Name == right.Name && left.Alias == right.Alias && left.Title == right.Title
                && left.Description == right.Description && left.SchemaHash == right.SchemaHash && left.Enabled == right.Enabled
                && left.Arguments.SequenceEqual(right.Arguments) && left.InputSchema.HasValue == right.InputSchema.HasValue
                && left.ReadOnly == right.ReadOnly
                && (left.OutputSchema is { } output ? right.OutputSchema is { } other && JsonElement.DeepEquals(output, other) : right.OutputSchema is null)
                && left.UiResourceUri == right.UiResourceUri && (left.Visibility ?? []).SequenceEqual(right.Visibility ?? [])
                && left.Visibility is null == right.Visibility is null;

        public int GetHashCode(McpCachedTool tool) => HashCode.Combine(tool.Name, tool.SchemaHash);
    }
}
