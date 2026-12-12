# Browser

Sessions drive real web browsers with the tools of Chrome DevTools MCP, without Node.js: a .NET library that speaks to
each browser in its own protocol, and a built-in plugin that decides which browser a session gets, in which profile, and
what its tabs may reach.

## Projects

| Project | Role |
| --- | --- |
| `CodeAlta.Browser` | Headless and AOT-ready. Finding and choosing browsers, starting them and attaching to them, the CDP connection and its generated bindings, the BiDi driver, the in-page agent, the tools and their texts, the print of one document (`PagePrinter`) |
| `CodeAlta.Browser.Cdp.Generator` | Writes `Cdp/generated/*.gen.cs` from the protocol files of `ChromeDevTools/devtools-protocol` at a pinned revision, through a method map (`cdp-methods.json`): only the methods the drivers use are bound |
| `CodeAlta.Plugin.Browser` | The built-in plugin `browser` (desktop and `altacli`): `alta browser`, the tools of a session, consent, the sandbox, settings, the status item |

The hosts give the plugin what only they know through `BrowserPluginHost`: the folder of a session, its sandbox (as a
`SessionSandboxReach` of the runtime), how to ask its user, the ports of CodeAlta.

The artifact exporters (`CodeAlta.Plugin.Artifacts`) use one public entry of the library, `PagePrinter`, to write a
page as PDF or PNG. It starts a headless Chromium for one document and ends it with the print, apart from the
browsers of sessions: the document is served from the loopback by a server that is also the only proxy of that
browser, which resolves no name and loads no extension, and the whole print has one time limit.

## Drivers

`IBrowserConnection` → `IBrowserContext` (the tabs of one session) → `IBrowserPage`, with two implementations:

- **Chromium (CDP).** Chrome and Edge have no WebDriver BiDi endpoint of their own; CDP needs no extra binary, has the
  Chromium-only features (traces, throttling, heap snapshots), and attaches only to the targets CodeAlta opened. One
  WebSocket, flattened sessions, one ordered queue of events per session.
- **Firefox (WebDriver BiDi)**, through the pinned `WebDriverBiDi` package, wrapped behind the interfaces, on the
  endpoint Firefox opens itself (`--remote-debugging-port 0`, its address read from its standard error). Events are
  subscribed per tab, never for the user's other tabs.
- **Safari** is not a driver: its own MCP server (`safaridriver --mcp`) is a built-in server of the MCP plugin on a
  Mac, which a session activates.

One in-page agent (`browser-agent.js`) makes the snapshot and its uids for every browser, in an isolated world (CDP)
or a sandbox realm (BiDi) the page can neither see nor change. Frames of other origins are read by their own agent and
joined under their frame element. Input is the browser's own (`Input.dispatch*`, `input.performActions` in the
frame that holds the element), so a page reacts as it does to a user. After an action the tools wait for a navigation
that starts within 100 ms, then for a quiet DOM, scaled by the emulated throttling.

In a Chromium browser with a window, the user sees where the agent acts: an overlay (`codealta-agent-overlay.js`) in a
world of its own, in a closed shadow root and the top layer, takes no pointer and shows a cursor that the driver moves
before each pointer input (waiting at most 600 ms for it to arrive), and a glow with a label while the tools act. It is
never part of what the agent sees: hidden from the accessibility tree, so from snapshots, and hidden while the tab takes
a picture, for a screenshot or an annotation. A headless browser shows none.

## Choosing the browser

The session's `--browser`, then the preferred browser of Settings, then Automatic. Automatic takes the browser used
last, from the times of the files each browser writes while used (Chromium's `active_time` in `Local State`, its
`History` and `Sessions/`; Firefox's `places.sqlite`, session store and `prefs.js`), unless the system's default
browser was used within a day of it. It reads file times and profile entries only.

## Who owns a browser

`BrowserPool` keeps one browser per browser, profile and window mode, with a lease per session context; a browser
CodeAlta started ends with its last lease. The isolated profile is a temporary folder under
`<state root>/browser/temp`, deleted with its browser, a context per session; a persistent profile is
`<state root>/browser/profiles/<name>/<browser>`, a window per session. The user's Chrome or Edge stays connected while
CodeAlta runs, since Chrome asks the user at each connection; the user's Firefox, which CodeAlta starts on the user's
profile once the user closed it, is let go of, never ended. A session's tabs close after 15 idle minutes and open again
at the next call; its choice stays until it gives the tools back.

## Consent and guards

- **The user's own browser** takes the switch of Settings (off by default), the user's answer for the session, and the
  user's answer for each site: an `AgentBrowserPermissionRequest`, which no permission mode answers and a host without a
  user denies. What the tools read or use is checked again on the page a tab shows, since a popup can load its first page
  before its tab is adopted: that first request is not stopped, as a request of an allowed page for a resource is not. Every page the session's tabs load is checked (`Fetch` or a BiDi intercept): a site not allowed is asked
  while a tool of the session runs, refused otherwise; a frame of a site not allowed is refused without a question.
- **Every profile:** `file:` pages and uploads inside the session's folders only, never a file that looks like it holds
  secrets, and the files are checked as they are opened (the path the system gives for the handle), uploads being copies
  in a folder of CodeAlta's; no request to the ports of CodeAlta (the others check a token on every request); downloads to
  `<state root>/browser/downloads/<session>` (one folder per persistent profile, the user's own browser keeping its
  own, none for a sandboxed session), never opened;
  no raw CDP for the model; what a page shows is marked as data in every answer that carries it.
- **A sandboxed session** browses in the isolated profile only, in a process apart from unsandboxed sessions.
  The host reserves the debugging endpoint while that browser runs. Its context goes through a `SandboxNetworkProxy` of the
  network of its profile (`proxyServer` of a Chromium context, the proxy of a BiDi user context), and its files keep to
  the folders of its policy, denied and protected paths included; it opens no `file:` page, which could show any file in a
  frame, a load no request gate sees. A session whose sandbox changes loses its browser. The default (`host`) uses the
  host browser pool and handle-relative file checks. `off` refuses activation.
- **Contained browsing** bypasses the pool. The runtime starts a worker as a relay in a fresh mxc container, not the
  session worker. Chromium uses debugging pipes and `--no-sandbox` because mxc provides the process boundary; the
  Firefox WebSocket stays inside the container. Both drivers receive NUL-delimited JSON on stdio. The host checks
  framing, size (16 MiB), depth and protocol envelopes before dispatch and ends the container on a violation.
  Only the session worker opens project files. Uploads cross as bytes, staged with no-follow handles because the
  browser can change its staging tree. Neither a failed launch nor an unsupported backend selects a host browser.

## Sign-ins

`fill_login` types a sign-in of the user's vault (`doc/credentials.md`) without the model giving or getting a value:
the origin is read from the top frame of the tab, never from the model; the host (`BrowserPluginHost.SignIn`, set by the
desktop to `DesktopSignIns`) finds the sign-ins of that exact origin, asks the user on an `AgentCredentialPermissionRequest`
of action `sign_in` unless a site grant of 30 days holds, and reads the values without a prompt, masked before the tool
gets them. The tool checks the fields before it asks (visible, editable, in the top frame or a frame of the same origin,
in a form whose action and every submit button, those outside it included, send to that origin). It checks each field
again in the evaluation of the page that types its value as text, so that no script of the page runs between the check
and the typing, stops when the document changed, checks the form again right before it presses Enter, and clears the
fields of a refused sign-in. The one-time code is read when its field is reached, since one read with the password may
have expired on a later step. The requests the page sends while a value is typed, and until its document changes when
the page stays, are marked in its log: the network tools never show nor save their bodies. It holds the tool lock of the
session until the navigation ends, so no other tool reads the page while a value is in a field. Its result is a status
only. It is refused in the user's own browser, in Firefox for now, and in a sandboxed session.

## One target per session

The browser tools and the UI tools of the window have the same names: activating one gives the other back
(`BrowserPluginHost.Activated`, `DesktopUiSessions.Activated`), and the running turn gets the new set with
`AgentRunTools.Set`.
