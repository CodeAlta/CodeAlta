---
name: codealta-scenes
description: Create, edit, validate, preview, capture, and share customizable CodeAlta Desktop session scenes (composable SVG/WebP images, optional emission masks, audited WebGL1 shader presets or custom GLSL shaders, preferred color schemes, and readable surface opacity) with `alta scene`.
---

# Author a Session Scene (`alta scene`)

A **Scene** is a lightweight, shareable visual backdrop rendered behind CodeAlta Desktop session tabs (both new-session drafts and running conversations). Scenes live in `global` (`~/.alta/scenes/<id>/`), `space` (`~/.alta/spaces/<space>/scenes/<id>/`), `project` (`<project>/.alta/scenes/<id>/`), `skill` (`<skill>/scenes/<id>/`), or `builtin` (`content/scenes/<id>/`).

## Discovering Built-in Samples (Zero Duplication)

All 24 built-in scenes shipped with CodeAlta Desktop are live reference samples—never guess formats when you can inspect a working built-in scene directly:

1. List all built-in scenes: `alta scene list --scope builtin`
2. Inspect a scene's full `scene.json` and exact file paths on disk: `alta scene show builtin:<id> --include-files`
3. Clone any built-in scene into an editable scope as a starting point: `alta scene create <new-id> --scope project --from builtin:<id>`

### Built-in Reference Index

- **Static & Shader-Animated Scenic SVGs (`scenic`):**
  - `builtin:mountain-sunset` (static SVG, dark/`plum`)
  - `builtin:ocean-tide` (SVG + `waves` overlay, dark/`kale`)
  - `builtin:northern-lights` (SVG + `aurora` overlay, dark/`kale`)
  - `builtin:night-sky` (SVG + `starfield` overlay, dark/`blueberry`)
  - `builtin:desert-dunes` (static SVG, light/`orange`)
  - `builtin:misty-pines` (static SVG, light/`kale`)
  - `builtin:cherry-blossom` (SVG + `petals` overlay, light/`cherry`)
  - `builtin:rainy-day` (SVG + `rain` overlay, dark/`blueprint`)
  - `builtin:autumn-foliage` (SVG + custom drifting-leaves overlay shader, light/`orange`)
  - `builtin:winter-snowfall` (SVG + custom falling-snow & frost-glint overlay shader, dark/`blueberry`)
- **Atmospheric Illustrated Art + Masks & Shaders (`illustrated`):**
  - `builtin:crystal-grotto` (WebP + `mask.png` + pulsing crystal glow & drifting spores, darker/`blueberry`)
  - `builtin:sky-lanterns` (WebP + `mask.png` + flickering lantern cores, water shimmer & rising embers, darker/`orange`)
  - `builtin:cyber-rain` (WebP + `mask.png` + neon flicker & rain streaks, darker/`blackberry`)
  - `builtin:lighthouse-storm` (WebP + `mask.png` + sweeping beam & coastal mist, dark/`blueprint`)
  - `builtin:sunlit-atelier` (WebP + shifting sunbeams & dust motes, light/`pineapple`)
  - `builtin:orbital-horizon` (WebP + limb glow & star shimmer, darker/`blueberry`)
- **Pure Procedural Shaders (`shader`):**
  - `builtin:aurora-veil` (`aurora` preset, dark/`kale`)
  - `builtin:liquid-mesh` (`mesh` preset, theme-adaptive/`blueprint`)
  - `builtin:deep-starfield` (`starfield` preset, darker/`elderberry`)
  - `builtin:topographic-flow` (`topographic` preset, theme-adaptive/`blueprint`)
  - `builtin:synth-grid` (custom perspective-grid & horizon shader, no image, darker/`blackberry`)
- **Minimal & Low-Distraction SVGs (`minimal`):**
  - `builtin:blueprint-grid` (static SVG, theme-adaptive/`blueprint`)
  - `builtin:bamboo-grove` (static SVG, light/`apple`)
  - `builtin:circuit-trace` (SVG + `mask.png` + custom signal-pulse overlay shader, darker/`kale`)

## Package Layout

Each scene folder holds 2 to 5 files:

- `scene.json` — required descriptor (`schemaVersion: 1`, `<= 32 KiB`).
- `preview.webp` (or `.png`/`.jpg`/`.svg`) — 16:9 thumbnail (`480×270`, `<= 512 KiB`) shown in the Scene Picker without compiling WebGL.
- `backdrop.svg` / `backdrop.webp` / `.png` / `.jpg` / `.avif` — optional static image layer (`<= 8 MiB`, `<= 4096×4096`, static single-frame).
- `mask.png` / `mask.webp` — optional shader mask texture (`<= 4 MiB`, `<= 2048×2048`): `R` = slow glow/fire, `G` = flicker/flow, `B` = shimmer/accent, `A` = intensity.
- `shader.frag` — optional custom WebGL1 (GLSL ES 1.00) fragment shader (`<= 16 KiB`, `<= 400` lines), only when `shader.preset` is `"custom"`.

## Authoring Workflow (Always Use `alta scene`)

Never write directly into `<project>/.alta/scenes/` with file tools (`.alta/` is write-guarded). Always author through `alta scene`:

1. **Create a staged scene:**
   ```json
   {
     "schemaVersion": 1,
     "name": "Twilight Ridge",
     "description": "Calm dusk skyline with subtle falling rain.",
     "category": "scenic",
     "tags": ["dusk", "rain", "dark"],
     "fill": "linear-gradient(180deg, #131829 0%, #24304a 100%)",
     "appearance": {
       "preferredTheme": "dark",
       "preferredDarker": false,
       "preferredColorScheme": "blueberry",
       "tone": "dark"
     },
     "surface": { "timelineOpacity": 82, "promptOpacity": 88, "promptBlur": 8 },
     "shader": {
       "preset": "rain",
       "mode": "overlay",
       "blendMode": "screen",
       "speed": 0.7,
       "intensity": 0.65,
       "fps": 30,
       "stillTime": 2.0
     }
   }
   ```
   Pass that JSON via `alta scene create twilight-ridge --scope project --stdin`.
2. **Ingest validated assets:**
   - SVG or GLSL via stdin: `alta scene asset set project:twilight-ridge --role image --name backdrop.svg --stdin`
   - Raster image / mask from workspace: `alta scene asset set project:twilight-ridge --role image --from tmp/art.webp --name backdrop.webp`
   - Optional mask: `alta scene asset set project:twilight-ridge --role mask --from tmp/mask.png --name mask.png`
   - Update descriptor fields: `alta scene update project:twilight-ridge --stdin`
3. **Validate before previewing:** `alta scene validate project:twilight-ridge`
4. **Capture the 16:9 thumbnail:** `alta scene capture project:twilight-ridge` (renders deterministic `preview.webp` at `stillTime`).
5. **Preview in your session tab (without changing user settings):** `alta scene preview project:twilight-ridge`
6. **Apply to a scope (only when the user asks):** `alta scene apply project:twilight-ridge --scope project` (or `--scope global` / `--scope space`).
7. **Share as a CodeAlta skill:** `alta scene export project:twilight-ridge --to-skill twilight-pack` (copies into `<skills>/twilight-pack/scenes/twilight-ridge/` and generates a starter `SKILL.md` only if missing; never overwrites an existing `SKILL.md`).

## Safe Shader Contract

### Prefer Audited Built-in Presets (Zero Approval Friction)

Built-in presets run immediately with no security prompt:
`aurora`, `rain`, `embers`, `glow-mask`, `caustics`, `starfield`, `waves`, `petals`, `mesh`, `topographic`, `vignette-glow`.

Use `mode: "overlay"` (with `blendMode: "screen"` or `"normal"`) to keep SVG backdrops crisp at native DPI while layering rain, petals, stars, or embers on top. Use `mode: "composite"` when the shader distorts `u_image` or blends `u_mask` directly. A vector `backdrop.svg` is not handed to the shader (`u_hasImage` is `0` and `sceneImageUv` returns `v_uv` unchanged): an overlay shader that follows shapes of the SVG reads them from a `mask.png` and maps `v_uv` to the `1600×900` picture itself, as `builtin:circuit-trace` does.

### Custom GLSL ES 1.00 (`preset: "custom"`)

- Custom `.frag` shaders from non-built-in scopes require explicit user approval in Desktop (pinned by SHA-256).
- The host prepends `precision mediump float;` and declares all standard uniforms—write only helper functions and `void main()` assigning `gl_FragColor`:
  - `varying vec2 v_uv;` (`0..1`, bottom-left origin)
  - `uniform float u_time, u_dpr, u_speed, u_intensity, u_isDark, u_hasImage, u_hasMask, u_imageFit, u_isOverlay;` (`u_isOverlay` is `1` in `overlay` mode, where the shader is blended over the picture and must not paint `u_image` itself)
  - `uniform vec2 u_resolution, u_imageResolution, u_imagePosition;`
  - `uniform vec3 u_colorBg, u_colorPanel, u_colorAccent, u_colorText;`
  - `uniform sampler2D u_image, u_mask;` and helper `vec2 sceneImageUv(vec2 uv)`
  - Up to **8** custom uniforms in `shader.uniforms` (`u_<name>` as `float`, `[x,y]`, `[x,y,z]`, or `#rrggbb`).
- **Pre-check rules:** No preprocessor directives (`#version`, `#extension`, `#define`, `#include`), no `while`/`do`, every `for` loop must use a literal constant integer bound `<= 64` (max nesting depth `2`).

## SVG & Readability Rules

- SVGs are rebuilt through a strict static allowlist: use only standard geometry/gradient/clip/mask elements (`svg`, `defs`, `linearGradient`, `radialGradient`, `stop`, `g`, `path`, `rect`, `circle`, `ellipse`, `polygon`, `polyline`, `line`, `clipPath`, `mask`, `title`, `desc`). Never include `<script>`, `<style>`, `<foreignObject>`, `<image>`, `<use>`, `<animate*>`, `on*`, or external URLs. Always set `viewBox="0 0 1600 900"`.
- Keep text readable: target `timelineOpacity` `80–86` for dark scenes and `88–92` for light scenes, with `promptOpacity` slightly higher (`86–92`). Set `image.position` so the main subject sits above the bottom composer (around `50% 35%–45%`).
