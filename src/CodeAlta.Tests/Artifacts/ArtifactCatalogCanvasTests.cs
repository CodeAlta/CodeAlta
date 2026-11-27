using CodeAlta.Plugin.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The catalog of artifacts: the commands its canvas runs for the person.</summary>
[TestClass]
public sealed class ArtifactCatalogCanvasTests
{
    [TestMethod]
    public void TheCatalog_RunsTheCommandsAnAgentRuns_WithWhatTheCanvasGives()
    {
        CollectionAssert.AreEqual(new[] { "artifact", "types" }, ArtifactsPlugin.TypesArguments(new()).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "types", "--project", "contoso" }, ArtifactsPlugin.TypesArguments(new() { ProjectId = "contoso" }).ToArray());

        // The artifacts of one project, or of all of them; a search and a type narrow either.
        CollectionAssert.AreEqual(new[] { "artifact", "list", "--all" }, ArtifactsPlugin.ListArguments(new()).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "list", "--project", "contoso", "--type", "page", "--label", "finance", "--query", "quarter metrics" },
            ArtifactsPlugin.ListArguments(new() { ProjectId = "contoso", Type = "page", Label = "finance", Query = " quarter metrics " }).ToArray());

        CollectionAssert.AreEqual(new[] { "artifact", "create", "q4-metrics", "--type", "page", "--project", "contoso", "--title", "Q4 metrics", "--description", "Numbers." },
            ArtifactsPlugin.CreateArguments(new() { Name = "q4-metrics", Type = "page", ProjectId = "contoso", Title = "Q4 metrics", Description = "Numbers." }).ToArray());
        CollectionAssert.AreEqual(new[] { "artifact", "open", "/code/contoso/artifacts/q4-metrics" }, ArtifactsPlugin.OpenArguments(new() { Folder = "/code/contoso/artifacts/q4-metrics" }).ToArray());
    }

    [TestMethod]
    public void WhatTheCanvasGives_IsNeverReadAsAnOption_AndACallThatNamesNothingRunsNothing()
    {
        // A value that starts as an option, holds a line break or is too long is left out: the command is not given it.
        CollectionAssert.AreEqual(new[] { "artifact", "list", "--all" },
            ArtifactsPlugin.ListArguments(new() { ProjectId = "--all", Type = "-x", Label = "a\nb", Query = new string('q', 1025) }).ToArray());
        Assert.AreEqual(0, ArtifactsPlugin.OpenArguments(new() { Folder = "--browser" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.OpenArguments(new()).Count);
        // An artifact is created with a name, a type and a project, or not at all.
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "page" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "--scratch", Type = "page", ProjectId = "contoso" }).Count);
        CollectionAssert.AreEqual(new[] { "artifact", "create", "q4", "--type", "page", "--project", "contoso" },
            ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "page", ProjectId = "contoso", Title = "--path=/etc" }).ToArray());
    }
}
