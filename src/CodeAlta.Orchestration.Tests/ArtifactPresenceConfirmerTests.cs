using CodeAlta.Artifacts;
using CodeAlta.Credentials;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class ArtifactPresenceConfirmerTests
{
    [TestMethod]
    public async Task AConfirmation_IsTheVerificationOfTheUserOfTheSystem_AndAnythingElseIsNoConfirmation()
    {
        var request = new ArtifactConfirmation(ArtifactConfirmation.Trust, "Trust the code of the artifact “Report” and what it asks for?", "hash-1");
        var verifier = new ScriptedVerifier();
        var confirmer = new ArtifactPresenceConfirmer(verifier);

        verifier.Result = UserPresenceResult.Verified;
        Assert.AreEqual(ArtifactConfirmationResult.Confirmed, await confirmer.ConfirmAsync(request, CancellationToken.None));
        CollectionAssert.AreEqual(new[] { request.Message }, verifier.Asked, "The person is asked what they confirm.");
        verifier.Result = UserPresenceResult.Canceled;
        Assert.AreEqual(ArtifactConfirmationResult.Declined, await confirmer.ConfirmAsync(request, CancellationToken.None));
        verifier.Result = UserPresenceResult.Unavailable;
        Assert.AreEqual(ArtifactConfirmationResult.Unavailable, await confirmer.ConfirmAsync(request, CancellationToken.None));

        // A system that cannot verify its user is not asked, and a host without a verifier confirms nothing.
        verifier.Asked.Clear();
        verifier.Available = false;
        verifier.Result = UserPresenceResult.Verified;
        Assert.AreEqual(ArtifactConfirmationResult.Unavailable, await confirmer.ConfirmAsync(request, CancellationToken.None));
        Assert.AreEqual(0, verifier.Asked.Count);
        Assert.AreEqual(ArtifactConfirmationResult.Unavailable, await new ArtifactPresenceConfirmer(null).ConfirmAsync(request, CancellationToken.None));
    }

    private sealed class ScriptedVerifier : IUserPresenceVerifier
    {
        public bool Available { get; set; } = true;

        public UserPresenceResult Result { get; set; }

        public List<string> Asked { get; } = [];

        public ValueTask<UserPresenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken) => new(new UserPresenceAvailability(Available, Available ? null : "No verification here."));

        public ValueTask<UserPresenceResult> VerifyAsync(string message, CancellationToken cancellationToken)
        {
            Asked.Add(message);
            return new(Result);
        }
    }
}
