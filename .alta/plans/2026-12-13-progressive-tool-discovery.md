---
title: Cross-provider progressive tool discovery
status: done
created: 2026-12-13
summary: Progressive MCP tool discovery across every CodeAlta provider without front-loading tool schemas or busting prompt prefixes. Fixes runtime tool-promotion, dynamic grant parity, and direct/nested dispatch invariants (Wave 1); adds a bounded UTF-8 MCP server directory with capability-aware hints (Layer 0) and universal zero-schema MCP discovery through Code Mode `exec` with collision-safe namespaces and ranked search (Layer 1A, Wave 2); completes native deferral for Claude Code and OpenAI Responses API key with harness audits (Layer 2, Wave 3); gates Responses Lite incremental `additional_tools` behind a live probe and benchmarks end-to-end on `codex:gpt-6.2-sol@high` (Wave 4).
---

# Cross-provider progressive tool discovery

Issue: [#620](https://github.com/CodeAlta/CodeAlta/issues/620) (related: [modelcontextprotocol/csharp-sdk#2092](https://github.com/modelcontextprotocol/csharp-sdk/issues/2092)).

*Revision 2 (2026-12-13): incorporates architectural review findings from `codex:gpt-6.3-astra@xhigh` (`session:01a270ee-2bf5-7776-8390-3ff58721003c`).*

## Problem

Today, native deferred MCP tool discovery only works on **first-party Anthropic Messages with Claude 4.5+**. Every other provider in CodeAlta — local `llama.cpp` models (like GLM 5.3 Flash in #620), OpenAI Chat Completions, OpenAI Responses (API key and ChatGPT/Codex subscription), Gemini, Mistral, xAI, OpenRouter, Copilot, and Claude Code CLI — hits an all-or-nothing cliff:

1. **Before activation**, `McpPlugin.CreateCachedToolsAsync` returns empty when `!context.ProviderDefersTools`. The prompt only prints bare server IDs (`Inactive (alta mcp activate <id>*): roslynk`) with no summary of what the server provides, no `mcp.<server>.*` functions in Code Mode `exec`, and no mention of selective discovery (`alta search --kind mcp`, `alta mcp tool search`, `alta mcp activate <server>/<tool>`, `alta mcp tool call`). Models ignore the MCP server and fall back to `grep`.
2. **After eager activation**, all tool JSON schemas of the server are injected into the top-level `tools` array on every turn — jumping from 17,645 to 31,265 input tokens (+13,620 tokens even for `"1+1="` in #620) and invalidating prompt caches whenever a server is activated mid-session.
3. **Half-wired native providers and runtime gaps:**
   - **Claude Code CLI** omits `anthropic/alwaysLoad` for MCP tools in `ClaudeCodeSession.Requests.cs`, so the CLI's built-in `ToolSearch` can defer them, but `ClaudeCodeModelProviderRuntime` does not set `SupportsToolDeferral = true`, `ClaudeCodeTurnExecutor` does not implement `IModelProviderToolDeferral`, and `ClaudeCodeSession._exposedToolsSignature` only hashes tool names and description lengths.
   - **OpenAI Responses (API key, GPT-5.4+)** never completed step 4.6 of `.alta/plans/2026-10-17-local-search-and-tool-search.md`, and the pinned `OpenAI` 2.15.0 SDK does not generate first-class `tool_search` / `namespace` types (requiring a clean public `JsonPatch`/`Kind` wire codec).
   - **ChatGPT / Codex subscription (`codex` provider)** rejects OpenAI's hosted `tool_search` (`400 subscription_sharing_unsupported_capability`), and `CodexResponsesLiteRequestBuilder` replaces the entire `$.input` array without live continuation state.
   - **Headless hosts (`altacli`)** omit `AgentToolSearch`, leaving run-local deferred tools without a search tool when native API deferral runs in `altacli`.

## Design principles

- **Zero top-level schema bloat by default:** Under default `direct_exposure = "auto"` with no `direct_tools`, an unactivated cached MCP server with 30–100 tools adds **0** JSON schemas to the model's top-level `tools` array on `"1+1="`.
- **Prompt-prefix and tool-list stability:** Discovery and script invocation preserve the serialized provider tool list and stable instruction prefix while the effective catalog, configuration, policy, and session context remain unchanged. All prompt output uses deterministic ordering (`StringComparer.Ordinal`), measurable UTF-8 byte budgets, and static guidance strings. Newly learned details live in tool results rather than mutating shared instructions mid-run.
- **Universal first, native second:** Layer 0 + Layer 1A (Code Mode `exec`) solve #620 across every provider in CodeAlta. Layer 2 adds native wire-level deferral for Claude Code and OpenAI Responses API key. Incremental Responses Lite `additional_tools` is gated behind an independent live feasibility probe and does not block #620.
- **No silent startup connections:** `McpPolicyOptions.ConnectOnStartup` remains untouched; CodeAlta never silently launches stdio or OAuth servers just to populate summaries.
- **Security & policy parity everywhere:** Space filtering (`SpaceId`), sandbox server allowlists (`SandboxMcpServers`, preserving `null` vs `[]` fail-closed semantics), tool enablement/disabled patterns, MCP Apps visibility (`McpApps.IsVisibleToModel`), scoped server instructions (`InstructionsScope`), permission checks, and plugin tool hooks (`OnToolCallAsync` / `OnToolResultAsync`) apply identically across before-run, dynamic registration, direct calls, script calls, and `alta search`.
- **Desktop + `altacli` parity, TUI green:** Features work in CodeAlta Desktop and `altacli`; CodeAlta TUI stays building and passing its tests without unrelated TUI feature work.

## Architecture

```mermaid
flowchart TD
    W1["Wave 1: Runtime, Catalog & Capability Foundations<br/>Tool promotion · Dynamic grant wrapper · Direct/script dispatch gate<br/>Single cached catalog projection · Full capability context · Headless tool_search"]
    L0["Layer 0 (Wave 2): Bounded MCP Directory & Hints<br/>UTF-8 budgeted <=250B/server, <=4 KiB total · sandbox+space filtered"]
    L1A["Layer 1A (Wave 2): Code Mode exec (mcp.*)<br/>AgentToolExposure.Scripts · Collision-safe identifiers · Ranked search · Lazy connect"]
    L2A["Layer 2a (Wave 3A): Claude Code CLI & Harnesses<br/>IModelProviderToolDeferral · Exclude SearchesDeferredTools · Full tool signature"]
    L2B["Layer 2b (Wave 3B): OpenAI Responses API Key<br/>Public JsonPatch wire codec · namespace + defer_loading + client tool_search"]
    L2C["Phase 3C (Gated Probe): Responses Lite Incremental Tools<br/>Live probe on codex:gpt-6.2-sol first; implement only if endpoint proves support"]

    W1 --> L0
    W1 --> L1A
    W1 --> L2A
    W1 --> L2B
    L2B -. gated .-> L2C
```

### Wave 1 — Runtime invariants, unified MCP catalog, and host capability plumbing

Must land first so Layers 0, 1A, and 2 build on sound security and lifecycle guarantees.

#### 1A+1C — Runtime invariants & host capability plumbing

1. **Explicit tool registration transitions and promotion (`src/CodeAlta.Agent/AgentRunTools.cs`, `AgentSession.cs`):**
   - Today `AgentRunTools.Add()` skips names already registered and callers treat `Contains()` as proof of model visibility — so activating a tool already present as `Scripts` or `Deferred` silently fails to promote it.
   - Define explicit transitions:

     | Current state | Operation | Result |
     | --- | --- | --- |
     | Absent | Cold discovery (`alta mcp tool search`) | `Scripts`, non-deferred (no `KeepLoaded`) |
     | `Scripts` | Explicit activation (`alta mcp activate` / `alta search load`) | `Both`, non-deferred (promoted via replacement) |
     | `Deferred` | Explicit activation | `Both`, non-deferred (promoted via replacement) |
     | Direct (`Both` / `Model`) | Cold discovery / refresh | Remains direct (never demoted) |
     | Explicitly activated | Next run / reload | Restored via `KeepLoaded` |

   - Add ownership-checked promotion/registration helpers on `AgentRunTools` (e.g., `AddScriptTools` that only adds absent names as `Scripts`, `Promote` / `SetOwned` that replaces only tools owned by the same plugin/group or absent names, plus `IsDirect(toolName)` so callers never conflate `Contains()` with model visibility).
2. **Host-controlled dynamic registration wrapper (grant parity) (`src/CodeAlta.Agent/AgentRunTools.cs`, `src/CodeAlta.Orchestration/Runtime/Plugins/PluginOrchestrationBridge.cs`, `src/CodeAlta.LiveTool/PluginAltaCommandContributor.cs`):**
   - Today `PluginOrchestrationBridge` wraps before-run tools in `PluginTool` (revalidating plugin ownership/availability, session identity, current sandbox access, and exact `SandboxMcpServers` grants), whereas dynamic registration in `McpCommandFactory` bypasses `PluginTool`.
   - Attach a host-supplied plugin-tool wrapper (`Func<string, AgentToolDefinition, AgentToolDefinition?>` or dedicated dynamic registration context on `AgentRunTools`, populated by `PluginOrchestrationBridge` with the active plugin instance and sandbox grant set) so **both** explicit activation and cold-cache discovery wrap dynamically registered plugin tools with the exact same `PluginTool` checks!
   - Preserve `PluginAltaCommandContributor`'s existing restriction on which command origins receive `RunTools`.
3. **Separate direct-call eligibility from nested-call eligibility (`src/CodeAlta.Agent/Runtime/AgentSession.cs`):**
   - Keep `AgentToolExposure.Scripts` tools in `toolMap` for `NestedToolInvoker` (`exec`), but reject direct model calls to any `Scripts`-only tool in `RunToolCallsAsync` and exclude `Scripts`-only tool names from unknown-tool suggestions.
   - Preserve deliberately callable deferred tools and harness-native routing.
4. **Session attachment signature completeness (`src/CodeAlta.Orchestration/Runtime/SessionRuntimeService.cs`):**
   - Extend `CreateToolSignatures` (L6931–6947) to include `Exposure`, `ReadOnly`, canonical `OutputSchema` JSON/hash, `Group`, and `ScriptName`, so promoting a tool from `Scripts` to `Both` or updating cached metadata refreshes attachments without including timestamps or cache noise.
5. **Complete effective run capability plumbing (`src/CodeAlta.Plugins.Abstractions/PluginContexts.cs`, `src/CodeAlta.Plugins/PluginContributionAdapters.cs`, `src/CodeAlta.Orchestration/Runtime/Plugins/PluginOrchestrationBridge.cs`):**
   - Compute effective capabilities **after** disabled-tool filtering and `code_mode` / automation takeover resolution:
     - `HasCodeMode` (`exec` is effectively available on this run),
     - `HasAlta` (`alta` is effectively available on this run),
     - `ProviderDefersTools`,
     - `UsesHarnessToolSearch` (true for providers like Claude Code CLI that use their own CLI `ToolSearch` rather than CodeAlta's `tool_search`),
     - `SandboxMcpServers` (`null` = unrestricted, empty `[]` = fail-closed no servers),
     - `IsRun` (false during session-attachment creation where before-run hooks are skipped, so attachment prompts do not advertise tools only added at run time).
   - Propagate these fields through `PluginAdapterOperationOptions`, `PluginContributionAdapters.CreateSystemPromptContext` and `CreateBeforeAgentRunContext`, and **both** main and temporary prompt builders in `PluginOrchestrationBridge` (including L745–765).
   - Keep `CodeAlta.Tui`'s `PluginHostBridge` building and accurate.
6. **Register `AgentToolSearch` in headless hosts (`src/CodeAlta.LiveTool/HeadlessAltaTools.cs`) and fix sandbox MCP search leak (`src/CodeAlta.LiveTool/BuiltInAltaCommandContributor.Search.cs`):**
   - Register `AgentToolSearch.Create(...)` in `HeadlessAltaTools` with an empty external search handler so its existing `MatchWords` fallback searches run-local deferred tools in `altacli` and headless runs with no Desktop SQLite dependency.
   - Enforce `SandboxMcpServers` filtering on `alta search --kind mcp` results when a session is sandboxed.

#### 1B — Unified MCP cache & policy-filtered catalog projection

1. **Preserve `OutputSchema` and `ReadOnly` in `McpToolListCache` (`src/CodeAlta.Plugin.Mcp/McpToolListCache.cs`, `McpRuntimeService.cs`):**
   - Add backward-compatible nullable `OutputSchema` (`JsonElement?`) and `ReadOnly` (`bool?`) to `McpCachedTool`.
   - Clone `JsonElement` values, compare `OutputSchema` by canonical JSON content in `ToolComparer`, and hydrate both `ListCachedTools` and `CachedTools`.
   - Keep `ReadOnly` strictly distinct from `Idempotent` (`ReadOnly` governs read-only session eligibility; `Idempotent` governs script replay; missing metadata in older cache files stays conservative `false` / `null`).
2. **Single policy-filtered cached-directory projection (`src/CodeAlta.Plugin.Mcp/McpRuntimeService.cs`):**
   - Introduce one internal `McpCachedCatalog` projection reused by Layer 0 prompt summaries, Layer 1A script exposure, and Layer 2 native deferral — eliminating divergent cache readers.
   - Apply space filtering, server enablement, **and `SandboxMcpServers` filtering BEFORE `DirectToolThreshold`** so ineligible sandboxed servers never consume the eager-tool budget.
   - Distinguish per configured server: `Cached` (with eligible tools, scoped instructions when `InstructionsScope` matches, and UI-capable flags), `CachedEmpty` (valid cache, 0 model-visible enabled tools), `Uncached` (missing or mismatched fingerprint).
   - Do **not** blindly enforce the 24h search TTL on this projection (because `McpToolListCache.Write` intentionally avoids rewriting unchanged files and their timestamps).
   - Keep `McpApps.IsVisibleToModel(tool.Visibility)` enforced consistently here and also fix `src/CodeAlta/Desktop/Search/DesktopSearchSources.cs` (L670–685) so app-only MCP tools are never indexed in Desktop search!

### Wave 2 — Layer 0 (Bounded MCP directory & hints) and Layer 1A (Code Mode `exec` progressive discovery)

#### 2A — Core Layer 1A in `McpPlugin`, cold-cache ergonomics, Layer 0 directory & system prompt hints

1. **Expose cached MCP tools to scripts in `McpPlugin.CreateCachedToolsAsync` (`src/CodeAlta.Plugin.Mcp/McpPlugin.cs`):**
   - Run against the unified cached-directory projection whenever `context.ProviderDefersTools || context.HasCodeMode`.
   - **When `context.ProviderDefersTools == true`:** Keep native deferral (`StaysLoaded` tools eager up to `DirectToolThreshold`; remaining cached tools `Deferred = true, Exposure = Both`; preserve existing scoped `McpServerInstructions` behavior for compatibility with existing Anthropic tests).
   - **When `!context.ProviderDefersTools && context.HasCodeMode` (Layer 1A):**
     - Honor explicit `StaysLoaded` (`direct_exposure = "all"` or explicit `direct_tools = [...]`, capped by `DirectToolThreshold` — using the `ListCachedTools` rule, NOT the small-server auto-exposure rule; under default `direct_exposure = "auto"` with empty `direct_tools`, **0** tools stay eager!).
     - Respect `code_mode = "only"` (takeover remains governed by `AgentSession.ModelTools`).
     - Emit all remaining cached tools with `Exposure = AgentToolExposure.Scripts` and `Deferred = false`.
     - Do **not** inject full 16 KB / 48 KB `McpServerInstructions` into the developer prompt for unactivated script-only servers; full scoped instructions stay on demand via `codemode.help({ path: "mcp.<server>" })` (and are injected when a server is explicitly activated).
2. **Cold-cache discovery via `alta mcp tool search --server <id>` (`src/CodeAlta.Plugin.Mcp/McpCommandFactory.cs`):**
   - Note: CodeAlta has `alta mcp tool search`, `describe`, and `call` (no `tool list` subcommand).
   - When `alta mcp tool search --server <id>` succeeds during an active run with Code Mode (`runTools` available), register the server's **full eligible tool catalog** (not only the `--query`-filtered subset!) through the host-wrapped `AddScriptTools` path with `Exposure = AgentToolExposure.Scripts`:
     - Never calls `KeepLoaded`.
     - Never demotes an already-direct tool.
     - Does not report availability on failure.
     - Available starting at the **next `exec`** (not mid-script).
   - Upgrade `alta mcp activate` (and therefore `alta search load`) to use host-wrapped promotion (`Promote`/`SetOwned`) instead of `RunTools.Add()`, and check `IsDirect()` rather than `Contains()` for reporting!
   - Enforce `SandboxMcpServers` filtering in `McpPlugin.Skills.cs` (L17–47) and `McpCommandFactory` (`alta mcp list` / `tool search` / `activate`) so sandboxed sessions cannot discover or list out-of-sandbox servers.
3. **Layer 0 compact, deterministic, UTF-8 byte-budgeted MCP directory (`src/CodeAlta.Plugin.Mcp/McpPlugin.cs`):**
   - Separate `configuredAndSpaceServers` (used for `_activationState.RetainServers` cleanup so temporary sandbox restrictions NEVER permanently deactivate servers!) from `visibleServers` (filtered by `context.SandboxMcpServers` when non-null).
   - Preserve `McpPolicyOptions.PromptMaxServers`.
   - Enforce measurable UTF-8 byte budgets: **ceiling 250 bytes per server** (targeting ~100–160 chars), **4,096 UTF-8 bytes total** for the entire MCP directory block (including labels and truncation notes; safe UTF-8 / surrogate-pair truncation tested with multilingual text).
   - Derive concise capability summaries per server from cached tools (tool count + representative capability/tool names, optionally enriched with a brief first-sentence excerpt from scoped `Instructions` when `InstructionsScope` matches — never dumping raw untrusted prose). Label cold-cache servers explicitly as `(not yet cached)`.
   - Emit capability-aware, concise guidance matching the run's **effective** capabilities (only advertising `exec` when `context.HasCodeMode && context.IsRun`, native `tool_search` vs CLI `ToolSearch` when `context.ProviderDefersTools`, and selective `alta mcp tool search` / `describe` / `call` / `activate <id>/<tool>` when neither applies — and omitting `alta` commands when `!context.HasAlta`).
4. **Non-repetitive static steering in `SystemPromptBuilder.cs`:**
   - Add one crisp, compile-time-constant steering bullet to `CodeModeGuidance` and `CodeModeGuidanceWithoutSubAgents` directing the model to prefer matching configured MCP servers over plain text search and discover/call them through `exec` (`codemode.search` / `codemode.describe` -> `mcp.<server>.<tool>`). Put the detailed mechanics in `CodeModeToolFactory.ExecDescriptionStart` (Phase 2B) so instructions are not duplicated verbatim across three places.

#### 2B — Code Mode collision safety, namespace metadata, ranked search & `exec` hints

1. **Deterministic JS identifier collision resolution (`src/CodeAlta.LiveTool/Scripts/ToolScriptBinding.cs`):**
   - Allocate server namespaces and tool leaf names independently with stable raw-name hash suffixes (following `McpRuntimeService.cs:2162-2200`) whenever two distinct servers (`my-server` vs `my_server`) or two distinct tools normalize to the same identifier, or collide with JS reserved/prototype-sensitive names (`constructor`, `__proto__`, `toString`, leading digits, Unicode/punctuation).
   - Guarantee deterministic allocation independent of enumeration order and use the exact same mapping across `help`, `search`, `describe`, and invocation.
2. **Run-scoped namespace metadata projection (`src/CodeAlta.LiveTool/Scripts/CodeModeNamespaceMetadata.cs`, `CodeModeDiscovery.cs`, `CodeModeToolFactory.cs`):**
   - Pass run-scoped MCP namespace metadata (compact summary, eligible tool count, scoped server instructions for explicit `codemode.help({ path: "mcp.<server>" })`, UI-capable tool annotations, and list of uncached configured servers) alongside `CodeModeApi` — **without** duplicating full server instructions onto every `AgentToolSpec`.
   - Mark UI-capable tools (`UiResourceUri != null`) in `codemode.help` / `codemode.describe` with a short note that rendered views require a direct call or `alta mcp tool call` (since nested `exec` calls strip `App`/`Display` at `AgentSession.cs:1896`).
3. **Identifier-aware ranked search in `CodeModeDiscovery.Search` (`src/CodeAlta.LiveTool/Scripts/CodeModeDiscovery.cs`):**
   - Replace naive substring `Score()` with deterministic, AOT-friendly identifier-aware tokenization (`camelCase`, `PascalCase`, `snake_case`, kebab-case, dots, slashes, colons) + field-weighted BM25 scoring across leaf name, namespace/server, description, namespace summary, and parameter names/descriptions, with exact/prefix boosts and deterministic brevity tie-breaking.
   - Keep the existing return type (`{ path: string; description: string }[] | string`) and avoid rebuilding heavy external indexes or importing SQLite search.
   - Replace the stale zero-hit message (`CodeModeDiscovery.cs:239`) with closest `"Did you mean?"` candidates, `codemode.help({ path: "mcp" })`, and targeted `alta.mcp.tool.search({ server: "<id>" })` guidance for uncached servers.
   - Verify ranking quality with a concrete relevance test corpus (multi-server Roslynk/GitHub/filesystem queries).
4. **Update `CodeModeToolFactory.ExecDescriptionStart` (L119–120):**
   - State the exact mechanics clearly and statically: cached configured MCP servers are already bound under `mcp.<server>.<tool>(args)` and connect lazily on first call; use `codemode.search({ query })`, `codemode.help({ path: "mcp.<server>" })`, and `codemode.describe({ path: "mcp.<server>.<tool>" })`; an uncached server can be indexed with `alta.mcp.tool.search({ server: "<id>" })` for the next `exec` (and `alta.mcp.activate` is only needed if direct top-level calls or rendered MCP App views are wanted).

### Wave 3 — Native provider deferral & harness audits (Layer 2)

#### 3A — Claude Code CLI native deferral & harness audit

1. **Claude Code native deferral (`src/CodeAlta.Agent.Claude/`):**
   - Set `SupportsToolDeferral = true` on `ClaudeCodeModelProviderRuntime`'s `AgentProviderProfile` and implement `IModelProviderToolDeferral` on `ClaudeCodeTurnExecutor` (honoring explicit `SupportsToolDeferral = false`).
   - Exclude `definition.Spec.SearchesDeferredTools` and `definition.Spec.Exposure == AgentToolExposure.Scripts` in `ClaudeCodeSession.SetExposedTools`.
   - Fix `_exposedToolsSignature` (`ClaudeCodeSession.cs:1515`) to hash the full normalized serialized tool definition (name, description, merged input schema, and `alwaysLoad` flag) in deterministic order so deferred-to-direct promotions, same-length description edits, and schema changes reliably emit `notifications/tools/list_changed`.
   - In `ClaudeCodeSession.Requests.cs` (`tools/list`), emit `anthropic/alwaysLoad: true` for `AlwaysLoadedTools` (`alta`, `exec`) and explicitly eager MCP tools (non-deferred MCP tools, NOT indiscriminately every unrelated plugin tool), while leaving `Deferred == true` MCP tools without `alwaysLoad` so Claude Code defers them behind its native `ToolSearch`. Deliberately update `ClaudeCodeTurnExecutorTests.cs:1243-1267`.
   - Keep detached `exec` calls failing closed when invoked outside an active run's nested-tool context.
   - Test `tools/list` scaling (30, 200, 500 tools), `tools/list_changed`, resume, fork, sandbox restart, and mid-run activation.
2. **External harness & direct-provider audits:**
   - **Copilot SDK (`src/CodeAlta.Plugin.CopilotSdk/CopilotSdkToolBridge.cs`):** add defensive `Exposure != AgentToolExposure.Scripts` filter and verify bridged `exec` calls (noting standalone mode exposes no host tools).
   - **Codex CLI (`src/CodeAlta.Plugin.CodexCli/CodexCliSession.cs`):** verify matched/unmatched `exec` calls and same-turn script registration.
   - **ACP (`src/CodeAlta.Plugin.Acp/AcpAgentSession.cs`, `AcpAgentSession.Connection.cs`):** ensure host tools are not advertised in prompt capabilities when the connected ACP agent lacks `McpHttp` capability.
   - **Copilot Direct, Gemini, Mistral, xAI, OpenAI Chat / llama.cpp:** add targeted tests confirming `Scripts` tools never leak into top-level provider tool lists and no compatible/proxy provider accidentally inherits official OpenAI native deferral.

#### 3B — OpenAI Responses API key native `tool_search`

1. **Strict shared capability predicate (`src/CodeAlta.Agent/Runtime/AgentToolDeferral.cs`, `src/CodeAlta.Agent.OpenAI/OpenAIResponsesTurnExecutor.cs`):**
   - Add `AgentToolDeferral.IsOpenAIModelWithToolSearch(string? modelId)` (explicit version policy for `gpt-5.4+` / `gpt-6+`).
   - Define a shared predicate agreed by orchestration and `OpenAIResponsesTurnExecutor`: only official OpenAI Responses API-key endpoints (`CodexSubscription is null`, `!IsAzureOpenAI`, `ProtocolFamily != "codex"`, official OpenAI host) with a supported model — explicitly excluding ChatGPT subscription, Azure, xAI, Mistral, local llama.cpp Responses, and Copilot Direct inner executors unless an explicit compatible override is allowed on a supported transport!
2. **Isolated wire codec over public `OpenAI` 2.15.0 SDK APIs (`src/CodeAlta.Agent.OpenAI/OpenAIResponsesToolDeferral.cs`):**
   - Build on supported public `JsonPatch` and `ResponseItem.Kind` APIs (zero dependency on SDK internal `InternalUnknownItemResource` / `InternalUnknownTool`).
   - Request serialization (`CreateRequestPayloadAsync`):
     - Group `Deferred == true` tools by sanitized `Spec.Group` (fallback `"tools"`) into `{"type": "namespace", "name": "...", "description": "...", "tools": [{"type": "function", ..., "defer_loading": true}]}`.
     - Emit `{"type": "tool_search", "execution": "client", "description": "...", "parameters": {...}}` in place of `SearchesDeferredTools` (matching `OpenAIToolSearchLiveProbeTests.cs:100-152`).
   - Streaming & terminal parsing (`ProcessStreamAsync`, `IsToolCallResponseItem` at L4438, `MapAssistantMessage` at L2158):
     - Detect `tool_search_call` items (both SSE `added`/`done` and terminal response), treat them as tool calls for interrupted-stream protection, and distinguish JSON-object search arguments from JSON-string function arguments (and retain optional function call namespace).
   - Replay & `tool_search_output`:
     - Serialize `tool_search_call` results as `{"type": "tool_search_output", "call_id": "...", "execution": "client", "status": "completed", "tools": [...]}` with eligible matched tools coalesced by `namespace` (including empty `tools: []` for zero-match searches).
     - Store durable provider-neutral metadata (or call-kind marker) so replay distinguishes native `tool_search_call` from an ordinary function call even on zero-match results, and converts cleanly when switching providers (OpenAI Responses <-> Anthropic <-> Chat Completions).
   - **`previous_response_id` / `CloneResponseOptions` safety (`OpenAIResponsesTurnExecutor.cs:1176-1222`):**
     - `CloneResponseOptions` currently drops raw top-level `JsonPatch` (`$.tools`). Either propagate the codec patch faithfully through `CloneResponseOptions` + `OpenAIResponsesRequestFingerprint`, or safely disable `previous_response_id` live continuation on native-search requests (prompt caching still works via `prompt_cache_key`!) and verify original, retry, and HTTP-fallback payloads with wire tests.

### Wave 4 — Gated Phase 3C probe, live benchmarking (`codex:gpt-6.2-sol@high` + local model), docs & CI

#### Phase 3C (Separately gated) — Responses Lite incremental `additional_tools` feasibility
- Run a focused live probe against `codex:gpt-6.2-sol@high` sending two separated `{"type": "additional_tools", "role": "developer", "tools": [...]}` items in `input` over both WebSocket and HTTP, invoking a tool from each block, and measuring `cached_input_tokens`.
- **Gate:** Only if the live probe proves endpoint acceptance AND cache preservation, implement durable baseline + ordered delta serialization (resetting cleanly on removal, schema/policy/model change, compaction, or truncation, and tested for duplicate-delta retry safety). Otherwise document the verified probe outcome and rely on Layer 1A (which already avoids top-level tool mutations).

#### Phase 4 — Live benchmarking, documentation, verification, push & CI
- **Isolated live benchmarks (`altacli run --isolated` with controlled clean profile/cache dir, never polluting Desktop sidebar):**
  - Build a realistic Roslynk-scale (~28 C# semantic tools + server instructions) local MCP server test fixture (in scratchpad/tmp, never committed).
  - Benchmark **`codex:gpt-6.2-sol@high`** across:
    1. Cold cache (uncached server): verify model discovers & indexes server via `alta mcp tool search --server <id>` and calls `mcp.<server>.<tool>` in next `exec`.
    2. Warm cache (Layer 0 + Layer 1A, Code Mode ON): measure `"1+1="` input tokens (verify ~0 schema bloat vs eager), C# semantic query tool selection (verify `exec` + `mcp.<server>.*` instead of `grep`), discovery call count, latency, and multi-turn `cachedInputTokens`.
    3. Eager activation baseline (all 28 tools): measure exact `"1+1="` token jump.
    4. Selective fallback (Code Mode OFF): verify `alta mcp tool search` + `alta mcp activate <id>/<tool>` or `alta mcp tool call`.
  - Also run a local Chat Completions model benchmark if one of the configured local `llama-pc-ai-*` servers is reachable, validating local-model tool selection directly against #620's scenario.
- **Documentation updates:** `doc/mcp.md`, `doc/providers.md`, `site/docs/plugins/mcp.md`, `site/docs/sessions/code-mode.md`, `site/docs/search.md`.
- **Full verification:** `dotnet build -c Debug` (while Release `alta.exe` runs), parallel `dotnet test -c Debug --no-build` and `npm test`, `lunet build`, WSL Linux test precheck for affected projects.
- **Release & CI:** Mark plan `done`, clear sticky notes, push `main` to `origin`, comment on & close `#620` (with CodeAlta attribution footer), and watch CI via `alta job start` until green.

## Cross-provider support matrix

| Provider / Runtime | Layer 0 (Bounded Directory + Hints) | Layer 1A (`exec` `mcp.*`, 0 default direct schemas) | Layer 2 (Native Deferral) | Code Mode OFF fallback |
| --- | --- | --- | --- | --- |
| **Anthropic Messages (Claude 4.5+)** | Yes | Yes (collision-safe + ranked search) | Existing native `defer_loading` + `tool_search` | Native `tool_search` |
| **Claude Code CLI** | Yes | Yes (when bridged) | **New:** `SupportsToolDeferral` + CLI `ToolSearch` | CLI `ToolSearch` |
| **OpenAI Responses (API key, GPT-5.4+)** | Yes | Yes (collision-safe + ranked search) | **New:** `namespace` + `defer_loading` + client `tool_search` | Native `tool_search` |
| **OpenAI Codex / ChatGPT Sub (`codex:gpt-6.2-sol`)** | Yes | **Primary:** Yes (0 default direct schemas) | Gated Phase 3C live probe (optional) | Selective `alta mcp tool search/call` or `activate <id>/<tool>` |
| **OpenAI Chat / local `llama.cpp` (GLM, Qwen) / OpenRouter / DeepSeek / Kimi / MiniMax / ZAI / Alibaba / Xiaomi** | Yes | **Primary:** Yes (0 default direct schemas) | N/A | Selective `alta mcp tool search/call` or `activate <id>/<tool>` |
| **Google Gemini / Mistral / xAI / Copilot Direct** | Yes | **Primary:** Yes (0 default direct schemas) | N/A | Selective `alta mcp tool search/call` or `activate <id>/<tool>` |
| **Codex CLI / ACP (with `McpHttp`) / Copilot SDK (bridged)** | Yes (capability-gated) | Yes (`exec` via `NestedToolInvoker`) | Harness-managed (`Scripts` excluded) | `alta mcp tool search/call` or `activate <id>/<tool>` |

## Execution checklist

### Phase 0 — Plan review & finalization
- [x] Commit first draft of this plan on `main` (`70ee073fe`).
- [x] Delegate read-only review/improvement to `codex:gpt-6.3-astra@xhigh` (`session:01a270ee-2bf5-7776-8390-3ff58721003c`).
- [x] Incorporate all blocking findings and commit finalized plan.

### Wave 1 — Foundations (parallel non-overlapping worktrees)
- [x] **Phase 1A+1C (Runtime invariants & host capability plumbing):**
  - [x] Explicit tool promotion transitions + host-wrapped dynamic plugin registration on `AgentRunTools` / `PluginOrchestrationBridge` / `PluginAltaCommandContributor`.
  - [x] Direct vs nested dispatch eligibility (`Scripts` rejected on direct calls & excluded from unknown-tool suggestions) in `AgentSession`.
  - [x] `SessionRuntimeService.CreateToolSignatures` includes `Exposure`, `ReadOnly`, canonical `OutputSchema`, `Group`, `ScriptName`.
  - [x] Full effective capability plumbing (`HasCodeMode`, `HasAlta`, `ProviderDefersTools`, `UsesHarnessToolSearch`, `SandboxMcpServers`, `IsRun`) across `PluginContexts`, `PluginContributionAdapters`, and `PluginOrchestrationBridge` (main + temporary prompt paths).
  - [x] `HeadlessAltaTools` registers `AgentToolSearch` with empty external search handler; `BuiltInAltaCommandContributor.Search` enforces `SandboxMcpServers` on `alta search --kind mcp`; TUI builds & passes.
  - [x] Unit tests for promotion, direct-call rejection of `Scripts`, dynamic grant parity (sandbox change, plugin reload, disabled tools, background scripts), attachment signature changes, headless `tool_search`, and sandboxed `alta search`.
- [x] **Phase 1B (MCP cache & unified policy-filtered catalog projection)** (`e6cd8de60`):
  - [x] Add backward-compatible `OutputSchema` & `ReadOnly` to `McpCachedTool` (`McpToolListCache`) with content-based `ToolComparer` and hydration in `McpRuntimeService` (keeping `ReadOnly` distinct from `Idempotent`).
  - [x] Implement unified policy-filtered cached-directory projection in `McpRuntimeService` (applying `SandboxMcpServers` BEFORE `DirectToolThreshold`, distinguishing `Cached`/`CachedEmpty`/`Uncached`, without breaking unchanged cache files with a 24h TTL).
  - [x] Filter app-only MCP Apps tools out of `DesktopSearchSources` indexing.
  - [x] Unit tests for cache round-trip, old-cache compatibility, `OutputSchema` content equality, sandbox-before-threshold budgeting, `InstructionsScope` isolation, and app-only visibility exclusion.

### Wave 2 — Layer 0 & Layer 1A (worktrees after Wave 1 merges)
- [x] **Phase 2A (Layer 1A MCP exposure, cold-cache discovery, Layer 0 directory & prompt hints)** (`d7d657bdb`, `c286caef1`):
  - [x] Expose unactivated cached MCP tools with `Exposure = AgentToolExposure.Scripts` in `McpPlugin.CreateCachedToolsAsync` when `!ProviderDefersTools && HasCodeMode` (honoring explicit `StaysLoaded`, zero eager tools under default `"auto"`, no full 16 KB/48 KB server instructions in prompt).
  - [x] Upgrade `alta mcp activate` to host-wrapped promotion + `IsDirect()` check; wire `alta mcp tool search --server <id>` cold-cache same-turn `Scripts` registration (full eligible catalog, no `KeepLoaded`, never demoting direct tools); enforce `SandboxMcpServers` in `McpPlugin.Skills` and `McpCommandFactory`.
  - [x] Upgrade `McpPlugin.CreatePromptDiscoveryAsync` with separate configured/space vs sandbox sets, measurable UTF-8 byte budget (`<=250B`/server, `<=4 KiB` total), `PromptMaxServers`, concise summaries (6 evenly sampled representative tools), and capability-aware hints.
  - [x] Add concise static MCP steering sentence in `SystemPromptBuilder.CodeModeGuidance` / `CodeModeGuidanceWithoutSubAgents`.
  - [x] Unit & integration tests covering warm/cold discovery, promotion `Scripts -> Both -> reload`, byte-for-byte tool-list & instruction-prefix stability, UTF-8 multilingual truncation, temporary sandbox non-deactivation, compound query matching, and all capability hint modes.
- [x] **Phase 2B (Code Mode collision safety, namespace metadata, ranked search & `exec` hints)** (`926c76249`):
  - [x] Deterministic stable-hash JS identifier collision resolution for server namespaces and tool leaves (including reserved/prototype/leading-digit/Unicode names) in `ToolScriptBinding`.
  - [x] Run-scoped namespace metadata projection wired into `CodeModeDiscovery` (`codemode.help({ path: "mcp" })` summaries, `codemode.help({ path: "mcp.<server>" })` scoped instructions + tool list, UI-capable tool markers).
  - [x] Identifier-aware tokenization + field-weighted BM25 ranking in `CodeModeDiscovery.Search`, updated zero-hit recovery (`"Did you mean?"` + uncached server hint), and relevance corpus tests.
  - [x] Update static `CodeModeToolFactory.ExecDescriptionStart` mechanics.

### Wave 3 — Native provider deferral & harness audits (parallel worktrees after Wave 2 merges)
- [x] **Phase 3A (Claude Code CLI native deferral & harness audits)** (`a5325f1fe`):
  - [x] `ClaudeCodeModelProviderRuntime` (`SupportsToolDeferral = true`), `ClaudeCodeTurnExecutor` (`IModelProviderToolDeferral`), `ClaudeCodeSession` (exclude `SearchesDeferredTools` & `Scripts`, full serialized `_exposedToolsSignature`), `ClaudeCodeSession.Requests` (selective `anthropic/alwaysLoad`).
  - [x] Defensive `Scripts` filter in `CopilotSdkToolBridge`; audit & tests for `CodexCliSession`, `AcpAgentSession` (`McpHttp` gate), Copilot Direct, Gemini, Mistral, xAI, OpenAI Chat / llama.cpp.
  - [x] Tests for Claude Code `tools/list`, `alwaysLoad`, `notifications/tools/list_changed`, scale (30/200/500 tools: 6,113 / 40,995 / 102,795 UTF-8 bytes), resume/fork/restart, and detached `exec` fail-closed.
- [x] **Phase 3B (OpenAI Responses API key native `tool_search`)** (`35d19e153`):
  - [x] Shared official-OpenAI capability predicate (`IsOpenAIModelWithToolSearch`, excluding `CodexSubscription`/Azure/xAI/Mistral/llama/Copilot).
  - [x] Isolated `OpenAIResponsesToolDeferral` wire codec using public `OpenAI` 2.15.0 `JsonPatch`/`Kind` APIs (`namespace` + `defer_loading`, client `tool_search` with description/parameters, `tool_search_call` streaming + `IsToolCallResponseItem` + terminal mapping, `tool_search_output` with `execution: "client"`, durable replay, `previous_response_id` / `CloneResponseOptions` safety).
  - [x] Recorded-wire tests (original, continuation/retry/HTTP fallback, zero-match, parallel calls, incomplete stream, provider switch OpenAI <-> Anthropic <-> Chat).

### Wave 4 — Gated Phase 3C decision, live benchmarking, docs & CI
- [x] **Phase 3C (Deferred — not needed for #620):** Deferred incremental `additional_tools` on Responses Lite because live benchmarks on `codex:gpt-6.2-sol@high` confirmed both Layer 1A (93–97% per-op KV cache hit, 0 top-level MCP schemas) and Code Mode OFF (`alta mcp tool search`/`call`, 86.3% KV cache hit, 0 `alta mcp activate`) preserve prompt caching without mutating the top-level tool list.
- [x] **Phase 4A (Live benchmark):** Ran controlled `altacli run --isolated` 28-tool Roslynk-scale (35,839 schema chars) benchmark on `codex:gpt-6.2-sol@high`:
  - `"1+1="` input tokens: No MCP = `15,053`; Eager all-28 (`direct_exposure=all`) = `21,407` (+6,354 tokens); Warm Layer 0 + Layer 1A = `15,180` (+127 tokens — **98.0% reduction** in MCP prompt overhead).
  - Warm Layer 0 + Layer 1A semantic C# query: 5 ops, **93–97% per-op KV cache hit** (`68,480 / 82,834` total cached), organically used `exec` (`codemode.search` -> `codemode.describe` -> `mcp.roslynk.find_callers` + `mcp.roslynk.get_diagnostics`), 0 `alta mcp activate`, both markers found.
  - Cold Layer 0 + Layer 1A semantic query: autonomously ran `alta mcp tool search --server roslynk` (populating cache + script tools, **94.6% cache hit** on next op), then `codemode.describe` + `mcp.roslynk.*` in `exec`, 0 `alta mcp activate`, both markers found.
  - Warm `--code-mode=off` semantic query: used `alta mcp tool search` + `alta mcp tool call` (0 `alta mcp activate`), **86.3% KV cache hit** (`145,408 / 168,502`), both markers found; surfaced 3-alphabetical-tool sampling & compound-query gaps fixed in `c286caef1`.
- [x] **Phase 4B (Docs & full verification)** (`3dfd8a318`): Updated `doc/mcp.md`, `doc/providers.md`, `site/docs/plugins/mcp.md`, `site/docs/sessions/code-mode.md`, `site/docs/search.md`; `lunet build` passed (412 files, 0 errors); full solution Debug build succeeded (0 warnings, 0 errors); all .NET test suites passed (`CodeAlta.Tests` 4,777, `Desktop` 2,355, `Tui` 1,931, `Catalog` 1,327, `Orchestration` 1,073, `Statistics` 623, `Plugins` 392, `Node` 274, `Browser` 218, `Sandbox` 110, `Cli` 105, `CodeMode` 103 — 0 failures); desktop frontend `npm test` passed (3,221 unit + 586 browser, 0 failures). (Local WSL has .NET 10 only; Linux verification runs on GitHub Actions CI.)
- [x] **Phase 4C (Release & CI):** Mark plan `done`, clear sticky notes, push `main`, comment & close `#620`, watch CI until green.
