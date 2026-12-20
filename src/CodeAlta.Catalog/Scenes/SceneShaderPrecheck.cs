using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CodeAlta.Catalog.Scenes;

/// <summary>
/// Deterministic, token-level static pre-checker for custom WebGL1 (GLSL ES 1.00) scene fragment shaders.
/// </summary>
/// <remarks>
/// This pre-checker is a lint and accident guard (paired with an identical TypeScript implementation and shared test
/// corpus), <b>not</b> a GPU security sandbox. Arbitrary custom shaders from non-built-in sources always require
/// explicit user approval pinned by SHA-256 in <see cref="SceneTrustStore"/>.
/// </remarks>
public static class SceneShaderPrecheck
{
    /// <summary>Maximum allowed byte length of a custom GLSL fragment shader (16 KiB).</summary>
    public const int MaximumShaderBytes = 16 * 1024;

    /// <summary>Maximum allowed line count of a custom GLSL fragment shader.</summary>
    public const int MaximumShaderLines = 400;

    /// <summary>Maximum static iteration bound permitted on a single <c>for</c> loop.</summary>
    public const int MaximumLoopIterations = 64;

    /// <summary>Maximum permitted loop nesting depth.</summary>
    public const int MaximumLoopDepth = 2;

    /// <summary>Reserved host-supplied uniform names that custom uniforms may never shadow.</summary>
    public static FrozenSet<string> ReservedHostUniforms { get; } = FrozenSet.Create(
        StringComparer.Ordinal,
        "u_time", "u_resolution", "u_dpr", "u_speed", "u_intensity",
        "u_colorBg", "u_colorPanel", "u_colorAccent", "u_colorText", "u_isDark",
        "u_image", "u_hasImage", "u_imageResolution", "u_imagePosition", "u_imageFit",
        "u_mask", "u_hasMask", "u_isOverlay");

    /// <summary>Checks whether <paramref name="name"/> is a valid custom uniform name (<c>u_&lt;ident&gt;</c>, non-reserved).</summary>
    public static bool IsValidCustomUniformName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length is < 3 or > 34) return false;
        if (!name.StartsWith("u_", StringComparison.Ordinal)) return false;
        if (!char.IsAsciiLetter(name[2])) return false;
        for (var i = 3; i < name.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(name[i]) && name[i] != '_') return false;
        }

        return !ReservedHostUniforms.Contains(name);
    }

    /// <summary>Computes the lowercase hex SHA-256 digest of a shader source string (UTF-8).</summary>
    public static string ComputeSha256(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
    }

    /// <summary>
    /// Validates a custom GLSL ES 1.00 fragment shader body against the scene contract.
    /// </summary>
    /// <param name="source">Raw GLSL source text (without the host preamble).</param>
    /// <param name="errors">List of validation errors when invalid.</param>
    /// <returns><see langword="true"/> when the shader passes all static pre-checks.</returns>
    public static bool TryValidate(string? source, out IReadOnlyList<string> errors)
    {
        var list = new List<string>();
        errors = list;

        if (string.IsNullOrWhiteSpace(source))
        {
            list.Add("Custom shader source is empty.");
            return false;
        }

        if (source[0] == '\uFEFF') source = source[1..];
        if (string.IsNullOrWhiteSpace(source))
        {
            list.Add("Custom shader source is empty.");
            return false;
        }

        if (source.Contains('\0'))
        {
            list.Add("Custom shader contains a NUL byte.");
            return false;
        }

        if (Encoding.UTF8.GetByteCount(source) > MaximumShaderBytes)
        {
            list.Add($"Custom shader exceeds the {MaximumShaderBytes / 1024} KiB limit.");
            return false;
        }

        var lineCount = 1;
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '\r')
            {
                lineCount++;
                if (i + 1 < source.Length && source[i + 1] == '\n') i++;
            }
            else if (source[i] == '\n')
            {
                lineCount++;
            }
        }

        if (lineCount > MaximumShaderLines)
        {
            list.Add($"Custom shader exceeds the {MaximumShaderLines}-line limit ({lineCount} lines).");
            return false;
        }

        if (source.Contains("<script", StringComparison.OrdinalIgnoreCase)
            || source.Contains("</script", StringComparison.OrdinalIgnoreCase))
        {
            list.Add("Custom shader contains forbidden HTML script delimiters.");
            return false;
        }

        // Strip comments before scanning preprocessor directives and tokens.
        var stripped = StripComments(source, list);
        if (list.Count > 0) return false;

        // Reject all preprocessor directives (#version, #extension, #define, #include, #pragma, #line, etc.).
        using (var reader = new StringReader(stripped))
        {
            var lineNo = 0;
            while (reader.ReadLine() is { } line)
            {
                lineNo++;
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith('#'))
                {
                    list.Add($"Preprocessor directives are not permitted in scene shaders (line {lineNo}).");
                    break;
                }
            }
        }

        var tokens = Tokenize(stripped);
        ValidateTokens(tokens, list);

        return list.Count == 0;
    }

    private static string StripComments(string source, List<string> errors)
    {
        var sb = new StringBuilder(source.Length);
        var i = 0;
        while (i < source.Length)
        {
            if (i + 1 < source.Length && source[i] == '/' && source[i + 1] == '/')
            {
                i += 2;
                while (i < source.Length && source[i] != '\n' && source[i] != '\r') i++;
                continue;
            }

            if (i + 1 < source.Length && source[i] == '/' && source[i + 1] == '*')
            {
                i += 2;
                var closed = false;
                while (i + 1 < source.Length)
                {
                    if (source[i] == '*' && source[i + 1] == '/')
                    {
                        i += 2;
                        closed = true;
                        break;
                    }

                    if (source[i] == '\r')
                    {
                        sb.Append('\n');
                        if (i + 1 < source.Length && source[i + 1] == '\n') i++;
                    }
                    else if (source[i] == '\n')
                    {
                        sb.Append('\n');
                    }

                    i++;
                }

                if (!closed)
                {
                    errors.Add("Unterminated block comment in shader.");
                    return string.Empty;
                }

                sb.Append(' ');
                continue;
            }

            sb.Append(source[i++]);
        }

        return sb.ToString();
    }

    private readonly record struct Token(string Text, bool IsWord);

    private static List<Token> Tokenize(string code)
    {
        var tokens = new List<Token>(256);
        var i = 0;
        while (i < code.Length)
        {
            var ch = code[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (char.IsAsciiLetter(ch) || ch == '_')
            {
                var start = i++;
                while (i < code.Length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] == '_')) i++;
                tokens.Add(new Token(code[start..i], true));
                continue;
            }

            if (char.IsAsciiDigit(ch))
            {
                var start = i++;
                while (i < code.Length && (char.IsAsciiLetterOrDigit(code[i]) || ch == '.' || code[i] == '.')) i++;
                tokens.Add(new Token(code[start..i], false));
                continue;
            }

            // Two-character operators
            if (i + 1 < code.Length)
            {
                var two = code.Substring(i, 2);
                if (two is "<=" or ">=" or "==" or "!=" or "++" or "--" or "+=" or "-=" or "&&" or "||")
                {
                    tokens.Add(new Token(two, false));
                    i += 2;
                    continue;
                }
            }

            tokens.Add(new Token(ch.ToString(), false));
            i++;
        }

        return tokens;
    }

    private static void ValidateTokens(List<Token> tokens, List<string> errors)
    {
        var hasMain = false;
        var writesFragColor = false;
        var braceDepth = 0;
        var loopFrames = new Stack<(bool IsBraced, int BraceDepth)>();

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Text == "{")
            {
                braceDepth++;
                continue;
            }

            if (tok.Text == "}")
            {
                braceDepth = Math.Max(0, braceDepth - 1);
                while (loopFrames.Count > 0 && loopFrames.Peek().IsBraced && braceDepth <= loopFrames.Peek().BraceDepth)
                {
                    loopFrames.Pop();
                }

                // A braced block serving as the body of one or more brace-less enclosing `for` loops completes them.
                while (loopFrames.Count > 0 && !loopFrames.Peek().IsBraced && braceDepth <= loopFrames.Peek().BraceDepth)
                {
                    loopFrames.Pop();
                }

                continue;
            }

            if (tok.Text == ";")
            {
                // A semicolon terminates any enclosing brace-less `for` loop body at the current brace depth.
                while (loopFrames.Count > 0 && !loopFrames.Peek().IsBraced && braceDepth == loopFrames.Peek().BraceDepth)
                {
                    loopFrames.Pop();
                }

                continue;
            }

            if (!tok.IsWord) continue;

            if (tok.Text is "while" or "do")
            {
                errors.Add($"'{tok.Text}' loops are not permitted in scene shaders; use a bounded constant 'for' loop.");
                return;
            }

            if (tok.Text == "void" && i + 3 < tokens.Count && tokens[i + 1].Text == "main" && tokens[i + 2].Text == "(")
            {
                if (tokens[i + 3].Text == ")"
                    || (i + 4 < tokens.Count && tokens[i + 3].Text == "void" && tokens[i + 4].Text == ")"))
                {
                    hasMain = true;
                }
            }

            if (tok.Text == "gl_FragColor" && i + 1 < tokens.Count && tokens[i + 1].Text is "=" or "+=" or "-=")
            {
                writesFragColor = true;
            }

            if (tok.Text == "for")
            {
                if (loopFrames.Count >= MaximumLoopDepth)
                {
                    errors.Add($"Loop nesting depth exceeds the maximum of {MaximumLoopDepth}.");
                    return;
                }

                if (!TryValidateForHeader(tokens, i, out var afterParen, out var loopProblem))
                {
                    errors.Add(loopProblem!);
                    return;
                }

                var isBraced = afterParen < tokens.Count && tokens[afterParen].Text == "{";
                loopFrames.Push((isBraced, braceDepth));

                i = afterParen - 1;
            }
        }

        if (!hasMain) errors.Add("Custom fragment shader must define 'void main()'.");
        if (!writesFragColor) errors.Add("Custom fragment shader must assign 'gl_FragColor'.");
    }

    // Accepts canonical bounded GLSL ES 1.00 loops:
    //   for (int i = <const>; i < <const>; i++) / i += <const> / ++i
    //   for (int i = <const>; i <= <const>; i++)
    //   for (int i = <const>; i > <const>; i--) / i -= <const> / --i
    //   for (int i = <const>; i >= <const>; i--)
    private static bool TryValidateForHeader(List<Token> tokens, int forIndex, out int afterParen, out string? error)
    {
        afterParen = forIndex + 1;
        error = null;
        if (forIndex + 1 >= tokens.Count || tokens[forIndex + 1].Text != "(")
        {
            error = "Malformed 'for' loop header.";
            return false;
        }

        var depth = 0;
        var close = -1;
        var semis = new List<int>(2);
        for (var j = forIndex + 1; j < tokens.Count; j++)
        {
            var t = tokens[j].Text;
            if (t == "(") depth++;
            else if (t == ")")
            {
                depth--;
                if (depth == 0)
                {
                    close = j;
                    break;
                }
            }
            else if (t == ";" && depth == 1)
            {
                semis.Add(j);
            }
        }

        if (close < 0 || semis.Count != 2)
        {
            error = "Malformed 'for' loop header: expected 'for (init; cond; step)'.";
            return false;
        }

        afterParen = close + 1;
        var initStart = forIndex + 2;
        var initEnd = semis[0];
        var condStart = semis[0] + 1;
        var condEnd = semis[1];
        var stepStart = semis[1] + 1;
        var stepEnd = close;

        // Parse init: int <var> = <intLiteral>
        if (initEnd - initStart < 4 || tokens[initStart].Text != "int" || !tokens[initStart + 1].IsWord || tokens[initStart + 2].Text != "=")
        {
            error = "'for' loop initializer must declare a constant integer index (e.g. 'int i = 0').";
            return false;
        }

        var loopVar = tokens[initStart + 1].Text;
        if (!TryParseSignedInt(tokens, initStart + 3, initEnd, out var startVal))
        {
            error = "'for' loop initializer must use a literal integer start value.";
            return false;
        }

        // Parse cond: <var> (< | <= | > | >=) <intLiteral>
        if (condEnd - condStart < 3 || tokens[condStart].Text != loopVar)
        {
            error = $"'for' loop condition must compare '{loopVar}' against a literal integer bound.";
            return false;
        }

        var op = tokens[condStart + 1].Text;
        if (op is not ("<" or "<=" or ">" or ">="))
        {
            error = $"'for' loop condition must use <, <=, >, or >= against a literal integer bound.";
            return false;
        }

        if (!TryParseSignedInt(tokens, condStart + 2, condEnd, out var endVal))
        {
            error = "'for' loop bound must be a literal integer constant.";
            return false;
        }

        // Parse step: i++ | ++i | i += <posInt> | i-- | --i | i -= <posInt>
        var stepLen = stepEnd - stepStart;
        int stepDelta;
        if (stepLen == 2 && ((tokens[stepStart].Text == loopVar && tokens[stepStart + 1].Text == "++")
            || (tokens[stepStart].Text == "++" && tokens[stepStart + 1].Text == loopVar)))
        {
            stepDelta = 1;
        }
        else if (stepLen == 2 && ((tokens[stepStart].Text == loopVar && tokens[stepStart + 1].Text == "--")
            || (tokens[stepStart].Text == "--" && tokens[stepStart + 1].Text == loopVar)))
        {
            stepDelta = -1;
        }
        else if (stepLen >= 3 && tokens[stepStart].Text == loopVar && tokens[stepStart + 1].Text is "+=" or "-="
            && TryParseSignedInt(tokens, stepStart + 2, stepEnd, out var mag) && mag > 0)
        {
            stepDelta = tokens[stepStart + 1].Text == "+=" ? mag : -mag;
        }
        else
        {
            error = $"'for' loop step must increment or decrement '{loopVar}' by a positive integer constant.";
            return false;
        }

        long iterations;
        if (op is "<" or "<=")
        {
            if (stepDelta <= 0)
            {
                error = "'for' loop with < or <= must use a positive step.";
                return false;
            }

            long span = (long)endVal - startVal + (op == "<=" ? 1 : 0);
            iterations = span <= 0 ? 0 : (span + stepDelta - 1) / stepDelta;
        }
        else
        {
            if (stepDelta >= 0)
            {
                error = "'for' loop with > or >= must use a negative step.";
                return false;
            }

            long span = (long)startVal - endVal + (op == ">=" ? 1 : 0);
            var absStep = -stepDelta;
            iterations = span <= 0 ? 0 : (span + absStep - 1) / absStep;
        }

        if (iterations > MaximumLoopIterations)
        {
            error = $"'for' loop executes {iterations} iterations, exceeding the maximum of {MaximumLoopIterations}.";
            return false;
        }

        return true;
    }

    private static bool TryParseSignedInt(List<Token> tokens, int start, int end, out int value)
    {
        value = 0;
        if (end - start == 1)
            return int.TryParse(tokens[start].Text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        if (end - start == 2 && tokens[start].Text is "-" or "+"
            && int.TryParse(tokens[start + 1].Text, NumberStyles.None, CultureInfo.InvariantCulture, out var mag))
        {
            value = tokens[start].Text == "-" ? -mag : mag;
            return true;
        }

        return false;
    }
}
