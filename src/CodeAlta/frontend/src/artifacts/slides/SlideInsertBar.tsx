import { useState } from "react";
import { Button, Card, Divider, Menu, MenuItem, PopoverNext, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";

export type SlideInsertKind = "text" | "heading" | "image" | "shape" | "table" | "chart" | "video" | "svg" | "math" | "shader" | "callout";

export type SlideInsertBarProps = Readonly<{
  slideId: string;
  busy?: boolean;
  onInsert: (kind: SlideInsertKind) => void | Promise<void>;
  onComment?: () => void;
  onAskAi?: () => void;
}>;

/**
 * Floating bottom Blueprint v6 quick-insert pill bar (`z-index < 20`) docked over the focused 16:9 slide canvas.
 * Provides one-click insertion of Markdown blocks, frames, media, SVG diagrams, math, and animated shader backdrops.
 */
export function SlideInsertBar({
  slideId,
  busy = false,
  onInsert,
  onComment,
  onAskAi,
}: SlideInsertBarProps) {
  const [moreOpen, setMoreOpen] = useState(false);

  const run = (kind: SlideInsertKind) => {
    setMoreOpen(false);
    void onInsert(kind);
  };

  return (
    <Card
      className="stage-floating-toolbar slides-insert-bar"
      elevation={2}
      role="toolbar"
      aria-label={`Insert on slide ${slideId}`}
      style={{ maxWidth: "calc(100% - 16px)", overflowX: "auto", scrollbarWidth: "none" }}
    >
      <div className="slides-insert-group" style={{ flexWrap: "nowrap", whiteSpace: "nowrap" }}>
        <Tooltip content="Insert text block" placement="top">
          <Button size="small" minimal disabled={busy} icon={<AppIcon name="fileText" size={13} />} onClick={() => run("text")}>
            Text
          </Button>
        </Tooltip>
        <Tooltip content="Insert image" placement="top">
          <Button size="small" minimal disabled={busy} icon={<AppIcon name="fileImage" size={13} />} onClick={() => run("image")}>
            Image
          </Button>
        </Tooltip>
        <Tooltip content="Insert positioned shape/callout frame" placement="top">
          <Button size="small" minimal disabled={busy} icon={<AppIcon name="canvases" size={13} />} onClick={() => run("shape")}>
            Shape
          </Button>
        </Tooltip>
        <Tooltip content="Insert pipe table" placement="top">
          <Button size="small" minimal disabled={busy} icon={<AppIcon name="grid" size={13} />} onClick={() => run("table")}>
            Table
          </Button>
        </Tooltip>

        <PopoverNext
          isOpen={moreOpen}
          onInteraction={setMoreOpen}
          placement="top"
          arrow={false}
          content={
            <Menu>
              <MenuItem icon={<AppIcon name="edit" size={13} />} text="Heading" onClick={() => run("heading")} />
              <MenuItem icon={<AppIcon name="notes" size={13} />} text="Callout frame" onClick={() => run("callout")} />
              <MenuItem icon={<AppIcon name="play" size={13} />} text="Video clip" onClick={() => run("video")} />
              <MenuItem icon={<AppIcon name="grid" size={13} />} text="Data chart" onClick={() => run("chart")} />
              <MenuItem icon={<AppIcon name="palette" size={13} />} text="Inline SVG diagram" onClick={() => run("svg")} />
              <MenuItem icon={<AppIcon name="sigma" size={13} />} text="KaTeX Math" onClick={() => run("math")} />
              <MenuItem icon={<AppIcon name="whatsNew" size={13} />} text="Animated shader background" onClick={() => run("shader")} />
            </Menu>
          }
        >
          <Button size="small" minimal disabled={busy} icon={<AppIcon name="plus" size={13} />} aria-label="More block types">
            More
          </Button>
        </PopoverNext>

        {(onComment || onAskAi) && <Divider />}

        {onComment && (
          <Tooltip content="Comment on this slide" placement="top">
            <Button size="small" minimal disabled={busy} icon={<AppIcon name="chat" size={13} />} onClick={onComment}>
              Comment
            </Button>
          </Tooltip>
        )}
        {onAskAi && (
          <Tooltip content="Edit this slide with AI side by side" placement="top">
            <Button size="small" minimal intent="primary" disabled={busy} icon={<AppIcon name="whatsNew" size={13} />} onClick={onAskAi}>
              Ask AI
            </Button>
          </Tooltip>
        )}
      </div>
    </Card>
  );
}
