// Autumn Foliage: leaves let go of the canopy and drift down across the clearing, turning as they fall.
// The shader draws the leaves only, over the picture, which stays as sharp as it is.
// u_leafGold, u_leafAmber and u_leafCrimson are the colors of the leaves, u_wind how far the air carries them
// sideways, u_leaves how many of them fall (0..1).
uniform vec3 u_leafGold;
uniform vec3 u_leafAmber;
uniform vec3 u_leafCrimson;
uniform float u_wind;
uniform float u_leaves;

float hash21(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }

// One depth of falling leaves: cells that sink, each with at most one leaf that sways, spins and tumbles.
// Gives the color of the leaf, multiplied by how much of the point it covers, and that cover.
vec4 leaves(vec2 p, float scale, float fall, float seed, float t) {
  vec2 q = vec2(p.x * scale - t * fall * u_wind, p.y * scale + t * fall);
  vec2 cell = floor(q);
  vec2 r = vec2(hash21(cell + seed), hash21(cell + seed + 19.0));
  vec2 center = 0.28 + 0.44 * r + vec2(sin(t * (0.5 + 0.6 * r.x) + r.y * 6.28) * 0.2, cos(t * (0.4 + 0.5 * r.y) + r.x * 6.28) * 0.06);
  vec2 d = fract(q) - center;
  float spin = t * (0.35 + 0.6 * r.y) * (r.x > 0.5 ? 1.0 : -1.0) + r.x * 6.28;
  vec2 e = vec2(d.x * cos(spin) - d.y * sin(spin), d.x * sin(spin) + d.y * cos(spin));
  // It tumbles: seen edge on for a moment, then broad again.
  float face = 0.3 + 0.7 * abs(cos(t * (0.8 + 0.7 * r.x) + r.y * 9.0));
  float reach = 0.11 + 0.06 * r.x;
  float along = e.x / reach;
  float broad = reach * 0.5 * face * sqrt(max(1.0 - along * along, 0.0)) * (1.0 - 0.32 * along);
  float cover = (1.0 - smoothstep(broad - 0.014, broad + 0.004, abs(e.y))) * step(abs(along), 1.0);
  float rib = 1.0 - 0.22 * (1.0 - smoothstep(0.0, 0.012, abs(e.y)));
  vec3 tone = r.x < 0.45 ? mix(u_leafGold, u_leafAmber, r.x / 0.45) : mix(u_leafAmber, u_leafCrimson, (r.x - 0.45) / 0.55);
  tone *= (0.8 + 0.28 * face) * rib;
  cover *= step(1.0 - 0.42 * clamp(u_leaves, 0.0, 1.0), r.y);
  return vec4(tone * cover, cover);
}

void main() {
  vec2 p = vec2(v_uv.x * u_resolution.x / max(u_resolution.y, 1.0), v_uv.y);
  float t = u_time * u_speed;
  // Three depths, the nearest over the others.
  vec4 near = leaves(p, 4.0, 0.11, 3.0, t);
  vec4 middle = leaves(p + 7.3, 5.6, 0.085, 17.0, t) * 0.92;
  vec4 far = leaves(p + 13.1, 8.0, 0.06, 41.0, t) * 0.75;
  vec4 layer = near + middle * (1.0 - near.a);
  layer += far * (1.0 - layer.a);
  // Fewer leaves low in the window, where the text is written.
  layer *= clamp(u_intensity, 0.0, 1.0) * (0.3 + 0.7 * smoothstep(0.08, 0.5, v_uv.y));
  gl_FragColor = clamp(layer, 0.0, 1.0);
}
