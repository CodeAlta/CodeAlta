import { StrictMode, createElement, useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import { MarkdownEditor, type MarkdownEditorHandle } from "./MarkdownEditor";

document.documentElement.style.setProperty("--bp-palette-dark-gray-3", "#2f343c");

let latestValue = "";
let savedValue: string | null = null;
let saveCount = 0;
let renderSeq = 0;
let handle: MarkdownEditorHandle | null = null;
let setExternalMode: ((m: "edit" | "read") => void) | null = null;
let setExternalText: ((v: string) => void) | null = null;

function Harness({ initial }: { initial: string }) {
  const [text, setText] = useState(initial);
  const [mode, setMode] = useState<"edit" | "read">("edit");
  latestValue = text;
  setExternalMode = setMode;
  setExternalText = setText;
  return createElement(MarkdownEditor, {
    value: text,
    mode,
    onModeChange: setMode,
    onChange: next => {
      latestValue = next;
      setText(next);
    },
    onSave: val => {
      savedValue = val;
      saveCount++;
    },
    handleRef: ref => {
      handle = ref;
    },
    ariaLabel: "Test Markdown Editor",
  });
}

const root = createRoot(document.getElementById("root")!);
const fixture = {
  render(initial: string) {
    latestValue = initial;
    savedValue = null;
    saveCount = 0;
    const key = ++renderSeq;
    flushSync(() => root.render(createElement(StrictMode, null, createElement(Harness, { key, initial }))));
  },
  getValue() {
    return handle?.getValue() ?? latestValue;
  },
  getSaved() {
    return { savedValue, saveCount };
  },
  setExternalValue(val: string) {
    latestValue = val;
    flushSync(() => setExternalText?.(val));
  },
  setMode(mode: "edit" | "read") {
    flushSync(() => setExternalMode?.(mode));
  },
  flush() {
    handle?.flush();
  },
  focus() {
    handle?.focus();
  },
  clear() {
    flushSync(() => root.render(null));
  },
};

Object.assign(window, { markdownEditorFixture: fixture });
