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
  editEquation() {
    handle?.editEquation();
  },
  equationDialog() {
    const dialog = document.querySelector<HTMLDialogElement>("dialog.equation-editor-dialog");
    if (!dialog?.open) return null;
    const field = dialog.querySelector<HTMLElement & { value?: string }>("math-field");
    const source = dialog.querySelector<HTMLTextAreaElement>(".equation-editor-source textarea");
    const actions = Array.from(dialog.querySelectorAll<HTMLButtonElement>(".equation-editor-actions button"));
    const displayChecked = dialog.querySelector<HTMLButtonElement>('.equation-editor-actions [role="radio"][aria-checked="true"]')?.textContent?.trim() ?? null;
    return {
      open: dialog.open,
      title: dialog.querySelector("#equation-editor-title")?.textContent ?? "",
      field: field?.value ?? null,
      source: source?.value ?? null,
      mode: displayChecked,
      action: actions.at(-1)?.textContent?.trim() ?? null,
    };
  },
  writeEquation(tex: string) {
    const field = document.querySelector<HTMLElement & { value?: string }>("dialog.equation-editor-dialog math-field");
    if (!field) return;
    field.value = tex;
    field.dispatchEvent(new Event("input", { bubbles: true }));
  },
  setEquationMode(mode: "Inline" | "Display") {
    const buttons = Array.from(document.querySelectorAll<HTMLButtonElement>("dialog.equation-editor-dialog .equation-editor-actions button"));
    buttons.find(btn => btn.textContent?.trim() === mode)?.click();
  },
  submitEquation() {
    Array.from(document.querySelectorAll<HTMLButtonElement>("dialog.equation-editor-dialog .equation-editor-actions button")).at(-1)?.click();
  },
  clear() {
    flushSync(() => root.render(null));
  },
};

Object.assign(window, { markdownEditorFixture: fixture });
