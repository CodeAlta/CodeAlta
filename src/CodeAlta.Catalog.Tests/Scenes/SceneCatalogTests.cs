using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Catalog.Scenes;
using CodeAlta.Catalog.Skills;

namespace CodeAlta.Catalog.Tests.Scenes;

[TestClass]
public sealed class SceneCatalogTests
{
    private string _root = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Combine(Path.GetTempPath(), "codealta-scene-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    [TestMethod]
    public void ScopedAppearance_ValidatesSanitizesAndDigestsDeterministically()
    {
        var valid = new ScopedAppearance(
            Scene: "builtin:sky-lanterns",
            MatchSceneTheme: true,
            Theme: "dark",
            Darker: true,
            ColorScheme: "orange",
            TimelineOpacity: 85,
            PromptOpacity: 90);
        Assert.IsNull(valid.Problem());
        Assert.IsFalse(valid.IsEmpty);

        var d1 = valid.ComputeContentDigest();
        var d2 = (valid with { }).ComputeContentDigest();
        var d3 = (valid with { TimelineOpacity = 80 }).ComputeContentDigest();
        Assert.AreEqual(d1, d2);
        Assert.AreNotEqual(d1, d3);

        var dirty = new ScopedAppearance(
            Scene: "invalid space ref",
            MatchSceneTheme: false,
            Theme: "neon",
            Darker: null,
            ColorScheme: "custom:bad/name",
            TimelineOpacity: 5,
            PromptOpacity: 95);
        Assert.IsNotNull(dirty.Problem());
        var sanitized = dirty.Sanitized();
        Assert.IsNotNull(sanitized);
        Assert.IsNull(sanitized.Scene);
        Assert.IsNull(sanitized.Theme);
        Assert.IsNull(sanitized.ColorScheme);
        Assert.IsNull(sanitized.TimelineOpacity);
        Assert.AreEqual(95, sanitized.PromptOpacity);
        Assert.IsFalse(sanitized.MatchSceneTheme);
    }

    [TestMethod]
    public void SceneRef_ParsesQualifiedAndRejectsReservedNames()
    {
        Assert.IsTrue(SceneRef.TryParse("builtin:sky-lanterns", out var b));
        Assert.AreEqual(SceneScope.BuiltIn, b.Scope);
        Assert.AreEqual("builtin:sky-lanterns", b.Canonical);

        Assert.IsTrue(SceneRef.TryParse("space:work/clean-grid", out var s));
        Assert.AreEqual(SceneScope.Space, s.Scope);
        Assert.AreEqual("work", s.Owner);
        Assert.AreEqual("clean-grid", s.Id);

        Assert.IsTrue(SceneRef.TryParse("skill:cyber-pack/neon-rain", out var sk));
        Assert.AreEqual(SceneScope.Skill, sk.Scope);
        Assert.AreEqual("cyber-pack", sk.Owner);

        Assert.IsTrue(SceneRef.TryParse("project:my-scene", out var p));
        Assert.AreEqual(SceneScope.Project, p.Scope);
        Assert.IsNull(p.Owner);

        Assert.IsFalse(SceneRef.TryParse("sky-lanterns", allowUnqualified: false, out _));
        Assert.IsTrue(SceneRef.TryParse("sky-lanterns", allowUnqualified: true, out var bare));
        Assert.IsFalse(bare.IsQualified);

        Assert.IsFalse(SceneRef.TryParse("global:con", out _));
        Assert.IsFalse(SceneRef.TryParse("global:none", out _));
        Assert.IsFalse(SceneRef.TryParse("global:../escape", out _));
    }

    [TestMethod]
    public void SceneDescriptor_RoundTripsWithCommentsAndUniforms()
    {
        const string json = """
        {
          // Hand-authored scene descriptor
          "schemaVersion": 1,
          "name": "Sky Lanterns",
          "description": "Paper lanterns rise over a misty lake at twilight.",
          "category": "illustrated",
          "tags": ["lanterns", "dark"],
          "preview": "preview.webp",
          "appearance": {
            "preferredTheme": "dark",
            "preferredDarker": true,
            "preferredColorScheme": "orange",
            "tone": "dark"
          },
          "surface": { "timelineOpacity": 86, "promptOpacity": 90, "promptBlur": 8 },
          "image": { "src": "backdrop.webp", "fit": "cover", "position": "50% 40%" },
          "shader": {
            "preset": "embers",
            "mode": "overlay",
            "mask": "mask.png",
            "blendMode": "screen",
            "speed": 0.8,
            "intensity": 0.9,
            "fps": 30,
            "stillTime": 2.5,
            "uniforms": {
              "u_flareColor": "#ff6a1a",
              "u_density": 0.75,
              "u_wind": [0.2, 0.8]
            }
          },
        }
        """;

        Assert.IsTrue(SceneDescriptor.TryParse(Encoding.UTF8.GetBytes(json), out var desc, out var errors), string.Join("; ", errors));
        Assert.IsNotNull(desc);
        Assert.AreEqual("Sky Lanterns", desc.Name);
        Assert.AreEqual("orange", desc.Appearance.PreferredColorScheme);
        Assert.AreEqual(3, desc.Shader!.Uniforms!.Count);

        var bytes = desc.ToUtf8Bytes();
        Assert.IsTrue(SceneDescriptor.TryParse(bytes, out var roundTripped, out var rtErrors), string.Join("; ", rtErrors));
        Assert.AreEqual(desc.Name, roundTripped!.Name);
        Assert.AreEqual(desc.Shader.Preset, roundTripped.Shader!.Preset);
        Assert.AreEqual("#ff6a1a", roundTripped.Shader.Uniforms!["u_flareColor"].Color);
    }

    [TestMethod]
    public void SceneSvgSanitizer_AllowsCleanVectorAndRejectsDangerousMarkup()
    {
        const string validSvg = """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1600 900">
          <defs>
            <linearGradient id="sky" x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" stop-color="#1b1433" />
              <stop offset="100%" stop-color="#4e2a4f" />
            </linearGradient>
          </defs>
          <rect width="1600" height="900" fill="url(#sky)" />
          <path d="M0 700 L500 400 L1600 720 L1600 900 L0 900 Z" fill="#2a193d" />
        </svg>
        """;
        Assert.IsTrue(SceneSvgSanitizer.TrySanitize(Encoding.UTF8.GetBytes(validSvg), out var clean, out var err), err);
        Assert.IsNotNull(clean);

        string[] dangerous =
        [
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><script>alert(1)</script></svg>""",
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><foreignObject width="10" height="10"/></svg>""",
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><rect width="10" height="10" onclick="alert(1)"/></svg>""",
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><style>rect{fill:red}</style></svg>""",
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><rect width="10" height="10" fill="url(https://evil.test/x.svg#a)"/></svg>""",
            """<!DOCTYPE svg [<!ENTITY xxe "boom">]><svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"/>""",
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><rect width="10" height="10"><animate attributeName="x" from="0" to="10" dur="1s"/></rect></svg>""",
        ];

        foreach (var bad in dangerous)
        {
            Assert.IsFalse(SceneSvgSanitizer.TrySanitize(Encoding.UTF8.GetBytes(bad), out _, out _), $"Expected rejection for: {bad}");
        }
    }

    [TestMethod]
    public void SceneRasterInspector_ValidatesPngAndRejectsAnimatedOrOversized()
    {
        var validPng = CreateFakePng(1600, 900, animated: false);
        Assert.IsTrue(SceneRasterInspector.TryInspect(validPng, ".png", SceneAssetRole.Image, out var mime, out var w, out var h, out var err), err);
        Assert.AreEqual("image/png", mime);
        Assert.AreEqual(1600, w);
        Assert.AreEqual(900, h);

        // Preview cap is 1280x720
        Assert.IsFalse(SceneRasterInspector.TryInspect(validPng, ".png", SceneAssetRole.Preview, out _, out _, out _, out _));

        // APNG rejected
        var apng = CreateFakePng(480, 270, animated: true);
        Assert.IsFalse(SceneRasterInspector.TryInspect(apng, ".png", SceneAssetRole.Preview, out _, out _, out _, out var apngErr));
        StringAssert.Contains(apngErr!, "Animated PNG");

        // Oversized dimensions (> 4096) rejected
        var huge = CreateFakePng(8000, 4000, animated: false);
        Assert.IsFalse(SceneRasterInspector.TryInspect(huge, ".png", SceneAssetRole.Image, out _, out _, out _, out _));
    }

    // shader-precheck-corpus.json is read by this class and by sceneShaderPrecheck.test.ts of the frontend: the two
    // pre-checks give every case of it the same verdict and the same errors.
    [TestMethod]
    public void SceneShaderPrecheck_GivesEveryShaderOfTheSharedCorpusItsVerdictAndItsErrors()
    {
        using var corpus = ReadShaderPrecheckCorpus();
        var shaders = corpus.RootElement.GetProperty("shaders");
        Assert.IsTrue(shaders.GetArrayLength() > 0, "The corpus lists shaders.");
        foreach (var shader in shaders.EnumerateArray())
        {
            var name = shader.GetProperty("name").GetString()!;
            var valid = SceneShaderPrecheck.TryValidate(CorpusSource(shader.GetProperty("source")), out var errors);
            Assert.AreEqual(shader.GetProperty("valid").GetBoolean(), valid, $"{name}: {string.Join("; ", errors)}");
            string[] expected = shader.TryGetProperty("errors", out var listed) ? [.. listed.EnumerateArray().Select(static error => error.GetString()!)] : [];
            CollectionAssert.AreEqual(expected, errors.ToArray(), name);
        }
    }

    [TestMethod]
    public void SceneShaderPrecheck_SharesItsLimitsAndItsUniformRulesWithTheCorpus()
    {
        using var corpus = ReadShaderPrecheckCorpus();
        var limits = corpus.RootElement.GetProperty("limits");
        Assert.AreEqual(SceneShaderPrecheck.MaximumShaderBytes, limits.GetProperty("maximumShaderBytes").GetInt32());
        Assert.AreEqual(SceneShaderPrecheck.MaximumShaderLines, limits.GetProperty("maximumShaderLines").GetInt32());
        Assert.AreEqual(SceneShaderPrecheck.MaximumLoopIterations, limits.GetProperty("maximumLoopIterations").GetInt32());
        Assert.AreEqual(SceneShaderPrecheck.MaximumLoopDepth, limits.GetProperty("maximumLoopDepth").GetInt32());
        Assert.AreEqual(SceneDescriptor.MaximumCustomUniforms, limits.GetProperty("maximumCustomUniforms").GetInt32());
        string[] reserved = [.. corpus.RootElement.GetProperty("reservedHostUniforms").EnumerateArray().Select(static name => name.GetString()!)];
        CollectionAssert.AreEquivalent(reserved, SceneShaderPrecheck.ReservedHostUniforms.ToArray());
        foreach (var name in reserved) Assert.IsFalse(SceneShaderPrecheck.IsValidCustomUniformName(name), name);

        var sets = corpus.RootElement.GetProperty("uniforms");
        Assert.IsTrue(sets.GetArrayLength() > 0, "The corpus lists uniform sets.");
        foreach (var set in sets.EnumerateArray())
        {
            var name = set.GetProperty("name").GetString()!;
            var expected = set.GetProperty("valid").GetBoolean();
            string[] names = [.. set.GetProperty("names").EnumerateArray().Select(static uniform => uniform.GetString()!)];
            Assert.AreEqual(expected, names.Length <= SceneDescriptor.MaximumCustomUniforms && names.All(SceneShaderPrecheck.IsValidCustomUniformName), name);

            // The descriptor of a scene applies the same rule to its shader.uniforms.
            var uniforms = new JsonObject();
            foreach (var uniform in names) uniforms[uniform] = 0.5;
            var descriptor = new JsonObject
            {
                ["schemaVersion"] = 1,
                ["name"] = "Corpus",
                ["shader"] = new JsonObject { ["preset"] = "custom", ["src"] = "shader.frag", ["uniforms"] = uniforms },
            };
            var parsed = SceneDescriptor.TryParse(Encoding.UTF8.GetBytes(descriptor.ToJsonString()), out _, out var problems);
            Assert.AreEqual(expected, parsed, $"{name}: {string.Join("; ", problems)}");
        }
    }

    private static JsonDocument ReadShaderPrecheckCorpus()
        => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Scenes", "shader-precheck-corpus.json")));

    // A source of the corpus: a string, or parts that are strings or { "repeat": text, "times": n }.
    private static string CorpusSource(JsonElement source)
    {
        if (source.ValueKind == JsonValueKind.String) return source.GetString()!;
        var text = new StringBuilder();
        foreach (var part in source.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.String) text.Append(part.GetString());
            else text.Insert(text.Length, part.GetProperty("repeat").GetString(), part.GetProperty("times").GetInt32());
        }

        return text.ToString();
    }

    [TestMethod]
    public void SceneTrustStore_PinsAndInvalidatesApprovalsBySha256()
    {
        var trust = new SceneTrustStore(Path.Combine(_root, "scene-trust.json"));
        var projectDir = Path.Combine(_root, "repo");
        var app1 = new ScopedAppearance(Scene: "project:brand").ComputeContentDigest();
        var app2 = new ScopedAppearance(Scene: "project:brand", Theme: "light").ComputeContentDigest();

        Assert.IsFalse(trust.IsRepoAppearanceApproved(projectDir, app1));
        trust.ApproveRepoAppearance(projectDir, app1);
        Assert.IsTrue(trust.IsRepoAppearanceApproved(projectDir, app1));
        Assert.IsFalse(trust.IsRepoAppearanceApproved(projectDir, app2));

        var shaderPath = Path.Combine(projectDir, ".alta", "scenes", "glow", "shader.frag");
        var sha1 = SceneShaderPrecheck.ComputeSha256("void main(){gl_FragColor=vec4(1.0);}");
        var sha2 = SceneShaderPrecheck.ComputeSha256("void main(){gl_FragColor=vec4(0.0);}");
        Assert.IsFalse(trust.IsShaderApproved("project:p1/glow", shaderPath, sha1));
        trust.ApproveShader("project:p1/glow", shaderPath, sha1);
        Assert.IsTrue(trust.IsShaderApproved("project:p1/glow", shaderPath, sha1));
        Assert.IsFalse(trust.IsShaderApproved("project:p1/glow", shaderPath, sha2));
    }

    [TestMethod]
    public async Task SceneCatalog_DiscoversAllScopesCreatesAssetsExportsToSkillAndPreservesOnSpaceDelete()
    {
        var globalRoot = Path.Combine(_root, "profile");
        var builtInRoot = Path.Combine(_root, "builtin-scenes");
        var projectRoot = Path.Combine(_root, "my-project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(builtInRoot);
        Directory.CreateDirectory(projectRoot);

        // Seed one built-in scene (with preview).
        var biDir = Path.Combine(builtInRoot, "sunset");
        Directory.CreateDirectory(biDir);
        File.WriteAllBytes(Path.Combine(biDir, "preview.png"), CreateFakePng(480, 270, false));
        File.WriteAllBytes(Path.Combine(biDir, "scene.json"), new SceneDescriptor(
            1, "Sunset", null, "CodeAlta", SceneCategories.Scenic, ["warm"], "preview.png", "#1e1b2e",
            new SceneAppearanceHint("dark", false, "plum", "dark"), new SceneSurfaceDefaults(82, 88, 8), null, null).ToUtf8Bytes());

        var options = new CatalogOptions { GlobalRoot = globalRoot };
        var skills = new SkillCatalog();
        var catalog = new SceneCatalog(options, skillCatalog: skills, builtInScenesRoot: builtInRoot);

        // Create a space scene with a custom shader (should require approval until approved).
        var draftDesc = new SceneDescriptor(
            1, "Space Glow", "Custom space scene", null, SceneCategories.Custom, [], null, "#10141f",
            new SceneAppearanceHint("dark", null, null, "dark"), new SceneSurfaceDefaults(), null, null);
        var created = await catalog.CreateAsync(SceneScope.Space, "glow", draftDesc, spaceId: "work");
        Assert.AreEqual("space:work/glow", created.Ref.Canonical);
        Assert.AreEqual(SceneTrustStatus.Trusted, created.TrustStatus);

        const string shaderSrc = "void main() { gl_FragColor = vec4(u_colorBg, 1.0); }";
        var withShader = await catalog.SetAssetAsync(created, SceneAssetRole.Shader, "shader.frag", Encoding.UTF8.GetBytes(shaderSrc));
        Assert.AreEqual(SceneTrustStatus.ApprovalRequired, withShader.TrustStatus);
        Assert.IsNotNull(withShader.CustomShaderSha256);

        catalog.TrustStore.ApproveShader(withShader.Ref.Canonical, withShader.Assets[SceneAssetRole.Shader].FullPath, withShader.CustomShaderSha256);
        var listing = await catalog.ListAsync(new SceneDiscoveryContext(SpaceId: "work"));
        var reloaded = listing.Scenes.Single(s => s.Ref.Canonical == "space:work/glow");
        Assert.AreEqual(SceneTrustStatus.Trusted, reloaded.TrustStatus);

        // Export to a skill: generates SKILL.md first time, never overwrites authored SKILL.md on second export.
        var skillsRoot = Path.Combine(globalRoot, "skills");
        var (skillDir, _, createdDoc) = await catalog.ExportToSkillAsync(reloaded, skillsRoot, "my-scenes-pack");
        Assert.IsTrue(createdDoc);
        var skillMd = Path.Combine(skillDir, "SKILL.md");
        File.WriteAllText(skillMd, "---\nname: my-scenes-pack\ndescription: Authored custom doc\n---\nKeep me!\n");
        var (_, _, createdSecond) = await catalog.ExportToSkillAsync(reloaded, skillsRoot, "my-scenes-pack");
        Assert.IsFalse(createdSecond);
        StringAssert.Contains(File.ReadAllText(skillMd), "Keep me!");

        // Skill-bundled scene is discovered automatically!
        var withSkill = await catalog.ListAsync(new SceneDiscoveryContext(SpaceId: "work"));
        Assert.IsTrue(withSkill.Scenes.Any(s => s.Ref.Canonical == "skill:my-scenes-pack/glow"));
        Assert.IsTrue(withSkill.Scenes.Any(s => s.Ref.Canonical == "builtin:sunset"));

        // Deleting the space preserves space scenes by moving them to Global!
        var preserved = catalog.HandleSpaceDeletion("work", deleteScenes: false);
        Assert.AreEqual(1, preserved.Count);
        Assert.AreEqual("global:work-glow", preserved[0]);
        Assert.IsTrue(Directory.Exists(Path.Combine(options.ScenesRoot, "work-glow")));
    }

    [TestMethod]
    public async Task SpaceProjectAndConfig_RoundTripScopedAppearance()
    {
        var globalRoot = Path.Combine(_root, "profile");
        var repoRoot = Path.Combine(_root, "monorepo");
        var subRoot = Path.Combine(repoRoot, "apps", "web");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(subRoot);

        var options = new CatalogOptions { GlobalRoot = globalRoot };
        var projectCatalog = new ProjectCatalog(options);
        var spaceCatalog = new SpaceCatalog(projectCatalog);
        var configStore = new CodeAltaConfigStore(options);

        // Space appearance round-trip
        var space = await spaceCatalog.CreateAsync("Studio", null, null, null);
        Assert.IsTrue(space.Succeeded);
        var spaceApp = new ScopedAppearance(Scene: "builtin:aurora-veil", MatchSceneTheme: true, ColorScheme: "kale", TimelineOpacity: 82, PromptOpacity: 88);
        var updatedSpace = await spaceCatalog.UpdateSettingsAsync(space.Space!.Id, s => s with { Appearance = spaceApp });
        Assert.IsTrue(updatedSpace.Succeeded);
        var loadedSpace = await spaceCatalog.GetAsync(space.Space.Id);
        Assert.AreEqual(spaceApp, loadedSpace!.Settings.Appearance);

        // Project user appearance round-trip + repo .alta/config.toml [appearance] round-trip
        var project = await projectCatalog.EnsurePersistedAsync(new ProjectDescriptor
        {
            Id = "019da767-146f-72c2-8781-b1ca95dedf10",
            Slug = "monorepo",
            Name = "monorepo",
            DisplayName = "Monorepo",
            ProjectPath = repoRoot,
        });
        var projApp = new ScopedAppearance(Scene: "builtin:sky-lanterns", Theme: "dark", Darker: true);
        var status = await projectCatalog.UpdateAppearanceAsync(project.Id, projApp);
        Assert.AreEqual(ProjectSpacesStatus.Updated, status);
        var reloadedProj = await projectCatalog.GetByIdAsync(project.Id);
        Assert.AreEqual(projApp, reloadedProj!.Appearance);
        Assert.AreEqual(projApp, reloadedProj.Copy().Appearance);

        var repoApp = new ScopedAppearance(Scene: "project:brand", PromptOpacity: 90);
        configStore.SaveProjectAppearance(repoRoot, repoApp);
        var loadedRepoApp = configStore.LoadProjectAppearance(repoRoot);
        Assert.AreEqual(repoApp, loadedRepoApp);
    }

    private static byte[] CreateFakePng(int width, int height, bool animated)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        WriteChunk(ms, "IHDR", ihdr);
        if (animated) WriteChunk(ms, "acTL", new byte[8]);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();

        static void WriteChunk(MemoryStream target, string type, byte[] payload)
        {
            var len = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
            target.Write(len);
            target.Write(Encoding.ASCII.GetBytes(type));
            target.Write(payload);
            target.Write(new byte[4]); // dummy CRC
        }
    }
}
