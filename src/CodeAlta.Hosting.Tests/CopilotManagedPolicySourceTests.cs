using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Catalog;
using Microsoft.Copilot.Rpc;

namespace CodeAlta.Hosting.Tests;

/// <summary>How the managed settings of the Copilot providers become the policy of every session.</summary>
[TestClass]
public sealed class CopilotManagedPolicySourceTests
{
    private const string Platform = "test-platform";

    [TestMethod]
    public async Task PluginSection_ResolvesAndKeepsThePolicyOfTheSdkAccount()
    {
        using var root = new TempRoot();
        var options = new CatalogOptions { GlobalRoot = root.Path };
        File.WriteAllText(options.ConfigPath, """
            [providers.work]
            type = "copilot-sdk"
            auth_source = "github-token-env"
            github_token_env = "TEST_TOKEN"
            env = { TEST_TOKEN = "sdk-test-token" }
            """);
        var store = new CodeAltaConfigStore(options);
        var state = new ManagedPolicyState();
        await using var source = Source(root, state, CopilotManagedPolicySource.ConfiguredProviders(store), installed: true, (_, _, tokens, _) =>
        {
            CollectionAssert.AreEqual(new[] { "sdk-test-token" }, tokens.ToArray());
            return Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([new() { DefaultMode = "assisted" }]);
        });
        Assert.AreEqual("ready", (await source.RefreshAsync(default)).State);
        Assert.AreEqual("work", state.Current.Account);
        var offline = new ManagedPolicyState();
        await using var restored = CopilotManagedPolicySource.StartOffline(offline, root.Path, store);
        Assert.AreEqual("assisted", offline.Current.DefaultPermissionMode);
    }

    [TestMethod]
    [DataRow("copilot", "copilot-sdk")]
    [DataRow("copilot-sdk", "copilot")]
    public async Task Origins_RouteOnlyTheirTokens_AndRefreshIndependently(string workType, string personalType)
    {
        using var root = new TempRoot();
        var folder = Directory.CreateDirectory(Path.Combine(root.Path, "auth", "copilot")).FullName;
        File.WriteAllText(Path.Combine(folder, "work.json"), """{"github_token":"work-test","enterprise_domain":"company.ghe.com"}""");
        File.WriteAllText(Path.Combine(folder, "personal.json"), """{"github_token":"personal-test"}""");
        var work = new CodeAltaProviderDocument { ProviderType = workType, ProviderKey = "work", GitHubEnterpriseUrl = "https://COMPANY.ghe.com:443/" };
        var personal = new CodeAltaProviderDocument { ProviderType = personalType, ProviderKey = "personal" };
        var providers = new[] { work, personal };
        var state = new ManagedPolicyState();
        var round = 0;
        var seen = new List<string>();
        await using var source = Source(root, state, providers, installed: true, (_, _, host, tokens, _) =>
        {
            seen.Add($"{host}:{string.Join(',', tokens)}");
            if (host == "company.ghe.com")
            {
                if (round >= 2)
                {
                    return Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([new()]);
                }
                if (round == 1) throw new IOException("offline");
                return Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([new() { SandboxEnabled = true }]);
            }
            return Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([new() { BypassPermissionsDisabled = round > 0 }]);
        });

        Assert.AreEqual("ready", (await source.RefreshAsync(default)).State);
        Assert.IsTrue(state.Current.SandboxRequired);
        for (round = 1; round <= 3; round++)
        {
            if (round == 2) File.WriteAllText(Path.Combine(folder, "work.json"), """{"github_token":"wrong-origin-test"}""");
            if (round == 3) File.WriteAllText(Path.Combine(folder, "work.json"), "unreadable json");
            Assert.AreEqual("failed", (await source.RefreshAsync(default)).State);
            Assert.IsTrue(state.Current.SandboxRequired, "Keep the failed account's previous policy.");
            Assert.IsTrue(state.Current.BypassPermissionsDisabled, "The other host refreshed.");
        }
        // Assert outside the fake: the source catches exceptions from each host and deliberately continues.
        CollectionAssert.AreEqual(new[]
        {
            "company.ghe.com:work-test", "github.com:personal-test",
            "company.ghe.com:work-test", "github.com:personal-test",
            "company.ghe.com:", "github.com:personal-test",
            "company.ghe.com:", "github.com:personal-test",
        }, seen);

        work.GitHubEnterpriseUrl = null;
        var offline = new ManagedPolicyState();
        await using var restored = Source(root, offline, providers, installed: true, (_, _, _, _) => throw new InvalidOperationException());
        restored.StartWithoutReading();
        Assert.IsFalse(offline.Current.SandboxRequired, "Reusing a provider key on another host must not restore its old policy.");
        Assert.IsTrue(offline.Current.BypassPermissionsDisabled);

        File.WriteAllText(Path.Combine(folder, "work.json"), """{"github_token":"work-test","enterprise_domain":"company.ghe.com"}""");
        seen.Clear();
        Assert.AreEqual("failed", (await source.RefreshAsync(default)).State);
        CollectionAssert.AreEqual(new[] { "github.com:personal-test", "github.com:" }, seen);
        Assert.IsFalse(state.Current.SandboxRequired, "Changing the host in a running source must drop the old origin's policy too.");
        Assert.IsTrue(state.Current.BypassPermissionsDisabled);
    }

    [TestMethod]
    [DataRow("github.com", false)]
    [DataRow("company.ghe.com", true)]
    public async Task UnreadableConfiguration_DoesNotReplayUnverifiedOrigins(string host, bool matches)
    {
        using var root = new TempRoot();
        var folder = Directory.CreateDirectory(Path.Combine(root.Path, "auth", "copilot-policy")).FullName;
        File.WriteAllText(Path.Combine(folder, "work.json"), """{"provider":"work","githubHost":"company.ghe.com","sandboxRequired":true}""");
        var state = new ManagedPolicyState();
        var unreadable = true;
        var installer = new CopilotRuntimeInstaller(root.Path, new Refusing(), new CopilotRuntimePackage(Platform, 1, new string('0', 64)));
        await using var source = new CopilotManagedPolicySource(state, root.Path,
            () => unreadable ? throw new IOException("configuration unreadable") : [new() { ProviderKey = "work", ProviderType = "copilot", GitHubEnterpriseUrl = host }],
            installer, (_, _, _, _, _) => throw new InvalidOperationException(), TimeProvider.System);
        source.StartWithoutReading();
        Assert.IsTrue(state.Current.FreshPolicyMissing);
        Assert.IsFalse(state.Current.SandboxRequired);

        unreadable = false;
        Assert.AreEqual("failed", (await source.RefreshAsync(default)).State); // Runtime still offline.
        Assert.AreEqual(matches, state.Current.SandboxRequired);
        Assert.IsFalse(state.Current.FreshPolicyMissing);
    }

    [TestMethod]
    [DataRow("github.com")]
    [DataRow("company.ghe.com")]
    public async Task KeptPolicyWithoutAnOrigin_RequiresAFreshReadingInsteadOfReplayingIt(string host)
    {
        using var root = new TempRoot();
        var folder = Directory.CreateDirectory(Path.Combine(root.Path, "auth", "copilot-policy")).FullName;
        File.WriteAllText(Path.Combine(folder, "work.json"), """{"provider":"work","sandboxRequired":true}""");
        var state = new ManagedPolicyState();
        var provider = new CodeAltaProviderDocument { ProviderKey = "work", ProviderType = "copilot", GitHubEnterpriseUrl = host };
        await using var source = Source(root, state, [provider], installed: true, (_, _, _, _, _) =>
            Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([new()]));
        source.StartWithoutReading();
        Assert.IsFalse(state.Current.SandboxRequired);
        Assert.IsTrue(state.Current.FreshPolicyMissing);
        Assert.AreEqual("ready", (await source.RefreshAsync(default)).State);
        Assert.IsFalse(state.Current.FreshPolicyMissing);
    }

    [TestMethod]
    public async Task WithoutACopilotProvider_NothingIsDownloadedNorRead()
    {
        using var root = new TempRoot();
        var state = new ManagedPolicyState();
        var reads = 0;
        await using var source = Source(root, state, [new CodeAltaProviderDocument { ProviderKey = "openai", ProviderType = "openai-responses" }], installed: false,
            (_, _, _, _) => { reads++; return Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([]); });

        var status = await source.RefreshAsync(CancellationToken.None);

        Assert.AreEqual("none", status.State);
        Assert.AreEqual(0, reads);
        Assert.IsFalse(Directory.Exists(Path.Combine(root.Path, "cache", "copilot-runtime")), "the runtime is not downloaded");
        Assert.AreSame(ManagedPolicy.None, state.Current);
    }

    [TestMethod]
    public async Task ASignedInProvider_GetsThePolicyOfItsAccount_KeptForTheNextStart()
    {
        using var root = new TempRoot();
        var variable = "CODEALTA_TEST_COPILOT_TOKEN_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "gho_test");
        try
        {
            var state = new ManagedPolicyState();
            IReadOnlyList<string>? tokens = null;
            var providers = new[] { Copilot("copilot-work", variable) };
            await using (var source = Source(root, state, providers, installed: true, (_, _, given, _) =>
            {
                tokens = given;
                return Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([new CopilotManagedSettings
                {
                    ServerManaged = true, BypassPermissionsDisabled = true, SandboxEnabled = true, SandboxBypassAllowed = false,
                    SupportUrl = "https://help.example", ManagedKeys = ["permissions", "sandbox"],
                }]);
            }))
            {
                var status = await source.RefreshAsync(CancellationToken.None);

                Assert.AreEqual("ready", status.State);
                CollectionAssert.AreEqual(new[] { "gho_test" }, tokens!.ToArray());
                Assert.IsTrue(state.Current.BypassPermissionsDisabled);
                Assert.IsTrue(state.Current.SandboxRequired);
                Assert.IsTrue(state.Current.RunOutsideSandboxDisallowed);
                Assert.AreEqual("https://help.example", state.Current.SupportUrl);
                Assert.AreEqual(CopilotManagedPolicySource.SourceName, state.Current.Source);
            }

            // The next start applies the kept policy before it reads anything, offline included.
            var next = new ManagedPolicyState();
            await using var again = Source(root, next, providers, installed: true, (_, _, _, _) => throw new InvalidOperationException("offline"));
            again.Start(TimeSpan.FromHours(1));
            Assert.IsTrue(next.Current.BypassPermissionsDisabled);
            Assert.IsTrue(next.Current.SandboxRequired);
            Assert.IsFalse(next.Current.FreshPolicyMissing);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [TestMethod]
    public async Task APolicyThatRequiresAFreshReading_BlocksSendsUntilOneSucceeds()
    {
        using var root = new TempRoot();
        var variable = "CODEALTA_TEST_COPILOT_TOKEN_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "gho_test");
        try
        {
            var providers = new[] { Copilot("copilot", variable) };
            var settings = new CopilotManagedSettings { ServerManaged = true, BypassPermissionsDisabled = true, ForceRemoteSettingsRefresh = true, ManagedKeys = ["permissions"] };
            await using (var first = Source(root, new ManagedPolicyState(), providers, installed: true, (_, _, _, _) => Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([settings])))
            {
                await first.RefreshAsync(CancellationToken.None);
            }

            var state = new ManagedPolicyState();
            var online = false;
            await using var source = Source(root, state, providers, installed: true, (_, _, _, _) => online
                ? Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([settings])
                : throw new InvalidOperationException("GitHub cannot be reached"));
            source.Start(TimeSpan.FromHours(1));
            Assert.IsTrue(state.Current.FreshPolicyMissing, "kept from the last start, not read in this one");
            Assert.IsNotNull(state.Current.SendRefusal);

            var failed = await source.RefreshAsync(CancellationToken.None);
            Assert.AreEqual("failed", failed.State);
            StringAssert.Contains(failed.Message, "GitHub cannot be reached");
            Assert.IsTrue(state.Current.FreshPolicyMissing);

            online = true;
            await source.RefreshAsync(CancellationToken.None);
            Assert.IsFalse(state.Current.FreshPolicyMissing);
            Assert.IsTrue(state.Current.BypassPermissionsDisabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [TestMethod]
    public async Task AnUndeterminedReading_NeverWeakensThePolicyInForce_NorReplacesTheKeptOne()
    {
        using var root = new TempRoot();
        var variable = "CODEALTA_TEST_COPILOT_TOKEN_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "gho_test");
        try
        {
            var providers = new[] { Copilot("copilot", variable) };
            var strict = new CopilotManagedSettings
            {
                ServerManaged = true, BypassPermissionsDisabled = true, SandboxBypassAllowed = false, ForceRemoteSettingsRefresh = true, ManagedKeys = ["permissions", "sandbox"],
            };
            await using (var first = Source(root, new ManagedPolicyState(), providers, installed: true, (_, _, _, _) => Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([strict])))
            {
                await first.RefreshAsync(CancellationToken.None);
            }

            // GitHub cannot be reached and the runtime has nothing cached: it answers that the policy is undetermined.
            var undetermined = new CopilotManagedSettings { FailClosed = true, Diagnostics = ["The server policy could not be fetched."] };
            for (var start = 0; start < 2; start++)
            {
                var state = new ManagedPolicyState();
                await using var source = Source(root, state, providers, installed: true, (_, _, _, _) => Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([undetermined]));
                source.Start(TimeSpan.FromHours(1));
                await source.RefreshAsync(CancellationToken.None);

                Assert.IsTrue(state.Current.BypassPermissionsDisabled, $"start {start}: the policy in force stays");
                Assert.IsTrue(state.Current.RunOutsideSandboxDisallowed, $"start {start}");
                Assert.IsTrue(state.Current.FreshPolicyMissing, $"start {start}: an undetermined answer is no fresh reading");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [TestMethod]
    public async Task OneAccountThatCannotBeRead_DoesNotKeepThePolicyOfAnotherFromApplying_AndAHostOfflineAppliesTheKeptOnes()
    {
        using var root = new TempRoot();
        var (work, personal) = ("CODEALTA_TEST_COPILOT_TOKEN_" + Guid.NewGuid().ToString("N"), "CODEALTA_TEST_COPILOT_TOKEN_" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable(work, "gho_work");
        Environment.SetEnvironmentVariable(personal, "gho_expired");
        try
        {
            var providers = new[] { Copilot("copilot-work", work), Copilot("copilot-personal", personal) };
            var state = new ManagedPolicyState();
            await using (var source = Source(root, state, providers, installed: true, (_, _, _, _) => Task.FromResult<IReadOnlyList<CopilotManagedSettings>>(
            [
                new CopilotManagedSettings { Account = "work", ServerManaged = true, BypassPermissionsDisabled = true, ManagedKeys = ["permissions"] },
                new CopilotManagedSettings { FailClosed = true, Diagnostics = ["The token is expired."] },
            ])))
            {
                await source.RefreshAsync(CancellationToken.None);
                Assert.IsTrue(state.Current.BypassPermissionsDisabled, "the policy of the account that was read applies");
            }

            // A host that stays off the network applies what was kept, and reads nothing.
            var offline = new ManagedPolicyState();
            var reads = 0;
            await using var kept = Source(root, offline, providers, installed: true, (_, _, _, _) => { reads++; return Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([]); });
            kept.StartWithoutReading();
            Assert.IsTrue(offline.Current.BypassPermissionsDisabled);
            Assert.AreEqual(0, reads);
        }
        finally
        {
            Environment.SetEnvironmentVariable(work, null);
            Environment.SetEnvironmentVariable(personal, null);
        }
    }

    [TestMethod]
    public async Task TheKeptPolicyOfARemovedProvider_IsRemoved_AndNeverAppliedAgain()
    {
        using var root = new TempRoot();
        var variable = "CODEALTA_TEST_COPILOT_TOKEN_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "gho_test");
        try
        {
            var providers = new List<CodeAltaProviderDocument> { Copilot("copilot-work", variable), Copilot("copilot-personal", variable) };
            var strict = new CopilotManagedSettings { ServerManaged = true, BypassPermissionsDisabled = true, ForceRemoteSettingsRefresh = true, ManagedKeys = ["permissions"] };
            var none = new CopilotManagedSettings { Account = "personal" };
            await using (var first = Source(root, new ManagedPolicyState(), providers, installed: true, (_, _, _, _) => Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([strict, none])))
            {
                await first.RefreshAsync(CancellationToken.None);
            }

            // The work provider is removed, then the next reading fails.
            providers.RemoveAt(0);
            await using (var second = Source(root, new ManagedPolicyState(), providers, installed: true, (_, _, _, _) => Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([none])))
            {
                await second.RefreshAsync(CancellationToken.None);
            }

            var state = new ManagedPolicyState();
            await using var third = Source(root, state, providers, installed: true, (_, _, _, _) => throw new InvalidOperationException("GitHub cannot be reached"));
            third.Start(TimeSpan.FromHours(1));
            await third.RefreshAsync(CancellationToken.None);

            Assert.AreSame(ManagedPolicy.None, state.Current, "the policy of the removed provider is gone");
            Assert.IsFalse(File.Exists(Path.Combine(root.Path, "auth", "copilot-policy", "copilot-work.json")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [TestMethod]
    public async Task WithoutASignIn_ThePolicyOfTheComputerApplies_AndARemovedProviderTakesItsPolicyAway()
    {
        using var root = new TempRoot();
        var state = new ManagedPolicyState();
        IReadOnlyList<string>? tokens = null;
        var providers = new List<CodeAltaProviderDocument> { Copilot("copilot", tokenVariable: null) };
        await using var source = Source(root, state, providers, installed: true, (_, _, given, _) =>
        {
            tokens = given;
            return Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([new CopilotManagedSettings { DeviceManaged = true, SandboxEnabled = true, ManagedKeys = ["sandbox"] }]);
        });

        await source.RefreshAsync(CancellationToken.None);
        Assert.IsEmpty(tokens!, "the computer alone");
        Assert.IsTrue(state.Current.SandboxRequired);

        providers.Clear();
        var status = await source.RefreshAsync(CancellationToken.None);
        Assert.AreEqual("none", status.State);
        Assert.AreSame(ManagedPolicy.None, state.Current);
    }

    // Build answers from the experimental managed-settings surface of the pinned SDK.
#pragma warning disable MCPSDK001
    [TestMethod]
    public async Task Refresh_ReplacesTheProviderDetailsEvenWhenTheCombinedPolicyDoesNotChange()
    {
        using var root = new TempRoot();
        var state = new ManagedPolicyState();
        var response = new ManagedSettingsResolveResult { Account = " account-1 " };
        await using var source = Source(root, state, [Copilot("work", null)], installed: true, (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<CopilotManagedSettings>>([CopilotManagedSettings.From(response)]));
        async Task<CopilotPolicySnapshot> RefreshAsync() => (await source.RefreshAsync(default)).Snapshots.Single();

        var none = await RefreshAsync();
        Assert.AreEqual(false, none.HasPolicy);
        Assert.AreEqual("ready", none.State);
        Assert.AreEqual("account-1", none.Account);
        Assert.AreEqual("work", none.ProviderKey);
        Assert.AreEqual("github.com", none.Host);

        response.Resolved.ServerManaged = true;
        response.Resolved.ManagedKeys = ["unknown"];
        response.Resolved.Settings = JsonElement.Parse("""{"unknown":false}""");
        var informational = await RefreshAsync();
        Assert.AreEqual(true, informational.HasPolicy);
        Assert.AreEqual("ready", informational.State);
        Assert.AreEqual("server", informational.Sources.Single());
        Assert.IsFalse(informational.Restricts);
        Assert.AreEqual("false", informational.Entries.Single().Json);
        Assert.IsFalse(informational.Entries.Single().Enforced);
        Assert.AreSame(ManagedPolicy.None, state.Current);

        response.Resolved.Settings = null;
        response.Values = new ManagedSettingsValues { Model = "typed-only" };
        var incomplete = await RefreshAsync();
        Assert.AreEqual(true, incomplete.HasPolicy);
        Assert.AreEqual("unavailable", incomplete.State);
        Assert.AreEqual("unknown", incomplete.ManagedKeys.Single());
        Assert.AreEqual("\"typed-only\"", incomplete.Entries.Single().Json);

        response = new ManagedSettingsResolveResult
        {
            Account = "account-1",
            Resolved = new()
            {
                ServerManaged = true, BypassPermissionsDisabled = true,
                Settings = JsonElement.Parse("""{"permissions.disableBypassPermissionsMode":true}"""),
            },
        };
        var restricted = await RefreshAsync();
        Assert.IsTrue(state.Current.BypassPermissionsDisabled);
        Assert.IsTrue(restricted.Entries.Single().Enforced);

        response = new ManagedSettingsResolveResult { Resolved = new() { FailClosed = true } };
        var failed = await RefreshAsync();
        Assert.AreEqual("failed", failed.State);
        Assert.IsNull(failed.HasPolicy);
        Assert.IsEmpty(failed.Entries);
        Assert.IsTrue(state.Current.BypassPermissionsDisabled, "Details may become unavailable without lifting the restriction.");
    }

    [TestMethod]
    public void Details_PreserveValuesAndDistinguishRestrictionsFromInformation()
    {
        CopilotManagedSettings settings;
        using (var document = JsonDocument.Parse("""
            {
              "permissions": {"defaultMode":{"overridable":"manual"}, "disableAssistedPermissionsMode":false},
              "sandbox.allowBypass":false, "sandbox":{"enabled":true, "failIfUnavailable":true, "other":[]},
              "forceRemoteSettingsRefresh":true, "empty":"", "object":{}, "nothing":null,
              "unknown":{"items":[{},[],false,"",9007199254740993]}
            }
            """))
        {
            settings = CopilotManagedSettings.From(new ManagedSettingsResolveResult
            {
                Account = "me",
                Resolved = new() { Settings = document.RootElement, ServerManaged = true, DeviceManaged = true, PermissionsAllowIntersected = true },
                Layers = [
                    new() { Source = "device", Settings = JsonElement.Parse("""{"permissions":{"allow":["a"]}}""") },
                    new() { Source = "server", Settings = JsonElement.Parse("""{"permissions":{"allow":[]},"sandbox.allowBypass":true}""") },
                ],
            });
        }
        var now = DateTimeOffset.UtcNow;
        var policy = CopilotManagedPolicySource.Map(settings, "work", now);
        var snapshot = CopilotPolicySnapshot.Create("work", "github.com", settings, policy, now);
        Assert.AreEqual(now, snapshot.ReadAt);
        Assert.AreEqual("ready", snapshot.State);
        Assert.IsTrue(snapshot.Restricts);
        CollectionAssert.AreEquivalent(new[] { "permissions.defaultMode", "sandbox.allowBypass", "sandbox.enabled", "sandbox.failIfUnavailable", "forceRemoteSettingsRefresh" },
            snapshot.Entries.Where(entry => entry.Enforced).Select(entry => entry.Key).ToArray());
        var values = snapshot.Entries.Where(entry => entry.Source is null).ToDictionary(entry => entry.Key, entry => entry.Json);
        Assert.AreEqual("false", values["permissions.disableAssistedPermissionsMode"]);
        Assert.AreEqual("false", values["sandbox.allowBypass"]);
        Assert.AreEqual("[]", values["sandbox.other"]);
        Assert.AreEqual("\"\"", values["empty"]);
        Assert.AreEqual("{}", values["object"]);
        Assert.AreEqual("null", values["nothing"]);
        Assert.AreEqual("manual", JsonElement.Parse(values["permissions.defaultMode"]).GetProperty("overridable").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(JsonElement.Parse(values["unknown"]), JsonElement.Parse("""{"items":[{},[],false,"",9007199254740993]}""")));
        Assert.AreEqual(2, snapshot.Entries.Count(entry => entry.Key == "permissions.allow"));
        Assert.AreEqual("true", snapshot.Entries.Single(entry => entry.Source == "server" && entry.Key == "sandbox.allowBypass").Json);
    }
#pragma warning restore MCPSDK001

    [TestMethod]
    public void Map_GivesCodeAltaModesForTheModesOfCopilot()
    {
        var at = DateTimeOffset.Parse("2026-11-11T10:00:00Z");
        Assert.AreEqual("default", CopilotManagedPolicySource.Map(new CopilotManagedSettings { DefaultMode = "manual" }, "copilot", at).DefaultPermissionMode);
        Assert.AreEqual("assisted", CopilotManagedPolicySource.Map(new CopilotManagedSettings { DefaultMode = "assisted" }, "copilot", at).DefaultPermissionMode);
        Assert.AreEqual("default", CopilotManagedPolicySource.Map(new CopilotManagedSettings { DefaultMode = "assisted", AssistedPermissionsDisabled = true }, "copilot", at).DefaultPermissionMode);
        Assert.AreEqual("bypassPermissions", CopilotManagedPolicySource.Map(new CopilotManagedSettings { DefaultMode = "allow-all" }, "copilot", at).DefaultPermissionMode);
        Assert.IsNull(CopilotManagedPolicySource.Map(new CopilotManagedSettings { DefaultMode = "allow-all", BypassPermissionsDisabled = true }, "copilot", at).DefaultPermissionMode,
            "a default the policy itself refuses is not given");
        Assert.AreSame(ManagedPolicy.None, CopilotManagedPolicySource.Map(new CopilotManagedSettings { ServerManaged = true, ManagedKeys = ["model"] }, "copilot", at),
            "a policy of settings CodeAlta does not enforce narrows nothing");
    }

    private static CodeAltaProviderDocument Copilot(string key, string? tokenVariable)
        => new()
        {
            ProviderKey = key,
            ProviderType = "copilot",
            AuthSource = tokenVariable is null ? null : CopilotDirectAuthSources.GitHubTokenEnvironment,
            GitHubTokenEnv = tokenVariable,
        };

    private static CopilotManagedPolicySource Source(TempRoot root, ManagedPolicyState state, IReadOnlyList<CodeAltaProviderDocument> providers, bool installed,
        Func<string, string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<CopilotManagedSettings>>> read)
        => Source(root, state, providers, installed, (exe, home, _, tokens, ct) => read(exe, home, tokens, ct));

    private static CopilotManagedPolicySource Source(TempRoot root, ManagedPolicyState state, IReadOnlyList<CodeAltaProviderDocument> providers, bool installed,
        Func<string, string, string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<CopilotManagedSettings>>> read)
    {
        var runtimeRoot = Path.Combine(root.Path, "cache", "copilot-runtime");
        if (installed)
        {
            // A runtime already in the cache: nothing is downloaded.
            var folder = CopilotPinnedRuntime.GetInstallDirectory(runtimeRoot, Platform);
            Directory.CreateDirectory(folder);
            foreach (var name in new[] { CopilotPinnedRuntime.MarkerFileName, CopilotPinnedRuntime.ExecutableName, "runtime.node" }) File.WriteAllText(Path.Combine(folder, name), "x");
        }

        var installer = new CopilotRuntimeInstaller(runtimeRoot, new Refusing(), new CopilotRuntimePackage(Platform, 1, new string('0', 64)));
        return new CopilotManagedPolicySource(state, root.Path, () => providers, installer, read, TimeProvider.System);
    }

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("CodeAlta-copilot-policy-").FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // A file still held: the temporary folder is cleaned up later.
            }
        }
    }

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The runtime is not downloaded in these tests.");
    }
}
