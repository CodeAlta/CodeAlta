// The WebGL1 renderer of a scene shader: one full-screen triangle, the host preamble of plan §4.2 before the body of a
// built-in preset or of a custom `.frag`, the image and the mask as textures, and the palette of the window as colors. A
// shader that does not compile never throws into React: the scene shows its static picture instead.
import { builtInShaderPresets, type BuiltInShaderPreset, type SceneShaderLayer, type SceneUniform } from "./sceneTypes";

/** The colors of the window the shader is given, as sRGB components in 0..1. */
export type ScenePalette = Readonly<{ bg: readonly [number, number, number]; panel: readonly [number, number, number]; accent: readonly [number, number, number]; text: readonly [number, number, number]; isDark: boolean }>;

/**
 * A decoded picture to upload, the image of the scene or its mask: always a bitmap whose rows were turned when it was
 * decoded (bottom row first, as a texture is stored), so that there is one way to upload a picture and one orientation.
 * The bitmap is closed once it is uploaded or given up: only the texture keeps the pixels.
 */
export type SceneTextureSource = Readonly<{ source: ImageBitmap; width: number; height: number }>;

/** The preamble every scene shader starts with: the varying, the host uniforms and `sceneImageUv`. */
export const sceneShaderPreamble = `precision mediump float;
varying vec2 v_uv;
uniform float u_time;
uniform vec2 u_resolution;
uniform float u_dpr;
uniform float u_speed;
uniform float u_intensity;
uniform vec3 u_colorBg;
uniform vec3 u_colorPanel;
uniform vec3 u_colorAccent;
uniform vec3 u_colorText;
uniform float u_isDark;
uniform sampler2D u_image;
uniform float u_hasImage;
uniform vec2 u_imageResolution;
uniform vec2 u_imagePosition;
uniform float u_imageFit;
uniform sampler2D u_mask;
uniform float u_hasMask;
uniform float u_isOverlay;
vec2 sceneImageUv(vec2 uv) {
  if (u_imageResolution.x <= 0.0 || u_imageResolution.y <= 0.0 || u_imageFit > 1.5) return uv;
  float canvasAspect = u_resolution.x / max(u_resolution.y, 1.0);
  float imageAspect = u_imageResolution.x / max(u_imageResolution.y, 1.0);
  bool cover = u_imageFit < 0.5;
  vec2 scale = (cover ? canvasAspect > imageAspect : canvasAspect < imageAspect) ? vec2(1.0, imageAspect / canvasAspect) : vec2(canvasAspect / imageAspect, 1.0);
  return (uv - u_imagePosition) * scale + u_imagePosition;
}
`;

const vertexShader = `attribute vec2 a_position;
varying vec2 v_uv;
void main() {
  v_uv = a_position * 0.5 + 0.5;
  gl_Position = vec4(a_position, 0.0, 1.0);
}`;

// Shared helpers of the presets: hashing, value noise, fractal noise, soft shapes. Kept small: a preset compiles in a
// few milliseconds on an integrated GPU and draws at 30 frames a second on a 1280 by 720 canvas.
const common = `
float hash11(float p) { p = fract(p * 0.1031); p *= p + 33.33; p *= p + p; return fract(p); }
float hash21(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
vec2 hash22(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973)); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.xx + p3.yz) * p3.zy); }
float noise(vec2 p) {
  vec2 i = floor(p), f = fract(p);
  vec2 u = f * f * (3.0 - 2.0 * f);
  return mix(mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x), mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x), u.y);
}
float fbm(vec2 p) {
  float value = 0.0, amplitude = 0.5;
  for (int i = 0; i < 5; i++) { value += amplitude * noise(p); p = p * 2.03 + vec2(1.7, 9.2); amplitude *= 0.5; }
  return value;
}
float softDisc(vec2 p, float radius, float feather) { return 1.0 - smoothstep(radius - feather, radius + feather, length(p)); }
vec3 sceneTint(float t) { return mix(u_colorAccent, mix(u_colorText, u_colorAccent, 0.4), t); }
vec2 aspectUv(vec2 uv) { return vec2(uv.x * u_resolution.x / max(u_resolution.y, 1.0), uv.y); }
bool scenePaintsImage() { return u_isOverlay < 0.5 && u_hasImage > 0.5 && u_imageFit < 1.5; }
`;

// Every preset writes a premultiplied color: alpha is how much of the backdrop it covers. An `overlay` preset is
// blended over the picture the pane shows, so it never paints that picture itself (`scenePaintsImage`); a `composite`
// preset paints the full frame, picture included. The mask has the frame of the picture: it is read where the picture is.
const presets: Readonly<Record<BuiltInShaderPreset, string>> = {
  aurora: `
void main() {
  vec2 uv = v_uv;
  float t = u_time * u_speed * 0.12;
  vec3 color = vec3(0.0);
  float alpha = 0.0;
  for (int i = 0; i < 3; i++) {
    float fi = float(i);
    float band = 0.58 + 0.16 * fi + 0.08 * sin(t * (1.1 + fi * 0.3) + uv.x * (2.4 + fi) + fbm(vec2(uv.x * 2.0 + t, fi)) * 2.0);
    // A curtain is sharp at its foot and fades upward, with fine rays along it and a violet top.
    float above = uv.y - band;
    float ribbon = exp(-pow(above * (above < 0.0 ? 13.0 + fi * 3.0 : 5.5 + fi * 1.5), 2.0));
    float curtain = fbm(vec2(uv.x * 5.0 - t * 2.0 + fi * 7.0, uv.y * 2.0 + t * 0.5));
    float rays = 0.74 + 0.26 * noise(vec2(uv.x * (48.0 + fi * 13.0) + t * 3.0 + fi * 19.0, uv.y * 1.5 - t));
    float strength = ribbon * (0.45 + 0.75 * curtain) * rays * smoothstep(0.1, 0.5, uv.y);
    vec3 tint = mix(u_colorAccent, vec3(0.35, 0.95, 0.7), 0.45 + 0.4 * sin(fi * 2.1 + t));
    tint = mix(tint, vec3(0.75, 0.4, 0.95), 0.25 * fi);
    tint = mix(tint, vec3(0.62, 0.38, 0.98), smoothstep(0.0, 0.2, above) * 0.4);
    color += tint * strength;
    alpha += strength;
  }
  alpha = clamp(alpha * u_intensity * 0.9, 0.0, 1.0);
  color *= u_intensity * 0.9;
  if (scenePaintsImage()) {
    vec4 picture = texture2D(u_image, sceneImageUv(uv));
    gl_FragColor = vec4(picture.rgb * (1.0 - alpha) + color, 1.0);
  } else gl_FragColor = vec4(color, alpha);
}`,
  rain: `
float streaks(vec2 uv, float scale, float speed, float t, float seed) {
  vec2 p = vec2(uv.x * scale + uv.y * 0.35, uv.y * scale * 0.18 + t * speed);
  vec2 cell = floor(p);
  vec2 f = fract(p);
  float drop = hash21(cell + seed);
  float x = abs(f.x - 0.5 - (drop - 0.5) * 0.6);
  float head = smoothstep(0.55, 1.0, f.y);
  float line = (1.0 - smoothstep(0.0, 0.05 + drop * 0.04, x)) * head * step(0.35, drop);
  return line;
}
void main() {
  vec2 uv = aspectUv(v_uv);
  float t = u_time * u_speed;
  float rain = streaks(uv, 40.0, 1.6, t, 1.0) * 0.55 + streaks(uv, 26.0, 1.1, t, 7.0) * 0.4 + streaks(uv, 60.0, 2.3, t, 13.0) * 0.3;
  rain *= u_intensity;
  float mist = fbm(vec2(uv.x * 3.0 + t * 0.15, uv.y * 3.0 - t * 0.08)) * 0.12 * u_intensity * (1.0 - v_uv.y);
  vec3 tint = mix(u_colorText, vec3(1.0), 0.5);
  if (scenePaintsImage()) {
    vec2 shift = vec2(0.0, rain * 0.006);
    vec4 picture = texture2D(u_image, sceneImageUv(v_uv + shift));
    vec3 color = picture.rgb + tint * rain * 0.35 + u_colorPanel * mist;
    gl_FragColor = vec4(color, 1.0);
  } else gl_FragColor = vec4(tint * rain * 0.45 + u_colorPanel * mist, clamp(rain * 0.45 + mist, 0.0, 1.0));
}`,
  embers: `
void main() {
  vec2 uv = aspectUv(v_uv);
  float t = u_time * u_speed;
  vec3 color = vec3(0.0);
  float alpha = 0.0;
  for (int layer = 0; layer < 3; layer++) {
    float fl = float(layer);
    float scale = 14.0 + fl * 9.0;
    vec2 p = vec2(uv.x * scale, (uv.y + t * (0.09 + fl * 0.05)) * scale);
    vec2 cell = floor(p);
    vec2 r = hash22(cell + fl * 31.0);
    vec2 center = vec2(r.x, r.y);
    center.x += sin(t * (0.8 + r.y) + r.x * 6.28) * 0.25;
    float d = length(fract(p) - center);
    float life = 0.5 + 0.5 * sin(t * (1.5 + r.x * 2.0) + r.y * 6.28);
    float spark = softDisc(vec2(d, 0.0), 0.05 + r.x * 0.05, 0.05) * life * step(0.45, r.y);
    float sourceY = u_hasMask > 0.5 ? texture2D(u_mask, sceneImageUv(vec2(v_uv.x, 0.15 + 0.1 * r.x))).r : 1.0;
    spark *= mix(0.35, 1.0, sourceY) * smoothstep(1.05, 0.2, v_uv.y);
    vec3 warm = mix(vec3(1.0, 0.55, 0.15), vec3(1.0, 0.85, 0.45), r.x);
    color += warm * spark;
    alpha += spark;
  }
  float shimmer = fbm(vec2(uv.x * 6.0, uv.y * 4.0 - t * 0.6)) * 0.08 * smoothstep(0.7, 0.0, v_uv.y);
  float glow = u_hasMask > 0.5 ? texture2D(u_mask, sceneImageUv(v_uv)).r * (0.6 + 0.4 * sin(t * 2.2)) * 0.5 : 0.0;
  color = (color + vec3(1.0, 0.6, 0.25) * (shimmer + glow)) * u_intensity;
  alpha = clamp((alpha + shimmer + glow) * u_intensity, 0.0, 1.0);
  if (scenePaintsImage()) {
    vec2 heat = vec2(sin(v_uv.y * 40.0 + t * 3.0) * 0.0015 * shimmer, 0.0);
    vec4 picture = texture2D(u_image, sceneImageUv(v_uv + heat));
    gl_FragColor = vec4(picture.rgb + color, 1.0);
  } else gl_FragColor = vec4(color, alpha);
}`,
  "glow-mask": `
void main() {
  vec2 uv = v_uv;
  float t = u_time * u_speed;
  vec3 mask = u_hasMask > 0.5 ? texture2D(u_mask, sceneImageUv(uv)).rgb : vec3(0.0);
  float pulse = 0.55 + 0.45 * sin(t * 0.9);
  float flicker = 0.7 + 0.3 * noise(vec2(t * 6.0, uv.y * 20.0)) * (0.6 + 0.4 * sin(t * 13.0 + uv.x * 30.0));
  float drift = fbm(vec2(uv.x * 4.0 + t * 0.3, uv.y * 4.0 - t * 0.2));
  float glow = mask.r * pulse + mask.g * flicker + mask.b * drift * 1.4;
  vec2 a = aspectUv(uv);
  float motes = 0.0;
  for (int i = 0; i < 2; i++) {
    float fi = float(i);
    vec2 p = vec2(a.x * (9.0 + fi * 5.0), (a.y + t * (0.03 + fi * 0.02)) * (9.0 + fi * 5.0));
    vec2 r = hash22(floor(p) + fi * 17.0);
    vec2 center = r + vec2(sin(t * (0.5 + r.y) + r.x * 6.28), cos(t * (0.4 + r.x) + r.y * 6.28)) * 0.2;
    motes += softDisc(fract(p) - center, 0.035 + r.x * 0.03, 0.03) * (0.4 + 0.6 * sin(t * (1.0 + r.y * 2.0) + r.x * 6.28)) * step(0.6, r.y);
  }
  vec3 tint = mix(u_colorAccent, vec3(0.6, 0.95, 1.0), 0.35);
  vec3 color = (tint * glow + tint * motes * 0.6) * u_intensity;
  float alpha = clamp((glow + motes * 0.6) * u_intensity, 0.0, 1.0);
  if (scenePaintsImage()) {
    vec4 picture = texture2D(u_image, sceneImageUv(uv));
    gl_FragColor = vec4(picture.rgb + color, 1.0);
  } else gl_FragColor = vec4(color, alpha);
}`,
  caustics: `
float caustic(vec2 p, float t) {
  vec2 q = p;
  float value = 0.0;
  for (int i = 0; i < 3; i++) {
    float fi = float(i) + 1.0;
    q += vec2(sin(q.y * 2.7 + t * 0.7 * fi), cos(q.x * 2.3 - t * 0.5 * fi)) * 0.35;
    value += abs(sin(q.x * 3.0 + q.y * 2.0 + t * fi * 0.3));
  }
  value /= 3.0;
  return pow(1.0 - value, 3.0);
}
void main() {
  vec2 uv = aspectUv(v_uv) * 3.0;
  float t = u_time * u_speed * 0.6;
  float light = caustic(uv, t) * (0.6 + 0.4 * caustic(uv * 1.7 + 3.1, -t * 0.8));
  light *= u_intensity * (0.6 + 0.4 * v_uv.y);
  vec3 tint = mix(u_colorAccent, vec3(0.7, 0.95, 1.0), 0.5);
  if (scenePaintsImage()) {
    vec2 ripple = vec2(sin(uv.y * 4.0 + t * 1.5), cos(uv.x * 4.0 - t * 1.2)) * 0.002 * u_intensity;
    vec4 picture = texture2D(u_image, sceneImageUv(v_uv + ripple));
    gl_FragColor = vec4(picture.rgb + tint * light * 0.5, 1.0);
  } else gl_FragColor = vec4(tint * light * 0.6, clamp(light * 0.6, 0.0, 1.0));
}`,
  starfield: `
float stars(vec2 uv, float scale, float t, float seed, float twinkle) {
  vec2 p = uv * scale;
  vec2 cell = floor(p);
  vec2 r = hash22(cell + seed);
  float d = length(fract(p) - r);
  float size = 0.02 + r.x * 0.03;
  float star = softDisc(vec2(d, 0.0), size, size * 1.5) * step(0.72, r.y);
  float shine = 0.6 + 0.4 * sin(t * (0.6 + r.x * 1.8) * twinkle + r.y * 6.28);
  return star * shine;
}
void main() {
  vec2 uv = aspectUv(v_uv);
  float t = u_time * u_speed;
  float drift = t * 0.004;
  float field = stars(uv + vec2(drift, 0.0), 22.0, t, 1.0, 1.0) * 0.9 + stars(uv + vec2(drift * 2.0, 0.0), 40.0, t, 9.0, 1.4) * 0.6 + stars(uv + vec2(drift * 3.5, 0.0), 70.0, t, 23.0, 1.8) * 0.35;
  float dust = fbm(vec2(uv.x * 1.6 + t * 0.01, uv.y * 1.6)) * 0.25;
  vec3 nebula = mix(u_colorAccent, vec3(0.55, 0.35, 0.8), 0.5) * dust * 0.55;
  vec3 color = (vec3(1.0, 0.98, 0.92) * field + nebula) * u_intensity;
  float alpha = clamp((field + dust * 0.4) * u_intensity, 0.0, 1.0);
  if (scenePaintsImage()) {
    vec4 picture = texture2D(u_image, sceneImageUv(v_uv));
    gl_FragColor = vec4(picture.rgb + color, 1.0);
  } else gl_FragColor = vec4(color, alpha);
}`,
  waves: `
void main() {
  vec2 uv = v_uv;
  float t = u_time * u_speed * 0.5;
  vec3 color = vec3(0.0);
  float alpha = 0.0;
  for (int i = 0; i < 4; i++) {
    float fi = float(i);
    float y = 0.18 + fi * 0.12 + 0.025 * sin(uv.x * (3.0 + fi) + t * (1.0 + fi * 0.3) + fi) + 0.015 * sin(uv.x * (7.0 + fi * 2.0) - t * (1.4 + fi * 0.2));
    float crest = smoothstep(0.012, 0.0, abs(uv.y - y)) * 0.8;
    float body = smoothstep(y, y - 0.12, uv.y) * 0.22 * (1.0 - fi * 0.15);
    vec3 tint = mix(u_colorAccent, mix(u_colorPanel, vec3(1.0), 0.6), 0.25 + fi * 0.18);
    color += tint * (crest + body);
    alpha += crest + body;
  }
  color *= u_intensity;
  alpha = clamp(alpha * u_intensity, 0.0, 1.0);
  if (scenePaintsImage()) {
    vec4 picture = texture2D(u_image, sceneImageUv(uv + vec2(0.0, sin(uv.x * 9.0 + t * 2.0) * 0.002 * u_intensity * (1.0 - uv.y))));
    gl_FragColor = vec4(picture.rgb * (1.0 - alpha * 0.5) + color * 0.8, 1.0);
  } else gl_FragColor = vec4(color, alpha);
}`,
  petals: `
void main() {
  vec2 uv = aspectUv(v_uv);
  float t = u_time * u_speed;
  vec3 color = vec3(0.0);
  float alpha = 0.0;
  for (int layer = 0; layer < 3; layer++) {
    float fl = float(layer);
    float scale = 6.0 + fl * 4.0;
    vec2 p = vec2(uv.x * scale + sin(t * 0.3 + fl) * 0.5, (uv.y - t * (0.06 + fl * 0.03)) * scale);
    vec2 cell = floor(p);
    vec2 r = hash22(cell + fl * 11.0);
    vec2 center = r * 0.8 + 0.1 + vec2(sin(t * (0.7 + r.x) + r.y * 6.28) * 0.18, 0.0);
    vec2 d = fract(p) - center;
    float angle = t * (0.8 + r.y) + r.x * 6.28;
    vec2 rotated = vec2(d.x * cos(angle) - d.y * sin(angle), d.x * sin(angle) + d.y * cos(angle));
    float petal = softDisc(rotated * vec2(1.0, 1.9), 0.07 + r.x * 0.03, 0.025) * step(0.55, r.y);
    petal *= 1.0 - fl * 0.25;
    vec3 tint = mix(vec3(1.0, 0.78, 0.86), mix(u_colorAccent, vec3(1.0), 0.75), r.x * 0.5);
    color += tint * petal;
    alpha += petal;
  }
  color *= u_intensity;
  alpha = clamp(alpha * u_intensity, 0.0, 1.0);
  if (scenePaintsImage()) {
    vec4 picture = texture2D(u_image, sceneImageUv(v_uv));
    gl_FragColor = vec4(picture.rgb * (1.0 - alpha) + color, 1.0);
  } else gl_FragColor = vec4(color, alpha);
}`,
  mesh: `
void main() {
  vec2 uv = aspectUv(v_uv);
  float t = u_time * u_speed * 0.08;
  vec2 warp = vec2(fbm(uv * 1.4 + t), fbm(uv * 1.4 - t + 5.2));
  float field = fbm(uv * 1.1 + warp * 1.6 + t * 0.5);
  float silk = fbm(uv * 2.6 - warp * 0.8 - t);
  vec3 base = u_isDark > 0.5 ? mix(u_colorBg, u_colorPanel, 0.6) : mix(u_colorBg, vec3(1.0), 0.3);
  vec3 accent = mix(u_colorAccent, u_isDark > 0.5 ? vec3(0.45, 0.3, 0.75) : vec3(0.85, 0.75, 0.95), 0.4);
  // A second hue, turned from the accent, where the folds run the other way, and a thin sheen along the folds.
  vec3 second = mix(u_colorAccent.gbr, u_isDark > 0.5 ? vec3(0.1, 0.5, 0.58) : vec3(0.72, 0.9, 0.92), 0.55);
  float body = smoothstep(0.3, 0.8, field);
  vec3 color = mix(base, accent, body * (0.35 + 0.45 * u_intensity));
  color = mix(color, second, smoothstep(0.45, 0.9, warp.x) * (1.0 - body) * 0.32 * u_intensity);
  color = mix(color, mix(accent, vec3(u_isDark > 0.5 ? 0.1 : 0.95), 0.5), smoothstep(0.55, 0.95, silk) * 0.35 * u_intensity);
  float fold = abs(fract(field * 4.0 + silk * 0.5) - 0.5);
  color += (u_isDark > 0.5 ? 1.0 : -1.0) * mix(accent, vec3(1.0), 0.5) * smoothstep(0.05, 0.0, fold) * 0.05 * u_intensity;
  float vignette = smoothstep(1.4, 0.4, length(v_uv - 0.5));
  color = mix(u_colorBg, color, 0.75 + 0.25 * vignette);
  float cover = clamp(0.35 * u_intensity, 0.0, 1.0);
  if (scenePaintsImage()) gl_FragColor = vec4(mix(texture2D(u_image, sceneImageUv(v_uv)).rgb, color, cover), 1.0);
  else if (u_isOverlay > 0.5) gl_FragColor = vec4(color * cover, cover);
  else gl_FragColor = vec4(color, 1.0);
}`,
  topographic: `
void main() {
  vec2 uv = aspectUv(v_uv);
  float t = u_time * u_speed * 0.05;
  float height = fbm(uv * 2.2 + vec2(t, -t * 0.7)) + 0.25 * fbm(uv * 5.0 - t);
  float bands = fract(height * 10.0);
  float line = smoothstep(0.04, 0.0, min(bands, 1.0 - bands)) * 0.9;
  float major = smoothstep(0.035, 0.0, min(fract(height * 2.0), 1.0 - fract(height * 2.0)));
  vec3 base = u_isDark > 0.5 ? mix(u_colorBg, u_colorPanel, 0.5) : mix(u_colorBg, vec3(1.0), 0.25);
  vec3 ink = mix(u_colorText, u_colorAccent, 0.55);
  float strength = clamp((line * 0.55 + major * 0.6) * u_intensity, 0.0, 1.0);
  vec3 color = mix(base, ink, strength * (u_isDark > 0.5 ? 0.6 : 0.5));
  if (scenePaintsImage()) gl_FragColor = vec4(mix(texture2D(u_image, sceneImageUv(v_uv)).rgb, ink, strength * 0.5), 1.0);
  else if (u_isOverlay > 0.5) gl_FragColor = vec4(ink * strength * 0.5, strength * 0.5);
  else gl_FragColor = vec4(color, 1.0);
}`,
  "vignette-glow": `
void main() {
  vec2 uv = v_uv;
  float t = u_time * u_speed * 0.4;
  vec2 center = vec2(0.5 + 0.08 * sin(t * 0.7), 0.42 + 0.05 * cos(t * 0.5));
  vec2 a = aspectUv(uv - center + 0.5) - aspectUv(vec2(0.5));
  float breath = 0.85 + 0.15 * sin(t * 1.3);
  float glow = exp(-dot(a, a) * (3.0 / breath)) * 0.55;
  float angle = atan(a.y, a.x);
  float beam = pow(max(0.0, cos(angle * 1.0 - t * 0.6)), 24.0) * smoothstep(0.0, 0.5, length(a)) * 0.35;
  float mask = u_hasMask > 0.5 ? texture2D(u_mask, sceneImageUv(uv)).r * (0.5 + 0.5 * sin(t * 2.0)) * 0.8 : 0.0;
  float light = clamp((glow + beam + mask) * u_intensity, 0.0, 1.0);
  vec3 tint = mix(u_colorAccent, vec3(1.0, 0.95, 0.85), 0.45);
  if (scenePaintsImage()) {
    vec4 picture = texture2D(u_image, sceneImageUv(uv));
    gl_FragColor = vec4(picture.rgb + tint * light * 0.6, 1.0);
  } else gl_FragColor = vec4(tint * light, light);
}`,
};

/** The body of a built-in preset, with the shared helpers; null for a name that is not one. */
export function presetShaderBody(preset: string): string | null {
  return builtInShaderPresets.includes(preset as BuiltInShaderPreset) ? common + presets[preset as BuiltInShaderPreset] : null;
}

/** The complete fragment source of a scene shader: the host preamble, then the preset or the custom body. */
export function sceneFragmentSource(body: string, customUniforms: readonly SceneUniform[] = []): string {
  // A custom body declares its own uniforms; one that forgets to is still given them, so that the values of scene.json reach it.
  const declared = customUniforms.filter(uniform => !new RegExp(`uniform\\s+\\w+\\s+${uniform.name}\\b`, "u").test(body))
    .map(uniform => `uniform ${uniform.kind === "color" || uniform.kind === "vec3" ? "vec3" : uniform.kind === "vec2" ? "vec2" : "float"} ${uniform.name};`).join("\n");
  return `${sceneShaderPreamble}${declared ? `${declared}\n` : ""}${body}`;
}

export type SceneProgramFailure = Readonly<{ ok: false; error: string }>;
export type SceneProgramSuccess = Readonly<{ ok: true; program: WebGLProgram }>;

/** Compiles and links a scene program; the error of the compiler when it fails, never an exception. */
export function compileSceneProgram(gl: WebGLRenderingContext, fragmentSource: string): SceneProgramSuccess | SceneProgramFailure {
  const compile = (type: number, source: string): WebGLShader | string => {
    const shader = gl.createShader(type);
    if (!shader) return "The browser gave no shader object.";
    gl.shaderSource(shader, source);
    gl.compileShader(shader);
    if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS) && !gl.isContextLost()) {
      const log = gl.getShaderInfoLog(shader) ?? "unknown error";
      gl.deleteShader(shader);
      return log.trim().slice(0, 2000);
    }
    return shader;
  };
  const vertex = compile(gl.VERTEX_SHADER, vertexShader);
  if (typeof vertex === "string") return { ok: false, error: vertex };
  const fragment = compile(gl.FRAGMENT_SHADER, fragmentSource);
  if (typeof fragment === "string") { gl.deleteShader(vertex); return { ok: false, error: fragment }; }
  const program = gl.createProgram();
  if (!program) { gl.deleteShader(vertex); gl.deleteShader(fragment); return { ok: false, error: "The browser gave no program object." }; }
  gl.attachShader(program, vertex);
  gl.attachShader(program, fragment);
  gl.bindAttribLocation(program, 0, "a_position");
  gl.linkProgram(program);
  gl.deleteShader(vertex);
  gl.deleteShader(fragment);
  if (!gl.getProgramParameter(program, gl.LINK_STATUS) && !gl.isContextLost()) {
    const log = (gl.getProgramInfoLog(program) ?? "link failed").trim().slice(0, 2000);
    gl.deleteProgram(program);
    return { ok: false, error: log };
  }
  return { ok: true, program };
}

/** Frees the pixels of a decoded picture that is not needed any more: uploaded, or given up before it was. */
export function releaseSceneTexture(picture: SceneTextureSource | null): void {
  try { picture?.source.close(); } catch { /* Closed already. */ }
}

/**
 * The texture of a picture that {@link loadSceneTextures} decoded: the top of the picture is the top of `v_uv`; null
 * when the context refuses. The decoded picture is closed here: the texture has its pixels from then on.
 */
export function uploadSceneTexture(gl: WebGLRenderingContext, picture: SceneTextureSource): WebGLTexture | null {
  const texture = gl.createTexture();
  if (!texture) { releaseSceneTexture(picture); return null; }
  gl.bindTexture(gl.TEXTURE_2D, texture);
  // The rows were turned when the picture was decoded: WebGL does not turn a bitmap, whatever this says.
  gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
  gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
  try { gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, picture.source); }
  catch { gl.deleteTexture(texture); return null; }
  finally { releaseSceneTexture(picture); }
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
  gl.bindTexture(gl.TEXTURE_2D, null);
  return texture;
}

/** The focal point of an image layer (`"50% 42%"`, `"center top"`) as texture coordinates, bottom-left origin. */
export function imageFocalPoint(position: string): readonly [number, number] {
  const parts = position.trim().toLowerCase().split(/\s+/u).filter(Boolean);
  const read = (part: string | undefined, axis: "x" | "y"): number => {
    if (!part) return 0.5;
    if (part === "left" || part === "top") return axis === "x" ? 0 : 1;
    if (part === "right" || part === "bottom") return axis === "x" ? 1 : 0;
    if (part === "center") return 0.5;
    const percent = part.endsWith("%") ? Number(part.slice(0, -1)) : NaN;
    if (!Number.isFinite(percent)) return 0.5;
    const ratio = Math.min(1.5, Math.max(-0.5, percent / 100));
    return axis === "x" ? ratio : 1 - ratio;
  };
  // A keyword that names the vertical axis first (`top center`) is taken in that order.
  const vertical = (part: string | undefined) => part === "top" || part === "bottom";
  const [first, second] = vertical(parts[0]) && !vertical(parts[1]) ? [parts[1], parts[0]] : parts;
  return [read(first, "x"), read(second, "y")];
}

const fitCodes = { cover: 0, contain: 1, fill: 2, tile: 3 } as const;

export type SceneRendererOptions = Readonly<{
  shader: SceneShaderLayer;
  /** The complete fragment source, preamble included. */
  fragmentSource: string;
  image: SceneTextureSource | null;
  imagePosition: string;
  imageFit: keyof typeof fitCodes;
  mask: SceneTextureSource | null;
}>;

export type SceneRenderer = Readonly<{
  /** Whether the shader has the picture of the scene as a texture: a composite shader then paints it itself. */
  hasImage: boolean;
  /** Draws a frame at a time, with the palette of the window. */
  draw(timeSeconds: number, palette: ScenePalette, dpr: number): void;
  /** Frees the program, the textures and the buffer; the context is the pool's. */
  dispose(): void;
}>;

/**
 * Makes the renderer of a scene on a context: compiles the program, uploads the pictures, keeps the uniform locations.
 * Returns the error of the compiler when the shader fails, and nothing was left on the context. The decoded pictures
 * are the renderer's: they are closed here, uploaded or not.
 */
export function createSceneRenderer(gl: WebGLRenderingContext, options: SceneRendererOptions): SceneRenderer | SceneProgramFailure {
  const giveUp = (failure: SceneProgramFailure) => { releaseSceneTexture(options.image); releaseSceneTexture(options.mask); return failure; };
  const compiled = compileSceneProgram(gl, options.fragmentSource);
  if (!compiled.ok) return giveUp(compiled);
  const { program } = compiled;
  const buffer = gl.createBuffer();
  if (!buffer) { gl.deleteProgram(program); return giveUp({ ok: false, error: "The browser gave no buffer object." }); }
  gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
  const image = options.image ? uploadSceneTexture(gl, options.image) : null;
  const mask = options.mask ? uploadSceneTexture(gl, options.mask) : null;
  const location = (name: string) => gl.getUniformLocation(program, name);
  const locations = {
    time: location("u_time"), resolution: location("u_resolution"), dpr: location("u_dpr"), speed: location("u_speed"), intensity: location("u_intensity"),
    bg: location("u_colorBg"), panel: location("u_colorPanel"), accent: location("u_colorAccent"), text: location("u_colorText"), isDark: location("u_isDark"),
    image: location("u_image"), hasImage: location("u_hasImage"), imageResolution: location("u_imageResolution"), imagePosition: location("u_imagePosition"), imageFit: location("u_imageFit"),
    mask: location("u_mask"), hasMask: location("u_hasMask"), isOverlay: location("u_isOverlay"),
  };
  const custom = options.shader.uniforms.map(uniform => ({ uniform, location: location(uniform.name) })).filter(entry => entry.location !== null);
  const focal = imageFocalPoint(options.imagePosition);
  let disposed = false;
  return {
    hasImage: image !== null,
    draw(timeSeconds, palette, dpr) {
      if (disposed || gl.isContextLost()) return;
      const width = gl.drawingBufferWidth, height = gl.drawingBufferHeight;
      gl.viewport(0, 0, width, height);
      gl.disable(gl.DEPTH_TEST);
      gl.disable(gl.BLEND);
      gl.clearColor(0, 0, 0, 0);
      gl.clear(gl.COLOR_BUFFER_BIT);
      gl.useProgram(program);
      gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
      gl.enableVertexAttribArray(0);
      gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
      gl.uniform1f(locations.time, timeSeconds);
      gl.uniform2f(locations.resolution, width, height);
      gl.uniform1f(locations.dpr, dpr);
      gl.uniform1f(locations.speed, options.shader.speed);
      gl.uniform1f(locations.intensity, options.shader.intensity);
      gl.uniform3f(locations.bg, ...palette.bg);
      gl.uniform3f(locations.panel, ...palette.panel);
      gl.uniform3f(locations.accent, ...palette.accent);
      gl.uniform3f(locations.text, ...palette.text);
      gl.uniform1f(locations.isDark, palette.isDark ? 1 : 0);
      gl.activeTexture(gl.TEXTURE0);
      gl.bindTexture(gl.TEXTURE_2D, image);
      gl.uniform1i(locations.image, 0);
      gl.uniform1f(locations.hasImage, image ? 1 : 0);
      gl.uniform2f(locations.imageResolution, options.image?.width ?? 0, options.image?.height ?? 0);
      gl.uniform2f(locations.imagePosition, focal[0], focal[1]);
      gl.uniform1f(locations.imageFit, fitCodes[options.imageFit]);
      gl.activeTexture(gl.TEXTURE1);
      gl.bindTexture(gl.TEXTURE_2D, mask);
      gl.uniform1i(locations.mask, 1);
      gl.uniform1f(locations.hasMask, mask ? 1 : 0);
      gl.uniform1f(locations.isOverlay, options.shader.mode === "overlay" ? 1 : 0);
      for (const { uniform, location: where } of custom) {
        if (uniform.kind === "color" && uniform.color) { const rgb = hexToRgb(uniform.color); if (rgb) gl.uniform3f(where, ...rgb); }
        else if (uniform.kind === "vec3" && uniform.numbers?.length === 3) gl.uniform3f(where, uniform.numbers[0], uniform.numbers[1], uniform.numbers[2]);
        else if (uniform.kind === "vec2" && uniform.numbers?.length === 2) gl.uniform2f(where, uniform.numbers[0], uniform.numbers[1]);
        else if (uniform.numbers?.length) gl.uniform1f(where, uniform.numbers[0]);
      }
      gl.drawArrays(gl.TRIANGLES, 0, 3);
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      if (gl.isContextLost()) return;
      gl.deleteProgram(program);
      gl.deleteBuffer(buffer);
      if (image) gl.deleteTexture(image);
      if (mask) gl.deleteTexture(mask);
    },
  };
}

/** A `#rrggbb` color as components in 0..1; null for anything else. */
export function hexToRgb(hex: string): readonly [number, number, number] | null {
  const match = /^#([0-9a-f]{6})$/iu.exec(hex.trim());
  if (!match) return null;
  const value = parseInt(match[1], 16);
  return [((value >> 16) & 255) / 255, ((value >> 8) & 255) / 255, (value & 255) / 255];
}

/** The longest side of a texture of a scene: a larger picture is scaled down before upload. */
export const maximumTextureSide = 2048;
/** The most memory the textures of one scene take on the GPU, its picture and its mask together, at four bytes a pixel. */
export const sceneTextureBudgetBytes = 16 * 1024 * 1024;

type PictureSize = Readonly<{ width: number; height: number }>;

/**
 * The sizes the pictures of a scene are uploaded at: each within {@link maximumTextureSide}, and all of them together
 * within {@link sceneTextureBudgetBytes}, scaled down by the same ratio when they are not. A picture keeps its shape.
 */
export function fitSceneTextures(pictures: readonly (PictureSize | null)[]): readonly (PictureSize | null)[] {
  const scaled = (picture: PictureSize, scale: number): PictureSize => scale >= 1 ? { width: picture.width, height: picture.height }
    : { width: Math.max(1, Math.floor(picture.width * scale)), height: Math.max(1, Math.floor(picture.height * scale)) };
  const sided = pictures.map(picture => picture && scaled(picture, maximumTextureSide / Math.max(picture.width, picture.height, 1)));
  const pixels = sided.reduce((sum, picture) => sum + (picture ? picture.width * picture.height : 0), 0);
  const budget = sceneTextureBudgetBytes / 4;
  return sided.map(picture => picture && scaled(picture, pixels > budget ? Math.sqrt(budget / pixels) : 1));
}

// Decodes a picture: bottom row first, and its alpha as it was painted (a mask keeps its colors where its alpha is low).
async function decodeScenePicture(url: string | null, signal: AbortSignal): Promise<ImageBitmap | null> {
  if (!url) return null;
  try {
    const response = await fetch(url, { signal, credentials: "same-origin" });
    if (!response.ok) return null;
    const blob = await response.blob();
    return signal.aborted ? null : await createImageBitmap(blob, { imageOrientation: "flipY", premultiplyAlpha: "none" });
  } catch { return null; }
}

/**
 * Decodes the picture and the mask of a scene for upload, scaled down to fit {@link fitSceneTextures}. The reads follow
 * the signal: a backdrop that lost its context or left stops them, and nothing decoded is kept then. Null for a picture
 * the scene does not have, or that cannot be read.
 */
export async function loadSceneTextures(imageUrl: string | null, maskUrl: string | null, signal: AbortSignal): Promise<readonly [SceneTextureSource | null, SceneTextureSource | null]> {
  const decoded = await Promise.all([decodeScenePicture(imageUrl, signal), decodeScenePicture(maskUrl, signal)]);
  const sizes = fitSceneTextures(decoded);
  const pictures = await Promise.all(decoded.map(async (bitmap, index): Promise<SceneTextureSource | null> => {
    const size = sizes[index];
    if (!bitmap || !size) return null;
    if (signal.aborted) { bitmap.close(); return null; }
    if (size.width === bitmap.width && size.height === bitmap.height) return { source: bitmap, ...size };
    // The rows are turned already: the smaller bitmap keeps them as they are.
    try { return { source: await createImageBitmap(bitmap, { resizeWidth: size.width, resizeHeight: size.height, resizeQuality: "high", premultiplyAlpha: "none" }), ...size }; }
    catch { return null; }
    finally { bitmap.close(); }
  }));
  if (signal.aborted) { for (const picture of pictures) releaseSceneTexture(picture); return [null, null]; }
  return [pictures[0], pictures[1]];
}

/** The colors of the window the shaders are given, read from the custom properties of the shell at `element`. */
export function readScenePalette(element: Element, isDark: boolean): ScenePalette {
  const probe = document.createElement("span");
  probe.style.position = "absolute"; probe.style.visibility = "hidden"; probe.style.pointerEvents = "none";
  element.appendChild(probe);
  const read = (property: string, fallback: readonly [number, number, number]): readonly [number, number, number] => {
    probe.style.color = `var(${property})`;
    const match = /^rgba?\((\d+),\s*(\d+),\s*(\d+)/u.exec(getComputedStyle(probe).color);
    return match ? [Number(match[1]) / 255, Number(match[2]) / 255, Number(match[3]) / 255] : fallback;
  };
  const palette: ScenePalette = { bg: read("--bg", isDark ? [0.11, 0.13, 0.15] : [0.96, 0.97, 0.98]), panel: read("--panel", isDark ? [0.15, 0.16, 0.19] : [1, 1, 1]),
    accent: read("--accent", [0.3, 0.56, 0.94]), text: read("--text", isDark ? [0.96, 0.97, 0.98] : [0.11, 0.13, 0.15]), isDark };
  probe.remove();
  return palette;
}