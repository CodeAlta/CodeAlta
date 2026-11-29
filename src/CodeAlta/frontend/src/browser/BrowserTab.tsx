import { Button, NonIdealState } from "@blueprintjs/core";
import { useEffect, useRef, useState, useSyncExternalStore, type KeyboardEvent } from "react";
import type { BrowserPageItem } from "#neoastra";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import { boxOf, samePlace, type BrowserBox, type BrowserHub, type BrowserPlace, type BrowserStill } from "./browserHub";
import { BrowserDialog } from "./BrowserDialog";
import type { NativeViewOcclusion } from "./nativeViewOcclusion";

/** What a reply that is not `ok` says, in words; nothing for a reply that needs none. */
export function browserNotice(status: string): MessageKey | null {
  switch (status) {
    case "ok": case "not_found": return null;
    case "failed": return "The page could not be shown. Try again.";
    case "limit": return "This browser has too many tabs. Close one to open another.";
    case "invalid": return "This address cannot be opened. The browser opens http and https addresses.";
    case "unsupported": return "This system cannot show a browser inside the window.";
    case "sandboxed": return "A sandboxed session cannot use the built-in browser. Use Chrome, Edge or Firefox.";
    default: return "The browser is not available right now.";
  }
}

/**
 * Where the view of the browser tab in front goes, for the box of its placeholder: there, parked when something of the
 * window covers it (it keeps drawing out of sight, for the pictures shown in its place), or hidden when its page waits
 * in its own JavaScript dialog, which may draw nothing: its last picture stays.
 */
export function browserPlace(box: BrowserBox | null, covered: boolean, waits: boolean): BrowserPlace | null {
  return box && !(covered && waits) ? { box, parked: covered } : null;
}

/** How often the picture shown in the place of a covered browser tab is taken again, in milliseconds. */
const coveredPictureMilliseconds = 500;

/** What the address field shows for a browser tab: nothing for the empty page. */
export const shownAddress = (page: BrowserPageItem | null | undefined) => !page || page.address === "about:blank" ? "" : page.address;

/** What the strip shows for a browser tab: its title, else its address, else that it is new. */
export const pageLabel = (page: BrowserPageItem, empty: string) => page.title || shownAddress(page) || empty;

/**
 * The browser of a session, in a tab of the window: the strip of its browser tabs, the toolbar, and the place of
 * the browser tab in front. The page itself is not drawn here: it is a native view of the host, which lies above the
 * page of the window. This component leaves a placeholder and says where it is, as long as the tab is shown.
 *
 * Something of the window that is drawn over the placeholder (a menu, a dialog, a toast) would be under the view: the
 * view is then parked out of sight, still drawing, and the placeholder shows pictures of the page instead, taken
 * again twice a second. A JavaScript dialog of the page in front is drawn over its last picture until it is answered,
 * with the view hidden.
 */
export function BrowserTab({ hub, occlusion, sessionId, visible, onActivate, sessionTitle, onShowSession, onShowToolbar }: {
  hub: BrowserHub; occlusion: NativeViewOcclusion; sessionId: string; visible: boolean; onActivate?: () => void;
  /** The title of the session of the browser, and what brings that session to the front, in its window. */
  sessionTitle?: string; onShowSession?: () => void;
  /** Gives every page of the browser the CodeAlta toolbar, through the browser plugin; absent without that plugin. */
  onShowToolbar?: () => void;
}) {
  const { t } = useShellLanguage();
  const session = useSyncExternalStore(hub.subscribe, () => hub.session(sessionId));
  const supported = useSyncExternalStore(hub.subscribe, hub.supported);
  const pages = session?.pages ?? [];
  const front = pages.find(page => page.id === session?.activePageId) ?? null;
  const frontId = front?.id ?? null;
  const [draft, setDraft] = useState<Readonly<{ page: string | null; text: string }> | null>(null);
  const [notice, setNotice] = useState<MessageKey | null>(null);
  // Whether the view is hidden because something of the window is drawn over its place, and the picture shown then.
  const [covered, setCovered] = useState(false);
  const [still, setStill] = useState<Readonly<{ page: string } & BrowserStill> | null>(null);
  const placeholder = useRef<HTMLDivElement>(null);
  const addressField = useRef<HTMLInputElement>(null);
  const frontPage = useRef(frontId);
  frontPage.current = frontId;
  const asking = front?.dialog ?? null;
  const frontAsks = useRef(false);
  frontAsks.current = !!asking;

  useEffect(() => { hub.ensure(sessionId); return () => hub.release(sessionId); }, [hub, sessionId]);
  useEffect(() => { setDraft(null); setNotice(null); setStill(null); }, [sessionId]);
  // A browser without a tab waits for an address.
  useEffect(() => { if (visible && session && pages.length === 0) addressField.current?.focus(); }, [visible, !!session, pages.length]);

  // Where the browser tab in front is shown. The placeholder moves without changing its size (a splitter, the
  // Explorer), and an overlay moves without the document changing, so both are looked at once for each frame while
  // the tab is shown. The hub tells the host a place only when it changed.
  useEffect(() => {
    if (!visible || supported === false) return;
    let frame = 0;
    let placed: BrowserPlace | null | undefined;
    let wasCovered = false;
    const look = () => {
      const element = placeholder.current;
      const rect = element && frontPage.current ? element.getBoundingClientRect() : null;
      const box = rect ? boxOf(rect) : null;
      // Toasts go beside the view first, so that one that stays does not keep it hidden.
      occlusion.reserve(placeholder, rect && box ? rect : null);
      const waits = frontAsks.current;
      const covered = !!rect && !!box && (waits || occlusion.occludes({ left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom }, element));
      if (covered !== wasCovered) {
        wasCovered = covered;
        setCovered(covered);
        const page = frontPage.current;
        if (covered && page) void hub.capture(sessionId, page).then(picture => { if (picture && frontPage.current === page) setStill({ page, ...picture }); });
      }
      const place = browserPlace(box, covered, waits);
      if (placed !== undefined && samePlace(placed, place)) return;
      placed = place;
      hub.place(sessionId, place?.box ?? null, place?.parked ?? false);
    };
    const loop = () => { look(); frame = requestAnimationFrame(loop); };
    const unsubscribe = occlusion.subscribe(look);
    loop();
    return () => {
      cancelAnimationFrame(frame);
      unsubscribe();
      occlusion.reserve(placeholder, null);
      hub.place(sessionId, null);
      // Nothing looks any more: no picture of a cover stays, nor the clock that takes them.
      setCovered(false);
    };
  }, [hub, occlusion, sessionId, visible, supported]);

  // While something of the window covers the browser tab in front, the picture in its place follows the page.
  useEffect(() => {
    if (!visible || !covered || !frontId || asking) return;
    const timer = setInterval(() => void hub.capture(sessionId, frontId).then(picture => {
      if (picture && frontPage.current === frontId && !frontAsks.current) setStill({ page: frontId, ...picture });
    }), coveredPictureMilliseconds);
    return () => clearInterval(timer);
  }, [hub, sessionId, visible, covered, frontId, !!asking]);

  // A picture of the page in front once it has loaded: an engine may draw nothing while a page waits in a JavaScript dialog,
  // so the dialog is shown over the page as it was last seen. One picture for each load, of a few milliseconds.
  const frontLoading = front?.loading ?? true;
  useEffect(() => {
    if (!visible || !frontId || frontLoading || asking) return;
    const timer = setTimeout(() => void hub.capture(sessionId, frontId).then(picture => {
      if (picture && frontPage.current === frontId && !frontAsks.current) setStill({ page: frontId, ...picture });
    }), 300);
    return () => clearTimeout(timer);
  }, [hub, sessionId, visible, frontId, frontLoading, !!asking]);

  const sessionLabel = sessionTitle ? t("Show the session “{title}”", { title: sessionTitle }) : t("Show the session of this browser");
  const editing =draft && draft.page === frontId ? draft.text : null;
  const address = editing ?? shownAddress(front);

  async function go() {
    const text = (editing ?? "").trim();
    if (!text) return;
    const reply = front ? await hub.navigate(sessionId, front.id, text) : await hub.open(sessionId, text);
    setNotice(browserNotice(reply.status));
    if (reply.status !== "ok") return;
    setDraft(null);
    const page = front?.id ?? reply.pageId;
    // The page that was sent somewhere takes the keyboard, as in a browser.
    if (page) void hub.command(sessionId, page, "focus");
  }

  async function openTab() {
    const reply = await hub.open(sessionId, null);
    setNotice(browserNotice(reply.status));
    setDraft({ page: reply.pageId ?? null, text: "" });
    setTimeout(() => addressField.current?.focus(), 0);
  }

  async function closeTab(page: BrowserPageItem) {
    const reply = await hub.close(sessionId, page.id);
    setNotice(browserNotice(reply.status));
  }

  async function answerDialog(page: string, accept: boolean, text: string | null): Promise<boolean> {
    const reply = await hub.answerDialog(sessionId, page, accept, text);
    setNotice(browserNotice(reply.status));
    if (reply.status !== "ok") return false;
    // The page that asked takes the keyboard back, as in a browser.
    void hub.command(sessionId, page, "focus");
    return true;
  }

  function onAddressKey(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key === "Enter") { event.preventDefault(); void go(); }
    else if (event.key === "Escape") { event.preventDefault(); setDraft(null); event.currentTarget.select(); }
  }

  if (supported === false) {
    return <section className="browser-tab" onFocus={onActivate}>
      <NonIdealState icon={<AppIcon name="browse" size={32} />} title={t("Built-in browser")} description={t("This system cannot show a browser inside the window.")} />
    </section>;
  }

  return (
    <section className="browser-tab" aria-label={t("Browser")} onFocus={onActivate} onPointerDown={onActivate}>
      <div className="browser-strip" role="tablist" aria-label={t("Browser tabs")}>
        {pages.map(page => {
          const label = pageLabel(page, t("New tab"));
          const selected = page.id === frontId;
          return (
            <div key={page.id} className={`browser-strip-tab${selected ? " selected" : ""}`} title={shownAddress(page) || label}>
              <button type="button" role="tab" aria-selected={selected} className="browser-strip-select"
                onClick={() => { if (!selected) void hub.select(sessionId, page.id); }}
                onAuxClick={event => { if (event.button === 1) { event.preventDefault(); void closeTab(page); } }}>
                {page.loading ? <span className="browser-strip-loading" aria-hidden="true" /> : null}
                <span className="browser-strip-title">{label}</span>
                {page.dialog && !selected ? <span className="browser-strip-asking" title={t("This page waits for an answer.")} /> : null}
              </button>
              <Button minimal small className="browser-strip-close" icon={<AppIcon name="close" size={12} />} aria-label={t("Close {title}", { title: label })} onClick={() => void closeTab(page)} />
            </div>
          );
        })}
        <Button minimal small className="browser-strip-new" icon={<AppIcon name="plus" size={14} />} aria-label={t("New tab")} title={t("New tab")} onClick={() => void openTab()} />
      </div>
      <div className="browser-toolbar">
        <Button minimal small icon={<AppIcon name="arrowLeft" size={16} />} aria-label={t("Back")} title={t("Back")} disabled={!front?.canGoBack}
          onClick={() => front && void hub.command(sessionId, front.id, "back")} />
        <Button minimal small icon={<AppIcon name="arrowRight" size={16} />} aria-label={t("Forward")} title={t("Forward")} disabled={!front?.canGoForward}
          onClick={() => front && void hub.command(sessionId, front.id, "forward")} />
        {front?.loading
          ? <Button minimal small icon={<AppIcon name="stop" size={14} />} aria-label={t("Stop")} title={t("Stop")} onClick={() => void hub.command(sessionId, front.id, "stop")} />
          : <Button minimal small icon={<AppIcon name="refresh" size={16} />} aria-label={t("Reload")} title={t("Reload")} disabled={!front}
            onClick={() => front && void hub.command(sessionId, front.id, "reload")} />}
        <input ref={addressField} className="browser-address bp6-input bp6-small" type="text" spellCheck={false} autoComplete="off"
          aria-label={t("Address")} placeholder={t("Type an address, such as localhost:5173")} value={address}
          onChange={event => setDraft({ page: frontId, text: event.target.value })} onKeyDown={onAddressKey}
          onFocus={event => event.currentTarget.select()} />
        {/* Icons with the tooltips of the system: those are drawn above the browser, where an overlay of the page would
            hide it behind a picture. */}
        {onShowToolbar && <Button minimal small className="browser-annotate" icon={<AppIcon name="edit" size={16} />}
          title={t("Show the CodeAlta toolbar on the pages of this browser")} aria-label={t("Show the CodeAlta toolbar on the pages of this browser")} onClick={onShowToolbar} />}
        {onShowSession && <Button minimal small className="browser-session" icon={<AppIcon name="chat" size={16} />}
          title={sessionLabel} aria-label={sessionLabel} onClick={onShowSession} />}
      </div>
      {notice && <div className="browser-notice" role="status">{t(notice)}</div>}
      <div ref={placeholder} className="browser-place">
        {covered && still && still.page === frontId ? <img className="browser-still" src={still.image} alt="" draggable={false} /> : null}
        {front && asking
          ? <div className="browser-asking">
            <BrowserDialog key={`${front.id} ${asking.kind} ${asking.message}`} dialog={asking} address={front.address}
              onAnswer={(accept, text) => answerDialog(front.id, accept, text)} />
          </div>
          : null}
        {session && pages.length === 0
          ? <NonIdealState className="browser-empty" icon={<AppIcon name="browse" size={32} />} title={t("Built-in browser")}
            description={t("Type an address above, such as the one of your application on localhost.")} />
          : null}
      </div>
    </section>
  );
}
