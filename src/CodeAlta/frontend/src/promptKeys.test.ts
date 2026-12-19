import assert from "node:assert/strict";
import test from "node:test";
import { resolveCommandKey } from "./commandRegistry";
import { locales, messages, translate } from "./localization";
import { promptKeysHint, wrappingPromptKeysHint } from "./promptKeys";

test("the hint of an empty prompt names its seven keys in every language", () => {
  assert.ok(promptKeysHint in messages);
  for (const locale of locales) {
    const hint = translate(locale, promptKeysHint);
    const keys = hint.split(/\s+/u);
    for (const key of ["?", "/", "!", "@", "#", "Ctrl+M", "Ctrl+Shift+S"]) assert.ok(keys.includes(key), `${locale}: ${key} in ${hint}`);
  }
});

test("the hint of a narrow prompt breaks only between its keys in every language", () => {
  for (const locale of locales) {
    const hint = translate(locale, promptKeysHint);
    const wrapped = wrappingPromptKeysHint(hint);
    assert.equal(wrapped.replaceAll("\u00a0", " "), hint, locale);
    // A line breaks at a plain space only: each piece is a key with its word, and all but the last end with the separator.
    const pieces = wrapped.split(" ");
    assert.equal(pieces.length, 7, `${locale}: ${wrapped}`);
    for (const piece of pieces.slice(0, -1)) assert.ok(piece.endsWith("\u00a0·"), `${locale}: ${piece}`);
    assert.ok(!pieces.at(-1)!.includes("·"), `${locale}: ${pieces.at(-1)}`);
  }
});

test("both advertised shortcuts use Control on macOS and Windows", () => {
  for (const mac of [true, false]) {
    assert.equal(resolveCommandKey({ key: "m", ctrlKey: true }, false, "prompt", mac).command, "insertModel");
    assert.equal(resolveCommandKey({ key: "S", ctrlKey: true, shiftKey: true }, false, "prompt", mac).command, "snippets");
  }
});
