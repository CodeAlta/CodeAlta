// Sunlit Atelier: shafts of morning sun reach from the window into the room and shift as the leaves outside move, the
// patches of light on the wall and the floor dapple with them, and dust motes drift and glint in the shafts.
// u_window is the middle of the window, 0..1 of the picture from its bottom left; u_beamAngle is the direction of the
// sun in degrees (negative: downward to the right).
uniform vec2 u_window;
uniform float u_beamAngle;
uniform vec3 u_beamColor;
uniform float u_motes;

float hash21(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
vec2 hash22(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973)); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.xx + p3.yz) * p3.zy); }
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

// One layer of dust: a cell of the grid holds at most one mote, which wanders on the warm air and turns in the light.
// x is its bright point, y the soft glow around it.
vec2 dust(vec2 p, float scale, vec2 air, float seed, float t) {
  vec2 q = (p - air * t) * scale;
  vec2 r = hash22(floor(q) + seed);
  vec2 center = 0.25 + 0.5 * r + 0.2 * vec2(sin(t * (0.35 + 0.5 * r.y) + r.x * 6.28), cos(t * (0.3 + 0.4 * r.x) + r.y * 6.28));
  float d = length(fract(q) - center);
  float size = 0.022 + 0.022 * r.x;
  float turn = 0.35 + 0.65 * pow(0.5 + 0.5 * sin(t * (0.6 + 1.6 * r.y) + r.x * 30.0), 2.0);
  float there = step(0.5, r.y) * turn;
  return vec2(exp(-d * d / (size * size)), exp(-d * d / (size * size * 5.0))) * there;
}

void main() {
  vec2 uv = sceneImageUv(v_uv);
  float aspect = u_imageResolution.y > 0.0 ? u_imageResolution.x / u_imageResolution.y : 16.0 / 9.0;
  vec2 p = vec2(uv.x * aspect, uv.y);
  float t = u_time * u_speed;
  vec3 picture = u_hasImage > 0.5 ? texture2D(u_image, uv).rgb : u_colorBg;
  vec3 color = picture;

  // The shafts, in their own frame: `s` runs from the window along the sun, `c` across it.
  float angle = radians(u_beamAngle);
  vec2 sun = vec2(cos(angle), sin(angle));
  vec2 rel = p - vec2(u_window.x * aspect, u_window.y);
  float s = dot(rel, sun);
  float c = dot(rel, vec2(-sun.y, sun.x));
  // The leaves outside move and a cloud passes now and then: each shaft swells and fades on its own.
  float leaves = noise(vec2(c * 9.0 + t * 0.03, t * 0.05)) * 0.6 + noise(vec2(c * 24.0 - t * 0.04, 3.0 + t * 0.08)) * 0.4;
  float cloud = 0.72 + 0.28 * sin(t * 0.11 + 1.0);
  float reach = smoothstep(0.02, 0.22, s) * (1.0 - smoothstep(0.55, 1.35, s));
  float span = 1.0 - smoothstep(0.16, 0.30, abs(c));
  float shaft = smoothstep(0.36, 0.78, leaves) * reach * span * cloud;
  // On a bright wall light has little left to add: a shaft warms what it crosses, and lifts it a little toward white.
  color *= mix(vec3(1.0), u_beamColor, shaft * 0.34 * min(u_intensity, 1.0));
  color = 1.0 - (1.0 - color) * (1.0 - vec3(shaft * 0.30 * u_intensity));

  // The patches of sun the painting already has dapple with the same leaves.
  float sunlit = smoothstep(0.88, 0.97, dot(picture, vec3(0.2126, 0.7152, 0.0722)));
  float dapple = fbm(vec2(p.x * 5.0 + 0.3 * sin(t * 0.13), p.y * 5.0 + t * 0.02));
  color *= 1.0 - sunlit * smoothstep(0.46, 0.74, dapple) * 0.075 * u_intensity;
  color += sunlit * (1.0 - smoothstep(0.24, 0.46, dapple)) * 0.035 * u_intensity;

  // Dust: a pale point in a faint golden glint, most of it in the shafts, none over the floor at the bottom.
  vec2 air = vec2(0.006, 0.004);
  vec2 motes = dust(p, 16.0, air, 2.0, t) + dust(p, 26.0, air * 1.6, 13.0, t) * 0.8 + dust(p, 40.0, air * 2.3, 31.0, t) * 0.6;
  float seen = (0.16 + 1.5 * shaft) * smoothstep(0.20, 0.50, uv.y) * u_motes * u_intensity;
  color *= 1.0 - vec3(0.0, 0.035, 0.13) * clamp(motes.y * seen, 0.0, 1.0);
  color = mix(color, vec3(1.0, 0.99, 0.95), clamp(motes.x * seen * 1.3, 0.0, 1.0));

  gl_FragColor = vec4(color, 1.0);
}
