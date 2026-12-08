import type { ApprovalAutomation, ApprovalMark, ApprovalRequest, Live } from "./contract";

// What sessions ask permission for, without the DOM: what the list says of them, and what a card says of a request.

/** Whether a session waits for the user to allow or deny a request; a request waits while its turn runs. */
export const approvalWaiting = (live: Live | null | undefined): boolean => !!live?.approving;

/** What tells the page to read the requests of a session again: the first one, or their number, changed. */
export const approvalMarkKey = (mark: ApprovalMark | null | undefined): string => mark ? `${mark.id}\n${mark.count}` : "";

/** The question of a card. */
export function approvalQuestion(request: ApprovalRequest): string {
  return request.kind === "commandExecution" ? "Allow this command?"
    : request.kind === "skill" ? "Load this skill?"
    : request.kind === "sessionDeletion" ? (request.count === 1 ? "Delete this archived session?" : `Delete ${request.count ?? "these"} archived sessions?`)
    : "Allow file changes under this folder?";
}

/** What a request is about, as the card shows it first, in a fixed-width face. */
export function approvalSubject(request: ApprovalRequest): string {
  if (request.kind === "commandExecution") return request.command ?? "";
  if (request.kind === "skill") return request.skill ? `${request.skill.name} (${request.skill.server})` : "";
  if (request.kind === "sessionDeletion") return request.detail ?? "";
  return request.grantRoot ?? "";
}

/** Whether a request to delete sessions came without them (a machine that does not say them): the phone then cannot allow it. */
export const approvalIsBlind = (request: ApprovalRequest): boolean => request.kind === "sessionDeletion" && !request.detail?.trim();

/** What tells a card to draw itself again, so that what the user reads does not move while nothing changed. */
export const approvalKey = (request: ApprovalRequest, hasMore: boolean, sending: boolean, armed: boolean, note: string, takeOver = ""): string =>
  JSON.stringify([request.id, request.kind, request.count, approvalSubject(request), request.workingDirectory, request.reason, request.shortened, request.outsideSandbox, hasMore, sending, armed, note, takeOver]);

/** What a card says of the run of an automation that waits for the person, who can take it over; null when none waits. */
export function approvalTakeOver(automation: ApprovalAutomation | null | undefined): string | null {
  if (!automation?.waiting || !automation.runId) return null;
  return `${automation.name ?? "An automation"} waits for you. Take its run over and nothing stops it while you decide.`;
}
