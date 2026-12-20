// Synth Grid: a calm plane of grid lines runs to a twilight horizon where a low sun sets behind a far skyline, slow
// waves of light cross the plane toward the viewer and a few signals travel along its lines. The shader draws all of
// it: the scene has no picture.
// u_gridColor, u_glowColor and u_skyColor are the colors of the lines, of the light at the horizon and of the sky,
// u_horizon the height of the horizon (0..1 of the window, from its bottom), u_pulse the strength of the waves.
uniform vec3 u_gridColor;
uniform vec3 u_glowColor;
uniform vec3 u_skyColor;
uniform float u_horizon;
uniform float u_pulse;

float hash11(float p) { p = fract(p * 0.1031); p *= p + 33.33; p *= p + p; return fract(p); }
float hash21(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
float noise1(float x) { float i = floor(x), f = fract(x); return mix(hash11(i), hash11(i + 1.0), f * f * (3.0 - 2.0 * f)); }

// How much of a grid line lights a point: the line is `width` wide and a pixel is `pixel` wide there, both in cells.
// The line has a faint halo; lines closer than a few pixels to each other melt into an even tone.
float gridLine(float coordinate, float width, float pixel) {
  float away = abs(fract(coordinate + 0.5) - 0.5);
  float line = 1.0 - smoothstep(width, width + pixel * 1.5, away);
  float halo = exp(-away * away / (width * width * 30.0)) * 0.22;
  return mix(line + halo, width * 2.4, smoothstep(0.12, 0.45, pixel));
}

void main() {
  float aspect = u_resolution.x / max(u_resolution.y, 1.0);
  vec2 uv = v_uv;
  float x = (uv.x - 0.5) * aspect;
  float t = u_time * u_speed;
  float above = uv.y - u_horizon;
  float middle = exp(-x * x * 1.3);

  // The sky: dark overhead, lit from the horizon.
  float height = clamp(above / max(1.0 - u_horizon, 0.001), 0.0, 1.0);
  vec3 sky = mix(u_skyColor * 1.7, u_skyColor * 0.28, smoothstep(0.0, 0.9, height));
  sky += u_glowColor * exp(-height * 5.0) * (0.22 + 0.42 * middle);
  // Stars, none in the light.
  vec2 field = vec2(x, uv.y) * 64.0;
  vec2 cell = floor(field);
  float star = hash21(cell);
  float point = 1.0 - smoothstep(0.0, 0.1, length(fract(field) - 0.2 - 0.6 * vec2(hash21(cell + 5.0), hash21(cell + 9.0))));
  sky += vec3(0.86, 0.84, 1.0) * point * step(0.9, star) * smoothstep(0.3, 0.75, height) * (0.5 + 0.5 * sin(t * (0.8 + star * 2.0) + star * 40.0));
  // The sun, half set: pale at its rim, warm where it meets the horizon, crossed by bands of haze that drift down.
  float radius = 0.4 * (1.0 - u_horizon);
  float sunAway = length(vec2(x, above)) / radius;
  float sun = 1.0 - smoothstep(0.985, 1.015, sunAway);
  float rise = clamp(above / radius, 0.0, 1.0);
  float bands = smoothstep(0.32, 0.5, abs(fract(rise * 7.0 + t * 0.03) - 0.5) + rise * 0.55);
  vec3 disc = mix(mix(u_glowColor, vec3(1.0, 0.78, 0.55), 0.55), mix(u_glowColor, u_gridColor, 0.45), rise);
  sky = mix(sky, disc, sun * bands * 0.62);
  sky += u_glowColor * exp(-max(sunAway - 1.0, 0.0) * 5.0) * 0.16 * (1.0 - sun);
  // A far skyline against the light.
  float ridge = 0.006 + 0.022 * noise1(x * 4.0 + 3.0) + 0.012 * noise1(x * 15.0) + 0.012 * step(0.62, noise1(x * 34.0)) * noise1(x * 9.0 + 5.0);
  float skyline = 1.0 - smoothstep(ridge - 0.002, ridge + 0.002, above);
  sky = mix(sky, u_skyColor * 0.3 + u_glowColor * 0.04, skyline);

  // The plane: the farther a point lies, the closer to the horizon it is drawn.
  float below = max(-above, 0.0004);
  float depth = 1.0 / below;
  float across = x * depth * 1.5;
  float toward = depth * 1.3 + t * 0.22;
  float pixelAcross = 1.5 * aspect * depth / max(u_resolution.x, 1.0);
  float pixelToward = 1.3 * depth * depth / max(u_resolution.y, 1.0);
  float lines = max(gridLine(across, 0.014, pixelAcross), gridLine(toward, 0.016, pixelToward));
  float haze = exp(-depth * 0.03);
  float close = 1.0 - smoothstep(9.0, 26.0, depth);
  // Slow waves of light come toward the viewer; a few signals run along the lines that lead to the horizon.
  float wave = (pow(0.5 + 0.5 * sin(depth * 0.55 + t * 0.6), 6.0) + 0.5 * pow(0.5 + 0.5 * sin(depth * 0.21 + t * 0.27 + 1.7), 10.0)) * close;
  float lane = floor(across + 0.5);
  float runner = pow(fract(depth * 0.09 + hash11(lane + 7.0) + t * (0.04 + 0.04 * hash11(lane))), 22.0) * step(0.7, hash11(lane + 3.0)) * close;
  runner *= 1.0 - smoothstep(0.03, 0.03 + pixelAcross * 1.5, abs(fract(across + 0.5) - 0.5));
  vec3 tone = mix(u_gridColor, u_glowColor, exp(-below * 9.0) * 0.6);
  vec3 plane = u_skyColor * 0.22 + u_glowColor * exp(-below * 11.0) * (0.12 + 0.3 * middle);
  plane += tone * lines * haze * (0.4 + 0.75 * wave * u_pulse) * u_intensity;
  plane += mix(u_gridColor, vec3(1.0), 0.55) * runner * haze * 0.9 * u_intensity;
  plane += u_gridColor * wave * haze * 0.045 * u_pulse * u_intensity;
  // Dimmer toward the viewer, where the text is written.
  plane *= 0.3 + 0.7 * smoothstep(0.0, u_horizon * 0.8, uv.y);

  vec3 color = above > 0.0 ? sky : plane;
  // The horizon itself: a thin line of light.
  color += mix(u_glowColor, vec3(1.0), 0.3) * exp(-abs(above) * 380.0) * (0.22 + 0.55 * middle) * (1.0 - skyline * step(0.0, above));
  gl_FragColor = vec4(color, 1.0);
}
