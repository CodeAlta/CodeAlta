using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

/// <summary>Checks what a plugin brings to artifacts (types, stores, exporters) before it is registered.</summary>
internal static class PluginArtifactValidation
{
    /// <summary>
    /// Passes the types that are valid, one per id. A plain id (<c>page</c>) is kept for the plugins of the application:
    /// the type of any other plugin has an id with a prefix of its own (<c>acme.board</c>), so that no plugin takes the
    /// place of a type an artifact was written for. The others are left out with a warning each.
    /// </summary>
    /// <param name="descriptor">The plugin.</param>
    /// <param name="types">What it returned.</param>
    /// <param name="diagnostics">Receives a warning for each type left out.</param>
    /// <returns>The types to register.</returns>
    internal static IReadOnlyList<ArtifactTypeContribution> FilterTypes(PluginDescriptor descriptor, IEnumerable<ArtifactTypeContribution> types, List<PluginRuntimeDiagnostic> diagnostics)
        => Filter(descriptor, types, diagnostics, PluginPoint.ArtifactType, "artifact type", static type => type.Id,
            type => type.Validate() ?? PlainId(descriptor, type.Id, "types", "acme.board"));

    /// <summary>Passes the stores that are valid, one per id; the others are left out with a warning each.</summary>
    /// <param name="descriptor">The plugin.</param>
    /// <param name="stores">What it returned.</param>
    /// <param name="diagnostics">Receives a warning for each store left out.</param>
    /// <returns>The stores to register.</returns>
    internal static IReadOnlyList<ArtifactStoreContribution> FilterStores(PluginDescriptor descriptor, IEnumerable<ArtifactStoreContribution> stores, List<PluginRuntimeDiagnostic> diagnostics)
        => Filter(descriptor, stores, diagnostics, PluginPoint.ArtifactStore, "artifact store", static store => store.Id, store => store.Validate() ?? PlainId(descriptor, store.Id, "stores", "acme.drive"));

    /// <summary>Passes the exporters that are valid, one per format; the others are left out with a warning each.</summary>
    /// <param name="descriptor">The plugin.</param>
    /// <param name="exporters">What it returned.</param>
    /// <param name="diagnostics">Receives a warning for each exporter left out.</param>
    /// <returns>The exporters to register.</returns>
    internal static IReadOnlyList<ArtifactExporterContribution> FilterExporters(PluginDescriptor descriptor, IEnumerable<ArtifactExporterContribution> exporters, List<PluginRuntimeDiagnostic> diagnostics)
        => Filter(descriptor, exporters, diagnostics, PluginPoint.ArtifactExporter, "artifact exporter", static exporter => exporter.Id, exporter => exporter.Validate() ?? PlainId(descriptor, exporter.Id, "formats", "acme.epub"));

    // A plain id is kept for the plugins of the application, so that no other plugin takes the place of what an artifact,
    // a command or a saved place names.
    private static string? PlainId(PluginDescriptor descriptor, string id, string what, string example)
        => IsBuiltIn(descriptor) || id.Contains('.') ? null : $"has a plain id, which is kept for the {what} of the application: write it with a prefix of its own, such as {example}";

    private static bool IsBuiltIn(PluginDescriptor descriptor)
        => descriptor.Metadata.TryGetValue("PluginKind", out var kind) && string.Equals(kind, PluginLoadUnitKind.BuiltIn.ToString(), StringComparison.Ordinal);

    private static List<T> Filter<T>(PluginDescriptor descriptor, IEnumerable<T> contributions, List<PluginRuntimeDiagnostic> diagnostics, PluginPoint point, string what,
        Func<T, string> idOf, Func<T, string?> validate)
        where T : class
    {
        var kept = new List<T>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contribution in contributions)
        {
            if (contribution is null) continue;
            var id = idOf(contribution);
            var problem = validate(contribution);
            if (problem is null && !ids.Add(id)) problem = $"repeats the id of another {what} of the plugin";
            if (problem is null)
            {
                kept.Add(contribution);
                continue;
            }

            diagnostics.Add(new PluginRuntimeDiagnostic
            {
                Severity = PluginDiagnosticSeverity.Warning,
                Source = PluginRuntimeDiagnosticSource.Contribution,
                Message = $"The {what} '{id}' {problem}, so it is left out.",
                RuntimeKey = descriptor.RuntimeKey,
                Metadata = new Dictionary<string, string> { ["Point"] = point.ToString(), ["NaturalName"] = id ?? string.Empty },
            });
        }

        return kept;
    }
}
