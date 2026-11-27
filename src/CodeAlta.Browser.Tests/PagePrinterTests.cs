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
        catch (Exception exception) when (exception is BrowserToolException or InvalidOperationException)
        {
            // A page that went nowhere may not print: what matters is that nothing was reached.
        }

        await stop.CancelAsync();
        other.Stop();
        await listening;
        Assert.AreEqual(0, Volatile.Read(ref reached), "The browser of a print asks for its document, and for nothing else.");
    }
}
