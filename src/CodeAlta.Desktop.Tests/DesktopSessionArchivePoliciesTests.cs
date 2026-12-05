using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

/// <summary>The archive policies as the desktop applies them: what a pass did is written to the log.</summary>
[TestClass]
public sealed class DesktopSessionArchivePoliciesTests
{
    [TestMethod]
    public async Task APassSkippedBecauseNothingSaidWhatItKeeps_WritesWhyToTheLog()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-archive-policies-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "config.toml"), "[[sessions.archive_policies]]\nlabels = [\"audit\"]\nolder_than_days = 7\n");
        try
        {
            await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                GlobalRoot = root, StateRoot = root, CurrentProjectPath = root,
                DiscoveryScope = new(root, root), BuiltInSkillRoot = Path.Combine(root, "empty-skills"),
                StartPlugins = false, PluginSafeMode = true, IsHeadless = true,
            });
            // No window and no bookmarks ever say what they keep: the pass keeps every session, and says so.
            var protection = new SessionRetentionProtection();
            var service = new SessionArchivePolicyService(host.RuntimeService, new CodeAltaConfigStore(host.CatalogOptions), host.SpaceCatalog, protection);
            var logged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (new DesktopSessionArchivePolicies(service, protection, TimeSpan.Zero, DesktopSessionArchivePolicies.Interval, line => logged.TrySetResult(line)))
            {
                Assert.AreEqual("Archive policies: skipped (the windows and the bookmarks have not said what they keep), 0 archived, 0 kept.",
                    await logged.Task.WithinAsync(TestTime.Seconds(30)));
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
