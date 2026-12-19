/**
 * Shortcuts shown in the empty prompt, below the invitation to type or on their own in a narrow editor.
 * Keep each translation short enough for the two lines available at minimum height.
 */
export const promptKeysHint = "? help · / commands · ! shell · @ file · # reference · Ctrl+M model/agent · Ctrl+Shift+S snippets" as const;

/** Use the layout's M, falling back to the physical key for non-Latin letters, not punctuation or dead keys. */
export function isModelReferenceKey(event: Readonly<{ key: string; code?: string; ctrlKey?: boolean; shiftKey?: boolean;
  altKey?: boolean; metaKey?: boolean; isComposing?: boolean; keyCode?: number; defaultPrevented?: boolean }>) {
  return !!event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey && !event.defaultPrevented &&
    !event.isComposing && event.keyCode !== 229 && (event.key.toLowerCase() === "m" ||
      event.code === "KeyM" && /^\p{Letter}$/u.test(event.key) && !/\p{Script=Latin}/u.test(event.key));
}
