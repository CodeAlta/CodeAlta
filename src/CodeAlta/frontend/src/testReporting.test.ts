import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { testLimit } from "./testTime";

const frontend = fileURLToPath(new URL("../", import.meta.url));
const scripts = JSON.parse(readFileSync(join(frontend, "package.json"), "utf8")).scripts;

function runFixture(files: Record<string, string>, ...args: string[]) {
  const folder = mkdtempSync(join(tmpdir(), "codealta-test-report-"));
  try {
    mkdirSync(join(folder, "src"));
    writeFileSync(join(folder, "package.json"), JSON.stringify({ type: "module" }));
    for (const [file, source] of Object.entries(files)) {
      writeFileSync(join(folder, "src", file), `import test from 'node:test'; import assert from 'node:assert/strict';\n${source}`);
    }
    // A new runner, not another worker of the runner that executes this regression.
    const { NODE_TEST_CONTEXT: _context, ...env } = process.env;
    const result = spawnSync(process.execPath, [join(frontend, "scripts", "run-tests.mjs"), ...args],
      { cwd: folder, encoding: "utf8", env, timeout: testLimit(15_000) });
    assert.ifError(result.error);
    return { status: result.status, output: result.stdout + result.stderr };
  } finally { rmSync(folder, { recursive: true, force: true }); }
}

function report(source: string) {
  return runFixture({ "fixture.test.ts": source }, "unit");
}

test("the verbose run shows both suites and keeps a unit failure after the browser suite passes", () => {
  const result = runFixture({
    "unit.test.tsx": "test('unit sentinel', () => assert.fail('failure'));",
    "example.browser.test.ts": "test('browser sentinel', () => {});",
  }, "--verbose");
  assert.equal(result.status, 1, result.output);
  assert.match(result.output, /unit sentinel/);
  assert.match(result.output, /browser sentinel/);
});

test("unit and sharded browser runs partition the test files without overlap", () => {
  const files = {
    "unit.test.ts": "test('case-unit', () => {});",
    "a.browser.test.tsx": "test('case-a', () => {});",
    "b.browser.test.ts": "test('case-b', () => {});",
    "c.browser.test.ts": "test('case-c', () => {});",
  };
  function names(...args: string[]) {
    const result = runFixture(files, "--verbose", ...args);
    assert.equal(result.status, 0, result.output);
    return result.output.match(/case-\w+/g) ?? [];
  }
  assert.deepEqual(names("unit"), ["case-unit"]);
  const browser = [1, 2].flatMap(index => names("browser", `--shard=${index}/2`));
  assert.deepEqual(browser.sort(), ["case-a", "case-b", "case-c"]);
});

test("normal frontend builds suppress asset listings", () => {
  assert.match(scripts.build, /vite build --logLevel warn/);
  assert.match(scripts["build:demo"], /--logLevel warn/);
});

test("the default reporter keeps totals but omits passed, skipped and todo test names", () => {
  const result = report(`
    test('passing sentinel', () => {});
    test.skip('skipped sentinel', () => {});
    test('todo sentinel', { todo: true }, () => assert.fail('expected todo failure'));
  `);
  assert.equal(result.status, 0, result.output);
  assert.doesNotMatch(result.output, /passing sentinel|skipped sentinel|todo sentinel|expected todo failure/);
  assert.match(result.output, /tests 3/);
  assert.match(result.output, /pass 1/);
  assert.match(result.output, /skipped 1/);
  assert.match(result.output, /todo 1/);
});

test("the default reporter preserves nested failures, locations, assertions and emitted diagnostics", () => {
  const result = report(`
    test('parent failure', async t => {
      await t.test('passing sibling sentinel', () => {});
      await t.test('failing child', () => {
        console.error('failure diagnostic sentinel');
        assert.equal('actual sentinel', 'expected sentinel');
      });
    });
  `);
  assert.equal(result.status, 1, result.output);
  assert.doesNotMatch(result.output, /passing sibling sentinel/);
  for (const detail of ['parent failure', 'failing child', 'fixture.test.ts', 'actual sentinel', 'expected sentinel', 'failure diagnostic sentinel'])
    assert.ok(result.output.includes(detail), `Missing ${detail}: ${result.output}`);
});

test("the default reporter does not discard output or diagnostics from passing tests", () => {
  const result = report(`
    test('passing output sentinel', t => {
      console.log('stdout sentinel');
      console.warn('warning sentinel');
      t.diagnostic('diagnostic sentinel');
    });
  `);
  assert.equal(result.status, 0, result.output);
  assert.doesNotMatch(result.output, /passing output sentinel/);
  for (const detail of ['stdout sentinel', 'warning sentinel', 'diagnostic sentinel'])
    assert.ok(result.output.includes(detail), `Missing ${detail}: ${result.output}`);
});

test("the default reporter preserves module crashes and cancelled tests as failures", () => {
  for (const source of ["throw new Error('module crash sentinel');", `
    const controller = new AbortController();
    const pending = test('cancelled sentinel', { signal: controller.signal }, () => new Promise(() => {}));
    controller.abort();
    await pending;
  `]) {
    const result = report(source);
    assert.equal(result.status, 1, result.output);
    assert.match(result.output, /module crash sentinel|cancelled sentinel/);
    assert.match(result.output, /fixture.test.ts/);
  }
});
