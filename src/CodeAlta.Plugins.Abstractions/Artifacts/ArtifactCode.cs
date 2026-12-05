using System.Text.Json;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>What the page of an artifact asks of the plugin its artifact carries.</summary>
/// <param name="Folder">The full path of the folder of the artifact.</param>
/// <param name="Manifest">The manifest of the artifact.</param>
/// <param name="Input">What the page sent, as the handler defines it; null for nothing.</param>
public sealed record ArtifactPageCall(string Folder, ArtifactManifest Manifest, JsonElement? Input);

/// <summary>Answers a call of the page of an artifact.</summary>
/// <param name="call">The artifact and what its page sent.</param>
/// <param name="cancellationToken">A token to cancel the call.</param>
/// <returns>What the page receives; null for nothing.</returns>
public delegate ValueTask<JsonElement?> ArtifactPageHandlerCallback(ArtifactPageCall call, CancellationToken cancellationToken);

/// <summary>
/// Something the page of an artifact can ask of the plugin its artifact carries: the page is plain HTML in a sandbox,
/// and what needs a computer (a file to read, a computation, a service) is done here, in C#.
/// </summary>
/// <remarks>
/// Return it from <see cref="PluginBase.GetArtifactPageHandlers"/> of the plugin an artifact carries
/// (<c>plugin/plugin.cs</c>). The page reaches it only once the artifact is trusted. What the page sends is data from a
/// sandboxed page: a handler checks it as it would check anything that comes from outside.
/// </remarks>
public sealed record ArtifactPageHandler
{
    /// <summary>Gets the name the page calls it by: 1 to 64 lowercase letters, digits and hyphens.</summary>
    public required string Name { get; init; }

    /// <summary>Gets what it does, in a sentence; null for none.</summary>
    public string? Description { get; init; }

    /// <summary>Gets a JSON Schema, as text, of what the page sends; null for a handler without input.</summary>
    public string? InputSchema { get; init; }

    /// <summary>Gets what answers the page.</summary>
    public required ArtifactPageHandlerCallback Handler { get; init; }

    /// <summary>Gets a message that says why the handler is not valid, or <see langword="null"/> when it is.</summary>
    /// <returns>The reason, in a sentence.</returns>
    public string? Validate()
    {
        if (!ArtifactName.IsValid(Name)) return "has a name that is not 1 to 64 lowercase letters, digits and hyphens";
        if (ArtifactTypeContribution.SchemaProblem(InputSchema) is { } input) return "has an input whose schema " + input;
        return Handler is null ? "has no handler" : null;
    }
}
