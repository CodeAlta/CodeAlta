namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class PluginSourceConfigTests
{
    private const string Remote = "https://example.org/Team/Repo.git";
    private const string Pin = "abcdef0123456789abcdef0123456789abcdef01";

    private DirectoryInfo _root = null!;
    private CatalogOptions _options = null!;
    private CodeAltaConfigStore _store = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Directory.CreateTempSubdirectory("alta-sources-");
        _options = new CatalogOptions { GlobalRoot = _root.CreateSubdirectory(".alta").FullName };
        _store = new CodeAltaConfigStore(_options);
    }

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

    [TestMethod]
    public void DeclaringASourceCannotTakeAnExistingLocalFolder()
    {
        var owner = _store.LoadGlobalPluginSources().Owner;
        Directory.CreateDirectory(Path.Combine(owner.Root, "plugins", "Notes"));
        Assert.ThrowsExactly<InvalidOperationException>(() => _store.SavePluginSources(owner, [new("notes", new(Remote))]));
        Assert.IsFalse(File.Exists(owner.ConfigPath));
    }

    [TestMethod]
    public void NormalizationPreservesSshPathSemanticsAndCaseSensitiveSelections()
    {
        var spec = new PluginSourceSpec("HTTPS://EXAMPLE.org:443/Team/Repo.git", "Team/Été", "feature/Test", commit: Pin.ToUpperInvariant());
        Assert.AreEqual(Remote, spec.Git);
        Assert.AreEqual(Pin, spec.Commit);
        Assert.AreEqual("Team/Été", spec.Path);
        Assert.AreEqual("feature/Test", spec.Branch);
        Assert.IsNull(spec.Tag);
        Assert.AreEqual("git@host:Org/Repo", new PluginSourceSpec("git@HOST:Org/Repo").Git);
        Assert.AreEqual("ssh://git@host/Org/Repo", new PluginSourceSpec("git@HOST:/Org/Repo").Git);
        Assert.AreEqual("ssh://User@host:2222/Org/Repo", new PluginSourceSpec("ssh://User@HOST:2222/Org/Repo").Git);
        Assert.AreEqual("ssh://[::1]/repo", new PluginSourceSpec("ssh://[::1]/repo").Git);
        Assert.AreEqual("release/v1.0", new PluginSourceSpec(Remote, "", tag: "release/v1.0", commit: Pin).Tag);
        Assert.AreEqual(string.Empty, new PluginSourceSpec(Remote, commit: Pin).Path);
        Assert.IsTrue(PluginSourceSpec.IsValidPackageId("1-audit.log_B"));
        Assert.IsTrue(PluginSourceSpec.IsValidPackageId(new string('a', 64)));
    }

    [TestMethod]
    public void RejectsNonPortableIdsAndNonLiteralDirectoriesOnEveryPlatform()
    {
        string[] ids = ["", "_id", " bad", "id ", "a/b", "-x", "é", "a\n", "a.", "con", "cOm1.log", "LPT2", new string('a', 65)];
        foreach (var id in ids) Assert.IsFalse(PluginSourceSpec.IsValidPackageId(id), id);
        string[] paths =
        [
            ".", "..", "/absolute", "a/", "a//b", "./a", "a/../b", @"a\b", @"\\host\share", "C:/file", "x:stream",
            ".GiT/config", "a/PRN.md", "LPT¹.txt", "com1 .md", "aux", "x.", "x ", "a/\0", "a/\t", "*.cs", "what?",
            "a<b", "a|b", "a\"b", "[abc]", "{root,dir}", "HEAD~2", "HEAD^{tree}", "a/plugin.cs", "\ud800", new string('a', 256),
        ];
        foreach (var path in paths) Assert.ThrowsExactly<ArgumentException>(() => new PluginSourceSpec(Remote, path), path);
    }

    [TestMethod]
    public void RejectsNonGitRefsRevisionExpressionsAndAbbreviatedOrNonSha1Pins()
    {
        string[] refs =
        [
            "", "-", "-next", "+fetch", "refs/heads/main", "HEAD", "@", "a@{1}", "a\n", "a b", "a..b", "a~1", "x^", "a:b",
            "x?", "a*b", "a[b", @"bad\name", "a\u007f", "a/.x", "/x", "x//y", "x/", "x.lock/y", "x.", ".hidden", "a.lock",
        ];
        foreach (var name in refs)
        {
            Assert.ThrowsExactly<ArgumentException>(() => new PluginSourceSpec(Remote, branch: name), name);
            Assert.ThrowsExactly<ArgumentException>(() => new PluginSourceSpec(Remote, tag: name), name);
        }
        Assert.ThrowsExactly<ArgumentException>(() => new PluginSourceSpec(Remote, branch: "main", tag: "v1"));
        foreach (var pin in new[] { "", Pin[..7], Pin + "\n", new string('0', 64), "z" + Pin[1..] })
            Assert.ThrowsExactly<ArgumentException>(() => new PluginSourceSpec(Remote, commit: pin));
    }

    [TestMethod]
    public void ValidatesOriginalRemoteSpellingAndNeverRepeatsRejectedInput()
    {
        string[] invalid =
        [
            "", "file:///repo", "http://host/repo", "git://host/repo", "ext::command", "transport::url", "--upload-pack=x",
            "C:/repo", @"\\server\repo", "/root/path", "./local", "host:path", "https:///repo", "https://host", "https://host/",
            "https://me@host/r", "https://:secret@host/r", "https://host/r?", "https://host/r#x", "https://host/r%2Fx",
            "https://host/../r", "https://host/a/./b", "https://host//r", "https://host/a\\r", "https://host/a\tb",
            " https://host/r", "https://host/r\n", "https://host:/r", "https://host:0/r", "https://host:65536/r", "https://h..x/r",
            "https://-host/r", "https://127.1/repo", "https://256.1.1.1/r", "ssh://-p/dir", "ssh://a:b@host/r",
            "ssh://foo@@host/x", "ssh://a;b@host/x", "ssh://host:abc/x", "ssh://user@host/dir|who", "ssh://host/x%20y",
            "git@host:-option", "git@host:repo$(a)", "git@host:org/repo;cmd", "git@host:foo'bar", "git@host:foo:bar",
            "git@host:x y", "git@host:org/repo#tag", "git@-o:x", "git@host:/../x", "git@host:dir\u0000x",
        ];
        foreach (var value in invalid)
        {
            var error = Assert.ThrowsExactly<ArgumentException>(() => new PluginSourceSpec(value), value);
            if (value.Length > 0) Assert.DoesNotContain(value, error.Message);
        }
    }

    [TestMethod]
    [DataRow("plugin_sources = 1")]
    [DataRow("[plugin_sources.p]\ngit = 'https://host/r'\nTAG = 'v1'")]
    [DataRow("[plugin_sources.p]\ngit = 'https://host/r'\n[Plugin_Sources.P]\ngit = 'https://host/other'")]
    [DataRow("[[plugin_sources.p]]\ngit = 'https://host/r'")]
    public void StrictModeRejectsMalformedTablesAndCaseAliases(string text)
    {
        File.WriteAllText(_options.ConfigPath, text);
        var invalid = _store.LoadGlobal().PluginSources.Single();
        Assert.IsNotNull(invalid.Diagnostic);
        Assert.IsNull(invalid.Spec);
        _options.Config = new() { Strict = true };
        var failure = new CodeAltaConfigStore(_options).ValidateEffectiveGlobalConfig();
        Assert.IsFalse(failure.IsValid);
        Assert.Contains("plugin_sources", failure.Message!);
    }

    [TestMethod]
    public void UnknownSourceFieldsAreNotLegacyProviderConfiguration()
    {
        const string text = """
            [plugin_sources.bad]
            provider = "github"
            git = "https://example.org/repo"
            [plugin_sources.good]
            git = "https://example.org/other"
            """;
        File.WriteAllText(_options.ConfigPath, text);
        Assert.IsTrue(CodeAltaConfigStore.ValidateGlobalConfigContent(text).IsValid);
        var entries = _store.LoadGlobal().PluginSources;
        Assert.IsNull(entries.Single(entry => entry.PackageId == "bad").Spec);
        Assert.IsNotNull(entries.Single(entry => entry.PackageId == "good").Spec);
        Assert.IsFalse(CodeAltaConfigStore.ValidateGlobalConfigContent(text + "\n[chat]\nprovider = 'legacy'").IsValid);
    }

    [TestMethod]
    public void EachMalformedClaimReservesOneIdAndTheOthersStillLoad()
    {
        File.WriteAllText(_options.ConfigPath, """
            [plugin_sources]
            plain = 1
            mixed = { git = "https://host/a", Git = "https://host/b" }
            wrong = { git = 0 }
            missing = { path = "dir" }
            badType = { git = "https://host/c", tag = 42 }
            unknown = { git = "https://host/a", enabled = true }
            con = { git = "https://host/a" }
            dup = { git = "https://host/a" }
            DUP = { git = "https://host/b" }
            one = { git = "HTTPS://HOST/repo", tag = "v1" }
            two = { git = "https://host/repo", path = "", branch = "next" }
            "ok.id" = { git = "https://host/repo", path = "dir" }
            [plugin_sources.not.quoted]
            git = "https://host/other"
            """);
        var entries = _store.LoadGlobal().PluginSources;
        Assert.AreEqual(12, entries.Count);
        Assert.AreEqual("ok.id", entries.Single(entry => entry.Spec is not null).PackageId);
        Assert.IsTrue(entries.Where(entry => entry.Spec is null).All(entry => entry.Diagnostic is not null));
        Assert.Contains("unique", entries.Single(entry => entry.PackageId == "dup").Diagnostic!);
        Assert.AreEqual(2, entries.Count(entry => entry.Diagnostic?.Contains("multiple package IDs", StringComparison.Ordinal) == true));
        Assert.AreEqual(entries.Count, _store.LoadGlobalPluginSources().Declarations.Count);
        _options.Config = new() { Strict = true };
        Assert.ThrowsExactly<InvalidDataException>(() => new CodeAltaConfigStore(_options).LoadGlobalPluginSources());
    }

    [TestMethod]
    [DataRow("\r\n")]
    [DataRow("\n")]
    public void EditOnlyTouchesChangedFieldsAndKeepsSettingsAndOtherComments(string newline)
    {
        var before = """
            # team
            [plugin_sources.'Audit.Log'] # origin
            git = 'https://EXAMPLE.org/Team/Repo.git' # exact
            tag = 'v1' # channel

            # plugin settings
            [plugins."Audit.Log"]
            required = true
            spaces = ["work"]
            source = "legacy"
            [plugins."Audit.Log".policy]
            enabled = false
            """.ReplaceLineEndings(newline);
        File.WriteAllText(_store.ConfigPath, before);
        var source = _store.LoadGlobal().PluginSources.Single();
        Assert.AreEqual(ScopeKind.Global, source.Owner.Scope);
        Assert.AreEqual(_options.GlobalRoot, source.Owner.Root);
        var spec = new PluginSourceSpec(Remote, tag: "v2", commit: Pin);
        Assert.IsTrue(_store.SavePluginSources(source.Owner, [new("audit.log", spec)]));
        var after = before.Replace("tag = 'v1' # channel", $"tag = \"v2\" # channel{newline}commit = \"{Pin}\"", StringComparison.Ordinal);
        Assert.AreEqual(after, File.ReadAllText(_store.ConfigPath));
        var updated = _store.LoadGlobal().PluginSources.Single();
        Assert.AreEqual(spec, updated.Spec);
        Assert.IsFalse(_store.SavePluginSources(updated.Owner, [new("audit.log", spec)]));
        Assert.IsTrue(_store.SavePluginSources(updated.Owner, [new("audit.log", null)]));
        Assert.IsEmpty(_store.LoadGlobal().PluginSources);
        Assert.IsTrue(_store.LoadGlobal().Plugins!["Audit.Log"].Required);
        Assert.IsTrue(File.ReadAllText(_store.ConfigPath).EndsWith(before[before.IndexOf("# plugin settings", StringComparison.Ordinal)..], StringComparison.Ordinal));
    }

    [TestMethod]
    public void EditingAPinKeepsTheOriginalEncodingAndPreamble()
    {
        var before = $"[plugin_sources.a]\ngit = '{Remote}'\n";
        File.WriteAllText(_store.ConfigPath, before, System.Text.Encoding.Unicode);
        var owner = _store.LoadGlobalPluginSources().Owner;
        _store.SavePluginSources(owner, [new("a", new(Remote, commit: Pin))]);
        var updated = File.ReadAllBytes(_store.ConfigPath);
        Assert.IsTrue(updated.AsSpan().StartsWith(System.Text.Encoding.Unicode.Preamble));
        Assert.AreEqual(before + $"commit = \"{Pin}\"\n", File.ReadAllText(_store.ConfigPath));
    }

    [TestMethod]
    public async Task RevisionIsCheckedAfterThePreviousWriterReleasesTheLock()
    {
        using var waiting = new ManualResetEventSlim();
        var writer = new CodeAltaConfigStore(_options) { OnGlobalConfigLockContended = waiting.Set };
        var owner = writer.LoadGlobalPluginSources().Owner;
        Task save;
        using (_store.LockGlobalConfig())
        {
            save = Task.Run(() => writer.SavePluginSources(owner, [new("p", new(Remote))]));
            Assert.IsTrue(waiting.Wait(TestTime.Seconds(10)));
            _store.SaveGlobalPluginEnabled("p", false);
        }

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => save.WithinAsync(TestTime.Seconds(10)));
        Assert.IsFalse(_store.LoadGlobal().Plugins!["p"].Enabled);
        Assert.IsEmpty(_store.LoadGlobal().PluginSources);
    }

    [TestMethod]
    public void BatchUsesOneRevisionAndRejectsDuplicateSelectionsAndStaleOrPartialEdits()
    {
        var project = _root.CreateSubdirectory("project").FullName;
        var (empty, _) = _store.LoadProjectPluginSources(project);
        Assert.IsNull(empty.Revision);
        var spec = new PluginSourceSpec(Remote, branch: "main");
        Assert.ThrowsExactly<InvalidDataException>(() => _store.SavePluginSources(empty, [new("one", spec), new("two", spec)]));
        Assert.ThrowsExactly<ArgumentException>(() => _store.SavePluginSources(empty, [new("one", spec), new("ONE", null)]));
        Assert.ThrowsExactly<ArgumentException>(() => _store.SavePluginSources(empty, [new("one", spec), new("..", spec)]));
        Assert.IsFalse(File.Exists(empty.ConfigPath));
        Assert.IsTrue(_store.SavePluginSources(empty, [new("one", spec), new("two.log", new(Remote, "sub"))]));
        Assert.Contains("[plugin_sources.\"two.log\"]", File.ReadAllText(empty.ConfigPath));
        Assert.ThrowsExactly<InvalidOperationException>(() => _store.SavePluginSources(empty, [new("one", null)]));
        var (current, sources) = _store.LoadProjectPluginSources(project);
        Assert.AreEqual(2, sources.Count);
        Assert.IsTrue(_store.SavePluginSources(current, [new("one", new(Remote, tag: "v1")), new("two.log", null)]));
        Assert.AreEqual(new PluginSourceSpec(Remote, tag: "v1"), _store.LoadProject(project).PluginSources.Single().Spec);
        var owner = _store.LoadProjectPluginSources(project).Owner;
        var edited = File.ReadAllText(owner.ConfigPath) + "\n# a concurrent edit\n";
        File.WriteAllText(owner.ConfigPath, edited);
        Assert.ThrowsExactly<InvalidOperationException>(() => _store.SavePluginSources(owner, [new("one", null)]));
        Assert.AreEqual(edited, File.ReadAllText(owner.ConfigPath));
    }

    [TestMethod]
    [DataRow("plugin_sources = { item = { git = 'https://host/repo' } }")]
    [DataRow("plugin_sources.item.git = 'https://host/repo'")]
    [DataRow("[plugin_sources]\nitem = { git = 'https://host/repo' }")]
    public void InlineOrDottedDefinitionsAreReadableButNeverDuplicatedOrRemoved(string text)
    {
        File.WriteAllText(_store.ConfigPath, text);
        var claim = _store.LoadGlobal().PluginSources.Single();
        Assert.AreEqual("https://host/repo", claim.Spec!.Git);
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => _store.SavePluginSources(claim.Owner, [new("item", new(Remote))]));
        Assert.Contains("[plugin_sources.", failure.Message);
        Assert.Contains("by hand", failure.Message);
        Assert.ThrowsExactly<InvalidDataException>(() => _store.SavePluginSources(claim.Owner, [new("item", null)]));
        Assert.AreEqual(text, File.ReadAllText(_store.ConfigPath));
    }

    [TestMethod]
    public void TheHomeProjectHasNoProjectSourcesAndIgnoredReadOnlyAndIsolatedProfilesStaySeparate()
    {
        const string text = "[plugin_sources.p]\ngit = 'https://host/repo'";
        File.WriteAllText(_store.ConfigPath, text);
        var home = Path.Combine(_root.FullName, "alias", "..");
        Assert.IsTrue(_store.IsGlobalConfigOfProject(home));
        var global = _store.LoadGlobalPluginSources().Owner;
        var project = _root.CreateSubdirectory("child").FullName;
        Assert.IsEmpty(_store.LoadProject(home).PluginSources);
        Assert.IsEmpty(_store.LoadProject(project, [home]).PluginSources);
        var (owner, entries) = _store.LoadProjectPluginSources(home);
        Assert.IsEmpty(entries);
        Assert.ThrowsExactly<InvalidOperationException>(() => _store.SavePluginSources(owner, [new("p", null)]));

        _options.Config = new() { ReadOnly = true };
        var readOnly = new CodeAltaConfigStore(_options);
        Assert.IsNotNull(readOnly.LoadGlobal().PluginSources.Single().Spec);
        Assert.ThrowsExactly<InvalidOperationException>(() => readOnly.SavePluginSources(global, [new("p", null)]));
        Assert.ThrowsExactly<InvalidOperationException>(() => readOnly.SavePluginSources(readOnly.LoadProjectPluginSources(project).Owner, [new("p", new(Remote))]));
        var isolated = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.Combine(_root.FullName, "other") });
        Assert.IsEmpty(isolated.LoadGlobalPluginSources().Declarations);
        Assert.ThrowsExactly<InvalidOperationException>(() => isolated.SavePluginSources(global, [new("p", null)]));
        _options.Config = new() { IgnoreUserConfig = true };
        var ignored = new CodeAltaConfigStore(_options);
        File.WriteAllText(_store.ConfigPath, "[broken");
        Assert.IsEmpty(ignored.LoadGlobal().PluginSources);
        Assert.IsEmpty(ignored.LoadGlobalPluginSources().Declarations);
        Assert.IsEmpty(ignored.LoadProject(_root.FullName).PluginSources);
        Assert.IsEmpty(ignored.LoadProject(project, [_root.FullName]).PluginSources);
        Assert.ThrowsExactly<InvalidOperationException>(() => ignored.SavePluginSources(global, [new("p", null)]));
        Assert.IsTrue(ignored.SavePluginSources(ignored.LoadProjectPluginSources(project).Owner, [new("p", new(Remote))]));
        Assert.AreEqual("[broken", File.ReadAllText(_store.ConfigPath));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RedirectingTheConfigOrItsDirectoryAfterInspectionCannotTouchTheTarget(bool directory)
    {
        var project = _root.CreateSubdirectory("project").FullName;
        var owner = _store.LoadProjectPluginSources(project).Owner;
        var target = _root.CreateSubdirectory("outside").FullName;
        var redirected = Path.Combine(target, "config.toml");
        File.WriteAllText(redirected, string.Empty);
        var folder = Path.GetDirectoryName(owner.ConfigPath)!;
        try
        {
            if (directory) Directory.CreateSymbolicLink(folder, target);
            else
            {
                Directory.CreateDirectory(folder);
                File.CreateSymbolicLink(owner.ConfigPath, redirected);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This computer does not let the test make links.");
        }

        Assert.ThrowsExactly<UnauthorizedAccessException>(() => _store.SavePluginSources(owner, [new("p", new(Remote))]));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => _store.LoadProjectPluginSources(project));
        Assert.AreEqual(string.Empty, File.ReadAllText(redirected));
    }
}
