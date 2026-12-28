using CodeAlta.Core.Processes;

namespace CodeAlta.Tests;

/// <summary>The reload of the variables of the system, over given values: never the registry nor the variables of this process.</summary>
[TestClass]
public sealed class SystemEnvironmentTests
{
    [TestMethod]
    public void Reload_AppliesWhatChanged_AndRemovesOnlyWhatTheSystemGave()
    {
        var system = new FakeSystem
        {
            Machine = [new("TOOL", "machine"), new("GONE", "saved"), new("GONE_BUT_CHOSEN", "saved")],
            User = [new("TOOL", "user")],
            Process = { ["TOOL"] = "user", ["GONE"] = "saved", ["GONE_BUT_CHOSEN"] = "from the launcher", ["LAUNCHER"] = "own" },
        };
        var environment = system.Create();

        (system.Machine, system.User) = ([new("TOOL", "machine")], [new("ADDED", "new")]);
        var result = environment.Reload(null);

        CollectionAssert.AreEqual(new[] { "ADDED", "TOOL" }, result.Updated.ToArray());
        CollectionAssert.AreEqual(new[] { "GONE" }, result.Removed.ToArray());
        system.AssertProcess(("TOOL", "machine"), ("ADDED", "new"), ("GONE_BUT_CHOSEN", "from the launcher"), ("LAUNCHER", "own"));

        // What a reload added is known to the next one.
        system.User = [];
        CollectionAssert.AreEqual(new[] { "ADDED" }, environment.Reload(null).Removed.ToArray());
        Assert.IsFalse(environment.Reload(null).HasChanges);
    }

    [TestMethod]
    public void Reload_WhenTheSystemCannotBeRead_ChangesNothing()
    {
        var system = new FakeSystem { Machine = [new("TOOL", "machine")], Process = { ["TOOL"] = "machine" } };
        var environment = system.Create();

        system.Unreadable = true;
        Assert.AreEqual(SystemEnvironmentReloadStatus.ReadFailed, environment.Reload(null).Status);
        system.AssertProcess(("TOOL", "machine"));

        // Nor does it forget what the system gave: the variable is still known to be its own.
        (system.Unreadable, system.Machine) = (false, []);
        CollectionAssert.AreEqual(new[] { "TOOL" }, environment.Reload(null).Removed.ToArray());
    }

    [TestMethod]
    // The folders the launcher added stay on their side; a removed one goes and a new one takes its place in the order of the system.
    [DataRow(@"C:\venv;C:\Windows;C:\old;C:\me;C:\after", @"C:\Windows;C:\new", @"C:\me", @"C:\venv;C:\Windows;C:\new;C:\me;C:\after")]
    // The same folders written another way are no change.
    [DataRow(@"c:\windows\;C:\old;C:\me", @"C:\Windows;C:\old", @"C:\me", @"c:\windows\;C:\old;C:\me")]
    // The user has no path any more.
    [DataRow(@"C:\venv;C:\Windows;C:\old;C:\me", @"C:\Windows;C:\old", null, @"C:\venv;C:\Windows;C:\old")]
    public void Reload_MergesThePathByFolder(string process, string machine, string? user, string expected)
    {
        var system = new FakeSystem { Machine = [new("Path", @"C:\Windows;C:\old;")], User = [new("PATH", @"C:\me")], Process = { ["Path"] = process } };
        var environment = system.Create();

        (system.Machine, system.User) = ([new("Path", machine)], user is null ? [] : [new("PATH", user)]);
        var result = environment.Reload(null);

        system.AssertProcess(("Path", expected));
        Assert.AreEqual(process != expected, result.HasChanges);
    }

    [TestMethod]
    public void Reload_ExpandsReferencesWithTheNewValues()
    {
        var system = new FakeSystem
        {
            Machine = [new("SDK", @"C:\sdk\1"), new("Path", @"%SystemRoot%;%SDK%\bin", Expands: true), new("PATHEXT", ".EXE")],
            Process = { ["SystemRoot"] = @"C:\Windows", ["SDK"] = @"C:\sdk\1", ["Path"] = @"C:\Windows;C:\sdk\1\bin", ["PATHEXT"] = ".EXE" },
        };
        var environment = system.Create();

        system.Machine = [new("SDK", @"C:\sdk\2"), .. system.Machine.Skip(1), new("LOOP", "%loop%;%MISSING%", Expands: true), new("PLAIN", "%SDK%")];
        system.User = [new("PATHEXT", "%PATHEXT%;.PY", Expands: true)];
        environment.Reload(null);

        system.AssertProcess(("SystemRoot", @"C:\Windows"), ("SDK", @"C:\sdk\2"), ("Path", @"C:\Windows;C:\sdk\2\bin"), ("PATHEXT", ".EXE;.PY"),
            ("LOOP", "%loop%;%MISSING%"), ("PLAIN", "%SDK%"));
    }

    [TestMethod]
    public void SignInAndPinnedVariables_KeepTheValuesOfTheProcess()
    {
        // The registry of a computer names its own account; the profile alta --profile selected stays over the one of the account.
        var system = new FakeSystem
        {
            Machine = [new("USERNAME", "SYSTEM")],
            User = [new("codealta_home", @"C:\profiles\a"), new("HTTP_PROXY", "http://saved")],
            Process = { ["USERNAME"] = "me", ["CODEALTA_HOME"] = @"C:\profiles\b", ["HTTP_PROXY"] = "http://settings" },
        };
        var environment = system.Create();

        Assert.IsFalse(environment.Reload(static variables => variables["HTTP_PROXY"] = "http://settings").HasChanges, "What the application sets itself is no change.");
        Assert.AreEqual(@"C:\profiles\b", environment.GetCurrentVariables()["CODEALTA_HOME"]);

        // An application that selected no profile: what the account sets reaches a terminal, but not the application, which runs on another one.
        system.Process.Remove("CODEALTA_HOME");
        Assert.AreEqual(@"C:\profiles\a", environment.GetCurrentVariables()["CODEALTA_HOME"]);
        CollectionAssert.DoesNotContain(environment.Reload(null).Updated.ToArray(), "codealta_home");
        Assert.IsFalse(system.Process.ContainsKey("CODEALTA_HOME"));
    }

    [TestMethod]
    public void Reload_RemovesPathWhenAllSavedEntriesAreRemovedAndLauncherAddedNone()
    {
        var system = new FakeSystem
        {
            Machine = [new("Path", @"C:\Windows;C:\old")],
            User = [new("PATH", @"C:\me")],
            Process = { ["Path"] = @"C:\Windows;C:\old;C:\me" },
        };
        var environment = system.Create();

        (system.Machine, system.User) = ([], []);
        var result = environment.Reload(null);

        CollectionAssert.AreEqual(new[] { "Path" }, result.Removed.ToArray());
        Assert.IsFalse(system.Process.ContainsKey("Path"));
        Assert.IsFalse(environment.Reload(null).HasChanges);
    }

    [TestMethod]
    [DataRow(@"C:\Windows;C:\Tools", @"%PATH%;C:\me", @"C:\Windows;C:\Tools;C:\me")]
    [DataRow(@"C:\Windows;C:\Tools;", @"C:\first;%Path%;C:\last", @"C:\first;C:\Windows;C:\Tools;C:\last")]
    public void Reload_DoesNotDuplicateMachinePathWhenExpandableUserPathReferencesPath(string machine, string user, string expected)
    {
        var system = new FakeSystem
        {
            Machine = [new("Path", machine)],
            User = [new("Path", user, Expands: true)],
            Process = { ["Path"] = @"C:\Windows" },
        };
        var environment = system.Create();

        environment.Reload(null);

        system.AssertProcess(("Path", expected));
    }

    [TestMethod]
    public void Reload_WhenSetterThrowsPartwayThrough_KeepsOwnershipOfAppliedChangesAndUnreachedRemovals()
    {
        var system = new FakeSystem
        {
            Machine = [new("OLD", "before")],
            Process = { ["OLD"] = "before" },
        };
        var environment = system.Create();

        system.Machine = [new("ADDED_OK", "one"), new("FAIL_SET", "two")];
        system.ThrowOnSet = "FAIL_SET";
        Assert.ThrowsExactly<InvalidOperationException>(() => environment.Reload(null));
        Assert.AreEqual("one", system.Process["ADDED_OK"]);
        Assert.AreEqual("before", system.Process["OLD"]);

        // On the next reload, ADDED_OK is removed from the system and OLD is still gone: both are removed from the process.
        system.ThrowOnSet = null;
        system.Machine = [];
        var result = environment.Reload(null);

        CollectionAssert.AreEqual(new[] { "ADDED_OK", "OLD" }, result.Removed.ToArray());
        Assert.IsFalse(system.Process.ContainsKey("ADDED_OK"));
        Assert.IsFalse(system.Process.ContainsKey("OLD"));
    }

    private sealed class FakeSystem
    {
        public StoredVariable[] Machine { get; set; } = [];

        public StoredVariable[] User { get; set; } = [];

        public bool Unreadable { get; set; }

        public string? ThrowOnSet { get; set; }

        public Dictionary<string, string> Process { get; } = new(StringComparer.OrdinalIgnoreCase);

        public SystemEnvironment Create() => new(["CODEALTA_HOME"], () => Unreadable ? null : new StoredEnvironment(Machine, User),
            () => new Dictionary<string, string>(Process, StringComparer.OrdinalIgnoreCase),
            (name, value) =>
            {
                if (ThrowOnSet is not null && name.Equals(ThrowOnSet, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Setter failed for {name}.");
                if (value is null) Process.Remove(name);
                else Process[name] = value;
            });

        public void AssertProcess(params (string Name, string Value)[] expected)
            => CollectionAssert.AreEquivalent(expected.Select(static pair => pair.Name + "=" + pair.Value).ToArray(), Process.Select(static pair => pair.Key + "=" + pair.Value).ToArray());
    }
}
