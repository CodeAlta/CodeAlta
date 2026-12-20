// Crystal Grotto: a slow light travels through the crystals, the two clusters breathing out of step, their hottest
// facets glint, the still pool shimmers with what it gives back, and luminous spores drift up through the cavern.
// mask.png lies over backdrop.webp: R = the crystals, G = their reflection in the pool, B = their hottest facets,
// A = how strongly the effects apply there.
// u_sporeLeft and u_sporeRight are the colors of the spores at the two sides, u_spores how many of them show.
uniform vec3 u_sporeLeft;
uniform vec3 u_sporeRight;
uniform float u_spores;
uniform float u_pulse;

float hash21(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
float noise(vec2 p) {
  vec2 i = floor(p), f = fract(p);
  vec2 u = f * f * (3.0 - 2.0 * f);
  return mix(mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x), mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x), u.y);
}
float fbm(vec2 p) {
  float value = 0.0, amplitude = 0.5;
  for (int i = 0; i < 4; i++) { value += amplitude * noise(p); p = p * 2.03 + vec2(1.7, 9.2); amplitude *= 0.5; }
  return value;
}

// One layer of spores: cells that rise slowly, each with one soft mote that sways, swells and fades.
float spores(vec2 p, float scale, float rise, float seed, float t) {
  vec2 q = vec2(p.x * scale, p.y * scale - t * rise);
  vec2 cell = floor(q);
  vec2 r = vec2(hash21(cell + seed), hash21(cell + seed + 17.0));
  vec2 center = 0.22 + 0.56 * r + vec2(sin(t * (0.25 + 0.4 * r.x) + r.y * 6.28) * 0.16, 0.0);
  float size = 0.03 + 0.05 * r.x * r.x;
  float mote = 1.0 - smoothstep(0.0, size, length(fract(q) - center));
  float swell = 0.5 + 0.5 * sin(t * (0.5 + r.y) + r.x * 6.28);
  return mote * mote * swell * step(0.52, r.y);
}

void main() {
  vec2 uv = sceneImageUv(v_uv);
  float aspect = u_imageResolution.y > 0.0 ? u_imageResolution.x / u_imageResolution.y : 16.0 / 9.0;
  vec2 p = vec2(uv.x * aspect, uv.y);
  float t = u_time * u_speed;

  vec4 mask = u_hasMask > 0.5 ? texture2D(u_mask, uv) : vec4(0.0);
  vec3 emission = mask.rgb * mask.a;

  // The pool is still, yet the light on it is never quite at rest.
  float ripple = (noise(vec2(uv.x * 26.0 + t * 0.12, uv.y * 240.0 - t * 0.45)) - 0.5) * 0.007 + sin(uv.y * 320.0 + t * 1.2) * 0.0012;
  vec3 picture = u_hasImage > 0.5 ? texture2D(u_image, uv + vec2(ripple * emission.g * u_intensity, 0.0)).rgb : u_colorBg;
  vec3 hue = picture / max(max(picture.r, max(picture.g, picture.b)), 0.12);

  // The light inside the crystals: a wave that crosses each cluster, over a slow breath of its own.
  float side = smoothstep(0.42, 0.58, uv.x);
  float breath = 0.5 + 0.5 * sin(t * 0.42 + side * 2.4);
  float wave = 0.5 + 0.5 * sin(t * 0.8 - p.x * 5.0 * (1.0 - 2.0 * side) - p.y * 7.0 + fbm(p * 4.0) * 5.0);
  float inner = (0.42 * wave + 0.30 * breath - 0.22) * u_pulse * u_intensity;
  vec3 color = picture * (1.0 + emission.r * inner) + hue * emission.r * 0.07 * breath * u_pulse * u_intensity;

  // A facet catches the light for an instant.
  float spark = pow(max(sin(t * 1.6 + hash21(floor(p * 70.0)) * 6.2832), 0.0), 20.0);
  color += vec3(0.82, 0.94, 1.0) * emission.b * spark * 0.75 * u_intensity;

  // The pool follows the breath of the crystals above it.
  float sheen = noise(vec2(uv.x * 55.0, uv.y * 60.0 - t * 0.5)) - 0.42;
  color += picture * emission.g * (sheen * 0.9 + (breath - 0.5) * 0.35) * u_intensity;

  // Spores in three depths, lit by the crystals they pass and gone before the dark of the foreground.
  float drift = spores(p, 13.0, 0.35, 3.0, t) * 0.6 + spores(p, 8.5, 0.26, 11.0, t) * 0.8 + spores(p, 5.5, 0.18, 23.0, t);
  vec3 tint = mix(u_sporeLeft, u_sporeRight, smoothstep(0.38, 0.62, uv.x));
  float lit = (0.32 + 0.9 * emission.r) * smoothstep(0.22, 0.52, uv.y);
  color += tint * drift * lit * 0.8 * u_spores * u_intensity;

  // Haze moves in the depth of the cavern.
  float depth = exp(-pow((uv.x - 0.5) * 4.2, 2.0)) * exp(-pow((uv.y - 0.66) * 3.4, 2.0));
  color += vec3(0.06, 0.10, 0.22) * depth * (fbm(vec2(p.x * 2.2 + t * 0.03, p.y * 2.6 - t * 0.02)) - 0.4) * 0.5 * u_intensity;

  gl_FragColor = vec4(color, 1.0);
}
