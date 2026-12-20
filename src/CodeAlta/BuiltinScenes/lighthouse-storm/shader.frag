// Lighthouse Storm: the two arms of the light sweep round through the rain, the lantern flares when one of them
// passes over us, mist drifts along the coast, the wind tears at the spray and light stirs inside the clouds.
// mask.png lies over backdrop.webp: R = the lantern, G = foam and spray, B = the cold light in the clouds,
// A = how strongly the effects apply there.
// u_lantern is the lantern, 0..1 of the picture from its bottom left; u_sweep is how fast the light turns.
uniform vec2 u_lantern;
uniform vec3 u_beamColor;
uniform float u_sweep;
uniform float u_mist;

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

// One arm of the light, seen from the side: long and thin when it points across the picture (turn near 1 or -1),
// short and wide when it swings toward us or away (turn near 0).
float arm(vec2 d, float turn) {
  float along = max(d.x * (turn >= 0.0 ? 1.0 : -1.0), 0.0);
  float reach = 0.10 + 1.55 * abs(turn);
  float width = 0.013 + along * (0.058 + 0.30 * (1.0 - abs(turn)));
  float across = d.y - along * 0.03;
  return exp(-across * across / (width * width)) * smoothstep(0.0, 0.03, along) * exp(-2.0 * along / reach) * (0.30 + 0.70 * abs(turn));
}

// Rain driven by the wind: it shows only where the light is.
float rain(vec2 p, float scale, float fall, float seed, float t) {
  vec2 q = vec2(p.x * scale + p.y * scale * 0.32, p.y * scale * 0.07 + t * fall);
  float r = hash21(floor(q) + seed);
  vec2 f = fract(q);
  return (1.0 - smoothstep(0.0, 0.06 + 0.05 * r, abs(f.x - 0.5 - (r - 0.5) * 0.6))) * smoothstep(0.1, 0.2, f.y) * (1.0 - smoothstep(0.3, 0.9, f.y)) * step(0.4, r);
}

void main() {
  vec2 uv = sceneImageUv(v_uv);
  float aspect = u_imageResolution.y > 0.0 ? u_imageResolution.x / u_imageResolution.y : 16.0 / 9.0;
  vec2 p = vec2(uv.x * aspect, uv.y);
  float t = u_time * u_speed;

  // The wind tears at the foam: the picture is read a little to the side where the mask says spray.
  vec4 rest = u_hasMask > 0.5 ? texture2D(u_mask, uv) : vec4(0.0);
  vec2 gust = vec2(noise(vec2(p.x * 9.0 + t * 0.9, p.y * 14.0)) - 0.5, noise(vec2(p.x * 11.0, p.y * 12.0 - t * 0.7)) - 0.5) * 0.0045 * rest.g * rest.a * u_intensity;
  vec2 at = uv + gust;
  vec3 picture = u_hasImage > 0.5 ? texture2D(u_image, at).rgb : u_colorBg;
  vec4 mask = u_hasMask > 0.5 ? texture2D(u_mask, at) : vec4(0.0);
  vec3 emission = mask.rgb * mask.a;
  vec3 color = picture;

  // Light stirs inside the clouds: a slow swell, and now and then a far flash.
  float swell = 0.5 + 0.5 * sin(t * 0.31);
  float flash = pow(noise(vec2(t * 0.45, 9.0)), 7.0) * (0.6 + 0.4 * sin(t * 31.0));
  color += picture * emission.b * (0.22 * swell + 2.4 * flash) * u_intensity;

  // Spray blows off the crests, and banks of mist drift along the coast.
  float spray = fbm(vec2(p.x * 5.0 + t * 0.5, p.y * 9.0 - t * 0.25));
  color += vec3(0.62, 0.70, 0.80) * emission.g * smoothstep(0.35, 0.8, spray) * 0.30 * u_mist * u_intensity;
  float bank = fbm(vec2(p.x * 1.6 + t * 0.06, p.y * 7.0));
  float coast = exp(-pow((uv.y - 0.44) * 7.5, 2.0));
  color = mix(color, vec3(0.30, 0.38, 0.48), coast * smoothstep(0.35, 0.85, bank) * 0.30 * u_mist * min(u_intensity, 1.0));

  // The light: two arms opposite each other, turning; the one that comes toward us is the brighter.
  float angle = t * u_sweep;
  float turn = cos(angle), toward = sin(angle);
  vec2 d = p - vec2(u_lantern.x * aspect, u_lantern.y);
  float thick = 0.55 + 0.75 * fbm(vec2(p.x * 3.0 - t * 0.12, p.y * 5.0 + t * 0.03));
  float beam = (arm(d, turn) * (0.75 + 0.25 * toward) + arm(d, -turn) * (0.75 - 0.25 * toward)) * thick;
  float drops = rain(p, 44.0, 2.2, 3.0, t) + rain(p, 70.0, 3.0, 19.0, t) * 0.7;
  // It lights what the picture shows there, the air itself and the rain that crosses it.
  color += (picture * 1.6 + 0.17 + drops * 0.6) * u_beamColor * beam * 0.85 * u_intensity;

  // The lantern flares as an arm passes over us.
  float glare = pow(1.0 - abs(turn), 6.0);
  float halo = exp(-dot(d, d) * 110.0) + 0.5 * exp(-d.y * d.y * 5000.0) * exp(-abs(d.x) * 16.0);
  color += u_beamColor * (emission.r * (0.12 + 0.9 * glare) + halo * glare * 0.75) * u_intensity;

  gl_FragColor = vec4(color, 1.0);
}
