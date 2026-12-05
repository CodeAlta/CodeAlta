namespace CodeAlta.Artifacts;

/// <summary>What a person is asked to confirm about an artifact.</summary>
/// <param name="Purpose">What is confirmed: <see cref="Trust"/> or <see cref="Secrets"/>.</param>
/// <param name="Message">The question, in a sentence the system shows to the person.</param>
/// <param name="Hash">What the answer is for: the hash of the code and of what the artifact asks for, or the digest of the bytes that would leave. An answer is for this value and no other.</param>
/// <param name="Destination">Where the bytes would go; null when nothing leaves.</param>
public sealed record ArtifactConfirmation(string Purpose, string Message, string Hash, string? Destination = null)
{
    /// <summary>The purpose of a confirmation that trusts the code of an artifact and what it asks for.</summary>
    public const string Trust = "trust";

    /// <summary>The purpose of a confirmation that lets an artifact in which secrets were found leave.</summary>
    public const string Secrets = "secrets";
}

/// <summary>What a person answered, or that nobody could be asked.</summary>
public enum ArtifactConfirmationResult
{
    /// <summary>The person confirmed, in a way only a person at this computer can.</summary>
    Confirmed,

    /// <summary>The person said no, or did not answer.</summary>
    Declined,

    /// <summary>Nobody can be asked here: a run without a window, or a system without a verification of its user.</summary>
    Unavailable,
}

/// <summary>
/// Asks the person at this computer to confirm something about an artifact, in a way no agent answers: the
/// verification of the user of the system (Windows Hello, Touch ID or the password of the account), which the tools
/// that drive the window of CodeAlta neither see nor answer. It is the one thing in the life of an artifact that is
/// never a command: trusting the code of a copy that came from outside, and letting a found secret leave.
/// </summary>
public interface IArtifactConfirmer
{
    /// <summary>Asks the person.</summary>
    /// <param name="request">What is confirmed, and for which hash.</param>
    /// <param name="cancellationToken">A token to stop asking: the answer is then no.</param>
    /// <returns>What the person answered. Anything but a confirmation is a no.</returns>
    ValueTask<ArtifactConfirmationResult> ConfirmAsync(ArtifactConfirmation request, CancellationToken cancellationToken);
}
