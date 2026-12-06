using System.Net;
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
    private const string Origin = "http://127.0.0.1:5173";
    private const string View = "/a/0123456789abcdef0123456789abcdef/";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ADeviceWithPreview_OpensWhatASessionShowed_AndNothingElseOfTheMachine()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await NodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var client = await FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, token);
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
            refused = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "", Origin, View, null, null, token));
            Assert.AreEqual(FleetErrorCodes.Forbidden, refused.Error.Code);

            fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Preview);
            var listed = (await client.ListPreviewsAsync(created.SessionId, token)).Previews.Single();
            Assert.AreEqual((preview.Id, created.SessionId, "home.html", "document"), (listed.Id, listed.SessionId, listed.Title, listed.Kind));

            using (var wrapper = await client.SendPreviewRequestAsync(preview.Id, false, "", Origin, View, "text/html", null, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, wrapper.StatusCode);
                StringAssert.Contains(await wrapper.Content.ReadAsStringAsync(token), "<iframe src=\"page/home.html\"");
                StringAssert.Contains(string.Join(", ", wrapper.Headers.GetValues("Content-Security-Policy")), $"frame-src {Origin}{View}page/");
            }

            using (var style = await client.SendPreviewRequestAsync(preview.Id, false, "page/css/site.css", Origin, View, null, "null", token))
            {
                Assert.AreEqual((HttpStatusCode.OK, "text/css; charset=utf-8", "h1 { color: red }"),
                    (style.StatusCode, style.Content.Headers.ContentType?.ToString(), await style.Content.ReadAsStringAsync(token)));
                Assert.AreEqual("null", string.Join(", ", style.Headers.GetValues("Access-Control-Allow-Origin")));
            }

            using (var large = await client.SendPreviewRequestAsync(preview.Id, false, "page/large.png", Origin, View, null, null, token))
            {
                Assert.AreEqual((HttpStatusCode.OK, "image/png", 700_000L), (large.StatusCode, large.Content.Headers.ContentType?.ToString(), large.Content.Headers.ContentLength));
                CollectionAssert.AreEqual(picture, await large.Content.ReadAsByteArrayAsync(token));
            }

            using (var head = await client.SendPreviewRequestAsync(preview.Id, true, "page/large.png", Origin, View, null, null, token))
                Assert.AreEqual((HttpStatusCode.OK, 700_000L, 0), (head.StatusCode, head.Content.Headers.ContentLength, (await head.Content.ReadAsByteArrayAsync(token)).Length));

            // Nothing outside what the session showed, and nothing to a page of a site.
            using (var outside = await client.SendPreviewRequestAsync(preview.Id, false, "page/../outside.txt", Origin, View, null, null, token))
                Assert.AreEqual(HttpStatusCode.NotFound, outside.StatusCode);
            using (var site = await client.SendPreviewRequestAsync(preview.Id, false, "page/css/site.css", Origin, View, null, "https://site.example", token))
                Assert.AreEqual(HttpStatusCode.Forbidden, site.StatusCode);

            // The caller names a preview and the loopback of its own computer: no other address is written into an answer.
            foreach (var (origin, view) in new[] { ("http://site.example", View), ("http://127.0.0.1:5173/x", View), (Origin, "/a/short/"), (Origin, "/../") })
            {
                var invalid = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "", origin, view, null, null, token));
                Assert.AreEqual(FleetErrorCodes.InvalidParams, invalid.Error.Code, origin + view);
            }

            var unknown = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(new string('0', 32), false, "", Origin, View, null, null, token));
            Assert.AreEqual(FleetPreviewMethods.NotFound, unknown.Error.Code);
            var none = await Assert.ThrowsExactlyAsync<FleetException>(() => client.ListPreviewsAsync("no-such-session", token));
            Assert.AreEqual(FleetNodeErrorCodes.SessionNotFound, none.Error.Code);

            // A session that is deleted shows nothing any more.
            fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Start | DevicePermissions.Preview);
            _ = await client.DeleteSessionAsync(new FleetDeleteSessionParams(created.SessionId, "Shows a page"), cancellationToken: token);
            var gone = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "", Origin, View, null, null, token));
            Assert.AreEqual(FleetPreviewMethods.NotFound, gone.Error.Code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
