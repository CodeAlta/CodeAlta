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
        // A value that starts as an option (also after spaces), holds a line break or is too long refuses the whole
        // call: it never widens what is listed, and the command is never given part of it.
        foreach (var bad in new ArtifactCatalogCall[]
        {
            new() { ProjectId = "--all" }, new() { ProjectId = "contoso", Type = "-x" }, new() { Label = "a\nb" }, new() { Query = new string('q', 1025) }, new() { Query = "  --all" },
        })
        {
            Assert.AreEqual(0, ArtifactsPlugin.ListArguments(bad).Count);
        }

        Assert.AreEqual(0, ArtifactsPlugin.TypesArguments(new() { ProjectId = " -x" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.OpenArguments(new() { Folder = "--browser" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.OpenArguments(new()).Count);
        // An artifact is created with a name, a type and a project, or not at all.
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "page" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "--scratch", Type = "page", ProjectId = "contoso" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "page", ProjectId = "contoso", Title = "--path=/etc" }).Count);
        CollectionAssert.AreEqual(new[] { "project", "list", "--detailed", "--all" }, ArtifactsPlugin.ProjectsArguments.ToArray());
        // A name and a type are those the host takes, and the folder to open is a full path.
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "Q4 metrics", Type = "page", ProjectId = "contoso" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "nul", Type = "page", ProjectId = "contoso" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.CreateArguments(new() { Name = "q4", Type = "Page!", ProjectId = "contoso" }).Count);
        Assert.AreEqual(0, ArtifactsPlugin.OpenArguments(new() { Folder = "artifacts/q4" }).Count);
    }

    [TestMethod]
    public void ATabOfTheCatalog_CreatesOnlyInAProjectItListed_AndOpensOnlyAnArtifactItListedOrMade()
    {
        var listed = new ArtifactsPlugin.CatalogListed();
        Assert.IsFalse(listed.HoldsProject("contoso") || listed.HoldsArtifact("/code/contoso/artifacts/q4"));

        // The projects as `alta project list --detailed` writes them: one of its own, not archived, holds a new artifact.
        listed.Projects(new(0, string.Join('\n',
            """{"type":"alta.result","exitCode":0}""",
            """{"type":"alta.project.item","projectId":"contoso","projectPath":"/code/contoso","archived":false}""",
            """{"type":"alta.project.item","projectId":"old","projectPath":"/code/old","archived":true}""",
            """{"type":"alta.project.item","projectId":"billing","projectPath":"/code/contoso/services/billing","parentId":"contoso","archived":false}""",
            "not json", """{"type":"alta.project.refs","projects":[{"slug":"fabrikam"}]}""")));
        Assert.IsTrue(listed.HoldsProject("contoso") && listed.HoldsProject(" contoso "));
        Assert.IsFalse(listed.HoldsProject("old") || listed.HoldsProject("billing") || listed.HoldsProject("fabrikam") || listed.HoldsProject(null));

        listed.Artifacts(new(0, """{"type":"alta.artifact.item","path":"/code/contoso/artifacts/q4"}""" + "\n" + """{"type":"alta.artifact.summary","path":"/elsewhere"}"""));
        listed.Artifacts(new(0, """{"type":"alta.artifact.created","path":"/code/contoso/artifacts/new"}"""));
        Assert.IsTrue(listed.HoldsArtifact("/code/contoso/artifacts/q4") && listed.HoldsArtifact("/code/contoso/artifacts/new"));
        Assert.IsFalse(listed.HoldsArtifact("/elsewhere") || listed.HoldsArtifact("/code/contoso") || listed.HoldsArtifact(null));
        // The projects listed again take the place of those before.
        listed.Projects(new(0, """{"type":"alta.project.item","projectId":"fabrikam","archived":false}"""));
        Assert.IsTrue(listed.HoldsProject("fabrikam") && !listed.HoldsProject("contoso"));
    }
}
