import { useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type KeyboardEvent, type RefObject } from "react";
import { Button, InputGroup, NonIdealState, SegmentedControl, Spinner } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { AppWindowSurface } from "../AppWindow";
import { isDialogBackdrop } from "../dialogBackdrop";
import { MeasuredSlider } from "../MeasuredSlider";
import { fileIcon } from "../PromptImageAttachments";
import { SessionTabMenu } from "../SessionTabMenu";
import { revealLabel } from "../SettingsFileLocation";
import { useShellLanguage } from "../shellLanguage";
import { TimelineImageViewer } from "../TimelineImageStrip";
import type { TimelineImageReader, TimelineImageSource } from "../timelineImages";
import type { WindowSize } from "../windowGeometry";
import { attachmentMatches, fileTypeLabel, filterSessionAttachments, groupSessionAttachmentsByDay, readTileSize, sessionImageSource, steppedTileSize,
  thumbnailUrl, thumbnailWidthFor, tileSizes, writeTileSize, type SessionAttachment, type SessionAttachmentFilter, type SessionAttachmentList } from "./sessionAttachments";

const filters: readonly SessionAttachmentFilter[] = ["all", "pasted", "tools", "files"];
const filterLabels = { all: "All", pasted: "Pasted", tools: "From tools", files: "Files" } as const;
const minimumSize: WindowSize = { width: 420, height: 320 };

/**
 * The window of every attachment of a session: the images its user gave and those its tools gave the model, and the
 * files attached to its prompts, newest first and by day, narrowed by a filter and a search. An image opens the image
 * viewer, which goes from one image to the next across the messages and goes to the message of an image; a file offers
 * its message and its place in the file manager. The window keeps small copies of the images it shows, never the images
 * themselves. The size of its tiles is set with a slider, Ctrl or Cmd with + and −, or with the wheel, and kept for the
 * next window.
 */
export function SessionAttachmentsWindow({ title, list, read, platform, onRevealFile, onReveal, onClose }: {
  /** The title of the session. */
  title: string;
  /** Lists the attachments of the session; called when the window opens and by Retry. */
  list: (signal: AbortSignal) => Promise<SessionAttachmentList>;
  /** Reads the images of the records of the session. */
  read: TimelineImageReader;
  /** The system of the host, which names its file manager; null when the window opens none. */
  platform: string | null;
  /** Shows a file in the file manager; it answers whether it could. */
  onRevealFile: (attachment: SessionAttachment) => Promise<boolean>;
  /** Goes to the message or tool result of the journal offset: the window is closed first. */
  onReveal: (offset: string) => void;
  onClose: () => void;
}) {
  const { t, locale } = useShellLanguage();
  const dialog = useRef<HTMLDialogElement>(null);
  const close = useRef<HTMLButtonElement>(null);
  const grid = useRef<HTMLDivElement>(null);
  const [state, setState] = useState<SessionAttachmentList | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [filter, setFilter] = useState<SessionAttachmentFilter>("all");
  const [query, setQuery] = useState("");
  const [viewing, setViewing] = useState<number | null>(null);
  const [menu, setMenu] = useState<{ attachment: SessionAttachment; anchor: HTMLElement } | null>(null);
  const [notice, setNotice] = useState("");
  const revealAttempt = useRef(0);
  // Keep the most recent small copies across filter changes. Off-screen tiles release their own URLs.
  const thumbnails = useRef(new Map<string, Thumbnail>());
  const [tileSize, setTileSize] = useState(() => readTileSize());
  useEffect(() => { writeTileSize(tileSize); }, [tileSize]);
  // Ctrl or Cmd with the wheel over the grid changes the size of the tiles, as a zoom: one step for a notch of the wheel.
  useEffect(() => {
    const element = grid.current;
    if (!element) return;
    let travel = 0;
    const wheel = (event: WheelEvent) => {
      if (!event.ctrlKey && !event.metaKey) return;
      event.preventDefault();
      travel += event.deltaY;
      if (Math.abs(travel) < 40) return;
      const step = travel < 0 ? 1 : -1;
      travel = 0;
      setTileSize(size => steppedTileSize(size, step));
    };
    element.addEventListener("wheel", wheel, { passive: false });
    return () => element.removeEventListener("wheel", wheel);
  }, []);
  const imageWidth = thumbnailWidthFor(tileSize);
  useLayoutEffect(() => {
    const element = dialog.current!;
    element.showModal(); close.current?.focus();
    return () => { if (element.open) element.close(); };
  }, []);
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    setState(null);
    // Start after StrictMode's setup/cleanup replay, not once for each setup.
    queueMicrotask(async () => {
      if (signal.aborted) return;
      try {
        const value = await list(signal);
        if (!signal.aborted) setState(value);
      } catch {
        if (!signal.aborted) setState({ status: "failed", reason: "read_failed" });
      }
    });
    return () => controller.abort();
  }, [attempt]);
  const attachments = state?.status === "ok" ? state.attachments : [];
  const shown = useMemo(() => filterSessionAttachments(attachments, filter, query), [attachments, filter, query]);
  const days = useMemo(() => groupSessionAttachmentsByDay(shown), [shown]);
  const viewer = useMemo(() => sessionImageSource(shown, read), [shown, read]);
  const counts = useMemo(() => Object.fromEntries(filters.map(value => [value, attachments.filter(attachment => attachmentMatches(attachment, value)).length])) as Record<SessionAttachmentFilter, number>,
    [attachments]);
  const dayFormat = useMemo(() => new Intl.DateTimeFormat(locale, { dateStyle: "full" }), [locale]);
  const timeFormat = useMemo(() => new Intl.DateTimeFormat(locale, { hour: "2-digit", minute: "2-digit" }), [locale]);
  const windowTitle = t("Attachments of {title}", { title });
  const revealText = state?.status === "ok" && state.canReveal ? revealLabel(platform) : null;
  function reveal(offset: string) {
    setViewing(null);
    onClose();
    onReveal(offset);
  }
  async function revealFile(attachment: SessionAttachment) {
    const request = ++revealAttempt.current;
    setNotice("");
    const revealed = await onRevealFile(attachment).catch(() => false);
    if (!revealed && request === revealAttempt.current) setNotice(t("The file could not be shown."));
  }
  let position = 0;
  return <dialog ref={dialog} className="app-dialog session-attachments-dialog" aria-label={windowTitle}
    onClick={event => { event.stopPropagation(); if (isDialogBackdrop(event)) onClose(); }}
    // Effect replay can reopen the element before cleanup's queued close event arrives.
    onClose={event => { if (!event.currentTarget.open) onClose(); }} onCancel={event => { event.preventDefault(); if (menu) setMenu(null); else onClose(); }}
    onKeyDown={event => {
      event.stopPropagation();
      // Ctrl or Cmd with + or − changes the size of the tiles; 0 gives them their first size.
      if (!(event.ctrlKey || event.metaKey) || event.altKey || event.nativeEvent.isComposing) return;
      const step = event.key === "+" || event.key === "=" ? 1 : event.key === "-" ? -1 : event.key === "0" ? 0 : null;
      if (step === null) return;
      event.preventDefault();
      setTileSize(size => step === 0 ? tileSizes.initial : steppedTileSize(size, step));
    }}>
    <AppWindowSurface storageKey="codealta.desktop.window.session-attachments.v1" title={windowTitle} minimumSize={minimumSize}
      preferredSize={viewport => ({ width: Math.min(1100, Math.floor(viewport.width * 0.8)), height: Math.floor(viewport.height * 0.8) })}
      onClose={onClose} closeLabel={t("Close")} closeRef={close}>
      <div className="session-attachments">
        <div className="session-attachments-toolbar">
          <InputGroup className="session-attachments-search" type="search" size="small" leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />}
            value={query} placeholder={t("Search attachments")} aria-label={t("Search attachments")} disabled={state?.status !== "ok"}
            onChange={event => { setMenu(null); setQuery(event.target.value); }} />
          <SegmentedControl size="small" aria-label={t("Kind of attachment")} value={filter} onValueChange={value => { setMenu(null); setFilter(value as SessionAttachmentFilter); }}
            options={filters.map(value => ({ value, label: `${t(filterLabels[value])} ${counts[value]}` }))} />
          <div className="session-attachments-size" title={t("Size of the tiles (Ctrl or Cmd with + and −, or the wheel)")}>
            <AppIcon name="grid" size={14} />
            <MeasuredSlider className="session-attachments-slider" min={tileSizes.minimum} max={tileSizes.maximum} stepSize={tileSizes.step} labelRenderer={false}
              value={tileSize} onChange={setTileSize} handleHtmlProps={{ "aria-label": t("Size of the tiles") }} />
          </div>
        </div>
        {state?.status === "ok" && state.truncated && <p className="session-attachments-note">{t("Only the newest 2,000 attachments are shown.")}</p>}
        {notice && <p className="session-attachments-note" role="alert">{notice}</p>}
        <div className="session-attachments-grid" ref={grid} style={{ "--session-attachment-size": `${tileSize}px` } as CSSProperties}>
          {!state ? <div className="session-attachments-loading"><Spinner size={24} /></div>
            : state.status === "failed" ? <NonIdealState icon={<AppIcon name="imageOff" size={40} />} title={t("The attachments of this session could not be read.")}
              action={<Button size="small" text={t("Retry")} onClick={() => { setNotice(""); setAttempt(value => value + 1); }} />} />
            : attachments.length === 0 ? <NonIdealState icon={<AppIcon name="attach" size={40} />} title={t("This session has no attachments.")}
              description={t("Images and files you attach to a prompt, and images tools show the model, appear here.")} />
            : shown.length === 0 ? <NonIdealState icon={<AppIcon name="search" size={40} />} title={t("No attachment matches.")} />
            : days.map(day => <section key={`${day.day}:${day.attachments[0].offset}`} className="session-attachments-day" aria-label={dayFormat.format(new Date(day.attachments[0].timestamp))}>
              <h3>{dayFormat.format(new Date(day.attachments[0].timestamp))}</h3>
              <div className="session-attachments-tiles">
                {day.attachments.map(attachment => {
                  const at = position++;
                  const time = timeFormat.format(new Date(attachment.timestamp));
                  const key = `${attachment.kind}:${attachment.offset}:${attachment.index}`;
                  return attachment.kind === "image"
                    ? <SessionImageTile key={key} attachment={attachment} source={viewer.source} at={viewer.positions[at]} root={grid} width={imageWidth}
                      thumbnails={thumbnails.current} time={time} onOpen={() => setViewing(viewer.positions[at])} />
                    : <SessionFileTile key={key} attachment={attachment} time={time} open={menu?.attachment === attachment}
                      onOpen={anchor => setMenu({ attachment, anchor })} />;
                })}
              </div>
            </section>)}
        </div>
      </div>
    </AppWindowSurface>
    {viewing !== null && viewing < viewer.images.length && <TimelineImageViewer images={viewer.images} source={viewer.source} index={viewing} initialSize={null}
      onIndex={setViewing} onClose={() => { setViewing(null); requestAnimationFrame(() => grid.current?.querySelector<HTMLElement>(`[data-image-at="${viewing}"]`)?.focus()); }}
      reveal={{ label: t("Go to message"), onReveal: () => reveal(shown[viewer.positions.indexOf(viewing)].offset) }} />}
    {/* The menu is placed in the dialog: outside it, it would be under the modal layer. */}
    {menu && dialog.current && <SessionTabMenu anchor={menu.anchor} container={dialog.current} title={menu.attachment.title} current={() => true}
      onClose={() => queueMicrotask(() => setMenu(value => value === menu ? null : value))}
      items={[
        { key: "message", label: t("Go to message"), icon: "locate", onSelect: () => reveal(menu.attachment.offset) },
        ...(revealText ? [{ key: "reveal", label: t(revealText), icon: "folder" as const, onSelect: () => void revealFile(menu.attachment) }] : []),
      ]} />}
  </dialog>;
}

// Activate on release like the timeline cards. Otherwise the newly focused Blueprint Close button
// receives the tile's Enter keyup and immediately closes the viewer.
const tileKeys = {
  onKeyDown(event: KeyboardEvent<HTMLButtonElement>) {
    if (event.key === "Enter") event.preventDefault();
  },
  onKeyUp(event: KeyboardEvent<HTMLButtonElement>) {
    if (event.key === "Enter" && !event.defaultPrevented && !event.repeat && !event.nativeEvent.isComposing && event.nativeEvent.keyCode !== 229)
      event.currentTarget.click();
  },
};

/** A small copy of an image and the width it was made for. */
type Thumbnail = Readonly<{ url: string; width: number }>;

// One image of the grid: its small copy, made when the tile scrolls into view and again, sharper, when the tiles grow past
// it, with its time, and where it comes from.
function SessionImageTile({ attachment, source, at, root, width, thumbnails, time, onOpen }: { attachment: SessionAttachment; source: TimelineImageSource; at: number;
  root: RefObject<HTMLDivElement | null>; width: number; thumbnails: Map<string, Thumbnail>; time: string; onOpen: () => void }) {
  const { t } = useShellLanguage();
  const tile = useRef<HTMLButtonElement>(null);
  const key = `${attachment.offset}:${attachment.index}`;
  const [url, setUrl] = useState<string | null>();
  const [visible, setVisible] = useState(() => typeof IntersectionObserver === "undefined");
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (!tile.current || typeof IntersectionObserver === "undefined") return;
    const observer = new IntersectionObserver(entries => setVisible(entries[entries.length - 1].isIntersecting),
      { root: root.current, rootMargin: "200px" });
    observer.observe(tile.current);
    return () => observer.disconnect();
  }, [root]);
  useEffect(() => {
    if (!visible) { setUrl(undefined); return; }
    if (url === null) return;
    const known = thumbnails.get(key);
    if (known && known.width >= width) { if (url !== known.url) setUrl(known.url); return; }
    let active = true;
    // A copy too small for the tile stays shown until the sharper one is made.
    void source.load(at).then(async state => {
      if (!active) return;
      if (state.status !== "ready") { if (!url) setUrl(null); return; }
      const small = await thumbnailUrl(state.url, width);
      if (!active) return;
      if (!small) { if (!url) setUrl(null); return; }
      if ((thumbnails.get(key)?.width ?? 0) < width) {
        thumbnails.set(key, { url: small, width });
        if (thumbnails.size > 64) thumbnails.delete(thumbnails.keys().next().value!);
      }
      setUrl(thumbnails.get(key)?.url ?? small);
    }, () => { if (active && !url) setUrl(null); });
    return () => { active = false; };
  }, [visible, key, source, at, attempt, width, url === null]);
  const origin = attachment.fromUser ? t("Pasted") : attachment.tool ?? t("Tool");
  const label = `${attachment.title}, ${origin}, ${time}`;
  return <button ref={tile} type="button" {...tileKeys} className="session-attachment-tile" data-kind="image" data-image-at={at} data-state={url ? "ready" : url === null ? "failed" : "loading"}
    title={`${attachment.title}\n${origin} · ${time}`} aria-label={url === null ? `${t("Retry")}: ${label}` : label} aria-haspopup={url === null ? undefined : "dialog"}
    onClick={() => { if (url === null) { setUrl(undefined); setAttempt(value => value + 1); } else onOpen(); }}>
    <span className="session-attachment-picture">
      {url ? <img src={url} alt="" draggable={false} /> : url === null ? <AppIcon name="imageOff" size={20} /> : <span className="session-attachment-placeholder" aria-hidden="true" />}
    </span>
    <span className="session-attachment-caption">
      <AppIcon name={attachment.fromUser ? "user" : "tool"} size={12} />
      <span className="session-attachment-title">{attachment.title}</span>
      <span className="session-attachment-time">{time}</span>
    </span>
  </button>;
}

// One file of the grid: the icon and the short name of its type, its name and its time. It opens the menu of the file.
function SessionFileTile({ attachment, time, open, onOpen }: { attachment: SessionAttachment; time: string; open: boolean; onOpen: (anchor: HTMLElement) => void }) {
  const { t } = useShellLanguage();
  const type = fileTypeLabel(attachment.mediaType);
  return <button type="button" {...tileKeys} className="session-attachment-tile" data-kind="file" title={`${attachment.title}\n${[attachment.mediaType, time].filter(Boolean).join(" · ")}`}
    aria-label={`${attachment.title}, ${t("File")}, ${time}`} aria-haspopup="menu" aria-expanded={open} onClick={event => onOpen(event.currentTarget)}>
    <span className="session-attachment-picture session-attachment-file">
      <AppIcon name={fileIcon(attachment.mediaType)} size={36} />
      {type && <span className="session-attachment-type">{type}</span>}
    </span>
    <span className="session-attachment-caption">
      <AppIcon name="attach" size={12} />
      <span className="session-attachment-title">{attachment.title}</span>
      <span className="session-attachment-time">{time}</span>
    </span>
  </button>;
}
