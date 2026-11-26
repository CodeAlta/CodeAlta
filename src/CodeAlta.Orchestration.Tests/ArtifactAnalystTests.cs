using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Artifacts;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Orchestration.Tests;

/// <summary>The request a safety analysis of an artifact sends to a model, with the providers of a real host.</summary>
[TestClass]
public sealed class ArtifactAnalystTests
{
    private const string Verdict = """{ "confidence": 80, "riskLevel": "low", "summary": "A page.", "findings": [] }""";

    [TestMethod]
    public async Task AnAnalysis_IsOneRequestWithoutToolOrSession_ThatHoldsTheFilesOfTheArtifactAndNothingOfTheProject()
    {
        await using var root = new HeadlessTestRoot();
        File.WriteAllText(Path.Combine(root.ProjectRoot, "AGENTS.md"), "INSTRUCTIONS-OF-THE-PROJECT");
        File.WriteAllText(Path.Combine(root.ProjectRoot, "notes.txt"), "A-FILE-BESIDE-THE-ARTIFACT");
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider);
        var folder = Artifact(root.ProjectRoot);
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply(Verdict));

        var record = await host.Artifacts.AnalyzeAsync(folder, new ArtifactAnalysisModel(provider.ProviderId.Value, null, "high"), root.ProjectRoot, CancellationToken.None);

        Assert.IsNotNull(record);
        Assert.AreEqual((80, "low", provider.ProviderId.Value), (record.Confidence, record.RiskLevel, record.Provider));
        // One request, of no session, without any tool.
        var request = provider.Requests.Single();
        Assert.AreEqual(0, request.Tools.Count);
        Assert.IsTrue(request.IsStandalone);
        StringAssert.StartsWith(request.SessionId, "artifact-analysis:");
        Assert.AreEqual((provider.Model, AgentReasoningEffort.High), (request.ModelId, request.ReasoningEffort));
        // What the model is told is what an analysis says, and the files of the artifact: no instruction of the project
        // or of the user, and no file beside the artifact.
        Assert.AreEqual(ArtifactAnalyst.SystemMessage, request.SystemMessage);
        var prompt = ((AgentMessagePart.Text)request.Conversation.Single().Parts.Single()).Value;
        StringAssert.Contains(prompt, "var stamp = 1;");
        Assert.IsFalse(prompt.Contains("INSTRUCTIONS-OF-THE-PROJECT", StringComparison.Ordinal) || prompt.Contains("A-FILE-BESIDE-THE-ARTIFACT", StringComparison.Ordinal));
        // A provider that needs a folder runs in one that is not the project, and holds nothing.
        var runsIn = Path.GetFullPath(request.WorkingDirectory!);
        Assert.IsFalse(runsIn.StartsWith(Path.GetFullPath(root.ProjectRoot), StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(0, Directory.GetFileSystemEntries(runsIn).Length);
        // And what it answers trusts nothing.
        Assert.AreEqual(ArtifactTrustState.Untrusted, host.Artifacts.GetTrust(folder, ofProject: false).State);
        Assert.AreEqual(0, host.ArtifactTrust.List().Count);

        // A number is not the name of an effort, and an unknown provider is not asked.
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await host.Artifacts.AnalyzeAsync(folder, new ArtifactAnalysisModel(provider.ProviderId.Value, null, "3"), null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(async () => await host.Artifacts.AnalyzeAsync(folder, new ArtifactAnalysisModel("nobody"), null, CancellationToken.None));
        Assert.AreEqual(1, provider.Requests.Count);
    }

    [TestMethod]
    public async Task TheFilesOfAProjectThatSendsNothingAsItIs_AreNotSentForAnAnalysis()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider);
        var folder = Artifact(root.ProjectRoot);
        var model = new ArtifactAnalysisModel(provider.ProviderId.Value);
        Directory.CreateDirectory(Path.Combine(root.ProjectRoot, ".alta"));

        // Pseudonymized: its sessions send through a boundary, and an analysis would send its files as they are.
        File.WriteAllText(Path.Combine(root.ProjectRoot, ".alta", "config.toml"), "[privacy]\npseudonymize = true\n");
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await host.Artifacts.AnalyzeAsync(folder, model, root.ProjectRoot, CancellationToken.None));
        // A configuration that cannot be read does not say that the project sends as it is.
        File.WriteAllText(Path.Combine(root.ProjectRoot, ".alta", "config.toml"), "[privacy\n");
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await host.Artifacts.AnalyzeAsync(folder, model, root.ProjectRoot, CancellationToken.None));

        Assert.AreEqual(0, provider.Requests.Count);
        Assert.IsNull(host.Artifacts.GetAnalysis(folder));
    }

    // A copy that came from outside, with code: what an analysis is for.
    private static string Artifact(string projectRoot)
    {
        var folder = Path.Combine(projectRoot, ".alta", "artifacts", "report");
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        File.WriteAllText(Path.Combine(folder, "artifact.json"), """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "card": { "title": "Report" } }""");
        File.WriteAllText(Path.Combine(folder, "index.html"), "<h1>Report</h1>\n");
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "var stamp = 1;\n");
        return folder;
    }
}
