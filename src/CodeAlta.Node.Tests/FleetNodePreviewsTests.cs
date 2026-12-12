using System.Net;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Fleet.Channels;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Node.Tests;

/// <summary>
/// The previews of the sessions of a node over its API: a device with Preview opens what a session showed, in the browser
/// of its computer, and reaches nothing else of the machine.
/// </summary>
[TestClass]
public sealed class FleetNodePreviewsTests
{
    private const string View = "/a/0123456789abcdef0123456789abcdef/";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task EarlyPartsMustAgreeWithTheHeaderAndEnd_AndFailedFilesReleaseTheirPlace()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await NodeFixture.StartAsync(token);
        fixture.Fleet.Service.TrustedDevices.Add("viewer", fixture.ViewerIdentity.Fingerprint, DevicePermissions.View | DevicePermissions.Preview);
        var (serverStream, clientStream) = FleetStreams.CreatePair();
        using var certificate = fixture.NodeIdentity.CreateTlsCertificate();
        var accepting = FleetChannelStack.AcceptAsync(serverStream, new FleetChannelServerOptions
        {
            Certificate = certificate, TrustPolicy = fixture.Fleet.Service.TrustedDevices,
        }, token);
        await using var client = await FleetNodeClient.ConnectAsync(clientStream, fixture.NodeIdentity.Fingerprint, fixture.ViewerIdentity, token);
        await using var server = await accepting;
        server.Connection.RegisterRequestHandler(FleetPreviewMethods.Http, async (call, stop) =>
        {
            var request = call.Params!.Value.Deserialize(FleetPreviewJsonContext.Default.FleetPreviewHttpRequest)!;
            var id = request.RequestId;
            if (request.Path == "pending")
                return JsonSerializer.SerializeToElement(new FleetPreviewHttpResponse(200, null, ArtifactContent.MaximumServedBytes), FleetPreviewJsonContext.Default.FleetPreviewHttpResponse);
            // Make the normal race deterministic: the part and its end are queued before the header.
            await call.Connection.SendEventAsync(new(FleetPreviewMethods.HttpChunkEvent, JsonSerializer.SerializeToElement(
                new FleetPreviewHttpChunk(id, request.Path == "out-of-order" ? 1 : 0, "YQ=="), FleetPreviewJsonContext.Default.FleetPreviewHttpChunk)), stop);
            await call.Connection.SendEventAsync(new(FleetPreviewMethods.HttpEndEvent, JsonSerializer.SerializeToElement(
                new FleetPreviewHttpEnd(id, request.Path == "missing-part" ? 2 : 1, request.Path == "cancelled" ? "cancelled" : null),
                FleetPreviewJsonContext.Default.FleetPreviewHttpEnd)), stop);
            return JsonSerializer.SerializeToElement(new FleetPreviewHttpResponse(200, "text/plain", request.Path == "truncated" ? 2 : 1),
                FleetPreviewJsonContext.Default.FleetPreviewHttpResponse);
        });
        server.Connection.Start();

        foreach (var path in new[] { "truncated", "missing-part", "out-of-order", "cancelled" })
            await Assert.ThrowsExactlyAsync<IOException>(() => client.SendPreviewRequestAsync("page", false, path, View, null, token));
        await Assert.ThrowsExactlyAsync<IOException>(() => client.SendPreviewRequestAsync("page", true, "head-with-body", View, null, token));

        // Merely declaring a length reserves it, before any body is allocated or received.
        using (var pending = await client.SendPreviewRequestAsync("page", false, "pending", View, null, token))
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => client.SendPreviewRequestAsync("page", false, "pending", View, null, token));
        }

        // Unread responses share a bounded number of places; disposing or cancelling one returns its place immediately.
        var open = new List<HttpResponseMessage>();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            for (var index = 0; index < FleetNodeService.MaxPreviewRequestsPerChannel; index++)
                open.Add(await client.SendPreviewRequestAsync("page", false, "ok", View, null, index == 0 ? cancelled.Token : token));
            var busy = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync("page", false, "ok", View, null, token));
            Assert.AreEqual(FleetErrorCodes.ServerBusy, busy.Error.Code);
            cancelled.Cancel();
            open[1].Dispose();
            for (var index = 0; index < 2; index++) open.Add(await client.SendPreviewRequestAsync("page", false, "ok", View, null, token));
            Assert.AreEqual("a", await open[^1].Content.ReadAsStringAsync(token));
        }
        finally
        {
            foreach (var response in open) response.Dispose();
        }
    }

    [TestMethod]
    public async Task ADeviceWithPreview_OpensWhatASessionShowed_AndNothingElseOfTheMachine()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await NodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var client = await FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, token);
        await File.WriteAllTextAsync(fixture.Node.Host.CatalogOptions.ConfigPath, "[sandbox]\nall_sessions = \"off\"\n", token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Shows a page"), "create-preview", token);
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-node-preview-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "mockups")).FullName;
            File.WriteAllText(Path.Combine(folder, "home.html"), "<link rel=\"stylesheet\" href=\"css/site.css\"><h1>Home</h1>");
            Directory.CreateDirectory(Path.Combine(folder, "css"));
            File.WriteAllText(Path.Combine(folder, "css", "site.css"), "h1 { color: red }");
            // Larger than a part of an answer: it comes back in several, in their order.
            var picture = new byte[700_000];
            Random.Shared.NextBytes(picture);
            File.WriteAllBytes(Path.Combine(folder, "large.png"), picture);
            File.WriteAllText(Path.Combine(root, "outside.txt"), "outside");
            var preview = fixture.Node.Host.Previews.Show(created.SessionId, folder, "home.html", "home.html");

            // A device the owner took Preview from sees the session and does not open what it showed.
            fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Drive | DevicePermissions.Start);
            var refused = await Assert.ThrowsExactlyAsync<FleetException>(() => client.ListPreviewsAsync(created.SessionId, token));
            Assert.AreEqual(FleetErrorCodes.Forbidden, refused.Error.Code);
            StringAssert.Contains(refused.Error.Message, "preview");
            refused = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "home.html", View, null, token));
            Assert.AreEqual(FleetErrorCodes.Forbidden, refused.Error.Code);

            fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Preview);
            var listed = (await client.ListPreviewsAsync(created.SessionId, token)).Previews.Single();
            Assert.AreEqual((preview.Id, created.SessionId, "home.html", "document", "home.html"), (listed.Id, listed.SessionId, listed.Title, listed.Kind, listed.Entry));

            using (var page = await client.SendPreviewRequestAsync(preview.Id, false, "home.html", View, "text/html", token))
            {
                Assert.AreEqual((HttpStatusCode.OK, "text/html; charset=utf-8"), (page.StatusCode, page.Content.Headers.ContentType?.ToString()));
                StringAssert.Contains(await page.Content.ReadAsStringAsync(token), "<h1>Home</h1>");
            }

            using (var style = await client.SendPreviewRequestAsync(preview.Id, false, "css/site.css", View, null, token))
            {
                Assert.AreEqual((HttpStatusCode.OK, "text/css; charset=utf-8", "h1 { color: red }"),
                    (style.StatusCode, style.Content.Headers.ContentType?.ToString(), await style.Content.ReadAsStringAsync(token)));
            }

            using (var large = await client.SendPreviewRequestAsync(preview.Id, false, "large.png", View, null, token))
            {
                Assert.AreEqual((HttpStatusCode.OK, "image/png", 700_000L), (large.StatusCode, large.Content.Headers.ContentType?.ToString(), large.Content.Headers.ContentLength));
                CollectionAssert.AreEqual(picture, await large.Content.ReadAsByteArrayAsync(token));
            }

            using (var head = await client.SendPreviewRequestAsync(preview.Id, true, "large.png", View, null, token))
                Assert.AreEqual((HttpStatusCode.OK, 700_000L, 0), (head.StatusCode, head.Content.Headers.ContentLength, (await head.Content.ReadAsByteArrayAsync(token)).Length));

            // Nothing outside what the session showed, by a path that climbs, written or encoded.
            foreach (var climbing in new[] { "../outside.txt", "%2e%2e/outside.txt", "css/..%2F..%2Foutside.txt" })
            {
                using var outside = await client.SendPreviewRequestAsync(preview.Id, false, climbing, View, null, token);
                Assert.AreEqual(HttpStatusCode.NotFound, outside.StatusCode, climbing);
            }

            // The caller names a preview and a view of its own computer: no other path is written into a page of the machine.
            foreach (var view in new[] { "/a/short/", "/../", View + "\n", View + "x", "/a/0123456789ABCDEF0123456789abcdef/" })
            {
                var invalid = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "home.html", view, null, token));
                Assert.AreEqual(FleetErrorCodes.InvalidParams, invalid.Error.Code, view);
            }

            var unknown = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(new string('0', 32), false, "home.html", View, null, token));
            Assert.AreEqual(FleetPreviewMethods.NotFound, unknown.Error.Code);
            var none = await Assert.ThrowsExactlyAsync<FleetException>(() => client.ListPreviewsAsync("no-such-session", token));
            Assert.AreEqual(FleetNodeErrorCodes.SessionNotFound, none.Error.Code);

            // A folder that leads elsewhere since the session showed it is not what was shown: nothing of it is given.
            var elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
            File.WriteAllText(Path.Combine(elsewhere, "home.html"), "<h1>Elsewhere</h1>");
            Directory.Move(folder, Path.Combine(root, "moved"));
            var linked = true;
            try { Directory.CreateSymbolicLink(folder, elsewhere); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { linked = false; } // Windows without the right to make links.
            if (linked)
            {
                var moved = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "home.html", View, null, token));
                Assert.AreEqual(FleetPreviewMethods.NotFound, moved.Error.Code);
                Assert.IsNull((await client.ListPreviewsAsync(created.SessionId, token)).Previews.Single().Entry);
                Directory.Delete(folder);
            }

            Directory.Move(Path.Combine(root, "moved"), folder);
            using (var back = await client.SendPreviewRequestAsync(preview.Id, false, "home.html", View, null, token)) Assert.AreEqual(HttpStatusCode.OK, back.StatusCode);

            // An id known before a sandbox was applied must not keep granting access to the page.
            await File.WriteAllTextAsync(fixture.Node.Host.CatalogOptions.ConfigPath, "[sandbox]\nall_sessions = \"strict\"\n", token);
            var blocked = await client.ListPreviewsAsync(created.SessionId, token);
            Assert.AreEqual(true, blocked.Sandboxed);
            Assert.AreEqual(0, blocked.Previews.Count);
            var hidden = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "home.html", View, null, token));
            Assert.AreEqual(FleetPreviewMethods.NotFound, hidden.Error.Code);

            // A session that is deleted shows nothing any more.
            fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Start | DevicePermissions.Preview);
            _ = await client.DeleteSessionAsync(new FleetDeleteSessionParams(created.SessionId, "Shows a page"), cancellationToken: token);
            var gone = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "home.html", View, null, token));
            Assert.AreEqual(FleetPreviewMethods.NotFound, gone.Error.Code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
