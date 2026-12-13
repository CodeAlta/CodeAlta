using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using Microsoft.Extensions.AI;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AgentToolsTests
{
    [TestMethod]
    public async Task ReadFileTool_ReadsLineWindowFromWorkingDirectory()
    {
        using var temp = TestTempDirectory.Create();
        var filePath = Path.Combine(temp.Path, "sample.txt");
        await File.WriteAllLinesAsync(filePath, ["alpha", "beta", "gamma"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse("""{"path":"sample.txt","offset":2,"limit":2}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        Assert.AreEqual("2:beta" + Environment.NewLine + "3:gamma", output, "the number, a colon, then the line as it is");
    }

    [TestMethod]
    public async Task ReadFileTool_SupportsNegativeOffsetFromEnd()
    {
        using var temp = TestTempDirectory.Create();
        var filePath = Path.Combine(temp.Path, "sample.txt");
        await File.WriteAllLinesAsync(filePath, ["alpha", "beta", "gamma", "delta"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse("""{"path":"sample.txt","offset":-2,"limit":2}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        Assert.AreEqual("3:gamma" + Environment.NewLine + "4:delta", output);
    }

    [TestMethod]
    public async Task ReadFileTool_ReturnsFailureForOffsetZero()
    {
        using var temp = TestTempDirectory.Create();
        var filePath = Path.Combine(temp.Path, "sample.txt");
        await File.WriteAllLinesAsync(filePath, ["alpha", "beta"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse("""{"path":"sample.txt","offset":0}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "0 is not allowed");
    }

    [TestMethod]
    public async Task ReadFileTool_AcceptsAbsolutePath()
    {
        using var temp = TestTempDirectory.Create();
        var filePath = Path.Combine(temp.Path, "sample.txt");
        await File.WriteAllLinesAsync(filePath, ["alpha", "beta"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse($$"""{"path":{{JsonSerializer.Serialize(filePath)}}}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "1:alpha");
        StringAssert.Contains(output, "2:beta");
    }

    [TestMethod]
    public async Task ReadFileTool_ReturnsEmptyTextWhenOffsetIsPastEndOfFile()
    {
        using var temp = TestTempDirectory.Create();
        var filePath = Path.Combine(temp.Path, "sample.txt");
        await File.WriteAllLinesAsync(filePath, ["alpha", "beta"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse("""{"path":"sample.txt","offset":10}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(string.Empty, Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value);
    }

    [TestMethod]
    public async Task GrepTool_UsesXenoAtomGlobPatternMatching()
    {
        using var temp = TestTempDirectory.Create();
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "file7.txt"), ["match"]).ConfigureAwait(false);
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "filex.txt"), ["match"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "grep");
        using var args = JsonDocument.Parse("""{"pattern":"match","glob":"file[0-9].txt"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "file7.txt:1: match");
        Assert.IsFalse(output.Contains("filex.txt:1: match", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GrepTool_SearchesMultiplePathsAndGlobs()
    {
        using var temp = TestTempDirectory.Create();
        var sourcePath = Path.Combine(temp.Path, "src");
        var docsPath = Path.Combine(temp.Path, "docs");
        Directory.CreateDirectory(sourcePath);
        Directory.CreateDirectory(docsPath);
        await File.WriteAllLinesAsync(Path.Combine(sourcePath, "alpha.cs"), ["match from cs"]).ConfigureAwait(false);
        await File.WriteAllLinesAsync(Path.Combine(docsPath, "guide.md"), ["match from md"]).ConfigureAwait(false);
        await File.WriteAllLinesAsync(Path.Combine(docsPath, "notes.txt"), ["match from txt"]).ConfigureAwait(false);
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "outside.cs"), ["match outside requested paths"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "grep");
        using var args = JsonDocument.Parse("""{"path":["src","docs"],"pattern":"match","glob":["*.cs","*.md"]}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "alpha.cs:1: match from cs");
        StringAssert.Contains(output, "guide.md:1: match from md");
        Assert.IsFalse(output.Contains("notes.txt:1: match from txt", StringComparison.Ordinal));
        Assert.IsFalse(output.Contains("outside.cs:1: match outside requested paths", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ListDirTool_AcceptsAbsolutePath()
    {
        using var temp = TestTempDirectory.Create();
        var folderPath = Path.Combine(temp.Path, "nested");
        Directory.CreateDirectory(folderPath);
        await File.WriteAllTextAsync(Path.Combine(folderPath, "sample.txt"), "hello").ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "list_dir");
        using var args = JsonDocument.Parse($$"""{"path":{{JsonSerializer.Serialize(folderPath)}}}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "[file] sample.txt");
    }

    [TestMethod]
    public async Task ListDirTool_ReturnsEmptyDirectoryMarker()
    {
        using var temp = TestTempDirectory.Create();
        var folderPath = Path.Combine(temp.Path, "empty");
        Directory.CreateDirectory(folderPath);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "list_dir");
        using var args = JsonDocument.Parse("""{"path":"empty"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        Assert.AreEqual("(empty directory)", Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value);
    }

    [TestMethod]
    public async Task ListDirTool_ReturnsFailureWhenPathIsFile()
    {
        using var temp = TestTempDirectory.Create();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "sample.txt"), "hello").ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "list_dir");
        using var args = JsonDocument.Parse("""{"path":"sample.txt"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "is not a directory");
    }

    [TestMethod]
    public async Task GrepTool_HonorsGitIgnoreWhenSearchingInsideRepository()
    {
        using var temp = TestTempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(temp.Path, ".git"));
        await File.WriteAllTextAsync(
                Path.Combine(temp.Path, ".git", "config"),
                """
                [core]
                    repositoryformatversion = 0
                    filemode = false
                    bare = false
                """)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, ".gitignore"), "ignored.txt" + Environment.NewLine).ConfigureAwait(false);
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "tracked.txt"), ["match"]).ConfigureAwait(false);
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "ignored.txt"), ["match"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "grep");
        using var args = JsonDocument.Parse("""{"pattern":"match","glob":"*.txt"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "tracked.txt:1: match");
        Assert.IsFalse(output.Contains("ignored.txt:1: match", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GrepTool_SearchesSingleFileUsingRegularExpressions()
    {
        using var temp = TestTempDirectory.Create();
        var filePath = Path.Combine(temp.Path, "sample.txt");
        await File.WriteAllLinesAsync(filePath, ["Alpha", "Beta42", "Beta"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "grep");
        using var args = JsonDocument.Parse("""{"path":"sample.txt","pattern":"^Beta\\d+$"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        Assert.AreEqual("sample.txt:2: Beta42", output);
    }

    [TestMethod]
    public async Task GrepTool_AcceptsAbsolutePath()
    {
        using var temp = TestTempDirectory.Create();
        var filePath = Path.Combine(temp.Path, "sample.txt");
        await File.WriteAllLinesAsync(filePath, ["Alpha", "Beta42"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "grep");
        using var args = JsonDocument.Parse($$"""{"path":{{JsonSerializer.Serialize(filePath)}},"pattern":"^Beta\\d+$"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        Assert.AreEqual("sample.txt:2: Beta42", output);
    }

    [TestMethod]
    public async Task GrepTool_ReturnsNoMatchesSentinelWhenNothingMatches()
    {
        using var temp = TestTempDirectory.Create();
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "sample.txt"), ["alpha", "beta"]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "grep");
        using var args = JsonDocument.Parse("""{"pattern":"gamma"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        Assert.AreEqual("(no matches)", Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value);
    }

    [TestMethod]
    public async Task WebGetTool_FetchesAndSimplifiesHtml()
    {
        using var htmlContent = new StringContent("<html><body><h1>Hello</h1><p>world</p></body></html>");
        htmlContent.Headers.ContentType = new("text/html");
        using var handler = new StubHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = htmlContent,
            });
        using var httpClient = new HttpClient(handler);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(Environment.CurrentDirectory, httpClient: httpClient));
        var tool = tools.Single(static tool => tool.Spec.Name == "webget");
        using var args = JsonDocument.Parse("""{"url":"https://example.test/docs"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        Assert.AreEqual("Hello world", output);
    }

    [TestMethod]
    public async Task WebGetTool_CanReturnRawHtmlWhenRequested()
    {
        using var htmlContent = new StringContent("<html><body><h1>Hello</h1><p>world</p></body></html>");
        htmlContent.Headers.ContentType = new("text/html");
        using var handler = new StubHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = htmlContent,
            });
        using var httpClient = new HttpClient(handler);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(Environment.CurrentDirectory, httpClient: httpClient));
        var tool = tools.Single(static tool => tool.Spec.Name == "webget");
        using var args = JsonDocument.Parse("""{"url":"https://example.test/docs","rawHtml":true}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        Assert.AreEqual("<html><body><h1>Hello</h1><p>world</p></body></html>", output);
    }

    [TestMethod]
    public async Task WebGetTool_CanIncludeHttpStatusMetadataWhenRequested()
    {
        using var content = new StringContent("""{"ok":true}""");
        content.Headers.ContentType = new("application/json");
        using var handler = new StubHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                ReasonPhrase = "Accepted",
                Content = content,
            });
        using var httpClient = new HttpClient(handler);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(Environment.CurrentDirectory, httpClient: httpClient));
        var tool = tools.Single(static tool => tool.Spec.Name == "webget");
        using var args = JsonDocument.Parse("""{"url":"https://example.test/jobs/42","includeHttpStatus":true}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "HTTP 202 Accepted");
        StringAssert.Contains(output, "content-type: application/json");
        StringAssert.Contains(output, "{\"ok\":true}");
    }

    [TestMethod]
    public async Task WebGetTool_ReturnsFailureForHttpStatusErrors()
    {
        using var handler = new StubHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                ReasonPhrase = "Not Found",
                Content = new StringContent("missing"),
            });
        using var httpClient = new HttpClient(handler);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(Environment.CurrentDirectory, httpClient: httpClient));
        var tool = tools.Single(static tool => tool.Spec.Name == "webget");
        using var args = JsonDocument.Parse("""{"url":"https://example.test/missing"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(result.Error, Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value);
        StringAssert.Contains(result.Error, "HTTP 404");
        StringAssert.Contains(result.Error, "https://example.test/missing");
    }

    [TestMethod]
    public async Task WebGetTool_ReturnsFailureWhenRequestTimesOut()
    {
        using var handler = new StubHttpMessageHandler(
            async (_, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("late response"),
                };
            });
        using var httpClient = new HttpClient(handler);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            Environment.CurrentDirectory,
            httpClient: httpClient,
            webGetTimeout: TimeSpan.FromMilliseconds(50)));
        var tool = tools.Single(static tool => tool.Spec.Name == "webget");
        using var args = JsonDocument.Parse("""{"url":"https://example.test/slow"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "timed out");
    }

    [TestMethod]
    public async Task WebGetTool_RejectsUnsupportedSchemes()
    {
        using var toolsTemp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(toolsTemp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "webget");
        using var args = JsonDocument.Parse("""{"url":"file:///tmp/example.txt"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "scheme is not supported");
        StringAssert.Contains(result.Error, "http or https");
    }

    [TestMethod]
    public async Task ReadFileTool_ReturnsFailureForBinaryFiles()
    {
        using var temp = TestTempDirectory.Create();
        var binaryPath = Path.Combine(temp.Path, "sample.bin");
        await File.WriteAllBytesAsync(binaryPath, [0x41, 0x00, 0x42]).ConfigureAwait(false);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse("""{"path":"sample.bin"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "binary file");
        StringAssert.Contains(result.Error, "text files");
    }

    [TestMethod]
    public async Task ShellCommandTool_UsesPlatformShellAndCapturesOutput()
    {
        using var temp = TestTempDirectory.Create();
        AgentPermissionRequest? observedRequest = null;
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            onPermissionRequest: (request, _) =>
            {
                observedRequest = request;
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
            }));
        var tool = tools.Single(static tool => tool.Spec.Name == "shell_command");
        var command = OperatingSystem.IsWindows()
            ? "Write-Output 'hello from pwsh'"
            : "printf 'hello from sh\\n'";
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}}}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsNotNull(observedRequest);
        Assert.AreEqual("commandExecution", observedRequest.Kind);
        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "exit_code: 0");
        StringAssert.Contains(output, "stdout:");
        StringAssert.Contains(output, "hello from");
        StringAssert.Contains(output, temp.Path);
    }

    [TestMethod]
    public async Task ShellCommandTool_RunsWithTheEnvironmentOfTheSession()
    {
        using var temp = TestTempDirectory.Create();
        var options = CreateOptions(temp.Path);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(new AgentBuiltInToolOptions
        {
            ProviderId = options.ProviderId, SessionId = options.SessionId, WorkingDirectory = temp.Path, OnPermissionRequest = options.OnPermissionRequest,
            Provider = options.Provider,
            Environment = new AgentProcessEnvironment([new("GIT_AUTHOR_EMAIL", "alex@contoso.example"), new("GH_CONFIG_DIR", "gh-contoso")]),
        });
        var tool = tools.Single(static tool => tool.Spec.Name == "shell_command");
        var command = OperatingSystem.IsWindows()
            ? "Write-Output \"[$env:GIT_AUTHOR_EMAIL|$env:GH_CONFIG_DIR|$env:NO_COLOR]\""
            : "printf '[%s|%s|%s]\\n' \"$GIT_AUTHOR_EMAIL\" \"$GH_CONFIG_DIR\" \"$NO_COLOR\"";
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}}}""");

        var result = await tool.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()), CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        StringAssert.Contains(Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value, "[alex@contoso.example|gh-contoso|1]");
    }

    [TestMethod]
    [DoNotParallelize] // Changes CLICOLOR_FORCE inherited by child processes.
    public void ShellStartInfo_TurnsColorsOff_WithoutTheVariableThatForcesThemOnInTheToolsOfMacOS()
    {
        using var temp = TestTempDirectory.Create();
        var inherited = Environment.GetEnvironmentVariable("CLICOLOR_FORCE");
        Environment.SetEnvironmentVariable("CLICOLOR_FORCE", "1");
        try
        {
            var startInfo = AgentBuiltInToolFactory.CreateShellStartInfo("echo", temp.Path);

            Assert.AreEqual("1", startInfo.Environment["NO_COLOR"]);
            Assert.AreEqual("0", startInfo.Environment["CLICOLOR"]);
            // The `ls` of macOS colors its output as soon as CLICOLOR_FORCE is set, whatever its value.
            Assert.IsFalse(startInfo.Environment.ContainsKey("CLICOLOR_FORCE"), "nor inherited");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLICOLOR_FORCE", inherited);
        }
    }

    [TestMethod]
    public void ShellStartInfo_SetsNothingMoreWithoutAnEnvironment()
    {
        using var temp = TestTempDirectory.Create();
        var inherited = Environment.GetEnvironmentVariable("GIT_AUTHOR_EMAIL");

        var plain = AgentBuiltInToolFactory.CreateShellStartInfo("echo", temp.Path);
        var empty = AgentBuiltInToolFactory.CreateShellStartInfo("echo", temp.Path, AgentProcessEnvironment.Empty);

        Assert.AreEqual(inherited, plain.Environment.TryGetValue("GIT_AUTHOR_EMAIL", out var value) ? value : null);
        CollectionAssert.AreEquivalent(plain.Environment.ToArray(), empty.Environment.ToArray());
    }

    [TestMethod]
    public async Task ShellCommandTool_CapturesUnicodeOnBothWindowsPowerShellStreams()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows PowerShell output encoding.");

        using var temp = TestTempDirectory.Create();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "shell_command");
        const string command = "$s = 'caf' + [char]0xE9 + [char]0x6C34; Write-Output $s; [Console]::Error.WriteLine($s)";
        var args = JsonSerializer.SerializeToElement(new { command });
        var result = await tool.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args),
            CancellationToken.None).ConfigureAwait(false);

        Assert.IsTrue(result.Success, result.Error);
        var captured = result.Structured!.Value;
        Assert.AreEqual("café水", captured.GetProperty("stdout").GetString()!.TrimEnd());
        Assert.AreEqual("café水", captured.GetProperty("stderr").GetString()!.TrimEnd());
    }

    [TestMethod]
    public async Task ShellCommandTool_SupportsUsingParamQuotesAndUnicodeParseErrorsOnWindows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows PowerShell script wrapper.");

        using var temp = TestTempDirectory.Create();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "shell_command");
        async Task<JsonElement> RunAsync(string command)
        {
            var args = JsonSerializer.SerializeToElement(new { command });
            var result = await tool.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args),
                CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(result.Structured, result.Error);
            return result.Structured!.Value;
        }

        // `using namespace` and `param(...)` must remain valid at line 1 of the user script, and curly quotes / multiline text must round-trip.
        var usingRes = await RunAsync("using namespace System.Text\n[StringBuilder]::new(\"café’s\").ToString()");
        Assert.AreEqual(0, usingRes.GetProperty("exitCode").GetInt32(), usingRes.GetProperty("stderr").GetString());
        Assert.AreEqual("café’s", usingRes.GetProperty("stdout").GetString()!.TrimEnd());

        var paramRes = await RunAsync("param($v = 'ok')\nWrite-Output $v");
        Assert.AreEqual(0, paramRes.GetProperty("exitCode").GetInt32());
        Assert.AreEqual("ok", paramRes.GetProperty("stdout").GetString()!.TrimEnd());

        var exitRes = await RunAsync("exit 23");
        Assert.AreEqual(23, exitRes.GetProperty("exitCode").GetInt32());

        var nativeExitRes = await RunAsync("cmd /c exit 37");
        Assert.AreEqual(37, nativeExitRes.GetProperty("exitCode").GetInt32());

        // Non-ASCII parse errors occur after UTF-8 output encoding is set, so stderr stays UTF-8 and exits non-zero.
        var parseErrRes = await RunAsync("café )");
        Assert.AreNotEqual(0, parseErrRes.GetProperty("exitCode").GetInt32());
        StringAssert.Contains(parseErrRes.GetProperty("stderr").GetString()!, "café");
    }

    [TestMethod]
    public async Task ShellCommandTool_PreservesFinalExternalExitCodeOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "shell_command");
        using var args = JsonDocument.Parse("""{"command":"cmd /c \"exit 7\""}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        Assert.AreEqual("shell_command exited with code 7.", result.Error);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "exit_code: 7");
    }

    // A program of a command that crashes ends with the code of its exception: the job of the command says so for every
    // process in it, so that Windows shows no crash dialog and starts no debugger, which would wait for an answer on the
    // desktop while the command never ends (#558). Also behind cmd and Windows PowerShell, which reset the error mode
    // their programs inherit.
    [TestMethod]
    public async Task ShellCommandTool_OnWindows_EndsAProgramThatCrashesWithTheCodeOfItsException()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = TestTempDirectory.Create();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "shell_command");
        async Task<string> RunAsync(string script)
        {
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            var command = $"cmd /c powershell -NoProfile -EncodedCommand {encoded}; \"exit=$LASTEXITCODE\"";
            var result = await tool.Handler(
                    new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, JsonSerializer.SerializeToElement(new { command })),
                    CancellationToken.None)
                .WithinAsync(TestTime.Minutes(1)).ConfigureAwait(false);
            return (result.Error ?? string.Empty) + string.Concat(result.Items.OfType<AgentToolResultItem.Text>().Select(static item => item.Value));
        }

        // The limit of the job a program of the command is in, read before anything crashes: JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION.
        var limits = await RunAsync("""
            $job = Add-Type -PassThru -Name JobLimits -Namespace CodeAltaTests -MemberDefinition '[DllImport("kernel32.dll")] public static extern bool QueryInformationJobObject(IntPtr job, int infoClass, byte[] info, int length, IntPtr returned);'
            $info = New-Object byte[] 144
            [void]$job::QueryInformationJobObject([IntPtr]::Zero, 9, $info, $info.Length, [IntPtr]::Zero)
            'limits={0}' -f [BitConverter]::ToUInt32($info, 16)
            """).ConfigureAwait(false);
        var match = System.Text.RegularExpressions.Regex.Match(limits, @"limits=(\d+)");
        Assert.IsTrue(match.Success, limits);
        Assert.AreEqual(0x400u, uint.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) & 0x400u, limits);

        // An exception nothing handles, on a thread of a .NET program (PowerShell 7, started by Windows PowerShell): 0xE0434352.
        if (!(Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Any(static folder => File.Exists(Path.Combine(folder.Trim('"'), "pwsh.exe"))))
        {
            Assert.Inconclusive("PowerShell 7 is the program this test crashes.");
        }

        var crash = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(
            "[System.Threading.Thread]::new([System.Threading.ThreadStart]{ throw 'crash' }).Start(); Start-Sleep -Seconds 60"));
        var crashed = await RunAsync($"& pwsh -NoProfile -EncodedCommand {crash}; exit $LASTEXITCODE").ConfigureAwait(false);
        StringAssert.Contains(crashed, "exit=-532462766");
    }

    [TestMethod]
    public async Task ShellCommandTool_StreamsProgressWhileCommandRuns()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "shell_command");
        var command = OperatingSystem.IsWindows()
            ? "$stdout = [Console]::Out; $stderr = [Console]::Error; $stdout.WriteLine('step 1'); Start-Sleep -Milliseconds 50; $stderr.WriteLine('step 2');"
            : "printf 'step 1\\n'; sleep 0.05; printf 'step 2\\n' >&2";
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}}}""");
        var progress = new List<AgentToolProgressUpdate>();

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone(),
                    (update, _) =>
                    {
                        progress.Add(update);
                        return ValueTask.CompletedTask;
                    }),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        Assert.IsTrue(progress.Count >= 2);
        Assert.IsTrue(progress.Any(static update => update.Details?.GetProperty("stream").GetString() == "stdout" && update.Delta.Contains("step 1", StringComparison.Ordinal)));
        Assert.IsTrue(progress.Any(static update => update.Details?.GetProperty("stream").GetString() == "stderr" && update.Delta.Contains("step 2", StringComparison.Ordinal)));

        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "step 1");
        StringAssert.Contains(output, "step 2");
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public async Task ShellCommandTool_BoundsOutputCollectionAfterShellExits(bool cancel, bool hasTimeout)
    {
        using var temp = TestTempDirectory.Create();
        using var cancellation = new CancellationTokenSource();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path))
            .Single(static tool => tool.Spec.Name == "shell_command");
        // The child deliberately inherits both output pipes and outlives the shell, as a
        // desktop application launched with Process.Start does. Never use a real app/profile.
        var command = OperatingSystem.IsWindows()
            ? """
              $start = [Diagnostics.ProcessStartInfo]::new()
              $start.FileName = (Get-Process -Id $PID).Path
              $start.UseShellExecute = $false
              $start.ArgumentList.Add('-NoProfile')
              $start.ArgumentList.Add('-Command')
              $start.ArgumentList.Add('Start-Sleep -Seconds 60')
              $child = [Diagnostics.Process]::Start($start)
              [IO.File]::WriteAllText((Join-Path (Get-Location) 'process-ids.txt'), "$PID,$($child.Id)")
              [Console]::Out.WriteLine('child-started')
              """
            : "sleep 60 & child=$!; printf '%s,%s' \"$$\" \"$child\" > process-ids.txt; printf 'child-started\\n'";
        // The deadline counts from the shell's start: it must outlast the start and the exit of the shell on a loaded machine,
        // so that it ends while only the child holds the pipes.
        const int timeoutMs = 15000;
        int? configuredTimeout = hasTimeout ? (cancel ? 30000 : timeoutMs) : null;
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}},"timeoutMs":{{JsonSerializer.Serialize(configuredTimeout)}}}""");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = tool.Handler(
            new AgentToolInvocation(
                ModelProviderIds.OpenAIResponses,
                "session-1",
                "tool-1",
                tool.Spec.Name,
                args.RootElement.Clone(),
                (update, _) =>
                {
                    if (update.Delta.Contains("child-started", StringComparison.Ordinal))
                    {
                        started.TrySetResult();
                    }

                    return ValueTask.CompletedTask;
                }),
            cancellation.Token);
        Process? child = null;
        try
        {
            await started.Task.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);
            var ids = (await File.ReadAllTextAsync(Path.Combine(temp.Path, "process-ids.txt")).ConfigureAwait(false))
                .Split(',').Select(int.Parse).ToArray();
            child = Process.GetProcessById(ids[1]);
            // Retain the handle before waiting; never look the PID up again during cleanup.
            _ = child.SafeHandle;
            // When it is not found, the shell already exited, but its child still holds the pipes.
            Process.TryGetProcessById(ids[0], out Process? shell);

            if (shell is not null)
            {
                using (shell)
                {
                    await shell.WaitForExitAsync().WithinAsync(TestTime.Seconds(10)).ConfigureAwait(false);
                }
            }

            Assert.IsFalse(child.HasExited, "The regression requires a child still holding the shell's pipes.");
            if (cancel)
            {
                cancellation.Cancel();
            }

            var result = await execution.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);
            Assert.IsFalse(result.Success);
            Assert.AreEqual(cancel ? "shell_command was canceled." : $"shell_command timed out after {timeoutMs} ms.", result.Error);
        }
        finally
        {
            cancellation.Cancel();
            // The shell is already gone or is terminated by the tool's cancellation path.
            // Only terminate the child whose original process handle this test retained.
            // If startup failed before acquiring it, its own 60-second sleep bounds its life.
            if (child is not null)
            {
                using (child)
                {
                    try
                    {
                        child.Kill(entireProcessTree: true);
                        await child.WaitForExitAsync().WithinAsync(TestTime.Seconds(10)).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }

            try
            {
                await execution.WithinAsync(TestTime.Seconds(10)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [TestMethod]
    public async Task ShellCommandTool_Canceled_EndsWhatAnExitedChildLeftBehind()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows job objects.");
        using var temp = TestTempDirectory.Create();
        using var cancellation = new CancellationTokenSource();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path))
            .Single(static tool => tool.Spec.Name == "shell_command");
        // A child starts a grandchild and exits at once, as the npm shim leaves node: no parent of the grandchild runs, so
        // the tree of the shell no longer reaches it. The shell itself goes on running.
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "intermediate.ps1"), IntermediateScript).ConfigureAwait(false);
        const string command = "& (Get-Process -Id $PID).Path -NoProfile -File intermediate.ps1 grandchild.txt; [Console]::Out.WriteLine('intermediate-exited'); Start-Sleep -Seconds 60";
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}}}""");
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone(),
                (update, _) =>
                {
                    if (update.Delta.Contains("intermediate-exited", StringComparison.Ordinal)) exited.TrySetResult();
                    return ValueTask.CompletedTask;
                }),
            cancellation.Token);
        Process? grandchild = null;
        try
        {
            await exited.Task.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);
            grandchild = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(Path.Combine(temp.Path, "grandchild.txt")).ConfigureAwait(false), CultureInfo.InvariantCulture));
            _ = grandchild.SafeHandle;
            Assert.IsFalse(grandchild.HasExited, "The regression requires a grandchild that outlives its parent.");

            cancellation.Cancel();
            var result = await execution.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);

            Assert.AreEqual("shell_command was canceled.", result.Error);
            await grandchild.WaitForExitAsync().WithinAsync(TestTime.Seconds(10)).ConfigureAwait(false);
        }
        finally
        {
            cancellation.Cancel();
            if (grandchild is not null)
            {
                using (grandchild)
                {
                    try
                    {
                        grandchild.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    await grandchild.WaitForExitAsync();
                }
            }
        }
    }

    // Starts a grandchild that sleeps, writes its id to the file the argument names, and exits at once. The grandchild has a
    // console of its own, so the end of the console of the shell does not end it.
    internal const string IntermediateScript = """
        $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.ArgumentList.Add('-NoProfile')
        $start.ArgumentList.Add('-Command')
        $start.ArgumentList.Add('Start-Sleep -Seconds 60')
        $grandchild = [Diagnostics.Process]::Start($start)
        [IO.File]::WriteAllText((Join-Path (Get-Location) $args[0]), "$($grandchild.Id)")
        """;

    [TestMethod]
    public async Task ShellCommandTool_TimesOutWhileShellIsStillRunning()
    {
        using var temp = TestTempDirectory.Create();
        using var cancellation = new CancellationTokenSource(TestTime.Seconds(15));
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path))
            .Single(static tool => tool.Spec.Name == "shell_command");
        var command = OperatingSystem.IsWindows() ? "Start-Sleep -Seconds 60" : "sleep 60";
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}},"timeoutMs":500}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
            cancellation.Token).WithinAsync(TestTime.Seconds(20)).ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        Assert.AreEqual("shell_command timed out after 500 ms.", result.Error);
    }

    [TestMethod]
    public async Task ShellCommandTool_ReturnsOnceTheShellItEndedHasExited()
    {
        using var temp = TestTempDirectory.Create();
        using var cancellation = new CancellationTokenSource();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path))
            .Single(static tool => tool.Spec.Name == "shell_command");
        var command = OperatingSystem.IsWindows()
            ? "[Console]::Out.WriteLine(\"shell-id $PID.\"); Start-Sleep -Seconds 60"
            : "printf 'shell-id %s.\\n' \"$$\"; sleep 60";
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}}}""");
        var written = new StringBuilder();
        var shellId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone(),
                (update, _) =>
                {
                    lock (written)
                    {
                        written.Append(update.Delta);
                        if (Regex.Match(written.ToString(), @"shell-id (\d+)\.") is { Success: true } match) shellId.TrySetResult(int.Parse(match.Groups[1].Value));
                    }

                    return ValueTask.CompletedTask;
                }),
            cancellation.Token);

        // The shell is held from here, so its id cannot name another process once it ends.
        using var shell = Process.GetProcessById(await shellId.Task.WithinAsync(TestTime.Seconds(60)).ConfigureAwait(false));
        cancellation.Cancel();
        var result = await execution.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);

        Assert.AreEqual("shell_command was canceled.", result.Error);
        // A shell still ending would hold its folder: the caller could not delete or reuse it yet.
        Assert.IsTrue(shell.HasExited, "the tool returns once the shell it killed is gone");
    }

    [TestMethod]
    public async Task ShellCommandTool_DrainsFinalUnterminatedOutput()
    {
        using var temp = TestTempDirectory.Create();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path))
            .Single(static tool => tool.Spec.Name == "shell_command");
        var command = OperatingSystem.IsWindows()
            ? "[Console]::Out.Write('stdout-tail'); [Console]::Error.Write('stderr-tail')"
            : "printf 'stdout-tail'; printf 'stderr-tail' >&2";
        // The deadline only bounds a hang: it includes the start of the shell, which takes seconds on a loaded machine.
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}},"timeoutMs":60000}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
            CancellationToken.None).WithinAsync(TestTime.Seconds(90)).ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "stdout-tail");
        StringAssert.Contains(output, "stderr-tail");
    }

    [TestMethod]
    public async Task ShellCommandTool_KeepsTheHeadAndTailOfALongOutputAndSavesTheWholeOutput()
    {
        using var temp = TestTempDirectory.Create();
        var outputFolder = Path.Combine(temp.Path, "session.attachments", "tool-output");
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(new AgentBuiltInToolOptions
            {
                ProviderId = ModelProviderIds.OpenAIResponses,
                SessionId = "session-1",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                MaxShellCommandOutputCharacters = 2_000,
                ResolveToolOutputDirectoryAsync = _ => ValueTask.FromResult<string?>(outputFolder),
            })
            .Single(static tool => tool.Spec.Name == "shell_command");
        StringAssert.Contains(tool.Spec.Description, "2000 characters");
        var command = OperatingSystem.IsWindows()
            ? "1..5000 | ForEach-Object { \"line-$_\" }"
            : "seq -f 'line-%g' 1 5000";
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}},"timeoutMs":60000}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "call/1", tool.Spec.Name, args.RootElement.Clone()),
            CancellationToken.None).WithinAsync(TestTime.Seconds(90)).ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        Assert.IsTrue(output.Length <= 2_000, $"Expected at most 2,000 characters, got {output.Length}.");
        StringAssert.Contains(output, "exit_code: 0");
        StringAssert.Contains(output, "line-1" + Environment.NewLine);
        Assert.IsTrue(output.TrimEnd().Contains("line-5000", StringComparison.Ordinal));
        Assert.IsFalse(output.Contains("line-2500", StringComparison.Ordinal));
        var saved = Directory.GetFiles(outputFolder).Single();
        StringAssert.Contains(output, "output_truncated: ");
        StringAssert.Contains(output, saved);
        StringAssert.Contains(Path.GetFileName(saved), "call_1");
        var whole = await File.ReadAllTextAsync(saved).ConfigureAwait(false);
        StringAssert.Contains(whole, "line-2500");
        // The marker names the lines cut as read_file numbers them in the saved output: the line before and the line
        // after are shown, the first and the last it names are not.
        var marker = Regex.Match(output, @"\[\.\.\. lines ([\d,]+)–([\d,]+) of the saved output cut \(([\d,]+) lines, [\d,]+ characters\) \.\.\.\]");
        Assert.IsTrue(marker.Success, output);
        var first = int.Parse(marker.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
        var last = int.Parse(marker.Groups[2].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
        Assert.AreEqual(last - first + 1, int.Parse(marker.Groups[3].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture));
        var wholeLines = whole.Split('\n').Select(static line => line.TrimEnd('\r')).ToArray();
        var shown = output.Split('\n').Select(static line => line.TrimEnd('\r')).ToHashSet();
        Assert.IsTrue(shown.Contains(wholeLines[first - 2]) && !shown.Contains(wholeLines[first - 1]), $"line {first} is the first one cut");
        Assert.IsTrue(!shown.Contains(wholeLines[last - 1]) && shown.Contains(wholeLines[last]), $"line {last} is the last one cut");
        StringAssert.Contains(output, FormattableString.Invariant($"the output has {wholeLines.Length - (whole.EndsWith('\n') ? 1 : 0):#,0} lines ("));
        // The user is shown the whole output, and a script receives all of it.
        Assert.AreEqual(whole, result.Display);
        StringAssert.Contains(result.Structured!.Value.GetProperty("stdout").GetString(), "line-2500");
    }

    [TestMethod]
    public async Task ShellCommandTool_MaxOutputTokens_LowersTheBudgetOfTheOutput_AndNeverRaisesIt()
    {
        using var temp = TestTempDirectory.Create();
        var outputFolder = Path.Combine(temp.Path, "tool-output");
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(new AgentBuiltInToolOptions
            {
                ProviderId = ModelProviderIds.OpenAIResponses,
                SessionId = "session-1",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                MaxShellCommandOutputCharacters = 8_000,
                ResolveToolOutputDirectoryAsync = _ => ValueTask.FromResult<string?>(outputFolder),
            })
            .Single(static tool => tool.Spec.Name == "shell_command");
        StringAssert.Contains(tool.Spec.InputSchema.GetProperty("properties").GetProperty("max_output_tokens").GetProperty("description").GetString(), "8000 characters");
        var command = OperatingSystem.IsWindows()
            ? "1..2000 | ForEach-Object { \"line-$_\" }"
            : "seq -f 'line-%g' 1 2000";

        async Task<AgentToolResult> RunAsync(int? maxOutputTokens)
        {
            using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}},"timeoutMs":60000{{(maxOutputTokens is { } tokens ? $",\"max_output_tokens\":{tokens}" : "")}}}""");
            return await tool.Handler(
                new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", $"call-{maxOutputTokens}", tool.Spec.Name, args.RootElement.Clone()),
                CancellationToken.None).WithinAsync(TestTime.Seconds(90)).ConfigureAwait(false);
        }

        var lowered = Assert.IsInstanceOfType<AgentToolResultItem.Text>((await RunAsync(500)).Items.Single()).Value;
        var raised = await RunAsync(100_000);
        var floor = Assert.IsInstanceOfType<AgentToolResultItem.Text>((await RunAsync(1)).Items.Single()).Value;

        Assert.IsLessThanOrEqualTo(2_000, lowered.Length, "500 tokens are about 2,000 characters");
        StringAssert.Contains(lowered, "line-1" + Environment.NewLine);
        Assert.IsTrue(lowered.TrimEnd().Contains("line-2000", StringComparison.Ordinal));
        StringAssert.Contains(lowered, "output_truncated: ");
        var whole = Assert.IsInstanceOfType<AgentToolResultItem.Text>(raised.Items.Single()).Value;
        Assert.IsLessThanOrEqualTo(8_000, whole.Length, "a budget above the default does not raise it");
        StringAssert.Contains(raised.Display, "line-1000", "the user still sees the whole output");
        Assert.IsLessThanOrEqualTo(1_000, floor.Length);
        StringAssert.Contains(floor, "output_truncated: ", "the least budget still names the file of the whole output");
    }

    [TestMethod]
    public async Task ShellCommandTool_LeavesAShortOutputWhole()
    {
        using var temp = TestTempDirectory.Create();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path))
            .Single(static tool => tool.Spec.Name == "shell_command");
        var command = OperatingSystem.IsWindows()
            ? "1..100 | ForEach-Object { \"line-$_\" }"
            : "seq -f 'line-%g' 1 100";
        using var args = JsonDocument.Parse($$"""{"command":{{JsonSerializer.Serialize(command)}},"timeoutMs":60000}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
            CancellationToken.None).WithinAsync(TestTime.Seconds(90)).ConfigureAwait(false);

        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "line-50");
        Assert.IsFalse(output.Contains("output_truncated", StringComparison.Ordinal));
        Assert.IsNull(result.Display);
    }

    [TestMethod]
    public async Task ReadFileTool_CutsALongLineForTheModelAndKeepsItWholeForScripts()
    {
        using var temp = TestTempDirectory.Create();
        var longLine = new string('x', 5_000);
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "data.txt"), ["first", longLine, "last"]).ConfigureAwait(false);
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse("""{"path":"data.txt"}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
            CancellationToken.None).ConfigureAwait(false);

        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "2:" + new string('x', 2_000) + "… [line cut: 5,000 characters]");
        StringAssert.Contains(output, "3:last");
        Assert.IsTrue(output.Length < 2_200, $"Expected the long line to be cut, got {output.Length} characters.");
        StringAssert.Contains(result.Structured!.Value.GetProperty("content").GetString(), longLine);
    }

    [TestMethod]
    public async Task ReadFileTool_StopsAtTheCharacterLimitAndNamesTheOffsetToReadOnFrom()
    {
        using var temp = TestTempDirectory.Create();
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "data.txt"), Enumerable.Range(1, 20).Select(static index => $"line-{index:00}")).ConfigureAwait(false);
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(new AgentBuiltInToolOptions
            {
                ProviderId = ModelProviderIds.OpenAIResponses,
                SessionId = "session-1",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                MaxReadFileCharacters = 100,
            })
            .Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse("""{"path":"data.txt","offset":3}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
            CancellationToken.None).ConfigureAwait(false);

        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        var next = int.Parse(Regex.Match(output, @"read on with offset=(\d+)\.").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.IsTrue(next > 3 && next < 20, $"Expected the read to stop within the file, got offset={next}.");
        StringAssert.Contains(output, $"{next - 1}:line-{next - 1:00}");
        Assert.IsFalse(output.Contains($"line-{next:00}", StringComparison.Ordinal));
        var lines = output[..output.LastIndexOf("[read_file stopped", StringComparison.Ordinal)];
        Assert.IsTrue(lines.Length <= 100 + Environment.NewLine.Length, $"Expected at most 100 characters of lines, got {lines.Length}.");
        // A script receives every line it asked for.
        Assert.AreEqual(20, result.Structured!.Value.GetProperty("endLine").GetInt32());
        Assert.IsFalse(result.Structured.Value.GetProperty("more").GetBoolean());
    }

    [TestMethod]
    public async Task GrepTool_CutsALongMatchingLineAroundTheMatch()
    {
        using var temp = TestTempDirectory.Create();
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "data.txt"), [new string('a', 3_000) + "NEEDLE" + new string('b', 3_000)]).ConfigureAwait(false);
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "grep");
        using var args = JsonDocument.Parse("""{"path":"data.txt","pattern":"needle"}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
            CancellationToken.None).ConfigureAwait(false);

        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.StartsWith(output, "data.txt:1: …");
        StringAssert.Contains(output, "NEEDLE");
        StringAssert.EndsWith(output, "… [line cut: 6,006 characters]");
        Assert.IsTrue(output.Length < 600, $"Expected the line to be cut, got {output.Length} characters.");
    }

    [TestMethod]
    public async Task GrepTool_StopsAtTheCharacterLimitAndSaysWhatWasLeftOut()
    {
        using var temp = TestTempDirectory.Create();
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "data.txt"), Enumerable.Range(1, 50).Select(static index => $"match-{index:00}")).ConfigureAwait(false);
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(new AgentBuiltInToolOptions
            {
                ProviderId = ModelProviderIds.OpenAIResponses,
                SessionId = "session-1",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                MaxGrepCharacters = 200,
            })
            .Single(static tool => tool.Spec.Name == "grep");
        using var args = JsonDocument.Parse("""{"path":"data.txt","pattern":"match"}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
            CancellationToken.None).ConfigureAwait(false);

        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.StartsWith(output, "data.txt:1: match-01");
        var note = Regex.Match(output, @"\[grep stopped at 200 characters: (\d+) more of the first 50 matches left out\.");
        Assert.IsTrue(note.Success, output);
        var shown = output[..note.Index];
        Assert.IsTrue(shown.Length <= 200 + Environment.NewLine.Length, $"Expected at most 200 characters of matches, got {shown.Length}.");
        Assert.AreEqual(50, Regex.Matches(shown, "match-").Count + int.Parse(note.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task ReadFileTool_StopsBefore40000CharactersByDefault_AndKeepsTheIndentationOfEachLine()
    {
        using var temp = TestTempDirectory.Create();
        // 2,000 lines of 40 characters: 80,000 characters, read in two parts.
        await File.WriteAllLinesAsync(Path.Combine(temp.Path, "data.txt"), Enumerable.Range(1, 2_000).Select(static index => "    " + $"line {index:0000}".PadRight(36, '.'))).ConfigureAwait(false);
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "read_file");
        using var args = JsonDocument.Parse("""{"path":"data.txt"}""");

        var result = await tool.Handler(
            new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
            CancellationToken.None).ConfigureAwait(false);

        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.StartsWith(output, "1:    line 0001...");
        var next = int.Parse(Regex.Match(output, @"\[read_file stopped at 40,000 characters: read on with offset=(\d+)\.\]$").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var lines = output[..output.LastIndexOf("[read_file stopped", StringComparison.Ordinal)];
        Assert.IsLessThanOrEqualTo(40_000 + Environment.NewLine.Length, lines.Length);
        Assert.IsGreaterThan(39_900, lines.Length, "the read stops before the line that would pass the limit");
        StringAssert.Contains(output, $"{next - 1}:    line {next - 1:0000}");
        Assert.IsFalse(output.Contains($"{next}:    line", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ShellCommandTool_TreatsNullOptionalArgumentsAsMissing()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "shell_command");
        var command = OperatingSystem.IsWindows()
            ? "Write-Output 'null option handling'"
            : "printf 'null option handling\\n'";
        using var args = JsonDocument.Parse(
            $$"""
            {
              "command": {{JsonSerializer.Serialize(command)}},
              "workdir": null,
              "timeoutMs": null,
              "login": null
            }
            """);

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(result.Success);
        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "exit_code: 0");
        StringAssert.Contains(output, "null option handling");
        StringAssert.Contains(output, temp.Path);
    }

    [TestMethod]
    public async Task ShellCommandTool_RespectsDeniedPermissionDecision()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            onPermissionRequest: static (_, _) =>
                Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny))));
        var tool = tools.Single(static tool => tool.Spec.Name == "shell_command");
        using var args = JsonDocument.Parse("""{"command":"Write-Output 'should not run'"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        Assert.AreEqual("shell_command was denied by the host.", result.Error);
    }

    [TestMethod]
    [DataRow("user", "shell_command was not run. The user denied this action in CodeAlta.")]
    // What the user says with the denial is read with it, in the same result (#489).
    [DataRow("user-said", "shell_command was not run. The user denied this action in CodeAlta. The user said: use the copy in tmp instead")]
    [DataRow("policy", "shell_command was not run. CodeAlta's permission rules denied this action: no rule approves it.")]
    [DataRow("unattended", "shell_command was not run. CodeAlta denied this action without asking the user: this run has no user.")]
    public async Task ShellCommandTool_SaysWhoDeniedIt(string source, string expected)
    {
        using var temp = TestTempDirectory.Create();
        var denial = source switch
        {
            "user" => AgentPermissionDecision.DeniedByUser(),
            "user-said" => AgentPermissionDecision.DeniedByUser("  use the copy in tmp instead "),
            "policy" => AgentPermissionDecision.DeniedByPolicy("no rule approves it"),
            _ => AgentPermissionDecision.DeniedUnattended("this run has no user"),
        };
        AgentPermissionRequest? asked = null;
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path, onPermissionRequest: (request, _) => { asked = request; return Task.FromResult(denial); }))
            .Single(static tool => tool.Spec.Name == "shell_command");
        using var args = JsonDocument.Parse("""{"command":"Write-Output 'should not run'"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(expected, result.Error);
        Assert.IsTrue(asked?.DenialTakesFeedback, "The request says that its denial takes what the user says with it.");
    }

    [TestMethod]
    public void PermissionDecision_KeepsWhoDecidedThroughJson()
    {
        // The sandbox worker passes decisions to the session as JSON.
        var decision = AgentPermissionDecision.DeniedByPolicy("no rule approves it");
        var json = JsonSerializer.Serialize(decision, AgentJsonSerializerContext.Default.AgentPermissionDecision);
        Assert.AreEqual(decision, JsonSerializer.Deserialize(json, AgentJsonSerializerContext.Default.AgentPermissionDecision));
        Assert.AreEqual(AgentPermissionDecisionSource.Unspecified,
            JsonSerializer.Deserialize("""{"kind":"deny"}""", AgentJsonSerializerContext.Default.AgentPermissionDecision)!.Source);

        // What the user says with a denial, and that the request takes it, cross the worker too: a file tool that runs in
        // a sandbox tells the agent the same as one that runs here.
        var said = AgentPermissionDecision.DeniedByUser("write it under tmp instead");
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(said, AgentJsonSerializerContext.Default.AgentPermissionDecision), AgentJsonSerializerContext.Default.AgentPermissionDecision)!;
        Assert.AreEqual("The user denied this action in CodeAlta. The user said: write it under tmp instead", back.DescribeDenial());
        Assert.AreEqual(string.Empty, AgentPermissionDecision.DeniedByUser("  ").DescribeUserFeedback());
        Assert.AreEqual(string.Empty, (AgentPermissionDecision.DeniedByPolicy("no rule approves it") with { UserFeedback = "ignored" }).DescribeUserFeedback(), "only the user says something with a denial");
        AgentPermissionRequest request = new AgentFileChangePermissionRequest(ModelProviderIds.OpenAIResponses, "session-1", DateTimeOffset.UnixEpoch, null, "tool-1", "C:/work", "edits")
        {
            DenialTakesFeedback = true,
        };
        Assert.IsTrue(JsonSerializer.Deserialize(JsonSerializer.Serialize(request, AgentJsonSerializerContext.Default.AgentPermissionRequest), AgentJsonSerializerContext.Default.AgentPermissionRequest)!.DenialTakesFeedback);
    }

    [TestMethod]
    [DoNotParallelize] // Changes SHELL for the process on Unix.
    public void ShellCommandProcessSpec_UsesPredictableProfileBehaviorPerPlatform()
    {
        using var temp = TestTempDirectory.Create();
        const string command = "echo hello";

        if (OperatingSystem.IsWindows())
        {
            var normal = InvokeCreateShellProcessSpec(command, temp.Path, login: false);
            var login = InvokeCreateShellProcessSpec(command, temp.Path, login: true);

            var normalArgs = normal.ArgumentList.Cast<string>().ToArray();
            var loginArgs = login.ArgumentList.Cast<string>().ToArray();

            Assert.AreEqual(AgentBuiltInToolFactory.GetWindowsShellFileNameForCurrentProcess(), normal.FileName);
            Assert.AreEqual(normal.FileName, login.FileName);
            CollectionAssert.AreEqual(new[] { "-NoProfile", "-Command" }, normalArgs.Take(2).ToArray());
            CollectionAssert.AreEqual(new[] { "-NoProfile", "-Command" }, loginArgs.Take(2).ToArray());
            StringAssert.Contains(normalArgs[2], command);
            StringAssert.Contains(normalArgs[2], "exit $LASTEXITCODE");
            StringAssert.Contains(loginArgs[2], command);
            StringAssert.Contains(loginArgs[2], "exit $LASTEXITCODE");
            return;
        }

        var originalShell = Environment.GetEnvironmentVariable("SHELL");
        try
        {
            Environment.SetEnvironmentVariable("SHELL", "/bin/bash");

            var normal = InvokeCreateShellProcessSpec(command, temp.Path, login: false);
            var login = InvokeCreateShellProcessSpec(command, temp.Path, login: true);

            CollectionAssert.AreEqual(new[] { "-c", command }, normal.ArgumentList.Cast<string>().ToArray());
            CollectionAssert.AreEqual(new[] { "-lc", command }, login.ArgumentList.Cast<string>().ToArray());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHELL", originalShell);
        }
    }

    [TestMethod]
    public void ResolveWindowsShellFileName_PrefersPwshWhenAvailableOnPath()
    {
        using var temp = TestTempDirectory.Create();
        var pwshDir = Path.Combine(temp.Path, "pwsh");
        var powershellDir = Path.Combine(temp.Path, "powershell");
        Directory.CreateDirectory(pwshDir);
        Directory.CreateDirectory(powershellDir);
        File.WriteAllText(Path.Combine(pwshDir, "pwsh.exe"), string.Empty);
        File.WriteAllText(Path.Combine(powershellDir, "powershell.exe"), string.Empty);
        var pathValue = string.Join(Path.PathSeparator, pwshDir, powershellDir);

        var fileName = AgentBuiltInToolFactory.ResolveWindowsShellFileName(pathValue);

        Assert.AreEqual("pwsh", fileName);
    }

    [TestMethod]
    public void ResolveWindowsShellFileName_FallsBackToWindowsPowerShellOnPath()
    {
        using var temp = TestTempDirectory.Create();
        var powershellDir = Path.Combine(temp.Path, "powershell");
        Directory.CreateDirectory(powershellDir);
        File.WriteAllText(Path.Combine(powershellDir, "powershell.exe"), string.Empty);

        var fileName = AgentBuiltInToolFactory.ResolveWindowsShellFileName(powershellDir);

        Assert.AreEqual("powershell", fileName);
    }

    [TestMethod]
    public void ResolveWindowsShell_PassesOverAPwshThatCannotStart_ForWindowsPowerShell()
    {
        using var temp = TestTempDirectory.Create();
        var store = Directory.CreateDirectory(Path.Combine(temp.Path, "WindowsApps")).FullName;
        var powershellDir = Directory.CreateDirectory(Path.Combine(temp.Path, "powershell")).FullName;
        var alias = Path.Combine(store, "pwsh.exe");
        File.WriteAllText(alias, string.Empty);
        File.WriteAllText(Path.Combine(powershellDir, "powershell.exe"), string.Empty);
        var pathValue = string.Join(Path.PathSeparator, store, powershellDir);

        var shell = AgentBuiltInToolFactory.ResolveWindowsShell(pathValue, path => path == alias);

        Assert.AreEqual(new AgentBuiltInToolFactory.WindowsShell("powershell", PackagedPwshPassedOver: true), shell);
        Assert.AreEqual(new AgentBuiltInToolFactory.WindowsShell("pwsh", PackagedPwshPassedOver: false), AgentBuiltInToolFactory.ResolveWindowsShell(pathValue, cannotStart: null));
    }

    [TestMethod]
    public void ResolveWindowsShell_NamesAPwshFoundAfterOneThatCannotStart_ByItsPath()
    {
        using var temp = TestTempDirectory.Create();
        var store = Directory.CreateDirectory(Path.Combine(temp.Path, "WindowsApps")).FullName;
        var installed = Directory.CreateDirectory(Path.Combine(temp.Path, "PowerShell", "7")).FullName;
        var alias = Path.Combine(store, "pwsh.exe");
        File.WriteAllText(alias, string.Empty);
        File.WriteAllText(Path.Combine(installed, "pwsh.exe"), string.Empty);

        var shell = AgentBuiltInToolFactory.ResolveWindowsShell(string.Join(Path.PathSeparator, store, installed), path => path == alias);

        // Its name alone would start the alias, which comes first in PATH.
        Assert.AreEqual(new AgentBuiltInToolFactory.WindowsShell(Path.Combine(installed, "pwsh.exe"), PackagedPwshPassedOver: true), shell);
    }

    [TestMethod]
    public void WindowsAppExecutionAlias_IsTheAliasOfAPackagedApp_NotAnOrdinaryFile()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("App execution aliases are files of Windows.");
        using var temp = TestTempDirectory.Create();
        var file = Path.Combine(temp.Path, "pwsh.exe");
        File.WriteAllText(file, string.Empty);
        Assert.IsFalse(WindowsAppExecutionAlias.Is(file));
        Assert.IsFalse(WindowsAppExecutionAlias.Is(temp.Path));
        Assert.IsFalse(WindowsAppExecutionAlias.Is(Path.Combine(temp.Path, "missing.exe")));

        // Windows writes the aliases of the packaged apps of the user there; a computer without any has none to read.
        var store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
        var alias = Directory.Exists(store)
            ? Directory.EnumerateFiles(store, "*.exe").FirstOrDefault(path => new FileInfo(path) is { Length: 0 } info && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            : null;
        if (alias is null) Assert.Inconclusive("This computer has no app execution alias.");
        Assert.IsTrue(WindowsAppExecutionAlias.Is(alias), alias);
    }

    [TestMethod]
    public void AgentToolBridge_CreateDeclarations_PreservesSchemasAndUniqueNames()
    {
        AgentToolDefinition[] tools =
        [
            new(
                new AgentToolSpec("read_file", "Read a file", JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
                (_, _) => Task.FromResult(new AgentToolResult(true, []))),
            new(
                new AgentToolSpec("read_file", "Read another file", JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
                (_, _) => Task.FromResult(new AgentToolResult(true, []))),
        ];

        var declarations = AgentToolBridge.CreateDeclarations(tools);
        var map = AgentToolBridge.CreateDefinitionMap(tools);

        Assert.AreEqual(2, declarations.Count);
        CollectionAssert.AreEquivalent(new[] { "read_file", "read_file_2" }, map.Keys.ToArray());
        Assert.IsTrue(declarations.All(static declaration => declaration is not null));
    }

    [TestMethod]
    public void AgentToolSpec_RejectsInvalidToolNames()
    {
        using var schema = JsonDocument.Parse("""{"type":"object"}""");

        var dotted = Assert.ThrowsExactly<ArgumentException>(() => new AgentToolSpec("bad.tool", "Bad", schema.RootElement.Clone()));
        var spaced = Assert.ThrowsExactly<ArgumentException>(() => new AgentToolSpec("bad tool", "Bad", schema.RootElement.Clone()));

        StringAssert.Contains(dotted.Message, "^[a-zA-Z0-9_-]+$");
        StringAssert.Contains(spaced.Message, "^[a-zA-Z0-9_-]+$");
    }

    [TestMethod]
    public void ApplyPatchTool_HasARawTextForm_WithTheGrammarOfCodex_AndKeepsItsJsonForm()
    {
        using var temp = TestTempDirectory.Create();
        var applyPatch = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "apply_patch");

        Assert.AreEqual("Use the `apply_patch` tool to edit files.", applyPatch.Spec.Description);
        Assert.IsTrue(applyPatch.Spec.InputSchema.GetProperty("properties").TryGetProperty("input", out _));
        var freeform = applyPatch.Spec.FreeformInput;
        Assert.IsNotNull(freeform);
        Assert.AreEqual("input", freeform.ArgumentName);
        Assert.AreEqual(AgentToolFreeformSyntax.Lark, freeform.Syntax);
        StringAssert.StartsWith(freeform.Definition, "start: begin_patch hunk+ end_patch\n");
        Assert.IsFalse(freeform.Definition!.Contains('\r', StringComparison.Ordinal));
        StringAssert.Contains(freeform.Description, "FREEFORM tool, so do not wrap the patch in JSON");
        StringAssert.Contains(freeform.Description, "*** Begin Patch");
    }

    [TestMethod]
    public void AgentToolBridge_CreateOpenAIStrictInputSchema_MakesOptionalFieldsNullableAndRequired()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var readFile = tools.Single(static tool => tool.Spec.Name == "read_file");
        var grep = tools.Single(static tool => tool.Spec.Name == "grep");
        var webGet = tools.Single(static tool => tool.Spec.Name == "webget");
        var replaceInFile = tools.Single(static tool => tool.Spec.Name == "replace_in_file");
        var renameFileOrDir = tools.Single(static tool => tool.Spec.Name == "rename_file_or_dir");
        var shellCommand = tools.Single(static tool => tool.Spec.Name == "shell_command");
        var applyPatch = tools.Single(static tool => tool.Spec.Name == "apply_patch");

        var readFileSchema = AgentToolBridge.CreateOpenAIStrictInputSchema(readFile.Spec.InputSchema);
        CollectionAssert.AreEquivalent(
            new[] { "path", "offset", "limit" },
            readFileSchema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()).ToArray());
        CollectionAssert.AreEquivalent(
            new[] { "integer", "null" },
            readFileSchema.GetProperty("properties").GetProperty("offset").GetProperty("type").EnumerateArray().Select(static item => item.GetString()).ToArray());
        Assert.IsFalse(readFileSchema.GetProperty("properties").GetProperty("offset").TryGetProperty("minimum", out _));
        StringAssert.Contains(
            readFileSchema.GetProperty("properties").GetProperty("offset").GetProperty("description").GetString(),
            "negative value to count from the end");
        StringAssert.Contains(readFile.Spec.Description, "Omitting limit returns up to");
        StringAssert.Contains(
            readFileSchema.GetProperty("properties").GetProperty("offset").GetProperty("description").GetString(),
            "0 is invalid");
        StringAssert.Contains(readFile.Spec.Description, "Offsets past EOF return an empty text result");

        var grepSchema = AgentToolBridge.CreateOpenAIStrictInputSchema(grep.Spec.InputSchema);
        StringAssert.Contains(grep.Spec.Description, "defaults to case-insensitive");
        StringAssert.Contains(grep.Spec.Description, "returns '(no matches)'");
        StringAssert.Contains(grep.Spec.Description, "one or more optional globs");
        var grepPathTypes = grepSchema.GetProperty("properties").GetProperty("path").GetProperty("type").EnumerateArray().Select(static item => item.GetString()).ToArray();
        Assert.IsTrue(grepPathTypes.Contains("array"));
        var grepGlobTypes = grepSchema.GetProperty("properties").GetProperty("glob").GetProperty("type").EnumerateArray().Select(static item => item.GetString()).ToArray();
        Assert.IsTrue(grepGlobTypes.Contains("array"));
        StringAssert.Contains(
            grepSchema.GetProperty("properties").GetProperty("caseSensitive").GetProperty("description").GetString(),
            "Defaults to false");

        var webGetSchema = AgentToolBridge.CreateOpenAIStrictInputSchema(webGet.Spec.InputSchema);
        StringAssert.Contains(webGet.Spec.Description, "returns a text result containing the fetched body");
        StringAssert.Contains(webGet.Spec.Description, "set rawHtml=true to return raw HTML markup");
        StringAssert.Contains(webGet.Spec.Description, "includeHttpStatus=true");
        StringAssert.Contains(
            webGetSchema.GetProperty("properties").GetProperty("timeoutSeconds").GetProperty("description").GetString(),
            "Defaults to");
        StringAssert.Contains(
            webGetSchema.GetProperty("properties").GetProperty("url").GetProperty("description").GetString(),
            "HTML responses are simplified to plain text");
        StringAssert.Contains(
            webGetSchema.GetProperty("properties").GetProperty("rawHtml").GetProperty("description").GetString(),
            "Defaults to false");
        StringAssert.Contains(
            webGetSchema.GetProperty("properties").GetProperty("includeHttpStatus").GetProperty("description").GetString(),
            "Defaults to false");

        StringAssert.Contains(replaceInFile.Spec.Description, "leaves the file unchanged");
        StringAssert.Contains(
            AgentToolBridge.CreateOpenAIStrictInputSchema(replaceInFile.Spec.InputSchema)
                .GetProperty("properties").GetProperty("replace_all").GetProperty("description").GetString(),
            "leaves the file unchanged");

        StringAssert.Contains(renameFileOrDir.Spec.Description, "Will not overwrite");
        StringAssert.Contains(
            AgentToolBridge.CreateOpenAIStrictInputSchema(renameFileOrDir.Spec.InputSchema)
                .GetProperty("properties").GetProperty("new_path").GetProperty("description").GetString(),
            "Will not overwrite");

        StringAssert.Contains(shellCommand.Spec.Description, "Some hosts may auto-approve");
        StringAssert.Contains(shellCommand.Spec.Description, "exit_code");
        StringAssert.Contains(shellCommand.Spec.Description, "final external command exit code");

        var applyPatchSchema = AgentToolBridge.CreateOpenAIStrictInputSchema(applyPatch.Spec.InputSchema);
        Assert.AreEqual("Use the `apply_patch` tool to edit files.", applyPatch.Spec.Description);
        StringAssert.Contains(
            applyPatchSchema.GetProperty("properties").GetProperty("input").GetProperty("description").GetString(),
            "*** Update File:");
    }

    [TestMethod]
    public void AgentToolBridge_CreateOpenAIStrictInputSchema_DropsRequiredNamesWithoutProperties()
    {
        using var schema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "required": ["fields"],
              "additionalProperties": { "type": "object" }
            }
            """);

        var strict = AgentToolBridge.CreateOpenAIStrictInputSchema(schema.RootElement);

        Assert.AreEqual("object", strict.GetProperty("type").GetString());
        Assert.AreEqual(0, strict.GetProperty("properties").EnumerateObject().Count());
        Assert.AreEqual(0, strict.GetProperty("required").EnumerateArray().Count());
        Assert.IsFalse(strict.GetProperty("additionalProperties").GetBoolean());
    }

    [TestMethod]
    public void AgentToolBridge_CreateOpenAIStrictInputSchema_WritesOneOfAsAnyOf()
    {
        // The selectors of an MCP tool: OpenAI strict mode refuses the oneOf of its items with HTTP 400.
        using var schema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "matches": {
                  "type": "array",
                  "description": "Series selectors.",
                  "items": {
                    "oneOf": [
                      { "type": "string", "description": "A series selector." },
                      {
                        "type": "object",
                        "description": "Label filters.",
                        "properties": { "filters": { "type": "array", "items": { "type": "string" }, "minItems": 1 } },
                        "required": ["filters"]
                      }
                    ]
                  }
                },
                "mode": { "description": "How to match.", "oneOf": [{ "const": "all" }, { "const": "any" }] },
                "limit": {
                  "anyOf": [{ "type": "integer" }, { "type": "string" }],
                  "oneOf": [{ "type": "integer" }, { "pattern": "^[0-9]+$" }]
                }
              },
              "required": ["limit"]
            }
            """);

        var strict = AgentToolBridge.CreateOpenAIStrictInputSchema(schema.RootElement);

        Assert.IsFalse(HasSchemaKeyword(strict, "oneOf"));
        var properties = strict.GetProperty("properties");
        var matches = properties.GetProperty("matches");
        Assert.AreEqual("[\"array\",\"null\"]", matches.GetProperty("type").GetRawText());
        Assert.AreEqual("Series selectors.", matches.GetProperty("description").GetString());
        var branches = matches.GetProperty("items").GetProperty("anyOf").EnumerateArray().ToArray();
        Assert.AreEqual(2, branches.Length);
        Assert.AreEqual("{\"type\":\"string\",\"description\":\"A series selector.\"}", branches[0].GetRawText());
        Assert.AreEqual("object", branches[1].GetProperty("type").GetString());
        Assert.AreEqual("Label filters.", branches[1].GetProperty("description").GetString());
        Assert.AreEqual("filters", branches[1].GetProperty("required")[0].GetString());
        Assert.IsFalse(branches[1].GetProperty("additionalProperties").GetBoolean());
        var filters = branches[1].GetProperty("properties").GetProperty("filters");
        Assert.AreEqual("string", filters.GetProperty("items").GetProperty("type").GetString());
        Assert.AreEqual("minItems: 1", filters.GetProperty("description").GetString());

        // An optional property may be null, as with an anyOf.
        var mode = properties.GetProperty("mode");
        Assert.AreEqual("How to match.", mode.GetProperty("description").GetString());
        Assert.AreEqual(
            "[{\"const\":\"all\"},{\"const\":\"any\"},{\"type\":\"null\"}]",
            mode.GetProperty("anyOf").GetRawText());

        // Beside an anyOf, the oneOf goes to the description.
        var limit = properties.GetProperty("limit");
        Assert.AreEqual("[{\"type\":\"integer\"},{\"type\":\"string\"}]", limit.GetProperty("anyOf").GetRawText());
        StringAssert.StartsWith(limit.GetProperty("description").GetString(), "oneOf: [");
    }

    [TestMethod]
    public void AgentToolBridge_CreateOpenAIStrictInputSchema_WritesOneOfAsAnyOfInDefinitionsAndAdditionalProperties()
    {
        using var schema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "steps": { "type": "array", "items": { "$ref": "#/$defs/step" } },
                "flag": { "$ref": "#/definitions/flag" },
                "values": {
                  "description": "Values by name.",
                  "additionalProperties": { "oneOf": [{ "type": "string" }, { "type": "number" }] }
                }
              },
              "required": ["steps", "flag", "values"],
              "$defs": {
                "step": {
                  "type": "object",
                  "properties": {
                    "value": { "description": "A text or a count.", "oneOf": [{ "type": "string" }, { "type": "integer" }] }
                  },
                  "required": ["value"]
                }
              },
              "definitions": {
                "flag": { "oneOf": [{ "type": "boolean" }, { "type": "null" }] }
              }
            }
            """);

        var strict = AgentToolBridge.CreateOpenAIStrictInputSchema(schema.RootElement);

        Assert.IsFalse(HasSchemaKeyword(strict, "oneOf"));
        var step = strict.GetProperty("$defs").GetProperty("step");
        var value = step.GetProperty("properties").GetProperty("value");
        Assert.AreEqual("A text or a count.", value.GetProperty("description").GetString());
        Assert.AreEqual("[{\"type\":\"string\"},{\"type\":\"integer\"}]", value.GetProperty("anyOf").GetRawText());
        // A definition is an object of strict mode too.
        Assert.AreEqual("value", step.GetProperty("required")[0].GetString());
        Assert.IsFalse(step.GetProperty("additionalProperties").GetBoolean());
        Assert.AreEqual(
            "{\"anyOf\":[{\"type\":\"boolean\"},{\"type\":\"null\"}]}",
            strict.GetProperty("definitions").GetProperty("flag").GetRawText());

        var values = strict.GetProperty("properties").GetProperty("values");
        Assert.AreEqual("Values by name.", values.GetProperty("description").GetString());
        Assert.AreEqual(
            "{\"anyOf\":[{\"type\":\"string\"},{\"type\":\"number\"}]}",
            values.GetProperty("additionalProperties").GetRawText());
        Assert.AreEqual("{\"$ref\":\"#/$defs/step\"}", strict.GetProperty("properties").GetProperty("steps").GetProperty("items").GetRawText());
    }

    // The aggregate_events tool of the Vercel MCP server, as an OpenAI provider refused it in strict mode (#324):
    // "In context=('properties', 'by', 'items'), 'allOf' is not permitted."
    internal const string VercelAggregateEventsSchema =
        """
        {
          "type": "object",
          "properties": {
            "projectId": { "type": "string", "description": "The project." },
            "event": { "type": "string", "enum": ["request", "function_invocation"] },
            "by": {
              "type": "array",
              "description": "The fields to group by.",
              "items": { "allOf": [{ "type": "string" }, { "enum": ["path", "status", "region"] }] }
            },
            "since": { "type": "string", "format": "date-time" }
          },
          "required": ["projectId", "event"],
          "additionalProperties": false,
          "$schema": "http://json-schema.org/draft-07/schema#"
        }
        """;

    [TestMethod]
    [DataRow(false, DisplayName = "Strict tools not allowed")]
    [DataRow(true, DisplayName = "Strict tools allowed")]
    public void AgentToolBridge_CreateOpenAIInputSchema_SendsAnAllOfSchemaAsItIsWithoutStrictMode(bool allowStrict)
    {
        using var schema = JsonDocument.Parse(VercelAggregateEventsSchema);

        var sent = AgentToolBridge.CreateOpenAIInputSchema(schema.RootElement, allowStrict, out var strict);

        Assert.IsFalse(AgentToolBridge.FitsOpenAIStrictMode(schema.RootElement));
        Assert.IsFalse(strict);
        Assert.AreEqual(schema.RootElement.GetRawText(), sent.GetRawText());
    }

    [TestMethod]
    public void AgentToolBridge_CreateOpenAIInputSchema_SendsTheToolsOwnSchemaUnlessStrictToolsAreAllowed()
    {
        using var temp = TestTempDirectory.Create();
        var readFile = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "read_file");

        var plain = AgentToolBridge.CreateOpenAIInputSchema(readFile.Spec.InputSchema, allowStrict: false, out var plainStrict);
        Assert.IsFalse(plainStrict);
        Assert.AreEqual(readFile.Spec.InputSchema.GetRawText(), plain.GetRawText());

        var strict = AgentToolBridge.CreateOpenAIInputSchema(readFile.Spec.InputSchema, allowStrict: true, out var strictStrict);
        Assert.IsTrue(strictStrict);
        Assert.AreEqual(AgentToolBridge.CreateOpenAIStrictInputSchema(readFile.Spec.InputSchema).GetRawText(), strict.GetRawText());
    }

    [TestMethod]
    public void AgentToolBridge_FitsOpenAIStrictMode_TakesTheBuiltInToolsAndOneOfSchemas()
    {
        using var temp = TestTempDirectory.Create();
        var notFitting = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path))
            .Where(static tool => !AgentToolBridge.FitsOpenAIStrictMode(tool.Spec.InputSchema))
            .Select(static tool => tool.Spec.Name)
            .ToArray();
        Assert.AreEqual(0, notFitting.Length, string.Join(", ", notFitting));

        // The selectors of mcp-grafana (#330): the rewrite writes the oneOf as an anyOf.
        using var oneOf = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "matches": {
                  "type": "array",
                  "items": {
                    "oneOf": [
                      { "type": "string" },
                      { "type": "object", "properties": { "filters": { "type": "array", "items": { "type": "string" } } }, "required": ["filters"] }
                    ]
                  }
                }
              }
            }
            """);
        Assert.IsTrue(AgentToolBridge.FitsOpenAIStrictMode(oneOf.RootElement));
    }

    [TestMethod]
    [DataRow("""{ "type": "object", "properties": { "a": { "allOf": [{ "type": "string" }] } } }""", DisplayName = "allOf")]
    [DataRow("""{ "type": "object", "properties": { "a": { "type": "string", "not": { "const": "x" } } } }""", DisplayName = "not")]
    [DataRow("""{ "type": "object", "properties": { "a": { "type": "string" } }, "if": { "required": ["a"] }, "then": { "required": ["a"] } }""", DisplayName = "if/then")]
    [DataRow("""{ "type": "object", "properties": {}, "patternProperties": { "^x-": { "type": "string" } } }""", DisplayName = "patternProperties")]
    [DataRow("""{ "type": "object", "properties": { "a": { "type": "string" } }, "additionalProperties": true }""", DisplayName = "open object")]
    [DataRow("""{ "type": "object", "properties": { "map": { "type": "object", "additionalProperties": { "type": "string" } } } }""", DisplayName = "map")]
    [DataRow("""{ "type": "object", "properties": { "data": { "type": "object" } } }""", DisplayName = "free-form object")]
    [DataRow("""{ "type": "object", "properties": {}, "required": ["fields"] }""", DisplayName = "required without its property")]
    [DataRow("""{ "type": "object", "properties": { "a": { "type": "array", "items": true } } }""", DisplayName = "boolean schema")]
    [DataRow("""{ "type": "object", "properties": { "a": { "$ref": "https://example.com/a.json" } } }""", DisplayName = "remote reference")]
    [DataRow("""{ "type": "object", "properties": { "a": { "$ref": "#/$defs/a", "description": "A." } }, "$defs": { "a": { "type": "string" } } }""", DisplayName = "reference with keywords")]
    [DataRow("""{ "type": "object", "properties": { "a": { "type": "integer", "default": 1 } } }""", DisplayName = "default")]
    [DataRow("""{ "type": "object", "properties": { "a": { "type": "array", "prefixItems": [{ "type": "string" }] } } }""", DisplayName = "prefixItems")]
    [DataRow("""{ "type": "object", "properties": { "a": { "type": "date" } } }""", DisplayName = "unknown type")]
    [DataRow("""{ "anyOf": [{ "type": "object", "properties": {} }] }""", DisplayName = "choice at the root")]
    [DataRow("""{ "type": "object", "properties": { "a": { "type": "object", "properties": { "b": { "type": "object", "properties": { "c": { "type": "object", "properties": { "d": { "type": "object", "properties": { "e": { "type": "string" } }, "additionalProperties": false } }, "additionalProperties": false } }, "additionalProperties": false } }, "additionalProperties": false } } }""", DisplayName = "nesting")]
    public void AgentToolBridge_FitsOpenAIStrictMode_RefusesWhatStrictModeCannotTake(string schemaJson)
    {
        using var schema = JsonDocument.Parse(schemaJson);

        Assert.IsFalse(AgentToolBridge.FitsOpenAIStrictMode(schema.RootElement));
        var sent = AgentToolBridge.CreateOpenAIInputSchema(schema.RootElement, allowStrict: true, out var strict);
        Assert.IsFalse(strict);
        Assert.AreEqual("object", sent.GetProperty("type").GetString());
    }

    [TestMethod]
    public void AgentToolBridge_FitsOpenAIStrictMode_RefusesASchemaPastTheLimitsOfStrictMode()
    {
        var enumValues = string.Join(",", Enumerable.Range(0, 501).Select(static index => $"\"v{index}\""));
        using var manyEnumValues = JsonDocument.Parse($$"""{ "type": "object", "properties": { "a": { "type": "string", "enum": [{{enumValues}}] } } }""");
        Assert.IsFalse(AgentToolBridge.FitsOpenAIStrictMode(manyEnumValues.RootElement));

        var properties = string.Join(",", Enumerable.Range(0, 101).Select(static index => $"\"p{index}\": {{ \"type\": \"string\" }}"));
        using var manyProperties = JsonDocument.Parse($$"""{ "type": "object", "properties": { {{properties}} } }""");
        Assert.IsFalse(AgentToolBridge.FitsOpenAIStrictMode(manyProperties.RootElement));
    }

    [TestMethod]
    [DataRow("""{}""", """{"type":"object","properties":{}}""", DisplayName = "empty schema")]
    [DataRow("""{"type":"object"}""", """{"type":"object","properties":{}}""", DisplayName = "no properties")]
    [DataRow("""{"type":"object","properties":null,"description":"None."}""", """{"type":"object","description":"None.","properties":{}}""", DisplayName = "null properties")]
    [DataRow("""{"properties":{"a":{"type":"string"}}}""", """{"type":"object","properties":{"a":{"type":"string"}}}""", DisplayName = "no type")]
    public void AgentToolBridge_CreateOpenAIInputSchema_GivesTheRootTheTypeAndPropertiesOfAnObject(string schemaJson, string expected)
    {
        using var schema = JsonDocument.Parse(schemaJson);

        var sent = AgentToolBridge.CreateOpenAIInputSchema(schema.RootElement, allowStrict: false, out var strict);

        Assert.IsFalse(strict);
        Assert.AreEqual(expected, sent.GetRawText());
    }

    private static bool HasSchemaKeyword(JsonElement schema, string keyword)
        => schema.ValueKind switch
        {
            JsonValueKind.Object => schema.EnumerateObject().Any(property =>
                property.NameEquals(keyword) || HasSchemaKeyword(property.Value, keyword)),
            JsonValueKind.Array => schema.EnumerateArray().Any(item => HasSchemaKeyword(item, keyword)),
            _ => false,
        };

    [TestMethod]
    public void AgentToolBridge_CreateInputSchemaWithoutTypeUnions_GivesEachTypeItsOwnSchema()
    {
        using var schema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "value": {
                  "type": ["integer", "object", "null"],
                  "description": "A count or a record.",
                  "minimum": 1,
                  "properties": { "name": { "type": "string" } },
                  "required": ["name"]
                },
                "list": { "type": "array", "items": { "type": ["string", "boolean"], "maxLength": 4 } },
                "optional": { "type": ["string", "null"] },
                "merged": { "type": ["string", "number"], "anyOf": [{ "type": "string" }, { "type": "number" }] }
              },
              "required": ["value"]
            }
            """);

        var result = AgentToolBridge.CreateInputSchemaWithoutTypeUnions(schema.RootElement);

        var properties = result.GetProperty("properties");
        var value = properties.GetProperty("value");
        Assert.AreEqual("A count or a record.", value.GetProperty("description").GetString());
        Assert.IsFalse(value.TryGetProperty("type", out _));
        Assert.IsFalse(value.TryGetProperty("minimum", out _));
        var branches = value.GetProperty("anyOf").EnumerateArray().ToArray();
        Assert.AreEqual(3, branches.Length);
        Assert.AreEqual("{\"type\":\"integer\",\"minimum\":1}", branches[0].GetRawText());
        Assert.AreEqual("object", branches[1].GetProperty("type").GetString());
        Assert.AreEqual("string", branches[1].GetProperty("properties").GetProperty("name").GetProperty("type").GetString());
        Assert.AreEqual("name", branches[1].GetProperty("required")[0].GetString());
        Assert.AreEqual("{\"type\":\"null\"}", branches[2].GetRawText());
        // A union in the schema of the items of an array is split too.
        Assert.AreEqual(
            "{\"anyOf\":[{\"type\":\"string\",\"maxLength\":4},{\"type\":\"boolean\"}]}",
            properties.GetProperty("list").GetProperty("items").GetRawText());
        // A single type that may be null, and a union beside an anyOf, stay as they are.
        Assert.AreEqual(2, properties.GetProperty("optional").GetProperty("type").GetArrayLength());
        Assert.AreEqual(2, properties.GetProperty("merged").GetProperty("type").GetArrayLength());
        Assert.AreEqual("value", result.GetProperty("required")[0].GetString());
    }

    [TestMethod]
    public void CreateDefaultTools_ExposesApplyPatchOnlyForOfficialOpenAIAndCodexSubscriptionProviders()
    {
        using var temp = TestTempDirectory.Create();

        var officialOpenAiTools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            provider: CreateProviderDescriptor(
                AgentTransportKind.OpenAIResponses,
                new Uri("https://api.openai.com/v1/"))));
        var compatibleTools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            provider: CreateProviderDescriptor(
                AgentTransportKind.OpenAIResponses,
                new Uri("https://openrouter.ai/api/v1"))));
        var codexSubscriptionTools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            provider: CreateProviderDescriptor(
                AgentTransportKind.OpenAIResponses,
                new Uri("https://chatgpt.com/backend-api/codex"),
                protocolFamily: "codex")));
        var anthropicTools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            provider: CreateProviderDescriptor(
                AgentTransportKind.AnthropicMessages,
                new Uri("https://api.anthropic.com/v1/messages"))));

        Assert.IsTrue(officialOpenAiTools.Any(static tool => tool.Spec.Name == "apply_patch"));
        Assert.IsTrue(codexSubscriptionTools.Any(static tool => tool.Spec.Name == "apply_patch"));
        Assert.IsFalse(compatibleTools.Any(static tool => tool.Spec.Name == "apply_patch"));
        Assert.IsFalse(anthropicTools.Any(static tool => tool.Spec.Name == "apply_patch"));
        Assert.IsFalse(officialOpenAiTools.Any(static tool => tool.Spec.Name == "request_user_input"));
        Assert.IsFalse(compatibleTools.Any(static tool => tool.Spec.Name == "request_user_input"));
        Assert.IsFalse(anthropicTools.Any(static tool => tool.Spec.Name == "request_user_input"));
        // Every provider gets the tool that shows an image to the model.
        Assert.IsTrue(officialOpenAiTools.Any(static tool => tool.Spec.Name == "view_image"));
        Assert.IsTrue(compatibleTools.Any(static tool => tool.Spec.Name == "view_image"));
        Assert.IsTrue(anthropicTools.Any(static tool => tool.Spec.Name == "view_image"));
        CollectionAssert.IsSubsetOf(
            new[] { "write_file", "replace_in_file", "delete_file_or_dir", "rename_file_or_dir" },
            compatibleTools.Select(static tool => tool.Spec.Name).ToArray());
    }

    [TestMethod]
    public void CreateDefaultTools_AllowsProviderOverridesForBuiltInToolAvailability()
    {
        using var temp = TestTempDirectory.Create();
        var provider = CreateProviderDescriptor(
            AgentTransportKind.OpenAIResponses,
            new Uri("https://openrouter.ai/api/v1"),
            new AgentProviderProfile
            {
                BuiltInToolOverrides = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    ["apply_patch"] = true,
                    ["shell_command"] = false,
                },
            });

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path, provider: provider));

        Assert.IsTrue(tools.Any(static tool => tool.Spec.Name == "apply_patch"));
        Assert.IsFalse(tools.Any(static tool => tool.Spec.Name == "shell_command"));
    }

    [TestMethod]
    public void CreateDefaultTools_LeavesOutTheToolsTheSessionTurnsOff_WhateverTheProviderOverrides()
    {
        using var temp = TestTempDirectory.Create();
        var provider = CreateProviderDescriptor(
            AgentTransportKind.OpenAIResponses,
            new Uri("https://openrouter.ai/api/v1"),
            new AgentProviderProfile { BuiltInToolOverrides = new Dictionary<string, bool>(StringComparer.Ordinal) { ["apply_patch"] = true, ["shell_command"] = true } });
        var options = CreateOptions(temp.Path, provider: provider);

        var tools = AgentBuiltInToolFactory.CreateDefaultTools(new AgentBuiltInToolOptions
        {
            ProviderId = options.ProviderId,
            SessionId = options.SessionId,
            WorkingDirectory = options.WorkingDirectory,
            OnPermissionRequest = options.OnPermissionRequest,
            Provider = options.Provider,
            DisabledTools = new HashSet<string>(["shell_command", "apply_patch"], StringComparer.Ordinal),
        }).Select(static tool => tool.Spec.Name).ToArray();

        CollectionAssert.DoesNotContain(tools, "shell_command");
        CollectionAssert.DoesNotContain(tools, "apply_patch", "The provider turns it on; the session turns it off.");
        CollectionAssert.Contains(tools, "read_file");
    }

    [TestMethod]
    public async Task WriteAndReplaceTools_EditFilesDeterministically()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            provider: CreateProviderDescriptor(AgentTransportKind.AnthropicMessages, new Uri("https://api.anthropic.com/v1/messages"))));
        var writeFile = tools.Single(static tool => tool.Spec.Name == "write_file");
        var replaceInFile = tools.Single(static tool => tool.Spec.Name == "replace_in_file");

        using var writeArgs = JsonDocument.Parse("""{"path":"src/sample.txt","content":"alpha\nbeta\n"}""");
        var writeResult = await writeFile.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    writeFile.Spec.Name,
                    writeArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(writeResult.Success);
        Assert.AreEqual("alpha\nbeta\n", await File.ReadAllTextAsync(Path.Combine(temp.Path, "src", "sample.txt")).ConfigureAwait(false));

        using var replaceArgs = JsonDocument.Parse(
            """
            {
              "path": "src/sample.txt",
              "old_string": "alpha\r\nbeta\r\n",
              "new_string": "gamma\r\ndelta\r\n"
            }
            """);
        var replaceResult = await replaceInFile.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-2",
                    replaceInFile.Spec.Name,
                    replaceArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(replaceResult.Success);
        Assert.AreEqual("gamma\ndelta\n", await File.ReadAllTextAsync(Path.Combine(temp.Path, "src", "sample.txt")).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task WriteFileTool_AllowsEmptyAndWhitespaceOnlyContent()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "write_file");

        using var emptyArgs = JsonDocument.Parse("""{"path":"empty.txt","content":""}""");
        var emptyResult = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    emptyArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(emptyResult.Success);
        Assert.AreEqual(string.Empty, await File.ReadAllTextAsync(Path.Combine(temp.Path, "empty.txt")).ConfigureAwait(false));

        using var newlineArgs = JsonDocument.Parse("""{"path":"newlines.txt","content":"\n\n"}""");
        var newlineResult = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-2",
                    tool.Spec.Name,
                    newlineArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(newlineResult.Success);
        Assert.AreEqual("\n\n", await File.ReadAllTextAsync(Path.Combine(temp.Path, "newlines.txt")).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReplaceInFileTool_AllowsEmptyAndWhitespaceOnlyTextValues()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "replace_in_file");

        var emptyReplacementPath = Path.Combine(temp.Path, "empty-replacement.txt");
        await File.WriteAllTextAsync(emptyReplacementPath, "alpha\nbeta\ngamma\n").ConfigureAwait(false);
        using var emptyReplacementArgs = JsonDocument.Parse(
            """
            {
              "path": "empty-replacement.txt",
              "old_string": "beta\n",
              "new_string": ""
            }
            """);

        var emptyReplacementResult = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    emptyReplacementArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(emptyReplacementResult.Success);
        Assert.AreEqual("alpha\ngamma\n", await File.ReadAllTextAsync(emptyReplacementPath).ConfigureAwait(false));

        var newlineReplacementPath = Path.Combine(temp.Path, "newline-replacement.txt");
        await File.WriteAllTextAsync(newlineReplacementPath, "alpha\nbeta\ngamma\n").ConfigureAwait(false);
        using var newlineReplacementArgs = JsonDocument.Parse(
            """
            {
              "path": "newline-replacement.txt",
              "old_string": "beta\n",
              "new_string": "\n\n"
            }
            """);

        var newlineReplacementResult = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-2",
                    tool.Spec.Name,
                    newlineReplacementArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(newlineReplacementResult.Success);
        Assert.AreEqual("alpha\n\n\ngamma\n", await File.ReadAllTextAsync(newlineReplacementPath).ConfigureAwait(false));

        var newlineSearchPath = Path.Combine(temp.Path, "newline-search.txt");
        await File.WriteAllTextAsync(newlineSearchPath, "alpha\n\nomega\n").ConfigureAwait(false);
        using var newlineSearchArgs = JsonDocument.Parse(
            """
            {
              "path": "newline-search.txt",
              "old_string": "\n\n",
              "new_string": "\n"
            }
            """);

        var newlineSearchResult = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-3",
                    tool.Spec.Name,
                    newlineSearchArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(newlineSearchResult.Success);
        Assert.AreEqual("alpha\nomega\n", await File.ReadAllTextAsync(newlineSearchPath).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task WriteAndReplaceTools_AcceptAbsolutePathsInsideWorkspace()
    {
        using var temp = TestTempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(temp.Path, "src"));
        var filePath = Path.Combine(temp.Path, "src", "sample.txt");
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var writeFile = tools.Single(static tool => tool.Spec.Name == "write_file");
        var replaceInFile = tools.Single(static tool => tool.Spec.Name == "replace_in_file");

        using var writeArgs = JsonDocument.Parse($$"""{"path":{{JsonSerializer.Serialize(filePath)}},"content":"alpha\nbeta\n"}""");
        var writeResult = await writeFile.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    writeFile.Spec.Name,
                    writeArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(writeResult.Success);

        using var replaceArgs = JsonDocument.Parse(
            $$"""
            {
              "path": {{JsonSerializer.Serialize(filePath)}},
              "old_string": "alpha",
              "new_string": "gamma"
            }
            """);
        var replaceResult = await replaceInFile.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-2",
                    replaceInFile.Spec.Name,
                    replaceArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(replaceResult.Success);
        Assert.AreEqual("gamma\nbeta\n", await File.ReadAllTextAsync(filePath).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task WriteAndReplaceTools_AcceptRelativePathsOutsideWorkingDirectory()
    {
        using var temp = TestTempDirectory.Create();
        var workingDirectory = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(workingDirectory);
        var filePath = Path.Combine(temp.Path, "sibling", "sample.txt");
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(workingDirectory));
        var writeFile = tools.Single(static tool => tool.Spec.Name == "write_file");
        var replaceInFile = tools.Single(static tool => tool.Spec.Name == "replace_in_file");

        using var writeArgs = JsonDocument.Parse("""{"path":"../sibling/sample.txt","content":"alpha\nbeta\n"}""");
        var writeResult = await writeFile.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    writeFile.Spec.Name,
                    writeArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(writeResult.Success);
        Assert.AreEqual("alpha\nbeta\n", await File.ReadAllTextAsync(filePath).ConfigureAwait(false));

        using var replaceArgs = JsonDocument.Parse(
            """
            {
              "path": "../sibling/sample.txt",
              "old_string": "alpha",
              "new_string": "gamma"
            }
            """);
        var replaceResult = await replaceInFile.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-2",
                    replaceInFile.Spec.Name,
                    replaceArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(replaceResult.Success);
        Assert.AreEqual("gamma\nbeta\n", await File.ReadAllTextAsync(filePath).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReplaceInFileTool_FailsWhenMultipleMatchesExistAndReplaceAllIsFalse()
    {
        using var temp = TestTempDirectory.Create();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "sample.txt"), "dup\nkeep\ndup\n").ConfigureAwait(false);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "replace_in_file");
        using var args = JsonDocument.Parse("""{"path":"sample.txt","old_string":"dup","new_string":"new"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "replace_all=true");
    }

    [TestMethod]
    public async Task ReplaceInFileTool_AppliesAListOfEditsInOrder_AllOrNone()
    {
        using var temp = TestTempDirectory.Create();
        var filePath = Path.Combine(temp.Path, "sample.cs");
        await File.WriteAllTextAsync(filePath, "int a = 1;\r\nint b = 2;\r\nlog(a);\r\nlog(a);\r\n").ConfigureAwait(false);
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "replace_in_file");

        async Task<AgentToolResult> ReplaceAsync(string arguments)
        {
            using var args = JsonDocument.Parse(arguments);
            return await tool.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
                CancellationToken.None).ConfigureAwait(false);
        }

        // The second edit fails: no edit is made.
        var failed = await ReplaceAsync("""{"path":"sample.cs","edits":[{"old_string":"int a = 1;","new_string":"int a = 10;"},{"old_string":"int c","new_string":"int d"}]}""");
        Assert.IsFalse(failed.Success);
        StringAssert.Contains(failed.Error, "(edit 2 of 2, after the edits before it; no edit was made)");
        Assert.AreEqual("int a = 1;\r\nint b = 2;\r\nlog(a);\r\nlog(a);\r\n", await File.ReadAllTextAsync(filePath).ConfigureAwait(false));
        var ambiguous = await ReplaceAsync("""{"path":"sample.cs","edits":[{"old_string":"log(a);","new_string":"log(b);"}]}""");
        StringAssert.Contains(ambiguous.Error, "found 2 matches");

        // Each edit applies to what the edits before it left, with the newline rules of a single edit and replace_all.
        var result = await ReplaceAsync("""{"path":"sample.cs","edits":[{"old_string":"int a = 1;\nint b = 2;","new_string":"int a = 10;\nint b = 20;"},{"old_string":"a = 10","new_string":"x = 10"},{"old_string":"log(a);","new_string":"log(x);","replace_all":true}]}""");
        Assert.IsTrue(result.Success, result.Error);
        StringAssert.Contains(Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value, "Made 3 edits, 4 occurrence(s)");
        Assert.AreEqual("int x = 10;\r\nint b = 20;\r\nlog(x);\r\nlog(x);\r\n", await File.ReadAllTextAsync(filePath).ConfigureAwait(false));

        // A list and a single edit at once, an empty list, or an edit without its texts: nothing is changed.
        foreach (var invalid in new[]
        {
            """{"path":"sample.cs","old_string":"b","new_string":"c","edits":[{"old_string":"x","new_string":"y"}]}""",
            """{"path":"sample.cs","edits":[]}""",
            """{"path":"sample.cs","edits":[{"old_string":"x"}]}""",
        })
        {
            Assert.IsFalse((await ReplaceAsync(invalid)).Success, invalid);
        }

        var empty = await ReplaceAsync("""{"path":"sample.cs","edits":[{"old_string":"","new_string":"y"}]}""");
        StringAssert.Contains(empty.Error, "every edit must not be empty");
        Assert.AreEqual("int x = 10;\r\nint b = 20;\r\nlog(x);\r\nlog(x);\r\n", await File.ReadAllTextAsync(filePath).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ReplaceInFileTool_RejectsBinaryFiles()
    {
        using var temp = TestTempDirectory.Create();
        await File.WriteAllBytesAsync(Path.Combine(temp.Path, "sample.bin"), [0x41, 0x00, 0x42]).ConfigureAwait(false);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var tool = tools.Single(static tool => tool.Spec.Name == "replace_in_file");
        using var args = JsonDocument.Parse("""{"path":"sample.bin","old_string":"A","new_string":"B"}""");

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "binary files");
    }

    [TestMethod]
    public async Task ReplaceInFileTool_KeepsTheLineEndingsOfTheFile_WhateverThoseOfItsTexts()
    {
        using var temp = TestTempDirectory.Create();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "replace_in_file");

        async Task<string> ReplaceAsync(string file, string content, object arguments)
        {
            var path = Path.Combine(temp.Path, file);
            await File.WriteAllTextAsync(path, content).ConfigureAwait(false);
            using var args = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            var result = await tool.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
                CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(result.Success, $"{file}: {result.Error}");
            return await File.ReadAllTextAsync(path).ConfigureAwait(false);
        }

        // One line found as it is written, and several lines written with `\n` in its place: the file ends them as its own.
        Assert.AreEqual("int a = 1;\r\nint b = 2;\r\nint c = 3;\r\nint d = 4;\r\n",
            await ReplaceAsync("crlf.cs", "int a = 1;\r\nint b = 2;\r\nint d = 4;\r\n", new { path = "crlf.cs", old_string = "int b = 2;", new_string = "int b = 2;\nint c = 3;" }));
        Assert.AreEqual("int a = 1;\nint b = 2;\nint c = 3;\nint d = 4;\n",
            await ReplaceAsync("lf.cs", "int a = 1;\nint b = 2;\nint d = 4;\n", new { path = "lf.cs", old_string = "int b = 2;", new_string = "int b = 2;\r\nint c = 3;" }));

        // Lines written with `\n` are found in a file that ends some with `\r\n` and some with `\n`, and written as most of its lines.
        Assert.AreEqual("top\r\np\r\nq\r\nend\r\n",
            await ReplaceAsync("mixed.txt", "top\r\nx\r\ny\nz\r\nend\r\n", new { path = "mixed.txt", old_string = "x\ny\nz", new_string = "p\nq" }));
        // What is found starts and ends on whole line endings.
        Assert.AreEqual("a\r\nB\r\nc\r\n",
            await ReplaceAsync("edges.txt", "a\r\nb\r\nc\r\n", new { path = "edges.txt", old_string = "\nb\n", new_string = "\nB\n" }));
        Assert.AreEqual("a\r\nX\r\nX\r\n",
            await ReplaceAsync("all.txt", "a\r\nb\r\nb\r\n", new { path = "all.txt", old_string = "b\n", new_string = "X\n", replace_all = true }));
        // Each edit of a list is written as the file, and finds what the edits before it left.
        Assert.AreEqual("one\r\ntwo\r\n2b\r\nthree\r\n",
            await ReplaceAsync("list.txt", "one\r\nthree\r\n", new
            {
                path = "list.txt",
                edits = new[] { new { old_string = "one", new_string = "one\ntwo" }, new { old_string = "two\nthree", new_string = "two\n2b\nthree" } },
            }));

        // A text that starts or ends with `\n` is never found from the middle of a `\r\n`, whose `\r` would stay behind.
        Assert.AreEqual("a\r\nB", await ReplaceAsync("start.txt", "a\r\nb", new { path = "start.txt", old_string = "\nb", new_string = "\nB" }));
        Assert.AreEqual("A\r\nb", await ReplaceAsync("end.txt", "a\r\nb", new { path = "end.txt", old_string = "a\n", new_string = "A\n" }));

        // An edit that changes nothing but line endings is applied as written, on whole line endings: the lines that
        // end with `\n` alone get `\r\n`, and those that have it keep it.
        Assert.AreEqual("a\nb\n", await ReplaceAsync("convert.txt", "a\r\nb\r\n", new { path = "convert.txt", old_string = "\r\n", new_string = "\n", replace_all = true }));
        Assert.AreEqual("a\r\nb\r\nc\r\n", await ReplaceAsync("repair.txt", "a\r\nb\nc\n", new { path = "repair.txt", old_string = "\n", new_string = "\r\n", replace_all = true }));
        // A file without a line ending tells nothing of what a new line ends with: the text is taken as written.
        Assert.AreEqual("one\r\ntwo", await ReplaceAsync("single.txt", "one", new { path = "single.txt", old_string = "one", new_string = "one\r\ntwo" }));

        // Each edit of a list is written as the edits before it left the file: after its line endings changed, and
        // after a file of one line got its first ones.
        Assert.AreEqual("a\nz\nb\n", await ReplaceAsync("after.txt", "a\r\nb\r\n", new
        {
            path = "after.txt",
            edits = new object[] { new { old_string = "\r\n", new_string = "\n", replace_all = true }, new { old_string = "a", new_string = "a\r\nz" } },
        }));
        Assert.AreEqual("one\r\n2\r\n3", await ReplaceAsync("grown.txt", "one", new
        {
            path = "grown.txt",
            edits = new[] { new { old_string = "one", new_string = "one\r\ntwo\r\nthree" }, new { old_string = "two\nthree", new_string = "2\n3" } },
        }));
    }

    [TestMethod]
    public async Task ReplaceInFileTool_CountsWhatItFinds_WhateverTheLineEndingsOfTheCaller()
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "mixed.txt");
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "replace_in_file");

        async Task<AgentToolResult> ReplaceAsync(object arguments)
        {
            await File.WriteAllTextAsync(path, "x\ny x\r\ny").ConfigureAwait(false);
            using var args = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            return await tool.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
                CancellationToken.None).ConfigureAwait(false);
        }

        // The same two lines twice, ended two ways: two places, however the caller writes the line ending.
        foreach (var written in new[] { "x\ny", "x\r\ny" })
        {
            var ambiguous = await ReplaceAsync(new { path = "mixed.txt", old_string = written, new_string = "z" });
            Assert.IsFalse(ambiguous.Success, written);
            StringAssert.Contains(ambiguous.Error, "found 2 matches");
            Assert.AreEqual("x\ny x\r\ny", await File.ReadAllTextAsync(path).ConfigureAwait(false));
            Assert.IsTrue((await ReplaceAsync(new { path = "mixed.txt", old_string = written, new_string = "z", replace_all = true })).Success, written);
            Assert.AreEqual("z z", await File.ReadAllTextAsync(path).ConfigureAwait(false));
        }
    }

    [TestMethod]
    public async Task WriteAndReplaceTools_KeepTheByteOrderMarkOfAFile_AndGiveNoneToAFileThatHadNone()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        byte[] mark = [0xEF, 0xBB, 0xBF];

        async Task<byte[]> RunAsync(string tool, string file, byte[]? existing, object arguments)
        {
            var path = Path.Combine(temp.Path, file);
            if (existing is not null) await File.WriteAllBytesAsync(path, existing).ConfigureAwait(false);
            var definition = tools.Single(candidate => candidate.Spec.Name == tool);
            using var args = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            var result = await definition.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool, args.RootElement.Clone()),
                CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(result.Success, $"{tool} {file}: {result.Error}");
            return await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        }

        // A replacement: the mark stays, once, before the text; a file without one gets none.
        CollectionAssert.AreEqual((byte[])[.. mark, .. "int b = 1;\r\n// é\r\n"u8],
            await RunAsync("replace_in_file", "mark.cs", [.. mark, .. "int a = 1;\r\n// é\r\n"u8], new { path = "mark.cs", old_string = "int a", new_string = "int b" }));
        CollectionAssert.AreEqual((byte[])[.. "int b = 1;\n// é\n"u8],
            await RunAsync("replace_in_file", "plain.cs", [.. "int a = 1;\n// é\n"u8], new { path = "plain.cs", old_string = "int a", new_string = "int b" }));
        // The first line is found, and replaced, without the mark: it is no part of the text.
        CollectionAssert.AreEqual((byte[])[.. mark, .. "second\n"u8],
            await RunAsync("replace_in_file", "first.txt", [.. mark, .. "first\nsecond\n"u8], new { path = "first.txt", old_string = "first\n", new_string = "" }));

        // A file written again whole: the mark it had, none for a file that had none, none for a new file.
        CollectionAssert.AreEqual((byte[])[.. mark, .. "new é\n"u8], await RunAsync("write_file", "mark.txt", [.. mark, .. "old\n"u8], new { path = "mark.txt", content = "new é\n" }));
        CollectionAssert.AreEqual((byte[])[.. "new é\n"u8], await RunAsync("write_file", "plain.txt", [.. "old\n"u8], new { path = "plain.txt", content = "new é\n" }));
        CollectionAssert.AreEqual((byte[])[.. "new é\n"u8], await RunAsync("write_file", "created.txt", null, new { path = "created.txt", content = "new é\n" }));
        CollectionAssert.AreEqual(mark, await RunAsync("write_file", "emptied.txt", [.. mark, .. "old\n"u8], new { path = "emptied.txt", content = "" }));
        // A content that starts with the mark itself, as a text read with it does, does not give the file a second one;
        // in a file that had none, it is what the caller wrote.
        CollectionAssert.AreEqual((byte[])[.. mark, .. "new\n"u8], await RunAsync("write_file", "twice.txt", [.. mark, .. "old\n"u8], new { path = "twice.txt", content = "﻿new\n" }));
        CollectionAssert.AreEqual((byte[])[.. mark, .. "new\n"u8], await RunAsync("write_file", "asked.txt", [.. "old\n"u8], new { path = "asked.txt", content = "﻿new\n" }));
        // The mark of another encoding says how the file is written: it is written again that way, with its mark, and
        // with its line endings, though its bytes hold zeros as those of a binary file do.
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        CollectionAssert.AreEqual((byte[])[.. utf16.GetPreamble(), .. utf16.GetBytes("new é\r\n")],
            await RunAsync("write_file", "wide.rc", [.. utf16.GetPreamble(), .. utf16.GetBytes("old\r\n")], new { path = "wide.rc", content = "new é\n" }));
    }

    [TestMethod]
    public async Task WriteAndReplaceTools_RefuseWhatWouldDamageAFile_AndLeaveItAsItIs()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));

        async Task<AgentToolResult> RunAsync(string tool, object arguments)
        {
            var definition = tools.Single(candidate => candidate.Spec.Name == tool);
            using var args = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            return await definition.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool, args.RootElement.Clone()),
                CancellationToken.None).ConfigureAwait(false);
        }

        // A byte that is no UTF-8, as in a file of an older encoding, would be written back as another character, also
        // far from the edit: the edit is refused, and the file is as it was.
        var legacy = Path.Combine(temp.Path, "legacy.txt");
        byte[] bytes = [.. "caf"u8, 0xE9, .. "\nvalue = 1\n"u8];
        await File.WriteAllBytesAsync(legacy, bytes).ConfigureAwait(false);
        var edit = await RunAsync("replace_in_file", new { path = "legacy.txt", old_string = "value = 1", new_string = "value = 2" });
        Assert.IsFalse(edit.Success);
        StringAssert.Contains(edit.Error, "not valid UTF-8 text");
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(legacy).ConfigureAwait(false));
        // Written again whole, nothing of it is kept: that is what the caller asks.
        Assert.IsTrue((await RunAsync("write_file", new { path = "legacy.txt", content = "value = 2\n" })).Success);
        CollectionAssert.AreEqual((byte[])[.. "value = 2\n"u8], await File.ReadAllBytesAsync(legacy).ConfigureAwait(false));

        // A file that cannot be read, though it can be written, may start with a mark: it is not written over without it.
        var hidden = Path.Combine(temp.Path, "hidden.txt");
        byte[] marked = [0xEF, 0xBB, 0xBF, .. "old\n"u8];
        await File.WriteAllBytesAsync(hidden, marked).ConfigureAwait(false);
        AgentToolResult refused;
        if (OperatingSystem.IsWindows())
        {
            // Another program holds it open and lets others write, not read.
            await using var held = new FileStream(hidden, FileMode.Open, FileAccess.Write, FileShare.Write);
            refused = await RunAsync("write_file", new { path = "hidden.txt", content = "new\n" });
        }
        else
        {
            // The administrator reads every file: there is nothing to refuse for them.
            if (Environment.UserName == "root") return;
            File.SetUnixFileMode(hidden, UnixFileMode.UserWrite);
            refused = await RunAsync("write_file", new { path = "hidden.txt", content = "new\n" });
            File.SetUnixFileMode(hidden, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.IsFalse(refused.Success);
        StringAssert.Contains(refused.Error, "to keep its byte order mark");
        CollectionAssert.AreEqual(marked, await File.ReadAllBytesAsync(hidden).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task WriteFileTool_KeepsTheLineEndingsOfAnExistingFile()
    {
        using var temp = TestTempDirectory.Create();
        var tool = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path)).Single(static tool => tool.Spec.Name == "write_file");

        async Task<(string Text, string Said)> WriteAsync(string file, string? existing, string content)
        {
            var path = Path.Combine(temp.Path, file);
            if (existing is not null) await File.WriteAllTextAsync(path, existing).ConfigureAwait(false);
            using var args = JsonDocument.Parse(JsonSerializer.Serialize(new { path = file, content }));
            var result = await tool.Handler(new AgentToolInvocation(ModelProviderIds.OpenAIResponses, "session-1", "tool-1", tool.Spec.Name, args.RootElement.Clone()),
                CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(result.Success, $"{file}: {result.Error}");
            return (await File.ReadAllTextAsync(path).ConfigureAwait(false), Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value);
        }

        // A file written again whole, every line ended the other way, keeps the line endings it had, and the answer says so.
        var crlf = await WriteAsync("crlf.txt", "one\r\ntwo\r\n", "one\ntwo\nthree\n");
        Assert.AreEqual("one\r\ntwo\r\nthree\r\n", crlf.Text);
        StringAssert.Contains(crlf.Said, "keeping its CRLF line endings");
        var lf = await WriteAsync("lf.sh", "one\ntwo\n", "one\r\ntwo\r\nthree\r\n");
        Assert.AreEqual("one\ntwo\nthree\n", lf.Text);
        StringAssert.Contains(lf.Said, "keeping its LF line endings");
        // A file is read through to its end, piece by piece: its first lines alone do not tell.
        var longLine = await WriteAsync("long-line.log", new string('x', 100_000) + "\r\nlast\r\n", "kept\nshort\n");
        Assert.AreEqual("kept\r\nshort\r\n", longLine.Text, "The first line ending is far in the file.");
        var cut = await WriteAsync("cut.log", new string('x', 64 * 1024 - 1) + "\r\nlast\r\n", "kept\nshort\n");
        Assert.AreEqual("kept\r\nshort\r\n", cut.Text, "A line ending cut in two by the pieces the file is read in is one line ending.");
        var lateMix = await WriteAsync("late-mix.log", string.Concat(Enumerable.Repeat("0123456789abcdef\r\n", 8000)) + "bare\n", "as\ngiven\n");
        Assert.AreEqual("as\ngiven\n", lateMix.Text, "A file that ends a late line the other way uses both: the content is written as given.");
        Assert.IsFalse(lateMix.Said.Contains("keeping", StringComparison.Ordinal));

        // The same line endings, a new file, a content or a file that uses both, a file without a line: the content is written as given.
        foreach (var (file, existing, content) in new (string, string?, string)[]
        {
            ("same.txt", "one\r\n", "one\r\ntwo\r\n"),
            ("new.txt", null, "one\ntwo\n"),
            ("both.txt", "one\r\ntwo\r\n", "one\ntwo\r\nthree\n"),
            ("was-both.txt", "one\r\ntwo\n", "one\ntwo\n"),
            ("line.txt", "one", "one\ntwo\n"),
            ("empty.txt", "one\r\ntwo\r\n", ""),
        })
        {
            var written = await WriteAsync(file, existing, content);
            Assert.AreEqual(content, written.Text, file);
            Assert.IsFalse(written.Said.Contains("keeping", StringComparison.Ordinal), file);
        }
    }

    [TestMethod]
    public async Task DeleteAndRenameTools_ModifyWorkingDirectoryEntries()
    {
        using var temp = TestTempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(temp.Path, "old-dir"));
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "old-dir", "data.txt"), "hello").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "delete-me.txt"), "bye").ConfigureAwait(false);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var rename = tools.Single(static tool => tool.Spec.Name == "rename_file_or_dir");
        var delete = tools.Single(static tool => tool.Spec.Name == "delete_file_or_dir");

        using var renameArgs = JsonDocument.Parse("""{"old_path":"old-dir","new_path":"new-dir"}""");
        var renameResult = await rename.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    rename.Spec.Name,
                    renameArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(renameResult.Success);
        Assert.IsFalse(Directory.Exists(Path.Combine(temp.Path, "old-dir")));
        Assert.IsTrue(File.Exists(Path.Combine(temp.Path, "new-dir", "data.txt")));

        using var deleteArgs = JsonDocument.Parse("""{"path":"delete-me.txt"}""");
        var deleteResult = await delete.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-2",
                    delete.Spec.Name,
                    deleteArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(deleteResult.Success);
        Assert.IsFalse(File.Exists(Path.Combine(temp.Path, "delete-me.txt")));
    }

    [TestMethod]
    public async Task DeleteAndRenameTools_AcceptAbsolutePathsInsideWorkspace()
    {
        using var temp = TestTempDirectory.Create();
        var sourcePath = Path.Combine(temp.Path, "old-dir");
        var destinationPath = Path.Combine(temp.Path, "new-dir");
        Directory.CreateDirectory(sourcePath);
        await File.WriteAllTextAsync(Path.Combine(sourcePath, "data.txt"), "hello").ConfigureAwait(false);
        var deletePath = Path.Combine(temp.Path, "delete-me.txt");
        await File.WriteAllTextAsync(deletePath, "bye").ConfigureAwait(false);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(temp.Path));
        var rename = tools.Single(static tool => tool.Spec.Name == "rename_file_or_dir");
        var delete = tools.Single(static tool => tool.Spec.Name == "delete_file_or_dir");

        using var renameArgs = JsonDocument.Parse(
            $$"""{"old_path":{{JsonSerializer.Serialize(sourcePath)}},"new_path":{{JsonSerializer.Serialize(destinationPath)}}}""");
        var renameResult = await rename.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    rename.Spec.Name,
                    renameArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(renameResult.Success);
        Assert.IsTrue(File.Exists(Path.Combine(destinationPath, "data.txt")));

        using var deleteArgs = JsonDocument.Parse($$"""{"path":{{JsonSerializer.Serialize(deletePath)}}}""");
        var deleteResult = await delete.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-2",
                    delete.Spec.Name,
                    deleteArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(deleteResult.Success);
        Assert.IsFalse(File.Exists(deletePath));
    }

    [TestMethod]
    public async Task DeleteAndRenameTools_AcceptRelativePathsOutsideWorkingDirectory()
    {
        using var temp = TestTempDirectory.Create();
        var workingDirectory = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(workingDirectory);
        var sourcePath = Path.Combine(temp.Path, "sibling-old");
        var destinationPath = Path.Combine(temp.Path, "sibling-new");
        Directory.CreateDirectory(sourcePath);
        await File.WriteAllTextAsync(Path.Combine(sourcePath, "data.txt"), "hello").ConfigureAwait(false);
        var deletePath = Path.Combine(temp.Path, "delete-me.txt");
        await File.WriteAllTextAsync(deletePath, "bye").ConfigureAwait(false);
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(workingDirectory));
        var rename = tools.Single(static tool => tool.Spec.Name == "rename_file_or_dir");
        var delete = tools.Single(static tool => tool.Spec.Name == "delete_file_or_dir");

        using var renameArgs = JsonDocument.Parse("""{"old_path":"../sibling-old","new_path":"../sibling-new"}""");
        var renameResult = await rename.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    rename.Spec.Name,
                    renameArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(renameResult.Success);
        Assert.IsFalse(Directory.Exists(sourcePath));
        Assert.IsTrue(File.Exists(Path.Combine(destinationPath, "data.txt")));

        using var deleteArgs = JsonDocument.Parse("""{"path":"../delete-me.txt"}""");
        var deleteResult = await delete.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-2",
                    delete.Spec.Name,
                    deleteArgs.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsTrue(deleteResult.Success);
        Assert.IsFalse(File.Exists(deletePath));
    }

    [TestMethod]
    public async Task ApplyPatchTool_CreatesUpdatesMovesAndDeletesFiles()
    {
        using var temp = TestTempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(temp.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "src", "Program.cs"), "console.log(\"old\");" + Environment.NewLine).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "obsolete.txt"), "obsolete" + Environment.NewLine).ConfigureAwait(false);

        AgentPermissionRequest? observedRequest = null;
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            onPermissionRequest: (request, _) =>
            {
                observedRequest = request;
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
            }));
        var tool = tools.Single(static tool => tool.Spec.Name == "apply_patch");
        using var args = JsonDocument.Parse(
            """
            {
              "input": "*** Begin Patch\n*** Add File: notes.txt\n+hello\n*** Update File: src/Program.cs\n*** Move to: src/Main.cs\n@@\n-console.log(\"old\");\n+console.log(\"new\");\n*** Delete File: obsolete.txt\n*** End Patch"
            }
            """);

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsNotNull(observedRequest);
        Assert.AreEqual("fileChange", observedRequest.Kind);
        Assert.IsTrue(result.Success);
        Assert.IsTrue(File.Exists(Path.Combine(temp.Path, "notes.txt")));
        Assert.AreEqual("hello\n", await File.ReadAllTextAsync(Path.Combine(temp.Path, "notes.txt")).ConfigureAwait(false));
        Assert.IsFalse(File.Exists(Path.Combine(temp.Path, "src", "Program.cs")));
        Assert.AreEqual(
            "console.log(\"new\");" + Environment.NewLine,
            await File.ReadAllTextAsync(Path.Combine(temp.Path, "src", "Main.cs")).ConfigureAwait(false));
        Assert.IsFalse(File.Exists(Path.Combine(temp.Path, "obsolete.txt")));

        var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(output, "A notes.txt");
        StringAssert.Contains(output, "R src/Program.cs -> src/Main.cs");
        StringAssert.Contains(output, "D obsolete.txt");
    }

    [TestMethod]
    public async Task ApplyPatchTool_RespectsDeniedPermissionDecision()
    {
        using var temp = TestTempDirectory.Create();
        var tools = AgentBuiltInToolFactory.CreateDefaultTools(CreateOptions(
            temp.Path,
            onPermissionRequest: static (_, _) =>
                Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny))));
        var tool = tools.Single(static tool => tool.Spec.Name == "apply_patch");
        using var args = JsonDocument.Parse(
            """
            {
              "input": "*** Begin Patch\n*** Add File: notes.txt\n+hello\n*** End Patch"
            }
            """);

        var result = await tool.Handler(
                new AgentToolInvocation(
                    ModelProviderIds.OpenAIResponses,
                    "session-1",
                    "tool-1",
                    tool.Spec.Name,
                    args.RootElement.Clone()),
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsFalse(result.Success);
        Assert.AreEqual("apply_patch was denied by the host.", result.Error);
        Assert.IsFalse(File.Exists(Path.Combine(temp.Path, "notes.txt")));
    }

    private static AgentBuiltInToolOptions CreateOptions(
        string workingDirectory,
        HttpClient? httpClient = null,
        AgentUserInputRequestHandler? onUserInputRequest = null,
        AgentPermissionRequestHandler? onPermissionRequest = null,
        ModelProviderRuntimeDescriptor? provider = null,
        TimeSpan? webGetTimeout = null)
    {
        return new AgentBuiltInToolOptions
        {
            ProviderId = ModelProviderIds.OpenAIResponses,
            SessionId = "session-1",
            WorkingDirectory = workingDirectory,
            HttpClient = httpClient,
            OnPermissionRequest = onPermissionRequest ?? ((_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce))),
            OnUserInputRequest = onUserInputRequest,
            Provider = provider ?? CreateProviderDescriptor(AgentTransportKind.OpenAIResponses, null),
            WebGetTimeout = webGetTimeout ?? TimeSpan.FromSeconds(20),
        };
    }

    private static ModelProviderRuntimeDescriptor CreateProviderDescriptor(
        AgentTransportKind transportKind,
        Uri? baseUri,
        AgentProviderProfile? profile = null,
        string? protocolFamily = null)
    {
        return new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = protocolFamily ?? transportKind.ToString(),
            ProviderKey = "provider-1",
            DisplayName = "Provider 1",
            TransportKind = transportKind,
            BaseUri = baseUri,
            Profile = profile,
        };
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(HttpResponseMessage response)
            : this((_, _) => Task.FromResult(response))
        {
        }

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private static ProcessStartInfo InvokeCreateShellProcessSpec(string command, string workdir, bool login)
    {
        var method = typeof(AgentBuiltInToolFactory).GetMethod(
            "CreateShellProcessSpec",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method);

        var shellProcessSpec = method.Invoke(null, [command, workdir, login, null]);
        Assert.IsNotNull(shellProcessSpec);

        var startInfoProperty = shellProcessSpec.GetType().GetProperty("StartInfo");
        Assert.IsNotNull(startInfoProperty);

        return Assert.IsInstanceOfType<ProcessStartInfo>(startInfoProperty.GetValue(shellProcessSpec));
    }
}
