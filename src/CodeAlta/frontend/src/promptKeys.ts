/**
 * The second line of the placeholder of an empty prompt: the keys the prompt gives a meaning of its own, `?`, `/` and `!` in
 * an empty prompt, `@` and `#` at the start of a word, and `Ctrl+M` for models and agent prompts. A message to translate,
 * kept short enough for one line of the two the editor shows at its least height.
 */
export const promptKeysHint = "? for help, / for commands, ! for a shell command, @ for a project file, # for an issue, task, plan or session, Ctrl+M for a model or agent prompt." as const;

/** Use the layout's M, falling back to the physical key for non-Latin letters, not punctuation or dead keys. */
export function isModelReferenceKey(event: Readonly<{ key: string; code?: string; ctrlKey?: boolean; shiftKey?: boolean;
  altKey?: boolean; metaKey?: boolean; isComposing?: boolean; keyCode?: number; defaultPrevented?: boolean }>) {
  return !!event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey && !event.defaultPrevented &&
    !event.isComposing && event.keyCode !== 229 && (event.key.toLowerCase() === "m" ||
      event.code === "KeyM" && /^\p{Letter}$/u.test(event.key) && !/\p{Script=Latin}/u.test(event.key));
}
