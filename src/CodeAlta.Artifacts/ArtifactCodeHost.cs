using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>The code of an artifact that may run, with exactly what was judged.</summary>
/// <param name="Folder">The full path of the folder of the artifact.</param>
/// <param name="Manifest">Its manifest.</param>
/// <param name="Subject">What a trust of it covers, as it was read under the lock of the artifact: its hash is the hash of what is built.</param>
public sealed record ArtifactCodeRequest(string Folder, ArtifactManifest Manifest, ArtifactTrustSubject Subject);

/// <summary>What the plugin an artifact carries brings to that artifact.</summary>
/// <param name="Operations">The operations it adds, beside those of the type of the artifact.</param>
/// <param name="PageHandlers">What the page of the artifact can ask of it.</param>
/// <param name="Diagnostics">What it tried to bring and an artifact never does (a command, a tool, a hook, a type), and why its code did not build.</param>
public sealed record ArtifactCode(IReadOnlyList<ArtifactOperation> Operations, IReadOnlyList<ArtifactPageHandler> PageHandlers, IReadOnlyList<ArtifactProblem> Diagnostics)
{
    /// <summary>Gets the code of an artifact that brings nothing.</summary>
    public static ArtifactCode None { get; } = new([], [], []);
}

/// <summary>
/// Builds and runs the code an artifact carries (<c>plugin/</c>). The service of artifacts decides whether that code
/// may run at all, and asks this only then; a host that can start a build implements it.
/// </summary>
/// <remarks>
/// The code of an artifact is code with the rights of the user: nothing of it is built, loaded or called for an
/// artifact that is neither a folder of a project nor trusted by a person. What is built is a copy of exactly the files
/// the request names, checked against its hash.
/// </remarks>
public interface IArtifactCodeHost
{
    /// <summary>Gets the code of an artifact, building it when it was not built for this hash yet.</summary>
    /// <param name="request">The artifact and what was judged.</param>
    /// <param name="cancellationToken">A token to cancel the build.</param>
    /// <returns>What the code brings. A code that does not build brings nothing, and says why in its diagnostics.</returns>
    ValueTask<ArtifactCode> LoadAsync(ArtifactCodeRequest request, CancellationToken cancellationToken);

    /// <summary>Stops the code of an artifact, when some runs: it is no longer trusted, or the artifact is gone.</summary>
    /// <param name="folder">The full path of the folder of the artifact.</param>
    void Unload(string folder);
}
