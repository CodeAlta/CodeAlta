---
name: codealta-update-deps
description: Update all CodeAlta dependencies to their latest compatible versions — .NET NuGet packages, pinned native/CLI runtimes (Copilot CLI, Codex CLI/app-server, Claude Code CLI, sherpa-onnx), generated protocols (Codex app-server, ACP), Models.dev catalog, and desktop frontend NPM packages (including lent plugin libraries, brand icons, and artifact-vendor bundles) — while avoiding known compatibility traps and verifying locally and in CI.
---

# Updating CodeAlta Dependencies

CodeAlta pins dependencies across several coupled surfaces (.NET NuGet, native speech/ONNX runtimes, vendor CLIs, generated protocol clients, the embedded Models.dev catalog, and the desktop frontend NPM tree). Updating one surface without its coupled pins, generated files, or docs causes subtle test failures or runtime regressions. Follow this checklist in order.

## 0. Preflight

1. **Choose `Debug` or `Release` first** (see `AGENTS.md#debug-or-release`):
   ```powershell
   Get-Process alta, altatui -ErrorAction SilentlyContinue | Select-Object Id, Path
   ```
   Never exit the user's running instance. If it runs from `bin/Release` of this checkout, use `Debug` for all builds, tests, and `--dev` checks (and vice versa). Never run two builds concurrently — they share `src/CodeAlta/frontend/dist` and the generated RPC client.
2. **NuGet restore quirk on Windows dev machines**: If plain `dotnet restore` fails with `NU1301` on a missing machine-wide `Microsoft SDKs\NuGetPackages` folder, pass explicit sources:
   ```sh
   dotnet restore src --source https://api.nuget.org/v3/index.json --source C:\code\NuGetLocalPackages
   ```
3. **Sync branch**: Make sure `main` (or the target branch) is clean and up to date with `origin/main`.

---

## 1. .NET NuGet Packages (`src/Directory.Packages.props`)

1. **Audit outdated and vulnerable packages**:
   ```sh
   dotnet list src package --outdated
   dotnet list src package --outdated --include-prerelease
   dotnet list src package --include-transitive --vulnerable
   ```
   Check for any stray `VersionOverride="..."` in `src/**/*.csproj` that should be aligned with central package management. If a transitive package triggers `NU1903` (warning-as-error vulnerability in CI) and its parent has no fix yet, add a central `<PackageVersion>` in `src/Directory.Packages.props` and a direct `<PackageReference>` (with a comment citing the GHSA) on the project that pulls it in (`CentralPackageTransitivePinningEnabled` is `false`).
2. **Update `src/Directory.Packages.props`** to the latest compatible versions, checking every coupled runtime below before finalizing:

### Coupled .NET Runtimes & Known Gotchas

| Package / Area | Coupled Files & Checks |
| --- | --- |
| **`org.k2fsa.sherpa.onnx`** & **`Microsoft.ML.OnnxRuntime.Managed`** | **Critical coupling:** `src/CodeAlta/Desktop/Speech/SpeechModelCatalog.cs` pins `EngineVersion` and the exact byte sizes and SHA-256 hashes of all **6** `org.k2fsa.sherpa.onnx.runtime.<rid>` `.nupkg` archives (`win-x64`, `win-arm64`, `osx-x64`, `osx-arm64`, `linux-x64`, `linux-arm64`). Whenever `org.k2fsa.sherpa.onnx` is bumped, you **must** update `SpeechModelCatalog.EngineVersion` and all 6 archive entries (verified by `SpeechModelCatalogTests`).<br>**ONNX Runtime hold:** Inspect the native `onnxruntime.dll` version bundled inside `org.k2fsa.sherpa.onnx.runtime.win-x64.<ver>.nupkg` before touching `Microsoft.ML.OnnxRuntime.Managed` or `DesktopSearchMeaning.OnnxRuntimeVersion` (`src/CodeAlta/Desktop/Search/DesktopSearchMeaning.cs`). Do **not** bump `Microsoft.ML.OnnxRuntime.Managed` ahead of the native ONNX Runtime ABI shipped by `sherpa-onnx`. |
| **`Microsoft.Copilot.SDK`** | Check `<CopilotCliVersion>` inside the restored package's `build/Microsoft.Copilot.SDK.props` (`~/.nuget/packages/microsoft.copilot.sdk/<ver>/build/Microsoft.Copilot.SDK.props`). Update `src/CodeAlta.Agent.Copilot/CopilotPinnedRuntime.cs` to that exact `github/copilot-cli` release (all 8 platform archive sizes and SHA-256 digests via `gh release view v<ver> -R github/copilot-cli`). Also keep the version comment in `src/CodeAlta.Agent.Copilot/CopilotManagedSettingsReader.cs` accurate. |
| **`Anthropic`** | Newer SDK releases can change how `AnthropicApiException.Message` and `AnthropicSseException.Message` format JSON error bodies (omitting `error.code` or raw JSON). Verify error classifiers read structured payloads too: `CopilotDirectTurnExecutor.IsRejectedReasoningEffort` (`AgentErrorData.Payload`) and `AnthropicModelProviderRuntime.ClassifyFailure` (`sse.Body` + `sse.Message`). Run `AnthropicFailureClassificationTests` and `CopilotDirect*` tests. |
| **`Microsoft.Mxc.Sdk`** | Run `CodeAlta.Sandbox.Tests` via **`alta job start`** (never only inside an isolated non-interactive shell tool, which can fail `MxcContainerTests` with `0xC0000142` / `STATUS_DLL_INIT_FAILED` due to desktop/window-station context). |
| **`Azure.AI.OpenAI`** | Uses prerelease track; check `--include-prerelease` and keep on latest compatible version. |

Helper to fetch all 6 `sherpa-onnx` `.nupkg` sizes and SHA-256 digests:

```powershell
$ver = "2.0.3"
foreach ($rid in @("win-x64", "win-arm64", "osx-x64", "osx-arm64", "linux-x64", "linux-arm64")) {
  $pkg = "org.k2fsa.sherpa.onnx.runtime.$rid"
  $tmp = Join-Path $env:TEMP "$pkg.$ver.nupkg"
  Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$pkg/$ver/$pkg.$ver.nupkg" -OutFile $tmp
  $len = (Get-Item $tmp).Length
  $sha = (Get-FileHash -Algorithm SHA256 -Path $tmp).Hash.ToLowerInvariant()
  Remove-Item -Force $tmp
  Write-Output "$rid | $len | $sha"
}
```

---

## 2. Pinned CLIs, Generated Protocols & Models.dev

Check each upstream release before bumping; read release notes for protocol, CLI flag, or JSON-stream breaking changes.

### 2.1 Codex CLI & App-Server Protocol

1. Check latest stable release tag: `gh release list -R openai/codex --limit 10` (pick latest non-prerelease `rust-vX.Y.Z`) and read release notes (`gh release view rust-vX.Y.Z -R openai/codex`).
2. Fetch tags in a local clone of `openai/codex` (e.g. `C:\code\codex`, or shallow-fetch the tag):
   ```sh
   git -C C:\code\codex fetch --tags origin
   ```
3. Regenerate protocol bindings:
   ```sh
   dotnet run --project src/CodeAlta.CodexAppServer.Generator/CodeAlta.CodexAppServer.Generator.csproj -c <Config> -- --codex-repo-dir C:\code\codex --source-ref rust-v<ver> --output src/CodeAlta.CodexAppServer/generated
   ```
   Remember to `git add` any newly created `.gen.cs` files under `src/CodeAlta.CodexAppServer/generated/Protocol/`.
4. Update `src/CodeAlta.CodexAppServer/CodexPinnedRelease.cs` with the new version and all **6** platform package sizes & SHA-256 digests from `gh release view rust-v<ver> -R openai/codex --json assets`.
   - **PowerShell gotcha:** When parsing asset filenames in a pipeline, do not rely on `$Matches` surviving across `Sort-Object` — parse names directly inside `ForEach-Object`.
5. Update the pinned Codex version mention in `site/docs/model-providers/setup.md` (`CodeAlta downloads the version of Codex it is tested with (Codex <ver>, ...)`).

### 2.2 Claude Code CLI

1. Check latest stable release: `gh release list -R anthropics/claude-code --limit 10` and inspect `gh release view v<ver> -R anthropics/claude-code` for breaking changes to `--output-format stream-json`, `--input-format stream-json`, permissions, or MCP flags.
2. Update `src/CodeAlta.Agent.Claude/ClaudeCodePinnedCli.cs` with the new version and all **8** platform archive sizes & SHA-256 digests from the release assets.

### 2.3 ACP Protocol Client (`CodeAlta.Acp`)

1. Check latest stable `schema-v1.*` release in `agentclientprotocol/agent-client-protocol`:
   ```sh
   gh release list -R agentclientprotocol/agent-client-protocol --limit 10
   ```
   **Hold note:** `CodeAlta.Acp.Generator` targets the v1 schema surface (`schema-v1.*`). Skip `schema-v2.*` beta/prerelease tags unless explicitly migrating the generator and client to v2.
2. Regenerate the client:
   ```sh
   dotnet run --project src/CodeAlta.Acp.Generator/CodeAlta.Acp.Generator.csproj -c <Config> -- --github-ref schema-v<ver> --surface unstable --output-dir src/CodeAlta.Acp/generated
   ```
3. When ACP changes, verify Google Antigravity (`agy acp`) live on `alta --dev` if configured (probe models with `provider refresh --provider antigravity-acp`, run a short disposable read-only turn, then delete the disposable session).

### 2.4 Models.dev Catalog

Refresh the embedded catalog (`src/CodeAlta.Agent/Data/models_dev_db.json`):

```sh
dotnet run --project src/CodeAlta.Agent.ModelsDev.Updater/CodeAlta.Agent.ModelsDev.Updater.csproj -c <Config>
```

---

## 3. Desktop Frontend NPM Dependencies (`src/CodeAlta/frontend`)

Note: `src/CodeAlta.Desktop.Tests/NativeSmoke/frontend/package.json` is an isolated historical fixture — do not treat it as the shipped frontend.

1. **Audit outdated packages**:
   ```sh
   npm outdated --prefix src/CodeAlta/frontend
   ```
2. **Audit `@xterm/*` beta track separately** (`npm outdated` compares against stable `latest`, not `beta`):
   ```powershell
   foreach ($p in @(
     "@xterm/xterm", "@xterm/addon-clipboard", "@xterm/addon-fit", "@xterm/addon-image",
     "@xterm/addon-progress", "@xterm/addon-search", "@xterm/addon-unicode11",
     "@xterm/addon-web-links", "@xterm/addon-webgl"
   )) { Write-Output "$p -> $(npm view $p dist-tags.beta)" }
   ```
   Verify every addon's `peerDependencies` remains compatible with the pinned `@xterm/xterm` version.
3. **Check known compatibility holds before bumping majors**:
   - **`@types/node`**: Match CI's `node-version` in `.github/workflows/ci.yml` (e.g. stay on latest `24.x` while CI uses Node 24; do not jump to `26.x`).
   - **`typescript`**: TypeScript 7 (Go/native) drops the legacy JS Compiler API (`ts.createSourceFile`, `ts.ScriptTarget`, etc.) used by `src/advancedLocalization.test.ts` and `src/lent/scriptApiReference.test.ts`. Keep on latest `6.x` until those tests no longer rely on the legacy JS API.
   - **Lent plugin libraries (`@blueprintjs/core`, `@blueprintjs/table`, `flexlayout-react`, `lucide-react`, `@xyflow/react`, `@observablehq/plot`, `react`, `react-dom`)**: User plugins import directly from these host-lent modules (`src/CodeAlta/frontend/src/lent/`). Before accepting any **major** bump, diff `Object.keys(require(pkg))` between old and new versions — do not drop exported symbols that user plugins rely on (e.g. `@xyflow/react 13` removes `useStore`; `lucide-react 1.x` removes 57 named icons including `Github`, `Figma`, `Slack`, and `RailSymbol`).
4. **Apply updates and run mandatory post-install sync steps**:
   ```sh
   npm install --prefix src/CodeAlta/frontend
   ```
   - **Brand icons** (whenever `@lobehub/icons-static-svg` or `simple-icons` changed):
     ```sh
     npm run icons --prefix src/CodeAlta/frontend
     ```
   - **Lent versions & plugin skill reference**: Update exact pinned versions in:
     - `src/CodeAlta/frontend/src/pluginScript/versions.ts` (`lentVersions`)
     - `src/CodeAlta.Catalog/BuiltinSkills/codealta-plugin-runtime/references/script-libraries.md` (both version tables, `unpkg.com/...` declaration URLs, and runtime export inventories if exports were added).
   - **Typecheck, Vite build, and `artifact-vendor`**:
     ```sh
     npm run build --prefix src/CodeAlta/frontend
     ```
     If `scripts/build-artifact-vendor.mjs` reports changed library versions/hashes (e.g. `dompurify`, `highlight.js`, `katex`, `markdown-it`, `echarts`, `vega*`, `pele`), inspect the diff and refresh the lock and vendored bundles:
     ```sh
     npm run artifact-vendor --prefix src/CodeAlta/frontend -- --update
     ```
   - **`dompurify` gotchas**:
     - Check TypeScript return nullability (`RETURN_DOM_FRAGMENT: true` -> `DocumentFragment | null` in `markdownBoundary.ts` and `pluginHtmlSanitizer.ts`).
     - Run the CSP browser tests (`sanitizerParseReport.test.ts`, `markdownContent.browser.test.ts`, `documentationPanel.browser.test.ts`). Internal DOMPurify stack frame changes (e.g. `_sanitize` between `DOMPurify.sanitize` and `_initDocument`) or inert `<base>` attribute stripping can trigger Chromium CSP console reports that `sanitizerParseReport.ts` and `markdownContent.browser.test.ts` must classify cleanly without relaxing CSP enforcement.

---

## 4. Verification, Review & Delivery

1. **Targeted checks first** (fast feedback before full suites):
   - `.NET`: `SpeechModelCatalogTests`, `AnthropicFailureClassificationTests`, `CodexAppServer|Acp|Copilot|ClaudeCodePinnedCli|ModelsDev` filter in `CodeAlta.Tests`, `CodeAlta.Sandbox.Tests` (via `alta job start`), `CodeAlta.CodeMode.Tests`, `CodeAlta.Pseudonymization.Tests`.
   - Frontend (`npx --prefix src/CodeAlta/frontend tsx --test ...`):
     - `src/lent/scriptApiReference.test.ts`
     - `src/pluginScript/pluginScript.test.ts`
     - `src/advancedLocalization.test.ts`
     - `src/thirdPartyNotices.test.ts`
     - `src/sanitizerParseReport.test.ts`
     - `src/markdownContent.browser.test.ts`
     - `src/documentation/documentationPanel.browser.test.ts`
     - `src/markdownEditor/markdownEditor.browser.test.ts`
   - Docs (if any doc changed): `lunet build` in `site/`.
2. **Check for stale version strings** across `src/`, `site/`, and `doc/` (`git grep`) so comments and docs match the new pins.
3. **Optional second-opinion review**: For large multi-ecosystem upgrades, delegate a read-only review to a strong model of another family checking all archive sizes/hashes, lent export diffs, and version pins.
4. **Full local verification** (exit any `alta --dev` first):
   - Build once: `alta job start --command "dotnet build src -c <Config> --no-restore" --title "Build solution (<Config>)"`
   - Run both suites in parallel after the build succeeds:
     - `alta job start --command "dotnet test src -c <Config> --no-build" --title "Run .NET tests (<Config>)"`
     - `alta job start --command "npm test --prefix src/CodeAlta/frontend" --title "Run desktop frontend tests"`
5. **Commit, push & green CI**:
   - Split logical commits cleanly (e.g., `.NET + CLIs + protocols + Models.dev`, then desktop frontend NPM), using dotnet-releaser prefixes (`Update ...` / `Fix ...`) and trailer `Co-authored-by: CodeAlta <noreply@codealta.io>`.
   - Push to `origin`, watch CI (`alta job start --command "gh run watch <id> --exit-status"`), and fix any failure until completely green.
