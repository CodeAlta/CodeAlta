using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CodeAlta.Tui.App;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Tui.Views;
using XenoAtom.Terminal;
using XenoAtom.Terminal.Backends;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Hosting;

namespace CodeAlta.Tests;

[TestClass]
public sealed class McpManagementServiceTests
{
    // Global MCP configuration, policy and OAuth tokens resolve under this home, never the developer's real ~/.alta.
    private readonly TempDirectory _home = TempDirectory.Create();

    [TestCleanup]
    public void DisposeHome() => _home.Dispose();

    [TestMethod]
    public void RefreshSnapshot_ReportsConfiguredDisabledInvalidMissingAndShadowedStates()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(home.Path, ".alta"));
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            Path.Combine(home.Path, ".alta", "mcp.json"),
            """
            {
              "mcpServers": {
                "shared": { "command": "global" },
                "global-only": { "command": "npx", "args": ["--token", "secret-value"] }
              }
            }
            """);
        File.WriteAllText(
            Path.Combine(project.Path, ".alta", "mcp.json"),
            """
            {
              "servers": {
                "shared": { "type": "stdio", "command": "project", "env": { "API_TOKEN": "abc123" } },
                "remote": { "type": "sse", "url": "https://example.test/mcp?token=secret", "headers": { "Authorization": "Bearer token", "X-Test": "visible" } }
              }
            }
            """);
        File.WriteAllText(
            Path.Combine(project.Path, ".alta", "config.toml"),
            """
            [plugins.mcp.servers.remote]
            enabled = false
            disabled_tools = ["danger"]
            """);
        using var invalidProject = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(invalidProject.Path, ".alta"));
        File.WriteAllText(Path.Combine(invalidProject.Path, ".alta", "mcp.json"), "{ invalid json");

        var service = new McpManagementService(_home.Path);
        var snapshot = service.RefreshSnapshot(new McpManagementRequest
        {
            UserHomeDirectory = home.Path,
            ProjectDirectory = project.Path,
        });
        var invalidSnapshot = service.RefreshSnapshot(new McpManagementRequest
        {
            UserHomeDirectory = home.Path,
            ProjectDirectory = invalidProject.Path,
        });
        var missingSnapshot = service.RefreshSnapshot(new McpManagementRequest
        {
            UserHomeDirectory = Path.Combine(home.Path, "missing-home"),
        });

        Assert.AreEqual(3, snapshot.Summary.ConfiguredServerCount);
        Assert.AreEqual(1, snapshot.Summary.ShadowedServerCount);
        Assert.IsTrue(snapshot.Servers.Any(server => server.Key == "shared" && server.State == McpManagementServerState.Configured && server.OverridesGlobal));
        Assert.IsTrue(snapshot.Servers.Any(server => server.Key == "shared" && server.State == McpManagementServerState.Shadowed));
        var remote = snapshot.Servers.Single(server => server.Key == "remote");
        Assert.AreEqual(McpManagementServerState.Disabled, remote.State);
        Assert.AreEqual("https://example.test/mcp?token=[redacted]", remote.Url);
        Assert.AreEqual("[redacted]", remote.Headers["Authorization"]);
        Assert.AreEqual("visible", remote.Headers["X-Test"]);
        Assert.AreEqual("https://example.test/mcp?token=secret", remote.EditableUrl);
        Assert.AreEqual("Bearer token", remote.EditableHeaders!["Authorization"]);
        Assert.AreEqual("visible", remote.EditableHeaders["X-Test"]);
        CollectionAssert.Contains(remote.DisabledTools.ToArray(), "danger");
        var shared = snapshot.Servers.First(server => server.Key == "shared" && server.State == McpManagementServerState.Configured);
        Assert.AreEqual("[redacted]", shared.Env["API_TOKEN"]);
        Assert.AreEqual("abc123", shared.EditableEnv!["API_TOKEN"]);
        Assert.IsTrue(invalidSnapshot.Servers.Any(server => server.State == McpManagementServerState.InvalidConfig));
        Assert.IsTrue(missingSnapshot.Servers.Any(server => server.State == McpManagementServerState.MissingConfig));
    }

    [TestMethod]
    public async Task SubProject_InheritsReadOnlyDefinitions_AndCannotUndoRepositoryPolicy()
    {
        using var repo = TempDirectory.Create();
        using var child = TempDirectory.Create();
        var parentConfig = Directory.CreateDirectory(Path.Combine(repo.Path, ".alta")).FullName;
        var parentPolicy = Path.Combine(parentConfig, "config.toml");
        File.WriteAllText(Path.Combine(parentConfig, "mcp.json"), """{"mcpServers":{"shared":{"command":"test"}}}""");
        File.WriteAllText(parentPolicy, """
            [plugins.mcp.servers.shared]
            enabled = false
            disabled_tools = ["danger"]
            disabled_skills = ["unsafe"]
            """);
        var globalConfig = Directory.CreateDirectory(Path.Combine(_home.Path, ".alta")).FullName;
        File.WriteAllText(Path.Combine(globalConfig, "config.toml"), "[plugins.mcp.servers.shared]\ndisabled_tools = [\"global\"]\n[plugins.mcp.servers.globalonly]\ndisabled_skills = [\"global-skill\"]");
        var before = File.ReadAllText(parentPolicy);
        var cache = new McpConfigCache { InheritedProjectDirectories = _ => [repo.Path] };
        var service = new McpManagementService(_home.Path, cache);
        var request = new McpManagementRequest { ProjectDirectory = child.Path };
        var row = service.RefreshSnapshot(request).Servers.Single(server => server.Key == "shared");
        Assert.IsTrue(row.IsReadOnly);
        Assert.AreEqual(McpManagementServerState.Disabled, row.State);
        await service.SetToolEnabledAsync("shared", "other", false);
        await service.SetSkillEnabledAsync("shared", "skill://other/SKILL.md", false);
        await service.SetSkillEnabledAsync("globalonly", "skill://other/SKILL.md", false);
        var childPath = McpPolicyWriter.GetProjectPolicyPath(child.Path);
        CollectionAssert.AreEquivalent(new[] { "global-skill", "skill://other/SKILL.md" }, new McpPolicyLoader().Load(null, childPath).Servers["globalonly"].DisabledSkills.ToArray());
        var local = new McpPolicyLoader().Load(null, childPath).Servers["shared"];
        CollectionAssert.AreEquivalent(new[] { "danger", "other" }, local.DisabledTools.ToArray());
        CollectionAssert.AreEquivalent(new[] { "unsafe", "skill://other/SKILL.md" }, local.DisabledSkills.ToArray());

        // Even a hand-written child policy cannot undo repository disables.
        File.WriteAllText(childPath, "[plugins.mcp.servers.shared]\nenabled = true\ndisabled_tools = []\ndisabled_skills = []");
        row = service.RefreshSnapshot(request).Servers.Single(server => server.Key == "shared");
        Assert.AreEqual(false, row.PolicyEnabled);
        CollectionAssert.Contains(row.DisabledTools.ToArray(), "danger");
        await Assert.ThrowsExactlyAsync<McpRepositoryPolicyException>(() => service.SetServerEnabledAsync("shared", true));
        await Assert.ThrowsExactlyAsync<McpRepositoryPolicyException>(() => service.SetToolEnabledAsync("shared", "danger", true));
        await Assert.ThrowsExactlyAsync<McpRepositoryPolicyException>(() => service.SetSkillEnabledAsync("shared", "skill://x/SKILL.md", "unsafe", true));
        Assert.AreEqual(before, File.ReadAllText(parentPolicy));
    }

    [TestMethod]
    public async Task ServersOfOtherTools_AreReadOnlyRows_ThatASaveOverridesInTheFileOfCodeAlta()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        var shared = Path.Combine(project.Path, ".mcp.json");
        var vscode = Path.Combine(project.Path, ".vscode", "mcp.json");
        var copilot = Path.Combine(home.Path, ".copilot", "mcp-config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(vscode)!);
        Directory.CreateDirectory(Path.GetDirectoryName(copilot)!);
        File.WriteAllText(shared, """{ "mcpServers": { "docs": { "command": "docs-server", "env": { "API_TOKEN": "abc123" } } } }""");
        File.WriteAllText(vscode, """{ "servers": { "asks": { "type": "stdio", "command": "node", "args": ["${input:token}"] }, "broken": 1 }, "inputs": [] }""");
        File.WriteAllText(copilot, "{ not json");
        var before = (File.ReadAllText(shared), File.ReadAllText(vscode), File.ReadAllText(copilot));
        var service = new McpManagementService(_home.Path);
        var request = new McpManagementRequest { ProjectDirectory = project.Path, UserHomeDirectory = home.Path };

        var snapshot = service.RefreshSnapshot(request);

        Assert.HasCount(2, snapshot.Sources);
        Assert.IsTrue(snapshot.Sources.All(static source => !source.IsReadOnly));
        CollectionAssert.AreEqual(
            new[] { McpManagementConfigOrigin.Common, McpManagementConfigOrigin.Vscode, McpManagementConfigOrigin.Copilot },
            snapshot.ExternalSources.Select(static source => source.Origin).ToArray());
        Assert.IsTrue(snapshot.ExternalSources.All(static source => source.IsReadOnly && !source.IsWritable));
        Assert.IsTrue(snapshot.Summary.HasConfiguration);
        Assert.AreEqual(1, snapshot.Summary.ConfiguredServerCount);
        Assert.AreEqual(1, snapshot.Summary.InvalidSourceCount);
        var docs = snapshot.Servers.Single(static server => server.Key == "docs");
        Assert.AreEqual(McpManagementServerState.Configured, docs.State);
        Assert.IsTrue(docs.IsReadOnly);
        Assert.AreEqual(McpManagementConfigOrigin.Common, docs.SourceOrigin);
        Assert.AreEqual(".mcp.json", docs.SourceName);
        Assert.AreEqual(shared, docs.SourcePath);
        Assert.AreEqual("[redacted]", docs.Env["API_TOKEN"]);
        var asks = snapshot.Servers.Single(static server => server.Key == "asks");
        Assert.AreEqual(McpManagementServerState.Unsupported, asks.State);
        Assert.AreEqual("input_variable", asks.UnsupportedReason);
        Assert.AreEqual(".vscode/mcp.json", asks.SourceName);
        Assert.IsNull(asks.Transport);
        Assert.AreEqual("invalid", snapshot.Servers.Single(static server => server.Key == "broken").UnsupportedReason);
        var invalid = snapshot.Servers.Single(static server => server.State == McpManagementServerState.InvalidConfig);
        Assert.AreEqual("~/.copilot/mcp-config.json", invalid.DisplayName);
        Assert.AreEqual(McpManagementConfigOrigin.Copilot, invalid.SourceOrigin);

        // The list of the dialog names the file of a server of another tool.
        StringAssert.Contains(McpServersDialog.BuildServerListItemMarkup(docs, selected: false), "configured · stdio · project · .mcp.json · tools 0/0");
        StringAssert.Contains(McpServersDialog.BuildServerListItemMarkup(asks, selected: false), "not supported · project · .vscode/mcp.json");

        // Enablement is policy of CodeAlta, for a server of any file.
        await service.SetServerEnabledAsync("docs", enabled: false, McpManagementScope.Project, request, CancellationToken.None);
        Assert.AreEqual(McpManagementServerState.Disabled, service.CachedSnapshot!.Servers.Single(static server => server.Key == "docs").State);
        await service.SetServerEnabledAsync("docs", enabled: true, McpManagementScope.Project, request, CancellationToken.None);

        // A save of the read-only row names no original: the definition of the other tool stays, and the saved one comes first.
        var saved = await service.AddOrUpdateServerAsync(
            new McpManagementServerEdit { Key = "docs", Transport = McpManagementTransport.Stdio, Command = "docs-override" },
            McpManagementScope.Project,
            originalKey: null,
            originalScope: null,
            request,
            CancellationToken.None);

        Assert.AreEqual(Path.Combine(project.Path, ".alta", "mcp.json"), saved.Path);
        var rows = service.CachedSnapshot!.Servers.Where(static server => server.Key == "docs").ToArray();
        var effective = rows.Single(static server => server.State == McpManagementServerState.Configured);
        Assert.IsFalse(effective.IsReadOnly);
        Assert.AreEqual("docs-override", effective.Command);
        var overridden = rows.Single(static server => server.State == McpManagementServerState.Shadowed);
        Assert.IsTrue(overridden.IsReadOnly);
        Assert.AreEqual("docs-server", overridden.Command);
        Assert.AreEqual(saved.Path, overridden.OverriddenByPath);
        Assert.AreEqual("Shadowed by .alta/mcp.json", overridden.StateReason);

        await service.RemoveServerAsync("docs", McpManagementScope.Project, request, CancellationToken.None);
        Assert.IsTrue(service.CachedSnapshot!.Servers.Single(static server => server.Key == "docs").IsReadOnly, "The removal leaves the definition of the other tool in effect.");
        Assert.AreEqual(before, (File.ReadAllText(shared), File.ReadAllText(vscode), File.ReadAllText(copilot)));
    }

    [TestMethod]
    public void RefreshSnapshot_ReportsAndDeletesOAuthTokenCacheWithoutMcpConfigMutation()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        var mcpPath = Path.Combine(project.Path, ".alta", "mcp.json");
        File.WriteAllText(
            mcpPath,
            """
            { "mcpServers": { "docs": { "url": "https://example.test/mcp", "auth": { "type": "oauth" } } } }
            """);
        var tokenPath = McpOAuthTokenCache.GetTokenPath(home.Path, "docs", "https://example.test/mcp");
        Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);
        File.WriteAllText(
            tokenPath,
            $$"""
            {"access_token":"secret-token","token_type":"Bearer","scope":"read","expires_in":3600,"obtained_at":"{{DateTimeOffset.UtcNow:O}}"}
            """);
        var beforeConfig = File.ReadAllText(mcpPath);
        var service = new McpManagementService(_home.Path);
        var request = new McpManagementRequest { ProjectDirectory = project.Path, UserHomeDirectory = home.Path };

        var snapshot = service.RefreshSnapshot(request);
        var server = snapshot.Servers.Single(item => item.Key == "docs");

        Assert.IsTrue(server.OAuthAvailable);
        Assert.IsTrue(server.OAuthConfigured);
        Assert.IsTrue(server.OAuthTokenCached);
        Assert.IsNotNull(server.OAuthTokenExpiresAt);
        Assert.IsTrue(service.LogoutOAuth("docs", request));
        Assert.IsFalse(File.Exists(tokenPath));
        Assert.AreEqual(beforeConfig, File.ReadAllText(mcpPath));

        var refreshed = service.RefreshSnapshot(request).Servers.Single(item => item.Key == "docs");
        Assert.IsFalse(refreshed.OAuthTokenCached);
    }

    [TestMethod]
    public void Redactor_PreservesLongNormalTextAndNonSecretHeaders()
    {
        var longText = "issue 27 title body created updated comments normal response 1234567890";
        var headers = McpRedactor.RedactDictionary(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Authorization"] = "Bearer secret-token-value",
            ["X-GitHub-Api-Version"] = "2022-11-28",
        });

        Assert.AreEqual(longText, McpRedactor.RedactValue(null, longText));
        Assert.AreEqual("[redacted]", headers["Authorization"]);
        Assert.AreEqual("2022-11-28", headers["X-GitHub-Api-Version"]);
    }

    [TestMethod]
    public void Redactor_ShowsFolderArguments_AndStillHidesSecrets()
    {
        // Folders, however long, are shown; a folder whose name has a secret word does not hide what follows it.
        string[] folders =
        [
            @"C:\Users\demo\AppData\Local\Temp\codealta-demo-2026-10-15\Projects\SharpYaml",
            "/home/demo/projects/2026/codealta-demo-workspace/sharpyaml-v3",
            "~/code/oauth-samples-2026", "./data/1234567890-abcdefghijklmnopqrstuvwxyz", @"\\server\share\folder-2026-abcdefghijklmnopqrstuvwxyz",
        ];
        string[] arguments = ["-y", "@modelcontextprotocol/server-filesystem", .. folders, "--root", folders[0]];
        CollectionAssert.AreEqual(arguments, McpRedactor.RedactArguments(arguments).ToArray());
        Assert.AreEqual("--root=" + folders[1], McpRedactor.RedactArguments(["--root=" + folders[1]]).Single());

        // Secrets stay hidden: after a flag that names one, in --flag=value form, and a long token-like value.
        CollectionAssert.AreEqual(new[] { "--api-key", "[redacted]", "--token=[redacted]", "[redacted]", "--auth", "[redacted]" },
            McpRedactor.RedactArguments(["--api-key", "sk-abc", "--token=/not/a/folder", "ghp_1234567890abcdefghijklmnopqrstuvwxyz", "--auth", "/etc/creds"]).ToArray());
        // A token that happens to start like a path is not taken for one.
        CollectionAssert.AreEqual(new[] { "[redacted]", "[redacted]" },
            McpRedactor.RedactArguments(["/Zm9vYmFyYmF6cXV4MTIzNDU2Nzg5MGFiY2RlZg==", "/a1/Zm9vYmFyYmF6cXV4MTIzNDU2Nzg5MGFi"]).ToArray());
    }

    [TestMethod]
    public async Task SetServerEnabledAsync_WritesPolicyAndRefreshesSnapshot()
    {
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            Path.Combine(project.Path, ".alta", "mcp.json"),
            """
            { "mcpServers": { "memory": { "command": "npx" } } }
            """);
        var service = new McpManagementService(_home.Path);
        var request = new McpManagementRequest { ProjectDirectory = project.Path };

        var result = await service.SetServerEnabledAsync("memory", enabled: false, McpManagementScope.Project, request, CancellationToken.None);

        Assert.AreEqual(McpManagementScope.Project, result.Scope);
        Assert.IsTrue(File.Exists(Path.Combine(project.Path, ".alta", "config.toml")));
        var snapshot = service.CachedSnapshot;
        Assert.IsNotNull(snapshot);
        Assert.AreEqual(McpManagementServerState.Disabled, snapshot.Servers.Single(server => server.Key == "memory").State);
    }

    [TestMethod]
    public async Task AddOrUpdateServerAsync_WritesJsonConfigAndRefreshesSnapshot()
    {
        using var project = TempDirectory.Create();
        var service = new McpManagementService(_home.Path);
        var request = new McpManagementRequest { ProjectDirectory = project.Path };

        var result = await service.AddOrUpdateServerAsync(
            new McpManagementServerEdit
            {
                Key = "docs",
                Transport = McpManagementTransport.Http,
                Url = "https://example.test/mcp",
                Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Authorization"] = "Bearer ${DOCS_TOKEN}",
                },
            },
            McpManagementScope.Project,
            request: request);

        Assert.AreEqual(McpManagementScope.Project, result.Scope);
        Assert.IsTrue(File.Exists(Path.Combine(project.Path, ".alta", "mcp.json")));
        var server = service.CachedSnapshot!.Servers.Single(server => server.Key == "docs");
        Assert.AreEqual(McpManagementTransport.Http, server.Transport);
        Assert.AreEqual("https://example.test/mcp", server.Url);
        Assert.AreEqual("[redacted]", server.Headers["Authorization"]);
        Assert.AreEqual("Bearer ${DOCS_TOKEN}", server.EditableHeaders!["Authorization"]);
    }

    [TestMethod]
    public void Dialog_EditFieldsUseUnredactedSnapshotValues()
    {
        var row = CreateDialogRow(new McpManagementServerSnapshot
        {
            Key = "remote",
            DisplayName = "remote",
            State = McpManagementServerState.Configured,
            Transport = McpManagementTransport.Http,
            Args = ["--token", "[redacted]"],
            EditableArgs = ["--token", "argument-secret"],
            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["API_TOKEN"] = "[redacted]" },
            EditableEnv = new Dictionary<string, string>(StringComparer.Ordinal) { ["API_TOKEN"] = "env-secret" },
            Url = "https://example.test/mcp?token=[redacted]",
            EditableUrl = "https://example.test/mcp?token=url-secret",
            Headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Authorization"] = "[redacted]",
                ["X-Test"] = "visible",
            },
            EditableHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Authorization"] = "Bearer header-secret",
                ["X-Test"] = "visible",
            },
        });

        Assert.AreEqual("--token; argument-secret", GetDialogRowStateValue(row, "ArgsState"));
        Assert.AreEqual("API_TOKEN=env-secret", GetDialogRowStateValue(row, "EnvState"));
        Assert.AreEqual("https://example.test/mcp?token=url-secret", GetDialogRowStateValue(row, "UrlState"));
        Assert.AreEqual("Authorization=Bearer header-secret; X-Test=visible", GetDialogRowStateValue(row, "HeadersState"));
    }

    [TestMethod]
    public async Task RemoveServerAsync_RemovesJsonConfigAndRefreshesSnapshot()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", extraEnv: null);
        var service = new McpManagementService(_home.Path);
        var request = new McpManagementRequest { ProjectDirectory = project.Path };
        service.RefreshSnapshot(request);

        var result = await service.RemoveServerAsync("tiny", McpManagementScope.Project, request);

        Assert.IsTrue(result.Changed);
        Assert.IsFalse(service.CachedSnapshot!.Servers.Any(server => server.Key == "tiny" && server.State != McpManagementServerState.MissingConfig));
    }

    [TestMethod]
    public void DialogMarkup_RendersSnapshotStatesAndSummary()
    {
        var snapshot = new McpManagementSnapshot
        {
            Policy = new McpManagementPolicySnapshot { GlobalPath = "global.toml" },
            Summary = new McpManagementSummary
            {
                HasConfiguration = true,
                ConfiguredServerCount = 2,
                ActiveServerCount = 1,
                InvalidSourceCount = 1,
                ShadowedServerCount = 1,
            },
        };
        var configured = new McpManagementServerSnapshot
        {
            Key = "memory",
            DisplayName = "memory",
            State = McpManagementServerState.Configured,
            Transport = McpManagementTransport.Stdio,
            SourceScope = McpManagementScope.Project,
        };
        var invalid = configured with
        {
            Key = "project-config",
            DisplayName = "project MCP config",
            State = McpManagementServerState.InvalidConfig,
            Transport = null,
            SourceScope = McpManagementScope.Project,
        };

        var summary = McpServersDialog.BuildSummaryMarkup(snapshot);
        var configuredMarkup = McpServersDialog.BuildServerListItemMarkup(configured, selected: true);
        var invalidMarkup = McpServersDialog.BuildServerListItemMarkup(invalid, selected: false);

        StringAssert.Contains(summary, "Servers:[/] 1/2");
        StringAssert.Contains(summary, "Invalid sources: 1");
        StringAssert.Contains(configuredMarkup, "memory");
        StringAssert.Contains(configuredMarkup, "configured · stdio · project");
        StringAssert.Contains(invalidMarkup, "invalid config");
    }

    [TestMethod]
    public void DialogMarkup_RendersToolsTabTitleWithLoadedToolCount()
    {
        var server = new McpManagementServerSnapshot
        {
            Key = "github",
            DisplayName = "github",
            State = McpManagementServerState.Configured,
            Tools = Enumerable.Range(0, 46)
                .Select(index => new McpManagementToolSnapshot
                {
                    Name = $"tool-{index}",
                    Alias = $"mcp__github__tool_{index}",
                    Availability = "available",
                })
                .ToArray(),
        };

        Assert.AreEqual("Tools (46)", McpServersDialog.BuildToolsTabTitle(server));
    }

    [TestMethod]
    public void DialogMarkup_ParsesEditableAssignmentFields()
    {
        var values = McpServersDialog.ParseAssignments("Authorization=Bearer ${TOKEN}; X-Test=value=with-equals", "Headers");

        Assert.AreEqual("Bearer ${TOKEN}", values["Authorization"]);
        Assert.AreEqual("value=with-equals", values["X-Test"]);
        CollectionAssert.AreEqual(new[] { "-y", "@server/package" }, McpServersDialog.ParseList("-y; @server/package").ToArray());
    }

    [TestMethod]
    public void ToolGridRows_UseCompactColumnsAndPolicyNotes()
    {
        var grid = new DataGridControl();

        McpServersDialog.ConfigureToolsGridColumns(grid, canEditPolicy: true);
        var enabled = new McpToolGridRow(new McpManagementToolSnapshot
        {
            Name = "create_pull_request",
            Title = "Create pull request",
            Description = "Verbose description that is intentionally not shown in the compact grid.",
            Alias = "mcp__github__create_pull_request",
            Enabled = true,
            Availability = "available",
        });
        var disabled = new McpToolGridRow(new McpManagementToolSnapshot
        {
            Name = "issue_write",
            Title = "Create or update issue",
            Alias = "mcp__github__issue_write",
            Enabled = false,
            Availability = "disabled_by_policy",
            Diagnostic = "MCP tool 'issue_write' on server 'github' is disabled by policy.",
        });

        CollectionAssert.AreEqual(new[] { "enabled", "name", "title", "policy" }, grid.Columns.Select(static column => column.Key).ToArray());
        Assert.AreEqual("create_pull_request", enabled.Name);
        Assert.AreEqual("Create pull request", enabled.Title);
        Assert.AreEqual(string.Empty, enabled.PolicyNote);
        Assert.AreEqual("disabled", disabled.PolicyNote);
        var nameColumn = grid.Columns.Single(static column => column.Key == "name");
        Assert.AreEqual(GridUnitType.Auto, nameColumn.Width.Type);
        Assert.AreEqual(44, nameColumn.MaxWidth);
        Assert.IsFalse(grid.Columns.Any(static column => column.Key is "alias" or "description" or "availability"));
    }

    [TestMethod]
    public async Task TestServerAsync_UpdatesSnapshotWithStdioToolRowsAndPolicyState()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", extraEnv: null);
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp.servers.tiny]
            disabled_tools = ["disabled"]
            """);
        var service = new McpManagementService(_home.Path);
        var request = new McpManagementRequest { ProjectDirectory = project.Path };

        var result = await service.TestServerAsync("tiny", request, CancellationToken.None);

        Assert.AreEqual(McpManagementTestStatus.Succeeded, result.Status);
        Assert.AreEqual(3, result.Tools.Count);
        Assert.IsTrue(result.Tools.Any(static tool => tool.Name == "echo" && tool.Enabled && tool.Alias == "mcp__tiny__echo"));
        Assert.IsTrue(result.Tools.Any(static tool => tool.Name == "disabled" && !tool.Enabled && tool.Availability == "disabled_by_policy"));
        var snapshot = service.CachedSnapshot;
        Assert.IsNotNull(snapshot);
        var server = snapshot.Servers.Single(server => server.Key == "tiny");
        Assert.AreEqual(2, server.ExposedToolCount);
        Assert.AreEqual(3, server.TotalToolCount);
        Assert.AreEqual(McpManagementTestStatus.Succeeded, server.LastTestStatus);
        StringAssert.Contains(McpServersDialog.BuildToolsMarkup(server), "mcp__tiny__echo");
        StringAssert.Contains(McpServersDialog.BuildToolsMarkup(server), "disabled_by_policy");
    }

    [TestMethod]
    public async Task TestServerAsync_UpdatesSnapshotWithCollisionSuffixedAliases()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOLS"] = "a-b|a_b" });
        var service = new McpManagementService(_home.Path);

        var result = await service.TestServerAsync("tiny", new McpManagementRequest { ProjectDirectory = project.Path }, CancellationToken.None);

        Assert.AreEqual(McpManagementTestStatus.Succeeded, result.Status);
        var server = service.CachedSnapshot!.Servers.Single(server => server.Key == "tiny");
        var aliases = server.Tools.Select(static tool => tool.Alias).ToArray();
        Assert.AreEqual(aliases.Length, aliases.Distinct(StringComparer.Ordinal).Count());
        var dashedAlias = server.Tools.Single(static tool => tool.Name == "a-b").Alias;
        var underscoredAlias = server.Tools.Single(static tool => tool.Name == "a_b").Alias;
        Assert.AreNotEqual("mcp__tiny__a_b", dashedAlias);
        Assert.AreNotEqual("mcp__tiny__a_b", underscoredAlias);
        Assert.AreNotEqual(dashedAlias, underscoredAlias);
        StringAssert.Contains(McpServersDialog.BuildToolsMarkup(server), dashedAlias);
        StringAssert.Contains(McpServersDialog.BuildToolsMarkup(server), underscoredAlias);
    }

    [TestMethod]
    public async Task TestServerAsync_UpdatesSnapshotWithHttpToolRows()
    {
        using var project = TempDirectory.Create();
        await using var httpServer = McpRuntimeServiceTests.TinyHttpMcpServer.Start(requiredHeaderName: "Authorization", requiredHeaderValue: "Bearer secret-token-value");
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["remote"] = new
                    {
                        url = httpServer.Endpoint,
                        headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret-token-value" },
                    },
                },
            }));
        var service = new McpManagementService(_home.Path);

        var result = await service.TestServerAsync("remote", new McpManagementRequest { ProjectDirectory = project.Path }, CancellationToken.None);

        Assert.AreEqual(McpManagementTestStatus.Succeeded, result.Status);
        Assert.AreEqual(1, result.Tools.Count);
        Assert.IsTrue(httpServer.SawHeader("Authorization", "Bearer secret-token-value"));
        var server = service.CachedSnapshot!.Servers.Single(server => server.Key == "remote");
        Assert.AreEqual(McpManagementTransport.Http, server.Transport);
        Assert.AreEqual(McpManagementTestStatus.Succeeded, server.LastTestStatus);
        Assert.AreEqual(1, server.ExposedToolCount);
        StringAssert.Contains(McpServersDialog.BuildToolsMarkup(server), "mcp__remote__echo");
    }

    [TestMethod]
    public async Task SetToolEnabledAsync_WritesDisabledToolsAndRefreshesRuntimePolicy()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", extraEnv: null);
        var jsonPath = McpConfigDiscovery.GetProjectConfigPath(project.Path);
        var originalJson = File.ReadAllText(jsonPath);
        var service = new McpManagementService(_home.Path);
        var request = new McpManagementRequest { ProjectDirectory = project.Path };
        await service.TestServerAsync("tiny", request, CancellationToken.None);

        var disabledResult = await service.SetToolEnabledAsync("tiny", "echo", enabled: false, McpManagementScope.Project, request, CancellationToken.None);
        await using var disabledRuntime = new McpRuntimeService(_home.Path);
        var disabledSearch = await disabledRuntime.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", null, CancellationToken.None);
        var disabledDescribeDiagnostics = new List<McpRuntimeDiagnostic>();
        var disabledDescribe = await disabledRuntime.DescribeToolAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", "echo", disabledDescribeDiagnostics, CancellationToken.None);
        var disabledCallDiagnostics = new List<McpRuntimeDiagnostic>();
        var disabledCall = await disabledRuntime.CallToolAsync(
            new McpRuntimeRequest { ProjectDirectory = project.Path },
            "tiny",
            "echo",
            new Dictionary<string, object?> { ["text"] = JsonDocument.Parse("\"hi\"").RootElement.Clone() },
            disabledCallDiagnostics,
            CancellationToken.None);

        Assert.AreEqual(McpManagementScope.Project, disabledResult.Scope);
        Assert.IsTrue(disabledResult.Changed);
        CollectionAssert.Contains(disabledResult.DisabledTools.ToArray(), "echo");
        Assert.AreEqual(originalJson, File.ReadAllText(jsonPath), "Tool policy mutations must preserve MCP JSON server definitions.");
        var disabledPolicy = File.ReadAllText(McpPolicyWriter.GetProjectPolicyPath(project.Path));
        StringAssert.Contains(disabledPolicy, "disabled_tools");
        StringAssert.Contains(disabledPolicy, "echo");
        var disabledServer = service.CachedSnapshot!.Servers.Single(server => server.Key == "tiny");
        Assert.IsTrue(disabledServer.DisabledTools.Contains("echo", StringComparer.Ordinal));
        Assert.IsFalse(disabledServer.Tools.Single(tool => tool.Name == "echo").Enabled);
        Assert.AreEqual(2, disabledServer.ExposedToolCount);
        Assert.AreEqual(3, disabledServer.TotalToolCount);
        StringAssert.Contains(McpServersDialog.BuildToolsMarkup(disabledServer), "disabled_by_policy");
        Assert.IsFalse(disabledSearch.Tools.Any(static tool => tool.Name == "echo"));
        Assert.IsNull(disabledDescribe);
        Assert.AreEqual("tool_disabled", disabledDescribeDiagnostics.Single().Code);
        Assert.IsNull(disabledCall);
        Assert.AreEqual("tool_disabled", disabledCallDiagnostics.Single().Code);

        var enabledResult = await service.SetToolEnabledAsync("tiny", "echo", enabled: true, McpManagementScope.Project, request, CancellationToken.None);
        await using var enabledRuntime = new McpRuntimeService(_home.Path);
        var enabledSearch = await enabledRuntime.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", null, CancellationToken.None);

        Assert.IsTrue(enabledResult.Changed);
        Assert.IsFalse(enabledResult.DisabledTools.Contains("echo", StringComparer.Ordinal));
        Assert.AreEqual(originalJson, File.ReadAllText(jsonPath), "Re-enabling tools must preserve MCP JSON server definitions.");
        var enabledPolicy = File.ReadAllText(McpPolicyWriter.GetProjectPolicyPath(project.Path));
        Assert.IsFalse(enabledPolicy.Contains("disabled_tools", StringComparison.Ordinal));
        var enabledServer = service.CachedSnapshot!.Servers.Single(server => server.Key == "tiny");
        Assert.IsFalse(enabledServer.DisabledTools.Contains("echo", StringComparer.Ordinal));
        Assert.IsTrue(enabledServer.Tools.Single(tool => tool.Name == "echo").Enabled);
        Assert.AreEqual(3, enabledServer.ExposedToolCount);
        Assert.IsTrue(enabledSearch.Tools.Any(static tool => tool.Name == "echo"));
    }

    [TestMethod]
    public async Task SetToolEnabledAsync_InAProject_StartsFromTheListOfTheUserThatItsOwnReplaces()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", extraEnv: null);
        var userPolicy = Path.Combine(Directory.CreateDirectory(Path.Combine(_home.Path, ".alta")).FullName, "config.toml");
        File.WriteAllText(userPolicy, "[plugins.mcp.servers.tiny]\ndisabled_tools = [\"echo\"]\n");
        var service = new McpManagementService(_home.Path);
        var request = new McpManagementRequest { ProjectDirectory = project.Path };
        string[] Disabled() => [.. service.RefreshSnapshot(request).Servers.Single(static server => server.Key == "tiny").DisabledTools];

        // The project has no list: one more tool turned off there must not turn the tool of the user's list back on.
        var added = await service.SetToolEnabledAsync("tiny", "add", enabled: false, McpManagementScope.Project, request, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "echo", "add" }, added.DisabledTools.ToArray());
        CollectionAssert.AreEqual(new[] { "echo", "add" }, Disabled());

        // Turned on again one after the other: the empty list stays, or the list of the user would apply again.
        await service.SetToolEnabledAsync("tiny", "add", enabled: true, McpManagementScope.Project, request, CancellationToken.None);
        var last = await service.SetToolEnabledAsync("tiny", "echo", enabled: true, McpManagementScope.Project, request, CancellationToken.None);
        Assert.IsTrue(last.Changed);
        Assert.IsEmpty(Disabled());
        StringAssert.Contains(File.ReadAllText(McpPolicyWriter.GetProjectPolicyPath(project.Path)), "disabled_tools = []");

        // A tool that is already on writes nothing, and the list of the user is never written from the project.
        Assert.IsFalse((await service.SetToolEnabledAsync("tiny", "echo", enabled: true, McpManagementScope.Project, request, CancellationToken.None)).Changed);
        Assert.AreEqual("[plugins.mcp.servers.tiny]\ndisabled_tools = [\"echo\"]\n", File.ReadAllText(userPolicy));
    }

    [TestMethod]
    public async Task TestServerAsync_GivesTheServerTheSecretsOfTheHost_AVaultIncluded_AndTellsTheHostEachValue()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "${secret:VAULT_TOOL}" });
        new CodeAlta.Catalog.Secrets.LocalSecretStore(Path.Combine(_home.Path, ".alta")).Bind("VAULT_TOOL", "personal", "op://Private/Item/credential", "Private › Item › credential", "tests");
        var request = new McpManagementRequest { ProjectDirectory = project.Path };

        // A host without vaults: the server is not started without its secret.
        var without = await new McpManagementService(_home.Path).TestServerAsync("tiny", request, CancellationToken.None);
        Assert.AreEqual(McpManagementTestStatus.Failed, without.Status);
        StringAssert.Contains(without.Diagnostics.Single(), "VAULT_TOOL");

        // The secrets of the host, as the runtime of the sessions has them: the value is told to its masking, then given to the server.
        var issued = new List<string>();
        var uses = new List<string?>();
        var service = new McpManagementService(_home.Path) { SecretIssued = issued.Add, BoundSecrets = () => new OneVault("VAULT_TOOL", "from_the_vault", uses) };
        var result = await service.TestServerAsync("tiny", request, CancellationToken.None);

        Assert.AreEqual(McpManagementTestStatus.Succeeded, result.Status, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.IsTrue(result.Tools.Any(static tool => tool.Name == "from_the_vault"));
        CollectionAssert.Contains(issued, "from_the_vault");
        StringAssert.StartsWith(uses.Last(), "MCP server tiny of ", "A secret that asks before use is asked for this server.");
    }

    // A vault of one secret that is unlocked, as the broker of the host answers for it.
    private sealed class OneVault(string name, string value, List<string?> uses) : CodeAlta.Agent.Runtime.IBoundSecretSource
    {
        public CodeAlta.Agent.Runtime.BoundSecretRead ReadBound(string secret, string? use)
        {
            uses.Add(use);
            return string.Equals(secret, name, StringComparison.OrdinalIgnoreCase)
                ? CodeAlta.Agent.Runtime.BoundSecretRead.Of(value) : CodeAlta.Agent.Runtime.BoundSecretRead.Unavailable($"{secret} is not kept here.");
        }

        public string? AuthorizeUse(string secret, string? use) => null;
    }

    [TestMethod]
    public async Task TestServerAsync_ReportsInvalidHttpWithoutNetworkAccess()
    {
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            """
            { "mcpServers": { "remote": { "url": "ftp://example.invalid/mcp?token=secret-value" } } }
            """);
        var service = new McpManagementService(_home.Path);

        var result = await service.TestServerAsync("remote", new McpManagementRequest { ProjectDirectory = project.Path }, CancellationToken.None);

        Assert.AreEqual(McpManagementTestStatus.Failed, result.Status);
        Assert.AreEqual(0, result.Tools.Count);
        Assert.IsTrue(result.Diagnostics.Any(static diagnostic => diagnostic.Contains("http or https", StringComparison.Ordinal)));
        Assert.IsTrue(result.Diagnostics.All(static diagnostic => !diagnostic.Contains("secret-value", StringComparison.Ordinal)));
        var server = service.CachedSnapshot!.Servers.Single(server => server.Key == "remote");
        Assert.AreEqual(McpManagementTestStatus.Failed, server.LastTestStatus);
        StringAssert.Contains(McpServersDialog.BuildToolsMarkup(server), "failed");
    }

    [TestMethod]
    public async Task TestServerAsync_ReportsTimeoutThroughManagementSnapshot()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "slow", new Dictionary<string, string> { ["MCP_TEST_DELAY_MS"] = "5000" });
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            startup_timeout_ms = 100
            """);
        var service = new McpManagementService(_home.Path);

        var result = await service.TestServerAsync("slow", new McpManagementRequest { ProjectDirectory = project.Path }, CancellationToken.None);

        Assert.AreEqual(McpManagementTestStatus.TimedOut, result.Status);
        Assert.AreEqual(0, result.Tools.Count);
        var server = service.CachedSnapshot!.Servers.Single(server => server.Key == "slow");
        Assert.AreEqual(McpManagementTestStatus.TimedOut, server.LastTestStatus);
        StringAssert.Contains(McpServersDialog.BuildToolsMarkup(server), "timed out");
    }

    [TestMethod]
    public async Task TestServerAsync_ReportsCancellation()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", extraEnv: null);
        var service = new McpManagementService(_home.Path);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await service.TestServerAsync("tiny", new McpManagementRequest { ProjectDirectory = project.Path }, cancellation.Token);

        Assert.AreEqual(McpManagementTestStatus.Canceled, result.Status);
        var server = service.CachedSnapshot!.Servers.Single(server => server.Key == "tiny");
        Assert.AreEqual(McpManagementTestStatus.Canceled, server.LastTestStatus);
    }

    [TestMethod]
    public void Dialog_AutomaticToolDiscoveryKeepsRowsAfterCompletion()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        var globalPath = McpConfigDiscovery.GetGlobalConfigPath(home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        File.WriteAllText(globalPath, "{ \"mcpServers\": {} }");
        var projectPath = McpConfigDiscovery.GetProjectConfigPath(project.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        File.WriteAllText(
            projectPath,
            """
            { "mcpServers": { "remote": { "url": "ftp://example.invalid/mcp" } } }
            """);
        var service = new McpManagementService(_home.Path);
        var dialog = new McpServersDialog(
            service,
            () => new McpManagementRequest { ProjectDirectory = project.Path, UserHomeDirectory = home.Path },
            static (_, _) => Task.CompletedTask,
            static () => null,
            static () => null);
        var root = new DocumentFlow();
        using var session = Terminal.Open(new InMemoryTerminalBackend(new TerminalSize(100, 30)), new TerminalOptions { ImplicitStartInput = true }, force: true);
        var app = new TerminalApp(
            root,
            session.Instance,
            new TerminalAppOptions
            {
                HostKind = TerminalHostKind.Fullscreen,
            });

        InvokeTerminalApp(app, "BeginRun");
        try
        {
            dialog.Show();
            TickTerminalApp(app);
            var row = GetDialogRows(dialog).Single(row => GetDialogRowEntry(row).Key == "remote");
            var detailBeforeTest = GetCurrentDetailVisual(dialog);
            Assert.IsInstanceOfType<Grid>(detailBeforeTest);
            var tabBeforeTest = FindDetailTabControl(dialog);
            Assert.AreEqual(3, tabBeforeTest.Tabs.Count);
            Assert.AreEqual("Config", GetHeaderText(tabBeforeTest.Tabs[0].Header));
            StringAssert.StartsWith(GetHeaderText(tabBeforeTest.Tabs[1].Header), "Tools");
            Assert.AreEqual("Details", GetHeaderText(tabBeforeTest.Tabs[2].Header));
            PumpTerminalUntil(app, () => GetDialogRowEntry(row).LastTestStatus != McpManagementTestStatus.NotRun, TestTime.Seconds(10));

            var rows = GetDialogRows(dialog);
            Assert.IsTrue(rows.Count > 0);
            var updatedRow = rows.Single(row => GetDialogRowEntry(row).Key == "remote");
            Assert.AreSame(row, updatedRow, "Automatic tool discovery should update the selected row in place instead of replacing the sidebar item.");
            var remote = GetDialogRowEntry(updatedRow);
            Assert.AreEqual(McpManagementTestStatus.Failed, remote.LastTestStatus);
            for (var i = 0; i < 20; i++)
            {
                TickTerminalApp(app);
            }

            Assert.AreEqual(rows.Count, GetRenderedDialogRowCount(dialog), "The sidebar should still have rendered rows after the Test Server result is applied.");
            Assert.AreSame(detailBeforeTest, GetCurrentDetailVisual(dialog), "The automatic tool discovery result should not rebuild the selected details pane.");
            Assert.AreSame(tabBeforeTest, FindDetailTabControl(dialog), "The details pane should keep rendering the selected server tabs after automatic discovery completes.");
        }
        finally
        {
            InvokeTerminalApp(app, "EndRun");
        }
    }

    [TestMethod]
    public void Dialog_CloseCancelsInFlightTestServer()
    {
        using var project = TempDirectory.Create();
        // The server answers, and the start times out, long after the bound below: the test ends within it only when
        // the close cancels, however slow the start of the server is on a loaded machine.
        WriteTinyServerConfig(project.Path, "slow", new Dictionary<string, string> { ["MCP_TEST_DELAY_MS"] = "120000" });
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            startup_timeout_ms = 120000
            """);
        var service = new McpManagementService(_home.Path);
        var dialog = new McpServersDialog(
            service,
            () => new McpManagementRequest { ProjectDirectory = project.Path },
            static (_, _) => Task.CompletedTask,
            static () => null,
            static () => null);
        var root = new DocumentFlow();
        using var session = Terminal.Open(new InMemoryTerminalBackend(new TerminalSize(100, 30)), new TerminalOptions { ImplicitStartInput = true }, force: true);
        var app = new TerminalApp(
            root,
            session.Instance,
            new TerminalAppOptions
            {
                HostKind = TerminalHostKind.Fullscreen,
            });

        InvokeTerminalApp(app, "BeginRun");
        try
        {
            dialog.Show();
            TickTerminalApp(app);
            var row = GetDialogRows(dialog).Single(row => GetDialogRowEntry(row).Key == "slow");

            var testTask = InvokeTestServerAsync(dialog, row);
            InvokeDialogClose(dialog);
            PumpTerminalUntilCompleted(app, testTask, TestTime.Seconds(30));

            Assert.IsNull(GetDialogVisual(dialog).App, "Closing the dialog should detach it while the in-flight Test Server operation is canceled.");
        }
        finally
        {
            InvokeTerminalApp(app, "EndRun");
        }
    }

    [TestMethod]
    public void Dialog_AppShutdownCancelsInFlightTestServer()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "slow", new Dictionary<string, string> { ["MCP_TEST_DELAY_MS"] = "5000" });
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            startup_timeout_ms = 10000
            """);
        var service = new McpManagementService(_home.Path);
        var dialog = new McpServersDialog(
            service,
            () => new McpManagementRequest { ProjectDirectory = project.Path },
            static (_, _) => Task.CompletedTask,
            static () => null,
            static () => null);
        var root = new DocumentFlow();
        using var session = Terminal.Open(new InMemoryTerminalBackend(new TerminalSize(100, 30)), new TerminalOptions { ImplicitStartInput = true }, force: true);
        var app = new TerminalApp(
            root,
            session.Instance,
            new TerminalAppOptions
            {
                HostKind = TerminalHostKind.Fullscreen,
            });
        var ended = false;

        InvokeTerminalApp(app, "BeginRun");
        try
        {
            dialog.Show();
            TickTerminalApp(app);
            var row = GetDialogRows(dialog).Single(row => GetDialogRowEntry(row).Key == "slow");

            var testTask = InvokeTestServerAsync(dialog, row);
            InvokeTerminalApp(app, "EndRun");
            ended = true;

            Assert.IsTrue(testTask.Wait(TestTime.Seconds(3)), "App shutdown should cancel the in-flight MCP Test Server operation promptly.");
            testTask.GetAwaiter().GetResult();
        }
        finally
        {
            if (!ended)
            {
                InvokeTerminalApp(app, "EndRun");
            }
        }
    }

    [TestMethod]
    public void Dialog_ToolsTabKeepsDetailPaneVisibleAfterSuccessfulTestServer()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", extraEnv: null);
        var service = new McpManagementService(_home.Path);
        var dialog = new McpServersDialog(
            service,
            () => new McpManagementRequest { ProjectDirectory = project.Path, UserHomeDirectory = home.Path },
            static (_, _) => Task.CompletedTask,
            static () => null,
            static () => null);
        var root = new DocumentFlow();
        using var session = Terminal.Open(new InMemoryTerminalBackend(new TerminalSize(120, 35)), new TerminalOptions { ImplicitStartInput = true }, force: true);
        var app = new TerminalApp(
            root,
            session.Instance,
            new TerminalAppOptions
            {
                HostKind = TerminalHostKind.Fullscreen,
            });

        InvokeTerminalApp(app, "BeginRun");
        try
        {
            dialog.Show();
            TickTerminalApp(app);
            var row = GetDialogRows(dialog).Single(row => GetDialogRowEntry(row).Key == "tiny");

            var testServerButton = FindDialogButton(dialog, "Test");
            app.Focus(testServerButton);
            ((InMemoryTerminalBackend)session.Instance.Backend).PushEvent(new TerminalKeyEvent { Key = TerminalKey.Enter });
            PumpTerminalUntil(app, () => GetDialogRowEntry(row).LastTestStatus == McpManagementTestStatus.Succeeded, TestTime.Seconds(10));

            var detailPane = FindDetailTabControl(dialog);
            for (var i = 0; i < 5; i++)
            {
                TickTerminalApp(app);
            }

            Assert.AreSame(detailPane, FindDetailTabControl(dialog), "The Test Server completion should not replace the selected details tab control before the user changes tabs.");
            app.Focus(detailPane);
            ((InMemoryTerminalBackend)session.Instance.Backend).PushEvent(new TerminalKeyEvent { Key = TerminalKey.Right });
            TickTerminalApp(app);
            for (var i = 0; i < 5; i++)
            {
                TickTerminalApp(app);
            }

            var currentDetailPane = FindDetailTabControl(dialog);
            Assert.AreSame(detailPane, currentDetailPane, "Switching to the Tools tab should keep the selected details tab control attached.");
            Assert.AreEqual(1, detailPane.SelectedIndex);
            var toolsScrollViewer = detailPane.EnumerateVisualsDepthFirst().OfType<ScrollViewer>().SingleOrDefault(viewer => viewer.Content is DataGridControl);
            Assert.IsNotNull(toolsScrollViewer, "The Tools tab should host the DataGrid in a scroll viewer so wide tool columns can scroll horizontally.");
            Assert.IsTrue(toolsScrollViewer.HorizontalScrollEnabled);
        }
        finally
        {
            InvokeTerminalApp(app, "EndRun");
        }
    }

    private static void WriteTinyServerConfig(string root, string server, IReadOnlyDictionary<string, string>? extraEnv)
    {
        var path = McpConfigDiscovery.GetProjectConfigPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var definition = new
        {
            mcpServers = new Dictionary<string, object>
            {
                [server] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath },
                    env = extraEnv ?? new Dictionary<string, string>(),
                },
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(definition));
    }

    private static void WriteProjectPolicy(string projectPath, string content)
    {
        var path = McpPolicyWriter.GetProjectPolicyPath(projectPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static IReadOnlyList<object> GetDialogRows(McpServersDialog dialog)
    {
        var field = typeof(McpServersDialog).GetField("_servers", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        return ((IEnumerable)field.GetValue(dialog)!).Cast<object>().ToArray();
    }

    private static McpManagementServerSnapshot GetDialogRowEntry(object row)
    {
        var property = row.GetType().GetProperty("Entry", BindingFlags.Instance | BindingFlags.Public);
        Assert.IsNotNull(property);
        return (McpManagementServerSnapshot)property.GetValue(row)!;
    }

    private static object CreateDialogRow(McpManagementServerSnapshot entry)
    {
        var rowType = typeof(McpServersDialog).GetNestedType("McpServerRow", BindingFlags.NonPublic);
        Assert.IsNotNull(rowType);
        var row = Activator.CreateInstance(
            rowType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [entry, false],
            culture: null);
        Assert.IsNotNull(row);
        return row;
    }

    private static string GetDialogRowStateValue(object row, string propertyName)
    {
        var property = row.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
        Assert.IsNotNull(property);
        var state = property.GetValue(row);
        Assert.IsNotNull(state);
        var valueProperty = state.GetType().GetProperty("Value", BindingFlags.Instance | BindingFlags.Public);
        Assert.IsNotNull(valueProperty);
        return (string?)valueProperty.GetValue(state) ?? string.Empty;
    }

    private static Button FindDialogButton(McpServersDialog dialog, string text)
    {
        return GetDialogVisual(dialog).EnumerateVisualsDepthFirst()
            .OfType<Button>()
            .Single(button => button.Content is TextBlock textBlock && string.Equals(textBlock.Text, text, StringComparison.Ordinal));
    }

    private static Visual GetDialogVisual(McpServersDialog dialog)
        => (Visual)typeof(McpServersDialog).GetField("_dialog", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;

    private static void InvokeDialogClose(McpServersDialog dialog)
    {
        var method = typeof(McpServersDialog).GetMethod("Close", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        method.Invoke(dialog, null);
    }

    private static int GetRenderedDialogRowCount(McpServersDialog dialog)
    {
        var serverList = typeof(McpServersDialog).GetField("_serverList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        var itemVisuals = serverList.GetType().GetField("_itemVisuals", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serverList)!;
        return (int)itemVisuals.GetType().GetProperty("Count")!.GetValue(itemVisuals)!;
    }

    private static Visual GetCurrentDetailVisual(McpServersDialog dialog)
    {
        var detailHost = typeof(McpServersDialog).GetField("_detailHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        return (Visual)detailHost.GetType().GetField("_currentChild", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(detailHost)!;
    }

    private static TabControl FindDetailTabControl(McpServersDialog dialog)
        => GetCurrentDetailVisual(dialog).EnumerateVisualsDepthFirst().OfType<TabControl>().Single();

    private static string GetHeaderText(Visual header)
        => header switch
        {
            TextBlock textBlock => textBlock.Text ?? string.Empty,
            Markup markup => markup.Text ?? string.Empty,
            _ => header.ToString() ?? string.Empty,
        };

    private static Task InvokeTestServerAsync(McpServersDialog dialog, object row)
    {
        var method = typeof(McpServersDialog).GetMethod("TestServerAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        return (Task)method.Invoke(dialog, [row, false])!;
    }

    private static void PumpTerminalUntil(TerminalApp app, Func<bool> predicate, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!predicate() && stopwatch.Elapsed < timeout)
        {
            TickTerminalApp(app);
            Thread.Sleep(10);
        }

        TickTerminalApp(app);
        Assert.IsTrue(predicate(), "Timed out waiting for the MCP dialog condition.");
    }

    private static void PumpTerminalUntilCompleted(TerminalApp app, Task task, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!task.IsCompleted && stopwatch.Elapsed < timeout)
        {
            TickTerminalApp(app);
            Thread.Sleep(10);
        }

        TickTerminalApp(app);
        Assert.IsTrue(task.IsCompleted, "Timed out waiting for the MCP Test Server dialog operation to complete.");
    }

    private static void TickTerminalApp(TerminalApp app)
    {
        var tickMethod = typeof(TerminalApp).GetMethod("Tick", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(tickMethod);
        tickMethod.Invoke(app, [null]);
    }

    private static void InvokeTerminalApp(TerminalApp app, string methodName)
    {
        var method = typeof(TerminalApp).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        method.Invoke(app, null);
    }

    private static string TinyServerAssemblyPath
        => Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll");

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory()
            => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CodeAlta.McpManagementServiceTests." + Guid.NewGuid().ToString("N"));

        public string Path { get; }

        public static TempDirectory Create()
        {
            var directory = new TempDirectory();
            Directory.CreateDirectory(directory.Path);
            return directory;
        }

        public void Dispose()
        {
            // A cancelled test server is killed, and the test may end before Windows has ended the process, which still
            // holds this folder as its working directory: tens of milliseconds on a loaded machine. A server that never
            // ends still fails the test once the deadline passes.
            var deadline = Environment.TickCount64 + 10_000;
            while (Directory.Exists(Path))
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                }
                catch (IOException) when (Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }
}
