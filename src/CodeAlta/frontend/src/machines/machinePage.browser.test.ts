import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = { entry: "../machines/machinePage.mount.tsx", fixture: "machineFixture", rpcFixture: "../demo-api.ts", styles: ["../machines/machines.css", "../fleet/console/fleetConsole.css", "../secrets/secrets.css", "../mobile/canvas/canvas.css", "../mobile/settings/settings.css"],
  width: 1100, height: 900, reducedMotion: true } as const;
const type = (selector: string, value: string) => `(() => { const input = document.querySelector(${JSON.stringify(selector)});
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, ${JSON.stringify(value)});
  input.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`;
const choose = (selector: string, value: string) => `(() => { const select = document.querySelector(${JSON.stringify(selector)});
  Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set.call(select, ${JSON.stringify(value)});
  select.dispatchEvent(new Event('change', { bubbles: true })); return true; })()`;
const calls = async (page: { evaluate: (script: string) => Promise<unknown> }) => (await page.evaluate(`[...window.machineFixture.calls]`) as string[]).map(call => JSON.parse(call));

test("the computer that manages a machine changes what its devices may do, its projects and its version from its page", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.machine-devices [role=row]:nth-child(2)')`, "the devices");
    // This computer first, with every permission and its own switch to stop managing.
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.machine-device:not(.machine-device-head) .machine-device-name strong')].map(item => item.textContent)`),
      ["desktop", "phone"]);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.machine-device:nth-child(3) input[type=checkbox]:checked')].map(input => input.getAttribute('aria-label'))`),
      ["View — phone"], "the phone may only view");
    // What the worktrees of its sessions take, and when one goes.
    assert.equal(await page.evaluate(`document.querySelector('.machine-worktrees').textContent`),
      "Its sessions work in 3 worktrees, which take 2.5 GB on its disk. A worktree goes once its session is archived, deleted or idle for 7 days, and nothing in it is left uncommitted.");
    await page.shot("machine-page");

    // A switch gives a permission at once.
    await page.evaluate(`document.querySelector('input[aria-label="Move — phone"]').click()`);
    await page.until(`document.querySelector('input[aria-label="Move — phone"]')?.checked === true`, "move given");

    // Revoke asks in a popover beside the row.
    await page.evaluate(`document.querySelector('button[aria-label="Revoke phone"]').click()`);
    await page.until(`document.querySelector('.machine-confirm')`, "the confirmation");
    assert.equal(await page.evaluate(`document.querySelector('.machine-confirm p').textContent`), "Revoke phone?");
    await page.clickText(".machine-confirm .bp6-button", "Revoke");
    await page.until(`document.querySelector('.machine-device[data-revoked=true]')`, "the phone revoked");

    // A URL clones, and the machine's note is shown.
    await page.evaluate(type(".machine-project-add input", "https://github.com/owner/repo"));
    await page.until(`document.querySelector('.machine-project-add button[type=submit]')?.textContent === 'Clone'`, "the Clone button");
    await page.clickText(".machine-project-add .bp6-button", "Clone");
    await page.until(`[...document.querySelectorAll('.machine-projects strong')].some(item => item.textContent === 'repo')`, "the clone listed");
    await page.until(`document.querySelector('.machine-section[aria-label=Projects]')?.textContent.includes('Cloned into')`, "the note");

    // Check for updates, then the update it found.
    await page.clickText(".machine-section[aria-label=Updates] .bp6-button", "Check for updates");
    await page.until(`[...document.querySelectorAll('.machine-section[aria-label=Updates] .bp6-button')].some(button => button.textContent === 'Update to 4.0.1')`, "the update");
    await page.clickText(".machine-section[aria-label=Updates] .bp6-button", "Update to 4.0.1");
    await page.until(`document.querySelector('.machine-section[aria-label=Updates] [role=status]')?.textContent.includes('switches to 4.0.1')`, "staged");

    // The log.
    await page.clickText(".machine-section[aria-label=Log] .bp6-button", "Show the log");
    await page.until(`document.querySelector('.machine-log')?.textContent.includes('CodeAlta Node started.')`, "the log");

    assert.deepEqual(await calls(page), [{ permission: ["phone", "move", true] }, { revoke: "phone" }, { clone: "https://github.com/owner/repo" },
      { update: "check" }, { update: "install" }]);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the computer that manages a machine sees why each provider is not ready, gives one its key and signs another in with a code", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const section = ".machine-providers-section";
    await page.until(`document.querySelectorAll('${section} .machine-providers li').length === 3`, "the providers of the machine");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('${section} li')].map(row => row.dataset.state + ': ' + (row.querySelector('.machine-provider-problem')?.textContent ?? ''))`),
      ["ready: ", "not_ready: It has no key: the variable OPENAI_API_KEY is not set on the machine.", "not_ready: It is not signed in on the machine."],
      "the provider skipped for missing credentials says it on the page");
    await page.evaluate(`document.querySelector('${section}').scrollIntoView({ block: "nearest" })`);
    await page.shot("machine-providers");

    // Its key, typed here: the machine keeps it in its secrets, and the provider is ready.
    await page.clickText(`${section} .bp6-button`, "Add its key…");
    await page.until(`document.querySelector('.machine-provider-dialog input[type=password]')`, "the key field");
    await page.evaluate(type(".machine-provider-dialog input[type=password]", "sk-test-123"));
    await page.shot("machine-provider-key");
    await page.clickText(".machine-provider-dialog .bp6-button", "Save");
    await page.until(`document.querySelector('${section} li:nth-child(2)')?.dataset.state === 'ready'`, "OpenAI ready");
    assert.match(await page.evaluate(`document.querySelector('${section} li:nth-child(2) small').textContent`) as string, /key in the secret PROVIDER_OPENAI_API_KEY/u);

    // Copilot signs in with a code: the machine gives it, the page shows it with Copy, and follows the machine until it is signed in.
    await page.clickText(`${section} .bp6-button`, "Sign in…");
    await page.until(`document.querySelector('.machine-provider-signin-dialog .provider-account-code code')?.textContent === 'WDJB-MJHT'`, "the code");
    // Its page opens in the browser of this computer through the host: the window never navigates, nor opens a window of its own.
    await page.evaluate(`document.querySelector('.machine-provider-signin-dialog .machine-provider-code-row a').click()`);
    await page.until(`window.machineFixture.calls.some(call => call.includes('"openPage":"https://github.com/login/device"'))`, "the page opened by the host");
    await page.until(`document.querySelector('.machine-provider-signin-dialog [role=status]')?.textContent.includes('signed in on build-box as octocat')`, "signed in");
    await page.clickText(".machine-provider-signin-dialog .bp6-button", "Done");
    await page.until(`document.querySelector('${section} li:nth-child(3)')?.dataset.state === 'ready'`, "Copilot ready");

    // A new provider: its type chosen in the picker, by its icon and name; its key in its form.
    await page.clickText(`${section} .bp6-button`, "Add a provider…");
    await page.until(`document.querySelector('.machine-provider-picker [data-offer="anthropic"] button')`, "the picker");
    await page.evaluate(`document.querySelector('.machine-provider-picker [data-offer="anthropic"] button').click()`);
    await page.until(`document.querySelector('.machine-provider-dialog input[type=password]')`, "its key");
    assert.equal(await page.evaluate(`document.querySelectorAll('.machine-provider-dialog select').length`), 0, "the type is the one chosen");
    await page.evaluate(type(".machine-provider-dialog input[type=password]", "sk-ant-1"));
    await page.clickText(".machine-provider-dialog .bp6-button", "Add");
    await page.until(`document.querySelectorAll('${section} li').length === 4`, "the new provider");

    // Under StrictMode the dialog may start the sign-in twice: the machine gives the same running sign-in, and its code, to both.
    const asked = (await calls(page)).filter(call => call.setProvider || call.signIn)
      .filter((call, index, all) => !call.signIn || all.findIndex(other => other.signIn === call.signIn) === index);
    assert.deepEqual(asked, [{ setProvider: "openai", type: null, keyGiven: true, makeDefault: false }, { signIn: "copilot" },
      { setProvider: "anthropic", type: "anthropic", keyGiven: true, makeDefault: false }]);
    assert.ok(!JSON.stringify(await calls(page)).includes("sk-"), "the key is never recorded by the page");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the picker of a machine shows each provider with its icon and what it installs, and adds Claude Code in one click, then says how to sign it in on the machine", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const section = ".machine-providers-section";
    await page.until(`document.querySelectorAll('${section} .machine-providers li').length === 3`, "the providers of the machine");
    await page.clickText(`${section} .bp6-button`, "Add a provider…");
    await page.until(`document.querySelectorAll('.machine-provider-picker .machine-offer').length === 6`, "the offers");
    // Grouped, the agents first; each with an icon, what it needs and what the machine installs.
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.machine-offer-group h3')].map(head => head.textContent)`),
      ["Agents that run on the machine", "Subscriptions", "APIs with a key", "Model servers"]);
    assert.equal(await page.evaluate(`document.querySelectorAll('.machine-provider-picker .machine-offer-icon svg, .machine-provider-picker .machine-offer-icon .provider-image-icon').length`), 6,
      "every provider has an icon");
    assert.equal(await page.evaluate(`document.querySelector('[data-offer="claude-code"] small').textContent`), "Signs in with its own account · Installs version 2.1.322");
    assert.equal(await page.evaluate(`document.querySelector('[data-offer="acp:gemini"] button').disabled`), true, "an agent that cannot run there");
    assert.match(await page.evaluate(`document.querySelector('[data-offer="copilot"]').textContent`) as string, /Added/u);
    // The filter keeps the words typed.
    await page.evaluate(type(".machine-provider-picker input", "codex"));
    await page.until(`document.querySelectorAll('.machine-provider-picker .machine-offer').length === 1`, "the filter");
    await page.evaluate(type(".machine-provider-picker input", ""));
    await page.until(`document.querySelectorAll('.machine-provider-picker .machine-offer').length === 6 && !document.querySelector('.bp6-overlay-appear-active, .bp6-overlay-enter-active')`, "the picker settled");
    await page.shot("machine-provider-picker");
    await page.evaluate(type(".machine-provider-picker input", ""));

    // Claude Code: the machine downloads it, with its progress. Its sign-in is Anthropic's own, made on the machine: CodeAlta takes no
    // part in it and says how, with the command to copy, then checks it again.
    await page.until(`document.querySelector('.machine-provider-picker [data-offer="claude-code"] button')`, "Claude Code");
    await page.evaluate(`document.querySelector('.machine-provider-picker [data-offer="claude-code"] button').click()`);
    await page.until(`document.querySelector('.machine-provider-adding')?.textContent.includes('is being downloaded')`, "the download");
    await page.until(`document.querySelector('.machine-signin-help')`, "how to sign it in");
    assert.match(await page.evaluate(`document.querySelector('.machine-signin-help .bp6-dialog-body p').textContent`) as string, /altanode providers sign-in claude-code.*never sees your Claude login/u);
    assert.equal(await page.evaluate(`document.querySelector('.machine-signin-help code')?.textContent`), "altanode providers sign-in claude-code");
    assert.equal(await page.evaluate(`document.querySelectorAll('.machine-signin-help input').length`), 0, "no code is typed here");
    await page.until(`!document.querySelector('.bp6-overlay-appear-active, .bp6-overlay-enter-active')`, "the dialog settled");
    assert.equal(await page.evaluate(`(() => { const code = document.querySelector('.machine-signin-help code'); return code.scrollWidth <= code.clientWidth + 1; })()`), true, "the whole command shows");
    await page.shot("machine-claude-sign-in-help");
    await page.clickText(".machine-signin-help .bp6-button", "Check again");
    await page.until(`document.querySelector('.machine-signin-help [role=status]')?.textContent.includes('Claude Code is signed in on build-box.')`, "signed in on the machine");
    await page.clickText(".machine-signin-help .bp6-button", "Done");
    // Its row: the version the machine installed.
    await page.until(`document.querySelector('${section} [data-provider="claude-code"] .machine-provider-program')?.textContent === 'Version 2.1.322, installed by the machine'`, "its row");

    const asked = (await calls(page)).filter(call => call.addProvider || call.signInStart || call.signInCode || call.setProvider);
    assert.deepEqual(asked, [{ addProvider: "claude-code" }, { setProvider: "claude-code", type: null, keyGiven: false, makeDefault: false }]);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a machine of an older version, which offers nothing more, still adds a provider through the form of its type", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    const section = ".machine-providers-section";
    await page.evaluate(`window.machineFixture.oldNode()`);
    await page.until(`document.querySelectorAll('${section} .machine-providers li').length === 3`, "the providers of the machine");
    await page.clickText(`${section} .bp6-button`, "Add a provider…");
    await page.until(`document.querySelectorAll('.machine-provider-picker .machine-offer').length === 3`, "its types");
    await page.evaluate(`document.querySelector('.machine-provider-picker [data-offer="anthropic"] button').click()`);
    await page.until(`document.querySelector('.machine-provider-dialog input[type=password]')`, "the form of its type");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a paired manager sees compiler errors, reloads the plugin, toggles it and refreshes the node", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    const notes = '.machine-plugins [data-plugin="notes"]';
    await page.until(`document.querySelector('${notes} .machine-plugin-errors')?.textContent.includes('CS1002')`, "compiler error");
    await page.evaluate(`document.querySelector('${notes} button').click()`);
    await page.until(`document.querySelector('${notes}')?.dataset.state === 'running'`, "plugin running");
    assert.equal(await page.evaluate(`document.querySelector('${notes} .machine-plugin-errors') === null`), true);
    await page.evaluate(`document.querySelector('${notes} input').click()`);
    await page.until(`document.querySelector('${notes}')?.dataset.state === 'disabled'`, "plugin off");
    assert.equal(await page.evaluate(`document.querySelector('${notes} button') === null`), true);
    await page.evaluate(`document.querySelector('.machine-plugins-section .machine-section-head button').click()`);
    await page.until(`window.machineFixture.calls.some(call => call.includes('refreshPlugins'))`, "refreshed");
    assert.deepEqual(await calls(page), [{ reloadPlugin: ["notes", false] }, { setPluginEnabled: ["notes", false] }, { refreshPlugins: true }]);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a computer that manages a machine through the server sees its providers and sign-ins, gives none, and is told how", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`window.machineFixture.show("managed-relayed")`);
    await page.until(`document.querySelectorAll('.machine-providers-section .machine-providers li').length === 3 && document.querySelectorAll('.machine-signins-section li').length > 0`, "its providers and sign-ins");
    await page.until(`document.querySelector('.machine-plugins-section .machine-paired-only')`, "read-only plugins");
    assert.equal(await page.evaluate(`document.querySelectorAll('.machine-plugins-section :is(button,input):enabled').length`), 0);
    // Every action that gives the machine a credential waits for a pairing: disabled before the click, with the way to pair.
    const enabled = await page.evaluate(`[...document.querySelectorAll('.machine-providers-section .bp6-button, .machine-signins-section .bp6-button')]
      .filter(button => !button.disabled).map(button => button.textContent)`);
    assert.deepEqual(enabled, []);
    assert.match(await page.evaluate(`document.querySelector('.machine-providers-section .machine-paired-only').textContent`) as string, /through your server.*altanode pair --manage on build-box/u);
    assert.match(await page.evaluate(`document.querySelector('.machine-signins-section .machine-paired-only').textContent`) as string, /Only a computer paired with build-box signs it in/u);
    await page.evaluate(`document.querySelector('.machine-providers-section').scrollIntoView({ block: "nearest" })`);
    await page.shot("machine-providers-relayed");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the computer that manages a machine signs it in from here: the page opens in this browser, and the machine keeps the sign-in", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`window.machineFixture.show("settings-managed")`);
    const section = ".machine-signins-section";
    await page.until(`document.querySelectorAll('${section} li').length === 5`, "the sign-ins of the machine");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('${section} li')].map(row => row.dataset.state)`), ["signed_out", "signed_out", "unknown", "unknown", "signed_in"]);
    // An agent that signs in on the machine only says how, with no button.
    assert.equal(await page.evaluate(`document.querySelector('${section} li:nth-child(4) .machine-provider-problem')?.textContent`),
      "It signs in in a terminal of the machine: run opencode auth login there.");
    assert.equal(await page.evaluate(`document.querySelectorAll('${section} li:nth-child(4) .bp6-button').length`), 0);
    await page.evaluate(`document.querySelector('${section}').scrollIntoView({ block: "nearest" })`);
    await page.shot("machine-signins");

    // Codex signs in with the browser of this computer: the dialog follows the machine until it is signed in.
    await page.clickText(`${section} .bp6-button`, "Sign in…");
    await page.until(`document.querySelector('.machine-provider-signin-dialog [role=status]')?.textContent.includes('browser that opened on this computer')`, "the browser opened");
    // The Settings page can render again while the browser is open, for example when Fleet reports a change.
    await page.evaluate(`window.machineFixture.refreshMachinePage()`);
    await page.until(`document.querySelector('.machine-provider-signin-dialog [role=status]')?.textContent.includes('signed in on build-box as me@example.com')`, "signed in");
    await page.clickText(".machine-provider-signin-dialog .bp6-button", "Done");
    await page.until(`document.querySelector('${section} li')?.dataset.state === 'signed_in'`, "Codex signed in");

    // Mistral Vibe signs in on its page, opened in the browser of this computer: nothing comes back here, the machine waits for its console.
    await page.clickText(`${section} li:nth-child(2) .bp6-button`, "Sign in…");
    await page.until(`document.querySelector('.machine-provider-signin-dialog [role=status]')?.textContent.includes('browser that opened on this computer')`, "its page opened");
    assert.equal(await page.evaluate(`document.querySelector('.machine-provider-signin-dialog [role=status] a')?.getAttribute('href')`), "https://console.mistral.ai/vibe/sign-in/p1");
    await page.until(`document.querySelector('.machine-provider-signin-dialog [role=status]')?.textContent.includes('Mistral Vibe is signed in on build-box.')`, "Vibe signed in");
    await page.clickText(".machine-provider-signin-dialog .bp6-button", "Done");
    await page.until(`document.querySelector('${section} li:nth-child(2)')?.dataset.state === 'signed_in'`, "Vibe signed in on the page");

    // An ACP agent reads its API key from its environment: it is typed here, where it is not shown, and the machine keeps it as a secret.
    await page.clickText(`${section} li:nth-child(3) .bp6-button`, "Sign in…");
    await page.until(`document.querySelector('.machine-signin-secret input[type=password]')`, "the field of the key");
    assert.equal(await page.evaluate(`document.querySelector('.machine-signin-secret input').getAttribute('aria-label')`), "API key (OPENAI_API_KEY)");
    assert.equal(await page.evaluate(`document.querySelector('.machine-signin-secret a').getAttribute('href')`), "https://platform.example.com/api-keys");
    await page.evaluate(type(".machine-signin-secret input", "sk-agent-typed"));
    await page.shot("machine-signin-key");
    await page.clickText(".machine-signin-secret .bp6-button", "Send");
    await page.until(`document.querySelector('.machine-provider-signin-dialog [role=status]')?.textContent.includes('Agent is signed in on build-box.')`, "the agent signed in");
    await page.clickText(".machine-provider-signin-dialog .bp6-button", "Done");
    await page.until(`document.querySelector('${section} li:nth-child(3)')?.dataset.state === 'signed_in'`, "the agent signed in on the list");

    // Sign out: the machine deletes the tokens of the MCP server.
    await page.clickText(`${section} li:nth-child(5) .bp6-button`, "Sign out");
    await page.until(`window.machineFixture.calls.some(call => call.includes('signOut'))`, "the sign-out asked");
    const asked = (await calls(page)).filter(call => call.signInStart || call.signInCode || call.signOut);
    assert.deepEqual(asked,
      [{ signInStart: ["provider", "codex"] }, { signInStart: ["provider", "vibe"] }, { signInStart: ["provider", "agent"] }, { signInCode: "agent" }, { signOut: ["mcp", "linear"] }]);
    assert.ok(!JSON.stringify(await calls(page)).includes("sk-agent"), "the key is never recorded by the page");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the computer that manages a machine sets, rotates and deletes its secrets and edits its variables, never seeing a value back", { skip: !edge, timeout: testLimit(90_000) },
  async () => {
    await withCanvas(async page => {
      const section = ".machine-section[aria-label=Secrets]";
      await page.until(`document.querySelector('${section} .secrets-empty')`, "the secrets of the machine");
      assert.equal(await page.evaluate(`document.querySelector('${section} .secrets-empty').textContent`), "No secret on this machine.");
      assert.equal(await page.evaluate(`document.querySelector('${section} [data-variable=GRAFANA_URL] input').value`), "https://grafana.example");

      // Add a secret…: its name and its value in a popover, sent to the machine; the row shows its name, the copy of its reference and its version only.
      await page.clickText(`${section} .bp6-button`, "Add a secret…");
      await page.until(`document.querySelector('.secret-new-popover .secret-new[data-kind=secret]')`, "the form");
      await page.evaluate(type(`.secret-new-popover input[aria-label="Name of the secret"]`, "GRAFANA_TOKEN"));
      await page.evaluate(type(`.secret-new-popover input[aria-label="Value of the secret"]`, "glsa_value_1"));
      await page.clickText(`.secret-new-popover .bp6-button`, "Add");
      await page.until(`document.querySelector('${section} [data-secret=GRAFANA_TOKEN]')?.textContent.includes('This computer · v1')`, "the secret listed");
      assert.equal(await page.evaluate(`document.querySelector('${section} [data-secret=GRAFANA_TOKEN] .secret-reference-copy').getAttribute('aria-label')`), "Copy ${secret:GRAFANA_TOKEN}");
      assert.equal(await page.evaluate(`!!document.querySelector('${section} [data-secret=GRAFANA_TOKEN] td[data-column=projects]')`), false, "a machine that limits no secret has no column for it");
      await page.shot("machine-page-secrets");

      // Rotate: a new value in a popover beside the row, a new version.
      await page.evaluate(`document.querySelector('${section} button[aria-label="Rotate GRAFANA_TOKEN"]').click()`);
      await page.until(`document.querySelector('.secret-rotate input')`, "the new value");
      await page.evaluate(type(".secret-rotate input", "glsa_value_2"));
      await page.clickText(".secret-rotate .bp6-button", "Rotate");
      await page.until(`document.querySelector('${section} [data-secret=GRAFANA_TOKEN]')?.textContent.includes('This computer · v2')`, "rotated");

      // A variable is edited in place.
      await page.evaluate(type(`${section} [data-variable=GRAFANA_URL] input`, "https://grafana.example/v2"));
      await page.clickText(`${section} [data-variable=GRAFANA_URL] .bp6-button`, "Save");
      await page.until(`!document.querySelector('${section} [data-variable=GRAFANA_URL] .bp6-intent-primary')`, "saved");

      // Delete asks beside the row.
      await page.evaluate(`document.querySelector('${section} button[aria-label="Delete GRAFANA_TOKEN"]').click()`);
      await page.until(`[...document.querySelectorAll('.bp6-popover .bp6-button')].some(button => button.textContent === 'Delete')`, "the confirmation");
      await page.clickText(".bp6-popover .bp6-button", "Delete");
      await page.until(`document.querySelector('${section} .secrets-empty')`, "deleted");

      assert.equal(await page.evaluate(`document.body.textContent.includes('glsa_value')`), false, "no value of a secret is ever on the page");
      assert.deepEqual(await calls(page), [{ setSecret: "GRAFANA_TOKEN", machine: "managed" }, { rotateSecret: "GRAFANA_TOKEN" },
        { setVariable: "GRAFANA_URL", value: "https://grafana.example/v2" }, { deleteSecret: "GRAFANA_TOKEN" }]);
      assert.deepEqual(page.problems, []);
    }, options);
  });

test("the sessions of a machine bypass permissions by default, the computer that manages it makes them ask first, and reads why its sandbox cannot run", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const select = ".machine-session-permissions select";
    await page.until(`document.querySelector('${select}')`, "the default mode of the machine");
    assert.equal(await page.evaluate(`document.querySelector('${select}').value`), "bypassPermissions");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('${select} option')].map(option => [option.value, option.textContent])`),
      [["bypassPermissions", "Bypass permissions"], ["default", "Ask first"]]);
    await page.evaluate(choose(select, "default"));
    await page.until(`document.querySelector('${select}')?.value === 'default' && !document.querySelector('${select}').disabled`, "ask first");
    assert.deepEqual(await calls(page), [{ sessionMode: "default" }]);
    // The sandbox cannot run there: the person who manages the machine reads why, and what to install.
    assert.equal(await page.evaluate(`document.querySelector('.machine-sandbox').textContent`),
      "The sandbox cannot run on build-box: its sessions run without one until it is set up.bubblewrap (`bwrap` 0.5 or later) is not installed or cannot create user namespaces.To set it up: sudo apt install bubblewrap slirp4netns");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the machine page says whether its node starts at boot, and the command that makes it", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.machine-service .machine-command')`, "the service of the node");
    assert.equal(await page.evaluate(`document.querySelector('.machine-service [role=status]').textContent`),
      "After a restart, build-box waits for a login before CodeAlta Node runs again.");
    assert.equal(await page.evaluate(`document.querySelectorAll('.machine-service-lines li').length`), 2);
    assert.equal(await page.evaluate(`document.querySelector('.machine-service .machine-command').textContent`), "sudo loginctl enable-linger me");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the computer that manages a machine lets agents of other machines in, space by space, and turning on their bypass asks first", { skip: !edge, timeout: testLimit(90_000) },
  async () => {
    await withCanvas(async page => {
      const section = ".machine-agents";
      const bypass = `${section} input[aria-label="Bypass permissions"]`;
      const spaces = `[...document.querySelectorAll('${section} .machine-agent-spaces label')].map(label => [label.textContent, label.querySelector('input').checked])`;
      await page.until(`document.querySelector('${section} .machine-agent-spaces input')`, "the spaces of the machine");
      assert.deepEqual(await page.evaluate(spaces), [["Default", false], ["Work", false]], "off in every space");
      assert.equal(await page.evaluate(`document.querySelector('${section} .machine-section-head .bp6-tag').textContent`), "Off");
      assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('${section} select option')].map(option => [option.value, option.textContent])`),
        [["", "As their parent"], ["workspace", "workspace"], ["strict", "strict"]]);

      // A space lets them in at once.
      await page.evaluate(`[...document.querySelectorAll('${section} .machine-agent-spaces label')].find(label => label.textContent === 'Work').querySelector('input').click()`);
      await page.until(`document.querySelector('${section} .machine-section-head .bp6-tag')?.textContent === 'On'`, "agents on");
      assert.deepEqual(await page.evaluate(spaces), [["Default", false], ["Work", true]]);

      // The sandbox their sessions run in at least.
      await page.evaluate(`(() => { const select = document.querySelector('${section} select');
        Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set.call(select, 'strict');
        select.dispatchEvent(new Event('change', { bubbles: true })); })()`);
      await page.until(`document.querySelector('${section} select')?.value === 'strict' && !document.querySelector('${section} select').disabled`, "strict");

      // Turning on the bypass asks beside the switch; nothing changes before the person confirms.
      await page.evaluate(`document.querySelector('${bypass}').click()`);
      await page.until(`document.querySelector('.machine-bypass-confirm')`, "the confirmation");
      assert.equal(await page.evaluate(`document.querySelector('.machine-bypass-confirm p').textContent`), "Let their sessions bypass permissions when their parent does?");
      assert.equal(await page.evaluate(`document.querySelector('${bypass}').checked`), false);
      assert.deepEqual(await calls(page), [{ agentSpace: ["work", true] }, { agentSandbox: "strict" }]);
      await page.shot("machine-page-agents");
      await page.clickText(".machine-bypass-confirm .bp6-button", "Allow");
      await page.until(`document.querySelector('${bypass}')?.checked === true`, "bypass allowed");

      // Turning it off does not ask.
      await page.evaluate(`document.querySelector('${bypass}').click()`);
      await page.until(`document.querySelector('${bypass}')?.checked === false && !document.querySelector('${bypass}').disabled`, "bypass off");
      assert.equal(await page.evaluate(`document.querySelector('.machine-bypass-confirm')`), null);

      assert.deepEqual(await calls(page), [{ agentSpace: ["work", true] }, { agentSandbox: "strict" }, { agentBypass: true }, { agentBypass: false }]);
      assert.deepEqual(page.problems, []);
    }, options);
  });

test("This computer shows VPN reachability and a neutral no-VPN state", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`window.machineFixture.thisComputer({ visible: true, listening: true, addresses: ['desk:2587', '192.168.1.5:2587'] })`);
    await page.until(`document.querySelector('.this-computer-reach')?.textContent.includes('This computer has no VPN connection of its own.')`, "no VPN");
    assert.equal(await page.evaluate(`document.querySelector('.this-computer-reach [role=alert]')`), null);
    await page.evaluate(`window.machineFixture.thisComputer({ visible: true, listening: true, vpn: true, addresses: ['10.8.0.2:2587', 'desk:2587'] })`);
    await page.until(`document.querySelector('.this-computer-reach')?.textContent.includes('Reached by the devices on this VPN.')`, "the VPN");
    assert.equal(await page.evaluate(`document.querySelector('.this-computer-reach').textContent.includes('no VPN connection')`), false);
    await page.evaluate(`window.machineFixture.thisComputer({ visible: true, listening: true, tailnet: 'desk.tail.example', network: 'Tailscale', addresses: ['desk.tail.example:2587'] })`);
    await page.until(`document.querySelector('.this-computer-reach')?.textContent.includes('On your private network as desk.tail.example')`, "Tailscale");
    assert.equal(await page.evaluate(`document.querySelector('.this-computer-reach').textContent.includes('no VPN connection')`), false);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("This computer lets its owner set the agent policy without turning on pairing", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`window.machineFixture.show('this-computer')`);
    const section = ".this-computer .machine-agents";
    const work = `${section} .machine-agent-spaces label:nth-child(2) input`;
    const bypass = `${section} input[aria-label="Bypass permissions"]`;
    await page.until(`document.querySelector('${work}')`, "the agent policy of This computer");
    const tag = `${section} .machine-section-head .bp6-tag`;
    assert.equal(await page.evaluate(`document.querySelector('${tag}').textContent`), "Off");
    assert.equal(await page.evaluate(`document.querySelector('.this-computer [data-setting="machines.this_computer.visible"] input').checked`), false);
    assert.ok(await page.evaluate(`(() => { const section = document.querySelector('${section}'); return section.scrollWidth <= section.clientWidth; })()`));

    await page.evaluate(`document.querySelector('${work}').click()`);
    await page.until(`document.querySelector('${tag}')?.textContent === 'On'`, "the local space allowed");
    await page.evaluate(choose(`${section} select`, "strict"));
    await page.until(`document.querySelector('${section} select')?.value === 'strict' && !document.querySelector('${section} select').disabled`, "the local sandbox set");
    // Click the visible switch indicator, which forwards activation to the checkbox.
    await page.click(`${bypass} + .bp6-control-indicator`);
    await page.until(`document.querySelector('.machine-bypass-confirm')`, "the local bypass confirmation");
    assert.equal(await page.evaluate(`document.querySelector('${bypass}').checked`), false);
    const changes = [{ agentSpace: ["work", true], machineId: null }, { agentSandbox: "strict", machineId: null }];
    assert.deepEqual(await calls(page), changes);
    await page.clickText(".machine-bypass-confirm .bp6-button", "Allow");
    await page.until(`document.querySelector('${bypass}')?.checked === true`, "local bypass allowed");
    assert.deepEqual(await calls(page), [...changes, { agentBypass: true, machineId: null }]);
    assert.deepEqual(page.problems, []);
  }, { ...options, width: 430 });
});

test("giving up managing a machine asks first, and a machine this computer does not manage says how to be given it", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('input[aria-label="Manage — desktop"]')`, "this computer's switch");
    await page.evaluate(`document.querySelector('input[aria-label="Manage — desktop"]').click()`);
    await page.until(`document.querySelector('.machine-confirm')?.textContent.includes('Stop managing this machine from here?')`, "the confirmation");
    assert.deepEqual(await calls(page), [], "nothing changes before the person confirms");

    await page.evaluate(`window.machineFixture.show('other')`);
    await page.until(`document.querySelector('.machine-command')`, "the command for the owner");
    assert.equal(await page.evaluate(`document.querySelector('.machine-command').textContent`), "altanode permissions me --allow manage");
    assert.equal(await page.evaluate(`document.querySelector('.machine-devices')`), null, "no switch for a machine this computer does not manage");
    assert.equal(await page.evaluate(`document.querySelector('.machine-agents')`), null, "nor for the agents of other machines");
    await page.shot("machine-page-not-managed");

    // Reached through the server only, the machine has no paired device to give the permission to: this computer pairs with it to manage it.
    await page.evaluate(`window.machineFixture.show('relayed')`);
    await page.until(`document.querySelector('.machine-page-title')?.textContent.includes('pc-ai') && document.querySelector('.machine-command')`, "the command for a machine reached through the server");
    assert.equal(await page.evaluate(`document.querySelector('.machine-command').textContent`), "altanode pair --manage");
    assert.match(await page.evaluate(`document.querySelector('[aria-label="Manage this machine"]').textContent`) as string, /Pair a machine/u);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a paired machine that is not on the server of this computer joins it from its page, and one this computer does not manage says how", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.machine-devices')`, "the managed page");
    assert.equal(await page.evaluate(`document.querySelector('.machine-server')`), null, "a machine on every server of this computer offers nothing");

    await page.evaluate(`window.machineFixture.show('joinable')`);
    await page.until(`document.querySelector('.machine-server button')`, "the server section");
    assert.match(await page.evaluate(`document.querySelector('.machine-server').textContent`) as string, /build-box is not on Home/u);
    // The server it joined sees it offline only: the machine says why its connection fails.
    assert.match(await page.evaluate(`document.querySelector('.machine-server-link').textContent`) as string, /^Work\s*Not connected.*System\.Net\.WebSockets\.Client/u);
    await page.shot("machine-page-join-server");
    await page.evaluate(`document.querySelector('.machine-server button').click()`);
    await page.until(`window.machineFixture.calls.some(call => call.includes('joinServer'))`, "the join");
    assert.deepEqual((await calls(page)).filter(call => "joinServer" in call), [{ joinServer: ["managed", "home"] }]);

    await page.evaluate(`window.machineFixture.show('other-joinable')`);
    await page.until(`document.querySelector('.machine-page-title')?.textContent.includes('mac-mini') && document.querySelector('.machine-server')`, "the server section of a machine not managed");
    assert.equal(await page.evaluate(`document.querySelector('.machine-server button')`), null, "only a computer that manages it has it join");
    assert.match(await page.evaluate(`document.querySelector('.machine-server').textContent`) as string, /Through my server/u);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the computer that manages a machine adds and removes its labels on its page", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.machine-labels .bp6-tag')`, "the labels");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.machine-labels .bp6-tag')].map(tag => tag.textContent)`), ["gpu"]);
    // Labels are typed with commas or spaces; one that is not a label keeps Add off.
    await page.evaluate(type(".machine-labels input", "bad label!"));
    await page.until(`document.querySelector('.machine-labels button[type=submit]')?.disabled === true`, "refused");
    await page.evaluate(type(".machine-labels input", "prod, always-on"));
    await page.clickText(".machine-labels .bp6-button", "Add");
    await page.until(`document.querySelectorAll('.machine-labels .bp6-tag').length === 3`, "added");
    // The cross of a tag removes it.
    await page.evaluate(`[...document.querySelectorAll('.machine-labels .bp6-tag')].find(tag => tag.textContent === 'gpu').querySelector('button').click()`);
    await page.until(`document.querySelectorAll('.machine-labels .bp6-tag').length === 2`, "removed");
    const changes = (await calls(page)).filter(call => "labels" in call);
    assert.deepEqual(changes, [{ labels: ["gpu", "prod", "always-on"] }, { labels: ["prod", "always-on"] }]);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the computer that manages a machine lets in the person who asked, changes what a named person may do, and adds one", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.machine-people [data-ask="Cy"]')`, "the request");
    assert.match(await page.evaluate(`document.querySelector('.machine-people [data-ask="Cy"]').textContent`) as string, /Cy asked to use this machine/);
    await page.clickText(".machine-people [data-ask=\"Cy\"] .bp6-button", "Let in");
    await page.until(`window.machineFixture.calls.some(call => call.includes('"person"'))`, "let in");
    // Bea may view and drive: she is given start too.
    await page.evaluate(`[...document.querySelectorAll('.machine-people [data-person="Bea"] label')].at(-1).click()`);
    await page.until(`window.machineFixture.calls.filter(call => call.includes('"person"')).length === 2`, "changed");
    await page.evaluate(choose(".machine-people select", "dan"));
    await page.until(`window.machineFixture.calls.filter(call => call.includes('"person"')).length === 3`, "added");
    assert.deepEqual((await calls(page)).filter(call => "person" in call), [
      { person: { personId: "cy", permissions: ["view", "drive", "start"], refuse: false } },
      { person: { personId: "bea", permissions: ["view", "drive", "start"], refuse: false } },
      { person: { personId: "dan", permissions: ["view", "drive", "start"], refuse: false } },
    ]);
    assert.deepEqual(page.problems, []);
  }, options);
});
const mobileSection = ".machine-section[aria-label='Connect a phone']";

test("the computer that manages a machine turns its phone page on, shows a code for one phone, and sees it connect", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector("${mobileSection} input[type=checkbox]")`, "the section");
    // Off at first: no code, no tab, and nothing was asked of the phone page.
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection} input[type=checkbox]").checked`), false);
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection} .mobile-canvas")`), null);
    await page.shot("machine-mobile-off");

    await page.evaluate(`document.querySelector("${mobileSection} input[type=checkbox]").click()`);
    await page.until(`document.querySelector("${mobileSection} .mobile-pairing")`, "the tab of the machine");
    // A code is made when it is asked for, never on its own.
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection} .mobile-qr")`), null);
    assert.match(await page.evaluate(`document.querySelector("${mobileSection} .mobile-pairing").textContent`) as string, /No phone is connected yet\./);

    await page.clickText(`${mobileSection} .bp6-button`, "Show a code");
    await page.until(`document.querySelector("${mobileSection} .mobile-qr")`, "the QR code");
    assert.match(await page.evaluate(`document.querySelector("${mobileSection} .mobile-pairing").textContent`) as string, /The code connects one phone, within 5 min\./);
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection} .mobile-address code").textContent`), "https://build-box.tail1a2b.ts.net:2584");
    await page.shot("machine-mobile-code");

    // The phone scans it: the code ends and the page reads the phone at its next look.
    await page.evaluate(`window.machineFixture.phoneConnects()`);
    await page.until(`!document.querySelector("${mobileSection} .mobile-qr") && document.querySelector("${mobileSection} .mobile-pairing")?.textContent.includes('1 phone is connected.')`, "the phone connected");
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection} .mobile-pairing .bp6-button").textContent`), "Show a code");

    // Turned off: the tab goes with it.
    await page.evaluate(`document.querySelector("${mobileSection} input[type=checkbox]").click()`);
    await page.until(`!document.querySelector("${mobileSection} .mobile-canvas") && document.querySelector("${mobileSection} input[type=checkbox]").checked === false`, "turned off");

    const mobile = (await calls(page)).filter(call => "mobileEnable" in call || "mobileInvoke" in call);
    assert.deepEqual(mobile.filter(call => "mobileEnable" in call), [{ mobileEnable: true }, { mobileEnable: false }]);
    const invoked = mobile.filter(call => "mobileInvoke" in call).map(call => call.mobileInvoke[0]);
    assert.ok(invoked.includes("mobile.pair") && invoked.every((method: string) => ["mobile.status", "mobile.pair"].includes(method)), invoked.join());
    assert.equal(invoked.filter((method: string) => method === "mobile.pair").length, 1, "one code asked for, by the person");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a machine that lets other people in cannot serve the phone page, and a computer that does not manage it is offered none", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    // A machine that began to let other people in since the page read it refuses the switch, says why, and stays off.
    await page.evaluate(`window.machineFixture.refuseEnable(); window.machineFixture.show('joinable')`);
    await page.until(`document.querySelector("${mobileSection} input[type=checkbox]")`, "the switch");
    await page.evaluate(`document.querySelector("${mobileSection} input[type=checkbox]").click()`);
    await page.until(`document.querySelector("${mobileSection} [role=alert]")?.textContent.includes('This machine lets other people in.')`, "the refusal");
    // The state of the machine is read again right after the refusal: the reason stays once that read is done.
    await page.until(`!document.querySelector("${mobileSection} input[type=checkbox]").disabled`, "the state read again");
    await page.evaluate(`new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))`);
    assert.match(await page.evaluate(`document.querySelector("${mobileSection} [role=alert]")?.textContent ?? ""`) as string, /This machine lets other people in\./, "the refusal outlives the read of the state");
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection} input[type=checkbox]").checked`), false);
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection} .mobile-canvas")`), null);

    await page.evaluate(`window.machineFixture.shareMachine(); window.machineFixture.show('managed-relayed')`);
    await page.until(`document.querySelector("${mobileSection} .bp6-callout")`, "the refusal");
    assert.match(await page.evaluate(`document.querySelector("${mobileSection} .bp6-callout").textContent`) as string, /lets other people in/);
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection} input[type=checkbox]").disabled`), true, "nothing turns it on");

    // A computer that does not manage the machine has no section: the phone page is the machine's own to turn on.
    await page.evaluate(`window.machineFixture.show('other')`);
    await page.until(`document.querySelector('.machine-section[aria-label="Manage this machine"]')`, "the page of a machine it does not manage");
    assert.equal(await page.evaluate(`document.querySelector("${mobileSection}")`), null);
    assert.deepEqual(page.problems, []);
  }, options);
});
