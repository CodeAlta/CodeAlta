---
slides: 1
title: "CodeAlta — Product Keynote"
lang: en
theme: midnight-tech
canvas: { width: 1920, height: 1080 }
defaults: { layout: content, transition: fade, mode: dark }
chrome: { footer: "codealta.io", number: true, logo: "assets/codealta-logo.svg" }
layouts:
  hero: { recipe: title, chrome: hide }
  divider: { recipe: section, chrome: hide }
  statement: { recipe: quote, chrome: hide }
  privacy-quote: { recipe: quote }
  feature: { recipe: content-chart }
  feature-flip: { recipe: two-column }
  compare: { recipe: two-column }
  cards: { recipe: content }
  showcase: { recipe: content }
  proof: { recipe: content-chart }
---

<!-- slide id="intro" layout="hero" section="Opening" -->
::: shader {#hero-bg preset=custom speed=0.4 intensity=0.62 opacity=1 still=2500ms}
float blob(vec2 uv, vec2 c, float r) { return smoothstep(r, 0.0, length(uv - c)); }
void main() {
  float t = u_time * u_speed;
  vec2 uv = v_uv;
  float ar = u_resolution.x / max(u_resolution.y, 1.0);
  vec2 p = vec2(uv.x * ar, uv.y);
  vec3 col = mix(vec3(0.035, 0.082, 0.114), vec3(0.082, 0.047, 0.200), uv.x * 0.6 + (1.0 - uv.y) * 0.4);
  col += vec3(0.000, 0.820, 1.000) * blob(p, vec2(0.34 * ar + 0.12 * sin(t * 0.7), 0.72 + 0.08 * cos(t * 0.5)), 0.76) * 0.30 * u_intensity;
  col += vec3(0.310, 0.275, 0.898) * blob(p, vec2(0.62 * ar + 0.10 * cos(t * 0.6), 0.45 + 0.10 * sin(t * 0.8)), 0.82) * 0.42 * u_intensity;
  col += vec3(0.659, 0.333, 0.969) * blob(p, vec2(0.86 * ar + 0.08 * sin(t * 0.4 + 1.7), 0.30 + 0.09 * cos(t * 0.9)), 0.72) * 0.36 * u_intensity;
  gl_FragColor = vec4(col, 1.0);
}
:::

::: slot {name=kicker}
<div class="brand" data-enter="pop"><img src="assets/codealta-logo.svg" alt="CodeAlta logo"><span class="wordmark">Code<b>Alta</b></span></div>

Open source · Local &amp; distributed · Your choice of AI {.kicker}
:::

# Your agents.<br><span class="grad">One workspace. One fleet.</span>

An agentic development environment. Run AI coding agents on your projects — on this computer, on your other machines, or across a whole company.

::: slot {name=meta}
<div class="cmd" data-enter="rise" style="--enter-delay:240ms"><i>$</i> curl -fsSL https://codealta.io/install.sh | sh</div>
<div class="trust"><span><b>No telemetry</b></span><span>Your files stay yours</span><span>BSD-2-Clause licensed</span></div>
:::


| Metric | Baseline | Target |
| --- | ---: | ---: |
| Latency | 42 ms | 12 ms |
| Throughput | 1.2k/s | 4.8k/s |

::: notes
Welcome. CodeAlta is an open-source agentic development environment: one workspace for your AI coding agents, and a fleet when a single machine is not enough.

Point out that this deck itself is a CodeAlta Slides artifact written in plain Markdown, complete with a live WebGL aurora shader in CodeAlta's brand palette.
:::

---

<!-- slide id="thesis" layout="statement" section="Opening" -->
> Not another chat box.

::: slot {name=attribution}
A workspace you can inspect, extend, and make your own — from first prompt to shipped diff.
:::

::: notes
Pause for a beat. Most AI coding tools bolt a narrow chat panel beside an editor. CodeAlta brings sessions, code, terminals, reviews, issues, and git diffs together under the models and controls you choose.
:::

---

<!-- slide id="glance" layout="cards" section="Opening" -->
# CodeAlta at a glance

::: block {.stats .cols-4}
<div class="stat" data-enter="rise"><b>50<small>/51</small></b><h3>Hard tasks resolved</h3><p>SWE-bench Pro, with Claude Opus 5.5</p></div>
<div class="stat" data-enter="rise" style="--enter-delay:65ms"><b>&minus;12<small>%</small></b><h3>Cost vs Claude Code</h3><p>Same model, same 51 tasks</p></div>
<div class="stat" data-enter="rise" style="--enter-delay:130ms"><b>&frac14;</b><h3>The cost, with Adaptive</h3><p>As good as the best model alone</p></div>
<div class="stat" data-enter="rise" style="--enter-delay:195ms"><b>0</b><h3>Telemetry</h3><p>No usage analytics sent to its developers</p></div>
<div class="stat" data-enter="rise" style="--enter-delay:260ms"><b>5</b><h3>Programs, one harness</h3><p>Desktop, TUI, CLI, Node, and Server</p></div>
<div class="stat" data-enter="rise" style="--enter-delay:325ms"><b>3</b><h3>Platforms</h3><p>macOS, Linux, and Windows</p></div>
<div class="stat" data-enter="rise" style="--enter-delay:390ms"><b>5</b><h3>Issue trackers</h3><p>GitHub, GitLab, Azure DevOps, Bitbucket, Jira</p></div>
<div class="stat" data-enter="rise" style="--enter-delay:455ms"><b>1</b><h3>Command to install</h3><p>Everything included, then type <code>alta</code></p></div>
:::

::: notes
Eight numbers that anchor the talk. The top row proves the harness matches vendor-native agents at lower or equal cost with zero telemetry. The bottom row covers reach: five unified programs, three OSes, five trackers, one install command.
:::

---

<!-- slide id="ch-workspace" layout="divider" section="Workspace" transition="push" -->
::: shader {#ch-workspace-bg preset=mesh speed=0.35 intensity=0.82 opacity=0.9 still=1800ms}
:::

::: slot {name=kicker}
Chapter 01 · The workspace
:::

# Where did we leave that change?

A project brings the conversation, files, terminals, and working tree back into one clear view.

::: notes
Start with a real interruption: returning to an in-progress change after lunch. The question is never what a chat thread vaguely remembers — it is where the live work, files, and diffs live.
:::

---

<!-- slide id="desktop-stage" layout="showcase" section="Workspace" -->
# This is CodeAlta Desktop.

::: block {match=hero-shot enter=grow}
![CodeAlta Desktop showing the Explorer on the left, a parent session in the center, and two delegated child sessions on the right](assets/split-three.webp){.shot .tall}
:::

::: notes
Let the product speak first. Explorer with projects and sessions on the left, a parent session in the center, and two delegated sessions working side by side on the right. Advance to trigger Magic Move.
:::

---

<!-- slide id="sessions" layout="feature" section="Workspace" transition="magic" -->
::: slot {name=title}
Sessions &amp; delegation {.kicker}

# More minds.<br>One clear view.
:::

Delegate to child sessions, inspect their live evidence side by side, and keep durable state instead of disposable chat scrollback.

- Sub-agents investigate in parallel and report back
- Queue, steer, compact, archive, or restore any session
- Every tool call, file diff, and command stays inspectable

:::: slot {name=media}
::: block {match=hero-shot}
![Parent session and two delegated sessions side by side in CodeAlta Desktop](assets/split-three.webp){.shot}
:::
::::

::: notes
Magic Move glides the desktop canvas smoothly to the right. Unlike throwaway chat threads, each session preserves its provider state, queue, project context, and full parent-child delegation tree.
:::

---

<!-- slide id="spaces-monorepos" layout="compare" section="Workspace" mode="light" -->
# A place for every kind of work.

::: slot {name=left}
![Spaces in CodeAlta Desktop separating Work, Personal, and Open Source setups](assets/spaces.webp){.compare-shot}

Spaces {.eyebrow}

Switch between client work, personal projects, and open source. Providers, MCP servers, skills, and Git identity switch with the space while background agents keep running. {.compare-copy}
:::

::: slot {name=right}
![Monorepo sub-projects and labels in CodeAlta Desktop](assets/subprojects.webp){.compare-shot}

Monorepos &amp; Labels {.eyebrow}

Group repositories with nested labels and declare monorepo sub-projects in a committed `.alta/projects.toml` map so the whole team shares the exact same structure. {.compare-copy}
:::

::: notes
Light-mode breather slide. Emphasize that spaces switch your entire identity — providers, accounts, Git/GitHub/Jira profiles — without interrupting agents still executing in another space.
:::

---

<!-- slide id="workspace-craft" layout="showcase" section="Workspace" -->
# Every monitor. Instant recall. Local voice.

::: block {.gallery}
<figure data-enter="rise"><img class="shot" src="assets/windows.webp" alt="Two CodeAlta Desktop windows side by side across monitors"><figcaption><b>Multi-monitor windows</b>Tear out any tab into a named, color-coded window that restores right where you left it.</figcaption></figure>
<figure data-enter="rise" style="--enter-delay:110ms"><img class="shot" src="assets/search-window.webp" alt="Local search finding conversations, documentation, and tools"><figcaption><b>Local search (Ctrl+P)</b>Find past answers, plans, tools, or settings by exact words or on-device semantic meaning.</figcaption></figure>
<figure data-enter="rise" style="--enter-delay:220ms"><img class="shot" src="assets/speech.webp" alt="Local speech-to-prompt dictation settings"><figcaption><b>Speech to prompt</b>Dictate using a local speech model running on your computer — your voice never leaves it.</figcaption></figure>
:::

::: notes
Three everyday ergonomics that remove friction: multi-monitor windows for side-by-side reviews, on-device search across everything you have built, and private local dictation.
:::

---

<!-- slide id="ch-agents" layout="divider" section="Agents" transition="push" -->
::: shader {#ch-agents-bg preset=mesh speed=0.35 intensity=0.82 opacity=0.9 still=2600ms}
:::

::: slot {name=kicker}
Chapter 02 · The agents
:::

# Who should take this on?

Your choice of AI models, cross-family Adaptive reviews, parallel Code Mode workflows, and open benchmarks.

::: notes
Move from the workspace shell to the intelligence running inside it: model freedom, resilience against quota limits, cross-family critique, and proof that an open harness matches native vendor agents.
:::

---

<!-- slide id="providers" layout="feature" section="Agents" -->
::: slot {name=title}
Your choice of AI {.kicker}

# Your AI.<br>Your choice.
:::

Use your subscriptions, API keys, local `llama.cpp` servers, or any agent in the ACP registry — even multiple accounts side by side. {.lead}

::: block {.chips .mt-sm}
<span class="chip on">Claude Code</span><span class="chip on">Codex</span><span class="chip on">GitHub Copilot</span><span class="chip">Mistral Vibe</span><span class="chip">OpenCode Zen &amp; Go</span><span class="chip">llama.cpp</span><span class="chip">Cursor</span><span class="chip">Gemini CLI</span><span class="chip">Qwen Code</span>
:::

::: slot {name=media}
![Model Providers settings showing Claude Code, Codex, GitHub Copilot, and ACP agents](assets/model-providers.webp){.shot}
:::

::: notes
Provider-agnostic by design. Bring Anthropic, OpenAI, Copilot, Mistral, local llama.cpp inference, or one-click ACP registry agents. You can even continue Claude Code sessions started in VS Code or a terminal.
:::

---

<!-- slide id="tiers-routing" layout="compare" section="Agents" mode="light" -->
# Avoid a single point of failure.

::: slot {name=left}
![Model tiers and automatic quota fallback in Settings](assets/model-tiers.webp){.compare-shot}

Model Tiers &amp; Fallback {.eyebrow}

Order preferred models for Quick, Standard, and Complex work. Hit a rate limit? CodeAlta moves seamlessly to the next listed model — or auto-resumes when quota resets. {.compare-copy}
:::

::: slot {name=right}
![Adaptive model routing and cross-family critic configuration](assets/adaptive.webp){.compare-shot}

Adaptive Review {.eyebrow}

Pair an economical workhorse model with independent read-only critics from another model family across Low, Medium, High, and Max levels. {.compare-copy}
:::

::: notes
Explain the distinction clearly: Model Tiers solve availability and quota exhaustion; Adaptive solves cost-to-quality by pairing fast implementation models with cross-family code critics.
:::

---

<!-- slide id="adaptive-arch" layout="content" section="Agents" -->
# Adaptive: flagship quality, a quarter of the cost.

::: block {enter=rise}
<svg class="dg" viewBox="0 0 1728 360" role="img" aria-label="Adaptive workflow: your prompt runs on an economical model, the git diff is inspected by read-only critics from another model family, and their verdict returns findings or approval">
<defs><marker id="ad-arrow" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M0 0L10 5L0 10z" fill="#6f8cff"/></marker><marker id="ad-loop" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M0 0L10 5L0 10z" fill="#a855f7"/></marker></defs>
<path d="M300 84H350" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#ad-arrow)"/>
<path d="M657 84H707" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#ad-arrow)"/>
<path d="M1014 84H1064" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#ad-arrow)"/>
<path d="M1371 84H1421" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#ad-arrow)"/>
<path d="M1578 168C1578 312 507 312 507 178" fill="none" stroke="#a855f7" stroke-width="3.2" stroke-dasharray="4 11" stroke-linecap="round" marker-end="url(#ad-loop)"/>
<rect x="0" y="0" width="300" height="168" rx="24" fill="#0f202b" stroke="#00d1ff" stroke-width="2.6"/><text x="150" y="74" text-anchor="middle" fill="#eaf2ff" font-size="30" font-weight="700">Your prompt</text><text x="150" y="112" text-anchor="middle" fill="#b4cadc" font-size="22">any session</text>
<rect x="357" y="0" width="300" height="168" rx="24" fill="#0f202b" stroke="#6f66ff" stroke-width="2.6"/><text x="507" y="64" text-anchor="middle" fill="#eaf2ff" font-size="30" font-weight="700">The turn</text><text x="507" y="102" text-anchor="middle" fill="#b4cadc" font-size="22">inexpensive,</text><text x="507" y="132" text-anchor="middle" fill="#b4cadc" font-size="22">strong model</text>
<rect x="714" y="0" width="300" height="168" rx="24" fill="#0f202b" stroke="#6f66ff" stroke-width="2.6"/><text x="864" y="74" text-anchor="middle" fill="#eaf2ff" font-size="30" font-weight="700">The change</text><text x="864" y="112" text-anchor="middle" fill="#b4cadc" font-size="22">read from git diff</text>
<rect x="1071" y="0" width="300" height="168" rx="24" fill="#181236" stroke="#a855f7" stroke-width="2.6"/><text x="1221" y="64" text-anchor="middle" fill="#f3e8ff" font-size="30" font-weight="700">Critics</text><text x="1221" y="102" text-anchor="middle" fill="#d8b4fe" font-size="22">other model family,</text><text x="1221" y="132" text-anchor="middle" fill="#d8b4fe" font-size="22">read-only</text>
<rect x="1428" y="0" width="300" height="168" rx="24" fill="#0b242c" stroke="#2dd4bf" stroke-width="2.8"/><text x="1578" y="74" text-anchor="middle" fill="#f0fdfa" font-size="30" font-weight="700">Verdict</text><text x="1578" y="112" text-anchor="middle" fill="#99f6e4" font-size="22">findings or approval</text>
<rect x="794" y="252" width="496" height="54" rx="27" fill="#171042" stroke="#a855f7" stroke-width="2.2"/><text x="1042" y="287" text-anchor="middle" fill="#e9d5ff" font-size="22" font-weight="600">session checks and fixes what critics found</text>
</svg>
:::

Cross-family critics spot different blind spots: GPT-6.1 Sol with Claude Sonnet 5.5 as critic solved as many hard tasks as Claude Opus 5.5 alone, for roughly a quarter of the cost. {.lead .center}

::: notes
Critics run in isolated read-only child sessions with no write tools. They inspect the git diff, run tests, and return a structured verdict before the agent reports completion, pushes, or merges.
:::

---

<!-- slide id="workflows" layout="feature-flip" section="Agents" -->
::: slot {name=title}
Workflows &amp; Code Mode {.kicker}

# One prompt.<br>A whole workflow.
:::

::: slot {name=left}
![CodeAlta running a multi-step Code Mode workflow with parallel sub-agents](assets/workflow-run.webp){.shot}
:::

::: slot {name=right}
Agents write short JavaScript programs that compose tools in loops and in parallel while you watch the execution graph fill live.

- Runs in the background, sleeps, asks you, and resumes
- Presents rich Markdown reports with embedded screenshots
- Save any strong run as a reusable script or automation
:::

::: notes
Code Mode is enabled by default across every provider and model. Batching reads, searches, and edits in code cuts round-trips and keeps intermediate noise out of the model's context window.
:::

---

<!-- slide id="workflow-graph" layout="content" section="Agents" -->
# Plan once. Explore in parallel. Write.

::: block {enter=grow}
<svg class="dg" viewBox="0 -44 1728 468" role="img" aria-label="Workflow architecture: your prompt goes to plan, three explore sub-agents run in parallel, one write step synthesizes, and a report returns">
<defs><marker id="wf-arrow" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M0 0L10 5L0 10z" fill="#6f8cff"/></marker></defs>
<text x="870" y="-14" text-anchor="middle" fill="#7ae8ff" font-size="22" font-weight="700" letter-spacing="2.4">IN PARALLEL</text>
<path d="M250 212H334" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#wf-arrow)"/>
<path d="M590 212C650 212 640 64 694 64" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#wf-arrow)"/>
<path d="M590 212H694" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#wf-arrow)"/>
<path d="M590 212C650 212 640 360 694 360" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#wf-arrow)"/>
<path d="M1040 64C1100 64 1090 212 1144 212" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#wf-arrow)"/>
<path d="M1040 212H1144" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#wf-arrow)"/>
<path d="M1040 360C1100 360 1090 212 1144 212" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#wf-arrow)"/>
<path d="M1400 212H1472" fill="none" stroke="#6f8cff" stroke-width="3.2" marker-end="url(#wf-arrow)"/>
<rect x="0" y="152" width="250" height="120" rx="22" fill="#0f202b" stroke="#00d1ff" stroke-width="2.6"/><text x="125" y="206" text-anchor="middle" fill="#eaf2ff" font-size="30" font-weight="700">Your prompt</text><text x="125" y="240" text-anchor="middle" fill="#b4cadc" font-size="21">one request</text>
<rect x="340" y="152" width="250" height="120" rx="22" fill="#0f202b" stroke="#6f66ff" stroke-width="2.6"/><text x="465" y="206" text-anchor="middle" fill="#eaf2ff" font-size="30" font-weight="700">plan</text><text x="465" y="240" text-anchor="middle" fill="#b4cadc" font-size="21">splits the work</text>
<rect x="700" y="10" width="340" height="108" rx="22" fill="#0f202b" stroke="#6f66ff" stroke-width="2.6"/><text x="870" y="58" text-anchor="middle" fill="#eaf2ff" font-size="29" font-weight="700">explore</text><text x="870" y="92" text-anchor="middle" fill="#b4cadc" font-size="21">sub-agent, own context</text>
<rect x="700" y="158" width="340" height="108" rx="22" fill="#0f202b" stroke="#6f66ff" stroke-width="2.6"/><text x="870" y="206" text-anchor="middle" fill="#eaf2ff" font-size="29" font-weight="700">explore</text><text x="870" y="240" text-anchor="middle" fill="#b4cadc" font-size="21">sub-agent, own context</text>
<rect x="700" y="306" width="340" height="108" rx="22" fill="#0f202b" stroke="#6f66ff" stroke-width="2.6"/><text x="870" y="354" text-anchor="middle" fill="#eaf2ff" font-size="29" font-weight="700">explore</text><text x="870" y="388" text-anchor="middle" fill="#b4cadc" font-size="21">sub-agent, own context</text>
<rect x="1150" y="152" width="250" height="120" rx="22" fill="#0f202b" stroke="#6f66ff" stroke-width="2.6"/><text x="1275" y="206" text-anchor="middle" fill="#eaf2ff" font-size="30" font-weight="700">write</text><text x="1275" y="240" text-anchor="middle" fill="#b4cadc" font-size="21">synthesizes output</text>
<rect x="1478" y="152" width="250" height="120" rx="22" fill="#181236" stroke="#a855f7" stroke-width="2.6"/><text x="1603" y="206" text-anchor="middle" fill="#f3e8ff" font-size="30" font-weight="700">Report</text><text x="1603" y="240" text-anchor="middle" fill="#d8b4fe" font-size="21">Markdown &amp; images</text>
</svg>
:::

::: block {.chips .cloud}
<span class="chip on">Fewer turns</span><span class="chip on">Fewer tokens</span><span class="chip">Keeps going while the model waits</span><span class="chip">Replay from Workflows or Automations</span>
:::

::: notes
Only what each script returns enters the orchestrator's context window. Every step is persisted, so a long run can resume cleanly without repeating completed work.
:::

---

<!-- slide id="benchmark-chart" layout="proof" section="Agents" -->
# On par with the vendors’ own agents.

Same models, same 51 tasks, same machine — only the harness changes. {.lead}

::: block {.facts}
<div><b>50 / 51</b><span>with Claude Opus 5.5 — matches Claude Code for 12% less cost</span></div>
<div><b>47 / 51</b><span>with GPT-6 Astra — one task ahead of Codex</span></div>
<div><b>47 / 51</b><span>with DeepSeek V4.1 Flash — one task ahead of OpenCode</span></div>
:::

:::: slot {name=media}
::: chart {#bench-chart type=column title="Tasks resolved out of 51 — SWE-bench Pro, HARD-51"}
| Model | CodeAlta | Claude Code / Codex / OpenCode |
| --- | --- | --- |
| Claude Opus 5.5 | 50 | 50 |
| GPT-6 Astra | 47 | 46 |
| DeepSeek V4.1 Flash | 47 | 46 |
:::
::::

::: notes
Present this as grounded engineering evidence, not hype. One attempt per harness on 51 hard SWE-bench Pro tasks across 11 repositories: a 1-task difference is normal run variance; the takeaway is full parity without vendor lock-in.
:::

---

<!-- slide id="benchmark-table" layout="table" section="Agents" -->
# Same score. Fewer tokens.

| Claude Opus 5.5 | CodeAlta | Claude Code |
| --- | ---: | ---: |
| Tasks resolved | **50 / 51** | 50 / 51 |
| Required tests passed | 3,848 / 3,852 | 3,848 / 3,852 |
| Cost of the 51 tasks | **$76** | $87 |
| Input tokens | **97.0M** | 117.9M |
| Output tokens | **1.76M** | 1.90M |
| Time per task (median) | **8.6 min** | 9.3 min |

::: slot {name=caption}
51 hard tasks of SWE-bench Pro across 11 open-source repositories, each graded by its project’s own test suite (Oct 2026, list prices).
:::

::: notes
Zoom in on the Claude Opus 5.5 run: CodeAlta sent 18% fewer input tokens and cost 12% less for the exact same 50/51 score — driven by compact tool definitions and Code Mode batching.
:::

---

<!-- slide id="ch-change" layout="divider" section="The Change" transition="push" -->
::: shader {#ch-change-bg preset=mesh speed=0.35 intensity=0.82 opacity=0.9 still=3400ms}
:::

::: slot {name=kicker}
Chapter 03 · Follow a real change
:::

# What would it take to ship this?

From a tracked issue to isolated branches, live browser verification, inline review, and automated follow-through.

::: notes
Walk through the lifecycle of a real engineering change — showing how CodeAlta keeps humans in the driver's seat at every decision point.
:::

---

<!-- slide id="intake" layout="compare" section="The Change" mode="light" -->
# Start with an issue. Keep every follow-up.

::: slot {name=left}
![Issues tab showing repository issues and one-click session launch buttons](assets/issues.webp){.compare-shot}

Issues &amp; Pull Requests {.eyebrow}

Browse GitHub, GitLab, Azure DevOps, Bitbucket, and Jira right beside your code. Launch a session in a click, then let it open the PR when tests pass. {.compare-copy}
:::

::: slot {name=right}
![Work items tab grouping agent-proposed follow-up tasks by day](assets/work-items.webp){.compare-shot}

Proposed Work Items {.eyebrow}

Agents log follow-up tasks for what they spot along the way. Nothing starts without you — launch in a worktree, park in the backlog, or dismiss. {.compare-copy}
:::

::: notes
Zero configuration for Git remotes — CodeAlta detects GitHub, GitLab, Azure DevOps, and Bitbucket automatically. Short work-item IDs can be mentioned directly in any later prompt.
:::

---

<!-- slide id="worktrees" layout="feature" section="The Change" -->
::: slot {name=title}
Worktrees &amp; branching {.kicker}

# Work together.<br>Change apart.
:::

Give parallel sessions separate Git checkouts and branches so competing edits never collide. Combine with **Fork &amp; Rewind** to branch conversations from any turn without losing history. {.lead}

::: block {.chips .mt-sm}
<span class="chip on">Isolated branches</span><span class="chip on">Active ownership</span><span class="chip">Fork any turn</span><span class="chip">Safe rewind</span>
:::

::: slot {name=media}
![Worktrees manager showing branches, checkout paths, and owning sessions](assets/worktree-manager.webp){.shot}
:::

::: notes
Highlight the difference: Git worktrees isolate files on disk for parallel sessions, while Fork & Rewind lets you branch or roll back a conversation non-destructively.
:::

---

<!-- slide id="code-inspect" layout="compare" section="The Change" mode="light" -->
# Follow every change down to the line.

::: slot {name=left}
![Code editor with cross-file search and source preview](assets/editor-search.webp){.compare-shot}

Editor &amp; Terminal {.eyebrow}

Search across files, edit directly, open full shells beside the session, or prefix a prompt with `!` to hand live command output straight to the agent. {.compare-copy}
:::

::: slot {name=right}
![Changes tab with side-by-side git diff of uncommitted edits](assets/changes.webp){.compare-shot}

Git Diff &amp; Transparency {.eyebrow}

Judge the actual diff, not the agent’s summary. Set autonomy per session — Ask first, Accept edits, or Run freely — and inspect every tool call. {.compare-copy}
:::

::: notes
Light-mode breather. Emphasize transparency: CodeAlta never hides file edits behind a black box. Developers stay one click from the editor, shell, and side-by-side git diff.
:::

---

<!-- slide id="browser-tools" layout="feature" section="The Change" -->
::: slot {name=title}
Browser &amp; UI tools {.kicker}

# Point at the bug<br>in the running page.
:::

Mark an element or annotate your running app directly in CodeAlta’s browser — your visual notes flow straight into the next prompt.

- Drive built-in browser, Chrome, Edge, Firefox, or Safari
- Inspect DOM snapshots, console logs, and screenshots live
- Desktop UI tools let agents verify native CodeAlta workflows

::: slot {name=media}
![A CodeAlta session driving the browser to inspect and verify a running page](assets/browser-session.webp){.shot}
:::

::: notes
Instead of describing CSS misalignment in prose, click the broken element in the built-in browser toolbar and tell the agent what should change. Private browser profiles stay strictly separated from your personal browser unless approved.
:::

---

<!-- slide id="reviews" layout="feature-flip" section="The Change" -->
::: slot {name=title}
Plan &amp; diff reviews {.kicker}

# Review it like<br>a pull request.
:::

::: slot {name=left}
![Inline code review on uncommitted changes with agent replies](assets/review-changes.webp){.shot}
:::

::: slot {name=right}
Comment inline on a plan, a file, or uncommitted changes, then send every note at once with a single verdict.

- Agents answer each thread and revise in place
- **Review before commit**: agents wait for your sign-off
- Catch architectural drift at the plan stage, before code is written
:::

::: notes
Bring pull-request discipline inside the local loop. Reviewers can reject one hunk without throwing away the whole approach, and plan reviews align design before edits begin.
:::

---

<!-- slide id="automations-stats" layout="compare" section="The Change" -->
# Automate routines. Measure every token.

::: slot {name=left}
![Automations tab showing upcoming schedules, templates, and triggers](assets/automations.webp){.compare-shot}

Automations {.eyebrow}

Schedule prompts or saved workflow scripts, or trigger them when an issue or PR opens. Every unattended run produces a normal session you can inspect. {.compare-copy}
:::

::: slot {name=right}
![Local Statistics dashboard showing session activity, models, and token costs](assets/statistics-overview.webp){.compare-shot}

Local Statistics {.eyebrow}

Trace activity, token usage, tool latency, and spend back to any model, project, or child session — computed entirely on your machine. {.compare-copy}
:::

::: notes
Unattended automation without losing visibility: every scheduled run opens as a full inspectable session, and local statistics let you spot cost or context spikes immediately.
:::

---

<!-- slide id="ch-trust" layout="divider" section="Trust & Extend" transition="push" -->
::: shader {#ch-trust-bg preset=mesh speed=0.35 intensity=0.82 opacity=0.9 still=4200ms}
:::

::: slot {name=kicker}
Chapter 04 · Trust &amp; extensibility
:::

# What may the agent see and do?

OS-level sandboxes, zero-exposure secret vaults, strict local privacy, and an open ecosystem of tools and artifacts.

::: notes
Shift to security and customization: set the boundary first with OS isolation and vaults, then extend the workspace cleanly with prompts, skills, MCP, canvases, and plugins.
:::

---

<!-- slide id="sandbox-vaults" layout="compare" section="Trust & Extend" -->
# Let agents run. Keep your secrets.

::: slot {name=left}
![OS Sandbox settings with Workspace and Strict profiles](assets/sandbox-settings.webp){.compare-shot}

OS Sandbox (MXC) {.eyebrow}

Confine commands and file tools — including Claude Code and ACP agents — to the project and allowed hosts. SSH keys, cloud credentials, and `~/.alta` stay out of reach. {.compare-copy}
:::

::: slot {name=right}
![Secret Vaults settings connecting 1Password, Bitwarden, and KeePassXC](assets/secrets-vaults.webp){.compare-shot}

Secrets &amp; Vaults {.eyebrow}

Connect 1Password, Bitwarden, or KeePassXC through the vault’s own unlock and scope secrets per project. Agents see secret names, never plaintext values. {.compare-copy}
:::

::: notes
A working directory is not a security boundary. OS-level sandboxing prevents prompt injection from reading credentials or persisting outside the project, while vault integration keeps raw keys out of prompts and logs.
:::

---

<!-- slide id="privacy" layout="privacy-quote" section="Trust & Extend" mode="light" -->
::: slot {name=quote}
> CodeAlta does not send usage analytics to its developers.
:::

::: slot {name=attribution}
Private by default — your code, history, search index, and statistics stay on your computer. {.privacy-lead}

<div class="cards cols-4">
<div class="card" data-enter="rise"><span class="ico i-shield c-cyan"></span><h3>No telemetry</h3><p>Zero usage analytics or tracking beacons sent home.</p></div>
<div class="card" data-enter="rise" style="--enter-delay:80ms"><span class="ico i-search c-violet"></span><h3>Local search</h3><p>Your conversation and semantic index never leave your machine.</p></div>
<div class="card" data-enter="rise" style="--enter-delay:160ms"><span class="ico i-chart c-teal"></span><h3>Local statistics</h3><p>Tokens, models, and tool timings are tallied locally.</p></div>
<div class="card" data-enter="rise" style="--enter-delay:240ms"><span class="ico i-eye c-pink"></span><h3>Pseudonymizer</h3><p>Mask personal identifiers as <code>[PERSON_001]</code> before model calls.</p></div>
</div>
:::

::: notes
Light-mode breather. Be precise and honest: no telemetry means CodeAlta's developers collect nothing. Hosted model providers still receive prompts you send — unless you enable the local Pseudonymizer or run local models.
:::

---

<!-- slide id="ecosystem" layout="showcase" section="Trust & Extend" -->
# Beyond the conversation.

::: block {.gallery}
<figure data-enter="rise"><img class="shot" src="assets/canvas-board.webp" alt="An agent session beside an interactive Kanban board canvas"><figcaption><b>Interactive canvases</b>Boards, checklists, and live graphs open right beside the session — shared by you and the agent.</figcaption></figure>
<figure data-enter="rise" style="--enter-delay:110ms"><img class="shot" src="assets/mcp-app.webp" alt="Interactive MCP App rendered directly inside CodeAlta"><figcaption><b>Plugins &amp; MCP Apps</b>Render rich interactive views from MCP servers, or ask your agent to build a native C# plugin.</figcaption></figure>
<figure data-enter="rise" style="--enter-delay:220ms"><img class="shot" src="assets/design-system-board.webp" alt="Design System artifact board with tokens, foundations, and previews"><figcaption><b>Live artifacts</b>Pages, design systems, and slide decks kept as plain Git files. This deck is one: Markdown in, PPTX &amp; PDF out.</figcaption></figure>
:::

::: notes
Highlight that this presentation itself is a live Slides artifact: plain Markdown in Git, compiled deterministically to HTML, editable PowerPoint, and 16:9 PDF with secret checks on export.
:::

---

<!-- slide id="extensibility" layout="table" section="Trust & Extend" mode="light" -->
# Choose the smallest extension that fits.

| Need | Reach for | Scope |
| --- | --- | --- |
| A repeatable role or workflow | **Agent prompt** | Workspace or project |
| Reusable domain knowledge | **Skill** (activated on demand) | User, project, or MCP |
| External services &amp; live views | **MCP server &amp; MCP Apps** | Space or project |
| Native canvas, command, or hook | **Trusted C# source plugin** | Workspace or project |

::: slot {name=caption}
Existing GitHub Copilot `.github` instructions, skills, and agents work as they are — zero migration required.
:::

::: notes
Light-mode breather. Encourage progressive extensibility: start with declarative prompts and skills before writing native .NET source plugins.
:::

---

<!-- slide id="ch-fleet" layout="divider" section="Fleet" transition="push" -->
::: shader {#ch-fleet-bg preset=mesh speed=0.35 intensity=0.82 opacity=0.9 still=5000ms}
:::

::: slot {name=kicker}
Chapter 05 · CodeAlta Fleet
:::

# What if the right machine isn’t here?

Start on one computer. Pair a second in a minute. Scale to a self-hosted team fleet only when you need it.

::: notes
Introduce CodeAlta Fleet with a relatable scenario: you are coding on a laptop, but the iOS test suite lives on a Mac mini and the big GPU lives in a build box. Every layer is optional.
:::

---

<!-- slide id="fleet-live" layout="showcase" section="Fleet" -->
# One fleet, encrypted end to end.

![CodeAlta Fleet topology: desktop and teammate laptop connected via zero-knowledge CodeAlta Server and direct links to Mac mini, team build box, and cloud runner](assets/fleet-in-action.svg){.diagram}

::: block {.tier-strip}
<span class="chip">1 · One computer — no account</span><span class="arrow">&rarr;</span><span class="chip">2 · Direct pair — SSH or link</span><span class="arrow">&rarr;</span><span class="chip on">3 · CodeAlta Server — team fleet</span>
:::

::: notes
Trace one path on the animated SVG: machines make a single outbound connection (zero open ports), session bytes travel encrypted end to end, and new cloud runners verify with a 6-word match on your desktop.
:::

---

<!-- slide id="fleet-handoff" layout="feature" section="Fleet" -->
::: slot {name=title}
Session handoff {.kicker}

# Move the session,<br>not a summary.
:::

Send a running task straight to the Mac that builds iOS or the Linux box with the GPU. Its full conversation, commits, and working changes move with it — and come back the same way. {.lead}

::: block {.chips .mt-sm}
<span class="chip on">Full history &amp; diff</span><span class="chip on">Direct pair or relay</span><span class="chip">Tag-based placement</span><span class="chip">Zero open ports</span>
:::

::: slot {name=media}
![Move session dialog transferring a live session and its working tree to another machine](assets/fleet-move.webp){.shot .modal}
:::

::: notes
Contrast handing off a full working session versus copy-pasting a summary into a new chat on another box. Headless CodeAlta Node machines stay ready even when nobody is logged in at the keyboard.
:::

---

<!-- slide id="fleet-trust" layout="proof" section="Fleet" -->
# A server you do not have to trust.

::: steps
- **Relays bytes it cannot read.** Runs no agent and never sees conversations in clear.
- **Cannot grant access.** Your own devices cryptographically sign who may do what.
- **Holds no plaintext secret.** Machine secrets are sealed for the hosts that use them.
- **Zero single point of failure.** Paired machines keep running even if the server goes offline.
:::

::: slot {name=media}
![Cryptographic trust model: owner devices sign policies, CodeAlta Server forwards unmodified signed bundles, and each machine verifies signatures locally](assets/fleet-trust.svg){.diagram}
:::

::: notes
Click through all four cryptographic guarantees one by one. Because owner devices sign policies and access grants, a compromised relay server still cannot inject commands or grant access.
:::

---

<!-- slide id="fleet-governance" layout="compare" section="Fleet" mode="light" -->
# Share compute without sharing every permission.

::: slot {name=left}
![Fleet People and Access console with roles, teams, and machine grants](assets/fleet-people-and-access.webp){.compare-shot}

People, Teams &amp; Budgets {.eyebrow}

Sign in with Microsoft, Google, GitHub, passkeys, or enterprise SSO. Share team machines, assign scoped roles, and enforce spending budgets. {.compare-copy}
:::

::: slot {name=right}
![Fleet Audit log and signed policy verification records](assets/fleet-audit.webp){.compare-shot}

Signed Policy &amp; Kill Switch {.eyebrow}

Restrict models, sandboxes, network hosts, and session limits in device-signed policies. Every machine logs decisions and obeys an instant kill switch. {.compare-copy}
:::

::: notes
Light-mode breather. Fleet governance gives security teams hard cryptographic controls — policies, spend caps, tamper-evident audit logs, and an emergency kill switch — all managed from CodeAlta Desktop.
:::

---

<!-- slide id="fleet-gpu-mobile" layout="compare" section="Fleet" -->
# Local GPUs. Pocket approvals.

::: slot {name=left}
![Fleet Model Servers managing llama.cpp builds, GPUs, and Hugging Face models](assets/fleet-model-servers.webp){.compare-shot}

Fleet Model Servers {.eyebrow}

Auto-install the right `llama.cpp` build for each GPU, download Hugging Face models, and use any remote fleet GPU as if it ran locally. {.compare-copy}
:::

::: slot {name=right}
![Three phones showing live CodeAlta sessions, timelines, and model controls](assets/mobile.webp){.compare-shot}

On Your Phone {.eyebrow}

Scan a QR code over your own Tailscale network to follow timelines, steer sessions, switch models, and approve permissions away from your desk. {.compare-copy}
:::

::: notes
Two fan-favorite fleet capabilities side by side: turning idle workstations into private local inference servers, and approving long-running agent permissions safely from your phone.
:::

---

<!-- slide id="surfaces" layout="compare" section="Everywhere" mode="light" -->
# Same agents. Every way you work.

::: slot {name=left}
![CodeAlta Desktop visual workspace with sessions and tools](assets/desktop-home.webp){.compare-shot}

CodeAlta Desktop (`alta`) {.eyebrow}

Visual workspace for sessions, code, terminals, live reviews, artifacts, and fleet administration. {.compare-copy}
:::

::: slot {name=right}
![CodeAlta TUI running keyboard-first in a terminal](assets/tui-home.png){.compare-shot}

CodeAlta TUI (`altatui`) {.eyebrow}

Keyboard-first terminal interface sharing the exact same `~/.alta` profile, providers, and sessions. {.compare-copy}
:::

::: frame {#surfaces-note x=96 y=892 w=1728 h=68}
<div class="surfaces-bar center"><b>One harness, five programs:</b> <code>alta</code> (Desktop) · <code>altatui</code> (TUI) · <code>altacli</code> (Scripts, CI &amp; ACP) · <code>altanode</code> (Headless host) · <code>altaserver</code> (Encrypted relay)</div>
:::

::: notes
Final light-mode breather. Start a session in Desktop, pick it up over SSH in TUI, or run the exact same agent loop headless in CI with `altacli run`.
:::

---

<!-- slide id="more" layout="cards" section="Everywhere" -->
# And so much <span class="grad">more.</span>

::: block {.chips .cloud}
<span class="chip on">Plan mode</span><span class="chip">Session notes</span><span class="chip">Delayed reminders</span><span class="chip">Background jobs</span><span class="chip">Message bookmarks</span><span class="chip on">Context usage meter</span><span class="chip">Smart compaction</span><span class="chip">Archived sessions</span><span class="chip">Built-in documentation</span><span class="chip on">Vega-Lite charts &amp; LaTeX</span><span class="chip">Diagram viewer</span><span class="chip">Images in prompts</span><span class="chip">File &amp; issue mentions</span><span class="chip">Disk usage analyzer</span><span class="chip on">Cloud Claude Code handoff</span><span class="chip">OpenTelemetry traces</span><span class="chip">Tool hooks</span><span class="chip">Command palette</span><span class="chip">In-app logs</span><span class="chip on">Config recovery</span>
:::

::: notes
Everything on this slide is built in and documented inside the app's Documentation tab. Pick two or three highlights tailored to the audience in the room.
:::

---

<!-- slide id="start" layout="content" section="Closing" -->
# Three steps to your first session.

::: steps
1. **Install CodeAlta** One command, everything included — Desktop, CLI, and built-in tools. Then type `alta`.
2. **Connect a provider** Sign in with a subscription, paste an API key, or point to a local `llama.cpp` server.
3. **Open a project** Pick a repository, send your first prompt, and inspect the work as it happens.
:::

::: block {.cmds .col .mt-md}
<div class="cmd plain"><i>$</i> curl -fsSL https://codealta.io/install.sh | sh<small>macOS · Linux</small></div>
<div class="cmd plain"><i>&gt;</i> irm https://codealta.io/install.ps1 | iex<small>Windows</small></div>
:::

::: notes
Click through the three cards. On first launch without a configured provider, CodeAlta opens the Providers setup automatically so getting started takes under a minute.
:::

---

<!-- slide id="closing" layout="hero" section="Closing" -->
::: shader {#closing-bg preset=custom speed=0.4 intensity=0.66 opacity=1 still=4000ms}
float blob(vec2 uv, vec2 c, float r) { return smoothstep(r, 0.0, length(uv - c)); }
void main() {
  float t = u_time * u_speed + 3.0;
  vec2 uv = v_uv;
  float ar = u_resolution.x / max(u_resolution.y, 1.0);
  vec2 p = vec2(uv.x * ar, uv.y);
  vec3 col = mix(vec3(0.082, 0.047, 0.200), vec3(0.035, 0.082, 0.114), uv.x * 0.6 + uv.y * 0.4);
  col += vec3(0.659, 0.333, 0.969) * blob(p, vec2(0.22 * ar + 0.10 * sin(t * 0.6), 0.68 + 0.09 * cos(t * 0.7)), 0.76) * 0.34 * u_intensity;
  col += vec3(0.310, 0.275, 0.898) * blob(p, vec2(0.50 * ar + 0.12 * cos(t * 0.5), 0.40 + 0.10 * sin(t * 0.9)), 0.82) * 0.42 * u_intensity;
  col += vec3(0.000, 0.820, 1.000) * blob(p, vec2(0.80 * ar + 0.09 * sin(t * 0.8 + 1.2), 0.62 + 0.08 * cos(t * 0.4)), 0.72) * 0.30 * u_intensity;
  gl_FragColor = vec4(col, 1.0);
}
:::

::: slot {name=kicker}
<div class="brand" data-enter="pop"><img src="assets/codealta-logo.svg" alt="CodeAlta logo"><span class="wordmark">Code<b>Alta</b></span></div>
:::

# Your next idea<br><span class="grad">starts here.</span>

Install CodeAlta. Connect a provider. Open a project.

::: slot {name=meta}
<div class="cmd" data-enter="rise" style="--enter-delay:240ms"><i>$</i> curl -fsSL https://codealta.io/install.sh | sh</div>
<div class="trust"><span><b>codealta.io</b></span><span>github.com/CodeAlta/CodeAlta</span><span>Open source · BSD-2-Clause · Built with .NET</span></div>
:::

::: notes
Close on the invitation: install CodeAlta, try it on a real issue in a repository you already know, and join us on GitHub. Thank the audience and open for Q&A.
:::
