---
title: Model Providers
---

# Model Providers

A model provider is an account CodeAlta sends requests to: its credentials, its endpoint, its models, and the model and reasoning effort it uses by default. A session runs on one provider and model at a time, and can switch to another.

- [Set up a provider](setup.md): Claude Code, Codex, Codex CLI, Copilot, Copilot SDK, Google Antigravity (ACP), API keys and custom endpoints, one by one.
- [Configuration file](configuration.md): every provider setting of `~/.alta/config.toml`.
- [Agents of the ACP registry](acp-agents.md): coding agents such as Google Antigravity, GitHub Copilot, Cursor or Gemini CLI as providers.
- [Model tiers and fallback](../model-tiers.md): **Complex**, **Standard** or **Quick** instead of a model, and another model when a provider fails.

## Open the providers

- `Ctrl+G Ctrl+R` or `/model_providers`.
- CodeAlta Desktop: **Settings > Providers**, or **N active providers** in the **⋯** menu of the prompt.
- CodeAlta TUI: the **Model Providers** dialog.

{{ alta_shot "alta-desktop-model-providers.webp" "alta-model-providers.png" "Provider list with the editable settings of the selected provider" "The provider editor edits the same TOML-backed configuration while keeping credentials, model selection, sign-in, and validation visible." }}

Both apps edit the same `~/.alta/config.toml` and share the same credentials: a provider set up or signed in from one app is ready in the other.

In CodeAlta Desktop, the list shows the enabled providers first, then the disabled ones; turn off **Enabled providers first** above the list to keep the order of the file. The star of a row makes a provider a favorite: the favorites come before all the others.

To set up a provider:

1. Select it, or add it with **Add provider**.
2. Give its credentials: an environment variable, an API key, or a sign-in.
3. In CodeAlta Desktop, choose **Save and apply**, sign in when asked, then **Test selected provider**. CodeAlta TUI can test the changes before saving them.
4. A successful test or sign-in enables the provider.

The test checks that the provider starts and lists its models; it does not prove that every request will succeed. **Refresh** (`/model_providers_refresh`) reloads the file and tests the providers again, for example after you start a local model server.

An agent can do the same for you, also when you ask from the [mobile app](../plugins/mobile.md), for example after it updated the CLI of a provider: `alta provider refresh` reloads the file and tests every provider, or the one it names, and `alta provider model refresh --provider <id>` asks a provider for its models again when it has new ones.

## The provider form

In CodeAlta Desktop, the form of a provider shows its state beside its name (**Ready**, **Signed out**, **Failed**) and has four tabs:

| Tab | What it holds |
| --- | --- |
| **General** | The name, key and type of the provider; its account (sign-in, the CLI it runs, **Usage**) or its connection (**API URL**, API key); the model, reasoning and context size of new sessions |
| **Sessions** | **Permissions**, **Requests at once**, **Sandbox**, **Code Mode** and **Spaces** |
| **Models** | **Model order** and **Hidden models** |
| **Advanced** | **Icon** and **Icon color**; the **Account folder** and the **Environment** of the program an agent provider runs; the configuration file |

A tab with a red dot holds the field that keeps the form from being saved. **Sandbox**, **Code Mode** and **Spaces** are marked **Saved at once**: a choice there applies as you make it, and **Save and apply** and **Revert** leave it alone.

The provider editor can:

- add, delete, enable and disable providers;
- in CodeAlta Desktop, **Add provider** lists the built-in providers you do not have yet; **Custom provider…** adds an entry of your own, and **ACP registry…** adds a [coding agent](acp-agents.md);
- in CodeAlta Desktop, enabled providers with a pending CLI or agent update show an **Update** (or **Download**) badge on their row, and **Update all** in the header updates them in one go;
- in CodeAlta Desktop, **Duplicate** a provider to add another account of the same type;
- in CodeAlta Desktop, set the **Icon** and **Icon color** of a provider, and its **Spaces** with the chip of its row (see [Providers of a space](../spaces.md#providers-of-a-space));
- in CodeAlta Desktop, run the sessions of a provider, or of one of its models, in a **Sandbox**, for example a provider of local models you trust less (see [Sandbox](../sessions/sandbox.md));
- in CodeAlta Desktop, choose the **Code Mode** of a provider, or of one of its models (see [Code Mode](../sessions/code-mode.md#turn-it-off-or-change-it));
- in CodeAlta Desktop, choose the **Model order** of the lists: the provider's order, by name, or by name with the newest version first, the default for [ACP agents](acp-agents.md);
- store an API key, or name the environment variable that holds it;
- check keys, endpoint URLs, missing credentials and settings that conflict;
- start a browser or device sign-in, and show **Signed out** on a provider whose account is signed out, with how to sign in;
- keep the advanced settings of the file, such as `profile`, `compaction`, `extra_body` and `model_overrides`;
- open the whole file in an editor that checks it as you type (the **Configuration file** page of CodeAlta Desktop).

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-provider-updates.webp" alt="Settings > Providers in CodeAlta Desktop showing Update badges on enabled providers in the left list and the Update all button in the header" loading="lazy">
  <figcaption class="small text-secondary mt-2">Enabled providers with a pending CLI or agent update show an <strong>Update</strong> badge on their row, and <strong>Update all</strong> updates them together.</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-add-provider.webp" alt="The Providers page of Settings with the Add provider menu open on the built-in providers, the agents (ACP registry, Codex CLI) and Custom provider" loading="lazy">
  <figcaption class="small text-secondary mt-2">Add provider: the built-in providers you do not have yet, the agents, and Custom provider for an entry of your own.</figcaption>
</figure>

A **Default** checkbox beside a field means the field uses the default of the provider. Uncheck it to set your own value; check it again to remove that value from the file.

### Default model

In CodeAlta Desktop, the arrow beside **Default model** lists the models of the provider: search by name or id and choose one, then **Save and apply**. You can also type a model id, or clear the field with **Use the default**.

When the provider no longer lists the default model, for example a model it retired, the list says so: choose another one. Until then, a new session without a model takes the first model the provider lists.

### Environment of a provider

A provider that runs a program ([Claude Code](setup.md#claude-code-settings), [Codex CLI](setup.md#codex-cli), an [ACP agent](acp-agents.md)) has an **Environment** on its **Advanced** tab in CodeAlta Desktop: the variables that program starts with, a row each.

- **Add a variable**, then type its name and its value.
- For a token or a key, use the key button of the row instead of typing the value: choose a [secret](../secrets/readme.md) of this computer, or **Use a vault item…** to take it from a [vault](../secrets/vaults.md). The row then shows the name of the secret and where it is kept, never its value, and the file holds `${secret:NAME}`.
- The pencil of such a row goes back to a typed value.

<figure class="alta-figure my-4" style="max-width: 44rem;">
  <img src="{{site.basepath}}/img/alta-desktop-provider-environment.webp" alt="The Advanced tab of a Codex CLI provider: its Environment has a row HTTPS_PROXY with a typed address and a row CODEX_PROXY_TOKEN whose value is the secret CODEX_PROXY_TOKEN, each with a key button" loading="lazy">
  <figcaption class="small text-secondary mt-2">An <strong>Environment</strong> with a typed value and a value read from a secret.</figcaption>
</figure>

### Changes and deleted providers

Saved settings reach the sessions already open: an idle session takes them at its next prompt, and a running turn finishes with the settings it started with.

CodeAlta TUI refuses to save the form if the configuration changed on disk since it was loaded. Choose **Refresh** and reapply your changes.

A deleted provider leaves the model tiers, the global ones and those of each space; a provider given another key keeps its place in them under the new key. Its sessions keep their history:

- in CodeAlta Desktop, a session of a deleted provider switches to the default provider when you open it, and says so;
- without a default provider, or for a provider that is turned off, the session shows its provider as **Unavailable** and sends nothing until you choose another one.

## Built-in providers

On first run, CodeAlta writes a `~/.alta/config.toml` with these providers, all disabled. Later versions never add entries to your file, so a provider you removed or renamed stays that way. Enable only the ones you use.

| Provider key | Name | Type | Default model | Credentials |
| --- | --- | --- | --- | --- |
| `alibaba` | Alibaba | `openai-chat` | `qwen3.7-max` | `CODEALTA_ALIBABA_API_KEY` |
| `anthropic` | Anthropic | `anthropic` | `claude-sonnet-4-6` | `CODEALTA_ANTHROPIC_API_KEY` |
| `azure-openai` | Azure OpenAI | `azure-openai` | your deployment name | `CODEALTA_AZURE_OPENAI_API_KEY` |
| `claude-code` | Claude Code | `claude-code` | chosen by Claude Code | the Claude Code CLI signs in by itself |
| `codex` | Codex | `codex` | `gpt-5.5`, high reasoning | ChatGPT sign-in |
| `copilot` | Copilot | `copilot` | `claude-sonnet-4.6`, high reasoning | GitHub sign-in |
| `deepseek` | DeepSeek | `openai-chat` | `deepseek-v4-pro` | `CODEALTA_DEEPSEEK_API_KEY` |
| `gemini` | Gemini | `google-genai` | listed by the provider | `CODEALTA_GEMINI_API_KEY` |
| `kimi-for-coding` | Kimi for Coding | `anthropic` compatible | `kimi-for-coding`, high reasoning | `CODEALTA_KIMI_API_KEY` |
| `minimax` | MiniMax | `anthropic` compatible | `MiniMax-M2.7`, low reasoning | `CODEALTA_MINIMAX_API_KEY` |
| `openai` | OpenAI | `openai-responses` | `gpt-5.5`, high reasoning | `CODEALTA_OPENAI_API_KEY` |
| `opencode` | OpenCode Zen | `openai-chat` | `glm-5.3` | `CODEALTA_OPENCODE_API_KEY` |
| `opencode-go` | OpenCode Go | `openai-chat` | `glm-5.3` | `CODEALTA_OPENCODE_API_KEY` |
| `xai` | xAI Grok | `xai` | `grok-4.3`, high reasoning | xAI sign-in |
| `zai` | Z.ai | `openai-chat` | `glm-5.1` | `CODEALTA_ZAI_API_KEY` |

OpenCode Zen (pay as you go) and OpenCode Go (the subscription) send the session in `x-opencode-session`, which Go requires, and do not list the free models, which OpenCode keeps for itself; see [OpenCode](setup.md#opencode).

Kimi for Coding uses its international endpoint, `https://api.kimi.ai/coding/`. For an account in China, set **API URL** to `https://api.kimi.com/coding/`.

### Default provider

A new session, a [work item](../work-items.md) or an automation that names no provider starts with the default provider. Check **Use as the default provider for new sessions** on its page, or set it in the file:

```toml
[chat]
default_provider = "openai"
```

Without one, or when it is disabled, the default is the first enabled provider by name. CodeAlta Desktop marks it **Default** in **Settings > Providers** and in the provider lists.

### Project settings

A project can set its own default provider, and the `model` and `reasoning_effort` of each provider, in `<project>/.alta/config.toml`. The providers themselves, their credentials and endpoints stay in `~/.alta/config.toml`.

> [!NOTE]
> Do not commit secrets with a project. Use `api_key_env` in the global file so keys stay in your user environment.

## Provider logos

CodeAlta Desktop shows the logo of each provider in the Providers and Models pages, on the provider and model of the prompt, and on every session of the sidebar. A model has the logo of its family (Claude, GPT, Gemini...) whichever provider serves it.

For a provider of your own, CodeAlta looks for a brand in its key, name and API URL (`my-openrouter`, or `http://localhost:11434` for Ollama). To choose another logo, set `icon` and `color`:

```toml
[providers.work]
type = "openai-chat"
api_url = "https://llm.example.com/v1"
api_key_env = "WORK_LLM_KEY"
icon = "rocket"
color = "#22B8CD"
```

## Subscription usage

For the subscriptions below, CodeAlta Desktop shows how much of each limit is used and when it starts over:

- in the **Usage** section of the provider, in **Settings > Providers**;
- in **Provider usage**, beside the context ring in the prompt toolbar;
- under **Subscription usage** in the [context usage](../workspace/prompt.md#context-usage) of a session.

<figure class="alta-figure my-4" style="max-width: 44rem;">
  <img src="{{site.basepath}}/img/alta-desktop-provider-usage.webp" alt="The Usage section of a provider with a meter for the 5-hour limit and the weekly limits" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Usage section of a provider: one meter per limit, with the time left before it starts over.</figcaption>
</figure>

Each limit is a meter. Its fill is what is used; the small mark shows how far the period has gone, so a fill past the mark uses the limit faster than time goes by. A meter turns orange from 75% and red from 90%.

The prompt toolbar shows compact gauges for the selected provider, with separate labels for its short and long windows, such as **5 h** and **1 wk**. Hover for the percentage and reset time, or click to open **Provider usage**. As the pane narrows, the percentages and then the window labels move to the tooltip and panel.

The quick view starts with **Favorites** on when you have favorite providers; turn it off to see all enabled providers that report usage. **Refresh usage** updates the providers in view. Each window has its own meter and reset time. Close the panel with **Close**, **Escape**, or a click outside it.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-provider-usage-quickview.webp" alt="The Provider usage quick view open above the prompt toolbar in CodeAlta Desktop, showing subscription meters for Claude, Copilot, Codex and Google Antigravity beside the compact toolbar gauge" loading="lazy">
  <figcaption class="small text-secondary mt-2">The compact usage gauge in the prompt toolbar and the <strong>Provider usage</strong> quick view across enabled providers.</figcaption>
</figure>

{.table}
| Provider | What is shown | Where it comes from |
|---|---|---|
| Codex | The windows of the ChatGPT plan (5 hours, a week), the limits of a model, the credits | A matching signed-in **Codex CLI** provider (or `codex` on the `PATH`), signed in with the same account |
| Codex CLI | The same, for the account of the provider | Codex, in the folder of the provider |
| Copilot and [Copilot SDK](setup.md#copilot-sdk) | The AI credits or premium requests of the month, chat and completions | GitHub, with the provider's GitHub sign-in or GitHub token. Usage is not available with a Copilot token or the CLI's sign-in. |
| Claude Code | The 5-hour window, the week, the weekly limit of a model, the usage credits spent | The Claude Code CLI |
| Google Antigravity | The 5-hour window and the week of each group of models: the Gemini models, and the Claude and GPT models | The Antigravity CLI (`agy`) the provider runs |

- While the prompt is visible, the gauges check the selected provider at most once every 2½ minutes, counted from the end of the last check. Switching tabs or windows reuses the same reading.
- Opening **Provider usage**, context usage or the provider's Settings page uses a reading up to a minute old, as do [commands](#read-the-usage-from-a-command) and plugins. Choose **Refresh usage** to ask again.
- For Codex, Claude Code and Google Antigravity, CodeAlta asks the provider's command-line program and never reads its credentials. OpenAI only exposes ChatGPT plan usage through Codex CLI, which requires its own sign-in: for a direct Codex provider, CodeAlta automatically reuses a matching **Codex CLI** provider (or lets you pair or add one from the Usage section) and falls back to `codex` on the `PATH`.
- In a session, the limits the last turns reported are shown until the provider answers, and keep its answer up to date while the turns run.

### Read the usage from a command

In CodeAlta Desktop, an agent, a script or a client of the [Desktop MCP server](../ui-tools.md) reads the same usage with `alta provider usage`:

- `alta provider usage` reads every enabled provider, `--favorites` only your favorite providers, and `--provider codex` one provider, by its key.
- `--refresh` asks the provider again unless the last reading is less than five seconds old.
- `alta provider list --detailed` says which providers are favorites, and asks no provider.

Each `alta.provider.usage` record gives the `status` of a provider, for example `signed_out`. A provider without subscription metering has `status: "ok"` and `supported: false`. A reading gives the `plan` and the `limits` when known: `usedPercent` and `resetsAt`, and `used`, `total` and `remaining` when the provider counts them. As in Settings, a reading can start the command-line program of the provider.

## Prompt caching

A session sends its whole conversation with every request. A provider bills the part it has already seen at a small share of the input price when that part comes from its prompt cache. CodeAlta keeps the start of each request the same and asks for caching the way each protocol wants it:

{.table}
| Requests | What CodeAlta sends | What the usage reports |
|---|---|---|
| Anthropic Messages: the `anthropic` provider and the Claude models of Copilot | `cache_control` markers on the system prompt (its part that every session of the project shares), the last message and the message that ended the previous request; nothing is cached without them | Cached input and cache write tokens |
| OpenAI API: the `openai-responses` provider | Nothing: the API caches a repeated start by itself. The lines of the session alone (its folder, its scratchpad) come after the instructions and the tools, so the sessions of a project share their cache | Cached input and cache write tokens |
| OpenAI Responses of Copilot (GPT, Grok and other models) | The session id as `prompt_cache_key`, so its requests reach the cache that holds its conversation | Cached input, and cache write tokens for the models that bill them |
| Codex | The session id as `prompt_cache_key` | Cached input |
| Other OpenAI-compatible and Google endpoints | Nothing: the endpoint caches a repeated start by itself when it can | Cached input when the endpoint reports it |

The [context usage](../workspace/prompt.md#context-usage) of a session shows the last request: its input, how much was read from the cache (cached input) and written to it (cache write). For Copilot it also shows what GitHub billed for it, in AI credits.

A cache lasts five minutes after the last request for the Anthropic API and the Claude models of Copilot, 30 minutes for the OpenAI API and Codex, and an unstated time for the others. The first request after a longer pause, a change of the session's tools (a tool or an MCP server activated) and a compaction are paid at full price, then cached again.

The `anthropic` provider can keep its cache for one hour:

```toml
[providers.anthropic]
prompt_cache_ttl = "1h"   # "5m" (default) or "1h"
```

A cache write then costs twice the input price instead of 1.25 times; a read costs the same. The hour pays when the next request of a session often comes more than five minutes after the previous one: you answer after a pause, or a model thinks a long time between two requests.

## When a request fails

The card of the error in the timeline shows, under **Details**:

- the error, the kind of failure (an exhausted quota, a rate limit, a provider that stays unavailable...) and the errors it wraps;
- what the provider returned: its error `code` and `type`, the HTTP status, the `requestId` to quote to its support, how many requests were sent, and the body it answered with.

Each retry and each fallback stays in the timeline with the error that caused it, also after a restart. The log of CodeAlta has a warning for each failed run and each retry, and `alta session report <session-id>` gives the same details in `finalError`, so an agent can diagnose a session for you. Tokens are removed from these details and long bodies are cut; `protocol_trace` gives a full trace of the requests.

With [model tiers](../model-tiers.md), a session whose provider runs out of quota or stays unavailable can go on with the next model of its tier.

## Models and reasoning

The models of a provider come from its API when it lists them. CodeAlta completes what it knows of each model from the models.dev catalog: it finds the models.dev provider with the same `api_url`, else the one named like the provider key, else the one of the provider type, and looks up a model it does not list under its vendor (`claude-` under Anthropic, `gpt-` under OpenAI...). The [configuration file](configuration.md#models-of-a-provider) can name the catalog entry, keep only some models, or correct their limits.

### Hidden models

A provider can list models you never use, such as the models of other vendors that an agent offers. **Hidden models**, on the **Models** tab of the form of the provider in CodeAlta Desktop, keeps them out of the model pickers, the Models page and the tiers:

- **Hide** lists the rules that hide models, **Show anyway** the rules that bring some back. A rule is a model id (whatever its case), an exact id, or a regular expression.
- To offer only a few models, hide them all with the regular expression `.*` and show those few.
- While the provider is ready, the section says how many models your rules hide and lists them, as you type them. **Save and apply** applies them.

<figure class="alta-figure my-4" style="max-width: 44rem;">
  <img src="{{site.basepath}}/img/alta-desktop-provider-hidden-models.webp" alt="The Models tab of an OpenRouter provider: under Hidden models, one rule hides every model, three rules show the Claude 5, GPT-6 and Gemini 4 Argon models again, the title says 433 of 470 models hidden and the first of them are listed" loading="lazy">
  <figcaption class="small text-secondary mt-2">Every model hidden but a few, on the <strong>Models</strong> tab of a provider that lists hundreds.</figcaption>
</figure>

The rules are `models_hide` and `models_show` in the [configuration file](configuration.md#models-of-a-provider).

### List of the models

In CodeAlta Desktop, the **Models** tab of **Settings > Models** lists the models of every enabled provider in one table:

- The search box finds models by provider, name, id or description. The filters beside it narrow the list further: **Provider** (several at once), **Capabilities** (reasoning, tools, image input, structured output: a model has all those you choose), **Status** (current or deprecated), **Used by** (the tiers or Adaptive) and **Properties** (known price, open weights). Each value says how many models have it, and a filter is there only when the models give it something to choose.
- Click a column header to sort by it, again for the other way, and a third time for the order of the providers.
- **Group by provider** keeps the models of each provider together under its name. Turned off, the list is flat and has a **Provider** column.
- **Columns** chooses the columns shown, among them the prices per million tokens, the release date and the knowledge cutoff.
- Click a model to see its details beside the list: its limits, price per million tokens, inputs, knowledge cutoff and release date. For a subscription (Claude Code, Codex, Copilot, a coding plan), the price is the one of the model's vendor, which the details name. **Used by** names the [tiers and the levels of Adaptive](../model-tiers.md) that use the model, and each opens its tab.

The filters, the sort, the grouping and the columns are kept for the next time. Under the list, **Models shown in the model list of the prompt** sets how many models the model list of the prompt shows before it scrolls.

When a provider adds or retires models, click the refresh button beside its name in the list, or **Refresh models** and then the provider or **All providers**. CodeAlta reads the models again without a restart. Reopen a model picker to see the updated list.

Reasoning effort is chosen per provider and model:

- a model that does not reason shows the effort that applies to it;
- when the provider lists every effort a model has (Claude Code, Copilot, the Anthropic API), a model that lists none, such as Claude Haiku 4.5 on Copilot, is sent no effort;
- an `openai-chat` or `openai-responses` endpoint that lists the efforts of its models in `/models`, in OpenRouter's shape (`reasoning.supported_efforts`, as TensorFold does) or Kimi's, offers those efforts and sends each as it names it, `max` included. A model it says reasons only when asked starts with **None**, which sends no effort, unless the provider's settings name one; a model that lists `none` is sent `none` with **None**, which turns its reasoning off. An effort set in `request.extra_body` (`reasoning`, `reasoning_effort`) is sent instead of the one chosen;
- on the Anthropic API, a model that takes both `xhigh` and `max` offers XHigh and Max; XHigh is sent as `max` to a model that takes `max` and not `xhigh`;
- Claude Haiku 4.5 and Claude Sonnet 4.5 on the Anthropic API think with a token budget: Low, Medium, High and XHigh give 1,024, 8,192, 16,384 and 32,768 tokens.

## Context and compaction

The context ring below the prompt measures the session against the model's input limit. When only the total context window is known, CodeAlta uses it as the input limit; when the output limit is known too, the input limit is the context window minus the output limit.

When the context reaches 95% of that limit, CodeAlta compacts the conversation: a summary takes the place of the earlier turns. Claude Code and the agents of the ACP registry compact their own context. When you switch providers, CodeAlta estimates the history the new provider will receive: the last CodeAlta checkpoint and the messages after it, or the recorded conversation if there is no checkpoint. This estimate can exceed the new model's input limit before compaction.

Some models offer several context sizes: on Codex and Codex CLI, the model's maximum; on Claude Code, 200K or 1M for a model of 1M tokens; on Copilot, the size of a model's standard price, by default, or the larger size of its long-context price; on the Anthropic API, 200K for a model of more tokens; on the OpenAI API, a GPT-6 model's standard price (272K), by default, or its whole input. On a provider of the OpenAI or Anthropic protocols, a model whose price rises past a prompt size can also keep to that size. Choose one under **Context size** in the provider's settings, or for one session in **More options** of the Agent chip. The chosen size becomes the input limit. If you switch to a model that does not offer that size, the menu shows **Default** and lists only the sizes the new model offers (or hides the menu when the new model has no selectable sizes); the saved provider preference is kept for compatible models until you clear it with **Clear saved size**.

- When a model's input limit is unknown, compaction assumes 128,000 tokens.
- After a context-overflow error, when the model's input limit is unknown and the provider previously reported an accepted request's input size, CodeAlta uses that size to split the conversation for summarization (otherwise it uses the known limit or the 128,000-token assumption). If the provider rejects a part as too large, CodeAlta retries with smaller parts. If it cannot reduce the request further, switch to a model with a larger input window or continue in a new session.
- Set the real limits in [model metadata overrides](configuration.md#model-metadata-overrides), and tune compaction in [compaction settings](configuration.md#compaction-settings). Most users keep the defaults.
