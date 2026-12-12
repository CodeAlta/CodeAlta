import assert from "node:assert/strict";
import test from "node:test";
import { isProfileName, persistentName, profileKind, readBrowserSettings, readChromeProgress, readSite, withSite } from "./model";

const embedded = { id: "codealta", name: "CodeAlta (built-in)", version: null, engine: "embedded" as const, path: "", isDefault: false,
  lastUsed: null, measurable: false, supportsUserProfile: false };
const edge = { id: "edge", name: "Microsoft Edge", version: "156.0.3485.54", engine: "chromium" as const, path: "C:/Edge/msedge.exe", isDefault: true,
  lastUsed: "2026-11-01T10:05:00Z", measurable: true, supportsUserProfile: true };
const answer = {
  chrome: { version: "159.0.1.2", installedVersion: null, size: 100, stable: "159.0.2.0", newerStable: true },
  browsers: [embedded, edge], browser: "auto", engine: null, profile: "isolated", headless: false, evaluateScript: true, embeddedKeepsSignIns: false, embeddedPrivateOnly: false,
  user: { enabled: false, allowedSites: ["github.com"], blockedSites: [] },
  choice: { id: "edge", name: "Microsoft Edge", source: "auto", reason: "the default browser" }, automatic: { id: "edge", name: "Microsoft Edge", source: "auto", reason: "the default browser" },
  refusal: null, persistentProfiles: ["work"], error: null, notice: null,
};

test("the settings of the plugin are read for what they say, and anything else is no settings", () => {
  assert.deepEqual(readBrowserSettings(answer), answer);
  assert.equal(readBrowserSettings({ ...answer, choice: null })?.choice, null, "no browser fits");
  assert.equal(readBrowserSettings({ ...answer, browsers: [{ ...edge, lastUsed: "yesterday" }] })?.browsers[0].lastUsed, null, "a date that is no date is no evidence");
  assert.equal(readBrowserSettings({ ...answer, error: "" })?.error, null, "an empty text is no text");
  assert.equal(readBrowserSettings({ ...answer, embeddedKeepsSignIns: null })?.embeddedKeepsSignIns, null, "no built-in browser: no switch");
  for (const bad of [null, "settings", { ...answer, browsers: null }, { ...answer, browsers: [{ ...edge, engine: "webkit" }] },
    { ...answer, browsers: [{ ...edge, path: "" }] }, { ...answer, browsers: [{ ...embedded, path: null }] }, { ...answer, headless: "no" },
    { ...answer, user: { enabled: true, allowedSites: [3], blockedSites: [] } }, { ...answer, persistentProfiles: undefined }]) {
    assert.equal(readBrowserSettings(bad), null, JSON.stringify(bad));
  }
});

test("only a valid download and progress from the host appear in Settings", () => {
  for (const chrome of [undefined, null, {}, { ...answer.chrome, size: -1 }, { ...answer.chrome, version: 123 }])
    assert.equal(readBrowserSettings({ ...answer, chrome })?.chrome, null);
  assert.deepEqual(readChromeProgress({ received: 10, installing: true }), { received: 10, installing: true, error: null });
  assert.equal(readChromeProgress({ received: 0, installing: false, error: "checksum" })?.error, "checksum");
  assert.equal(readChromeProgress({ received: -1, installing: false }), null);
});

test("a profile setting is isolated, persistent with its name, or the user's own browser", () => {
  assert.deepEqual(["isolated", "persistent", "persistent:work", "user", "anything"].map(profileKind), ["isolated", "persistent", "persistent", "user", "isolated"]);
  assert.deepEqual(["persistent", "persistent:work"].map(persistentName), ["default", "work"]);
  assert.deepEqual(["work", "Work_2", "a-b", "", "a b", "../x", "x".repeat(65)].map(isProfileName), [true, true, true, false, false, false, false]);
});

test("a site is a host without www, typed or taken from an address, and a list keeps each once", () => {
  assert.deepEqual(["GitHub.com", "https://www.github.com/login", " www.example.org/ ", "bücher.example", "ftp://x.com", "a b", "", "http://"].map(readSite),
    ["github.com", "github.com", "example.org", "xn--bcher-kva.example", null, null, null, null]);
  assert.deepEqual(withSite(["b.com", "a.com"], "a.com"), ["a.com", "b.com"]);
});
