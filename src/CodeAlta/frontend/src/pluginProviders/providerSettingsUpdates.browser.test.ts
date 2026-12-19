import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = {
  entry: "../pluginProviders/providerSettingsUpdates.mount.tsx",
  fixture: "providerSettingsUpdatesFixture",
  rpcFixture: "../demo-api.ts",
  styles: ["../pluginProviders/pluginProviders.css"],
  width: 1440,
  height: 980,
  reducedMotion: true,
} as const;

const badge = (key: string) => `document.querySelector('[data-provider-key="${key}"] .provider-settings-update-tag')`;

test("Providers Settings surfaces update badges for Claude Code and plugin providers and Update all deduplicates and syncs composer", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(
      `${badge("claude-max")} && ${badge("claude-ultra")} && ${badge("antigravity-acp")} && ${badge("copilot-acp")}`,
      "left list surfaces update badges for all 4 outdated enabled providers",
    );

    // Custom-command Claude Code, disabled providers, and non-updatable providers have no update badge.
    for (const excluded of ["claude-custom", "claude-disabled", "gemini-disabled", "openai"]) {
      assert.equal(await page.evaluate(`!!${badge(excluded)}`), false, `${excluded} must not show an update badge`);
    }
    assert.equal(
      await page.evaluate(`providerSettingsUpdatesFixture.detailCalls.includes('gemini-disabled')`),
      false,
      "disabled catalog-backed plugin provider is not proactively checked",
    );

    // Verify tooltips and header button.
    assert.equal(await page.evaluate(`${badge("claude-max")}.getAttribute('title')`), "Update from 2.1.292 to 2.1.347");
    assert.equal(await page.evaluate(`${badge("antigravity-acp")}.getAttribute('title')`), "Update to 1.4.0");
    assert.equal(await page.evaluate(`${badge("copilot-acp")}.getAttribute('title')`), "Update to 2.1.0");
    await page.until(`document.querySelector('.provider-settings-update-all')?.textContent?.trim() === 'Update all (4)'`, "Update all (4) button in header");
    await page.until(`document.querySelector('.composer-selection-update')?.getAttribute('title') === 'Update to 1.4.0'`, "composer chip synced before Update all");

    // Gate Claude and plugin updates so we can inspect live progress states across left list, right panel, and header.
    await page.evaluate(`providerSettingsUpdatesFixture.gateClaude = true; providerSettingsUpdatesFixture.gatePlugin = true`);
    await page.click(".provider-settings-update-all");

    // Step 1: Claude Code CLI runs ONCE while BOTH Claude rows and the right ClaudeCodeCli panel show live progress.
    await page.until(
      `providerSettingsUpdatesFixture.claudeInstalls === 1 && ${badge("claude-max")}?.dataset.providerUpdate === 'updating' && ${badge("claude-ultra")}?.dataset.providerUpdate === 'updating'`,
      "both managed Claude Code rows show live updating state",
    );
    assert.equal(await page.evaluate(`document.querySelector('.provider-settings-update-all')?.textContent?.trim()`), "Updating 1/4…");
    assert.equal(await page.evaluate(`document.querySelector('.provider-settings-update-all')?.hasAttribute('disabled')`), true);
    assert.equal(await page.evaluate(`!!document.querySelector('.provider-claude-cli .bp6-progress-bar')`), true, "right panel shows live Claude download progress");

    // Release Claude download -> both Claude badges clear, Claude CLI was installed once, and Antigravity starts.
    await page.evaluate(`providerSettingsUpdatesFixture.releaseClaude()`);
    await page.until(
      `!${badge("claude-max")} && !${badge("claude-ultra")} && ${badge("antigravity-acp")}?.dataset.providerUpdate === 'updating'`,
      "Claude rows clear and Antigravity begins updating",
    );
    assert.equal(await page.evaluate(`providerSettingsUpdatesFixture.claudeInstalls`), 1, "Claude CLI downloaded only once for both accounts");
    assert.equal(await page.evaluate(`document.querySelector('.provider-settings-update-all')?.textContent?.trim()`), "Updating 3/4…");
    assert.equal(await page.evaluate(`document.querySelector('.composer-selection-update')?.dataset.phase`), "updating", "composer chip reflects live update");

    // Release Antigravity -> composer reloads models and clears badge, Copilot starts as 4/4.
    await page.evaluate(`providerSettingsUpdatesFixture.releasePlugin('antigravity-acp')`);
    await page.until(
      `!${badge("antigravity-acp")} && ${badge("copilot-acp")}?.dataset.providerUpdate === 'updating'`,
      "Antigravity finishes and Copilot starts",
    );
    assert.equal(await page.evaluate(`document.querySelector('.provider-settings-update-all')?.textContent?.trim()`), "Updating 4/4…");
    await page.until(
      `!document.querySelector('.composer-selection-update') && providerSettingsUpdatesFixture.composerModelReloads === 1`,
      "composer update badge cleared and models reloaded",
    );

    // Release Copilot -> all badges clear, Update all hides, success callout shows.
    await page.evaluate(`providerSettingsUpdatesFixture.releasePlugin('copilot-acp')`);
    await page.until(
      `!${badge("copilot-acp")} && !document.querySelector('.provider-settings-update-all')`,
      "all badges cleared and Update all hidden",
    );
    await page.until(
      `document.querySelector('.provider-settings > .bp6-callout')?.textContent?.includes('Updated 4 providers.')`,
      "success summary callout",
    );
    assert.deepEqual(await page.evaluate(`providerSettingsUpdatesFixture.updateCalls`), ["antigravity-acp", "copilot-acp"]);
  }, options);
});

test("Update all continues past a failed provider, reports partial failure, and retries only the remaining provider", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.provider-settings-update-all')?.textContent?.trim() === 'Update all (4)'`, "initial Update all (4)");
    await page.evaluate(`providerSettingsUpdatesFixture.setFailKey('antigravity-acp', true)`);
    await page.click(".provider-settings-update-all");

    // Claude Max, Claude Ultra, and Copilot succeed; Antigravity fails but does not abort Copilot.
    await page.until(
      `document.querySelector('.provider-settings > .bp6-callout')?.textContent?.includes('Updated 3 of 4 providers; 1 failed.')`,
      "partial failure warning callout",
    );
    assert.match(
      String(await page.evaluate(`document.querySelector('.provider-settings .config-editor-diagnostic')?.textContent`)),
      /Google Antigravity: network reset/,
    );
    assert.equal(await page.evaluate(`!!${badge("claude-max")}`), false);
    assert.equal(await page.evaluate(`!!${badge("claude-ultra")}`), false);
    assert.equal(await page.evaluate(`!!${badge("copilot-acp")}`), false);
    assert.equal(await page.evaluate(`!!${badge("antigravity-acp")}`), true, "failed provider keeps its update badge");
    assert.equal(await page.evaluate(`document.querySelector('.provider-settings-update-all')?.textContent?.trim()`), "Update all", "button remains for the 1 failed provider");

    // Retrying Update all updates only Antigravity and does not reinstall Claude CLI.
    await page.evaluate(`providerSettingsUpdatesFixture.setFailKey('antigravity-acp', false)`);
    await page.click(".provider-settings-update-all");
    await page.until(`!document.querySelector('.provider-settings-update-all') && !${badge("antigravity-acp")}`, "retry clears remaining update");
    assert.equal(await page.evaluate(`providerSettingsUpdatesFixture.claudeInstalls`), 1, "retry does not reinstall Claude CLI");
    assert.match(
      String(await page.evaluate(`document.querySelector('.provider-settings > .bp6-callout')?.textContent`)),
      /Updated Google Antigravity\./,
    );
  }, options);
});

test("a fast install in another window refreshes both rows once even if only done is delivered", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`${badge("claude-max")} && ${badge("claude-ultra")}`, "both offers before an external install");
    await page.evaluate("providerSettingsUpdatesFixture.releaseClaude(); providerSettingsUpdatesFixture.releaseClaude()");
    await page.until(`!${badge("claude-max")} && !${badge("claude-ultra")} && document.querySelector('.provider-claude-cli')?.textContent.includes('Version 2.1.347')`, "external completion reflected in both rows and panel");
    assert.equal(await page.evaluate("providerSettingsUpdatesFixture.appliedCalls"), 1);
    assert.equal(await page.evaluate("providerSettingsUpdatesFixture.claudeInstalls"), 0);
  }, options);
});

test("a busy Claude download ignores stale completion, reconnects and can be canceled without stopping plugins", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.provider-settings-update-all')?.textContent?.trim() === 'Update all (4)'`, "all offers");
    await page.evaluate("Object.assign(providerSettingsUpdatesFixture, { busyClaude: true, gateClaude: true, gatePlugin: true })");
    await page.click(".provider-settings-update-all");
    await page.until(`${badge("claude-max")}?.dataset.providerUpdate === 'updating'`, "following the running download");
    assert.equal(await page.evaluate("providerSettingsUpdatesFixture.appliedCalls"), 0);
    const watches = await page.evaluate<number>("providerSettingsUpdatesFixture.watches");
    await page.evaluate("providerSettingsUpdatesFixture.disconnectClaude()");
    await page.until(`providerSettingsUpdatesFixture.watches > ${watches}`, "the watch reconnects");
    await page.click('[data-provider-key="claude-custom"]');
    await page.until("document.querySelector('#provider-key')?.value === 'claude-custom' && !document.querySelector('.provider-claude-cli-progress')", "no progress for custom commands");
    await page.click('[data-provider-key="claude-max"]');
    await page.clickText(".provider-claude-cli button", "Cancel");
    await page.until("providerSettingsUpdatesFixture.pluginGates.has('antigravity-acp')", "first plugin after cancel");
    await page.evaluate("providerSettingsUpdatesFixture.gatePlugin = false; providerSettingsUpdatesFixture.releasePlugin('antigravity-acp')");
    await page.until("document.querySelector('.config-editor-diagnostic')?.textContent.includes('Update canceled.')", "canceled summary");
    assert.equal(await page.evaluate("providerSettingsUpdatesFixture.appliedCalls"), 1);
    assert.match(String(await page.evaluate("document.querySelector('.provider-settings > .bp6-callout').textContent")), /Updated 2 of 4 providers\./);
    assert.deepEqual(await page.evaluate("providerSettingsUpdatesFixture.updateCalls"), ["antigravity-acp", "copilot-acp"]);
  }, options);
});

test("switching hosts releases a pending install and a late reply cannot touch the next batch", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const ready = "document.querySelector('.provider-settings-update-all')?.textContent?.trim() === 'Update all (4)' && !document.querySelector('.provider-settings-update-all').disabled";
    await page.until(ready, "original host ready");
    await page.evaluate("Object.assign(providerSettingsUpdatesFixture, { gateClaude: true, holdReply: true })");
    await page.click(".provider-settings-update-all");
    await page.until("providerSettingsUpdatesFixture.claudeInstalls === 1", "first install held");
    await page.evaluate("providerSettingsUpdatesFixture.switchHost()");
    await page.until(ready, "next host ready");
    await page.click(".provider-settings-update-all");
    await page.until(`providerSettingsUpdatesFixture.claudeInstalls === 2 && ${badge("claude-max")}?.dataset.providerUpdate === "updating"`, "new host is streaming progress");
    await page.evaluate("providerSettingsUpdatesFixture.reply.resolve(); providerSettingsUpdatesFixture.releaseClaude()");
    await page.until("document.querySelector('.provider-settings > .bp6-callout')?.textContent.includes('Updated 4 providers.')", "next batch completed");
    assert.equal(await page.evaluate("providerSettingsUpdatesFixture.appliedCalls"), 1);
    assert.deepEqual(await page.evaluate("providerSettingsUpdatesFixture.updateCalls"), ["antigravity-acp", "copilot-acp"]);
  }, options);
});

test("Update all preserves a draft across composer and listing refreshes and blocks competing writes", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.provider-settings-update-all')?.textContent?.trim() === 'Update all (4)'`, "all offers");
    await page.evaluate("providerSettingsUpdatesFixture.gatePlugin = true");
    await page.click(".provider-settings-update-all");
    await page.until("providerSettingsUpdatesFixture.pluginGates.has('antigravity-acp')", "first plugin");
    await page.evaluate(`document.querySelector('[data-provider-key="copilot-acp"] .provider-settings-name').focus()`);
    assert.equal(await page.evaluate("document.activeElement?.getAttribute('aria-label')?.includes('Update to 2.1.0')"), true);
    await page.key("Enter", 13, "\r");
    assert.equal(await page.evaluate("document.querySelector('#provider-key')?.value"), "copilot-acp", "keyboard row selection");
    await page.click("#provider-name");
    await page.type("Draft");
    assert.equal(await page.evaluate("document.querySelector('.plugin-provider-command button').disabled"), true);
    assert.equal(await page.evaluate("[...document.querySelectorAll('.provider-settings-footer button')].find(b => b.textContent.includes('Save and apply')).disabled"), true);
    await page.evaluate("providerSettingsUpdatesFixture.releasePlugin('antigravity-acp')");
    await page.until("providerSettingsUpdatesFixture.pluginGates.has('copilot-acp')", "second plugin");
    await page.evaluate("providerSettingsUpdatesFixture.releasePlugin('copilot-acp')");
    await page.until("document.querySelector('.plugin-provider-command code')?.textContent.includes('2.1.0') && [...document.querySelectorAll('.provider-settings-footer button')].some(b => b.textContent.includes('Save and apply') && !b.disabled)", "refreshed command and listing");
    assert.equal(await page.evaluate("document.querySelector('#provider-name').value"), "Draft");
    assert.equal(await page.evaluate("providerSettingsUpdatesFixture.appliedCalls"), 1);
  }, options);
});

test("a panel update blocks Update all after switching rows; Reload refreshes selected and unselected offers", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.provider-settings-update-all')?.textContent?.trim() === 'Update all (4)'`, "all offers");
    await page.evaluate("providerSettingsUpdatesFixture.gatePlugin = true");
    await page.click('[data-provider-key="antigravity-acp"]');
    await page.click(".plugin-provider-command button");
    await page.until("providerSettingsUpdatesFixture.pluginGates.has('antigravity-acp')", "individual update");
    await page.click('[data-provider-key="copilot-acp"]');
    await page.until("document.querySelector('.plugin-provider-command code')?.textContent === 'copilot-acp --acp'", "next plugin");
    assert.equal(await page.evaluate("document.querySelector('.provider-settings-update-all').disabled"), true);
    assert.equal(await page.evaluate("document.querySelector('.plugin-provider-command button').disabled"), true);
    await page.evaluate("providerSettingsUpdatesFixture.releasePlugin('antigravity-acp')");
    await page.until("providerSettingsUpdatesFixture.appliedCalls === 1 && document.querySelector('.provider-settings-update-all')?.disabled === false", "one refresh after leaving the updating panel");
    await page.evaluate("providerSettingsUpdatesFixture.updatedPlugins.delete('antigravity-acp'); providerSettingsUpdatesFixture.updatedPlugins.add('copilot-acp')");
    await page.clickText(".provider-settings-actions button", "Reload");
    await page.until(`${badge("antigravity-acp")} && !${badge("copilot-acp")} && document.querySelector('.plugin-provider-command code')?.textContent.includes('2.1.0') && !!document.querySelector('.composer-selection-update')`, "all refreshed offers and selected command");
  }, options);
});

test("update badges and Update all button fit cleanly in light theme and narrow viewports", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`${badge("claude-max")}`, "the selected provider's badge");
    // Composite the real card and tag backgrounds (including CSS color-mix) in a single canvas pixel.
    const contrast = `(() => {
      const tag = ${badge("claude-max")};
      const ctx = document.createElement('canvas').getContext('2d');
      function paint(color) {
        ctx.fillStyle = color;
        ctx.fillRect(0, 0, 1, 1);
        const [r, g, b] = Array.from(ctx.getImageData(0, 0, 1, 1).data, n => n / 255)
          .map(c => c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b + 0.05;
      }
      paint(getComputedStyle(tag.closest('.bp6-card')).backgroundColor);
      const bg = paint(getComputedStyle(tag).backgroundColor);
      const fg = paint(getComputedStyle(tag).color);
      return Math.max(bg, fg) / Math.min(bg, fg);
    })()`;
    assert.ok(await page.evaluate<number>(contrast) >= 4.5, "dark badge text contrast");
    await page.evaluate(`document.documentElement.classList.remove('bp6-dark'); document.documentElement.dataset.theme = 'light'`);
    assert.ok(await page.evaluate<number>(contrast) >= 4.5, "light badge text contrast");
    await page.until(`document.querySelector('.provider-settings-update-all')?.textContent?.trim() === 'Update all (4)'`, "Update all visible in light theme");
    const overflow = await page.evaluate<boolean>(`(() => {
      const list = document.querySelector('.provider-settings-list');
      const header = document.querySelector('.provider-settings-heading');
      return list.scrollWidth > list.clientWidth + 1 || header.scrollWidth > header.clientWidth + 1;
    })()`);
    assert.equal(overflow, false, "no horizontal overflow in narrow light-theme viewport");
    const visible = await page.evaluate<boolean>(`(() => {
      const tag = document.querySelector('[data-provider-key="claude-max"] .provider-settings-update-tag');
      const rect = tag.getBoundingClientRect();
      return rect.width > 0 && rect.height > 0 && rect.height <= 26;
    })()`);
    assert.equal(visible, true, "update badge renders compactly on a single line");
  }, { ...options, width: 760, height: 900 });
});
