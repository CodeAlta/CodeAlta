import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { ProviderUsageResponse } from "#neoastra";
import { locales, translate } from "../localization";
import { ShellLanguageContext } from "../shellLanguage";
import { pinRegionalFormat } from "../testRegion";
import type { UsageLimit } from "../subscriptionUsage";
import { ProviderUsageGauge, ProviderUsageQuickViewEntry } from "./ProviderUsageQuickView";

pinRegionalFormat();
const now = Date.parse("2026-12-24T09:00:00Z");
const limits: UsageLimit[] = [
  { id: "five_hour", name: null, usedPercent: 0, resetsAt: "2026-12-24T11:00:00Z", windowMinutes: 300,
    used: null, total: null, unit: null, unlimited: false, remaining: null, currency: null },
  { id: "seven_day", name: "Opus", usedPercent: 95, resetsAt: "2026-12-28T11:00:00Z", windowMinutes: 10080,
    used: null, total: null, unit: null, unlimited: false, remaining: null, currency: null },
];
const response = (status: string, supported = true): ProviderUsageResponse => ({
  key: "claude", status, supported, plan: null, limits: [], observedAt: null, tool: null, sourceProviderKey: null,
});

test("selected provider gauges name both windows, percentages and resets in every language", () => {
  for (const locale of locales) {
    const markup = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, {
      value: { locale, choice: locale, setLanguage: () => assert.fail("rendering must not act") },
    }, createElement(ProviderUsageGauge, { provider: "claude", limits, now })));
    assert.equal((markup.match(/role="meter"/g) ?? []).length, 2);
    for (const key of ["5-hour limit", "Weekly limit", "5 h", "1 wk"] as const) assert.ok(markup.includes(translate(locale, key)));
    assert.ok(markup.includes(translate(locale, "Resets in {time}", { time: "2 h" })));
    assert.ok(markup.includes("Opus"));
    assert.match(markup, /aria-valuenow="0"/);
    assert.match(markup, /aria-valuenow="95"/);
    assert.match(markup, /data-intent="danger"/);
  }
});

test("quick view reuses sign-in and failure messages and hides unsupported providers", () => {
  const render = (status: string, supported = true) => renderToStaticMarkup(createElement(ProviderUsageQuickViewEntry, {
    provider: { id: "claude", name: "Work account", enabled: true }, read: { response: response(status, supported), loading: false },
  }));
  assert.equal(render("ok", false), "");
  assert.match(render("signed_out"), /Sign in to see the usage/);
  assert.match(render("failed"), /The usage could not be read/);
  assert.match(render("ok"), /No usage is reported for this account/);
  assert.doesNotMatch(render("signed_out"), /0%|role="meter"/);
});

test("quick view preserves quotas, unlimited plans and money without inventing meters", () => {
  const markup = renderToStaticMarkup(createElement(ProviderUsageQuickViewEntry, {
    provider: { id: "copilot", name: "Copilot", enabled: true },
    read: { response: { ...response("ok"), limits: [
      { ...limits[0], id: "premium_interactions", unit: "requests", used: 120, total: 300, usedPercent: 40 },
      { ...limits[0], id: "chat", unlimited: true, usedPercent: null },
      { ...limits[0], id: "credits", currency: "USD", remaining: 15, usedPercent: null },
    ] }, loading: false },
  }));
  assert.match(markup, /120 of 300 requests/);
  assert.match(markup, /Unlimited/);
  assert.match(markup, /\$15\.00 left/);
  assert.equal((markup.match(/role="meter"/g) ?? []).length, 1);
});
