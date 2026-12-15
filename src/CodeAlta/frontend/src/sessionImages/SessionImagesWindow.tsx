import { useEffect, useLayoutEffect, useMemo, useRef, useState, type RefObject } from "react";
import { Button, InputGroup, NonIdealState, SegmentedControl, Spinner } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { AppWindowSurface } from "../AppWindow";
import { isDialogBackdrop } from "../dialogBackdrop";
import { useShellLanguage } from "../shellLanguage";
import { TimelineImageViewer } from "../TimelineImageStrip";
import type { TimelineImageReader, TimelineImageSource } from "../timelineImages";
import type { WindowSize } from "../windowGeometry";
import { filterSessionImages, groupSessionImagesByDay, sessionImageSource, thumbnailUrl, type SessionImage, type SessionImageFilter,
  type SessionImageList } from "./sessionImages";

const filters: readonly SessionImageFilter[] = ["all", "user", "tools"];
const filterLabels = { all: "All", user: "Pasted", tools: "From tools" } as const;
const minimumSize: WindowSize = { width: 420, height: 320 };

/**
 * The window of every image of a session: the images its user gave and those its tools gave the model, newest first
 * and by day, narrowed by a filter and a search. An image opens the image viewer, which goes from one image to the
 * next across the messages and goes to the message of an image. The window keeps small copies of the images it shows,
 * never the images themselves.
 */
export function SessionImagesWindow({ title, list, read, onReveal, onClose }: {
  /** The title of the session. */
  title: string;
  /** Lists the images of the session; called when the window opens and by Retry. */
  list: () => Promise<SessionImageList>;
  /** Reads the images of the records of the session. */
  read: TimelineImageReader;
  /** Goes to the message or tool result of the journal offset: the window is closed first. */
  onReveal: (offset: string) => void;
  onClose: () => void;
}) {
  const { t, locale } = useShellLanguage();
  const dialog = useRef<HTMLDialogElement>(null);
  const close = useRef<HTMLButtonElement>(null);
  const grid = useRef<HTMLDivElement>(null);
  const [state, setState] = useState<SessionImageList | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [filter, setFilter] = useState<SessionImageFilter>("all");
  const [query, setQuery] = useState("");
  const [viewing, setViewing] = useState<number | null>(null);
  // The small copies of the images shown, by record and index: they stay while the window is open.
  const thumbnails = useRef(new Map<string, string>());
  useLayoutEffect(() => {
    const element = dialog.current!;
    element.showModal(); close.current?.focus();
    return () => { if (element.open) element.close(); };
  }, []);
  useEffect(() => {
    let active = true;
    setState(null);
    void list().then(value => { if (active) setState(value); });
    return () => { active = false; };
  }, [attempt]);
  const images = state?.status === "ok" ? state.images : [];
  const shown = useMemo(() => filterSessionImages(images, filter, query), [images, filter, query]);
  const days = useMemo(() => groupSessionImagesByDay(shown), [shown]);
  const viewer = useMemo(() => sessionImageSource(shown, read), [shown, read]);
  const counts = useMemo(() => ({ all: images.length, user: images.filter(image => image.fromUser).length, tools: images.filter(image => !image.fromUser).length }), [images]);
  const dayFormat = useMemo(() => new Intl.DateTimeFormat(locale, { dateStyle: "full" }), [locale]);
  const timeFormat = useMemo(() => new Intl.DateTimeFormat(locale, { hour: "2-digit", minute: "2-digit" }), [locale]);
  const windowTitle = t("Images of {title}", { title });
  function reveal(offset: string) {
    setViewing(null);
    onClose();
    onReveal(offset);
  }
  let position = 0;
  return <dialog ref={dialog} className="app-dialog session-images-dialog" aria-label={windowTitle}
    onClick={event => { event.stopPropagation(); if (isDialogBackdrop(event)) onClose(); }}
    // Effect replay can reopen the element before cleanup's queued close event arrives.
    onClose={event => { if (!event.currentTarget.open) onClose(); }} onCancel={event => { event.preventDefault(); onClose(); }}
    onKeyDown={event => event.stopPropagation()}>
    <AppWindowSurface storageKey="codealta.desktop.window.session-images.v1" title={windowTitle} minimumSize={minimumSize}
      preferredSize={viewport => ({ width: Math.min(1100, Math.floor(viewport.width * 0.8)), height: Math.floor(viewport.height * 0.8) })}
      onClose={onClose} closeLabel={t("Close")} closeRef={close}>
      <div className="session-images">
        <div className="session-images-toolbar">
          <InputGroup className="session-images-search" type="search" size="small" leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />}
            value={query} placeholder={t("Search images")} aria-label={t("Search images")} disabled={state?.status !== "ok"}
            onChange={event => setQuery(event.target.value)} />
          <SegmentedControl size="small" aria-label={t("Kind of image")} value={filter} onValueChange={value => setFilter(value as SessionImageFilter)}
            options={filters.map(value => ({ value, label: `${t(filterLabels[value])} ${counts[value]}` }))} />
        </div>
        {state?.status === "ok" && state.truncated && <p className="session-images-note">{t("Only the newest 2,000 images are shown.")}</p>}
        <div className="session-images-grid" ref={grid}>
          {!state ? <div className="session-images-loading"><Spinner size={24} /></div>
            : state.status === "failed" ? <NonIdealState icon={<AppIcon name="imageOff" size={40} />} title={t("The images of this session could not be read.")}
              action={<Button size="small" text={t("Retry")} onClick={() => setAttempt(value => value + 1)} />} />
            : images.length === 0 ? <NonIdealState icon={<AppIcon name="images" size={40} />} title={t("This session has no images.")}
              description={t("Images you paste into a prompt and images tools show the model appear here.")} />
            : shown.length === 0 ? <NonIdealState icon={<AppIcon name="search" size={40} />} title={t("No image matches.")} />
            : days.map(day => <section key={day.day} className="session-images-day" aria-label={dayFormat.format(new Date(day.images[0].timestamp))}>
              <h3>{dayFormat.format(new Date(day.images[0].timestamp))}</h3>
              <div className="session-images-tiles">
                {day.images.map(image => {
                  const at = position++;
                  return <SessionImageTile key={`${image.offset}:${image.index}`} image={image} source={viewer.source} at={at} root={grid}
                    thumbnails={thumbnails.current} time={timeFormat.format(new Date(image.timestamp))} onOpen={() => setViewing(at)} />;
                })}
              </div>
            </section>)}
        </div>
      </div>
    </AppWindowSurface>
    {viewing !== null && viewing < viewer.images.length && <TimelineImageViewer images={viewer.images} source={viewer.source} index={viewing} initialSize={null}
      onIndex={setViewing} onClose={() => { setViewing(null); requestAnimationFrame(() => grid.current?.querySelector<HTMLElement>(`[data-at="${viewing}"]`)?.focus()); }}
      reveal={{ label: t("Go to message"), onReveal: () => reveal(shown[viewing].offset) }} />}
  </dialog>;
}

// One image of the grid: its small copy, made when the tile scrolls into view, with its time, and where it comes from.
function SessionImageTile({ image, source, at, root, thumbnails, time, onOpen }: { image: SessionImage; source: TimelineImageSource; at: number;
  root: RefObject<HTMLDivElement | null>; thumbnails: Map<string, string>; time: string; onOpen: () => void }) {
  const { t } = useShellLanguage();
  const tile = useRef<HTMLButtonElement>(null);
  const key = `${image.offset}:${image.index}`;
  const [url, setUrl] = useState<string | null | undefined>(() => thumbnails.get(key));
  const [visible, setVisible] = useState(() => typeof IntersectionObserver === "undefined");
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (visible || !tile.current) return;
    const observer = new IntersectionObserver(entries => { if (entries.some(entry => entry.isIntersecting)) setVisible(true); },
      { root: root.current, rootMargin: "200px" });
    observer.observe(tile.current);
    return () => observer.disconnect();
  }, [visible]);
  useEffect(() => {
    if (!visible || url) return;
    let active = true;
    void source.load(at).then(async state => {
      if (!active) return;
      if (state.status !== "ready") { setUrl(null); return; }
      const small = await thumbnailUrl(state.url);
      thumbnails.set(key, small);
      if (active) setUrl(small);
    }, () => { if (active) setUrl(null); });
    return () => { active = false; };
  }, [visible, key, attempt]);
  const origin = image.fromUser ? t("Pasted") : image.tool ?? t("Tool");
  return <button ref={tile} type="button" className="session-image-tile" data-at={at} data-state={url ? "ready" : url === null ? "failed" : "loading"}
    title={`${image.title}\n${origin} · ${time}`} aria-label={`${image.title}, ${origin}, ${time}`} aria-haspopup="dialog"
    onClick={() => { if (url === null) { setUrl(undefined); setAttempt(value => value + 1); } else onOpen(); }}>
    <span className="session-image-picture">
      {url ? <img src={url} alt="" draggable={false} /> : url === null ? <AppIcon name="imageOff" size={20} /> : <span className="session-image-placeholder" aria-hidden="true" />}
    </span>
    <span className="session-image-caption">
      <AppIcon name={image.fromUser ? "user" : "tool"} size={12} />
      <span className="session-image-title">{image.title}</span>
      <span className="session-image-time">{time}</span>
    </span>
  </button>;
}
