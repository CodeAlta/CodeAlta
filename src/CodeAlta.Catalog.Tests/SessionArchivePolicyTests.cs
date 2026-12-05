using CodeAlta.Agent;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class SessionArchivePolicyTests
{
    [TestMethod]
    public void Policies_AreReadFromTheUserFileAndFromTheFileOfAProject()
    {
        WithStore((store, root) =>
        {
            Assert.AreEqual(0, store.LoadGlobalSessionArchivePolicies().Count);
            File.WriteAllText(store.ConfigPath, """
                [[sessions.archive_policies]]
                labels = ["Audit", "pr-review", "Not a label!"]
                older_than_days = 7

                [[sessions.archive_policies]]
                automations = ["Nightly review", " nightly review "]
                keep_last = 10
                """);
            var global = store.LoadGlobalSessionArchivePolicies();
            Assert.HasCount(2, global);
            CollectionAssert.AreEqual(new[] { "audit", "pr-review" }, global[0].Labels.ToArray(), "Ids are read in lower case, each once; what is no id is left out.");
            Assert.AreEqual(TimeSpan.FromDays(7), global[0].OlderThan);
            Assert.IsNull(global[0].KeepLast);
            CollectionAssert.AreEqual(new[] { "Nightly review" }, global[1].Automations.ToArray());
            Assert.AreEqual(10, global[1].KeepLast);

            var project = Directory.CreateDirectory(Path.Combine(root, "project", ".alta")).Parent!.FullName;
            File.WriteAllText(Path.Combine(project, ".alta", "config.toml"), """
                [sessions]
                archive_policies = [{ labels = ["sre"], older_than_days = 3, keep_last = 5 }]
                """);
            var own = store.LoadProjectSessionArchivePolicies(project);
            Assert.HasCount(1, own);
            Assert.AreEqual((TimeSpan.FromDays(3), 5), (own[0].OlderThan!.Value, own[0].KeepLast!.Value));
            Assert.AreEqual(0, store.LoadProjectSessionArchivePolicies(Path.Combine(root, "missing")).Count);
        });
    }

    [TestMethod]
    public void APolicy_ThatWouldArchiveWhatNobodyChose_IsNotRead()
    {
        Assert.IsFalse(SessionArchivePolicy.TryRead(new() { OlderThanDays = 7 }, out _, out var noSessions));
        StringAssert.Contains(noSessions, "labels");
        Assert.IsFalse(SessionArchivePolicy.TryRead(new() { Labels = ["audit"] }, out _, out var noWhen));
        StringAssert.Contains(noWhen, "older_than_days");
        Assert.IsFalse(SessionArchivePolicy.TryRead(new() { Labels = ["audit"], OlderThanDays = 0 }, out _, out _));
        Assert.IsFalse(SessionArchivePolicy.TryRead(new() { Labels = ["audit"], KeepLast = 0 }, out _, out _));
        Assert.IsTrue(SessionArchivePolicy.TryRead(new() { Labels = ["audit"], KeepLast = 1 }, out var policy, out _));
        Assert.AreEqual(1, policy!.KeepLast);
        Assert.HasCount(1, SessionArchivePolicy.ReadAll([new() { Labels = ["audit"] }, null, new() { Labels = ["audit"], OlderThanDays = 1 }]));
    }

    [TestMethod]
    public void ASettingSavedFromTheWindow_KeepsThePolicies()
    {
        WithStore((store, _) =>
        {
            File.WriteAllText(store.ConfigPath, "[[sessions.archive_policies]]\nlabels = [\"audit\"]\nolder_than_days = 7\n");
            store.SaveGlobalSessionTitleMode(AgentSessionTitleMode.FirstPrompt);
            store.SaveGlobalSessionTitleMode(AgentSessionTitles.DefaultMode);
            var policies = store.LoadGlobalSessionArchivePolicies();
            Assert.HasCount(1, policies, File.ReadAllText(store.ConfigPath));
            CollectionAssert.AreEqual(new[] { "audit" }, policies[0].Labels.ToArray());
        });
    }

    [TestMethod]
    public void APolicy_IsAddedToTheUserFile_OnceOnly_AndTheRestOfTheFileStays()
    {
        WithStore((store, _) =>
        {
            File.WriteAllText(store.ConfigPath, "# Mine\n[sessions]\ntitle = \"first_prompt\"\n\n[custom]\nkeep = 'yes'\n");
            var audit = new SessionArchivePolicy(["audit", "pr-review"], [], TimeSpan.FromDays(7), null);
            var added = store.AddGlobalSessionArchivePolicy(audit);
            Assert.AreEqual(SessionArchivePolicyEdit.Ok, added.Status);
            Assert.HasCount(0, added.Before);
            Assert.HasCount(1, added.After);
            Assert.AreEqual(7, added.Changed!.OlderThanDays);

            // The same sessions at the same time, named in another order: the file has it already.
            var again = store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["pr-review", "audit"], [], TimeSpan.FromDays(7), null));
            Assert.AreEqual(SessionArchivePolicyEdit.Exists, again.Status);
            Assert.IsNull(again.Changed);
            Assert.AreEqual(SessionArchivePolicyEdit.Ok, store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy([], ["Nightly review"], null, 10)).Status);

            var policies = store.LoadGlobalSessionArchivePolicies();
            Assert.HasCount(2, policies);
            CollectionAssert.AreEqual(new[] { "audit", "pr-review" }, policies[0].Labels.ToArray());
            Assert.AreEqual(10, policies[1].KeepLast);
            var text = File.ReadAllText(store.ConfigPath);
            StringAssert.Contains(text, "# Mine");
            StringAssert.Contains(text, "keep = 'yes'");
            Assert.AreEqual(AgentSessionTitleMode.FirstPrompt, store.LoadGlobalSessionTitleMode());
        });
    }

    [TestMethod]
    public void APolicy_IsRemovedByItsPlace_OrByHowItIsWritten_AndTheLastOneLeavesNoTable()
    {
        WithStore((store, root) =>
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            Assert.HasCount(0, store.LoadProjectSessionArchivePolicyEntries(project));
            store.AddProjectSessionArchivePolicy(project, new SessionArchivePolicy(["audit"], [], TimeSpan.FromDays(7), null));
            store.AddProjectSessionArchivePolicy(project, new SessionArchivePolicy(["sre"], [], null, 5));
            store.AddProjectSessionArchivePolicy(project, new SessionArchivePolicy([], ["Nightly review"], null, 10));
            Assert.HasCount(0, store.LoadGlobalSessionArchivePolicyEntries(), "The file of a project is not the file of the user.");

            Assert.AreEqual(SessionArchivePolicyEdit.NotFound, store.RemoveProjectSessionArchivePolicy(project, 3).Status);
            Assert.AreEqual(SessionArchivePolicyEdit.NotFound, store.RemoveProjectSessionArchivePolicy(project, -1).Status);
            var second = store.RemoveProjectSessionArchivePolicy(project, 1);
            Assert.AreEqual(SessionArchivePolicyEdit.Ok, second.Status);
            CollectionAssert.AreEqual(new[] { "sre" }, second.Changed!.Labels);
            Assert.HasCount(2, second.After);

            // A list read before the removal above names the third policy at a place another one has now: the one written is removed.
            var nightly = new CodeAltaSessionArchivePolicyDocument { Automations = ["Nightly review"], KeepLast = 10 };
            var moved = store.RemoveProjectSessionArchivePolicy(project, 0, nightly);
            Assert.AreEqual(SessionArchivePolicyEdit.Ok, moved.Status);
            CollectionAssert.AreEqual(new[] { "Nightly review" }, moved.Changed!.Automations);
            Assert.AreEqual(SessionArchivePolicyEdit.NotFound, store.RemoveProjectSessionArchivePolicy(project, 0, nightly).Status, "It is gone: nothing else is removed in its place.");
            CollectionAssert.AreEqual(new[] { "audit" }, store.LoadProjectSessionArchivePolicies(project).Single().Labels.ToArray());

            Assert.AreEqual(SessionArchivePolicyEdit.Ok, store.RemoveProjectSessionArchivePolicy(project, 0).Status);
            Assert.IsFalse(File.ReadAllText(Path.Combine(project, ".alta", "config.toml")).Contains("sessions", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public void TheEntriesOfAFile_SayWhyAPolicyIsNotApplied_AndAFileHoldsNoMoreThanItsMaximum()
    {
        WithStore((store, _) =>
        {
            File.WriteAllText(store.ConfigPath, "[[sessions.archive_policies]]\nlabels = [\"audit\"]\n\n[[sessions.archive_policies]]\nlabels = [\"bug\"]\nkeep_last = 3\n");
            var entries = store.LoadGlobalSessionArchivePolicyEntries();
            Assert.HasCount(2, entries);
            Assert.IsNull(entries[0].Policy);
            StringAssert.Contains(entries[0].Problem, "older_than_days");
            Assert.AreEqual(3, entries[1].Policy!.KeepLast);
            Assert.IsNull(entries[1].Problem);

            // A policy that is not applied is removed like another one.
            Assert.AreEqual(SessionArchivePolicyEdit.Ok, store.RemoveGlobalSessionArchivePolicy(0).Status);
            for (var index = 1; index < SessionArchivePolicy.MaximumPolicies; index++)
                Assert.AreEqual(SessionArchivePolicyEdit.Ok, store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["bug"], [], TimeSpan.FromDays(index), null)).Status);
            var full = store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["bug"], [], TimeSpan.FromDays(3000), null));
            Assert.AreEqual(SessionArchivePolicyEdit.Full, full.Status);
            Assert.HasCount(SessionArchivePolicy.MaximumPolicies, store.LoadGlobalSessionArchivePolicies());
        });

        WithStore((store, _) =>
        {
            File.WriteAllText(store.ConfigPath, "[[sessions.archive_policies]\nlabels = 3\n");
            Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalSessionArchivePolicyEntries());
            Assert.ThrowsExactly<InvalidDataException>(() => store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["bug"], [], null, 1)),
                "A file that cannot be read is not written over.");
        });
    }

    [TestMethod]
    public void AChangeOfTheUserFile_IsToldWhileTheFileIsLocked_SoChangesAreToldInTheOrderTheyAreWritten()
    {
        WithStore((store, _) =>
        {
            var told = new List<string>();
            void Tell(SessionArchivePolicyEdit edit)
            {
                lock (told) told.Add($"{edit.Before.Count}>{edit.After.Count}");
            }

            Task<SessionArchivePolicyEdit>? second = null;
            store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["audit"], [], TimeSpan.FromDays(7), null), edit =>
            {
                // Another writer starts while this change is being told: it waits for the file, and is told after it.
                second = Task.Run(() => store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["bug"], [], null, 3), Tell));
                Assert.IsFalse(second.Wait(TimeSpan.FromMilliseconds(300)), "The file is still locked while its change is told."); // not a limit
                Tell(edit);
            });
            Assert.IsTrue(second!.Wait(TestTime.Seconds(30)));
            Assert.AreEqual(SessionArchivePolicyEdit.Ok, second.Result.Status);
            CollectionAssert.AreEqual(new[] { "0>1", "1>2" }, told);

            // Nothing written, nothing told.
            Assert.AreEqual(SessionArchivePolicyEdit.Exists, store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["audit"], [], TimeSpan.FromDays(7), null), Tell).Status);
            Assert.AreEqual(SessionArchivePolicyEdit.NotFound, store.RemoveGlobalSessionArchivePolicy(9, null, Tell).Status);
            Assert.HasCount(2, told);
            Assert.AreEqual(SessionArchivePolicyEdit.Ok, store.RemoveGlobalSessionArchivePolicy(0, null, Tell).Status);
            CollectionAssert.AreEqual(new[] { "0>1", "1>2", "2>1" }, told);
        });
    }

    [TestMethod]
    public void TheFileOfAProjectWhoseFolderHoldsTheProfile_IsTheFileOfTheUser()
    {
        WithStore((store, root) =>
        {
            // The profile is the `.alta` folder of this project, as it is for a project that is the home folder.
            var home = Path.GetDirectoryName(Path.GetDirectoryName(store.ConfigPath)!)!;
            var global = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(home, ".alta")).FullName });
            Assert.IsTrue(global.IsGlobalConfigOfProject(home));
            Assert.IsTrue(global.IsGlobalConfigOfProject(home + Path.DirectorySeparatorChar));
            Assert.IsFalse(global.IsGlobalConfigOfProject(Path.Combine(root, "project")));

            global.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["audit"], [], TimeSpan.FromDays(7), null));
            Assert.HasCount(1, global.LoadProjectSessionArchivePolicyEntries(home), "What the file writes is listed whichever way it is named.");
            Assert.HasCount(0, global.LoadProjectSessionArchivePolicies(home), "Its policies are applied once, as those of the user.");
            Assert.HasCount(1, global.LoadGlobalSessionArchivePolicies());
        });
    }

    [TestMethod]
    public void AStoreThatIgnoresTheFileOfTheUser_NeitherListsNorChangesItsPolicies()
    {
        WithStore((store, root) =>
        {
            store.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["audit"], [], TimeSpan.FromDays(7), null));
            var text = File.ReadAllText(store.ConfigPath);
            var ignoring = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.GetDirectoryName(store.ConfigPath)!, Config = new CodeAltaConfigOptions { IgnoreUserConfig = true } });
            Assert.HasCount(0, ignoring.LoadGlobalSessionArchivePolicyEntries());
            Assert.ThrowsExactly<InvalidOperationException>(() => ignoring.AddGlobalSessionArchivePolicy(new SessionArchivePolicy(["bug"], [], null, 3)));
            Assert.ThrowsExactly<InvalidOperationException>(() => ignoring.RemoveGlobalSessionArchivePolicy(0));
            Assert.AreEqual(text, File.ReadAllText(store.ConfigPath));

            // The file of a project is not the file of the user: it is read and written.
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            Assert.AreEqual(SessionArchivePolicyEdit.Ok, ignoring.AddProjectSessionArchivePolicy(project, new SessionArchivePolicy(["bug"], [], null, 3)).Status);
            Assert.HasCount(1, ignoring.LoadProjectSessionArchivePolicyEntries(project));
        });
    }

    private static void WithStore(Action<CodeAltaConfigStore, string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-archive-policies-" + Guid.NewGuid().ToString("N"));
        var global = Directory.CreateDirectory(Path.Combine(root, "global")).FullName;
        try { action(new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = global }), root); }
        finally { Directory.Delete(root, recursive: true); }
    }
}
