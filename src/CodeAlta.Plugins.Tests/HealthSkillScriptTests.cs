using System.Diagnostics;
using System.Text.Json.Nodes;

namespace CodeAlta.Plugins.Tests;

/// <summary>
/// The report script of the built-in skill <c>improve-codebase-health</c>: it builds the example of the skill, and
/// refuses a report that breaks the contract. It is here, with the plugin builds, because it compiles a C# file with the
/// SDK as they do.
/// </summary>
[TestClass]
public sealed class HealthSkillScriptTests
{
    private static readonly string SkillRoot = Path.Combine(PluginTestPaths.SourceRoot, "CodeAlta.Catalog", "BuiltinSkills", "improve-codebase-health");

    [TestMethod]
    public async Task TheReportScript_BuildsTheExample_AndRefusesABrokenReport()
    {
        using var temp = new TestTempDirectory();
        // A copy outside the repository, as an installed skill is: the build files of the repository do not apply to it.
        var skill = Path.Combine(temp.Path, "skill");
        foreach (var file in Directory.EnumerateFiles(SkillRoot, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(skill, Path.GetRelativePath(SkillRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }

        var scripts = Path.Combine(skill, "scripts");
        var example = File.ReadAllText(Path.Combine(SkillRoot, "assets", "example", "report.json"));
        var reportPath = Path.Combine(temp.Path, "report.json");
        File.WriteAllText(reportPath, example);

        var built = await RunScriptAsync(scripts, "build_report.cs", temp.Path);

        Assert.AreEqual(0, built.ExitCode, built.Output);
        var html = File.ReadAllText(Path.Combine(temp.Path, "index.html"));
        Assert.IsFalse(html.Contains("__REPORT_DATA__", StringComparison.Ordinal), "The data replaces the marker of the template.");
        StringAssert.Contains(html, "Health review of Parcel");
        StringAssert.Contains(File.ReadAllText(Path.Combine(temp.Path, "report.md")), "#### F01 ");

        // A speculative finding in the order of work is one of the rules the script holds a report to.
        var broken = JsonNode.Parse(example)!;
        broken["roadmap"]![0]!["items"]!.AsArray().Add(new JsonObject { ["finding"] = "F06" });
        File.WriteAllText(reportPath, broken.ToJsonString());

        var refused = await RunScriptAsync(scripts, "build_report.cs", temp.Path, "--check");

        Assert.AreEqual(1, refused.ExitCode, refused.Output);
        StringAssert.Contains(refused.Output, "F06 is speculative");

        // A review that keeps no finding is a valid report.
        var empty = JsonNode.Parse(example)!.AsObject();
        empty["findings"] = new JsonArray();
        empty.Remove("themes");
        empty.Remove("roadmap");
        File.WriteAllText(reportPath, empty.ToJsonString());

        var nothingKept = await RunScriptAsync(scripts, "build_report.cs", temp.Path, "--check");

        Assert.AreEqual(0, nothingKept.ExitCode, nothingKept.Output);
    }

    private static async Task<(int ExitCode, string Output)> RunScriptAsync(string folder, string script, params string[] arguments)
    {
        // Run the script as managed code without restoring a native compiler just to publish it.
        var info = new ProcessStartInfo("dotnet", ["run", "-p:PublishAot=false", script, "--", .. arguments])
        {
            // As the skill says: from the folder of the scripts, so that no global.json of a reviewed project applies.
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            InheritedHandles = [],
        };
        PluginBuildService.RemoveInheritedSdk(info.Environment);
        // A build node that stayed for the next build would keep the pipes of this one open.
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var process = Process.Start(info)!;
        // The first run compiles the script: a deadline for a machine under load, not a wait.
        using var deadline = new CancellationTokenSource(TestTime.Seconds(300));
        try
        {
            (string output, string error) = await process.ReadAllTextAsync(deadline.Token);
            ProcessExitStatus status = await process.WaitForExitStatusAsync(deadline.Token);
            return (status.ExitCode, output + error);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitStatusAsync();
            Assert.Fail($"`dotnet run {script}` did not end within five minutes.");
            throw;
        }
    }
}
