using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

/// <summary>
/// The headers every file of an artifact is served with, whoever serves it: the window of the desktop application, or
/// the local server that shows an artifact in a browser. A page reaches its own files and nothing else, unless its
/// artifact declared an origin and a person trusted it.
/// </summary>
/// <remarks>
/// A policy is not all of the boundary. No engine holds the <c>webrtc</c> directive yet: the host that shows a page
/// turns peer connections off in its view, or does not show a page that came from outside. And a page shown in a frame
/// without an origin of its own (a frame without <c>allow-same-origin</c>) is not the same origin as its files: that
/// host serves them with the resource policy it needs, not with this one.
/// </remarks>
public static partial class ArtifactResponsePolicy
{
    /// <summary>Builds the response headers of the files of an artifact.</summary>
    /// <param name="trustedOrigins">
    /// The origins the page may reach: those its manifest declares, and only once they are trusted. Each is
    /// <c>https://host</c> or <c>https://host:port</c>.
    /// </param>
    /// <param name="frameAncestor">The only origin that may show the page in a frame, such as <c>app://codealta</c>.</param>
    /// <returns>The headers, by name.</returns>
    /// <exception cref="ArgumentException">A value is not an origin: nothing that is not one is ever written into a policy.</exception>
    public static IReadOnlyDictionary<string, string> Build(IReadOnlyList<string> trustedOrigins, string frameAncestor)
        => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Security-Policy"] = ContentSecurityPolicy(trustedOrigins, frameAncestor),
            // Nothing of the computer is offered to a page, also when a person would allow it in the browser.
            ["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), display-capture=(), usb=(), hid=(), serial=(), bluetooth=(), midi=(), payment=(), clipboard-read=(), clipboard-write=()",
            ["X-Content-Type-Options"] = "nosniff",
            ["Referrer-Policy"] = "no-referrer",
            ["Cross-Origin-Opener-Policy"] = "same-origin",
            ["Cross-Origin-Resource-Policy"] = "same-origin",
            // A page does not make the browser look names up ahead of a navigation that will not happen.
            ["X-DNS-Prefetch-Control"] = "off",
            ["Cache-Control"] = "no-store",
        };

    /// <summary>Builds the Content-Security-Policy of the files of an artifact.</summary>
    /// <param name="trustedOrigins">The origins the page may reach: see <see cref="Build"/>.</param>
    /// <param name="frameAncestor">The only origin that may show the page in a frame.</param>
    /// <returns>The policy.</returns>
    /// <exception cref="ArgumentException">A value is not an origin.</exception>
    public static string ContentSecurityPolicy(IReadOnlyList<string> trustedOrigins, string frameAncestor)
    {
        ArgumentNullException.ThrowIfNull(trustedOrigins);
        ArgumentException.ThrowIfNullOrEmpty(frameAncestor);
        if (!IsOrigin(frameAncestor)) throw new ArgumentException($"'{frameAncestor}' is not an origin.", nameof(frameAncestor));
        foreach (var origin in trustedOrigins)
        {
            if (!ArtifactManifestValidator.IsHttpsOrigin(origin)) throw new ArgumentException($"'{origin}' is not an origin as `https://host` or `https://host:port`.", nameof(trustedOrigins));
        }

        var origins = trustedOrigins.Count == 0 ? string.Empty : " " + string.Join(' ', trustedOrigins.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return string.Join("; ",
            "default-src 'none'",
            // A page is plain HTML, CSS and JavaScript with no build step: its scripts and its styles are also inline.
            $"script-src 'self' 'unsafe-inline'{origins}",
            $"style-src 'self' 'unsafe-inline'{origins}",
            $"img-src 'self' data: blob:{origins}",
            $"font-src 'self' data:{origins}",
            $"media-src 'self' data: blob:{origins}",
            $"connect-src 'self'{origins}",
            // Said, not left to what `script-src` gives them: a worker runs the files of the page, never those of an origin.
            "worker-src 'self'",
            "child-src 'none'",
            "frame-src 'none'",
            "object-src 'none'",
            "base-uri 'self'",
            "form-action 'none'",
            $"frame-ancestors {frameAncestor}",
            "webrtc 'block'");
    }

    // A scheme, a host (a name, an address, an IPv6 address in brackets) and a port that is one: nothing else, and
    // nothing a policy would read as another source.
    private static bool IsOrigin(string value)
    {
        var match = Ancestor().Match(value);
        return match.Success && (!match.Groups["port"].Success || int.Parse(match.Groups["port"].Value, System.Globalization.CultureInfo.InvariantCulture) is >= 1 and <= 65535)
            && (!match.Groups["v6"].Success || System.Net.IPAddress.TryParse(match.Groups["v6"].Value, out _));
    }

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]{0,31}://(?:[A-Za-z0-9.-]{1,253}|\[(?<v6>[0-9A-Fa-f:.]{2,45})\])(?::(?<port>[0-9]{1,5}))?$")]
    private static partial Regex Ancestor();
}
