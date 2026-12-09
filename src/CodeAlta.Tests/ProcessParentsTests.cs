using System.Diagnostics;
using CodeAlta.Core.Processes;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ProcessParentsTests
{
    [TestMethod]
    public void TheParentOfAProcessThisOneStarted_IsThisOne()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c ping -n 30 127.0.0.1 > nul")
            : new ProcessStartInfo("/bin/sleep", ["30"]);
        start.CreateNoWindow = true;
        start.InheritedHandles = [];
        using var child = Process.Start(start)!;
        try
        {
            Assert.AreEqual(Environment.ProcessId, ProcessParents.Of(child.Id));
            Assert.AreEqual(Environment.ProcessId, ProcessParents.Ancestors(child.Id)[0]);
            // The parents of this process are those of its child too, one further.
            CollectionAssert.AreEqual(ProcessParents.Ancestors(Environment.ProcessId).ToArray(), ProcessParents.Ancestors(child.Id).Skip(1).ToArray());
        }
        finally
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExitStatus();
        }

        Assert.IsNull(ProcessParents.Of(0));
        Assert.IsNull(ProcessParents.Of(-5));
    }

    [TestMethod]
    public void TheParents_StopAtOneThatStartedAfterItsChild_AndAtALoop()
    {
        var day = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        // 40 is the shell of 50, which started 60; 30 took the id of the parent of 40, which ended: it started later.
        var parents = new Dictionary<int, int> { [60] = 50, [50] = 40, [40] = 30, [30] = 1 };
        var starts = new Dictionary<int, DateTime> { [60] = day.AddMinutes(3), [50] = day.AddMinutes(2), [40] = day.AddMinutes(1), [30] = day.AddMinutes(9), [1] = day.AddDays(-1) };
        int? ParentOf(int id) => parents.TryGetValue(id, out var parent) ? parent : null;
        DateTime? StartOf(int id) => starts.TryGetValue(id, out var start) ? start : null;

        CollectionAssert.AreEqual(new[] { 50, 40 }, ProcessParents.Ancestors(60, 32, ParentOf, StartOf).ToArray());
        CollectionAssert.AreEqual(new[] { 50 }, ProcessParents.Ancestors(60, 1, ParentOf, StartOf).ToArray(), "no more than asked");
        // An unknown start cannot establish that the parent ID still identifies the original process.
        starts.Remove(30);
        CollectionAssert.AreEqual(new[] { 50, 40 }, ProcessParents.Ancestors(60, 32, ParentOf, StartOf).ToArray());
        // Parents that lead back to a process end there.
        starts[30] = day;
        parents[1] = 50;
        CollectionAssert.AreEqual(new[] { 50, 40, 30, 1 }, ProcessParents.Ancestors(60, 32, ParentOf, StartOf).ToArray());
    }

    [TestMethod]
    public void TheParentOfAStatLineOfLinux_IsReadAfterAName_WithSpacesAndParentheses()
    {
        Assert.AreEqual(77, ProcessParents.ParseStat("1234 (node) S 77 1234 1234 0 -1 4194304 100 0"));
        Assert.AreEqual(4321, ProcessParents.ParseStat("99 (my (odd) name) 1) R 4321 99 99 0"));
        Assert.IsNull(ProcessParents.ParseStat("99 no name"));
        Assert.IsNull(ProcessParents.ParseStat("99 (cut) S"));
    }
}
