import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { locales, translate } from "../localization";
import { ShellLanguageContext } from "../shellLanguage";
import { GeneralSettings } from "../GeneralSettings";
import { clearExternalPrompt, deepLinkRejectionKey, dequeueDeepLinkConfirm, enqueueDeepLinkConfirm, externalPromptNoticeOf, longExternalPromptThreshold, setExternalPrompt, showsCharacterCount } from "./deepLinks";
import { ExternalLinkPromptBanner } from "./ExternalLinkPromptBanner";
import { DeepLinkFolderDialog } from "./DeepLinkFolderDialog";

const noop = () => { };

test("external prompt notice tracks length, truncation, and per-scope lifecycle", () => {
  assert.equal(externalPromptNoticeOf({ projectId: "p1", spaceId: null, prompt: "hi", externalLink: false, promptTruncated: false, originalPromptLength: 0 }), null);
  assert.equal(externalPromptNoticeOf({ projectId: "p1", spaceId: null, prompt: "   ", externalLink: true, promptTruncated: false, originalPromptLength: 0 }), null);

  const shortNotice = externalPromptNoticeOf({ projectId: "p1", spaceId: null, prompt: "/reconcile-budget", externalLink: true, promptTruncated: false, originalPromptLength: 0 })!;
  assert.equal(shortNotice.length, 17);
  assert.equal(showsCharacterCount(shortNotice), false);

  const longNotice = externalPromptNoticeOf({ projectId: "p1", spaceId: null, prompt: "a".repeat(longExternalPromptThreshold), externalLink: true, promptTruncated: false, originalPromptLength: 0 })!;
  assert.equal(showsCharacterCount(longNotice), true);

  let map = setExternalPrompt(new Map(), "scope-1", shortNotice);
  assert.equal(map.get("scope-1"), shortNotice);
  map = clearExternalPrompt(map, "scope-1");
  assert.equal(map.size, 0);
});

test("unknown-folder confirmation queue deduplicates by requestId and maps rejection codes", () => {
  const item = { requestId: "req-1", folder: "C:\\Code\\new-repo", spaceName: "Work", prompt: "/review", promptTruncated: false, originalPromptLength: 0 };
  let queue = enqueueDeepLinkConfirm([], item);
  queue = enqueueDeepLinkConfirm(queue, item);
  assert.equal(queue.length, 1);
  queue = dequeueDeepLinkConfirm(queue, "req-1");
  assert.equal(queue.length, 0);

  assert.equal(deepLinkRejectionKey({ reason: "disabled", message: "" }), "External codealta:// links are turned off in Settings.");
  assert.equal(deepLinkRejectionKey({ reason: "policy", message: "" }), "External codealta:// links are disabled by your organization’s policy.");
  assert.equal(deepLinkRejectionKey({ reason: "invalid_folder", message: "" }), "The folder in the codealta:// link is not allowed or does not exist.");
});

test("deep-link banner, confirmation dialog, and General settings render cleanly in all 6 locales", () => {
  for (const locale of locales) {
    const wrap = (node: ReturnType<typeof createElement>) => renderToStaticMarkup(
      createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: noop } }, node),
    );

    const bannerHtml = wrap(createElement(ExternalLinkPromptBanner, {
      notice: { length: 5000, truncated: true, originalLength: 6200 },
      currentLength: 5000,
      onClear: noop,
      onDismiss: noop,
    }));
    assert.ok(bannerHtml.includes(translate(locale, "Prompt from an external link")), `${locale}: banner title`);
    assert.ok(bannerHtml.includes("5000") && bannerHtml.includes("6200"), `${locale}: truncation count`);

    const dialogHtml = wrap(createElement(DeepLinkFolderDialog, {
      request: { requestId: "r1", folder: "C:\\Code\\untrusted", spaceName: "Work", prompt: "/reconcile-budget", promptTruncated: false, originalPromptLength: 0 },
      busy: false,
      error: null,
      onApprove: noop,
      onCancel: noop,
      usePortal: false,
    }));
    assert.ok(dialogHtml.includes("C:\\Code\\untrusted"), `${locale}: literal folder path`);
    assert.ok(dialogHtml.includes("/reconcile-budget"), `${locale}: literal prompt preview`);
    assert.ok(dialogHtml.includes(translate(locale, "Add project and open")), `${locale}: approve button`);

    const settingsPolicyHtml = wrap(createElement(GeneralSettings, {
      deepLinks: { on: true, blockedByPolicy: true, policyServer: "https://fleet.example", set: noop },
    }));
    assert.ok(settingsPolicyHtml.includes("https://fleet.example"), `${locale}: policy server name`);
    assert.ok(settingsPolicyHtml.includes("disabled"), `${locale}: disabled switch under policy`);
  }
});
