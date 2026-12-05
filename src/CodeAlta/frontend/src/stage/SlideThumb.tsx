import { useEffect, useRef, useState } from "react";
import { buildSlideThumbnailSvgDataUri } from "./SlideThumbnailCache";

/** The most thumbnails that show the compiled slide at once; the others keep their placeholder until one leaves. */
export const maximumLiveSlideThumbs = 64;

const liveThumbs = new Set<symbol>();
const budgetFreed = new EventTarget();

/** Takes one of the live places for a thumbnail; false when all are taken. */
export function acquireLiveSlideThumb(owner: symbol): boolean {
  if (liveThumbs.has(owner)) return true;
  if (liveThumbs.size >= maximumLiveSlideThumbs) return false;
  liveThumbs.add(owner);
  return true;
}

/** Gives the place of a thumbnail back, and tells the ones that wait. */
export function releaseLiveSlideThumb(owner: symbol): void {
  if (liveThumbs.delete(owner)) budgetFreed.dispatchEvent(new Event("freed"));
}

export type SlideThumbProps = Readonly<{
  slide: Readonly<{
    title: string;
    width: number;
    height: number;
    layout?: string | null;
    section?: string | null;
    skipped?: boolean;
    mode?: string | null;
    thumbnailKey?: string | null;
  }>;
  /** Address of the compiled slide document; null shows the placeholder only. */
  src: string | null;
  className?: string;
}>;

/**
 * The picture of a slide in the filmstrip, the sorter and the speaker console: the compiled slide itself, scaled down
 * in a frame that runs no script (no animation, no shader, nothing to answer), over a drawn placeholder that shows
 * until the frame has loaded. Only thumbnails near the visible part of their list are mounted, and at most
 * {@link maximumLiveSlideThumbs} at once, so a deck of hundreds of slides never loads hundreds of documents.
 */
export function SlideThumb({ slide, src, className }: SlideThumbProps) {
  const boxRef = useRef<HTMLDivElement>(null);
  const owner = useRef(Symbol("slide-thumb"));
  const [near, setNear] = useState(false);
  const [live, setLive] = useState(false);
  const [width, setWidth] = useState(0);
  const [loadedSrc, setLoadedSrc] = useState<string | null>(null);

  useEffect(() => {
    const box = boxRef.current;
    if (!box) return;
    const measure = () => setWidth(box.clientWidth);
    measure();
    const resized = new ResizeObserver(measure);
    resized.observe(box);
    const seen = new IntersectionObserver(entries => {
      const entry = entries.at(-1);
      if (entry) setNear(entry.isIntersecting);
    }, { rootMargin: "240px" });
    seen.observe(box);
    return () => { resized.disconnect(); seen.disconnect(); };
  }, []);

  useEffect(() => {
    if (!near || !src) { setLive(false); return; }
    const id = owner.current;
    const take = () => { if (acquireLiveSlideThumb(id)) setLive(true); };
    take();
    budgetFreed.addEventListener("freed", take);
    return () => {
      budgetFreed.removeEventListener("freed", take);
      releaseLiveSlideThumb(id);
    };
  }, [near, src]);

  const frameKey = `${src ?? ""}#${slide.thumbnailKey ?? ""}`;
  const scale = width > 0 ? width / Math.max(1, slide.width) : 0;
  return (
    <div
      ref={boxRef}
      className={className ? `stage-slide-thumb ${className}` : "stage-slide-thumb"}
      style={{ aspectRatio: `${slide.width} / ${slide.height}`, backgroundImage: `url("${buildSlideThumbnailSvgDataUri(slide)}")` }}
      data-live={live && loadedSrc === frameKey ? true : undefined}
      aria-hidden="true"
    >
      {live && src && scale > 0 && (
        <iframe
          key={frameKey}
          src={src}
          title=""
          tabIndex={-1}
          sandbox=""
          allow=""
          referrerPolicy="no-referrer"
          style={{ width: slide.width, height: slide.height, transform: `scale(${scale})` }}
          onLoad={() => setLoadedSrc(frameKey)}
        />
      )}
    </div>
  );
}
