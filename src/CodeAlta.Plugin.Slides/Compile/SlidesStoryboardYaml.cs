using System.Globalization;
using System.Text;
using SharpYaml.Model;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>
/// Shared, NativeAOT-safe SharpYaml reader and writer for <c>storyboard.yaml</c> spatial Board coordinates.
/// Reads strictly the <c>positions</c> mapping (supporting flow or block YAML styles and quoted keys including
/// slide IDs like <c>version</c>) and rejects malformed YAML rather than silently discarding positions.
/// </summary>
internal static class SlidesStoryboardYaml
{
    internal const string FileName = "storyboard.yaml";

    internal static bool TryRead(string yamlText, out Dictionary<string, (int X, int Y)> positions, out string? error)
    {
        positions = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
        error = null;
        if (string.IsNullOrWhiteSpace(yamlText)) return true;

        try
        {
            using var reader = new StringReader(yamlText);
            var stream = YamlStream.Load(reader);
            if (stream.Count == 0 || stream[0].Contents is null)
                return true;

            if (stream.Count != 1 || stream[0].Contents is not YamlMapping root)
            {
                error = "storyboard.yaml root must be a single YAML mapping.";
                return false;
            }

            YamlElement? posNode = null;
            foreach (var entry in root)
            {
                if (entry.Key is YamlValue ks && string.Equals(ks.Value, "positions", StringComparison.Ordinal))
                {
                    posNode = entry.Value;
                    break;
                }
            }

            if (posNode is null) return true;
            if (posNode is not YamlMapping posMap)
            {
                error = "storyboard.yaml `positions` must be a YAML mapping of slideId -> { x, y }.";
                return false;
            }

            foreach (var entry in posMap)
            {
                if (entry.Key is not YamlValue keyScalar || string.IsNullOrWhiteSpace(keyScalar.Value))
                {
                    error = "storyboard.yaml contains an invalid slide ID key.";
                    return false;
                }
                if (entry.Value is not YamlMapping coords)
                {
                    error = $"storyboard.yaml position for `{keyScalar.Value}` must be a mapping with x and y.";
                    return false;
                }

                double? xVal = null;
                double? yVal = null;
                foreach (var cEntry in coords)
                {
                    if (cEntry.Key is not YamlValue cks || cEntry.Value is not YamlValue cvs) continue;
                    if (string.Equals(cks.Value, "x", StringComparison.OrdinalIgnoreCase)
                        && double.TryParse(cvs.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dx)
                        && double.IsFinite(dx))
                    {
                        xVal = dx;
                    }
                    else if (string.Equals(cks.Value, "y", StringComparison.OrdinalIgnoreCase)
                             && double.TryParse(cvs.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dy)
                             && double.IsFinite(dy))
                    {
                        yVal = dy;
                    }
                }

                if (xVal is null || yVal is null)
                {
                    error = $"storyboard.yaml position for `{keyScalar.Value}` is missing numeric x or y.";
                    return false;
                }

                positions[keyScalar.Value] = (
                    (int)Math.Clamp(Math.Round(xVal.Value), -100_000, 100_000),
                    (int)Math.Clamp(Math.Round(yVal.Value), -100_000, 100_000));
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Malformed storyboard.yaml: {ex.Message}";
            return false;
        }
    }

    internal static string Serialize(IReadOnlyDictionary<string, (int X, int Y)> positions)
    {
        var sb = new StringBuilder();
        sb.Append("version: 1\npositions:\n");
        foreach (var (id, (x, y)) in positions.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var quotedKey = "\"" + id.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
            sb.Append("  ").Append(quotedKey)
              .Append(": { x: ").Append(x.ToString(CultureInfo.InvariantCulture))
              .Append(", y: ").Append(y.ToString(CultureInfo.InvariantCulture)).Append(" }\n");
        }
        return sb.ToString();
    }
}
