namespace CodeAlta.Plugin.Mcp;

/// <summary>A sub-project cannot enable an item its repository explicitly disabled.</summary>
public sealed class McpRepositoryPolicyException : InvalidOperationException
{
    private McpRepositoryPolicyException(string repository)
        : base($"Disabled by repository '{repository}'.")
    {
    }

    internal static void ThrowIfLocked(string? repository)
    {
        if (repository is not null) throw new McpRepositoryPolicyException(repository);
    }
}
