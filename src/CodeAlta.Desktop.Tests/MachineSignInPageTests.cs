using System.Net;
using System.Net.Sockets;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The link of a sign-in dialog of a machine (#414): the window never navigates to the page and opens no window of its own, so a
/// click asks the host to open it in the browser of this computer, an <c>https</c> page only.
/// </summary>
[TestClass]
public sealed class MachineSignInPageTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task BrowserSignIn_ReusesTheListenerAndBrowserTab_AndCanRetryAfterFailedCancel(bool portOccupied, bool cancelFails)
    {
        var token = TestContext.CancellationToken;
        using var reserved = new TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        var callback = new Uri($"http://127.0.0.1:{((IPEndPoint)reserved.LocalEndpoint).Port}/auth/callback");
        var signIns = new BrowserSignIn(callback);
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, null, null, false, null, null, signIns: signIns);
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        await using var fleet = new DesktopFleet(Path.Combine(fixture.Root, "signin-fleet"), registry.TakeMembership(), "desktop",
            static (machine, identity) => new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, identity, cancellation),
                new RemoteSessionHostOptions(), localDeviceId: identity.DeviceId));
        var machine = await fleet.PairAsync(fixture.CreatePairingLink(manages: true), token);
        await fleet.Find(machine.DeviceId)!.WaitOnlineAsync(token).WithinAsync(TestTime.Seconds(15), token);
        var epoch = Guid.NewGuid().ToString("D");
        var opened = 0;
        var service = new MachinesService(fleet, epoch) { OpenSignInPage = _ => { Interlocked.Increment(ref opened); return true; } };
        var request = new MachineSignInStartRequest(epoch, machine.DeviceId, FleetMachineSignInKinds.Provider, "codex", null, null);
        if (portOccupied)
        {
            var refused = await service.SignInStartAsync(request, token);
            Assert.AreEqual("port_busy", refused.Status, refused.Message);
            Assert.AreEqual(0, opened);
            Assert.AreEqual(1, signIns.Cancelled);
            return;
        }

        reserved.Stop();
        try
        {
            var results = await Task.WhenAll(service.SignInStartAsync(request, token), service.SignInStartAsync(request, token));
            Assert.AreEqual("ok", results[0].Status, results[0].Message);
            Assert.AreEqual(results[0], results[1]);
            Assert.AreEqual(results[0], await service.SignInStartAsync(request, token));
            Assert.AreEqual(1, opened);
            Assert.AreEqual(0, signIns.Cancelled);

            if (cancelFails)
            {
                signIns.RefuseNextCancel = true;
                var canceled = await service.SignInCancelAsync(new(epoch, machine.DeviceId, BrowserSignIn.AttemptId), token);
                Assert.AreNotEqual("completed", canceled.Status);
                Assert.AreEqual(1, signIns.Cancelled);
                Assert.AreEqual(results[0], await service.SignInStartAsync(request, token));
                Assert.AreEqual(2, opened, "The node still returns the same attempt, so the retry must open a new listener and tab.");
            }

            var returned = new Uri(callback, "?code=test-code&state=s1");
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var response = await client.GetAsync(returned, token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            await signIns.Completed.Task.WithinAsync(TestTime.Seconds(10), token);
            var forwarded = await signIns.Completed.Task;
            Assert.AreEqual(returned.AbsoluteUri, forwarded.Callback);
            Assert.AreEqual(results[0].AttemptId, forwarded.AttemptId);
        }
        finally
        {
            await service.SignInCancelAsync(new(epoch, machine.DeviceId, BrowserSignIn.AttemptId), token);
        }
    }

    private sealed class BrowserSignIn(Uri callback) : IFleetNodeSignIns
    {
        public const string AttemptId = "testattempt";

        private readonly DateTimeOffset _expiresAt = DateTimeOffset.UtcNow + TestTime.Seconds(60);

        public int Cancelled;

        public bool RefuseNextCancel { get; set; }

        public TaskCompletionSource<FleetMachineSignInCompleteParams> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FleetMachineSignInPrompt> StartAsync(FleetMachineSignInStartParams parameters, CancellationToken cancellationToken) =>
            Task.FromResult(new FleetMachineSignInPrompt(AttemptId, FleetMachineSignInWays.Browser, "https://auth.example.test/authorize?state=s1",
                callback.AbsoluteUri, null, null, _expiresAt));

        public Task<FleetMachineSignInState> CompleteAsync(FleetMachineSignInCompleteParams parameters, CancellationToken cancellationToken)
        {
            Completed.TrySetResult(parameters);
            return Task.FromResult(new FleetMachineSignInState(AttemptId, FleetMachineSignInStates.Completed, null, null, null));
        }

        public Task<FleetMachineSignInState> CancelAsync(string attemptId)
        {
            Interlocked.Increment(ref Cancelled);
            if (RefuseNextCancel)
            {
                RefuseNextCancel = false;
                throw new FleetException(FleetNodeErrorCodes.SignInFailed, null, "The node did not cancel the attempt.");
            }
            return Task.FromResult(new FleetMachineSignInState(attemptId, FleetMachineSignInStates.Failed, null, "canceled", null));
        }

        public Task<FleetMachineSignInList> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetMachineSignInState> WaitAsync(string attemptId, TimeSpan wait, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetMachineSignInItem> SignOutAsync(FleetMachineSignInTarget target, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task TheLinkOfASignIn_OpensAnHttpsPageInTheBrowserOfThisComputer_AndNothingElse()
    {
        var token = TestContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("codealta-signin-page-").FullName;
        try
        {
            var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
            await using var fleet = new DesktopFleet(Path.Combine(root, "desktop-fleet"), registry.TakeMembership(), "desktop",
                static (machine, identity) => new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, identity, cancellation), new RemoteSessionHostOptions(),
                    localDeviceId: identity.DeviceId));
            var epoch = Guid.NewGuid().ToString("D");
            var opened = new List<Uri>();
            var browserOpens = true;
            var service = new MachinesService(fleet, epoch) { OpenSignInPage = page => { opened.Add(page); return browserOpens; } };
            const string Page = "https://claude.com/cai/oauth/authorize?code=true&state=s1";

            Assert.AreEqual("ok", (await service.OpenSignInPageAsync(new MachineOpenPageRequest(epoch, Page), token)).Status);
            foreach (var refused in new[] { "http://example.com/sign-in", "javascript:alert(1)", "file:///etc/passwd", "not a page" })
                Assert.AreEqual("invalid_request", (await service.OpenSignInPageAsync(new MachineOpenPageRequest(epoch, refused), token)).Status, refused);
            Assert.AreNotEqual("ok", (await service.OpenSignInPageAsync(new MachineOpenPageRequest(Guid.NewGuid().ToString("D"), Page), token)).Status, "another epoch");
            browserOpens = false;
            Assert.AreEqual("signin.browser", (await service.OpenSignInPageAsync(new MachineOpenPageRequest(epoch, Page), token)).Status, "the browser did not open");

            CollectionAssert.AreEqual(new[] { new Uri(Page), new Uri(Page) }, opened);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
