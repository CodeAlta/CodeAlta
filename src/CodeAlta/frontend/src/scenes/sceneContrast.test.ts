import assert from "node:assert/strict";
import test from "node:test";
import { contrast, darkerPalette } from "../colorPalette";
import { colorSchemes, colorSchemeOf, defaultColorScheme, schemePalette } from "../colorSchemes";
import { themeOpacityFloor } from "./sceneResolution";
import { defaultDarkPromptOpacity, defaultDarkTimelineOpacity, defaultLightPromptOpacity, defaultLightTimelineOpacity } from "./sceneTypes";

// What `color-mix(in srgb, var(--panel) <opacity>%, transparent)` shows over a pixel of the artwork: the panel at that
// opacity, the pixel through the rest. The worst pixels of any picture are pure black and pure white.
const channel = (hex: string, index: number) => parseInt(hex.slice(1 + index * 2, 3 + index * 2), 16);
function composite(over: string, under: string, opacity: number): string {
  const alpha = opacity / 100;
  return `#${[0, 1, 2].map(index => Math.round(channel(over, index) * alpha + channel(under, index) * (1 - alpha)).toString(16).padStart(2, "0")).join("")}`;
}
const artwork = ["#000000", "#ffffff", "#ff2a00", "#1b6cff", "#c8ff00"];
const blueprint = colorSchemeOf(defaultColorScheme);
// The anchors of each theme: the panel the cards are tinted with, the text and the muted text over them (colorPalette.ts).
const themes = {
  dark: { palette: schemePalette(blueprint, "dark"), panel: "dark-gray-2", bg: "dark-gray-1", text: "light-gray-5", muted: "gray-4", timeline: defaultDarkTimelineOpacity, prompt: defaultDarkPromptOpacity },
  darker: { palette: schemePalette(blueprint, "darker"), panel: "dark-gray-2", bg: "dark-gray-1", text: "light-gray-5", muted: "gray-4", timeline: defaultDarkTimelineOpacity, prompt: defaultDarkPromptOpacity },
  light: { palette: schemePalette(blueprint, "light"), panel: "white", bg: "light-gray-5", text: "dark-gray-1", muted: "gray-1", timeline: defaultLightTimelineOpacity, prompt: defaultLightPromptOpacity },
} as const;
// Scenes mix muted text toward the text color: 35% in dark themes and 25% in light.
const firmMuted = (theme: typeof themes[keyof typeof themes]) => composite(theme.palette[theme.muted], theme.palette[theme.text], theme === themes.light ? 75 : 65);

test("at the default opacities, the text and the muted text of the cards keep 4.5:1 over any artwork, in Blueprint dark, darker and light", () => {
  for (const [name, theme] of Object.entries(themes)) {
    const panel = theme.palette[theme.panel], text = theme.palette[theme.text], muted = firmMuted(theme);
    for (const pixel of artwork) {
      for (const [surface, opacity] of [["timeline", theme.timeline], ["prompt", theme.prompt]] as const) {
        const shown = composite(panel, pixel, opacity);
        assert.ok(contrast(text, shown) >= 4.5, `${name} ${surface} text over ${pixel}: ${contrast(text, shown).toFixed(2)}`);
        assert.ok(contrast(muted, shown) >= 4.5, `${name} ${surface} muted text over ${pixel}: ${contrast(muted, shown).toFixed(2)}`);
      }
    }
  }
});

test("without that firming, the palette's own muted gray falls under 4.5:1 at the dark and light timeline defaults over the worst pixel: the firming is not optional", () => {
  const dark = themes.dark, light = themes.light;
  assert.ok(contrast(dark.palette[dark.muted], composite(dark.palette[dark.panel], "#ffffff", dark.timeline)) < 4.5);
  assert.ok(contrast(light.palette[light.muted], composite(light.palette[light.panel], "#000000", light.timeline)) < 4.5);
});

test("the floors of the resolver are the defaults of each theme, and the darker theme is the dark one made darker", () => {
  assert.deepEqual(themeOpacityFloor("dark"), { timeline: defaultDarkTimelineOpacity, prompt: defaultDarkPromptOpacity });
  assert.deepEqual(themeOpacityFloor("light"), { timeline: defaultLightTimelineOpacity, prompt: defaultLightPromptOpacity });
  assert.deepEqual(themes.darker.palette, darkerPalette(blueprint.dark));
});

test("the prompt editor, shaded with the background over the frosted prompt, keeps its text readable too", () => {
  for (const [name, theme] of Object.entries(themes)) {
    const prompt = composite(theme.palette[theme.panel], "#000000", theme.prompt);
    const promptOverWhite = composite(theme.palette[theme.panel], "#ffffff", theme.prompt);
    for (const surface of [prompt, promptOverWhite]) {
      // `.prompt-editor` is `color-mix(in srgb, var(--bg) 28%, transparent)` over the prompt surface.
      const editor = composite(theme.palette[theme.bg], surface, 28);
      assert.ok(contrast(theme.palette[theme.text], editor) >= 4.5, `${name} editor text: ${contrast(theme.palette[theme.text], editor).toFixed(2)}`);
      assert.ok(contrast(firmMuted(theme), editor) >= 4.5, `${name} editor placeholder: ${contrast(firmMuted(theme), editor).toFixed(2)}`);
    }
  }
});

test("below the readability floors the muted text falls under 4.5:1 over black or white, which is why the settings warn there", () => {
  const dark = themes.dark, light = themes.light;
  assert.ok(contrast(firmMuted(dark), composite(dark.palette[dark.panel], "#ffffff", 40)) < 4.5, "dark cards at 40% over white");
  assert.ok(contrast(firmMuted(light), composite(light.palette[light.panel], "#000000", 50)) < 4.5, "light cards at 50% over black");
});
test("tool headings at the default 70% emphasis and assistant accents on tinted cards meet AA over black and white artwork", () => {
  for (const scheme of colorSchemes) for (const variant of ["light", "dark", "darker"] as const) {
    const light = variant === "light", palette = schemePalette(scheme, variant);
    const panel = palette[light ? "white" : "dark-gray-2"], text = palette[light ? "dark-gray-1" : "light-gray-5"], accent = palette[light ? "blue-3" : "blue-4"];
    const heading = composite(accent, text, light ? 75 : 40);
    for (const pixel of ["#000000", "#ffffff"]) {
      const group = composite(panel, pixel, light ? defaultLightTimelineOpacity : defaultDarkTimelineOpacity);
      assert.ok(contrast(composite(text, group, 70), group) >= 4.5, `${scheme.id} ${variant}: emphasized tool heading over ${pixel}`);
      assert.ok(contrast(heading, composite(accent, group, 8)) >= 4.5, `${scheme.id} ${variant}: assistant heading over ${pixel}`);
    }
  }
});
