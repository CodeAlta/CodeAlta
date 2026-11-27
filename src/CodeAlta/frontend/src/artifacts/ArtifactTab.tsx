import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { Button, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import { ArtifactBridge, maximumPageErrors, originOfView, type ArtifactPageError, type ArtifactScroll } from "./artifactBridge";
import { createArtifactsHost, type ArtifactsApi, type ArtifactViewOpened } from "./artifactHost";

// The page of an artifact has an origin of its own (`artifact://`) and nothing of the window: no device, no clipboard,
// no popup, no top navigation. With an origin of its own it keeps what it stores (`allow-same-origin`), apart from
// every other artifact and from the window.
const sandbox = "allow-scripts allow-same-origin allow-forms";

/** How often the tab that shows asks whether the files of its artifact changed, in milliseconds. */
export const artifactRefreshMilliseconds = 1500;

/** How the trust of an artifact reads: its short label, what it means, and whether it is a warning. Null when nothing of it needs trust. */
export function trustLook(trust: string): Readonly<{ label: MessageKey; detail: MessageKey; warning: boolean }> | null {
  switch (trust) {
    case "project": return { label: "Of the project", detail: "This artifact is a folder of the project: its code runs as the project’s does.", warning: false };
    case "trusted": return { label: "Trusted", detail: "You trusted the code of this artifact and what it asks for.", warning: false };
    case "untrusted": return { label: "Not trusted", detail: "This artifact came from outside: its page is shown, without its code and without the network.", warning: true };
    case "refused": return { label: "Its code cannot run", detail: "The code of this artifact would build more than its own folder: it does not run.", warning: true };
    default: return null;
  }
}

/** What to tell the user of a view that did not open, from the status the host gave. */
export function openProblem(status: string): MessageKey {
  return status === "not_found" ? "There is no artifact in this folder."
    : status === "invalid_artifact" ? "The manifest of this artifact cannot be read. Run `alta artifact check` on it."
    : status === "unavailable" ? "Artifacts are shown once CodeAlta has started."
    : "The artifact could not be opened.";
}

/**
 * The tab of an artifact: its page in a frame of its own, under a bar that names it and says how far it is trusted.
 * The view is opened the first time the tab shows, kept while the tab lives, and closed with it.
 */
export function ArtifactTab({ api, epoch, folder, title, visible, onActivate, onTitle, onOpenLink }: {
  api: ArtifactsApi;
  /** The epoch of the host of the window; null in a window without a host of its own, undefined while it is not known. */
  epoch: string | null | undefined;
  /** The folder of the artifact. */
  folder: string;
  /** The title the tab has, shown until the artifact is read. */
  title?: string | null;
  visible: boolean;
  onActivate: () => void;
  /** The artifact was read: its title, for the tab. */
  onTitle?: (title: string) => void;
  /** Opens a link to the web the user clicked in the page, outside the window; false when it is not opened. */
  onOpenLink?: (url: string) => boolean;
}) {
  const { t } = useShellLanguage();
  const host = useMemo(() => epoch ? createArtifactsHost(api, epoch) : null, [api, epoch]);
  const [view, setView] = useState<ArtifactViewOpened | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  // The view that is open, for what closes it and for a reload; and which request is the latest, so that an answer
  // that comes late changes nothing.
  const open = useRef<ArtifactViewOpened | null>(null);
  const request = useRef(0);
  const titled = useRef(onTitle); titled.current = onTitle;
  // A tab that was never shown opens nothing: a window restored with ten artifact tabs reads the one that shows.
  const [wanted, setWanted] = useState(visible);
  useEffect(() => { if (visible) setWanted(true); }, [visible]);

  useEffect(() => {
    if (!host || !wanted) return;
    const asked = ++request.current;
    setBusy(true); setProblem(null);
    void host.open(folder).then(result => {
      if (asked !== request.current) { if (result.view) host.close(result.view.token); return; }
      setBusy(false);
      if (!result.view) { setProblem(result.error); return; }
      open.current = result.view; setView(result.view);
      if (result.view.title) titled.current?.(result.view.title);
    }, () => { if (asked === request.current) { setBusy(false); setProblem("failed"); } });
    return () => {
      request.current++;
      if (open.current) host.close(open.current.token);
      open.current = null; setView(null);
    };
  }, [host, folder, wanted]);

  const reload = () => {
    const current = open.current;
    if (!host || !current) return;
    const asked = ++request.current;
    setBusy(true); setProblem(null);
    void host.reload(current).then(result => {
      if (asked !== request.current) { if (result.view) host.close(result.view.token); return; }
      setBusy(false);
      // The view before is closed by the host either way: its frame goes with it.
      open.current = result.view ?? null; setView(result.view ?? null);
      if (!result.view) setProblem(result.error);
      else if (result.view.title) titled.current?.(result.view.title);
    }, () => { if (asked === request.current) { setBusy(false); setProblem("failed"); } });
  };

  // The page follows its files: while the tab shows, it asks whether they changed, and shows them again when they did.
  // An agent that edits the artifact, or the user in an editor, sees the page as it is now.
  const reloadLatest = useRef(reload); reloadLatest.current = reload;
  useEffect(() => {
    if (!host || !view || !visible) return;
    let asking = false, stopped = false;
    const timer = setInterval(() => {
      if (asking) return;
      asking = true;
      void host.changed(view).then(changed => {
        asking = false;
        if (changed && !stopped) reloadLatest.current();
      });
    }, artifactRefreshMilliseconds);
    return () => { stopped = true; clearInterval(timer); };
  }, [host, view, visible]);

  // The conversation with the page (ArtifactBridge): what goes wrong in it, the links it opens, where it is scrolled.
  const frame = useRef<HTMLIFrameElement>(null);
  const [errors, setErrors] = useState<readonly ArtifactPageError[]>([]);
  const scrolls = useRef(new Map<string, ArtifactScroll>());
  const openLink = useRef(onOpenLink); openLink.current = onOpenLink;
  // A layout effect: the listener is there before the document of the frame can speak, in the task that inserts it.
  useLayoutEffect(() => {
    if (!view) return;
    const origin = originOfView(view.prefix);
    const bridge = new ArtifactBridge({
      theme: () => document.documentElement.dataset.theme === "light" ? "light" : "dark",
      openLink: url => openLink.current?.(url) ?? false,
      // The problems are those of the document that shows: another document starts with none.
      onDocument: () => setErrors([]),
      onError: error => setErrors(known => [...known, error].slice(-maximumPageErrors)),
      onFocus: () => undefined,
      scrollOf: path => scrolls.current.get(path) ?? null,
      onScroll: (path, scroll) => { scrolls.current.set(path, scroll); },
    });
    // Only the frame of this view starts a conversation, and only from the origin of the view.
    const received = (event: MessageEvent) => {
      if (event.source !== frame.current?.contentWindow || event.origin !== origin) return;
      bridge.connect(event.data, event.ports[0]);
    };
    window.addEventListener("message", received);
    const themed = new MutationObserver(() => bridge.contextChanged());
    themed.observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
    return () => { window.removeEventListener("message", received); themed.disconnect(); bridge.stop(); setErrors([]); };
  }, [view]);

  const name = view?.title || title || t("Artifact");
  const trust = view ? trustLook(view.trust) : null;
  return <div className="artifact-tab" data-trust={view?.trust} onPointerDown={onActivate}>
    <header className="artifact-bar">
      <span className="artifact-emblem">{busy ? <ActivitySpinner size={16} /> : <AppIcon name="artifact" size={18} />}</span>
      <div className="artifact-title">
        <h2 title={name}>{name}</h2>
        <p title={view?.folder ?? folder}>{view?.folder ?? folder}</p>
      </div>
      {errors.length > 0 && <Tag minimal intent="danger" icon={<AppIcon name="error" size={14} />} className="artifact-errors"
        title={errors.slice(-5).map(error => `${error.source ? `${error.source}${error.line ? `:${error.line}` : ""}: ` : ""}${error.message}`).join("\n")}>
        {t(errors.length === 1 ? "{count} problem in the page" : "{count} problems in the page", { count: errors.length })}</Tag>}
      {trust && <Tag minimal intent={trust.warning ? "warning" : "none"} icon={<AppIcon name={trust.warning ? "warning" : "shield"} size={14} />} title={t(trust.detail)}>{t(trust.label)}</Tag>}
      <Button variant="minimal" size="small" disabled={!view || busy} icon={<AppIcon name="refresh" size={16} />} aria-label={t("Reload the artifact")} title={t("Reload the artifact")}
        onClick={reload} />
    </header>
    {epoch === null ? <p className="artifact-notice">{t("Artifacts are shown once CodeAlta has started.")}</p>
      : problem ? <p className="artifact-notice" role="alert">{t(openProblem(problem))}</p>
      : !view ? <p className="artifact-notice"><ActivitySpinner size={16} /> {t("Opening the artifact…")}</p>
      // One frame for each token: a reload is a new document in a new frame, and the page before is gone with its frame.
      : <iframe key={view.token} ref={frame} className="artifact-frame" src={view.url} title={t("Page of the artifact {title}", { title: name })} sandbox={sandbox} allow=""
          referrerPolicy="no-referrer" />}
  </div>;
}
