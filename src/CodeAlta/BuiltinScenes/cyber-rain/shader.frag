// Cyber Rain: two of the neon signs are failing and stutter, the others hum, rain falls through their light, the wet
// road trembles under the drops and haze drifts at the end of the street.
// mask.png lies over backdrop.webp: R = the halo of the neon, G = its tubes, B = what the wet road reflects,
// A = how strongly the effects apply there.
// u_flickerA and u_flickerB are the two failing signs: x, y (0..1 of the picture, from its bottom left) and a radius.
uniform vec3 u_flickerA;
uniform vec3 u_flickerB;
uniform vec3 u_rainColor;
uniform float u_rain;

float hash11(float p) { p = fract(p * 0.1031); p *= p + 33.33; p *= p + p; return fract(p); }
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

// How lit a failing tube is: mostly on, with short stutters and now and then a longer dropout.
float failing(float t, float seed) {
  float stutter = step(0.84, hash11(floor(t * 13.0) + seed)) * step(0.66, noise(vec2(t * 0.9, seed)));
  float dropout = smoothstep(0.87, 0.90, noise(vec2(t * 1.1 + seed * 3.1, seed)));
  return 1.0 - max(stutter * 0.7, dropout * 0.92);
}

// One layer of rain: tall cells that fall, a little aslant, each with one streak that is bright at its head.
float streaks(vec2 p, float scale, float fall, float seed, float t) {
  vec2 q = vec2(p.x * scale + p.y * scale * 0.07, p.y * scale * 0.055 + t * fall);
  float r = hash21(floor(q) + seed);
  vec2 f = fract(q);
  float across = 1.0 - smoothstep(0.0, 0.035 + 0.03 * r, abs(f.x - 0.5 - (r - 0.5) * 0.7));
  float head = 0.1 + 0.3 * fract(r * 7.3);
  float body = smoothstep(head, head + 0.04, f.y) * (1.0 - smoothstep(head, head + 0.25 + 0.3 * r, f.y));
  return across * body * step(0.45, r);
}

void main() {
  vec2 uv = sceneImageUv(v_uv);
  float aspect = u_imageResolution.y > 0.0 ? u_imageResolution.x / u_imageResolution.y : 16.0 / 9.0;
  vec2 p = vec2(uv.x * aspect, uv.y);
  float t = u_time * u_speed;

  // The reflections of the road tremble under the drops.
  vec4 mask = u_hasMask > 0.5 ? texture2D(u_mask, uv) : vec4(0.0);
  vec3 emission = mask.rgb * mask.a;
  float road = emission.b;
  float tremble = sin(uv.y * 260.0 + t * 6.0) * 0.0016 + (noise(vec2(uv.x * 40.0, uv.y * 120.0 - t * 2.0)) - 0.5) * 0.004;
  vec3 picture = u_hasImage > 0.5 ? texture2D(u_image, uv + vec2(tremble * road * u_intensity, 0.0)).rgb : u_colorBg;

  // A failing sign loses its tubes and its halo for a moment; the strength of the effect decides how dark it goes.
  vec2 toA = vec2((uv.x - u_flickerA.x) * aspect, uv.y - u_flickerA.y);
  vec2 toB = vec2((uv.x - u_flickerB.x) * aspect, uv.y - u_flickerB.y);
  float inA = 1.0 - smoothstep(u_flickerA.z * 0.85, u_flickerA.z, length(toA));
  float inB = 1.0 - smoothstep(u_flickerB.z * 0.85, u_flickerB.z, length(toB));
  float lit = mix(1.0, failing(t, 3.0), inA) * mix(1.0, failing(t * 1.13 + 40.0, 11.0), inB);
  float sign = clamp(emission.g + emission.r * 0.9, 0.0, 1.0);
  vec3 color = picture * (1.0 - (1.0 - lit) * sign * 0.86 * min(u_intensity, 1.0));

  // The tubes that work hum, and their halos breathe.
  float hum = 0.5 + 0.5 * sin(t * 2.1 + uv.x * 9.0);
  float buzz = noise(vec2(t * 24.0, uv.x * 6.0));
  color += picture * (emission.g * (0.10 * buzz + 0.16 * hum) + emission.r * 0.30 * hum) * lit * u_intensity;

  // The wet road glints.
  color += picture * road * (noise(vec2(uv.x * 70.0, uv.y * 30.0 + t * 1.6)) - 0.4) * 0.9 * u_intensity;

  // Rain in three depths: seen where light falls on it, tinted by the neon it crosses, quieter over the dark road.
  float rain = streaks(p, 70.0, 2.6, 1.0, t) * 0.55 + streaks(p, 46.0, 1.9, 7.0, t) * 0.8 + streaks(p, 30.0, 1.4, 13.0, t);
  float light = 0.07 + 1.3 * emission.r * lit + 0.5 * dot(picture, vec3(0.3, 0.5, 0.2));
  vec3 hue = picture / max(max(picture.r, max(picture.g, picture.b)), 0.1);
  vec3 tint = mix(u_rainColor, hue, 0.5 * clamp(emission.r * 2.0, 0.0, 1.0));
  color += tint * rain * light * 0.62 * u_rain * u_intensity * (0.4 + 0.6 * smoothstep(0.05, 0.45, uv.y));

  // Haze drifts where the street ends.
  float haze = fbm(vec2(p.x * 2.0 + t * 0.04, p.y * 3.0 - t * 0.02));
  float street = exp(-pow((uv.y - 0.5) * 6.0, 2.0)) * exp(-pow((uv.x - 0.5) * 3.2, 2.0));
  color += vec3(0.30, 0.16, 0.48) * street * (haze - 0.35) * 0.22 * u_intensity;

  gl_FragColor = vec4(color, 1.0);
}
