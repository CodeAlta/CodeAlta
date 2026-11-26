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
            "media-src 'self' data: blob:; connect-src 'self'; frame-src 'none'; object-src 'none'; base-uri 'self'; form-action 'none'; " +
            "frame-ancestors app://codealta; webrtc 'block'",
            headers["Content-Security-Policy"]);
        Assert.AreEqual("nosniff", headers["x-content-type-options"]);
        Assert.AreEqual("no-referrer", headers["Referrer-Policy"]);
        Assert.AreEqual("no-store", headers["Cache-Control"]);
        Assert.AreEqual("same-origin", headers["Cross-Origin-Opener-Policy"]);
        Assert.AreEqual("same-origin", headers["Cross-Origin-Resource-Policy"]);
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
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactResponsePolicy.Build([], value == "https://*.example.com" ? "'self' *" : value + " *"));
    }
}
