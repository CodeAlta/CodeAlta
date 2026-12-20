import assert from "node:assert/strict";
import test from "node:test";
import { isValidCustomUniformName, maximumLoopIterations, maximumShaderLines, precheckSceneShader, reservedHostUniforms } from "./sceneShaderPrecheck";

// The shader the host's own test accepts (SceneCatalogTests.SceneShaderPrecheck_ValidatesBoundedGlslAndRejectsUnsafeConstructs).
const validGlsl = `// Gentle layered plasma
float wave(vec2 p, float t) {
  float acc = 0.0;
  for (int i = 0; i < 6; i++) {
    acc += sin(p.x * float(i + 1) + t);
  }
  return acc / 6.0;
}
void main() {
  float w = wave(v_uv, u_time * u_speed);
  vec3 col = mix(u_colorBg, u_colorAccent, 0.5 + 0.5 * w * u_intensity);
  gl_FragColor = vec4(col, 1.0);
}`;

test("the shader the host accepts passes, and every shape the host rejects is rejected here too", () => {
  assert.deepEqual(precheckSceneShader(validGlsl), { ok: true, errors: [] });
  const rejected = [
    "#version 300 es\nvoid main() { gl_FragColor = vec4(1.0); }",
    "#define X 1\nvoid main() { gl_FragColor = vec4(1.0); }",
    "  #extension GL_OES_standard_derivatives : enable\nvoid main() { gl_FragColor = vec4(1.0); }",
    "void main() { while(true) {} gl_FragColor = vec4(1.0); }",
    "void main() { do { } while (false); gl_FragColor = vec4(1.0); }",
    "void main() { for (int i = 0; i < 200; i++) {} gl_FragColor = vec4(1.0); }",
    "void main() { for (int i = 0; i < int(u_time); i++) {} gl_FragColor = vec4(1.0); }",
    "void main() { for (int i = 0; i < 4; i++) { for (int j = 0; j < 4; j++) { for (int k = 0; k < 4; k++) {} } } gl_FragColor = vec4(1.0); }",
    "void helper() { gl_FragColor = vec4(1.0); }",
    "void main() { vec3 a = u_colorBg; }",
    "void main() { <script>alert(1)</script> gl_FragColor = vec4(1.0); }",
    "void main() { /* never closed gl_FragColor = vec4(1.0); }",
    "void main() { for (float f = 0.0; f < 4.0; f += 1.0) {} gl_FragColor = vec4(1.0); }",
    "void main() { for (int i = 0; i < 4; i--) {} gl_FragColor = vec4(1.0); }",
    "void main() { for (int i = 4; i > 0; i++) {} gl_FragColor = vec4(1.0); }",
    "void main() { for (int i = 0; i < 4; i += 0) {} gl_FragColor = vec4(1.0); }",
    "void main() { for (int i = 0; i != 4; i++) {} gl_FragColor = vec4(1.0); }",
    "void main() { for (int i = 0; i < 4;) {} gl_FragColor = vec4(1.0); }",
    "",
    "void main() { gl_FragColor = vec4(1.0); }\0",
  ];
  for (const shader of rejected) {
    const result = precheckSceneShader(shader);
    assert.equal(result.ok, false, `expected rejection for: ${shader}`);
    assert.ok(result.errors.length > 0 && result.errors.every(error => error.length > 0), shader);
  }
});

test("bounded loops are counted as the host counts them: 64 iterations pass, 65 do not, in both directions and with steps", () => {
  const loop = (header: string) => `void main() { for (${header}) {} gl_FragColor = vec4(1.0); }`;
  assert.equal(precheckSceneShader(loop(`int i = 0; i < ${maximumLoopIterations}; i++`)).ok, true);
  assert.equal(precheckSceneShader(loop(`int i = 0; i <= ${maximumLoopIterations - 1}; ++i`)).ok, true);
  assert.equal(precheckSceneShader(loop(`int i = 0; i < ${maximumLoopIterations + 1}; i++`)).ok, false);
  assert.equal(precheckSceneShader(loop(`int i = 0; i <= ${maximumLoopIterations}; i++`)).ok, false);
  assert.equal(precheckSceneShader(loop("int i = 0; i < 128; i += 2")).ok, true);
  assert.equal(precheckSceneShader(loop("int i = 0; i < 130; i += 2")).ok, false);
  assert.equal(precheckSceneShader(loop("int i = 64; i > 0; i--")).ok, true);
  assert.equal(precheckSceneShader(loop("int i = 64; i >= 0; --i")).ok, false);
  assert.equal(precheckSceneShader(loop("int i = -8; i < 8; i++")).ok, true);
  assert.equal(precheckSceneShader(loop("int i = 100; i > 10; i -= 3")).ok, true);
  // Two nested loops are the limit; a loop that follows another at the same depth is not nesting.
  assert.equal(precheckSceneShader("void main() { for (int i = 0; i < 4; i++) { for (int j = 0; j < 4; j++) {} } for (int k = 0; k < 4; k++) {} gl_FragColor = vec4(1.0); }").ok, true);
  const message = precheckSceneShader(loop("int i = 0; i < 100; i++")).errors[0];
  assert.match(message, /100 iterations/u);
});

test("comments hide nothing and are stripped before the directives and the tokens are looked at", () => {
  assert.equal(precheckSceneShader("// #version in a comment is fine\nvoid main() { /* while (true) */ gl_FragColor = vec4(1.0); }").ok, true);
  assert.equal(precheckSceneShader("/* a\n#define X\n*/ void main() { gl_FragColor += vec4(0.1); }").ok, true);
  // A line count that is too long fails before anything else.
  const long = `void main() {\n${"gl_FragColor = vec4(1.0);\n".repeat(maximumShaderLines)}}`;
  assert.match(precheckSceneShader(long).errors[0], /line limit/u);
  const big = `void main() { gl_FragColor = vec4(1.0); } ${"/".repeat(2)}${"x".repeat(17 * 1024)}`;
  assert.match(precheckSceneShader(big).errors[0], /KiB limit/u);
});

test("custom uniform names follow the host's rule and never shadow a host uniform", () => {
  assert.equal(isValidCustomUniformName("u_flareStrength"), true);
  assert.equal(isValidCustomUniformName("u_a"), true);
  assert.equal(isValidCustomUniformName("u_time"), false);
  assert.equal(isValidCustomUniformName("notPrefixed"), false);
  assert.equal(isValidCustomUniformName("u_1"), false);
  assert.equal(isValidCustomUniformName("u_"), false);
  assert.equal(isValidCustomUniformName(`u_${"a".repeat(33)}`), false);
  assert.equal(isValidCustomUniformName(`u_${"a".repeat(32)}`), true);
  assert.equal(isValidCustomUniformName("u_bad-name"), false);
  for (const name of reservedHostUniforms) assert.equal(isValidCustomUniformName(name), false, name);
  assert.equal(reservedHostUniforms.size, 17);
});
