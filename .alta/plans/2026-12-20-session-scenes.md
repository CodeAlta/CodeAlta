---
title: Customizable Session Scenes (Images, Shaders & Scoped Appearance)
status: in-progress
created: 2026-12-20
summary: Add composable session scenes (optional image, optional mask, optional safe WebGL shader) behind draft and running session tabs, with strict zero-overhead when disabled, 24 curated built-in scenes, Global/Space/Project/Skill scopes, explicit content-pinned trust for repository appearance and custom shaders, per-space and per-project appearance overrides, WCAG AA translucent surfaces, a live Scene Picker UI, full `alta scene` live commands, and a Desktop-gated zero-duplication `codealta-scenes` skill.
---

# Customizable Session Scenes

## 1. Goal, Vision, and Naming

CodeAlta Desktop session tabs (both new-session drafts and running conversations) currently paint a solid theme background (`--bg`). This plan introduces **Scenes** — lightweight, shareable, composable visual backdrops behind session tabs that can be authored, validated, previewed, and shared entirely inside CodeAlta.

### Why "Scene" instead of "Background"

| Candidate | Verdict | Rationale |
| --- | --- | --- |
| `background` | Avoid | Collides with `backgroundTasks` / background jobs; sounds like a static wallpaper rather than a living image + shader composition. |
| `canvas` / `stage` / `theme` | Avoid | Collide with existing CodeAlta concepts (plugin canvases, Slides stage, Dark/Light theme, Color schemes). |
| **`scene` (`Scene` / `Scenes`)** | **Chosen** | Concise, evocative, matches standard scene pickers, zero collision across `CodeAlta.Catalog`, `CodeAlta.LiveTool` reserved roots, or Desktop UI. Reads naturally everywhere: **Settings › Appearance › Scene**, `alta scene list`, `~/.alta/scenes/`, `.alta/scenes/`, `codealta-scenes` skill. |

### Core Design Invariants

1. **Zero performance impact when disabled (default: `none`).** When no scene is active for a tab, CodeAlta renders **zero** backdrop DOM nodes, **zero** `isolation: isolate` or `backdrop-filter` compositor layers, **zero** WebGL contexts or `requestAnimationFrame` callbacks, **zero** CSS palette probes, and performs **zero** eager catalog/thumbnail/asset fetches until a scene is selected or the user opens the Scene Picker / Settings › Appearance. Disabled tabs stay byte-for-byte identical in DOM and paint cost to today's CodeAlta.
2. **Separation of discovery and execution (Trust Boundary).** Cloned repositories and third-party skills can be *discovered* safely, but repository-declared `[appearance]` and third-party custom GLSL shaders never activate automatically without explicit user approval pinned to content hashes.
3. **Audited presets as the safe default; custom GLSL as an explicitly gated advanced layer.** Per the WebGL1 specification, static checks alone cannot guarantee bounded GPU execution time for arbitrary GLSL. Parameterized, audited built-in shader presets cover most visual effects (aurora, rain, embers, caustics, starfield, petals, waves, mask-driven glow) safely out of the box, while custom `.frag` shaders are explicitly trust-gated and SHA-256 pinned.
4. **Desktop-only feature.** Per [development-guide.md](../../doc/development-guide.md#architecture-rules), `CodeAlta.Tui` and `CodeAlta.Cli` receive no new UI, commands, or bundled scene assets; they continue to build and pass all tests. Pure catalog/descriptor/validator logic lives in `CodeAlta.Catalog`, while built-in scene assets ship only with `src/CodeAlta`.
5. **Unconditional safe-start escape hatch.** Starting Desktop with `--no-scenes` (or safe mode) or invoking Command Palette **Disable all scenes** unconditionally bypasses all scene rendering and shader compilation.

---

## 2. High-Level Architecture

```mermaid
flowchart TB
    subgraph Disk["Scene & Config Storage"]
        BI["App content/scenes/<id>/<br/>(24 Built-in Scenes, Desktop only)"]
        GL["~/.alta/scenes/<id>/<br/>(Global User Scenes)"]
        SP["~/.alta/spaces/<space>/scenes/<id>/<br/>(Space Scenes)"]
        PR["<project>/.alta/scenes/<id>/<br/>(+ inherited monorepo ancestors)"]
        SK["<enabled-skill-root>/scenes/<id>/<br/>(Skill-bundled Shared Scenes)"]
        CFG["preferences.json · spaces/*.md<br/>projects/*.md · .alta/config.toml<br/>scene-trust.json (local approvals)"]
    end

    subgraph Catalog["CodeAlta.Catalog (Headless, AOT-safe)"]
        SC["SceneCatalog<br/>(Discovery, Precedence, Staged CRUD)"]
        SV["SceneValidator · SceneSvgSanitizer<br/>SceneShaderPrecheck (shared corpus)"]
        TR["SceneTrustStore<br/>(SHA-256 pinned repo & shader approvals)"]
    end

    subgraph Host["CodeAlta Desktop Host (src/CodeAlta/Desktop)"]
        RES["DesktopSceneResources<br/>app://codealta/_scenes/<asset-token>"]
        RPC["ScenesService (ScenesRpc.cs)<br/>list · resolve · setSelection · approve · watch"]
        ALT["DesktopAltaScenes (IAltaScenes)<br/>Feeds BuiltInAltaCommandContributor.Scenes.cs"]
        CAP["ScenePreviewCapturer<br/>(Shared Renderer + Sealed Chromium → WebP)"]
    end

    subgraph Page["Desktop React Frontend (src/CodeAlta/frontend/src/scenes/)"]
        HUB["scenesHub (lazy when disabled)<br/>+ scenePreviewStore"]
        EFF["resolveEffectiveAppearance<br/>(Per-Property Cascade + ShellAppearance)"]
        BG["SessionSceneLayer + SceneBackdrop<br/>(Zero DOM when none; Pooled WebGL <= 3)"]
        PKR["ScenePickerWindow & Settings<br/>(Live Preview Stage, Opacity, Space/Project UI)"]
    end

    BI & GL & SP & PR & SK --> SC
    SC --> SV
    CFG --> TR & RPC
    SC --> RES & RPC & ALT
    TR --> RPC & ALT
    CAP --> RPC & ALT
    RES -- "Opaque asset tokens (GET/HEAD, nosniff, private)" --> BG & PKR
    RPC -- "NeoAstra RPC + scenes.watch" --> HUB
    HUB --> EFF & BG & PKR
```

### Layer Placement (Respecting `ArchitectureGuardrailTests`)

| Project | New / Updated Components |
| --- | --- |
| `CodeAlta.Catalog` | `Scenes/` (`SceneDescriptor`, `SceneRef`, `SceneCatalog`, `SceneValidator`, `SceneSvgSanitizer`, `SceneShaderPrecheck`, `SceneTrustStore`, `ScopedAppearance`), `SpaceSettings.Appearance`, `ProjectDescriptor.Appearance` (with `InheritedAppearance`, `Copy`, `ForFile`), `CodeAltaConfigDocument.Appearance` (with `CodeAltaConfigDocumentCopy`), `BuiltinSkills/codealta-scenes/SKILL.md` (Desktop-gated). |
| `CodeAlta.LiveTool` | `IAltaScenes`, `BuiltInAltaCommandContributor.Scenes.cs`, reserve `"scene"` in `PluginAltaCommandContributor.ReservedRootCommands` (Desktop-only; excluded from `Cli`/`Node`; explicit read-only subset in `AltaSandboxGate`). |
| `CodeAlta` (Host) | `BuiltinScenes/<id>/*` (linked `<Content>` to `content/scenes/`), `Desktop/Scenes/` (`DesktopSceneResources`, `DesktopSceneStore`, `DesktopAltaScenes`, `ScenePreviewCapturer`), `Desktop/Rpc/ScenesRpc.cs`, `DesktopRpcWarmup.cs`, `DesktopPreferences` scene fields, `DesktopStartupResources` `/_scenes/` route, `DesktopSettingBindings.cs`, per-window `DesktopWindows.ApplyAppearance(viewLabel, ...)`. |
| `CodeAlta` (Frontend) | `frontend/src/scenes/` (`sceneTypes.ts`, `sceneResolution.ts`, `sceneShaderRuntime.ts`, `sceneShaderPrecheck.ts`, `webglContextPool.ts`, `scenesHub.ts`, `SessionSceneLayer.tsx`, `SceneBackdrop.tsx`, `ScenePickerWindow.tsx`, `SceneSettingsCard.tsx`, `SpaceAppearance.tsx`, `ProjectAppearancePopover.tsx`, `scenes.css`, `messages.ts`, unit + browser tests), updates to `SessionTabStrip.tsx`, `main.tsx`, `ShellAppearance.tsx`, `NewSessionWorkspace.tsx`, `AppearanceSettings.tsx`, `SpacePage.tsx`, `spaces/spaceSummary.ts`, `ProjectRowActions.tsx`, `commandRegistry.ts`, `builtInSettings.json`, `demo-api.ts`, `projectFocus.neoastra.mount.ts`. |

---

## 3. Scene Package Format & Asset Validation

A scene is a plain, Git-friendly folder of **2 to 5 files**:

```text
<scene-id>/
├── scene.json          # Required: declarative descriptor (schemaVersion: 1)
├── preview.webp        # Optional during draft creation; required for published/built-in scenes (480×270, <= 512 KiB)
├── backdrop.webp       # Optional: static image layer (.svg, .webp, .png, .jpg, .avif; <= 8 MiB)
├── mask.png            # Optional: emission/effect mask sampled by shader as u_mask (<= 4 MiB)
└── shader.frag         # Optional: GLSL ES 1.00 fragment shader (only when preset == "custom"; <= 16 KiB)
```

### Descriptor Contract (`scene.json`)

```json
{
  "schemaVersion": 1,
  "name": "Sky Lanterns",
  "description": "Paper lanterns rise over a misty mountain lake at twilight.",
  "author": "CodeAlta",
  "category": "illustrated",
  "tags": ["lanterns", "lake", "dark", "animated"],
  "preview": "preview.webp",
  "appearance": {
    "preferredTheme": "dark",
    "preferredDarker": true,
    "preferredColorScheme": "orange",
    "tone": "dark"
  },
  "surface": {
    "timelineOpacity": 86,
    "promptOpacity": 90,
    "promptBlur": 8
  },
  "image": {
    "src": "backdrop.webp",
    "fit": "cover",
    "position": "50% 38%",
    "opacity": 1.0,
    "blur": 0
  },
  "shader": {
    "preset": "custom",
    "mode": "composite",
    "src": "shader.frag",
    "mask": "mask.png",
    "blendMode": "normal",
    "speed": 0.75,
    "intensity": 0.85,
    "opacity": 1.0,
    "fps": 30,
    "stillTime": 2.4,
    "uniforms": {
      "u_flameColor": "#ffc46a",
      "u_embers": 1
    }
  }
}
```

### Schema Semantics

- **Visual layer requirement:** A valid scene MUST provide at least one visual layer: `fill` (validated CSS solid color or simple `linear-gradient` / `radial-gradient` with color stops only, no `url()`), `image`, or `shader`.
- **`appearance.preferredTheme`:** `"dark" | "light"` (optional; omitted means the scene is **theme-adaptive** and does not force dark or light mode when `matchSceneTheme` is enabled).
- **`appearance.tone`:** `"dark" | "light" | "adaptive"` — declares the visual luminance of the scene itself so the renderer can compute contrast-safe veils and pick appropriate default surface opacities.
- **`surface`:** Proposes `timelineOpacity` (`30–100`), `promptOpacity` (`45–100`), and `promptBlur` (`0–16` px). **Note:** Reading surfaces always derive their tint from the active shell palette (`var(--panel)` / `var(--bg)`), NEVER from an arbitrary scene-supplied hex color, guaranteeing contrast consistency across all themes and custom color schemes.

### Strict Validation & Resource Bounds

- **Scene ID:** 1–64 ASCII `[a-z0-9][a-z0-9._-]*`, lowercase, rejecting Windows reserved names (`CON`, `NUL`, `COM1`…), matching `ColorSchemesRpc.cs`.
- **Path containment:** Every relative path in `scene.json` is validated with `LinkFreePath` ([LinkFreePath.cs](../../src/CodeAlta.Core/IO/LinkFreePath.cs#L13)) from the trusted scope root down to the target file — rejecting `..`, leading slashes, drive letters, and symlinks/junctions escaping the scene folder.
- **Byte, pixel & catalog caps** (aligned with [AgentImagePreparation.cs](../../src/CodeAlta.Agent/Runtime/Images/AgentImagePreparation.cs#L128)):
  - `scene.json`: `<= 32 KiB` (allows JSON comments and trailing commas on read for hand-editing).
  - `preview`: `.webp`, `.png`, `.jpg`, `.jpeg`, `.svg` (`<= 512 KiB`, decoded `<= 1280×720`).
  - `image.src`: `.webp`, `.png`, `.jpg`, `.jpeg`, `.avif`, `.svg` (`<= 8 MiB`, decoded `<= 4096×4096`, `<= 12 MP`, single static frame — animated raster bombs rejected).
  - `shader.mask`: `.webp`, `.png`, `.jpg`, `.jpeg` (`<= 4 MiB`, decoded `<= 2048×2048`, single frame).
  - `shader.src`: `.frag`, `.glsl` (`<= 16 KiB`, `<= 400` lines).
  - Aggregate caps: `<= 128` scenes per scope; `<= 64 MiB` total user-editable scenes per scope.
- **SVG Strict Allowlist Rebuild (`SceneSvgSanitizer`):** Following [PluginIcons.Sanitize](../../src/CodeAlta/Desktop/PluginIcons.cs#L93) (never a regex blacklist!), parse SVGs with `XmlReaderSettings { DtdProcessing = Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0, MaxCharactersInDocument = 512 * 1024 }`, verify root `<svg>` with bounded element count (`<= 2,048`), and **rebuild** a clean SVG containing strictly allowlisted static vector elements (`svg`, `defs`, `linearGradient`, `radialGradient`, `stop`, `g`, `path`, `rect`, `circle`, `ellipse`, `polygon`, `polyline`, `line`, `clipPath`, `mask`, `title`, `desc`) and safe presentation attributes (only internal fragment `url(#id)` references allowed; zero `<script>`, `<style>`, `<foreignObject>`, `<image>`, `<use>`, `<animate*>`, `on*`, `javascript:`, `data:`, or external URLs). Non-conforming SVGs are rejected with explicit diagnostics during validation and never served.

---

## 4. Safe WebGL1 Shader Contract, Trust & GPU Runtime

### 4.1 Audited Built-in Presets vs. Custom GLSL

Because WebGL1 shaders run on the host GPU and structural syntax checks cannot mathematically prove bounded execution time, CodeAlta divides shaders into two explicit tiers:

1. **Audited Built-in Presets (Safe by Default, zero prompt):**
   - `aurora` — flowing polar aurora curtains (`u_colorBg`, `u_colorAccent`, optional `u_image` overlay)
   - `rain` — layered diagonal rain streaks + gentle refraction over `u_image` / SVG
   - `embers` — rising warm embers & heat shimmer (uses `u_mask.r` if present to emit from specific zones like flames/torches!)
   - `glow-mask` — pulsing bioluminescent / window-light glow driven by `u_mask` (`R`=slow pulse, `G`=flicker, `B`=drift shimmer) + floating motes
   - `caustics` — gentle underwater light caustics
   - `starfield` — calm parallax twinkling stars & nebula dust
   - `waves` — undulating ocean / ribbon waves
   - `petals` — drifting blossom petals / snow overlay
   - `mesh` — slow organic theme-tinted silk gradient (adapts to `u_isDark`)
   - `topographic` — drifting elevation contour lines (adapts to `u_isDark`)
   - `vignette-glow` — subtle breathing radial light/beam sweep (uses `u_mask` if present)
   Each preset accepts bounded scalar/color parameters (`speed`, `intensity`, `opacity`, and preset-specific params such as `u_primaryColor`, `u_secondaryColor`, `u_density`).
2. **Custom GLSL (`preset: "custom"` + `shader.frag`):**
   - **Built-in scenes:** Audited in code review and shipped with CodeAlta.
   - **Non-built-in scenes (global, space, project, skill):** Require **explicit user approval** in Desktop bound to the **SHA-256 digest of `shader.frag`** in `SceneTrustStore` (`~/.alta/scene-trust.json`, local to this profile/machine, never synced in Git). Editing `shader.frag` changes its SHA-256 and automatically invalidates approval, falling back cleanly to the static image/preview with a **Review & Approve Shader** button.

### 4.2 WebGL1 (GLSL ES 1.00) Contract & Static Pre-Check

- **Target:** WebGL1 / GLSL ES 1.00 exclusively (`precision mediump float;` prepended by host, consistent with [SlidesShaderRuntime.cs](../../src/CodeAlta.Plugin.Slides/Compile/SlidesShaderRuntime.cs)).
- **Host Preamble:**

```glsl
precision mediump float;
varying vec2 v_uv;                  // 0..1, bottom-left origin (standard GL)

uniform float u_time;               // Elapsed seconds (fixed to stillTime when paused)
uniform vec2  u_resolution;         // Backing canvas pixel size (w, h)
uniform float u_dpr;                // Effective render pixel ratio
uniform float u_speed;              // 0.0..4.0
uniform float u_intensity;          // 0.0..2.0

// Resolved active CodeAlta shell palette (sRGB 0..1; updated only on theme/palette change)
uniform vec3  u_colorBg;
uniform vec3  u_colorPanel;
uniform vec3  u_colorAccent;
uniform vec3  u_colorText;
uniform float u_isDark;             // 1.0 dark, 0.0 light

// Optional image & emission mask textures (uploaded with UNPACK_FLIP_Y_WEBGL = true so v_uv matches visual top-down)
uniform sampler2D u_image;
uniform float     u_hasImage;
uniform vec2      u_imageResolution;
uniform vec2      u_imagePosition;  // Focal point 0..1
uniform float     u_imageFit;       // 0 = cover, 1 = contain, 2 = fill, 3 = tile
uniform sampler2D u_mask;
uniform float     u_hasMask;

vec2 sceneImageUv(vec2 uv) {
  if (u_imageResolution.x <= 0.0 || u_imageResolution.y <= 0.0 || u_imageFit > 1.5) return uv;
  float canvasAspect = u_resolution.x / max(u_resolution.y, 1.0);
  float imageAspect  = u_imageResolution.x / max(u_imageResolution.y, 1.0);
  bool cover = u_imageFit < 0.5;
  vec2 scale = (cover ? canvasAspect > imageAspect : canvasAspect < imageAspect)
    ? vec2(1.0, imageAspect / canvasAspect)
    : vec2(canvasAspect / imageAspect, 1.0);
  return (uv - u_imagePosition) * scale + u_imagePosition;
}
```

- **Custom uniforms:** At most `8` custom uniforms (`float`, `vec2`, `vec3`, or `#rrggbb` → `vec3`), staying comfortably inside WebGL1's guaranteed minimum `MAX_FRAGMENT_UNIFORM_VECTORS = 16` even alongside host uniforms. Keys must match `^u_[a-zA-Z][a-zA-Z0-9_]{0,31}$` and never collide with reserved names.
- **Shared C# & TS Static Pre-Check (`SceneShaderPrecheck`, lint & accident guard — NOT a security sandbox):**
  - Token-level lexer (strips `//` and `/* */` comments; tested against an identical shared JSON test corpus in both `CodeAlta.Catalog.Tests` and `sceneShaderPrecheck.test.ts`).
  - Enforces UTF-8, no NUL bytes, `<= 16 KiB`, `<= 400` lines, no `<script`/`</script`.
  - Rejects `#version`, `#extension`, `#pragma`, `#line`, `#include`, `#define` (prevents macro-expansion obfuscation), `while`, `do`, and `for` loops lacking a constant integer upper bound `<= 64`.
  - Requires `void main()` and a write to `gl_FragColor`.
  - WebGL compile/link failure never throws into React: falls back to static `<img>` / `preview` / solid fill and reports structured diagnostics.

### 4.3 WebGL Context Pool, Zero-Cost Disabled Path & Lifecycle Hygiene

CodeAlta already uses WebGL in [TerminalSurface.ts](../../src/CodeAlta/frontend/src/terminal/TerminalSurface.ts#L137) and Slides [boardModel.ts](../../src/CodeAlta/frontend/src/stage/boardModel.ts#L266). Scene shaders must be strictly subordinate to active workspaces:

1. **Zero allocation when disabled or static:** `webglContextPool` is lazily initialized on the first active shader mount. Static SVG/WebP scenes and disabled tabs allocate **0** WebGL contexts and **0** timers.
2. **Bounded Context Pool (max `3` live scene WebGL contexts per window):**
   - **Priority:** (1) Open `ScenePickerWindow` live preview → (2) Active focused visible session tab → (3) Other visible split panes ordered by most-recent focus.
   - Hidden tabs (`!visible || !observing`), minimized windows (`document.hidden`), and paused scenes release their context slot after a 500 ms debounce (cancelled immediately on unmount or re-show) and clean up all textures, buffers, shaders, and programs before calling `WEBGL_lose_context`.
   - Excess visible split panes beyond 3 gracefully display their static `<img>` / `preview.webp` (never a blank black canvas).
3. **StrictMode & Disposal Safety:** Every `SceneBackdrop` effect uses an `AbortController` to cancel pending `fetch`/image loads, clears delayed release timers, removes `webglcontextlost` / `webglcontextrestored` listeners, and disposes textures (`<= 16 MiB` texture budget per context).
4. **Resolution & Frame-Rate Caps:**
   - Backing canvas capped at `1280×720` (`effectiveDpr = min(devicePixelRatio, 1.0)`), upscaled cleanly via CSS.
   - Single shared `requestAnimationFrame` scheduler across active scene canvases, defaulting to **30 FPS** (per-scene `fps` in `{ 15, 24, 30, 60 }`).
   - **Frame-pacing degradation monitor:** Tracks actual `rAF` frame intervals across rolling windows (not naive `gl.drawArrays` CPU submission time). If sustained frame intervals exceed `2.5×` target for 3 seconds (indicating compositing/GPU overload), automatically pauses the scene shader, falls back to static image, and surfaces a non-blocking toast (*"Scene animation paused to keep CodeAlta responsive"*).
5. **Window-Region Safety (`#164`):** `.scene-backdrop` renders strictly inside `.session-scene-host` (never inside title-bar `app-region` drag zones) with `position: absolute; inset: 0; pointer-events: none; contain: strict;`.

---

## 5. Scopes, Discovery, Trust & Skill Sharing

### 5.1 Five Discovery Roots

| Scope | Path on Disk | Editable | Trust Requirement |
| --- | --- | --- | --- |
| **Project** | `<project>/.alta/scenes/<id>/` (+ inherited monorepo ancestors via `ProjectResourceRoots`, nearest first) | Own project via `alta scene` (inherited is read-only) | Static/preset scenes usable when user picks them; repo `[appearance]` auto-selection and custom `.frag` shaders require explicit local approval in `SceneTrustStore`. |
| **Space** | `~/.alta/spaces/<space-id>/scenes/<id>/` | Yes | Static/preset trusted; custom `.frag` requires approval when imported/modified externally. |
| **Global** | `~/.alta/scenes/<id>/` | Yes | Static/preset trusted; custom `.frag` requires approval when imported/modified externally. |
| **Skill** | `<skillRootPath>/scenes/<id>/` discovered via `SkillCatalogQuery.ForProject` with active `SpaceFilter` (using actual `SkillRootPath`, respecting validity & shadowing, never assuming folder names!) | Read-only (import/duplicate to edit) | Static/preset usable when user selects; custom `.frag` requires SHA-256 approval (does NOT trust `SkillRootRegistration.IsTrusted` as shader execution authority!). |
| **Built-in** | `<app>/content/scenes/<id>/` (dev fallback: `src/CodeAlta/BuiltinScenes/<id>/`) | Read-only | Audited & shipped with CodeAlta Desktop. |

### 5.2 Canonical Scene References (`SceneRef`)

Every persisted selection stores an **explicitly qualified** reference so a global selection never silently changes meaning when switching projects:

- `builtin:<id>` — e.g. `builtin:sky-lanterns`
- `global:<id>` — e.g. `global:my-studio`
- `space:<space-id>/<id>` — e.g. `space:work/clean-grid`
- `project:<project-id>/<id>` (written as `project:<id>` inside that project's own `.alta/config.toml` or `projects/<slug>.md`, normalized with owner project ID at runtime)
- `skill:<skill-name>/<id>` — e.g. `skill:cyberpunk-pack/neon-rain`
- `none` — explicitly disables scene at this scope (distinct from `null`/absent, which means **inherit** from parent scope!)

CLI convenience: an unqualified `<id>` is accepted for interactive lookup (`alta scene show <id>`) in deterministic precedence `project (own → inherited) → space → global → skill → builtin`, and resolved to its canonical qualified `SceneRef` before persisting.

### 5.3 Desktop-Gated Zero-Duplication Built-in Skill (`codealta-scenes`)

- **Path:** `src/CodeAlta.Catalog/BuiltinSkills/codealta-scenes/SKILL.md`
- **Host gating:** Gated in `BuiltInCodeAltaSkillRootProvider` / `SkillCatalog` (or exposed only when the host registers `IAltaScenes` / Desktop capability) so `altatui` and `altacli` agents never see unavailable `alta scene` instructions. Update the exact built-in skill list test in [SkillCatalogTests.cs](../../src/CodeAlta.Catalog.Tests/SkillCatalogTests.cs#L488).
- **Zero disk duplication:** `BuiltinSkills/codealta-scenes/` contains ONLY `SKILL.md` (no copied images or shaders). `SKILL.md` lists a compact reference index of all 24 built-in scenes by technique and directs agents to inspect any built-in sample live via `alta scene list --scope builtin` and `alta scene show builtin:<id> --include-files`, or scaffold from one via `alta scene create <id> --from builtin:<id>`.
- **Skill sharing (`alta scene export`):**
  - `alta scene export <ref> --to-skill <skill-name> [--scope global|project]` copies validated scene files into `<skills-root>/<skill-name>/scenes/<id>/`.
  - If `<skill-name>/SKILL.md` does **not** exist, generates a clean starter `SKILL.md`. If an authored `SKILL.md` **already exists**, NEVER overwrites it — only appends/updates a clearly delimited scene entry when `--update-skill-doc` is passed, or leaves `SKILL.md` untouched and prints the scene ref!

---

## 6. Scoped Appearance Cascade, Multi-Window & Persistence

### 6.1 Storage Model & Persistence Rules

```csharp
// src/CodeAlta.Catalog/Scenes/ScopedAppearance.cs
public sealed record ScopedAppearance(
    string? Scene = null,               // Qualified SceneRef, "none", or null (inherit)
    bool? MatchSceneTheme = null,       // null = inherit
    string? Theme = null,               // "dark" | "light" | "system" | null (inherit)
    bool? Darker = null,                // null = inherit
    string? ColorScheme = null,         // built-in id, "custom:<id>", or null (inherit)
    int? TimelineOpacity = null,        // 30..100, or null (inherit / scene default)
    int? PromptOpacity = null);         // 45..100, or null (inherit / scene default)
```

| Scope | Storage Location | Required Catalog Updates |
| --- | --- | --- |
| **Global** | `DesktopPreferences` (`preferences.json`) for `Scene`, `MatchSceneTheme`, `SceneMotion` (`"auto"\|"on"\|"off"`), `SceneCustomOpacity` (`bool`), `SceneTimelineOpacity` (`30..100`), `ScenePromptOpacity` (`45..100`); existing `localStorage` for `theme`/`darker`/`colorScheme` + warm cache `codealta.desktop.scene.v1` for zero-flash startup when a scene is active. | `DesktopPreferences.cs`, `builtInSettings.json`, `DesktopSettingBindings.cs`. |
| **Space** | `SpaceSettings.Appearance` in `~/.alta/spaces/<id>.md` front matter (`appearance:` block). | Update `SpaceSettings.cs` (`IsEmpty`, `Problem()`, `Sanitized()`), `CatalogYamlSerializer.cs`, `SpaceCatalog.cs`, `SpacesRpc.cs` (`CopySetupAsync` copies appearance optionally). **Space deletion:** disclose custom scenes in [SpacePage.tsx](../../src/CodeAlta/frontend/src/spaces/SpacePage.tsx#L105) confirmation and move any user-authored space scenes into `~/.alta/scenes/<space>-<id>/` (preserving user artwork instead of silent deletion!) unless the user explicitly checks *"Delete scenes in this space"*. |
| **Project (Repo)** | Optional `[appearance]` in `<project>/.alta/config.toml` (inherited via `ProjectResourceRoots`). | Update `CodeAltaConfigDocument.cs`, `CodeAltaConfigDocumentCopy.cs`, `CodeAltaConfigStore` (preserve comments/layout under `ConfigFileLock`, revision-aware saves, `RejectUnknownSettings` recognition). **Requires local approval in `SceneTrustStore` before taking effect!** |
| **Project (User)** | `ProjectDescriptor.Appearance` in `~/.alta/projects/<slug>.md` front matter; computed `InheritedAppearance` (never written by `ForFile()`). | Update `ProjectDescriptor.cs` (`Copy()`, `ForFile()`), `CatalogYamlSerializer.cs`, `ProjectCatalog.SubProjects.cs` (computed inheritance from parent repo). |
| **Session (Ephemeral)** | Bounded LRU map in `DesktopSceneStore` (max `64` entries, matching `DesktopShell.cs:809`), cleared on exit or session close. | Never persisted to disk or `appearance.json`. |

### 6.2 Per-Property Precedence Table (Fixing Global `matchSceneTheme`)

Because global `theme` (`"dark"`) and `colorScheme` (`"blueprint"`) always have baseline values, **baseline global preferences sit BELOW matched scene recommendations**, while explicit scoped overrides at a strictly higher specificity sit ABOVE:

| Priority (Highest → Lowest) | `scene` | `theme` / `darker` / `colorScheme` (each resolved independently!) | `timelineOpacity` / `promptOpacity` |
| --- | --- | --- | --- |
| **1. Temporary Picker Preview** | Picker preview scene | Picker preview choice / matched scene | Picker preview slider |
| **2. Session Ephemeral Preview** | Session preview ref (`alta scene preview`) | Matched scene (if `matchSceneTheme` on) | Scene default |
| **3. Project (User)** (`projects/<slug>.md`) | Explicit ref or `"none"` | Explicit Project-User override | Explicit Project-User override |
| **4. Project (Repo, Approved)** (`.alta/config.toml`) | Approved repo ref or `"none"` | Approved repo override | Approved repo override |
| **5. Space** (`spaces/<id>.md`) | Explicit ref or `"none"` | Explicit Space override | Explicit Space override |
| **6. Winning Scene Recommendation** *(only when `effectiveMatchSceneTheme == true` AND no explicit override at a scope strictly higher than the scene's winning scope)* | — | `scene.appearance.preferredTheme`, `preferredDarker`, `preferredColorScheme` (independently; omitted property falls through!) | `scene.surface.timelineOpacity` / `promptOpacity` *(only when no explicit override above AND global `scene_custom_opacity == false`)* |
| **7. Global User Baseline** (`preferences.json` / `localStorage`) | Global `appearance.scene` (default `"none"`) | Global `appearance.theme`, `appearance.darker`, `appearance.color_scheme` | Global `appearance.scene_timeline_opacity` / `scene_prompt_opacity` (when `scene_custom_opacity == true`), else safe theme-aware floor (`84/88` dark, `90/92` light) |

**Key Edge-Case Rules (Table-Driven Unit Tested):**
- **Manual theme change while global scene is active:** If the user explicitly changes **Theme**, **Darker**, or **Color scheme** in Settings or the title bar while a global scene is active with `matchSceneTheme == true`, automatically flip `matchSceneTheme` to `false` (and show a subtle hint in the Scene card: *"Using your custom theme · Match scene's theme"*). That way the user's explicit click ALWAYS wins immediately!
- **3-state Motion (`appearance.scene_motion`):** `"auto"` (animate unless OS `prefers-reduced-motion: reduce`), `"on"` (always animate, even under reduced motion), `"off"` (always paused). Explicit Play/Resume always works!
- **Missing / unapproved scene reference:** If a configured `sceneRef` is missing, invalid, or unapproved, `effective.scene = null` and `effective.sceneRef = null`, while `effective.unresolvedRef` carries the ref + reason (`"missing" | "approval_required" | "invalid"`) so the UI/CLI can show an actionable prompt without breaking the type contract.
- **Explicit `none` vs `inherit` (`null`):** Setting Space or Project scene to `"none"` stops inheritance from Global/Space and restores the zero-cost disabled path for that scope. Setting it to `null` (`inherit`) resumes inheriting from the parent scope.

### 6.3 Multi-Window Isolation & Native Chrome Routing

- **Per-window native chrome:** Update `BootRpc.appearance` and [DesktopWindows.ApplyAppearance](../../src/CodeAlta/Desktop/Windows/DesktopWindows.cs#L818) to accept `NeoRpcContext.ViewLabel` and update **only the calling window's native frame/titlebar**, never broadcasting a secondary window's project theme to every open window!
- **Startup appearance (`appearance.json`):** Only the **main window's committed baseline appearance** (never temporary previews from `appearancePreview`/`scenePreviewStore`, and never secondary-window transient project overrides) is persisted to `appearance.json` via `DesktopAppearanceKeeper`.
- **`alta scene current` contract:** Returns the resolved layers + effective scene & appearance for `(sessionId, spaceId, projectId)`. If the session is currently visible in a window, reports that window's `viewLabel` and live effective state; if hidden or headless/no window reported, computes deterministically from host-owned stores + main window's last reported global `theme`/`darker`/`colorScheme` (`stateSource: "computed"`).

---

## 7. Real DOM Structure, Translucent Surfaces & WCAG AA Readability

### 7.1 Matching the Actual Tab Factory (`SessionTabStrip.tsx` & `main.tsx`)

Inspecting [SessionTabStrip.tsx](../../src/CodeAlta/frontend/src/SessionTabStrip.tsx#L588-L620) and [main.tsx](../../src/CodeAlta/frontend/src/main.tsx#L8229) shows:
- `.session-tab-content` is rendered for drafts, running sessions, **and file/editor tabs**.
- Draft tabs wrap `NewSessionWorkspace` inside `.active-session-content`.
- Running sessions render `.session-workspace` directly inside `.session-tab-content` (and headless retained `background` tabs render outside FlexLayout with `visible = false`).
- `.ide-shell .session-workspace` is `width: 100%` ([style.css:804](../../src/CodeAlta/frontend/src/style.css#L804)) and centers content via internal `--session-inset` ([style.css:3489–3502](../../src/CodeAlta/frontend/src/style.css#L3489)).

**Exact integration:** Introduce `<SessionSceneLayer>` ONLY in the draft-tab and visible running-session tab render paths (never around `renderFile`, never around headless `background` sessions):

```tsx
// When effective.scene is null (disabled / "none"), SessionSceneLayer renders children directly with ZERO extra wrapper DOM or styles!
export function SessionSceneLayer({ effective, visible, observing, paletteKey, children }: SessionSceneLayerProps) {
  if (!effective.scene) return <>{children}</>;
  return (
    <div
      className="session-scene-host"
      data-has-scene="true"
      data-scene-tone={effective.scene.appearance?.tone ?? "adaptive"}
      style={sceneSurfaceVars(effective)}
    >
      <SceneBackdrop
        scene={effective.scene}
        visible={visible}
        observing={observing}
        paused={effective.animationsPaused}
        paletteKey={paletteKey}
      />
      <div className="session-scene-foreground">{children}</div>
    </div>
  );
}
```

### 7.2 Single-Layer Translucency & Contrast Guarantees

To avoid compounding opacity across nested elements ([style.css:891–919](../../src/CodeAlta/frontend/src/style.css#L891) & [style.css:3695–3697](../../src/CodeAlta/frontend/src/style.css#L3695)) and to guarantee WCAG AA (`>= 4.5:1`) contrast in **both** Dark and Light themes:

1. **Draft Welcome (`NewSessionWorkspace`):**
   - Override `.welcome-content` (`min-height: 100%` at [style.css:255](../../src/CodeAlta/frontend/src/style.css#L255)) when inside `.session-scene-host[data-has-scene="true"]` so `.new-session-welcome` is a centered flex container and `.welcome-content` shrinks to fit its text (`min-height: auto; width: fit-content; max-width: min(560px, 100%); margin: auto;`) inside a frosted pill card — letting the scene breathe full-bleed just like the reference mockups.
2. **Running Timeline (Single-Layer Card Translucency + `timelineEmphasis` Harmony):**
   - Keep `.timeline-scroll` and `.conversation` **transparent** so the scene shines cleanly in the `--session-inset` side margins and in the gaps between cards!
   - Apply `--scene-timeline-opacity` **once** on `.timeline-message` and `.timeline-tool-group` base surface by deriving `--scene-card-surface: color-mix(in srgb, var(--panel) var(--scene-timeline-opacity), transparent)` and mixing semantic tint (`--entry-active-tint`) against `--scene-card-surface` (preserving `timelineEmphasis.css` left accents, hover opacity, borders, and elevation!).
   - Keep code blocks (`.markdown-content pre`), tables, error/attention cards, and dialogs firmer (`>= 94%` opaque) so syntax highlighting, diffs, and errors never lose clarity.
3. **Prompt Composer (Single-Layer Monaco Transparency):**
   - Apply the translucent surface **once** on `.owned-session.prompt-surface`:
     `background: color-mix(in srgb, var(--panel) var(--scene-prompt-opacity), transparent); backdrop-filter: blur(var(--scene-prompt-blur, 8px));`
   - Set `--prompt-editor-background: transparent;` on `.session-scene-host[data-has-scene="true"] .prompt-surface` so `.prompt-editor`, `.monaco-editor`, `.monaco-editor-background`, `.margin`, and `.inputarea` do NOT stack 4 translucent fills on top of each other! Give `.prompt-editor` a crisp `1px solid var(--line-strong)` border and subtle inner shade (`color-mix(in srgb, var(--bg) 28%, transparent)` on `.prompt-editor` alone).
4. **WCAG AA Contrast Guardrail (Dark & Light):**
   - Always tint reading cards with the **active shell's `var(--panel)` / `var(--bg)`**, never an arbitrary scene hex.
   - Apply a subtle **theme-harmony veil** over `.scene-backdrop` whenever a scene's `tone` opposes the active theme (e.g., dark artwork behind a light theme gets a soft light wash; bright artwork behind a dark theme gets a soft dark wash).
   - **Theme-aware safe defaults:**
     - Dark / Darker theme default: Timeline `84%` (range `30–100%`), Prompt `88%` (range `45–100%`).
     - Light theme default: Timeline `90%` (range `30–100%`), Prompt `92%` (range `45–100%`) — keeping Blueprint Light's `--muted` (`#5f6b7c`) `>= 4.5:1` even over pure black artwork pixels!
     - Show a non-blocking readability warning below `65%` (dark) / `82%` (light).
   - **High-Contrast / Forced-Colors Override:**
     ```css
     @media (prefers-contrast: more), (forced-colors: active) {
       .scene-backdrop { display: none; }
       .session-scene-host[data-has-scene="true"] {
         --scene-timeline-opacity: 100%;
         --scene-prompt-opacity: 100%;
         --scene-prompt-blur: 0px;
       }
     }
     ```

---

## 8. Desktop Host Services, Hardened Asset Serving & RPC

### 8.1 Hardened Asset Serving (`DesktopSceneResources`)

Plugged into `DesktopStartupResources` ([DesktopPluginStartup.cs](../../src/CodeAlta/Desktop/DesktopPluginStartup.cs#L54)) on `app://codealta` under prefix `/_scenes/`:

- **Per-Asset Opaque Tokens:** `/_scenes/<asset-token>` — each token is bound in memory to one exact `(SceneRef, AssetRole, CanonicalFilePath, ContentSha256, ContentType)`. No arbitrary subpath traversal under a directory is possible.
- **Revocation & Cache Control:** Updating or deleting a scene mints a new token and revokes old tokens immediately. Responses use `Cache-Control: private, max-age=3600` (with unique content-bound tokens; never `public, max-age=31536000` on mutable/private user files!).
- **HTTP & Security Headers:**
  - Accept only `GET` and `HEAD`; return explicit `404` for unknown/revoked tokens before SPA fallback (following [DesktopPluginModules.cs:229](../../src/CodeAlta/Desktop/DesktopPluginModules.cs#L229)).
  - Every response sets `X-Content-Type-Options: nosniff` and `Content-Security-Policy: default-src 'none'; sandbox`.
  - SVGs are served **only from the sanitized byte buffer** produced by `SceneSvgSanitizer` (never raw untrusted disk bytes!).
  - Raster files are verified by magic bytes + decoded pixel cap (`<= 4096×4096`, single frame) and checked with `LinkFreePath` before opening.
  - Zero changes to `neoastra.json` CSP (`'self'` already permits `img-src` and `connect-src`).

### 8.2 NeoAstra RPC Service (`ScenesRpc.cs`)

Register `[NeoRpcService("scenes", Version = 1)]` in `src/CodeAlta/Desktop/Rpc/ScenesRpc.cs` and register it in [DesktopRpcWarmup.cs](../../src/CodeAlta/Desktop/Rpc/DesktopRpcWarmup.cs#L36):

| Method | Kind | Purpose & Lifecycle Rules |
| --- | --- | --- |
| `list` | Command | Epoch-checked; lists scenes for `(spaceId, projectId)` with opaque `/_scenes/<token>` URLs, trust status (`trusted \| approval_required`), metadata, editability, and diagnostics. Returns `unavailable` when host is absent. |
| `resolve` | Command | Epoch-checked; returns `ScopedAppearance` layers, trust state, and effective resolved scene for `(spaceId, projectId, sessionId)`. |
| `setSelection` | Command | Epoch-checked; updates `global` (via `DesktopSettings` policy), `space`, `project-user`, `project-repo`, or `session` (ephemeral preview). Rejects stale revisions on file-backed saves. |
| `approve` | Command | Explicitly records user approval in `SceneTrustStore` for a specific repo `[appearance]` revision or custom `shader.frag` SHA-256 (Desktop UI only; never auto-callable by agents!). |
| `duplicate` / `delete` / `reveal` | Command | Epoch-checked management of editable scenes. |
| `capturePreview` | Command | Runs deterministic sealed preview capture for an editable scene; honors `CancellationToken`. |
| `watch` | **Channel** (`NeoRpcChannel<SceneWatchEvent>`) | Following [SnippetsRpc.cs](../../src/CodeAlta/Desktop/Rpc/SnippetsRpc.cs#L197): sends an initial snapshot/epoch token, then bounded coalesced invalidations (`catalogChanged`, `selectionChanged`, `trustChanged`, `sessionPreviewChanged`). |

**Mandatory Guardrails & Fixtures:**
- Update [RpcChannelBudgetTests.cs](../../src/CodeAlta.Desktop.Tests/RpcChannelBudgetTests.cs#L23): increment `Offered` from `43` to `44` (within `PageBudget = 48`) and document `scenes.watch`.
- Export `scenes` stub in `src/CodeAlta/frontend/src/demo-api.ts` and `src/CodeAlta/frontend/src/projectFocus.neoastra.mount.ts`.
- Add `DesktopJsonContext` registrations for all RPC request/response/event DTOs (AOT/trimmer-safe, zero reflection).

### 8.3 Settings Catalog Integration (`builtInSettings.json` + `DesktopSettingBindings.cs`)

All settings use **existing supported setting kinds** (zero broken nullable integers; verified against [SettingValues.cs](../../src/CodeAlta/Desktop/Settings/SettingValues.cs#L80) and [SettingControl.tsx](../../src/CodeAlta/frontend/src/settings/SettingControl.tsx#L51)):

| Setting ID | Kind | Default | Owner | Agents |
| --- | --- | --- | --- | --- |
| `appearance.scene` | `text` | `"none"` | `host` | `readWrite` |
| `appearance.scene_match_theme` | `boolean` | `true` | `host` | `readWrite` |
| `appearance.scene_motion` | `choice` (`auto`, `on`, `off`) | `"auto"` | `host` | `readWrite` |
| `appearance.scene_custom_opacity` | `boolean` | `false` | `host` | `readWrite` |
| `appearance.scene_timeline_opacity` | `integer` (`30–100`) | `84` | `host` | `readWrite` |
| `appearance.scene_prompt_opacity` | `integer` (`45–100`) | `88` | `host` | `readWrite` |

Bound in [DesktopSettingBindings.cs](../../src/CodeAlta/Desktop/Settings/DesktopSettingBindings.cs#L83), persisted atomically in `DesktopPreferences`, and announced with **Undo** in the window on any non-window mutation.

---

## 9. `alta scene` Live Tool Commands & Security Policy

Add `IAltaScenes` and `BuiltInAltaCommandContributor.Scenes.cs` in `CodeAlta.LiveTool`, wired only in Desktop via `DesktopAltaScenes`. Add `"scene"` to `PluginAltaCommandContributor.ReservedRootCommands` (excluded from `AltaCommandRegistryOptions.Cli` and `Node`).

### Command Surface & Host-Guided Authoring (No `AgentWriteGuard` Hole!)

Because [AgentWriteGuard.cs](../../src/CodeAlta.Agent/Runtime/Tools/AgentWriteGuard.cs#L27) intentionally protects `<project>/.alta/` (except `plans/` and `tasks/`), agents author scenes entirely through validated `alta scene` commands rather than writing directly into `.alta/scenes/`:

| Command | Policy | Sandbox Allowed | Behavior |
| --- | --- | --- | --- |
| `alta scene list [--scope all\|builtin\|global\|space\|project\|skill] [--space <id>] [--project <id>] [--category <cat>] [--animated] [--detailed]` | Read | Yes | Lists visible scenes (`alta.scene.refs` / `alta.scene`) with trust status & problems. |
| `alta scene show <ref> [--include-files]` | Read | Yes (catalog refs only, no arbitrary paths) | Returns descriptor, resolved assets, shader uniforms, and (for trusted/built-in scenes) file paths so agents can study built-in samples. |
| `alta scene current [--session <id>] [--space <id>] [--project <id>]` | Read | Yes | Reports effective scene, theme, scheme, opacities, motion, and winning scope per property. |
| `alta scene validate <ref>` | Read | Yes (catalog refs only) | Runs schema, asset caps, SVG allowlist rebuild, GLSL pre-check, and contrast warnings. |
| `alta scene create <id> --scope global\|space\|project [--space <id>] [--project <id>] [--from <ref>] [--stdin]` | Mutating | No | Creates a staged scene folder with `scene.json` (preview optional until `capture` or asset set, avoiding any bootstrap deadlock!). |
| `alta scene asset set <ref> --role image\|mask\|shader\|preview (--from <workspace-file> \| --stdin)` | Mutating | No | Validates (`LinkFreePath`, pixel/byte caps, `SceneSvgSanitizer`, `SceneShaderPrecheck`) and atomically copies an asset into an editable scene folder. |
| `alta scene update <ref> --stdin` | Mutating | No | Validates and atomically replaces `scene.json` (`StagedFileReplacement`). |
| `alta scene capture <ref> [--time <sec>] [--width 480] [--height 270]` | Mutating | No (gated by `CommandRefusalAsync`!) | Renders `preview.webp` via sealed Chromium using the shared scene renderer + explicit `window.__sceneReady` signal, then encodes WebP via SkiaSharp (with SkiaSharp static-raster fallback only for non-shader raster scenes). |
| `alta scene delete <ref>` | Disruptive | No | Removes an editable scene folder (`global`, `space`, `project`; refuses `builtin` and `skill`). |
| `alta scene preview <ref\|none> [--session <id>]` | Mutating | No | Applies a **trusted/approved** scene ephemerally to the calling (or named) session tab. Refuses unapproved custom GLSL (`scene.approvalRequired`). |
| `alta scene apply <ref\|inherit\|none> --scope global\|space\|project [--space <id>] [--project <id>] [--match-theme true\|false] [--timeline-opacity <n\|scene>] [--prompt-opacity <n\|scene>]` | Mutating | No | Persists selection. `--scope global` routes through `IAltaSettings.SetAsync` (single Undo-announced policy per [doc/live-tool.md](../../doc/live-tool.md#L148)); help explicitly states *"Only when the user asks for it."* |
| `alta scene motion <auto\|on\|off>` | Mutating | No | Routes through `IAltaSettings.SetAsync("appearance.scene_motion", ...)` (Undo-announced, only when user asks). |
| `alta scene export <ref> --to-skill <skill-name> [--scope global\|project] [--update-skill-doc]` | Mutating | No | Bundles scene into `<skills-root>/<skill-name>/scenes/<id>/`; generates starter `SKILL.md` only if missing (never overwrites an authored `SKILL.md`). |
| `alta scene import <source-ref> --scope global\|space\|project [--id <id>] [--space <id>] [--project <id>]` | Mutating | No | Validates and copies a scene from a skill/built-in into an editable scope (resets custom shader approval for review if non-built-in). |

### Sandbox & Safety Enforcement

- **Explicit allowlist in `AltaSandboxGate.cs`:** Allow ONLY `scene list`, `scene show`, `scene current`, and `scene validate` (catalog refs only) for sandboxed sessions; never blanket-allow the `scene` root.
- **Host browser capture gate:** `alta scene capture` passes through `CommandRefusalAsync` ([BuiltInAltaCommandContributor.cs:8698](../../src/CodeAlta.LiveTool/BuiltInAltaCommandContributor.cs#L8698)) — refused whenever shell is disabled, sandboxed, or command review disallows host execution.
- **Space containment:** Agent callers may access/edit only their own space (`SpaceFilter`) and its projects.

---

## 10. Desktop UI Design

### 10.1 Settings › Appearance › Session Scene Card (`SceneSettingsCard.tsx`)

Placed under **Theme and colors** in [AppearanceSettings.tsx](../../src/CodeAlta/frontend/src/AppearanceSettings.tsx):
- **Active scene row:** 16:9 `preview.webp` (or "None" tile), name, scope badge, animated badge, **Choose scene…** button (opens `ScenePickerWindow`), and **Clear** button.
- **Match scene's color theme** switch (`appearance.scene_match_theme`; shows which theme/scheme the scene prefers, and notes if manually overridden).
- **Scene animation** segmented control (`Auto` / `On` / `Off`, bound to `appearance.scene_motion`).
- **Surface opacity controls:** **Timeline opacity** (`30–100%`) and **Prompt opacity** (`45–100%`) sliders with scene-default markers, **Use scene defaults** reset button (flips `appearance.scene_custom_opacity = false`), and a readability hint below safe contrast thresholds (`65%` dark / `82%` light).

### 10.2 Scene Picker Window (`ScenePickerWindow.tsx`)

Resizable `AppWindow` dialog (following `TimelineEmphasisWindow` inside [TimelineEmphasisSetting.tsx:37](../../src/CodeAlta/frontend/src/timelineEmphasis/TimelineEmphasisSetting.tsx#L37)):
- **Top bar:**
  - **Target scope selector:** `Global` | `Space: <current>` | `Project: <current>` (supports explicit **Inherit**, **None**, or specific scene!).
  - **Source tabs:** `All` · `Built-in` · `Global` · `Space` · `Project` · `Skills`.
  - **Filters:** Search box, category chips (`All`, `Scenic`, `Illustrated`, `Shaders`, `Minimal`), `Animated` toggle.
- **Left Grid:** Fast 16:9 `preview.webp` cards (zero WebGL contexts in the grid!). First tile is **None** (plus **Inherit** when targeting a Space or Project). Cards show title, animated sparkle icon, preferred color-scheme dot, scope pill, lock/shield badge if custom shader awaits approval, active check, and `⋯` menu (**Duplicate**, **Open folder**, **Delete**).
- **Right Live Try-On Stage:**
  - Renders the selected scene live (priority slot #1 in `webglContextPool`) with a **Draft** / **Conversation** mockup toggle (showing real Markdown/code/tool cards + frosted prompt composer), live **Play/Pause**, **Match scene theme**, **Timeline/Prompt opacity** sliders, an inline **Approve custom shader** review panel (showing shader source & SHA-256) when needed, and a **"Preview in window"** toggle (`scenePreviewStore`, reverted cleanly on Cancel and never written to `appearance.json`).
  - Footer: **Open scenes folder**, **Create with CodeAlta…** (opens a draft prompt activating `/codealta-scenes`), **Cancel**, **Apply**.

### 10.3 Space, Project & Command Palette Hooks

- **Space Settings:** Add `"appearance"` to [spaces/spaceSummary.ts](../../src/CodeAlta/frontend/src/spaces/spaceSummary.ts#L8) and `SpaceAppearance.tsx` tab in [SpacePage.tsx](../../src/CodeAlta/frontend/src/spaces/SpacePage.tsx) for Space Scene (`Inherit` / `None` / Choose…), Theme, Darker, Color scheme, Match scene theme, and Opacity overrides. Update `SpacePage.tsx` delete popover to disclose Space scenes (default: preserve by moving to Global; optional checkbox to delete).
- **Project Explorer Menu:** Add `appearance` callback to `ProjectRowAuthority` in [ProjectRowActions.tsx](../../src/CodeAlta/frontend/src/explorer/ProjectRowActions.tsx) opening `ProjectAppearancePopover.tsx` (personal override in `projects/<slug>.md`, plus explicit repo approval card when `.alta/config.toml` declares `[appearance]`, and optional *"Save as team default in `.alta/config.toml`"*).
- **Command Palette (`commandRegistry.ts:51`):** Register *Choose session scene…*, *Toggle scene animation*, *Clear session scene*, and *Disable all scenes (safe reset)*.
- **Localization:** Add translations across all 6 locales (`en`, `es`, `fr`, `de`, `ja`, `zh-CN`) in `scenes/messages.ts` + `localization.ts`.

---

## 11. Built-in Catalog: 24 Curated Scenes

All 24 scenes live in `src/CodeAlta/BuiltinScenes/<id>/`, linked into Desktop output via `<Content Include="BuiltinScenes\**\*" Link="content/scenes/%(RecursiveDir)%(Filename)%(Extension)" CopyToOutputDirectory="PreserveNewest" Pack="false" />` in [CodeAlta.csproj](../../src/CodeAlta/CodeAlta.csproj#L51) (exact same pattern as `site/docs` — zero assets in `CodeAlta.Tui` or `CodeAlta.Cli`).

### Milestone 1 Built-ins — 14 Static Vectors, Pure Preset Shaders & Preset Overlays

| # | ID | Name | Category | Layers | Preferred Theme / Scheme | Defaults (TL / Prompt) |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | `mountain-sunset` | Mountain Sunset | Scenic | Static SVG | `dark` / `plum` | `82%` / `88%` |
| 2 | `ocean-tide` | Ocean Tide | Scenic | SVG + `waves` preset overlay | `dark` / `kale` | `82%` / `88%` |
| 3 | `northern-lights` | Northern Lights | Scenic | SVG + `aurora` preset overlay | `dark` / `kale` | `84%` / `88%` |
| 4 | `night-sky` | Night Sky | Scenic | SVG + `starfield` preset overlay | `dark` (`darker`) / `blueberry` | `80%` / `86%` |
| 5 | `desert-dunes` | Desert Dunes | Scenic | Static SVG | `light` / `orange` | `90%` / `92%` |
| 6 | `misty-pines` | Misty Pines | Scenic | Static SVG | `light` / `kale` | `88%` / `92%` |
| 7 | `cherry-blossom` | Cherry Blossom | Scenic | SVG + `petals` preset overlay | `light` / `cherry` | `90%` / `92%` |
| 8 | `rainy-day` | Rainy Day | Scenic | SVG + `rain` preset overlay | `dark` / `blueprint` | `84%` / `88%` |
| 9 | `aurora-veil` | Aurora Veil | Shader | Pure `aurora` preset | `dark` / `kale` | `84%` / `88%` |
| 10 | `liquid-mesh` | Liquid Mesh | Shader | Pure `mesh` preset (adaptive) | *(adaptive)* / `blueprint` | `82%` / `88%` |
| 11 | `deep-starfield` | Deep Starfield | Shader | Pure `starfield` preset | `dark` (`darker`) / `elderberry` | `82%` / `88%` |
| 12 | `topographic-flow` | Topographic Flow | Shader | Pure `topographic` preset (adaptive) | *(adaptive)* / `blueprint` | `80%` / `86%` |
| 13 | `blueprint-grid` | Blueprint Grid | Minimal | Static SVG (adaptive) | *(adaptive)* / `blueprint` | `78%` / `86%` |
| 14 | `bamboo-grove` | Bamboo Grove | Minimal | Static SVG | `light` / `apple` | `88%` / `92%` |

### Milestone 2 Built-ins — 6 Atmospheric Illustrated Art + Emission Masks + Shaders

*Note on artwork production: the 6 paintings were generated by `codex-cli` child sessions (`gpt-6.3-astra@high`, built-in image tool), cropped and scaled to 1600×900 WebP `<= 250 KiB`; their `mask.png` emission maps are derived from the final pictures. Every `preview.webp` (`<= 35 KiB`) of the catalog is captured from the real `SceneBackdrop` at `stillTime` by `builtInScenes.browser.test.ts` (run with `CODEALTA_UPDATE_SCENE_PREVIEWS=1`), which also checks that every shader compiles and draws in WebGL1. No subject of the user's reference pictures is reused.*

| # | ID | Name | Category | Layers | Preferred Theme / Scheme | Defaults (TL / Prompt) |
| --- | --- | --- | --- | --- | --- | --- |
| 15 | `crystal-grotto` | Crystal Grotto | Illustrated | WebP + `mask.png` + pulsing crystal glow & drifting spores GLSL | `dark` (`darker`) / `blueberry` | `86%` / `90%` |
| 16 | `sky-lanterns` | Sky Lanterns | Illustrated | WebP + `mask.png` + flickering lantern cores, water shimmer & rising embers GLSL | `dark` (`darker`) / `orange` | `86%` / `90%` |
| 17 | `cyber-rain` | Cyber Rain | Illustrated | WebP + `mask.png` + neon flicker & rain streaks GLSL | `dark` (`darker`) / `blackberry` | `86%` / `90%` |
| 18 | `lighthouse-storm` | Lighthouse Storm | Illustrated | WebP + `mask.png` + sweeping beam & mist GLSL | `dark` / `blueprint` | `84%` / `88%` |
| 19 | `sunlit-atelier` | Sunlit Atelier | Illustrated | WebP + sunbeam drift & dust motes GLSL | `light` / `pineapple` | `90%` / `92%` |
| 20 | `orbital-horizon` | Orbital Horizon | Illustrated | WebP + atmospheric limb glow & star shimmer GLSL | `dark` (`darker`) / `blueberry` | `84%` / `88%` |

### Seasonal & Tech Built-ins — 4 Scenes with Custom Shaders

| # | ID | Name | Category | Layers | Preferred Theme / Scheme | Defaults (TL / Prompt) |
| --- | --- | --- | --- | --- | --- | --- |
| 21 | `autumn-foliage` | Autumn Foliage | Scenic | SVG + drifting-leaves overlay GLSL | `light` / `orange` | `90%` / `92%` |
| 22 | `winter-snowfall` | Winter Snowfall | Scenic | SVG + falling snow & frost-glint overlay GLSL | `dark` / `blueberry` | `84%` / `88%` |
| 23 | `circuit-trace` | Circuit Trace | Minimal | SVG + `mask.png` + signal pulses along the traces, overlay GLSL | `dark` (`darker`) / `kale` | `82%` / `88%` |
| 24 | `synth-grid` | Synth Grid | Shader | Pure custom GLSL: perspective grid & twilight horizon (no image) | `dark` (`darker`) / `blackberry` | `84%` / `88%` |

**Total checked-in budget:** `<= 3.0 MiB` across all 24 scenes (`2,537,327` bytes checked in), verified by `BuiltInScenesValidationTests` + CI package checks (confirming zero scene assets leak into `CodeAlta.Tui` or `CodeAlta.Cli` NuGet packages, following `.github/workflows/ci.yml:235–267`).

---

## 12. Phased Implementation Plan

### Milestone 1 — Core Foundation, Presets, Scoped Appearance, UI & 14 Built-ins

#### Phase 1A — Catalog, Validation, Trust & Persistence (`CodeAlta.Catalog`)
- [x] Add `src/CodeAlta.Catalog/Scenes/` types: `SceneDescriptor`, `SceneRef`, `SceneScope`, `ScopedAppearance`, `SceneTrustStore` (`scene-trust.json`), `SceneCatalog` (all 5 roots using `SkillCatalogQuery.ForProject` + `SpaceFilter`, `LinkFreePath`, atomic `StagedFileReplacement`, aggregate & per-file caps).
- [x] Implement `SceneSvgSanitizer` (strict XML allowlist rebuild modeled on `PluginIcons.Sanitize`, `DtdProcessing.Prohibit`, zero external URLs/scripts/styles/animations) and raster magic-byte + decoded-dimension validation (`<= 4096×4096`, `<= 12 MP`, single frame).
- [x] Extend `SpaceSettings` (`IsEmpty`, `Problem`, `Sanitized`), `CatalogYamlSerializer`, and `SpaceCatalog` with `Appearance`; preserve user space scenes on space deletion unless explicit delete is requested.
- [x] Extend `ProjectDescriptor` (`Appearance`, computed `InheritedAppearance`, `Copy`, `ForFile`), `ProjectCatalog.SubProjects.cs`, `CodeAltaConfigDocument`, `CodeAltaConfigDocumentCopy.cs`, and `CodeAltaConfigStore` (`[appearance]` read/save under `ConfigFileLock` + `RejectUnknownSettings`).
- [x] Add `CodeAlta.Catalog.Tests/Scenes/` unit tests (precedence, `LinkFreePath` escape rejection, SVG allowlist fuzzing, trust hash invalidation, Space/Project/SubProject YAML & TOML round-trips).

#### Phase 1B — Desktop Host, Hardened Asset Serving, RPC & Settings (`src/CodeAlta/Desktop`)
- [x] Extend `DesktopPreferences` with global scene settings (`Scene`, `MatchSceneTheme`, `SceneMotion`, `SceneCustomOpacity`, `SceneTimelineOpacity`, `ScenePromptOpacity`) + `--no-scenes` CLI flag.
- [x] Add `appearance.scene*` entries to `builtInSettings.json` (using supported `text`/`boolean`/`choice`/`integer` kinds only) and bind them in `DesktopSettingBindings.cs`.
- [x] Route `BootRpc.appearance` and `DesktopWindows.ApplyAppearance` per `NeoRpcContext.ViewLabel`; ensure `appearance.json` persists only the main window's committed baseline appearance (never previews or secondary windows).
- [x] Implement `DesktopSceneResources` wired into `DesktopStartupResources` (`/_scenes/<asset-token>`, `GET`/`HEAD` only, `nosniff`, `CSP: default-src 'none'; sandbox`, sanitized SVG buffer, `404` before SPA fallback, token revocation on edit/delete).
- [x] Implement `DesktopSceneStore` (with bounded 64-entry ephemeral preview map) and `ScenesRpc.cs` (`list`, `resolve`, `setSelection`, `approve`, `duplicate`, `delete`, `reveal`, `watch`); register in `DesktopRpcWarmup.cs`, `DesktopJsonContext`, `RpcChannelBudgetTests.cs` (`43 → 44`), `demo-api.ts`, and `projectFocus.neoastra.mount.ts`.
- [x] Add `CodeAlta.Desktop.Tests/Scenes/` tests (asset serving headers/revocation/traversal, per-window appearance routing, settings binding parity, RPC epoch/unavailable/watch lifecycle).

#### Phase 1C — Live Tool Commands & Desktop-Gated Skill (`CodeAlta.LiveTool`)
- [x] Define `IAltaScenes` and implement `BuiltInAltaCommandContributor.Scenes.cs` (`list`, `show`, `current`, `validate`, `create`, `asset set`, `update`, `delete`, `preview`, `apply`, `motion`, `export`, `import`), routing global `apply` and `motion` through `IAltaSettings.SetAsync`.
- [x] Reserve `"scene"` in `PluginAltaCommandContributor.ReservedRootCommands`; allowlist ONLY `scene list|show|current|validate` in `AltaSandboxGate.cs`; register `DesktopAltaScenes` in Desktop only.
- [x] Add `src/CodeAlta/BuiltinSkills/codealta-scenes/SKILL.md` (Desktop-gated via `AdditionalBuiltInSkillRoots` so CLI/TUI do not see it; zero duplicate scene files on disk) and verify `SkillCatalogTests.cs:488`.
- [x] Add LiveTool tests covering JSONL schemas, sandbox refusals, space containment, Undo announcements, and skill export without clobbering existing `SKILL.md`.

#### Phase 1D — Frontend Engine, Zero-Cost Disabled Path & Translucent Surfaces (`frontend/src/scenes/`)
- [x] Implement `sceneResolution.ts` (per-property precedence table, 3-state motion, missing/unapproved refs, manual theme override handling) with exhaustive table-driven unit tests.
- [x] Implement `scenesHub.ts` (lazy catalog load when disabled, `scenes.watch`, `scenePreviewStore`, warm `localStorage` cache) and `webglContextPool.ts` (max 3 contexts per window, priority order, StrictMode-safe `AbortController` disposal, 30 FPS shared `rAF` scheduler, `1280×720` backing cap, frame-pacing degradation monitor).
- [x] Implement audited built-in WebGL1 presets in `sceneShaderRuntime.ts` (`aurora`, `rain`, `embers`, `glow-mask`, `caustics`, `starfield`, `waves`, `petals`, `mesh`, `topographic`, `vignette-glow`).
- [x] Implement `SessionSceneLayer.tsx`, `SceneBackdrop.tsx`, and `scenes.css` (strict zero-DOM fast path when `none`; real `SessionTabStrip` draft & running-session mount excluding file tabs & headless tabs; frosted welcome pill overriding `.welcome-content` `min-height: 100%`; single-layer timeline card translucency harmonizing with `timelineEmphasis.css`; single-layer prompt glass with transparent Monaco internals; light/dark WCAG AA defaults + `@media (prefers-contrast: more)` full-opacity reset). Muted text is firmed a quarter toward the text color under a scene (`scenes.css`): the palette's muted gray alone reaches only ~4.1:1 over a pure white (dark) or pure black (light) pixel at the 84% / 90% defaults.
- [x] Wire `EffectiveAppearance` into `main.tsx` and `ShellAppearance.tsx` (per-pane scene backdrop, active-tab/space shell theme without overwriting saved global prefs).
- [x] Add unit & headless Edge browser tests (`sceneResolution.test.ts`, `webglContextPool.test.ts`, `sceneBackdrop.browser.test.ts`, plus contrast math tests verifying `>= 4.5:1` for Blueprint Dark/Light and high-contrast reset). The browser test also compiles and runs every built-in preset.

#### Phase 1E — Scene Picker, Space/Project UI, Localization & First 14 Built-in Scenes
- [x] Build `SceneSettingsCard.tsx` (in `AppearanceSettings.tsx`), `ScenePickerWindow.tsx` (grid + right-side live Draft/Conversation stage + "Preview in window" + scope targeter + "Create with CodeAlta…"), `SpaceAppearance.tsx` (in `SpacePage.tsx` + `spaces/spaceSummary.ts`), and `ProjectAppearancePopover.tsx` (in `ProjectRowActions.tsx`, including repo approval UI).
- [x] Wire Command Palette commands in `commandRegistry.ts:51` and translations across all 6 locales in `scenes/messages.ts` + `localization.ts`.
- [x] Author and verify the 14 Milestone 1 built-in scenes (10 SVGs + 4 pure preset shaders) + linked `<Content>` in `src/CodeAlta/CodeAlta.csproj` + `BuiltInScenesValidationTests`.

### Milestone 2 — Custom GLSL Shaders, Deterministic Capture & 6 Illustrated Atmospheric Built-ins

#### Phase 2A — Custom GLSL Pre-Checker, Trust Approval & Deterministic Capture
- [x] Implement shared token-level `SceneShaderPrecheck` in C# and TypeScript verified against an identical JSON fixture corpus (valid/invalid shaders, macro/loop rejections, uniform packing bounds `<= 8`): `src/CodeAlta.Catalog.Tests/Scenes/shader-precheck-corpus.json`, read by `SceneCatalogTests` and `sceneShaderPrecheck.test.ts`.
- [ ] Wire custom `.frag` SHA-256 approval flow in `ScenePickerWindow.tsx` and `ScenesRpc.approve` (showing shader code + SHA-256, auto-invalidating on edit, falling back to static image when unapproved).
- [ ] Implement `ScenePreviewCapturer` sharing the exact frontend scene renderer HTML harness in sealed Chromium (`CodeAlta.Browser`), waiting for explicit `window.__sceneReady` / `__sceneError`, converting PNG→WebP via SkiaSharp, and gating `alta scene capture` behind `CommandRefusalAsync`.

#### Phase 2B — 6 Atmospheric Illustrated Built-in Scenes, Live GPU Verification & Docs
- [x] Produce the 6 illustrated 1600×900 WebP artworks, `mask.png` emission maps, custom `.frag` shaders, and 480×270 `preview.webp` thumbnails via a reproducible external asset workflow, verifying every scene passes `BuiltInScenesValidationTests` and stays within the `<= 3.0 MiB` total budget.
- [x] Add the 4 seasonal and tech built-ins (`autumn-foliage`, `winter-snowfall`, `circuit-trace`, `synth-grid`), each with a custom `.frag`, for 24 built-in scenes in all.
- [ ] Run full automated verification (`dotnet build`, `dotnet test --no-build` + `npm test` in parallel, `CodeAlta.Tui.Tests`, RID package negative check for non-Desktop tools).
- [ ] Perform real GPU developer-instance (`--dev` + `codealta-dev`) before/after performance & visual verification:
  - Confirm **zero measurable CPU/GPU/DOM/paint delta** when scenes are disabled (`none`).
  - Measure animated scene CPU/GPU/frame-pacing alongside active xterm.js terminals, Slides tabs, long timelines, hidden tabs, `backdrop-filter`, and `regionChurnScript`.
  - Visually inspect Draft, Running, Split-Pane, Scene Picker, Space Appearance, and Project Appearance in Dark, Darker, Light, and narrow windows.
- [ ] Update `site/docs/` user guide (Appearance › Scenes + `alta scene` reference + desktop screenshots per `doc/site-screenshots.md`) and verify `lunet build`.
