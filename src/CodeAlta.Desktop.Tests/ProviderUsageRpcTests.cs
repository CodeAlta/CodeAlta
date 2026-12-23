using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Mcp;
using CodeAlta.Desktop.Rpc;
using CodeAlta.LiveTool;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Tests;

/// <summary>Literal reading callbacks only: no network, no CLI and no stored credential.</summary>
[TestClass]
public sealed class ProviderUsageRpcTests
{
    private const string Epoch = "epoch-1";
    private static readonly DateTimeOffset Start = new(2026, 10, 8, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = new(2026, 10, 8, 11, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task AProviderServiceCapturedAtPluginStartupFollowsTheHost()
    {
        IPluginProviderService? attached = null;
        var plugins = new DesktopPluginServices(NoopPluginServices.Create().Alta, new DesktopPluginUi(), providers: () => attached);
        var providers = plugins.Providers;
        Assert.IsEmpty(providers.List());

        using var service = new Fake().Service();
        attached = service;
        Assert.HasCount(3, providers.List());
        Assert.AreEqual("pro", (await providers.ReadUsageAsync("codex")).Plan);

        attached = null;
        Assert.AreEqual("unavailable", (await providers.ReadUsageAsync("codex")).Status);
    }

    [TestMethod]
    public async Task AnUnmeteredPluginProviderIsNotAnUnknownProvider()
    {
        var root = Directory.CreateTempSubdirectory("codealta-provider-usage-");
        try
        {
            var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = root.FullName });
            store.SaveGlobalExternalProvider("agent", "acp", new Dictionary<string, object?> { ["command"] = "other-agent" });
            using var service = new ProviderUsageService(store, root.FullName, Epoch);
            var usage = await service.ReadUsageAsync("agent");
            Assert.AreEqual("ok", usage.Status);
            Assert.IsFalse(usage.Supported);
            Assert.AreEqual("unknown_provider", (await service.ReadUsageAsync("missing")).Status);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task APluginReadDoesNotReuseUsageOfAPreviousProviderType()
    {
        var provider = new CodeAltaProviderDocument { ProviderKey = "work", ProviderType = "codex" };
        var fake = new Fake { Load = () => [provider] };
        using var service = fake.Service();
        Assert.AreEqual("pro", (await service.ReadAsync(new(Epoch, "work", false), default)).Plan);

        provider.ProviderType = "claude-code";
        fake.Read = static (_, _) => Task.FromResult(AgentSubscriptionUsageReading.NotSignedIn);
        Assert.AreEqual("signed_out", (await service.ReadUsageAsync("work")).Status);
    }

    [TestMethod]
    public async Task AFailedCliCheckDoesNotHideTheOtherUsageRecords()
    {
        var fake = new Fake { MayInstallTool = static definition => definition.ProviderType == "codex" ? throw new InvalidOperationException("private path") : false };
        using var service = fake.Service();
        var services = new AltaServiceCollection().Add<IPluginProviderService>(service);
        var commands = new AltaCommandDispatcher(new AltaCommandRegistry(), services);

        var result = await commands.InvokeAsync(["provider", "usage"]);
        var readings = Records(result.Transcript, "alta.provider.usage");
        Assert.HasCount(3, readings);
        Assert.AreEqual("failed", readings[0].GetProperty("status").GetString());
        Assert.AreEqual("pro", readings[1].GetProperty("plan").GetString());
        Assert.IsFalse(result.Transcript.Contains("private path", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task FavoritesAndSubscriptionReadingsAreSharedBySettingsPluginsAndMcp()
    {
        var fake = new Fake();
        using var service = fake.Service();
        var plugins = new DesktopPluginServices(NoopPluginServices.Create().Alta, new DesktopPluginUi(), providers: () => service);
        var services = new AltaServiceCollection().Add(plugins.Providers).Add(service.RegisteredProviders());
        var commands = new AltaCommandDispatcher(new AltaCommandRegistry(), services);
        var alta = DesktopMcpTools.Alta(commands, null);
        var arguments = JsonSerializer.SerializeToElement(new { args = new[] { "provider", "usage", "--favorites" } });
        var waiting = await alta.CallAsync(arguments, default);
        Assert.IsTrue(waiting.IsError);
        StringAssert.Contains(waiting.Text, "provider.favoritesUnavailable");
        Assert.IsTrue(plugins.Providers.List().All(item => item.Favorite is null));

        Assert.IsTrue((await service.ReportFavoritesAsync(new(Epoch, ["CODEX", "local"]), default)).Accepted);
        Assert.IsFalse((await service.ReportFavoritesAsync(new("old", []), default)).Accepted);
        var listed = await commands.InvokeAsync(["provider", "list", "--detailed"]);
        var items = Records(listed.Transcript, "alta.provider.item");
        Assert.HasCount(3, items);
        Assert.IsTrue(items[0].GetProperty("favorite").GetBoolean());
        Assert.IsFalse(items[1].GetProperty("favorite").GetBoolean());
        Assert.AreEqual(0, fake.Reads);

        var response = await alta.CallAsync(arguments, default);
        Assert.IsFalse(response.IsError, response.Text);
        var readings = Records(response.Text, "alta.provider.usage");
        Assert.HasCount(2, readings);
        Assert.AreEqual("codex", readings[0].GetProperty("providerKey").GetString());
        Assert.IsTrue(readings[0].GetProperty("favorite").GetBoolean());
        Assert.AreEqual("pro", readings[0].GetProperty("plan").GetString());
        Assert.AreEqual(Start, readings[0].GetProperty("observedAt").GetDateTimeOffset());
        var limit = readings[0].GetProperty("limits")[0];
        Assert.AreEqual(12, limit.GetProperty("usedPercent").GetInt32());
        Assert.AreEqual(Reset, limit.GetProperty("resetsAt").GetDateTimeOffset());
        Assert.AreEqual("local", readings[1].GetProperty("providerKey").GetString());
        Assert.IsFalse(readings[1].GetProperty("supported").GetBoolean());
        Assert.AreSame(await service.ReadAsync(new(Epoch, "codex", false), default), await plugins.Providers.ReadUsageAsync("codex"));
        Assert.AreEqual(1, fake.Reads);

        await service.ReportFavoritesAsync(new(Epoch, []), default);
        Assert.IsTrue(plugins.Providers.List().All(item => item.Favorite == false));
        var empty = await alta.CallAsync(arguments, default);
        Assert.IsFalse(empty.IsError, empty.Text);
        Assert.IsEmpty(Records(empty.Text, "alta.provider.usage"));
        fake.Now = Start.AddSeconds(10);
        fake.Read = static (_, _) => throw new IOException("private path");
        var refreshed = await commands.InvokeAsync(["provider", "usage", "--provider", "CODEX", "--refresh"]);
        Assert.AreEqual("failed", Records(refreshed.Transcript, "alta.provider.usage").Single().GetProperty("status").GetString());
        Assert.IsFalse(refreshed.Transcript.Contains("private path", StringComparison.Ordinal));
        Assert.AreEqual(2, fake.Reads);
        var unknown = await commands.InvokeAsync(["provider", "usage", "unknown"]);
        StringAssert.Contains(unknown.Transcript, "provider.notFound");
    }

    private static JsonElement[] Records(string transcript, string type)
        => transcript.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(record => record.GetProperty("type").GetString() == type).ToArray();

    [TestMethod]
    public async Task WithoutAnOwnedHost_NothingIsRead_AndARequestMustNameTheHostAndAProvider()
    {
        using var unavailable = new ProviderUsageService();
        Assert.AreEqual("unavailable", (await unavailable.ReadAsync(new(Epoch, "codex", false), default)).Status);

        var fake = new Fake();
        using var service = fake.Service();
        Assert.AreEqual("stale_epoch", (await service.ReadAsync(new("another", "codex", false), default)).Status);
        Assert.AreEqual("stale_epoch", (await service.ReadAsync(new(null, "codex", false), default)).Status);
        Assert.AreEqual("invalid", (await service.ReadAsync(new(Epoch, "bad key", false), default)).Status);
        Assert.AreEqual("invalid", (await service.ReadAsync(new(Epoch, null, false), default)).Status);
        Assert.AreEqual("unknown_provider", (await service.ReadAsync(new(Epoch, "missing", false), default)).Status);

        var local = await service.ReadAsync(new(Epoch, "local", false), default);
        Assert.AreEqual("ok", local.Status);
        Assert.IsFalse(local.Supported, "An API-key provider is no subscription.");
        Assert.AreEqual(0, fake.Reads, "A refused request asks no provider.");

        fake.Load = static () => throw new InvalidDataException("secret");
        Assert.AreEqual("config_invalid", (await service.ReadAsync(new(Epoch, "codex", false), default)).Status);
        fake.Load = static () => throw new IOException("C:\\secret\\path");
        Assert.AreEqual("read_failed", (await service.ReadAsync(new(Epoch, "codex", false), default)).Status);
    }

    [TestMethod]
    public async Task Read_ProjectsThePlanAndTheLimitsInWholeNumbers()
    {
        var fake = new Fake
        {
            Read = static (_, _) => Task.FromResult(new AgentSubscriptionUsageReading(AgentSubscriptionUsageReading.Ok, new AgentSubscriptionUsage("max",
            [
                new AgentSubscriptionLimit("five_hour", UsedPercent: 5.6, ResetsAt: Reset, WindowMinutes: 300),
                new AgentSubscriptionLimit("premium_interactions", UsedPercent: 23.4, ResetsAt: Reset, Used: 4678, Total: 20000, Unit: "credits"),
                new AgentSubscriptionLimit("seven_day:opus", "Opus", UsedPercent: 140, WindowMinutes: 10080),
                new AgentSubscriptionLimit("chat", Unlimited: true),
                new AgentSubscriptionLimit("credits", Unit: "credits", Remaining: 62500.4),
                new AgentSubscriptionLimit("named\u0007badly", "ok"),
                new AgentSubscriptionLimit("odd", new string('n', 200), UsedPercent: double.NaN, WindowMinutes: -5, Used: -1, Currency: "euros"),
                new AgentSubscriptionLimit("extra_usage", Used: 20.99, Total: 50.0004, Remaining: 29.01, Currency: "eur"),
                new AgentSubscriptionLimit("midpoint_usage", Used: 0.0005, Total: 0.0015, Remaining: 0.0025, Currency: "usd"),
            ], Start))),
        };
        using var service = fake.Service();

        var response = await service.ReadAsync(new(Epoch, " Claude ", false), default);

        Assert.AreEqual("ok", response.Status);
        Assert.AreEqual("claude", response.Key);
        Assert.IsTrue(response.Supported);
        Assert.AreEqual("max", response.Plan);
        Assert.AreEqual(Start, response.ObservedAt);
        Assert.AreEqual(new ProviderUsageLimit("five_hour", null, 6, Reset, 300, null, null, null, false, null), response.Limits[0]);
        Assert.AreEqual(new ProviderUsageLimit("premium_interactions", null, 23, Reset, null, 4678, 20000, "credits", false, null), response.Limits[1]);
        Assert.AreEqual(140, response.Limits[2].UsedPercent, "A limit that is passed says by how much.");
        Assert.AreEqual("Opus", response.Limits[2].Name);
        Assert.IsTrue(response.Limits[3].Unlimited);
        Assert.AreEqual(62500, response.Limits[4].Remaining);
        // A name that is not plain short text is left out; so are the figures that are not ones.
        Assert.AreEqual(new ProviderUsageLimit("odd", null, null, null, null, null, null, null, false, null), response.Limits[5]);
        // An amount of money keeps its cents, and names its currency by its code.
        Assert.AreEqual(new ProviderUsageLimit("extra_usage", null, null, null, null, 20.99m, 50m, null, false, 29.01m, "EUR"), response.Limits[6]);
        // Currency midpoint rounding stays banker's rounding (ToEven) on .NET 11 without binary64 bias.
        Assert.AreEqual(new ProviderUsageLimit("midpoint_usage", null, null, null, null, 0m, 0.002m, null, false, 0.002m, "USD"), response.Limits[7]);
        Assert.HasCount(8, response.Limits);
    }

    [TestMethod]
    public async Task Read_SaysWhyThereIsNoUsage_ByCodeOnly()
    {
        var fake = new Fake { Read = static (_, _) => Task.FromResult(AgentSubscriptionUsageReading.NotSignedIn) };
        using var service = fake.Service();
        var signedOut = await service.ReadAsync(new(Epoch, "codex", false), default);
        Assert.AreEqual("signed_out", signedOut.Status);
        Assert.IsTrue(signedOut.Supported);
        Assert.IsEmpty(signedOut.Limits);

        fake.Read = static (_, _) => Task.FromResult(AgentSubscriptionUsageReading.NotAvailable);
        Assert.AreEqual("not_available", (await service.ReadAsync(new(Epoch, "copilot", false), default)).Status);

        // Codex and Claude Code are asked through their own program: the answer names the one that is missing.
        var tools = new Fake { Read = static (definition, _) => Task.FromResult(definition.ProviderType == "codex" ? AgentSubscriptionUsageReading.NoTool : AgentSubscriptionUsageReading.ToolNotSignedIn) };
        using var asked = tools.Service();
        var missing = await asked.ReadAsync(new(Epoch, "codex", false), default);
        Assert.AreEqual(("tool_missing", "Codex CLI"), (missing.Status, missing.Tool));
        var other = await asked.ReadAsync(new(Epoch, "claude", false), default);
        Assert.AreEqual(("tool_signed_out", "Claude Code"), (other.Status, other.Tool));
        Assert.AreEqual(("not_available", null), ((await asked.ReadAsync(new(Epoch, "copilot", false), default)).Status, (await asked.ReadAsync(new(Epoch, "copilot", false), default)).Tool),
            "A provider that is asked over the network has no tool to name.");
        fake.Read = static (_, _) => Task.FromResult(new AgentSubscriptionUsageReading(AgentSubscriptionUsageReading.Ok, new AgentSubscriptionUsage("pro", [], Start)));
        Assert.AreEqual("not_available", (await service.ReadAsync(new(Epoch, "claude", false), default)).Status, "A plan without a limit has no usage to show.");

        var failing = new Fake { Read = static (_, _) => Task.FromException<AgentSubscriptionUsageReading>(new HttpRequestException("https://secret.example.test/path")) };
        using var failed = failing.Service();
        var response = await failed.ReadAsync(new(Epoch, "codex", false), default);
        Assert.AreEqual("failed", response.Status);
        Assert.IsFalse(response.ToString().Contains("secret", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AnAnswerIsKeptForAMinute_AndARefreshAsksAgain()
    {
        var fake = new Fake();
        using var service = fake.Service();

        var first = await service.ReadAsync(new(Epoch, "codex", false), default);
        fake.Now = Start.AddSeconds(30);
        Assert.AreSame(first, await service.ReadAsync(new(Epoch, "codex", false), default));
        Assert.AreEqual(1, fake.Reads, "A window that is opened again does not ask the provider again.");

        // Each provider has its own answer.
        await service.ReadAsync(new(Epoch, "copilot", false), default);
        Assert.AreEqual(2, fake.Reads);

        Assert.AreNotSame(first, await service.ReadAsync(new(Epoch, "codex", true), default));
        Assert.AreEqual(3, fake.Reads, "A refresh asks the provider.");
        fake.Now = Start.AddSeconds(32);
        await service.ReadAsync(new(Epoch, "codex", true), default);
        Assert.AreEqual(3, fake.Reads, "Refreshes that follow one another within seconds ask once.");

        fake.Now = Start.AddSeconds(32).Add(ProviderUsageService.Freshness);
        await service.ReadAsync(new(Epoch, "codex", false), default);
        Assert.AreEqual(4, fake.Reads);

        // A failure is not kept for the minute: the next look tries again.
        fake.Read = static (_, _) => Task.FromException<AgentSubscriptionUsageReading>(new TimeoutException());
        fake.Now = fake.Now.Add(ProviderUsageService.Freshness);
        Assert.AreEqual("failed", (await service.ReadAsync(new(Epoch, "codex", false), default)).Status);
        fake.Read = Fake.Answer;
        fake.Now = fake.Now.Add(ProviderUsageService.ShortestInterval);
        Assert.AreEqual("ok", (await service.ReadAsync(new(Epoch, "codex", false), default)).Status);
    }

    [TestMethod]
    public async Task ACanceledRequest_IsCanceled_AndKeepsNoAnswer()
    {
        var fake = new Fake { Read = static async (_, token) => { await Task.Delay(Timeout.Infinite, token); return AgentSubscriptionUsageReading.NotAvailable; } };
        using var service = fake.Service();
        using var cancellation = new CancellationTokenSource();
        var reading = service.ReadAsync(new(Epoch, "codex", false), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => reading);

        fake.Read = Fake.Answer;
        Assert.AreEqual("ok", (await service.ReadAsync(new(Epoch, "codex", false), default)).Status);
    }

    [TestMethod]
    public async Task ToolbarMeters_ShareALongerIntervalFromCompletion_EvenAfterAFailure()
    {
        var fake = new Fake();
        fake.Read = (definition, token) =>
        {
            fake.Now = fake.Now.AddSeconds(40);
            return Fake.Answer(definition, token);
        };
        using var service = fake.Service();
        var meter = new ProviderUsageRequest(Epoch, "codex", false) { Passive = true };
        var first = await service.ReadAsync(meter, default);
        fake.Now = fake.Now.AddSeconds(149);
        Assert.AreSame(first, await service.ReadAsync(meter, default), "Changing tabs must not poll the provider again.");
        Assert.AreEqual(1, fake.Reads);

        fake.Now = fake.Now.AddSeconds(1);
        fake.Read = static (_, _) => Task.FromException<AgentSubscriptionUsageReading>(new TimeoutException());
        var failed = await service.ReadAsync(meter, default);
        Assert.AreEqual("failed", failed.Status);
        fake.Now = fake.Now.AddSeconds(90);
        fake.Read = Fake.Answer;
        Assert.AreSame(failed, await service.ReadAsync(meter, default));
        Assert.AreEqual(2, fake.Reads);
        var refreshed = await service.ReadAsync(new(Epoch, "codex", true), default);
        Assert.AreEqual("ok", refreshed.Status, "Manual refresh is independent of the meter interval.");
        Assert.AreSame(refreshed, await service.ReadAsync(meter, default));
        Assert.AreEqual(3, fake.Reads);
    }

    [TestMethod]
    public async Task ToolbarMeter_DoesNotInstallATool_AndUsesTheCacheAfterAnExplicitRead()
    {
        var fake = new Fake { MayInstallTool = static definition => definition.ProviderType == "codex" };
        using var service = fake.Service();
        var meter = new ProviderUsageRequest(Epoch, "codex", false) { Passive = true };
        Assert.AreEqual("unavailable", (await service.ReadAsync(meter, default)).Status);
        Assert.AreEqual(0, fake.Reads);
        var explicitRead = await service.ReadAsync(meter with { Passive = false }, default);
        Assert.AreEqual("ok", explicitRead.Status);
        Assert.AreSame(explicitRead, await service.ReadAsync(meter, default));
        Assert.AreEqual(1, fake.Reads);
    }

    [TestMethod]
    public async Task AReadThatInstallsATool_CachesFromCompletionTime()
    {
        var fake = new Fake
        {
            MayInstallTool = static definition => definition.ProviderType == "codex",
        };
        fake.Read = (definition, token) =>
        {
            // Simulate a 70-second first-time download of the pinned Codex CLI.
            fake.Now = fake.Now.AddSeconds(70);
            return Fake.Answer(definition, token);
        };
        using var service = fake.Service();

        var first = await service.ReadAsync(new(Epoch, "codex", false), default);
        fake.Now = fake.Now.AddSeconds(30);
        var second = await service.ReadAsync(new(Epoch, "codex", false), default);

        Assert.AreEqual("ok", first.Status);
        Assert.AreSame(first, second, "Freshness is measured from when the read completed, not before a slow download started.");
        Assert.AreEqual(1, fake.Reads);
    }

    [TestMethod]
    public async Task ChangingCodexCliProvider_BypassesTheShortCache_AndProjectsSourceProviderKey()
    {
        var paired = (string?)null;
        var reads = 0;
        var operations = new ProviderUsageOperations(
            () => [new() { ProviderKey = "codex", ProviderType = "codex", Enabled = true, CodexCliProvider = paired }],
            static (_, _) => Task.FromResult(AgentSubscriptionUsageReading.ToolNotSignedIn))
        {
            Now = static () => Start,
            ReadWithContext = (definition, _, _) =>
            {
                reads++;
                return Task.FromResult(definition.CodexCliProvider is "codex-cli"
                    ? new CodeAlta.Hosting.ConfiguredProviderUsageResult(
                        new AgentSubscriptionUsageReading(AgentSubscriptionUsageReading.Ok,
                            new AgentSubscriptionUsage("pro", [new AgentSubscriptionLimit("codex:primary", UsedPercent: 18, ResetsAt: Reset, WindowMinutes: 300)], Start)),
                        "codex-cli")
                    : new CodeAlta.Hosting.ConfiguredProviderUsageResult(AgentSubscriptionUsageReading.ToolNotSignedIn));
            },
        };
        using var service = new ProviderUsageService(operations, Epoch);

        var first = await service.ReadAsync(new(Epoch, "codex", false), default);
        Assert.AreEqual(("tool_signed_out", "Codex CLI", (string?)null), (first.Status, first.Tool, first.SourceProviderKey));

        paired = "codex-cli";
        var second = await service.ReadAsync(new(Epoch, "codex", true), default);
        Assert.AreEqual(("ok", "codex-cli"), (second.Status, second.SourceProviderKey));
        Assert.AreEqual(2, reads, "Changing codex_cli_provider invalidates the cached reading immediately.");
    }

    private sealed class Fake
    {
        public static readonly Func<CodeAltaProviderDocument, CancellationToken, Task<AgentSubscriptionUsageReading>> Answer = static (_, _) =>
            Task.FromResult(new AgentSubscriptionUsageReading(AgentSubscriptionUsageReading.Ok,
                new AgentSubscriptionUsage("pro", [new AgentSubscriptionLimit("codex:primary", UsedPercent: 12, ResetsAt: Reset, WindowMinutes: 300)], Start)));

        public Func<IReadOnlyList<CodeAltaProviderDocument>> Load { get; set; } = static () =>
        [
            new() { ProviderKey = "codex", ProviderType = "codex", Enabled = true },
            new() { ProviderKey = "copilot", ProviderType = "copilot", Enabled = true },
            new() { ProviderKey = "claude", ProviderType = "claude-code", Enabled = false },
            new() { ProviderKey = "local", ProviderType = "openai-chat", Enabled = true },
        ];

        public Func<CodeAltaProviderDocument, CancellationToken, Task<AgentSubscriptionUsageReading>> Read { get; set; } = Answer;
        public Func<CodeAltaProviderDocument, bool>? MayInstallTool { get; set; }
        public DateTimeOffset Now { get; set; } = Start;
        public int Reads { get; private set; }

        public ProviderUsageService Service() => new(new ProviderUsageOperations(
            () => Load(),
            (definition, token) => { Reads++; return Read(definition, token); }) { Now = () => Now, MayInstallTool = MayInstallTool }, Epoch)
        {
            RegisteredProviders = static () => [new(new("codex"), "Codex"), new(new("copilot"), "Copilot"), new(new("local"), "Local")],
        };
    }
}
