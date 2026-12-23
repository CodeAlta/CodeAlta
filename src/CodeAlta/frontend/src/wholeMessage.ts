import { createContext } from "react";
import type { MessageTextRequest, MessageTextResponse } from "#neoastra";

export type MessageReadFailure = "unavailable" | "stale_epoch" | "invalid" | "capacity" | "closed"
  | "missing_session" | "missing_record" | "too_large" | "read_failed" | "invalid_response" | "aborted";

/**
 * The whole text of a message whose history row has only its start: the page gives each row a share of its size.
 * `complete` is false when the text is longer than what the window reads of it ({@link maximumWholeMessageCharacters}).
 */
export type WholeMessage = Readonly<{ status: "ok"; text: string; complete: boolean } | { status: "failed"; reason?: MessageReadFailure }>;

/** Reads the whole text of a message of the timeline by the journal offset of its row. */
export type MessageReader = (offset: string, signal: AbortSignal, purpose?: "display" | "copy") => Promise<WholeMessage>;

/** Reads the messages of the session a timeline shows; null where nothing reads them (a detached fixture). */
export const MessageReaderContext = createContext<MessageReader | null>(null);

/** The most characters of a message the window reads and renders: beyond it, the rest stays in the journal. */
export const maximumWholeMessageCharacters = 4 * 1024 * 1024;
/** Copy does not render the message. Bound its allocation separately, and refuse rather than copy a prefix. */
export const maximumCopiedMessageCharacters = 32 * 1024 * 1024;

/** Only protocol codes, never a host's error text, can reach copy feedback or the log. */
export function messageReadFailure(status: string): MessageReadFailure {
  switch (status) {
    case "unavailable": case "stale_epoch": case "invalid": case "capacity": case "closed":
    case "missing_session": case "missing_record": case "too_large": case "read_failed": case "invalid_response": case "aborted":
      return status;
    default: return "read_failed";
  }
}

/** Creates the reader of the messages of a session, over `toolCalls.readMessage`, which serves a text in parts. */
export function createMessageReader(read: (request: MessageTextRequest, options: { signal: AbortSignal }) => Promise<MessageTextResponse>,
  epoch: string, sessionId: string): MessageReader {
  return async (offset, signal, purpose = "display") => {
    const parts: string[] = [];
    let position = 0, length: number | undefined;
    try {
      for (;;) {
        if (signal.aborted) return { status: "failed", reason: "aborted" };
        const reply = await read({ expectedEpoch: epoch, sessionId, offset, position }, { signal });
        if (signal.aborted) return { status: "failed", reason: "aborted" };
        if (reply.status !== "ok") return { status: "failed", reason: messageReadFailure(reply.status) };
        const part = reply.text;
        if (!part || !Number.isSafeInteger(part.length) || part.length < 0 || typeof part.text !== "string"
          || typeof part.more !== "boolean" || length !== undefined && part.length !== length
          || position + part.text.length > part.length || part.more !== (position + part.text.length < part.length)
          || part.text.length === 0 && part.more) return { status: "failed", reason: "invalid_response" };
        length = part.length;
        if (purpose === "copy" && length > maximumCopiedMessageCharacters) return { status: "failed", reason: "too_large" };
        // Keep the host's character boundaries (a part never ends in half a surrogate pair).
        parts.push(part.text);
        position += part.text.length;
        if (position === length) return { status: "ok", text: parts.join(""), complete: true };
        if (purpose === "display" && position >= maximumWholeMessageCharacters) return { status: "ok", text: parts.join(""), complete: false };
      }
    } catch {
      return { status: "failed", reason: signal.aborted ? "aborted" : "read_failed" };
    }
  };
}
