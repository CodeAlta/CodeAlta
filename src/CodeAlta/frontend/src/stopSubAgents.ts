import type { SessionStopSubAgentsRequest, SessionStopSubAgentsResponse } from "#neoastra";
import type { MessageKey } from "./localization";

type StopSubAgentsInvoke = (
  request: SessionStopSubAgentsRequest,
  options: { timeoutMilliseconds: number },
) => Promise<SessionStopSubAgentsResponse>;

/** Result of requesting that the host stop all active sub-agents of a session. */
export type StopSubAgentsResult =
  | Readonly<{ kind: "stopped"; stoppedCount: number; clearedQueuedPrompts: number; includeRoot: boolean }>
  | Readonly<{ kind: "error"; code: string }>;

/**
 * Stops all active sub-agents (children, grandchildren, and deeper descendants) of a session on the host,
 * optionally including the parent session itself.
 */
export async function stopSessionSubAgents(
  invoke: StopSubAgentsInvoke,
  epoch: string | null | undefined,
  sessionId: string,
  includeRoot = false,
): Promise<StopSubAgentsResult> {
  if (!epoch) return { kind: "error", code: "unconfigured" };
  try {
    const reply = await invoke({ expectedEpoch: epoch, sessionId, includeRoot }, { timeoutMilliseconds: 60_000 });
    if (!reply || reply.epoch !== epoch || reply.sessionId !== sessionId)
      return { kind: "error", code: reply?.status && reply.status !== "ok" ? reply.status : "failed" };
    if (reply.status !== "ok") return { kind: "error", code: reply.status };
    return { kind: "stopped", stoppedCount: reply.stoppedCount, clearedQueuedPrompts: reply.clearedQueuedPrompts, includeRoot };
  } catch {
    return { kind: "error", code: "failed" };
  }
}

/** Maps a stop-sub-agents error status code to a concise localized message key. */
export function stopSubAgentsFailureMessage(code: string): MessageKey {
  switch (code) {
    case "stale_epoch": return "The host changed. Reload before stopping sub-agents.";
    case "unavailable": return "Sub-agents of this session cannot be stopped from here.";
    default: return "Sub-agents could not be stopped.";
  }
}

/** Builds a concise localized toast message for a completed stop-sub-agents operation. */
export function stopSubAgentsSuccessNotice(
  result: Extract<StopSubAgentsResult, { kind: "stopped" }>,
): Readonly<{ key: MessageKey; parameters?: Record<string, number>; tone: "success" | "info" }> {
  if (result.stoppedCount === 0) return { key: "No active sub-agents to stop.", tone: "info" };
  if (result.includeRoot) {
    const children = Math.max(0, result.stoppedCount - 1);
    if (children === 0) return { key: "Stopped this session.", tone: "success" };
    if (children === 1) return { key: "Stopped this session and 1 sub-agent.", tone: "success" };
    return { key: "Stopped this session and {count} sub-agents.", parameters: { count: children }, tone: "success" };
  }
  if (result.stoppedCount === 1) return { key: "Stopped 1 sub-agent.", tone: "success" };
  return { key: "Stopped {count} sub-agents.", parameters: { count: result.stoppedCount }, tone: "success" };
}
