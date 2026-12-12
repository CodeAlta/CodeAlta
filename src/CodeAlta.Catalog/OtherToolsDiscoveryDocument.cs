using System.Text.Json.Serialization;
using CodeAlta.Agent;

namespace CodeAlta.Catalog;

/// <summary>Global discovery settings for other tools.</summary>
public sealed record OtherToolsDiscoveryDocument
{
    /// <summary>Gets or sets the claude choice.</summary>
    [JsonPropertyName("claude")]
    public ClaudeDiscoveryDocument? Claude { get; set; }

    /// <summary>Gets or sets the copilot choice.</summary>
    [JsonPropertyName("copilot")]
    public CopilotDiscoveryDocument? Copilot { get; set; }

    /// <summary>Gets or sets the shared choice.</summary>
    [JsonPropertyName("shared")]
    public SharedDiscoveryDocument? Shared { get; set; }
}

/// <summary>Global discovery settings for Claude.</summary>
public sealed record ClaudeDiscoveryDocument
{
    /// <summary>Gets or sets the folder chosen in Settings, ahead of the process environment.</summary>
    [JsonPropertyName("folder")]
    public string? Folder { get; set; }

    /// <summary>Gets or sets the skills choice.</summary>
    [JsonPropertyName("skills")]
    public bool? Skills { get; set; }

    /// <summary>Gets or sets the agents choice.</summary>
    [JsonPropertyName("agents")]
    public bool? Agents { get; set; }

    /// <summary>Gets or sets the instructions choice.</summary>
    [JsonPropertyName("instructions")]
    public bool? Instructions { get; set; }
}

/// <summary>Global discovery settings for Copilot.</summary>
public sealed record CopilotDiscoveryDocument
{
    /// <summary>Gets or sets the folder chosen in Settings, ahead of the process environment.</summary>
    [JsonPropertyName("folder")]
    public string? Folder { get; set; }

    /// <summary>Gets or sets the skills choice.</summary>
    [JsonPropertyName("skills")]
    public bool? Skills { get; set; }

    /// <summary>Gets or sets the agents choice.</summary>
    [JsonPropertyName("agents")]
    public bool? Agents { get; set; }

    /// <summary>Gets or sets the instructions choice.</summary>
    [JsonPropertyName("instructions")]
    public bool? Instructions { get; set; }

    /// <summary>Gets or sets the mcp choice.</summary>
    [JsonPropertyName("mcp")]
    public bool? Mcp { get; set; }
}

/// <summary>Global discovery settings for Shared.</summary>
public sealed record SharedDiscoveryDocument
{
    /// <summary>Gets or sets the skills choice.</summary>
    [JsonPropertyName("skills")]
    public bool? Skills { get; set; }
}

public sealed partial class CodeAltaConfigStore
{
    /// <summary>Reads discovery policy only from the user's file. An unreadable policy opens no external sources.</summary>
    public OtherToolFolders LoadOtherTools(string? home)
    {
        try
        {
            var document = ReadSharedGlobalDocument();
            var tools = document.OtherTools;
            return OtherToolFolders.Resolve(home,
                tools?.Claude?.Skills != false, tools?.Claude?.Agents != false,
                (tools?.Claude?.Instructions ?? document.Instructions?.IncludeClaudeUserFile) != false,
                tools?.Copilot?.Skills != false, tools?.Copilot?.Agents != false,
                tools?.Copilot?.Instructions != false, tools?.Copilot?.Mcp != false, tools?.Shared?.Skills != false,
                tools?.Claude?.Folder, tools?.Copilot?.Folder, _options.OtherToolEnvironment);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || IsConfigLoadException(exception))
        {
            // Keep the environment-selected folders protected in the sandbox even if discovery fails closed.
            return OtherToolFolders.Resolve(home, false, false, false, false, false, false, false, false, environment: _options.OtherToolEnvironment);
        }
    }

    /// <summary>Gets the folder reserved for the user's own Copilot account even when MCP discovery is off.</summary>
    public string? CopilotUserFolder(string? home)
        => LoadOtherTools(home).Copilot is { Error: null } copilot ? copilot.Folder : null;

    /// <summary>Supplies the MCP plugin with the enabled Copilot source without giving it access to the settings store.</summary>
    public string? CopilotMcpFolder(string? home)
    {
        var copilot = LoadOtherTools(home).Copilot;
        return copilot.Mcp && copilot.Error is null ? copilot.Folder : null;
    }

    /// <summary>Changes one global discovery setting and migrates the former Claude instructions switch.</summary>
    public void UpdateOtherTools(Action<OtherToolsDiscoveryDocument> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        UpdateGlobal(() =>
        {
            var document = LoadDocument(_options.ConfigPath);
            NormalizeDocument(document);
            var tools = document.OtherTools ??= new();
            if (document.Instructions?.IncludeClaudeUserFile is { } legacy)
            {
                (tools.Claude ??= new()).Instructions ??= legacy;
                document.Instructions.IncludeClaudeUserFile = null;
            }

            change(tools);
            SaveDocument(_options.ConfigPath, document);
        });
    }
}
