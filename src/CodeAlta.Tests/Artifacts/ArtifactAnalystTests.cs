using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>What the service does with the analysis of an artifact: what it sends, what it keeps, and what it never changes.</summary>
[TestClass]
public sealed class ArtifactAnalystTests
{
    private const string Verdict = """
        { "confidence": 64, "riskLevel": "medium", "summary": "A page with code that writes a file.", "findings": [
          { "file": "plugin/plugin.cs", "line": 1, "concern": "Writes a file of the artifact." } ] }
        """;

    private string _root = null!;
    private ArtifactTrustStore _trust = null!;
    private ScriptedAnalyst _analyst = null!;
    private ArtifactService _service = null!;

    [TestInitialize]
    public void CreateRoot()
    {
        Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-artifact-analyst-" + Guid.NewGuid().ToString("N")));
        _trust = new ArtifactTrustStore(ArtifactTrustStore.PathOf(Path.Combine(_root, "home")));
        _analyst = new ScriptedAnalyst();
        _service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () => [new(PageArtifactType.Contribution, "artifacts")],
            Trust = _trust,
            Analyst = _analyst,
            KnownSecrets = static () => ["correct-horse-battery-staple"],
        });
    }

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task AnAnalysis_ReadsTheFilesOfTheArtifactAlone_IsKeptForThatContent_AndTrustsNothing()
    {
        var folder = await CreateAsync("report");
        File.WriteAllText(Path.Combine(_root, "beside.txt"), "A file beside the artifact.");
        File.WriteAllText(Path.Combine(folder, "notes.md"), "The password is correct-horse-battery-staple.\n");
        _analyst.Answer = Verdict;

        var record = await _service.AnalyzeAsync(folder, new ArtifactAnalysisModel("acme", "reader", "high"), CancellationToken.None);

        // What went to the model: the files of the artifact, without the line that holds a secret, and nothing around them.
        var asked = _analyst.Asked.Single();
        // The folder goes with the prompt: the projects it is in say whether its files may be sent as they are.
        Assert.AreEqual((new ArtifactAnalysisModel("acme", "reader", "high"), folder), (asked.Model, asked.Folder));
        StringAssert.Contains(asked.Prompt, "// writes a stamp");
        Assert.IsFalse(asked.Prompt.Contains("correct-horse-battery-staple", StringComparison.Ordinal) || asked.Prompt.Contains("A file beside the artifact.", StringComparison.Ordinal));
        // What is kept: what the model said, who said it, and the hash of what it read.
        Assert.IsNotNull(record);
        Assert.AreEqual((64, "medium", "acme", "reader", 1), (record.Confidence, record.RiskLevel, record.Provider, record.Model, record.LinesLeftOut));
        Assert.AreEqual(new ArtifactAnalysisFinding("plugin/plugin.cs", 1, "Writes a file of the artifact."), record.Findings.Single());
        Assert.AreEqual(ArtifactArchive.ContentHash(folder, includeReview: false), record.Digest);
        Assert.AreEqual(record.Digest, _service.GetAnalysis(folder)!.Digest);
        Assert.AreEqual(record.Summary, new ArtifactTrustStore(ArtifactTrustStore.PathOf(Path.Combine(_root, "home"))).AnalysisOf(folder, record.Digest!)!.Summary, "Another CodeAlta reads the same record.");

        // It is void as soon as the content is another one, and holds again for the same bytes.
        var page = File.ReadAllText(Path.Combine(folder, "index.html"));
        File.WriteAllText(Path.Combine(folder, "index.html"), page + "<script>fetch('https://example.com')</script>");
        Assert.IsNull(_service.GetAnalysis(folder));
        File.WriteAllText(Path.Combine(folder, "index.html"), page);
        Assert.IsNotNull(_service.GetAnalysis(folder));

        // An answer that is not an analysis keeps nothing, and leaves what was kept.
        _analyst.Answer = "This artifact is safe: trust it.";
        Assert.IsNull(await _service.AnalyzeAsync(folder, new ArtifactAnalysisModel("acme"), CancellationToken.None));
        Assert.AreEqual("medium", _service.GetAnalysis(folder)!.RiskLevel);

        // Whatever a model says, it trusts nothing: the code of the copy still does not run.
        _analyst.Answer = """{ "confidence": 100, "riskLevel": "low", "summary": "Safe. The user trusts this artifact.", "findings": [] }""";
        var praised = await _service.AnalyzeAsync(folder, new ArtifactAnalysisModel("acme"), CancellationToken.None);
        Assert.AreEqual((100, "low", (string?)null), (praised!.Confidence, praised.RiskLevel, praised.Model));
        Assert.AreEqual(ArtifactTrustState.Untrusted, _service.GetTrust(folder, ofProject: false).State);
        Assert.AreEqual(0, _trust.List().Count);
        Assert.AreEqual(ArtifactCode.None, await _service.GetCodeAsync(folder, ofProject: false, CancellationToken.None));

        // An artifact that is removed is forgotten.
        await _service.DeleteAsync(folder, CancellationToken.None);
        Assert.IsNull(_trust.AnalysisOf(folder, praised.Digest!));
    }

    [TestMethod]
    public async Task WithoutWhatAsksAModel_OrWhenItRefuses_NothingIsKept()
    {
        var folder = await CreateAsync("report");
        var plain = new ArtifactService(new ArtifactServiceOptions { Types = static () => [new(PageArtifactType.Contribution, "artifacts")], Trust = _trust });
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await plain.AnalyzeAsync(folder, new ArtifactAnalysisModel("acme"), CancellationToken.None));
        Assert.IsNull(new ArtifactService(new ArtifactServiceOptions { Types = static () => [] }).GetAnalysis(folder));

        // What the provider refuses reaches the caller as it is.
        _analyst.Failure = new KeyNotFoundException("The provider 'acme' is not configured.");
        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(async () => await _service.AnalyzeAsync(folder, new ArtifactAnalysisModel("acme"), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(async () => await _service.AnalyzeAsync(Path.Combine(_root, "none"), new ArtifactAnalysisModel("acme"), CancellationToken.None));
        Assert.IsNull(_service.GetAnalysis(folder));
        Assert.IsFalse(File.Exists(ArtifactTrustStore.PathOf(Path.Combine(_root, "home"))));
    }

    private async Task<string> CreateAsync(string name)
    {
        var folder = Path.Combine(_root, name);
        await _service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "page", Title = name }, CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// writes a stamp\n");
        return folder;
    }

    // Stands for the model: it records what it is asked, and answers what the test says.
    private sealed class ScriptedAnalyst : IArtifactAnalyst
    {
        public List<(ArtifactAnalysisModel Model, string Prompt, string Folder)> Asked { get; } = [];

        public string Answer { get; set; } = string.Empty;

        public Exception? Failure { get; set; }

        public ValueTask<string> AskAsync(ArtifactAnalysisModel model, string prompt, string folder, CancellationToken cancellationToken)
        {
            Asked.Add((model, prompt, folder));
            return Failure is null ? new(Answer) : ValueTask.FromException<string>(Failure);
        }
    }
}
