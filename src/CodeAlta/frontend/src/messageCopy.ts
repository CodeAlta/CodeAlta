import { wholeMessageBody, type TimelineItem } from "./timeline";
import { messageReadFailure, type MessageReader, type MessageReadFailure, type WholeMessage } from "./wholeMessage";
import { parseWorkflowResult } from "./workflows/scriptResult";
import type { MessageKey } from "./localization";

export type MessageCopyFailure = MessageReadFailure | "clipboard_unavailable" | "clipboard_denied" | "clipboard_security" | "clipboard_failed";
export type MessageCopyOutcome = "copied" | MessageCopyFailure;

class MessageCopyError extends Error {
  readonly reason: MessageReadFailure;
  constructor(reason: MessageReadFailure) { super(reason); this.reason = reason; }
}

function wholeCopy(item: TimelineItem, text: string): string {
  // Match the row's copy projection: keep presented Markdown as well as a workflow result.
  const workflow = item.workflowResult ? parseWorkflowResult(text) : null;
  return workflow ? [workflow.presented, workflow.result ?? workflow.notes].filter(Boolean).join("\n\n") : wholeMessageBody(item, text);
}

/** Starts the clipboard write in the click, passing a promise when a message must be fetched. Never copies a prefix. */
export async function copyTimelineMessage(item: TimelineItem, read: MessageReader | null, loaded: WholeMessage | null,
  signal: AbortSignal, write: (text: string | Promise<string>) => Promise<void>): Promise<MessageCopyOutcome> {
  try {
    if (signal.aborted) return "aborted";
    let text: string | Promise<string> = item.copyMarkdown ?? "";
    if (item.textShortened) {
      if (loaded?.status === "ok" && loaded.complete) text = wholeCopy(item, loaded.text);
      else {
        if (!read || !/^\d+$/u.test(item.key)) return "unavailable";
        const reader = read;
        text = (async () => {
          try {
            const result = await reader(item.key, signal, "copy");
            if (signal.aborted) throw new MessageCopyError("aborted");
            if (result.status !== "ok") throw new MessageCopyError(messageReadFailure(result.reason ?? "read_failed"));
            if (!result.complete) throw new MessageCopyError("too_large");
            return wholeCopy(item, result.text);
          } catch (error) {
            throw error instanceof MessageCopyError ? error : new MessageCopyError(signal.aborted ? "aborted" : "read_failed");
          }
        })();
        // A clipboard implementation can refuse synchronously, before it observes the promised text.
        void text.catch(() => {});
      }
    }
    await write(text);
    return signal.aborted ? "aborted" : "copied";
  } catch (error) {
    if (signal.aborted) return "aborted";
    if (error instanceof MessageCopyError) return error.reason;
    // Error messages/stacks can contain copied text or paths. Return only these known diagnostic codes.
    const name = error instanceof Error ? error.name : "";
    return name === "ClipboardUnavailableError" ? "clipboard_unavailable"
      : name === "NotAllowedError" ? "clipboard_denied" : name === "SecurityError" ? "clipboard_security" : "clipboard_failed";
  }
}

/** Actionable feedback shared by the title, visible alert and accessible label. */
export function messageCopyProblem(reason: MessageCopyFailure): MessageKey {
  switch (reason) {
    case "clipboard_unavailable": return "Clipboard unavailable. Focus the CodeAlta window and try Copy again.";
    case "clipboard_denied": case "clipboard_security": return "Clipboard access was denied. Focus the CodeAlta window, allow clipboard access if asked, and try again.";
    case "clipboard_failed": return "The clipboard could not be written. Try Copy again.";
    case "too_large": return "The whole message is too large to copy here. Ask the agent to save it to a file.";
    default: return "The whole message could not be loaded. Reopen the session and try Copy again.";
  }
}
