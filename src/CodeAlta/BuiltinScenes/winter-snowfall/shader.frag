// Winter Snowfall: snow falls in four depths, the nearest flakes large and soft, and here and there the frost on the
// snow and on the summits catches the last light.
// The shader draws the snow and the glints only, over the picture, which stays as sharp as it is.
// u_snowColor and u_glintColor are their colors, u_wind how far the air carries the snow sideways, u_frost how many
// glints show (0..1), u_snowline the height under which the ground is snow (0..1 of the picture, from its bottom).
uniform vec3 u_snowColor;
uniform vec3 u_glintColor;
uniform float u_wind;
uniform float u_frost;
uniform float u_snowline;

float hash21(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }

// The picture is a vector image, which the host does not hand to the shader: this maps the window to it as "cover"
// does for a 16:9 picture.
vec2 pictureUv(vec2 uv) {
  float windowAspect = u_resolution.x / max(u_resolution.y, 1.0);
  float pictureAspect = 16.0 / 9.0;
  vec2 scale = windowAspect > pictureAspect ? vec2(1.0, pictureAspect / windowAspect) : vec2(windowAspect / pictureAspect, 1.0);
  return (uv - u_imagePosition) * scale + u_imagePosition;
}

// One depth of snow: cells that sink, each with at most one flake that sways as it falls.
float flakes(vec2 p, float scale, float fall, float seed, float t) {
  vec2 q = vec2(p.x * scale - t * fall * u_wind + sin(p.y * 2.6 + t * 0.35 + seed) * 0.22, p.y * scale + t * fall);
  vec2 cell = floor(q);
  vec2 r = vec2(hash21(cell + seed), hash21(cell + seed + 7.0));
  vec2 center = 0.2 + 0.6 * r + vec2(sin(t * (0.5 + r.y) + r.x * 6.28) * 0.16, 0.0);
  float size = 0.05 + 0.09 * r.x;
  float flake = 1.0 - smoothstep(size * 0.3, size, length(fract(q) - center));
  return flake * (0.5 + 0.5 * r.y) * step(0.48, r.x);
}

// Frost: a point of light with four short rays, for the instant it faces the light.
float glints(vec2 p, float scale, float seed, float t) {
  vec2 q = p * scale;
  vec2 cell = floor(q);
  vec2 r = vec2(hash21(cell + seed), hash21(cell + seed + 3.0));
  vec2 d = (fract(q) - (0.2 + 0.6 * r)) / scale;
  float facing = pow(max(sin(t * (0.6 + 1.2 * r.x) + r.y * 6.28), 0.0), 16.0);
  float core = exp(-dot(d, d) * 110000.0);
  float rays = exp(-abs(d.x) * 1100.0 - abs(d.y) * 150.0) + exp(-abs(d.y) * 1100.0 - abs(d.x) * 150.0);
  return (core + rays * 0.55) * facing * step(1.0 - 0.5 * clamp(u_frost, 0.0, 1.0), r.y);
}

void main() {
  vec2 p = vec2(v_uv.x * u_resolution.x / max(u_resolution.y, 1.0), v_uv.y);
  float t = u_time * u_speed;

  // Far snow is small and plentiful, near snow large, soft and rare.
  float snow = flakes(p, 26.0, 1.5, 1.0, t) * 0.5 + flakes(p + 3.7, 17.0, 1.2, 9.0, t) * 0.65 + flakes(p + 8.1, 10.0, 0.95, 21.0, t) * 0.8;
  float soft = flakes(p + 5.3, 5.0, 0.7, 37.0, t) * 0.3;
  // Less of it low in the window, where the text is written.
  float amount = (snow + soft) * (0.45 + 0.55 * smoothstep(0.05, 0.5, v_uv.y));

  // The frost shows on the snow fields, and more rarely on the summits.
  vec2 uv = pictureUv(v_uv);
  vec2 picture = vec2(uv.x * 16.0 / 9.0, uv.y);
  float ground = smoothstep(u_snowline + 0.02, u_snowline - 0.06, uv.y) * smoothstep(0.02, 0.12, uv.y);
  float summits = smoothstep(u_snowline + 0.16, u_snowline + 0.22, uv.y) * (1.0 - smoothstep(u_snowline + 0.34, u_snowline + 0.4, uv.y));
  float frost = glints(picture, 11.0, 5.0, t) * ground + glints(picture, 8.0, 13.0, t * 0.8) * summits * 0.8;

  vec3 light = (u_snowColor * amount * 0.85 + u_glintColor * frost * 1.1) * u_intensity;
  float cover = clamp(max(light.r, max(light.g, light.b)), 0.0, 1.0);
  gl_FragColor = vec4(min(light, vec3(cover)), cover);
}
