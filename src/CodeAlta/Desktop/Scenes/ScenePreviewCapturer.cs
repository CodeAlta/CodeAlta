using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Browser.Tools;
using CodeAlta.Catalog.Scenes;
using SkiaSharp;

namespace CodeAlta.Desktop.Scenes;

/// <summary>
/// Renders deterministic <c>preview.webp</c> thumbnails for session scenes. Uses sealed offline Chromium
/// (<see cref="PagePrinter.CaptureSealedSiteAsync"/>) with the exact WebGL1 scene shader contract and encodes
/// the captured PNG to WebP via SkiaSharp. For purely static raster scenes without shaders or SVGs, falls back
/// to direct SkiaSharp center-cropped WebP encoding if no Chromium browser is installed.
/// </summary>
internal sealed class ScenePreviewCapturer
{
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(25);

    /// <summary>Renders a scene thumbnail as WebP bytes.</summary>
    internal async Task<byte[]> CaptureWebpAsync(
        SceneCatalogEntry entry,
        double? timeSeconds,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        width = Math.Clamp(width, 160, 1280);
        height = Math.Clamp(height, 90, 720);

        var hasShader = entry.Descriptor.Shader is not null;
        var hasSvg = entry.Assets.TryGetValue(SceneAssetRole.Image, out var imgAsset)
            && imgAsset.ContentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase);
        var simpleRasterCover = !hasShader && !hasSvg && imgAsset is not null
            && string.IsNullOrWhiteSpace(entry.Descriptor.Fill)
            && (entry.Descriptor.Image is null
                || (string.Equals(entry.Descriptor.Image.Fit, "cover", StringComparison.Ordinal)
                    && entry.Descriptor.Image.Opacity >= 0.999
                    && entry.Descriptor.Image.Blur == 0));

        // Fast deterministic path ONLY for plain full-bleed cover raster images without fill/opacity/blur/SVG/shader.
        if (simpleRasterCover)
        {
            var raw = await ReadVerifiedAssetBytesAsync(imgAsset!, cancellationToken).ConfigureAwait(false);
            return EncodeRasterThumbnailWebp(raw, width, height, entry.Descriptor.Image?.Position ?? "50% 50%");
        }

        // Render via sealed offline loopback Chromium with our scene renderer harness.
        var stillTime = timeSeconds ?? entry.Descriptor.Shader?.StillTime ?? 2.0;
        var files = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.OrdinalIgnoreCase);

        string? imageUrl = null;
        if (entry.Assets.TryGetValue(SceneAssetRole.Image, out var imageInfo))
        {
            var raw = await ReadVerifiedAssetBytesAsync(imageInfo, cancellationToken).ConfigureAwait(false);
            if (imageInfo.ContentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase))
            {
                if (!SceneSvgSanitizer.TrySanitize(raw, out var clean, out var err) || clean is null)
                    throw new InvalidDataException($"SVG image failed sanitization: {err}");
                raw = clean;
            }

            imageUrl = "asset-image" + Path.GetExtension(imageInfo.RelativePath);
            files[imageUrl] = (raw, imageInfo.ContentType);
        }

        string? maskUrl = null;
        if (entry.Assets.TryGetValue(SceneAssetRole.Mask, out var maskInfo))
        {
            var raw = await ReadVerifiedAssetBytesAsync(maskInfo, cancellationToken).ConfigureAwait(false);
            maskUrl = "asset-mask" + Path.GetExtension(maskInfo.RelativePath);
            files[maskUrl] = (raw, maskInfo.ContentType);
        }

        string? customGlsl = null;
        if (entry.Descriptor.Shader is { IsCustom: true } && entry.Assets.TryGetValue(SceneAssetRole.Shader, out var shaderInfo))
        {
            var rawShader = await ReadVerifiedAssetBytesAsync(shaderInfo, cancellationToken).ConfigureAwait(false);
            customGlsl = Encoding.UTF8.GetString(rawShader);
        }

        var html = BuildCaptureHtml(entry.Descriptor, imageUrl, maskUrl, customGlsl, stillTime, width, height);
        files["index.html"] = (Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8");

        var pngBytes = await PagePrinter.CaptureSealedSiteAsync(
            (_, relPath, _) =>
            {
                var key = relPath.TrimStart('/');
                return files.TryGetValue(key, out var item)
                    ? new SealedSiteResponse(200, item.ContentType, item.Bytes)
                    : new SealedSiteResponse(404, "text/plain", Encoding.UTF8.GetBytes("Not found"));
            },
            "index.html",
            width,
            height,
            CaptureTimeout,
            cancellationToken).ConfigureAwait(false);

        return EncodePngToWebp(pngBytes, width, height);
    }

    private static async Task<byte[]> ReadVerifiedAssetBytesAsync(SceneAssetInfo asset, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(asset.FullPath, cancellationToken).ConfigureAwait(false);
        string actualSha;
        if (asset.ContentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase))
        {
            if (!SceneSvgSanitizer.TrySanitize(bytes, out var clean, out var err) || clean is null)
                throw new InvalidDataException($"SVG image failed sanitization: {err}");
            actualSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(clean));
        }
        else
        {
            actualSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        }

        if (!string.Equals(actualSha, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Scene asset '{asset.RelativePath}' changed on disk during capture.");
        return bytes;
    }

    private static byte[] EncodeRasterThumbnailWebp(byte[] rawBytes, int width, int height, string position)
    {
        using var src = SKBitmap.Decode(rawBytes) ?? throw new InvalidDataException("Could not decode raster image.");
        var (fx, fy) = ParsePositionFractions(position);
        var targetAspect = (float)width / height;
        var srcAspect = (float)src.Width / src.Height;

        float cropW = src.Width, cropH = src.Height;
        if (srcAspect > targetAspect) cropW = src.Height * targetAspect;
        else cropH = src.Width / targetAspect;

        var left = Math.Clamp((src.Width - cropW) * fx, 0, Math.Max(0, src.Width - cropW));
        var top = Math.Clamp((src.Height - cropH) * fy, 0, Math.Max(0, src.Height - cropH));

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Failed to create Skia surface.");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true };
        using var image = SKImage.FromBitmap(src);
        canvas.DrawImage(image, new SKRect(left, top, left + cropW, top + cropH), new SKRect(0, 0, width, height), SKSamplingOptions.Default, paint);

        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Webp, 85)
            ?? throw new InvalidOperationException("Failed to encode WebP thumbnail.");
        return encoded.ToArray();
    }

    private static byte[] EncodePngToWebp(byte[] pngBytes, int width, int height)
    {
        using var bmp = SKBitmap.Decode(pngBytes) ?? throw new InvalidDataException("Captured screenshot was not a valid PNG.");
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Failed to create Skia surface.");
        using var image = SKImage.FromBitmap(bmp);
        surface.Canvas.DrawImage(image, new SKRect(0, 0, bmp.Width, bmp.Height), new SKRect(0, 0, width, height), SKSamplingOptions.Default);
        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Webp, 85)
            ?? throw new InvalidOperationException("Failed to encode captured thumbnail as WebP.");
        return encoded.ToArray();
    }

    private static (float X, float Y) ParsePositionFractions(string position)
    {
        var parts = position.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (ParseAxis(parts.Length > 0 ? parts[0] : "50%", horizontal: true),
                ParseAxis(parts.Length > 1 ? parts[1] : "50%", horizontal: false));

        static float ParseAxis(string token, bool horizontal)
        {
            var lower = token.Trim().ToLowerInvariant();
            if (lower == "center") return 0.5f;
            if (horizontal && lower == "left" || !horizontal && lower == "top") return 0f;
            if (horizontal && lower == "right" || !horizontal && lower == "bottom") return 1f;
            if (lower.EndsWith('%') && float.TryParse(lower[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                return Math.Clamp(pct / 100f, 0f, 1f);
            return 0.5f;
        }
    }

    private static string BuildCaptureHtml(
        SceneDescriptor descriptor,
        string? imageUrl,
        string? maskUrl,
        string? customGlsl,
        double stillTime,
        int width,
        int height)
    {
        var isDark = !string.Equals(descriptor.Appearance.PreferredTheme, "light", StringComparison.Ordinal)
            && !string.Equals(descriptor.Appearance.Tone, "light", StringComparison.Ordinal);
        var bgCss = descriptor.Fill ?? (isDark ? "#1c2127" : "#f6f7f9");
        var isComposite = string.Equals(descriptor.Shader?.Mode, "composite", StringComparison.Ordinal);
        var imgFit = descriptor.Image?.Fit ?? "cover";
        var imgPos = descriptor.Image?.Position ?? "50% 50%";
        var (posX, posY) = ParsePositionFractions(imgPos);
        var imgOpacity = (descriptor.Image?.Opacity ?? 1.0).ToString("0.###", CultureInfo.InvariantCulture);
        var imgBlur = descriptor.Image?.Blur ?? 0;
        var blurCss = imgBlur > 0 ? $"filter:blur({imgBlur}px);transform:scale(1.06);" : "";
        var imgTag = imageUrl is null || isComposite
            ? ""
            : string.Equals(imgFit, "tile", StringComparison.Ordinal)
                ? $"<div id=\"bg-tile\" style=\"position:absolute;inset:0;background-image:url('{WebUtility.HtmlEncode(imageUrl)}');background-repeat:repeat;background-position:{WebUtility.HtmlEncode(imgPos)};opacity:{imgOpacity};{blurCss}\"></div>"
                : $"<img id=\"bg-img\" src=\"{WebUtility.HtmlEncode(imageUrl)}\" style=\"position:absolute;inset:0;width:100%;height:100%;object-fit:{WebUtility.HtmlEncode(imgFit)};object-position:{WebUtility.HtmlEncode(imgPos)};opacity:{imgOpacity};{blurCss}\" />";

        var customUniformDecls = new StringBuilder();
        var customUniformPayload = new List<object>();
        if (descriptor.Shader?.Uniforms is { Count: > 0 } uniforms)
        {
            foreach (var (name, val) in uniforms)
            {
                var uName = name.StartsWith("u_", StringComparison.Ordinal) ? name : "u_" + name;
                // Only prepend a uniform declaration when the custom shader body did not already declare it.
                var alreadyDeclared = customGlsl is not null
                    && Regex.IsMatch(customGlsl, $@"\buniform\s+\w+\s+{Regex.Escape(uName)}\b", RegexOptions.CultureInvariant);
                switch (val.Kind)
                {
                    case "float" when val.Numbers is { Length: >= 1 }:
                        if (!alreadyDeclared) customUniformDecls.Append($"uniform float {uName}; ");
                        customUniformPayload.Add(new { name = uName, kind = "float", values = new[] { val.Numbers[0] } });
                        break;
                    case "vec2" when val.Numbers is { Length: >= 2 }:
                        if (!alreadyDeclared) customUniformDecls.Append($"uniform vec2 {uName}; ");
                        customUniformPayload.Add(new { name = uName, kind = "vec2", values = new[] { val.Numbers[0], val.Numbers[1] } });
                        break;
                    case "vec3" when val.Numbers is { Length: >= 3 }:
                        if (!alreadyDeclared) customUniformDecls.Append($"uniform vec3 {uName}; ");
                        customUniformPayload.Add(new { name = uName, kind = "vec3", values = new[] { val.Numbers[0], val.Numbers[1], val.Numbers[2] } });
                        break;
                    case "color" when val.Color is { Length: 7 } hex:
                        if (!alreadyDeclared) customUniformDecls.Append($"uniform vec3 {uName}; ");
                        var r = Convert.ToInt32(hex.Substring(1, 2), 16) / 255.0;
                        var g = Convert.ToInt32(hex.Substring(3, 2), 16) / 255.0;
                        var b = Convert.ToInt32(hex.Substring(5, 2), 16) / 255.0;
                        customUniformPayload.Add(new { name = uName, kind = "vec3", values = new[] { r, g, b } });
                        break;
                }
            }
        }

        var fitIndex = imgFit switch { "contain" => 1.0, "fill" => 2.0, "tile" => 3.0, _ => 0.0 };
        var shaderConfig = descriptor.Shader is null ? "null" : JsonSerializer.Serialize(new
        {
            preset = descriptor.Shader.Preset,
            mode = descriptor.Shader.Mode,
            blendMode = descriptor.Shader.BlendMode,
            speed = descriptor.Shader.Speed,
            intensity = descriptor.Shader.Intensity,
            opacity = descriptor.Shader.Opacity,
            stillTime,
            imageUrl,
            maskUrl,
            customGlsl,
            customUniformDecls = customUniformDecls.ToString(),
            customUniforms = customUniformPayload,
            imagePosX = posX,
            imagePosY = posY,
            imageFit = fitIndex,
            isDark,
            bgColor = isDark ? new[] { 0.11, 0.13, 0.15 } : new[] { 0.96, 0.97, 0.98 },
            panelColor = isDark ? new[] { 0.15, 0.16, 0.19 } : new[] { 1.0, 1.0, 1.0 },
            accentColor = isDark ? new[] { 0.30, 0.56, 0.94 } : new[] { 0.18, 0.45, 0.82 },
            textColor = isDark ? new[] { 0.96, 0.97, 0.98 } : new[] { 0.11, 0.13, 0.15 },
        });

        var blendCss = WebUtility.HtmlEncode(descriptor.Shader?.BlendMode ?? "normal");
        var shaderOpacity = (descriptor.Shader?.Opacity ?? 1.0).ToString("0.###", CultureInfo.InvariantCulture);

        return $$"""
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8" />
        <style>
          html, body { margin: 0; padding: 0; width: {{width}}px; height: {{height}}px; overflow: hidden; background: {{WebUtility.HtmlEncode(bgCss)}}; }
          #stage { position: relative; width: {{width}}px; height: {{height}}px; overflow: hidden; }
          #gl { position: absolute; inset: 0; width: 100%; height: 100%; mix-blend-mode: {{blendCss}}; opacity: {{shaderOpacity}}; }
        </style>
        </head>
        <body>
        <div id="stage">{{imgTag}}<canvas id="gl" width="{{width}}" height="{{height}}"></canvas></div>
        <script>
        (async () => {
          const fail = (msg) => { window.__sceneError = String(msg); };
          const cfg = {{shaderConfig}};
          const waitImg = (src) => new Promise((resolve, reject) => {
            if (!src) return resolve(null);
            const im = new Image();
            im.onload = () => resolve(im);
            im.onerror = () => reject(new Error('Failed to decode scene image: ' + src));
            im.src = src;
          });
          const domImg = document.getElementById('bg-img');
          if (domImg && !domImg.complete) {
            await new Promise((res, rej) => { domImg.onload = res; domImg.onerror = () => rej(new Error('Backdrop image failed to load')); }).catch(fail);
            if (window.__sceneError) return;
          }
          if (!cfg) { window.__sceneReady = true; return; }
          const canvas = document.getElementById('gl');
          const gl = canvas.getContext('webgl', { alpha: cfg.mode === 'overlay', premultipliedAlpha: true, preserveDrawingBuffer: true });
          if (!gl) { fail('WebGL context unavailable'); return; }
          const VS = 'attribute vec2 a_pos; varying vec2 v_uv; void main(){ v_uv = a_pos * 0.5 + 0.5; gl_Position = vec4(a_pos, 0.0, 1.0); }';
          const HEADER = `precision mediump float; varying vec2 v_uv;
            uniform float u_time; uniform vec2 u_resolution; uniform float u_dpr; uniform float u_speed; uniform float u_intensity;
            uniform vec3 u_colorBg; uniform vec3 u_colorPanel; uniform vec3 u_colorAccent; uniform vec3 u_colorText; uniform float u_isDark;
            uniform sampler2D u_image; uniform float u_hasImage; uniform vec2 u_imageResolution; uniform vec2 u_imagePosition; uniform float u_imageFit;
            uniform sampler2D u_mask; uniform float u_hasMask; uniform float u_isOverlay;
            ${cfg.customUniformDecls || ''}
            vec2 sceneImageUv(vec2 uv){
              if (u_hasImage < 0.5 || u_imageResolution.x <= 0.0 || u_imageResolution.y <= 0.0) return uv;
              if (u_imageFit > 2.5) return fract(uv * (u_resolution / u_imageResolution));
              if (u_imageFit > 1.5) return uv;
              float viewAspect = u_resolution.x / max(u_resolution.y, 1.0);
              float imgAspect = u_imageResolution.x / max(u_imageResolution.y, 1.0);
              vec2 scale = vec2(1.0);
              if (u_imageFit < 0.5) {
                if (viewAspect > imgAspect) scale.y = imgAspect / viewAspect;
                else scale.x = viewAspect / imgAspect;
              } else {
                if (viewAspect > imgAspect) scale.x = viewAspect / imgAspect;
                else scale.y = imgAspect / viewAspect;
              }
              vec2 anchor = vec2(u_imagePosition.x, 1.0 - u_imagePosition.y);
              return (uv - anchor) * scale + anchor;
            }`;
          const COMMON = `
            float hash11(float p) { p = fract(p * 0.1031); p *= p + 33.33; p *= p + p; return fract(p); }
            float hash21(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
            vec2 hash22(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973)); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.xx + p3.yz) * p3.zy); }
            float noise(vec2 p) { vec2 i = floor(p), f = fract(p); vec2 u = f * f * (3.0 - 2.0 * f); return mix(mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x), mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x), u.y); }
            float fbm(vec2 p) { float value = 0.0, amplitude = 0.5; for (int i = 0; i < 5; i++) { value += amplitude * noise(p); p = p * 2.03 + vec2(1.7, 9.2); amplitude *= 0.5; } return value; }
            float softDisc(vec2 p, float radius, float feather) { return 1.0 - smoothstep(radius - feather, radius + feather, length(p)); }
            vec3 sceneTint(float t) { return mix(u_colorAccent, mix(u_colorText, u_colorAccent, 0.4), t); }
            vec2 aspectUv(vec2 uv) { return vec2(uv.x * u_resolution.x / max(u_resolution.y, 1.0), uv.y); }
            bool scenePaintsImage() { return u_isOverlay < 0.5 && u_hasImage > 0.5 && u_imageFit < 1.5; }
            `;
          const PRESETS = {
            aurora: `void main() {
              vec2 uv = v_uv; float t = u_time * u_speed * 0.12; vec3 color = vec3(0.0); float alpha = 0.0;
              for (int i = 0; i < 3; i++) {
                float fi = float(i);
                float band = 0.58 + 0.16 * fi + 0.08 * sin(t * (1.1 + fi * 0.3) + uv.x * (2.4 + fi) + fbm(vec2(uv.x * 2.0 + t, fi)) * 2.0);
                float above = uv.y - band;
                float ribbon = exp(-pow(above * (above < 0.0 ? 13.0 + fi * 3.0 : 5.5 + fi * 1.5), 2.0));
                float curtain = fbm(vec2(uv.x * 5.0 - t * 2.0 + fi * 7.0, uv.y * 2.0 + t * 0.5));
                float rays = 0.74 + 0.26 * noise(vec2(uv.x * (48.0 + fi * 13.0) + t * 3.0 + fi * 19.0, uv.y * 1.5 - t));
                float strength = ribbon * (0.45 + 0.75 * curtain) * rays * smoothstep(0.1, 0.5, uv.y);
                vec3 tint = mix(u_colorAccent, vec3(0.35, 0.95, 0.7), 0.45 + 0.4 * sin(fi * 2.1 + t));
                tint = mix(tint, vec3(0.75, 0.4, 0.95), 0.25 * fi);
                tint = mix(tint, vec3(0.62, 0.38, 0.98), smoothstep(0.0, 0.2, above) * 0.4);
                color += tint * strength; alpha += strength;
              }
              alpha = clamp(alpha * u_intensity * 0.9, 0.0, 1.0); color *= u_intensity * 0.9;
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(uv)); gl_FragColor = vec4(picture.rgb * (1.0 - alpha) + color, 1.0); }
              else gl_FragColor = vec4(color, alpha);
            }`,
            rain: `float streaks(vec2 uv, float scale, float speed, float t, float seed) {
              vec2 p = vec2(uv.x * scale + uv.y * 0.35, uv.y * scale * 0.18 + t * speed); vec2 cell = floor(p); vec2 f = fract(p);
              float drop = hash21(cell + seed); float x = abs(f.x - 0.5 - (drop - 0.5) * 0.6); float head = smoothstep(0.55, 1.0, f.y);
              return (1.0 - smoothstep(0.0, 0.05 + drop * 0.04, x)) * head * step(0.35, drop);
            }
            void main() {
              vec2 uv = aspectUv(v_uv); float t = u_time * u_speed;
              float rain = (streaks(uv, 40.0, 1.6, t, 1.0) * 0.55 + streaks(uv, 26.0, 1.1, t, 7.0) * 0.4 + streaks(uv, 60.0, 2.3, t, 13.0) * 0.3) * u_intensity;
              float mist = fbm(vec2(uv.x * 3.0 + t * 0.15, uv.y * 3.0 - t * 0.08)) * 0.12 * u_intensity * (1.0 - v_uv.y);
              vec3 tint = mix(u_colorText, vec3(1.0), 0.5);
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(v_uv + vec2(0.0, rain * 0.006))); gl_FragColor = vec4(picture.rgb + tint * rain * 0.35 + u_colorPanel * mist, 1.0); }
              else gl_FragColor = vec4(tint * rain * 0.45 + u_colorPanel * mist, clamp(rain * 0.45 + mist, 0.0, 1.0));
            }`,
            embers: `void main() {
              vec2 uv = aspectUv(v_uv); float t = u_time * u_speed; vec3 color = vec3(0.0); float alpha = 0.0;
              for (int layer = 0; layer < 3; layer++) {
                float fl = float(layer); float scale = 14.0 + fl * 9.0;
                vec2 p = vec2(uv.x * scale, (uv.y + t * (0.09 + fl * 0.05)) * scale); vec2 r = hash22(floor(p) + fl * 31.0);
                vec2 center = vec2(r.x + sin(t * (0.8 + r.y) + r.x * 6.28) * 0.25, r.y);
                float spark = softDisc(vec2(length(fract(p) - center), 0.0), 0.05 + r.x * 0.05, 0.05) * (0.5 + 0.5 * sin(t * (1.5 + r.x * 2.0) + r.y * 6.28)) * step(0.45, r.y);
                float sourceY = u_hasMask > 0.5 ? texture2D(u_mask, sceneImageUv(vec2(v_uv.x, 0.15 + 0.1 * r.x))).r : 1.0;
                spark *= mix(0.35, 1.0, sourceY) * smoothstep(1.05, 0.2, v_uv.y);
                color += mix(vec3(1.0, 0.55, 0.15), vec3(1.0, 0.85, 0.45), r.x) * spark; alpha += spark;
              }
              float shimmer = fbm(vec2(uv.x * 6.0, uv.y * 4.0 - t * 0.6)) * 0.08 * smoothstep(0.7, 0.0, v_uv.y);
              float glow = u_hasMask > 0.5 ? texture2D(u_mask, sceneImageUv(v_uv)).r * (0.6 + 0.4 * sin(t * 2.2)) * 0.5 : 0.0;
              color = (color + vec3(1.0, 0.6, 0.25) * (shimmer + glow)) * u_intensity;
              alpha = clamp((alpha + shimmer + glow) * u_intensity, 0.0, 1.0);
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(v_uv + vec2(sin(v_uv.y * 40.0 + t * 3.0) * 0.0015 * shimmer, 0.0))); gl_FragColor = vec4(picture.rgb + color, 1.0); }
              else gl_FragColor = vec4(color, alpha);
            }`,
            'glow-mask': `void main() {
              vec2 uv = v_uv; float t = u_time * u_speed; vec3 mask = u_hasMask > 0.5 ? texture2D(u_mask, sceneImageUv(uv)).rgb : vec3(0.0);
              float glow = mask.r * (0.55 + 0.45 * sin(t * 0.9)) + mask.g * (0.7 + 0.3 * noise(vec2(t * 6.0, uv.y * 20.0)) * (0.6 + 0.4 * sin(t * 13.0 + uv.x * 30.0))) + mask.b * fbm(vec2(uv.x * 4.0 + t * 0.3, uv.y * 4.0 - t * 0.2)) * 1.4;
              vec2 a = aspectUv(uv); float motes = 0.0;
              for (int i = 0; i < 2; i++) {
                float fi = float(i); vec2 p = vec2(a.x * (9.0 + fi * 5.0), (a.y + t * (0.03 + fi * 0.02)) * (9.0 + fi * 5.0)); vec2 r = hash22(floor(p) + fi * 17.0);
                vec2 center = r + vec2(sin(t * (0.5 + r.y) + r.x * 6.28), cos(t * (0.4 + r.x) + r.y * 6.28)) * 0.2;
                motes += softDisc(fract(p) - center, 0.035 + r.x * 0.03, 0.03) * (0.4 + 0.6 * sin(t * (1.0 + r.y * 2.0) + r.x * 6.28)) * step(0.6, r.y);
              }
              vec3 tint = mix(u_colorAccent, vec3(0.6, 0.95, 1.0), 0.35);
              vec3 color = (tint * glow + tint * motes * 0.6) * u_intensity; float alpha = clamp((glow + motes * 0.6) * u_intensity, 0.0, 1.0);
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(uv)); gl_FragColor = vec4(picture.rgb + color, 1.0); }
              else gl_FragColor = vec4(color, alpha);
            }`,
            caustics: `float caustic(vec2 p, float t) { vec2 q = p; float value = 0.0; for (int i = 0; i < 3; i++) { float fi = float(i) + 1.0; q += vec2(sin(q.y * 2.7 + t * 0.7 * fi), cos(q.x * 2.3 - t * 0.5 * fi)) * 0.35; value += abs(sin(q.x * 3.0 + q.y * 2.0 + t * fi * 0.3)); } return pow(1.0 - value / 3.0, 3.0); }
            void main() {
              vec2 uv = aspectUv(v_uv) * 3.0; float t = u_time * u_speed * 0.6;
              float light = caustic(uv, t) * (0.6 + 0.4 * caustic(uv * 1.7 + 3.1, -t * 0.8)) * u_intensity * (0.6 + 0.4 * v_uv.y);
              vec3 tint = mix(u_colorAccent, vec3(0.7, 0.95, 1.0), 0.5);
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(v_uv + vec2(sin(uv.y * 4.0 + t * 1.5), cos(uv.x * 4.0 - t * 1.2)) * 0.002 * u_intensity)); gl_FragColor = vec4(picture.rgb + tint * light * 0.5, 1.0); }
              else gl_FragColor = vec4(tint * light * 0.6, clamp(light * 0.6, 0.0, 1.0));
            }`,
            starfield: `float stars(vec2 uv, float scale, float t, float seed, float twinkle) {
              vec2 p = uv * scale; vec2 r = hash22(floor(p) + seed); float size = 0.02 + r.x * 0.03;
              return softDisc(vec2(length(fract(p) - r), 0.0), size, size * 1.5) * step(0.72, r.y) * (0.6 + 0.4 * sin(t * (0.6 + r.x * 1.8) * twinkle + r.y * 6.28));
            }
            void main() {
              vec2 uv = aspectUv(v_uv); float t = u_time * u_speed; float drift = t * 0.004;
              float field = stars(uv + vec2(drift, 0.0), 22.0, t, 1.0, 1.0) * 0.9 + stars(uv + vec2(drift * 2.0, 0.0), 40.0, t, 9.0, 1.4) * 0.6 + stars(uv + vec2(drift * 3.5, 0.0), 70.0, t, 23.0, 1.8) * 0.35;
              float dust = fbm(vec2(uv.x * 1.6 + t * 0.01, uv.y * 1.6)) * 0.25;
              vec3 color = (vec3(1.0, 0.98, 0.92) * field + mix(u_colorAccent, vec3(0.55, 0.35, 0.8), 0.5) * dust * 0.55) * u_intensity;
              float alpha = clamp((field + dust * 0.4) * u_intensity, 0.0, 1.0);
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(v_uv)); gl_FragColor = vec4(picture.rgb + color, 1.0); }
              else gl_FragColor = vec4(color, alpha);
            }`,
            waves: `void main() {
              vec2 uv = v_uv; float t = u_time * u_speed * 0.5; vec3 color = vec3(0.0); float alpha = 0.0;
              for (int i = 0; i < 4; i++) {
                float fi = float(i);
                float y = 0.18 + fi * 0.12 + 0.025 * sin(uv.x * (3.0 + fi) + t * (1.0 + fi * 0.3) + fi) + 0.015 * sin(uv.x * (7.0 + fi * 2.0) - t * (1.4 + fi * 0.2));
                float crest = smoothstep(0.012, 0.0, abs(uv.y - y)) * 0.8; float body = smoothstep(y, y - 0.12, uv.y) * 0.22 * (1.0 - fi * 0.15);
                color += mix(u_colorAccent, mix(u_colorPanel, vec3(1.0), 0.6), 0.25 + fi * 0.18) * (crest + body); alpha += crest + body;
              }
              color *= u_intensity; alpha = clamp(alpha * u_intensity, 0.0, 1.0);
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(uv + vec2(0.0, sin(uv.x * 9.0 + t * 2.0) * 0.002 * u_intensity * (1.0 - uv.y)))); gl_FragColor = vec4(picture.rgb * (1.0 - alpha * 0.5) + color * 0.8, 1.0); }
              else gl_FragColor = vec4(color, alpha);
            }`,
            petals: `void main() {
              vec2 uv = aspectUv(v_uv); float t = u_time * u_speed; vec3 color = vec3(0.0); float alpha = 0.0;
              for (int layer = 0; layer < 3; layer++) {
                float fl = float(layer); float scale = 6.0 + fl * 4.0;
                vec2 p = vec2(uv.x * scale + sin(t * 0.3 + fl) * 0.5, (uv.y - t * (0.06 + fl * 0.03)) * scale); vec2 r = hash22(floor(p) + fl * 11.0);
                vec2 d = fract(p) - (r * 0.8 + 0.1 + vec2(sin(t * (0.7 + r.x) + r.y * 6.28) * 0.18, 0.0));
                float a = t * (0.8 + r.y) + r.x * 6.28; vec2 rot = vec2(d.x * cos(a) - d.y * sin(a), d.x * sin(a) + d.y * cos(a));
                float petal = softDisc(rot * vec2(1.0, 1.9), 0.07 + r.x * 0.03, 0.025) * step(0.55, r.y) * (1.0 - fl * 0.25);
                color += mix(vec3(1.0, 0.78, 0.86), mix(u_colorAccent, vec3(1.0), 0.75), r.x * 0.5) * petal; alpha += petal;
              }
              color *= u_intensity; alpha = clamp(alpha * u_intensity, 0.0, 1.0);
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(v_uv)); gl_FragColor = vec4(picture.rgb * (1.0 - alpha) + color, 1.0); }
              else gl_FragColor = vec4(color, alpha);
            }`,
            mesh: `void main() {
              vec2 uv = aspectUv(v_uv); float t = u_time * u_speed * 0.08;
              vec2 warp = vec2(fbm(uv * 1.4 + t), fbm(uv * 1.4 - t + 5.2)); float field = fbm(uv * 1.1 + warp * 1.6 + t * 0.5); float silk = fbm(uv * 2.6 - warp * 0.8 - t);
              vec3 base = u_isDark > 0.5 ? mix(u_colorBg, u_colorPanel, 0.6) : mix(u_colorBg, vec3(1.0), 0.3);
              vec3 accent = mix(u_colorAccent, u_isDark > 0.5 ? vec3(0.45, 0.3, 0.75) : vec3(0.85, 0.75, 0.95), 0.4);
              vec3 second = mix(u_colorAccent.gbr, u_isDark > 0.5 ? vec3(0.1, 0.5, 0.58) : vec3(0.72, 0.9, 0.92), 0.55);
              float body = smoothstep(0.3, 0.8, field);
              vec3 color = mix(base, accent, body * (0.35 + 0.45 * u_intensity));
              color = mix(color, second, smoothstep(0.45, 0.9, warp.x) * (1.0 - body) * 0.32 * u_intensity);
              color = mix(color, mix(accent, vec3(u_isDark > 0.5 ? 0.1 : 0.95), 0.5), smoothstep(0.55, 0.95, silk) * 0.35 * u_intensity);
              color += (u_isDark > 0.5 ? 1.0 : -1.0) * mix(accent, vec3(1.0), 0.5) * smoothstep(0.05, 0.0, abs(fract(field * 4.0 + silk * 0.5) - 0.5)) * 0.05 * u_intensity;
              color = mix(u_colorBg, color, 0.75 + 0.25 * smoothstep(1.4, 0.4, length(v_uv - 0.5)));
              float cover = clamp(0.35 * u_intensity, 0.0, 1.0);
              if (scenePaintsImage()) gl_FragColor = vec4(mix(texture2D(u_image, sceneImageUv(v_uv)).rgb, color, cover), 1.0);
              else if (u_isOverlay > 0.5) gl_FragColor = vec4(color * cover, cover);
              else gl_FragColor = vec4(color, 1.0);
            }`,
            topographic: `void main() {
              vec2 uv = aspectUv(v_uv); float t = u_time * u_speed * 0.05;
              float height = fbm(uv * 2.2 + vec2(t, -t * 0.7)) + 0.25 * fbm(uv * 5.0 - t); float bands = fract(height * 10.0);
              float strength = clamp((smoothstep(0.04, 0.0, min(bands, 1.0 - bands)) * 0.9 * 0.55 + smoothstep(0.035, 0.0, min(fract(height * 2.0), 1.0 - fract(height * 2.0))) * 0.6) * u_intensity, 0.0, 1.0);
              vec3 base = u_isDark > 0.5 ? mix(u_colorBg, u_colorPanel, 0.5) : mix(u_colorBg, vec3(1.0), 0.25);
              vec3 ink = mix(u_colorText, u_colorAccent, 0.55);
              if (scenePaintsImage()) gl_FragColor = vec4(mix(texture2D(u_image, sceneImageUv(v_uv)).rgb, ink, strength * 0.5), 1.0);
              else if (u_isOverlay > 0.5) gl_FragColor = vec4(ink * strength * 0.5, strength * 0.5);
              else gl_FragColor = vec4(mix(base, ink, strength * (u_isDark > 0.5 ? 0.6 : 0.5)), 1.0);
            }`,
            'vignette-glow': `void main() {
              vec2 uv = v_uv; float t = u_time * u_speed * 0.4;
              vec2 center = vec2(0.5 + 0.08 * sin(t * 0.7), 0.42 + 0.05 * cos(t * 0.5));
              vec2 a = aspectUv(uv - center + 0.5) - aspectUv(vec2(0.5));
              float glow = exp(-dot(a, a) * (3.0 / (0.85 + 0.15 * sin(t * 1.3)))) * 0.55;
              float beam = pow(max(0.0, cos(atan(a.y, a.x) - t * 0.6)), 24.0) * smoothstep(0.0, 0.5, length(a)) * 0.35;
              float mask = u_hasMask > 0.5 ? texture2D(u_mask, sceneImageUv(uv)).r * (0.5 + 0.5 * sin(t * 2.0)) * 0.8 : 0.0;
              float light = clamp((glow + beam + mask) * u_intensity, 0.0, 1.0);
              vec3 tint = mix(u_colorAccent, vec3(1.0, 0.95, 0.85), 0.45);
              if (scenePaintsImage()) { vec4 picture = texture2D(u_image, sceneImageUv(uv)); gl_FragColor = vec4(picture.rgb + tint * light * 0.6, 1.0); }
              else gl_FragColor = vec4(tint * light, light);
            }`
          };
          const body = cfg.preset === 'custom' && cfg.customGlsl ? cfg.customGlsl : (COMMON + (PRESETS[cfg.preset] || PRESETS.aurora));
          const compile = (type, src) => { const s=gl.createShader(type); gl.shaderSource(s,src); gl.compileShader(s); return gl.getShaderParameter(s,gl.COMPILE_STATUS)?s:null; };
          const vs = compile(gl.VERTEX_SHADER, VS), fs = compile(gl.FRAGMENT_SHADER, HEADER + '\n' + body);
          if (!vs || !fs) { fail('Shader compile failed'); return; }
          const prog = gl.createProgram(); gl.attachShader(prog,vs); gl.attachShader(prog,fs); gl.linkProgram(prog);
          if (!gl.getProgramParameter(prog,gl.LINK_STATUS)) { fail('Shader link failed'); return; }
          gl.useProgram(prog);
          const buf = gl.createBuffer(); gl.bindBuffer(gl.ARRAY_BUFFER, buf);
          gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1,-1,1,-1,-1,1,-1,1,1,-1,1,1]), gl.STATIC_DRAW);
          const loc = gl.getAttribLocation(prog,'a_pos'); gl.enableVertexAttribArray(loc); gl.vertexAttribPointer(loc,2,gl.FLOAT,false,0,0);
          const uploadTex = (unit, im) => {
            gl.activeTexture(gl.TEXTURE0 + unit);
            const t = gl.createTexture(); gl.bindTexture(gl.TEXTURE_2D, t);
            gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, true);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
            if (im) gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, im);
            else gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 1, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, new Uint8Array([0,0,0,0]));
          };
          let im = null, mk = null;
          try { [im, mk] = await Promise.all([waitImg(cfg.imageUrl), waitImg(cfg.maskUrl)]); } catch (e) { fail(e); return; }
          uploadTex(0, im); uploadTex(1, mk);
          const u = (n) => gl.getUniformLocation(prog, n);
          gl.uniform1f(u('u_time'), cfg.stillTime);
          gl.uniform2f(u('u_resolution'), {{width}}, {{height}});
          gl.uniform1f(u('u_dpr'), 1.0);
          gl.uniform1f(u('u_speed'), cfg.speed);
          gl.uniform1f(u('u_intensity'), cfg.intensity);
          gl.uniform3fv(u('u_colorBg'), cfg.bgColor);
          gl.uniform3fv(u('u_colorPanel'), cfg.panelColor);
          gl.uniform3fv(u('u_colorAccent'), cfg.accentColor);
          gl.uniform3fv(u('u_colorText'), cfg.textColor);
          gl.uniform1f(u('u_isDark'), cfg.isDark ? 1.0 : 0.0);
          gl.uniform1i(u('u_image'), 0); gl.uniform1f(u('u_hasImage'), im ? 1.0 : 0.0);
          gl.uniform2f(u('u_imageResolution'), im ? im.naturalWidth : 0, im ? im.naturalHeight : 0);
          gl.uniform2f(u('u_imagePosition'), cfg.imagePosX, cfg.imagePosY); gl.uniform1f(u('u_imageFit'), cfg.imageFit);
          gl.uniform1i(u('u_mask'), 1); gl.uniform1f(u('u_hasMask'), mk ? 1.0 : 0.0);
          gl.uniform1f(u('u_isOverlay'), cfg.mode === 'overlay' ? 1.0 : 0.0);
          for (const cu of (cfg.customUniforms || [])) {
            const cloc = u(cu.name);
            if (!cloc) continue;
            if (cu.kind === 'float') gl.uniform1f(cloc, cu.values[0]);
            else if (cu.kind === 'vec2') gl.uniform2f(cloc, cu.values[0], cu.values[1]);
            else if (cu.kind === 'vec3') gl.uniform3f(cloc, cu.values[0], cu.values[1], cu.values[2]);
          }
          gl.viewport(0, 0, {{width}}, {{height}});
          gl.clearColor(0, 0, 0, 0); gl.clear(gl.COLOR_BUFFER_BIT);
          gl.drawArrays(gl.TRIANGLES, 0, 6);
          window.__sceneReady = true;
        })();
        </script>
        </body>
        </html>
        """;
    }
}
