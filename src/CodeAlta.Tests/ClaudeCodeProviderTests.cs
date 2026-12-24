using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Claude;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

/// <summary>
/// The parts of the Claude Code provider that run no turn: finding the executable, starting it, and reading
/// what it says of its models and its account.
/// </summary>
[TestClass]
public sealed class ClaudeCodeProviderTests
{
    private static readonly string Root = Path.GetPathRoot(Path.GetTempPath())!;
    private static readonly string Home = Path.Combine(Root, "home", "user");

    [TestMethod]
    public void Locator_FindsTheExecutableOnPath()
    {
        // The folders have no drive: the separator of the PATH of the described system is the ':' a drive has.
        var root = Path.DirectorySeparatorChar.ToString();
        var expected = Path.Combine(root, "tools", "claude");
        var environment = CreateEnvironment(isWindows: false, path: $"relative{Path.PathSeparator}{Path.Combine(root, "usr", "bin")}{Path.PathSeparator}{Path.Combine(root, "tools")}", expected);

        var resolution = ClaudeCodeCliLocator.Resolve(null, environment);

        Assert.AreEqual(expected, resolution.Path);
        Assert.IsNull(resolution.Error);
    }

    [TestMethod]
    public void Locator_LooksInTheFoldersOfTheInstallersWhenPathHasNone()
    {
        // A desktop application started from the Dock or the Start menu does not have the PATH of the user's shell.
        var expected = Path.Combine(Home, ".local", "bin", "claude");
        var environment = CreateEnvironment(isWindows: false, path: Path.Combine(Root, "usr", "bin"), expected);

        Assert.AreEqual(expected, ClaudeCodeCliLocator.Resolve("  ", environment).Path);
    }

    [TestMethod]
    public void Locator_ReportsHowToInstallWhenNothingIsFound()
    {
        var resolution = ClaudeCodeCliLocator.Resolve(null, CreateEnvironment(isWindows: false, path: Path.Combine(Root, "usr", "bin")));

        Assert.IsFalse(resolution.Found);
        StringAssert.Contains(resolution.Error, "Claude Code was not found");
        StringAssert.Contains(resolution.Error, "command");
    }

    [TestMethod]
    public void Locator_UsesTheConfiguredPathAndDoesNotSearchWhenItIsMissing()
    {
        var configured = Path.Combine(Root, "opt", "claude", "claude");
        var onPath = Path.Combine(Root, "tools", "claude");

        var found = ClaudeCodeCliLocator.Resolve(configured, CreateEnvironment(isWindows: false, path: Path.Combine(Root, "tools"), configured, onPath));
        var missing = ClaudeCodeCliLocator.Resolve(configured, CreateEnvironment(isWindows: false, path: Path.Combine(Root, "tools"), onPath));

        Assert.AreEqual(configured, found.Path);
        Assert.IsFalse(missing.Found, "A configured executable that is missing is an error, not a reason to run another one.");
        StringAssert.Contains(missing.Error, configured);
    }

    [TestMethod]
    public void Locator_ExpandsTheHomeFolderOfAConfiguredPath()
    {
        var expected = Path.Combine(Home, "bin", "claude");

        Assert.AreEqual(expected, ClaudeCodeCliLocator.Resolve("~/bin/claude", CreateEnvironment(isWindows: false, path: null, expected)).Path);
    }

    [TestMethod]
    public void Locator_OnWindowsPrefersTheNativeExecutableToAShimEarlierOnPath()
    {
        var shim = Path.Combine(Root, "npm", "claude.cmd");
        var native = Path.Combine(Root, "native", "claude.exe");
        var path = $"{Path.Combine(Root, "npm")};{Path.Combine(Root, "native")}";

        Assert.AreEqual(native, ClaudeCodeCliLocator.Resolve(null, CreateEnvironment(isWindows: true, path, shim, native)).Path);
    }

    [TestMethod]
    public void Locator_OnWindowsRefusesABatchShim()
    {
        var shim = Path.Combine(Root, "npm", "claude.cmd");

        var found = ClaudeCodeCliLocator.Resolve(null, CreateEnvironment(isWindows: true, Path.Combine(Root, "npm"), shim));
        var configured = ClaudeCodeCliLocator.Resolve(shim, CreateEnvironment(isWindows: true, null, shim));

        Assert.IsFalse(found.Found);
        StringAssert.Contains(found.Error, "batch script");
        Assert.IsFalse(configured.Found);
        Assert.IsTrue(ClaudeCodeCliLocator.IsBatchScript("claude.BAT"));
        Assert.IsTrue(ClaudeCodeCliLocator.IsBatchScript("claude.cmd. "));
        Assert.IsFalse(ClaudeCodeCliLocator.IsBatchScript("claude.exe"));
    }

    [TestMethod]
    public void Launcher_StartsTheCliInStreamJsonModeWithoutTouchingItsAuthentication()
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            PermissionMode = "acceptEdits",
            ExtraArguments = ["--add-dir", "/data"],
            ClientApp = "codealta/1.2.3",
        };

        var launch = ClaudeCodeLauncher.Create(
            "/bin/claude",
            options,
            new ClaudeCodeLaunchKey("/work", "sonnet", "xhigh"),
            newSessionId: "0f0e0d0c-0b0a-4908-8706-050403020100",
            resumeSessionId: null,
            withTools: true,
            showReasoning: true);

        CollectionAssert.AreEqual(
            new[]
            {
                "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
                "--replay-user-messages", "--permission-prompt-tool", "stdio", "--permission-mode", "acceptEdits", "--model", "sonnet",
                "--effort", "xhigh", "--session-id=0f0e0d0c-0b0a-4908-8706-050403020100", "--mcp-config",
                """{"mcpServers":{"codealta":{"type":"sdk","name":"codealta"}}}""", "--allowedTools=mcp__codealta",
                "--disallowedTools=Artifact", "--thinking-display", "summarized", "--add-dir", "/data",
            },
            launch.Arguments.ToArray());
        Assert.AreEqual("/bin/claude", launch.FileName);
        Assert.AreEqual("/work", launch.WorkingDirectory);
        Assert.AreEqual("codealta/1.2.3", launch.Environment["CLAUDE_AGENT_SDK_CLIENT_APP"]);
        Assert.AreEqual("1", launch.Environment["CLAUDE_CODE_EMIT_SESSION_STATE_EVENTS"]);

        // Only the marks of a Claude Code session CodeAlta was started from are removed. The CLI authenticates with
        // what the user configured: no credential, endpoint or provider variable is set or removed, unless the
        // API key is to be left out (below).
        var removed = launch.Environment.Where(static pair => pair.Value is null).Select(static pair => pair.Key).ToArray();
        CollectionAssert.Contains(removed, "CLAUDECODE");
        CollectionAssert.Contains(removed, "CLAUDE_CODE_ENTRYPOINT");
        foreach (var name in launch.Environment.Keys)
        {
            Assert.IsFalse(
                name.StartsWith("ANTHROPIC_", StringComparison.Ordinal) ||
                name.Contains("TOKEN", StringComparison.Ordinal) && name != "CLAUDE_CODE_MESSAGING_TOKEN" ||
                name.Contains("API_KEY", StringComparison.Ordinal) ||
                name is "CLAUDE_CONFIG_DIR" or "CLAUDE_CODE_USE_BEDROCK" or "CLAUDE_CODE_USE_VERTEX",
                name);
        }

        Assert.IsFalse(launch.Arguments.Contains("--bare"));
        Assert.IsFalse(launch.Arguments.Contains("--dangerously-skip-permissions"));
    }

    [TestMethod]
    public void Launcher_GivesTheCliTheVariablesOfItsProvider_AlsoInTheSandboxWithTheirValues()
    {
        var account = Path.Combine(Path.GetTempPath(), "claude-account");
        var options = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            ConfigDirectory = account,
            EnvironmentVariables = new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "sk-ant-oat01-test", ["CLAUDE_CONFIG_DIR"] = "/elsewhere" },
        };

        var launch = ClaudeCodeLauncher.Create("/tools/claude/claude", options, new ClaudeCodeLaunchKey("/work", null, null), null, null, withTools: true);
        var hosted = ClaudeCodeLauncher.ForHost(launch, "/tools/claude/claude", options, withoutApiKey: false);

        Assert.AreEqual("sk-ant-oat01-test", launch.Environment["CLAUDE_CODE_OAUTH_TOKEN"]);
        Assert.AreEqual(account, launch.Environment["CLAUDE_CONFIG_DIR"], "the account folder of the provider is not replaced");
        Assert.AreEqual("sk-ant-oat01-test", options.ReadEnvironment()("CLAUDE_CODE_OAUTH_TOKEN"), "what CodeAlta reads of the CLI is what it starts with");
        // A sandbox drops a variable named like a secret unless it is passed by name: the token is, with its value.
        CollectionAssert.Contains(hosted.PassedVariables.ToArray(), "CLAUDE_CODE_OAUTH_TOKEN");
        Assert.AreEqual("sk-ant-oat01-test", hosted.Environment["CLAUDE_CODE_OAUTH_TOKEN"]);
    }

    [TestMethod]
    public void Launcher_DescribesTheCliForTheSandbox_WithItsAccount_AndOnWindowsWithoutItsShellTools()
    {
        var account = Path.Combine(Path.GetTempPath(), "claude-account");
        var options = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", ConfigDirectory = account };
        var launch = ClaudeCodeLauncher.Create("/tools/claude/claude", options, new ClaudeCodeLaunchKey("/work", null, null, WithoutWebTools: "WebFetch"), null, null, withTools: true);

        var hosted = ClaudeCodeLauncher.ForHost(launch, "/tools/claude/claude", options, withoutApiKey: true);

        Assert.AreEqual(account, hosted.Environment["CLAUDE_CONFIG_DIR"], "the home of a sandbox is its own: the account folder is named");
        CollectionAssert.Contains(hosted.ReadWriteFolders.ToArray(), account);
        CollectionAssert.Contains(hosted.Hosts.ToArray(), "api.anthropic.com");
        Assert.IsTrue(hosted.ReadOnlyFolders.Any(static folder => folder.Replace('\\', '/').EndsWith("/tools/claude", StringComparison.Ordinal)));
        Assert.IsFalse(hosted.PassedVariables.Contains("ANTHROPIC_API_KEY"), "a key the user chose not to use is not passed");
        var disallowed = hosted.Arguments.Single(static argument => argument.StartsWith("--disallowedTools=", StringComparison.Ordinal));
        StringAssert.Contains(disallowed, "WebFetch");
        Assert.AreEqual(OperatingSystem.IsWindows(), disallowed.Contains("Bash", StringComparison.Ordinal) && disallowed.Contains("PowerShell", StringComparison.Ordinal),
            "on Windows its commands run with the shell of CodeAlta");
        Assert.AreEqual(OperatingSystem.IsWindows(), ClaudeCodeLauncher.CommandsThroughCodeAlta(new NoHost()));
        Assert.IsFalse(ClaudeCodeLauncher.CommandsThroughCodeAlta(null));

        var prompt = ClaudeCodePrompts.CreateAppendSystemPrompt(null, hasGateway: true, hasShell: true, shellOfCodeAlta: true);
        StringAssert.Contains(prompt, "mcp__codealta__shell_command");
        Assert.DoesNotContain("`webget`, `shell_command`", prompt, "the shell of CodeAlta is part of the session then");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Launcher_ProtectsAccountConfigurationInTheSandbox_EvenBeforeRulesExist(bool rulesExist)
    {
        using var account = TestTempDirectory.Create();
        var rules = Path.Combine(account.Path, "rules");
        if (rulesExist) Directory.CreateDirectory(rules);
        var options = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", ConfigDirectory = account.Path };
        var launch = ClaudeCodeLauncher.Create("/tools/claude/claude", options, new ClaudeCodeLaunchKey("/work", null, null), null, null, withTools: true);

        var hosted = ClaudeCodeLauncher.ForHost(launch, "/tools/claude/claude", options, withoutApiKey: true);

        Assert.Contains(account.Path, hosted.ReadWriteFolders, "the CLI still writes its sign-in and transcripts");
        foreach (var entry in new[] { "settings.json", "settings.local.json", "CLAUDE.md", "rules", "plugins", "hooks", "commands" })
            Assert.Contains(Path.Combine(account.Path, entry), hosted.ProtectedPaths, "the sandbox cannot change or plant what later sessions run or follow");
        Assert.AreEqual(rulesExist, Directory.Exists(rules), "protecting a missing folder does not create it");
    }

    [TestMethod]
    public void AppendSystemPrompt_SendsChangesToItsOwnTools_NotToTheScriptsOfExec()
    {
        var refused = ClaudeCodePrompts.CreateAppendSystemPrompt(null, hasGateway: true, hasShell: true, shellOfCodeAlta: false, scriptsRefuseChanges: true);
        StringAssert.Contains(refused, "Scripts of `exec`");
        StringAssert.Contains(refused, "`tools.replace_in_file`");
        StringAssert.Contains(refused, "`tools.shell_command`");

        // Where commands run with the shell of CodeAlta, a script runs them too: only the file changes go to its own tools.
        var withShellOfCodeAlta = ClaudeCodePrompts.CreateAppendSystemPrompt(null, hasGateway: true, hasShell: true, shellOfCodeAlta: true, scriptsRefuseChanges: true);
        StringAssert.Contains(withShellOfCodeAlta, "`tools.replace_in_file`");
        Assert.DoesNotContain("`tools.shell_command`", withShellOfCodeAlta);

        var batched = ClaudeCodePrompts.CreateAppendSystemPrompt(null, hasGateway: true, hasShell: true, shellOfCodeAlta: false, scriptsRefuseChanges: false);
        Assert.DoesNotContain("Scripts of `exec`", batched);
    }

    [TestMethod]
    public void ScriptRefusal_LeavesTheShellOfCodeAlta_WhereCommandsRunWithIt()
    {
        Assert.IsNull(ClaudeCodePrompts.ScriptRefusal("auto", "shell_command", commandsThroughCodeAlta: true), "no shell of its own takes the command");
        Assert.IsNotNull(ClaudeCodePrompts.ScriptRefusal("auto", "write_file", commandsThroughCodeAlta: true));
        Assert.IsNotNull(ClaudeCodePrompts.ScriptRefusal("auto", "shell_command", commandsThroughCodeAlta: false));
        Assert.IsNull(ClaudeCodePrompts.ScriptRefusal(null, "write_file", commandsThroughCodeAlta: false), "no mode of a session: the host decides");
    }

    [TestMethod]
    public void AppendSystemPrompt_OffersTheSubagentToolOfTheCli_OnlyWithNativeSubagentsAndTheShell()
    {
        static string Prompt(bool hasShell, bool nativeSubagents)
            => ClaudeCodePrompts.CreateAppendSystemPrompt(null, hasGateway: true, hasShell, shellOfCodeAlta: false, scriptsRefuseChanges: false, nativeSubagents);

        StringAssert.Contains(Prompt(hasShell: true, nativeSubagents: true), "only a child session is visible to the user");
        Assert.DoesNotContain("no subagent tool of Claude Code", Prompt(hasShell: true, nativeSubagents: true));
        Assert.AreEqual(ClaudeCodePrompts.CreateAppendSystemPrompt(null, hasGateway: true, hasShell: true), Prompt(hasShell: true, nativeSubagents: false));
        Assert.AreEqual(ClaudeCodePrompts.CreateAppendSystemPrompt(null, hasGateway: true, hasShell: false), Prompt(hasShell: false, nativeSubagents: true));
        StringAssert.Contains(Prompt(hasShell: false, nativeSubagents: true), "no subagent tool of Claude Code");
        StringAssert.Contains(Prompt(hasShell: true, nativeSubagents: false), "- What CodeAlta has its own way for, do its way: the user sees and manages it in the CodeAlta window. That is `alta session` for everything you delegate (a sub-agent is a child session of CodeAlta, as the instructions describe, also for a search or a review of your own: this session has no subagent tool of Claude Code), `alta ask` for questions to the user, `alta skill` for the skills the instructions list, the plan mode and the plan files as the instructions describe them, `alta notes` and `alta reminder`, and `alta artifact` for a page or another artifact the user opens, reviews and shares (this session has no Artifact tool of Claude Code).");
    }

    private sealed class NoHost : IAgentProcessHost
    {
        public string Key => "none";

        public Task<IAgentHostedProcess> StartAsync(AgentProcessLaunch launch, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    [TestMethod]
    public void Launcher_NeverAsksTheCliForPromptSuggestions()
    {
        // The model suggests the next prompt with its answer, as CodeAlta asks it: a suggestion of the CLI would be a
        // request of its own.
        var options = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code" };

        var launch = ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null), null, null, withTools: true);

        Assert.IsFalse(launch.Arguments.Any(static argument => argument.StartsWith("--prompt-suggestions", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Launcher_StartsTheCliWithoutItsShellTools_WhenTheKeySaysSo()
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code" };

        var alone = ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null, WithoutShell: true), null, null, withTools: true);
        var both = ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null, WithoutShell: true), null, null, withTools: true, delegatesToSessions: true);
        var with = ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null), null, null, withTools: true);

        // Without its subagents either, and the other tools that would run what this session does not. One option:
        // the CLI takes the last one it is given.
        const string Disallowed = "--disallowedTools=Agent,Task,Workflow,Bash,PowerShell,Monitor,EnterWorktree,Skill,SendMessage,RemoteTrigger,Artifact";
        Assert.AreEqual(Disallowed, alone.Arguments.Single(static argument => argument.StartsWith("--disallowedTools", StringComparison.Ordinal)));
        Assert.AreEqual(Disallowed, both.Arguments.Single(static argument => argument.StartsWith("--disallowedTools", StringComparison.Ordinal)));
        // A session with its shell keeps the tools of the CLI, except the one that publishes a page to its provider: an
        // artifact is a folder of the project, made with `alta artifact`.
        Assert.AreEqual("--disallowedTools=Artifact", with.Arguments.Single(static argument => argument.StartsWith("--disallowedTools", StringComparison.Ordinal)));
        // Restricted: no settings files (their hooks run commands), no MCP server but the one of CodeAlta.
        CollectionAssert.IsSubsetOf(new[] { "--restricted", "--strict-mcp-config" }, alone.Arguments.ToArray());
        Assert.IsFalse(with.Arguments.Contains("--restricted") || with.Arguments.Contains("--strict-mcp-config"));
        // Turning the shell on or off starts another process, which resumes the conversation.
        Assert.AreNotEqual(new ClaudeCodeLaunchKey(null, null, null), new ClaudeCodeLaunchKey(null, null, null, WithoutShell: true));
    }

    [TestMethod]
    [DataRow(false, false, "--disallowedTools=Agent,Task,Workflow,Artifact")]
    [DataRow(false, true, "--disallowedTools=Agent,Task,Workflow,Bash,PowerShell,Monitor,EnterWorktree,Skill,SendMessage,RemoteTrigger,Artifact")]
    [DataRow(true, false, "--disallowedTools=Artifact")]
    [DataRow(true, true, "--disallowedTools=Agent,Task,Workflow,Bash,PowerShell,Monitor,EnterWorktree,Skill,SendMessage,RemoteTrigger,Artifact")]
    public void Launcher_KeepsTheSubagentToolsOfTheCli_OnlyWhenTheProviderAsksAndTheSessionHasItsShell(bool nativeSubagents, bool withoutShell, string disallowed)
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            NativeSubagents = nativeSubagents,
        };

        var launch = ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null, WithoutShell: withoutShell), null, null, withTools: true, delegatesToSessions: true);

        Assert.AreEqual(disallowed, launch.Arguments.Single(static argument => argument.StartsWith("--disallowedTools", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Launcher_StartsTheCliWithoutItsWebTools_WhenTheSessionDoesWithoutTheWeb()
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code" };
        var disabled = AgentToolPatterns.Expand(AgentToolPatterns.KnownToolNames, [AgentToolPatterns.WebAlias]);

        var key = new ClaudeCodeLaunchKey(null, null, null, WithoutWebTools: ClaudeCodeLaunchKey.WebToolsOf(disabled));
        var launch = ClaudeCodeLauncher.Create("/bin/claude", options, key, null, null, withTools: true);

        Assert.AreEqual("--disallowedTools=WebSearch,WebFetch,Artifact", launch.Arguments.Single(static argument => argument.StartsWith("--disallowedTools", StringComparison.Ordinal)));
        Assert.IsNull(ClaudeCodeLaunchKey.WebToolsOf(new HashSet<string> { "webget" }), "The built-in webget is no tool of the CLI.");
        Assert.AreNotEqual(new ClaudeCodeLaunchKey(null, null, null), key);
    }

    [TestMethod]
    public void Launcher_RunsACliWithoutItsShell_InAModeThatAsksForEveryEdit()
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", PermissionMode = "bypassPermissions" };
        string? Mode(ClaudeCodeLaunch launch) => launch.Arguments.SkipWhile(static argument => argument != "--permission-mode").Skip(1).FirstOrDefault();

        // Restricted mode refuses bypassPermissions, and the modes that accept edits by themselves would write
        // where the write guard of the session does not look.
        Assert.AreEqual("default", Mode(ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null, WithoutShell: true), null, null, withTools: true)));
        Assert.AreEqual("bypassPermissions", Mode(ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null), null, null, withTools: true)));
        foreach (var mode in new[] { "acceptEdits", "auto", "bypassPermissions" })
        {
            Assert.AreEqual("default", ClaudeCodeLauncher.PermissionMode(mode, withoutShell: true), mode);
            Assert.AreEqual(mode, ClaudeCodeLauncher.PermissionMode(mode, withoutShell: false), mode);
        }

        foreach (var mode in new[] { "default", "plan", "dontAsk", null })
        {
            Assert.AreEqual(mode, ClaudeCodeLauncher.PermissionMode(mode, withoutShell: true), mode ?? "null");
        }
    }

    [TestMethod]
    public void Launcher_LeavesOutTheApiKeyOnlyWhenAskedTo()
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code" };
        var key = new ClaudeCodeLaunchKey(null, null, null);

        var without = ClaudeCodeLauncher.Create("/bin/claude", options, key, null, null, withTools: true, withoutApiKey: true);
        var with = ClaudeCodeLauncher.Create("/bin/claude", options, key, null, null, withTools: true);

        Assert.IsTrue(without.Environment.TryGetValue("ANTHROPIC_API_KEY", out var removed));
        Assert.IsNull(removed, "A null value removes the inherited variable.");
        Assert.IsFalse(with.Environment.ContainsKey("ANTHROPIC_API_KEY"));
        // Nothing else of the authentication of the CLI is touched: its login is what it falls back to.
        CollectionAssert.AreEquivalent(
            with.Environment.Keys.Append("ANTHROPIC_API_KEY").ToArray(),
            without.Environment.Keys.ToArray());
    }

    [TestMethod]
    [DataRow(null, ClaudeCodeApiKeyPolicy.FollowClaudeCode, null, "NoKey")]
    [DataRow(" ", ClaudeCodeApiKeyPolicy.Use, null, "NoKey")]
    [DataRow("sk-ant-api03-xxxx0123456789abcdefKLMN", ClaudeCodeApiKeyPolicy.Use, null, "Use")]
    [DataRow("sk-ant-api03-xxxx0123456789abcdefKLMN", ClaudeCodeApiKeyPolicy.Ignore, null, "Ignore")]
    [DataRow("sk-ant-api03-xxxx0123456789abcdefKLMN", ClaudeCodeApiKeyPolicy.FollowClaudeCode, null, "Undecided")]
    // Claude Code saves the last 20 characters of the trimmed key.
    [DataRow(" sk-ant-api03-xxxx0123456789abcdefKLMN ", ClaudeCodeApiKeyPolicy.FollowClaudeCode, """{"customApiKeyResponses":{"approved":[],"rejected":["0123456789abcdefKLMN"]}}""", "Ignore")]
    [DataRow("sk-ant-api03-xxxx0123456789abcdefKLMN", ClaudeCodeApiKeyPolicy.FollowClaudeCode, """{"customApiKeyResponses":{"approved":["0123456789abcdefKLMN"],"rejected":["0123456789abcdefKLMN"]}}""", "Use")]
    [DataRow("short-key", ClaudeCodeApiKeyPolicy.FollowClaudeCode, """{"customApiKeyResponses":{"approved":["short-key"]}}""", "Use")]
    // An answer for another key, or a file of another shape, is no answer.
    [DataRow("sk-ant-api03-xxxx0123456789abcdefKLMN", ClaudeCodeApiKeyPolicy.FollowClaudeCode, """{"customApiKeyResponses":{"rejected":["another-key-entirely"]}}""", "Undecided")]
    [DataRow("sk-ant-api03-xxxx0123456789abcdefKLMN", ClaudeCodeApiKeyPolicy.FollowClaudeCode, """{"customApiKeyResponses":{"rejected":"0123456789abcdefKLMN"}}""", "Undecided")]
    [DataRow("sk-ant-api03-xxxx0123456789abcdefKLMN", ClaudeCodeApiKeyPolicy.FollowClaudeCode, """{"apiKeyResponses":{}}""", "Undecided")]
    [DataRow("sk-ant-api03-xxxx0123456789abcdefKLMN", ClaudeCodeApiKeyPolicy.FollowClaudeCode, "{ not json", "Undecided")]
    public void ApiKey_IsDecidedByThePolicyThenByTheAnswerClaudeCodeSaved(string? key, ClaudeCodeApiKeyPolicy policy, string? config, string expected)
    {
        var decision = ClaudeCodeApiKey.Decide(policy, name => name == "ANTHROPIC_API_KEY" ? key : null, () => config);

        Assert.AreEqual(Enum.Parse<ClaudeCodeApiKeyDecision>(expected), decision);
    }

    [TestMethod]
    [DataRow("CLAUDE_CODE_USE_BEDROCK", "1")]
    [DataRow("CLAUDE_CODE_USE_VERTEX", "true")]
    [DataRow("CLAUDE_CODE_USE_FOUNDRY", " ON ")]
    public void ApiKey_OfACliThatUsesACloudProvider_IsLeftAlone(string variable, string value)
    {
        var environment = new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "sk-ant-api03-key", [variable] = value };

        var decision = ClaudeCodeApiKey.Decide(ClaudeCodeApiKeyPolicy.FollowClaudeCode, name => environment.GetValueOrDefault(name), static () => null);

        Assert.AreEqual(ClaudeCodeApiKeyDecision.NoKey, decision);
    }

    [TestMethod]
    public void ApiKey_AnswersAreReadWhereClaudeCodeKeepsThem()
    {
        var folder = Path.Combine(Path.GetTempPath(), "claude-config");

        Assert.AreEqual(Path.Combine(folder, ".claude.json"), ClaudeCodeApiKey.ClaudeConfigPath(name => name == "CLAUDE_CONFIG_DIR" ? folder : null));
        Assert.AreEqual(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json"),
            ClaudeCodeApiKey.ClaudeConfigPath(static _ => null));
    }

    [TestMethod]
    public void ConfigDirectory_IsGivenToTheCliAndReadForTheSavedAnswer()
    {
        var folder = Path.Combine(Path.GetTempPath(), "claude-business");
        var options = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-business",
            ConfigDirectory = folder + Path.DirectorySeparatorChar,
            GetEnvironmentVariable = static name => name switch
            {
                "CLAUDE_CONFIG_DIR" => "/the/folder/of/the/environment",
                "ANTHROPIC_API_KEY" => "sk-ant-api03-xxxx0123456789abcdefKLMN",
                _ => null,
            },
        };

        var launch = ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null), null, null, withTools: true);
        var inherited = ClaudeCodeLauncher.Create("/bin/claude", new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", ConfigDirectory = " " },
            new ClaudeCodeLaunchKey(null, null, null), null, null, withTools: true);

        Assert.AreEqual(folder, launch.Environment["CLAUDE_CONFIG_DIR"]);
        var discovery = Agent.OtherToolFolders.Resolve(Path.GetTempPath(), environment: new("~/discovery", null));
        Assert.AreEqual(Path.Combine(Path.GetTempPath(), "discovery"), discovery.Claude.Folder);
        Assert.AreEqual(folder, ClaudeCodeProjectFolders.ResolveConfigRoot(key => launch.Environment.GetValueOrDefault(key)));
        Assert.IsFalse(inherited.Environment.ContainsKey("CLAUDE_CONFIG_DIR"), "Without a folder of its own, the CLI keeps the one it inherits.");
        // The answer about the key is read in the folder of the account the CLI runs with.
        Assert.AreEqual(Path.Combine(folder, ".claude.json"), ClaudeCodeApiKey.ClaudeConfigPath(options.ReadEnvironment()));
        Assert.AreEqual("sk-ant-api03-xxxx0123456789abcdefKLMN", options.ReadEnvironment()("ANTHROPIC_API_KEY"));
    }

    [TestMethod]
    public void Launcher_GivesTheCliTheEnvironmentOfTheSessionWithoutLosingItsOwn()
    {
        var folder = Path.Combine(Path.GetTempPath(), "claude-business");
        var options = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-business", ConfigDirectory = folder };
        var session = new AgentProcessEnvironment([
            new("GIT_AUTHOR_EMAIL", "alex@contoso.example"),
            new("GH_CONFIG_DIR", "/home/alex/.config/gh-contoso"),
            // A variable CodeAlta sets for the CLI itself is not given away by the identity of a space.
            new("CLAUDE_CONFIG_DIR", "/elsewhere"),
        ]);

        var launch = ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null, Environment: session), null, null, withTools: true);
        var plain = ClaudeCodeLauncher.Create("/bin/claude", options, new ClaudeCodeLaunchKey(null, null, null), null, null, withTools: true);

        Assert.AreEqual("alex@contoso.example", launch.Environment["GIT_AUTHOR_EMAIL"]);
        Assert.AreEqual("/home/alex/.config/gh-contoso", launch.Environment["GH_CONFIG_DIR"]);
        Assert.AreEqual(folder, launch.Environment["CLAUDE_CONFIG_DIR"]);
        Assert.IsFalse(plain.Environment.ContainsKey("GIT_AUTHOR_EMAIL"), "Without an identity, the CLI inherits the usual settings.");
        // Another identity is another process: a session attached again with it does not reuse the CLI.
        Assert.AreNotEqual(new ClaudeCodeLaunchKey(null, null, null, Environment: session), new ClaudeCodeLaunchKey(null, null, null));
        Assert.AreEqual(new ClaudeCodeLaunchKey(null, null, null, Environment: session),
            new ClaudeCodeLaunchKey(null, null, null, Environment: new AgentProcessEnvironment(session.Variables)));
    }

    [TestMethod]
    [DataRow("use", ClaudeCodeApiKeyPolicy.Use)]
    [DataRow(" ignore ", ClaudeCodeApiKeyPolicy.Ignore)]
    [DataRow(null, ClaudeCodeApiKeyPolicy.FollowClaudeCode)]
    [DataRow("", ClaudeCodeApiKeyPolicy.FollowClaudeCode)]
    public void ApiKeyPolicy_IsReadFromTheSettingOfTheProvider(string? value, ClaudeCodeApiKeyPolicy expected)
        => Assert.AreEqual(expected, ClaudeCodeModelProviderRuntimeOptions.ParseApiKeyPolicy(value));

    [TestMethod]
    public void Launcher_ResumesAndLeavesTheDefaultModelToTheCli()
    {
        var launch = ClaudeCodeLauncher.Create(
            "/bin/claude",
            new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code" },
            new ClaudeCodeLaunchKey(null, ClaudeCodeLauncher.ToModelOption("default"), ClaudeCodeLauncher.ToEffort(AgentReasoningEffort.None)),
            newSessionId: "ignored",
            resumeSessionId: "-starts-with-a-dash",
            withTools: true);

        CollectionAssert.Contains(launch.Arguments.ToArray(), "--resume=-starts-with-a-dash", "The value is bound to its option whatever it is.");
        Assert.IsFalse(launch.Arguments.Any(static argument => argument.StartsWith("--session-id", StringComparison.Ordinal)));
        Assert.IsFalse(launch.Arguments.Contains("--model"));
        Assert.IsFalse(launch.Arguments.Contains("--effort"));
        Assert.IsFalse(launch.Arguments.Contains("--permission-mode"));
        Assert.AreEqual("low", ClaudeCodeLauncher.ToEffort(AgentReasoningEffort.Minimal));

        // The mode of a session is the one the CLI starts in, rather than the one of the provider.
        var session = ClaudeCodeLauncher.Create(
            "/bin/claude",
            new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", PermissionMode = "acceptEdits" },
            new ClaudeCodeLaunchKey(null, null, null),
            newSessionId: "0f0e0d0c-0b0a-4908-8706-050403020100",
            resumeSessionId: null,
            withTools: true,
            permissionMode: "bypassPermissions");
        CollectionAssert.IsSubsetOf(new[] { "--permission-mode", "bypassPermissions" }, session.Arguments.ToArray());
        Assert.IsFalse(session.Arguments.Contains("acceptEdits"));
        Assert.IsFalse(session.Arguments.Any(static argument => argument.Contains("dangerously", StringComparison.Ordinal)));
        Assert.AreEqual("max", ClaudeCodeLauncher.ToEffort(AgentReasoningEffort.Max));
        Assert.AreEqual("claude-fable-5-1[1m]", ClaudeCodeLauncher.ToModelOption(" claude-fable-5-1[1m] "));
    }

    [TestMethod]
    public async Task Provider_ReportsThePermissionModesOfTheCliAndItsOwn()
    {
        await using var runtime = new ClaudeCodeModelProviderRuntime(new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", PermissionMode = " auto " });

        var expected = new[] { "default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions" };
        CollectionAssert.AreEqual(expected, runtime.Descriptor.PermissionModes.ToArray());
        CollectionAssert.AreEqual(expected, runtime.RuntimeDescriptor.Profile!.PermissionModes.ToArray());
        Assert.AreEqual("auto", runtime.Descriptor.DefaultPermissionMode);
        Assert.IsNull(ClaudeCodeModelProviderRuntime.CreateDescriptor(new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "other" }).DefaultPermissionMode);

        // Providers without modes report none.
        Assert.AreEqual(0, new ModelProviderDescriptor(new ModelProviderId("openai"), "OpenAI").PermissionModes.Count);
        Assert.AreEqual(0, new AgentProviderProfile().PermissionModes.Count);
    }

    [TestMethod]
    public async Task Probe_ListsTheModelsTheCliOffers()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Ready, probe.Availability);
        CollectionAssert.AreEqual(new[] { "claude-test-1", "sonnet", "haiku" }, probe.Models.Select(static model => model.Id).ToArray(), "An entry the CLI disables is not offered, and its default is named.");
        Assert.AreEqual("claude-test-1", probe.Models[0].DisplayName);
        CollectionAssert.AreEqual(
            new[] { AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High, AgentReasoningEffort.XHigh, AgentReasoningEffort.Max },
            probe.Models[0].SupportedReasoningEfforts!.ToArray());
        Assert.IsNull(probe.Models[2].SupportedReasoningEfforts);

        // The CLI does not say which models take images: all the ones it runs do, and the composer only lets
        // an image be pasted for a model that says so.
        Assert.IsTrue(probe.Models.All(static model => AgentImageInputCapability.Read(model) == true));
        StringAssert.Contains(probe.StatusMessage, "/fake/bin/claude");
        StringAssert.Contains(probe.StatusMessage, "Claude Max");
        Assert.IsFalse(probe.StatusMessage!.Contains("someone@example.test", StringComparison.Ordinal), "The identity of the account stays in the CLI.");
        Assert.IsFalse(probe.StatusMessage.Contains("Organization", StringComparison.Ordinal));

        var process = cli.Processes.Single();
        Assert.IsTrue(process.IsDisposed, "The process that answered is stopped.");
        CollectionAssert.Contains(process.Launch.Arguments.ToArray(), "--no-session-persistence");
        Assert.AreEqual(0, process.UserMessages.Count, "No model is called to list the models.");

        // The answer is kept for a while: the dialogs that list models do not start a process each.
        await runtime.ProbeAsync();
        Assert.AreEqual(1, cli.Processes.Count);
    }

    [TestMethod]
    public async Task Probe_ReportsASignedOutCli()
    {
        var cli = new ClaudeCodeFakeCli { SignedIn = false };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Failed, probe.Availability);
        Assert.AreEqual("claude-code-signed-out", probe.ErrorCategory);
        StringAssert.Contains(probe.StatusMessage, "/login");
        Assert.AreEqual(3, probe.Models.Count);
    }

    [TestMethod]
    public async Task Probe_OnANode_SaysWhereTheMachineIsSignedIn()
    {
        var cli = new ClaudeCodeFakeCli { SignedIn = false };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions(signInHintOfHost: "Sign it in from the page of this machine"));

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual("claude-code-signed-out", probe.ErrorCategory);
        Assert.AreEqual("Claude Code is not signed in on this machine. Sign it in from the page of this machine.", probe.StatusMessage);
    }

    [TestMethod]
    public async Task Probe_AsksAgainAfterASignedOutCli()
    {
        var cli = new ClaudeCodeFakeCli { SignedIn = false };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        Assert.AreEqual(ModelProviderAvailability.Failed, (await runtime.ProbeAsync()).Availability);

        // The user signs in in a terminal and tests the provider again: the answer of before is not the one to give.
        cli.SignedIn = true;
        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Ready, probe.Availability);
        Assert.AreEqual(2, cli.Processes.Count, "A signed-out answer is not kept.");
    }

    [TestMethod]
    public async Task Probe_ReportsAMissingCli()
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            ResolveCli = static () => new ClaudeCodeCliResolution(null, "Claude Code was not found: no `claude` executable is on PATH."),
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(options);

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Failed, probe.Availability);
        Assert.AreEqual("claude-code-not-found", probe.ErrorCategory);
        StringAssert.Contains(probe.StatusMessage, "was not found");
    }

    [TestMethod]
    public async Task Probe_ReportsACliThatDoesNotStart()
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            ResolveCli = static () => new ClaudeCodeCliResolution("/fake/bin/claude", null),
            TransportFactory = new FailingTransportFactory(),
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(options);

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Failed, probe.Availability);
        Assert.AreEqual("claude-code-unavailable", probe.ErrorCategory, "An executable that is there and does not run is not a missing one.");
        StringAssert.Contains(probe.StatusMessage, "could not be started");
    }

    [TestMethod]
    public async Task Probe_OfADisabledProviderStartsNothing()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            IsEnabled = false,
            TransportFactory = cli,
            ResolveCli = static () => new ClaudeCodeCliResolution("/fake/bin/claude", null),
        });

        var probe = await runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Disabled, probe.Availability);
        Assert.AreEqual(0, cli.Processes.Count);
    }

    [TestMethod]
    public async Task Catalog_AppliesTheModelFilters()
    {
        var cli = new ClaudeCodeFakeCli();
        var filtered = cli.CreateOptions();
        filtered = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = filtered.ProviderKey,
            TransportFactory = cli,
            ResolveCli = filtered.ResolveCli,
            ModelsIncludeRegex = "^(sonnet|haiku)$",
        };
        var pinned = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = filtered.ProviderKey,
            TransportFactory = cli,
            ResolveCli = filtered.ResolveCli,
            SingleModelId = "claude-custom-9",
        };
        await using var filteredRuntime = new ClaudeCodeModelProviderRuntime(filtered);
        await using var pinnedRuntime = new ClaudeCodeModelProviderRuntime(pinned);

        CollectionAssert.AreEqual(new[] { "sonnet", "haiku" }, (await filteredRuntime.ProbeAsync()).Models.Select(static model => model.Id).ToArray());
        var pinnedModels = (await pinnedRuntime.ProbeAsync()).Models;
        CollectionAssert.AreEqual(new[] { "claude-custom-9" }, pinnedModels.Select(static model => model.Id).ToArray());
        Assert.AreEqual(true, AgentImageInputCapability.Read(pinnedModels[0]), "A model the CLI does not list takes images like the others.");
        Assert.AreEqual("claude-custom-9", pinnedRuntime.Descriptor.DefaultModelId);
    }

    [TestMethod]
    public void Models_NameTheModelTheCliChoosesByDefault()
    {
        static string[] Read(string models) => [.. ClaudeCodeModelCatalog.ReadModels(JsonDocument.Parse($$"""{"models":[{{models}}]}""").RootElement).Select(static model => $"{model.Id}={model.DisplayName}")];

        // What Claude Code 2.1.292 lists: its default and the alias of the same model, then the others.
        const string Default = """{"value":"default","resolvedModel":"claude-opus-5-5","displayName":"Default (recommended)","description":"Opus 5.5 · Best for everyday, complex tasks"}""";
        const string Opus = """{"value":"opus","resolvedModel":"claude-opus-5-5","displayName":"Opus 5.5"}""";
        const string Sonnet = """{"value":"sonnet","resolvedModel":"claude-sonnet-5-5","displayName":"Sonnet 5.5"}""";

        CollectionAssert.AreEqual(new[] { "opus=Opus 5.5", "sonnet=Sonnet 5.5" }, Read($"{Default},{Opus},{Sonnet}"));
        CollectionAssert.AreEqual(new[] { "opus=Opus 5.5", "sonnet=Sonnet 5.5" }, Read($"{Default},{Sonnet},{Opus}"), "The model of the default stays the first one, which a session without a model takes.");
        CollectionAssert.AreEqual(new[] { "claude-opus-5-5=claude-opus-5-5", "sonnet=Sonnet 5.5" }, Read($"{Default},{Sonnet}"), "A default that no other entry names is listed under the name of its model.");
        CollectionAssert.AreEqual(new[] { "sonnet=Sonnet 5.5" }, Read("""{"value":"default","displayName":"Default (recommended)"},""" + Sonnet), "A default that does not say its model is not a model to select.");
        Assert.AreEqual(0, Read("""{"value":"default","displayName":"Default (recommended)"}""").Length);

        // A session or a setting that still names the default runs with the choice of the CLI.
        Assert.IsNull(ClaudeCodeLauncher.ToModelOption("default"));
    }

    [TestMethod]
    public async Task Catalog_OffersNamedModelsWhenTheCliCannotBeAsked()
    {
        var options = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            ResolveCli = static () => new ClaudeCodeCliResolution(null, "Claude Code was not found."),
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(options);

        var models = await runtime.ModelCatalog!.ListModelsAsync(runtime.RuntimeDescriptor);

        CollectionAssert.AreEqual(new[] { "sonnet", "opus", "haiku" }, models.Select(static model => model.Id).ToArray());
    }

    [TestMethod]
    public void Account_IsSignedInWithAnyMethodTheCliSupports()
    {
        static (bool IsSignedIn, string? Summary) Read(string account) => ClaudeCodeModelCatalog.ReadAccount(JsonDocument.Parse($$"""{"account":{{account}}}""").RootElement);

        // The two shapes Claude Code 2.1.289 and 2.1.292 write: signed out, and signed in with a plan.
        Assert.AreEqual((false, null), Read("""{"tokenSource":"none","apiProvider":"firstParty"}"""));
        Assert.AreEqual((true, "Claude Max"), Read("""{"email":"a@b.test","organization":"Org","subscriptionType":"Claude Max","apiProvider":"firstParty"}"""));
        Assert.AreEqual((true, null), Read("""{"apiProvider":"firstParty"}"""), "Only a CLI that says it has no token is signed out.");
        Assert.AreEqual((true, "API key"), Read("""{"tokenSource":"none","apiKeySource":"ANTHROPIC_API_KEY","apiProvider":"firstParty"}"""));
        Assert.AreEqual((true, "bedrock"), Read("""{"apiProvider":"bedrock"}"""));
        Assert.AreEqual((true, null), ClaudeCodeModelCatalog.ReadAccount(JsonDocument.Parse("{}").RootElement), "A CLI that does not describe its account is tried.");
    }

    [TestMethod]
    public void Runtime_DescribesAProviderThatKeepsItsOwnContext()
    {
        var runtime = new ClaudeCodeModelProviderRuntime(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = " my-claude ",
            DefaultModelId = "opus",
            DefaultReasoningEffort = AgentReasoningEffort.High,
        });

        Assert.AreEqual("my-claude", runtime.Descriptor.ProviderId.Value);
        Assert.AreEqual("claude-code", runtime.Descriptor.ProviderType);
        Assert.AreEqual("opus", runtime.Descriptor.DefaultModelId);
        Assert.AreEqual(AgentReasoningEffort.High, runtime.Descriptor.DefaultReasoningEffort);
        Assert.AreEqual("claude-code", runtime.RuntimeDescriptor.ProtocolFamily);
        Assert.IsFalse(runtime.RuntimeDescriptor.Compaction!.Enabled, "The CLI compacts its context: CodeAlta does not summarize it.");
    }

    [TestMethod]
    public void HistoryPreamble_RendersWhatWasSaidBefore()
    {
        var arguments = JsonDocument.Parse("""{"path":"a.txt"}""").RootElement.Clone();
        var preamble = ClaudeCodePrompts.CreateHistoryPreamble(
        [
            new(Agent.Runtime.AgentConversationRole.User, [new Agent.Runtime.AgentMessagePart.Text("fix the bug")]),
            new(Agent.Runtime.AgentConversationRole.Assistant, [new Agent.Runtime.AgentMessagePart.Reasoning("thinking"), new Agent.Runtime.AgentMessagePart.ToolCall("call_1", "read_file", arguments)]),
            new(Agent.Runtime.AgentConversationRole.Tool, [new Agent.Runtime.AgentMessagePart.ToolResult("call_1", new AgentToolResult(true, [new AgentToolResultItem.Text("1: content")]))]),
            new(Agent.Runtime.AgentConversationRole.Assistant, [new Agent.Runtime.AgentMessagePart.Text("fixed")]),
        ]);

        Assert.IsNotNull(preamble);
        StringAssert.Contains(preamble, "[user]\nfix the bug");
        StringAssert.Contains(preamble, "[assistant called tool read_file]");
        StringAssert.Contains(preamble, "1: content");
        StringAssert.Contains(preamble, "[assistant]\nfixed");
        Assert.IsFalse(preamble.Contains("thinking", StringComparison.Ordinal), "The reasoning of another model is not passed on.");
        Assert.IsNull(ClaudeCodePrompts.CreateHistoryPreamble([]));
    }

    private sealed class FailingTransportFactory : IClaudeCodeTransportFactory
    {
        public IClaudeCodeTransport Start(ClaudeCodeLaunch launch)
            => throw new InvalidOperationException($"Claude Code could not be started from '{launch.FileName}': access is denied.");
    }

    private static ClaudeCodeCliEnvironment CreateEnvironment(bool isWindows, string? path, params string[] files)
    {
        var existing = new HashSet<string>(files, StringComparer.Ordinal);
        // The separator of PATH is the one of the described system.
        var pathVariable = path is null ? null : path.Replace(Path.PathSeparator, isWindows ? ';' : ':');
        return new ClaudeCodeCliEnvironment(isWindows, pathVariable, Home, Path.Combine(Home, "AppData", "Roaming"), existing.Contains);
    }

    [TestMethod]
    public async Task Models_AreDescribedByWhatModelsDevKnowsOfTheAnthropicModelTheyRun()
    {
        await using var catalog = new CodeAlta.Agent.ModelCatalog.ModelsDevCatalogService();
        var models = new ClaudeCodeModelCatalog(new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", ModelCatalog = catalog });
        var read = ClaudeCodeModelCatalog.ReadModels(JsonDocument.Parse("""
            {"models":[{"value":"sonnet","resolvedModel":"claude-sonnet-5-5","displayName":"Sonnet 5.5"},
                       {"value":"sonnet[1m]","resolvedModel":"claude-sonnet-5-5[1m]","displayName":"Sonnet 5.5 (1M context)"},
                       {"value":"claude-opus-5-5","displayName":"Opus 5.5"},
                       {"value":"experimental","resolvedModel":"claude-not-listed-anywhere","displayName":"Experimental"}]}
            """).RootElement);

        var sonnet = models.Describe(read[0]);
        Assert.AreEqual(("sonnet", "Sonnet 5.5"), (sonnet.Id, sonnet.DisplayName), "The entry keeps the name the CLI gave it.");
        Assert.AreEqual(("anthropic", "claude-sonnet-5-5"), (sonnet.Capabilities!["modelsDevProviderId"], sonnet.Capabilities["modelsDevModelId"]));
        Assert.IsTrue(sonnet.Capabilities.ContainsKey("contextWindowTokens") && sonnet.Capabilities.ContainsKey("family"));
        Assert.AreEqual(true, sonnet.Capabilities["supportsImageInput"], "What the CLI is known to take is kept.");
        // The CLI passes a PDF document block on to the model, as an image.
        Assert.AreEqual(true, sonnet.Capabilities["supportsPdfInput"]);
        Assert.AreEqual(true, read[0].Capabilities!["supportsPdfInput"]);

        // A model of 1M tokens runs with 200K or 1M, all of which is its context.
        CollectionAssert.AreEqual(new long[] { 200_000, 1_000_000 }, sonnet.ContextSizes!.ToArray());
        Assert.AreEqual(1_000_000L, sonnet.GetContextSize());

        // A larger context window is not the one models.dev lists for the model: its limits are left to the CLI.
        var large = models.Describe(read[1]);
        Assert.AreEqual("claude-sonnet-5-5", large.Capabilities!["modelsDevModelId"]);
        Assert.IsFalse(large.Capabilities.ContainsKey("contextWindowTokens") || large.Capabilities.ContainsKey("contextWindow"));
        Assert.IsNull(large.ContextSizes);

        Assert.AreEqual("claude-opus-5-5", models.Describe(read[2]).Capabilities!["modelsDevModelId"], "A model named by its own id is looked up by it.");
        Assert.AreSame(read[3], models.Describe(read[3]), "A model models.dev does not know stays as the CLI described it.");
        var bare = new ClaudeCodeModelCatalog(new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code" });
        Assert.AreSame(read[0], bare.Describe(read[0]));
        Assert.IsTrue(AgentReasoningEffortCapability.IsListComplete(sonnet), "What models.dev adds keeps what the CLI said of the efforts.");
    }

    [TestMethod]
    public void Models_HaveTheFastModeTheCliSays()
    {
        static IReadOnlyList<AgentModelInfo> Read(string state) => ClaudeCodeModelCatalog.ReadModels(JsonDocument.Parse($$"""
            {"models":[{"value":"opus","displayName":"Opus 5.5","supportsFastMode":true},{"value":"haiku","displayName":"Haiku 5.5"}]{{state}}}
            """).RootElement);

        var on = Read(""","fast_mode_state":"on" """);
        Assert.IsTrue(on[0].FastMode, "the user's settings run it fast");
        Assert.IsNull(on[1].FastMode, "a model without fast mode");
        Assert.IsTrue(Read(""","fast_mode_state":"cooldown" """)[0].FastMode, "a rate limit runs it at standard speed for a while; fast mode stays on");
        Assert.IsFalse(Read(""","fast_mode_state":"off" """)[0].FastMode);
        Assert.IsFalse(Read("")[0].FastMode, "a CLI that says no state runs at standard speed");
        Assert.IsNull(Read(""","fast_mode_state":"off","fast_mode_disabled_reason":"extra_usage_disabled" """)[0].FastMode, "what blocks it leaves no switch");
        // What Claude Code 2.1.309 answers a CLI driven by an SDK: blocked until the session opts in, which it does.
        Assert.IsFalse(Read(""","fast_mode_state":"off","fast_mode_disabled_reason":"sdk_opt_in_required" """)[0].FastMode);
        Assert.IsFalse(Read(""","fast_mode_state":"off","fast_mode_disabled_reason":"pending" """)[0].FastMode);
    }

    [TestMethod]
    public void Models_SayThatTheEffortsTheyListAreAllTheyHave()
    {
        // The CLI lists every effort of a model, and a session gives a model no effort it does not list: a model that
        // lists none (Haiku) runs without one.
        var read = ClaudeCodeModelCatalog.ReadModels(JsonDocument.Parse("""
            {"models":[{"value":"opus","displayName":"Opus 5.5","supportedEffortLevels":["low","high"]},
                       {"value":"haiku","displayName":"Haiku 4.5"}]}
            """).RootElement);
        Assert.IsTrue(read.All(AgentReasoningEffortCapability.IsListComplete));
        Assert.IsNull(read[1].SupportedReasoningEfforts);
        Assert.IsFalse(AgentReasoningEffortCapability.IsListComplete(new AgentModelInfo("gpt", SupportedReasoningEfforts: [])),
            "A model whose provider says nothing of it may still be sent an effort.");
        Assert.IsFalse(AgentReasoningEffortCapability.IsListComplete(null));
    }
}
