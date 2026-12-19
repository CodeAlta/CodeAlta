/**
 * Shortcuts shown in the empty prompt, below the invitation to type or on their own in a narrow editor.
 * Keep each translation short enough for the two lines available at minimum height.
 */
export const promptKeysHint = "? help · / commands · ! shell · @ file · # reference · Ctrl+M model/agent · Ctrl+Shift+S snippets" as const;

/**
 * The hint as a narrow editor wraps it: a line breaks only after a separator, so that a key stays with its word and no
 * line starts with a separator.
 */
export function wrappingPromptKeysHint(hint: string): string { return hint.replace(/(?<!·) /gu, "\u00a0"); }

/** Use the layout's M, falling back to the physical key for non-Latin letters, not punctuation or dead keys. */
export function isModelReferenceKey(event: Readonly<{ key: string; code?: string; ctrlKey?: boolean; shiftKey?: boolean;
  altKey?: boolean; metaKey?: boolean; isComposing?: boolean; keyCode?: number; defaultPrevented?: boolean }>) {
  return !!event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey && !event.defaultPrevented &&
    !event.isComposing && event.keyCode !== 229 && (event.key.toLowerCase() === "m" ||
      event.code === "KeyM" && /^\p{Letter}$/u.test(event.key) && !/\p{Script=Latin}/u.test(event.key));
}
