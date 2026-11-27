using System.Net;
using System.Net.Sockets;
using System.Text;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Drivers.Cdp;
using CodeAlta.Browser.Launch;

namespace CodeAlta.Browser.Tools;

/// <summary>What a document is printed as.</summary>
internal enum PagePrintKind
{
    /// <summary>A PDF document, as the browser prints the page.</summary>
    Pdf,

    /// <summary>A PNG image of the whole page.</summary>
    Png,
}

/// <summary>
/// Prints one HTML document with a Chromium browser of this computer, started for it alone and without a window. The
/// document is one text that holds everything it shows: it is served to the browser from the loopback, at an address
/// only this print knows, and the browser is let reach nothing else, neither the web, nor a port of this computer, nor
/// a file of its disks, whatever a script of the document asks for. Every connection of that browser goes through a
/// proxy that is the server of the document and answers for it alone: a connection the browser opens ahead of a
/// request, which no gate of requests sees, ends there too.
/// </summary>
internal static class PagePrinter
{
    /// <summary>How long a document has to load, by default.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    // The Chromium browsers, in the order one is chosen.
    private static readonly string[] Preferred = ["edge", "chrome", "chromium", "brave", "chrome-beta", "edge-beta"];

    /// <summary>Finds a Chromium browser of this computer to print with; null when it has none.</summary>
    public static InstalledBrowser? FindBrowser()
    {
        var browsers = BrowserCatalog.Find(BrowserEnvironment.Current()).Where(static browser => browser.Engine == BrowserEngine.Chromium).ToArray();
        return Preferred.Select(id => browsers.FirstOrDefault(browser => browser.Id == id)).FirstOrDefault(static browser => browser is not null) ?? browsers.FirstOrDefault();
    }

    /// <summary>Prints a document.</summary>
    /// <param name="browser">The browser to print with (<see cref="FindBrowser"/>).</param>
    /// <param name="html">The document, as UTF-8.</param>
    /// <param name="kind">What it is printed as.</param>
    /// <param name="timeout">How long the document has to load.</param>
    /// <param name="cancellationToken">A token to stop.</param>
    /// <returns>The bytes of the PDF or of the PNG.</returns>
    /// <exception cref="BrowserLaunchException">The browser did not start.</exception>
    /// <exception cref="BrowserToolException">The document did not load in time.</exception>
    public static async Task<byte[]> PrintAsync(InstalledBrowser browser, ReadOnlyMemory<byte> html, PagePrintKind kind, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(browser);
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-print", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await using var site = new OneDocument(html);
            var proxy = $"127.0.0.1:{site.Address.Port}";
            var launch = await ChromiumLauncher.LaunchAsync(new BrowserLaunchOptions { Executable = browser.ExecutablePath, ProfileDirectory = Path.Combine(folder, "profile"), Headless = true, Proxy = proxy },
                cancellationToken).ConfigureAwait(false);
            await using var connection = await CdpBrowserConnection.ConnectAsync(browser, launch.Endpoint, launch.Process, cancellationToken).ConfigureAwait(false);
            // The one address the browser may ask for is the document: every other request, to the web or to this computer, is refused.
            var address = site.Address;
            await using var context = await connection.CreateContextAsync(new BrowserContextOptions
            {
                Proxy = proxy, GateDocuments = true, GatesLoopback = true,
                Gate = (url, _, _) => new(string.Equals(url.AbsoluteUri, address.AbsoluteUri, StringComparison.Ordinal) ? null : "A print loads its document and nothing else."),
            }, cancellationToken).ConfigureAwait(false);
            var page = await context.NewPageAsync(background: false, cancellationToken).ConfigureAwait(false);
            await page.NavigateAsync(address.AbsoluteUri, timeout, cancellationToken).ConfigureAwait(false);
            return kind == PagePrintKind.Pdf
                ? await page.PrintAsync(new PrintRequest(), cancellationToken).ConfigureAwait(false)
                : await page.ScreenshotAsync(new ScreenshotRequest { Format = "png", FullPage = true }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The profile of a browser that is still closing. */ }
        }
    }

    // One document on the loopback, at an address nobody can guess, for as long as its print lasts. It is also the
    // proxy of the browser that prints it: asked for its document, by its address or by its path, it gives it; asked
    // for anything else, a page of the web or a tunnel to a host, it refuses.
    private sealed class OneDocument : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ReadOnlyMemory<byte> _html;
        private readonly string _path;
        private readonly Task _serving;

        public OneDocument(ReadOnlyMemory<byte> html)
        {
            _html = html;
            _path = $"/{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))}/index.html";
            _listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_path}");
            _serving = ServeAsync();
        }

        public Uri Address { get; }

        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    _ = AnswerAsync(client);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The print ended.
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    // The request line and its headers: no more than a browser sends for one address.
                    var buffer = new byte[8192];
                    var read = 0;
                    while (read < buffer.Length && !Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var count = await stream.ReadAsync(buffer.AsMemory(read), _stop.Token).ConfigureAwait(false);
                        if (count == 0) break;
                        read += count;
                    }

                    var line = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0].Split(' ');
                    var found = line.Length == 3 && line[0] == "GET" && (string.Equals(line[1], _path, StringComparison.Ordinal) || string.Equals(line[1], Address.AbsoluteUri, StringComparison.Ordinal));
                    var body = found ? _html : ReadOnlyMemory<byte>.Empty;
                    var head = $"HTTP/1.1 {(found ? "200 OK" : "403 Forbidden")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n"
                        + "X-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token).ConfigureAwait(false);
                    await stream.WriteAsync(body, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // A browser that went away asks for nothing more.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            await _serving.ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
