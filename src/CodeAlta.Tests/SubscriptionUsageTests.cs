using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Claude;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.OpenAI.Codex;
using CodeAlta.Catalog;
using CodeAlta.CodexAppServer;
using CodeAlta.Hosting;

namespace CodeAlta.Tests;

/// <summary>What each subscription provider reports as its usage, read from literal answers: no network, no CLI.</summary>
[TestClass]
public sealed class SubscriptionUsageTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 9, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void Copilot_ReadsTheQuotasOfAPlanBilledInCredits()
    {
        var usage = CopilotAccountUsage.Parse("""
            {
              "login": "someone", "copilot_plan": "individual_max", "token_based_billing": true,
              "quota_reset_date": "2026-11-01", "quota_reset_date_utc": "2026-11-01T00:00:00.000Z",
              "quota_snapshots": {
                "chat": { "entitlement": 0, "remaining": 0, "percent_remaining": 100.0, "unlimited": true },
                "completions": { "entitlement": 0, "remaining": 0, "percent_remaining": 100.0, "unlimited": true },
                "premium_interactions": { "entitlement": 20000, "remaining": 15321, "quota_remaining": 15321.2, "percent_remaining": 76.6,
                  "credits_used": 4678, "unlimited": false, "quota_reset_at": 0, "token_based_billing": true },
                "something_new": null
              }
            }
            """, Now);

        Assert.AreEqual("individual_max", usage.Plan);
        Assert.AreEqual(Now, usage.ObservedAt);
        // What the plan meters comes first, whatever the order of the answer.
        CollectionAssert.AreEqual(new[] { "premium_interactions", "chat", "completions" }, usage.Limits.Select(static limit => limit.Id).ToArray());
        var credits = usage.Limits[0];
        Assert.AreEqual(23.4, credits.UsedPercent!.Value, 0.001);
        Assert.AreEqual(4678, credits.Used);
        Assert.AreEqual(20000, credits.Total);
        Assert.AreEqual("credits", credits.Unit);
        Assert.AreEqual(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), credits.ResetsAt);
        Assert.AreEqual(31 * 24 * 60, credits.WindowMinutes, "The period of a quota is the month that ends at its reset.");
        Assert.IsFalse(credits.Unlimited);
        Assert.IsTrue(usage.Limits[1].Unlimited);
        Assert.IsNull(usage.Limits[1].UsedPercent);
    }

    [TestMethod]
    public void Copilot_ReadsRequestsAFreePlanAndWhatIsWrittenAsText()
    {
        var requests = CopilotAccountUsage.Parse("""
            { "copilot_plan": "individual_pro", "quota_reset_date": "2026-11-01",
              "quota_snapshots": { "premium_interactions": { "entitlement": "300", "remaining": 120, "percent_remaining": 40, "unlimited": false, "quota_reset_at": 1793491200 },
                                   "chat": { "entitlement": -1, "unlimited": false }, "completions": { "entitlement": 0, "unlimited": false } } }
            """, Now).Limits;
        Assert.HasCount(2, requests, "A plan that includes none of something has nothing to show for it.");
        Assert.AreEqual(60, requests[0].UsedPercent);
        Assert.AreEqual(180, requests[0].Used);
        Assert.AreEqual(300, requests[0].Total);
        Assert.AreEqual("requests", requests[0].Unit);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1793491200), requests[0].ResetsAt, "The reset of the quota itself comes before the one of the plan.");
        Assert.IsTrue(requests[1].Unlimited, "A negative entitlement is no limit.");

        var free = CopilotAccountUsage.Parse("""
            { "copilot_plan": "free", "limited_user_reset_date": "2026-11-05",
              "monthly_quotas": { "chat": 50, "completions": 2000 }, "limited_user_quotas": { "chat": 20, "completions": 2000 } }
            """, Now).Limits;
        CollectionAssert.AreEqual(new[] { "chat", "completions" }, free.Select(static limit => limit.Id).ToArray());
        Assert.AreEqual(60, free[0].UsedPercent);
        Assert.AreEqual(30, free[0].Used);
        Assert.AreEqual(0, free[1].UsedPercent);
        Assert.AreEqual(new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero), free[0].ResetsAt);

        Assert.IsEmpty(CopilotAccountUsage.Parse("{ \"copilot_plan\": \"business\" }", Now).Limits);
        Assert.ThrowsExactly<JsonException>(() => CopilotAccountUsage.Parse("[]", Now));
        Assert.AreEqual("https://api.github.com/copilot_internal/user", CopilotAccountUsage.CreateUri(null).ToString());
        Assert.AreEqual("https://api.github.com/copilot_internal/user", CopilotAccountUsage.CreateUri(" https://github.com/ ").ToString());
        Assert.AreEqual("https://api.example.ghe.com/copilot_internal/user", CopilotAccountUsage.CreateUri("example.ghe.com").ToString());
    }

    [TestMethod]
    public async Task Copilot_AsksGitHubWithTheStoredToken_AndReportsAnAccountWithoutOne()
    {
        using var root = new TempDirectory();
        var handler = new Handler(HttpStatusCode.OK, """{ "copilot_plan": "individual", "quota_snapshots": { "premium_interactions": { "entitlement": 300, "remaining": 150, "percent_remaining": 50 } } }""");
        using var http = new HttpClient(handler);

        Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, (await CopilotAccountUsage.ReadAsync(http, root.Path, "copilot", null, null, default)).Status);
        Assert.IsEmpty(handler.Requests, "Without a token, GitHub is not asked.");

        Directory.CreateDirectory(Path.Combine(root.Path, "auth", "copilot"));
        File.WriteAllText(Path.Combine(root.Path, "auth", "copilot", "copilot.json"), """{ "github_token": "gho_test", "enterprise_domain": "example.ghe.com" }""");
        Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, (await CopilotAccountUsage.ReadAsync(http, root.Path, "copilot", null, null, default)).Status);
        Assert.IsEmpty(handler.Requests, "The enterprise token is not a github.com sign-in.");
        const string origin = "https://EXAMPLE.ghe.com:443/";
        var reading = await CopilotAccountUsage.ReadAsync(http, root.Path, "copilot", origin, null, default);
        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, reading.Status);
        Assert.AreEqual(50, reading.Usage!.Limits.Single().UsedPercent);
        var request = handler.Requests.Single();
        Assert.AreEqual("https://api.example.ghe.com/copilot_internal/user", request.Uri);
        Assert.AreEqual("Bearer gho_test", request.Authorization);

        handler.Status = HttpStatusCode.Unauthorized;
        Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, (await CopilotAccountUsage.ReadAsync(http, root.Path, "copilot", origin, null, default)).Status);
        handler.Status = HttpStatusCode.NotFound;
        Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable, (await CopilotAccountUsage.ReadAsync(http, root.Path, "copilot", origin, null, default)).Status);
        handler.Status = HttpStatusCode.InternalServerError;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => CopilotAccountUsage.ReadAsync(http, root.Path, "copilot", origin, null, default));
    }

    [TestMethod]
    public void Codex_ReadsTheWindowsTheOtherLimitsAndTheCreditsOfAPlan()
    {
        using var document = JsonDocument.Parse("""
            { "rateLimits": { "limitId": "codex", "limitName": null, "planType": "pro",
                "primary": { "usedPercent": 42, "windowDurationMins": 300, "resetsAt": 1791450000 },
                "secondary": { "usedPercent": 5, "windowDurationMins": 10080, "resetsAt": 1791949466 },
                "credits": { "hasCredits": true, "unlimited": false, "balance": "62500.4" } },
              "rateLimitsByLimitId": {
                "codex_other": { "limitId": "codex_other", "limitName": "GPT-6 Luna", "primary": { "usedPercent": 88, "windowDurationMins": 30, "resetsAt": 1791450000 }, "secondary": null },
                "codex": { "limitId": "codex", "planType": "pro",
                  "primary": { "usedPercent": 42, "windowDurationMins": 300, "resetsAt": 1791450000 },
                  "secondary": { "usedPercent": 5, "windowDurationMins": 10080, "resetsAt": 1791949466 } } } }
            """);

        var usage = CodexAccountUsage.Parse(document.RootElement, Now);

        Assert.AreEqual("pro", usage.Plan);
        // The limits of the plan first, then the ones of a model, then the credits.
        CollectionAssert.AreEqual(new[] { "codex:primary", "codex:secondary", "codex_other:primary", "credits" }, usage.Limits.Select(static limit => limit.Id).ToArray());
        Assert.AreEqual(42, usage.Limits[0].UsedPercent);
        Assert.AreEqual(300, usage.Limits[0].WindowMinutes);
        Assert.IsNull(usage.Limits[0].Name);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1791450000), usage.Limits[0].ResetsAt);
        Assert.AreEqual(7 * 24 * 60, usage.Limits[1].WindowMinutes);
        Assert.AreEqual("GPT-6 Luna", usage.Limits[2].Name);
        Assert.AreEqual(62500, usage.Limits[3].Remaining);
        Assert.AreEqual("credits", usage.Limits[3].Unit);

        using var single = JsonDocument.Parse("""{ "rateLimits": { "planType": "plus", "primary": { "usedPercent": 1, "windowDurationMins": 10080 }, "credits": { "hasCredits": true, "unlimited": true } } }""");
        var older = CodexAccountUsage.Parse(single.RootElement, Now);
        CollectionAssert.AreEqual(new[] { "codex:primary", "credits" }, older.Limits.Select(static limit => limit.Id).ToArray());
        Assert.IsTrue(older.Limits[1].Unlimited);
        using var nothing = JsonDocument.Parse("""{ "rateLimits": { "planType": "free", "primary": null, "credits": { "hasCredits": false, "balance": "0" } } }""");
        Assert.IsEmpty(CodexAccountUsage.Parse(nothing.RootElement, Now).Limits);
    }

    [TestMethod]
    public async Task Codex_AsksTheCliForTheLimitsOfItsAccount_WhenItIsTheAccountOfCodeAlta()
    {
        const string Limits = """{"id":3,"result":{"rateLimits":{"planType":"plus","primary":{"usedPercent":10,"windowDurationMins":300,"resetsAt":1791450000}}}}""";
        var server = new AppServer
        {
            Account = """{"id":2,"result":{"account":{"type":"chatgpt","email":"someone@example.test","planType":"plus"},"requiresOpenaiAuth":true}}""",
            Limits = Limits,
        };

        var reading = await CodexAccountUsage.ExchangeAsync(server.Send, server.Receive, "Someone@Example.test", Now, default);

        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, reading.Status);
        Assert.AreEqual("plus", reading.Usage!.Plan);
        Assert.AreEqual(10, reading.Usage.Limits.Single().UsedPercent);
        // The handshake, the account, then the limits: nothing that signs in, refreshes a token or starts a turn.
        CollectionAssert.AreEqual(new[] { "initialize", "initialized", "account/read", "account/rateLimits/read" }, server.Methods);
        StringAssert.Contains(server.Sent[2], "\"refreshToken\":false");

        var other = new AppServer { Account = server.Account, Limits = Limits };
        Assert.AreEqual(AgentSubscriptionUsageReading.ToolSignedOut, (await CodexAccountUsage.ExchangeAsync(other.Send, other.Receive, "another@example.test", Now, default)).Status);
        Assert.IsFalse(other.Methods.Contains("account/rateLimits/read"), "The usage of another account is not asked for.");

        var key = new AppServer { Account = """{"id":2,"result":{"account":{"type":"apiKey"},"requiresOpenaiAuth":true}}""", Limits = Limits };
        Assert.AreEqual(AgentSubscriptionUsageReading.ToolSignedOut, (await CodexAccountUsage.ExchangeAsync(key.Send, key.Receive, null, Now, default)).Status);
        var signedOut = new AppServer { Account = """{"id":2,"result":{"account":null,"requiresOpenaiAuth":true}}""", Limits = Limits };
        Assert.AreEqual(AgentSubscriptionUsageReading.ToolSignedOut, (await CodexAccountUsage.ExchangeAsync(signedOut.Send, signedOut.Receive, null, Now, default)).Status);
        var refused = new AppServer { Account = server.Account, Limits = """{"id":3,"error":{"code":-32600,"message":"chatgpt authentication required to read rate limits"}}""" };
        Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable, (await CodexAccountUsage.ExchangeAsync(refused.Send, refused.Receive, null, Now, default)).Status);
        var silent = new AppServer { Account = server.Account, Limits = null };
        Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable, (await CodexAccountUsage.ExchangeAsync(silent.Send, silent.Receive, null, Now, default)).Status,
            "A CLI that ends without an answer has no usage.");
    }

    [TestMethod]
    public void Codex_IsStartedAsItsAppServer_AndIsNotFoundWhereItIsNot()
    {
        using var folder = new TempDirectory();
        Assert.IsNull(CodexAccountUsage.ResolveCli(Path.Combine(folder.Path, "codex.exe")));
        Assert.AreEqual(AgentSubscriptionUsageReading.ToolMissing,
            CodexAccountUsage.ReadAsync(null, default, Path.Combine(folder.Path, "codex.exe")).GetAwaiter().GetResult().Status, "Without the CLI, the usage says what is missing.");
        var cli = Path.Combine(folder.Path, OperatingSystem.IsWindows() ? "codex.exe" : "codex");
        File.WriteAllText(cli, string.Empty);
        Assert.AreEqual(cli, CodexAccountUsage.ResolveCli(cli));

        var start = CodexAccountUsage.CreateStartInfo(cli);
        Assert.AreEqual(cli, start.FileName);
        CollectionAssert.AreEqual(new[] { "app-server" }, start.ArgumentList.ToArray());
        Assert.IsTrue(!start.UseShellExecute && start.CreateNoWindow);
        Assert.AreEqual(Environment.GetEnvironmentVariable("CODEX_HOME"), start.Environment.TryGetValue("CODEX_HOME", out var inherited) ? inherited : null,
            "Without a folder of its own, the CLI keeps the one it inherits.");
        var work = Path.Combine(folder.Path, "codex-work");
        Assert.AreEqual(work, CodexAccountUsage.CreateStartInfo(cli, work).Environment["CODEX_HOME"]);
        // The standalone app-server of a Codex release, which the Codex CLI provider runs, is the server itself.
        var standalone = Path.Combine(folder.Path, OperatingSystem.IsWindows() ? "codex-app-server.exe" : "codex-app-server");
        Assert.IsEmpty(CodexAccountUsage.CreateStartInfo(standalone, work).ArgumentList);
        if (OperatingSystem.IsWindows())
        {
            // A script that a package manager installs runs through the command interpreter.
            var script = CodexAccountUsage.CreateStartInfo(@"C:\Program Files\npm\codex.CMD");
            StringAssert.EndsWith(script.FileName, "cmd.exe", StringComparison.OrdinalIgnoreCase);
            Assert.AreEqual("/d /s /c \"\"C:\\Program Files\\npm\\codex.CMD\" app-server\"", script.Arguments);
        }
    }

    [TestMethod]
    public void ClaudeCode_ReadsTheWindowsOfThePlanFromTheAnswerOfTheCli()
    {
        using var document = JsonDocument.Parse("""
            { "subscription_type": "max", "rate_limits_available": true,
              "rate_limits": {
                "five_hour": { "utilization": 5, "resets_at": "2026-10-08T11:00:00.048777+00:00", "limit_dollars": null },
                "seven_day": { "utilization": 52.4, "resets_at": "2026-10-12T05:00:00+00:00" },
                "seven_day_opus": null, "seven_day_sonnet": { "utilization": 12, "resets_at": "2026-10-12T05:00:00+00:00" },
                "tangelo": null,
                "model_scoped": [ { "display_name": "Sonnet", "utilization": 12, "resets_at": "2026-10-12T05:00:00+00:00" },
                                  { "display_name": "Fable", "utilization": 0, "resets_at": "2026-10-12T05:00:00+00:00" } ],
                "extra_usage": { "is_enabled": true, "utilization": 30, "monthly_limit": 5000, "used_credits": 1500 } } }
            """);

        var reading = ClaudeCodeAccountUsage.Parse(document.RootElement, Now);

        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, reading.Status);
        Assert.AreEqual("max", reading.Usage!.Plan);
        CollectionAssert.AreEqual(new[] { "five_hour", "seven_day", "seven_day:sonnet", "seven_day:fable", "extra_usage" }, reading.Usage.Limits.Select(static limit => limit.Id).ToArray());
        Assert.AreEqual(5, reading.Usage.Limits[0].UsedPercent);
        Assert.AreEqual(300, reading.Usage.Limits[0].WindowMinutes);
        Assert.AreEqual(new DateTimeOffset(2026, 10, 8, 11, 0, 0, TimeSpan.Zero).AddTicks(487770), reading.Usage.Limits[0].ResetsAt);
        Assert.AreEqual(52.4, reading.Usage.Limits[1].UsedPercent);
        Assert.AreEqual(7 * 24 * 60, reading.Usage.Limits[1].WindowMinutes);
        Assert.AreEqual("Sonnet", reading.Usage.Limits[2].Name, "A model that has a window of its own is listed once.");
        Assert.AreEqual("Fable", reading.Usage.Limits[3].Name);
        Assert.AreEqual(30, reading.Usage.Limits[4].UsedPercent);
        Assert.IsNull(reading.Usage.Limits[4].Used, "An amount whose currency is not said is left out.");

        using var none = JsonDocument.Parse("""{ "subscription_type": null, "rate_limits_available": false, "rate_limits": null }""");
        Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable, ClaudeCodeAccountUsage.Parse(none.RootElement, Now).Status);
        using var empty = JsonDocument.Parse("""{ "subscription_type": "pro", "rate_limits": { "five_hour": { "utilization": null }, "extra_usage": { "is_enabled": false, "utilization": 3 } } }""");
        Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable, ClaudeCodeAccountUsage.Parse(empty.RootElement, Now).Status);
    }

    [TestMethod]
    public void ClaudeCode_ReadsTheLimitOfAModelAndTheUsageCreditsSpent()
    {
        // What Claude Code 2.1.318 answers for a plan without a five-hour window, with a weekly limit of one model and
        // usage credits that have no monthly limit: no share of a limit, only the amount, in cents of its currency.
        using var document = JsonDocument.Parse("""
            { "subscription_type": "max", "rate_limits_available": true,
              "rate_limits": {
                "five_hour": null,
                "seven_day": { "utilization": 37, "resets_at": "2026-11-16T13:59:58.719115+00:00", "limit_dollars": null, "used_dollars": null },
                "seven_day_opus": null, "seven_day_sonnet": null,
                "extra_usage": { "is_enabled": true, "monthly_limit": null, "used_credits": 2099, "utilization": null, "currency": "EUR", "decimal_places": 2,
                                 "disabled_reason": null, "spend_limit_reached": false },
                "limits": [ { "kind": "weekly_all", "group": "weekly", "percent": 37 },
                            { "kind": "weekly_scoped", "group": "weekly", "percent": 66, "scope": { "model": { "id": null, "display_name": "Fable" } } } ],
                "spend": { "used": { "amount_minor": 2099, "currency": "EUR", "exponent": 2 }, "limit": null, "percent": 0, "balance": null },
                "model_scoped": [ { "display_name": "Fable", "utilization": 66, "resets_at": "2026-11-16T13:59:59.719318+00:00" } ] } }
            """);

        var limits = ClaudeCodeAccountUsage.Parse(document.RootElement, Now).Usage!.Limits;

        CollectionAssert.AreEqual(new[] { "seven_day", "seven_day:fable", "extra_usage" }, limits.Select(static limit => limit.Id).ToArray());
        Assert.AreEqual(37, limits[0].UsedPercent);
        Assert.AreEqual("Fable", limits[1].Name);
        Assert.AreEqual(66, limits[1].UsedPercent);
        Assert.AreEqual(7 * 24 * 60, limits[1].WindowMinutes);
        Assert.AreEqual(new AgentSubscriptionLimit("extra_usage", Used: 20.99, Currency: "EUR"), limits[2]);

        // With a monthly limit, the credits are also a share of it; another currency has another minor unit.
        AgentSubscriptionLimit? Credits(string extra)
        {
            using var answer = JsonDocument.Parse($$"""{ "rate_limits": { "seven_day": { "utilization": 1 }, "extra_usage": {{extra}} } }""");
            return ClaudeCodeAccountUsage.Parse(answer.RootElement, Now).Usage!.Limits.SingleOrDefault(static limit => limit.Id == "extra_usage");
        }

        Assert.AreEqual(new AgentSubscriptionLimit("extra_usage", UsedPercent: 30, Used: 15, Total: 50, Currency: "USD"),
            Credits("""{ "is_enabled": true, "monthly_limit": 5000, "used_credits": 1500, "utilization": 30, "currency": "usd" }"""));
        Assert.AreEqual(new AgentSubscriptionLimit("extra_usage", Used: 2099, Currency: "JPY"),
            Credits("""{ "is_enabled": true, "monthly_limit": null, "used_credits": 2099, "utilization": null, "currency": "JPY", "decimal_places": 0 }"""));
        Assert.IsNull(Credits("""{ "is_enabled": true, "monthly_limit": null, "used_credits": 2099, "utilization": null }"""), "Cents of no currency say nothing.");
        Assert.IsNull(Credits("""{ "is_enabled": true, "used_credits": 2099, "currency": "euros" }"""));
        Assert.IsNull(Credits("""{ "is_enabled": false, "used_credits": 2099, "currency": "EUR" }"""), "Credits that are turned off are not a limit of the account.");
    }

    // An app server that answers from literal lines, with a notification before each answer.
    private sealed class AppServer
    {
        private readonly Queue<string> _lines = new();

        public required string Account { get; init; }
        public required string? Limits { get; init; }
        public List<string> Sent { get; } = [];
        public List<string?> Methods => Sent.Select(static line => JsonDocument.Parse(line).RootElement.GetProperty("method").GetString()).ToList();

        public ValueTask Send(string line, CancellationToken cancellationToken)
        {
            Sent.Add(line);
            using var document = JsonDocument.Parse(line);
            _lines.Enqueue("""{"method":"account/updated","params":{}}""");
            switch (document.RootElement.GetProperty("method").GetString())
            {
                case "initialize": _lines.Enqueue("""{"id":1,"result":{"userAgent":"codex"}}"""); break;
                case "account/read": _lines.Enqueue("not json"); _lines.Enqueue(Account); break;
                case "account/rateLimits/read" when Limits is not null: _lines.Enqueue(Limits); break;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> Receive(CancellationToken cancellationToken) => ValueTask.FromResult(_lines.TryDequeue(out var line) ? line : null);
    }

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = status;
        public string Body { get; set; } = body;
        public List<(string Uri, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
        }
    }

    [TestMethod]
    public void Antigravity_ReadsTheWindowsOfEachGroupOfModels()
    {
        // What `agy usage --output-format json` writes (1.6.1), as `agy --print /usage --output-format json` did (1.5.14).
        var reading = AntigravityAccountUsage.Parse("""
            {"conversation_id":"","status":"SUCCESS","response":"Gemini Models\tWeekly Limit Remaining\t97%\t2026-11-28T18:21:12Z\n","duration_seconds":0,"num_turns":0,
             "command":{"name":"usage","data":{"description":"Within each group, models share a weekly limit and a 5-hour limit.","groups":[
               {"name":"Gemini Models","description":"Models within this group: Gemini 4 Carbon","buckets":[
                 {"id":"gemini-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.9726318717002869,"reset_time":"2026-11-28T18:21:12Z"},
                 {"id":"gemini-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":0.9205273389816284,"reset_time":"2026-11-21T23:21:12Z"}]},
               {"name":"Claude and GPT models","buckets":[
                 {"id":"3p-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"},
                 {"id":"3p-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"},
                 {"id":"3p-new","name":"Something new","window":"monthly","remaining_fraction":0.5},
                 {"id":"3p-broken","window":"5h"}]}]}}}
            """, string.Empty, Now)!;

        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, reading.Status);
        var usage = reading.Usage!;
        Assert.IsNull(usage.Plan, "The CLI does not name the plan with its usage.");
        Assert.AreEqual(Now, usage.ObservedAt);
        // The shorter window first in each group, as the other providers give theirs.
        CollectionAssert.AreEqual(new[] { "gemini-5h", "gemini-weekly", "3p-5h", "3p-weekly", "3p-new" }, usage.Limits.Select(static limit => limit.Id).ToArray());
        var fiveHours = usage.Limits[0];
        Assert.AreEqual("Gemini Models", fiveHours.Name);
        Assert.AreEqual(7.947, fiveHours.UsedPercent!.Value, 0.001);
        Assert.AreEqual(300, fiveHours.WindowMinutes);
        Assert.AreEqual(new DateTimeOffset(2026, 11, 21, 23, 21, 12, TimeSpan.Zero), fiveHours.ResetsAt);
        Assert.AreEqual(7 * 24 * 60, usage.Limits[1].WindowMinutes);
        Assert.AreEqual(2.737, usage.Limits[1].UsedPercent!.Value, 0.001);
        // A window nothing was used of has not started: it has no end yet.
        Assert.AreEqual(0, usage.Limits[2].UsedPercent);
        Assert.IsNull(usage.Limits[2].ResetsAt);
        Assert.AreEqual("Claude and GPT models", usage.Limits[3].Name);
        Assert.IsNull(usage.Limits[4].WindowMinutes, "A window CodeAlta does not know is a limit without a length.");
    }

    [TestMethod]
    public void Antigravity_SaysWhenItIsSignedOut_HasNoLimits_OrDidNotAnswerItsUsage()
    {
        Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut,
            AntigravityAccountUsage.Parse(string.Empty, "Error: Please sign in to view your usage. Launch the CLI without arguments to sign in.", Now)!.Status);
        Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut,
            AntigravityAccountUsage.Parse("""{"status":"ERROR","response":"Please sign in to continue."}""", string.Empty, Now)!.Status);
        Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut,
            AntigravityAccountUsage.Parse(string.Empty, "Authentication required. Please visit the URL to log in:", Now)!.Status);
        // An API key has no plan: the answer has no group.
        Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable,
            AntigravityAccountUsage.Parse("""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}}}""", string.Empty, Now)!.Status);
        // A CLI too old to know the command answers it as a prompt, as a model would, or not in JSON.
        Assert.IsNull(AntigravityAccountUsage.Parse("""{"status":"SUCCESS","response":"I do not know /usage."}""", string.Empty, Now));
        Assert.IsNull(AntigravityAccountUsage.Parse("unknown flag: --output-format", string.Empty, Now));
    }

    [TestMethod]
    public async Task AntigravityUsage_PassesIsolatedProfileAndEnv_AndRejectsUnaddressableFlags()
    {
        using var temp = new TempDirectory();
        var dataDir = Path.Combine(temp.Path, "work-profile");
        var explicitParent = Path.Combine(temp.Path, "explicit-parent");
        var explicitGemini = Path.Combine(explicitParent, ".gemini");

        // Explicit --gemini-dir ending in .gemini resolves to its parent (even when it matches userHome, pinning HOME
        // against provider env overrides); non-.gemini or custom --app-data-dir returns unsupported.
        Assert.IsTrue(AntigravityCli.TryResolveUsageProfile(dataDir, ["acp", "--gemini-dir", explicitGemini], temp.Path, out var fromFlag, out var isolatedFlag));
        Assert.AreEqual(explicitParent, fromFlag);
        Assert.IsTrue(isolatedFlag);
        Assert.IsTrue(AntigravityCli.TryResolveUsageProfile(null, ["acp", "--gemini-dir", Path.Combine(temp.Path, ".gemini")], temp.Path, out var defaultHomeFlag, out var defaultHomeIsolated));
        Assert.AreEqual(temp.Path, defaultHomeFlag);
        Assert.IsFalse(defaultHomeIsolated);
        Assert.IsFalse(AntigravityCli.TryResolveUsageProfile(dataDir, ["acp", "--gemini-dir", Path.Combine(temp.Path, "custom-name")], temp.Path, out _, out _));
        Assert.IsFalse(AntigravityCli.TryResolveUsageProfile(dataDir, ["acp", "--app-data-dir", "custom-app"], temp.Path, out _, out _));

        // Real subprocess test: verifies HOME, USERPROFILE, AGY_CLI_FORCE_FILE_TOKEN_STORAGE and custom env reach the CLI.
        var capturePath = Path.Combine(temp.Path, "captured-env.txt");
        var scriptPath = Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "fake-agy.cmd" : "fake-agy.sh");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(scriptPath, $$$$"""
                @echo off
                if not "%AGY_CLI_FORCE_FILE_TOKEN_STORAGE%"=="1" exit /b 9
                if not "%CUSTOM_WORK%"=="yes" exit /b 8
                > "{{{{capturePath}}}}" echo %HOME%^|%USERPROFILE%
                echo {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini","buckets":[{"id":"b1","window":"5h","remaining_fraction":0.75}]}]}}}
                """);
        }
        else
        {
            File.WriteAllText(scriptPath, $$$$"""
                #!/bin/sh
                [ "$AGY_CLI_FORCE_FILE_TOKEN_STORAGE" = "1" ] || exit 9
                [ "$CUSTOM_WORK" = "yes" ] || exit 8
                printf '%s|%s' "$HOME" "$USERPROFILE" > "{{{{capturePath}}}}"
                printf '{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini","buckets":[{"id":"b1","window":"5h","remaining_fraction":0.75}]}]}}}'
                """);
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var reading = await AntigravityAccountUsage.ReadAsync(
            scriptPath,
            dataDir,
            ["acp"],
            new Dictionary<string, string>
            {
                ["CUSTOM_WORK"] = "yes",
                ["HOME"] = Path.Combine(temp.Path, "wrong-home"),
                ["USERPROFILE"] = Path.Combine(temp.Path, "wrong-profile"),
            },
            CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, reading.Status);
        Assert.AreEqual($"{dataDir}|{dataDir}", File.ReadAllText(capturePath).Trim());

        // Unaddressable explicit flag returns NotAvailable without spawning.
        var unsupported = await AntigravityAccountUsage.ReadAsync(scriptPath, dataDir, ["acp", "--app-data-dir", "other"], null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable, unsupported.Status);
    }

    [TestMethod]
    public async Task AntigravityUsage_AsksTheUsageCommand_WhichStartsNoSignIn()
    {
        using var temp = new TempDirectory();

        // A signed-out CLI answers its usage command with an error and exits. Asked as a prompt (`--print /usage`), it
        // starts a sign-in and opens the browser on it (1.6.1): the marker stands for that.
        var markerPath = Path.Combine(temp.Path, "sign-in-started.txt");
        var scriptPath = Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "fake-agy.cmd" : "fake-agy.sh");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(scriptPath, $$$$"""
                @echo off
                if "%~1 %~2 %~3"=="usage --output-format json" goto usage
                > "{{{{markerPath}}}}" echo %*
                exit /b 0
                :usage
                echo Error: Please sign in to view account usage. Launch the CLI without arguments to sign in. 1>&2
                exit /b 1
                """);
        }
        else
        {
            File.WriteAllText(scriptPath, $$$$"""
                #!/bin/sh
                if [ "$*" = "usage --output-format json" ]; then
                  echo "Error: Please sign in to view account usage. Launch the CLI without arguments to sign in." >&2
                  exit 1
                fi
                printf '%s' "$*" > "{{{{markerPath}}}}"
                """);
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var reading = await AntigravityAccountUsage.ReadAsync(scriptPath, CancellationToken.None);

        Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, reading.Status);
        Assert.IsFalse(File.Exists(markerPath), "The CLI was asked for its usage as a prompt, which starts a sign-in when it is signed out.");
    }

    [TestMethod]
    public void TheAntigravityCli_IsKnownByItsExecutableStartedAsAnAcpServer()
    {
        Assert.IsTrue(AntigravityCli.IsAcpServer("C:\\Users\\me\\.alta\\cache\\acp\\agents\\antigravity-acp\\1.5.14\\windows-x86_64\\agy.exe", ["acp"]));
        Assert.IsTrue(AntigravityCli.IsAcpServer("/home/me/.alta/cache/acp/agents/antigravity-acp/1.5.14/linux-x86_64/antigravity", ["acp"]));
        Assert.IsTrue(AntigravityCli.IsAcpServer("agy", ["acp", "--sandbox"]));
        Assert.IsFalse(AntigravityCli.IsAcpServer("agy", ["--print", "hello"]));
        Assert.IsFalse(AntigravityCli.IsAcpServer("C:\\agents\\agy_acp_server.exe", []));
        Assert.IsFalse(AntigravityCli.IsAcpServer("npx", ["--yes", "@github/copilot", "--acp"]));
    }

    [TestMethod]
    public async Task DirectCodexUsage_InstallsPinnedCodexAppServerAutomatically_WhenCodexIsNotOnPath()
    {
        using var temp = new TempDirectory();
        await SaveDirectCodexCredentialAsync(temp.Path, "codex", "someone@example.test");
        var archive = CreatePinnedCodexArchive(CodexPinnedRelease.Version, "test-target");
        var package = new CodexAppServerPackage("test-target", archive.Length, Convert.ToHexStringLower(SHA256.HashData(archive)));
        var handler = new FakePackageHandler(archive);
        using var installer = new CodexAppServerInstaller(ConfiguredProviderUsage.GetCodexCliCacheRoot(temp.Path), handler, package);
        using var reader = new ConfiguredProviderUsageReader(temp.Path, installer, static () => null);
        using var http = new HttpClient(new FakePackageHandler([]));

        var definition = new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex", CodexHome = "~/codex-work" };
        Assert.IsTrue(reader.MayInstallTool(definition), "Before installation, direct Codex without PATH CLI needs a download.");

        var calls = new List<(string? Account, string? Home, string? Command)>();
        var expectedUsage = new AgentSubscriptionUsageReading(
            AgentSubscriptionUsageReading.Ok,
            new AgentSubscriptionUsage("pro", [new AgentSubscriptionLimit("codex:primary", UsedPercent: 12, WindowMinutes: 300)], Now));

        var first = await ConfiguredProviderUsage.ReadAsync(
            definition,
            temp.Path,
            http,
            secretIssued: null,
            boundSecrets: null,
            installer,
            resolveCodexCliOnPath: static () => null,
            readCodexUsage: (account, home, _, command) =>
            {
                calls.Add((account, home, command));
                return Task.FromResult(expectedUsage);
            },
            CancellationToken.None);

        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, first.Status);
        Assert.AreEqual(1, handler.Requests, "The pinned Codex app-server is downloaded automatically on first use.");
        Assert.IsNotNull(installer.Installed);
        Assert.IsFalse(reader.MayInstallTool(definition), "Once installed in the shared cache, no further download is needed.");
        Assert.HasCount(1, calls);
        Assert.AreEqual(("someone@example.test", "~/codex-work", installer.Installed!.Executable), calls[0]);

        // A second read reuses the cached pinned installation without downloading again.
        var second = await ConfiguredProviderUsage.ReadAsync(
            definition,
            temp.Path,
            http,
            secretIssued: null,
            boundSecrets: null,
            installer,
            resolveCodexCliOnPath: static () => null,
            readCodexUsage: (account, home, _, command) =>
            {
                calls.Add((account, home, command));
                return Task.FromResult(expectedUsage);
            },
            CancellationToken.None);

        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, second.Status);
        Assert.AreEqual(1, handler.Requests);
        Assert.HasCount(2, calls);
        Assert.AreEqual(installer.Installed.Executable, calls[1].Command);
    }

    [TestMethod]
    public async Task DirectCodexUsage_UsesCodexOnPath_WithoutDownloadingPinnedPackage()
    {
        using var temp = new TempDirectory();
        await SaveDirectCodexCredentialAsync(temp.Path, "codex", "someone@example.test");
        var archive = CreatePinnedCodexArchive(CodexPinnedRelease.Version, "test-target");
        var package = new CodexAppServerPackage("test-target", archive.Length, Convert.ToHexStringLower(SHA256.HashData(archive)));
        var handler = new FakePackageHandler(archive);
        using var installer = new CodexAppServerInstaller(ConfiguredProviderUsage.GetCodexCliCacheRoot(temp.Path), handler, package);
        var pathCli = Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "codex.exe" : "codex");
        using var reader = new ConfiguredProviderUsageReader(temp.Path, installer, () => pathCli);
        using var http = new HttpClient(new FakePackageHandler([]));

        var definition = new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex" };
        Assert.IsFalse(reader.MayInstallTool(definition), "When codex is on PATH, no pinned download is needed.");

        string? invokedCommand = null;
        var reading = await ConfiguredProviderUsage.ReadAsync(
            definition,
            temp.Path,
            http,
            secretIssued: null,
            boundSecrets: null,
            installer,
            resolveCodexCliOnPath: () => pathCli,
            readCodexUsage: (_, _, _, command) =>
            {
                invokedCommand = command;
                return Task.FromResult(AgentSubscriptionUsageReading.ToolNotSignedIn);
            },
            CancellationToken.None);

        Assert.AreEqual(AgentSubscriptionUsageReading.ToolSignedOut, reading.Status);
        Assert.AreEqual(pathCli, invokedCommand);
        Assert.AreEqual(0, handler.Requests, "A user-installed codex on PATH avoids downloading the pinned package.");
    }

    [TestMethod]
    public async Task DirectCodexUsage_HandlesUnsupportedPlatformOfflineAndSignedOutWithoutSpuriousDownloads()
    {
        using var temp = new TempDirectory();
        var archive = CreatePinnedCodexArchive(CodexPinnedRelease.Version, "test-target");
        var package = new CodexAppServerPackage("test-target", archive.Length, Convert.ToHexStringLower(SHA256.HashData(archive)));
        var offlineHandler = new FakePackageHandler(archive) { Offline = true };
        using var offlineInstaller = new CodexAppServerInstaller(ConfiguredProviderUsage.GetCodexCliCacheRoot(temp.Path), offlineHandler, package);
        using var unsupportedInstaller = new CodexAppServerInstaller(ConfiguredProviderUsage.GetCodexCliCacheRoot(temp.Path), offlineHandler, package: null);
        using var http = new HttpClient(new FakePackageHandler([]));
        var definition = new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex" };

        // Signed out: never downloads.
        var signedOut = await ConfiguredProviderUsage.ReadAsync(
            definition, temp.Path, http, null, null, offlineInstaller, static () => null, null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, signedOut.Status);
        Assert.AreEqual(0, offlineHandler.Requests);

        await SaveDirectCodexCredentialAsync(temp.Path, "codex", "someone@example.test");

        // Fresh direct Codex without PATH CLI, without explicit codex_home, and without configured codex-cli providers
        // returns ToolMissing immediately instead of silently downloading the ~160 MB pinned package into an unsigned-in home.
        var fresh = await ConfiguredProviderUsage.ReadAsync(
            definition, temp.Path, http, null, null, offlineInstaller, static () => null, null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.ToolMissing, fresh.Status);
        Assert.AreEqual(0, offlineHandler.Requests);

        var explicitHomeDefinition = new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex", CodexHome = "~/codex-work" };

        // Unsupported platform without PATH CLI reports ToolMissing even with explicit codex_home.
        var unsupported = await ConfiguredProviderUsage.ReadAsync(
            explicitHomeDefinition, temp.Path, http, null, null, unsupportedInstaller, static () => null, null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.ToolMissing, unsupported.Status);

        // Network failure during automatic install surfaces as InvalidOperationException rather than ToolMissing.
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            ConfiguredProviderUsage.ReadAsync(
                explicitHomeDefinition, temp.Path, http, null, null, offlineInstaller, static () => null, null, CancellationToken.None));
        Assert.IsInstanceOfType<CodexInstallException>(error.InnerException);
    }

    [TestMethod]
    public async Task DirectCodexUsage_MatchesConfiguredCodexCliProvidersAutomatically_AndHonorsExplicitPairing()
    {
        using var temp = new TempDirectory();
        await SaveDirectCodexCredentialAsync(temp.Path, "codex", "personal@example.test");
        await SaveDirectCodexCredentialAsync(temp.Path, "codex-business", "work@example.test");
        await SaveDirectCodexCredentialAsync(temp.Path, "codex-alt", "work@example.test");

        var archive = CreatePinnedCodexArchive(CodexPinnedRelease.Version, "test-target");
        var package = new CodexAppServerPackage("test-target", archive.Length, Convert.ToHexStringLower(SHA256.HashData(archive)));
        var handler = new FakePackageHandler(archive);
        using var installer = new CodexAppServerInstaller(ConfiguredProviderUsage.GetCodexCliCacheRoot(temp.Path), handler, package);
        using var http = new HttpClient(new FakePackageHandler([]));

        var personalCliHome = CodexAppServerHome.GetDefault(temp.Path, "codex-cli");
        var businessCliHome = CodexAppServerHome.GetDefault(temp.Path, "codex-cli-business");
        Directory.CreateDirectory(personalCliHome);
        Directory.CreateDirectory(businessCliHome);

        CodeAltaProviderDocument[] cliProviders =
        [
            new() { ProviderKey = "codex-cli", ProviderType = "codex-cli", Enabled = true },
            new() { ProviderKey = "codex-cli-business", ProviderType = "codex-cli", Enabled = true },
            new() { ProviderKey = "codex-cli-uninitialized", ProviderType = "codex-cli", Enabled = true },
        ];

        var probed = new List<(string? Account, string? Home)>();
        Task<AgentSubscriptionUsageReading> ReadFake(string? account, string? home, CancellationToken _, string? command)
        {
            probed.Add((account, home));
            if (string.Equals(home, personalCliHome, StringComparison.OrdinalIgnoreCase) && account == "personal@example.test")
            {
                return Task.FromResult(new AgentSubscriptionUsageReading(
                    AgentSubscriptionUsageReading.Ok,
                    new AgentSubscriptionUsage("plus", [new AgentSubscriptionLimit("codex:primary", UsedPercent: 10, WindowMinutes: 300)], Now)));
            }

            if (string.Equals(home, businessCliHome, StringComparison.OrdinalIgnoreCase) && account == "work@example.test")
            {
                return Task.FromResult(new AgentSubscriptionUsageReading(
                    AgentSubscriptionUsageReading.Ok,
                    new AgentSubscriptionUsage("business", [new AgentSubscriptionLimit("codex:primary", UsedPercent: 25, WindowMinutes: 300)], Now)));
            }

            return Task.FromResult(AgentSubscriptionUsageReading.ToolNotSignedIn);
        }

        // Suffix affinity pairs codex -> codex-cli and codex-business -> codex-cli-business on the first probe.
        var personal = await ConfiguredProviderUsage.ReadWithSourceAsync(
            new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex" },
            temp.Path, http, null, null, cliProviders, installer, static () => null, ReadFake, directoryExists: null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, personal.Reading.Status);
        Assert.AreEqual("codex-cli", personal.SourceProviderKey);
        Assert.HasCount(1, probed);

        probed.Clear();
        var business = await ConfiguredProviderUsage.ReadWithSourceAsync(
            new CodeAltaProviderDocument { ProviderKey = "codex-business", ProviderType = "codex" },
            temp.Path, http, null, null, cliProviders, installer, static () => null, ReadFake, directoryExists: null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, business.Reading.Status);
        Assert.AreEqual("codex-cli-business", business.SourceProviderKey);
        Assert.HasCount(1, probed);

        // A differently named direct provider falls through existing codex-cli homes and matches by account e-mail,
        // skipping codex-cli-uninitialized whose folder does not exist.
        probed.Clear();
        var alt = await ConfiguredProviderUsage.ReadWithSourceAsync(
            new CodeAltaProviderDocument { ProviderKey = "codex-alt", ProviderType = "codex" },
            temp.Path, http, null, null, cliProviders, installer, static () => null, ReadFake, directoryExists: null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, alt.Reading.Status);
        Assert.AreEqual("codex-cli-business", alt.SourceProviderKey);
        Assert.IsFalse(probed.Any(item => item.Home?.Contains("codex-cli-uninitialized", StringComparison.Ordinal) == true));

        // Explicit pairing queries ONLY the linked codex-cli provider (even when another would match).
        probed.Clear();
        var mismatchedExplicit = await ConfiguredProviderUsage.ReadWithSourceAsync(
            new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex", CodexCliProvider = "codex-cli-business" },
            temp.Path, http, null, null, cliProviders, installer, static () => null, ReadFake, directoryExists: null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.ToolSignedOut, mismatchedExplicit.Reading.Status);
        Assert.AreEqual("codex-cli-business", mismatchedExplicit.SourceProviderKey);
        Assert.HasCount(1, probed);
        Assert.AreEqual(businessCliHome, probed[0].Home);

        // An explicit pairing to a removed provider falls back to automatic matching instead of breaking usage.
        probed.Clear();
        var removedExplicit = await ConfiguredProviderUsage.ReadWithSourceAsync(
            new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex", CodexCliProvider = "codex-cli-deleted" },
            temp.Path, http, null, null, cliProviders, installer, static () => null, ReadFake, directoryExists: null, CancellationToken.None);
        Assert.AreEqual(AgentSubscriptionUsageReading.Ok, removedExplicit.Reading.Status);
        Assert.AreEqual("codex-cli", removedExplicit.SourceProviderKey);
    }

    private static ValueTask SaveDirectCodexCredentialAsync(string stateRoot, string providerKey, string email)
        => new FileOpenAICodexSubscriptionCredentialStore(stateRoot).SaveAsync(
            providerKey,
            new OpenAICodexSubscriptionCredential
            {
                ClientId = "app_test_client",
                Subject = "user-1",
                Email = email,
                AccessToken = "access-token",
            },
            CancellationToken.None);

    private static byte[] CreatePinnedCodexArchive(string version, string target)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            void Add(string name, string content, UnixFileMode mode)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                    Mode = mode,
                };
                tar.WriteEntry(entry);
            }

            const UnixFileMode executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            Add("bin/codex-app-server", "#!/bin/sh\necho codex\n", executable);
            Add("codex-path/rg", "#!/bin/sh\n", executable);
            Add("codex-package.json", $$"""{"layoutVersion":1,"version":"{{version}}","target":"{{target}}","variant":"codex-app-server","entrypoint":"bin/codex-app-server","resourcesDir":"codex-resources","pathDir":"codex-path"}""",
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return stream.ToArray();
    }

    private sealed class FakePackageHandler(byte[] archive) : HttpMessageHandler
    {
        private int _requests;

        public bool Offline { get; init; }

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            if (Offline)
            {
                throw new HttpRequestException("No route to host.");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) });
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory() => Directory.CreateDirectory(Path);

        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CodeAlta-usage-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }
}
