// Sky Lanterns: the flame of each lantern flickers behind its paper, the lanterns bob as they rise, their light
// shimmers on the far water, mist drifts along the shore and a few embers climb after them.
// mask.png lies over backdrop.webp: R = the halo of the lanterns, G = their paper and flame, B = their glints on the
// water, A = how strongly the effects apply there.
// u_shore is the height of the far shore (0..1 of the picture, from its bottom).
uniform vec3 u_flameColor;
uniform vec3 u_emberColor;
uniform float u_embers;
uniform float u_shore;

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

// One layer of embers: cells that rise, each with one small spark that sways and dies down as it climbs.
float embers(vec2 p, float scale, float rise, float seed, float t) {
  vec2 q = vec2(p.x * scale, p.y * scale - t * rise);
  vec2 cell = floor(q);
  vec2 r = vec2(hash21(cell + seed), hash21(cell + seed + 31.0));
  vec2 center = 0.2 + 0.6 * r + vec2(sin(t * (0.5 + r.x) + r.y * 6.28) * 0.17, 0.0);
  float spark = 1.0 - smoothstep(0.0, 0.022 + 0.03 * r.x, length(fract(q) - center));
  float glow = 0.4 + 0.6 * sin(t * (1.3 + 2.0 * r.y) + r.x * 6.28);
  return spark * max(glow, 0.0) * step(0.62, r.y);
}

void main() {
  vec2 uv = sceneImageUv(v_uv);
  float aspect = u_imageResolution.y > 0.0 ? u_imageResolution.x / u_imageResolution.y : 16.0 / 9.0;
  vec2 p = vec2(uv.x * aspect, uv.y);
  float t = u_time * u_speed;

  vec4 mask = u_hasMask > 0.5 ? texture2D(u_mask, uv) : vec4(0.0);
  vec3 emission = mask.rgb * mask.a;

  // Each lantern has a time of its own: what varies slowly from one to the next.
  float own = noise(p * 3.2) * 23.0;
  // They bob on the air, and the water under them never lies quite flat.
  float bob = sin(t * 0.55 + own) * 0.0035 * emission.r;
  float ripple = (noise(vec2(uv.x * 30.0 + t * 0.2, uv.y * 260.0 - t * 0.6)) - 0.5) * 0.008 * emission.b;
  vec3 picture = u_hasImage > 0.5 ? texture2D(u_image, uv + vec2(ripple, bob) * u_intensity).rgb : u_colorBg;

  // The flame: a quick flutter over a slower swell, brightest in the paper around it.
  float flutter = noise(vec2(t * 6.5 + own * 3.0, own));
  float swell = 0.5 + 0.5 * sin(t * 1.1 + own);
  float flame = (flutter - 0.5) * 0.42 + (swell - 0.5) * 0.26;
  vec3 color = picture * (1.0 + emission.g * flame * u_intensity);
  color += u_flameColor * emission.r * (0.05 + 0.09 * swell + 0.07 * flutter) * u_intensity;

  // The glints on the water come and go.
  float glint = noise(vec2(uv.x * 90.0 + t * 0.3, uv.y * 150.0 - t * 1.1));
  color += picture * emission.b * (glint - 0.42) * 2.2 * u_intensity;
  color += u_flameColor * emission.b * pow(glint, 5.0) * 0.5 * u_intensity;

  // Mist drifts along the far shore.
  float band = exp(-pow((uv.y - u_shore - 0.02) * 16.0, 2.0));
  color += vec3(0.20, 0.20, 0.36) * band * (fbm(vec2(p.x * 2.4 + t * 0.035, p.y * 5.0)) - 0.42) * 0.34 * u_intensity;

  // Embers in three depths, over the water and up among the lanterns, gone before the dark of the foreground.
  float rising = embers(p, 22.0, 0.42, 5.0, t) * 0.6 + embers(p, 14.0, 0.32, 13.0, t) * 0.8 + embers(p, 9.0, 0.24, 29.0, t);
  float where = smoothstep(0.30, 0.50, uv.y) * (0.45 + 0.8 * emission.r);
  color += u_emberColor * rising * where * 0.75 * u_embers * u_intensity;

  gl_FragColor = vec4(color, 1.0);
}
