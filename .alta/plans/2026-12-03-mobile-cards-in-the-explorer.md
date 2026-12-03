---
title: The phone's session cards in the Explorer
status: done
created: 2026-12-03
summary: A plugin canvas can be a view of the Explorer. The Mobile plugin offers one that draws the sessions exactly as the phone page does, fed over alta.rpc by the live state the plugin already keeps; its phone button in the Explorer header shows it in place of the projects, only while the plugin is enabled.
---

# The phone's session cards in the Explorer

On a laptop the Explorer is narrow: one row per session cuts every title to a few words. The phone page already solves
this with cards — title over two lines, time, state, project, model, a live line of what the session says or does, and
its sub-agents under it. The person wants that list in the Explorer, matching the phone.

Once this is done:

- **A phone button in the Explorer header**, with the icon of the Mobile plugin, while that plugin is enabled. It shows
  the phone's list of sessions in place of the projects; pressed again, the projects come back. The window keeps the choice.
- **The same cards as the phone**: the phone page's own list code and card styles, live as on the phone. A card opens
  its session in the main pane.
- **Nothing to set up**: no web server, pairing or sign-in. The list comes from the plugin over `alta.rpc`, as the
  Mobile tab's status does.

```mermaid
flowchart LR
  E[Agent events] --> L[MobileLive<br/>state of each session]
  L -->|SSE /api/events| P[Phone page]
  L -->|alta.rpc stream| X[Explorer view]
  S[MobileSessions<br/>list pages] -->|GET /api/sessions| P
  S -->|alta.rpc call| X
  X -->|alta.host.openSession| W[Main pane]
```

## Decisions

| Question | Choice | Why |
| --- | --- | --- |
| How the plugin gets into the Explorer | A new canvas placement, `Explorer` | Canvases already give a plugin a page module and a private RPC channel; the placement says where it is drawn, as `Settings` does |
| Where the button comes from | One button per Explorer canvas, with the canvas's icon | Shown only while its plugin is enabled, with no special case for Mobile |
| Which sessions | Those the phone lists of this computer, in the space the window shows | The Explorer is per space; the other machines stay in the desktop's own fleet views (see Deviations) |
| Phone-only parts | Left out: the top bar, the machine and space filters, swipe to archive | The desktop has its own space switch and session menus |
| A click on a card | Opens the session in the main pane | The pane is a navigator, not the phone's session page |

## Steps

- [x] **Remove the native cards of the first attempt** (uncommitted): the flat card list in `main.tsx`, the card helpers
  and props of `ExplorerSessions.tsx`, `cardRails` and its test, the card styles of `explorer.css`, the `card` prop of
  `SessionOriginLine`, and the shared `sessionRowPopovers` refactor. Keep the window preference of the Explorer view,
  renamed for what it now holds (the projects, or the ref of an Explorer canvas).
- [x] **`PluginCanvasPlacement.Explorer`** in `CodeAlta.Plugins.Abstractions/PluginCanvases.cs`, with XML docs:
  application scope, one instance, at most one per plugin (others left out with a warning, as for `Settings`). The host
  passes it on (`DesktopCanvases.PlacementName`, `AltaCanvasPlacements`, `CanvasesRpc`); the page reads it
  (`canvasPlacement`), keeps such canvases out of the Canvases page, the search and the menus, and opens one with
  `placement: "explorer"`.
- [x] **The Explorer shows an Explorer canvas**: a button per such canvas in the header of the Projects pane (its icon and
  title); the pressed one mounts the canvas instance in the pane in place of the projects, as a tab mounts one, and
  closes it when the projects come back or its plugin stops (then the projects are shown).
- [x] **The Mobile plugin offers it**: canvas `mobile-sessions`, `Placement = Explorer`, icon `smartphone`. Handlers:
  `mobile.sessions.list` (offset, limit) answers what `GET /api/sessions` answers, from the same code (`MobileMachines`
  when present, else `MobileSessions`), in the space of the canvas; stream `mobile.sessions.live` yields the `session`
  states of `MobileLive.Subscribe`, with the same visibility check as the phone's stream (one shared method, not a copy).
- [x] ~~**One stylesheet for the cards**~~ replaced: the view draws in a shadow root that holds `mobile/mobile.css` as it is (see Deviations).
- [x] **The Explorer module** (`mobile/explorer/`, a `PluginScript.App` module like the Mobile tab's): a `createSessionStore`
  and `createSessionList` in a shadow root, the first page then more on scroll, the live stream applied with
  `applyLive`, the desktop's colors mapped to the variables the cards use, no archive swipe, a card click handed to
  `alta.host.openSession`. A notice when the plugin does not answer.
- [x] **Tests**: placement read and listed (`CanvasesRpcTests`, `PluginCanvasRegistrationTests`, `canvasPages.test.ts`, `canvases.test.ts`);
  the Mobile handlers (list in the window's space, live stream filtered) in `MobileExplorerTests`; the view in headless Edge with a fixture
  of the plugin (`explorerSessions.browser.test.ts`: phone styles in its own root, live update, click opens); the kept choice
  (`explorerView.test.ts`). The phone's browser tests run with `npm test`.
- [x] **A setting turns it on** (asked during the work): **Show the sessions in the Explorer** in Settings > Extensions > Mobile, off by default;
  while it is off the Explorer has no phone button. A canvas says whether it is offered now (`PluginCanvasContribution.IsOffered`), the
  window lists only those, and `IPluginCanvasService.InvalidateOffers()` (a no-op by default) has it list them again.
- [x] **Docs**: `site/docs/workspace/readme.md` (the Explorer bullet) and `site/docs/plugins/mobile.md` (the Explorer view);
  one sentence for the placement in `doc/plugins.md` > Canvases.
- [x] **Verify**: Release build and `dotnet test`, `npm test`, `lunet build`; the developer instance in both themes and a
  narrow window, screenshots of the projects and of the cards for the team, the phone page unchanged.

## Verification

- Release build and the site build are clean; Mobile plugin tests 125/125, canvases RPC 55/55, plugin canvas registration 3/3.
- `dotnet test`: every failure is outside this change and fails on `main` too: the Windows sandbox of this computer (task `6dcr` and
  three sandbox tests that cannot start their container); two others passed alone.
- `npm test`: 3284/3288; the four failures are the motion checks of task `bcvh` (Windows Animation effects off on this computer).
- The whole flow in the developer instance, both themes and a 900×650 window: `.alta/screenshots/flow/` (not committed).

## Deviations

- **No shared card stylesheet.** The phone's session page uses the same plain classes (`.title`, `.meta`, `.dot`, `.head`) outside the
  list, so scoping them under `.mobile-cards` would have changed it. The view draws in a shadow root with the whole of
  `mobile.css` (`?inline`): the cards are the phone's exactly, `mobile.css` is unchanged, and nothing reaches the window. The
  colors come from the window's variables, which have the phone's names; the two typed properties of the working outline are
  registered on the page, since a shadow style sheet cannot declare them.
- **This computer only.** The view lists the sessions of this computer: the other machines' sessions have spaces of their own,
  and the desktop shows them in its fleet views.

## Risks

- **A page generation per instance.** The Explorer canvas lives as long as it is shown; a hidden Explorer holds its
  stream back (stream credits), so a long-hidden view reloads its first page when shown again.
