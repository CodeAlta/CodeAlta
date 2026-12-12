---
title: Native audio input support and Codex/OpenAI endpoint improvements
status: in-progress
created: 2026-12-12
summary: Adds transport-aware end-to-end audio input support (capability detection, strict container validation, URI-aware compaction and budgeting, confidential boundary, Desktop CSP & preview, and provider wire serialization) and upgrades CodeAlta's Codex CLI plugin (`0.177.3`) and OpenAI/Codex endpoints while remaining strictly compliant with OpenAI's Sign in with ChatGPT token-sharing limitations.
---

# Native audio input support and Codex/OpenAI endpoint improvements

This plan upgrades CodeAlta to support **GPT-6.3 Astra** and **Codex CLI `rust-v0.177.3`** across three self-contained slices, revised to incorporate every High/Medium finding from the [`codex:gpt-6.3-astra@high` plan review](session:01a269a8-404d-7fed-b98b-c7a7509c080e) and OpenAI compliance requirements:

1. **Slice 1** — Upgrade pinned Codex app-server (`0.175.0` → `0.177.3`), regenerate `CodeAlta.CodexAppServer`, and improve `CodeAlta.Plugin.CodexCli` (`FastMode` via `ServiceTierForTurn`, image-generation MIME/failure/input-path polish, MCP/dynamic audio rendering, spend-limit error classification).
2. **Slice 2** — Add transport-aware end-to-end audio input support across `CodeAlta.Agent`, `CodeAlta.Orchestration`, and Desktop Frontend (`AgentAudioInputCapability`, `AgentProviderProfile.SupportsAudioInput`, `AgentAudioMediaTypes` public helpers, `AgentAudioInputs`, strict container detection, URI-aware compaction/token estimation/64 MiB combined audio budgeting, confidential boundary, Desktop CSP `media-src` & `<audio>` preview).
3. **Slice 3** — Wire audio inputs into eligible providers (`CodeAlta.Plugin.CodexCli` using Codex's own sign-in, and OpenAI Platform API Responses / Chat Completions) while **explicitly keeping direct Sign in with ChatGPT token-sharing audio disabled and compliant**, plus Codex/OpenAI endpoint improvements (discovery, static catalog with per-model windows, `OpenAI 2.15.0` `ResponseContentPart` `$.data`/`$.format` patch removal, gated `search_content_types: ["text", "image"]`, non-retryable audio/spend-limit error handling, and 5-minute WebSocket fallback cooldown).

---

## 1. Compliance & Architecture Guardrails

1. **No Codex CLI spoofing on direct OpenAI endpoints**: CodeAlta must never identify itself as Codex CLI or send Codex-internal headers (such as `x-openai-internal-codex-responses-lite`) or private WebSocket `client_metadata` on direct OpenAI or Sign in with ChatGPT token-sharing routes.
2. **Transport-gated audio eligibility (OpenAI Sign in with ChatGPT Preview Limitations)**:
   - **`codex-cli` (Codex's own ChatGPT sign-in)**: Audio **enabled** when `model/list` advertises `"audio"` in `inputModalities` (sets `AgentProviderProfile.SupportsAudioInput = true`).
   - **Direct `codex` subscription (`provider.CodexSubscription is not null`, Sign in with ChatGPT token-sharing)**: Audio **explicitly disabled** (`AgentProviderProfile.SupportsAudioInput = false`, plus explicit `supportsAudioInput = false` on discovered and static models so `models.dev` enrichment cannot re-enable it).
   - **Direct OpenAI Platform API (`provider.CodexSubscription is null`)**: Audio **enabled** for models that advertise `"audio"` in `inputModalities` / capabilities (`AgentProviderProfile.SupportsAudioInput = true`).
   - **OpenAI Chat Completions (`OpenAIChatTurnExecutor`)**: Serialize `audio/wav` and `audio/mpeg` via `ChatMessageContentPart.CreateInputAudioPart`; emit an explicit text note rather than `CreateFilePart` for unsupported audio formats.
   - **All other providers**: Require both `AgentProviderProfile.SupportsAudioInput == true` and `AgentAudioInputCapability.Read(model) == true`.
3. **No native video modality/generation in Codex CLI**: Keep `InputModality` strictly to `text`, `image`, `audio`. Do not auto-classify `.mp4` or video-only `.webm` as audio.
4. **Explicitly out of scope**: ChatGPT `/backend-api/files` (`sediment://`) uploads, standalone `alpha/search`, ChatGPT Apps/Search MCP connectors, Realtime Voice, Codex Cloud threads, `ultra` (internal `multi_agent_v2`), `persistent`/`goals`, and unofficial ChatGPT subscription `/images/*` calls.
5. **Build configuration**: `bin/Release/net11.0/alta.exe` runs on this checkout, so all local builds and tests must use `-c Debug`.

---

## 2. Slice 1 — Codex App-Server `0.177.3` Upgrade & `CodeAlta.Plugin.CodexCli` Improvements

### Checklist
- [x] **1.1 Bump pinned Codex release to `0.177.3` & regenerate protocol**
  - Update [CodexPinnedRelease.cs](src/CodeAlta.CodexAppServer/CodexPinnedRelease.cs) to `Version = "0.177.3"` with exact sizes and SHA-256 digests for all 6 `codex-app-server-package-<target>.tar.gz` assets from `rust-v0.177.3`:
    - `aarch64-apple-darwin`: `135_286_555`, `b3ac37367b48c7388b6814827e41089ab5dc65b44999e690de85b81f8df90084`
    - `x86_64-apple-darwin`: `146_585_570`, `424be3b183cdb13bbe539de8dd28e568c614d2708d1e122ae62b8da1bd4a08a3`
    - `aarch64-unknown-linux-musl`: `148_117_486`, `cce9f4fa29922d3444a7de1171368f2dc3dfd659cf733018bb09b5ac88c6c172`
    - `x86_64-unknown-linux-musl`: `146_491_059`, `1a60babf6e4b62981a2e67e95c4404b2263a4c2b1ca4e5c5e6aa65108993b81d`
    - `aarch64-pc-windows-msvc`: `150_628_136`, `97392dd949fc3d852e845c5d0e72c41a51e2330e48f60f2fd3f5501646045c62`
    - `x86_64-pc-windows-msvc`: `162_949_419`, `2dd369cfcba5c45c9eac0e7190f470725a5583643e131830968d39d656a39943`
  - Regenerate `src/CodeAlta.CodexAppServer/generated` using `CodeAlta.CodexAppServer.Generator` (`-c Debug`) against `C:\code\codex` at `rust-v0.177.3`. Ensure all new/deleted `.gen.cs` files are clean.
  - Update pinned version reference in [setup.md](site/docs/model-providers/setup.md) and check for stale `0.175.0` mentions across `src/`, `doc/`, `site/`.
- [x] **1.2 Wire `FastMode` (`ServiceTierForTurn`) in `CodeAlta.Plugin.CodexCli`**
  - In [CodexCliModels.cs](src/CodeAlta.Plugin.CodexCli/CodexCliModels.cs):
    - Read `model.ServiceTiers` (checking `"priority"`) and legacy `model.AdditionalSpeedTiers` (checking `"fast"`).
    - Record `capabilities["serviceTiers"]` when present.
    - Set `AgentModelInfo.FastMode = false` when `"priority"` (or legacy `"fast"`) is advertised, and `null` otherwise (do NOT show `FastMode = true` by default from `defaultServiceTier`, since app-server does not automatically select it).
    - Keep service-tier and modality discovery on `model/list` (keep `models_cache.json` strictly for context windows).
  - In [CodexCliSession.cs](src/CodeAlta.Plugin.CodexCli/CodexCliSession.cs) (`StartTurnAsync`) AND [CodexCliStandaloneTurn.cs](src/CodeAlta.Plugin.CodexCli/CodexCliStandaloneTurn.cs):
    - Pass `ServiceTierForTurn = request.FastMode switch { true => "priority", false => "default", null => null }` on `TurnStartParams` (never mutate thread `serviceTier` or steer requests).
- [x] **1.3 Polish Image Generation & Multimodal Tool Results in `CodexCliToolCalls`**
  - In [CodexCliToolCalls.cs](src/CodeAlta.Plugin.CodexCli/CodexCliToolCalls.cs):
    - In `GeneratedImage(...)`: detect MIME type from file content magic bytes (PNG/JPEG/GIF/WebP) with extension fallback instead of hardcoding `"image/png"`.
    - In `Result(...)` for `ImageGenerationThreadItem`: format `ImageGenerationFailure` fields (`Type`, `LimitId`, `ResetsAt` as present in the regenerated `0.177.3` schema) cleanly with a sensible generic fallback.
    - In `Map(...)` for `ImageGenerationThreadItem`: include `transparent_background` when true and preserve `input_images` source paths verbatim (do NOT locally resolve `LegacyAppPathString` with `Full(...)`).
    - In `RenderContent(McpToolCallResult?)`: handle `"audio"` content blocks cleanly (`"[audio]"`) instead of dumping raw base64 JSON.
    - In `DynamicToolCallThreadItem` result rendering: summarize `inputImage` (`"[image]"`) and `inputAudio` (`"[audio]"`) items instead of serializing raw base64 JSON payloads.
- [x] **1.4 Update `CodexCliFailures.FromTurnError` error classification**
  - In [CodexCliModels.cs](src/CodeAlta.Plugin.CodexCli/CodexCliModels.cs): map `"apiKeySpendLimitExceeded"`, `"projectSpendLimitExceeded"`, and `"organizationSpendLimitExceeded"` to `AgentFailureKind.QuotaExhausted` (alongside `usageLimitExceeded` / `sessionBudgetExceeded`). Keep `flexUnavailable` → `Unavailable` and invalid audio (`BadRequest` / `Other`) non-retryable with its actionable message.
- [x] **1.5 Tests for Slice 1**
  - Add/update tests in `CodeAlta.Tests` covering `CodexPinnedRelease` (`0.177.3`), `CodexCliModels` (`FastMode`, `serviceTiers`, `additionalSpeedTiers`, `inputModalities` with `"audio"`, spend-limit failure classification), `CodexCliSession` & `CodexCliStandaloneTurn` (`ServiceTierForTurn`), and `CodexCliToolCalls` (image MIME detection for PNG/GIF/WebP/JPEG, `ImageGenerationFailure` formatting, preserved `input_images` source paths, MCP & dynamic audio rendering).

---

## 3. Slice 2 — End-to-End Transport-Aware Audio Support (Core, Orchestration, Desktop UI)

### Checklist
- [x] **2.1 Public Audio Capability & Media-Type Helpers (`CodeAlta.Agent`)**
  - Add `public static class AgentAudioInputCapability` (mirroring [AgentImageInputCapability.cs](src/CodeAlta.Agent/AgentImageInputCapability.cs)):
    - Reads explicit boolean keys (`supportsAudioInput`, `audioInput`, `supportsAudio`) first — explicit `false` always wins over `inputModalities` / `models.dev` enrichment!
    - Otherwise reads `"audio"` from `inputModalities` / `input_modalities` (handling `IEnumerable<string>`, `IEnumerable<object?>`, and `JsonElement` arrays).
  - Add `public bool SupportsAudioInput { get; init; }` (default `false`) to `AgentProviderProfile` in [ModelProviderRuntimeDescriptor.cs](src/CodeAlta.Agent/Runtime/ModelProviderRuntimeDescriptor.cs).
  - Add `public static class AgentAudioMediaTypes` in `CodeAlta.Agent` (so plugins like `CodeAlta.Plugin.CodexCli`, which are not friend assemblies of `CodeAlta.Agent`, can reuse canonical MIME normalization and detection cleanly without duplicating logic):
    - Canonical types matching Codex CLI: `audio/wav` (`.wav`), `audio/mpeg` (`.mp3`), `audio/mp4` (`.m4a`), `audio/webm` (`.webm`), `audio/ogg` (`.ogg`).
    - `Normalize(string? mediaType)` (handles aliases `audio/x-wav`, `audio/wave`, `audio/vnd.wave`, `audio/mp3`, `audio/m4a`, `audio/x-m4a`), `IsAudio(string? mediaType)`, `Extension(string? mediaType)`, `TryDetect(ReadOnlySpan<byte> content, string? fileName)`, and `TryEstimateWavDurationSeconds(ReadOnlySpan<byte> content, out double seconds)` (including unknown-length streamed WAV headers using complete frames, matching Codex `56079cced2`).
    - **Strict container validation** (never misclassify images or video):
      - WAV: `RIFF` + `WAVE` (distinct from WebP `RIFF` + `WEBP`; image detection stays BEFORE audio in `AgentAttachedFiles.FindMediaType`).
      - MP3: valid `ID3` header followed by MPEG audio frame sync, or valid MPEG Layer III frame header (not arbitrary `0xFF 0xE0` bytes).
      - M4A: requires `.m4a` extension AND ISO BMFF `ftyp` box at offset 4 (never auto-classify `.mp4` video as audio).
      - OGG: `OggS` magic AND audio codec header (`OpusHead`, `\x01vorbis`, or `\x7fFLAC`) in initial bytes.
      - WebM: EBML magic `1A 45 DF A3` AND audio-only evidence (contains `A_OPUS` or `A_VORBIS` codec ID and NO `V_` video codec ID in header bytes, with `.webm` extension).
- [x] **2.2 `AgentAudioInputs`, `AgentAttachedFiles` & `AgentSession` (`CodeAlta.Agent`)**
  - Add `internal static class AgentAudioInputs` + `AgentAudioInputCache` (mirroring [AgentPdfInputs.cs](src/CodeAlta.Agent/Runtime/AgentPdfInputs.cs)):
    - Limits:
      - Uploaded prompt attachments remain bounded by `AgentAttachedFiles.MaximumBytes` (20 MiB).
      - Inline Responses data-URL cap: `MaximumInlineDataUrlBytes = 50L * 1024 * 1024` (~37.5 MiB raw bytes after base64 + `data:<mime>;base64,` prefix).
      - Maximum clip duration: `MaximumDurationSeconds = 20 * 60` (20 minutes) — reject confirmed overlong WAV recordings with a clear note rather than sending invalid audio.
      - Combined hydrated audio budget: `MaximumCombinedHydratedBytes = 64L * 1024 * 1024` at 24 kHz mono PCM16 (48,000 bytes/sec; ~1,398s total). Unknown-duration non-WAV clips reserve a full recording budget unless duration is known.
    - `AcceptsAudio(AgentModelInfo? model, AgentProviderProfile? profile)` requires `profile?.SupportsAudioInput == true && AgentAudioInputCapability.Read(model) == true`.
    - `Resolve(messages, model, profile, cache, asText)`:
      - Resolves `AgentMessagePart.Uri` audio references when `!asText && AcceptsAudio(model, profile)`: validates file existence, encoded data-URL limit (<= 50 MiB), strict container format, and WAV duration (<= 20 min); enforces the combined 64 MiB hydrated budget across the conversation (keeping newest / current-turn recordings and omitting older ones with a clear placeholder); caches read+base64 per run.
      - When `!AcceptsAudio(model, profile)` or `asText`: returns a clear `AgentMessagePart.Text` fallback (`File: <path> (this model does not accept audio input)` / `(audio omitted in confidential mode)`).
  - Update [AgentAttachedFiles.cs](src/CodeAlta.Agent/Runtime/AgentAttachedFiles.cs):
    - Keep PDF and image detection BEFORE audio detection in `FindMediaType`.
    - Return canonical audio extension in `Extension(mediaType)` so session-owned copies keep `.wav`/`.mp3`/`.m4a`/`.webm`/`.ogg`.
    - Map audio `AgentInputItem.LocalFile` in `Map(...)` to `new AgentMessagePart.Uri(file.Path, canonicalMime, name)`.
  - Update [AgentSession.cs](src/CodeAlta.Agent/Runtime/AgentSession.cs):
    - Map `@file` (`AgentInputItem.File` without `LineRange`) when `AgentAudioInputs.IsAudio(file)` and rooted path → `AgentMessagePart.Uri(file.Path, canonicalMime, file.DisplayName)`.
    - Wire `AgentAudioInputs.Resolve(..., _audioInputs, asText: ...)` alongside `AgentPdfInputs.Resolve` on BOTH request paths ([line 2894](src/CodeAlta.Agent/Runtime/AgentSession.cs#L2894) and [line 4216](src/CodeAlta.Agent/Runtime/AgentSession.cs#L4216)) and clear `_audioInputs` at run end.
    - Verify retained history ([line 4439](src/CodeAlta.Agent/Runtime/AgentSession.cs#L4439)) and active-run preservation ([lines 5156–5175](src/CodeAlta.Agent/Runtime/AgentSession.cs#L5156-L5175)) treat audio references identically to images/media so compacted/pruned audio is never resurrected.
- [x] **2.3 URI-Aware Audio Compaction, Token Estimation & Confidential Boundary (`CodeAlta.Agent`)**
  - [AgentMediaCompaction.cs](src/CodeAlta.Agent/Runtime/Compaction/AgentMediaCompaction.cs):
    - Add `IsAudio(string? mediaType)`.
    - Prune **both** inline `AgentMessagePart.Data` (audio) AND stored `AgentMessagePart.Uri` (audio) references in `ContainsPrunableInlineImages` / `PruneInlineImages` (replacing them with `[Audio attachment omitted from retained context: <name>; mediaType=<mime>; ...]`), so old audio references in `_conversation` do NOT survive pruning and rehydrate on later turns!
  - [AgentTokenEstimator.cs](src/CodeAlta.Agent/Runtime/Compaction/AgentTokenEstimator.cs):
    - Estimate **both** `AgentMessagePart.Data` (audio) AND `AgentMessagePart.Uri` (audio, probing file length / WAV header safely without loading huge files):
      - For valid WAV: `ceil(durationSeconds * 10)` tokens (24 kHz mono PCM16 @ 10 tok/s, matching Codex).
      - For unknown-duration non-WAV audio: reserve a conservative budget (avoid the misleading low compressed-byte estimate; cap cleanly at `12_000` tokens = 20 min @ 10 tok/s, or a bounded estimate scaled by size without exceeding `12_000`).
  - [ProviderBoundaryTurnExecutor.cs](src/CodeAlta.Agent/Runtime/ProviderBoundaryTurnExecutor.cs):
    - Handle BOTH `AgentMessagePart.Data` and `AgentMessagePart.Uri` with audio media types in `WithoutImages(...)`, emitting `[Audio not sent(: <name>). This session is confidential, and audio cannot be pseudonymized: ask the user for its text if you need it.]` (never include data URLs or host paths!).
    - Update `EnsureNoBinaryContent` error text for audio parts.
- [x] **2.4 Desktop CSP & Frontend Audio Attachment Polish (`src/CodeAlta`)**
  - [neoastra.json](src/CodeAlta/neoastra.json#L23): add `media-src 'self' data:;` to CSP (do NOT broaden `default-src`).
  - [AppIcon.tsx](src/CodeAlta/frontend/src/AppIcon.tsx) & [PromptImageAttachments.tsx](src/CodeAlta/frontend/src/PromptImageAttachments.tsx):
    - Add/use an audio file icon in `fileIcon(...)` (extending the return-type union cleanly) for `mediaType.startsWith("audio/")`.
    - In `ImageDialog`, when `image.mediaType.startsWith("audio/")`, render `<audio controls preload="metadata" src={`data:${canonicalOrRawMime};base64,${image.base64}`} />` (no autoplay) alongside the media facts.
  - [promptImages.ts](src/CodeAlta/frontend/src/promptImages.ts): normalize browser-reported audio MIME aliases (`audio/x-wav`, `audio/mp3`, `audio/x-m4a`, etc.) and infer audio MIME from extension when the browser reports empty/generic MIME on `.wav`/`.mp3`/`.m4a`/`.ogg` files.
  - Keep audio as `LocalFile` in Orchestration/Fleet/History — do NOT widen `PromptImagesService` image-reading RPC for arbitrary audio paths.
- [x] **2.5 Tests for Slice 2**
  - Unit tests in `CodeAlta.Tests`:
    - `AgentAudioMediaTypesTests` (positive tests for WAV/streamed WAV/MP3/M4A/OGG/WebM-audio; negative fixtures for WebP, `.mp4` video, video-only WebM, malformed headers, renamed binary files).
    - `AgentAudioInputsTests` (capability + transport gating, 50 MiB data-URL cap, >20 min WAV rejection, 64 MiB combined budget pruning oldest first, cache reuse + stamp invalidation, confidential `asText` mode).
    - Session integration test: send audio → second turn → compact → reload → confirm omitted audio URI is not rehydrated.
    - `AgentMediaCompactionTests`, `AgentTokenEstimatorTests`, `ProviderBoundaryTests` for audio `Uri` and `Data`.
  - Frontend tests (including real short WAV playback test under production CSP / `PromptImageAttachments` / `promptImages.ts`).

---

## 4. Slice 3 — Eligible Provider Audio Wiring & Codex/OpenAI Endpoint Improvements

### Checklist
- [x] **3.1 Wire Audio Input in `CodeAlta.Plugin.CodexCli`**
  - In [CodexCliModelProviderRuntime.cs](src/CodeAlta.Plugin.CodexCli/CodexCliModelProviderRuntime.cs): set `SupportsAudioInput = true` on `AgentProviderProfile` and update probe capabilities description (since `codex-cli` uses Codex's own sign-in, not Sign in with ChatGPT token-sharing).
  - In [CodexCliPrompts.cs](src/CodeAlta.Plugin.CodexCli/CodexCliPrompts.cs):
    - Map `AgentMessagePart.Data` when `AgentAudioMediaTypes.IsAudio(data.MediaType)` → `new UserInput.AudioUserInput { Url = $"data:{AgentAudioMediaTypes.Normalize(data.MediaType)};base64,{data.Base64Data}" }`.
    - Do **NOT** pass unresolved `AgentMessagePart.Uri` as `LocalAudioUserInput` (avoids bypassing resolution/confidentiality/size/sandbox checks).
- [x] **3.2 Discovery, Static Catalog & Explicit Subscription Audio Gate (`CodeAlta.Agent.OpenAI`)**
  - In [CodexSubscriptionModelDiscoveryClient.cs](src/CodeAlta.Agent.OpenAI/Codex/CodexSubscriptionModelDiscoveryClient.cs):
    - Parse `InputModalities`, `WebSearchToolType` (`web_search_tool_type`), and `DefaultServiceTier` (`default_service_tier`).
  - In [OpenAIProviderSdkFactory.cs](src/CodeAlta.Agent.OpenAI/OpenAIProviderSdkFactory.cs):
    - Set `AgentProviderProfile.SupportsAudioInput = provider.CodexSubscription is null` (enabled on OpenAI Platform API; **disabled** on direct Sign in with ChatGPT token-sharing).
    - For Codex subscription discovered models (`CreateModelInfo`): explicitly set `capabilities["supportsAudioInput"] = false`, strip `"audio"` from `inputModalities` (or prevent `models.dev` enrichment from enabling audio on subscription models), and store `webSearchToolType` when present.
    - For Platform API discovery (`ListModelsAsync` at [line 222](src/CodeAlta.Agent.OpenAI/OpenAIProviderSdkFactory.cs#L222)): ensure `models.dev` `inputModalities` enrichment flows cleanly so Platform API audio-capable models report audio support.
  - In [CodexSubscriptionModelCapabilities.cs](src/CodeAlta.Agent.OpenAI/Codex/CodexSubscriptionModelCapabilities.cs):
    - Expose `WebSearchSupportsImage` (`webSearchToolType == "text_and_image"`).
  - In [CodexSubscriptionStaticModelCatalog.cs](src/CodeAlta.Agent.OpenAI/Codex/CodexSubscriptionStaticModelCatalog.cs):
    - Refresh static fallback catalog with per-model `ContextWindow` and `MaxContextWindow` (instead of a single shared 400k constant): `gpt-6.3-astra` (272k/872k), `gpt-6.2-sol` (500k/872k), `gpt-6.2-astra` (272k/872k), `gpt-6.1-sol` (500k/872k), `gpt-6.1-terra` (500k/872k), `gpt-6-astra` (272k/872k), `gpt-6-sol` (272k/872k), `gpt-6-luna` (272k/872k), plus recent `gpt-5.6-*` / `gpt-5.5` / `gpt-5.4` entries.
    - Set `supportsAudioInput = false` explicitly on all static subscription models, and set `webSearchToolType = "text_and_image"` on models that support it.
  - Check [OpenAITextVerbosity.cs](src/CodeAlta.Agent.OpenAI/OpenAITextVerbosity.cs) for `gpt-6.*` default verbosity alignment.
- [x] **3.3 Correct `input_audio` Wire Serialization (`CodeAlta.Agent.OpenAI`)**
  - In [OpenAIResponsesTurnExecutor.cs](src/CodeAlta.Agent.OpenAI/OpenAIResponsesTurnExecutor.cs) (`TryCreateInputContentPart(AgentMessagePart.Data, ...)`):
    - Branch for `AgentAudioMediaTypes.IsAudio(mediaType)` **before** decoding base64!
    - Build `{"type":"input_audio","audio_url":"data:<canonical-mime>;base64,<base64>"}` via `Utf8JsonWriter`, deserialize via `ModelReaderWriter.Read<ResponseContentPart>(..., OpenAIContext.Default)`, and call:
      ```csharp
      contentPart.Patch.Remove("$.data"u8);
      contentPart.Patch.Remove("$.format"u8);
      ```
      so both `J` and `W` formats emit **only** `type` and `audio_url` (no stray `data:null` or `format:null`).
    - Enforce encoded data-URL length <= 50 MiB cleanly before sending.
  - In [OpenAIChatTurnExecutor.cs](src/CodeAlta.Agent.OpenAI/OpenAIChatTurnExecutor.cs):
    - For `audio/wav` → `ChatMessageContentPart.CreateInputAudioPart(bytes, ChatInputAudioFormat.Wav)`.
    - For `audio/mpeg` → `ChatMessageContentPart.CreateInputAudioPart(bytes, ChatInputAudioFormat.Mp3)`.
    - For other `audio/*` formats unsupported by Chat Completions → emit a clear `CreateTextPart("[Audio attachment omitted: Chat Completions supports only WAV and MP3 audio.]")` instead of silently sending `CreateFilePart`.
- [x] **3.4 Compliant OpenAI / Codex Endpoint Improvements (`CodeAlta.Agent.OpenAI`)**
  - **Hosted `web_search` `search_content_types`**: in [OpenAIResponsesTurnExecutor.cs](src/CodeAlta.Agent.OpenAI/OpenAIResponsesTurnExecutor.cs#L1655-L1662), when `modelCapabilities.WebSearchSupportsImage` is true, patch `$.search_content_types` to `["text", "image"]` on the hosted `web_search` tool (extend the opt-in live probe in `ChatGptPlanHostedToolsLiveProbeTests.cs` too).
  - **No Codex-internal headers**: explicitly keep `originator: codealta` and `User-Agent: CodeAlta/<ver>`; do **NOT** add `x-openai-internal-codex-responses-lite` or private WebSocket `client_metadata`.
  - **Error classification & retry policy**:
    - Add `api_key_spend_limit_exceeded`, `flex_unavailable`, and the audio validation codes (`audio_too_large`, `audio_too_short`, `invalid_audio`, `invalid_audio_data`, `invalid_audio_format`, `missing_audio_sample_rate`) to classification AND to `IsFatalResponsesStreamErrorCode` / `ContainsNonRetryableCodexSubscriptionLimitSignal` so deterministic errors and spend exhaustion are never retried as transient 429s.
    - When `audio_too_large` with exact message `"The combined audio input is too large."` is returned and prior turns contain inline audio, prune older eligible inline audio recordings once, invalidate continuation (`previous_response_id`), rebuild the request, and retry at most once (bounded; never loop on invalid single recordings).
  - **WebSocket fallback cooldown recovery**: replace the permanent sticky byte-valued WebSocket fallback dictionary at [OpenAIResponsesTurnExecutor.cs](src/CodeAlta.Agent.OpenAI/OpenAIResponsesTurnExecutor.cs#L42) with a timestamped 5-minute cooldown (matching Codex `9b2441946e`) so transient WebSocket failures recover automatically after cooldown.
  - **Streaming metadata resilience**: verify `safety_buffering_released` and unknown `response.metadata` events remain non-terminal in `CodexProtocolEventParser` / `OpenAIResponsesTurnExecutor`.
- [x] **3.5 Tests for Slice 3**
  - Unit tests covering:
    - `CodexCliPrompts` inline `UserInput.AudioUserInput` mapping (and verifying unresolved `Uri` does NOT emit `LocalAudioUserInput`).
    - Explicit `supportsAudioInput == false` on direct `codex` subscription even after `models.dev` enrichment, vs enabled on `codex-cli` and OpenAI Platform API.
    - `OpenAIResponsesTurnExecutor` `input_audio` exact JSON shape (`type` + `audio_url`, NO `data`/`format` nulls) in both `J` and `W` serialization, plus structural preservation through `CodexResponsesLiteRequestBuilder` and `ChatGptPlanRequestNormalizer`.
    - `OpenAIChatTurnExecutor` WAV/MP3 `CreateInputAudioPart` and text fallback for unsupported audio formats.
    - `web_search` `search_content_types: ["text", "image"]` gating.
    - Non-retryable audio & spend-limit error codes across HTTP, SSE `error`, `response.failed`, and wrapped WebSocket errors, plus bounded combined-audio-limit retry.
    - 5-minute WebSocket fallback cooldown recovery.

---

## 5. Verification, Integration & CI Plan

1. **Sequential Delegation to `codex:gpt-6.3-astra@high`**: Delegate Slices 1, 2, and 3 one at a time; inspect every diff, verify targeted `-c Debug` tests, update plan checkboxes, and commit each slice cleanly on `main` with dotnet-releaser prefixes and `Co-authored-by: CodeAlta <noreply@codealta.io>`.
2. **Full Local Verification (`Debug` configuration)**:
   - Single build: `dotnet build src -c Debug`
   - Parallel jobs via `alta job start`:
     - `dotnet test src -c Debug --no-build`
     - `npm test --prefix src/CodeAlta/frontend`
   - `lunet build` in `site/`.
   - WSL Ubuntu Linux test precheck (`dotnet test -c Release -p:NeoAstraBuildFrontend=false` in a temp clone) to catch any cross-platform path/case bugs before pushing.
3. **Push & Green CI**:
   - Push `main` to `origin`.
   - Watch GitHub Actions CI via `alta job start --command "gh run watch <id> --exit-status"`.
   - If macOS runner is unavailable/cancelled, restart once via `gh run rerun <id> --failed`.
   - Fix any failures or flaky tests and re-push until CI is completely green.
