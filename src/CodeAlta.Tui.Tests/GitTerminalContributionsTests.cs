using CodeAlta.Plugin.Git;

namespace CodeAlta.Tests;

[TestClass]
public sealed class GitTerminalContributionsTests
{
    [TestMethod]
    public void PluginContributesPromptEditorAttachment()
    {
        var contribution = new GitPlugin(GitTerminalContributions.CreatePromptEditorContributions).GetPromptEditorContributions().Single();

        Assert.AreEqual("Git issue prompt picker", contribution.Name);
        Assert.AreEqual("[#] to reference an issue", contribution.PlaceholderText);
        Assert.IsNotNull(contribution.Attach);
    }

    [TestMethod]
    public void TerminalFactory_PreservesContributionMetadataWithoutAttachment()
    {
        var plugin = new GitPlugin(GitTerminalContributions.CreatePromptEditorContributions);
        var contribution = plugin.GetPromptEditorContributions().Single();
        Assert.AreEqual("Git issue prompt picker", contribution.Name);
        Assert.AreEqual("[#] to reference an issue", contribution.PlaceholderText);
        Assert.AreEqual(0, contribution.Order);
        Assert.IsNotNull(contribution.Attach);
    }
}
