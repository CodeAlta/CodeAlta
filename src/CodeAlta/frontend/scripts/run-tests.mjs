import { globSync, readFileSync } from "node:fs";
import { pipeline } from "node:stream/promises";
import { run } from "node:test";
import { spec } from "node:test/reporters";
import { parseArgs } from "node:util";
import failuresReporter from "./failures-reporter.mjs";

const version = process.versions.node;
const [major, minor] = version.split(".").map(Number);

// Node 24.0–24.2 made t.test() return undefined, letting a parent close its browser before its subtests finish.
// Node 24.3.0 restored the promise (nodejs/node#58282).
if (major === 24 && minor < 3) {
  console.error(`Frontend tests cannot await subtests on Node.js ${version}. Use Node.js 24.3.0 or newer.`);
  process.exit(1);
}

const { positionals, values: { shard, verbose } } = parseArgs({
  allowPositionals: true,
  options: { shard: { type: "string" }, verbose: { type: "boolean" } },
});
const [suite] = positionals;
if (positionals.length > 1 || (suite !== undefined && suite !== "unit" && suite !== "browser") ||
    (shard !== undefined && suite !== "browser")) {
  throw new Error("Usage: node scripts/run-tests.mjs [unit | browser [--shard=i/n]] [--verbose]");
}

const files = globSync("src/**/*.test.{ts,tsx}").map(file => file.replaceAll("\\", "/")).sort();
const isBrowser = file => /\.browser\.test\.tsx?$/.test(file);
if (suite !== "browser") await runTests("unit", files.filter(file => !isBrowser(file)), 4);
if (suite !== "unit") {
  const browser = files.filter(isBrowser);
  const ci = [process.env.CI, process.env.GITHUB_ACTIONS].some(value => value && !/^(0|false)$/i.test(value));
  await runTests("browser", shard === undefined ? browser : browserShard(browser, shard), ci ? 1 : 2);
}

async function runTests(name, files, concurrency) {
  if (!files.length) throw new Error(`No ${name} test files found.`);
  console.log(`${name}: ${files.length} files, concurrency ${concurrency}`);
  // Pass the files to Node directly: no shell globbing or Windows command-line length limit.
  const tests = run({ files, concurrency, execArgv: ["--import", import.meta.resolve("tsx")] });
  tests.on("test:summary", ({ success }) => {
    if (!success) process.exitCode = 1;
  });
  await pipeline(tests, verbose ? new spec() : failuresReporter, process.stdout, { end: false });
}

function browserShard(files, shard) {
  const [index, count] = shard.split("/").map(Number);
  if (!/^[1-9]\d*\/[1-9]\d*$/.test(shard) || index > count || count > files.length) {
    throw new Error(`Invalid browser shard '${shard}': expected i/n with 1 <= i <= n <= ${files.length}.`);
  }
  // Start with the largest files and give each to the lightest shard. Normalize checkout line endings
  // so that a shard run locally on Windows has the same files as on Linux.
  const weighted = files.map(file => ({ file, size: readFileSync(file, "utf8").replaceAll("\r\n", "\n").length }));
  const shards = Array.from({ length: count }, () => ({ files: [], size: 0 }));
  for (const { file, size } of weighted.sort((a, b) => b.size - a.size)) {
    const lightest = shards.reduce((a, b) => a.size <= b.size ? a : b);
    lightest.files.push(file);
    lightest.size += size;
  }
  return shards[index - 1].files;
}
