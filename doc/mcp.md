# MCP support

MCP support is the built-in plugin `mcp` (`src/CodeAlta.Plugin.Mcp`), on the public plugin contracts like any other
(see [plugins](plugins.md)). It reads the configured servers, gives agents their tools progressively, runs the calls,
and contributes `alta mcp`. The window's pages (`mcpServers`, `mcpApps` and `skills` RPC services in
`src/CodeAlta/Desktop`) and the TUI dialog (`src/CodeAlta.Tui`) are presentations over its `McpManagementService` and
`McpRuntimeService`; reusable MCP code stays in the plugin, never in a frontend.

## Configuration: definitions and policy

Server definitions (how to start or reach a server) and policy (whether and how CodeAlta uses it) are kept apart:

| What | Files |
| --- | --- |
| Definitions written by CodeAlta | `<project>/.alta/mcp.json`, then `~/.alta/mcp.json` |
| Definitions of other tools, read only | `<project>/.mcp.json`, `.github/mcp.json`, `.vscode/mcp.json`; `~/.copilot/mcp-config.json` |
| Policy | `[plugins.mcp]` of `~/.alta/config.toml`, overlaid by the project's `config.toml` |

- **One definition per key.** A project comes before the user, and in a scope CodeAlta's file before the files of other
  tools. Other definitions of the key are reported as shadowed, never connected twice.
- **Other tools' files are theirs.** CodeAlta reads them leniently (comments, the bare `servers` root, VS Code
  variables translated by `McpExternalVariables`) and never writes them: saving such a server writes a definition of
  the same key to CodeAlta's file, which then comes first. A server whose value only VS Code can supply (`${input:…}`,
  an `envFile`, an unknown variable) is listed as not supported rather than started with a wrong value.
- **Policy never rewrites definitions.** Enabling a server or a tool changes only `config.toml`, through
  `McpPolicyWriter`, which edits the one line it owns and keeps comments. Definitions stay shareable with other tools.
- **Variables.** `${NAME}` and `${NAME:-default}` in command, arguments, folder, URL, environment and headers are
  resolved when the server starts; a missing one is a diagnostic, never the literal placeholder sent to a server.
  Folder placeholders (`${workspaceFolder}`, `${workspaceFolderBasename}`, `${userHome}`, `${pathSeparator}`, `${/}`)
  resolve at startup in both global and project `mcp.json` files without rewriting the file; `${workspaceFolder}` and
  `${workspaceFolderBasename}` require a project folder (`workspace_folder_required`) and isolate runtime and tool/skill
  caches per resolved folder.
- **Spaces.** `[plugins.mcp.servers.<key>] spaces` is read from the global file only, so a repository cannot widen a
  space. The space is checked before enablement and before any cached connection (`server_not_in_space`), for tools,
  activations, prompt and calls alike.

`McpConfigCache` keeps the parsed files and policy under the stamp of each file (existence, size, write time), shared
by runtimes, connections, commands and the prompt: every tool call and run start used to read and parse eight files.
A file written in the last three seconds is read again at each request, because coarse file times could hide a
second write of the same size; a file that cannot be read is never cached.

## Tools for agents

Exposure is progressive across every provider, so a session pays in context only for the tools it uses:

1. **Bounded directory in the prompt (`McpServerDirectory`):** the prompt lists the configured, policy-enabled, space-
   and sandbox-visible servers with the cached `ServerInfo` title and description, representative tool names and cache
   state (250 UTF-8 bytes per server, 4,096 total), without connecting to any server. OpenAI Responses namespaces use the
   same short summaries. Temporary sandbox restrictions hide disallowed servers without clearing session activations.
2. **Script-only tools in Code Mode (`AgentToolExposure.Scripts`):** when Code Mode (`exec`) is on and the provider does
   not defer tools natively, cached tools not loaded directly are offered only to scripts (`mcp.<server>.<tool>`), adding
   zero JSON schemas to the model's top-level tool list by default. `codemode.search` (identifier-aware BM25F) ranks tools using
   the server title and description, never its instructions. `codemode.describe` includes up to 2,048 UTF-8 bytes of instructions
   and points to `codemode.help({ path: "mcp.<server>" })` for the longer text and tool list. The server connects on
   first call. Direct model calls to script-only tools are rejected by `AgentSession`.
3. **Cold-cache discovery and explicit activation:** `alta mcp tool search --server <id>` indexes an uncached server's
   full eligible catalog into `McpToolListCache` and registers its tools as script-only for the next `exec` without
   journaling an activation or changing the model's tool list. Search and `alta mcp tool describe` return bounded
   instructions attributed to their servers. `alta mcp activate <server>|<server>/<tool>` (and
   `alta search load`) promotes absent, script-only, or deferred tools into direct model tools through host-wrapped
   `AgentRunTools.Promote` (preserving `PluginTool` sandbox and plugin-ownership checks) and journals the activation
   (`AgentRunTools.KeepLoaded`, `local.toolLoad`).
4. Each tool that passes policy (`enabled`, `allowed_tools`, `disabled_tools`) is an agent tool named
   `mcp__<server>__<tool>`, sanitized with a stable hash suffix on collision. Its MCP `inputSchema`, `outputSchema`, and
   `readOnlyHint` are preserved through `McpToolListCache`. A provider that cannot take part of a schema rewrites it
   when it builds its request, never the plugin for every provider. For example, a choice at the root of a schema
   (`anyOf`, `oneOf`, `allOf`), which the Anthropic API and Copilot refuse and Claude Code may skip, is merged into one
   object that keeps every argument (`AgentToolRootChoices`) by the Anthropic, Copilot and Claude Code providers only.

**Eager and deferred tools.** Cached tools marked direct by `direct_exposure`, `direct_tools` and `direct_tool_threshold`
(evaluated after sandbox filtering) are offered directly even without Code Mode. Providers with native tool search
(see [providers](providers.md)) also receive the remaining cached tools as deferred tools grouped by server.
Code Mode's `only` filter still applies to the model's tool list.

**Automatic activation.** The cached catalog selects whole servers from policy or the host after applying space,
sandbox and enablement rules, whether or not a listing exists. They are listed on the session's connections, outside
the budget for cached tools. `altacli run` checks required and requested servers on those same connections before
the first turn. Automatic activations belong to the run, not the journal: a resume re-evaluates them.

**The tool-list cache** (`McpToolListCache`, `~/.alta/cache/mcp/tools/`) keeps each listing (tools, input/output
schemas, read-only hints, visibility, UI resource URIs, and server metadata) in a file keyed by server and definition
fingerprint, with a variant of its start. Keeping distinct fingerprints in separate files lets parallel runs in
different folders with the same server key cache independently without overwriting each other. It keeps the names of
variables and headers, never their values. Search, the prompt directory, Code Mode discovery, and cached tool loading
read it without starting servers. The server title, description and instructions also require a matching definition file
and, for stdio, process identity.

## Runtime

`McpRuntimeService` runs stdio servers (the command with its environment) and HTTP/SSE servers, with startup and tool
timeouts, output bounds and finite diagnostics. Every request is bounded: no server can hang a turn or a command.

- **Connections belong to a session** (`McpSessionConnections`). A server may keep state between calls (a browser
  snapshot whose element ids the next call uses), and starting one costs seconds, so a session keeps its servers
  connected across calls and runs, one call at a time, closed after 15 idle minutes, after a call that failed to
  complete, and when the plugin stops. Sessions never share a server process: a stdio server gets the environment of
  the identity of its session's space, and that identity is part of the connection key. Commands without a session
  use a connection that ends with them.
- **Redaction.** Diagnostics, command output and dialogs redact URLs, headers, secret-like keys and arguments,
  exceptions and output. A 401 or 403 points to browser authorization or static headers.
- **OAuth.** HTTP servers that follow MCP authorization sign in through the browser with a loopback callback. Tokens
  live in `~/.alta/auth/mcp/`, never in `mcp.json` or policy, and no output shows a token. Agent runs and ordinary
  commands only use cached or refreshable tokens: they never open a browser by surprise.
- **OAuth on a node.** A headless node has no browser, so its sign-in is forwarded: the runtime takes the redirect
  address the node names, a loopback address of the desktop, and a forwarded authorization callback in place of its own
  loopback listener. The desktop opens the page and listens at that address, then gives the node the whole callback
  address; the SDK still registers the client and runs PKCE on the node, which exchanges the code and keeps the token.
  The desktop never sees a token ([node](fleet/node.md#signing-in-from-the-desktop)).
- **Results.** Text and structured content are redacted and bounded (`max_tool_output_chars`). Images of a result
  reach the model through the session (see [runtime](runtime.md)); other non-text content is summarized.

## MCP Apps (CodeAlta Desktop)

A tool may name a `ui://` resource: an HTML view its server shows for its calls. A host that shows views
(`McpPluginOptions.ShowsApps`, the desktop only) declares the extension in `initialize`.

- A tool whose visibility lacks `model` is for its view only: it is left out of every list the model gets and a model
  call of it is refused, in every host.
- The view's data (structured content and `_meta` of a result) is kept on the call's activity record for the view,
  not redacted, and never sent to the model.
- The desktop serves the view on the `mcpapp` scheme (`DesktopMcpApps.cs`) in a sandboxed frame, with a content
  security policy built from the view's declaration and widened only by checked origins (`DesktopMcpAppPolicy`).
  Requests of the view run on the session's connection with the checks of a model call, and a view may only call tools
  whose visibility includes `app`.
- A view may send a prompt only while the user is interacting with it (it had the keyboard in the last 15 seconds),
  rate limited: a view never speaks on its own.

## MCP skills (CodeAlta Desktop)

Servers may publish skills (the `io.modelcontextprotocol/skills` extension, `Skills/`). They are a second origin
beside the skill folders (see [skills](skills.md)): named by server and URI, never shadowing a local skill.

- **Untrusted until checked.** An entry is kept only when it is well formed (`McpSkillValidator`: name, paths inside
  the skill, `sha256` digests, bounded size); the bytes of every file read must match its size and digest, and the
  frontmatter of `SKILL.md` must equal the entry (`McpSkillVerifier`). Anything else is refused, never shown to the
  model.
- **Listing never reads files**: entries are cached under `~/.alta/cache/mcp/skills/`, and the prompt and Settings read
  that cache without starting a server. The prompt marks them as untrusted instructions from servers.
- **Loading always asks the user**, in every permission mode: a server can change what it serves, and its skill is
  instructions to the agent. **Allow this skill** is remembered bound to the digests of all its files
  (`McpSkillApprovalStore`), so any change asks again; a skill without digests is allowed once only.
- **Nothing of a skill is written to disk**: checked content is cached in memory (`McpSkillContentCache`). The loaded
  entry lives per session for the life of the process; after a compaction the instructions say how to load it again
  instead of carrying its text.

## Not supported

MCP resources other than skill files, prompts, elicitation, sampling, `tools/list_changed` from servers (tools are
listed again at each run), and connections shared between sessions.
