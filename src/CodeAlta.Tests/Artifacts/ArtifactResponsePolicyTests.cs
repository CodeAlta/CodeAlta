using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactResponsePolicyTests
{
    [TestMethod]
    public void APage_ReachesItsOwnFilesAndNothingElse()
    {
        var headers = ArtifactResponsePolicy.Build([], "app://codealta");

        Assert.AreEqual(
            "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; " +
            "media-src 'self' data: blob:; connect-src 'self'; worker-src 'self'; child-src 'none'; frame-src 'none'; object-src 'none'; base-uri 'self'; form-action 'none'; " +
            "frame-ancestors app://codealta; webrtc 'block'",
            headers["Content-Security-Policy"]);
        Assert.AreEqual("nosniff", headers["x-content-type-options"]);
        Assert.AreEqual("no-referrer", headers["Referrer-Policy"]);
        Assert.AreEqual("no-store", headers["Cache-Control"]);
        Assert.AreEqual("same-origin", headers["Cross-Origin-Opener-Policy"]);
        Assert.AreEqual("same-origin", headers["Cross-Origin-Resource-Policy"]);
        Assert.AreEqual("off", headers["X-DNS-Prefetch-Control"]);
        foreach (var feature in new[] { "camera", "microphone", "geolocation", "display-capture", "usb", "clipboard-read", "clipboard-write" })
            Assert.Contains(feature + "=()", headers["Permissions-Policy"]);
    }

    [TestMethod]
    public void ATrustedOrigin_IsAddedWhereAPageLoadsOrCalls_AndNowhereElse()
    {
        var policy = ArtifactResponsePolicy.ContentSecurityPolicy(["https://fonts.example.com", "https://cdn.example.com:8443", "https://cdn.example.com:8443"], "http://127.0.0.1:5123");

        const string origins = " https://cdn.example.com:8443 https://fonts.example.com";
        Assert.Contains("script-src 'self' 'unsafe-inline'" + origins + ";", policy);
        Assert.Contains("connect-src 'self'" + origins + ";", policy);
        Assert.Contains("worker-src 'self';", policy, "A worker runs the files of the page, never those of a trusted origin.");
        Assert.Contains("img-src 'self' data: blob:" + origins + ";", policy);
        Assert.Contains("default-src 'none';", policy);
        Assert.Contains("frame-src 'none';", policy, "A trusted origin is never a frame inside the page.");
        Assert.Contains("form-action 'none';", policy);
        Assert.Contains("frame-ancestors http://127.0.0.1:5123;", policy);
    }

    [TestMethod]
    [DataRow("https://cdn.example.com; script-src *")]
    [DataRow("https://cdn.example.com 'unsafe-eval'")]
    [DataRow("http://cdn.example.com")]
    [DataRow("https://*.example.com")]
    [DataRow("https://cdn.example.com/path")]
    [DataRow("*")]
    [DataRow("data:")]
    public void WhatIsNotAnOrigin_NeverEntersAPolicy(string value)
    {
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactResponsePolicy.Build([value], "app://codealta"));
    }

    [TestMethod]
    [DataRow("app://codealta")]
    [DataRow("http://127.0.0.1:5123")]
    [DataRow("http://[::1]:5123")]
    [DataRow("https://example.com")]
    public void TheOnlyOriginThatMayFrameAPage_IsAnOrigin(string ancestor)
        => Assert.Contains("frame-ancestors " + ancestor + ";", ArtifactResponsePolicy.ContentSecurityPolicy([], ancestor));

    [TestMethod]
    [DataRow("*")]
    [DataRow("'self'")]
    [DataRow("data:")]
    [DataRow("https://example.com/path")]
    [DataRow("https://example.com *")]
    [DataRow("https://example.com; script-src *")]
    [DataRow("http://127.0.0.1:0")]
    [DataRow("http://127.0.0.1:99999")]
    [DataRow("http://[not-an-address]:80")]
    [DataRow("")]
    public void WhatIsNotAnOrigin_NeverFramesAPage(string ancestor)
        => Assert.Throws<ArgumentException>(() => ArtifactResponsePolicy.Build([], ancestor));
}
