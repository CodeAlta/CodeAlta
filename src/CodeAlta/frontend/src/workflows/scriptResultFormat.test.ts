import assert from "node:assert/strict";
import test from "node:test";
import { decodedLineCount, isBlockTextValue, parseJsonResult, parseScriptStatusDuration, partitionObjectFields } from "./scriptResultFormat";

test("unwraps fenced and bare JSON results and detects multiline string fields", () => {
  const fenced = '```json\n[{"exitCode":0,"stdout":"1 | namespace std;\\n2 | pub layer Host","stderr":"","workingDirectory":"/home/bh/dev/scratch"}]\n```';
  const parsed = parseJsonResult(fenced);
  assert.ok(parsed);
  assert.equal(parsed.hasRichStructure, true);
  assert.ok(Array.isArray(parsed.value));
  assert.equal((parsed.value as { stdout: string }[])[0].stdout, "1 | namespace std;\n2 | pub layer Host");
  assert.match(parsed.prettyJson, /^\[\n {2}\{\n {4}"exitCode": 0,/u);

  // Simple flat JSON has no rich multiline fields.
  const simple = parseJsonResult('{"files":3,"ok":true}');
  assert.ok(simple);
  assert.equal(simple.hasRichStructure, false);
  assert.equal(simple.prettyJson, '{\n  "files": 3,\n  "ok": true\n}');

  // Non-JSON text returns null.
  assert.equal(parseJsonResult("## Markdown heading\n- item"), null);
  assert.equal(parseJsonResult("{broken json"), null);
  assert.equal(parseJsonResult(null), null);
});

test("partitions object fields into compact scalars and multiline/long text blocks", () => {
  const { scalars, blocks } = partitionObjectFields({
    exitCode: 0,
    workingDirectory: "/repo",
    stderr: "",
    tags: ["a", "b"],
    stdout: "line 1\nline 2",
    nested: { a: { b: 1 } },
  });

  assert.deepEqual(scalars.map(entry => entry.key), ["exitCode", "workingDirectory", "stderr", "tags"]);
  assert.deepEqual(blocks.map(entry => entry.key), ["stdout", "nested"]);
  assert.equal(isBlockTextValue("short", "stdout"), false);
  assert.equal(isBlockTextValue("a\nb", "any"), true);
  assert.equal(isBlockTextValue("x".repeat(90), "stdout"), true);
  assert.equal(isBlockTextValue("x".repeat(90), "path"), false);
});

test("extracts script execution duration from CodeModeResultFormatter status lines", () => {
  assert.equal(parseScriptStatusDuration("Script completed · 922 ms · 2 calls"), "922 ms");
  assert.equal(parseScriptStatusDuration("Script completed · 4.0 s · 2 calls, 2 at once"), "4.0 s");
  assert.equal(parseScriptStatusDuration("Script completed · 2m15s · 3 calls"), "2m15s");
  assert.equal(parseScriptStatusDuration("Script failed at line 3:1 · 12 ms · no calls"), "12 ms");
  assert.equal(parseScriptStatusDuration("Something else"), null);
  assert.equal(parseScriptStatusDuration(null), null);
});

test("counts decoded lines accurately", () => {
  assert.equal(decodedLineCount(""), 0);
  assert.equal(decodedLineCount("one"), 1);
  assert.equal(decodedLineCount("one\n"), 1);
  assert.equal(decodedLineCount("one\ntwo\nthree"), 3);
  assert.equal(decodedLineCount("one\r\ntwo\r\n"), 2);
});
