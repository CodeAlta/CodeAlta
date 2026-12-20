// Orbital Horizon: the thin line of air along the edge of the planet glows and light travels along it, a shell of
// airglow floats above it, the first light of the sun swells, the stars shimmer and the cities below twinkle.
// The edge of the planet is a circle: u_limb is its center (x as 0..1 of the width, y in heights of the picture, from
// its bottom left) and its radius in heights. u_flare is where the sun rises, 0..1 of the picture.
uniform vec3 u_limb;
uniform vec2 u_flare;
uniform vec3 u_limbColor;
uniform vec3 u_flareColor;

float hash21(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
float noise(vec2 p) {
  vec2 i = floor(p), f = fract(p);
  vec2 u = f * f * (3.0 - 2.0 * f);
  return mix(mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x), mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x), u.y);
}

void main() {
  vec2 uv = sceneImageUv(v_uv);
  float aspect = u_imageResolution.y > 0.0 ? u_imageResolution.x / u_imageResolution.y : 16.0 / 9.0;
  vec2 p = vec2(uv.x * aspect, uv.y);
  float t = u_time * u_speed;
  vec3 picture = u_hasImage > 0.5 ? texture2D(u_image, uv).rgb : u_colorBg;
  float luma = dot(picture, vec3(0.2126, 0.7152, 0.0722));
  vec3 color = picture;

  // `height` is the distance above the edge of the planet (negative on the planet), `arc` runs along the edge.
  vec2 fromCenter = p - vec2(u_limb.x * aspect, u_limb.y);
  float height = length(fromCenter) - u_limb.z;
  float arc = atan(fromCenter.x, fromCenter.y);
  float space = smoothstep(0.004, 0.02, height);
  float ground = smoothstep(-0.004, -0.03, height);

  // The line of air: it breathes, and slow swells of light travel along it toward the sunrise.
  float swell = 0.5 + 0.5 * sin(arc * 46.0 - t * 0.55 + 2.0 * noise(vec2(arc * 9.0, t * 0.1)));
  float breath = 0.5 + 0.5 * sin(t * 0.4);
  float line = exp(-abs(height) * 420.0);
  float air = height > 0.0 ? exp(-height * 30.0) : exp(height * 85.0);
  color += u_limbColor * (line * (0.10 + 0.30 * swell) + air * (0.05 + 0.07 * breath + 0.06 * swell)) * u_intensity;
  // Airglow: a faint shell a little above the edge, uneven and slowly moving.
  float shell = exp(-pow((height - 0.021) * 150.0, 2.0)) * (0.35 + 0.65 * noise(vec2(arc * 60.0 + t * 0.06, t * 0.05)));
  color += mix(u_limbColor, vec3(0.45, 1.0, 0.75), 0.45) * shell * 0.075 * u_intensity;

  // First light: the bloom swells and gathers itself again, and a thin streak of it runs along the edge.
  vec2 toFlare = p - vec2(u_flare.x * aspect, u_flare.y);
  float rise = 0.5 + 0.5 * sin(t * 0.33 - 0.6);
  float bloom = exp(-dot(toFlare, toFlare) * mix(520.0, 240.0, rise)) * (0.30 + 0.34 * rise);
  float streak = exp(-abs(height) * 260.0) * exp(-abs(toFlare.x) * mix(11.0, 6.0, rise)) * (0.25 + 0.35 * rise);
  color += u_flareColor * (bloom + streak) * u_intensity;
  // The air around it takes the color of the dawn.
  color += u_flareColor * air * exp(-abs(toFlare.x) * 4.0) * 0.10 * rise * u_intensity;

  // The stars of the painting shimmer, each at its own pace; more near the edge, where their light crosses the air.
  vec2 cell = floor(uv * vec2(220.0, 124.0));
  float pace = hash21(cell);
  float shimmer = sin(t * (1.1 + 3.4 * pace) + pace * 50.0) * (0.6 + 0.4 * sin(t * 0.37 + pace * 20.0));
  float star = smoothstep(0.10, 0.45, luma) * space * (1.0 - smoothstep(0.0, 0.05, bloom));
  color += picture * star * shimmer * (0.55 + 0.5 * exp(-height * 5.0)) * u_intensity;

  // The lights of the cities twinkle through the night air.
  float city = smoothstep(0.02, 0.12, picture.r - picture.b) * ground;
  color += picture * city * (0.5 + 0.5 * sin(t * (2.0 + 4.0 * pace) + pace * 31.0)) * 0.9 * u_intensity;

  gl_FragColor = vec4(color, 1.0);
}
