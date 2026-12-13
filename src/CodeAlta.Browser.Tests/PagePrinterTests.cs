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
}
