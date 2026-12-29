import { useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore, type RefObject, type KeyboardEvent as ReactKeyboardEvent } from "react";
import { createPortal, flushSync } from "react-dom";
import { sessionAsks } from "#neoastra";
import { askActionUnconfirmed, askWireHandle, captureAskAction, type AskHandle, type AskPage, type AskQuestion, type createAskActions } from "./sessionAsks";
import type { createMutationCapability } from "./sessionOperations";
import { askInPlace, showAskDetails } from "./workspacePresentation";
import { useShellLanguage } from "./shellLanguage";
import type { MessageKey } from "./localization";
import { ObservationStatus } from "./ObservationStatus";
import { Button, Dialog, DialogBody, DialogFooter, SegmentedControl, TextArea } from "@blueprintjs/core";
import { MarkdownContent } from "./MarkdownContent";
import { AppIcon } from "./AppIcon";
import { showToast } from "./appToaster";
import { FileReview, type FileReviewHandle, type FileReviewPreserved } from "./FileReview";
import { questionAnswered, questionTabTitle, selectedChoices, submitStep, toggleChoice } from "./askReview";
import { modalDialogOpen } from "./modalDialogs";
import { ReviewVerdictPicker } from "./review/SubmitReviewForm";
import { createReviewDrafts } from "./review/reviewDrafts";
import { canSubmitReview, defaultVerdict, isPlanPath, threadCounts, type ReviewVerdict } from "./review/reviewThreads";
import { useReviewList, useReviewsHub } from "./review/useReviews";
import type { ReviewScope, ReviewTarget } from "./review/reviewsHub";
import { maximumReviewText } from "./review/ReviewThreadCard";

type Notice = "refresh" | "pending" | "empty" | "failed" | "invalid";
const notices = Object.freeze({
  invalid: "The answer is invalid or exceeds the 8,192-character aggregate limit.",
} satisfies Partial<Record<Notice, MessageKey>>);
const refusalReasons: Readonly<Partial<Record<string, MessageKey>>> = Object.freeze({
  busy: "the session is busy",
  capacity: "too many pending commands",
  closed: "the host is closing",
  conflict: "conflicting request",
  expired: "request expired",
});

/**
 * What an open ask takes over in its session: nothing, the prompt (questions), or the prompt and the timeline (a file to
 * review). "conversation" is a file review set aside: the timeline and the prompt are back, under a bar that holds the
 * review.
 */
export type AskMode = "none" | "questions" | "file" | "conversation";
type Props = { epoch: string; sessionId: string; actions: ReturnType<typeof createAskActions>; capability: ReturnType<typeof createMutationCapability>; refreshTrigger?: RefObject<(() => void) | null>; observing?: boolean;
  /** The session's project, whose folder holds the file an ask gives for review; null for a session without one. */
  projectId?: string | null;
  /** The folder of the plans of that project: the switch of a review names a file there a plan. */
  plansFolder?: string;
  /** No run of the session is active. An ask is presented once the run that asked has ended. */
  idle?: boolean;
  /** Where the questions go: the place of the prompt. Without it they are shown where this panel is. */
  formSlot?: HTMLElement | null;
  /** Where the file under review goes: the place of the timeline. */
  fileSlot?: HTMLElement | null;
  /** Opens the Git tab of a project on a checkout (null: the project folder), for a review of changes. */
  onOpenChanges?: ((projectId: string, checkout: string | null, kind: "changes" | "branch") => void) | null;
  onSideQuestion?: () => void;
  onMode?: (mode: AskMode) => void };
type Confirmation = "cancel" | "cancelUnsaved" | "submitUnsaved";
type Draft = { id: number; epoch: string; sessionId: string; source: string; handle: AskHandle;
  questions: readonly AskQuestion[]; text: Record<number, string>; choices: Record<number, number[]>; detached: boolean;
  /** What a review request asks to review, its verdict and its overall comment; no verdict yet is the default one. */
  review: ReviewAsked; verdict: ReviewVerdict | null; overall: string;
  /** The review was asked again after the user worked on it: no verdict is the default one, the user chooses it again. */
  verdictAgain: boolean };
type ReviewAsked = NonNullable<AskPage["head"]>["request"]["review"];
type RetainedAction = ReturnType<ReturnType<typeof createAskActions>["forSession"]>[number];
const maximumDrafts = 8;

// The parsed page is a bounded projection. Include every validated handle and question/option/freeform field,
// not only askId: the same ID can describe a changed question or a later response generation.
function draftSource(epoch: string, sessionId: string, head: NonNullable<AskPage["head"]>): string {
  return JSON.stringify([epoch, sessionId, askWireHandle(head.handle), head.request.review, head.request.questions]);
}

// Whether two handles identify the same pending ask regardless of response generation (which increments after not_admitted).
function sameAsk(first: AskHandle, second: AskHandle): boolean {
  return first.operationId === second.operationId && first.runtimeInstanceId === second.runtimeInstanceId
    && first.attachmentGeneration === second.attachmentGeneration && first.providerId === second.providerId
    && first.sessionId === second.sessionId && first.runId === second.runId && first.askId === second.askId;
}

function sameAskContent(draft: Draft, head: NonNullable<AskPage["head"]>): boolean {
  return sameAsk(draft.handle, head.handle)
    && JSON.stringify([draft.review, draft.questions]) === JSON.stringify([head.request.review, head.request.questions]);
}

// Whether two review requests ask for the same file or changes.
function sameReview(first: ReviewAsked, second: ReviewAsked): boolean {
  return !!first && !!second && first.kind === second.kind && first.path === second.path
    && first.projectId === second.projectId && first.checkout === second.checkout;
}

const reviewFileKeyOf = (epoch: string, sessionId: string, projectId: string | null, checkout: string | null, path: string) =>
  JSON.stringify([epoch, sessionId, projectId, checkout, path]);

type CachedFileReview = { epoch: string; sessionId: string; preserved: FileReviewPreserved };

const answeredDraft = (draft: Draft) => Object.values(draft.text).some(Boolean) || Object.values(draft.choices).some(chosen => chosen.length > 0);

// A draft whose ask is gone stays readable while it holds something written or chosen for a question; a verdict alone does not.
const setAside = (draft: Draft): Draft[] => draft.overall || answeredDraft(draft) ? [{ ...draft, detached: true }] : [];

/**
 * The asks of a session. A pending ask takes the place of the prompt with its questions, one per tab. A review
 * request adds its verdict (Approve, Request changes, Comment) and an overall comment to the form, with the
 * request's message; for a file (a plan) it also takes the place of the timeline with the file, where blocks and
 * lines are commented and the file edited, and for the changes it offers to open them in the Git tab. A switch of
 * the card of a file sets the review aside to read the conversation and write to the agent: it waits with what was
 * written. Submit sends the answers and the review as the next prompt of the session, once the session is idle.
 */
export function AskPanel({ epoch, sessionId, actions, capability, refreshTrigger, observing = true, projectId = null, plansFolder, idle = true, formSlot, fileSlot, onOpenChanges = null, onMode, onSideQuestion }: Props) {
  const { t } = useShellLanguage();
  const [pageState, setPage] = useState<{ epoch: string; sessionId: string; version: number; page: AskPage }>();
  const [readPending, setReadPending] = useState<{ epoch: string; sessionId: string; version: number } | null>(null);
  const [notice, setNotice] = useState<Notice>("refresh");
  const [revision, setRevision] = useState(0);
  const [, repaint] = useState(0);
  const [drafts, setDrafts] = useState<Draft[]>([]);
  const [questionSelection, setQuestionSelection] = useState<{ source: string; index: number } | null>(null);
  const [discard, setDiscard] = useState<number | null>(null);
  const [visited, setVisited] = useState<{ source: string; indexes: ReadonlySet<number> } | null>(null);
  const [presented, setPresented] = useState<string | null>(null);
  // The ask set aside for the conversation: the next one shows its file again.
  const [conversationOf, setConversationOf] = useState<string | null>(null);
  const [confirmation, setConfirmation] = useState<Confirmation | null>(null);
  const [saving, setSaving] = useState(false);
  const review = useRef<FileReviewHandle | null>(null);
  const form = useRef<HTMLDivElement>(null);
  const nextDraft = useRef(0);
  const readVersion = useRef(0);
  const sourceAuthority = useRef<string | null>(null);
  const fileReviewCache = useRef(new Map<string, CachedFileReview>());
  const projectIdRef = useRef(projectId);
  projectIdRef.current = projectId;
  const scope = JSON.stringify([epoch, sessionId]);
  const previousScope = useRef(scope);
  useEffect(() => {
    if (previousScope.current === scope) return;
    const old = previousScope.current;
    previousScope.current = scope;
    readVersion.current++;
    sourceAuthority.current = null;
    setQuestionSelection(null);
    setPage(undefined);
    setNotice("refresh");
    setDrafts(current => current.flatMap(d => JSON.stringify([d.epoch, d.sessionId]) === old ? setAside(d) : [d]));
  }, [scope]);
  const canMutate = useSyncExternalStore(capability.subscribe, capability.canMutate);
  useEffect(() => actions.subscribe(() => repaint(value => value + 1)), [actions]);
  useEffect(() => {
    if (!canMutate || !observing) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    const version = readVersion.current;
    setReadPending({ epoch, sessionId, version });
    // Read only; selection cancellation cannot reach any action or its app-owned original waiter.
    const original = sessionAsks.list({ expectedHostEpoch: epoch, sessionId }, { signal: controller.signal, timeoutMilliseconds: 8000 });
    const observer = original.then(value => {
      const next = actions.readPage(value, epoch, sessionId,
        () => !controller.signal.aborted && version === readVersion.current && scope === previousScope.current,
        () => { capability.observe({ status: "stale_epoch", epoch }); });
      if (!next) return;
      setReadPending(current => current?.epoch === epoch && current.sessionId === sessionId && current.version === version ? null : current);
      const source = next.head?.state === "pending" ? draftSource(epoch, sessionId, next.head) : null;
      if (sourceAuthority.current !== source) setQuestionSelection(null);
      sourceAuthority.current = source; // Fence old DOM handlers before the next page commits.
      if (!next.head || (next.head.state === "pending" && !next.head.immediate)) {
        const nextReview = next.head?.state === "pending" ? next.head.request.review : null;
        const keepKey = nextReview?.kind === "file" && nextReview.path
          ? reviewFileKeyOf(epoch, sessionId, nextReview.projectId ?? projectIdRef.current, nextReview.checkout, nextReview.path)
          : null;
        for (const [key, entry] of fileReviewCache.current) {
          if (entry.epoch === epoch && entry.sessionId === sessionId && key !== keepKey) fileReviewCache.current.delete(key);
        }
      }
      setDrafts(current => {
        const nextDrafts: Draft[] = [];
        for (const d of current) {
          if (d.detached || d.epoch !== epoch || d.sessionId !== sessionId || d.source === source) { nextDrafts.push(d); continue; }
          const asked = next.head;
          // While the current ask is submitting on the host, keep its draft attached until the outcome is known.
          if (asked?.state === "submitting" && sameAsk(d.handle, asked.handle)) { nextDrafts.push(d); continue; }
          // The host already admitted this ask: discard its draft immediately without flashing a recovery card.
          if (next.latest?.status === "admitted" && sameAsk(d.handle, next.latest.handle)) continue;
          // A question of a script goes before the ask that waits, which comes back after it.
          if (asked?.immediate) { nextDrafts.push(d); continue; }
          // The same ask returned pending with a rotated response generation (for example after not_admitted): keep the draft in place.
          if (source && asked && sameAskContent(d, asked)) {
            nextDrafts.push({ ...d, source, handle: asked.handle });
            continue;
          }
          if (!source || !asked || !(d.overall || d.verdict || d.verdictAgain) || !sameReview(d.review, asked.request.review)) {
            nextDrafts.push(...setAside(d));
            continue;
          }
          const detached = setAside({ ...d, overall: "" });
          // Never exceed maximumDrafts: if detaching question answers alongside a carried draft would grow past the cap,
          // retain the full previous draft (answers + overall comment) in its existing slot for recovery.
          if (detached.length > 0 && current.length >= maximumDrafts) {
            nextDrafts.push(...setAside(d));
            continue;
          }
          // The same review asked again keeps the overall comment. The verdict was of the version before: it is chosen
          // again, so that a default never approves in its place. The answers of its questions stay with it.
          const carried: Draft = { id: ++nextDraft.current, epoch, sessionId, source, handle: asked.handle, questions: asked.request.questions,
            text: {}, choices: {}, detached: false, review: asked.request.review, verdict: null, overall: d.overall, verdictAgain: true };
          nextDrafts.push(...detached, carried);
        }
        return nextDrafts;
      });
      setPage({ epoch, sessionId, version, page: next });
      setNotice(next.head ? "pending" : "empty");
    }).catch(() => { if (!controller.signal.aborted && version === readVersion.current && scope === previousScope.current) {
      setQuestionSelection(null);
      setReadPending(current => current?.epoch === epoch && current.sessionId === sessionId && current.version === version ? null : current);
      sourceAuthority.current = null;
      // Keep the last page/draft through a transient transport failure, but revoke action
      // authority until a successful read validates this exact head again.
      setNotice("failed");
    } }).finally(() => {
      if (!controller.signal.aborted) timer = setTimeout(() => setRevision(value => value + 1), 1000);
    });
    return () => { clearTimeout(timer); controller.abort(); void observer; };
  }, [epoch, sessionId, revision, actions, capability, scope, canMutate, observing]);
  const page = pageState?.epoch === epoch && pageState.sessionId === sessionId ? pageState.page : undefined;
  const head = page?.head;
  const source = head?.state === "pending" ? draftSource(epoch, sessionId, head) : null;
  const questionIndex = questionSelection?.source === source && head && questionSelection.index < head.request.questions.length
    ? questionSelection.index : 0;
  const active = drafts.find(d => !d.detached && d.epoch === epoch && d.sessionId === sessionId && d.source === source);
  const recovery = drafts.filter(d => d.detached && d.epoch === epoch && d.sessionId === sessionId);
  const atDraftLimit = !active && drafts.length >= maximumDrafts;
  const blocked = notice === "failed" || !capability.canMutate() || !head || head.state !== "pending" || actions.blocked(head.handle) || atDraftLimit;
  const reading = readPending?.epoch === epoch && readPending.sessionId === sessionId && readPending.version === readVersion.current;
  const pageUsable = pageState?.epoch === epoch && pageState.sessionId === sessionId && pageState.version === readVersion.current;
  const count = head?.request.questions.length ?? 0;
  const requested = head?.request.review ?? null;
  const file = requested?.kind === "file" && requested.path ? { path: requested.path } : null;
  // The review a request asks for, in the store: its comments are what the round sends.
  const hub = useReviewsHub();
  const reviewScope: ReviewScope | null = requested && (requested.projectId ?? projectId) ? { projectId: (requested.projectId ?? projectId)!, checkout: requested.checkout } : null;
  const reviewTarget: ReviewTarget | null = requested ? requested.kind === "file" ? requested.path ? { kind: "file", path: requested.path } : null : { kind: requested.kind } : null;
  const reviewed = useReviewList(hub, reviewScope, reviewTarget);
  const reviewCounts = threadCounts(reviewed.threads);
  const verdict: ReviewVerdict | null = active?.verdict ?? (active?.verdictAgain ? null : defaultVerdict(reviewCounts.draft + reviewCounts.open));
  // An ask is presented once the run that asked has ended, and stays until it is answered, cancelled or replaced.
  // Key presentation by ask identity (without responseGeneration) so a not_admitted rotation keeps the ask open while busy.
  const presentKey = head ? JSON.stringify([epoch, sessionId, head.handle.runtimeInstanceId, head.handle.attachmentGeneration, head.handle.askId]) : null;
  const presentable = !!head && head.state === "pending" && !!source && !actions.blocked(head.handle);
  useEffect(() => {
    if (presentable && presentKey && presentKey !== presented) { if (idle) setPresented(presentKey); }
    else if (!presentKey && presented !== null) setPresented(null);
    else if (presentKey && presented !== null && presentKey !== presented && !head?.immediate && !idle) setPresented(null);
  }, [presentable, presentKey, presented, head?.immediate, idle]);
  // Without a place for the questions (a host that gives none) they are shown where this panel is. So is a question of a
  // script while the turn that waits for it runs: it is shown at once, and the prompt stays, with its Stop.
  const inPlace = askInPlace(formSlot !== undefined, head?.immediate === true, idle);
  const asking = presentable && (inPlace || (presented === presentKey && !!formSlot));
  const reviewing = asking && !!file && !!fileSlot;
  const conversation = reviewing && conversationOf === source;
  const reviewFileKey = reviewing && file ? reviewFileKeyOf(epoch, sessionId, reviewScope?.projectId ?? null, reviewScope?.checkout ?? null, file.path) : null;
  let preservedFile: FileReviewPreserved | null = null;
  if (reviewFileKey) {
    let entry = fileReviewCache.current.get(reviewFileKey);
    if (!entry) {
      entry = { epoch, sessionId, preserved: { editor: null, view: null, drafts: createReviewDrafts(`${reviewFileKey}:`) } };
      fileReviewCache.current.set(reviewFileKey, entry);
    }
    preservedFile = entry.preserved;
  }
  // A run started while the ask waits, by a prompt or by a job that ended: a review waits for the agent to finish
  // (it may be editing the reviewed file), while a plain ask can be queued immediately for the end of the turn.
  const busy = !inPlace && !idle;
  const reviewBusy = busy && !!requested;
  // That run may have changed the file under review.
  const wasIdle = useRef(idle);
  useEffect(() => {
    if (idle && !wasIdle.current) review.current?.reload();
    wasIdle.current = idle;
  }, [idle]);
  // A replacement request for the same mounted file reloads it if clean, while keeping dirty edits intact.
  const reviewSource = useRef<{ fileKey: string; source: string } | null>(null);
  useEffect(() => {
    if (!reviewing || !reviewFileKey || !source) { reviewSource.current = null; return; }
    if (reviewSource.current && reviewSource.current.fileKey === reviewFileKey && reviewSource.current.source !== source) review.current?.reload();
    reviewSource.current = { fileKey: reviewFileKey, source };
  }, [reviewing, reviewFileKey, source]);
  const mode: AskMode = !asking || inPlace ? "none" : reviewing ? conversation ? "conversation" : "file" : "questions";
  const modeChanged = useRef(onMode); modeChanged.current = onMode;
  useLayoutEffect(() => { modeChanged.current?.(mode); }, [mode]);
  useEffect(() => () => modeChanged.current?.("none"), []);
  // The questions take the keyboard when they appear, as the prompt they replace had it. Their place is
  // shown by the session a moment after this panel asks for it, and only the session in front has one.
  const shown = mode !== "none";
  useEffect(() => {
    if (!shown) return;
    let attempts = 12;
    let frame = requestAnimationFrame(function focus() {
      const input = form.current?.querySelector<HTMLElement>("[data-ask-question] input:checked, [data-ask-question] textarea, [data-ask-question] input");
      if (modalDialogOpen()) return;
      if (input && input.offsetParent !== null && !input.matches(":disabled")) {
        // Text being typed elsewhere (another session's prompt, a search field) keeps the keyboard.
        const active = document.activeElement;
        if (!active || active === document.body || active.getBoundingClientRect().width === 0) input.focus();
      } else if (--attempts > 0) frame = requestAnimationFrame(focus);
    });
    return () => cancelAnimationFrame(frame);
  }, [shown, source]);
  const seen = visited?.source === presentKey ? visited.indexes : new Set<number>();
  useEffect(() => {
    if (!asking || !presentKey) return;
    setVisited(current => current?.source === presentKey && current.indexes.has(questionIndex) ? current
      : { source: presentKey, indexes: new Set([...(current?.source === presentKey ? current.indexes : []), questionIndex]) });
  }, [asking, presentKey, questionIndex]);
  useEffect(() => { setConfirmation(null); }, [source]);
  const showFile = () => { flushSync(() => setConversationOf(null)); review.current?.focus(); };
  // "Go to Ask File" (Ctrl+G Ctrl+E) reaches the file through the card, which shows while the file does not.
  useEffect(() => {
    const node = form.current;
    if (!node || !reviewing) return;
    node.addEventListener("codealta-ask-file-focus", showFile);
    return () => node.removeEventListener("codealta-ask-file-focus", showFile);
  });

  const show = (next: number, origin: HTMLElement | null): boolean => {
    if (blocked || !head || !source || sourceAuthority.current !== source || scope !== previousScope.current
      || next < 0 || next >= head.request.questions.length || next === questionIndex) return false;
    const fieldset = form.current;
    if (!fieldset?.isConnected) return false;
    const focus = !origin || document.activeElement === origin || fieldset.contains(document.activeElement);
    const version = readVersion.current;
    // Commit the selected question before restoring focus: an input in the old question unmounts.
    // Doing both within this explicit event leaves no deferred callback to steal newer focus.
    flushSync(() => setQuestionSelection({ source, index: next }));
    if (version !== readVersion.current || scope !== previousScope.current || sourceAuthority.current !== source
      || !fieldset.isConnected || !fieldset.querySelector(`[data-ask-question="${next}"]`)) return false;
    if (focus && !modalDialogOpen()) {
      const input = fieldset.querySelector<HTMLElement>(`[data-ask-question="${next}"] input:checked`)
        ?? fieldset.querySelector<HTMLElement>(`[data-ask-question="${next}"] input, [data-ask-question="${next}"] textarea`);
      if (input?.isConnected && !input.matches(":disabled")) input.focus();
    }
    return true;
  };
  const edit = (update: (draft: Draft) => Draft) => {
    if (blocked || !head || !source || sourceAuthority.current !== source) return;
    const captured = head;
    setDrafts(current => {
      const index = current.findIndex(d => !d.detached && d.epoch === epoch && d.sessionId === sessionId && d.source === source);
      if (index < 0 && current.length >= maximumDrafts) return current;
      const base: Draft = index < 0 ? { id: ++nextDraft.current, epoch, sessionId, source, handle: captured.handle,
        questions: captured.request.questions, text: {}, choices: {}, detached: false, review: captured.request.review,
        verdict: null, overall: "", verdictAgain: false } : current[index];
      const next = [...current];
      if (index < 0) next.push(update(base)); else next[index] = update(base);
      return next;
    });
  };
  const answered = (item: AskQuestion, index: number) => questionAnswered(item, active?.choices[index], active?.text[index]);
  const reviewSendable = !requested || !!verdict && canSubmitReview(reviewCounts, verdict, active?.overall ?? "");
  const sendable = reviewSendable && head?.request.questions.every(answered);
  const submit = (kind: "answer" | "cancel") => {
    if ((kind === "answer" && (!sendable || reviewBusy)) || blocked || reading || !pageUsable || !head || !source || sourceAuthority.current !== source
      || draftSource(epoch, sessionId, head) !== source) return;
    try {
      const answers = kind === "cancel" ? [] : head.request.questions.map((item, index) => ({
        questionIndex: index,
        selectedChoiceIndexes: selectedChoices(item, active?.choices[index]),
        freeformText: active?.text[index] || null,
      }));
      const reviewAnswer = kind === "answer" && head.request.review && verdict ? { verdict, overall: active?.overall || null } : null;
      const original = captureAskAction(epoch, head.handle, answers, crypto.randomUUID(), reviewAnswer);
      const submittedDraftId = active?.id;
      const submittedReviewKey = reviewFileKey;
      const work = actions.submit(kind, original, () => capability.canSubmit({ expectedEpoch: epoch }),
        () => { capability.observe({ status: "stale_epoch", epoch }); });
      // Retain the draft until the action settles so a refusal (such as not_admitted) restores the user's answer
      // instead of discarding it before the outcome is known.
      if (!actions.get(original.action.actionId)) return;
      void work.then(() => {
        const entry = actions.get(original.action.actionId);
        const status = (entry?.observed ?? entry?.result)?.status;
        if (kind === "answer") {
          if (status === "admitted") {
            if (submittedReviewKey) fileReviewCache.current.delete(submittedReviewKey);
            if (submittedDraftId !== undefined) setDrafts(current => current.filter(d => d.id !== submittedDraftId));
          } else if (status === "not_admitted") {
            refresh();
          } else if (submittedDraftId !== undefined) {
            setDrafts(current => current.flatMap(d => d.id === submittedDraftId ? setAside(d) : [d]));
          }
        } else {
          if (status === "cancelled" && submittedReviewKey) fileReviewCache.current.delete(submittedReviewKey);
          if (submittedDraftId !== undefined && status !== "not_admitted") {
            setDrafts(current => current.flatMap(d => d.id === submittedDraftId ? setAside(d) : [d]));
          }
        }
      });
    } catch { setNotice("invalid"); }
  };
  // Submit advances before it submits: every question is shown once before the answer leaves.
  const submitOrAdvance = (origin: HTMLElement | null) => {
    if (blocked || !head) return;
    const step = submitStep(seen, questionIndex, count);
    if (step.kind === "show") { show(step.index, origin); return; }
    if (!sendable || reviewBusy) return;
    if (reviewing && review.current?.dirty()) setConfirmation("submitUnsaved"); else submit("answer");
  };
  const requestCancel = () => { if (!blocked && !reading && pageUsable) setConfirmation(reviewing && review.current?.dirty() ? "cancelUnsaved" : "cancel"); };
  const confirm = async (kind: "answer" | "cancel", save: boolean) => {
    if (save) {
      setSaving(true);
      const written = await review.current?.save().finally(() => setSaving(false));
      // A file that could not be saved keeps the ask open: the editor says why.
      if (!written) { setConfirmation(null); return; }
    }
    setConfirmation(null);
    submit(kind);
  };
  const formKey = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.defaultPrevented || event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229 || event.altKey || event.metaKey || !head || conversation) return;
    const target = event.target;
    if (!(target instanceof HTMLElement) || target.matches(":disabled") || target.closest(".ask-draft-recovery")) return;
    const key = event.key.toLowerCase();
    const text = target instanceof HTMLTextAreaElement || (target instanceof HTMLInputElement && target.type !== "radio" && target.type !== "checkbox");
    const handled = () => { event.preventDefault(); event.stopPropagation(); };
    const currentQuestion = head.request.questions[questionIndex];
    const options = currentQuestion?.choices.length ?? 0;
    if (!text && !event.ctrlKey && !event.shiftKey && /^[1-9]$/.test(event.key) && Number(event.key) <= options && !target.closest('[role="tablist"]')) {
      const value = Number(event.key) - 1;
      if (!event.repeat) choose(value);
      form.current?.querySelector<HTMLElement>(`[data-ask-question] input[value="${value}"]`)?.focus();
      handled();
    } else if (event.ctrlKey && !event.shiftKey && (key === "n" || key === "p")) {
      if (!event.repeat) show(questionIndex + (key === "n" ? 1 : -1), target);
      handled();
    } else if (!event.ctrlKey && !event.shiftKey && !text && (event.key === "ArrowLeft" || event.key === "ArrowRight")) {
      // Left and Right change the question; Up and Down stay with the choices.
      if (target.closest('[role="tablist"]')) return;
      show(questionIndex + (event.key === "ArrowRight" ? 1 : -1), target);
      handled();
    } else if (event.key === "Enter" && !event.ctrlKey && !event.shiftKey && !(target instanceof HTMLButtonElement) && !target.closest('[role="tablist"]')) {
      if (!event.repeat) submitOrAdvance(target);
      handled();
    } else if (event.key === "Escape" && !event.ctrlKey && !event.shiftKey) {
      requestCancel();
      handled();
    }
  };
  const retained = actions.forSession(sessionId).filter(entry => entry.request.expectedHostEpoch === epoch);
  // An action that went through needs no row: the ask leaves the panel and its answer is in the timeline. The
  // reads of this panel bring the host's later outcome of an action whose reply came too late.
  const unsettled = retained.filter(askActionUnconfirmed);
  const refresh = () => { const version = ++readVersion.current; setReadPending({ epoch, sessionId, version }); setRevision(value => value + 1); };
  useLayoutEffect(() => {
    if (!refreshTrigger) return;
    refreshTrigger.current = refresh;
    return () => { refreshTrigger.current = null; };
  });
  useEffect(() => {
    if (notice !== "invalid") return;
    showToast({ message: t(notices.invalid), intent: "danger", icon: "error", timeout: 8000 });
    setNotice(head ? "pending" : "empty");
  }, [notice, head, t]);
  const question = head?.request.questions[questionIndex];
  const multiSelect = question?.allowMultiSelect === true;
  const pickedChoices = question ? selectedChoices(question, active?.choices[questionIndex]) : [];
  const remaining = submitStep(seen, questionIndex, count).kind === "show";
  const choose = (value: number) => edit(current => ({
    ...current,
    choices: { ...current.choices, [questionIndex]: toggleChoice(current.choices[questionIndex], value, multiSelect) },
  }));
  const reviewName = requested?.kind === "file" && requested.path ? requested.path.slice(requested.path.lastIndexOf("/") + 1) : null;
  const textLabel = question?.freeform?.title ?? t(question?.choices.length ? "Other answer" : "Answer");
  // While the file takes the place of the timeline, recovery cards live in this card (outside the disabled fieldset)
  // so they stay readable and discardable even at draft capacity.
  const recoveryInCard = mode === "file" && recovery.length > 0;
  const recoveryCards = recovery.map(d => <div className="ask-draft-recovery" key={d.id}>
    <header><AppIcon name="edit" size={14} /><strong>{t("Unsent answer")}</strong>
      {discard === d.id ? <>
        <Button size="small" intent="danger" text={t("Discard")} onClick={() => { setDrafts(current => current.filter(item => item.id !== d.id)); setDiscard(null); }} />
        <Button size="small" variant="minimal" text={t("Keep")} onClick={() => setDiscard(null)} /></>
        : <Button size="small" variant="minimal" icon={<AppIcon name="trash" size={14} />} title={t("Discard")} aria-label={t("Discard")} onClick={() => setDiscard(d.id)} />}
    </header>
    {d.questions.map((item, index) => {
      const chosen = (d.choices[index] ?? []).map(value => item.choices[value]?.title).filter(Boolean);
      const text = d.text[index];
      return chosen.length || text ? <div key={index}>
        <p><strong>{item.title}</strong>{chosen.length > 0 && ` · ${chosen.join(", ")}`}</p>
        {text && <pre aria-label={t("Unsubmitted answer for {title}", { title: item.title })}>{text}</pre>}
      </div> : null;
    })}
    {d.overall && <pre aria-label={t("Overall comment (optional)")}>{d.overall}</pre>}
  </div>);
  const questions = asking && head && (question || requested) ? <div className="ask-card ask-form" ref={form} onKeyDown={formKey} data-ask-keys=""
    data-disabled={blocked || undefined} data-review={requested?.kind} data-file={reviewing || undefined} data-compact={conversation || undefined}>
    <header className="ask-head">
      {requested ? <span className="ask-badge"><AppIcon name="chat" size={14} />{t("Review requested")}
        <span className="ask-review-what" title={requested.path ?? undefined}>{requested.title ?? reviewName ?? t(requested.kind === "branch" ? "The changes of the branch" : "The uncommitted changes")}</span></span>
        : <span className="ask-badge"><AppIcon name="ask" size={14} />{t(count === 1 ? "A question for you" : "Questions for you")}</span>}
      {count > 1 && !conversation && <ol className="ask-steps" role="tablist" aria-label={t("Questions")} onKeyDown={event => {
        if (event.key !== "ArrowLeft" && event.key !== "ArrowRight") return;
        show(questionIndex + (event.key === "ArrowRight" ? 1 : -1), event.target instanceof HTMLElement ? event.target : null);
        event.preventDefault(); event.stopPropagation();
      }}>
        {head.request.questions.map((item, index) => <li key={index}>
          <button type="button" role="tab" aria-selected={index === questionIndex} aria-label={questionTabTitle(item.title, index, count)} title={item.title} disabled={blocked}
            tabIndex={index === questionIndex ? 0 : -1} data-state={index === questionIndex ? "current" : seen.has(index) && answered(item, index) ? "seen" : "ahead"}
            onClick={event => { show(index, event.currentTarget); }}>
            <span className="ask-step-mark">{index !== questionIndex && seen.has(index) && answered(item, index) ? <AppIcon name="check" size={12} /> : index + 1}</span>
            <span className="ask-step-title">{item.title}</span>
          </button></li>)}
      </ol>}
      {reviewing && !inPlace && <SegmentedControl className="ask-view" size="small" value={conversation ? "conversation" : "file"}
        onValueChange={value => { if (value === "file") setConversationOf(null); else setConversationOf(source); }}
        options={[{ value: "file", label: t(isPlanPath(file?.path, plansFolder) ? "Plan" : "File") }, { value: "conversation", label: t("Conversation") }]} />}
    </header>
    {recoveryInCard && atDraftLimit && recoveryCards}
    {!conversation && <fieldset className="ask-form-fields" disabled={blocked}>
    <legend className="sr-only">{t("Original ask {id} · {state}", { id: head.handle.askId, state: t("pending") })}</legend>
    {requested?.message && <div className="ask-review-message"><MarkdownContent source={requested.message} /></div>}
    {requested && requested.kind !== "file" && <div className="ask-review-changes">
      <span><AppIcon name="changes" size={14} />{t("Comment on the changes in the Git tab, then submit the review here or there.")}</span>
      {onOpenChanges && reviewScope && <Button size="small" intent="primary" variant="outlined" icon={<AppIcon name="openExternal" size={13} />}
        onClick={() => onOpenChanges(reviewScope.projectId, reviewScope.checkout, requested.kind === "branch" ? "branch" : "changes")}>{t("Open review")}</Button>}
    </div>}
    {question && <div className="ask-question" data-ask-question={questionIndex} role="group" aria-label={question.title}>
      <h4>{question.question}</h4>{question.description && <p className="detail">{question.description}</p>}
      {question.choices.length > 0 && <div className="ask-choices" role={multiSelect ? "group" : "radiogroup"} aria-label={question.title}>
        {question.choices.map((item, choiceIndex) => <label key={choiceIndex} className="ask-choice" data-selected={pickedChoices.includes(choiceIndex) || undefined}>
          <input type={multiSelect ? "checkbox" : "radio"} className="sr-only" name={`ask-${head.handle.askId}-${questionIndex}`} value={choiceIndex} checked={pickedChoices.includes(choiceIndex)} disabled={blocked}
            readOnly onClick={() => choose(choiceIndex)} />
          <span className="ask-choice-number" aria-hidden="true">{choiceIndex + 1}</span>
          <span className="ask-choice-text"><strong>{item.title}</strong>{item.description && <small>{item.description}</small>}</span>
          <span className="ask-choice-check" aria-hidden="true"><AppIcon name="check" size={14} /></span>
        </label>)}
      </div>}
      <label className="ask-freeform"><span>{textLabel}</span><TextArea fill autoResize rows={1} maxLength={8192} aria-label={textLabel} value={active?.text[questionIndex] ?? ""}
        placeholder={question.freeform?.placeholder ?? (question.choices.length ? t("Type your own answer…") : undefined)} onChange={event => { const value = event.target.value; edit(current => ({ ...current,
          text: { ...current.text, [questionIndex]: value } })); }} /></label>
    </div>}
    {requested && <div className="ask-review-verdict" data-ask-question={question ? undefined : 0} role="group" aria-label={t("Your review")}>
      <span className="ask-review-counts">{t("Your review")} · {reviewCounts.draft + reviewCounts.open > 0
        ? t(reviewCounts.draft + reviewCounts.open === 1 ? "{count} comment to send" : "{count} comments to send", { count: reviewCounts.draft + reviewCounts.open })
        : t("No comment yet")}</span>
      <ReviewVerdictPicker value={verdict} disabled={blocked} name={`ask-${head.handle.askId}-verdict`}
        onChange={value => edit(current => ({ ...current, verdict: value }))} />
      <label className="ask-freeform"><span>{t("Overall comment (optional)")}</span><TextArea fill autoResize rows={1} maxLength={maximumReviewText} aria-label={t("Overall comment (optional)")}
        value={active?.overall ?? ""} onChange={event => { const value = event.target.value; edit(current => ({ ...current, overall: value })); }} /></label>
      {!reviewSendable && <small className="ask-hint">{t(verdict ? "Write a comment or an overall comment to send a comment-only review." : "The agent asked again: choose your verdict.")}</small>}
    </div>}
    <footer className="ask-actions">
      <small className="ask-hint">
        {reviewBusy ? <span className="ask-busy" role="status">{t("Submit when the agent stops.")}</span>
          : busy ? <span className="ask-busy" role="status">{t("Will be sent when the agent stops.")}</span> : <>
          <kbd>Enter</kbd>{t(remaining ? "next" : "send")}
          {question && question.choices.length > 0 && <><kbd>1</kbd>{question.choices.length > 1 && <>–<kbd>{Math.min(question.choices.length, 9)}</kbd></>}{t("select or clear")}</>}
          <kbd>Esc</kbd>{t("cancel")}
        </>}
      </small>
      {reviewing && <Button size="small" variant="minimal" icon={<AppIcon name="fileText" size={14} />} text={t("Review file")} title="Ctrl+G Ctrl+E" onClick={() => review.current?.focus()} />}
      {onSideQuestion && <Button variant="minimal" className="composer-side-questions" icon={<AppIcon name="chat" size={16} />}
        title={t("Ask a side question about this session (/ask)")} aria-label={t("Ask a side question about this session (/ask)")} onClick={onSideQuestion} />}
      <Button size="small" variant="minimal" disabled={reading || !pageUsable} text={t("Cancel")} onClick={requestCancel} />
      {count > 1 && <Button size="small" variant="outlined" disabled={questionIndex === 0} icon={<AppIcon name="chevronLeft" size={14} />} text={t("Back")} onClick={event => { show(questionIndex - 1, event.currentTarget); }} />}
      <Button className="ask-answer" intent="primary" size="small" disabled={reading || !pageUsable || !remaining && (!sendable || reviewBusy)} text={t(remaining ? "Next" : requested ? "Submit review" : busy ? "Queue answer" : "Submit")}
        endIcon={<AppIcon name={remaining ? "chevronRight" : busy && !requested ? "queue" : "send"} size={14} />} onClick={event => submitOrAdvance(event.currentTarget)} />
    </footer>
    </fieldset>}
    {recoveryInCard && !atDraftLimit && recoveryCards}
  </div> : null;
  const dialog = confirmation && <Dialog isOpen className="ask-confirmation" title={t(confirmation === "submitUnsaved" ? "Submit Ask" : "Cancel Ask")}
    isCloseButtonShown={false} canOutsideClickClose={false} onClose={() => setConfirmation(null)}>
    <DialogBody>{confirmation === "cancel" ? <><p>{t("Exit ask mode without sending a response?")}</p>
      <p className="detail">{t("The queued ask will be canceled and the session will return to the normal prompt editor.")}</p></>
      : t(confirmation === "submitUnsaved" ? "The attached file has unsaved edits. Save them before submitting the ask response?"
        : "The attached file has unsaved edits. Save them before exiting ask mode?")}</DialogBody>
    <DialogFooter actions={confirmation === "cancel" ? <>
      <Button disabled={saving} autoFocus text={t("Keep answering")} onClick={() => setConfirmation(null)} />
      <Button intent="danger" text={t("Exit without responding")} onClick={() => void confirm("cancel", false)} />
    </> : <>
      <Button disabled={saving} text={t("Keep answering")} onClick={() => setConfirmation(null)} />
      <Button intent="danger" disabled={saving} text={t(confirmation === "submitUnsaved" ? "Submit without saving" : "Exit without saving")}
        onClick={() => void confirm(confirmation === "submitUnsaved" ? "answer" : "cancel", false)} />
      <Button intent="primary" loading={saving} autoFocus text={t(confirmation === "submitUnsaved" ? "Save and submit" : "Save and exit")}
        onClick={() => void confirm(confirmation === "submitUnsaved" ? "answer" : "cancel", true)} />
    </>} />
  </Dialog>;
  const visible = (!recoveryInCard && recovery.length > 0) || unsettled.length > 0 || (inPlace && showAskDetails(page, unsettled.length));
  return <>
    {!inPlace && questions && formSlot && createPortal(questions, formSlot)}
    {reviewing && file && fileSlot && reviewFileKey && createPortal(<FileReview key={reviewFileKey} epoch={epoch} scope={reviewScope} path={file.path} disabled={blocked}
      handle={review} preserved={preservedFile} onLeave={() => form.current?.querySelector<HTMLElement>("[data-ask-question] input:checked, [data-ask-question] textarea, [data-ask-question] input")?.focus()} />, fileSlot)}
    {dialog}
    {/* This component lives in the timeline. A failed read is an error, not evidence of an ask. */}
    {visible && <section className="ask-panel" aria-label={t("Owned asks")}>
      <h3 className="sr-only">{t(head?.state === "pending" ? "Pending asks" : "Owned asks")}</h3>
      <ObservationStatus unavailable={notice === "failed"} />
      {!recoveryInCard && recoveryCards}
      {inPlace && questions}
      {unsettled.map(entry => {
        const outcome = entry.observed ?? entry.result;
        const reasonKey = outcome?.reason ? refusalReasons[outcome.reason] : undefined;
        const detail = reasonKey ? t(reasonKey) : outcome?.reason ?? outcome?.status;
        const canCheck = !entry.observed || entry.observed.status === "submitting";
        return <div className="ask-unsettled" key={entry.request.action.actionId} role="status">
          <AppIcon name="error" size={14} />
          <span>{t(entry.kind === "answer" ? "Answer not confirmed" : "Cancel not confirmed")}{detail && ` · ${detail}`}</span>
          {canCheck && <Button size="small" variant="minimal" icon={<AppIcon name="refresh" size={14} />} text={t("Check")} onClick={() => { void actions.observeRemote(entry.request.action.actionId, request => sessionAsks.observe({
            expectedHostEpoch: request.expectedHostEpoch, actionId: request.action.actionId, handle: askWireHandle(request.action.handle),
          }, { timeoutMilliseconds: 8000 }), () => { capability.observe({ status: "stale_epoch", epoch }); }); }} />}
          <Button size="small" variant="minimal" icon={<AppIcon name="close" size={14} />} aria-label={t("Dismiss")} title={t("Dismiss")} onClick={() => actions.dismiss(entry.request.action.actionId)} />
        </div>;
      })}
    </section>}
  </>;
}
