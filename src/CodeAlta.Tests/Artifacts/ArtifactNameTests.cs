using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactNameTests
{
    [TestMethod]
    [DataRow("Q4 Metrics", "q4-metrics")]
    [DataRow("  Résumé d'été — 2026!  ", "resume-d-ete-2026")]
    [DataRow("API_latency.v2", "api-latency-v2")]
    [DataRow("../../etc/passwd", "etc-passwd")]
    [DataRow("CON", "artifact-con")]
    [DataRow("Lpt1", "artifact-lpt1")]
    [DataRow("设计系统", "artifact")]
    [DataRow("", "artifact")]
    [DataRow(null, "artifact")]
    public void ATitle_GivesANameEverySystemAccepts(string? title, string name)
    {
        Assert.AreEqual(name, ArtifactName.FromTitle(title));
        Assert.IsTrue(ArtifactName.IsValid(ArtifactName.FromTitle(title)));
        Assert.IsTrue(ArtifactPath.IsSafe(ArtifactName.FromTitle(title) + "/artifact.json"), "A name is a folder on every system.");
    }

    [TestMethod]
    public void ANameIsShort_AndNeverEndsWithAHyphen()
    {
        var name = ArtifactName.FromTitle(new string('a', 63) + " " + new string('b', 40));

        Assert.AreEqual(new string('a', 63), name);
        foreach (var invalid in new[] { "", "-a", "a-", "a--b", "A", "a b", "a.b", "a/b", "con", "nul", "com1", new string('a', 65), null })
            Assert.IsFalse(ArtifactName.IsValid(invalid), invalid);
    }

    [TestMethod]
    public void TheZipOfAnArtifact_IsNamedAfterIt()
    {
        Assert.AreEqual("q4-metrics.alta-artifact.zip", ArtifactName.ToZipFileName("q4-metrics"));
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactName.ToZipFileName("Q4 Metrics"));

        Assert.IsTrue(ArtifactName.TryFromZipFileName("/downloads/Q4 Metrics (1).ALTA-ARTIFACT.ZIP", out var name));
        Assert.AreEqual("q4-metrics-1", name);
        Assert.IsFalse(ArtifactName.TryFromZipFileName("q4-metrics.zip", out _));
        Assert.IsFalse(ArtifactName.TryFromZipFileName(".alta-artifact.zip", out _));
        Assert.IsFalse(ArtifactName.TryFromZipFileName(null, out _));
    }
}
