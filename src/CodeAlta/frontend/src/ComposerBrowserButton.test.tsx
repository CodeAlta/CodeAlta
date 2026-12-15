import assert from "node:assert/strict";
import test from "node:test";
import { createElement, type ReactElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { ComposerBrowserButton } from "./ComposerBrowserButton";
import type { ComposerBrowserView } from "./pluginStatus";
import { ShellLanguageContext } from "./shellLanguage";

const never = () => assert.fail("rendering must not act");
const render = (element: ReactElement, locale: "en" | "fr" = "en") =>
  renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } }, element));

const baseBrowser: ComposerBrowserView = {
  commandId: "builtin:browser/command:browser-open",
  activeBrowserId: null,
  activeBrowserName: null,
  defaultBrowserId: "codealta",
  defaultBrowserName: "CodeAlta (built-in)",
  profile: null,
  isOpen: false,
  pageCount: 0,
  tone: null,
  sandboxed: false,
  browsers: [
    { id: "codealta", name: "CodeAlta (built-in)", builtIn: true },
    { id: "chrome", name: "Google Chrome", builtIn: false },
    { id: "edge", name: "Microsoft Edge", builtIn: false },
  ],
};

test("renders a compact split browser button with Launch tooltip when idle and multiple browsers exist", () => {
  const html = render(createElement(ComposerBrowserButton, { browser: baseBrowser, projectId: "p1", sessionId: "s1" }));
  assert.match(html, /class="composer-browser-split" role="group" aria-label="Browser" data-split="true"/);
  assert.match(html, /aria-label="Launch CodeAlta \(built-in\)" title="Launch CodeAlta \(built-in\)"/);
  assert.equal(html.includes("composer-plugin-status-dot"), false, "no status dot before a browser is active");
  assert.match(html, /composer-browser-caret[^>]*aria-label="Choose browser" title="Choose browser" aria-haspopup="listbox" aria-expanded="false"/);
});

test("renders active status dot, tone, and rich tooltip when a session browser is open", () => {
  const active: ComposerBrowserView = {
    ...baseBrowser,
    activeBrowserId: "chrome",
    activeBrowserName: "Chrome",
    profile: "isolated",
    isOpen: true,
    pageCount: 2,
    tone: "info",
  };
  const html = render(createElement(ComposerBrowserButton, { browser: active, projectId: "p1", sessionId: "s1" }));
  assert.match(html, /data-active="true" data-tone="info"/);
  assert.match(html, /aria-label="Browser: Chrome · isolated · 2 tabs"/);
  assert.match(html, /title="Browser: Chrome · isolated · 2 tabs\nBring Chrome to the front"/);
  assert.match(html, /class="composer-plugin-status-dot"/);
});

test("preserves warning tone for user-profile browsers and muted tone for closed browsers", () => {
  const userProfile: ComposerBrowserView = {
    ...baseBrowser,
    activeBrowserId: "chrome",
    activeBrowserName: "Chrome",
    profile: "user",
    isOpen: true,
    pageCount: 1,
    tone: "warning",
  };
  const userHtml = render(createElement(ComposerBrowserButton, { browser: userProfile, projectId: "p1", sessionId: "s1" }));
  assert.match(userHtml, /data-tone="warning"/);
  assert.match(userHtml, /aria-label="Browser: Chrome · user · 1 tab"/);

  const closed: ComposerBrowserView = {
    ...baseBrowser,
    activeBrowserId: "edge",
    activeBrowserName: "Edge",
    profile: "isolated",
    isOpen: false,
    pageCount: 0,
    tone: "muted",
  };
  const closedHtml = render(createElement(ComposerBrowserButton, { browser: closed, projectId: "p1", sessionId: "s1" }));
  assert.match(closedHtml, /data-tone="muted"/);
  assert.match(closedHtml, /title="Browser: Edge · isolated · closed\nLaunch Edge"/);
});

test("translates the built-in browser and profile in a localized tooltip", () => {
  const browser = { ...baseBrowser, activeBrowserId: "codealta", activeBrowserName: "CodeAlta (built-in)", profile: "isolated", isOpen: true, pageCount: 1 };
  const html = render(createElement(ComposerBrowserButton, { browser, projectId: null, sessionId: "s1" }), "fr");
  assert.match(html, /Navigateur : CodeAlta \(intégré\) · isolé · 1 onglet/);
});

test("omits the dropdown caret when only one browser is available", () => {
  const single: ComposerBrowserView = {
    ...baseBrowser,
    browsers: [{ id: "codealta", name: "CodeAlta (built-in)", builtIn: true }],
  };
  const html = render(createElement(ComposerBrowserButton, { browser: single, projectId: "p1", sessionId: "s1" }));
  assert.equal(html.includes("data-split=\"true\""), false);
  assert.equal(html.includes("composer-browser-caret"), false);
  assert.match(html, /aria-label="Launch CodeAlta \(built-in\)"/);
});

test("falls back to a plain built-in browser button when the Browser plugin is off, or renders nothing without fallback", () => {
  const fallback = render(createElement(ComposerBrowserButton, { browser: null, projectId: "p1", sessionId: "s1", onOpenBuiltIn: never }));
  assert.match(fallback, /aria-label="Open the built-in browser beside this session"/);
  assert.equal(fallback.includes("composer-browser-caret"), false);

  const empty = render(createElement(ComposerBrowserButton, { browser: null, projectId: "p1", sessionId: "s1" }));
  assert.equal(empty, "");
});
