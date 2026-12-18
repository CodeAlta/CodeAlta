using System.Net;
using System.Net.Sockets;
using System.Text;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Tools;

namespace CodeAlta.Browser.Tests;

/// <summary>One document printed by a browser started for it alone: what comes out, and what the browser is kept from.</summary>
[TestClass]
public sealed class PagePrinterTests
{
    [TestMethod]
    public async Task ADocument_IsPrintedAsAPdfAndAsAPicture_AndTheBrowserReachesNothingElse()
    {
        var browser = BrowserTestHost.Find(BrowserEngine.Chromium);
        if (browser is null)
        {
            Assert.Inconclusive("No Chromium browser is installed on this computer.");
            return;
        }

        // A port of this computer the document tries to reach in every way a page has: none of them may get there.
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var port = ((IPEndPoint)other.LocalEndpoint).Port;
        var reached = 0;
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await other.AcceptTcpClientAsync(stop.Token);
                    Interlocked.Increment(ref reached);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The test ended.
            }
        });
        var html = Encoding.UTF8.GetBytes($$"""
            <!doctype html><html><head><meta charset="utf-8"><title>Printed</title>
            <style>body { background: #2d72d2; color: white; } .tall { height: 3000px; }</style></head>
            <body><h1>Printed — résumé</h1><div class="tall">A page taller than a window.</div>
            <img src="http://127.0.0.1:{{port}}/image.png"><iframe src="http://127.0.0.1:{{port}}/frame"></iframe>
            <script>
              fetch("http://127.0.0.1:{{port}}/fetch").catch(() => {});
              new Image().src = "http://localhost:{{port}}/pixel";
              try { navigator.sendBeacon("http://127.0.0.1:{{port}}/beacon", "x"); } catch { }
            </script></body></html>
            """);

        var pdf = await PagePrinter.PrintAsync(browser, html, PagePrintKind.Pdf, TestTime.Seconds(60), CancellationToken.None);
        var png = await PagePrinter.PrintAsync(browser, html, PagePrintKind.Png, TestTime.Seconds(60), CancellationToken.None);

        Assert.AreEqual("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
        Assert.IsTrue(pdf.Length > 1000);
        CollectionAssert.AreEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8).ToArray());
        // The picture is of the whole page, not of what a window shows of it: its height is in the header of the image.
        var height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        Assert.IsTrue(height >= 3000, $"The picture is {height} pixels high.");

        // A document that leaves for another address is not followed there either.
        var leaving = Encoding.UTF8.GetBytes($$"""<!doctype html><html><body><p>Leaving</p><script>location.href = "http://127.0.0.1:{{port}}/away";</script></body></html>""");
        try
        {
            await PagePrinter.PrintAsync(browser, leaving, PagePrintKind.Png, TestTime.Seconds(30), CancellationToken.None);
        }
        catch (PagePrintException exception) when (exception.InnerException is BrowserToolException { Code: "navigation" } or Cdp.CdpException)
        {
            // The browser may refuse the navigation, but the print must not hang until its deadline.
        }

        await stop.CancelAsync();
        other.Stop();
        await listening;
        Assert.AreEqual(0, Volatile.Read(ref reached), "The browser of a print asks for its document, and for nothing else.");
    }

    [TestMethod]
    public async Task ADocumentThatAsksAQuestion_NeverFinishes_OrIsTooLarge_DoesNotKeepItsPrint()
    {
        var browser = BrowserTestHost.Find(BrowserEngine.Chromium);
        if (browser is null)
        {
            Assert.Inconclusive("No Chromium browser is installed on this computer.");
            return;
        }

        // A question has nobody to answer it: it is dismissed, and the page is printed with what its scripts did after.
        var asking = Encoding.UTF8.GetBytes("""
            <!doctype html><html><body><h1>Asked</h1>
            <script>alert("One"); const answer = confirm("Two"); prompt("Three"); document.body.append(answer ? "accepted" : "dismissed");</script></body></html>
            """);
        var pdf = await PagePrinter.PrintAsync(browser, asking, PagePrintKind.Pdf, TestTime.Seconds(60), CancellationToken.None);
        Assert.AreEqual("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));

        // A page whose script never ends has the time of its print, and no more: the print fails, and says so.
        var endless = Encoding.UTF8.GetBytes("""<!doctype html><html><body><p>Endless</p><script>addEventListener("load", () => { while (true) { } });</script></body></html>""");
        var started = System.Diagnostics.Stopwatch.StartNew();
        var late = await Assert.ThrowsExactlyAsync<PagePrintException>(async () => await PagePrinter.PrintAsync(browser, endless, PagePrintKind.Pdf, TestTime.Seconds(8), CancellationToken.None));
        Assert.IsTrue(started.Elapsed < TestTime.Seconds(45), $"The print took {started.Elapsed.TotalSeconds:0} s. {late.Message}");

        // A page larger than a picture holds is refused before the browser draws it.
        var huge = Encoding.UTF8.GetBytes("""<!doctype html><html><body style="margin:0"><div style="width:9000px;height:9000px">Huge</div></body></html>""");
        var refused = await Assert.ThrowsExactlyAsync<PagePrintException>(async () => await PagePrinter.PrintAsync(browser, huge, PagePrintKind.Png, TestTime.Seconds(60), CancellationToken.None));
        StringAssert.Contains(refused.Message, "pixels");

        // A page that closes itself is printed or not: a failure is the one a print has, never one of the browser's own.
        var closing = Encoding.UTF8.GetBytes("""<!doctype html><html><body><p>Closing</p><script>window.close();</script></body></html>""");
        try
        {
            await PagePrinter.PrintAsync(browser, closing, PagePrintKind.Png, TestTime.Seconds(30), CancellationToken.None);
        }
        catch (PagePrintException)
        {
            // The page went away.
        }

        // The caller that stops a print is told so, as for any other work.
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await PagePrinter.PrintAsync(browser, asking, PagePrintKind.Pdf, TestTime.Seconds(60), stopped.Token));
    }

    [TestMethod]
    public async Task FirstScript_SeesPrintEmulationAndTheClippedBannerViewport()
    {
        var browser = BrowserTestHost.Find(BrowserEngine.Chromium);
        if (browser is null) Assert.Inconclusive("No Chromium browser is installed on this computer.");

        var options = new PagePrintOptions { ViewportWidth = 640, ViewportHeight = 360, ColorScheme = "dark" };
        var html = """
            <!doctype html><body style="margin:0"><script>
              if (innerWidth === 640 && innerHeight === 360 && matchMedia('(prefers-color-scheme: dark)').matches)
                document.body.style.height = '900px';
            </script></body>
            """u8.ToArray();
        var full = await PagePrinter.PrintAsync(browser, html, PagePrintKind.Png, options, TestTime.Seconds(60), CancellationToken.None);
        Assert.AreEqual(900, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(full.AsSpan(20)));

        var bannerHtml = """
            <!doctype html><body style="height:900px"><script>
              new Image().src = `viewport/${innerWidth}/${innerHeight}`;
            </script></body>
            """u8.ToArray();
        var seen = 0;
        SealedSiteResponse Resolve(string _, string path, string? accept)
        {
            if (path == "viewport/640/360") Interlocked.Increment(ref seen);
            return path == "index.html" ? new(200, "text/html", bannerHtml) : new(404, null, null);
        }
        var banner = await PagePrinter.CaptureSealedSiteWithBrowserAsync(browser, Resolve, "index.html", 640, 360, TestTime.Seconds(60), CancellationToken.None);
        Assert.AreEqual(1, Volatile.Read(ref seen));
        Assert.AreEqual(360, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(banner.AsSpan(20)));
    }

    [TestMethod]
    public async Task SealedSite_RequiresOneMatchingHostAndCompleteHeaders_ForBothRequestForms()
    {
        var served = 0;
        await using var site = new PagePrinter.SealedSiteHost((_, path, _) =>
        {
            Interlocked.Increment(ref served);
            return new(200, "text/html\r\nX-Injected: yes", Encoding.ASCII.GetBytes(path));
        });
        var url = site.PageUri("my%20file.png?v=2");
        var host = $"Host: {url.Authority}\r\n";

        async Task<string> SendAsync(string request)
        {
            using var timeout = new CancellationTokenSource(TestTime.Seconds(10));
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, site.Port, timeout.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
            client.Client.Shutdown(SocketShutdown.Send);
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync(timeout.Token);
        }

        var head = await SendAsync($"HEAD {url.AbsoluteUri} HTTP/1.1\r\n{host}\r\n");
        StringAssert.StartsWith(head, "HTTP/1.1 200");
        StringAssert.Contains(head, "Content-Length: 13\r\n");
        StringAssert.EndsWith(head, "\r\n\r\n");
        Assert.IsFalse(head.Contains("X-Injected", StringComparison.Ordinal));
        var get = await SendAsync($"GET {url.PathAndQuery} HTTP/1.1\r\n{host}\r\n");
        StringAssert.EndsWith(get, "\r\n\r\nmy%20file.png");

        foreach (var request in new[]
        {
            $"GET {url.PathAndQuery} HTTP/1.1\r\n\r\n",
            $"GET {url.AbsoluteUri} HTTP/1.1\r\nHost: other.invalid\r\n\r\n",
            $"GET {url.PathAndQuery} HTTP/1.1\r\nHost: other.invalid\r\n{host}\r\n",
            $"GET http://other.invalid{url.PathAndQuery} HTTP/1.1\r\n{host}\r\n",
            $"GET {url.PathAndQuery} HTTP/1.1\r\n{host}",
            $"GET {url.PathAndQuery} HTTP/1.1\r\n{host}Upgrade: websocket\r\n\r\n",
        })
        {
            var response = await SendAsync(request);
            Assert.IsFalse(response.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), request);
        }
        Assert.AreEqual(2, Volatile.Read(ref served));
    }

    [TestMethod]
    public async Task ASealedSite_LoadsDynamicAndLazyImages_WhileBlockingExternalRequests()
    {
        var browser = BrowserTestHost.Find(BrowserEngine.Chromium);
        if (browser is null)
        {
            Assert.Inconclusive("No Chromium browser is installed on this computer.");
            return;
        }

        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var port = ((IPEndPoint)other.LocalEndpoint).Port;
        var reached = 0;
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await other.AcceptTcpClientAsync(stop.Token);
                    Interlocked.Increment(ref reached);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        });

        // A 1x1 green PNG.
        var greenPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var indexHtml = Encoding.UTF8.GetBytes($$"""
            <!doctype html><html><head><meta charset="utf-8"><title>Dynamic Site</title>
            <style>body { margin: 0; background: #ffffff; } .spacer { height: 2200px; } img { display: block; width: 120px; height: 120px; }</style></head>
            <body>
              <div class="spacer"></div>
              <div id="mount"></div>
              <script>
                fetch("http://127.0.0.1:{{port}}/leak").catch(() => {});
                try { new WebSocket("ws://127.0.0.1:{{port}}/socket"); } catch { }
                new Worker("worker.js");
                // Keep the data request in flight beyond the first few paint frames.
                let frames = 0;
                requestAnimationFrame(function tick() {
                  if (++frames < 8) requestAnimationFrame(tick);
                  else fetch("release");
                });
                fetch("data/info.json").then(r => r.json()).then(info => {
                  const img = document.createElement("img");
                  img.loading = "lazy";
                  img.src = info.image;
                  document.getElementById("mount").appendChild(img);
                });
              </script>
            </body></html>
            """);
        var dataJson = Encoding.UTF8.GetBytes("""{"image":"img/green.png"}""");

        using var release = new ManualResetEventSlim();
        SealedSiteResponse Resolve(string _, string relativePath, string? _2)
        {
            if (relativePath == "release") release.Set();
            if (relativePath == "data/info.json" && !release.Wait(TestTime.Seconds(3)))
                return new(500, null, null);
            return relativePath switch
            {
                "index.html" => new(200, "text/html; charset=utf-8", indexHtml),
                "worker.js" => new(200, "text/javascript", Encoding.UTF8.GetBytes($"fetch('http://127.0.0.1:{port}/worker')")),
                "data/info.json" => new(200, "application/json; charset=utf-8", dataJson),
                "img/green.png" => new(200, "image/png", greenPng),
                _ => new(404, null, null),
            };
        }

        var options = new PagePrintOptions { ViewportWidth = 800, ViewportHeight = 600, ColorScheme = "light" };
        var pdf = await PagePrinter.PrintSealedSiteWithBrowserAsync(browser, Resolve, "index.html", PagePrintKind.Pdf, options, TestTime.Seconds(60), CancellationToken.None);
        release.Reset();
        var png = await PagePrinter.PrintSealedSiteWithBrowserAsync(browser, Resolve, "index.html", PagePrintKind.Png, options, TestTime.Seconds(60), CancellationToken.None);

        await stop.CancelAsync();
        other.Stop();
        await listening;

        Assert.AreEqual("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
        Assert.IsTrue(pdf.AsSpan().IndexOf("/Subtype /Image"u8) >= 0, "The PDF must contain the image from the delayed data request.");
        Assert.AreEqual(0, Volatile.Read(ref reached), "Sealed site print must never reach external ports.");
        CollectionAssert.AreEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8).ToArray());
        var height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        Assert.IsTrue(height >= 2320, $"Expected full-page height >= 2320, got {height}.");
    }

    [TestMethod]
    public async Task ASealedSite_AppliesEmulationBeforeLoad_EnforcesProxyHostIsolation_AndSettlesShadowIframeAndBrokenImages()
    {
        var browser = BrowserTestHost.Find(BrowserEngine.Chromium);
        if (browser is null)
        {
            Assert.Inconclusive("No Chromium browser is installed on this computer.");
            return;
        }

        var greenPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var indexHtml = Encoding.UTF8.GetBytes("""
            <!doctype html><html><head><meta charset="utf-8"><title>Sealed Site Checks</title>
            <style>body { margin: 0; background: #ffffff; } .spacer { height: 6000px; } img, iframe { display: block; border: 0; width: 40px; height: 40px; }</style></head>
            <body>
              <div id="init-check"></div>
              <div class="spacer"></div>
              <img src="img/missing.png" alt="broken">
              <div id="shadow-host"></div>
              <iframe loading="lazy" src="frame.html"></iframe>
              <script>
                const initOk = window.matchMedia('(prefers-color-scheme: light)').matches
                  && window.innerWidth === 960
                  && window.innerHeight === 640;
                if (initOk) fetch('probe/init-ok').catch(() => {});

                fetch('http://evil.com' + location.pathname)
                  .then(r => { if (r.status === 403) fetch('probe/evil-blocked').catch(() => {}); })
                  .catch(() => { fetch('probe/evil-blocked').catch(() => {}); });

                const host = document.getElementById('shadow-host');
                const shadow = host.attachShadow({ mode: 'open' });
                const simg = document.createElement('img');
                simg.loading = 'lazy';
                simg.src = 'img/shadow.png?v=1';
                shadow.appendChild(simg);
                // Render a second batch two frames after the first lazy image becomes eager.
                window.__codealtaPreparePrint = () => {
                  const next = shadow.querySelector('img[src="img/next.png"]');
                  if (!next || !next.complete || !next.naturalWidth) document.body.style.width = '2000px';
                };
                new MutationObserver(() => requestAnimationFrame(() => requestAnimationFrame(() => {
                  const next = new Image();
                  next.loading = 'lazy';
                  next.src = 'img/next.png';
                  shadow.appendChild(next);
                }))).observe(simg, { attributes: true, attributeFilter: ['loading'] });
              </script>
            </body></html>
            """);
        var frameHtml = Encoding.UTF8.GetBytes("""
            <!doctype html><html><body style="margin:0">
              <img loading="lazy" src="img/iframe.png" style="display:block;width:40px;height:40px">
            </body></html>
            """);

        var indexHits = 0;
        var initOkHits = 0;
        var evilBlockedHits = 0;
        var shadowImgHits = 0;
        var nextImgHits = 0;
        var iframeImgHits = 0;
        var missingImgHits = 0;

        SealedSiteResponse Resolve(string _, string relativePath, string? _2)
        {
            switch (relativePath)
            {
                case "index.html":
                    Interlocked.Increment(ref indexHits);
                    return new SealedSiteResponse(200, "text/html; charset=utf-8", indexHtml);
                case "frame.html":
                    return new SealedSiteResponse(200, "text/html; charset=utf-8", frameHtml);
                case "img/shadow.png":
                    Interlocked.Increment(ref shadowImgHits);
                    return new SealedSiteResponse(200, "image/png", greenPng);
                case "img/next.png":
                    Interlocked.Increment(ref nextImgHits);
                    return new SealedSiteResponse(200, "image/png", greenPng);
                case "img/iframe.png":
                    Interlocked.Increment(ref iframeImgHits);
                    return new SealedSiteResponse(200, "image/png", greenPng);
                case "img/missing.png":
                    Interlocked.Increment(ref missingImgHits);
                    return new SealedSiteResponse(404, null, null);
                case "probe/init-ok":
                    Interlocked.Increment(ref initOkHits);
                    return new SealedSiteResponse(200, "text/plain; charset=utf-8", "ok"u8.ToArray());
                case "probe/evil-blocked":
                    Interlocked.Increment(ref evilBlockedHits);
                    return new SealedSiteResponse(200, "text/plain; charset=utf-8", "ok"u8.ToArray());
                default:
                    return new SealedSiteResponse(404, null, null);
            }
        }

        var options = new PagePrintOptions { ViewportWidth = 960, ViewportHeight = 640, ColorScheme = "light" };
        var png = await PagePrinter.PrintSealedSiteWithBrowserAsync(browser, Resolve, "index.html", PagePrintKind.Png, options, TestTime.Seconds(60), CancellationToken.None);

        CollectionAssert.AreEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8).ToArray());
        var width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        Assert.AreEqual(960, width, $"Expected viewport width 960, got {width}.");
        Assert.AreEqual(1, Volatile.Read(ref indexHits), "Proxy must not serve index.html for another host such as http://evil.com.");
        Assert.AreEqual(1, Volatile.Read(ref initOkHits), "ColorScheme and viewport emulation must apply before initial script execution.");
        Assert.AreEqual(1, Volatile.Read(ref evilBlockedHits), "Cross-host proxy request with the secret prefix must be blocked.");
        Assert.IsTrue(Volatile.Read(ref shadowImgHits) >= 1, "Lazy image inside open shadow DOM must be eagerly loaded before capture.");
        Assert.IsTrue(Volatile.Read(ref nextImgHits) >= 1, "The second batch of off-screen images must load before capture.");
        Assert.IsTrue(Volatile.Read(ref iframeImgHits) >= 1, "Lazy image inside same-origin iframe must be eagerly loaded before capture.");
        Assert.IsTrue(Volatile.Read(ref missingImgHits) >= 1, "Broken image request must settle without hanging.");
    }
}
