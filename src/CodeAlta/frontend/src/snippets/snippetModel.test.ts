import assert from "node:assert/strict";
import test from "node:test";
import type { SnippetItem } from "#neoastra";
import {
  deriveSnippetTitle,
  findEffectiveSnippet,
  matchSnippetGesture,
  parseSnippetDigit,
  rankSnippets,
  shortcutSlotStatus,
  snippetBodyPreview,
  snippetInsertionText,
} from "./snippetModel";

const snippet = (overrides: Partial<SnippetItem> & { id: string; scope: string; title: string; body: string }): SnippetItem => ({
  spaceId: null,
  inherited: false,
  shortcut: null,
  effectiveShortcut: null,
  overriddenByScope: null,
  revision: "1:10",
  file: `/tmp/${overrides.id}.md`,
  updated: "2026-12-19T10:00:00Z",
  ...overrides,
});

test("parseSnippetDigit handles AZERTY / physical Digit and Numpad codes before key fallback", () => {
  // French AZERTY: Digit1 produces key "&", Digit3 produces key '"'.
  assert.equal(parseSnippetDigit("Digit1", "&"), 1);
  assert.equal(parseSnippetDigit("Digit3", '"'), 3);
  assert.equal(parseSnippetDigit("Numpad9", "9"), 9);
  assert.equal(parseSnippetDigit("Digit0", "0"), null);
  assert.equal(parseSnippetDigit(undefined, "5"), 5);
  assert.equal(parseSnippetDigit("KeyS", "s"), null);
});

test("matchSnippetGesture matches Ctrl+1..9 recall, Ctrl+Shift+1..9 quick-create, and guards AltGr, repeat, and IME", () => {
  assert.deepEqual(matchSnippetGesture({ key: "&", code: "Digit1", ctrlKey: true }), { kind: "recall", slot: 1 });
  assert.deepEqual(matchSnippetGesture({ key: "2", code: "Digit2", ctrlKey: true, shiftKey: true }), { kind: "quickCreate", slot: 2 });
  // US QWERTY Ctrl+Alt+3 without AltGr works as quick-create.
  assert.deepEqual(matchSnippetGesture({ key: "3", code: "Digit3", ctrlKey: true, altKey: true, getModifierState: () => false }), { kind: "quickCreate", slot: 3 });
  // European AltGr+3 (typing `#` or `{`) must NEVER be intercepted.
  assert.equal(matchSnippetGesture({ key: "#", code: "Digit3", ctrlKey: true, altKey: true, getModifierState: mod => mod === "AltGraph" }), null);
  // Windows can expose AltGr as Ctrl+Alt alone. Leave printable symbols and dead keys to the layout.
  for (const key of ["#", "{", "Dead"]) {
    assert.equal(matchSnippetGesture({ key, code: "Digit3", ctrlKey: true, altKey: true, getModifierState: () => false }), null);
  }
  // Repeat, composing, metaKey, and defaultPrevented are ignored.
  assert.equal(matchSnippetGesture({ key: "1", code: "Digit1", ctrlKey: true, repeat: true }), null);
  assert.equal(matchSnippetGesture({ key: "1", code: "Digit1", ctrlKey: true, isComposing: true }), null);
  assert.equal(matchSnippetGesture({ key: "1", code: "Digit1", ctrlKey: true, keyCode: 229 }), null);
  assert.equal(matchSnippetGesture({ key: "1", code: "Digit1", ctrlKey: true, metaKey: true }), null);
  assert.equal(matchSnippetGesture({ key: "1", code: "Digit1", ctrlKey: true, defaultPrevented: true }), null);
});

test("deriveSnippetTitle uses first non-empty line, strips markdown prefixes, and caps at 60 chars", () => {
  assert.equal(deriveSnippetTitle("\n  ## Review   checklist\nSecond line"), "Review checklist");
  assert.equal(deriveSnippetTitle("   "), "Snippet");
  const long = "a".repeat(80);
  const derived = deriveSnippetTitle(long);
  assert.equal(derived.length, 60);
  assert.ok(derived.endsWith("…"));
  assert.equal(deriveSnippetTitle("a".repeat(58) + "💬b"), "a".repeat(58) + "…");
});

test("snippetInsertionText separates adjacent word characters while keeping punctuation/selections verbatim", () => {
  assert.equal(snippetInsertionText("a", "hello", false), " hello");
  assert.equal(snippetInsertionText(" ", "hello", false), "hello");
  assert.equal(snippetInsertionText("", "hello", false), "hello");
  assert.equal(snippetInsertionText("a", "hello", true), "hello");
  assert.equal(snippetInsertionText("a", ".test.ts", false), ".test.ts");
});

test("rankSnippets orders effective shortcuts first by slot, then matches title and body", () => {
  const items = [
    snippet({ id: "plain", scope: "global", title: "Alpha plain", body: "No shortcut" }),
    snippet({ id: "s2", scope: "project", title: "Zeta", body: "Second slot", shortcut: 2, effectiveShortcut: 2 }),
    snippet({ id: "g1", scope: "global", title: "Overridden 1", body: "Old slot", shortcut: 1, effectiveShortcut: null, overriddenByScope: "project" }),
    snippet({ id: "p1", scope: "project", title: "Winner 1", body: "First slot", shortcut: 1, effectiveShortcut: 1 }),
  ];

  assert.deepEqual(rankSnippets(items, "").map(item => item.id), ["p1", "s2", "g1", "plain"]);
  assert.equal(findEffectiveSnippet(items, 1)?.id, "p1");
  assert.equal(findEffectiveSnippet(items, 9), null);
  assert.deepEqual(rankSnippets(items, "ctrl+2").map(item => item.id), ["s2"]);
  assert.deepEqual(rankSnippets(items, "plain").map(item => item.id), ["plain"]);
  assert.equal(snippetBodyPreview("line 1\n  line 2", 40), "line 1 line 2");
});

test("shortcutSlotStatus detects same-scope collisions and higher-scope overrides", () => {
  const items = [
    snippet({ id: "g1", scope: "global", title: "Global 1", body: "g", shortcut: 1 }),
    snippet({ id: "p1", scope: "project", title: "Project 1", body: "p", shortcut: 1, effectiveShortcut: 1 }),
  ];

  const globalSlot1 = shortcutSlotStatus(items, "global", 1, null);
  assert.equal(globalSlot1.sameScopeHolder?.id, "g1");
  assert.equal(globalSlot1.higherScopeHolder?.id, "p1");

  // Editing g1 itself does not report g1 as its own same-scope conflict.
  const editingG1 = shortcutSlotStatus(items, "global", 1, "g1");
  assert.equal(editingG1.sameScopeHolder, null);
  assert.equal(editingG1.higherScopeHolder?.id, "p1");
  assert.equal(shortcutSlotStatus([{ ...items[1], inherited: true }], "project", 1, null).sameScopeHolder, null);
});
