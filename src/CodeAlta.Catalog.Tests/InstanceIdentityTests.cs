namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class InstanceIdentityTests
{
    [TestMethod]
    public void AnIdIsMadeUpTheFirstTime_Saved_AndTheSameAfterAnotherStart()
    {
        using var profile = new Profile("# mine\n[custom]\nkeep = 1\n");
        var first = new InstanceIdentity(profile.Store());
        var id = first.InstanceId;
        StringAssert.Matches(id, new System.Text.RegularExpressions.Regex("^worker-[0-9a-f]{4}$"));
        Assert.AreEqual(id, first.InstanceId, "The id is made up once.");
        var text = File.ReadAllText(profile.ConfigPath);
        StringAssert.Contains(text, "[instance]");
        StringAssert.Contains(text, $"id = \"{id}\"");
        StringAssert.Contains(text, "keep = 1", "The rest of the file stays.");

        // Another start: a new store and identity over the same profile read the same id.
        Assert.AreEqual(id, new InstanceIdentity(profile.Store()).InstanceId);
    }

    [TestMethod]
    public void TheIdOfTheUser_IsNormalized_Validated_AndKeptAcrossStarts()
    {
        using var profile = new Profile();
        var identity = new InstanceIdentity(profile.Store());
        Assert.IsNull(identity.SetInstanceId("  Build-Mac-01 "));
        Assert.AreEqual("build-mac-01", identity.InstanceId);
        Assert.AreEqual("build-mac-01", new InstanceIdentity(profile.Store()).InstanceId);

        Assert.AreEqual("The instance id is empty.", identity.SetInstanceId("  "));
        StringAssert.Contains(identity.SetInstanceId("build_mac"), "only the letters a to z");
        StringAssert.Contains(identity.SetInstanceId("münchen"), "only the letters a to z");
        StringAssert.Contains(identity.SetInstanceId(new string('a', InstanceIds.MaximumLength + 1)), "at most 40 characters");
        Assert.IsNull(identity.SetInstanceId(new string('a', InstanceIds.MaximumLength)));
        Assert.AreEqual(new string('a', InstanceIds.MaximumLength), identity.InstanceId, "A refused id changes nothing; a valid one replaces it.");
        Assert.ThrowsExactly<ArgumentException>(() => profile.Store().SaveGlobalInstanceId("a b"));
    }

    [TestMethod]
    public void AnIdWrittenByHand_IsNormalized()
    {
        using var profile = new Profile("[instance]\nid = \" Lab-7 \"\n");
        Assert.AreEqual("lab-7", new InstanceIdentity(profile.Store()).InstanceId);
    }

    [TestMethod]
    public void AnIdThatIsNotValid_IsAnError_NeverReplaced_AndCanBeCorrected()
    {
        const string config = "# mine\n[instance]\nid = \"not valid!\"\n";
        using var profile = new Profile(config);
        var store = profile.Store();
        var error = Assert.ThrowsExactly<InvalidDataException>(() => new InstanceIdentity(store).InstanceId);
        StringAssert.Contains(error.Message, "'not valid!'");
        StringAssert.Contains(error.Message, "only the letters a to z");
        StringAssert.Contains(error.Message, "Settings › General › This instance");
        StringAssert.Contains(error.Message, "[instance] id");
        Assert.ThrowsExactly<InvalidDataException>(() => store.LoadGlobalInstanceId());
        Assert.ThrowsExactly<InvalidDataException>(() => store.LoadOrCreateGlobalInstanceId());
        Assert.AreEqual(config, File.ReadAllText(profile.ConfigPath), "The file stays as it is.");
        Assert.AreEqual("not valid!", store.LoadGlobalInstanceIdText());

        Assert.IsNull(new InstanceIdentity(store).SetInstanceId("lab-7"));
        Assert.AreEqual("lab-7", new InstanceIdentity(profile.Store()).InstanceId);
        StringAssert.Contains(File.ReadAllText(profile.ConfigPath), "# mine");
    }

    [TestMethod]
    public void TwoStoresThatReadTheIdFirstAtOnce_SaveOneId()
    {
        for (var round = 0; round < 10; round++)
        {
            using var profile = new Profile();
            const int Readers = 4;
            using var start = new Barrier(Readers);
            var ids = new string[Readers];
            var threads = Enumerable.Range(0, Readers).Select(index => new Thread(() =>
            {
                var identity = new InstanceIdentity(profile.Store());
                start.SignalAndWait();
                ids[index] = identity.InstanceId;
            })).ToList();
            threads.ForEach(static thread => thread.Start());
            threads.ForEach(static thread => thread.Join());
            Assert.AreEqual(1, ids.Distinct().Count(), string.Join(", ", ids));
            Assert.AreEqual(ids[0], profile.Store().LoadGlobalInstanceId());
        }
    }

    [TestMethod]
    public void AReadOnlyStore_SavesNothing_ButKeepsOneIdForTheProcess()
    {
        using var profile = new Profile();
        var options = new CatalogOptions { GlobalRoot = profile.Root, Config = new CodeAltaConfigOptions { ReadOnly = true } };
        var identity = new InstanceIdentity(new CodeAltaConfigStore(options));
        var id = identity.InstanceId;
        Assert.AreEqual(id, identity.InstanceId);
        Assert.IsFalse(File.Exists(profile.ConfigPath));
        Assert.ThrowsExactly<InvalidOperationException>(() => identity.SetInstanceId("lab-7"));
    }

    [TestMethod]
    public void AReadOnlyStore_ReadsTheIdOfTheFile_WithoutWritingIt()
    {
        const string config = "[instance]\nid = \"lab-7\"\n";
        using var profile = new Profile(config);
        var options = new CatalogOptions { GlobalRoot = profile.Root, Config = new CodeAltaConfigOptions { ReadOnly = true } };
        Assert.AreEqual("lab-7", new InstanceIdentity(new CodeAltaConfigStore(options)).InstanceId);
        Assert.AreEqual(config, File.ReadAllText(profile.ConfigPath));
    }

    [TestMethod]
    public void AStoreThatIgnoresTheUsersFile_NeitherReadsNorWritesIt()
    {
        const string config = "[instance]\nid = \"not valid!\"\n";
        using var profile = new Profile(config);
        var options = new CatalogOptions { GlobalRoot = profile.Root, Config = new CodeAltaConfigOptions { IgnoreUserConfig = true } };
        var store = new CodeAltaConfigStore(options);
        var identity = new InstanceIdentity(store);
        var id = identity.InstanceId;
        StringAssert.StartsWith(id, InstanceIds.GeneratedPrefix, "The id of the file is not read.");
        Assert.AreEqual(id, identity.InstanceId, "One id for the process.");
        Assert.ThrowsExactly<InvalidOperationException>(() => identity.SetInstanceId("lab-7"));
        Assert.ThrowsExactly<InvalidOperationException>(() => store.SaveGlobalInstanceId("lab-7"));
        Assert.ThrowsExactly<InvalidOperationException>(() => store.LoadOrCreateGlobalInstanceId());
        Assert.AreEqual(config, File.ReadAllText(profile.ConfigPath));
    }

    [TestMethod]
    public void StrictConfiguration_AppliesTheOverlayWithoutSavingIt()
    {
        const string config = "[instance]\nid = \"original\"\n";
        using var profile = new Profile(config);
        var options = new CatalogOptions
        {
            GlobalRoot = profile.Root,
            Config = new CodeAltaConfigOptions { Strict = true, Overlays = [CodeAltaConfigOverlay.FromAssignment("instance.id=overlay")] },
        };
        var identity = new InstanceIdentity(new CodeAltaConfigStore(options));
        Assert.AreEqual("overlay", identity.InstanceId);
        Assert.AreEqual(config, File.ReadAllText(profile.ConfigPath));
        Assert.IsNull(identity.SetInstanceId("saved"));
        Assert.AreEqual("overlay", identity.InstanceId);
        Assert.AreEqual("saved", profile.Store().LoadGlobalInstanceId());
    }

    [TestMethod]
    public void TheRulesOfAnId()
    {
        Assert.AreEqual("worker-ab12", InstanceIds.Normalize(" Worker-AB12\t"));
        Assert.IsNull(InstanceIds.Normalize(" "));
        Assert.IsNull(InstanceIds.GetError("a-0-z"));
        Assert.IsNotNull(InstanceIds.GetError(null));
        Assert.IsNotNull(InstanceIds.GetError("a.b"));
        for (var index = 0; index < 20; index++) Assert.IsNull(InstanceIds.GetError(InstanceIds.Create()));
    }

    private sealed class Profile : IDisposable
    {
        public Profile(string? config = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "codealta-instance-id-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            if (config is not null) File.WriteAllText(ConfigPath, config);
        }

        public string Root { get; }

        public string ConfigPath => new CatalogOptions { GlobalRoot = Root }.ConfigPath;

        public CodeAltaConfigStore Store() => new(new CatalogOptions { GlobalRoot = Root });

        public void Dispose() => Directory.Delete(Root, true);
    }
}
