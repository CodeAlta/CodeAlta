using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>What the sessions of a host showed, kept for the people who follow them from another computer.</summary>
[TestClass]
public sealed class SessionPreviewsTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "codealta-previews");

    [TestMethod]
    public void ASessionKeepsWhatItShowed_TheLastFirst_AndTheSamePreviewWhenItShowsItAgain()
    {
        var previews = new SessionPreviews();

        var report = previews.Show("s1", Path.Combine(Folder, "report"), null, "Report");
        var page = previews.Show("s1", Folder, "home.html", "home.html");
        var other = previews.Show("s2", Path.Combine(Folder, "report"), null, "Report");

        Assert.AreEqual(32, report.Id.Length);
        Assert.AreEqual(3, new[] { report.Id, page.Id, other.Id }.Distinct().Count(), "a preview is one session's");
        CollectionAssert.AreEqual(new[] { page.Id, report.Id }, previews.Of("s1").Select(static preview => preview.Id).ToArray());
        // Shown again, it is the same preview, now the last one, under the name it has now.
        var again = previews.Show("s1", Path.Combine(Folder, "report"), null, "Q4 report");
        Assert.AreEqual((report.Id, "Q4 report"), (again.Id, previews.Find(report.Id)!.Title));
        CollectionAssert.AreEqual(new[] { report.Id, page.Id }, previews.Of("s1").Select(static preview => preview.Id).ToArray());
        // The same folder as a plain document is another preview than as an artifact.
        Assert.AreNotEqual(report.Id, previews.Show("s1", Path.Combine(Folder, "report"), "index.html", "index.html").Id);
        Assert.IsNull(previews.Find("none"));
        Assert.IsNull(previews.Find(null));
    }

    [TestMethod]
    public void AReplacementJobAtTheSameAddressGetsANewPreview()
    {
        var previews = new SessionPreviews();
        var app = new SessionWebApp("http", "localhost", 5173, "/", "job-1");
        var first = previews.ShowWebApp("s1", app, "Page");
        var replacement = previews.ShowWebApp("s1", app with { JobId = "job-2" }, "Another page");
        Assert.AreNotEqual(first.Id, replacement.Id);
        Assert.IsNull(previews.Find(first.Id));
        Assert.AreEqual(replacement, previews.Of("s1").Single());
    }

    [TestMethod]
    public void ASessionKeepsItsLastPreviewsOnly_AndNoneOnceItIsDeleted()
    {
        var previews = new SessionPreviews();
        var first = previews.Show("s1", Path.Combine(Folder, "0"), null, "0");
        for (var index = 1; index <= SessionPreviews.MaximumPerSession; index++) previews.Show("s1", Path.Combine(Folder, index.ToString(System.Globalization.CultureInfo.InvariantCulture)), null, "n");
        var kept = previews.Show("s2", Folder, null, "kept");

        Assert.AreEqual(SessionPreviews.MaximumPerSession, previews.Of("s1").Count);
        Assert.IsNull(previews.Find(first.Id), "the oldest went first");

        previews.Forget("s1");
        Assert.AreEqual(0, previews.Of("s1").Count);
        Assert.IsNotNull(previews.Find(kept.Id));
    }
}
