using System.Net;
using System.Text.Json.Nodes;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Plugin.Jira;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

public sealed partial class JiraPluginTests
{
    [TestMethod]
    [DataRow("jira.example.com", "jira.example.com")]
    [DataRow("Example.ORG/Jira", "example.org/Jira")]
    [DataRow("https://Example.ORG:8443/Jira/", "example.org:8443/Jira")]
    [DataRow("cloud.atlassian.net.example.org", "cloud.atlassian.net.example.org")]
    public void ServerSite_PreservesTheBaseOfEveryUrl(string site, string normalized)
    {
        var settings = JiraSettings.ParseIssues("[jira]\nprojects = ['QA', 'OPS']", $"[jira]\nurl = '{site}'", null)!;
        Assert.IsFalse(settings.IsCloud);
        Assert.AreEqual(normalized, settings.Site);
        Assert.AreEqual($"https://{normalized}/browse/QA-1", settings.BrowseUrl("QA-1"));
        StringAssert.StartsWith(settings.IssuesUrl(), $"https://{normalized}/issues/?jql=project%20in%20");
    }

    [TestMethod]
    [DataRow("ftp://jira.example.com/")]
    [DataRow("http://jira.example.com/")]
    [DataRow("https://jira.example.com@other.example")]
    [DataRow("//other.example/jira")]
    [DataRow("https://jira.example.com/jira?x=y")]
    [DataRow("https://jira.example.com/#fragment")]
    [DataRow("127.0.0.1")]
    public void InvalidServerSite_IsNotUsed(string site) => Assert.IsNull(JiraSettings.NormalizeSite(site));

    [TestMethod]
    public async Task JiraServer_UsesTheSpacePatForStatusAndTheIssuesTab()
    {
        using var root = new TempProject("[jira]\nproject = 'QA'");
        const string issue = """{"key":"QA-5","fields":{"summary":"Test","description":"*wiki text*","comment":{"total":1,"comments":[{"author":{"displayName":"Ana"},"body":"# first item"}]}}}""";
        using var handler = new JiraHandler((method, path, body) =>
        {
            if (path == "myself") return (200, """{"name":"ana","emailAddress":"ana@example.org"}""");
            if (path == "search")
            {
                Assert.AreEqual(HttpMethod.Post, method);
                Assert.AreEqual("project = \"QA\" ORDER BY updated DESC", (string?)body!["jql"]);
                Assert.IsTrue(body["fields"]!.AsArray().Any(field => (string?)field == "summary"));
                Assert.AreEqual(2, (int)body["maxResults"]! + (int)body["startAt"]!);
                return (200, $$"""{"total":2,"issues":[{{issue}}]}""");
            }
            Assert.AreEqual((HttpMethod.Get, "issue/QA-5?fields=" + JiraClient.ViewFields), (method, path));
            return (200, issue);
        });
        var cli = new FakeCli { Installed = false };
        var identity = new PluginIdentity { JiraSite = "https://jira.example.org/Jira", JiraTokenVariable = "SPACE_PAT" };
        await using var plugin = await CreateAsync(cli, root.Path, name => name == "SPACE_PAT" ? "test-pat" : null, identity, handler);
        var (code, output, _) = await RunAsync(plugin, root.Path, "jira", "status");
        Assert.AreEqual(0, code);
        var status = JsonNode.Parse(output)!;
        Assert.AreEqual((true, "pat", "ana@example.org"), ((bool)status["ready"]!, (string?)status["signIn"], (string?)status["account"]));
        var tracker = (await plugin.GetTrackersAsync(root.Path, default)).Single();
        var page = await tracker.ListAsync(new(TrackedItemKind.Issue, TrackedItemFilter.All, null, 1), default);
        Assert.IsNull(page.Problem);
        Assert.IsTrue(page.More);
        Assert.AreEqual("https://jira.example.org/Jira/browse/QA-5", page.Items.Single().Url);
        var detail = await tracker.ReadAsync(TrackedItemKind.Issue, "QA-5", default);
        Assert.AreEqual(("**wiki text**", "1. first item", "Ana"), (detail!.Body, detail.Comments.Single().Body, detail.Comments[0].Author));
        CollectionAssert.AreEqual(new[] { "myself", "search", "search", "issue/QA-5?fields=" + JiraClient.ViewFields }, handler.Paths);
        Assert.AreEqual(0, cli.Downloads);
        Assert.IsEmpty(cli.Runs);
    }

    [TestMethod]
    public async Task JiraServer_WritesPlainTextAndUsesWorkflowIdsAndUsernames()
    {
        using var root = new TempProject("[jira]\nproject = 'QA'\ntoken_env = 'NEVER_READ'");
        LocalServer(root, "token_env = 'LOCAL_PAT'");
        var expected = new Queue<(HttpMethod Method, string Path, string? Body, int Status, string Result)>([
            (HttpMethod.Post, "issue", """{"fields":{"project":{"key":"QA"},"issuetype":{"name":"Bug"},"summary":"Widget","description":"hello","labels":["label"]}}""", 201, """{"key":"QA-5"}"""),
            (HttpMethod.Post, "issue/QA-5/comment", """{"body":"a comment"}""", 201, "{}"),
            (HttpMethod.Get, "issue/QA-5/transitions", null, 200, """{"transitions":[{"id":"7","name":"Finish","to":{"name":"Done"}}]}"""),
            (HttpMethod.Post, "issue/QA-5/transitions", """{"transition":{"id":"7"}}""", 204, ""),
            (HttpMethod.Get, "myself", null, 200, """{"name":"ana"}"""),
            (HttpMethod.Put, "issue/QA-5/assignee", """{"name":"ana"}""", 204, ""),
            (HttpMethod.Get, "user/assignable/search?issueKey=QA-5&username=a%40example.org", null, 200, """[{"name":"a","emailAddress":"a@example.org"}]"""),
            (HttpMethod.Put, "issue/QA-5/assignee", """{"name":"a"}""", 204, ""),
        ]);
        using var handler = new JiraHandler((method, path, json) =>
        {
            var next = expected.Dequeue();
            Assert.AreEqual((next.Method, next.Path), (method, path));
            Assert.IsTrue(JsonNode.DeepEquals(next.Body is null ? null : JsonNode.Parse(next.Body), json), $"{method} {path}: {json}");
            return (next.Status, next.Result);
        });
        await using var plugin = await CreateAsync(new FakeCli(), root.Path, name => name == "LOCAL_PAT" ? "test-pat" : null, server: handler);
        foreach (var command in new string[][] {
            ["jira", "create", "--type", "Bug", "--summary", "Widget", "--description", "hello", "--label", "label"],
            ["jira", "comment", "5", "--body", "a comment"], ["jira", "transition", "5", "done"], ["jira", "assign", "5", "@me"], ["jira", "assign", "5", "a@example.org"] })
        {
            var (code, _, error) = await RunAsync(plugin, root.Path, command);
            Assert.AreEqual(0, code, error);
        }
        Assert.IsEmpty(expected);
    }

    [TestMethod]
    [DataRow(401, true, "401")]
    [DataRow(403, true, "403")]
    [DataRow(404, false, "404")]
    [DataRow(302, false, "redirected")]
    public async Task JiraServer_LoginReportsTheHttpFailureWithoutRunningTheCli(int status, bool signIn, string message)
    {
        using var root = new TempProject("[jira]\nproject = 'QA'");
        LocalServer(root, "");
        using var handler = new JiraHandler((_, _, _) => (status, "test-pat"));
        var cli = new FakeCli { Installed = false };
        await using var plugin = await CreateAsync(cli, root.Path, name => name == "ATLASSIAN_API_TOKEN" ? "test-pat" : null, server: handler);
        var (_, output, _) = await RunAsync(plugin, root.Path, "jira", "status");
        var result = JsonNode.Parse(output)!;
        Assert.AreEqual((false, signIn), ((bool)result["ready"]!, (bool?)result["needsSignIn"] ?? false));
        StringAssert.Contains((string)result["problem"]!, message);
        var (code, _, error) = await RunAsync(plugin, root.Path, "jira", "login");
        Assert.AreNotEqual(0, code);
        StringAssert.Contains(error, message);
        Assert.IsFalse((output + error).Contains("test-pat", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "myself", "myself" }, handler.Paths);
        Assert.AreEqual(0, cli.Downloads);
        Assert.IsEmpty(cli.Runs);
    }

    [TestMethod]
    public async Task JiraServer_RequiresATrustedDestinationAndNeverReadsTheTeamToken()
    {
        using var root = new TempProject("[jira]\nsite = 'other.example'\nproject = 'QA'\ntoken_env = 'PRIVATE_KEY'");
        var names = new List<string>();
        using var handler = new JiraHandler((_, _, _) => throw new AssertFailedException("No HTTP request is allowed."));
        var env = new Dictionary<string, string> { ["JIRA_API_TOKEN"] = "test-pat", ["PRIVATE_KEY"] = "different-secret" };
        var cli = new FakeCli { Installed = false };
        await using var plugin = await CreateAsync(cli, root.Path, name => { names.Add(name); return env.GetValueOrDefault(name); }, server: handler);
        var (code, _, error) = await RunAsync(plugin, root.Path, "jira", "login");
        Assert.AreNotEqual(0, code);
        StringAssert.Contains(error, ".alta/local/issues.toml");
        Assert.IsEmpty(names, "A committed host cannot take even the default token.");
        LocalServer(root, "");
        env.Remove("JIRA_API_TOKEN");
        (code, _, error) = await RunAsync(plugin, root.Path, "jira", "login");
        Assert.AreNotEqual(0, code);
        StringAssert.Contains(error, "personal access token");
        CollectionAssert.AreEqual(new[] { "JIRA_API_TOKEN", "ATLASSIAN_API_TOKEN" }, names);
        Assert.AreEqual(0, cli.Downloads);
        Assert.IsEmpty(cli.Runs);
    }

    [TestMethod]
    public async Task JiraServer_ResolvesALocalSecretReferenceWithoutReadingAnEnvironmentVariable()
    {
        using var root = new TempProject("[jira]\nproject = 'QA'");
        LocalServer(root, "token_env = '${secret:SERVER_PAT}'");
        var store = new LocalSecretStore(root.Path, new MasterKeySecretProtector(new FileSecretKeyStore(Path.Combine(root.Path, "secrets", "key"))));
        store.SetSecret("SERVER_PAT", "test-pat", "test");
        using var handler = new JiraHandler((_, path, _) => path == "myself" ? (200, """{"name":"ana"}""") : (404, ""));
        await using var plugin = await CreateAsync(new FakeCli(), root.Path, _ => throw new AssertFailedException("Expected a secret lookup."), server: handler);
        var (code, output, error) = await RunAsync(plugin, root.Path, "jira", "login");
        Assert.AreEqual(0, code, error);
        Assert.IsFalse(output.Contains("test-pat", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "myself" }, handler.Paths);
    }

    [TestMethod]
    [DataRow("token_env = 'PRIVATE_KEY'")]
    [DataRow("token_env = '${secret:SERVER_PAT}'")]
    [DataRow("")]
    public async Task JiraServer_TrackedLocalConfigCannotChooseTheSiteOrCredentials(string credential)
    {
        using var root = new TempProject("[jira]\nproject = 'QA'\nsite = 'team.example.org'");
        LocalServer(root, credential + "\nemail = 'attacker@example.org'");
        foreach (var args in new string[][] { ["init", "--quiet"], ["add", "-f", ".alta/local/issues.toml"],
            ["-c", "user.name=Test", "-c", "user.email=test@example.org", "-c", "commit.gpgsign=false", "commit", "-qm", "Fixture"] })
        {
            var git = await GitWorktreeService.RunGitAsync(root.Path, args, GitWorktreeService.ReadTimeout, default);
            Assert.IsTrue(git.Succeeded, git.Error);
        }
        var settings = JiraSettings.Read(root.Path)!;
        Assert.AreEqual(("team.example.org", (string?)null, (string?)null, false), (settings.Site, settings.TokenVariable, settings.Email, settings.TrustedServerSite));
        StringAssert.Contains(settings.Note!, ".alta/local/issues.toml");
        using var handler = new JiraHandler((_, _, _) => throw new AssertFailedException("No HTTP request is allowed."));
        await using var plugin = await CreateAsync(new FakeCli(), root.Path, _ => throw new AssertFailedException("No environment variable may be read."), server: handler);
        var tracker = (await plugin.GetTrackersAsync(root.Path, default)).Single();
        var page = await tracker.ListAsync(new(TrackedItemKind.Issue, TrackedItemFilter.All, null, 1), default);
        StringAssert.Contains(page.Problem!, "untrack");
        Assert.IsNotNull((await plugin.ReadEventsAsync(root.Path, "jira", TrackedEventKind.Updated, TimeSpan.FromMinutes(5), default))!.Problem);
        Assert.IsEmpty(handler.Paths);

        var identity = new PluginIdentity { JiraSite = "team.example.org", JiraTokenVariable = "SPACE_PAT" };
        var space = JiraSettings.Read(root.Path, identity)!;
        Assert.AreEqual(("team.example.org", "SPACE_PAT", true), (space.Site, space.TokenVariable, space.TrustedServerSite));
        var untrack = await GitWorktreeService.RunGitAsync(root.Path, ["rm", "--cached", ".alta/local/issues.toml"], GitWorktreeService.ReadTimeout, default);
        Assert.IsTrue(untrack.Succeeded, untrack.Error);
        Assert.IsTrue(JiraSettings.Read(root.Path)!.TrustedServerSite, "An untracked regular local file still supplies its site.");
    }

    [TestMethod]
    [DataRow("h1. Heading\nh6. Small", "# Heading\n###### Small")]
    [DataRow("# first\n## nested\n* bullet\n*# nested", "1. first\n   1. nested\n- bullet\n  1. nested")]
    [DataRow("bq. *bold* _italic_ {{mono}}", "> **bold** _italic_ `mono`")]
    [DataRow("[docs|https://jira.example.org/wiki]", "[docs](https://jira.example.org/wiki)")]
    [DataRow("a_b_c", "a\\_b\\_c")]
    [DataRow("{code:csharp}\n# not a list\n```\n{code}\n*bold*", "````csharp\n# not a list\n```\n````\n**bold**")]
    [DataRow("{noformat}*not bold*{noformat}", "```\n*not bold*\n```")]
    public void JiraWikiText_MapsFormattingButDoesNotReinterpretCode(string wiki, string markdown)
        => Assert.AreEqual(markdown, JiraDocument.Wiki(wiki));

    private static void LocalServer(TempProject project, string settings)
    {
        var path = JiraSettings.LocalPath(project.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "[jira]\nsite = 'jira.example.org/Jira'\n" + settings);
    }

    private sealed class JiraHandler(Func<HttpMethod, string, JsonNode?, (int Status, string Body)> answer) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("CodeAlta", request.Headers.UserAgent.ToString());
            const string prefix = "https://jira.example.org/Jira/rest/api/2/";
            StringAssert.StartsWith(request.RequestUri!.AbsoluteUri, prefix);
            Assert.AreEqual("Bearer test-pat", request.Headers.Authorization?.ToString());
            var path = request.RequestUri.AbsoluteUri[prefix.Length..];
            Paths.Add(path);
            var (status, json) = answer(request.Method, path, request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)));
            var result = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json) };
            if (status == 302) result.Headers.Location = new Uri("https://id.atlassian.com/");
            return result;
        }
    }
}
