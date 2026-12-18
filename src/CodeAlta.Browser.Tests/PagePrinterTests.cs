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

        // 1x1 solid green PNG (#00ff00)
        var greenPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var indexHtml = Encoding.UTF8.GetBytes($$"""
            <!doctype html><html><head><meta charset="utf-8"><title>Dynamic Site</title>
            <style>body { margin: 0; background: #ffffff; } .spacer { height: 2200px; } img { display: block; width: 120px; height: 120px; }</style></head>
            <body>
              <div class="spacer"></div>
              <div id="mount"></div>
              <script>
                fetch("http://127.0.0.1:{{port}}/leak").catch(() => {});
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

        SealedSiteResponse Resolve(string _, string relativePath, string? _2) => relativePath switch
        {
            "index.html" => new SealedSiteResponse(200, "text/html; charset=utf-8", indexHtml),
            "data/info.json" => new SealedSiteResponse(200, "application/json; charset=utf-8", dataJson),
            "img/green.png" => new SealedSiteResponse(200, "image/png", greenPng),
            _ => new SealedSiteResponse(404, null, null),
        };

        var options = new PagePrintOptions { ViewportWidth = 800, ViewportHeight = 600, ColorScheme = "light" };
        var pdf = await PagePrinter.PrintSealedSiteWithBrowserAsync(browser, Resolve, "index.html", PagePrintKind.Pdf, options, TestTime.Seconds(60), CancellationToken.None);
        var png = await PagePrinter.PrintSealedSiteWithBrowserAsync(browser, Resolve, "index.html", PagePrintKind.Png, options, TestTime.Seconds(60), CancellationToken.None);

        await stop.CancelAsync();
        other.Stop();
        await listening;

        Assert.AreEqual("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
        Assert.IsTrue(pdf.Length > 1000);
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
            <style>body { margin: 0; background: #ffffff; } .spacer { height: 1400px; } img, iframe { display: block; border: 0; width: 40px; height: 40px; }</style></head>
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
        Assert.IsTrue(Volatile.Read(ref iframeImgHits) >= 1, "Lazy image inside same-origin iframe must be eagerly loaded before capture.");
        Assert.IsTrue(Volatile.Read(ref missingImgHits) >= 1, "Broken image request must settle without hanging.");
    }
}
