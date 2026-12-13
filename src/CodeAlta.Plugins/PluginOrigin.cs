namespace CodeAlta.Plugins;

/// <summary>Where the host obtained a plugin. Never inferred from its key, type or attributes.</summary>
public enum PluginOriginKind
{
    /// <summary>An editable source package.</summary>
    Local,
    /// <summary>A definition provided by the host.</summary>
    BuiltIn,
    /// <summary>A declared external source.</summary>
    External,
}

/// <summary>Host-owned provenance, shared by every activation and registration of a package.</summary>
/// <param name="Kind">The source of the code.</param>
/// <param name="OwnerRoot">The profile or declaring project folder, not the consuming child or a cache path.</param>
/// <param name="Generation">The approved installation segment, not the activation counter; null for other origins.</param>
public sealed record PluginOrigin(PluginOriginKind Kind, string? OwnerRoot = null, string? Generation = null)
{
    /// <summary>Whether this host origin can participate in an operation with the given caller attribution.</summary>
    public bool Allows(bool unrestricted) => Kind is PluginOriginKind.BuiltIn or PluginOriginKind.Local
        || Kind == PluginOriginKind.External && unrestricted && !string.IsNullOrWhiteSpace(OwnerRoot) && !string.IsNullOrWhiteSpace(Generation);

    internal static PluginOrigin BuiltIn { get; } = new(PluginOriginKind.BuiltIn);
}
