import assert from "node:assert/strict";
import test from "node:test";
import katex from "katex";
import { builtInMacros } from "./mathMacros";

test("formulas cannot write to the console or the application log", t => {
  const log = t.mock.method(console, "log", () => {});
  const error = t.mock.method(console, "error", () => {});
  const tex = String.raw`x\message{private}\errmessage{private}\show\message\let\say\errmessage\say{private}`;
  const html = katex.renderToString(tex, { macros: { ...builtInMacros }, globalGroup: true, trust: false, output: "html" });
  assert.doesNotMatch(html, /private/);
  assert.equal(log.mock.callCount(), 0);
  assert.equal(error.mock.callCount(), 0);
});
