import { useContext, useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent } from "react";
import { Button } from "@blueprintjs/core";
import type { SessionPermissionCommand, sessionPermissions } from "#neoastra";
import { AppIcon } from "./AppIcon";
import { PaneObservingContext } from "./hostReadsContext";
import { formatFileSize } from "./editor/editorDocuments";
import { feedbackGoesWithDenial, offersAllowAlways, signInOf, type CommandDecision, type createPermissionReviewer, type PermissionReviewState } from "./sessionPermissions";
import { useShellLanguage } from "./shellLanguage";

// How often the pending requests of a running session are read while none is shown.
const pendingReadInterval = 1_500;
// A request that just appeared takes the place the pointer may be about to click: its decisions wait this long.
const armDelay = 400;

/**
 * Reads the `SKILL.md` of the skill a waiting request asks to load, as the host checked it against the entry of its
 * server: null when it cannot be read. Reading it may start the server.
 */
export const permissionSkillReader = (read: typeof sessionPermissions.skillContent, epoch: string) => (entry: SessionPermissionCommand) =>
  read({ expectedHostEpoch: epoch, handle: entry.handle }, { timeoutMilliseconds: 120_000 }).then(value => value.status === "ok" ? value.content : null);

/**
 * The first choice of the request the session of a composer waits on, which takes the keyboard when the session is
 * shown. The requests of the sessions under it, shown above the same composer, never do: a key pressed on arriving
 * there must not answer for another session.
 */
export function ownPermissionChoice(region: ParentNode | null | undefined): HTMLElement | null {
  const choices = region?.querySelectorAll<HTMLElement>(".command-permission-panel button[data-permission-choice]:not(:disabled)") ?? [];
  return Array.from(choices).find(choice => !choice.closest(".waiting-sub-session")) ?? null;
}

/**
 * The requests of a session that wait for the user's permission, above its composer. It shows the first one with its
 * decisions while one waits, and a line while a decision is sent or reading them failed. It reads them by itself
 * while the session runs and none is shown, once more when the run ends with some shown, and after the answer to a
 * decision, which it acknowledges itself. In a pane that is hidden it polls nothing until the pane is shown again.
 */
export function CommandPermissionPanel({ reviewer, epoch, sessionId, canReview, running, instruct, takeFocus, onAnswered, visible = true, label, showSkill }: {
  reviewer: ReturnType<typeof createPermissionReviewer>; epoch: string; sessionId: string;
  canReview: () => boolean;
  /** Whether the session has a run that may ask for permission. */
  running: boolean;
  /**
   * Takes what the user tells the agent to do instead of a denied request, when it did not go with the denial itself:
   * steered into the run for a request whose denial carries no text, queued for the next turn when the request no longer
   * waited, and given back as a draft when nothing says whether the denial was taken. Without it, the panel offers no
   * such text. `shown` is false when the card no longer shows the session the text was written for (another session is
   * shown, or its tab was closed) by the time the denial is answered: the text is still that session's.
   */
  instruct?: (kind: "Steer" | "Queue" | "Draft", text: string, shown: boolean) => void;
  /** Whether a request that appears may take the focus from the composer: it has no draft being written. */
  takeFocus?: () => boolean;
  /** Called when the user answered a request: the composer takes the focus back. */
  onAnswered?: () => void;
  /** Whether the session is the one on screen: a request that waits takes the focus when its session is shown. */
  visible?: boolean;
  /** The name of the card for assistive technology, when it shows the requests of another session than the pane's. */
  label?: string;
  /**
   * Reads the `SKILL.md` of a skill of an MCP server a request asks to load, checked against its entry, for the user to
   * read before answering; null when it cannot be read. Without it, the card offers no such reading.
   */
  showSkill?: (entry: SessionPermissionCommand) => Promise<string | null>;
}) {
  const { t, locale } = useShellLanguage();
  // The `SKILL.md` the user asked to read, for the request it was read for.
  const [skillText, setSkillText] = useState<{ attempt: string; text: string | null } | null>(null);
  const [state, setState] = useState<PermissionReviewState>();
  const observing = useContext(PaneObservingContext);
  // The requests last read: a read in progress keeps them on screen.
  const [shown, setShown] = useState<Extract<PermissionReviewState, { kind: "ready" }> | null>(null);
  const [poll, setPoll] = useState(0);
  const [armed, setArmed] = useState<string | null>(null);
  const [instead, setInstead] = useState("");
  const notAttempted = useRef({});
  const attempted = useRef<PermissionReviewState | undefined | object>(notAttempted.current);
  const scope = useRef<ReturnType<typeof reviewer.forSelection> | null>(null);
  const currentState = useRef<PermissionReviewState | undefined>(undefined);
  const card = useRef<HTMLElement>(null);
  const choices = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const controller = new AbortController();
    currentState.current = undefined;
    // A text written for the request of one session is not the answer to the request of another.
    setState(undefined); setShown(null); setArmed(null); setInstead(""); attempted.current = notAttempted.current;
    scope.current = reviewer.forSelection({ expectedHostEpoch: epoch, sessionId }, controller.signal, value => {
      currentState.current = value; setState(value);
      if (value.kind !== "loading") setShown(value.kind === "ready" ? value : null);
    });
    return () => { controller.abort(); scope.current = null; };
  }, [reviewer, epoch, sessionId]);
  useEffect(() => {
    const current = scope.current;
    if (!current || !observing || state?.kind === "loading" || state?.kind === "resolving"
      || (state?.kind === "error" && state.reloadRequired)) return;
    // The answer to a decision is final: acknowledging it lets the next read show what waits now.
    if (state?.kind === "result") current.observeDecision();
    // A request that is shown waits for the user: it is not read again before an answer or the end of the run.
    else if (!running || !!shown?.entries.length) return;
    // A selection or an answer is read at once, a read that could not start again later.
    const immediate = (state === undefined || state.kind === "result") && attempted.current !== state;
    const timer = setTimeout(() => {
      attempted.current = state;
      if (canReview()) void current.refresh();
      setPoll(value => value + 1);
    }, immediate ? 0 : pendingReadInterval);
    return () => clearTimeout(timer);
  }, [state, shown, running, poll, observing]);
  const wasRunning = useRef(running);
  useEffect(() => {
    // A run that ends takes its requests with it: one read shows what is left.
    if (wasRunning.current && !running && shown?.entries.length && canReview()) void scope.current?.refresh();
    wasRunning.current = running;
  }, [running]);
  const entry = shown?.entries[0];
  const attempt = entry?.handle.attemptId ?? null;
  useEffect(() => {
    // A shown request can be answered elsewhere (on claude.ai, with Remote Control), and is then withdrawn: while
    // the run goes on, the card checks that it still waits, without touching what it shows, and reads the
    // requests again once it no longer does.
    const current = scope.current;
    if (!current || !observing || !entry || !running || state !== shown) return;
    let stopped = false, checking = false;
    const timer = setInterval(() => {
      if (checking) return;
      checking = true;
      void current.waits(entry).then(waits => {
        if (!stopped && waits === false && scope.current === current && currentState.current === shown && canReview()) void current.refresh();
      }, () => { /* A failed check is tried again at the next tick. */ }).finally(() => { checking = false; });
    }, pendingReadInterval);
    return () => { stopped = true; clearInterval(timer); };
  }, [entry, running, state, shown, observing]);
  useEffect(() => {
    // A request that comes back after it was gone is a new one on screen: it arms again, and a text written for the
    // one before it is not said to it.
    setInstead("");
    if (attempt === null) { setArmed(null); return; }
    const timer = setTimeout(() => setArmed(attempt), armDelay);
    return () => clearTimeout(timer);
  }, [attempt]);
  useEffect(() => {
    if (armed === null || armed !== attempt || !visible) return;
    // Answering with the keyboard alone: the first choice takes the focus when nothing else is being written, and
    // Enter answers with it. It does so once the choices are armed, and a space typed at that moment answers nothing.
    // A session that is shown while its request already waits is the same: the request is what it shows first.
    const focused = document.activeElement;
    const region = card.current?.closest(".composer-region") ?? card.current;
    if ((focused === document.body || focused === null || !!region?.contains(focused)) && (takeFocus?.() ?? false))
      choices.current?.querySelector<HTMLElement>("button[data-permission-choice]:not(:disabled)")?.focus();
  }, [armed, visible]);
  const outcome = <>
    {state?.kind === "resolving" && <p role="status">{t("Sending your decision…")}</p>}
    {state?.kind === "error" && <p role="alert">{t("Command review unavailable ({code}).", { code: state.code })} {state.reloadRequired && t("Reload the window to review requests again. A decision already sent stays sent.")}</p>}
  </>;
  if (!entry) return state?.kind === "resolving" || state?.kind === "error"
    ? <section className="command-permission-panel" aria-label={label ?? t("Pending command permissions")}>{outcome}</section> : null;
  const live = (target: HTMLElement) => target.isConnected && !target.closest("[inert]") && canReview() && currentState.current === shown
    && armed === attempt && !!scope.current;
  function decide(target: HTMLElement, value: SessionPermissionCommand, decision: CommandDecision, text = "") {
    const current = scope.current;
    if (!live(target) || !current) return;
    // What to do instead goes with the denial itself where the request takes it: the agent reads both in one result,
    // and never answers the denial before it has read the text.
    const withDenial = decision === "deny" && feedbackGoesWithDenial(value, text);
    // The session of this render: the text is its own, also when the card shows another session, or none, by the time
    // the denial is answered. Another selection has its own composer: the text never goes to it.
    const tell = instruct;
    void current.decide(value, decision, withDenial ? text : null).then(() => {
      if (!text || !tell) return;
      const shown = scope.current === current;
      const original = reviewer.readOriginal();
      const state = original?.origin.handle.attemptId === value.handle.attemptId ? original.state : "error";
      if (state === "resolved") {
        // A denial that carries no text is followed by what to do instead, steered into the run.
        if (!withDenial) tell("Steer", text, shown);
      }
      // The request no longer waited: the text waits for the next turn.
      else if (state === "rejected") tell("Queue", text, shown);
      // Nothing says whether the text went with a denial: it is given back, never sent a second time.
      else tell(withDenial ? "Draft" : "Queue", text, shown);
    });
    // Whatever the answer, a text left in the field went with it or is dropped: it never waits for the next request.
    setInstead("");
    // The request is answered: what the user writes next goes to the prompt.
    onAnswered?.();
  }
  const ready = canReview() && state === shown && armed === attempt;
  // Deny is the answer that means the same for every provider: the run goes on without the action. Stopping the run
  // is the Stop button of the composer. A skill whose files can be checked can also be allowed from now on.
  // A command outside the sandbox is allowed once at most: the next one is asked again. The user's browser is allowed
  // for the session, and a site of it for the session or from now on. A sign-in to a website is allowed once or for that
  // site for 30 days.
  const decisions: readonly (readonly [CommandDecision, "Allow this skill" | "Always allow this site" | "Allow for this site for 30 days" | "Allow for this session" | "Allow once" | "Delete" | "Deny"])[] =
    entry.kind === "sessionDeletion"
      ? [["allow_once", "Delete"], ["deny", "Deny"]]
      : entry.kind === "credential" && entry.credential?.action === "sign_in"
      ? [["allow_always", "Allow for this site for 30 days"], ["allow_once", "Allow once"], ["deny", "Deny"]]
      : entry.kind === "browser"
      ? offersAllowAlways(entry)
        ? [["allow_always", "Always allow this site"], ["allow_once", "Allow for this session"], ["deny", "Deny"]]
        : [["allow_once", "Allow for this session"], ["deny", "Deny"]]
      : !entry.outsideSandbox && offersAllowAlways(entry)
      ? [["allow_always", "Allow this skill"], ["allow_once", "Allow once"], ["deny", "Deny"]]
      : [["allow_once", "Allow once"], ["deny", "Deny"]];
  // The choices are one list: the arrows move along it, Enter answers with the focused one, Escape denies.
  function move(event: KeyboardEvent<HTMLElement>) {
    const field = event.target instanceof HTMLInputElement;
    if (event.key === "Escape") {
      if (event.repeat || event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229) return;
      event.preventDefault();
      // Escape first takes back the text being written, as in any field.
      if (field && instead) setInstead("");
      // Escape denies, and says nothing more: a text left in the field is not sent by it.
      else {
        const deny = choices.current?.querySelector<HTMLElement>("[data-permission-decision=deny]");
        if (deny) decide(deny, entry!, "deny");
      }
      return;
    }
    const step = event.key === "ArrowDown" || (!field && event.key === "ArrowRight") ? 1
      : event.key === "ArrowUp" || (!field && event.key === "ArrowLeft") ? -1 : 0;
    const items = Array.from(choices.current?.querySelectorAll<HTMLElement>("[data-permission-choice]") ?? []);
    const index = items.indexOf(event.target as HTMLElement);
    const chosen = field || event.repeat ? -1 : ["1", "2", "3"].slice(0, decisions.length).indexOf(event.key);
    if (chosen >= 0 && index >= 0) { event.preventDefault(); items[chosen].click(); return; }
    if (!step) return;
    // From the list itself, the arrows enter it at its first or its last choice.
    if (index < 0 && event.target !== choices.current) return;
    event.preventDefault();
    items[index < 0 ? (step > 0 ? 0 : items.length - 1) : (index + step + items.length) % items.length].focus();
  }
  return <section ref={card} className="command-permission-panel" aria-label={label ?? t("Pending command permissions")}
    data-outside-sandbox={entry.outsideSandbox || undefined}>
    <h3 id={`${sessionId}-permission-question`}>{entry.kind === "skill" && entry.skill
      ? t("Load the skill {name} from the MCP server {server}?", { name: entry.skill.name, server: entry.skill.server })
      : entry.kind === "browser" && entry.browser
      ? entry.browser.site
        ? t("Open {site} in your browser {browser}?", { site: entry.browser.site, browser: entry.browser.browser })
        : t("Let the agent use your browser {browser}?", { browser: entry.browser.browser })
      : entry.kind === "sessionDeletion" && entry.sessionDeletion
      ? entry.sessionDeletion.count === 1 ? t("Delete this archived session?") : t("Delete {count} archived sessions?", { count: entry.sessionDeletion.count })
      : entry.kind === "credential" && entry.credential?.action === "sign_in"
      ? t("Sign in to {site} with {label}?", signInOf(entry.credential.subject, entry.credential.detail))
      : entry.kind === "credential" && entry.credential
      ? t(entry.credential.action === "bind" ? "Keep the secret {name} in a vault?" : entry.credential.action === "unbind" ? "Stop keeping the secret {name} in a vault?"
        : entry.credential.action === "add_provider" ? "Add the credential provider {name}?" : "Remove the credential provider {name}?", { name: entry.credential.subject })
      : t(entry.outsideSandbox ? "Run outside the sandbox?" : entry.kind === "commandExecution" ? "Allow this command?" : "Allow file changes under this folder?")}</h3>
    <p className="sr-only" role="status">{t("A request waits for your permission.")}</p>
    {entry.kind === "skill" && entry.skill
      ? <>
        <p className="detail" data-permission-skill>
          {!entry.skill.dynamic && <>{t(entry.skill.fileCount === 1 ? "1 file, {size}" : "{count} files, {size}", { count: entry.skill.fileCount, size: formatFileSize(entry.skill.totalBytes, locale) })} · </>}
          <code data-permission-skill-uri>{entry.skill.uri}</code></p>
        <p className="detail">{entry.skill.dynamic
          ? t("Its server generates its files: they cannot be checked, and it can be allowed once only.")
          : t("Its instructions come from that server and may ask the agent to run commands.")}</p>
        {showSkill && <p className="detail permission-show-skill"><Button size="small" icon={<AppIcon name="eye" size={15} />} data-permission-show-skill
          onClick={() => {
            const current = entry.handle.attemptId;
            if (skillText?.attempt === current) { setSkillText(null); return; }
            void showSkill(entry).then(text => setSkillText({ attempt: current, text }), () => setSkillText({ attempt: current, text: null }));
          }}>{t(skillText?.attempt === entry.handle.attemptId ? "Hide the skill" : "Show the skill")}</Button></p>}
        {skillText?.attempt === entry.handle.attemptId && (skillText.text === null
          ? <p className="detail" role="alert">{t("The skill could not be read.")}</p>
          : <pre data-permission-skill-text>{skillText.text}</pre>)}
      </>
      : entry.kind === "browser" && entry.browser
      ? <>
        <p className="detail" data-permission-browser>{t("Profile: {profile}", { profile: entry.browser.profile })}
          {entry.browser.site && <> · <code data-permission-site>{entry.browser.site}</code></>}</p>
        <p className="detail">{entry.browser.site
          ? t("The agent reads and acts on the pages of this site and its subdomains with your sign-ins.")
          : t("The agent works in tabs of its own, with your sign-ins and cookies. Each new site is asked first.")}</p>
      </>
      : entry.kind === "sessionDeletion" && entry.sessionDeletion
      ? <>
        <pre data-permission-session-deletion>{entry.sessionDeletion.detail}</pre>
        <p className="detail">{t("An agent asks to delete these sessions and the sessions below them, with their history. They cannot be restored.")}</p>
      </>
      : entry.kind === "credential" && entry.credential
      ? <>
        <p className="detail" data-permission-credential>{entry.credential.action === "sign_in"
          ? <><code data-permission-site>{entry.credential.subject}</code> · {entry.credential.detail}</>
          : entry.credential.detail}</p>
        <p className="detail">{t(entry.credential.action === "sign_in"
          ? "CodeAlta types the user name and the password of this item on this site, and submits the form. The agent never reads them."
          : "An agent asks to change where your secrets are kept. It never reads a value.")}</p>
      </>
      : entry.kind === "commandExecution"
      ? <><pre data-permission-command>{entry.command}</pre>
        <p className="detail"><code data-permission-directory>{entry.workingDirectory}</code></p></>
      : <pre data-permission-grant-root>{entry.grantRoot}</pre>}
    {/* Why the agent asks to leave the sandbox, in its own words. */}
    {entry.reason !== null && entry.reason.trim() && (entry.outsideSandbox
      ? <blockquote className="detail permission-reason-quote" data-permission-reason>“{entry.reason.trim()}”</blockquote>
      : <p className="detail" data-permission-reason>{entry.reason}</p>)}
    {entry.shortened === true && <p className="permission-shortened" role="note" data-permission-shortened>
      {t("This request is too long to show in full: allowing it allows more than what is shown here.")}</p>}
    <div ref={choices} className="permission-choices" role="group" tabIndex={-1} aria-labelledby={`${sessionId}-permission-question`} onKeyDown={move}>
      {decisions.map(([decision, label], index) => <button key={decision} type="button" data-permission-choice data-permission-decision={decision}
        disabled={!ready} tabIndex={index === 0 ? 0 : -1}
        // A key held down answers nothing, and neither does a space: it is typed in a text, not to answer.
        onKeyDown={event => { if ((event.repeat && event.key === "Enter") || event.key === " ") event.preventDefault(); }}
        onKeyUp={event => { if (event.key === " ") event.preventDefault(); }}
        // Deny with a text written in the field below says that text too, as Enter in the field does.
        onClick={event => decide(event.currentTarget, entry, decision, decision === "deny" && instruct ? instead.trim() : "")}>
        <span className="permission-choice-index" aria-hidden="true">{index + 1}</span>{t(label)}</button>)}
      {instruct && <form className="permission-instead" onSubmit={event => {
        event.preventDefault();
        const text = instead.trim();
        if (text) decide(event.currentTarget, entry, "deny", text);
      }}>
        <input className="bp6-input" data-permission-choice data-permission-instead value={instead} tabIndex={-1}
          disabled={!canReview() || state !== shown} aria-label={t("Or deny, and tell the agent what to do instead")}
          placeholder={t("Or deny, and tell the agent what to do instead")} onChange={event => setInstead(event.target.value)}
          onKeyDown={event => { if (event.key === "Enter" && (event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229 || event.repeat)) event.preventDefault(); }} />
      </form>}
    </div>
    <p className="detail permission-keys">{t("Arrow keys choose, Enter answers, Escape denies.")}</p>
    {outcome}
    {(shown.entries.length > 1 || shown.hasMore) && <p className="detail" role="status">{t("More requests are waiting after this one.")}</p>}
  </section>;
}
