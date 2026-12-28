import assert from "node:assert/strict";
import test from "node:test";
import { parseScriptResult } from "./scriptResult";
import { decodedLineCount, formatJsonText, formatScalarValue, isBlockTextValue, maxJsonFormatChars, parseJsonResult, parseScriptStatusDuration,
  partitionObjectFields } from "./scriptResultFormat";

test("unwraps fenced and bare JSON results and detects multiline string fields", () => {
  const fenced = '```json\n[{"exitCode":0,"stdout":"1 | namespace std;\\n2 | pub layer Host","stderr":"","workingDirectory":"/home/bh/dev/scratch"}]\n```';
  const parsed = parseJsonResult(fenced);
  assert.ok(parsed);
  assert.equal(parsed.hasRichStructure, true);
  assert.ok(Array.isArray(parsed.value));
  assert.equal((parsed.value as { stdout: string }[])[0].stdout, "1 | namespace std;\n2 | pub layer Host");
  assert.match(parsed.displayJson, /^\[\n {2}\{\n {4}"exitCode": 0,/u);
  assert.equal(parsed.displayBounded, false);

  // Simple flat JSON has no rich multiline fields.
  const simple = parseJsonResult('{"files":3,"ok":true}');
  assert.ok(simple);
  assert.equal(simple.hasRichStructure, false);
  assert.equal(simple.displayJson, '{\n  "files": 3,\n  "ok": true\n}');

  // Non-JSON text returns null.
  assert.equal(parseJsonResult("## Markdown heading\n- item"), null);
  assert.equal(parseJsonResult("{broken json"), null);
  assert.equal(parseJsonResult(null), null);
});

test("preserves >53-bit integers losslessly in raw JSON formatting and parseScriptResult", () => {
  const bigIntJson = '{"id":9007199254740993,"stdout":"line 1\\nline 2"}';
  const parsed = parseJsonResult(bigIntJson);
  assert.ok(parsed);
  assert.equal(parsed.rawText, bigIntJson);
  assert.match(parsed.displayJson, /"id": 9007199254740993/u);
  assert.doesNotMatch(parsed.displayJson, /9007199254740992/u);

  const script = parseScriptResult(`Script completed · 5 ms · 1 call\nResult:\n\`\`\`json\n${bigIntJson}\n\`\`\`\n`);
  assert.ok(script?.result);
  assert.match(script.result, /9007199254740993/u);
  assert.doesNotMatch(script.result, /9007199254740992/u);
});

test("bounds deeply nested JSON formatting so 2,500 nested arrays do not expand into megabytes", () => {
  const deep = "[".repeat(2500) + "1" + "]".repeat(2500);
  const formatted = formatJsonText(deep);
  assert.equal(formatted.bounded, true);
  assert.ok(formatted.text.length <= maxJsonFormatChars);
  assert.equal(formatted.text, deep);

  const parsed = parseJsonResult(deep);
  assert.ok(parsed);
  assert.equal(parsed.displayBounded, true);
  assert.equal(parsed.hasRichStructure, false);
  assert.ok(parsed.displayJson.length <= maxJsonFormatChars);
});

test("partitions object fields into compact scalars and multiline/long text blocks with a field cap", () => {
  const { scalars, blocks, omittedCount } = partitionObjectFields({
    exitCode: 0,
    workingDirectory: "/repo",
    stderr: "",
    tags: ["a", "b"],
    stdout: "line 1\nline 2",
    nested: { a: { b: 1 } },
  });

  assert.deepEqual(scalars.map(entry => entry.key), ["exitCode", "workingDirectory", "stderr", "tags"]);
  assert.deepEqual(blocks.map(entry => entry.key), ["stdout", "nested"]);
  assert.equal(omittedCount, 0);
  assert.equal(isBlockTextValue("short", "stdout"), false);
  assert.equal(isBlockTextValue("a\nb", "any"), true);
  assert.equal(isBlockTextValue("x".repeat(90), "stdout"), true);
  assert.equal(isBlockTextValue("x".repeat(90), "path"), false);

  const huge = Object.fromEntries(Array.from({ length: 125 }, (_, i) => [`k${i}`, i]));
  const capped = partitionObjectFields(huge);
  assert.equal(capped.scalars.length, 100);
  assert.equal(capped.omittedCount, 25);
});

test("formats scalar arrays unambiguously", () => {
  assert.equal(formatScalarValue([]), "[]");
  assert.equal(formatScalarValue(["a", "b"]), "a, b");
  assert.equal(formatScalarValue(["a,b", "c"]), '["a,b","c"]');
  assert.equal(formatScalarValue([""]), '[""]');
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
