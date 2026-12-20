// Circuit Trace: signals run along the traces of the board, a bright head with a tail that fades behind it, each
// trace at its own pace and only part of the time; the traces themselves keep a faint glow.
// The shader draws that light only, over the picture, which stays as sharp as it is.
// mask.png lies over backdrop.svg: A = the traces, R = the number of each trace, G and B = where a point lies along
// its trace (the cosine and the sine of its distance, one turn every 480 px of the picture).
// u_signalColor and u_traceColor are the colors of a signal and of the glow, u_signals how many traces carry a signal
// at a time (0..1), u_glow the strength of the glow.
uniform vec3 u_signalColor;
uniform vec3 u_traceColor;
uniform float u_signals;
uniform float u_glow;

// The picture is a vector image, which the host does not hand to the shader: this maps the window to it as "cover"
// does for a 16:9 picture.
vec2 pictureUv(vec2 uv) {
  float windowAspect = u_resolution.x / max(u_resolution.y, 1.0);
  float pictureAspect = 16.0 / 9.0;
  vec2 scale = windowAspect > pictureAspect ? vec2(1.0, pictureAspect / windowAspect) : vec2(windowAspect / pictureAspect, 1.0);
  return (uv - u_imagePosition) * scale + u_imagePosition;
}

void main() {
  vec2 uv = pictureUv(v_uv);
  vec4 mask = u_hasMask > 0.5 ? texture2D(u_mask, uv) : vec4(0.0, 0.5, 0.5, 0.0);
  float t = u_time * u_speed;
  float trace = mask.a;
  float number = mask.r;
  float along = atan(mask.b - 0.5, mask.g - 0.5 + 0.0001) / 6.2831853;

  // A signal: where the phase of the trace wraps, moving at the pace of the trace.
  float pace = 0.14 + 0.16 * fract(number * 7.31);
  float phase = fract(along - t * pace + number * 13.7);
  float tail = pow(phase, 7.0) * smoothstep(1.0, 0.97, phase);
  float head = pow(phase, 36.0) * smoothstep(1.0, 0.985, phase);
  // A trace carries signals for a while, then rests.
  float turn = 0.5 + 0.5 * sin(t * 0.23 + number * 41.0);
  float busy = smoothstep(1.0 - u_signals, 1.0 - u_signals + 0.2, turn);

  float steady = u_glow * (0.65 + 0.35 * sin(t * 0.6 + number * 20.0));
  vec3 light = u_signalColor * tail * busy * 1.5 + vec3(0.82, 1.0, 0.94) * head * busy * 0.9 + mix(u_traceColor, u_signalColor, 0.35) * steady;
  light *= trace * u_intensity;
  float cover = clamp(max(light.r, max(light.g, light.b)), 0.0, 1.0);
  gl_FragColor = vec4(min(light, vec3(cover)), cover);
}
