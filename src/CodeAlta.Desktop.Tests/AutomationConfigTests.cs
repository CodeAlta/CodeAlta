using CodeAlta.Agent;
using CodeAlta.Automations;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class AutomationConfigTests
{
    private const string First = "0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d77";
    private const string Second = "0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d78";
    private static readonly AutomationSource Global = new("config.toml", null, null);
    private static readonly AutomationSource Project = new("project/.alta/config.toml", "project-id", "project");

    [TestMethod]
    public void ExplicitSpace_RoundTripsOnlyInUserOrAssignedDefinitions_AndChangesTheFingerprint()
    {
        var automatic = new AutomationDefinition(First, "Review") { Prompt = "Review." };
        Assert.IsFalse(AutomationConfig.Write(string.Empty, automatic).Contains("space =", StringComparison.Ordinal));
        var selected = automatic with { Space = "work" };
        var text = AutomationConfig.Write(string.Empty, selected);
        StringAssert.Contains(text, "space = \"work\"");
        Assert.AreEqual("work", AutomationConfig.Read(text, Global).Definitions.Single().Space);
        Assert.AreEqual("work", AutomationConfig.Read(text, Global with { IsAssigned = true }).Definitions.Single().Space);
        var (definitions, faults) = AutomationConfig.Read(text, Project);
        Assert.AreEqual(0, definitions.Count);
        StringAssert.Contains(faults.Single().Message, "own configuration");
        Assert.AreNotEqual(automatic.Fingerprint(), selected.Fingerprint());
        Assert.IsNotNull(AutomationConfig.Validate(selected with { Space = "" }), "a blank explicit id is not Automatic");
    }

    [TestMethod]
    public void Read_TakesEveryPartOfAnAutomation()
    {
        var (definitions, faults) = AutomationConfig.Read($$""""
            [chat]
            default_provider = "codex"

            [automations.{{First}}]
            name = " Issue triage "
            enabled = false
            project = "C:/code/CodeAlta"
            model = "codex:gpt-6.1-sol@high"
            agent = "plan"
            catch_up = true
            triggers = [
              { type = "hourly", minute = 15, every = 2 },
              { type = "daily", at = ["17:30", "9:00", "09:00"] },
              { type = "weekly", days = ["thu", "Monday"], at = "08:30" },
              { type = "cron", expression = "0   9 * * 1-5" },
              { type = "issue" },
              { type = "pull_request", event = "updated", authors = "anyone" },
            ]
            prompt = """
            Triage the issues opened since the last run.
              Keep "quotes" and \\ as they are.
            """
            """", Global);

        Assert.AreEqual(0, faults.Count, string.Join("; ", faults.Select(static fault => fault.Message)));
        var automation = definitions.Single();
        Assert.AreEqual(First, automation.Id);
        Assert.AreEqual("Issue triage", automation.Name);
        Assert.IsFalse(automation.Enabled);
        Assert.AreEqual("C:/code/CodeAlta", automation.Project);
        Assert.AreEqual(new AutomationModelRef("codex", "gpt-6.1-sol", AgentReasoningEffort.High), automation.Model);
        Assert.AreEqual("plan", automation.Agent);
        Assert.IsTrue(automation.CatchUp);
        Assert.AreEqual("Triage the issues opened since the last run.\n  Keep \"quotes\" and \\ as they are.", automation.Prompt);
        CollectionAssert.AreEqual(
            new[] { "hourly:15/2", "daily:09:00,17:30", "weekly:mon,thu@08:30", "cron:0 9 * * 1-5", "issue:opened:trusted", "pull_request:updated:anyone" },
            automation.Triggers.Select(static trigger => trigger.Key).ToArray());
    }

    [TestMethod]
    public void TheLabelOfItsRuns_IsItsNameUntilItNamesOne_AndChangesNothingOfWhatRuns()
    {
        var definition = new AutomationDefinition(First, "Nightly review") { Prompt = "Review." };
        Assert.AreEqual("Nightly review", definition.RunLabel);
        Assert.IsFalse(AutomationConfig.Write(string.Empty, definition).Contains("label", StringComparison.Ordinal));

        var labeled = definition with { Label = "pr-review" };
        Assert.IsNull(AutomationConfig.Validate(labeled));
        var written = AutomationConfig.Write(string.Empty, labeled);
        StringAssert.Contains(written, "label = \"pr-review\"");
        Assert.AreEqual("pr-review", AutomationConfig.Read(written, Global).Definitions.Single().RunLabel);
        Assert.AreEqual("Nightly review", AutomationConfig.Read(written.Replace("\"pr-review\"", "\"  \"", StringComparison.Ordinal), Global).Definitions.Single().RunLabel,
            "A blank label is no label: the runs get one of the name.");
        StringAssert.Contains(AutomationConfig.Validate(labeled with { Label = new string('x', 65) }), "label");
        // An automation of a project allowed before is still allowed when its label changes.
        Assert.AreEqual(definition.Fingerprint(), labeled.Fingerprint());
    }

    [TestMethod]
    public void Notify_IsReadAndWritten_AndOnlyAlwaysOrFailures()
    {
        var definition = new AutomationDefinition(First, "Nightly") { Prompt = "Review.", Notify = AutomationDefinition.NotifyFailures };
        Assert.IsNull(AutomationConfig.Validate(definition));
        var written = AutomationConfig.Write(string.Empty, definition);
        StringAssert.Contains(written, "notify = \"failures\"");
        Assert.AreEqual("failures", AutomationConfig.Read(written, Global).Definitions.Single().Notify);
        Assert.AreEqual("always", AutomationConfig.Read(written.Replace("\"failures\"", "\" Always \"", StringComparison.Ordinal), Global).Definitions.Single().Notify);
        // Without it nothing is written, and nothing tells.
        Assert.IsFalse(AutomationConfig.Write(string.Empty, definition with { Notify = null }).Contains("notify", StringComparison.Ordinal));
        StringAssert.Contains(AutomationConfig.Read(written.Replace("\"failures\"", "\"sometimes\"", StringComparison.Ordinal), Global).Faults.Single().Message, "notify is always");
        // It changes nothing of what runs: an automation of a project allowed before is still allowed.
        Assert.AreEqual(definition.Fingerprint(), (definition with { Notify = null }).Fingerprint());

        Assert.IsTrue(definition.NotifiesOn(AutomationRun.Failed));
        Assert.IsFalse(definition.NotifiesOn(AutomationRun.Completed));
        var always = definition with { Notify = AutomationDefinition.NotifyAlways };
        Assert.IsTrue(always.NotifiesOn(AutomationRun.Completed) && always.NotifiesOn(AutomationRun.Cancelled) && always.NotifiesOn(AutomationRun.Failed));
        Assert.IsFalse(always.NotifiesOn(AutomationRun.Skipped), "a run that was skipped did not run");
    }

    [TestMethod]
    public void ATier_IsReadAndWrittenInPlaceOfAModel_OnTheMachineThatRunsTheAutomation()
    {
        var definition = new AutomationDefinition(First, "Nightly") { Prompt = "Review.", Tier = SessionStartTier.Parse("Adaptive:High") };
        Assert.IsNull(AutomationConfig.Validate(definition));
        var written = AutomationConfig.Write(string.Empty, definition);
        StringAssert.Contains(written, "tier = \"adaptive:high\"");
        Assert.IsFalse(written.Contains("model =", StringComparison.Ordinal));
        var (definitions, faults) = AutomationConfig.Read(written, Global);
        Assert.AreEqual(0, faults.Count, string.Join("; ", faults.Select(static fault => fault.Message)));
        Assert.AreEqual((new SessionStartTier(null, true, CodeAlta.Catalog.ModelTiers.AdaptiveLevel.High), true), (definitions.Single().Tier, definitions.Single().Model.IsEmpty));
        Assert.AreEqual("quick", AutomationConfig.Read(written.Replace("adaptive:high", " Quick ", StringComparison.Ordinal), Global).Definitions.Single().Tier!.Name);

        Assert.AreEqual("review", AutomationConfig.Read(written.Replace("adaptive:high", "review", StringComparison.Ordinal), Global).Definitions.Single().Tier!.Name);

        // A tier that is none, a tier beside a model, and a tier for another machine, whose tiers are not these.
        Assert.AreEqual(AutomationConfig.TierProblem, AutomationConfig.Read(written.Replace("adaptive:high", "invalid_tier", StringComparison.Ordinal), Global).Faults.Single().Message);
        Assert.AreEqual("An automation runs on a tier or on a model, not both.", AutomationConfig.Validate(definition with { Model = new("codex", null, null) }));
        StringAssert.Contains(AutomationConfig.Validate(definition with { RunsOn = "mac" }), "names its model");
        StringAssert.Contains(AutomationConfig.Validate(definition with { RunsOnTags = ["gpu"] }), "names its model");

        // The tier is part of what the user allowed: another one, or none, is another automation.
        Assert.AreEqual(4, new[] { "adaptive:high", "adaptive", "quick", null }.Select(tier => (definition with { Tier = SessionStartTier.Parse(tier) }).Fingerprint()).Distinct().Count());
    }

    [TestMethod]
    public void Read_ReportsAnAutomationWrittenWrongAndKeepsTheOthers()
    {
        var (definitions, faults) = AutomationConfig.Read($$"""
            [automations.{{First}}]
            name = "Runs by hand"
            prompt = "Review the repository."

            [automations.{{Second}}]
            name = "No prompt"

            [automations.nightly]
            name = "Not a GUID"
            prompt = "x"

            [automations.0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d79]
            name = "Wrong time"
            prompt = "x"
            triggers = [{ type = "daily", at = ["25:00"] }]

            [automations.0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d7a]
            name = "Wrong kind"
            prompt = "x"
            triggers = [{ type = "yearly" }]

            [automations.0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d7b]
            name = "Wrong value"
            prompt = "x"
            enabled = "yes"
            """, Project);

        Assert.AreEqual("Runs by hand", definitions.Single().Name);
        Assert.AreEqual(0, definitions[0].Triggers.Count);
        Assert.IsTrue(definitions[0].Enabled);
        CollectionAssert.AreEqual(
            new[] { Second, "nightly", "0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d79", "0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d7a", "0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d7b" },
            faults.Select(static fault => fault.Key).ToArray());
        StringAssert.Contains(faults[0].Message, "prompt");
        StringAssert.Contains(faults[1].Message, "GUID");
        StringAssert.Contains(faults[2].Message, "25:00");
        StringAssert.Contains(faults[3].Message, "yearly");
        StringAssert.Contains(faults[4].Message, "enabled");
        Assert.IsTrue(faults.All(static fault => fault.Source == Project));
    }

    [TestMethod]
    public void Read_OfAFileThatCannotBeParsedOrHasNoAutomations()
    {
        Assert.AreEqual((0, 0), Count(AutomationConfig.Read("[chat]\ndefault_provider = \"codex\"\n", Global)));
        Assert.AreEqual((0, 0), Count(AutomationConfig.Read(string.Empty, Global)));
        var (definitions, faults) = AutomationConfig.Read($"[automations.{First}]\nname = \"unterminated\n", Global);
        Assert.AreEqual(0, definitions.Count);
        Assert.AreEqual(string.Empty, faults.Single().Key);
        StringAssert.Contains(faults[0].Message, "cannot be read");
        Assert.AreEqual(1, AutomationConfig.Read("automations = 3\n", Global).Faults.Count);

        // The project of a project's own file is the folder of that file.
        var project = AutomationConfig.Read($"[automations.{First}]\nname = \"n\"\nprompt = \"p\"\nproject = \"elsewhere\"\n", Project);
        Assert.IsNull(project.Definitions.Single().Project);

        static (int, int) Count((IReadOnlyList<AutomationDefinition> Definitions, IReadOnlyList<AutomationFault> Faults) read) => (read.Definitions.Count, read.Faults.Count);
    }

    [TestMethod]
    public void Write_AddsAnAutomationAtTheEndAndReadsItBackTheSame()
    {
        var definition = new AutomationDefinition(First, "Weekly \"changelog\"")
        {
            Enabled = false,
            Project = "C:/code/CodeAlta",
            Model = new("copilot", null, AgentReasoningEffort.Low),
            Agent = "plan",
            CatchUp = true,
            Triggers =
            [
                new(AutomationTriggerKind.Weekly) { Days = [DayOfWeek.Monday, DayOfWeek.Friday], At = [new(9, 0), new(17, 5)] },
                new(AutomationTriggerKind.Hourly) { Minute = 5, Every = 6 },
                new(AutomationTriggerKind.Cron) { Expression = "*/30 * * * *" },
                new(AutomationTriggerKind.PullRequest) { Event = "updated", Authors = AutomationAuthors.Anyone },
            ],
            Prompt = "Draft the changelog.\n\tKeep C:\\paths and \"quotes\".",
        };
        Assert.IsNull(AutomationConfig.Validate(definition));

        var existing = "# My settings\r\n[chat]\r\ndefault_provider = \"codex\" # kept\r\n";
        var written = AutomationConfig.Write(existing, definition);
        Assert.IsTrue(written.StartsWith(existing + "\r\n", StringComparison.Ordinal), "What the file held stays as it is, a blank line apart.");
        Assert.IsFalse(written.Replace("\r\n", string.Empty, StringComparison.Ordinal).Contains('\n'), "The file keeps its line endings.");
        StringAssert.Contains(written, "prompt = '''\r\nDraft the changelog.\r\n\tKeep C:\\paths and \"quotes\".\r\n'''");

        var (definitions, faults) = AutomationConfig.Read(written, Global);
        Assert.AreEqual(0, faults.Count, string.Join("; ", faults.Select(static fault => fault.Message)));
        AssertSame(definition, definitions.Single());

        // In a file that does not exist yet, and with a prompt that holds what a literal string cannot.
        var quoted = definition with { Prompt = "Say '''hello''' and \"\"\"bye\"\"\" with a \\ mark." };
        var alone = AutomationConfig.Write(string.Empty, quoted);
        Assert.IsTrue(alone.StartsWith($"[automations.{First}]\n", StringComparison.Ordinal));
        AssertSame(quoted, AutomationConfig.Read(alone, Global).Definitions.Single());

        // A folder of Windows is written with the slashes every system reads, which need no escape.
        var folder = AutomationConfig.Write(string.Empty, definition with { Project = @"C:\code\CodeAlta" });
        StringAssert.Contains(folder, OperatingSystem.IsWindows() ? "project = \"C:/code/CodeAlta\"" : "project = \"C:\\\\code\\\\CodeAlta\"");
    }

    [TestMethod]
    public void TheSettingsOfItsSessions_AreReadWrittenAndAllowedAgain()
    {
        var plain = new AutomationDefinition(First, "Nightly") { Prompt = "Review." };
        var definition = plain with { PermissionMode = "acceptEdits", ReviewBeforeCommit = false, Sandbox = "off" };
        var written = AutomationConfig.Write(string.Empty, definition);
        StringAssert.Contains(written, "permission_mode = \"acceptEdits\"\nreview_before_commit = false\nsandbox = \"off\"\n");
        AssertSame(definition, AutomationConfig.Read(written, Global).Definitions.Single());
        Assert.IsFalse(AutomationConfig.Write(string.Empty, plain).Contains("permission_mode", StringComparison.Ordinal), "Nothing is written for the defaults.");

        // An automation kept with a project is allowed again when what its sessions may do changes; one without them keeps its fingerprint.
        Assert.AreEqual(4, new[] { plain, definition, definition with { ReviewBeforeCommit = true }, definition with { Sandbox = "strict" } }
            .Select(static candidate => candidate.Fingerprint()).Distinct().Count());
        Assert.AreEqual(plain.Fingerprint(), (plain with { ReviewBeforeCommit = null }).Fingerprint());

        Assert.IsNotNull(AutomationConfig.Validate(plain with { PermissionMode = "bad\nmode" }));
        Assert.IsNotNull(AutomationConfig.Validate(plain with { Sandbox = " off" }));
        var (_, faults) = AutomationConfig.Read($"[automations.{First}]\nname = \"n\"\nprompt = \"p\"\nreview_before_commit = \"yes\"\n", Global);
        StringAssert.Contains(faults.Single().Message, "review_before_commit");
    }

    [TestMethod]
    public void RunsOn_AMachineOrTags_AndMaxRuns_AreReadWrittenValidatedAndFingerprinted()
    {
        var plain = new AutomationDefinition(First, "Nightly") { Prompt = "Review.", Triggers = [new AutomationTrigger(AutomationTriggerKind.Hourly) { Minute = 30 }] };
        var pooled = plain with { RunsOnTags = ["gpu", "linux"], MaxRuns = 3 };
        var written = AutomationConfig.Write(string.Empty, pooled);
        StringAssert.Contains(written, "runs_on = { tags = [\"gpu\", \"linux\"] }\nmax_runs = 3\n");
        AssertSame(pooled, AutomationConfig.Read(written, Global).Definitions.Single());
        // One machine, as before, in the same key.
        var placed = plain with { RunsOn = "9f3c-machine" };
        StringAssert.Contains(AutomationConfig.Write(string.Empty, placed), "runs_on = \"9f3c-machine\"\n");
        AssertSame(placed, AutomationConfig.Read(AutomationConfig.Write(string.Empty, placed), Global).Definitions.Single());
        Assert.IsTrue(pooled.IsPlaced && placed.IsPlaced && !plain.IsPlaced);
        Assert.IsFalse(AutomationConfig.Write(string.Empty, plain).Contains("max_runs", StringComparison.Ordinal), "nothing is written for one run at once");

        // A project, or the file of what other devices assigned, places nothing: the tags are read there as nothing.
        Assert.IsNull(AutomationConfig.Read(written, Project).Definitions.Single().RunsOnTags);
        Assert.IsNull(AutomationConfig.Read(written, Global with { IsAssigned = true }).Definitions.Single().RunsOnTags);
        Assert.AreEqual(3, AutomationConfig.Read(written, Global with { IsAssigned = true }).Definitions.Single().MaxRuns, "a machine keeps how many run at once");

        // Where it runs and how many run at once change what it is.
        Assert.AreEqual(5, new[] { plain, pooled, pooled with { RunsOnTags = ["gpu"] }, pooled with { MaxRuns = 2 }, placed }.Select(static candidate => candidate.Fingerprint()).Distinct().Count());
        Assert.AreEqual(plain.Fingerprint(), (plain with { RunsOnTags = null, MaxRuns = null }).Fingerprint(), "an automation without them keeps its fingerprint");

        StringAssert.Contains(AutomationConfig.Validate(pooled with { RunsOn = "machine" }), "not both");
        StringAssert.Contains(AutomationConfig.Validate(pooled with { RunsOnTags = [] }), "tags");
        StringAssert.Contains(AutomationConfig.Validate(pooled with { RunsOnTags = ["two words"] }), "tags");
        StringAssert.Contains(AutomationConfig.Validate(pooled with { RunsOnTags = ["gpu", "GPU"] }), "tags");
        StringAssert.Contains(AutomationConfig.Validate(pooled with { MaxRuns = 0 }), "max_runs");
        StringAssert.Contains(AutomationConfig.Validate(pooled with { MaxRuns = AutomationDefinition.MaximumRuns + 1 }), "max_runs");
        // A pool takes schedules, cron, issues, pull requests and Jira; a command, Slack or a hook are bound to one machine.
        StringAssert.Contains(AutomationConfig.Validate(pooled with { Triggers = [new AutomationTrigger(AutomationTriggerKind.Command) { Command = "make check" }] }), "command");
        Assert.IsNull(AutomationConfig.Validate(pooled with { PublishTo = "team:infra" }), "a pool is published to a team as one machine is");
        // The time zone its schedules are read in, which every copy given to a pool names.
        var zoned = pooled with { TimeZone = "Europe/Paris" };
        StringAssert.Contains(AutomationConfig.Write(string.Empty, zoned), "time_zone = \"Europe/Paris\"\n");
        AssertSame(zoned, AutomationConfig.Read(AutomationConfig.Write(string.Empty, zoned), Global).Definitions.Single());
        Assert.AreNotEqual(pooled.Fingerprint(), zoned.Fingerprint());
        StringAssert.Contains(AutomationConfig.Validate(pooled with { TimeZone = "Nowhere/Atlantis" }), "time zone");
        foreach (var bad in new[] { "runs_on = { tags = \"gpu\" }", "runs_on = { machine = \"x\" }", "runs_on = 3", "max_runs = 0", "max_runs = \"two\"" })
        {
            var (_, faults) = AutomationConfig.Read($"[automations.{First}]\nname = \"n\"\nprompt = \"p\"\n{bad}\n", Global);
            Assert.AreEqual(1, faults.Count, bad);
        }
    }

    [TestMethod]
    public void TheOptionsOfItsSessions_AreWrittenOnlyOff_AndAllowedAgain()
    {
        var plain = new AutomationDefinition(First, "Nightly") { Prompt = "Review." };
        var leaf = plain with { SessionOptions = new AgentSessionOptions { SubSessions = false } };
        var written = AutomationConfig.Write(string.Empty, leaf);
        StringAssert.Contains(written, "sub_sessions = false\n");
        AssertSame(leaf, AutomationConfig.Read(written, Global).Definitions.Single());

        // The defaults are written as nothing, and read as nothing whether written or not.
        Assert.IsFalse(AutomationConfig.Write(string.Empty, plain with { SessionOptions = AgentSessionOptions.Default }).Contains("sub_sessions", StringComparison.Ordinal));
        Assert.IsNull(AutomationConfig.Read($"[automations.{First}]\nname = \"n\"\nprompt = \"p\"\nsub_sessions = true\n", Global).Definitions.Single().SessionOptions);

        // An automation kept with a project is allowed again when its sessions lose their sub-sessions; one without options keeps its fingerprint.
        Assert.AreNotEqual(plain.Fingerprint(), leaf.Fingerprint());
        Assert.AreEqual(plain.Fingerprint(), (plain with { SessionOptions = AgentSessionOptions.Default }).Fingerprint());
        var (_, faults) = AutomationConfig.Read($"[automations.{First}]\nname = \"n\"\nprompt = \"p\"\nsub_sessions = \"no\"\n", Global);
        StringAssert.Contains(faults.Single().Message, "sub_sessions");
    }

    [TestMethod]
    public void AnAutomationThatRunsAScript_IsWrittenWithItsArguments_AndHasNoPrompt()
    {
        var definition = new AutomationDefinition(First, "Triage") { Script = "triage", ScriptArguments = "{\"days\": 1, \"label\": \"a \\\"b\\\"\"}" };
        Assert.IsNull(AutomationConfig.Validate(definition));
        var written = AutomationConfig.Write(string.Empty, definition);
        StringAssert.Contains(written, "script = \"triage\"\n");
        Assert.IsFalse(written.Contains("prompt", StringComparison.Ordinal));
        AssertSame(definition, AutomationConfig.Read(written, Global).Definitions.Single());
        Assert.AreNotEqual(definition.Fingerprint(), (definition with { ScriptArguments = "{\"days\": 2}" }).Fingerprint());

        StringAssert.Contains(AutomationConfig.Validate(definition with { Prompt = "Also this." }), "not both");
        StringAssert.Contains(AutomationConfig.Validate(definition with { Script = "Not A Name" }), "name of a script");
        StringAssert.Contains(AutomationConfig.Validate(definition with { ScriptArguments = "[1]" }), "JSON object");
        StringAssert.Contains(AutomationConfig.Validate(definition with { ScriptArguments = "{ days: 1" }), "JSON object");
        StringAssert.Contains(AutomationConfig.Validate(new AutomationDefinition(First, "n") { Prompt = "p", ScriptArguments = "{}" }), "runs a script");
    }

    [TestMethod]
    public void AScriptWithoutAModel_SaysWhatItMayDo_AndWritesWithoutASandboxOnlyInTheConfigurationOfTheUser()
    {
        var direct = $$"""
            [automations.{{First}}]
            name = "Log"
            script = "log-it"
            script_mode = "Direct"
            script_access = "write"
            sandbox = "off"
            """;
        var read = AutomationConfig.Read(direct, Global).Definitions.Single();
        Assert.AreEqual(("direct", "write", true), (read.ScriptMode, read.ScriptAccess, read.IsDirect));
        var written = AutomationConfig.Write(string.Empty, read);
        StringAssert.Contains(written, "script_mode = \"direct\"");
        StringAssert.Contains(written, "script_access = \"write\"");
        Assert.AreEqual(read.Fingerprint(), AutomationConfig.Read(written, Global).Definitions.Single().Fingerprint());
        // A change of what it may do asks to allow it again.
        Assert.AreNotEqual(read.Fingerprint(), (read with { ScriptAccess = null }).Fingerprint());
        Assert.AreNotEqual(read.Fingerprint(), (read with { ScriptMode = null, ScriptAccess = null }).Fingerprint());

        // In a project, writing without a sandbox is refused; with a profile, it is not.
        StringAssert.Contains(AutomationConfig.Read(direct, Project).Faults.Single().Message, "sandbox profile");
        StringAssert.Contains(AutomationConfig.Read(direct.Replace("sandbox = \"off\"\n", string.Empty, StringComparison.Ordinal), Project).Faults.Single().Message, "sandbox profile");
        Assert.AreEqual(1, AutomationConfig.Read(direct.Replace("\"off\"", "\"strict\"", StringComparison.Ordinal), Project).Definitions.Count);
        Assert.AreEqual(1, AutomationConfig.Read(direct.Replace("\"write\"", "\"read\"", StringComparison.Ordinal), Project).Definitions.Count);

        StringAssert.Contains(AutomationConfig.Validate(read with { ScriptMode = "fast" }), "direct");
        StringAssert.Contains(AutomationConfig.Validate(read with { ScriptAccess = "all" }), "read or write");
        StringAssert.Contains(AutomationConfig.Validate(read with { ScriptMode = null }), "without a model");
        StringAssert.Contains(AutomationConfig.Validate(new AutomationDefinition(First, "n") { Prompt = "p", ScriptMode = "direct" }), "runs a script");
    }

    [TestMethod]
    public void Write_ReplacesOnlyTheTextOfItsAutomation()
    {
        var before = $"""
            # Providers
            [providers.codex]
            enabled = true # the one I use

            # Automations of the team
            [automations.{First}]
            name = "Old name"   # renamed below
            prompt = "old"
            unknown = 1

            [[automations.{First}.triggers]]
            type = "daily"
            at = "09:00"

            # The second one stays
            [automations.{Second}]
            name = "Second"
            prompt = "second"

            [skills]
            disabled = ["x"]

            """.ReplaceLineEndings("\n");
        Assert.AreEqual("daily:09:00", AutomationConfig.Read(before, Global).Definitions[0].Triggers.Single().Key, "A trigger may be a table of its own.");

        var after = AutomationConfig.Write(before, new AutomationDefinition(First, "New name") { Prompt = "new" });
        Assert.AreEqual($"""
            # Providers
            [providers.codex]
            enabled = true # the one I use

            # Automations of the team
            [automations.{First}]
            name = "New name"
            enabled = true
            prompt = '''
            new
            '''

            # The second one stays
            [automations.{Second}]
            name = "Second"
            prompt = "second"

            [skills]
            disabled = ["x"]

            """.ReplaceLineEndings("\n"), after);

        var removed = AutomationConfig.Remove(after, Second);
        Assert.AreEqual($"""
            # Providers
            [providers.codex]
            enabled = true # the one I use

            # Automations of the team
            [automations.{First}]
            name = "New name"
            enabled = true
            prompt = '''
            new
            '''

            # The second one stays

            [skills]
            disabled = ["x"]

            """.ReplaceLineEndings("\n"), removed);
        Assert.AreSame(removed, AutomationConfig.Remove(removed, Second), "Nothing to remove changes nothing.");
        Assert.AreEqual(1, AutomationConfig.Read(removed, Global).Definitions.Count);
    }

    [TestMethod]
    public void Write_RefusesAFileItCannotEditSafely()
    {
        var definition = new AutomationDefinition(First, "Name") { Prompt = "prompt" };
        Assert.Throws<InvalidDataException>(() => AutomationConfig.Write("[chat\n", definition));
        // Written as an inline table: there is no table of its own whose text could be replaced.
        var inline = $"[automations]\n{First} = {{ name = \"Inline\", prompt = \"p\" }}\n";
        Assert.AreEqual("Inline", AutomationConfig.Read(inline, Global).Definitions.Single().Name);
        Assert.Throws<InvalidDataException>(() => AutomationConfig.Write(inline, definition));
        Assert.Throws<InvalidDataException>(() => AutomationConfig.Remove(inline, First));
    }

    [TestMethod]
    public void Validate_NamesWhatIsWrong()
    {
        var valid = new AutomationDefinition(First, "Name") { Prompt = "prompt" };
        Assert.IsNull(AutomationConfig.Validate(valid));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Id = "not-a-guid" }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Id = First.ToUpperInvariant() }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Name = " " }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Name = new string('n', AutomationDefinition.MaximumNameLength + 1) }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Name = "two\nlines" }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Prompt = "" }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Prompt = new string('p', AutomationDefinition.MaximumPromptLength + 1) }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Prompt = "half \ud83d" }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.Cron) { Expression = "nope" }] }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "updated" }] }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "labeled" }] }));
        Assert.IsFalse(AutomationPools.Takes(new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "bug" }));
        Assert.IsTrue(AutomationPools.Takes(new(AutomationTriggerKind.Issue) { Event = "opened" }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "labeled", Label = " " }] }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "a\nb" }] }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "labeled", Label = new string('x', AutomationTrigger.MaximumLabelLength + 1) }] }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "opened", Label = "bug" }] }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.PullRequest) { Event = "updated", Label = "review" }] }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with
        {
            Triggers = [new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "Review" }, new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "review" }],
        }), "Same label differing only in case is the same trigger.");
        Assert.IsNull(AutomationConfig.Validate(valid with
        {
            Triggers =
            [
                new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "create-plan" },
                new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "implement" },
                new(AutomationTriggerKind.PullRequest) { Event = "labeled", Label = "review", Authors = AutomationAuthors.Anyone },
            ],
        }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [new(AutomationTriggerKind.Daily) { At = [new(9, 0)] }, new(AutomationTriggerKind.Daily) { At = [new(9, 0)] }] }));
        Assert.IsNotNull(AutomationConfig.Validate(valid with { Triggers = [.. Enumerable.Range(0, AutomationDefinition.MaximumTriggers + 1).Select(static minute => new AutomationTrigger(AutomationTriggerKind.Hourly) { Minute = minute })] }));

        // Labeled triggers round-trip through TOML and change the fingerprint when the label changes.
        var labeled = valid with
        {
            Triggers =
            [
                new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "create-plan" },
                new(AutomationTriggerKind.PullRequest) { Event = "labeled", Label = "review", Authors = AutomationAuthors.Anyone },
            ],
        };
        var toml = AutomationConfig.Write(string.Empty, labeled);
        StringAssert.Contains(toml, """{ type = "issue", event = "labeled", label = "create-plan" }""");
        StringAssert.Contains(toml, """{ type = "pull_request", event = "labeled", label = "review", authors = "anyone" }""");
        var back = AutomationConfig.Read(toml, Global).Definitions.Single();
        Assert.AreEqual(labeled.Fingerprint(), back.Fingerprint());
        Assert.AreEqual(("labeled", "create-plan"), (back.Triggers[0].Event, back.Triggers[0].Label));
        Assert.AreEqual(("labeled", "review", AutomationAuthors.Anyone), (back.Triggers[1].Event, back.Triggers[1].Label, back.Triggers[1].Authors));
        Assert.AreNotEqual(labeled.Fingerprint(), (labeled with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "other" }, labeled.Triggers[1]] }).Fingerprint());
        // A pipe in a label must not collide with two separate triggers joined in the approval fingerprint.
        var oneWithPipe = valid with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "foo|issue:opened:anyone" }] };
        var twoTriggers = valid with { Triggers = [new(AutomationTriggerKind.Issue) { Event = "labeled", Label = "foo" }, new(AutomationTriggerKind.Issue) { Event = "opened", Authors = AutomationAuthors.Anyone }] };
        Assert.AreNotEqual(oneWithPipe.Fingerprint(), twoTriggers.Fingerprint());
    }

    [TestMethod]
    public void ModelRef_ReadsEachPartAndWritesItBack()
    {
        Assert.IsTrue(AutomationModelRef.TryParse(null, out var none, out _));
        Assert.IsTrue(none.IsEmpty);
        Assert.IsNull(none.Format());
        foreach (var text in new[] { "codex", "codex:gpt-6.1-sol", "codex:gpt-6.1-sol@high", "codex@low", "local:org/model:tag@xhigh" })
        {
            Assert.IsTrue(AutomationModelRef.TryParse(" " + text + " ", out var reference, out var error), error);
            Assert.AreEqual(text, reference.Format());
        }

        Assert.AreEqual(new AutomationModelRef("local", "org/model:tag", AgentReasoningEffort.XHigh), Parse("local:org/model:tag@xhigh"));
        foreach (var text in new[] { ":model", "codex:", "codex@fast", "codex@2", "@high" })
            Assert.IsFalse(AutomationModelRef.TryParse(text, out _, out var error), text + " " + error);

        static AutomationModelRef Parse(string text) => AutomationModelRef.TryParse(text, out var reference, out _) ? reference : default;
    }

    [TestMethod]
    public void ModelRef_KeepsAMarkThatBelongsToTheNameOfTheModel()
    {
        Assert.IsTrue(AutomationModelRef.TryParse("vertex:claude-sonnet-4@20250514", out var plain, out _));
        Assert.AreEqual(("vertex", "claude-sonnet-4@20250514", null), (plain.Provider, plain.Model, plain.Effort));
        Assert.AreEqual("vertex:claude-sonnet-4@20250514", plain.Format());
        Assert.IsTrue(AutomationModelRef.TryParse("vertex:claude-sonnet-4@20250514@high", out var effort, out _));
        Assert.AreEqual(("vertex", "claude-sonnet-4@20250514", AgentReasoningEffort.High), (effort.Provider, effort.Model, effort.Effort));
        Assert.AreEqual("vertex:claude-sonnet-4@20250514@high", effort.Format());
        Assert.IsTrue(AutomationModelRef.TryParse("codex@HIGH", out var provider, out _));
        Assert.AreEqual(("codex", null, AgentReasoningEffort.High), (provider.Provider, provider.Model, provider.Effort));
        // Without a model there is nothing the mark could belong to but an effort.
        Assert.IsFalse(AutomationModelRef.TryParse("codex@extreme", out _, out var error));
        Assert.AreEqual("'extreme' is not a reasoning effort.", error);

        // Written in a file, such a model is read back as it was written.
        var definition = new AutomationDefinition(First, "Vertex") { Prompt = "p", Model = plain };
        Assert.AreEqual(plain, AutomationConfig.Read(AutomationConfig.Write(string.Empty, definition), Global).Definitions.Single().Model);
    }

    [TestMethod]
    public void SavingOtherSettings_KeepsTheAutomationsOfTheFile()
    {
        // The settings of the application are saved through a model of the file that does not know the automations.
        var root = Directory.CreateTempSubdirectory("codealta-automation-config-").FullName;
        try
        {
            var definition = new AutomationDefinition(First, "Nightly \"review\"")
            {
                Project = "C:/code/CodeAlta",
                Model = new("codex", "gpt", AgentReasoningEffort.High),
                CatchUp = true,
                Triggers = [new(AutomationTriggerKind.Daily) { At = [new(9, 0)] }, new(AutomationTriggerKind.Issue) { Authors = AutomationAuthors.Anyone }],
                Prompt = "Review what changed.\nKeep C:\\paths, 'quotes' and base_uri = \"x\" as they are.",
            };
            var options = new CodeAlta.Catalog.CatalogOptions { GlobalRoot = root };
            File.WriteAllText(options.ConfigPath, AutomationConfig.Write("[chat]\ndefault_provider = \"codex\"\n\n[providers.codex]\nenabled = true\ntype = \"codex\"\n", definition));
            var store = new CodeAlta.Catalog.CodeAltaConfigStore(options);

            store.SaveGlobalDefaultProvider("copilot");
            store.SaveGlobalPluginEnabled("statistics", false);

            var saved = File.ReadAllText(options.ConfigPath);
            StringAssert.Contains(saved, "copilot");
            var (definitions, faults) = AutomationConfig.Read(saved, Global);
            Assert.AreEqual(0, faults.Count, string.Join("; ", faults.Select(static fault => fault.Message)));
            AssertSame(definition, definitions.Single());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AssertSame(AutomationDefinition expected, AutomationDefinition actual)
    {
        Assert.AreEqual(expected with { Triggers = [], RunsOnTags = null }, actual with { Triggers = [], RunsOnTags = null });
        CollectionAssert.AreEqual(expected.RunsOnTags?.ToArray(), actual.RunsOnTags?.ToArray());
        CollectionAssert.AreEqual(expected.Triggers.Select(static trigger => trigger.Key).ToArray(), actual.Triggers.Select(static trigger => trigger.Key).ToArray());
    }
}
