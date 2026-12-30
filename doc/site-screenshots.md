# Updating the screenshots of the site

The pictures of CodeAlta Desktop on the website (`site/img/alta-desktop-*.webp`) are captures of the real window.
They are retaken when the window changes in a way every picture shows (the title bar, the sidebar) and when a
feature gets a page. This is how.

## What a capture is

- One capture is **2400x1500** pixels: the window at 1600x1000 CSS pixels on a display at 150%.
- Use the app's **Dark** theme to match the website's default dark background. Feature screenshots must not
  have a white background. Select Dark with the real theme control before capturing; do not recolor the
  picture or override theme colors with capture styles. Light captures are only for an explicit theme comparison.
- It is taken on the **developer instance** (`alta --dev`), which runs beside the normal one and has its own
  sessions and view state. Build the configuration the normal instance does not run from (`Release` when it runs
  from `bin/Debug` of this checkout, `Debug` otherwise: see "Debug or Release" in `AGENTS.md`) and start it:

  ```bash
  dotnet build src/CodeAlta/CodeAlta.csproj -c <Configuration>
  src/CodeAlta/bin/<Configuration>/net11.0/alta.exe --dev
  ```

- The developer instance serves an MCP server on `http://127.0.0.1:2583/mcp`. Three of its tools are enough:
  `resize_page` (the size of the page), `evaluate_script` (a function run in the page) and `take_screenshot`
  (the picture, as PNG). A script must return within about seven seconds: wait in the caller, not in the page.

A small client is all the tooling there is:

```python
import base64, json, urllib.request

def call(tool, arguments):
    body = {"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": tool, "arguments": arguments}}
    request = urllib.request.Request("http://127.0.0.1:2583/mcp", json.dumps(body).encode(), method="POST")
    request.add_header("Content-Type", "application/json")
    request.add_header("Accept", "application/json, text/event-stream")
    text = urllib.request.urlopen(request, timeout=180).read().decode()
    lines = [line[5:].strip() for line in text.splitlines() if line.startswith("data:")]
    return json.loads(lines[-1] if lines else text)["result"]

call("resize_page", {"width": 1600, "height": 1000})
call("evaluate_script", {"function": "async () => { /* set the scene */ return 1; }"})
image = next(block for block in call("take_screenshot", {})["content"] if block["type"] == "image")
open("capture.png", "wb").write(base64.b64decode(image["data"]))
```

## Dressing the page

Before a capture, a script adds a `<style>` and a small overlay to the page. Nothing is renamed or deleted, and
a restart of the instance removes both.

- Hide the tag of the developer instance: `.window-brand-tag { display: none !important }`.
- Show a [space](../site/docs/spaces.md) that holds public projects only, instead of hiding the others: the
  Explorer, the search and **Open project** then list nothing else. The pictures use four spaces: **Open source**
  (CodeAlta, Markdig, SharpYaml, Scriban and about ten more public projects, so that the Explorer looks like a
  real one), which is the one shown, **Work**, **Personal** and Default. They are made with `alta space create`,
  `alta space add` and `alta space update --description`, and undone afterwards (`alta space remove`,
  `alta space delete`, then `alta space reorder` to give Work and Personal their first `order` again): the spaces
  and the `spaces` line of the project files are in the profile, which the two instances share. Compare
  `~/.alta/spaces` and `~/.alta/projects` with a copy taken before: they must be byte-identical.
- The Explorer groups the projects under the [labels](../site/docs/labels.md) of the profile (`~/.alta/labels`,
  shared by the two instances): keep them, so that the Explorer looks like the owner's. Hide only the labels
  that hold no project of the shown space, by their id:
  `li.project-label-row:is([data-label-drop="stackrift"], [data-label-drop="upstream"]) { display: none !important }`
  (a sub-label is a row of its own: list its id too). Projects are siblings of the label rows, not their
  children: a `:has()` on the label row does not find them.
- The Default space lists every project. When a picture has to show it, hide the projects that are not public by
  the title of their row: `li.project-action-row:has(> button[title^="Name"]) { display: none !important }`.
- **Settings > Spaces** and the **New space** window list every project of the catalog, whatever the space shown.
  Hide the rows that are not public by the folder they have as title, with one `:not([title="C:\\folder"])` for
  each public project: `.space-pool li.space-project:not(...)` for the page, and
  `.space-project-checks > label:has(> input:not(...))` for the window.
- Show only the sessions of the scene:
  `.session-row:not(:has(> button[title^="A title"])):not(...) { display: none !important }`.
- Hide what only says the timeline is long: `.load-more-bar, .timeline-bottom-button`. A timeline now loads its
  earlier messages as it is scrolled up: click **Load all messages** before the dressing hides its bar.
- Hide the rows that name a folder of the account, and the empty rows that hold one:
  `.settings-file-location, .settings-file-locations` and `dl > div:has(> dd > .settings-file-location)` (the
  **Folder** and **Skill file** rows of Skills), the **Path** row of the Workspace popover and the **Created in**
  row of the work place choice, and the line of a tool call that names a worktree under `~/.alta/worktrees`.
- The keep-list of sessions also hides the rows of terminals, which are `.session-row`s: list their titles too.
- Hide toasts (`.bp6-toast-container`).
- Show hover-only controls (the buttons of a project row in `explorer`) with the `hover` tool: since NeoAstra
  1.5.0 it moves the browser's own pointer over the element (the system cursor stays where it is), so CSS
  `:hover` applies. It does so only while the page has the focus. Its answer says when it only dispatched
  events, but it also says so when the hover shows a control under the pointer that covers the element (the
  favorite star of a project row): so before capturing, check that the row matches `:hover` and that its
  controls are visible through their computed styles. Do not force
  `.project-row-action` or `.project-actions-trigger` visible with an injected style to stand in for hover.
- The minimize, maximize and close buttons of the window are drawn by the system and are not in the capture. Add a
  fixed 138x38 box at the top right with the glyphs `E921`, `E922`, `E8BB` of *Segoe Fluent Icons*, in
  `var(--text)`. A dialog that is open covers the page: append the box to the dialog.
- A window of the application (Settings, a tool call) remembers its size: click **Restore default size and
  position** in its header first.

## The scenes

Use real work on public repositories: CodeAlta itself, Markdig and SharpYaml. A scene is a short script that
closes every tab and dialog, opens what it shows and takes the capture.

For captures on isolated roots, use the `--allow-owned-host` command under **Isolated roots** in `alta --help`,
with temporary directories and a synthetic catalog.

| Picture | Scene |
|---|---|
| `home`, `explorer` | Three favorite projects open, a session with tool calls and a result. `explorer` is the left 1000 pixels of it, over the whole height: its foot has the spaces. |
| `explorer-cards`, `explorer-cards-new` | The Explorer switched to **Card view** with public sessions across `CodeAlta`, `markdig`, `SharpYaml`, `scriban` and `Chats` showing colored label strips, provider and model icons, one expanded sub-session card, and collapsed multi-sub-session bars beside a clean `markdig` session; `explorer-cards-new` crops the top-left (`1080x960`) with the **New session** quick popup open beside the sidebar. |
| `spaces`, `space-settings`, `space-new`, `space-activity` | The list of the space switch open over a session; **Settings > Spaces > Overview** with its cards; the **New space** window with a name, a description, **Start from: Copy the setup of Open source** and two projects ticked (a crop of the window, then **Cancel**); the foot of the Explorer (a crop of the bottom left). `spaces` and `space-activity` want sessions at work in the other spaces. |
| `labels`, `label-settings` | `label-settings` of 3.3.0 shows the real labels of the profile, with Parsers selected and the project list cut to the public projects. Before them: the Open source space with five labels made for the capture in that space (`alta label create --space open-source`, `alta label assign`): **Apps** (favorite: CodeAlta, lunet), **Parsers** (markdig, scriban, SharpYaml, Tomlyn) with its sub-label **Config formats** (SharpYaml, Tomlyn), **Native** and **Terminal**; every project folded but markdig, with its session **Coordinate two Markdig tasks** open. **Settings > Labels** with Parsers selected: its project list names the whole catalog, so hide the rows that are not public. Afterwards `alta label delete` each label (sub-labels first), remove the empty `~/.alta/labels`, and compare `~/.alta/projects` with the copy. |
| `subprojects`, `subprojects-explorer`, `subprojects-labels`, `subprojects-add` | Taken on isolated roots with `--mcp-port 2591` and a synthetic monorepo `contoso` under `%TEMP%`: a git repository with `services/{billing,payments,notifications,identity}` (a `.csproj` each), `apps/{web,admin,mobile}` and `libs/{core,ui}` (a `package.json` each), `tools/reports`, `pnpm-workspace.yaml`, and `vendor/telemetry-sdk` added as a git submodule; plus a plain project `hal9k`. The map has the labels Backend (Payments under it), Frontend and Shared, and every folder but `apps/mobile`, `libs/ui` and `services/identity`. `subprojects`: the Sub-projects window over the Explorer with Billing selected; `subprojects-explorer`: the left 560 pixels of the Explorer, 940 tall; `subprojects-labels` and `subprojects-add`: crops of the window on Labels (Payments selected) and Add folders (two folders ticked). No path of the account may show: no Workspace popover, no project selected whose welcome text is not under the window. |
| `subprojects-nested` | Taken the same way, with a synthetic repository `platform` under `%TEMP%`: its map has the labels Repos and Tooling and the folders `repos/{billing,checkout,identity}` and `tools/deploy`, each of the three in `repos` a git repository of its own; `repos/billing` has a map of its own with the labels Apps and Libs and five folders (`services/{invoices-api,payments-worker}`, `apps/billing-web`, `libs/{ledger,tax-rules}`); plus a plain project `hal9k`. The Sub-projects window of billing (opened from the gear of its group, its title says **platform › billing**) over the Explorer, with invoices-api selected and the **New chat** tab behind it, so that no path of the account shows. |
| `space-page` | **Settings > Spaces > Open source** on its **Resources** tab, with one provider turned off for the space so that the tab summary and the list show it. Turning it off writes `spaces = [...]` on that provider in `~/.alta/config.toml`: copy the file before and put it back after the capture (then **Reload** on Providers). |
| `split-side`, `split-stacked`, `split-three` | A session and its sub-agents in panes (the `…` button of a pane, **Split right** or **Split below**). |
| `notes`, `context-usage`, `modified-files`, `tool-details` | One session with its notes, the context window of the context ring, a modified file, the window of a tool call. |
| `prompt`, `more-menu`, `remote-control` | A crop of the prompt of a **Claude Code** session (so that the prompt-cache timer shows) with a background job running (`alta job start` of a ten-minute sleep) and a draft typed in; the **⋯** menu of that prompt (a crop); **Remote Control: off** chosen in that menu, its popover (a crop). Never turn Remote Control on. |
| `adaptive` | A crop of the **Adaptive** section of **Settings > Models**, set up with the recommended levels (Codex and Claude Code signed in), with **How to choose the models** open, from its top rule to the link to Artificial Analysis. `[models.adaptive]` is written to `~/.alta/config.toml` by **Set up Adaptive**: take it out after the capture unless the owner keeps it. |
| `markdown-editor` | The CodeAlta Desktop code editor showing a Markdown file in **Rich** WYSIWYG mode (`2400x1500`) with the Files sidebar collapsed, a GitHub Tip alert, interactive task list checkboxes, an interactive Markdown table, inline and display KaTeX equations, a Mermaid flowchart, the formatting toolbar and the floating Outline panel. |
| `math-editor` | A crop of the code editor pane on a Markdown file of formulas in `tmp/` of CodeAlta (attention, Maxwell's equations in `aligned`, chemistry, Adam's update rule, a matrix inverse, two footnotes), shown as **Text**, with the caret in the second row of Maxwell's equations so that they are drawn above it. A blank line before that block keeps the drawing off the text above. Close the other tabs of the editor first. |
| `chart-message` | A crop of one answer of a session of the developer instance, six pixels around its card, with the page 1220 CSS pixels wide so that the card is about 890 wide. The session was asked for a chart of the tests passed per project, colored by suite, from a CSV file in `tmp/` of CodeAlta (columns `project`, `suite`, `durationMs`, `passed`, `failed`; eight rows, one project with two suites): the agent answers with a `vega-lite` block that names the file and one sentence. Wait until the chart is drawn (the first one starts its worker), with nothing hovered. |
| `mcp-session`, `mcp-tools` | Crops of the **MCP in this session** window (the MCP status above the prompt) of a CodeAlta session of Claude Code on Haiku, whose prompt asked to run `alta mcp activate ultramcp`: on **In this session**, with `ultramcp` in use and its tools; then on **All servers**, searched for "screenshot", with `take_screenshot` of `codealta-dev` opened on its arguments. The session is a disposable one of the developer instance; blur the focus before each capture so that no button shows its ring. |
| `session-config`, `model-search`, `provider-search`, `model-tiers`, `models` | The Agent chip picker (tiers on top, the **Permissions** row, then the **Review before commit** row) and its model list filtered by "haiku", on a session of Claude Code with Adaptive set up, so that Adaptive shows under the tiers (crops); its provider list with three favorites (Claude Code, Codex, Copilot) set for the capture in `codealta.desktop.providerList.v1` of the local storage of the developer instance and put back after it (a crop). Hide what shows around the picker by style: the welcome of a new chat, the placeholder of the prompt, the machine chip; the top of **Settings > Models** (a crop of the window) and the page filtered by "Opus 5.5", which lists one model through Anthropic, Claude Code, Copilot and the ACP agents (Copilot (ACP), Cursor). The tiers are a `[models.tiers]` table appended to `~/.alta/config.toml` for the capture and the file put back byte-identical after it. |
| `new-session`, `worktree-new`, `worktree-existing`, `new-session-popover` | The New session tab of markdig; the work place popover of its Workspace chip on **Worktree** with **New worktree**, then with an existing worktree chosen in the **Worktree** list (crops; set **Project folder** again after); the form of the **+** of a project row. |
| `pull-request`, `workspace-popover` | The Workspace popover of a session with its **Pull request** menu open (a crop); the Workspace popover of a session in a worktree (turquoise chip), a crop: CodeAlta's "Mention worktrees in the readme" with its `bronze-teide` worktree made for it (`worktrees_temp.py on`, `off` after), the timeline hidden behind the popover, and the path shown from `~` (its text is rewritten in the page so that it does not name the account). |
| `session-browser`, `archived-sessions`, `search`, `help`, `open-project`, `file-selection`, `move-to-space`, `child-sessions` | The dialogs, each at its default size. `archived-sessions` and the **Archived** group of `search` need archived sessions: `alta session archive` three old test sessions of markdig and SharpYaml and `alta session restore` them after. `move-to-space` and `child-sessions` are crops of their window, opened from the menu of a session row (**Cancel**); `child-sessions` shows active sub-agents (**At work**) with **Stop all sub-agents…** beside **Delete with all child sessions…**. |
| `settings`, `prompts`, `skills`, `mcp`, `logs`, `pull-request-settings`, `session-settings`, `speech-settings`, `copilot-skills`, `copilot-agents`, `copilot-mcp` | A page of Settings over a session. Never the Configuration file page. Scroll the navigation so that the selected page shows (its search field stays at its top). The project of the session in front decides the project skills and MCP servers listed: `skills` (the **Profile an application with Ultra** skill selected) is over a markdig session, `mcp` over a CodeAlta one. `mobile-settings` needs an instance that serves the phone page: on the developer instance, while the normal one holds the port, the page says the address is in use. Take it on a profile of its own (`alta --profile <new folder> --mcp-port 2591`, **Skip** the provider guide), with Mobile turned on and both ports set to 2594, Settings made larger twice; blur the host of the address in the capture. Afterwards turn Mobile off there, check that `tailscale serve status` lists the port of the normal instance only, exit the profile and delete its folder. The `copilot-*` pictures need `.github/agents/*.agent.md`, `.github/skills/<name>/SKILL.md` and `.github/mcp.json` in the CodeAlta folder, added for the capture (**Reload** on the page) and removed after it. `speech-settings` is a crop of the window. `settings` is the top of **Appearance** (the **Theme and colors** and **Fonts** cards) over the **Quote indicator scalars** session of SharpYaml (3.3.0; before, **Name the merge key** with its **Changes** tab on the right); a **Welcome** tab shown there names the build: hide `.landing-version`. |
| `settings-search`, `settings-search-global` | Settings over the **Quote indicator scalars** session of SharpYaml with "tab" typed in **Search settings** at the top of the navigation: results of three pages, the other pages dimmed and the counts beside the pages that match. The `Ctrl+P` search window with "darker dark theme" (a crop of its window): conversations of public sessions, the **Settings** group, the guide. Read the conversation rows: a broader word lists plans whose text names sessions by id. Type in the field with `type_text` after focusing it: a value set by script into the search of the window can land in the filter of the Explorer. |
| `settings-agent-change` | A disposable SharpYaml session of the developer instance (`alta session create --model-ref codex:gpt-6.1-sol@low`) asked to run `alta settings set sessions.prompt_suggestions false --show`, captured while the toast and the glow show (`tmp/release-3.3.0/shots/agent_change.py` polls the page and captures at once). The toast is drawn under the Settings window that `--show` opens, which hides its second line and **Show**: the window is moved down 36 CSS pixels for the picture (`transform` and `height` of its `.app-window`), as a user could drag it. The change is written to the shared `config.toml`: put the copy back after each try. |
| `browser-settings`, `browser-settings-own`, `browser-session` | **Settings > Extensions > Browser** at its top, and scrolled to **Your own browser** and **Browsers found**, the navigation scrolled to show the selected page. A disposable CodeAlta session of the developer instance (Codex, low) asked to "Open https://codealta.io in a browser with the browser tools, take a screenshot of the page, then open its Documentation link and take a second screenshot", its activity unfolded and the timeline at its top (`alta`, `navigate_page`, `take_screenshot` and the screenshot). Close its browser with the **Browser** chip of the composer, and check that no Edge of `~/.alta/dev/browser` is left. |
| `acp-registry` | The **ACP registry…** window of **Add provider** (a crop of the window). Taken on the developer instance, which runs the built-in plugins: adding an agent there writes it to the shared `config.toml`. |
| `antigravity-registry`, `antigravity-provider` | `antigravity-registry`: crop of the **ACP registry…** dialog filtered by `Antigravity` showing the Google Antigravity card (`agy` binary, version, Added/Open/Add another). `antigravity-provider`: crop of the **Google Antigravity** provider form on **General** in Settings > Providers (expanded vertically so Account, Agent, Usage meters and New sessions fit without scrolling, with the user home path masked as `~`). |
| `mobile`, `mobile-approval`, `mobile-jobs` | Since 3.3.0, taken on the fixture server of the phone's browser tests (`src/CodeAlta/frontend/src/mobile/fixtureServer.ts`), not on a running CodeAlta: `tmp/release-3.3.0/shots/phone_fixture.mts` (run with the `tsx` of the frontend) bundles the page from the sources, fills the fixture with sessions of public projects (a session that waits for the approval of a `git push`, one with three background jobs, a markdig session at work), signs in with the fixture's own token and drops the fixture's machine name. `mobile` is the list, a session and its model sheet; `mobile-approval` the list with **Waits for your approval** and the approval card above the prompt; `mobile-jobs` the **2 in the background** line, the list of jobs and the output of one. `make_phones.py` (from 2.0.0) frames them. Before 3.3.0: three captures of the phone page of the Mobile plugin, each drawn in a phone frame on a transparent 2400x1500 canvas (`tmp/release-2.0.0/phone.mjs` and `make_phones.py`, kept from 2.0.0). The page is served on `127.0.0.1` by the instance that runs the plugin, the normal one on its saved port and the developer instance on 2588. Pair separately with the developer instance. If you capture from the normal instance, look only, send nothing. `phone.mjs` starts a headless Edge at 390x844 at 3x in the dark scheme, signs in with the token (the fragment `#k=<token>`, read from the file and never printed nor put on a command line), filters the list to the CodeAlta project (the project list itself names every project: never capture it), hides the name of the computer (`.scope-machine` and the foot of the page) and the install banner, and takes the list, a session scrolled to its middle, and the model sheet of its prompt. `make_phones.py` adds a status bar, the frame and a shadow. Read every line of the three captures: the live line of a running session shows the words of its agent. |
| `mobile-machines` | Taken on the same fixture server, by the browser test of the machines: `CODEALTA_SHOTS=<folder>` with `src/mobile/mobileMachines.browser.test.ts` writes its captures at 3x (`machines-all.png`, `machines-sheet.png`, `machine-session.png`), which are framed side by side on a transparent 2400x1500 canvas. Its machines and sessions are the synthetic ones of the test. |
| `speech` | The **Set up dictation** popover of the microphone of the prompt (a crop). It shows once the choice of the microphone is not confirmed: set `codealta.desktop.speech.microphone.v1` to `{"device":null,"confirmed":false}` in the local storage of the developer instance, reload the page, press the microphone, take the picture, **Cancel**, and put the key back. Check that the name of the microphone says nothing private. |
| `code-editor`, `editor-search`, `editor-session`, `editor-preview`, `editor-new-file`, `changes` | The code editor and the Git tab of SharpYaml, with changes made for the capture. |
| `git-history`, `git-rebase` | The Git tab of CodeAlta in **History** mode (`2400x1500`, Explorer collapsed, a commit selected so the commit inspector, changed files and diff show below the colored branch graph); `git-rebase` is a tight crop of the **Interactive rebase** dialog opened from a commit menu with Pick, Reword, Squash and Fixup actions shown (**Cancel** after capture). |
| `provider-usage-quickview` | Crop of the bottom prompt toolbar and open **Provider usage** quick-view popover on a clean CodeAlta new-session tab (`2200x808`), showing the compact usage gauge beside the context ring and the multi-column subscription meters across enabled providers. |
| `theme-dark`, `theme-light`, `themes` | One scene in each theme; `themes` is a montage of six color schemes. |
| `scene-session`, `scene-picker`, `scenes-gallery` | Taken on the `markdig` session ("Explain the pipeline of extensions", Explorer collapsed, unselected tabs, `.flexlayout__tab_button_overflow`, `.window-brand-tag`, `.composer-provider-alert`, `Load all messages` and dev Turn statistics hidden) using ephemeral `alta scene preview builtin:<id> --session <id>` (cleared with `none` after). `scene-session`: full 2400×1500 capture of `builtin:crystal-grotto`; `scene-picker`: tight crop of the **Choose a scene** dialog opened via `/scene` over that session with `Crystal Grotto` selected on the **Conversation** preview stage and focus blurred; `scenes-gallery`: 3×2 montage (`3648×1521`, six 1200×750 panels, quality 95) of `sky-lanterns`, `cyber-rain`, `sunlit-atelier`, `circuit-trace`, `synth-grid` and `autumn-foliage`. |
| `scene-lighthouse`, `scene-cherry-blossom`, `scene-split`, `scene-new-session`, `scenes-gallery-nature` | Taken like the row above (`tmp/release-5.4.0/shots`), saved at quality 95. `scene-lighthouse` and `scene-cherry-blossom`: the `markdig` session. `scene-split`: "Find where anchors are resolved" of SharpYaml over `sky-lanterns` in the left pane, the `markdig` session over `lighthouse-storm` in the right one, which has the focus and gives the window its palette; the Notes chips, which cover the text at that width, hidden. `scene-new-session`: the New session tab of markdig over `northern-lights`, set with `alta scene apply --scope global` on the developer instance (its `preferences.json` is its own; `none` after), with the machine chip and the name of the provider hidden. `scenes-gallery-nature`: 3×2 montage of `winter-snowfall`, `desert-dunes`, `orbital-horizon`, `mountain-sunset`, `misty-pines` and `ocean-tide`. |
| `work-items`, `issues`, `sub-agents`, `sub-agents-stop`, `conversation-width` | The Work items tab (All projects, a task selected) and the Issues tab of CodeAlta (an issue with a comment selected), each with the **Runs with** Agent chip of the selected item; a session with more sub-agents than the sidebar lists (five); `sub-agents-stop` is a crop of the **Sub-agents at work** popover over the composer chip with three active sub-agents and **Stop all sub-agents…**; a conversation at 70% (`alta appearance set --session <id> --session-width 70`, then `default`). |
| `terminal`, `worktrees`, `automations`, `plugins` and their close-ups | They need state that is built for them (a running terminal, two worktrees, automations in the project configuration, a temporary plugin) and removed afterwards. |
| `terminal-paste` | A disposable CodeAlta session of the developer instance asked for a `console` block of the build and test commands (with a `# ` comment line) and a one-line `powershell` block, the Explorer and the other tabs closed. The prompt of the user names the account: in the terminal of the session set `$Global:__CodeAlta.Prompt = { "PS $($PWD.Path)> " }` (with `alta terminal send`), not `function prompt`, which takes the place of the shell integration and leaves the terminal busy. Then **Paste in terminal** on the `console` block, the focus blurred, nothing run. |
| `secrets-overview`, `secrets`, `secrets-environment`, `secrets-vaults` | Taken on isolated roots, never on the shared secret store: four synthetic projects (`acme-web`, `acme-api` and `contoso-portal` with an `[env]` in their `.alta/config.toml`, `docs-site` without), a 1Password vault whose **Path of op** is a fake `op.cmd` that answers `account list`, `whoami` and `read` with made-up values, five secrets bound to its items in `secrets/bindings.json`, one secret and one variable added through **Set it…**, `ACME_GH_TOKEN` limited to the two acme projects, and a Bitwarden vault `Team` without its program. Settings made larger once; each tab captured and cropped to the Settings window. |
| `model-providers` | The one picture of the provider form taken on the developer instance, as the owner asked: **Settings > Providers** made larger twice (its **Larger** button, so that it covers the page), a Claude Code provider of the owner selected on **General**, with its CLI box and the real **Usage** of its subscription. The rows of the providers that are not ready there (the developer instance cannot unlock the vault that holds their keys) and the tab strip (`.session-tabs`) are hidden by style. Check that the form names no account: the command of the CLI box is written from `$HOME`. **Restore default size and position** afterwards. |
| `add-provider`, `codex-cli`, `acp-provider`, `provider-hidden-models`, `provider-environment` | Taken on a profile of its own, see "The provider form" below. `add-provider`: a crop of the Settings window and of the **Add provider** menu, which reaches under it, with two providers in the configuration. `codex-cli`: the whole page with the Codex CLI provider added from that menu and tested, not signed in, on **General**; its panel names the folder of the profile, rewritten in the page from `~\.alta`. `acp-provider`: a crop of the form of GitHub Copilot added from **ACP registry…** and tested, Settings made larger once. `provider-hidden-models`: a crop of the form of OpenRouter on **Models**, Settings made larger twice on a 1600x1060 page so that the tab does not scroll, with rules typed in and never saved (`.*` hidden; `^anthropic/claude-.*-5`, `^openai/gpt-6` and `google/gemini-4-argon` shown), then **Revert**. `provider-environment`: a crop of the form of Codex CLI on **Advanced**, from its title to the end of **Environment**, with a typed row and a row whose value is chosen in the menu of its key button (a secret added in **Settings > Secrets** of that profile with a placeholder value), never saved. |
| `worktree-manager` | The **Worktrees…** window of SharpYaml with two worktrees made for it beside the project (`git worktree add -b alta/<name> C:\code\SharpYaml.worktrees\<name>`), so that no path names the account; removed with their branches after. View only: do not select or remove worktrees in the window. |
| `fleet-model-servers`, `fleet-model-servers-models`, `fleet-model-servers-builds`, `fleet-model-servers-update`, `fleet-model-servers-discover`, `fleet-model-servers-tile` | **Settings > Fleet > Model servers** made larger to the width of the window (its **Larger** button), over a session of a model server, on this computer (RTX 4070 and RX 7600 XT, ROCm through Lemonade) and pc-ai, both with servers that run. `Servers`: two rows of pc-ai checked. `Models`: sorted by **State**, a download of a few GB under way at the top (removed after), and a model open on its measured fit. `builds`: the llama.cpp tab with this computer open. `update`: a crop of **Update all now…** with `b12110` typed (**Cancel**). `discover`: the Discover models tab, the Explorer folded, a model of unsloth open for this computer. `tile`: a crop of the **Model servers** tile of **Fleet > Overview**. Hide `.model-servers-unreachable` (old pairings of the developer instance), `.model-servers-disk-foot` and the **Path** row of a model (they name the account folder), and the notice of an action. |
| `fleet-canvas` | The Fleet tab with paired and relayed machines and sessions of public projects. Crop below the tab strip so that the developer badge and unrelated tabs are not in the picture; keep the real machine state and session rows unchanged. |
| `statistics-overview`, `statistics-activity`, `statistics-models`, `statistics-tools`, `statistics-tools-time`, `statistics-projects`, `statistics-filters` | The Statistics tab beside a session tab, in the dark theme, with the numbers of a real profile for a space of public projects. `overview` is the last 90 days by week, the time by project; the pages are taken from their top, and `tools-time` is the Tools page scrolled to its end; `filters` is a crop of the bar with the **Filter** menu open. |
| `statistics-history`, `statistics-history-reading`, `statistics-sessions` | With the sessions of the developer instance itself: the first card of the tab (a crop), the tab while the history is read, and the Sessions page of the last 30 days. |
| `statistics-session-menu` | The context menu of a public-project session, showing **Statistics of this session**. This does not open or export any Statistics data. |
| `documentation`, `landing` | The shipped guide and the Welcome tab, in the dark theme with the Explorer hidden. Use public guide content and inspect all recent project/session labels before capture; do not create shared catalog entries just to dress the page. |
| `canvases`, `canvas-board`, `canvas-agent` | The Canvases page with the two canvas samples; a session whose agent used `alta canvas` and `alta statistics`, alone, and with the Board tab of the `canvas-board` sample in a pane at its right. |
| `plugin-buttons` | The top of the window with the buttons of the `canvas-checklist` sample and its Checklist tab (a crop), taken with the sample in `C:\code\CodeAlta\.alta\plugins` and a CodeAlta session in front. |
| `plugins`, `plugin-buttons-settings` | Taken on a profile of its own (`alta --profile <new folder under %TEMP%> --mcp-port 2591`, see "The provider form"), which has the plugins that ship with CodeAlta and no folder of the account in a card. `plugins`: **Settings > Plugins** made larger twice, with a source plugin added by **New plugin** (`commits`), its `[Plugin]` attribute given an `Icon`, a `Color`, a `Version`, an `Author` and `Tags`, a `plugin.webp` copied beside its `plugin.cs`, then **Build and reload**. `plugin-buttons-settings`: a crop of the Statistics card with its **Buttons** chip open. Both are saved as lossy WebP (quality 93): the pictures of the cards double the size of a lossless file. The pictures of the cards themselves are `src/CodeAlta/frontend/public/plugin-covers/<id>.webp`, 680x255, cut from the middle of a wider illustration. |
| `plugins-git` | Taken on an isolated profile (`alta --profile <new folder under %TEMP%> --mcp-port 2591`) with a synthetic `contoso-app` project whose `.alta/config.toml` declares two `[plugin_sources]` entries (`deploy` pinned to a tag and commit under `plugins/deploy`, and `repo-browser` at repository root). **Settings > Plugins** enlarged, **Project: contoso-app** and **External** selected, **Install from Git** open with `https://github.com/windischb/codealta-repo-browser`, and the `deploy` card's revision details expanded. Temporary paths are masked as `~/code/contoso-app/.alta/config.toml`, saved as lossy WebP (quality 93). |
| `bookmarks`, `bookmark-rail` | The Bookmarks tab beside two session tabs, with bookmarks of messages of three public projects and one bookmarked session; a session with a bookmarked message and the rail of marks at the right edge of its timeline. |
| `fork-rewind`, `session-menu`, `new-session-popover` | The **Fork or rewind** window of a session of four turns, with the third turn selected (`/fork` from the search); a crop of the Explorer with the menu of a session that has sub-agents (**Fork…**, **Child sessions…**, **Move to space…**, **Archive…**); the form of **+** on a project row over a session. |
| `system-prompt`, `entry-appearance` | The window of a **System prompt changed** row of a session whose agent prompt went from Default to Plan (**Changes** tab); **Settings > Appearance > Entry appearance > Customize** on a type of entry, over the Settings window. |
| `model-search`, `session-settings`, `session-attribution`, `tabs` | A crop of the picker of the prompt bar with the model list filtered by a word; **Settings > Sessions** at its top, a crop of the Settings window at its default size (**Restore default size and position**), with its **Session titles**, **Prompt suggestions**, **Reviews** and **Session tabs** cards; the same page scrolled to **Why CodeAlta signs its work**, a crop of that panel and of the **Commits** and **Comments and messages** cards under it (never turn a line off or save a text for it: the dialog that asks is not a picture); a crop of the tab strip with kept tabs and a tab with an italic title. |
| `tab-switcher` | The top 800 pixels of a capture: four kept tabs of disposable sessions of public projects (CodeAlta, markdig, SharpYaml, scriban, each with one read-only answer of Codex at low effort), the Explorer folded, the CodeAlta session in front, and the switcher opened by a `keydown` of `Tab` with `ctrlKey` dispatched in the page: no `keyup` follows, so it stays open for `take_screenshot`. Hide the provider alert of the composer (`.composer-provider-alert`). |
| `prompt-hints`, `model-reference-picker`, `snippets`, `quote-selection` | Taken on the `markdig` session ("Explain the pipeline of extensions", Dark theme, Explorer folded, unselected tabs, `.window-brand-tag`, `Load all messages` and dev Turn statistics hidden): `prompt-hints` is a crop of the empty, blurred prompt showing the two-line placeholder (`?`, `/`, `!`, `@`, `#`, `Ctrl+M`, `Ctrl+Shift+S`); `model-reference-picker` is a crop of the `Ctrl+M` dialog filtered to `codex` so only standard Codex models and effort dropdowns appear; `snippets` is a crop of the `Ctrl+Shift+S` Snippets popup with three temporary project snippets created in `markdig/.alta/snippets/` and deleted immediately after capture; `quote-selection` is a crop of the assistant answer with its final sentence selected and the floating **Quote** / **Copy Markdown** bar below it. |
| `provider-updates` | A crop of **Settings > Providers** in the developer instance with `.settings-file-locations` and `Failed` provider rows hidden, scrolled to the top of the enabled list so **Update** badges and the header **Update all** button are shown, and **Copilot (ACP)** selected on the right so no personal email, vault or local account path appears. |
| `session-attachments` | A crop of the **Attachments** window of a session of the developer instance on CodeAlta, at its default size (**Restore default size and position**), the tiles at 200 (a press on the slider), every visible image drawn and nothing hovered. The session is made for the picture with `alta session create --project <CodeAlta> --tier quick` and one read-only prompt sent with `alta session send --attachments <file>`: five pictures of `site/img` converted to PNG (`dwebp`; `--attachments` takes an image as `image/png` only, any other type is a file), a CSV and `doc/site-screenshots.md`; the prompt asks to read twelve other pictures of `site/img` with the tool that reads images, so that the window has pasted images, images of a tool named by the file they read, and files. A display at 200% is cropped to the window and resized to 75%, saved at quality 95. |
| `focused-timeline`, `skill-search` | A CodeAlta session of **Claude Code** (Haiku) with three read-only turns (`tmp/release-1.9.3/scene_timeline.py`, `capture_live.py`), the Explorer closed and the other tabs closed: the frame taken while the last turn works, its line live with three steps under it, the earlier work folded under thoughts. Codex at low or medium effort often writes no thought, which leaves **Calling tools…** as the headline. `skill-search` is a crop of the search window opened with `/` in the prompt of that session, at its default size (**Restore default size and position**). |
| `issues-jira` | The Issues tab of CodeAlta with **Jira** chosen, the list of its projects (**All projects**) and a Jira issue open, over three Jira projects of a test site. |
| `search-meaning` | A crop of the **Search by meaning** dialog (`/search_meaning` in the search window) on the developer instance, before **Turn on**, with a few dozen sessions of the public projects (`tmp/release-1.10.0/make_sessions.py` sends short read-only prompts with the quick tier). **Turn on** writes `[search] semantic = true` in the `config.toml` the two instances share: copy the file before, put it back after, and delete the model and the runtime it downloaded under `~/.alta/cache` when they were not there before. |
| `search-canvas`, `search-explore`, `search-window` | Search by meaning on and complete (`alta search status`: `coverage` 1) over the same sessions: Granite with four batches at once indexes them in a minute where EmbeddingGemma 2 takes most of an hour on a small VM, and the pictures do not name the model. The Search canvas (`alta canvas open search`) on **Overview**, and on **Explore** with "how is the language of a fenced code block written to HTML", which finds the French session "Renderer de HTML" by its meaning; the search window (`Ctrl+P`) with "keep the scroll position when new messages arrive", a crop of its window. Move the browser's pointer off the rows with the `hover` tool on the **Overview** tab: a row under it stays highlighted. The Explorer hides the test sessions of the developer instance. The **Activity** page wants days of searches to be worth a picture. |
| `windows` | Not a capture of the page: a screenshot of the whole Windows desktop (3456×2168, with the taskbar) taken by hand, the main window snapped on the left with a New session tab above Statistics, and **Window 2** on the right with a session. Two native windows cannot be taken from one page, so retake it the same way, and check that nothing private shows. It is also the picture of the Windows chapter of the front page. |
| `windows-settings` | **Settings > Windows** of the main window, with **Restore windows at startup**, the main window and a kept **Review** window (a session tab moved there with **Move to window > New window**, the name, icon and color set from its badge). Close and forget the **Review** window after the capture. |
| `review-plan` | A plan of SharpYaml under review: a session in Plan mode that wrote a plan under `.alta/plans/` and asked for its review with `alta review request file`, the plan open in place of the timeline with a comment or two. Remove the plan after the capture; its review is kept by the developer instance only (`~/.alta/dev`). |
| `mcp-app` | A CodeAlta session of Codex whose agent activated the `budget` server (`npx -y @modelcontextprotocol/server-budget-allocator@2.0.3 --stdio`, an example of ext-apps) and called its tool directly: the prompt asks to "activate the budget MCP server, then call its budget allocator tool directly". A call through `alta mcp tool call` also shows the view, under the `alta` call. The view, opened with **Show view** when the session was not open during the call, and the timeline scrolled to its top. |
| `mcp-skill`, `mcp-skills-settings` | The approval card of a CodeAlta session that loads `transformers-js` of the Hugging Face server (`"hf": {"type": "http", "url": "https://huggingface.co/mcp"}`, no account needed), with **Show the skill** pressed; then **Allow once**. Create the session after the server was connected once (an `alta mcp skill list --server hf`), or its prompt does not list the skills of the server and the agent uses the server's own file tool instead. **Settings > Skills** with `transformers-js` selected and the list scrolled to the **From the MCP server hf** section. The servers are added to the tracked `.alta/mcp.json` of CodeAlta for the captures and the file is put back with `git checkout`; delete the files the captures wrote under `~/.alta/cache/mcp/skills` and `~/.alta/cache/mcp/tools` afterwards. |
| `workflow-run`, `workflow-tab`, `workflows` | A CodeAlta session of **Claude Code** (Haiku) whose prompt asks for "a visual tour of CodeAlta from its user guide (site/docs) with a workflow of three steps" (plan, explore in parallel, write) that ends its turn and lets the run go on: its timeline from the prompt, with the graph of the run and the start of its **Workflow** message; the tab of that run (**Open run**); the **Workflows** tab of CodeAlta with the samples shown and a run of the `research` sample in progress (`alta script run research --project markdig --arg tier=quick`), the runs of test sessions hidden by style. Rename the sessions of rehearsals (`alta session title <id> --set`): the list of runs names them. The scripts are in `tmp/release-3.0.0/video` and `shots`. |
| `workflow-present` | A CodeAlta session of **Claude Code** (Haiku, Low) named "Compare the providers of CodeAlta", whose prompt asks for one exec script with `step("read")` and `step("compare")` that `present()`s a line naming the pages it read, then a report "## Providers of CodeAlta" with a table of seven providers and a "Next: ..." line, and returns only a count. The Explorer folded, the other tabs, their dividers and overflow hidden by style, the **Turn statistics** card of the build hidden, the branch chip set to `main`, the timeline scrolled to the prompt. |
| `canvas-flow` | The Pipeline tab of the `canvas-flow` sample (`alta flow open`), the Explorer folded and the other tabs hidden, the view fitted (**Fit view** of its controls) and the running ".NET tests" step selected so that its panel shows **Start**, **Done** and **Fail**. The pipeline is the same at each start of the plugin; **Reset** brings it back. |
| `canvas-plot` | The Test runs tab of the `canvas-plot` sample, copied into the project plugins of CodeAlta (`.alta/plugins/canvas-plot`, removed afterwards) so that the developer instance started in that folder loads it, opened from the Canvases page. Dark theme through the theme control, the other tabs hidden by style (`.flexlayout__tab_button` not selected, `.flexlayout__tabset_tab_spacer`), and the tip of the durations chart shown by a `pointermove` dispatched on its `<svg>` at 78% of its width and 30% of its height (the Desktop run of Nov 6). The runs are the same at each start of the plugin. |
| `alta-workflows-codemode` | Not a capture: the poster of the video of the front page, the frame at 28 seconds of `alta-workflows-codemode.mp4` (ffmpeg), as lossy WebP. |
| `review-changes` | The Git tab of SharpYaml in review mode (**Review** in its header), with a change made for the capture, a comment on a line of the diff, a file marked **Viewed** and the review bar. Reverse the change after the capture, and delete its comments. |
| `artifacts-catalog` | The **Artifacts** tab with the other tabs hidden by style: the type cards of **Make something new** and five cards of CodeAlta, the built-in `codealta-presentation`, `quarterly-review` and `meridian` samples and two Page artifacts made for the capture in `artifacts/` (an HTML dashboard of the release, a Markdown table of the test suites). A Page captures its thumbnail (`card/banner.jpg`) when it is shown; a Slides or Design System editor does not, so the thumbnails of the samples are cut from their Focus view (a slide, the System Overview artboard). Delete the two artifacts (`alta artifact delete <key> --delete-files`), the `card/` folders of the samples and the `~/.alta/projects/codealta-<key>.md` an Edit with AI session adds, then `git checkout .alta/projects.toml`. |
| `artifact-comments` | The Page dashboard of `artifacts-catalog` at 67% in a pane on the right, with **Comment this artifact** open, beside its **Edit with AI** session on the left. Three comments made in the page with real input: a click on the Tests number, a click on a row of the **New in 5.0** table, a drag over two bars of the chart (the area keeps its **Picture**, shown open). The session (Claude Code) was asked to count the artifact tests, update the tile, reply to its thread and mark it addressed. A comment in the frame of an artifact needs trusted input: start the developer instance with `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=<port>` and send `Input.dispatchMouseEvent` over that port (`tmp/release-5.0.0/scenes/cdp.mjs`); `click_at` does not reach the frame. Set the zoom and the width of the pane before drawing an area: its pin keeps the place it was drawn at. |
| `design-system-board`, `design-system-specimens`, `design-system-focus`, `design-system-new-page` | The built-in `meridian` sample (`artifact-design-system/samples/meridian`), full-width with the other tabs hidden. `board`: Board view fitted on the Foundations artboards, System Overview selected, **Artboard frame** folded and **Colors** open in the inspector. `specimens`: the **UI & Deck Specimens** group fitted, Components — Light Mode selected, the inspector widened by its edge to show the Light, Dark and High-contrast columns of **Tokens**. `focus`: that artboard in Focus with **Audit** and its passing pairs open. `new-page`: a crop of the **New Page** window of the Artifacts tab, titled "Q4 Architecture Review" in CodeAlta with Meridian as its design system, then **Cancel**. |
| `antigravity-session` | A markdig session of the developer instance on **Google Antigravity** (Gemini 4 Hydrogen), asked "Explain briefly how emphasis (* and _) is parsed in this project, naming the main files. Read only, no edits.", its activity unfolded (model row, tool calls, thoughts) and the timeline at its top, the other tabs hidden by style. |
| `slides-focus`, `slides-rich`, `slides-board`, `slides-sorter`, `slides-agent`, `slides-overview`, `slides-speaker`, `slides-export` | Taken full-width (Explorer collapsed, opened from the **Artifacts** tab with unselected tabs hidden) in Dark theme using the built-in `codealta-presentation` (dark keynote) and `quarterly-review` (warm archival paper & espresso-brown corporate deck) samples under `src/CodeAlta.Catalog/BuiltinSkills/artifact-slides/samples/`. `slides-focus`: `codealta-presentation` slide 1 with Slides filmstrip + Elements inspector (`hero-bg` shader); `slides-rich`: `quarterly-review` slide `tech-architecture` showing Mermaid flowchart + KaTeX SLA math + light-mode C# syntax highlighting; `slides-board`: `codealta-presentation` Board view fitted; `slides-sorter`: `quarterly-review` Sorter view with 2×2 KPIs, chart, dimmed skipped appendix, and espresso closing slide; `slides-agent` (5.0.0): a new Claude Code session of `quarterly-review` on the left, asked to show the chart of `revenue-chart` as a line chart and replace its last bullet, its one-sentence answer, and the deck in Focus on that slide on the right (`git checkout` the deck after); `slides-overview`: `codealta-presentation` presented from slide 12 (`present.start {from:12}`) with all its slides shown (`G`); `slides-speaker`: `codealta-presentation` in dual-window Speaker View (`present.start {from:1,speaker:true}`) on slide 12, reached from **All slides**; `slides-export`: `quarterly-review` on `revenue-chart` with the Export format menu open showing `.pptx`, `.docx`, `.pdf`, `.html`, `.zip`, and `.md`. |

Changes made for a capture are applied as patches and reversed after it. Record `git status`, `HEAD` and
`git stash list` of each repository before, and compare after: they must be the same.

Settings changed for a capture (theme, color scheme, width of the conversation, number of recent sessions) are
put back. So are favorites and open projects.

What the scenes with state of their own need:

- **Terminals.** `alta terminal create --project <folder> --title <name>` opens one, `alta terminal send <id> --text
  "<command>" --enter --wait <seconds>` types in it, `alta terminal show <id>` brings its tab to the front and
  `alta terminal close <id>` ends it. Start the application from a shell where `NO_COLOR` is not set: a terminal
  inherits it and draws its prompt without colors. Use a prompt theme that does not show the account.
- **Worktrees.** A session keeps the folder of its worktree. Create the worktrees again in the same folders
  (`git worktree add -b <branch> <folder> <commit>`), restart the application so that it stops showing them as
  removed, and remove the worktrees and their branches after the capture.
- **Automations.** They are in `.alta/config.toml` of the project, which git tracks: add them for the capture
  and put the file back. Automations are paused on the developer instance: let them run for the capture only.
  `automation-editor` is a crop of the **Edit automation** window of "Issue triage" (a daily trigger, an issue
  trigger, its **Runs with** Agent chip set to a model), opened from the **⋯** of its card and closed with
  **Cancel**: never click **Allow** on a project automation for a capture.
- **Plugins.** `alta plugin create <name>` makes a plugin of the user in `~/.alta/plugins`, which the two
  instances share: remove its folder and its build cache right after the capture.
- **Statistics.** Keep the existing, approved real-data pictures unless a new capture has its own authorization
  and reviewed isolation procedure. Never move, rename or delete user journals to shape a picture, and do not
  swap exported tables into the regular developer database. A Statistics database is not "numbers only":
  cursor state can retain session titles and project references, and the application database also contains
  session projections. A public-project filter on the page does not sanitize those stored values. A future
  export procedure must account for every retained field, backups and SQLite sidecars, startup plugins and
  automations, and crash-safe restoration before it is run. Read every legend, tool name and program name of
  a picture before keeping it; do not expose real session titles on Sessions or Agents pages.
- **The Sessions page and history controls.** New pictures of session lists, **Reset statistics…** or
  **Read all the history** require an approved disposable fixture containing only its own scene data. Do not
  reset an existing developer profile or edit its projection metadata for screenshots. The pages share one
  period: set it again before each page.
- **Canvases and plugin buttons.** The `canvas-board`, `canvas-flow` and `canvas-checklist` samples of the
  `codealta-plugin-runtime` skill are copied to `<folder>/.alta/plugins/` of the folder the developer instance
  is started in, and removed afterwards with their build folder under `~/.alta/cache/plugins/build/project`.
  The canvases of a project plugin are listed for every project, but its buttons are shown, and
  **Settings > Plugins** lists it, only for the project of the catalog it belongs to: for `plugin-buttons` the
  sample is in a public project of the catalog, the developer instance is started in that folder, and a session
  of that project is in front. The items of the checklist are added with `alta canvas invoke checklist add`;
  they are kept in `~/.alta/plugin-data/plugin_canvas-checklist`, which the two instances share: remove it, or
  put back what was there. The session of `canvas-agent` is a real one, sent with a small model: its prompt asks
  for `alta canvas list`, `open` and `show`, then `alta statistics summary`, and for no file change.
  Use the actual **Notes** and task-proposal placement rather than moving overlays only for the picture.
  The default Notes chip now leaves room for the first message's timestamp; saved geometry is retained.
  The Plugins page names the folder of the plugins of the user, which has the name of the account:
  `.settings-file-locations` is hidden for `plugin-buttons-settings`.
- **Scenes made of sessions (bookmarks, fork and rewind, system prompt).** Create real sessions of the developer
  instance on public projects with `alta session create --project <folder> --title "<title>" --model-ref
  codex:gpt-6.1-sol@low`, and queue short read-only prompts (`alta session send <id> --queue-if-busy --message
  "..., no edits."`) so that a session of four turns is ready in a minute. `alta bookmark add --session <id> --turn <n>
  --role assistant --label "..."` marks a message. A system prompt that changes needs
  `alta session set_agent <id> --prompt-id plan` before the next prompt: `--prompt-id` on `send` does not change the
  agent prompt of the session. The first rows of a session (the model, the system prompt) are above its first prompt:
  they are not loaded until the timeline is scrolled up, and the dressing hides the **Load all messages** bar above it.
- **The Issues tab with Jira.** Add `[jira]` (`site`, `project`, `projects`) to `.alta/issues.toml` of the
  project of the capture and put the file back with `git checkout` afterwards. The site is the one the Atlassian CLI
  is signed in to; a project is made with `acli jira project create --from-json` and an issue with `acli jira
  workitem create`, and an issue made for a test is deleted with `acli jira workitem delete --key <key> --yes`.
- **Pointer input.** `click_at` sends real input, so a control that shows on hover (the **+** and the **…** of a
  row) is clicked in one `click_at` at its place, once the row is shown. The **work items** badge of a project row is
  next to its name: click the row to its right. A tab click hands the keyboard to the prompt, so `Shift+F10` then
  opens the menu of the editor, not the one of the tab.
- **Notes and settings of the window.** The Notes chip is placed by `codealta.desktop.notes-window.v1` of the local
  storage of the developer instance: remove the key and reload when an earlier test moved it over the first message.
  The pages of Settings that name a file (`.settings-file-location`) are hidden, as the folders of the user have the
  name of the account.
- **The provider form.** The pictures of the form other than `model-providers` are taken on a profile of its
  own, which shows no account, no vault and none of the owner's providers:
  `alta --profile <new folder under %TEMP%> --mcp-port 2591`. It starts as a first start does (every built-in
  provider disabled, the setup guide open: **Skip**), runs the built-in plugins (the ACP registry, Codex CLI) and
  its Settings open at their default size, which is the one to check a change of the form at. The MCP server of
  that instance is on the port given, not on 2583: drive it with the small client above. A provider is ready
  there without a real key when its models are public: OpenRouter, enabled in the `config.toml` of the profile
  with any value in `CODEALTA_OPENROUTER_API_KEY` before the start. Remove from that file the providers a
  picture does not show, and **Reload**: the **Add provider** menu then lists them. Adding Codex CLI downloads
  Codex into the profile (about 160 MB). Exit with `alta --profile <folder> --exit` and delete the folder
  afterwards. Such a profile still finds the Claude Code CLI and the Claude account of the user: the form of a
  Claude Code provider there shows the path of the CLI and the usage of the account. The
  `mcp-server` picture can instead be taken on the ordinary developer instance and cropped to the page of
  Settings, with **Run the MCP server** on and **Listen on the Tailscale network** off.
  Keep the actual address and client configuration in the picture: the developer instance normally uses
  port 2583, while the normal instance uses 2582. Explain that distinction in the caption; never rewrite
  a port or configuration value in the page just for the capture.
- **The sidebar.** A project lists its recent sessions only, and the sessions of the scenes get older: click
  **Show more** until they are all listed, then hide the others and the row of **Show more** itself
  (`.session-list-disclosure`).
- **Sub-agents.** A session has an arrow and lists four sub-agents, with a **Show more** of its own under them
  (`.sub-agent-disclosure`, which is a `.session-list-disclosure` too). `sub-agents` shows that line: leave it
  as it comes instead of clicking it, and keep it for the session of the picture only, since a hidden test
  session can have one as well. More sub-agents are made with `alta session create --parent <id>`, which
  takes a parent that ran since the instance started: send it a one-word prompt first. The answers of the
  sub-agents are then no longer at the end of the timeline: going up in the timeline brings them back.
  `home`, `explorer` and the three `split` pictures have a session with sub-agents as their subject too, and
  are retaken with `sub-agents` when that part of the sidebar changes.
- **Space activity.** The marks of a space are those of its sessions, so they need real ones. For a session that
  waits: show the other space, open a new session in one of its projects and send from the page (the **Start
  session** button of the prompt bar: a question asked with `alta ask` is only raised in a run started from the
  application) a prompt that asks the agent to ask one question with `alta ask` and to wait for the answer. Rename
  the session (its row menu, or `alta session title <id> --set "<title>"`), then show the space of the pictures
  again: a few seconds later the foot of the Explorer names the session, and the space switch has its dot. A project
  that is in both spaces lists the waiting session in the shown space too, and the foot then says nothing: take that
  project out of the shown space for the capture. For a running mark, start a session in a project
  of a third space with `alta session create` and `alta session send`, on a prompt that takes a few minutes.
  Afterwards answer the question, stop the run, and send that session a last short prompt, so that no space is
  left with a session that waits or failed.

## Exporting

Save a capture as **lossless WebP** (`PIL`: `image.save(path, "WEBP", lossless=True, method=6)`), about 100 to
250 KB. A capture with a large gradient or a montage is saved with `lossless=False, quality=95`. So is a capture
taken on a display at another scale (3200x2000 at 200%), resized to 2400x1500 first (`Image.LANCZOS`): the
resampling doubles the size of a lossless file (the `settings` picture of 1.11.1: 355 KB lossless, 180 KB at 95).

The file is `site/img/alta-desktop-<scene>.webp`. A close-up is a crop of the capture, shown in a narrower
figure.

A picture of a page must be at least 200x100 pixels: the test of the shipped guide refuses a thinner crop (a strip of tabs
takes the activity bar above it, for example).

## In a page

A picture that exists for both applications uses the switch of the site:

```text
{{ alta_shot "alta-desktop-notes.webp" "alta-notes.png" "Alternative text" "Caption." }}
```

A picture of the desktop application only is a figure:

```html
<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-issues.webp" alt="Alternative text" loading="lazy">
  <figcaption class="small text-secondary mt-2">Caption.</figcaption>
</figure>
```

Build the site (`lunet build` in `site/`) and look at the pages. The pictures also ship with the application,
in its user guide (`content/user-guide/img`): a test checks that every picture a page names is there.

## The banner

`site/img/alta-banner.png` (1280x640) is the picture of a link to the website or to the repository. It is drawn by
`python img/make-banner.py` from the repository root (Pillow, Windows fonts) with a capture of the site,
`alta-desktop-split-three.webp`: retake that capture first, then run the script again.
