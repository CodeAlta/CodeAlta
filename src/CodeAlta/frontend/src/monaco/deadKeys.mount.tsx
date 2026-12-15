// Test-owned page: the production prompt editor, as the composer shows it. Driven by deadKeys.browser.test.ts through
// `window.deadKeysFixture`.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { PromptEditor, type PromptInput } from "../PromptEditor";
import { monaco } from "./monacoEnvironment";

let input: PromptInput | null = null;
let shell: (on: boolean) => void;
function Fixture() {
  const [value, setValue] = useState("caf");
  const [inShell, setInShell] = useState(false);
  shell = setInShell;
  return <div className="prompt-surface"><PromptEditor ref={instance => { input = instance; }} value={value} onChange={setValue} label="Message" id="session-prompt" shell={inShell} /></div>;
}
createRoot(document.getElementById("root")!).render(<StrictMode><Fixture /></StrictMode>);

// The events WebKitGTK sends for a dead key, in its order, each call in a task of its own as there.
const area = () => document.querySelector<HTMLTextAreaElement>("#session-prompt textarea.inputarea")!;
const composition = (type: string, data: string) => area().dispatchEvent(new CompositionEvent(type, { data, bubbles: true }));
let waiting = "";
const write = (inputType: string, data: string) => {
  const init = { inputType, data, bubbles: true };
  area().dispatchEvent(new InputEvent("beforeinput", init));
  area().setRangeText(data, area().selectionStart - waiting.length, area().selectionEnd, "end");
  waiting = inputType === "insertCompositionText" ? data : "";
  area().dispatchEvent(new InputEvent("input", init));
};
const webKitDeadKey = {
  press: (sign: string) => { composition("compositionstart", ""); composition("compositionupdate", sign); write("insertCompositionText", sign); },
  update: (text: string) => { composition("compositionupdate", text); write("insertCompositionText", text); },
  end: () => { write("insertCompositionText", ""); composition("compositionend", ""); },
  cancel: (key: string) => area().dispatchEvent(new KeyboardEvent("keyup", { key, bubbles: true })),
  letter: (letter: string) => {
    area().dispatchEvent(new KeyboardEvent("keydown", { key: "Unidentified", bubbles: true }));
    write("insertFromComposition", letter);
    composition("compositionend", letter);
  },
};

const color = (element: Element) => getComputedStyle(element).backgroundColor;
Object.assign(window, { deadKeysFixture: {
  ready: () => !!document.querySelector("#session-prompt textarea.inputarea"),
  caretAtEnd: () => { input!.focus(); input!.setSelectionRange(input!.value.length, input!.value.length); },
  blur: () => area().dispatchEvent(new FocusEvent("blur")),
  switchModel: () => {
    const editor = monaco.editor.getEditors().find(editor => editor.getDomNode()?.contains(area()))!;
    const original = editor.getModel()!;
    webKitDeadKey.press("´");
    webKitDeadKey.end();
    editor.setModel(null);
    const result = { original: original.getValue(), flagged: editor.getContainerDomNode().hasAttribute("data-dead-key") };
    editor.setModel(original);
    return result;
  },
  nestedInputComposes: () => {
    const surface = document.querySelector("#session-prompt .prompt-editor-surface")!;
    const box = surface.appendChild(document.createElement("textarea"));
    let ended = false;
    box.addEventListener("compositionend", () => { ended = true; });
    box.dispatchEvent(new CompositionEvent("compositionstart", { data: "", bubbles: true }));
    box.dispatchEvent(new CompositionEvent("compositionupdate", { data: "'", bubbles: true }));
    const flagged = surface.hasAttribute("data-dead-key");
    box.dispatchEvent(new CompositionEvent("compositionend", { data: "", bubbles: true }));
    box.remove();
    return { flagged, ended };
  },
  shell: (on: boolean) => shell(on),
  webKitDeadKey,
  state: () => {
    const editor = document.querySelector("#session-prompt .monaco-editor")!, area = editor.querySelector("textarea.inputarea")!;
    return { value: input!.value, line: editor.querySelector(".view-line")!.textContent,
      area: area.classList.contains("ime-input") && getComputedStyle(area).opacity !== "0",
      caret: getComputedStyle(editor.querySelector(".cursors-layer > .cursor")!).visibility === "visible",
      deadKey: editor.parentElement!.hasAttribute("data-dead-key") };
  },
  backgrounds: () => ({ area: color(document.querySelector("#session-prompt textarea.inputarea")!), prompt: color(document.querySelector("#session-prompt")!) }),
} });
