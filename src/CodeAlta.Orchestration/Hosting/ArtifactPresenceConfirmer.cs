using CodeAlta.Artifacts;
using CodeAlta.Credentials;

namespace CodeAlta.Orchestration.Hosting;

/// <summary>
/// Confirms what a person decides about an artifact with the verification of the user of this system (Windows Hello,
/// Touch ID or the password of the account): a prompt of the system, which the tools that drive the window of CodeAlta
/// neither see nor answer. A host without a verifier (a run without a window, the terminal application) confirms
/// nothing.
/// </summary>
public sealed class ArtifactPresenceConfirmer : IArtifactConfirmer
{
    private readonly IUserPresenceVerifier? _verifier;

    /// <summary>Creates the confirmer.</summary>
    /// <param name="verifier">The verification of the user of this system; null for a host that has none.</param>
    public ArtifactPresenceConfirmer(IUserPresenceVerifier? verifier) => _verifier = verifier;

    /// <inheritdoc />
    public async ValueTask<ArtifactConfirmationResult> ConfirmAsync(ArtifactConfirmation request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_verifier is null || !(await _verifier.GetAvailabilityAsync(cancellationToken).ConfigureAwait(false)).Available) return ArtifactConfirmationResult.Unavailable;
        return await _verifier.VerifyAsync(request.Message, cancellationToken).ConfigureAwait(false) switch
        {
            UserPresenceResult.Verified => ArtifactConfirmationResult.Confirmed,
            UserPresenceResult.Unavailable => ArtifactConfirmationResult.Unavailable,
            _ => ArtifactConfirmationResult.Declined,
        };
    }
}
