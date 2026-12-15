// Pure state helpers for external codealta:// deep links: prompt banner notice, rejection messaging,
// and unknown-folder confirmation queue.
import type { DesktopShellDeepLinkConfirm, DesktopShellDeepLinkRejected, DesktopShellNewSession } from "#neoastra";
import type { MessageKey } from "../localization";

/** Threshold above which the external-link prompt banner displays the exact character count. */
export const longExternalPromptThreshold = 200;

/** Maximum sanitized prompt length accepted from a deep link (matches host DesktopDeepLink.MaxPromptLength). */
export const maxExternalPromptLength = 5000;

/** Notice state held per new-session draft scope while an external-link prompt is unsubmitted. */
export type ExternalPromptNotice = Readonly<{
  length: number;
  truncated: boolean;
  originalLength: number;
}>;

/** Creates an external-link prompt notice from an `open-new-session` payload, or null if none applies. */
export function externalPromptNoticeOf(payload: DesktopShellNewSession | null | undefined): ExternalPromptNotice | null {
  if (!payload?.externalLink || !payload.prompt || !payload.prompt.trim()) return null;
  return Object.freeze({
    length: payload.prompt.length,
    truncated: payload.promptTruncated === true,
    originalLength: payload.originalPromptLength ?? 0,
  });
}

/** Persist provenance before persisting a draft. Never store unmarked external text on a failed write. */
export function saveExternalNotice(scope: string, notice: ExternalPromptNotice | null): boolean {
  const key = "codealta.desktop.externalPrompt." + scope.slice("local-draft:".length);
  try {
    if (notice) localStorage.setItem(key, JSON.stringify(notice));
    else localStorage.removeItem(key);
    return true;
  } catch { return false; }
}

export function readExternalNotice(scope: string): ExternalPromptNotice | null {
  try {
    const value = localStorage.getItem("codealta.desktop.externalPrompt." + scope.slice("local-draft:".length));
    if (!value) return null;
    const notice = JSON.parse(value);
    return { length: Number(notice.length), truncated: notice.truncated === true, originalLength: Number(notice.originalLength) };
  } catch { return null; }
}

/** Whether the banner should display the character count alongside the warning text. */
export function showsCharacterCount(notice: ExternalPromptNotice): boolean {
  return notice.truncated || notice.length >= longExternalPromptThreshold;
}

/** Adds or replaces an external-link notice for a draft scope. */
export function setExternalPrompt(
  current: ReadonlyMap<string, ExternalPromptNotice>,
  scope: string,
  notice: ExternalPromptNotice | null,
): ReadonlyMap<string, ExternalPromptNotice> {
  if (!notice) return clearExternalPrompt(current, scope);
  const next = new Map(current);
  next.set(scope, notice);
  return next;
}

/** Removes the external-link notice for a draft scope (on send, clear, or dismiss). */
export function clearExternalPrompt(
  current: ReadonlyMap<string, ExternalPromptNotice>,
  scope: string,
): ReadonlyMap<string, ExternalPromptNotice> {
  if (!current.has(scope)) return current;
  const next = new Map(current);
  next.delete(scope);
  return next;
}

/** Enqueues a pending unknown-folder confirmation without duplicating an existing requestId. */
export function enqueueDeepLinkConfirm(
  queue: readonly DesktopShellDeepLinkConfirm[],
  item: DesktopShellDeepLinkConfirm,
): readonly DesktopShellDeepLinkConfirm[] {
  if (queue.length >= 8 || !item.requestId || queue.some(existing => existing.requestId === item.requestId)) return queue;
  return [...queue, item];
}

/** Removes a handled confirmation from the queue. */
export function dequeueDeepLinkConfirm(
  queue: readonly DesktopShellDeepLinkConfirm[],
  requestId: string,
): readonly DesktopShellDeepLinkConfirm[] {
  const next = queue.filter(item => item.requestId !== requestId);
  return next.length === queue.length ? queue : next;
}

/** Maps a `deep-link-rejected` reason code to a localized message key. */
export function deepLinkRejectionKey(rejected: DesktopShellDeepLinkRejected | null | undefined): MessageKey {
  switch (rejected?.reason) {
    case "disabled": return "External codealta:// links are turned off in Settings.";
    case "policy": return "External codealta:// links are disabled by your organization’s policy.";
    case "invalid_folder": return "The folder in the codealta:// link is not allowed or does not exist.";
    case "project_not_found": return "The project in the codealta:// link was not found.";
    case "repo_not_found": return "No project matching the repository in the codealta:// link was found.";
    case "space_not_found": return "The space in the codealta:// link was not found.";
    case "too_long": return "The codealta:// link is too long to open.";
    case "ambiguous_target": return "The codealta:// link specifies more than one target.";
    case "unsupported_action":
    case "unsupported_scheme":
    case "invalid_url": return "The codealta:// link is not valid.";
    default: return "Could not open the codealta:// link.";
  }
}
