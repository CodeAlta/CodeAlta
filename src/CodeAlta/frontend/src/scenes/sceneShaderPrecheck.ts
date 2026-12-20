// A token-level pre-check of a custom GLSL ES 1.00 scene shader: the same rules as `SceneShaderPrecheck.cs` of the host,
// so that a shader the host accepted is accepted here before it is compiled, and one edited on disk is refused the same
// way. A lint and an accident guard, not a sandbox: a custom shader runs only once the user approved its SHA-256.

/** The longest custom shader, in bytes. */
export const maximumShaderBytes = 16 * 1024;
/** The longest custom shader, in lines. */
export const maximumShaderLines = 400;
/** The most iterations a `for` loop may run. */
export const maximumLoopIterations = 64;
/** The deepest nesting of `for` loops. */
export const maximumLoopDepth = 2;
/** The most custom uniforms a scene declares. */
export const maximumCustomUniforms = 8;

/** The uniforms the host supplies: a custom uniform never takes one of their names. */
export const reservedHostUniforms: ReadonlySet<string> = new Set(["u_time", "u_resolution", "u_dpr", "u_speed", "u_intensity", "u_colorBg", "u_colorPanel", "u_colorAccent",
  "u_colorText", "u_isDark", "u_image", "u_hasImage", "u_imageResolution", "u_imagePosition", "u_imageFit", "u_mask", "u_hasMask", "u_isOverlay"]);

/** Whether a name is a valid custom uniform name: `u_<letter><letters, digits, underscores>`, not reserved. */
export function isValidCustomUniformName(name: string | null | undefined): boolean {
  if (!name || name.length < 3 || name.length > 34 || !name.startsWith("u_")) return false;
  if (!/^[A-Za-z]$/u.test(name[2])) return false;
  for (let index = 3; index < name.length; index++) if (!/^[A-Za-z0-9_]$/u.test(name[index])) return false;
  return !reservedHostUniforms.has(name);
}

export type ShaderPrecheck = Readonly<{ ok: boolean; errors: readonly string[] }>;

const utf8Length = (text: string) => new TextEncoder().encode(text).length;

/** Checks a shader body (without the host preamble); the errors say what it breaks, in the words of the host. */
export function precheckSceneShader(source: string | null | undefined): ShaderPrecheck {
  const errors: string[] = [];
  const fail = () => ({ ok: false, errors });
  if (!source || source.trim().length === 0) { errors.push("Custom shader source is empty."); return fail(); }
  if (source.charCodeAt(0) === 0xfeff) source = source.slice(1);
  if (source.trim().length === 0) { errors.push("Custom shader source is empty."); return fail(); }
  if (source.includes("\0")) { errors.push("Custom shader contains a NUL byte."); return fail(); }
  if (utf8Length(source) > maximumShaderBytes) { errors.push(`Custom shader exceeds the ${maximumShaderBytes / 1024} KiB limit.`); return fail(); }
  let lineCount = 1;
  for (let index = 0; index < source.length; index++) {
    if (source[index] === "\r") { lineCount++; if (source[index + 1] === "\n") index++; }
    else if (source[index] === "\n") lineCount++;
  }
  if (lineCount > maximumShaderLines) { errors.push(`Custom shader exceeds the ${maximumShaderLines}-line limit (${lineCount} lines).`); return fail(); }
  const lowered = source.toLowerCase();
  if (lowered.includes("<script") || lowered.includes("</script")) { errors.push("Custom shader contains forbidden HTML script delimiters."); return fail(); }
  const stripped = stripComments(source, errors);
  if (errors.length > 0) return fail();
  // A line ends as the host reads it: at a line feed, at a carriage return, or at the two together.
  const lines = stripped.split(/\r\n|\r|\n/u);
  for (let index = 0; index < lines.length; index++) {
    if (lines[index].trimStart().startsWith("#")) { errors.push(`Preprocessor directives are not permitted in scene shaders (line ${index + 1}).`); break; }
  }
  validateTokens(tokenize(stripped), errors);
  return { ok: errors.length === 0, errors };
}

function stripComments(source: string, errors: string[]): string {
  let out = "";
  let index = 0;
  while (index < source.length) {
    if (source[index] === "/" && source[index + 1] === "/") {
      index += 2;
      while (index < source.length && source[index] !== "\n" && source[index] !== "\r") index++;
      continue;
    }
    if (source[index] === "/" && source[index + 1] === "*") {
      index += 2;
      let closed = false;
      while (index + 1 < source.length) {
        if (source[index] === "*" && source[index + 1] === "/") { index += 2; closed = true; break; }
        if (source[index] === "\r") { out += "\n"; if (source[index + 1] === "\n") index++; }
        else if (source[index] === "\n") out += "\n";
        index++;
      }
      if (!closed) { errors.push("Unterminated block comment in shader."); return ""; }
      out += " ";
      continue;
    }
    out += source[index++];
  }
  return out;
}

type Token = Readonly<{ text: string; word: boolean }>;
const isLetter = (character: string) => /^[A-Za-z]$/u.test(character);
const isDigit = (character: string) => /^[0-9]$/u.test(character);
const isWordPart = (character: string) => /^[A-Za-z0-9_]$/u.test(character);
const twoCharacterOperators = new Set(["<=", ">=", "==", "!=", "++", "--", "+=", "-=", "&&", "||"]);

function tokenize(code: string): Token[] {
  const tokens: Token[] = [];
  let index = 0;
  while (index < code.length) {
    const character = code[index];
    if (/\s/u.test(character)) { index++; continue; }
    if (isLetter(character) || character === "_") {
      const start = index++;
      while (index < code.length && isWordPart(code[index])) index++;
      tokens.push({ text: code.slice(start, index), word: true });
      continue;
    }
    if (isDigit(character)) {
      const start = index++;
      // As the host: a number runs over letters, digits and dots (`1.5e3`, `2u`), never over an operator.
      while (index < code.length && (isWordPart(code[index]) || code[index] === ".")) index++;
      tokens.push({ text: code.slice(start, index), word: false });
      continue;
    }
    const two = code.slice(index, index + 2);
    if (two.length === 2 && twoCharacterOperators.has(two)) { tokens.push({ text: two, word: false }); index += 2; continue; }
    tokens.push({ text: character, word: false });
    index++;
  }
  return tokens;
}

function validateTokens(tokens: readonly Token[], errors: string[]): void {
  let hasMain = false, writesFragColor = false, braceDepth = 0;
  const loopFrames: { braced: boolean; braceDepth: number }[] = [];
  for (let index = 0; index < tokens.length; index++) {
    const token = tokens[index];
    if (token.text === "{") { braceDepth++; continue; }
    if (token.text === "}") {
      braceDepth = Math.max(0, braceDepth - 1);
      while (loopFrames.length > 0 && loopFrames[loopFrames.length - 1].braced && braceDepth <= loopFrames[loopFrames.length - 1].braceDepth) loopFrames.pop();
      while (loopFrames.length > 0 && !loopFrames[loopFrames.length - 1].braced && braceDepth <= loopFrames[loopFrames.length - 1].braceDepth) loopFrames.pop();
      continue;
    }
    if (token.text === ";") {
      while (loopFrames.length > 0 && !loopFrames[loopFrames.length - 1].braced && braceDepth === loopFrames[loopFrames.length - 1].braceDepth) loopFrames.pop();
      continue;
    }
    if (!token.word) continue;
    if (token.text === "while" || token.text === "do") { errors.push(`'${token.text}' loops are not permitted in scene shaders; use a bounded constant 'for' loop.`); return; }
    if (token.text === "void" && tokens[index + 1]?.text === "main" && tokens[index + 2]?.text === "("
      && (tokens[index + 3]?.text === ")" || (tokens[index + 3]?.text === "void" && tokens[index + 4]?.text === ")"))) hasMain = true;
    if (token.text === "gl_FragColor" && ["=", "+=", "-="].includes(tokens[index + 1]?.text ?? "")) writesFragColor = true;
    if (token.text === "for") {
      if (loopFrames.length >= maximumLoopDepth) { errors.push(`Loop nesting depth exceeds the maximum of ${maximumLoopDepth}.`); return; }
      const header = validateForHeader(tokens, index);
      if (header.error) { errors.push(header.error); return; }
      loopFrames.push({ braced: tokens[header.afterParen]?.text === "{", braceDepth });
      index = header.afterParen - 1;
    }
  }
  if (!hasMain) errors.push("Custom fragment shader must define 'void main()'.");
  if (!writesFragColor) errors.push("Custom fragment shader must assign 'gl_FragColor'.");
}

// Accepts the canonical bounded loops of GLSL ES 1.00: `for (int i = <const>; i <op> <const>; <step>)` where the step
// is `i++`, `++i`, `i += <positive const>` (and the decrementing forms with `>` or `>=`), and the count is at most 64.
function validateForHeader(tokens: readonly Token[], forIndex: number): Readonly<{ afterParen: number; error: string | null }> {
  if (tokens[forIndex + 1]?.text !== "(") return { afterParen: forIndex + 1, error: "Malformed 'for' loop header." };
  let depth = 0, close = -1;
  const semicolons: number[] = [];
  for (let index = forIndex + 1; index < tokens.length; index++) {
    const text = tokens[index].text;
    if (text === "(") depth++;
    else if (text === ")") { depth--; if (depth === 0) { close = index; break; } }
    else if (text === ";" && depth === 1) semicolons.push(index);
  }
  if (close < 0 || semicolons.length !== 2) return { afterParen: forIndex + 1, error: "Malformed 'for' loop header: expected 'for (init; cond; step)'." };
  const afterParen = close + 1;
  const initStart = forIndex + 2, initEnd = semicolons[0], condStart = semicolons[0] + 1, condEnd = semicolons[1], stepStart = semicolons[1] + 1, stepEnd = close;
  if (initEnd - initStart < 4 || tokens[initStart].text !== "int" || !tokens[initStart + 1].word || tokens[initStart + 2].text !== "=")
    return { afterParen, error: "'for' loop initializer must declare a constant integer index (e.g. 'int i = 0')." };
  const loopVariable = tokens[initStart + 1].text;
  const start = parseSignedInteger(tokens, initStart + 3, initEnd);
  if (start === null) return { afterParen, error: "'for' loop initializer must use a literal integer start value." };
  if (condEnd - condStart < 3 || tokens[condStart].text !== loopVariable)
    return { afterParen, error: `'for' loop condition must compare '${loopVariable}' against a literal integer bound.` };
  const operator = tokens[condStart + 1].text;
  if (!["<", "<=", ">", ">="].includes(operator)) return { afterParen, error: "'for' loop condition must use <, <=, >, or >= against a literal integer bound." };
  const end = parseSignedInteger(tokens, condStart + 2, condEnd);
  if (end === null) return { afterParen, error: "'for' loop bound must be a literal integer constant." };
  const stepLength = stepEnd - stepStart;
  let stepDelta: number;
  const first = tokens[stepStart]?.text, second = tokens[stepStart + 1]?.text;
  if (stepLength === 2 && ((first === loopVariable && second === "++") || (first === "++" && second === loopVariable))) stepDelta = 1;
  else if (stepLength === 2 && ((first === loopVariable && second === "--") || (first === "--" && second === loopVariable))) stepDelta = -1;
  else {
    const magnitude = stepLength >= 3 && first === loopVariable && (second === "+=" || second === "-=") ? parseSignedInteger(tokens, stepStart + 2, stepEnd) : null;
    if (magnitude === null || magnitude <= 0) return { afterParen, error: `'for' loop step must increment or decrement '${loopVariable}' by a positive integer constant.` };
    stepDelta = second === "+=" ? magnitude : -magnitude;
  }
  let iterations: number;
  if (operator === "<" || operator === "<=") {
    if (stepDelta <= 0) return { afterParen, error: "'for' loop with < or <= must use a positive step." };
    const span = end - start + (operator === "<=" ? 1 : 0);
    iterations = span <= 0 ? 0 : Math.floor((span + stepDelta - 1) / stepDelta);
  } else {
    if (stepDelta >= 0) return { afterParen, error: "'for' loop with > or >= must use a negative step." };
    const span = start - end + (operator === ">=" ? 1 : 0);
    const magnitude = -stepDelta;
    iterations = span <= 0 ? 0 : Math.floor((span + magnitude - 1) / magnitude);
  }
  if (iterations > maximumLoopIterations) return { afterParen, error: `'for' loop executes ${iterations} iterations, exceeding the maximum of ${maximumLoopIterations}.` };
  return { afterParen, error: null };
}

function parseSignedInteger(tokens: readonly Token[], start: number, end: number): number | null {
  // As the host parses it: digits alone, up to the largest 32-bit integer.
  const literal = (text: string): number | null => /^[0-9]+$/u.test(text) && Number(text) <= 2147483647 ? Number(text) : null;
  if (end - start === 1) return literal(tokens[start].text);
  if (end - start === 2 && (tokens[start].text === "-" || tokens[start].text === "+")) {
    const magnitude = literal(tokens[start + 1].text);
    return magnitude === null ? null : tokens[start].text === "-" ? -magnitude : magnitude;
  }
  return null;
}

/** The lowercase hexadecimal SHA-256 of a shader source, as the host pins approvals; null where the page has no crypto. */
export async function shaderSha256(source: string): Promise<string | null> {
  const subtle = globalThis.crypto?.subtle;
  if (!subtle) return null;
  const digest = await subtle.digest("SHA-256", new TextEncoder().encode(source));
  return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, "0")).join("");
}
