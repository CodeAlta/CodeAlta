using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CodeAlta.Catalog.Scenes;

/// <summary>
/// Strictly parses and rebuilds static SVG scene assets using an explicit element and attribute allowlist
/// (modeled on <c>PluginIcons.Sanitize</c>). Never relies on regex blacklists: forbidden elements such as
/// <c>&lt;script&gt;</c>, <c>&lt;style&gt;</c>, <c>&lt;foreignObject&gt;</c>, <c>&lt;image&gt;</c>,
/// <c>&lt;use&gt;</c>, and SMIL <c>&lt;animate*&gt;</c>, DTDs, entities, event handlers, and external URLs
/// cause rejection so only clean static vector markup is ever served.
/// </summary>
public static class SceneSvgSanitizer
{
    /// <summary>Maximum allowed SVG file size in bytes (512 KiB).</summary>
    public const int MaximumSvgBytes = 512 * 1024;

    /// <summary>Maximum allowed XML element count inside a scene SVG.</summary>
    public const int MaximumElements = 2_048;

    private static readonly XNamespace SvgNs = "http://www.w3.org/2000/svg";

    private static readonly FrozenSet<string> AllowedElements = FrozenSet.Create(
        StringComparer.Ordinal,
        "svg", "defs", "linearGradient", "radialGradient", "stop",
        "g", "path", "rect", "circle", "ellipse", "polygon", "polyline", "line",
        "clipPath", "mask", "title", "desc");

    private static readonly FrozenSet<string> AllowedAttributes = FrozenSet.Create(
        StringComparer.Ordinal,
        "id", "viewBox", "width", "height", "preserveAspectRatio",
        "x", "y", "x1", "y1", "x2", "y2", "cx", "cy", "r", "rx", "ry", "fx", "fy",
        "d", "points", "transform",
        "fill", "fill-opacity", "fill-rule", "clip-rule", "clip-path", "mask",
        "stroke", "stroke-width", "stroke-opacity", "stroke-linecap", "stroke-linejoin",
        "stroke-dasharray", "stroke-dashoffset", "stroke-miterlimit",
        "opacity", "color", "stop-color", "stop-opacity", "offset",
        "gradientUnits", "gradientTransform", "spreadMethod",
        "maskUnits", "maskContentUnits", "clipPathUnits",
        "vector-effect", "shape-rendering");

    /// <summary>
    /// Validates and rebuilds a static SVG document from UTF-8 bytes.
    /// Rejects any document containing disallowed elements, disallowed attributes, DTDs, entities, or unsafe values.
    /// </summary>
    /// <param name="utf8Bytes">The raw SVG bytes.</param>
    /// <param name="sanitizedUtf8">The clean rebuilt UTF-8 SVG bytes when valid.</param>
    /// <param name="error">A concise diagnostic when rejected.</param>
    /// <returns><see langword="true"/> when the SVG conforms strictly to the static allowlist.</returns>
    public static bool TrySanitize(ReadOnlySpan<byte> utf8Bytes, out byte[]? sanitizedUtf8, out string? error)
    {
        sanitizedUtf8 = null;
        error = null;
        if (utf8Bytes.Length == 0)
        {
            error = "SVG file is empty.";
            return false;
        }

        if (utf8Bytes.Length > MaximumSvgBytes)
        {
            error = $"SVG exceeds the {MaximumSvgBytes / 1024} KiB limit.";
            return false;
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(utf8Bytes);
        }
        catch (DecoderFallbackException)
        {
            error = "SVG is not valid UTF-8.";
            return false;
        }

        if (text.Contains('\0'))
        {
            error = "SVG contains a NUL byte.";
            return false;
        }

        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = MaximumSvgBytes * 2L,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
            };
            using var reader = XmlReader.Create(new StringReader(text), settings);
            doc = XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            error = $"SVG XML is invalid or uses forbidden DTD/entities: {ex.Message}";
            return false;
        }

        if (doc.Root is not { } root || root.Name != SvgNs + "svg")
        {
            error = "SVG root element must be <svg xmlns=\"http://www.w3.org/2000/svg\">.";
            return false;
        }

        var count = 0;
        var clean = Rebuild(root, ref count, out error);
        if (clean is null) return false;

        if (clean.Attribute("viewBox") is null && !TryEnsureViewBox(clean))
        {
            error = "SVG root <svg> must specify a valid viewBox (or numeric width and height).";
            return false;
        }

        var output = clean.ToString(SaveOptions.DisableFormatting);
        sanitizedUtf8 = Encoding.UTF8.GetBytes(output);
        return true;
    }

    private static XElement? Rebuild(XElement source, ref int count, out string? error)
    {
        error = null;
        if (source.Name.Namespace != SvgNs || !AllowedElements.Contains(source.Name.LocalName))
        {
            error = $"SVG element <{source.Name.LocalName}> is not permitted in static scene SVGs.";
            return null;
        }

        if (++count > MaximumElements)
        {
            error = $"SVG exceeds the maximum of {MaximumElements} elements.";
            return null;
        }

        var clean = new XElement(source.Name);
        foreach (var attr in source.Attributes())
        {
            if (attr.IsNamespaceDeclaration)
            {
                if (attr.Name.LocalName == "xmlns" && attr.Value == SvgNs.NamespaceName)
                {
                    clean.Add(new XAttribute(attr.Name, attr.Value));
                }
                else
                {
                    error = $"SVG namespace declaration '{attr.Name.LocalName}' is not permitted.";
                    return null;
                }

                continue;
            }

            if (attr.Name.Namespace != XNamespace.None || !AllowedAttributes.Contains(attr.Name.LocalName))
            {
                error = $"SVG attribute '{attr.Name.LocalName}' on <{source.Name.LocalName}> is not permitted.";
                return null;
            }

            if (!IsSafeAttributeValue(attr.Value))
            {
                error = $"SVG attribute '{attr.Name.LocalName}' contains an unsafe value or external URL.";
                return null;
            }

            clean.Add(new XAttribute(attr.Name, attr.Value));
        }

        foreach (var node in source.Nodes())
        {
            switch (node)
            {
                case XElement child:
                {
                    var rebuilt = Rebuild(child, ref count, out error);
                    if (rebuilt is null) return null;
                    clean.Add(rebuilt);
                    break;
                }
                case XText text when source.Name.LocalName is "title" or "desc":
                    clean.Add(new XText(text.Value));
                    break;
                case XText text when string.IsNullOrWhiteSpace(text.Value):
                    break;
                case XText:
                    error = $"Unexpected text content inside <{source.Name.LocalName}>.";
                    return null;
            }
        }

        return clean;
    }

    private static bool IsSafeAttributeValue(string value)
    {
        if (value.Length > 16 * 1024 || value.Any(static ch => ch is '<' or '>' or '\0')) return false;
        var lower = value.ToLowerInvariant();
        if (lower.Contains("javascript:", StringComparison.Ordinal)
            || lower.Contains("vbscript:", StringComparison.Ordinal)
            || lower.Contains("data:", StringComparison.Ordinal)
            || lower.Contains("http://", StringComparison.Ordinal)
            || lower.Contains("https://", StringComparison.Ordinal)
            || lower.Contains("//", StringComparison.Ordinal)
            || lower.Contains("@import", StringComparison.Ordinal)
            || lower.Contains("expression(", StringComparison.Ordinal))
        {
            return false;
        }

        // Only internal fragment references url(#id) are allowed.
        var idx = 0;
        while ((idx = lower.IndexOf("url(", idx, StringComparison.Ordinal)) >= 0)
        {
            var close = lower.IndexOf(')', idx + 4);
            if (close < 0) return false;
            var inside = value[(idx + 4)..close].Trim().Trim('\'', '"').Trim();
            if (inside.Length < 2 || inside[0] != '#') return false;
            foreach (var ch in inside[1..])
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) return false;
            }

            idx = close + 1;
        }

        return true;
    }

    private static bool TryEnsureViewBox(XElement root)
    {
        var w = ParseDimension(root.Attribute("width")?.Value);
        var h = ParseDimension(root.Attribute("height")?.Value);
        if (w is not > 0 || h is not > 0) return false;
        root.SetAttributeValue("viewBox", string.Create(CultureInfo.InvariantCulture, $"0 0 {w.Value} {h.Value}"));
        return true;
    }

    private static double? ParseDimension(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.EndsWith("px", StringComparison.OrdinalIgnoreCase)) text = text[..^2].Trim();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) && number is > 0 and <= 16_384
            ? number
            : null;
    }
}
