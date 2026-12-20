import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { locales, translate } from "./localization";
import {
  availableUpdate,
  installedNotice,
  RecoveryUpdateNotice,
  runtimeNotification,
  updateCheckInterval,
  updateInstallProgress,
  updateInstallText,
  updateInstallView,
  updateNotification,
  updateStatus,
  updateToAnnounce,
  type UpdateInstallView,
} from "./UpdateNotice";

const available = { status: "available", latestVersion: "1.3.0", command: "dotnet tool update -g CodeAlta", releaseNotes: "https://github.com/CodeAlta/CodeAlta/releases/tag/1.3.0", canInstall: false };

test("only a newer version with its command is announced", () => {
  assert.deepEqual(availableUpdate(available), { version: "1.3.0", command: "dotnet tool update -g CodeAlta", releaseNotes: true, canInstall: false });
  assert.equal(availableUpdate({ ...available, canInstall: true })?.canInstall, true);
  assert.equal(availableUpdate({ ...available, releaseNotes: null })?.releaseNotes, false);
  assert.equal(availableUpdate({ ...available, command: null }), null);
  assert.equal(availableUpdate({ ...available, status: "latest" }), null);
  assert.equal(availableUpdate(null), null);
  assert.equal(availableUpdate(undefined), null);
});

test("update install wire state parses bytes and computes progress safely", () => {
  assert.deepEqual(updateInstallView(null), { state: "idle", version: null, received: 0, total: 0, error: null });
  const dl = updateInstallView({ state: "downloading", version: "5.4.0", receivedBytes: "52428800", totalBytes: "209715200", error: null });
  assert.equal(dl.state, "downloading");
  assert.equal(dl.received, 52428800);
  assert.equal(dl.total, 209715200);
  assert.equal(updateInstallProgress(dl), 0.25);
  assert.equal(updateInstallProgress({ ...dl, total: 0 }), null);
  assert.equal(updateInstallProgress({ ...dl, state: "installing" }), null);
  assert.equal(updateInstallView({ state: "unknown", version: null, receivedBytes: "bad", totalBytes: "0", error: null }).state, "idle");
  assert.ok(updateInstallText(dl, "5.4.0", "en").includes("5.4.0"));
  assert.ok(updateInstallText({ ...dl, state: "installing" }, "5.4.0", "en").includes("Installing 5.4.0"));
});

test("the About page says what the check found", () => {
  assert.equal(updateStatus(null)?.key, "Checking for updates…");
  assert.deepEqual(updateStatus(available), { key: "Version {version} is available.", parameters: { version: "1.3.0" } });
  assert.equal(updateStatus({ status: "latest", latestVersion: "1.3.0" })?.key, "You are running the latest version.");
  assert.equal(updateStatus({ status: "failed", latestVersion: null })?.key, "The update check failed.");
  // Nothing to say for a build that is not a published version.
  assert.equal(updateStatus({ status: "unavailable", latestVersion: null }), null);
  assert.equal(updateStatus({ status: "not_found", latestVersion: null }), null);
  for (const locale of locales) assert.ok(translate(locale, "CodeAlta {version} is available.", { version: "1.3.0" }).includes("1.3.0"));
});

test("the start after an update says how it went, once", () => {
  assert.deepEqual(installedNotice({ installed: "ok", currentVersion: "1.3.0" }),
    { key: "CodeAlta was updated to {version}.", parameters: { version: "1.3.0" }, intent: "success" });
  assert.equal(installedNotice({ installed: "failed", currentVersion: "1.2.0" })?.intent, "danger");
  assert.equal(installedNotice({ installed: null, currentVersion: "1.2.0" }), null);
});

test("the screen of a configuration that cannot be loaded offers the newer version that may have written it", () => {
  const never = () => assert.fail("rendering must not act");
  const render = (canInstall: boolean, failed: boolean, locale: typeof locales[number], install: UpdateInstallView | null = null) =>
    renderToStaticMarkup(createElement(RecoveryUpdateNotice, {
      update: availableUpdate({ ...available, canInstall })!, locale, failed, install, onInstall: never, onCancelInstall: never, onRestart: never, onOpenReleaseNotes: never }));
  for (const locale of locales) {
    // An installed tool updates itself and then restarts: an older version shows nothing but this screen.
    const installed = render(true, false, locale);
    assert.ok(installed.includes(translate(locale, "CodeAlta {version} is available.", { version: "1.3.0" })), installed);
    assert.ok(installed.includes(translate(locale, "A newer version may have written this file. Update before you change it.")), installed);
    assert.ok(installed.includes(`>${translate(locale, "Update")}<`), installed);
    assert.ok(!installed.includes('role="alert"'), installed);
    // Once staged, it offers Restart.
    const ready = render(true, false, locale, { state: "ready", version: "1.3.0", received: 100, total: 100, error: null });
    assert.ok(ready.includes(`>${translate(locale, "Restart")}<`), ready);
    // Any other build is told the command, and an update that could not be started says so.
    const other = render(false, true, locale);
    assert.ok(other.includes("dotnet tool update -g CodeAlta") && !other.includes(`>${translate(locale, "Update")}<`), other);
    assert.ok(other.includes(translate(locale, "Exit CodeAlta, then run this command in a terminal.")), other);
    assert.ok(other.includes('role="alert"'), other);
  }
});

test("an application that stays open announces each newer version once", () => {
  const first = availableUpdate(available)!;
  const announced = new Set<string>();
  // The check of the start, then the same answer every time the page asks again.
  assert.equal(updateToAnnounce(announced, first, false), null, "a hidden window defers the notice without consuming it");
  assert.equal(updateToAnnounce(announced, first), first);
  announced.add(first.version);
  assert.equal(updateToAnnounce(announced, first), null);
  // A version published later is new again; nothing newer says nothing.
  const next = availableUpdate({ ...available, latestVersion: "1.4.0" })!;
  assert.equal(updateToAnnounce(announced, next), next);
  announced.add(next.version);
  assert.equal(updateToAnnounce(announced, first), null, "an older cached reply does not re-announce an earlier version");
  assert.equal(updateToAnnounce(announced, null), null);
  assert.equal(updateToAnnounce(new Set(), null), null);
  // A newer version should not require opening About or waiting hours.
  assert.equal(updateCheckInterval, 10 * 60_000);
});

test("the new-version notice reflects idle, downloading, installing, ready and failed states", () => {
  const never = () => assert.fail("showing a notice must not install or open anything");
  const update = availableUpdate({ ...available, canInstall: true })!;

  const idleToast = updateNotification(update, "en", never, never);
  assert.equal(idleToast.timeout, 0);
  assert.equal(idleToast.intent, "primary");
  const idleHtml = renderToStaticMarkup(idleToast.message);
  assert.ok(idleHtml.includes("CodeAlta 1.3.0 is available."));
  assert.ok(idleHtml.includes(">Update<"));
  assert.ok(idleHtml.includes("View release notes"));
  assert.ok(!idleHtml.includes('role="dialog"'), "the notice must not block the workspace");

  const dlToast = updateNotification(update, "en", never, never, {
    install: { state: "downloading", version: "1.3.0", received: 50_000_000, total: 200_000_000, error: null },
    onCancelInstall: never,
  });
  assert.equal(dlToast.intent, "primary");
  assert.equal(dlToast.icon, "download");
  const dlHtml = renderToStaticMarkup(dlToast.message);
  assert.ok(dlHtml.includes('role="progressbar"'));
  assert.ok(dlHtml.includes('aria-valuenow="25"'));
  assert.ok(dlHtml.includes(">Cancel<"));

  const installingToast = updateNotification(update, "en", never, never, {
    install: { state: "installing", version: "1.3.0", received: 200_000_000, total: 200_000_000, error: null },
    onCancelInstall: never,
  });
  const installingHtml = renderToStaticMarkup(installingToast.message);
  assert.ok(installingHtml.includes("Installing 1.3.0…"));
  assert.ok(installingHtml.includes('role="progressbar"'));

  const readyToast = updateNotification(update, "en", never, never, {
    install: { state: "ready", version: "1.3.0", received: 200_000_000, total: 200_000_000, error: null },
    onRestart: never,
  });
  assert.equal(readyToast.intent, "success");
  assert.equal(readyToast.icon, "tick");
  const readyHtml = renderToStaticMarkup(readyToast.message);
  assert.ok(readyHtml.includes("CodeAlta 1.3.0 is ready."));
  assert.ok(readyHtml.includes(">Restart<"));

  const failedToast = updateNotification(update, "en", never, never, {
    install: { state: "failed", version: "1.3.0", received: 0, total: 0, error: "SHA-512 mismatch" },
  });
  assert.equal(failedToast.intent, "danger");
  assert.equal(failedToast.icon, "error");
  const failedHtml = renderToStaticMarkup(failedToast.message);
  assert.ok(failedHtml.includes("SHA-512 mismatch"));
  assert.ok(failedHtml.includes(">Retry<"));
  assert.ok(failedHtml.includes("dotnet tool update -g CodeAlta"));
});

test("a .NET runtime that can crash the application is to be updated, from a warning kept until dismissed", () => {
  let downloads = 0;
  const outdated = { status: "outdated", version: "10.0.12", minimumVersion: "10.0.13" };
  for (const locale of locales) {
    const toast = runtimeNotification(outdated, locale, () => downloads++)!;
    assert.equal(toast.intent, "warning");
    assert.equal(toast.timeout, 0);
    assert.ok(typeof toast.message === "string" && toast.message.includes("10.0.12") && toast.message.includes("10.0.13"), String(toast.message));
    assert.equal(toast.action?.text, translate(locale, "Download .NET"));
  }
  (runtimeNotification(outdated, "en", () => downloads++)!.action!.onClick as () => void)();
  assert.equal(downloads, 1);
  assert.equal(runtimeNotification({ ...outdated, status: "current" }, "en", () => assert.fail("nothing to download")), null);
  assert.equal(runtimeNotification(null, "en", () => assert.fail("nothing to download")), null);
});
