import type { SessionPromptImage } from "#neoastra";
import type { PromptInput } from "./PromptEditor";
import { imageLimits, isLinkAttachment, type createImageDrafts } from "./promptImages";

type Drafts = ReturnType<typeof createImageDrafts>;
type ReferenceInput = Pick<PromptInput, "value" | "isConnected" | "disabled" | "selectionStart" | "selectionEnd" | "replaceRange">;
const stem = (title: string) => title.lastIndexOf(".") > 0 ? title.slice(0, title.lastIndexOf(".")).trimEnd() : title;

const separator = /^[\s.,:;!?)}\]]/u;
const usedStems = (items: readonly SessionPromptImage[], except = -1) =>
  new Set(items.flatMap((item, index) => index === except || isLinkAttachment(item) ? [] : [stem(item.title).toLowerCase()]));

/** A Markdown code span, including for a file whose name itself contains backticks. */
function reference(title: string) {
  const name = stem(title), runs = name.match(/`+/g);
  if (!runs) return "`" + name + "`";
  const fence = "`".repeat(1 + Math.max(...runs.map(run => run.length)));
  return `${fence} ${name} ${fence}`;
}

function uniqueTitle(title: string, used: Set<string>) {
  const original = stem(title), extension = title.slice(original.length);
  const base = original === "image-1" ? "image" : original;
  for (let n = 2; used.has(stem(title).toLowerCase()); n++) {
    const suffix = `-${n}`;
    const ext = extension.slice(0, 79 - suffix.length);
    title = base.slice(0, 80 - suffix.length - ext.length).trimEnd() + suffix + ext;
  }
  used.add(stem(title).toLowerCase());
  return title;
}

/** Capture the selection before reading a batch of files; moving the caret during a read doesn't retarget it. */
export function attachmentTarget(input: ReferenceInput | null) {
  return input && !input.disabled ? { input, text: input.value, start: input.selectionStart, end: input.selectionEnd } : null;
}

export function appendReferencedFiles(owner: Drafts, key: string, original: readonly SessionPromptImage[], files: readonly SessionPromptImage[],
  target: ReturnType<typeof attachmentTarget>) {
  if (!target || !target.input.isConnected || target.input.disabled || target.input.value !== target.text) return false;
  const { input, text, start, end } = target;
  const used = usedStems(original);
  const added = files.map(file => ({ ...file, title: uniqueTitle(file.title, used) }));
  const left = text.slice(0, start), right = text.slice(end);
  let insertion = /[^\s([{]$/u.test(left) ? " " : "";
  const starts = added.map(file => {
    const offset = start + insertion.length;
    insertion += reference(file.title) + " ";
    return offset;
  });
  if (!right || separator.test(right)) insertion = insertion.trimEnd();
  if (left.length + insertion.length + right.length > imageLimits.text || !owner.replace(key, original, [...original, ...added])) return false;
  input.replaceRange(start, end, insertion);
  const marks = owner.references(key)!;
  added.forEach((file, i) => marks.remember(file.title, starts[i], reference(file.title), input.value));
  return true;
}

/** Rename or remove a chip and only its still-intact generated mention. No search/replace in the user's prose. */
export function editReferencedFile(owner: Drafts, key: string, original: readonly SessionPromptImage[], index: number,
  title: string | null, input: ReferenceInput | null) {
  const item = original[index], text = input?.value ?? "";
  let start = isLinkAttachment(item) ? undefined : owner.references(key)?.start(item.title, text);
  if (title !== null) title = uniqueTitle(title.trim(), usedStems(original, index));
  let end = (start ?? 0) + reference(item.title).length;
  const replacement = title === null ? "" : reference(title);
  if (start !== undefined && title === null) {
    if (text[start - 1] === " " && (end === text.length || separator.test(text.slice(end)))) start--;
    else if ((!start || /[\n([{]/u.test(text[start - 1])) && text[end] === " ") end++;
  }
  if (start !== undefined && (input?.disabled || text.length - (end - start) + replacement.length > imageLimits.text)) return false;
  if (!owner.replace(key, original, title === null ? original.filter((_, i) => i !== index)
    : original.map((value, i) => i === index ? { ...value, title } : value))) return false;
  if (input && start !== undefined) {
    if (text.slice(start, end) !== replacement) input.replaceRange(start, end, replacement);
    if (title !== null) owner.references(key)!.remember(title, start, replacement, input.value);
  }
  return true;
}
