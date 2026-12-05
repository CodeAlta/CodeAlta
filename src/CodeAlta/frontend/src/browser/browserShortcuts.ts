// The shortcuts of the window while its built-in browser holds the keyboard. The keys go to the native view of the
// browser and its page, never to this page: the host takes the key chords of the shortcuts of this window before the page
// of the browser gets them, gives the keyboard back to this page, and tells it the chord with a `browser-shortcut` notice
// of the shell, which is pressed here again.

/** The keys of NeoAstra's chords that are written differently in a gesture of CodeAlta, by the key of the gesture. */
const chordKeys: Readonly<Record<string, string>> = {
  ",": "Comma", ".": "Period", "-": "Minus", "=": "Equal", "/": "Slash", ";": "Semicolon", "'": "Quote", "[": "BracketLeft",
  "]": "BracketRight", "\\": "Backslash", "`": "Backquote", enter: "Enter", escape: "Escape", tab: "Tab", " ": "Space",
  space: "Space", backspace: "Backspace", delete: "Delete", insert: "Insert", home: "Home", end: "End", pageup: "PageUp",
  pagedown: "PageDown", arrowleft: "Left", arrowright: "Right", arrowup: "Up", arrowdown: "Down",
};
/** The keys of the KeyboardEvent a chord of NeoAstra presses here, by the key of the chord. */
const eventKeys: Readonly<Record<string, string>> = {
  Comma: ",", Period: ".", Minus: "-", Equal: "=", Slash: "/", Semicolon: ";", Quote: "'", BracketLeft: "[", BracketRight: "]",
  Backslash: "\\", Backquote: "`", Enter: "Enter", Escape: "Escape", Tab: "Tab", Space: " ", Backspace: "Backspace", Delete: "Delete",
  Insert: "Insert", Home: "Home", End: "End", PageUp: "PageUp", PageDown: "PageDown", Left: "ArrowLeft", Right: "ArrowRight",
  Up: "ArrowUp", Down: "ArrowDown",
};

/**
 * The finds of a page stay the page's: its own find bar, or its next and previous match. Ctrl+Shift+G is the previous
 * match of a page too; the changes it opens elsewhere are those of a session, which is not what a page of the browser shows.
 */
const keptByThePage: ReadonlySet<string> = new Set(["Ctrl+F", "Meta+F", "F3", "Shift+F3", "Ctrl+Shift+G"]);

/**
 * The chord of NeoAstra for a gesture of CodeAlta, written as `normalize` writes it (`ctrl+shift+f`, `cmd+,`, `f1`):
 * its modifiers Ctrl, Alt, Shift, Meta, then its key. Null for a gesture that is no chord (no Ctrl, Alt or Command, and
 * no function key), or whose key a chord cannot name.
 */
export function chordOfGesture(gesture: string): string | null {
  const parts = gesture.split("+");
  // A gesture of the "+" key ends with an empty part: "+" is typed as Shift and "=".
  const plus = gesture.endsWith("++") || gesture === "+";
  const key = plus ? "=" : parts.pop()!;
  const modifiers = new Set(plus ? gesture.slice(0, -1).split("+").filter(Boolean) : parts);
  const named = /^[a-z0-9]$/u.test(key) ? key.toUpperCase() : /^f([1-9]|1\d|2[0-4])$/u.test(key) ? key.toUpperCase() : chordKeys[key];
  if (!named) return null;
  const ctrl = modifiers.has("ctrl"), alt = modifiers.has("alt"), meta = modifiers.has("cmd"), shift = modifiers.has("shift") || plus;
  if (!ctrl && !alt && !meta && !/^F\d/u.test(named)) return null;
  return `${ctrl ? "Ctrl+" : ""}${alt ? "Alt+" : ""}${shift ? "Shift+" : ""}${meta ? "Meta+" : ""}${named}`;
}

/** The chords the browser takes for the gestures of this window: every gesture that is a chord, but the finds of a page. */
export function shortcutChords(gestures: Iterable<string>): string[] {
  const chords = new Set<string>();
  for (const gesture of gestures) {
    const chord = chordOfGesture(gesture);
    if (chord && !keptByThePage.has(chord)) chords.add(chord);
  }
  return [...chords].sort();
}

/** The key press of this page for a chord of NeoAstra, or null for one it cannot press. */
export function keyOfChord(chord: string): KeyboardEventInit | null {
  const parts = chord.split("+");
  const name = parts.pop() ?? "";
  const modifiers = new Set(parts);
  const shift = modifiers.has("Shift");
  // Shift and "=" type "+", as a gesture names it.
  const key = name === "Equal" && shift ? "+" : /^[A-Z]$/u.test(name) ? name.toLowerCase() : /^[0-9]$|^F\d{1,2}$/u.test(name) ? name : eventKeys[name];
  if (!key) return null;
  return { key, ctrlKey: modifiers.has("Ctrl"), altKey: modifiers.has("Alt"), shiftKey: shift, metaKey: modifiers.has("Meta") };
}

/** What the host gives to set the shortcuts its browser takes. */
export type BrowserShortcutsApi = Readonly<{
  shortcuts(request: { expectedEpoch: string; chords: string[] }): Promise<{ status: string }>;
}>;

/**
 * Gives the host of an epoch the chords of this window, which its browser takes from its page, and takes them back when
 * the returned function is called. A host that does not answer is told again after a while.
 */
export function setBrowserShortcuts(api: BrowserShortcutsApi, hostEpoch: string, chords: string[],
  timers: Readonly<{ set: (run: () => void, milliseconds: number) => unknown; clear: (timer: unknown) => void }> = {
    set: (run, milliseconds) => setTimeout(run, milliseconds), clear: timer => clearTimeout(timer as number) }): () => void {
  let stopped = false;
  let timer: unknown = null;
  const tell = () => api.shortcuts({ expectedEpoch: hostEpoch, chords }).then(
    reply => { if (reply.status !== "ok" && reply.status !== "stale_epoch" && reply.status !== "unavailable" && reply.status !== "invalid" && !stopped) timer = timers.set(tell, 5_000); },
    () => { if (!stopped) timer = timers.set(tell, 5_000); });
  void tell();
  return () => {
    stopped = true;
    timers.clear(timer);
    void api.shortcuts({ expectedEpoch: hostEpoch, chords: [] }).catch(() => undefined);
  };
}

