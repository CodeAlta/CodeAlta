import assert from "node:assert/strict";
import test from "node:test";
import { resolveCommandKey } from "./commandRegistry";
import { locales, messages, translate } from "./localization";
import { promptKeysHint } from "./promptKeys";

test("the hint of an empty prompt names its seven keys in every language", () => {
  assert.ok(promptKeysHint in messages);
  for (const locale of locales) {
    const hint = translate(locale, promptKeysHint);
    const keys = hint.split(/\s+/u);
    for (const key of ["?", "/", "!", "@", "#", "Ctrl+M", "Ctrl+Shift+S"]) assert.ok(keys.includes(key), `${locale}: ${key} in ${hint}`);
  }
});

test("both advertised shortcuts use Control on macOS and Windows", () => {
  for (const mac of [true, false]) {
    assert.equal(resolveCommandKey({ key: "m", ctrlKey: true }, false, "prompt", mac).command, "insertModel");
    assert.equal(resolveCommandKey({ key: "S", ctrlKey: true, shiftKey: true }, false, "prompt", mac).command, "snippets");
  }
});
