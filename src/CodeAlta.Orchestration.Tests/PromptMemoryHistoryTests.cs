using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog.Memory;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Memory;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class PromptMemoryHistoryTests
{
    [TestMethod]
    public void ReadNote_ReadsTheModeAndCountsTheRecalledMemories_AsTheHostWritesThem()
    {
        var recalled = new[] { Record("feedback-seed-minimal-a1b2", "Staging DB reset"), Record("project-release-train-c3d4", "Release train") };
        var input = new AgentInput(
        [
            new AgentInputItem.Text("Reset the staging database."),
            new AgentInputItem.HostContext("review", "Memory mode: off"),
            new AgentInputItem.HostContext(PromptMemoryHistory.ModeKind, MemoryPromptHelper.BuildModeChangeNote(MemoryMode.ReadOnly)),
            new AgentInputItem.HostContext(PromptMemoryHistory.RecallKind, MemoryPromptHelper.BuildAutoRecallNote(recalled)!),
        ]);
        using var details = JsonDocument.Parse(input.ToJson());

        var note = PromptMemoryHistory.ReadNote(details.RootElement);

        Assert.IsNotNull(note);
        Assert.AreEqual("read_only", note.Mode);
        Assert.AreEqual(2, note.Recalled);

        // Legacy persisted recall notes carrying inline (scope/type) tags continue to be counted too.
        var legacyInput = new AgentInput([new AgentInputItem.HostContext(PromptMemoryHistory.RecallKind,
            "<codealta-context>Recalled relevant memories:\n- `legacy-1` (project/feedback) — Old note: Body\n</codealta-context>")]);
        using var legacyDetails = JsonDocument.Parse(legacyInput.ToJson());
        Assert.AreEqual(new PromptMemoryNote(null, 1), PromptMemoryHistory.ReadNote(legacyDetails.RootElement));
    }

    [TestMethod]
    public void ReadNote_ReadsEachMode()
    {
        foreach (var (mode, name) in new[] { (MemoryMode.Off, "off"), (MemoryMode.ReadOnly, "read_only"), (MemoryMode.ReadWrite, "read_write") })
        {
            var input = new AgentInput([new AgentInputItem.HostContext(PromptMemoryHistory.ModeKind, MemoryPromptHelper.BuildModeChangeNote(mode, "only"))]);
            using var details = JsonDocument.Parse(input.ToJson());
            Assert.AreEqual(new PromptMemoryNote(name, 0), PromptMemoryHistory.ReadNote(details.RootElement));
        }
    }

    [TestMethod]
    public void ReadNote_FindsNothingInOtherDetails()
    {
        Assert.IsNull(PromptMemoryHistory.ReadNote(null));
        using var text = JsonDocument.Parse(AgentInput.Text("Memory mode: off").ToJson());
        Assert.IsNull(PromptMemoryHistory.ReadNote(text.RootElement));
        using var array = JsonDocument.Parse("[1, 2]");
        Assert.IsNull(PromptMemoryHistory.ReadNote(array.RootElement));
        // A note of the kind that says nothing the page shows.
        var unknown = new AgentInput([new AgentInputItem.HostContext(PromptMemoryHistory.ModeKind, "Something else."), new AgentInputItem.HostContext(PromptMemoryHistory.RecallKind, "No list.")]);
        using var details = JsonDocument.Parse(unknown.ToJson());
        Assert.IsNull(PromptMemoryHistory.ReadNote(details.RootElement));
    }

    private static MemoryRecord Record(string id, string name) => new(
        id, MemoryScope.Project, "key", MemoryBucket.Active, MemoryType.Feedback, MemoryOrigin.User, name, "Description", "Body with a\n- `nested` (line)",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "rev", "path", []);
}
