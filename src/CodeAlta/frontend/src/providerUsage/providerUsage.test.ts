import assert from "node:assert/strict";
import test from "node:test";
import type { UsageLimit } from "../subscriptionUsage";
import { gaugeLimits, gaugeWindowLabel, visibleUsageProviders } from "./providerUsage";

const limit = (change: Partial<UsageLimit> = {}): UsageLimit => ({
  id: "five_hour", name: null, usedPercent: 40, resetsAt: "2026-12-24T11:00:00Z", windowMinutes: 300,
  used: null, total: null, unit: null, unlimited: false, remaining: null, currency: null, ...change,
});

test("usage quick view filters disabled and nonfavorite providers before reading", () => {
  const providers = [
    { id: "Codex", name: "Work", enabled: true },
    { id: "claude", name: "Personal", enabled: true },
    { id: "disabled", name: "Disabled", enabled: false },
  ];
  assert.deepEqual(visibleUsageProviders(providers, ["CODEX", "disabled"], true), [providers[0]]);
  assert.deepEqual(visibleUsageProviders(providers, ["codex"], false), providers.slice(0, 2));
  assert.deepEqual(visibleUsageProviders(providers, [], true), []);
  assert.deepEqual(visibleUsageProviders(providers, [], false), providers.slice(0, 2));
});

test("selected usage gauges keep short and weekly windows separate and prefer account limits", () => {
  const short = limit(), week = limit({ id: "week", windowMinutes: 10080, usedPercent: 70, resetsAt: "2026-12-28T11:00:00Z" });
  const model = limit({ id: "week-opus", name: "Opus", windowMinutes: 10080, usedPercent: 90 });
  const input = [model, week, short];
  assert.deepEqual(gaugeLimits(input), [short, week]);
  assert.deepEqual(input, [model, week, short], "do not reorder the complete details");
  assert.deepEqual(gaugeLimits([short, model]), [short, model], "a scoped window keeps its scope");
  const higher = limit({ id: "gemini", name: "Gemini", usedPercent: 80 });
  assert.deepEqual(gaugeLimits([limit({ name: "Other" }), higher]), [higher], "the limiting group represents a shared period");
  assert.deepEqual(gaugeLimits([limit({ name: "Other", windowMinutes: 299 }), short, week]), [short, week],
    "slightly rounded durations still describe the same period");
});

test("usage gauges do not invent zero percentages for unknown, unlimited or balance-only quotas", () => {
  for (const change of [{ usedPercent: null }, { usedPercent: NaN }, { usedPercent: Infinity }, { unlimited: true },
    { usedPercent: null, remaining: 15, currency: "USD" }]) assert.deepEqual(gaugeLimits([limit(change)]), []);
  assert.equal(gaugeLimits([limit({ usedPercent: 0 })])[0].usedPercent, 0, "a reported zero is meaningful");
  const quota = limit({ id: "premium_interactions", windowMinutes: null });
  assert.deepEqual(gaugeLimits([quota]), [quota], "a metered non-window quota still has a gauge");
});

test("compact window labels distinguish five hours, a day, a week and a month", () => {
  assert.deepEqual([300, 299, 1440, 10080, 43200, null, 45].map(windowMinutes => gaugeWindowLabel(limit({ windowMinutes }))),
    ["5 h", "5 h", "1 d", "1 wk", "1 mo", "Usage", "Usage"]);
});
