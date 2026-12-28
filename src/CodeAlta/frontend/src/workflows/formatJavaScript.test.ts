import assert from "node:assert/strict";
import test from "node:test";
import { formatJavaScript, isCompactJavaScript } from "./formatJavaScript";

test("formats the single-line Promise.allSettled script from issue #716 into readable indented lines", () => {
  const input = 'return (await Promise.allSettled(["blood show std.sys.Host | head -25","blood show std.sys.Clock std.sys.Clock.Fixed | head -25; cat main.blood"].map(command=>tools.shell_command({command})))).map(r=>r.value??r.reason)';

  assert.equal(isCompactJavaScript(input), true);
  const formatted = formatJavaScript(input);
  const lines = formatted.split("\n");

  assert.ok(lines.length >= 6, `expected multiple readable lines, got:\n${formatted}`);
  assert.match(formatted, /"blood show std\.sys\.Host \| head -25",/u);
  assert.match(formatted, /"blood show std\.sys\.Clock std\.sys\.Clock\.Fixed \| head -25; cat main\.blood",/u);
  assert.match(formatted, /command => tools\.shell_command\(\{ command \}\)/u);
  assert.match(formatted, /r => r\.value \?\? r\.reason/u);
  // Every line stays compact and readable.
  assert.ok(lines.every(line => line.length <= 100), `expected wrapped lines, got:\n${formatted}`);
});

test("formats packed multi-statement scripts with blocks, conditionals, and objects", () => {
  const input = 'const [a,b]=await Promise.all([tools.read_file({path:"src/foo.ts",limit:100}),tools.grep({pattern:"foo",path:"src"})]);if(!a){throw new Error("missing");}return {a,b};';

  assert.equal(isCompactJavaScript(input), true);
  const formatted = formatJavaScript(input);

  assert.equal(formatted, [
    "const [a, b] = await Promise.all([",
    '  tools.read_file({ path: "src/foo.ts", limit: 100 }),',
    '  tools.grep({ pattern: "foo", path: "src" }),',
    "]);",
    "if (!a) {",
    '  throw new Error("missing");',
    "}",
    "return { a, b };",
  ].join("\n"));
});

test("keeps for-loop headers intact without splitting at header semicolons", () => {
  const input = "const out=[];for(let i=0;i<items.length;i++){out.push(items[i].name);}return out;";
  const formatted = formatJavaScript(input);

  assert.equal(formatted, [
    "const out = [];",
    "for (let i = 0; i < items.length; i++) {",
    "  out.push(items[i].name);",
    "}",
    "return out;",
  ].join("\n"));
});

test("preserves // @exec header comments, regex literals vs division, and template literals", () => {
  const input = [
    '// @exec: {"title": "Check logs"}',
    'const re=/foo\\/bar/gi;const ratio=a/b;const msg=`hello ${user.name??"world"}\nline 2`;return {re:re.test(msg),ratio};',
  ].join("\n");

  const formatted = formatJavaScript(input);
  assert.match(formatted, /^\/\/ @exec: \{"title": "Check logs"\}\n/u);
  assert.match(formatted, /const re = \/foo\\\/bar\/gi;/u);
  assert.match(formatted, /const ratio = a \/ b;/u);
  assert.match(formatted, /const msg = `hello \$\{user\.name\?\?"world"\}\nline 2`;/u);
});

test("handles ternary operators vs object colons and unary operators", () => {
  const input = "const x=a?{ok:true,n:-1}:{ok:false,n:!flag};return x;";
  const formatted = formatJavaScript(input);

  assert.equal(formatted, [
    "const x = a ? { ok: true, n: -1 } : { ok: false, n: !flag };",
    "return x;",
  ].join("\n"));
});

test("leaves already-readable multiline scripts as non-compact by default", () => {
  assert.equal(isCompactJavaScript('export const meta = { name: "fix-failing-tests" };\nreturn 1;'), false);
  assert.equal(isCompactJavaScript('present("## Reading");\nreturn data;'), false);
});

test("falls back safely to original source on unbalanced delimiters", () => {
  const broken = "return ([1, 2, 3;";
  assert.equal(formatJavaScript(broken), broken);
  assert.equal(isCompactJavaScript(broken), false);
});
