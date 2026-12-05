using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>A trust is recorded only once the person at the computer confirmed it, for what they were shown.</summary>
[TestClass]
public sealed class ArtifactTrustConfirmationTests
{
    private string _root = null!;
    private ArtifactTrustStore _trust = null!;
    private ScriptedConfirmer _confirmer = null!;
    private ArtifactService _service = null!;

    [TestInitialize]
    public void CreateRoot()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-confirm-" + Guid.NewGuid().ToString("N"))).FullName;
        _trust = new ArtifactTrustStore(ArtifactTrustStore.PathOf(Path.Combine(_root, "home")));
        _confirmer = new ScriptedConfirmer();
        _service = new ArtifactService(new ArtifactServiceOptions { Types = static () => [new(PageArtifactType.Contribution, "artifacts")], Trust = _trust, Confirmer = _confirmer });
    }

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task APersonTrustsWhatTheyWereShown_AndOnlyTheirConfirmationRecordsIt()
    {
        var folder = await CreateAsync("Quarterly report", "// code");
        var shown = _service.GetTrust(folder, ofProject: false).Subject!.Hash!;

        // The person says no, or nobody can be asked: nothing is recorded.
        _confirmer.Answer = ArtifactConfirmationResult.Declined;
        Assert.AreEqual(ArtifactTrustOutcome.Declined, await _service.TrustAsync(folder, shown, CancellationToken.None));
        _confirmer.Answer = ArtifactConfirmationResult.Unavailable;
        Assert.AreEqual(ArtifactTrustOutcome.Unavailable, await _service.TrustAsync(folder, shown, CancellationToken.None));
        var silent = new ArtifactService(new ArtifactServiceOptions { Types = static () => [new(PageArtifactType.Contribution, "artifacts")], Trust = _trust });
        Assert.AreEqual(ArtifactTrustOutcome.Unavailable, await silent.TrustAsync(folder, shown, CancellationToken.None));
        Assert.AreEqual((ArtifactTrustState.Untrusted, 0), (_service.GetTrust(folder, ofProject: false).State, _trust.List().Count));

        // The person confirms: asked once, for this code, by its title.
        _confirmer.Asked.Clear();
        _confirmer.Answer = ArtifactConfirmationResult.Confirmed;
        Assert.AreEqual(ArtifactTrustOutcome.Trusted, await _service.TrustAsync(folder, shown, CancellationToken.None));
        var asked = _confirmer.Asked.Single();
        Assert.AreEqual((ArtifactConfirmation.Trust, shown, (string?)null), (asked.Purpose, asked.Hash, asked.Destination));
        StringAssert.Contains(asked.Message, "“Quarterly report”");
        Assert.AreEqual(ArtifactTrustState.Trusted, _service.GetTrust(folder, ofProject: false).State);
        Assert.AreEqual(shown, _trust.List().Single().Hash);

        // Taken back: the copy is as it came.
        Assert.IsTrue(await _service.RevokeTrustAsync(folder, CancellationToken.None));
        Assert.IsFalse(await _service.RevokeTrustAsync(folder, CancellationToken.None));
        Assert.AreEqual(ArtifactTrustState.Untrusted, _service.GetTrust(folder, ofProject: false).State);
    }

    [TestMethod]
    public async Task WhatIsNotWhatThePersonWasShown_IsNotTrusted()
    {
        var folder = await CreateAsync("report", "// code");
        var shown = _service.GetTrust(folder, ofProject: false).Subject!.Hash!;
        _confirmer.Answer = ArtifactConfirmationResult.Confirmed;

        // The code changed since the person looked at it: they are not even asked.
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// other code");
        Assert.AreEqual(ArtifactTrustOutcome.Changed, await _service.TrustAsync(folder, shown, CancellationToken.None));
        Assert.AreEqual(0, _confirmer.Asked.Count);

        // It changes while they answer: their yes was for what they saw, and nothing is recorded.
        var now = _service.GetTrust(folder, ofProject: false).Subject!.Hash!;
        _confirmer.WhileAsked = () => File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// code written during the question");
        Assert.AreEqual(ArtifactTrustOutcome.Changed, await _service.TrustAsync(folder, now, CancellationToken.None));
        Assert.AreEqual(1, _confirmer.Asked.Count);
        Assert.AreEqual((ArtifactTrustState.Untrusted, 0), (_service.GetTrust(folder, ofProject: false).State, _trust.List().Count));
        _confirmer.WhileAsked = null;

        // What needs no trust, and what no trust can cover, is refused before anybody is asked.
        var page = await CreateAsync("page", plugin: null);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.TrustAsync(page, "any", CancellationToken.None));
        var reaching = await CreateAsync("reaching", "#:include ../../secrets.cs\n// code");
        var refused = _service.GetTrust(reaching, ofProject: false);
        Assert.AreEqual(ArtifactTrustState.Refused, refused.State);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.TrustAsync(reaching, refused.Subject!.Hash!, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(async () => await _service.TrustAsync(Path.Combine(_root, "none"), "any", CancellationToken.None));
        Assert.AreEqual(1, _confirmer.Asked.Count);
    }

    private async Task<string> CreateAsync(string title, string? plugin)
    {
        var folder = Path.Combine(_root, Guid.NewGuid().ToString("N")[..8]);
        await _service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "page", Title = title }, CancellationToken.None);
        if (plugin is not null)
        {
            Directory.CreateDirectory(Path.Combine(folder, "plugin"));
            File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), plugin);
        }

        return folder;
    }

    // Stands for the person at the computer: it records what it is asked, and answers what the test says.
    private sealed class ScriptedConfirmer : IArtifactConfirmer
    {
        public List<ArtifactConfirmation> Asked { get; } = [];

        public ArtifactConfirmationResult Answer { get; set; } = ArtifactConfirmationResult.Declined;

        public Action? WhileAsked { get; set; }

        public ValueTask<ArtifactConfirmationResult> ConfirmAsync(ArtifactConfirmation request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            WhileAsked?.Invoke();
            return new(Answer);
        }
    }
}
