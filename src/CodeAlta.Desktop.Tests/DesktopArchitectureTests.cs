using CodeAlta.Desktop;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopArchitectureTests
{
    internal static string SourceRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CodeAlta.slnx"))) directory = directory.Parent;
            return directory?.FullName ?? throw new AssertFailedException("Cannot find source root.");
        }
    }

    [TestMethod]
    public void DesktopAssembly_HasNoTerminalOrHostCompositionReferences()
    {
        var assembly = typeof(DesktopApplication).Assembly;
        Assert.AreEqual("alta", assembly.GetName().Name);
        foreach (var reference in assembly.GetReferencedAssemblies())
        {
            // The desktop logs, and its built-in plugin declares its alta commands as every plugin does.
            if (reference.Name!.StartsWith("XenoAtom", StringComparison.Ordinal))
                Assert.IsTrue(reference.Name is "XenoAtom.Logging" or "XenoAtom.CommandLine", $"Desktop references no terminal presentation library: {reference.Name}.");
            if (reference.Name.StartsWith("CodeAlta", StringComparison.Ordinal))
                Assert.IsTrue(reference.Name is "CodeAlta.Catalog" or "CodeAlta.Agent" or "CodeAlta.Hosting" or "CodeAlta.Orchestration" or "CodeAlta.LiveTool" or "CodeAlta.Plugins" or "CodeAlta.Plugins.Abstractions" or "CodeAlta.Plugin.Mcp" or "CodeAlta.Plugin.Git" or "CodeAlta.Plugin.Jira" or "CodeAlta.Plugin.Statistics"
                    // The artifacts: the format, the service the window and the commands go through, and the built-in
                    // plugin that brings the page type.
                    or "CodeAlta.Artifacts.Format" or "CodeAlta.Artifacts" or "CodeAlta.Plugin.Artifacts" or "CodeAlta.Plugin.DesignSystem" or "CodeAlta.Plugin.Slides"
                    // The built-in plugin that keeps artifacts in the drives of the user.
                    or "CodeAlta.Plugin.ArtifactDrives"
                    // The pseudonymization of confidential sessions, a plugin of the window.
                    or "CodeAlta.Plugin.Pseudonymizer" or "CodeAlta.Pseudonymization"
                    or "CodeAlta.Plugin.Mobile" or "CodeAlta.Plugin.Browser" or "CodeAlta.Plugin.Acp" or "CodeAlta.Acp" or "CodeAlta.Plugin.CopilotSdk" or "CodeAlta.Plugin.CodexCli" or "CodeAlta.CodexAppServer" or "CodeAlta.NativeEngines" or "CodeAlta.Search"
                    // The desktop executable is also the sandbox worker of its sessions (--sandbox-worker).
                    or "CodeAlta.Sandbox"
                    // The automation engine, which CodeAlta Node runs too.
                    or "CodeAlta.Automations"
                    // The sessions of the paired machines, through the client of their node API.
                    or "CodeAlta.Fleet" or "CodeAlta.Fleet.Protocol"
                    // The update of the fleet: the hashes of the feed an owner's computer signs, and why a feed was refused.
                    or "CodeAlta.Fleet.Update"
                    // The model host of this computer: llama.cpp, its models and servers.
                    or "CodeAlta.ModelServers"
                    // The safe file operations every project shares.
                    or "CodeAlta.Core"
                    // The vaults of Settings > Secrets, the verification of the user and the sign-ins of websites.
                    or "CodeAlta.Credentials"
                    // What the desktop answers the fill_login tool of a session's browser: the values of a sign-in, or why not.
                    // The driver of the built-in browser: the desktop drives its own views through the interfaces of the browser library.
                    or "CodeAlta.Browser", reference.Name);
            Assert.AreNotEqual("altatui", reference.Name);
        }
    }

    [TestMethod]
    public void DesktopToolPackage_IsPackedPerRuntimeWithoutPrebuiltShims()
    {
        // One package for every runtime carried the native libraries of all of them (230 MB in 1.0.0). Its
        // prebuilt macOS shim was also unsigned, and macOS kills an unsigned arm64 executable when it starts.
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(SourceRoot, "CodeAlta", "CodeAlta.csproj"));
        var runtimes = project.Descendants("RuntimeIdentifiers").Single().Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        CollectionAssert.AreEquivalent(new[] { "win-x64", "win-arm64", "osx-x64", "osx-arm64", "linux-x64", "linux-arm64" }, runtimes);
        Assert.IsFalse(project.Descendants("PackAsToolShimRuntimeIdentifiers").Any());
    }

    [TestMethod]
    public void DesktopManifest_DeclaresPerMonitorDpiAwareness()
    {
        // Without it Windows renders the window at 96 DPI and stretches the picture: blurred above 100% scaling.
        var manifest = File.ReadAllText(Path.Combine(SourceRoot, "CodeAlta", "app.manifest"));
        StringAssert.Contains(manifest, "<dpiAwareness xmlns=\"http://schemas.microsoft.com/SMI/2016/WindowsSettings\">PerMonitorV2, PerMonitor</dpiAwareness>");
    }
}
