import type { SessionAdmission, SessionReceiptPage, SessionReceiptView, SessionRuntimeStateResponse, SessionSteerRequest, SessionWithdrawSteerRequest,
  SessionWithdrawSteerResult } from "#neoastra";
import type { createMutationCapability, SubmissionResult } from "./sessionOperations";
import { freezeImages, validImages, withLinkAttachments } from "./promptImages";
import { createOwnerChangeSignal } from "./ownerChangeSignal";

type Capability = ReturnType<typeof createMutationCapability>;
type WaitOptions = { signal: AbortSignal; timeoutMilliseconds: number };
type Pending = { request: SessionSteerRequest; inFlight: boolean };

// Only explicitly refreshed runtime facts supply a target. No run is inferred from a send receipt or Display.
export function captureSteering(epoch: string, sessionId: string, observation: SessionRuntimeStateResponse | undefined,
  typed: string, key: string, attachments: SessionSteerRequest["images"] = null): SessionSteerRequest | null {
  if (attachments && !validImages(attachments)) return null;
  const { text, images } = withLinkAttachments(typed, attachments);
  const entry = observation?.entry;
  if (observation?.status !== "ok" || observation.hostEpoch !== epoch || observation.sessionId !== sessionId
    || !observation.runtimeInstanceId || observation.coordinatorTransitionInProgress !== false
    || !entry || entry.isRetiring || entry.isTerminated || !entry.activeRunId || !text.trim() || text.length > 32768) return null;
  return Object.freeze({ expectedEpoch: epoch, clientRequestId: key, sessionId, expectedRuntimeInstanceId: observation.runtimeInstanceId,
    expectedAttachmentGeneration: entry.attachmentGeneration, expectedRunId: entry.activeRunId, text, skills: true, ...(images?.length ? { images: freezeImages(images) } : {}) });
}

function matches(request: SessionSteerRequest, row: SessionReceiptView): boolean {
  return row.kind === "Steer" && row.clientRequestId === request.clientRequestId && row.sessionId === request.sessionId;
}

/** The steer was withdrawn, is no longer available to withdraw, or the host did not confirm either outcome. */
export type SteeringWithdrawal = "withdrawn" | "taken" | "failed";

type Withdraw = (request: SessionWithdrawSteerRequest, options: { timeoutMilliseconds: number }) => Promise<SessionWithdrawSteerResult>;
const noWithdrawal: Withdraw = async request => ({ status: "unavailable", epoch: request.expectedEpoch, sessionId: request.sessionId });

// App-owned, bounded uncertain requests and synchronous in-flight latches, surviving panel remount.
// There is no background reader or automatic retry. A live waiter keeps its latch until it settles.
export function createSteeringSubmissions(invoke: (request: SessionSteerRequest, options: WaitOptions) => Promise<SessionAdmission>,
  withdraw: Withdraw = noWithdrawal) {
  const pending = new Map<string, Pending>();
  const change = createOwnerChangeSignal();
  const sessionKey = (sessionId: string) => sessionId.toLowerCase();
  return {
    subscribe: change.subscribe, getSnapshot: change.getSnapshot,
    pending(sessionId: string): Readonly<Pending> | undefined {
      const value = pending.get(sessionKey(sessionId));
      return value ? Object.freeze({ ...value }) : undefined;
    },
    reconcile(sessionId: string, page: SessionReceiptPage, capability: Capability): boolean {
      capability.observe(page);
      const key = sessionKey(sessionId);
      const entry = pending.get(key);
      if (!entry || entry.inFlight || !capability.canSubmit(entry.request) || page.status !== "ok"
        || page.epoch !== entry.request.expectedEpoch || !page.rows.some(row => matches(entry.request, row))) return false;
      pending.delete(key);
      change.changed();
      return true;
    },
    async submit(request: SessionSteerRequest, signal: AbortSignal, capability: Capability, publish: (result: SubmissionResult) => void): Promise<void> {
      if (signal.aborted || !capability.canSubmit(request)) return;
      const key = sessionKey(request.sessionId);
      let entry = pending.get(key);
      // Explicit retry must use the retained immutable object, never fresh text or a fresh observation.
      if (entry && (entry.inFlight || entry.request !== request)) return;
      if (!entry) {
        if (pending.size >= 256) { publish({ status: "capacity", epoch: request.expectedEpoch, receipt: null }); return; }
        entry = { request: Object.isFrozen(request) ? request : Object.freeze({ ...request }), inFlight: false };
        pending.set(key, entry);
      }
      entry.inFlight = true; // Before invoking transport or yielding, not a React render-time guard.
      change.changed();
      const retained = entry;
      const captured = retained.request;
      let result: SubmissionResult = { status: "uncertain", epoch: captured.expectedEpoch, receipt: null };
      try {
        const admission = await invoke(captured, { signal, timeoutMilliseconds: 8_000 });
        // Even a late response invalidates the App-shared epoch authority; never publish to an old panel.
        capability.observe(admission);
        if (!signal.aborted && capability.canSubmit(captured) && admission.epoch === captured.expectedEpoch) {
          if ((admission.status === "accepted" || admission.status === "replay") && admission.receipt && matches(captured, admission.receipt)) {
            pending.delete(key);
            result = admission;
          } else if (["conflict", "expired", "busy", "capacity", "closed", "invalid_request"].includes(admission.status)) {
            pending.delete(key);
            result = admission;
          }
        } else if (!signal.aborted && !capability.canMutate()) result = admission;
      } catch {
        // Cancellation/timeout or transport failure is not non-admission; retain every target/text field.
      } finally {
        retained.inFlight = false;
        change.changed();
      }
      if (!signal.aborted) publish(result);
    },
    /**
     * Takes back a steering prompt the host accepted, by the key of its request, while the run has not given it to the
     * model. An unavailable host gives no answer about delivery; the caller can retry.
     */
    async withdraw(request: SessionSteerRequest, capability: Capability): Promise<SteeringWithdrawal> {
      if (!capability.canSubmit(request)) return "failed";
      try {
        const result = await withdraw({ expectedEpoch: request.expectedEpoch, sessionId: request.sessionId, clientRequestId: request.clientRequestId },
          { timeoutMilliseconds: 15_000 });
        if (!capability.observe(result) || result.epoch !== request.expectedEpoch || result.sessionId !== request.sessionId) return "failed";
        return result.status === "withdrawn" || result.status === "taken" ? result.status : "failed";
      } catch {
        return "failed";
      }
    },
  };
}
