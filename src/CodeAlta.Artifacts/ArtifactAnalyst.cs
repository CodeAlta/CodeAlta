namespace CodeAlta.Artifacts;

/// <summary>The model a safety analysis of an artifact is asked of.</summary>
/// <param name="Provider">The key of the provider: it is who receives the text of the artifact.</param>
/// <param name="Model">The model of that provider; null for its default one.</param>
/// <param name="Reasoning">The reasoning effort, by its name (<c>low</c>, <c>high</c>…); null for the default one.</param>
public sealed record ArtifactAnalysisModel(string Provider, string? Model = null, string? Reasoning = null);

/// <summary>
/// Asks a model for the safety analysis of an artifact. The request belongs to no session: the model gets the prompt of
/// <see cref="ArtifactAnalysis.Prepare"/> and nothing else. It has no tool, no instruction of a project or of the user,
/// and no folder of a project around it.
/// </summary>
public interface IArtifactAnalyst
{
    /// <summary>Sends the prompt of an analysis to a model, and gives back what it answered.</summary>
    /// <param name="model">The model that reads it.</param>
    /// <param name="prompt">The prompt (<see cref="ArtifactAnalysisInput.Prompt"/>).</param>
    /// <param name="folder">The folder of the artifact: every project it is in decides whether its files may be sent as they are.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>The whole answer, as the model wrote it.</returns>
    /// <exception cref="KeyNotFoundException">The provider is not configured.</exception>
    /// <exception cref="NotSupportedException">
    /// The provider answers no request without a session and without tools; or a project the artifact is in sends
    /// nothing as it is (it is pseudonymized), and an analysis would.
    /// </exception>
    /// <exception cref="InvalidOperationException">Neither the request nor the provider names a model.</exception>
    ValueTask<string> AskAsync(ArtifactAnalysisModel model, string prompt, string folder, CancellationToken cancellationToken);
}
