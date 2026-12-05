import { StrictMode, createElement, useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import { MarkdownImagesContext } from "../MarkdownContent";
import type { MarkdownImages } from "../markdownImages";
import { MarkdownEditor, type MarkdownEditorHandle } from "./MarkdownEditor";

// Valid 1x1 PNG data URL served by the mock MarkdownImagesContext for local workspace image paths.
const TINY_PNG = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2dIAAAAASUVORK5CYII=";
const mockImages: MarkdownImages = {
  peek: address => (address.startsWith("assets/") ? { url: TINY_PNG, path: `C:\\work\\${address.replaceAll("/", "\\")}` } : null),
  load: async address => (address.startsWith("assets/") ? { url: TINY_PNG, path: `C:\\work\\${address.replaceAll("/", "\\")}` } : null),
  reveal: () => undefined,
  platform: "win32",
};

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
  return createElement(MarkdownImagesContext.Provider, { value: mockImages },
    createElement(MarkdownEditor, {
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
    }),
  );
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
  revealLine(line: number) {
    handle?.revealLine(line);
  },
  clear() {
    flushSync(() => root.render(null));
  },
};

Object.assign(window, { markdownEditorFixture: fixture });
