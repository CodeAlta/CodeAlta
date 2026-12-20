using System.Text;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Scenes;
using CodeAlta.Catalog.Skills;
using CodeAlta.Desktop;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Scenes;
using CodeAlta.Desktop.Settings;
using CodeAlta.LiveTool;
using NeoAstra;

namespace CodeAlta.Desktop.Tests.Scenes;

[TestClass]
public sealed class ScenesDesktopTests
{
    private const string CleanSvg =
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 160 90"><rect width="160" height="90" fill="#102030"/><circle cx="80" cy="45" r="20" fill="#33ccff"/></svg>""";

    private const string MaliciousSvg =
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 160 90"><script>alert(1)</script><circle cx="80" cy="45" r="20" onload="evil()" fill="#33ccff"/></svg>""";

    private static readonly byte[] MinimalWebp = CreateValidWebp();

    private static byte[] CreateValidWebp()
    {
        using var bitmap = new SkiaSharp.SKBitmap(16, 9);
        bitmap.Erase(new SkiaSharp.SKColor(16, 32, 48));
        using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Webp, 80);
        return data.ToArray();
    }

    [TestMethod]
    public async Task DesktopSceneResources_ServesSanitizedSvg_WithStrictHeaders_AndRevokesTokens()
    {
        using var env = new SceneTestEnv();
        var sceneDir = Path.Combine(env.CatalogOptions.ScenesRoot, "sample");
        Directory.CreateDirectory(sceneDir);
        var svgPath = Path.Combine(sceneDir, "backdrop.svg");
        await File.WriteAllTextAsync(svgPath, CleanSvg);
        await File.WriteAllBytesAsync(Path.Combine(sceneDir, "preview.webp"), MinimalWebp);
        await File.WriteAllTextAsync(Path.Combine(sceneDir, "scene.json"), """
            {
              "schemaVersion": 1,
              "name": "Sample SVG",
              "preview": "preview.webp",
              "appearance": { "preferredTheme": "dark", "tone": "dark" },
              "image": { "src": "backdrop.svg" }
            }
            """);

        // Malicious SVG is rejected fail-closed at discovery time.
        var badDir = Path.Combine(env.CatalogOptions.ScenesRoot, "bad-svg");
        Directory.CreateDirectory(badDir);
        await File.WriteAllTextAsync(Path.Combine(badDir, "backdrop.svg"), MaliciousSvg);
        await File.WriteAllBytesAsync(Path.Combine(badDir, "preview.webp"), MinimalWebp);
        await File.WriteAllTextAsync(Path.Combine(badDir, "scene.json"), """
            {
              "schemaVersion": 1,
              "name": "Bad SVG",
              "preview": "preview.webp",
              "appearance": { "preferredTheme": "dark", "tone": "dark" },
              "image": { "src": "backdrop.svg" }
            }
            """);
        Assert.IsNull(await env.Store.ResolveAsync("global:bad-svg", SpaceDescriptor.DefaultId, null, CancellationToken.None));

        var entry = await env.Store.ResolveAsync("global:sample", SpaceDescriptor.DefaultId, null, CancellationToken.None);
        Assert.IsNotNull(entry);

        var resources = new DesktopSceneResources();
        var url = resources.Publish(entry, SceneAssetRole.Image);
        Assert.IsNotNull(url);
        StringAssert.StartsWith(url!, DesktopSceneResources.Prefix);

        static NeoResourceRequest Req(string path, string method)
            => new(new Uri("app://codealta" + path), method, new Dictionary<string, string>(), null, NeoResourceKind.Image, false, ReadOnlyMemory<byte>.Empty);

        var getResponse = resources.GetResponse(Req(url!, "GET"));
        Assert.IsNotNull(getResponse);
        Assert.AreEqual(200, getResponse.StatusCode);
        Assert.AreEqual("image/svg+xml; charset=utf-8", getResponse.MimeType);
        Assert.AreEqual("nosniff", getResponse.Headers["X-Content-Type-Options"]);
        Assert.AreEqual("default-src 'none'; sandbox", getResponse.Headers["Content-Security-Policy"]);
        StringAssert.Contains(getResponse.Headers["Cache-Control"], "private");

        var body = Encoding.UTF8.GetString(getResponse.Bytes.Span);
        Assert.IsFalse(body.Contains("<script", StringComparison.OrdinalIgnoreCase), "Sanitizer must never emit script tags.");
        StringAssert.Contains(body, "<circle");

        // HEAD returns headers with empty body.
        var headResponse = resources.GetResponse(Req(url!, "HEAD"));
        Assert.IsNotNull(headResponse);
        Assert.AreEqual(200, headResponse.StatusCode);
        Assert.AreEqual(0, headResponse.Bytes.Length);

        // POST is refused with 405.
        var postResponse = resources.GetResponse(Req(url!, "POST"));
        Assert.IsNotNull(postResponse);
        Assert.AreEqual(405, postResponse.StatusCode);

        // Unknown token returns explicit 404 (not null/SPA fallback).
        var missing = resources.GetResponse(Req("/_scenes/unknown-token", "GET"));
        Assert.IsNotNull(missing);
        Assert.AreEqual(404, missing.StatusCode);

        // Revocation invalidates previously issued tokens.
        resources.RevokeScene("global:sample");
        var revoked = resources.GetResponse(Req(url!, "GET"));
        Assert.IsNotNull(revoked);
        Assert.AreEqual(404, revoked.StatusCode);
    }

    [TestMethod]
    public void DesktopPreferences_RoundTripsAndClampsScenePreferences()
    {
        using var env = new SceneTestEnv();
        var defaults = DesktopPreferences.Load(env.DataRoot);
        Assert.AreEqual("none", defaults.Scene);
        Assert.IsTrue(defaults.MatchSceneTheme);
        Assert.AreEqual("auto", defaults.SceneMotion);
        Assert.IsFalse(defaults.SceneCustomOpacity);
        Assert.AreEqual(84, defaults.SceneTimelineOpacity);
        Assert.AreEqual(88, defaults.ScenePromptOpacity);

        var updated = defaults with
        {
            Scene = "builtin:aurora-drift",
            MatchSceneTheme = false,
            SceneMotion = "off",
            SceneCustomOpacity = true,
            SceneTimelineOpacity = 74,
            ScenePromptOpacity = 86,
        };
        updated.Save(env.DataRoot);

        var reloaded = DesktopPreferences.Load(env.DataRoot);
        Assert.AreEqual("builtin:aurora-drift", reloaded.Scene);
        Assert.IsFalse(reloaded.MatchSceneTheme);
        Assert.AreEqual("off", reloaded.SceneMotion);
        Assert.IsTrue(reloaded.SceneCustomOpacity);
        Assert.AreEqual(74, reloaded.SceneTimelineOpacity);
        Assert.AreEqual(86, reloaded.ScenePromptOpacity);

        // Out-of-bounds values in preferences.json fall back to safe defaults on load.
        File.WriteAllText(Path.Combine(env.DataRoot, "preferences.json"),
            """{"scene":"global:test","sceneMotion":"bogus","sceneTimelineOpacity":5,"scenePromptOpacity":150}""");
        var clamped = DesktopPreferences.Load(env.DataRoot);
        Assert.AreEqual("global:test", clamped.Scene);
        Assert.AreEqual("auto", clamped.SceneMotion);
        Assert.AreEqual(84, clamped.SceneTimelineOpacity);
        Assert.AreEqual(88, clamped.ScenePromptOpacity);
    }

    [TestMethod]
    public void DesktopCommandLine_ParsesNoScenesFlag_AndRejectsWithExit()
    {
        Assert.IsTrue(DesktopCommandLine.TryParse(["--no-scenes"], static _ => true, static _ => false, out var opts, out var err), err);
        Assert.IsNotNull(opts);
        Assert.IsTrue(opts.NoScenes);

        Assert.IsTrue(DesktopCommandLine.TryParse(["--dev", "--no-scenes"], static _ => true, static _ => false, out var devOpts, out var devErr), devErr);
        Assert.IsNotNull(devOpts);
        Assert.IsTrue(devOpts.Developer);
        Assert.IsTrue(devOpts.NoScenes);

        Assert.IsFalse(DesktopCommandLine.TryParse(["--exit", "--no-scenes"], static _ => true, static _ => false, out _, out _));
    }

    [TestMethod]
    public void AltaSandboxGate_AllowsOnlyReadOnlySceneCommands()
    {
        Assert.IsTrue(AltaSandboxGate.Allows("alta scene list"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta scene show"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta scene current"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta scene validate"));

        Assert.IsFalse(AltaSandboxGate.Allows("alta scene create"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene update"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene asset set"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene capture"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene delete"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene preview"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene apply"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene motion"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene export"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta scene import"));
    }

    [TestMethod]
    public async Task ScenesRpc_ListsResolvesSelectsApprovesAndWatches()
    {
        using var env = new SceneTestEnv();
        var project = await env.Projects.EnsurePersistedAsync(new ProjectDescriptor
        {
            Id = "019da767-146f-72c2-8781-b1ca95dedf11",
            Name = "TestProject",
            Slug = "test-project",
            ProjectPath = env.ProjectRoot,
        });
        var builtInDir = Path.Combine(env.BuiltInScenesRoot, "calm-grid");
        Directory.CreateDirectory(builtInDir);
        await File.WriteAllBytesAsync(Path.Combine(builtInDir, "preview.webp"), MinimalWebp);
        await File.WriteAllTextAsync(Path.Combine(builtInDir, "scene.json"), """
            {
              "schemaVersion": 1,
              "name": "Calm Grid",
              "preview": "preview.webp",
              "fill": "#0d1522",
              "appearance": { "preferredTheme": "dark", "preferredColorScheme": "blueprint", "tone": "dark" }
            }
            """);

        // Project custom shader scene requires approval until approved by SHA-256.
        var customDir = Path.Combine(env.ProjectRoot, ".alta", "scenes", "my-shader");
        Directory.CreateDirectory(customDir);
        await File.WriteAllBytesAsync(Path.Combine(customDir, "preview.webp"), MinimalWebp);
        await File.WriteAllTextAsync(Path.Combine(customDir, "shader.frag"),
            "void main() { gl_FragColor = vec4(0.1, 0.2, 0.3, 1.0); }");
        await File.WriteAllTextAsync(Path.Combine(customDir, "scene.json"), """
            {
              "schemaVersion": 1,
              "name": "My Shader",
              "preview": "preview.webp",
              "appearance": { "preferredTheme": "dark", "tone": "dark" },
              "shader": { "preset": "custom", "src": "shader.frag" }
            }
            """);

        // Repo appearance in .alta/config.toml starts unapproved.
        env.ConfigStore.SaveProjectAppearance(env.ProjectRoot, new ScopedAppearance { Scene = "project:my-shader" });

        var service = new ScenesService(env.Store, env.Epoch);
        var stale = await service.ListAsync(new("wrong-epoch", null, null), CancellationToken.None);
        Assert.AreEqual("stale_epoch", stale.Status);

        var listed = await service.ListAsync(new(env.Epoch, SpaceDescriptor.DefaultId, project.Id), CancellationToken.None);
        Assert.AreEqual("ok", listed.Status);
        Assert.HasCount(2, listed.Scenes);

        var shaderScene = listed.Scenes.Single(static s => s.Id == "my-shader");
        Assert.IsFalse(shaderScene.Trusted);
        Assert.IsNotNull(shaderScene.PreviewUrl);
        StringAssert.StartsWith(shaderScene.PreviewUrl!, DesktopSceneResources.Prefix);

        // Read shader source via RPC.
        var source = await service.ShaderSourceAsync(new(env.Epoch, shaderScene.Ref, SpaceDescriptor.DefaultId, project.Id), CancellationToken.None);
        Assert.AreEqual("ok", source.Status);
        StringAssert.Contains(source.Source!, "gl_FragColor");
        Assert.AreEqual(shaderScene.CustomShaderSha256, source.Sha256);

        // Approve custom shader and verify trust transitions to trusted.
        var approvedShader = await service.ApproveAsync(new(env.Epoch, "custom-shader", shaderScene.CustomShaderSha256, project.Id, shaderScene.Ref, SpaceDescriptor.DefaultId), CancellationToken.None);
        Assert.AreEqual("ok", approvedShader.Status);

        var listedAfterApprove = await service.ListAsync(new(env.Epoch, SpaceDescriptor.DefaultId, project.Id), CancellationToken.None);
        Assert.IsTrue(listedAfterApprove.Scenes.Single(static s => s.Id == "my-shader").Trusted);

        // Modifying shader.frag invalidates approval immediately.
        await File.WriteAllTextAsync(Path.Combine(customDir, "shader.frag"),
            "void main() { gl_FragColor = vec4(0.2, 0.3, 0.4, 1.0); }");
        var listedAfterEdit = await service.ListAsync(new(env.Epoch, SpaceDescriptor.DefaultId, project.Id), CancellationToken.None);
        Assert.IsFalse(listedAfterEdit.Scenes.Single(static s => s.Id == "my-shader").Trusted);

        // Resolve shows unapproved repo appearance until approved.
        var resolvedBefore = await service.ResolveAsync(new(env.Epoch, SpaceDescriptor.DefaultId, project.Id, null), CancellationToken.None);
        Assert.AreEqual("ok", resolvedBefore.Status);
        Assert.IsNotNull(resolvedBefore.ProjectRepo);
        Assert.IsFalse(resolvedBefore.ProjectRepoApproved);

        var approvedRepo = await service.ApproveAsync(new(env.Epoch, "repo-appearance", resolvedBefore.ProjectRepoDigest, project.Id, null, SpaceDescriptor.DefaultId), CancellationToken.None);
        Assert.AreEqual("ok", approvedRepo.Status);

        var resolvedAfter = await service.ResolveAsync(new(env.Epoch, SpaceDescriptor.DefaultId, project.Id, null), CancellationToken.None);
        Assert.IsTrue(resolvedAfter.ProjectRepoApproved);

        // Ephemeral session preview + ForgetSession.
        var previewSet = await service.SetSelectionAsync(
            new(env.Epoch, "session", SessionId: "sess-1", Scene: "builtin:calm-grid"), CancellationToken.None);
        Assert.AreEqual("ok", previewSet.Status);
        var resolvedPreview = await service.ResolveAsync(new(env.Epoch, SpaceDescriptor.DefaultId, project.Id, "sess-1"), CancellationToken.None);
        Assert.AreEqual("builtin:calm-grid", resolvedPreview.SessionPreview);

        env.Store.ForgetSession("sess-1");
        var resolvedCleared = await service.ResolveAsync(new(env.Epoch, SpaceDescriptor.DefaultId, project.Id, "sess-1"), CancellationToken.None);
        Assert.IsNull(resolvedCleared.SessionPreview);
    }

    [TestMethod]
    public async Task AltaSceneCommands_CreateValidatePreviewApplyMotionAndRefuseCaptureWhenReviewed()
    {
        using var env = new SceneTestEnv();
        var project = await env.Projects.EnsurePersistedAsync(new ProjectDescriptor
        {
            Id = "019da767-146f-72c2-8781-b1ca95dedf11",
            Name = "TestProject",
            Slug = "test-project",
            ProjectPath = env.ProjectRoot,
        });
        var desktopSettings = new DesktopSettings(
            DesktopSettingsCatalog.Load(),
            DesktopSettingBindings.Create(new DesktopSettingSources { Config = env.ConfigStore, Shell = env.Shell }));
        var altaScenes = new DesktopAltaScenes(env.Store);

        var services = new AltaServiceCollection()
            .Add(env.CatalogOptions)
            .Add(env.Projects)
            .Add(env.Spaces)
            .Add<IAltaSettings>(desktopSettings)
            .Add<IAltaScenes>(altaScenes)
            .Add(new AltaCommandReviewPolicy(AcceptsCommands: false));
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, services);

        var caller = new AltaCallerIdentity
        {
            Kind = "agent",
            SourceSessionId = "sess-live",
            SourceProjectId = project.Id,
        };

        // 1. Create a global scene via alta scene create.
        var created = await dispatcher.InvokeAsync(
            ["scene", "create", "my-glow", "--scope", "global", "--stdin"],
            stdin: """{"schemaVersion":1,"name":"My Glow","appearance":{"preferredTheme":"dark","tone":"dark"},"shader":{"preset":"aurora"}}""",
            caller: caller);
        Assert.AreEqual(0, created.ExitCode, created.Stderr + created.Stdout);
        StringAssert.Contains(created.Stdout, "global:my-glow");

        // 2. List & show the scene.
        var listed = await dispatcher.InvokeAsync(["scene", "list"], caller: caller);
        Assert.AreEqual(0, listed.ExitCode, listed.Stderr);
        StringAssert.Contains(listed.Stdout, "global:my-glow");

        // 3. Preview in current session & inspect via current.
        var previewed = await dispatcher.InvokeAsync(["scene", "preview", "global:my-glow"], caller: caller);
        Assert.AreEqual(0, previewed.ExitCode, previewed.Stderr);
        var current = await dispatcher.InvokeAsync(["scene", "current"], caller: caller);
        Assert.AreEqual(0, current.ExitCode, current.Stderr);
        StringAssert.Contains(current.Stdout, "global:my-glow");
        StringAssert.Contains(current.Stdout, "\"sceneSource\":\"session\"");

        // 4. Global apply routes through IAltaSettings and updates DesktopPreferences.
        var applied = await dispatcher.InvokeAsync(["scene", "apply", "global:my-glow", "--scope", "global"], caller: caller);
        Assert.AreEqual(0, applied.ExitCode, applied.Stderr);
        Assert.AreEqual("global:my-glow", env.Shell.Preferences.Scene);

        // 5. Motion routes through IAltaSettings.
        var paused = await dispatcher.InvokeAsync(["scene", "motion", "off"], caller: caller);
        Assert.AreEqual(0, paused.ExitCode, paused.Stderr);
        Assert.AreEqual("off", env.Shell.Preferences.SceneMotion);

        // 6. Capture is refused when command review policy forbids host browser execution.
        var captured = await dispatcher.InvokeAsync(["scene", "capture", "global:my-glow"], caller: caller);
        Assert.AreNotEqual(0, captured.ExitCode, "scene capture must be refused when AcceptsCommands is false.");

        // 7. Delete cleans up.
        var deleted = await dispatcher.InvokeAsync(["scene", "delete", "global:my-glow"], caller: caller);
        Assert.AreEqual(0, deleted.ExitCode, deleted.Stderr);
        Assert.IsFalse(Directory.Exists(Path.Combine(env.CatalogOptions.ScenesRoot, "my-glow")));
    }

    [TestMethod]
    public async Task DesktopBuiltInSkill_CodeAltaScenes_ExistsOnlyInDesktopRoot()
    {
        var desktopRoot = DesktopSceneStore.ResolveDesktopBuiltInSkillsRoot();
        Assert.IsNotNull(desktopRoot, "Desktop built-in skills root should be discoverable.");
        Assert.IsTrue(File.Exists(Path.Combine(desktopRoot, "codealta-scenes", "SKILL.md")),
            "codealta-scenes/SKILL.md should exist in the Desktop built-in skills root.");

        using var env = new SceneTestEnv();
        var query = SkillCatalogQuery.ForProject(env.ConfigStore, env.GlobalRoot, env.Root, project: null, otherProjectRoots: null, space: null);

        // Non-Desktop SkillCatalog (default built-ins only) must NOT include codealta-scenes.
        var nonDesktopCatalog = new SkillCatalog([new BuiltInCodeAltaSkillRootProvider()]);
        var nonDesktopSkills = await nonDesktopCatalog.ListAsync(query);
        Assert.IsFalse(nonDesktopSkills.Any(static s => string.Equals(s.Name, "codealta-scenes", StringComparison.OrdinalIgnoreCase)),
            "codealta-scenes must not leak into non-Desktop hosts (TUI/CLI).");

        // Desktop SkillCatalog with AdditionalBuiltInSkillRoots includes codealta-scenes.
        var desktopCatalog = new SkillCatalog([new BuiltInCodeAltaSkillRootProvider(), new BuiltInCodeAltaSkillRootProvider(desktopRoot)]);
        var desktopSkills = await desktopCatalog.ListAsync(query);
        Assert.IsTrue(desktopSkills.Any(static s => string.Equals(s.Name, "codealta-scenes", StringComparison.OrdinalIgnoreCase)),
            "Desktop SkillCatalog should discover codealta-scenes.");
    }

    [TestMethod]
    public async Task SpacesRpc_Delete_PreservesSpaceScenesByDefault_AndDeletesOnlyWhenExplicitlyTrue()
    {
        using var env = new SceneTestEnv();
        var spacesView = new DesktopSpaceView();
        var service = new SpacesService(env.Spaces, spacesView, static () => [], static () => ValueTask.FromResult<IReadOnlyList<string>>([]), env.Epoch)
        {
            CountSpaceScenes = spaceId => SceneCatalog.CountScenesInFolder(env.CatalogOptions.SpaceScenesRoot(spaceId)),
        };

        // 1. Omitted DeleteScenes -> preserves scene by moving it to Global.
        var s1 = await env.Spaces.CreateAsync("Studio One", null, null, null);
        Assert.IsTrue(s1.Succeeded);
        var s1Dir = Path.Combine(env.CatalogOptions.SpaceScenesRoot(s1.Space!.Id), "keep-me");
        Directory.CreateDirectory(s1Dir);
        await File.WriteAllBytesAsync(Path.Combine(s1Dir, "preview.webp"), MinimalWebp);
        await File.WriteAllTextAsync(Path.Combine(s1Dir, "scene.json"), """{"schemaVersion":1,"name":"Keep Me","preview":"preview.webp","fill":"#112233"}""");

        var delOmitted = await service.DeleteAsync(new SpaceDeleteRequest(env.Epoch, s1.Space.Id), CancellationToken.None);
        Assert.AreEqual("ok", delOmitted.Status);
        Assert.IsTrue(Directory.Exists(Path.Combine(env.CatalogOptions.ScenesRoot, $"{s1.Space.Id}-keep-me")),
            "Omitting DeleteScenes must preserve space scenes in Global.");

        // 2. DeleteScenes = false -> preserves scene by moving it to Global.
        var s2 = await env.Spaces.CreateAsync("Studio Two", null, null, null);
        Assert.IsTrue(s2.Succeeded);
        var s2Dir = Path.Combine(env.CatalogOptions.SpaceScenesRoot(s2.Space!.Id), "keep-two");
        Directory.CreateDirectory(s2Dir);
        await File.WriteAllBytesAsync(Path.Combine(s2Dir, "preview.webp"), MinimalWebp);
        await File.WriteAllTextAsync(Path.Combine(s2Dir, "scene.json"), """{"schemaVersion":1,"name":"Keep Two","preview":"preview.webp","fill":"#112233"}""");

        var delFalse = await service.DeleteAsync(new SpaceDeleteRequest(env.Epoch, s2.Space.Id) { DeleteScenes = false }, CancellationToken.None);
        Assert.AreEqual("ok", delFalse.Status);
        Assert.IsTrue(Directory.Exists(Path.Combine(env.CatalogOptions.ScenesRoot, $"{s2.Space.Id}-keep-two")),
            "DeleteScenes=false must preserve space scenes in Global.");

        // 3. DeleteScenes = true -> removes scene folder.
        var s3 = await env.Spaces.CreateAsync("Studio Three", null, null, null);
        Assert.IsTrue(s3.Succeeded);
        var s3Dir = Path.Combine(env.CatalogOptions.SpaceScenesRoot(s3.Space!.Id), "drop-me");
        Directory.CreateDirectory(s3Dir);
        await File.WriteAllBytesAsync(Path.Combine(s3Dir, "preview.webp"), MinimalWebp);
        await File.WriteAllTextAsync(Path.Combine(s3Dir, "scene.json"), """{"schemaVersion":1,"name":"Drop Me","preview":"preview.webp","fill":"#112233"}""");

        var delTrue = await service.DeleteAsync(new SpaceDeleteRequest(env.Epoch, s3.Space.Id) { DeleteScenes = true }, CancellationToken.None);
        Assert.AreEqual("ok", delTrue.Status);
        Assert.IsFalse(Directory.Exists(s3Dir), "DeleteScenes=true must delete space scenes.");
        Assert.IsFalse(Directory.Exists(Path.Combine(env.CatalogOptions.ScenesRoot, $"{s3.Space.Id}-drop-me")));
    }

    [TestMethod]
    public void DesktopTerminalStart_ForwardsNoScenesOption_AndRoundTrips()
    {
        Assert.IsTrue(DesktopCommandLine.TryParse(["--dev", "--no-scenes"], static _ => true, static _ => false, out var parsed, out var error), error);
        Assert.IsNotNull(parsed);
        var forwarded = DesktopTerminalStart.Arguments(parsed);
        CollectionAssert.Contains(forwarded.ToArray(), DesktopCommandLine.NoScenesOption);

        Assert.IsTrue(DesktopCommandLine.TryParse(forwarded.ToArray(), static _ => true, static _ => false, out var roundTripped, out var rtError), rtError);
        Assert.IsNotNull(roundTripped);
        Assert.IsTrue(roundTripped.Developer);
        Assert.IsTrue(roundTripped.NoScenes);
    }

    [TestMethod]
    public async Task ScenesRpc_EnforcesOptimisticConcurrency_AtomicGlobalValidation_AndCaptureTrust()
    {
        using var env = new SceneTestEnv();
        var service = new ScenesService(env.Store, env.Epoch);

        // Atomic validation: invalid promptOpacity must NOT partially apply Scene.
        var partial = await service.SetSelectionAsync(
            new(env.Epoch, "global", Scene: "builtin:aurora-veil", PromptOpacity: 5), CancellationToken.None);
        Assert.AreEqual("invalid", partial.Status);
        Assert.AreEqual(ScopedAppearance.SceneNone, env.Shell.Preferences.Scene, "Failed global SetSelection must not partially mutate Scene.");

        // Optimistic concurrency: stale revision is rejected with conflict.
        var initial = await service.ResolveAsync(new(env.Epoch), CancellationToken.None);
        Assert.IsNotNull(initial.GlobalRevision);

        var okSave = await service.SetSelectionAsync(
            new(env.Epoch, "global", Scene: "builtin:aurora-veil") { ExpectedRevision = initial.GlobalRevision }, CancellationToken.None);
        Assert.AreEqual("ok", okSave.Status);

        var staleSave = await service.SetSelectionAsync(
            new(env.Epoch, "global", Scene: "none") { ExpectedRevision = initial.GlobalRevision }, CancellationToken.None);
        Assert.AreEqual("conflict", staleSave.Status);

        // Capture refuses unapproved custom shader in shared DesktopSceneStore path.
        var customDir = Path.Combine(env.CatalogOptions.ScenesRoot, "unapproved-cap");
        Directory.CreateDirectory(customDir);
        await File.WriteAllBytesAsync(Path.Combine(customDir, "preview.webp"), MinimalWebp);
        await File.WriteAllTextAsync(Path.Combine(customDir, "shader.frag"), "void main() { gl_FragColor = vec4(1.0); }");
        await File.WriteAllTextAsync(Path.Combine(customDir, "scene.json"), """
            {
              "schemaVersion": 1,
              "name": "Unapproved",
              "preview": "preview.webp",
              "shader": { "preset": "custom", "src": "shader.frag" }
            }
            """);
        var unapprovedEntry = await env.Store.ResolveAsync("global:unapproved-cap", SpaceDescriptor.DefaultId, null, CancellationToken.None);
        Assert.IsNotNull(unapprovedEntry);
        var capFailed = await service.CapturePreviewAsync(new(env.Epoch, "global:unapproved-cap"), CancellationToken.None);
        Assert.AreEqual("failed", capFailed.Status);
        StringAssert.Contains(capFailed.Message!, "approved");
    }

    [TestMethod]
    public async Task AltaSceneAssetSet_RefusesSourceOutsideWorkspace()
    {
        using var env = new SceneTestEnv();
        var project = await env.Projects.EnsurePersistedAsync(new ProjectDescriptor
        {
            Id = "019da767-146f-72c2-8781-b1ca95dedf22",
            Name = "BoundProject",
            Slug = "bound-project",
            ProjectPath = env.ProjectRoot,
        });
        var outsideFile = Path.Combine(env.Root, "outside-secret.svg");
        await File.WriteAllTextAsync(outsideFile, CleanSvg);

        var services = new AltaServiceCollection()
            .Add(env.CatalogOptions)
            .Add(env.Projects)
            .Add(env.Spaces)
            .Add<IAltaScenes>(new DesktopAltaScenes(env.Store));
        var dispatcher = new AltaCommandDispatcher(new AltaCommandRegistry(), services);
        var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "s-bound", SourceProjectId = project.Id };

        var created = await dispatcher.InvokeAsync(
            ["scene", "create", "bounded", "--scope", "project", "--stdin"],
            stdin: """{"schemaVersion":1,"name":"Bounded","fill":"#102030"}""",
            cwd: env.ProjectRoot,
            caller: caller);
        Assert.AreEqual(0, created.ExitCode, created.Stderr);

        var refused = await dispatcher.InvokeAsync(
            ["scene", "asset", "set", "project:bounded", "--role", "image", "--from", outsideFile],
            cwd: env.ProjectRoot,
            caller: caller);
        Assert.AreNotEqual(0, refused.ExitCode, "Asset ingestion outside workspace must be refused.");
        StringAssert.Contains(refused.Stdout + refused.Stderr, "scene.assetOutsideWorkspace");
    }

    [TestMethod]
    public async Task ScenesRpc_SetDisabled_UnconditionallyDisablesAllScopes_AndRespectsNoScenesFlag()
    {
        using var env = new SceneTestEnv();
        var rpc = new ScenesService(env.Store, env.Epoch);
        Assert.IsFalse(env.Store.HasConfiguredScenes(), "Fresh default profile has no configured scenes.");

        env.Shell.SetScene("builtin:mountain-sunset");
        Assert.IsTrue(env.Store.HasConfiguredScenes());

        var disabled = rpc.SetDisabled(new SceneSetDisabledRequest(env.Epoch, true));
        Assert.AreEqual("ok", disabled.Status);
        Assert.IsTrue(env.Store.ScenesDisabled);
        Assert.IsFalse(env.Store.HasConfiguredScenes());

        var resolved = await rpc.ResolveAsync(new SceneResolveRequest(env.Epoch), CancellationToken.None);
        Assert.IsTrue(resolved.ScenesDisabled);
        Assert.IsNull(resolved.ScenesDisabledByFlag);

        var reenabled = rpc.SetDisabled(new SceneSetDisabledRequest(env.Epoch, false));
        Assert.AreEqual("ok", reenabled.Status);
        Assert.IsFalse(env.Store.ScenesDisabled);
        Assert.IsTrue(env.Store.HasConfiguredScenes());

        // When started with --no-scenes, re-enabling via RPC is refused.
        var flagStore = new DesktopSceneStore(
            env.CatalogOptions, env.ConfigStore, env.Projects, env.Spaces,
            new SkillCatalog(), env.Shell, env.Resources, scenesDisabled: true, builtInScenesRoot: env.BuiltInScenesRoot);
        var flagRpc = new ScenesService(flagStore, env.Epoch);
        var refused = flagRpc.SetDisabled(new SceneSetDisabledRequest(env.Epoch, false));
        Assert.AreEqual("disabled_by_flag", refused.Status);
        Assert.IsTrue(flagStore.ScenesDisabled);
    }

    [TestMethod]
    public async Task DesktopAltaScenes_EqualRankMatchWins_AndReportEffectivePropagatesUnresolvedAndClearsHidden()
    {
        using var env = new SceneTestEnv();
        var sceneDir = Path.Combine(env.BuiltInScenesRoot, "warm-dunes");
        Directory.CreateDirectory(sceneDir);
        File.WriteAllText(Path.Combine(sceneDir, "preview.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 16 9\"><rect width=\"16\" height=\"9\" fill=\"#f0d0a0\"/></svg>");
        File.WriteAllText(Path.Combine(sceneDir, "scene.json"), """
        {
          "schemaVersion": 1,
          "name": "Warm Dunes",
          "preview": "preview.svg",
          "fill": "#f0d0a0",
          "appearance": { "preferredTheme": "light", "preferredDarker": false, "preferredColorScheme": "orange", "tone": "light" }
        }
        """);

        await env.Spaces.SeedAsync();
        await env.Spaces.UpdateSettingsAsync(SpaceDescriptor.DefaultId, s => s with
        {
            Appearance = new ScopedAppearance("builtin:warm-dunes", MatchSceneTheme: true, Theme: "dark", Darker: true, ColorScheme: "plum"),
        });

        var altaScenes = new DesktopAltaScenes(env.Store);
        var current = await altaScenes.GetCurrentAsync(null, SpaceDescriptor.DefaultId, null);
        Assert.AreEqual("builtin:warm-dunes", current.SceneRef);
        Assert.AreEqual("light", current.Theme, "Matched scene recommendation must beat equal-rank explicit space theme.");
        Assert.AreEqual("orange", current.ColorScheme, "Matched scene recommendation must beat equal-rank explicit space color scheme.");
        Assert.IsFalse(current.Darker);

        // Live window report propagates unresolved ref/reason, and Visible=false clears it.
        var rpc = new ScenesService(env.Store, env.Epoch);
        var ctx = new NeoAstra.Rpc.NeoRpcContext();
        rpc.ReportEffective(new SceneEffectiveReportRequest(
            env.Epoch, "sess-1", SpaceDescriptor.DefaultId, null,
            "none", null, "global", true, "dark", false, "blueprint", "auto", false, 84, 88, "dark", false, "blueprint")
        {
            Visible = true,
            UnresolvedSceneRef = "global:custom-unapproved",
            UnresolvedReason = "approval_required",
        }, ctx);

        var reported = await altaScenes.GetCurrentAsync("sess-1", SpaceDescriptor.DefaultId, null);
        Assert.AreEqual("window", reported.StateSource);
        Assert.AreEqual("global:custom-unapproved", reported.UnresolvedSceneRef);
        Assert.AreEqual("approval_required", reported.UnresolvedReason);

        rpc.ReportEffective(new SceneEffectiveReportRequest(
            env.Epoch, "sess-1", SpaceDescriptor.DefaultId, null,
            "none", null, "global", true, "dark", false, "blueprint", "auto", false, 84, 88, "dark", false, "blueprint")
        {
            Visible = false,
        }, ctx);

        var afterHide = await altaScenes.GetCurrentAsync("sess-1", SpaceDescriptor.DefaultId, null);
        Assert.AreEqual("computed", afterHide.StateSource);
    }

    [TestMethod]
    public async Task InitializeConfiguredHint_ToleratesMalformedProjectYaml_AndSkipsWhenDisabled()
    {
        using var env = new SceneTestEnv();
        Directory.CreateDirectory(env.CatalogOptions.ProjectsRoot);
        File.WriteAllText(Path.Combine(env.CatalogOptions.ProjectsRoot, "broken-proj.md"), "---\nid: [unterminated\n---\n");

        // Must NOT throw on malformed project YAML.
        await env.Store.InitializeConfiguredHintAsync(CancellationToken.None);
        Assert.IsFalse(env.Store.HasConfiguredScenes());

        // --no-scenes short-circuits immediately.
        var disabledStore = new DesktopSceneStore(
            env.CatalogOptions, env.ConfigStore, env.Projects, env.Spaces,
            new SkillCatalog(), env.Shell, env.Resources, scenesDisabled: true, builtInScenesRoot: env.BuiltInScenesRoot);
        await disabledStore.InitializeConfiguredHintAsync(CancellationToken.None);
        Assert.IsFalse(disabledStore.HasConfiguredScenes());
    }

    [TestMethod]
    public async Task ScenesRpc_ProjectRepoSave_NormalizesPortableRef_AndRejectsStaleRevision()
    {
        using var env = new SceneTestEnv();
        var project = await env.Projects.EnsurePersistedAsync(new ProjectDescriptor
        {
            Id = "019da767-146f-72c2-8781-b1ca95dedf33",
            Name = "RepoTest",
            Slug = "repo-test",
            ProjectPath = env.ProjectRoot,
        });
        var rpc = new ScenesService(env.Store, env.Epoch);

        var initial = await rpc.ResolveAsync(new SceneResolveRequest(env.Epoch, SpaceDescriptor.DefaultId, project.Id), CancellationToken.None);
        Assert.AreEqual("ok", initial.Status);

        var saved = await rpc.SetSelectionAsync(new SceneSelectionRequest(
            env.Epoch, "project-repo", SpaceDescriptor.DefaultId, project.Id,
            Appearance: new ScopedAppearanceDto($"project:{project.Id}/local-art", true, null, null, null, null, null))
        {
            ExpectedRevision = initial.ProjectRepoRevision,
        }, CancellationToken.None);
        Assert.AreEqual("ok", saved.Status, saved.Message);

        // Saved repo config must store portable project:<id> without machine-specific project GUID.
        var stored = env.ConfigStore.LoadProjectAppearance(env.ProjectRoot);
        Assert.IsNotNull(stored);
        Assert.AreEqual("project:local-art", stored.Scene);

        // Stale revision must be rejected cleanly.
        var stale = await rpc.SetSelectionAsync(new SceneSelectionRequest(
            env.Epoch, "project-repo", SpaceDescriptor.DefaultId, project.Id,
            Appearance: new ScopedAppearanceDto("builtin:mountain-sunset", true, null, null, null, null, null))
        {
            ExpectedRevision = initial.ProjectRepoRevision,
        }, CancellationToken.None);
        Assert.AreEqual("conflict", stale.Status);
    }

    private sealed class SceneTestEnv : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "CodeAlta.ScenesDesktopTests", Guid.NewGuid().ToString("N"));
        public string GlobalRoot => Path.Combine(Root, "global");
        public string DataRoot => Path.Combine(Root, "data");
        public string ProjectRoot => Path.Combine(Root, "project");
        public string BuiltInScenesRoot => Path.Combine(Root, "builtin-scenes");
        public string Epoch { get; } = "epoch-test-1";
        public CatalogOptions CatalogOptions { get; }
        public CodeAltaConfigStore ConfigStore { get; }
        public ProjectCatalog Projects { get; }
        public SpaceCatalog Spaces { get; }
        public DesktopShell Shell { get; }
        public DesktopSceneResources Resources { get; } = new();
        public DesktopSceneStore Store { get; }

        public SceneTestEnv()
        {
            Directory.CreateDirectory(GlobalRoot);
            Directory.CreateDirectory(DataRoot);
            Directory.CreateDirectory(ProjectRoot);
            Directory.CreateDirectory(BuiltInScenesRoot);
            CatalogOptions = new CatalogOptions { GlobalRoot = GlobalRoot };
            ConfigStore = new CodeAltaConfigStore(CatalogOptions);
            Projects = new ProjectCatalog(CatalogOptions);
            Spaces = new SpaceCatalog(Projects);
            Shell = new DesktopShell(DataRoot);
            Store = new DesktopSceneStore(
                CatalogOptions,
                ConfigStore,
                Projects,
                Spaces,
                new SkillCatalog(),
                Shell,
                Resources,
                scenesDisabled: false,
                builtInScenesRoot: BuiltInScenesRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of temp directory.
            }
        }
    }
}
