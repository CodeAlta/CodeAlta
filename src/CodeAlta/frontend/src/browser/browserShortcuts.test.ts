import assert from "node:assert/strict";
import test from "node:test";
import { commandGestures, resolveCommandKey } from "../commandRegistry";
import { chordOfGesture, keyOfChord, setBrowserShortcuts, shortcutChords } from "./browserShortcuts";

test("a gesture of CodeAlta is the chord NeoAstra writes, when it is a chord", () => {
  assert.equal(chordOfGesture("ctrl+p"), "Ctrl+P");
  assert.equal(chordOfGesture("ctrl+shift+f"), "Ctrl+Shift+F");
  assert.equal(chordOfGesture("cmd+shift+f"), "Shift+Meta+F", "the Command key is Meta, after Shift");
  assert.equal(chordOfGesture("ctrl+alt+arrowleft"), "Ctrl+Alt+Left");
  assert.equal(chordOfGesture("ctrl+pagedown"), "Ctrl+PageDown");
  assert.equal(chordOfGesture("ctrl+`"), "Ctrl+Backquote");
  assert.equal(chordOfGesture("ctrl+-"), "Ctrl+Minus");
  assert.equal(chordOfGesture("ctrl+="), "Ctrl+Equal");
  assert.equal(chordOfGesture("ctrl++"), "Ctrl+Shift+Equal", "+ is typed with Shift and =");
  assert.equal(chordOfGesture("f1"), "F1", "a function key is a chord alone");
  assert.equal(chordOfGesture("shift+f3"), "Shift+F3");
  // Typing is no chord: the page of the browser keeps it.
  assert.equal(chordOfGesture("?"), null);
  assert.equal(chordOfGesture("a"), null);
  assert.equal(chordOfGesture("shift+a"), null);
});

test("the browser takes the chords of the window once, but the finds of its page", () => {
  assert.deepEqual(shortcutChords(["ctrl+p", "ctrl+p", "ctrl+f", "cmd+f", "f3", "shift+f3", "ctrl+g", "?"]), ["Ctrl+G", "Ctrl+P"]);
  // The key that opens the changes of a session is the previous match of a page: no gesture of the window takes it from one.
  assert.equal(shortcutChords(commandGestures(false)).includes("Ctrl+Shift+G"), false);
  assert.equal(shortcutChords(commandGestures(true)).includes("Ctrl+Shift+G"), false);
  assert.ok(shortcutChords(commandGestures(false)).includes("Ctrl+Shift+B"), "the other keys of a session are taken");
});

test("a chord taken is pressed again as the key of the gesture", () => {
  assert.deepEqual(keyOfChord("Ctrl+P"), { key: "p", ctrlKey: true, altKey: false, shiftKey: false, metaKey: false });
  assert.deepEqual(keyOfChord("Ctrl+Shift+Equal"), { key: "+", ctrlKey: true, altKey: false, shiftKey: true, metaKey: false });
  assert.equal(keyOfChord("Ctrl+Alt+Left")?.key, "ArrowLeft");
  assert.equal(keyOfChord("F1")?.key, "F1");
  assert.equal(keyOfChord("Ctrl+Nothing"), null);
});

test("every shortcut of a command that is a chord comes back as that command", () => {
  for (const mac of [false, true]) {
    for (const gesture of commandGestures(mac)) {
      const chord = chordOfGesture(gesture);
      if (!chord) continue;
      const key = keyOfChord(chord);
      assert.ok(key, `${gesture} -> ${chord} is pressed again`);
      const resolved = resolveCommandKey({ key: key.key!, ctrlKey: key.ctrlKey, altKey: key.altKey, shiftKey: key.shiftKey, metaKey: key.metaKey }, false, "none", mac);
      assert.ok(resolved.handled, `${gesture} -> ${chord} -> ${JSON.stringify(key)} is taken by the window (mac: ${mac})`);
    }
  }
});

test("the browser leaves the keys of a text field to its page", () => {
  for (const mac of [false, true]) {
    const chords = shortcutChords(commandGestures(mac));
    for (const kept of ["Alt+Up", "Alt+Down", "Alt+Left", "Alt+Right", "F2"]) assert.ok(!chords.includes(kept), `${kept} moves in a text field (mac: ${mac})`);
    assert.ok(chords.includes(mac ? "Shift+Meta+F" : "Ctrl+Shift+F"), "a key of a command that applies in a text field too");
  }
});

test("the shortcuts are given to the host until the window stops, and again when it did not answer", async () => {
  const calls: string[][] = [];
  let attempt = 0;
  // Where the next attempt waits; a holder, so that the closures below can set it.
  const pending: { again: (() => void) | null } = { again: null };
  const api = {
    shortcuts: async (request: { expectedEpoch: string; chords: string[] }) => {
      calls.push(request.chords);
      attempt++;
      if (attempt === 1) throw new Error("gone");
      return { status: "ok" };
    },
  };
  const stop = setBrowserShortcuts(api, "epoch", ["Ctrl+P"], { set: run => { pending.again = run; return 1; }, clear: () => { pending.again = null; } });
  await new Promise(resolve => setTimeout(resolve, 0));
  assert.ok(pending.again, "a host that did not answer is told again later");
  const again = pending.again;
  pending.again = null;
  again();
  await new Promise(resolve => setTimeout(resolve, 0));
  assert.equal(pending.again, null, "told once it answered");
  stop();
  await new Promise(resolve => setTimeout(resolve, 0));
  assert.deepEqual(calls, [["Ctrl+P"], ["Ctrl+P"], []], "stopped, the window takes its shortcuts back");
});

test("a stale epoch or permanent refusal does not retry shortcuts", async () => {
  for (const status of ["stale_epoch", "unavailable", "invalid"]) {
    let scheduled = false;
    const stop = setBrowserShortcuts(
      { shortcuts: async () => ({ status }) },
      "epoch",
      ["Ctrl+P"],
      { set: () => { scheduled = true; return 1; }, clear: () => { } },
    );
    await new Promise(resolve => setTimeout(resolve, 0));
    assert.equal(scheduled, false, `${status} must not schedule retries`);
    stop();
  }
});

