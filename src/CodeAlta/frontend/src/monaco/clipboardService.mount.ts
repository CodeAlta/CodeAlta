import "monaco-editor/languages/definitions/markdown/register.js";
import { monaco } from "./monacoEnvironment";

// The page of clipboardService.browser.test.ts: a real editor in which something can be copied with Monaco's own code.
// Ctrl+C would not do: the browser copies the selection itself, without the clipboard service. A diff has a command that
// uses it: between the two texts below, "removed line" is gone. Monaco shows it in red, with a mark (the light bulb) beside
// it under the pointer, whose menu has "Copy deleted line". The test clicks there.
const host = document.getElementById("root")!;
host.style.cssText = "width: 800px; height: 200px;";
const diff = monaco.editor.createDiffEditor(host, { renderSideBySide: false, automaticLayout: false, readOnly: true, minimap: { enabled: false } });
diff.setModel({ original: monaco.editor.createModel("kept\nremoved line\nlast", "markdown"), modified: monaco.editor.createModel("kept\nlast", "markdown") });

// The diff is computed after the editor is made: its mark in the page says that the test can start.
Object.assign(window, { clipboardFixture: { ready: () => !!document.querySelector(".lightbulb-glyph") } });
