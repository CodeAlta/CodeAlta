using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Fleet.Server;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Server.Hosting;
using CodeAlta.Server.Identity.SignIn;
using CodeAlta.Server.Tests.SignIn;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// Sign-in end to end (<c>doc/fleet/identity.md</c>): a CodeAlta Server of this process on a port of the system, a fake
/// OpenID Connect provider of the company, and two desktops with profiles of their own. The owner's desktop sets the
/// server up and turns company sign-in on through the <c>fleetServer</c> service; a new computer joins through it — its
/// "system browser" follows the authorization address, the provider signs the person in and redirects to the loopback
/// address of that computer — and waits, pending, as the first computer of a person company sign-in created, until the
/// owner's desktop signs it into the device list.
/// </summary>
[TestClass]
public sealed class FleetSignInEndToEndTests
{
    private static readonly TimeSpan Patience = TestTime.Seconds(60);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ANewComputerJoinsThroughCompanySignIn_AndTheOwnerApprovesIt()
    {
        var token = TestContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("codealta-fleet-sign-in-").FullName;
        string At(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        try
        {
            await using var provider = await FakeOidcProvider.StartAsync(clientId: "contoso-codealta", clientSecret: "contoso-secret");
            provider.Account = new FakeAccount("sam-oid", "sam@contoso.example", "Sam Rivera", ["0b1e-engineering"]);
            await using var github = await FakeGitHubDeviceFlow.StartAsync();
            github.Interval = 1;
            await using var server = await CoordinatorServer.StartAsync(new CoordinatorServerOptions
            {
                DataRoot = At("server"), Urls = ["http://127.0.0.1:0"], ConfigureLogging = static _ => { }, EnvironmentVariable = static _ => null,
                // A server whose Microsoft client is a placeholder (a build without CodeAlta's registered app) does not offer it.
                SignIn = new SignInOptions
                {
                    AllowLoopbackHttpProviders = true, GitHub = new SignInClient(github.ClientId), GitHubAddress = github.Address, GitHubApiAddress = github.Address,
                    Microsoft = new SignInClient(PublicSignInClients.PlaceholderPrefix + "microsoft"),
                },
            }, token);
            var address = server.Addresses.First(static uri => uri.Scheme == "http").ToString();

            // The system browser of each computer: it follows the provider's redirect to the loopback address of that computer.
            var browsed = new List<Task>();
            bool Browse(Uri authorization)
            {
                browsed.Add(Task.Run(async () =>
                {
                    using var browser = new HttpClient();
                    using var answer = await browser.GetAsync(authorization, token);
                    Assert.IsTrue(answer.IsSuccessStatusCode, $"the loopback page answered {answer.StatusCode}");
                }, token));
                return true;
            }

            // The owner's desktop sets the server up and turns company sign-in on.
            await using var ownerHost = await HostAsync(At("owner"), root, token);
            await using var ownerServers = new DesktopFleetServers(ownerHost, "Owner desktop", "4.0.0") { OpenBrowser = Browse };
            var ownerEpoch = Guid.NewGuid().ToString("D");
            var owner = new FleetServerService(ownerServers, ownerEpoch) { Spaces = ownerHost.SpaceCatalog, IsPaired = static _ => false };
            var created = await owner.CreateAsync(new FleetServerCreateRequest(ownerEpoch, address, server.SetupCode!.Code, "Alex", "Contoso"), token);
            Assert.AreEqual("ok", created.Status, created.Message);
            var linkId = created.Server!.Id;
            var held = await owner.SignInSettingsAsync(new FleetServerLinkRequest(ownerEpoch, linkId), token);
            Assert.AreEqual("ok", held.Status, held.Message);
            Assert.IsFalse(held.Settings!.Methods.Single(static method => method.Id == "microsoft").Available, "a placeholder client is not offered");
            // The owner fixes the port of the redirect, as for a provider that compares it: every company sign-in comes back there.
            var fixedPort = FreePort();
            var change = new FleetSignInSettingsRequest(ownerEpoch, linkId, held.Settings.Version, ["company", "passkey", "github"],
                provider.Issuer.AbsoluteUri, provider.ClientId, provider.ClientSecret, "Contoso", null, false, [new FleetSignInGroupRoleView("0b1e-engineering", "auditor")],
                AllowedDomains: ["contoso.example"], RedirectPort: fixedPort);
            Assert.AreEqual("sign_in.confirmation_required", (await owner.SetSignInSettingsAsync(change, token)).Status, "changing the company sign-in needs the owner to sign in again");

            // The owner links their GitHub account, then confirms with it: a code to enter at GitHub, and the change goes on.
            var octo = new FakeAccount("octo-alex", "alex@example.com", "Alex Martin", [], 4242);
            var linkCode = (await owner.StartSignInCodeAsync(new FleetSignInCodeRequest(ownerEpoch, "github", null, linkId), token)).Code!;
            github.Approve(linkCode.UserCode, octo);
            Assert.AreEqual("ok", (await owner.LinkSignInAsync(new FleetSignInLinkRequest(ownerEpoch, linkId, "github", linkCode.Handle), token)).Status);
            var confirmCode = await owner.StartSignInCodeAsync(new FleetSignInCodeRequest(ownerEpoch, "github", null, linkId, "confirm"), token);
            Assert.AreEqual("ok", confirmCode.Status, confirmCode.Message);
            github.Approve(confirmCode.Code!.UserCode, octo);
            var set = await owner.SetSignInSettingsAsync(change with { ConfirmWith = "github", Handle = confirmCode.Code.Handle }, token);
            Assert.AreEqual("ok", set.Status, set.Message);
            Assert.IsTrue(set.Settings!.HasClientSecret);
            Assert.AreEqual(("0b1e-engineering", "auditor"), (set.Settings.GroupRoles.Single().Group, set.Settings.GroupRoles.Single().Role));
            Assert.AreEqual<int?>(fixedPort, set.Settings.RedirectPort);

            // Every person is offered the company's account in Link…; the owner links theirs, confirming with GitHub.
            var offered = await owner.SignInSettingsAsync(new FleetServerLinkRequest(ownerEpoch, linkId), token);
            CollectionAssert.AreEqual(new[] { "company", "passkey", "github" }, offered.Offered!.Select(static method => method.Id).ToArray());
            provider.Account = new FakeAccount("alex-oid", "alex@contoso.example", "Alex Martin", []);
            var linkConfirm = await owner.StartSignInCodeAsync(new FleetSignInCodeRequest(ownerEpoch, "github", null, linkId, "confirm"), token);
            github.Approve(linkConfirm.Code!.UserCode, octo);
            var linkedCompany = await owner.LinkSignInAsync(new FleetSignInLinkRequest(ownerEpoch, linkId, "company", null, "github", linkConfirm.Code.Handle), token);
            Assert.AreEqual("ok", linkedCompany.Status, linkedCompany.Message);
            await Task.WhenAll(browsed);

            // Another computer of the owner joins with that account: it is the owner's, not a second person.
            await using var secondHost = await HostAsync(At("second"), root, token);
            await using var secondServers = new DesktopFleetServers(secondHost, "Owner laptop", "4.0.0") { OpenBrowser = Browse };
            var secondEpoch = Guid.NewGuid().ToString("D");
            var second = new FleetServerService(secondServers, secondEpoch) { Spaces = secondHost.SpaceCatalog, IsPaired = static _ => false };
            var ownerJoined = await second.JoinWithSignInAsync(new FleetSignInJoinRequest(secondEpoch, address, "company"), token);
            Assert.AreEqual("ok", ownerJoined.Status, ownerJoined.Message);
            await Task.WhenAll(browsed);
            Assert.AreEqual(("Alex", true), (ownerJoined.Person, ownerJoined.HasDevices), "the owner, who has a computer already");
            provider.Account = new FakeAccount("sam-oid", "sam@contoso.example", "Sam Rivera", ["0b1e-engineering"]);

            // A new computer: the methods of the server, then company sign-in through its browser.
            await using var laptopHost = await HostAsync(At("laptop"), root, token);
            await using var laptopServers = new DesktopFleetServers(laptopHost, "Sam laptop", "4.0.0") { OpenBrowser = Browse };
            var laptopEpoch = Guid.NewGuid().ToString("D");
            var laptop = new FleetServerService(laptopServers, laptopEpoch) { Spaces = laptopHost.SpaceCatalog, IsPaired = static _ => false };
            var methods = await laptop.SignInMethodsAsync(new FleetSignInMethodsRequest(laptopEpoch, address), token);
            Assert.AreEqual("ok", methods.Status, methods.Message);
            CollectionAssert.AreEqual(new[] { "company", "passkey", "github" }, methods.Methods.Select(static method => method.Id).ToArray());
            // The fixed port held by another program of the computer: the sign-in does not start, and says which port to free.
            using (var squatter = new TcpListener(IPAddress.Loopback, fixedPort))
            {
                squatter.Start();
                var taken = await laptop.JoinWithSignInAsync(new FleetSignInJoinRequest(laptopEpoch, address, "company"), token);
                Assert.AreEqual("sign_in.port_taken", taken.Status, taken.Message);
            }
            var joined = await laptop.JoinWithSignInAsync(new FleetSignInJoinRequest(laptopEpoch, address, "company"), token);
            Assert.AreEqual("ok", joined.Status, joined.Message);
            await Task.WhenAll(browsed);
            Assert.AreEqual(("Sam Rivera", false, "pending"), (joined.Person, joined.HasDevices, joined.Server!.Link));
            Assert.AreEqual("already_linked", (await laptop.JoinWithSignInAsync(new FleetSignInJoinRequest(laptopEpoch, address, "company"), token)).Status);

            // The owner's desktop sees a new computer of a new person, and signs it in after comparing its words.
            var status = await laptop.StatusAsync(new FleetServerRequest(laptopEpoch), token);
            var pending = (await owner.DevicesAsync(new FleetServerLinkRequest(ownerEpoch, linkId), token)).Devices
                .Single(static device => device is { Status: "pending", Name: "Sam laptop" });
            Assert.AreEqual(("controller", status.Words), (pending.Kind, pending.Words));
            var approved = await owner.ApproveAsync(new FleetServerDeviceRequest(ownerEpoch, linkId, pending.Id, pending.Words, "controller"), token);
            Assert.AreEqual("ok", approved.Status, approved.Message);

            // The computer of the new person is then a member: its link becomes approved and it reads its own sign-in methods.
            var deadline = DateTime.UtcNow + Patience;
            while ((await laptop.StatusAsync(new FleetServerRequest(laptopEpoch), token)).Servers.Single().Link != "approved")
            {
                if (DateTime.UtcNow > deadline) Assert.Fail("The new computer was not approved.");
                await Task.Delay(200, token);
            }

            var own = await laptop.SignInSettingsAsync(new FleetServerLinkRequest(laptopEpoch, joined.Server.Id), token);
            Assert.AreEqual("ok", own.Status, own.Message);
            Assert.IsNull(own.Settings, "a member does not see the settings of the organization");
            var people = await owner.AccessAsync(new FleetServerLinkRequest(ownerEpoch, linkId), token);
            Assert.AreEqual("auditor", people.People.Single(static person => person.Name == "Sam Rivera").Role, "their group gave the role at their sign-in");
            Assert.AreEqual(("company", "sam@contoso.example"), (own.Logins.Single().Method, own.Logins.Single().Name));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // A port of the loopback no program listens on now.
    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    [TestMethod]
    public async Task AComputerJoinsWithTheGitHubAccountItsPersonLinked_ByACodeEnteredAtGitHub_AndACancelStopsThePolls()
    {
        var token = TestContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("codealta-fleet-github-").FullName;
        string At(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        try
        {
            await using var github = await FakeGitHubDeviceFlow.StartAsync();
            github.Interval = 1;
            var account = new FakeAccount("octo-alex", "alex@example.com", "Alex Martin", [], 4242);
            await using var server = await CoordinatorServer.StartAsync(new CoordinatorServerOptions
            {
                DataRoot = At("server"), Urls = ["http://127.0.0.1:0"], ConfigureLogging = static _ => { }, EnvironmentVariable = static _ => null,
                SignIn = new SignInOptions
                {
                    AllowLoopbackHttpProviders = true, GitHub = new SignInClient(github.ClientId), GitHubAddress = github.Address, GitHubApiAddress = github.Address,
                },
            }, token);
            var address = server.Addresses.First(static uri => uri.Scheme == "http").ToString();

            // The owner's desktop sets the server up and links its GitHub account: the code comes first, the page opens GitHub only.
            var opened = new List<Uri>();
            await using var ownerHost = await HostAsync(At("owner"), root, token);
            await using var ownerServers = new DesktopFleetServers(ownerHost, "Owner desktop", "4.0.0") { OpenBrowser = page => { lock (opened) opened.Add(page); return true; } };
            var ownerEpoch = Guid.NewGuid().ToString("D");
            var owner = new FleetServerService(ownerServers, ownerEpoch) { Spaces = ownerHost.SpaceCatalog, IsPaired = static _ => false };
            var created = await owner.CreateAsync(new FleetServerCreateRequest(ownerEpoch, address, server.SetupCode!.Code, "Alex", "Home"), token);
            Assert.AreEqual("ok", created.Status, created.Message);
            var linkId = created.Server!.Id;
            var shown = await owner.StartSignInCodeAsync(new FleetSignInCodeRequest(ownerEpoch, "github", null, linkId), token);
            Assert.AreEqual("ok", shown.Status, shown.Message);
            var code = shown.Code!;
            Assert.AreEqual((github.UserCodes.Single(), github.Address.AbsoluteUri.TrimEnd('/') + "/login/device"), (code.UserCode, code.Url));
            Assert.AreEqual("sign_in.browser", owner.OpenSignInPage(new FleetSignInPageRequest(ownerEpoch, "another-handle")).Status, "only the page of a code that waits opens");
            Assert.AreEqual("ok", owner.OpenSignInPage(new FleetSignInPageRequest(ownerEpoch, code.Handle)).Status);
            CollectionAssert.AreEqual(new[] { new Uri(code.Url) }, opened);
            github.Approve(code.UserCode, account);
            var linked = await owner.LinkSignInAsync(new FleetSignInLinkRequest(ownerEpoch, linkId, "github", code.Handle), token);
            Assert.AreEqual("ok", linked.Status, linked.Message);
            Assert.AreEqual("sign_in.browser", owner.OpenSignInPage(new FleetSignInPageRequest(ownerEpoch, code.Handle)).Status, "the page of a sign-in that ended no longer opens");
            Assert.AreEqual("sign_in.invalid_attempt", (await owner.LinkSignInAsync(new FleetSignInLinkRequest(ownerEpoch, linkId, "github", code.Handle), token)).Status,
                "a code continues once");
            Assert.AreEqual("sign_in.invalid_attempt", (await owner.LinkSignInAsync(new FleetSignInLinkRequest(ownerEpoch, linkId, "github"), token)).Status, "GitHub needs its code");

            // A second way in needs the person to sign in again with the one they have: the code of the link starts once they did.
            Assert.AreEqual("sign_in.confirmation_required", (await owner.StartSignInCodeAsync(new FleetSignInCodeRequest(ownerEpoch, "github", null, linkId), token)).Status);
            var confirmCode = (await owner.StartSignInCodeAsync(new FleetSignInCodeRequest(ownerEpoch, "github", null, linkId, "confirm"), token)).Code!;
            github.Approve(confirmCode.UserCode, account);
            var again = await owner.StartSignInCodeAsync(new FleetSignInCodeRequest(ownerEpoch, "github", null, linkId, null, "github", confirmCode.Handle), token);
            Assert.AreEqual("ok", again.Status, again.Message);
            github.Approve(again.Code!.UserCode, account);
            var relinked = await owner.LinkSignInAsync(new FleetSignInLinkRequest(ownerEpoch, linkId, "github", again.Code.Handle), token);
            Assert.AreEqual("ok", relinked.Status, relinked.Message);

            // A new computer joins with that account: a device of the person exists, so it approves the new one.
            await using var laptopHost = await HostAsync(At("laptop"), root, token);
            await using var laptopServers = new DesktopFleetServers(laptopHost, "Alex laptop", "4.0.0") { OpenBrowser = static _ => true };
            var laptopEpoch = Guid.NewGuid().ToString("D");
            var laptop = new FleetServerService(laptopServers, laptopEpoch) { Spaces = laptopHost.SpaceCatalog, IsPaired = static _ => false };
            CollectionAssert.Contains((await laptop.SignInMethodsAsync(new FleetSignInMethodsRequest(laptopEpoch, address), token)).Methods.Select(static method => method.Id).ToArray(),
                "github");

            // The person gives up: the polls stop with the call.
            var abandoned = (await laptop.StartSignInCodeAsync(new FleetSignInCodeRequest(laptopEpoch, "github", address, null), token)).Code!;
            using (var giveUp = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                giveUp.CancelAfter(TimeSpan.FromSeconds(1.5)); // not a limit: when the person gives up
                Assert.AreEqual("sign_in.cancelled", (await laptop.JoinWithSignInAsync(new FleetSignInJoinRequest(laptopEpoch, address, "github", abandoned.Handle), giveUp.Token)).Status);
            }

            var polls = github.Polls;
            await Task.Delay(TimeSpan.FromSeconds(2.5), token);
            Assert.AreEqual(polls, github.Polls, "a cancelled sign-in polls no more");

            var started = (await laptop.StartSignInCodeAsync(new FleetSignInCodeRequest(laptopEpoch, "github", address, null), token)).Code!;
            github.Approve(started.UserCode, account);
            var joined = await laptop.JoinWithSignInAsync(new FleetSignInJoinRequest(laptopEpoch, address, "github", started.Handle), token);
            Assert.AreEqual("ok", joined.Status, joined.Message);
            Assert.AreEqual(("Alex", true, "pending"), (joined.Person, joined.HasDevices, joined.Server!.Link), "the owner who linked the account, by the name they set");
            Assert.AreEqual(0, github.Secrets);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static Task<CodeAltaHost> HostAsync(string globalRoot, string root, CancellationToken token)
        => CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = globalRoot, CurrentProjectPath = Directory.CreateDirectory(Path.Combine(globalRoot, "project")).FullName,
            DiscoveryScope = new(Directory.CreateDirectory(Path.Combine(globalRoot, "home")).FullName, root),
            BuiltInSkillRoot = Directory.CreateDirectory(Path.Combine(globalRoot, "builtin")).FullName,
            PluginEnvironment = FrozenDictionary<string, string?>.Empty, StartPlugins = false, IsHeadless = true, OwnsLogging = false,
        }, token);
}
