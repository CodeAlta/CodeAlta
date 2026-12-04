using System.Globalization;
using System.Net;
using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>
/// Compiles and validates <c>::: shader</c> animated WebGL background nodes (both built-in presets over a local
/// background image or procedural backdrop and optional custom GLSL fragment shaders), emitting audience-safe
/// self-contained HTML + WebGL runtime with deterministic <c>still=&lt;ms&gt;</c> export seeking and static fallback.
/// </summary>
public static class SlidesShaderRuntime
{
    /// <summary>Maximum allowed byte length of a custom inline GLSL fragment shader.</summary>
    public const int MaximumCustomGlslBytes = 16 * 1024;

    /// <summary>Built-in shader presets supported without writing custom GLSL.</summary>
    public static IReadOnlyList<string> BuiltInPresets { get; } = ["aurora", "ripple", "kenburns", "mesh", "waves", "custom"];

    /// <summary>Validates a custom fragment shader string for safe embedding.</summary>
    public static bool TryValidateCustomGlsl(string? glsl, out string? error)
    {
        if (string.IsNullOrWhiteSpace(glsl))
        {
            error = "Custom shader requires a GLSL fragment shader body containing `void main()`.";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(glsl) > MaximumCustomGlslBytes)
        {
            error = $"Custom shader exceeds the {MaximumCustomGlslBytes / 1024} KiB limit.";
            return false;
        }

        if (glsl.Contains('\0')
            || glsl.Contains("</script", StringComparison.OrdinalIgnoreCase)
            || glsl.Contains("<script", StringComparison.OrdinalIgnoreCase))
        {
            error = "Custom shader contains forbidden HTML script delimiters or NUL bytes.";
            return false;
        }

        if (!glsl.Contains("main", StringComparison.Ordinal))
        {
            error = "Custom fragment shader must define `void main()`.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Validates that a shader image/poster path is a safe local <c>assets/...</c> path.</summary>
    public static bool IsSafeShaderAssetPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var norm = path.Trim().Replace('\\', '/');
        if (norm.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith("//", StringComparison.Ordinal)
            || norm.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ArtifactPath.IsSafe(norm)
               && norm.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
               && SlidesHtmlBundler.IsAllowedImageExtension(Path.GetExtension(norm));
    }

    /// <summary>Emits the HTML markup for one full-bleed <c>::: shader</c> background layer inside a slide.</summary>
    public static void RenderShaderHtml(StringBuilder sb, SlideNodeAst node, string assetPrefix)
    {
        var meta = node.Shader ?? new ShaderMetadata("aurora", null, null, 0.6, 0.5, 1.0, 1500, null);
        var preset = BuiltInPresets.Contains(meta.Preset, StringComparer.OrdinalIgnoreCase)
            ? meta.Preset.ToLowerInvariant()
            : "aurora";
        var imageAttr = IsSafeShaderAssetPath(meta.Image) ? assetPrefix + meta.Image!.Trim().Replace('\\', '/') : null;
        var posterAttr = IsSafeShaderAssetPath(meta.Poster) ? assetPrefix + meta.Poster!.Trim().Replace('\\', '/') : imageAttr;
        var speed = Math.Clamp(meta.Speed, 0.0, 4.0);
        var intensity = Math.Clamp(meta.Intensity, 0.0, 2.0);
        var opacity = Math.Clamp(meta.Opacity, 0.05, 1.0);
        var stillMs = Math.Clamp(meta.StillMs, 0.0, 60_000.0);

        sb.Append("  <div class=\"slide-shader-bg\" data-alta-id=\"").Append(Enc(node.NodeId))
          .Append("\" data-layout-capture=\"island\" data-layout-capture-isolated=\"true\" data-shader-preset=\"").Append(Enc(preset))
          .Append("\" data-shader-speed=\"").Append(speed.ToString("0.###", CultureInfo.InvariantCulture))
          .Append("\" data-shader-intensity=\"").Append(intensity.ToString("0.###", CultureInfo.InvariantCulture))
          .Append("\" data-still-ms=\"").Append(stillMs.ToString("0.##", CultureInfo.InvariantCulture)).Append('"');

        if (!string.IsNullOrEmpty(imageAttr))
            sb.Append(" data-shader-image=\"").Append(Enc(imageAttr)).Append('"');
        if (!string.IsNullOrEmpty(posterAttr) && !string.Equals(posterAttr, imageAttr, StringComparison.Ordinal))
            sb.Append(" data-shader-poster=\"").Append(Enc(posterAttr)).Append('"');
        if (!string.IsNullOrWhiteSpace(meta.CustomFragmentGlsl) && TryValidateCustomGlsl(meta.CustomFragmentGlsl, out _))
        {
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(meta.CustomFragmentGlsl));
            sb.Append(" data-shader-glsl=\"").Append(b64).Append('"');
        }

        sb.Append(" style=\"opacity:").Append(opacity.ToString("0.###", CultureInfo.InvariantCulture)).Append(";\">\n");
        if (!string.IsNullOrEmpty(posterAttr))
        {
            sb.Append("    <img class=\"slide-shader-poster\" src=\"").Append(Enc(posterAttr)).Append("\" alt=\"\" aria-hidden=\"true\" />\n");
        }
        sb.Append("    <canvas class=\"slide-shader-canvas\" width=\"1920\" height=\"1080\" aria-hidden=\"true\"></canvas>\n");
        sb.Append("  </div>\n");
    }

    /// <summary>
    /// Returns the self-contained, zero-dependency WebGL1 shader runtime script embedded only in compiled documents
    /// that contain at least one <c>.slide-shader-bg</c> node.
    /// </summary>
    public static string BuildInlineRuntimeScript() => """
        <script>
        (() => {
          const nodes = Array.from(document.querySelectorAll('.slide-shader-bg'));
          if (!nodes.length) return;
          const VS = `
            attribute vec2 a_pos;
            varying vec2 v_uv;
            void main() {
              v_uv = a_pos * 0.5 + 0.5;
              gl_Position = vec4(a_pos, 0.0, 1.0);
            }
          `;
          const HEADER = `
            precision mediump float;
            varying vec2 v_uv;
            uniform float u_time;
            uniform vec2 u_resolution;
            uniform sampler2D u_image;
            uniform float u_hasImage;
            uniform float u_speed;
            uniform float u_intensity;
            uniform vec3 u_colorA;
            uniform vec3 u_colorB;
            uniform vec3 u_accent;
            vec2 imgUv(vec2 uv) { return vec2(uv.x, 1.0 - uv.y); }
          `;
          const PRESETS = {
            aurora: HEADER + `
              void main() {
                float t = u_time * u_speed;
                vec2 uv = v_uv;
                float w1 = sin(uv.x * 3.8 + t * 0.9 + sin(uv.y * 2.5 - t * 0.5));
                float w2 = cos(uv.y * 4.4 - t * 0.7 + cos(uv.x * 3.1 + t * 0.4));
                float band = smoothstep(-0.6, 0.9, (w1 + w2) * 0.5);
                if (u_hasImage > 0.5) {
                  vec2 disp = vec2(w1, w2) * 0.012 * u_intensity;
                  vec3 col = texture2D(u_image, clamp(imgUv(uv) + disp, 0.001, 0.999)).rgb;
                  col = mix(col, col + u_accent * (0.28 * u_intensity), band * 0.65);
                  gl_FragColor = vec4(col, 1.0);
                } else {
                  vec3 base = mix(u_colorA, u_colorB, uv.y);
                  vec3 glow = mix(base, u_accent, band * 0.45 * u_intensity);
                  gl_FragColor = vec4(glow, 1.0);
                }
              }
            `,
            ripple: HEADER + `
              void main() {
                float t = u_time * u_speed;
                vec2 p = v_uv - vec2(0.5);
                float d = length(p);
                float wave = sin(d * 24.0 - t * 3.2) * exp(-d * 2.2);
                vec2 offset = normalize(p + vec2(0.0001)) * wave * 0.018 * u_intensity;
                if (u_hasImage > 0.5) {
                  vec3 col = texture2D(u_image, clamp(imgUv(v_uv) + offset, 0.001, 0.999)).rgb;
                  col += vec3(0.10, 0.14, 0.18) * max(0.0, wave) * u_intensity;
                  gl_FragColor = vec4(col, 1.0);
                } else {
                  vec3 col = mix(u_colorA, u_colorB, clamp(v_uv.y + wave * 0.25, 0.0, 1.0));
                  col = mix(col, u_accent, max(0.0, wave) * 0.6 * u_intensity);
                  gl_FragColor = vec4(col, 1.0);
                }
              }
            `,
            kenburns: HEADER + `
              void main() {
                float t = u_time * u_speed * 0.14;
                float zoom = 1.0 + (0.08 + 0.06 * sin(t)) * u_intensity;
                vec2 pan = vec2(sin(t * 0.8), cos(t * 0.6)) * 0.035 * u_intensity;
                vec2 uv = (v_uv - 0.5) / zoom + 0.5 + pan;
                float vig = smoothstep(0.95, 0.25, length(v_uv - 0.5));
                if (u_hasImage > 0.5) {
                  vec3 col = texture2D(u_image, clamp(imgUv(uv), 0.001, 0.999)).rgb;
                  col *= mix(0.78, 1.06, vig);
                  gl_FragColor = vec4(col, 1.0);
                } else {
                  vec3 col = mix(u_colorA, u_colorB, uv.y) * mix(0.85, 1.1, vig);
                  col += u_accent * (0.14 * vig * u_intensity);
                  gl_FragColor = vec4(col, 1.0);
                }
              }
            `,
            mesh: HEADER + `
              void main() {
                float t = u_time * u_speed;
                vec2 uv = v_uv;
                vec2 q = vec2(
                  sin(uv.x * 3.0 + t * 0.7) * cos(uv.y * 2.5 - t * 0.5),
                  cos(uv.x * 2.2 - t * 0.6) * sin(uv.y * 3.4 + t * 0.8)
                );
                if (u_hasImage > 0.5) {
                  vec3 col = texture2D(u_image, clamp(imgUv(uv + q * 0.015 * u_intensity), 0.001, 0.999)).rgb;
                  col = mix(col, mix(u_colorB, u_accent, 0.5 + 0.5 * q.x), 0.18 * u_intensity);
                  gl_FragColor = vec4(col, 1.0);
                } else {
                  float m1 = smoothstep(-0.8, 0.8, q.x);
                  float m2 = smoothstep(-0.8, 0.8, q.y);
                  vec3 col = mix(u_colorA, u_colorB, m1);
                  col = mix(col, u_accent, m2 * 0.42 * u_intensity);
                  gl_FragColor = vec4(col, 1.0);
                }
              }
            `,
            waves: HEADER + `
              void main() {
                float t = u_time * u_speed;
                vec2 uv = v_uv;
                float r1 = sin(uv.x * 5.0 + t * 1.1) * 0.08 * u_intensity;
                float r2 = sin(uv.x * 8.0 - t * 0.8 + 1.5) * 0.05 * u_intensity;
                float ribbon = smoothstep(0.06, 0.0, abs(uv.y - 0.52 - r1)) + smoothstep(0.05, 0.0, abs(uv.y - 0.36 - r2)) * 0.65;
                if (u_hasImage > 0.5) {
                  vec3 col = texture2D(u_image, clamp(imgUv(uv + vec2(0.0, r1 * 0.18)), 0.001, 0.999)).rgb;
                  col += u_accent * ribbon * 0.35 * u_intensity;
                  gl_FragColor = vec4(col, 1.0);
                } else {
                  vec3 col = mix(u_colorA, u_colorB, uv.y);
                  col = mix(col, u_accent, clamp(ribbon * 0.5, 0.0, 0.75));
                  gl_FragColor = vec4(col, 1.0);
                }
              }
            `
          };

          const parseCssRgb = (raw, fallback) => {
            if (!raw) return fallback;
            const s = raw.trim();
            if (s.startsWith('#')) {
              const h = s.slice(1);
              if (h.length === 3) return [parseInt(h[0]+h[0],16)/255, parseInt(h[1]+h[1],16)/255, parseInt(h[2]+h[2],16)/255];
              if (h.length >= 6) return [parseInt(h.slice(0,2),16)/255, parseInt(h.slice(2,4),16)/255, parseInt(h.slice(4,6),16)/255];
            }
            const m = s.match(/rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)/i);
            if (m) return [Number(m[1])/255, Number(m[2])/255, Number(m[3])/255];
            return fallback;
          };

          // A role of the slide can be any CSS color (a tone mixes it with color-mix, a design system may give oklch):
          // the browser computes it on a probe and a 1x1 canvas turns it into sRGB bytes.
          const resolveCssColor = (scope, varName, fallback) => {
            try {
              const probe = document.createElement('span');
              probe.style.cssText = 'position:absolute;width:0;height:0;visibility:hidden;color:var(' + varName + ')';
              scope.appendChild(probe);
              const computed = getComputedStyle(probe).color;
              probe.remove();
              const pixel = document.createElement('canvas');
              pixel.width = 1; pixel.height = 1;
              const ctx = pixel.getContext('2d');
              if (!ctx || !computed) return fallback;
              ctx.fillStyle = '#010203';
              ctx.fillStyle = computed;
              if (ctx.fillStyle === '#010203' && !/^rgb\(\s*1,\s*2,\s*3\s*\)$/.test(computed)) return parseCssRgb(computed, fallback);
              ctx.fillRect(0, 0, 1, 1);
              const d = ctx.getImageData(0, 0, 1, 1).data;
              return [d[0] / 255, d[1] / 255, d[2] / 255];
            } catch {
              return fallback;
            }
          };

          let frozen = false;
          let frozenOverrideMs = null;
          const reducedMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
          const activeInstances = new Map();

          const disposeInstance = (host) => {
            const inst = activeInstances.get(host);
            if (!inst) return;
            activeInstances.delete(host);
            try {
              const lose = inst.gl.getExtension('WEBGL_lose_context');
              if (lose) lose.loseContext();
            } catch {}
          };

          const initInstance = (host, forceWebGl) => {
            if (activeInstances.has(host)) return activeInstances.get(host);
            const canvas = host.querySelector('.slide-shader-canvas');
            if (!canvas) return null;
            const poster = host.querySelector('.slide-shader-poster');
            if (reducedMotion && !forceWebGl && poster && poster.getAttribute('src')) {
              canvas.style.display = 'none';
              return null;
            }
            const gl = canvas.getContext('webgl', { alpha: false, antialias: true, preserveDrawingBuffer: true });
            if (!gl) { canvas.style.display = 'none'; return null; }
            canvas.style.display = '';
            const preset = (host.dataset.shaderPreset || 'aurora').toLowerCase();
            let fsSource = PRESETS[preset] || PRESETS.aurora;
            if (host.dataset.shaderGlsl && host.dataset.shaderAllowCustom !== 'false') {
              try {
                const decoded = atob(host.dataset.shaderGlsl);
                if (decoded.length <= 16384 && !/while\s*\(/i.test(decoded)) {
                  fsSource = decoded.includes('uniform float u_time') ? decoded : (HEADER + '\n' + decoded);
                }
              } catch {}
            }
            const compile = (type, src) => {
              const sh = gl.createShader(type);
              gl.shaderSource(sh, src);
              gl.compileShader(sh);
              if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) { gl.deleteShader(sh); return null; }
              return sh;
            };
            const vs = compile(gl.VERTEX_SHADER, VS);
            let fs = compile(gl.FRAGMENT_SHADER, fsSource);
            if (!fs && fsSource !== PRESETS.aurora) fs = compile(gl.FRAGMENT_SHADER, PRESETS.aurora);
            if (!vs || !fs) { canvas.style.display = 'none'; return null; }
            const prog = gl.createProgram();
            gl.attachShader(prog, vs);
            gl.attachShader(prog, fs);
            gl.linkProgram(prog);
            if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) { canvas.style.display = 'none'; return null; }
            gl.useProgram(prog);
            const buf = gl.createBuffer();
            gl.bindBuffer(gl.ARRAY_BUFFER, buf);
            gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1,-1, 1,-1, -1,1, -1,1, 1,-1, 1,1]), gl.STATIC_DRAW);
            const locPos = gl.getAttribLocation(prog, 'a_pos');
            gl.enableVertexAttribArray(locPos);
            gl.vertexAttribPointer(locPos, 2, gl.FLOAT, false, 0, 0);

            const tex = gl.createTexture();
            gl.bindTexture(gl.TEXTURE_2D, tex);
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 1, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, new Uint8Array([15, 23, 42, 255]));
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);

            const colorScope = host.closest('.slide-root') || document.body;
            const inst = {
              host, canvas, gl, prog, tex,
              hasImage: 0,
              speed: Number(host.dataset.shaderSpeed) || 0.6,
              intensity: Number(host.dataset.shaderIntensity) || 0.5,
              stillMs: Number(host.dataset.stillMs) || 1500,
              colorA: resolveCssColor(colorScope, '--slide-surface', [0.06, 0.09, 0.16]),
              colorB: resolveCssColor(colorScope, '--slide-surface-alt', [0.12, 0.16, 0.24]),
              accent: resolveCssColor(colorScope, '--slide-accent', [0.22, 0.74, 0.97]),
              uTime: gl.getUniformLocation(prog, 'u_time'),
              uRes: gl.getUniformLocation(prog, 'u_resolution'),
              uImg: gl.getUniformLocation(prog, 'u_image'),
              uHasImg: gl.getUniformLocation(prog, 'u_hasImage'),
              uSpeed: gl.getUniformLocation(prog, 'u_speed'),
              uIntensity: gl.getUniformLocation(prog, 'u_intensity'),
              uColorA: gl.getUniformLocation(prog, 'u_colorA'),
              uColorB: gl.getUniformLocation(prog, 'u_colorB'),
              uAccent: gl.getUniformLocation(prog, 'u_accent'),
              textureReady: Promise.resolve(),
            };

            const draw = (tSec) => {
              gl.viewport(0, 0, canvas.width, canvas.height);
              gl.useProgram(prog);
              gl.activeTexture(gl.TEXTURE0);
              gl.bindTexture(gl.TEXTURE_2D, tex);
              if (inst.uImg) gl.uniform1i(inst.uImg, 0);
              if (inst.uTime) gl.uniform1f(inst.uTime, tSec);
              if (inst.uRes) gl.uniform2f(inst.uRes, canvas.width, canvas.height);
              if (inst.uHasImg) gl.uniform1f(inst.uHasImg, inst.hasImage);
              if (inst.uSpeed) gl.uniform1f(inst.uSpeed, inst.speed);
              if (inst.uIntensity) gl.uniform1f(inst.uIntensity, inst.intensity);
              if (inst.uColorA) gl.uniform3fv(inst.uColorA, inst.colorA);
              if (inst.uColorB) gl.uniform3fv(inst.uColorB, inst.colorB);
              if (inst.uAccent) gl.uniform3fv(inst.uAccent, inst.accent);
              gl.drawArrays(gl.TRIANGLES, 0, 6);
            };
            inst.draw = draw;

            const imgSrc = host.dataset.shaderImage || host.dataset.shaderPoster || poster?.getAttribute('src');
            if (imgSrc) {
              inst.textureReady = new Promise((resolve) => {
                const img = new Image();
                if (!imgSrc.startsWith('data:')) img.crossOrigin = 'anonymous';
                const done = () => resolve();
                img.onload = () => {
                  try {
                    gl.bindTexture(gl.TEXTURE_2D, tex);
                    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, img);
                    inst.hasImage = 1;
                    draw((frozen ? (frozenOverrideMs ?? inst.stillMs) : inst.stillMs) / 1000);
                  } catch {}
                  done();
                };
                img.onerror = done;
                img.src = imgSrc;
                setTimeout(done, 4000);
              });
            }

            activeInstances.set(host, inst);
            return inst;
          };

          const isHostActive = (host) => {
            const slideWrap = host.closest('.deck-slide');
            return !slideWrap || slideWrap.getAttribute('data-active') !== 'false';
          };

          const syncActiveShaders = () => {
            if (frozen) return;
            for (const host of nodes) {
              if (isHostActive(host)) {
                const inst = initInstance(host, false);
                if (inst) inst.draw((reducedMotion ? inst.stillMs : 0) / 1000);
              } else {
                disposeInstance(host);
              }
            }
          };

          const isPaused = () => frozen || reducedMotion || document.documentElement.dataset.motionPaused === 'true' || document.visibilityState === 'hidden';
          const renderActive = (nowMs) => {
            for (const inst of activeInstances.values()) {
              if (!frozen && !isHostActive(inst.host)) continue;
              const t = frozen ? (frozenOverrideMs ?? inst.stillMs) / 1000 : (reducedMotion ? inst.stillMs / 1000 : nowMs / 1000);
              inst.draw(t);
            }
          };

          // Freeze every shader across all slides at its deterministic still time (or explicit override) and keep frozen until resumed.
          window.__codealtaFreezeShadersAsync = async (globalStillMs) => {
            frozen = true;
            frozenOverrideMs = typeof globalStillMs === 'number' && Number.isFinite(globalStillMs) ? globalStillMs : null;
            for (const host of nodes) {
              const inst = initInstance(host, true);
              if (!inst) continue;
              await inst.textureReady;
              const targetMs = frozenOverrideMs !== null ? frozenOverrideMs : inst.stillMs;
              inst.draw(targetMs / 1000);
              // Bake deterministic WebGL frame into poster <img> so PDF/@media print renders exact shader output without exceeding WebGL context limits.
              try {
                const dataUrl = inst.canvas.toDataURL('image/png');
                let poster = host.querySelector('.slide-shader-poster');
                if (!poster) {
                  poster = document.createElement('img');
                  poster.className = 'slide-shader-poster';
                  poster.alt = '';
                  poster.setAttribute('aria-hidden', 'true');
                  host.insertBefore(poster, inst.canvas);
                }
                poster.setAttribute('src', dataUrl);
              } catch {}
              // Release context on multi-slide decks after baking so 50+ shader slides never hit the browser WebGL context cap!
              if (nodes.length > 4 && !isHostActive(host)) disposeInstance(host);
            }
            return true;
          };

          window.__codealtaResumeShaders = () => {
            frozen = false;
            frozenOverrideMs = null;
            syncActiveShaders();
          };

          window.__codealtaSeekShaders = (stillMs) => {
            void window.__codealtaFreezeShadersAsync(stillMs);
          };

          document.addEventListener('codealta:slide-changed', syncActiveShaders);
          window.addEventListener('beforeprint', () => { void window.__codealtaFreezeShadersAsync(null); });

          const start = performance.now();
          syncActiveShaders();
          if (!reducedMotion) {
            const tick = (now) => {
              if (!isPaused()) renderActive(now - start);
              requestAnimationFrame(tick);
            };
            requestAnimationFrame(tick);
          }
        })();
        </script>
        """;

    private static string Enc(string value) => WebUtility.HtmlEncode(value);
}
