using System.Net;
using System.Text.Json.Nodes;

namespace CodeAlta.Plugin.Mobile.Tests;

public sealed partial class MobileServerTests
{
    [TestMethod]
    public async Task WorkItems_RequirePairing_AndEveryRouteKeepsToTheProjectsOfThePlugin()
    {
        const string Task = "2026-11-08-fix-the-parser-p53b";
        await using var fixture = await Fixture.StartAsync(scope: new FakeSpaces("personal"));
        JsonObject Record(string projectId, string id = Task, string status = "pending") => new()
        {
            ["type"] = "alta.task", ["id"] = id, ["shortId"] = id[^4..], ["projectId"] = projectId, ["title"] = "Fix the parser", ["kind"] = "problem", ["status"] = status,
            ["file"] = $".alta/tasks/{id}.md", ["markdown"] = "## Why",
        };
        const string DoneTask = "2026-10-01-done-task-d1e2";
        fixture.Alta.Answer("project list --detailed --space personal", FakeAlta.Project("p1", "Parser", "C:\\code\\parser", "personal"))
            .Answer("task list --project p1", Record("p1"), Record("p1", DoneTask, "done"))
            .Answer($"task show {Task} --project p1", Record("p1"))
            // What alta would give for a project of another space, were it asked.
            .Answer($"task show {Task} --project p2", Record("p2"))
            .Answer("session create", new JsonObject { ["type"] = "alta.session.created", ["sessionId"] = "new-1" });

        using var unpaired = await fixture.Client.GetAsync("/api/work");
        Assert.AreEqual(HttpStatusCode.Unauthorized, unpaired.StatusCode);
        using var unpairedAct = await fixture.PostAsync($"/api/work/p1/task/{Task}/act", new JsonObject { ["action"] = "dismiss" });
        Assert.AreEqual(HttpStatusCode.Unauthorized, unpairedAct.StatusCode);
        Assert.IsEmpty(fixture.Alta.Calls);

        await fixture.SignInAsync();
        var list = JsonNode.Parse(await fixture.Client.GetStringAsync("/api/work?project=p1&project=p2"))!;
        CollectionAssert.AreEqual(new[] { Task }, list["items"]!.AsArray().Select(static item => (string?)item!["id"]).ToArray());
        Assert.AreEqual((1, 0, 0, 1), ((int)list["counts"]!["todo"]!, (int)list["counts"]!["running"]!, (int)list["counts"]!["later"]!, (int)list["counts"]!["closed"]!));
        var closedList = JsonNode.Parse(await fixture.Client.GetStringAsync("/api/work?project=p1&status=closed"))!;
        CollectionAssert.AreEqual(new[] { DoneTask }, closedList["items"]!.AsArray().Select(static item => (string?)item!["id"]).ToArray());
        Assert.AreEqual((1, 0, 0, 1), ((int)closedList["counts"]!["todo"]!, (int)closedList["counts"]!["running"]!, (int)closedList["counts"]!["later"]!, (int)closedList["counts"]!["closed"]!));
        using var invalidStatus = await fixture.Client.GetAsync("/api/work?status=bogus");
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidStatus.StatusCode);
        var item = JsonNode.Parse(await fixture.Client.GetStringAsync($"/api/work/p1/task/{Task}"))!;
        Assert.AreEqual(("Fix the parser", "## Why"), ((string?)item["item"]!["title"], (string?)item["markdown"]));

        // A project of another space: not read, not changed, not started, whatever the phone names.
        using var hidden = await fixture.Client.GetAsync($"/api/work/p2/task/{Task}");
        using var hiddenAct = await fixture.PostAsync($"/api/work/p2/task/{Task}/act", new JsonObject { ["action"] = "dismiss" });
        using var hiddenStart = await fixture.PostAsync($"/api/work/p2/task/{Task}/start", new JsonObject { ["tier"] = "standard" });
        using var noKind = await fixture.Client.GetAsync($"/api/work/p1/issue/{Task}");
        foreach (var refused in (HttpResponseMessage[])[hidden, hiddenAct, hiddenStart, noKind])
        {
            Assert.AreEqual(HttpStatusCode.NotFound, refused.StatusCode);
            Assert.AreEqual("Unknown work item.", (string?)JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]);
        }

        Assert.IsFalse(fixture.Alta.Calls.Any(static call => call.Args.Contains("p2")), "nothing is asked of alta for that project");
        Assert.IsEmpty(fixture.Alta.CallsOf("task dismiss"));
        Assert.IsEmpty(fixture.Alta.CallsOf("session create"));

        // A form of another site, or a body that is no JSON object, changes nothing.
        using var form = await fixture.Client.PostAsync($"/api/work/p1/task/{Task}/act", new FormUrlEncodedContent(new Dictionary<string, string> { ["action"] = "dismiss" }));
        Assert.AreEqual(HttpStatusCode.BadRequest, form.StatusCode);
        Assert.IsEmpty(fixture.Alta.CallsOf("task dismiss"));

        using var acted = await fixture.PostAsync($"/api/work/p1/task/{Task}/act", new JsonObject { ["action"] = "later" });
        Assert.AreEqual(HttpStatusCode.OK, acted.StatusCode);
        CollectionAssert.AreEqual(new[] { "task", "later", Task, "--project", "p1" }, fixture.Alta.CallsOf("task later").Single());
        using var started = await fixture.PostAsync($"/api/work/p1/task/{Task}/start", new JsonObject { ["tier"] = "standard" });
        Assert.AreEqual("new-1", (string?)JsonNode.Parse(await started.Content.ReadAsStringAsync())!["id"]);
        CollectionAssert.AreEqual(new[] { "task", "give", Task, "--project", "p1", "--session", "new-1" }, fixture.Alta.CallsOf("task give").Single());
    }

    [TestMethod]
    public async Task AStartMadeAgain_StartsNothingMore_AndIsToldTheItemHasItsSession()
    {
        const string Task = "2026-11-08-fix-the-parser-p53b";
        await using var fixture = await Fixture.StartAsync(new Machines(), scope: new FakeSpaces("personal"));
        // As alta: once the task is given, it is in progress with its session.
        var given = false;
        fixture.Alta.Answer("project list --detailed --space personal", FakeAlta.Project("p1", "Parser", "C:\\code\\parser", "personal"))
            .Answer($"task show {Task} --project p1", (_, _) =>
            {
                var task = new JsonObject { ["type"] = "alta.task", ["id"] = Task, ["projectId"] = "p1", ["title"] = "Fix the parser", ["status"] = given ? "in-progress" : "pending" };
                if (given) task["sessionId"] = "new-1";
                return FakeAlta.Transcript(0, task);
            })
            .Answer("session status new-1", FakeAlta.Status("new-1", "p1", "personal"))
            .Answer("session create", new JsonObject { ["type"] = "alta.session.created", ["sessionId"] = "new-1" })
            .Answer("task give", (_, _) => { given = true; return FakeAlta.Transcript(0); });
        await fixture.SignInAsync();

        // The same request made again, under the id the phone chose once, and a second tap under another one.
        fixture.Client.DefaultRequestHeaders.Add("X-Alta-Request-Id", "3c113744-8e75-491c-a87c-e22b228cc987");
        using var first = await fixture.PostAsync($"/api/work/p1/task/{Task}/start", new JsonObject { ["tier"] = "standard" });
        using var again = await fixture.PostAsync($"/api/work/p1/task/{Task}/start", new JsonObject { ["tier"] = "standard" });
        fixture.Client.DefaultRequestHeaders.Remove("X-Alta-Request-Id");
        using var tapped = await fixture.PostAsync($"/api/work/p1/task/{Task}/start", new JsonObject { ["tier"] = "standard" });

        Assert.AreEqual("new-1", (string?)JsonNode.Parse(await first.Content.ReadAsStringAsync())!["id"]);
        foreach (var answer in (HttpResponseMessage[])[again, tapped])
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, answer.StatusCode);
            Assert.AreEqual("A session already carries it out.", (string?)JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["error"]);
        }

        Assert.AreEqual(1, fixture.Alta.CallsOf("session create").Length);
        Assert.AreEqual(1, fixture.Alta.CallsOf("task give").Length);

        // The item was released since (Back to Inbox on the computer) and can be started again: the first request, made once
        // more, still gives it to nobody a second time, and answers its session. A new request starts it anew.
        given = false;
        fixture.Client.DefaultRequestHeaders.Add("X-Alta-Request-Id", "3c113744-8e75-491c-a87c-e22b228cc987");
        using var replayed = await fixture.PostAsync($"/api/work/p1/task/{Task}/start", new JsonObject { ["tier"] = "standard" });
        Assert.AreEqual("new-1", (string?)JsonNode.Parse(await replayed.Content.ReadAsStringAsync())!["id"]);
        Assert.AreEqual((1, 1), (fixture.Alta.CallsOf("session create").Length, fixture.Alta.CallsOf("task give").Length));
        fixture.Client.DefaultRequestHeaders.Remove("X-Alta-Request-Id");
        using var anew = await fixture.PostAsync($"/api/work/p1/task/{Task}/start", new JsonObject { ["tier"] = "standard" });
        Assert.AreEqual(HttpStatusCode.OK, anew.StatusCode);
        Assert.AreEqual((2, 2), (fixture.Alta.CallsOf("session create").Length, fixture.Alta.CallsOf("task give").Length));
    }

    [TestMethod]
    public async Task AComputerThatServesNoWorkItems_HasNoneOfTheirRoutes()
    {
        // A node: the commands of its page know neither tasks nor plans.
        await using var fixture = await Fixture.StartAsync(scope: new FakeSpaces("personal"), workItems: false);
        fixture.Alta.Answer("project list --detailed --space personal", FakeAlta.Project("p1", "Parser", "C:\\code\\parser", "personal"));
        await fixture.SignInAsync();

        using var list = await fixture.Client.GetAsync("/api/work");
        using var item = await fixture.Client.GetAsync("/api/work/p1/task/x");
        using var start = await fixture.PostAsync("/api/work/p1/task/x/start", new JsonObject());
        foreach (var answer in (HttpResponseMessage[])[list, item, start]) Assert.AreEqual(HttpStatusCode.NotFound, answer.StatusCode);
        Assert.IsFalse(fixture.Alta.Calls.Any(static call => call.Args[0] is "task" or "plan"));
        // The sessions are served as before.
        using var sessions = await fixture.Client.GetAsync("/api/sessions");
        Assert.AreEqual(HttpStatusCode.OK, sessions.StatusCode);
    }
}
