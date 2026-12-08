using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using CodeAlta.Tui.Frontend.Commands;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Tui.Views;
using Tomlyn;
using Tomlyn.Model;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ArchitectureGuardrailTests
{
    [TestMethod]
    public void ReleaseTests_KeepOneRunWithFailureOnlyGitHubSummary()
    {
        var configuration = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(Path.Combine(GetSourceRoot(), "dotnet-releaser.toml")))!;
        Assert.IsTrue(configuration.TryGetValue("test", out var testConfiguration), "Configure CI test reporting explicitly.");
        var tests = (TomlTable)testConfiguration!;
        Assert.IsFalse(tests.TryGetValue("enable", out var enabled) && enabled is false, "Do not disable tests.");
        Assert.AreEqual(false, tests["run_tests"], "Replace the default invocation, rather than running tests twice.");
        var runs = (TomlTableArray)tests["runs"];
        Assert.HasCount(1, runs);
        var arguments = ((TomlArray)runs[0]["args"]).Cast<string>().ToArray();
        // dotnet-releaser adds --logger GitHubActions first. The last logger wins in VSTest;
        // a .runsettings file alone would lose its configuration to that command-line logger.
        CollectionAssert.AreEqual(new[]
        {
            "--logger",
            "GitHubActions;summary-include-passed=false;summary-include-skipped=false",
        }, arguments);
    }

    // What may call a turn executor: the request executor of a session, which a confidential session passes through its
    // boundary, the decorators of that executor, and providers that call the executor of another protocol for one request.
    // A new caller would send a conversation outside the boundary: it goes through the session, or refuses confidential
    // sessions (as side questions do) and is added here with that check.
    private static readonly string[] AllowedTurnExecutorCallers =
    [
        "CodeAlta.Agent/Runtime/AgentSession.cs",
        "CodeAlta.Agent/Runtime/ProviderBoundaryTurnExecutor.cs",
        "CodeAlta.Agent/Runtime/ProviderRequestGatedTurnExecutor.cs",
        "CodeAlta.Agent/Runtime/Compaction/AgentTurnExecutorCompactionSummaryExecutor.cs",
        "CodeAlta.Agent.Claude/ClaudeCodeTurnExecutor.cs",
        "CodeAlta.Agent.Copilot/CopilotDirectTurnExecutor.cs",
        "CodeAlta.Agent.Mistral/MistralResponsesTurnExecutor.cs",
        "CodeAlta.Agent.Xai/XaiDirectTurnExecutor.cs",
        "CodeAlta.Orchestration/Runtime/AgentHub.SideQuestion.cs",
        "CodeAlta.Plugin.Acp/AcpTurnExecutor.cs",
        "CodeAlta.Plugin.CodexCli/CodexCliTurnExecutor.cs",
        "CodeAlta.Plugin.CopilotSdk/CopilotSdkTurnExecutor.cs",
    ];

    [TestMethod]
    public void TurnExecutors_AreCalledOnlyWhereTheBoundaryOfAConfidentialSessionApplies()
    {
        var sourceRoot = GetSourceRoot();
        var call = new Regex(@"\.Execute(Standalone)?TurnAsync\(", RegexOptions.CultureInvariant);
        var offenders = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(sourceRoot, path).Replace('\\', '/'))
            .Where(static path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal))
            .Where(static path => !path.Split('/')[0].EndsWith(".Tests", StringComparison.Ordinal) && !path.StartsWith("CodeAlta.Benchmarks/", StringComparison.Ordinal)
                && !path.StartsWith("CodeAlta.Evals/", StringComparison.Ordinal) && !path.StartsWith("TestSupport/", StringComparison.Ordinal)
                && !path.StartsWith("prototypes/", StringComparison.Ordinal) && !path.StartsWith("CodeAlta.Tests.", StringComparison.Ordinal))
            .Where(path => call.IsMatch(File.ReadAllText(Path.Combine(sourceRoot, path))))
            .Except(AllowedTurnExecutorCallers, StringComparer.Ordinal)
            .ToArray();

        Assert.IsEmpty(offenders, "These files call a turn executor directly, outside the boundary of confidential sessions: " + string.Join(", ", offenders));
    }

    // The files that still start a process by themselves. Each one moves to CodeAlta.Core/Processes (ProcessRunner for a
    // command whose result is waited for) and leaves this list, which only shrinks: nothing is added to it.
    private static readonly string[] ProcessStartsNotYetMoved =
    [
        "CodeAlta.Acp/AcpInstaller.cs",
        "CodeAlta.Acp/AcpProcess.cs",
        "CodeAlta.Agent.Claude/ClaudeCodeCliVersion.cs",
        "CodeAlta.Agent.Claude/ClaudeCodeCloud.cs",
        "CodeAlta.Agent.Claude/ClaudeCodeTransport.cs",
        "CodeAlta.Agent.OpenAI/Codex/CodexAccountUsage.cs",
        "CodeAlta.Agent/AntigravityAccountUsage.cs",
        "CodeAlta.Agent/Runtime/Tools/AgentBuiltInToolFactory.cs",
        "CodeAlta.Artifacts/ArtifactBrowserServer.cs",
        "CodeAlta.Browser/Launch/BrowserProcess.cs",
        "CodeAlta.Catalog/Bootstrap/GitService.cs",
        "CodeAlta.Catalog/Secrets/MasterKeySecretProtector.cs",
        "CodeAlta.Catalog/Worktrees/GitWorktreeService.cs",
        "CodeAlta.CodexAppServer.Generator/CodexSchemaSource.cs",
        "CodeAlta.CodexAppServer/CodexAppServerProcess.cs",
        "CodeAlta.Core/Power/SleepAssertion.cs",
        "CodeAlta.Credentials/VaultCommandRunner.cs",
        "CodeAlta.Fleet.Update/Service/ServiceEnvironment.cs",
        "CodeAlta.Fleet.Update/UpdateProcesses.cs",
        "CodeAlta.ModelServers/Hardware/HardwareProbe.cs",
        "CodeAlta.ModelServers/LlamaCpp/LlamaBuilds.cs",
        "CodeAlta.ModelServers/Servers/ServerSupervisor.cs",
        "CodeAlta.NativeEngines/WorkerProcess.cs",
        "CodeAlta.Node/NodeProviderCommands.cs",
        "CodeAlta.Node/NodeSignIns.Cli.cs",
        "CodeAlta.Orchestration/Jobs/ShellCommandProcess.cs",
        "CodeAlta.Orchestration/Runtime/AdaptiveTurnCoordinator.cs",
        "CodeAlta.Orchestration/Runtime/AttachedDocumentConverter.cs",
        "CodeAlta.Plugin.ArtifactDrives/ArtifactDrivesPlugin.cs",
        "CodeAlta.Plugin.Browser/PortOwners.cs",
        "CodeAlta.Plugin.Git/GitCommandLine.cs",
        "CodeAlta.Plugin.Jira/JiraCli.cs",
        "CodeAlta.Plugin.Mcp/McpOAuthOptions.cs",
        "CodeAlta.Plugins/PluginBuildService.cs",
        "CodeAlta.Plugins/PrivateNetworks/DevTunnelNetwork.cs",
        "CodeAlta.Plugins/PrivateNetworks/PrivateNetworkCommandLine.cs",
        "CodeAlta.Sandbox/Mxc/LinuxNetworkNamespaces.cs",
        "CodeAlta.Sandbox/Worker/SandboxWorker.cs",
        "CodeAlta.Server/Hosting/ServerDevTunnel.cs",
        "CodeAlta.Tui/App/ProviderFrontendCoordinator.cs",
        "CodeAlta.Tui/Plugins/Git/GitIssuePromptAttachment.cs",
        "CodeAlta.Tui/Plugins/Mcp/McpServersDialog.cs",
        "CodeAlta.Tui/Views/AboutDialog.cs",
        "CodeAlta.Tui/Views/CodeAltaUpdateVisualFactory.cs",
        "CodeAlta.Tui/Views/ModelProvidersDialog.cs",
        "CodeAlta/Desktop/DesktopFileTrash.cs",
        "CodeAlta/Desktop/DesktopLinkOpener.cs",
        "CodeAlta/Desktop/DesktopLinks.cs",
        "CodeAlta/Desktop/DesktopMacBundle.cs",
        "CodeAlta/Desktop/DesktopStartupFailure.cs",
        "CodeAlta/Desktop/DesktopTerminalStart.cs",
        "CodeAlta/Desktop/DesktopUpdateInstaller.cs",
        "CodeAlta/Desktop/ExternalEditors.cs",
        "CodeAlta/Desktop/Fleet/MachineSetup/LocalServerSetup.cs",
        "CodeAlta/Desktop/Fleet/MachineSetup/SshRunner.cs",
        "CodeAlta/Desktop/Fleet/PersonName.cs",
        "CodeAlta/Desktop/Rpc/AppUpdateRpc.cs",
        "CodeAlta/Desktop/Rpc/ProjectGitRpc.cs",
        "CodeAlta/Desktop/Rpc/ProviderLoginRpc.cs",
        "CodeAlta/Desktop/Spaces/SpaceIdentityChecks.cs",
    ];

    [TestMethod]
    public void Processes_AreStartedByTheSharedCodeAlone()
    {
        // A process started by hand leaves its outputs open: disposing it does not close an output its owner read, and
        // .NET 11.0 never releases the pipe of an output read asynchronously. CodeAlta.Core/Processes closes them.
        var sourceRoot = GetSourceRoot();
        var start = new Regex(@"\bnew Process\b(?!StartInfo)|\bProcess\.Start\(|\bSafeProcessHandle\.Start\(|\bRedirectStandard(Output|Error|Input)\s*=", RegexOptions.CultureInvariant);
        var starters = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(sourceRoot, path).Replace('\\', '/'))
            .Where(static path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal) && !path.Contains("/node_modules/", StringComparison.Ordinal))
            .Where(static path => !path.Split('/')[0].EndsWith(".Tests", StringComparison.Ordinal) && !path.StartsWith("CodeAlta.Benchmarks/", StringComparison.Ordinal)
                && !path.StartsWith("CodeAlta.Evals/", StringComparison.Ordinal) && !path.StartsWith("TestSupport/", StringComparison.Ordinal)
                && !path.StartsWith("prototypes/", StringComparison.Ordinal) && !path.StartsWith("CodeAlta.Tests.", StringComparison.Ordinal))
            // The scripts of a skill are programs of their own, which reference nothing of CodeAlta.
            .Where(static path => !path.StartsWith("CodeAlta.Core/Processes/", StringComparison.Ordinal) && !path.StartsWith("CodeAlta.Catalog/BuiltinSkills/", StringComparison.Ordinal))
            .Where(path => start.IsMatch(File.ReadAllText(Path.Combine(sourceRoot, path))))
            .ToArray();

        var added = starters.Except(ProcessStartsNotYetMoved, StringComparer.Ordinal).ToArray();
        Assert.IsEmpty(added, "These files start a process by themselves; start it through CodeAlta.Core/Processes: " + string.Join(", ", added));
        var moved = ProcessStartsNotYetMoved.Except(starters, StringComparer.Ordinal).ToArray();
        Assert.IsEmpty(moved, "These files start no process by themselves any more; remove them from the list: " + string.Join(", ", moved));
    }

    [TestMethod]
    public void CodeAltaSource_DoesNotUseStaticMutableData()
    {
        var sourceRoot = GetSourceRoot();
        var staticMutableDataPattern = new Regex(
            @"\bstatic\s+(?:readonly\s+)?(?:ConcurrentDictionary|Dictionary|HashSet|List|Queue|Stack|ConcurrentBag|ConcurrentQueue|ConcurrentStack|SemaphoreSlim)<[^>\r\n]+>\s+\w+\s*(?:=|;)",
            RegexOptions.CultureInvariant);
        var violations = Directory
            .EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(static file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                                  !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Select(file => new
            {
                RelativePath = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/'),
                Source = File.ReadAllText(file),
            })
            .SelectMany(file => staticMutableDataPattern
                .Matches(file.Source)
                .Select(match => $"{file.RelativePath}:{GetLineNumber(file.Source, match.Index)}:{match.Value}"))
            .OrderBy(static violation => violation, StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEqual(Array.Empty<string>(), violations);
    }

    [TestMethod]
    public void DirectoryPathDialog_UsesNamedServiceInsteadOfDomainCallbackList()
    {
        var constructor = typeof(DirectoryPathDialog)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single();
        var parameters = constructor.GetParameters();

        Assert.IsTrue(parameters.Any(static parameter => parameter.ParameterType == typeof(IDirectoryPathDialogService)));
        Assert.IsFalse(parameters.Any(static parameter => typeof(Delegate).IsAssignableFrom(parameter.ParameterType)));
    }

    [TestMethod]
    public void ProjectDetailsDialog_UsesNamedServiceInsteadOfDomainCallbackList()
    {
        var constructor = typeof(ProjectDetailsDialog)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single();
        var parameters = constructor.GetParameters();

        Assert.IsTrue(parameters.Any(static parameter => parameter.ParameterType == typeof(IProjectDetailsDialogService)));
        Assert.IsFalse(parameters.Any(static parameter => typeof(Delegate).IsAssignableFrom(parameter.ParameterType)));
    }

    [TestMethod]
    public void NavigatorSettingsDialog_UsesNamedServiceInsteadOfDomainCallbackList()
    {
        var constructor = typeof(NavigatorSettingsDialog)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single();
        var parameters = constructor.GetParameters();

        Assert.IsTrue(parameters.Any(static parameter => parameter.ParameterType == typeof(INavigatorSettingsDialogService)));
        Assert.IsFalse(parameters.Any(static parameter => typeof(Delegate).IsAssignableFrom(parameter.ParameterType)));
    }

    [TestMethod]
    public void OrchestrationProject_DoesNotReferenceFrontendOrTerminalUi()
    {
        var orchestrationRoot = Path.Combine(GetSourceRoot(), "CodeAlta.Orchestration");
        var sourceFiles = Directory.EnumerateFiles(orchestrationRoot, "*.cs", SearchOption.AllDirectories)
            .Where(static file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var projectSource = File.ReadAllText(Path.Combine(orchestrationRoot, "CodeAlta.Orchestration.csproj"));

        Assert.IsFalse(projectSource.Contains("..\\CodeAlta\\CodeAlta.csproj", StringComparison.Ordinal));
        Assert.IsFalse(projectSource.Contains("../CodeAlta/CodeAlta.csproj", StringComparison.Ordinal));
        Assert.IsFalse(projectSource.Contains("..\\CodeAlta.Tui\\CodeAlta.Tui.csproj", StringComparison.Ordinal));
        Assert.IsFalse(projectSource.Contains("../CodeAlta.Tui/CodeAlta.Tui.csproj", StringComparison.Ordinal));
        AssertSourceDoesNotContain(sourceFiles, "XenoAtom.Terminal.UI");
        AssertSourceDoesNotContain(sourceFiles, "using CodeAlta.Tui.App");
        AssertSourceDoesNotContain(sourceFiles, "using CodeAlta.Tui.Views");
    }

    [TestMethod]
    public void SearchAndNativeEngines_KnowNeitherTheHostNorAWindow()
    {
        // The index and its queries know the agent contracts and the catalog only; the native mechanics know nothing of CodeAlta.
        var sourceRoot = GetSourceRoot();
        static string[] References(string projectFile) => [.. System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(projectFile), "ProjectReference Include=\"[^\"]*[\\\\/]([^\\\\/\"]+)\\.csproj\"")
            .Select(static match => match.Groups[1].Value).Order(StringComparer.Ordinal)];
        CollectionAssert.AreEqual(new[] { "CodeAlta.Agent", "CodeAlta.Catalog" }, References(Path.Combine(sourceRoot, "CodeAlta.Search", "CodeAlta.Search.csproj")));
        Assert.IsEmpty(References(Path.Combine(sourceRoot, "CodeAlta.NativeEngines", "CodeAlta.NativeEngines.csproj")));
        // The sandbox knows the agent contracts and the worker frames: its settings come from the runtime, which
        // reads them in the catalog, so that a sandbox never depends on the files it keeps out of reach.
        CollectionAssert.AreEqual(new[] { "CodeAlta.Agent", "CodeAlta.NativeEngines" }, References(Path.Combine(sourceRoot, "CodeAlta.Sandbox", "CodeAlta.Sandbox.csproj")));
        // The engine of Code Mode knows no CodeAlta project: every function a script calls is bound by its host.
        Assert.IsEmpty(References(Path.Combine(sourceRoot, "CodeAlta.CodeMode", "CodeAlta.CodeMode.csproj")));
        // The format of an artifact and its rules know the lowest layer only: the contracts of plugins are written
        // with its types, and every application reads and writes the same artifacts with it.
        CollectionAssert.AreEqual(new[] { "CodeAlta.Core" }, References(Path.Combine(sourceRoot, "CodeAlta.Artifacts.Format", "CodeAlta.Artifacts.Format.csproj")));
        // The engine of artifacts is headless: it knows the format, the contracts of plugins and the catalog, and no
        // frontend, no window, no plugin runtime and no session: a host gives it what it needs of those.
        foreach (var reference in References(Path.Combine(sourceRoot, "CodeAlta.Artifacts", "CodeAlta.Artifacts.csproj")))
            Assert.IsTrue(reference is "CodeAlta.Artifacts.Format" or "CodeAlta.Plugins.Abstractions" or "CodeAlta.Catalog" or "CodeAlta.Core", $"CodeAlta.Artifacts references {reference}.");
        // The shared artifact document export engine is headless and plugin-independent: it knows the plugin abstractions
        // and the Chromium browser helper only.
        CollectionAssert.AreEqual(
            new[] { "CodeAlta.Browser", "CodeAlta.Plugins.Abstractions" },
            References(Path.Combine(sourceRoot, "CodeAlta.Artifacts.Export", "CodeAlta.Artifacts.Export.csproj")));
    }

    [TestMethod]
    public void LowerLayerProjects_DoNotReferenceFrontendProject()
    {
        var sourceRoot = GetSourceRoot();
        var projectNames = new[]
        {
            "CodeAlta.Hosting",
            "CodeAlta.Orchestration",
            "CodeAlta.Plugins",
            "CodeAlta.Catalog",
        };
        var violations = projectNames
            .Select(name => new { Name = name, Directory = Path.Combine(sourceRoot, name) })
            .Where(static project => Directory.Exists(project.Directory))
            .Select(project => Path.Combine(project.Directory, project.Name + ".csproj"))
            .Where(File.Exists)
            .Where(projectFile =>
            {
                var projectSource = File.ReadAllText(projectFile);
                return projectSource.Contains("..\\CodeAlta\\CodeAlta.csproj", StringComparison.Ordinal) ||
                    projectSource.Contains("../CodeAlta/CodeAlta.csproj", StringComparison.Ordinal) ||
                    projectSource.Contains("..\\CodeAlta.Tui\\CodeAlta.Tui.csproj", StringComparison.Ordinal) ||
                    projectSource.Contains("../CodeAlta.Tui/CodeAlta.Tui.csproj", StringComparison.Ordinal);
            })
            .Select(projectFile => Path.GetRelativePath(sourceRoot, projectFile).Replace('\\', '/'))
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEqual(Array.Empty<string>(), violations);
    }

    [TestMethod]
    public void CommandLineApplication_IsReferencedByItsTestsAlone_AndReferencesNoOtherFrontend()
    {
        var sourceRoot = GetSourceRoot();
        var violations = Directory.EnumerateFiles(sourceRoot, "*.csproj", SearchOption.AllDirectories)
            .Where(static file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(static file => Path.GetFileName(file) is not ("CodeAlta.Cli.csproj" or "CodeAlta.Cli.Tests.csproj"))
            .Where(static file => File.ReadAllText(file).Contains("CodeAlta.Cli.csproj", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(sourceRoot, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
        CollectionAssert.AreEqual(Array.Empty<string>(), violations);

        var cliProject = File.ReadAllText(Path.Combine(sourceRoot, "CodeAlta.Cli", "CodeAlta.Cli.csproj"));
        foreach (var frontend in new[] { "CodeAlta.csproj\"", "CodeAlta.Tui.csproj", "CodeAlta.Plugins.Tui.csproj", "XenoAtom.Terminal", "XenoAtom.CommandLine.Terminal", "XenoAtom.Logging.Terminal" })
        {
            Assert.IsFalse(cliProject.Contains(frontend, StringComparison.Ordinal), $"CodeAlta.Cli references {frontend}.");
        }
    }

    [TestMethod]
    public void Repository_DoesNotReferenceAkkaNetWithoutDecisionRecord()
    {
        var sourceRoot = GetSourceRoot();
        var packageFiles = Directory
            .EnumerateFiles(sourceRoot, "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(sourceRoot, "Directory.Packages.props", SearchOption.TopDirectoryOnly))
            .ToArray();

        AssertSourceDoesNotContain(packageFiles, "PackageReference Include=\"Akka");
        AssertSourceDoesNotContain(packageFiles, "<PackageVersion Include=\"Akka");
    }

    [TestMethod]
    public void RuntimeCommands_AreNamedRequestRecordsWithStructuredOutcomes()
    {
        var commandMethods = typeof(ISessionOrchestrator)
            .GetMethods()
            .Where(static method => method.Name.EndsWith("Async", StringComparison.Ordinal) &&
                method.Name is not "StreamEventsAsync" and not "GetSessionSnapshotAsync")
            .ToArray();

        Assert.IsTrue(commandMethods.Length > 0);
        foreach (var method in commandMethods)
        {
            Assert.AreEqual(typeof(ValueTask<SessionCommandResult>), method.ReturnType, method.Name);
            var parameters = method.GetParameters();
            Assert.AreEqual(2, parameters.Length, method.Name);
            Assert.IsTrue(parameters[0].ParameterType.Name.EndsWith("Request", StringComparison.Ordinal), method.Name);
            Assert.AreEqual(typeof(CancellationToken), parameters[1].ParameterType, method.Name);
        }
    }

    [TestMethod]
    public void RuntimeActors_AreInternalImplementationDetails()
    {
        var actorPublicTypes = typeof(ISessionOrchestrator).Assembly
            .GetExportedTypes()
            .Where(static type => type.FullName?.Contains(".Runtime.Actors.", StringComparison.Ordinal) == true)
            .Select(static type => type.FullName)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEqual(Array.Empty<string>(), actorPublicTypes);
    }

    private static void AssertSourceDoesNotContain(IEnumerable<string> sourceFiles, string pattern)
    {
        ArgumentNullException.ThrowIfNull(sourceFiles);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        var matches = sourceFiles
            .Where(file => File.ReadAllText(file).Contains(pattern, StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEqual(Array.Empty<string>(), matches, $"Found unexpected pattern '{pattern}'.");
    }

    private static int GetLineNumber(string source, int index)
    {
        var line = 1;
        for (var i = 0; i < index; i++)
        {
            if (source[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static string GetCodeAltaSourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (TryGetCodeAltaSourceRoot(directory.FullName, out var candidate) ||
                TryGetCodeAltaSourceRoot(Path.Combine(directory.FullName, "CodeAlta.Tui"), out candidate) ||
                TryGetCodeAltaSourceRoot(Path.Combine(directory.FullName, "src", "CodeAlta.Tui"), out candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        Assert.Fail("Could not locate the CodeAlta.Tui source directory from the test output path.");
        return null!;
    }

    private static bool TryGetCodeAltaSourceRoot(string candidate, [NotNullWhen(true)] out string? sourceRoot)
    {
        if (File.Exists(Path.Combine(candidate, "CodeAlta.Tui.csproj")) &&
            Directory.Exists(Path.Combine(candidate, "App")) &&
            Directory.Exists(Path.Combine(candidate, "Views")))
        {
            sourceRoot = candidate;
            return true;
        }

        sourceRoot = null;
        return false;
    }

    private static string GetSourceRoot()
        => Directory.GetParent(GetCodeAltaSourceRoot())!.FullName;
}
