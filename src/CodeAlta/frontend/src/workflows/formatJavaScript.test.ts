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

test("preserves JS semantics on tricky token boundaries, ASI newlines, comments, regexes, templates, and rest elements", () => {
  // 1. Adjacent unary `- -x` and `+ +x` must not merge into `--x` / `++x`.
  const doubleUnary = "let x=2;return - -x + + +x;";
  const formattedUnary = formatJavaScript(doubleUnary);
  assert.doesNotMatch(formattedUnary, /--x|\+\+x/u);
  assert.equal(new Function(formattedUnary)(), 4);

  // 2. ASI-significant newline after `return` must not be collapsed into `return { a };`.
  const asiReturn = "const a=1;return\n{a};";
  const formattedAsi = formatJavaScript(asiReturn);
  assert.match(formattedAsi, /\breturn\n/u);
  assert.equal(new Function(formattedAsi)(), undefined);

  // 3. Line comment inside an array must keep its terminating newline so subsequent elements are not commented out.
  const arrayComment = "const a=1;return [a, // comment\n2];";
  const formattedComment = formatJavaScript(arrayComment);
  assert.deepEqual(new Function(formattedComment)(), [1, 2]);

  // 4. Token separation between numeric literal and `.` or keyword `in`.
  const numTokens = 'return [1 .toString(), 2 in [0,1,2]];';
  const formattedNum = formatJavaScript(numTokens);
  assert.match(formattedNum, /1 \.toString\(\)/u);
  assert.match(formattedNum, /2 in \[/u);
  assert.deepEqual(new Function(formattedNum)(), ["1", true]);

  // 5. Regex literal immediately following control-header `)` (`if (...) /re/`).
  const controlRegex = 'if(true) return /foo bar/.test("foo bar");';
  const controlRegexDirect = 'let ok=false;if(true) /foo bar/.test("foo bar")&&(ok=true);return ok;';
  assert.match(formatJavaScript(controlRegex), /\/foo bar\//u);
  const formattedControlDirect = formatJavaScript(controlRegexDirect);
  assert.match(formattedControlDirect, /\/foo bar\//u);
  assert.equal(new Function(formattedControlDirect)(), true);

  // 6. Regex literal containing `}` inside template `${...}` interpolation.
  const templateRegex = "return `${/[}]/.test('}') ? `a+b` : ''}`;";
  const formattedTemplate = formatJavaScript(templateRegex);
  assert.equal(new Function(formattedTemplate)(), "a+b");

  // 7. Long destructuring with rest element must not receive a trailing comma.
  const restArray = "const [firstLongName,secondLongName,thirdLongName,fourthLongName,...restItems]=[1,2,3,4,5,6];return restItems;";
  const formattedRestArray = formatJavaScript(restArray);
  assert.doesNotMatch(formattedRestArray, /\.\.\.restItems,/u);
  assert.deepEqual(new Function(formattedRestArray)(), [5, 6]);

  const restObj = "const {firstLongKey,secondLongKey,thirdLongKey,fourthLongKey,...restProps}={firstLongKey:1,secondLongKey:2,thirdLongKey:3,fourthLongKey:4,extra:9};return restProps;";
  const formattedRestObj = formatJavaScript(restObj);
  assert.doesNotMatch(formattedRestObj, /\.\.\.restProps,/u);
  assert.deepEqual(new Function(formattedRestObj)(), { extra: 9 });
});

test("handles extreme nesting depths and tens of thousands of newlines safely in linear time", () => {
  // 6,500 nested parens must fall back without stack overflow.
  const deepParens = "(".repeat(6500) + "1" + ")".repeat(6500);
  assert.equal(formatJavaScript(deepParens), deepParens);

  // 12,000 nested template expressions must fall back without stack overflow.
  const deepTemplates = "`${".repeat(12000) + "1" + "}`".repeat(12000);
  assert.equal(formatJavaScript(deepTemplates), deepTemplates);

  // 24,000 consecutive newlines must stay linear and fast (< 100ms).
  const manyNewlines = "const a = 1;" + "\n".repeat(24000) + "return a;";
  const start = performance.now();
  const formatted = formatJavaScript(manyNewlines);
  const elapsed = performance.now() - start;
  assert.equal(formatted, "const a = 1;\nreturn a;");
  assert.ok(elapsed < 200, `expected linear newline handling (< 200ms), took ${elapsed.toFixed(1)}ms`);
});
