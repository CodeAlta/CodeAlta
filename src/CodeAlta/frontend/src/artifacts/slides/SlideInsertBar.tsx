import { useEffect, useRef, useState } from "react";
import { Button, Card, Divider, Menu, MenuItem, PopoverNext, Tooltip } from "@blueprintjs/core";
import { AppIcon, type IconName } from "../../AppIcon";

export type SlideInsertKind = "text" | "heading" | "image" | "shape" | "table" | "chart" | "video" | "svg" | "shader" | "callout";

export type SlideInsertBarProps = Readonly<{
  slideId: string;
  busy?: boolean;
  onInsert: (kind: SlideInsertKind) => void | Promise<void>;
  onComment?: () => void;
  onAskAi?: () => void;
}>;

/** The stage width under which the bar keeps its icons and drops their labels. */
export const insertBarCompactWidth = 600;

const primary: readonly Readonly<{ kind: SlideInsertKind; label: string; icon: IconName; hint: string }>[] = [
  { kind: "text", label: "Text", icon: "fileText", hint: "Add a paragraph" },
  { kind: "image", label: "Image", icon: "fileImage", hint: "Add a picture: it shows a placeholder until its file is under assets/" },
  { kind: "shape", label: "Frame", icon: "canvases", hint: "Add a frame you place anywhere on the slide" },
  { kind: "table", label: "Table", icon: "grid", hint: "Add a table" },
];

/**
 * Floating quick-insert bar docked at the bottom of the focused slide: one click adds a block to the slide, then the
 * Elements tab of the inspector edits it. Its labels leave when the stage is narrow; the icons and their tooltips stay.
 */
export function SlideInsertBar({
  slideId,
  busy = false,
  onInsert,
  onComment,
  onAskAi,
}: SlideInsertBarProps) {
  const [moreOpen, setMoreOpen] = useState(false);
  const [compact, setCompact] = useState(false);
  const barRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    const stage = barRef.current?.parentElement;
    if (!stage) return;
    const measure = () => setCompact(stage.clientWidth < insertBarCompactWidth);
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(stage);
    return () => observer.disconnect();
  }, []);

  const run = (kind: SlideInsertKind) => {
    setMoreOpen(false);
    void onInsert(kind);
  };

  return (
    <Card
      ref={barRef}
      className="stage-floating-toolbar slides-insert-bar"
      elevation={2}
      role="toolbar"
      aria-label={`Insert on slide ${slideId}`}
      data-compact={compact || undefined}
    >
      <div className="slides-insert-group">
        {primary.map(item => (
          <Tooltip key={item.kind} content={item.hint} placement="top">
            <Button size="small" variant="minimal" disabled={busy} icon={<AppIcon name={item.icon} size={13} />} aria-label={item.label} onClick={() => run(item.kind)}>
              <span className="slides-insert-label">{item.label}</span>
            </Button>
          </Tooltip>
        ))}

        <PopoverNext
          isOpen={moreOpen}
          onInteraction={setMoreOpen}
          placement="top"
          arrow={false}
          content={
            <Menu>
              <MenuItem icon={<AppIcon name="edit" size={13} />} text="Heading" onClick={() => run("heading")} />
              <MenuItem icon={<AppIcon name="notes" size={13} />} text="Callout frame" onClick={() => run("callout")} />
              <MenuItem icon={<AppIcon name="grid" size={13} />} text="Data chart" onClick={() => run("chart")} />
              <MenuItem icon={<AppIcon name="palette" size={13} />} text="SVG diagram" onClick={() => run("svg")} />
              <MenuItem icon={<AppIcon name="play" size={13} />} text="Video" onClick={() => run("video")} />
              <MenuItem icon={<AppIcon name="whatsNew" size={13} />} text="Animated background" onClick={() => run("shader")} />
            </Menu>
          }
        >
          <Button size="small" variant="minimal" disabled={busy} icon={<AppIcon name="plus" size={13} />} aria-label="More blocks">
            <span className="slides-insert-label">More</span>
          </Button>
        </PopoverNext>

        {(onComment || onAskAi) && <Divider />}

        {onComment && (
          <Tooltip content="Comment on this slide" placement="top">
            <Button size="small" variant="minimal" disabled={busy} icon={<AppIcon name="chat" size={13} />} aria-label="Comment" onClick={onComment}>
              <span className="slides-insert-label">Comment</span>
            </Button>
          </Tooltip>
        )}
        {onAskAi && (
          <Tooltip content="Change this slide with an agent, beside the deck" placement="top">
            <Button size="small" variant="minimal" intent="primary" disabled={busy} icon={<AppIcon name="whatsNew" size={13} />} aria-label="Ask AI" onClick={onAskAi}>
              <span className="slides-insert-label">Ask AI</span>
            </Button>
          </Tooltip>
        )}
      </div>
    </Card>
  );
}
