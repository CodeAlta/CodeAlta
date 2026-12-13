---
title: Cross-provider progressive tool discovery
status: draft
created: 2026-12-13
summary: Progressive MCP tool discovery across every CodeAlta provider without front-loading tool schemas or breaking prompt KV caches. Adds compact bounded MCP server summaries and capability-aware discovery hints in the prompt (Layer 0), makes cached MCP tools universally discoverable and callable through Code Mode `exec` with zero top-level schema overhead and field-weighted BM25 search (Layer 1A), and completes native provider deferral and cache-preserving incremental tool updates for Claude Code and OpenAI Responses / ChatGPT subscription (Layer 2).
---

# Cross-provider progressive tool discovery

Issue: [#620](https://github.com/CodeAlta/CodeAlta/issues/620) (related: [modelcontextprotocol/csharp-sdk#2092](https://github.com/modelcontextprotocol/csharp-sdk/issues/2092)).

## Problem

Today, native deferred MCP tool discovery only works on **first-party Anthropic Messages with Claude 4.5+**. Every other provider in CodeAlta — local `llama.cpp` models (like GLM 5.3 Flash in #620), OpenAI Chat Completions, OpenAI Responses (API key and ChatGPT/Codex subscription), Gemini, Mistral, xAI, OpenRouter, Copilot, and even Claude Code CLI — hits an all-or-nothing cliff:

1. **Before activation**, `McpPlugin.CreateCachedToolsAsync` returns empty when `!context.ProviderDefersTools`. The prompt only prints bare server IDs (`Inactive (alta mcp activate <id>*): roslynk`) with no summary of what the server provides, no cached `McpServerInstructions`, no `mcp.<server>.*` functions in Code Mode `exec`, and no mention of selective discovery (`alta search --kind mcp`, `alta mcp tool search`, `alta mcp activate <server>/<tool>`, `alta mcp tool call`). Models ignore the MCP server and fall back to `grep`.
2. **After eager activation**, all tool JSON schemas of the server are injected into the top-level `tools` array on every turn — jumping from 17,645 to 31,265 input tokens (+13,620 tokens even for `"1+1="` in #620) and invalidating prompt KV caches whenever a server is activated mid-session.
3. **Half-wired native providers:**
   - **Claude Code CLI** already omits `anthropic/alwaysLoad` for MCP tools in `ClaudeCodeSession.Requests.cs`, so the CLI's built-in `ToolSearch` can defer them, but `ClaudeCodeModelProviderRuntime` does not advertise `SupportsToolDeferral = true` and `ClaudeCodeTurnExecutor` does not implement `IModelProviderToolDeferral`.
   - **OpenAI Responses (API key, GPT-5.4+)** never completed step 4.6 of `.alta/plans/2026-10-17-local-search-and-tool-search.md`, even though the wire contract is already documented in `OpenAIToolSearchLiveProbeTests.cs`.
   - **ChatGPT / Codex subscription (`codex` provider)** rejects OpenAI's hosted `tool_search` tool (`400 subscription_sharing_unsupported_capability`), and `CodexResponsesLiteRequestBuilder` rewrites the single index-0 `additional_tools` item whenever tools are added mid-session, busting the KV cache from token 0.

## Design principles (informed by CodeAlta, Codex, and OpenCode)

- **Zero top-level schema bloat by default:** An unactivated MCP server with 30–100 tools adds **0** JSON schemas to the LLM's top-level `tools` array on `"1+1="`.
- **KV-cache preservation:** Progressive discovery and MCP tool execution must not mutate the prompt prefix or the top-level `tools` array. All prompt directory output uses deterministic ordering (`StringComparer.Ordinal`), bounded budgets, and static guidance strings.
- **Universal first, native second:** Layer 0 + Layer 1A (Code Mode `exec`) give every provider in CodeAlta — local, direct API, subscription, or harness — first-class progressive MCP discovery out of the box. Layer 2 adds native wire-level deferral and incremental tool loading where providers support it.
- **Same security & policy invariants everywhere:** Space filtering (`SpaceId`), sandbox server allowlists (`SandboxMcpServers`), tool enablement policies, MCP Apps visibility (`McpApps.IsVisibleToModel`), scoped server instructions (`InstructionsScope`), permission prompts, and plugin tool hooks (`OnToolCallAsync` / `OnToolResultAsync`) apply identically across all layers.
- **Desktop + `altacli` parity, TUI green:** Features work in CodeAlta Desktop and `altacli` (including `altacli run --isolated`); CodeAlta TUI stays building and passing its tests.

## Architecture: Three layers

```mermaid
flowchart TD
    L0["Layer 0: Bounded MCP Directory & Hints<br/>All providers, Code Mode on or off<br/>(<=250 chars/server, <=4 KB total, sandbox+space filtered)"]
    L1A["Layer 1A: Code Mode exec (mcp.*)<br/>Universal zero-schema progressive discovery<br/>AgentToolExposure.Scripts + Field-Weighted BM25 + Lazy Connect"]
    L2A["Layer 2a: Claude Code CLI<br/>IModelProviderToolDeferral + CLI ToolSearch<br/>(exclude CodeAlta tool_search)"]
    L2B["Layer 2b: OpenAI Responses<br/>API key: namespace + defer_loading + client tool_search<br/>Codex sub (useResponsesLite): incremental additional_tools"]
    L2C["Existing: Anthropic Messages<br/>Claude 4.5+ native defer_loading + tool_search"]

    L0 --> L1A
    L0 --> L2A
    L0 --> L2B
    L0 --> L2C
```

### Layer 0 — Compact bounded MCP server directory and capability-aware hints

Applies to **every provider** (whether Code Mode is on or off, and whether native tool deferral is supported or not).

1. **Preserve read-only and output-schema metadata in `McpToolListCache`** (`src/CodeAlta.Plugin.Mcp/McpToolListCache.cs`, `McpRuntimeService.cs`):
   - Add optional, backward-compatible nullable properties `OutputSchema` (`JsonElement?`) and `ReadOnly` (`bool?`) to `McpCachedTool`.
   - Persist them in `McpToolListCache.Write`, include them in `ToolComparer`, and hydrate them in `McpRuntimeService.ListCachedTools` (and `CachedTools`).
   - Why: cached tools used through `exec` or native deferral currently default to `ReadOnly = false` and `OutputSchema = null`, losing idempotency/read-only permission semantics and TypeScript return types.
2. **Expose run capabilities to system-prompt contributors** (`src/CodeAlta.Plugins.Abstractions/PluginContexts.cs`, `src/CodeAlta.Orchestration/Runtime/Plugins/PluginOrchestrationBridge.cs`):
   - Add optional init properties to `PluginSystemPromptContext` (binary/source-compatible defaults):
     - `bool HasCodeMode { get; init; }` (true when `exec` is in the run's active tools and not disabled)
     - `bool ProviderDefersTools { get; init; }`
     - `IReadOnlyList<string>? SandboxMcpServers { get; init; }`
   - Populate them in `PluginOrchestrationBridge.BuildAugmentationAsync` before calling `BuildSystemPromptPartsAsync`.
   - Fix existing sandbox gap: `McpPlugin.CreatePromptDiscoveryAsync` must filter `configuredServers` by `context.SandboxMcpServers` when non-null so sandboxed sessions are never advertised servers outside their sandbox profile.
3. **Compact, deterministic, bounded MCP server summaries** (`src/CodeAlta.Plugin.Mcp/McpPlugin.cs`, `McpServerInstructions.cs`):
   - Read cached tool metadata from `McpToolListCache` (no server process started!) for each configured server in scope.
   - For each server, compute a compact one-line summary (capped at **250 characters** per server, **4,096 characters** total across all listed servers, ordered by `StringComparer.Ordinal`):
     - Prefer a normalized single-line excerpt of the server's cached `Instructions` **only when `InstructionsScope` matches the current project/environment** (preserving cross-project/identity isolation).
     - Fall back to a compact tool-count and representative tool-name summary when the server has cached tools but no scoped instructions (e.g., `28 tools: get_symbol_info, find_references, get_diagnostics, …`).
     - When a server has no valid cache entry (cold cache or stale fingerprint), label it explicitly as `(not yet cached)`.
   - Categorize configured servers clearly:
     - **Active** (activated in this session, tools currently in top-level `tools`),
     - **Available in `exec`** (when `HasCodeMode && !ProviderDefersTools`, cached servers already callable as `mcp.<server>.*` with zero top-level schema cost) or **Deferred** (when `ProviderDefersTools`, searchable via native tool search and `mcp.<server>.*`),
     - **Not yet cached** (or **Inactive** when neither Code Mode nor native deferral is active).
4. **Capability-aware discovery instructions in `MCP servers` prompt block:**
   - **When Code Mode (`exec`) is active (Layer 1A):** Tell the model explicitly that cached servers are already available inside `exec` as `mcp.<server>.<tool>(args)` without activation — discover them with `codemode.search({ query })` or `codemode.help({ path: "mcp.<server>" })`, inspect arguments with `codemode.describe({ path: "mcp.<server>.<tool>" })`, and call them directly (connecting lazily on first call). For uncached servers, run `alta mcp tool search --server <id>` to cache and expose them in `exec`, or activate individual tools with `alta mcp activate <id>/<tool>`.
   - **When native deferral is active (`ProviderDefersTools`):** Tell the model that deferred servers are discovered on demand with native tool search (and inside `exec` as `mcp.<server>.*` when Code Mode is on), without needing eager `alta mcp activate`.
   - **When neither Code Mode nor native deferral is active (`code_mode = "off"` on a non-deferring provider):** Guide selective progressive discovery without blowing up context: search tools with `alta mcp tool search --server <id> --query <words>` (or `alta search --kind mcp` when Desktop search is present), inspect with `alta mcp tool describe`, and either run one-shot `alta mcp tool call` (0 schema overhead, cache-preserving) or load only the needed tool(s) with `alta mcp activate <id>/<tool>` instead of the whole server.

### Layer 1A — Code Mode (`exec`) as universal cache-preserving progressive MCP discovery

Chosen primary architecture for all non-deferring providers (and complementary alongside native deferral).

1. **Offer cached MCP tools to scripts with `AgentToolExposure.Scripts`** (`src/CodeAlta.Plugin.Mcp/McpPlugin.cs`):
   - Extend `McpPlugin.CreateCachedToolsAsync` to run when `context.ProviderDefersTools || HasCodeMode(context)` (checking `context.ActiveToolNames` for `exec`, or a dedicated `PluginBeforeAgentRunContext.HasCodeMode` property populated by `PluginOrchestrationBridge`).
   - **When `context.ProviderDefersTools == true`:** Keep existing behavior (`Loaded` tools eager per `StaysLoaded` up to `DirectToolThreshold`, remaining cached tools `Deferred = true` with `Exposure = Both`, plus full `McpServerInstructions`).
   - **When `!context.ProviderDefersTools && HasCodeMode`:**
     - Emit cached tools that would otherwise be deferred with `Exposure = AgentToolExposure.Scripts` (and `Deferred = false`, so `AgentToolDeferral.Apply` does not strip them, while `AgentSession.ModelTools` keeps them out of the LLM's top-level `tools` array!).
     - Respect explicit `StaysLoaded` (`direct_exposure = "all"` or explicit `direct_tools = [...]`, capped by `DirectToolThreshold`): under the default `direct_exposure = "auto"` with empty `direct_tools`, `StaysLoaded` is `false` for every tool, so **0** MCP schemas enter top-level `tools` and **100%** of cached tools are exposed cleanly via `mcp.<server>.<tool>` inside `exec`!
     - Do **not** dump full 16 KB / 48 KB `McpServerInstructions` into the developer prompt for unactivated script-only servers (that would re-introduce token bloat on `"1+1="`). Instead, surface compact bounded summaries in Layer 0 AND attach the full scoped instructions to script-level discovery (`codemode.help({ path: "mcp.<server>" })`) so the model reads full server instructions only when it inspects that server!
   - **Why this works automatically on every provider and harness:**
     - `AgentSession.ModelTools` (`AgentSession.cs:2937-2942`) already filters out `AgentToolExposure.Scripts`.
     - `NestedToolInvoker.ListTools()` (`AgentSession.cs:2050-2055`) already includes `AgentToolExposure.Scripts` — in **both** raw-API sessions (`AgentSession.cs:1378`) and external harnesses (`RunUnmatchedProviderToolAsync`, `AgentSession.cs:1662`)!
     - `ToolScriptBinding` (`ToolScriptBinding.cs:38-68`) already binds any tool with `Spec.Group` under `mcp.<server>.<tool>(args)` and invokes it through `NestedToolInvoker.InvokeAsync` -> `AgentSession.RunNestedToolCallAsync` -> `PluginTool.Wrap()` -> `McpPlugin.InvokeDirectToolAsync(...)`, which connects lazily on first call and enforces permissions, sandbox, space, and tool hooks!
2. **Pass server-level metadata (instructions & uncached server list) into `CodeModeDiscovery`** (`src/CodeAlta.Agent/AgentToolDefinition.cs` or `ToolScriptBinding.cs`, `src/CodeAlta.LiveTool/Scripts/CodeModeDiscovery.cs`, `CodeModeToolFactory.cs`):
   - Attach optional `GroupDescription` (or scoped server instructions summary / full text) on `AgentToolSpec` or via a lightweight namespace-metadata table built from `ToolScriptBinding` so:
     - `codemode.help({ path: "mcp" })` lists each `mcp.<server>` namespace with its tool count and 1-line summary (instead of bare `mcp.roslynk (28 functions)`).
     - `codemode.help({ path: "mcp.<server>" })` displays the server's scoped instructions (capped reasonably for tool output) followed by its tools (`mcp.<server>.<tool> — <first line>`).
   - Keep `GroupDescription` out of the wire schema sent to providers (`AgentToolSpec` internal/metadata property only) so provider wire payloads stay untouched.
3. **Cold-cache same-turn ergonomics** (`src/CodeAlta.Plugin.Mcp/McpCommandFactory.cs`, `McpPlugin.cs`):
   - When `alta mcp tool search --server <id>` (or `alta mcp tool list`) connects to an uncached server during a session run, `McpRuntimeService` writes the server's tools to `McpToolListCache`.
   - When `exec` is active on that run (`runTools` is present and the server is not already activated as top-level tools), register the newly cached tools into `runTools` with `Exposure = AgentToolExposure.Scripts`!
   - Result: on a cold cache (like a freshly configured server or `altacli run --isolated`), a single `alta mcp tool search --server roslynk` caches the server AND makes `mcp.roslynk.*` callable in the very next `exec` of the same turn — with **zero** changes to the LLM's top-level `tools` array and **zero** KV-cache invalidation!
4. **Upgrade `CodeModeDiscovery.Search` to field-weighted BM25** (`src/CodeAlta.LiveTool/Scripts/CodeModeDiscovery.cs`):
   - Replace naive substring `Score()` with an AOT-friendly, deterministic **field-weighted BM25** scorer over all functions (`tools.*`, `alta.*`, `mcp.*`), globals, and library scripts (`workflow:*`):
     - **Identifier-aware tokenization:** split `camelCase`, `PascalCase`, `snake_case`, kebab-case, dots, slashes, colons (e.g., `findSymbolReferences` -> `find`, `symbol`, `references`, plus the normalized compound token).
     - **Weighted fields:** function/tool leaf name (`3.5`), namespace/server (`2.5`), description (`1.5`), server/namespace summary (`1.2`), parameter names and parameter descriptions (`1.0`).
     - **Exact/prefix match bonus & brevity tiebreaker:** prefer exact leaf matches and concise tool paths when scores tie.
     - **Zero-hit recovery:** on no matches, compute closest candidate paths (`Did you mean ...?`) and remind the model about `codemode.help({ path: "mcp" })` and uncached servers via `alta.mcp.tool.search({ server: "<id>" })` (replacing the outdated message at `CodeModeDiscovery.cs:239` that currently says *"Only the tools of active MCP servers are functions"*).
   - Keep the return schema (`{ path: string; description: string }[] | string`) identical for compatibility.
5. **Clear, cache-constant prompt & `exec` description hints** (`src/CodeAlta.LiveTool/Scripts/CodeModeToolFactory.cs`, `src/CodeAlta.Orchestration/Runtime/SystemPrompts/SystemPromptBuilder.cs`):
   - Update `CodeModeToolFactory.ExecDescriptionStart` (`mcp.<server>.<tool>(args)` bullet):
     - Explain clearly that cached MCP servers configured for the session are already available under `mcp.<server>.<tool>(args)` and connect lazily on first call — no `alta.mcp.activate` needed. Use `codemode.search({ query })`, `codemode.help({ path: "mcp.<server>" })`, and `codemode.describe({ path: "mcp.<server>.<tool>" })` to discover and inspect them before calling. Mention that a server not yet cached can be listed once with `alta.mcp.tool.search({ server: "<id>" })` (making it available in `mcp` from the next `exec`).
   - Update `SystemPromptBuilder.CodeModeGuidance` and `CodeModeGuidanceWithoutSubAgents`:
     - Add a concise, action-oriented bullet for **MCP tools**: when a configured MCP server matches the task (check `MCP servers`), discover and call its tools through `exec` (`codemode.search` / `codemode.help({ path: "mcp.<server>" })` -> `codemode.describe` -> `mcp.<server>.<tool>(args)`) rather than falling back to plain text search or activating the whole server.
   - Both strings remain **compile-time constants** per session mode — zero prompt-cache churn.

### Layer 2 — Native provider deferral and cache-preserving incremental tool loading

#### Layer 2a — Claude Code CLI & harness audit

1. **Wire Claude Code native deferral** (`src/CodeAlta.Agent.Claude/ClaudeCodeModelProviderRuntime.cs`, `ClaudeCodeTurnExecutor.cs`, `ClaudeCodeSession.cs`, `ClaudeCodeSession.Requests.cs`):
   - Set `SupportsToolDeferral = true` in `ClaudeCodeModelProviderRuntime`'s `AgentProviderProfile`.
   - Implement `IModelProviderToolDeferral` on `ClaudeCodeTurnExecutor` (`DefersTools` respects `request.Provider.Profile?.SupportsToolDeferral ?? true`).
   - In `ClaudeCodeSession.SetExposedTools`:
     - Skip tools where `definition.Spec.SearchesDeferredTools` is `true` (do not expose CodeAlta's `tool_search` because Claude Code uses its own CLI `ToolSearch`).
     - Skip tools where `definition.Spec.Exposure == AgentToolExposure.Scripts` (belt-and-suspenders safety alongside `ModelTools`).
   - In `ClaudeCodeSession.Requests.cs` (`tools/list`):
     - Keep `anthropic/alwaysLoad: true` on `AlwaysLoadedTools` (`alta`, `exec`) **and** on explicitly non-deferred tools (`!definition.Spec.Deferred`) so explicitly activated servers or `direct_tools` stay loaded while cached deferred MCP tools (`definition.Spec.Deferred == true`) omit `anthropic/alwaysLoad` and are deferred behind Claude Code's native `ToolSearch`.
     - Verify deterministic ordering of `tools/list` output so `_exposedToolsSignature` never triggers spurious `notifications/tools/list_changed`.
2. **Audit other external harnesses** (`src/CodeAlta.Plugin.CodexCli/CodexCliSession.cs`, `src/CodeAlta.Plugin.Acp/AcpAgentSession.cs`, `src/CodeAlta.Plugin.CopilotSdk/CopilotSdkToolBridge.cs`):
   - Confirm `AgentToolExposure.Scripts` tools are never exposed as top-level bridged tools in any harness, while remaining callable inside `exec` via `RunUnmatchedProviderToolAsync` -> `NestedToolInvoker`.
   - Verify `CodexCliSession` and `AcpAgentSession` receive Layer 0 compact summaries + Layer 1A `exec` discovery cleanly.

#### Layer 2b — OpenAI Responses (API key `tool_search` + ChatGPT subscription incremental `additional_tools`)

1. **Native `tool_search` for OpenAI Responses API key (`gpt-5.4+`)** (`src/CodeAlta.Agent/Runtime/AgentToolDeferral.cs`, `src/CodeAlta.Agent.OpenAI/OpenAIResponsesTurnExecutor.cs`, `OpenAIResponsesToolDeferral.cs`):
   - Add `AgentToolDeferral.IsOpenAIModelWithToolSearch(string? modelId)` (supporting `gpt-5.4`+, `gpt-6`+ on official OpenAI Responses endpoints when `CodexSubscription is null`, overridable via `Profile.SupportsToolDeferral`).
   - Update `AgentToolDeferral.IsSupported(ModelProviderRuntimeDescriptor, string?)` to return `true` for official OpenAI Responses with tool-search models (never for `CodexSubscription` / ChatGPT plan usage, which returns `400 subscription_sharing_unsupported_capability`).
   - Implement `IModelProviderToolDeferral` on `OpenAIResponsesTurnExecutor`.
   - Serialize deferred tools in `CreateRequestPayloadAsync`:
     - Group tools with `Spec.Deferred == true` by `Spec.Group` (sanitized namespace name, fallback `"tools"`) into `{"type": "namespace", "name": "...", "description": "...", "tools": [{"type": "function", ..., "defer_loading": true}]}`.
     - Emit `{"type": "tool_search", "execution": "client"}` in place of CodeAlta's `tool_search` function spec (`Spec.SearchesDeferredTools == true`).
     - Keep non-deferred tools (built-ins, `alta`, `exec`, `StaysLoaded`, explicitly activated tools) as normal top-level `function` / `custom` tools.
   - Parse streaming & terminal `tool_search_call` output items in `ProcessStreamAsync` / `MapAssistantMessage` into `AgentMessagePart.ToolCall` invoking `AgentToolSearch.ToolName` (preserving call ID and query/arguments).
   - Serialize `AgentToolResult` for `tool_search_call` (containing `AgentToolResultItem.ToolReference` items) back into `{"type": "tool_search_output", "call_id": ..., "status": "completed", "tools": [...]}` with matched tool definitions coalesced into `namespace` objects (matching the wire contract in `OpenAIToolSearchLiveProbeTests.cs` and `codex-rs`).
   - Ensure cross-provider session switching / replay converts `ToolReference` items to plain text seamlessly when switching away from OpenAI Responses, and never replays an OpenAI `tool_search_call` / `tool_search_output` to a non-supporting provider or `CodexSubscription`.
2. **Cache-preserving incremental `additional_tools` for `useResponsesLite` (`CodexResponsesLiteRequestBuilder.cs`)**:
   - Currently, `CodexResponsesLiteRequestBuilder.Apply` puts **all** local tools into a single `{"type": "additional_tools", "role": "developer", "tools": [...]}` item at index 0 of `input`. When a tool is activated mid-session (e.g., via `alta mcp activate` when Code Mode is off), index 0 changes and the entire prompt KV cache is invalidated.
   - Add incremental delta support: track the initial tool set sent at index 0 (and subsequent delta tool sets with their conversation boundary index) in per-session continuation state / deterministic conversation replay:
     - Index 0 keeps the exact baseline `additional_tools` array byte-for-byte.
     - Newly added tools (e.g., after an `alta mcp activate` tool result) are emitted in a new `{"type": "additional_tools", "role": "developer", "tools": [<new tools only>]}` item inserted at that turn boundary in `input`!
     - If a tool is removed or modified (cannot be represented additively), fall back cleanly to rewriting index 0.
   - Verify with a live test on `codex:gpt-6.2-sol@high` that the endpoint accepts incremental `additional_tools` items and preserves cached input tokens (if the endpoint rejects multiple `additional_tools` items, keep the capability guarded and document the live probe evidence).

### Cross-provider support matrix

| Provider / Runtime | Layer 0 (Bounded Directory + Hints) | Layer 1A (`exec` `mcp.*`, 0 top-level schemas) | Layer 2 (Native Deferral / Incremental) | Code Mode OFF fallback |
| --- | --- | --- | --- | --- |
| **Anthropic Messages (Claude 4.5+)** | Yes | Yes (BM25 + `mcp.*`) | Existing native `defer_loading` + `tool_search` | Native `tool_search` |
| **Claude Code CLI** | Yes | Yes (BM25 + `mcp.*`) | **New:** `SupportsToolDeferral` + CLI `ToolSearch` | CLI `ToolSearch` |
| **OpenAI Responses (API key, GPT-5.4+)** | Yes | Yes (BM25 + `mcp.*`) | **New:** `namespace` + `defer_loading` + client `tool_search` | Native `tool_search` |
| **OpenAI Codex / ChatGPT Sub (`codex:gpt-6.2-sol`)** | Yes | **Primary:** Yes (0 top-level schemas, 100% KV cache) | **New:** Incremental `additional_tools` on `useResponsesLite` | Selective `alta mcp tool search/call` or `activate <id>/<tool>` + incremental `additional_tools` |
| **OpenAI Chat / Local `llama.cpp` (GLM, Qwen) / OpenRouter / DeepSeek / Kimi / MiniMax / ZAI / Alibaba / Xiaomi** | Yes | **Primary:** Yes (0 top-level schemas, 100% KV cache) | N/A (protocol limitation) | Selective `alta mcp tool search/call` or `activate <id>/<tool>` |
| **Google Gemini / Mistral / xAI / Copilot Direct** | Yes | **Primary:** Yes (0 top-level schemas, 100% KV cache) | N/A (no wire deferral yet) | Selective `alta mcp tool search/call` or `activate <id>/<tool>` |
| **Codex CLI / ACP / Copilot SDK harnesses** | Yes | Yes (`exec` bridged via `NestedToolInvoker`) | Harness-managed (verified `Scripts` excluded) | `alta mcp tool search/call` or `activate <id>/<tool>` |

## Execution phases

Each implementation phase is delegated to a `codex:gpt-6.3-astra@xhigh` sub-session in its own git worktree, then integrated onto `main`, reviewed, tested (`-c Debug` while Release Desktop runs), and its worktree/branch cleaned up.

### Phase 0 — Plan review & finalization
- [ ] Commit first draft of this plan on `main`.
- [ ] Delegate read-only review/improvement of this plan to `codex:gpt-6.3-astra@xhigh` with full context (#620, csharp-sdk#2092, Codex/OpenCode findings, Layer 1A choice).
- [ ] Review proposals, refine this plan, set status `in-progress`, and commit updated plan.

### Phase 1 — Cache metadata & Layer 0 (Bounded MCP directory + capability-aware prompt hints)
- [ ] Add backward-compatible `OutputSchema` and `ReadOnly` to `McpCachedTool` in `McpToolListCache.cs` and hydrate in `McpRuntimeService.cs`.
- [ ] Add `HasCodeMode`, `ProviderDefersTools`, and `SandboxMcpServers` to `PluginSystemPromptContext` and wire them in `PluginOrchestrationBridge`.
- [ ] Upgrade `McpPlugin.CreatePromptDiscoveryAsync` with deterministic, sandbox-filtered, space-filtered, bounded summaries (`<=250` chars/server, `<=4 KB` total) and capability-aware discovery hints (Code Mode on, native deferral, fallback when both off).
- [ ] Add unit tests covering cache round-trip (`ReadOnly`/`OutputSchema`), backward compatibility with old cache JSON, summary truncation & 4 KB budget, `InstructionsScope` isolation, sandbox filtering, and all three prompt-hint modes.

### Phase 2 — Layer 1A (Code Mode universal progressive MCP discovery + BM25 + hints)
- [ ] Extend `McpPlugin.CreateCachedToolsAsync` to emit unactivated cached MCP tools with `Exposure = AgentToolExposure.Scripts` when `!ProviderDefersTools && HasCodeMode` (respecting `SandboxMcpServers`, `SpaceId`, `McpApps.IsVisibleToModel`, and explicit `StaysLoaded`), without injecting full 16 KB/48 KB server instructions into the developer prompt.
- [ ] Attach scoped server instructions / group summaries so `codemode.help({ path: "mcp" })` shows compact server summaries and `codemode.help({ path: "mcp.<server>" })` shows full scoped server instructions + tool list.
- [ ] Upgrade `CodeModeDiscovery.Search` to field-weighted BM25 (camelCase/snake_case tokenization, field weights, exact/prefix boost, brevity tiebreaker, `"Did you mean?"` and uncached-server guidance on misses).
- [ ] Add cold-cache same-turn registration: `alta mcp tool search --server <id>` populates `McpToolListCache` and registers `AgentToolExposure.Scripts` tools on `runTools` when Code Mode is active (zero top-level schema changes).
- [ ] Update static prompt hints in `CodeModeToolFactory.ExecDescriptionStart` and `SystemPromptBuilder.CodeModeGuidance` / `CodeModeGuidanceWithoutSubAgents`.
- [ ] Verify host parity across Desktop, `altacli` (`CliHost` / `HeadlessAltaTools`), TUI, and Automations.
- [ ] Add comprehensive unit & integration tests (zero top-level MCP schemas on non-deferring provider with Code Mode on; `codemode.search` BM25 ranking; `codemode.help` / `codemode.describe` / `mcp.<server>.<tool>` lazy connection & invocation; sandbox/space enforcement; cold-cache same-turn discovery; TUI build & tests).

### Phase 3 — Layer 2a (Claude Code native deferral & harness exposure audit)
- [ ] Set `SupportsToolDeferral = true` on `ClaudeCodeModelProviderRuntime` and implement `IModelProviderToolDeferral` on `ClaudeCodeTurnExecutor`.
- [ ] Exclude `Spec.SearchesDeferredTools` and `AgentToolExposure.Scripts` in `ClaudeCodeSession.SetExposedTools`; set `anthropic/alwaysLoad: true` for `AlwaysLoadedTools` and non-deferred tools in `ClaudeCodeSession.Requests.cs` while keeping deferred MCP tools deferrable by CLI `ToolSearch`.
- [ ] Audit & add tests for `CodexCliSession`, `AcpAgentSession`, and `CopilotSdkToolBridge` confirming `AgentToolExposure.Scripts` tools are never exposed top-level while working inside `exec`.
- [ ] Add unit tests in `ClaudeCodeSessionTests` / `ClaudeCodeTurnExecutorTests` covering deferred MCP tool exposure, `tool_search` exclusion, `anthropic/alwaysLoad` gating, and deterministic ordering.

### Phase 4 — Layer 2b (OpenAI Responses native `tool_search` + Codex subscription incremental `additional_tools`)
- [ ] Add `AgentToolDeferral.IsOpenAIModelWithToolSearch` and update `AgentToolDeferral.IsSupported` for official OpenAI Responses (`gpt-5.4+`, never `CodexSubscription`).
- [ ] Implement `IModelProviderToolDeferral` on `OpenAIResponsesTurnExecutor` with grouped `namespace` + `defer_loading: true` tool serialization, `{"type": "tool_search", "execution": "client"}`, streaming/completed `tool_search_call` mapping, and `tool_search_output` coalesced namespace serialization.
- [ ] Implement cache-preserving incremental `additional_tools` deltas in `CodexResponsesLiteRequestBuilder` / `OpenAIResponsesTurnExecutor` when new tools are added mid-conversation on `useResponsesLite` models.
- [ ] Add thorough unit & recorded-wire tests (request serialization, streaming `tool_search_call` handling, `tool_search_output` serialization, provider-switch replay Anthropic <-> OpenAI <-> Chat Completions, `CodexSubscription` never sends `tool_search`, incremental `additional_tools` prefix stability).

### Phase 5 — Live benchmarking & cross-provider verification (`codex:gpt-6.2-sol@high`)
- [ ] Run isolated benchmarks via `altacli run --isolated` with `codex:gpt-6.2-sol@high` against a realistic Roslynk-scale (~28 tool) C# MCP server fixture:
  - Measure input tokens on `"1+1="`: before (inactive), eager activation (all 28 tools), and after (Layer 0 + Layer 1A cached).
  - Measure C# semantic query behavior: verify `codex:gpt-6.2-sol@high` chooses `exec` -> `codemode.search`/`help`/`describe` -> `mcp.<server>.<tool>` instead of falling back to `grep`, and verify KV cache hit rate across turns.
  - Verify Code Mode OFF fallback (`alta mcp tool search` + selective `activate <id>/<tool>` or `tool call`) and verify incremental `additional_tools` acceptance on `codex:gpt-6.2-sol@high`.
- [ ] Exercise other available providers (e.g., Anthropic / Claude Code / local llama if running) and verify zero regressions.
- [ ] Tune prompt hints or BM25 weights if benchmark telemetry reveals any friction.

### Phase 6 — Documentation, full verification, push, issue #620 & CI
- [ ] Update developer & user documentation: `doc/mcp.md`, `doc/providers.md`, `site/docs/plugins/mcp.md`, `site/docs/sessions/code-mode.md`, `site/docs/search.md` (concise end-user style in `site/docs/`).
- [ ] Run full build & verification: `dotnet build -c Debug`, parallel `dotnet test -c Debug --no-build` and `npm test`, `lunet build`, plus WSL Linux test precheck for affected test projects.
- [ ] Mark this plan `done` (`alta plan status 2026-12-13-progressive-tool-discovery done`) and clear sticky notes.
- [ ] Push `main` to `origin`, post detailed summary + benchmark evidence on [#620](https://github.com/CodeAlta/CodeAlta/issues/620) (with CodeAlta attribution footer), and close `#620`.
- [ ] Watch CI via `alta job start` (`gh run watch <id> --exit-status`) and fix any failures until CI is green.

## Risks & open questions for plan review

1. **Cold cache vs background warmup:** Should `McpPolicyOptions.ConnectOnStartup` (currently unused) remain unused to avoid surprise stdio process spawns / OAuth popups on session start, relying instead on cache-on-first-list + same-turn script registration via `alta mcp tool search --server <id>`? Or should non-OAuth local servers ever warm in the background?
2. **`StaysLoaded` under Layer 1A (`!ProviderDefersTools && HasCodeMode`):** Under default `direct_exposure = "auto"`, `StaysLoaded` is `false` for all tools, so 0 schemas are loaded eagerly. If a user explicitly sets `direct_tools = ["foo"]` or `direct_exposure = "all"`, should Layer 1A honor `StaysLoaded` (eagerly loading those specific tools up to `DirectToolThreshold` even on non-deferring providers), or keep all unactivated cached tools script-only until explicitly activated?
3. **Incremental `additional_tools` on `useResponsesLite`:** Does the ChatGPT/Codex Responses Lite endpoint reliably accept multiple `additional_tools` developer items at different offsets in `input` (as `codex-rs` sends), and how should replay state survive session reload without breaking prefix stability?
4. **Tool name / namespace collisions in `mcp.*`:** If two MCP servers sanitize to the same JS identifier (e.g., `my-server` and `my_server`) or a server has tools with colliding sanitized names, how should `ToolScriptBinding` and `CodeModeDiscovery` disambiguate them cleanly?
5. **Claude Code `tools/list` size:** If a user has 10 cached MCP servers (200+ tools), exposing all cached deferred tools through the `codealta` MCP bridge to Claude Code CLI — does Claude Code's built-in `ToolSearch` defer them smoothly with zero context cost, or is there an upper bound / threshold where `codealta`'s `tools/list` response should cap or warn?
6. **Prompt length / discoverability balance:** Is 250 chars/server + 4 KB total the right budget for Layer 0 summaries, and are the `# Code Mode` + `MCP servers` hints concise enough not to distract models on unrelated prompts (`"1+1="`) while strong enough to steer models away from `grep` when an MCP server like Roslynk fits?
