import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { isValidCustomUniformName, maximumCustomUniforms, maximumLoopDepth, maximumLoopIterations, maximumShaderBytes, maximumShaderLines, precheckSceneShader,
  reservedHostUniforms } from "./sceneShaderPrecheck";

// The corpus the host's own tests read (SceneCatalogTests.cs): the two pre-checks give every case of it the same verdict
// and the same errors. A source is a string, or parts that are strings or a text repeated a number of times.
type SourcePart = string | Readonly<{ repeat: string; times: number }>;
type Corpus = Readonly<{
  limits: Readonly<{ maximumShaderBytes: number; maximumShaderLines: number; maximumLoopIterations: number; maximumLoopDepth: number; maximumCustomUniforms: number }>;
  reservedHostUniforms: readonly string[];
  shaders: readonly Readonly<{ name: string; valid: boolean; errors?: readonly string[]; source: string | readonly SourcePart[] }>[];
  uniforms: readonly Readonly<{ name: string; valid: boolean; names: readonly string[] }>[];
}>;
const corpus: Corpus = JSON.parse(readFileSync(new URL("../../../../CodeAlta.Catalog.Tests/Scenes/shader-precheck-corpus.json", import.meta.url), "utf8"));
const sourceOf = (source: string | readonly SourcePart[]) => typeof source === "string" ? source
  : source.map(part => typeof part === "string" ? part : part.repeat.repeat(part.times)).join("");

test("every shader of the corpus shared with the host gets its verdict and its errors", () => {
  assert.ok(corpus.shaders.length > 0, "the corpus lists shaders");
  for (const shader of corpus.shaders) {
    assert.deepEqual(precheckSceneShader(sourceOf(shader.source)), { ok: shader.valid, errors: shader.errors ?? [] }, shader.name);
  }
});

test("the limits, the reserved uniforms and the rule of custom uniform names are the host's", () => {
  assert.deepEqual({ maximumShaderBytes, maximumShaderLines, maximumLoopIterations, maximumLoopDepth, maximumCustomUniforms }, corpus.limits);
  assert.deepEqual([...reservedHostUniforms].sort(), [...corpus.reservedHostUniforms].sort());
  for (const name of reservedHostUniforms) assert.equal(isValidCustomUniformName(name), false, name);
  assert.ok(corpus.uniforms.length > 0, "the corpus lists uniform sets");
  for (const set of corpus.uniforms) {
    assert.equal(set.names.length <= maximumCustomUniforms && set.names.every(isValidCustomUniformName), set.valid, set.name);
  }
  for (const name of [null, undefined, ""]) assert.equal(isValidCustomUniformName(name), false);
});
