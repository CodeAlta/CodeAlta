// Builds the set of libraries CodeAlta gives the pages of artifacts: `artifact-vendor/<name>@<major>/`, served to a
// page at `/_codealta/lib/<name>@<major>/`. The files are those the packages of this frontend ship for a browser, at
// the versions `package-lock.json` pins, and `artifact-vendor.lock.json` holds the SHA-256 of each: a set that differs
// from it stops the build. After a change of one of these packages, look at what changed and run
// `npm run artifact-vendor -- --update`.
//
// The set is kept in the repository: CodeAlta TUI and `altacli` ship it too, and build without npm. It is built
// beside its folder and put there file by file, only where a file differs: a build that changes nothing writes
// nothing, so that a build of another application that copies the set at the same time reads whole files, and git
// sees no change.
import { createHash } from "node:crypto";
import { cp, mkdir, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { build } from "vite";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const modules = join(root, "node_modules");
const kept = join(root, "artifact-vendor");
const output = join(root, "artifact-vendor.building");
const lockPath = join(root, "artifact-vendor.lock.json");
const update = process.argv.includes("--update");

// What each library gives a page: `from` in its package, `to` in its folder of the set. `bundle` is for a package
// that ships no file for a browser: its entry is built into one script that sets a global.
const libraries = [
  { name: "markdown-it", files: [["dist/browser/markdown-it.umd.min.js", "markdown-it.min.js"]] },
  { name: "dompurify", files: [["dist/purify.min.js", "purify.min.js"]] },
  {
    name: "katex",
    files: [["dist/katex.min.js", "katex.min.js"], ["dist/katex.min.css", "katex.min.css"], ["dist/contrib/auto-render.min.js", "auto-render.min.js"], ["dist/contrib/mhchem.min.js", "mhchem.min.js"]],
    // The fonts the style sheet names first: every engine CodeAlta runs on reads them.
    folders: [["dist/fonts", "fonts", name => name.endsWith(".woff2")]],
  },
  {
    name: "highlight.js",
    files: [["styles/github.min.css", "github.min.css"], ["styles/github-dark.min.css", "github-dark.min.css"]],
    bundle: { entry: "es/common.js", global: "hljs", to: "highlight.min.js" },
  },
  { name: "echarts", files: [["dist/echarts.min.js", "echarts.min.js"], ["NOTICE", "NOTICE"]] },
  { name: "vega", files: [["build/vega.min.js", "vega.min.js"]] },
  // The policy of a page lets no text be run as code, which is how Vega computes its expressions unless it is given
  // this interpreter: `new vega.View(vega.parse(spec, null, { ast: true }), { expr: vegaInterpreter })`.
  { name: "vega-interpreter", files: [], bundle: { entry: "build/vega-interpreter.js", named: "expressionInterpreter", global: "vegaInterpreter", to: "vega-interpreter.min.js" } },
  { name: "vega-lite", files: [["build/vega-lite.min.js", "vega-lite.min.js"]] },
  { name: "pele", files: [["dist/pele.global.js", "pele.min.js"]] },
];

const sha256 = async path => createHash("sha256").update(await readFile(path)).digest("hex");

async function filesOf(folder) {
  const found = [];
  for (const entry of await readdir(folder, { withFileTypes: true, recursive: true })) {
    if (entry.isFile()) found.push(relative(folder, join(entry.parentPath, entry.name)).split(sep).join("/"));
  }
  return found.sort();
}

await rm(output, { recursive: true, force: true });
const manifest = { libraries: {} };
for (const library of libraries) {
  const source = join(modules, library.name);
  const about = JSON.parse(await readFile(join(source, "package.json"), "utf8"));
  const id = `${library.name}@${about.version.split(".")[0]}`;
  const target = join(output, id);
  await mkdir(target, { recursive: true });
  for (const [from, to] of [...library.files, ["LICENSE", "LICENSE"]]) await cp(join(source, from), join(target, to));
  for (const [from, to, keep] of library.folders ?? []) {
    await mkdir(join(target, to), { recursive: true });
    for (const name of (await readdir(join(source, from))).filter(keep)) await cp(join(source, from, name), join(target, to, name));
  }

  if (library.bundle) {
    // The global is what the package exports by default, or the one thing of it that is named, as the script it ships
    // elsewhere for a browser sets it.
    const entry = join(target, ".entry.mjs");
    const taken = library.bundle.named ? `{ ${library.bundle.named} as library }` : "library";
    await writeFile(entry, `import ${taken} from ${JSON.stringify(join(source, library.bundle.entry))};\nexport default library;\n`);
    await build({
      configFile: false, root, logLevel: "warn", publicDir: false,
      build: {
        outDir: target, emptyOutDir: false, minify: true, sourcemap: false, copyPublicDir: false,
        lib: { entry, formats: ["iife"], name: library.bundle.global, fileName: () => library.bundle.to },
      },
    });
    await rm(entry);
  }

  const files = {};
  for (const file of await filesOf(target)) files[file] = await sha256(join(target, file));
  manifest.libraries[id] = { version: about.version, license: about.license, files };
}

const text = JSON.stringify(manifest, null, 2) + "\n";
// The set says what it is: the host reads it to copy a library into an artifact that leaves.
await writeFile(join(output, "manifest.json"), text);

// Puts what was built where the applications take what they ship: the files that differ, and no file that is no
// longer of the set.
async function keep() {
  const built = await filesOf(output);
  await mkdir(kept, { recursive: true });
  for (const file of built) {
    const [from, to] = [join(output, file), join(kept, file)];
    if (await sha256(to).catch(() => null) === await sha256(from)) continue;
    await mkdir(dirname(to), { recursive: true });
    await cp(from, to);
  }

  for (const file of await filesOf(kept)) if (!built.includes(file)) await rm(join(kept, file));
  for (const entry of (await readdir(kept, { withFileTypes: true, recursive: true })).filter(entry => entry.isDirectory()).map(entry => join(entry.parentPath, entry.name)).sort().reverse()) {
    if ((await readdir(entry)).length === 0) await rm(entry, { recursive: true });
  }

  await rm(output, { recursive: true, force: true });
}

if (update) {
  await keep();
  await writeFile(lockPath, text);
  console.log(`artifact-vendor.lock.json: ${Object.keys(manifest.libraries).join(", ")}`);
} else {
  const locked = await readFile(lockPath, "utf8").catch(() => "");
  if (locked.replaceAll("\r\n", "\n") !== text) {
    const before = locked ? JSON.parse(locked).libraries : {};
    const changed = [];
    for (const id of new Set([...Object.keys(before), ...Object.keys(manifest.libraries)])) {
      const [was, is] = [before[id]?.files ?? {}, manifest.libraries[id]?.files ?? {}];
      for (const file of new Set([...Object.keys(was), ...Object.keys(is)])) if (was[file] !== is[file]) changed.push(`${id}/${file}`);
      if (before[id]?.version !== manifest.libraries[id]?.version) changed.push(`${id}: ${before[id]?.version ?? "none"} -> ${manifest.libraries[id]?.version ?? "none"}`);
    }

    // A set that is not the pinned one is not put where the applications take what they ship.
    await rm(output, { recursive: true, force: true });
    console.error(`The libraries given to the pages of artifacts are not the ones artifact-vendor.lock.json pins:\n  ${changed.join("\n  ")}\n`
      + "Look at what changed, then run: npm run artifact-vendor -- --update");
    process.exit(1);
  }

  await keep();
}
