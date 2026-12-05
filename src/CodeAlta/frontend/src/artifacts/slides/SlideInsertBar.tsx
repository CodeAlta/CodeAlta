import { useState } from "react";
import { Button, Card, Divider, Menu, MenuItem, PopoverNext, Tooltip } from "@blueprintjs/core";
import { AppIcon, type IconName } from "../../AppIcon";

export type SlideInsertKind = "text" | "heading" | "image" | "shape" | "table" | "chart" | "video" | "svg" | "shader" | "callout";

export type SlideInsertBarProps = Readonly<{
  slideId: string;
  busy?: boolean;
  editingMarkdown?: boolean;
  onInsert: (kind: SlideInsertKind) => void | Promise<void>;
  onToggleMarkdown?: () => void;
  onOpenFullMarkdown?: () => void;
  onComment?: () => void;
  onAskAi?: () => void;
}>;

/** The blocks the bar adds with one click: what each is called (its accessible name) and what its tooltip says. */
export const insertBarItems: readonly Readonly<{ kind: SlideInsertKind; label: string; icon: IconName; hint: string }>[] = [
  { kind: "text", label: "Text", icon: "fileText", hint: "Text — add a paragraph" },
  { kind: "image", label: "Image", icon: "fileImage", hint: "Image — choose an image file to insert" },
  { kind: "shape", label: "Frame", icon: "window", hint: "Frame — a block you place anywhere on the slide" },
  { kind: "table", label: "Table", icon: "grid", hint: "Table" },
];

/**
 * Floating quick-insert bar docked at the bottom of the focused slide: icons only, each with its name as accessible
 * label and tooltip. One click adds a block to the slide, or toggles the slide's sliced Markdown editor.
 */
export function SlideInsertBar({
  slideId,
  busy = false,
  editingMarkdown = false,
  onInsert,
  onToggleMarkdown,
  onOpenFullMarkdown,
  onComment,
  onAskAi,
}: SlideInsertBarProps) {
  const [moreOpen, setMoreOpen] = useState(false);

  const run = (kind: SlideInsertKind) => {
    setMoreOpen(false);
    void onInsert(kind);
  };

  return (
    <Card className="stage-floating-toolbar slides-insert-bar" elevation={2} role="toolbar" aria-label={`Insert on slide ${slideId}`}>
      <div className="slides-insert-group">
        {!editingMarkdown && (
          <>
            {insertBarItems.map(item => (
              <Tooltip key={item.kind} content={item.hint} placement="top">
                <Button size="small" variant="minimal" disabled={busy} icon={<AppIcon name={item.icon} size={15} />} aria-label={item.label} onClick={() => run(item.kind)} />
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
                  <MenuItem icon={<AppIcon name="usage" size={13} />} text="Data chart" onClick={() => run("chart")} />
                  <MenuItem icon={<AppIcon name="palette" size={13} />} text="SVG diagram" onClick={() => run("svg")} />
                  <MenuItem icon={<AppIcon name="play" size={13} />} text="Video" onClick={() => run("video")} />
                  <MenuItem icon={<AppIcon name="whatsNew" size={13} />} text="Animated background" onClick={() => run("shader")} />
                </Menu>
              }
            >
              <Tooltip content="More blocks" placement="top" disabled={moreOpen}>
                <Button size="small" variant="minimal" disabled={busy} icon={<AppIcon name="plus" size={15} />} aria-label="More blocks" aria-haspopup="menu" />
              </Tooltip>
            </PopoverNext>
          </>
        )}

        {(onToggleMarkdown || onOpenFullMarkdown) && (
          <>
            {!editingMarkdown && <Divider />}
            {onToggleMarkdown && (
              <Tooltip content={editingMarkdown ? "Back to slide preview" : "Edit this slide's Markdown"} placement="top">
                <Button
                  size="small"
                  variant="minimal"
                  active={editingMarkdown}
                  disabled={busy}
                  icon={<AppIcon name={editingMarkdown ? "window" : "edit"} size={15} />}
                  aria-label={editingMarkdown ? "Preview slide" : "Edit slide Markdown"}
                  onClick={onToggleMarkdown}
                />
              </Tooltip>
            )}
            {onOpenFullMarkdown && (
              <Tooltip content="Open at this slide's line in full deck.md" placement="top">
                <Button
                  size="small"
                  variant="minimal"
                  disabled={busy}
                  icon={<AppIcon name="fileCode" size={15} />}
                  aria-label="Open in deck.md"
                  onClick={onOpenFullMarkdown}
                />
              </Tooltip>
            )}
          </>
        )}

        {(onComment || onAskAi) && <Divider />}

        {onComment && (
          <Tooltip content="Comment on this slide" placement="top">
            <Button size="small" variant="minimal" disabled={busy} icon={<AppIcon name="chat" size={15} />} aria-label="Comment" onClick={onComment} />
          </Tooltip>
        )}
        {onAskAi && (
          <Tooltip content="Ask AI — change this slide with an agent, beside the deck" placement="top">
            <Button size="small" variant="minimal" intent="primary" disabled={busy} icon={<AppIcon name="assistant" size={15} />} aria-label="Ask AI" onClick={onAskAi} />
          </Tooltip>
        )}
      </div>
    </Card>
  );
}
