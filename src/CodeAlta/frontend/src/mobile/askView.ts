import { questionAnswered, questionTabTitle, toggleChoice } from "../askReview";
import {
  askBadge, askChoices, askCommentsText, askGo, askHasFile, askLimits, askPrimaryLabel, askReviewHint, askReviewSendable, askReviewWhat, askReviewWhere, askSendable, askStep, askTextRoom, askUnfoldText, askVerdict, askVerdicts,
  type AskDraft,
} from "./ask";
import type { Ask } from "./contract";
import { el, icon, iconSvg } from "./dom";

/** The file under review as the computer gave it: `text` is null when it could not be read, and `error` says why. */
export type AskViewFile = Readonly<{ text: string | null; truncated: boolean; error: string | null }>;

/**
 * What the card of an ask shows besides the ask: an answer on its way, why the last one did not go, whether the session runs
 * again, the file under review once it was read, and whether that file is a plan.
 */
export type AskViewState = Readonly<{ sending: boolean; note: string; busy: boolean; refreshing?: boolean; file: AskViewFile | null; plan: boolean }>;

const sameFile = (first: AskViewFile, second: AskViewFile | null) => first === second
  || !!second && first.text === second.text && first.truncated === second.truncated && first.error === second.error;

/** What the card is: the questions to answer, or a line read-only while an answer goes or when its outcome is unknown. */
export type AskViewMode = "form" | "sending" | "unknown" | "elsewhere";

/** What the read-only card says. */
export const askNotices = {
  sending: "Sending your answer to the session…",
  unknown: "The answer was sent, but CodeAlta cannot tell whether the session got it. Check the session on the computer.",
  elsewhere: "Review it on a computer",
} as const;

/** What the card says when the text answers reach their limit. */
export const askTextLimitHint = `The answers hold ${askLimits.answerText} characters at most, all the questions together.`;

/**
 * The card of an ask in place of the composer, as the desktop draws it: the badge, the steps of several questions, the
 * question with its choices as numbered cards and its text field, the verdict of a review, and Cancel, Back and Next or
 * Submit. It is drawn again when another question is shown; a choice or a keystroke only updates it. The review of a file
 * has the file above the card, and a switch that leaves only its head, for the conversation; the root says which, in
 * `data-view`. The card of a file lies over its end and folds to its head when the reader scrolls the file or taps its
 * text, so that it never comes over what is being read: it comes back at the end of the file or on a tap on that head.
 */
export function createAskView(options: Readonly<{
  document: Document;
  root: HTMLElement;
  /** Fills an element with Markdown, as the timeline does. */
  markdown: (element: HTMLElement, text: string) => void;
  onSubmit: () => void;
  onCancel: () => void;
  /** The review of a file was set aside for the conversation, or taken up again. */
  onViewChange: () => void;
  /** The card changed its height. */
  onResize: () => void;
}>) {
  const { document, root } = options;
  const make = <K extends keyof HTMLElementTagNameMap>(tag: K, className?: string | null, text?: string | number | null) => el(document, tag, className, text);
  let shown: { ask: Ask; draft: AskDraft; state: AskViewState; mode: AskViewMode } | null = null;
  let drawn = "";

  // The file under review: kept in the card's root, so that reading it again and coming back to it keep the place.
  const pane = make("div", "ask-file"), intro = make("div", "ask-file-intro"), content = make("div", "ask-file-content");
  pane.append(intro, content);
  // The ask the pane shows, the file it drew, and where the reader was when it left the screen.
  let paneAsk = "", paneFile: AskViewFile | null = null, paneScroll = 0;
  // Where the reader last was in the file, which tells the way it scrolls.
  let lastTop = 0;
  const currentCard = () => root.querySelector<HTMLElement>(":scope > .ask-card");

  // The card goes up over the end of the file, which ends with as much room: folding the card never moves the text. Over a
  // keyboard (`data-keyboard`) the two share the height instead, the card first.
  function fit() {
    const card = currentCard();
    if (!card) return;
    const typing = root.hasAttribute("data-keyboard"), over = !typing && pane.isConnected && !pane.hidden;
    // The exact height: a rounded one changes the pane by a pixel when the card folds, which scrolls a file read to its end.
    const height = card.getBoundingClientRect().height;
    card.style.marginTop = over ? `${-height}px` : "";
    if (typing) pane.style.paddingBottom = "";
    else if (over && !card.hasAttribute("data-folded")) pane.style.paddingBottom = `${height}px`;
  }
  const Observer = document.defaultView?.ResizeObserver;
  const resizes = Observer ? new Observer(fit) : null;

  function fold(folded: boolean) {
    const card = currentCard();
    if (!card || card.hasAttribute("data-folded") === folded) return;
    card.toggleAttribute("data-folded", folded);
    fit();
  }

  pane.addEventListener("scroll", () => {
    const top = pane.scrollTop, end = pane.scrollHeight - pane.clientHeight - top < 24;
    const moved = top - lastTop;
    if (!end && Math.abs(moved) < 8) return;
    lastTop = top;
    if (end) { fold(false); return; }
    // It stays while the reader writes in it, over a keyboard: the focus stays in a field once the keyboard closed. Near
    // the top, a scroll may be the bounce of a pull.
    if (top > 8 && !root.hasAttribute("data-keyboard")) fold(true);
  }, { passive: true });

  function syncPane() {
    if (!shown || shown.mode !== "form" || !askHasFile(shown.ask) || shown.draft.conversation) {
      if (pane.isConnected && !pane.hidden) paneScroll = pane.scrollTop;
      pane.hidden = true;
      return;
    }
    const { ask, state } = shown, review = ask.review!;
    const was = pane.isConnected && !pane.hidden;
    if (pane.parentElement !== root) root.insertBefore(pane, root.querySelector(":scope > .ask-card"));
    if (paneAsk !== ask.id) {
      paneAsk = ask.id;
      paneFile = null;
      paneScroll = lastTop = 0;
      const where = make("p", "ask-review-where");
      where.append(icon(document, "computer"), make("span", null, askReviewWhere(review)));
      intro.replaceChildren(...message(ask), where);
      content.replaceChildren(make("p", "ask-hint", "Loading…"));
    }
    pane.hidden = false;
    const file = state.file, drawnFile = paneFile;
    if (file) paneFile = file;
    if (file && !sameFile(file, drawnFile)) {
      const parts: HTMLElement[] = file.error ? [make("p", "ask-note", file.error)] : [];
      if (file.text !== null && /\.(md|markdown)$/i.test(review.path!)) {
        const body = make("div", "markdown-content");
        options.markdown(body, file.text);
        parts.push(body);
      } else if (file.text !== null) parts.push(make("pre", "ask-file-text", file.text));
      if (file.truncated) parts.push(make("p", "ask-hint", "Only the start of the file is shown: read the rest on the computer."));
      content.replaceChildren(...parts);
    }
    if (!was) pane.scrollTop = lastTop = paneScroll;
  }

  function message(ask: Ask): HTMLElement[] {
    if (!ask.review?.message) return [];
    const element = make("div", "ask-review-message markdown-content");
    options.markdown(element, ask.review.message);
    return [element];
  }

  // The card goes before the footer, in the place of the one before; what else the bar holds stays.
  function place(card: HTMLElement) {
    root.querySelector(":scope > .ask-card")?.remove();
    root.insertBefore(card, root.querySelector(":scope > #foot"));
    resizes?.disconnect();
    resizes?.observe(card, { box: "border-box" });
    // The bar changes its height when a keyboard comes or goes.
    resizes?.observe(root);
  }

  // An answer on its way, or whose outcome is unknown: the badge and one line, nothing to change.
  function drawNotice(ask: Ask, mode: Exclude<AskViewMode, "form">) {
    const card = make("div", "ask-card ask-notice");
    card.dataset.mode = mode;
    card.setAttribute("role", "status");
    card.setAttribute("aria-live", "polite");
    const badge = make("span", "ask-badge");
    badge.append(icon(document, ask.review || mode === "elsewhere" ? "chat" : "ask"), document.createTextNode(askBadge(ask)));
    const line = make("p", "ask-notice-text");
    if (mode === "sending") line.append(make("span", "ask-notice-spinner"));
    else line.append(icon(document, "computer"));
    line.append(make("span", null, askNotices[mode]));
    card.append(badge, line);
    place(card);
    delete root.dataset.view;
    syncPane();
    drawn = key();
    options.onResize();
  }

  function draw() {
    if (!shown) return;
    const { ask, draft, mode } = shown;
    if (mode !== "form") { drawNotice(ask, mode); return; }
    const count = ask.questions.length, question = ask.questions[draft.index], review = ask.review;
    const reviewsFile = askHasFile(ask), conversation = reviewsFile && draft.conversation;
    if (reviewsFile) root.dataset.view = conversation ? "conversation" : "file"; else delete root.dataset.view;
    const form = make("fieldset", "ask-card ask-form");
    form.dataset.review = review?.kind ?? "";
    form.append(make("legend", "sr-only", askBadge(ask)));

    const head = make("header", "ask-head");
    const badge = make("span", "ask-badge");
    badge.append(icon(document, review ? "chat" : "ask"), document.createTextNode(askBadge(ask)));
    if (review) {
      const what = make("span", "ask-review-what", askReviewWhat(review));
      if (review.path) what.title = review.path;
      badge.append(what);
    }
    head.append(badge);
    if (reviewsFile) {
      const views = make("div", "ask-view");
      views.setAttribute("role", "group");
      views.setAttribute("aria-label", "View");
      for (const [value, label] of [["file", ""], ["conversation", "Conversation"]]) {
        const button = make("button", null, label);
        button.type = "button";
        button.dataset.view = value;
        button.setAttribute("aria-pressed", String((value === "conversation") === conversation));
        views.append(button);
      }
      head.append(views);
      if (!conversation) {
        const unfold = make("button", "ask-unfold", askUnfoldText(count));
        unfold.type = "button";
        head.append(unfold);
      }
    }
    if (count > 1 && !conversation) {
      const steps = make("ol", "ask-steps");
      steps.setAttribute("aria-label", "Questions");
      ask.questions.forEach((item, index) => {
        const button = make("button");
        button.type = "button";
        button.dataset.step = String(index);
        button.setAttribute("aria-label", questionTabTitle(item.title, index, count));
        button.title = item.title;
        button.append(make("span", "ask-step-mark"), make("span", "ask-step-title", item.title));
        const entry = make("li");
        entry.append(button);
        steps.append(entry);
      });
      head.append(steps);
    }
    form.append(head);
    // The same card drawn again, as when a comment is written on the computer, stays folded.
    if (!conversation && drawn.startsWith(`form\n${ask.id}\n${ask.revision}\n`) && currentCard()?.hasAttribute("data-folded")) form.toggleAttribute("data-folded", true);
    if (conversation) {
      place(form);
      drawn = key();
      sync();
      return;
    }

    // The message of a file and where its comments are written head the file, which leaves the card short.
    if (review && !reviewsFile) {
      const where = make("p", "ask-review-where");
      where.append(icon(document, "computer"), make("span", null, askReviewWhere(review)));
      form.append(...message(ask), where);
    }

    if (question) {
      const part = make("div", "ask-question");
      part.dataset.askQuestion = String(draft.index);
      part.setAttribute("role", "group");
      part.setAttribute("aria-label", question.title);
      part.append(make("h4", null, question.question));
      if (question.description) part.append(make("p", "detail", question.description));
      if (question.choices.length) {
        const multi = !!question.allowMultiSelect;
        const choices = make("div", "ask-choices");
        choices.setAttribute("role", multi ? "group" : "radiogroup");
        choices.setAttribute("aria-label", question.title);
        question.choices.forEach((choice, index) => {
          const label = make("label", "ask-choice");
          const input = make("input", "sr-only");
          input.type = multi ? "checkbox" : "radio";
          input.name = multi ? `ask-choice-${draft.index}-${index}` : `ask-choice-${draft.index}`;
          input.value = String(index);
          input.dataset.choice = String(index);
          const text = make("span", "ask-choice-text");
          text.append(make("strong", null, choice.title));
          if (choice.description) text.append(make("small", null, choice.description));
          const number = make("span", "ask-choice-number", index + 1);
          number.setAttribute("aria-hidden", "true");
          label.append(input, number, text, icon(document, "check", "ask-choice-check"));
          choices.append(label);
        });
        part.append(choices);
      }
      const label = make("label", "ask-freeform");
      const title = question.freeform?.title ?? (question.choices.length ? "Other answer" : "Answer");
      const box = make("textarea");
      box.rows = 2;
      box.maxLength = askTextRoom(ask, draft, draft.index);
      box.dataset.field = "text";
      box.setAttribute("aria-label", title);
      box.placeholder = question.freeform?.placeholder ?? (question.choices.length ? "Type your own answer…" : "");
      box.value = draft.text.get(draft.index) ?? "";
      label.append(make("span", null, title), box, make("small", "ask-hint ask-text-hint", askTextLimitHint));
      part.append(label);
      form.append(part);
    }

    if (review) {
      const verdict = make("div", "ask-review-verdict");
      verdict.setAttribute("role", "group");
      verdict.setAttribute("aria-label", "Your review");
      const counts = make("span", "ask-review-counts", askCommentsText(review.comments));
      counts.hidden = !review.comments;
      verdict.append(counts);
      const group = make("div", "review-verdicts");
      group.setAttribute("role", "radiogroup");
      group.setAttribute("aria-label", "Verdict");
      for (const item of askVerdicts) {
        const label = make("label", "review-verdict");
        label.dataset.verdict = item.value;
        const input = make("input", "sr-only");
        input.type = "radio";
        input.name = "ask-verdict";
        input.value = item.value;
        input.dataset.verdict = item.value;
        label.append(input, make("strong", null, item.label));
        group.append(label);
      }
      const overall = make("label", "ask-freeform");
      const box = make("textarea");
      box.rows = 2;
      box.maxLength = askLimits.overallComment;
      box.dataset.field = "overall";
      box.setAttribute("aria-label", "Overall comment (optional)");
      box.placeholder = "Overall comment (optional)";
      box.value = draft.overall;
      overall.append(box);
      verdict.append(group, overall, make("small", "ask-hint ask-review-hint"));
      form.append(verdict);
    }

    const note = make("p", "ask-note");
    note.setAttribute("role", "status");
    note.setAttribute("aria-live", "polite");
    const actions = make("footer", "ask-actions");
    const cancel = make("button", "ghost ask-cancel", "Cancel");
    cancel.type = "button";
    actions.append(cancel);
    if (count > 1) {
      const back = make("button", "ghost ask-back");
      back.type = "button";
      back.innerHTML = iconSvg("back");
      back.append(make("span", null, "Back"));
      actions.append(back);
    }
    const primary = make("button", "primary ask-answer");
    primary.type = "button";
    actions.append(primary);
    form.append(note, make("p", "ask-hint ask-busy", "Submit when the agent stops."), actions);
    place(form);
    drawn = key();
    sync();
  }

  // What changes without drawing the card again: the marks of the steps, the choice and the verdict, the main button, the note.
  function sync() {
    if (!shown) return;
    const { ask, draft, state } = shown;
    syncPane();
    const form = root.querySelector<HTMLFieldSetElement>("fieldset.ask-form");
    if (!form) return;
    form.disabled = state.sending;
    form.setAttribute("aria-busy", String(state.sending));
    // The folder of the plans may be read after the card is drawn.
    const fileView = form.querySelector(".ask-view [data-view='file']"), fileLabel = state.plan ? "Plan" : "File";
    if (fileView && fileView.textContent !== fileLabel) fileView.textContent = fileLabel;
    // Set aside, the card is its head only.
    if (root.dataset.view === "conversation") { options.onResize(); return; }
    for (const button of Array.from(form.querySelectorAll<HTMLButtonElement>("[data-step]"))) {
      const index = Number(button.dataset.step);
      const current = index === draft.index;
      const seen = draft.seen.has(index) && questionAnswered(ask.questions[index], draft.choices.get(index), draft.text.get(index));
      button.dataset.state = current ? "current" : seen ? "seen" : "ahead";
      button.setAttribute("aria-current", String(current));
      const mark = button.querySelector(".ask-step-mark")!;
      if (!current && seen) mark.replaceChildren(icon(document, "check")); else mark.textContent = String(index + 1);
    }
    const choices = askChoices(ask, draft, draft.index);
    for (const input of Array.from(form.querySelectorAll<HTMLInputElement>("input[data-choice]"))) {
      const on = choices.includes(Number(input.dataset.choice));
      input.checked = on;
      input.closest("label")!.toggleAttribute("data-selected", on);
    }
    const verdict = askVerdict(ask, draft);
    for (const input of Array.from(form.querySelectorAll<HTMLInputElement>("input[data-verdict]"))) {
      const on = input.dataset.verdict === verdict;
      input.checked = on;
      input.closest("label")!.toggleAttribute("data-selected", on);
    }
    const sendable = askSendable(ask, draft), step = askStep(ask, draft);
    const hint = form.querySelector<HTMLElement>(".ask-review-hint");
    if (hint) {
      hint.hidden = askReviewSendable(ask, draft);
      hint.textContent = askReviewHint(ask, draft);
    }
    // The text answers share one limit: the box of a question has what the others left.
    const text = form.querySelector<HTMLTextAreaElement>("textarea[data-field='text']");
    if (text) {
      const room = askTextRoom(ask, draft, draft.index);
      text.maxLength = room;
      form.querySelector<HTMLElement>(".ask-text-hint")!.hidden = text.value.length < room;
    }
    const back = form.querySelector<HTMLButtonElement>(".ask-back");
    if (back) back.disabled = draft.index === 0;
    const primary = form.querySelector<HTMLButtonElement>(".ask-answer")!;
    const label = state.sending ? "Sending…" : askPrimaryLabel(ask, draft);
    if (primary.textContent !== label) {
      primary.replaceChildren(make("span", null, label));
      primary.insertAdjacentHTML("beforeend", iconSvg(step.kind === "show" ? "chevron" : "send"));
    }
    primary.disabled = step.kind === "submit" && (!sendable || state.busy || !!state.refreshing);
    form.querySelector<HTMLElement>(".ask-busy")!.hidden = !state.busy;
    form.querySelector(".ask-note")!.textContent = state.note;
    fit();
    options.onResize();
  }

  const key = () => shown ? `${shown.mode}\n${shown.ask.id}\n${shown.ask.revision}\n${shown.draft.index}\n${shown.draft.conversation}\n${shown.ask.review?.comments ?? ""}` : "";

  // Another question: it is drawn, and the choice or the field it has takes the focus, as the tab it replaces had it.
  function go(index: number) {
    if (!shown || shown.state.sending || !askGo(shown.ask, shown.draft, index)) return;
    draw();
    const part = root.querySelector<HTMLElement>(".ask-question");
    (part?.querySelector<HTMLElement>("input:checked") ?? part?.querySelector<HTMLElement>("textarea") ?? part?.querySelector<HTMLElement>("input"))?.focus();
  }

  root.addEventListener("change", event => {
    const target = event.target as HTMLInputElement;
    if (!shown || !target.dataset.verdict) return;
    shown.draft.verdict = target.dataset.verdict as AskDraft["verdict"];
    sync();
  });
  root.addEventListener("input", event => {
    const target = event.target as HTMLTextAreaElement;
    if (!shown || !(target instanceof HTMLTextAreaElement)) return;
    if (target.dataset.field === "text") shown.draft.text.set(shown.draft.index, target.value);
    else if (target.dataset.field === "overall") shown.draft.overall = target.value;
    sync();
  });
  root.addEventListener("click", event => {
    // A checked radio fires click, but not change, when picked again.
    const input = event.target;
    if (shown && input instanceof HTMLInputElement && input.dataset.choice !== undefined) {
      const { draft, ask } = shown;
      draft.choices.set(draft.index, toggleChoice(draft.choices.get(draft.index), Number(input.dataset.choice), !!ask.questions[draft.index].allowMultiSelect));
      sync();
      return;
    }
    const button = (event.target as Element | null)?.closest<HTMLButtonElement>("button");
    // The whole folded card is the way back to it; its switch keeps what it does.
    if (!button && (event.target as Element | null)?.closest(".ask-card[data-folded]")) { fold(false); return; }
    // A tap on the text of the file folds it; a link or a diagram there keeps what it does.
    const text = event.target as Element | null;
    if (text && pane.contains(text) && !text.closest("a, button, summary, .markdown-diagram")) { fold(true); return; }
    if (!shown || !button || button.disabled || !root.contains(button)) return;
    if (button.dataset.view !== undefined) {
      shown.draft.conversation = button.dataset.view === "conversation";
      // The switch of a folded card brings it back, also on the view already shown.
      fold(false);
      draw();
      options.onViewChange();
    } else if (button.classList.contains("ask-unfold")) fold(false);
    else if (button.dataset.step !== undefined) go(Number(button.dataset.step));
    else if (button.classList.contains("ask-back")) go(shown.draft.index - 1);
    else if (button.classList.contains("ask-cancel")) options.onCancel();
    else if (button.classList.contains("ask-answer")) {
      const step = askStep(shown.ask, shown.draft);
      if (step.kind === "show") go(step.index); else options.onSubmit();
    }
  });

  return {
    /** Shows an ask with its draft, as a form or a read-only card, or nothing. */
    show(ask: Ask | null, draft: AskDraft | null, state: AskViewState, mode: AskViewMode = "form") {
      if (!ask || !draft) { shown = null; drawn = ""; root.querySelector(".ask-card")?.remove(); delete root.dataset.view; syncPane(); return; }
      shown = { ask, draft, state, mode };
      if (key() !== drawn || !root.querySelector(".ask-card")) draw(); else if (mode === "form") sync();
    },
  };
}
