import { useState, type ReactNode } from "react";
import { Button, InputGroup, Menu, MenuItem, PopoverNext, Tooltip } from "@blueprintjs/core";
import { redo, undo } from "@codemirror/commands";
import type { EditorView } from "@codemirror/view";
import { AppIcon } from "../AppIcon";
import { equationKey } from "../markdownMath";
import {
  insertAlertBlock,
  insertCodeBlock,
  insertHorizontalRule,
  insertLink,
  insertMathBlock,
  insertMermaidBlock,
  insertTableMarkdown,
  setHeadingLevel,
  toggleBlockquote,
  toggleInlineWrap,
  toggleListType,
  type ActiveFormattingState,
} from "./markdownCommands";

export type MarkdownToolbarProps = Readonly<{
  view: EditorView | null;
  formatting: ActiveFormattingState;
  readMode: boolean;
  readOnly: boolean;
  showModeToggle?: boolean;
  onToggleMode?: () => void;
  onOpenSearch?: () => void;
  onOpenEquation?: () => void;
  trailing?: ReactNode;
}>;

const HEADING_LABELS: readonly string[] = ["Normal", "H1", "H2", "H3", "H4", "H5", "H6"];

/**
 * Optional, intuitive formatting toolbar for both developers and non-developers.
 * Supports headings, inline styles, link authoring, lists, quotes, alerts, interactive
 * grid-based table creation, code/Mermaid/math blocks, find, and Read/Edit mode toggle.
 */
export function MarkdownToolbar({
  view,
  formatting,
  readMode,
  readOnly,
  showModeToggle = false,
  onToggleMode,
  onOpenSearch,
  onOpenEquation,
  trailing,
}: MarkdownToolbarProps) {
  const [tableHover, setTableHover] = useState<{ rows: number; cols: number }>({ rows: 2, cols: 3 });
  const [tableOpen, setTableOpen] = useState(false);
  const [linkOpen, setLinkOpen] = useState(false);
  const [linkLabel, setLinkLabel] = useState("");
  const [linkUrl, setLinkUrl] = useState("https://");

  const disabled = !view || readOnly || readMode;

  const run = (fn: (v: EditorView) => boolean) => {
    if (!view || disabled) return;
    fn(view);
    view.focus();
  };

  const openLinkPopover = () => {
    if (!view || disabled) return;
    const range = view.state.selection.main;
    const selected = view.state.doc.sliceString(range.from, range.to);
    setLinkLabel(selected && !selected.includes("\n") ? selected : "");
    setLinkUrl("https://");
    setLinkOpen(true);
  };

  const submitLink = () => {
    if (!view || disabled) return;
    const url = linkUrl.trim() || "https://";
    const label = linkLabel.trim() || undefined;
    insertLink(url, label)(view);
    setLinkOpen(false);
    view.focus();
  };

  return (
    <div
      className="ca-md-toolbar"
      role="toolbar"
      aria-label="Markdown formatting toolbar"
      onMouseDown={e => {
        // Keep focus inside CodeMirror when clicking formatting buttons, but allow popover inputs and trailing host actions (Save/Done) to blur active widgets cleanly.
        if (!(e.target instanceof Element && e.target.closest("input, textarea, .ca-md-toolbar-trailing"))) {
          e.preventDefault();
        }
      }}
    >
      {!readMode && !readOnly && (
        <>
          <span className="ca-md-toolbar-group">
            <Tooltip content="Undo (Ctrl+Z)">
              <Button size="small" minimal icon={<AppIcon name="rewind" size={14} />} aria-label="Undo" disabled={disabled} onClick={() => run(undo)} />
            </Tooltip>
            <Tooltip content="Redo (Ctrl+Y)">
              <Button size="small" minimal icon={<AppIcon name="refresh" size={14} />} aria-label="Redo" disabled={disabled} onClick={() => run(redo)} />
            </Tooltip>
          </span>

          <span className="ca-md-toolbar-sep" />

          <span className="ca-md-toolbar-group">
            <PopoverNext
              placement="bottom-start"
              content={
                <Menu>
                  <MenuItem text="Normal text" active={formatting.headingLevel === 0} onClick={() => run(setHeadingLevel(0))} />
                  <MenuItem text="Heading 1" label="#" active={formatting.headingLevel === 1} onClick={() => run(setHeadingLevel(1))} />
                  <MenuItem text="Heading 2" label="##" active={formatting.headingLevel === 2} onClick={() => run(setHeadingLevel(2))} />
                  <MenuItem text="Heading 3" label="###" active={formatting.headingLevel === 3} onClick={() => run(setHeadingLevel(3))} />
                  <MenuItem text="Heading 4" label="####" active={formatting.headingLevel === 4} onClick={() => run(setHeadingLevel(4))} />
                </Menu>
              }
            >
              <Button
                size="small"
                minimal
                className="ca-md-toolbar-style-btn"
                rightIcon={<AppIcon name="chevronDown" size={12} />}
                text={HEADING_LABELS[formatting.headingLevel] ?? "Normal"}
                aria-label="Text style"
                disabled={disabled}
              />
            </PopoverNext>
          </span>

          <span className="ca-md-toolbar-sep" />

          <span className="ca-md-toolbar-group">
            <Tooltip content="Bold (Ctrl+B)">
              <Button
                size="small"
                minimal
                active={formatting.bold}
                aria-pressed={formatting.bold}
                aria-label="Bold"
                disabled={disabled}
                onClick={() => run(toggleInlineWrap("**"))}
              >
                <span className="ca-md-toolbar-text-icon">B</span>
              </Button>
            </Tooltip>
            <Tooltip content="Italic (Ctrl+I)">
              <Button
                size="small"
                minimal
                active={formatting.italic}
                aria-pressed={formatting.italic}
                aria-label="Italic"
                disabled={disabled}
                onClick={() => run(toggleInlineWrap("*"))}
              >
                <span className="ca-md-toolbar-text-icon ca-md-toolbar-italic">I</span>
              </Button>
            </Tooltip>
            <Tooltip content="Strikethrough (Ctrl+Shift+X)">
              <Button
                size="small"
                minimal
                active={formatting.strike}
                aria-pressed={formatting.strike}
                aria-label="Strikethrough"
                disabled={disabled}
                onClick={() => run(toggleInlineWrap("~~"))}
              >
                <span className="ca-md-toolbar-text-icon ca-md-toolbar-strike">S</span>
              </Button>
            </Tooltip>
            <Tooltip content="Inline code (Ctrl+Shift+C)">
              <Button
                size="small"
                minimal
                active={formatting.inlineCode}
                aria-pressed={formatting.inlineCode}
                aria-label="Inline code"
                disabled={disabled}
                onClick={() => run(toggleInlineWrap("`"))}
              >
                <span className="ca-md-toolbar-code">&lt;/&gt;</span>
              </Button>
            </Tooltip>
            <PopoverNext
              isOpen={linkOpen}
              onInteraction={next => { if (!next) setLinkOpen(false); }}
              placement="bottom-start"
              content={
                <div className="ca-md-link-popover" onMouseDown={e => e.stopPropagation()}>
                  <InputGroup
                    size="small"
                    placeholder="Link text"
                    value={linkLabel}
                    onValueChange={setLinkLabel}
                    onKeyDown={e => { if (e.key === "Enter") { e.preventDefault(); submitLink(); } }}
                  />
                  <InputGroup
                    size="small"
                    placeholder="https://example.com"
                    value={linkUrl}
                    autoFocus
                    onValueChange={setLinkUrl}
                    onKeyDown={e => { if (e.key === "Enter") { e.preventDefault(); submitLink(); } }}
                  />
                  <div className="ca-md-link-popover-actions">
                    <Button size="small" minimal text="Cancel" onClick={() => setLinkOpen(false)} />
                    <Button size="small" intent="primary" text="Insert link" onClick={submitLink} />
                  </div>
                </div>
              }
            >
              <Tooltip content="Insert link (Ctrl+K)">
                <Button
                  size="small"
                  minimal
                  active={formatting.link}
                  aria-pressed={formatting.link}
                  icon={<AppIcon name="globe" size={13} />}
                  aria-label="Insert link"
                  disabled={disabled}
                  onClick={openLinkPopover}
                />
              </Tooltip>
            </PopoverNext>
          </span>

          <span className="ca-md-toolbar-sep" />

          <span className="ca-md-toolbar-group">
            <Tooltip content="Bullet list">
              <Button
                size="small"
                minimal
                active={formatting.bulletList}
                aria-pressed={formatting.bulletList}
                icon={<AppIcon name="list" size={14} />}
                aria-label="Bullet list"
                disabled={disabled}
                onClick={() => run(toggleListType("bullet"))}
              />
            </Tooltip>
            <Tooltip content="Numbered list">
              <Button
                size="small"
                minimal
                active={formatting.orderedList}
                aria-pressed={formatting.orderedList}
                aria-label="Numbered list"
                disabled={disabled}
                onClick={() => run(toggleListType("ordered"))}
              >
                <span style={{ fontSize: 11.5, fontWeight: 600 }}>1.</span>
              </Button>
            </Tooltip>
            <Tooltip content="Task checklist">
              <Button
                size="small"
                minimal
                active={formatting.taskList}
                icon={<AppIcon name="plan" size={14} />}
                aria-label="Task list"
                disabled={disabled}
                onClick={() => run(toggleListType("task"))}
              />
            </Tooltip>
            <Tooltip content="Blockquote">
              <Button
                size="small"
                minimal
                active={formatting.blockquote}
                aria-label="Blockquote"
                disabled={disabled}
                onClick={() => run(toggleBlockquote())}
              >
                <span style={{ fontSize: 14, fontWeight: 700, lineHeight: 1 }}>&ldquo;</span>
              </Button>
            </Tooltip>
          </span>

          <span className="ca-md-toolbar-sep" />

          <span className="ca-md-toolbar-group">
            <PopoverNext
              isOpen={tableOpen}
              onInteraction={next => setTableOpen(next)}
              placement="bottom-start"
              content={
                <div className="ca-md-table-picker" onMouseDown={e => e.stopPropagation()}>
                  <div className="ca-md-table-picker-label">
                    Insert {tableHover.rows} × {tableHover.cols} table
                  </div>
                  <div className="ca-md-table-picker-grid">
                    {Array.from({ length: 36 }, (_, idx) => {
                      const r = Math.floor(idx / 6) + 1;
                      const c = (idx % 6) + 1;
                      const lit = r <= tableHover.rows && c <= tableHover.cols;
                      return (
                        <button
                          key={idx}
                          type="button"
                          className="ca-md-table-picker-cell"
                          data-lit={lit || undefined}
                          aria-label={`Insert ${r} by ${c} table`}
                          onMouseEnter={() => setTableHover({ rows: r, cols: c })}
                          onClick={() => {
                            setTableOpen(false);
                            run(insertTableMarkdown(r, c));
                          }}
                        />
                      );
                    })}
                  </div>
                </div>
              }
            >
              <Tooltip content="Insert table">
                <Button
                  size="small"
                  minimal
                  active={formatting.inTable}
                  icon={<AppIcon name="columns" size={13} />}
                  text="Table"
                  aria-label="Insert table"
                  disabled={disabled}
                />
              </Tooltip>
            </PopoverNext>

            <Tooltip content="Insert code block">
              <Button
                size="small"
                minimal
                active={formatting.codeBlock}
                icon={<AppIcon name="code" size={13} />}
                aria-label="Insert code block"
                disabled={disabled}
                onClick={() => run(insertCodeBlock(""))}
              />
            </Tooltip>

            <Tooltip content="Insert Mermaid diagram">
              <Button
                size="small"
                minimal
                icon={<AppIcon name="branch" size={13} />}
                text="Mermaid"
                aria-label="Insert Mermaid diagram"
                disabled={disabled}
                onClick={() => run(insertMermaidBlock())}
              />
            </Tooltip>

            <Tooltip content={formatting.inMath ? `Edit equation (${equationKey})` : `Insert equation (${equationKey})`}>
              <Button
                size="small"
                minimal
                active={formatting.inMath}
                aria-pressed={formatting.inMath}
                icon={<AppIcon name="sigma" size={13} />}
                aria-label={formatting.inMath ? "Edit equation" : "Insert equation"}
                disabled={disabled}
                onClick={() => {
                  if (onOpenEquation) onOpenEquation();
                  else run(insertMathBlock());
                }}
              />
            </Tooltip>

            <PopoverNext
              placement="bottom-start"
              content={
                <Menu>
                  <MenuItem icon={<AppIcon name="info" size={13} />} text="Note callout" onClick={() => run(insertAlertBlock("NOTE"))} />
                  <MenuItem icon={<AppIcon name="improvement" size={13} />} text="Tip callout" onClick={() => run(insertAlertBlock("TIP"))} />
                  <MenuItem icon={<AppIcon name="error" size={13} />} text="Important callout" onClick={() => run(insertAlertBlock("IMPORTANT"))} />
                  <MenuItem icon={<AppIcon name="warning" size={13} />} text="Warning callout" onClick={() => run(insertAlertBlock("WARNING"))} />
                  <MenuItem icon={<AppIcon name="error" size={13} />} text="Caution callout" onClick={() => run(insertAlertBlock("CAUTION"))} />
                  <MenuItem icon={<AppIcon name="minus" size={13} />} text="Horizontal rule" onClick={() => run(insertHorizontalRule())} />
                </Menu>
              }
            >
              <Tooltip content="Insert callout or divider">
                <Button size="small" minimal icon={<AppIcon name="plus" size={13} />} aria-label="More insert options" disabled={disabled} />
              </Tooltip>
            </PopoverNext>
          </span>
        </>
      )}

      <span className="ca-md-toolbar-spacer" />

      <span className="ca-md-toolbar-group">
        {onOpenSearch && (
          <Tooltip content="Find (Ctrl+F)">
            <Button size="small" minimal icon={<AppIcon name="search" size={13} />} aria-label="Find in document" onClick={onOpenSearch} />
          </Tooltip>
        )}
        {showModeToggle && onToggleMode && (
          <Tooltip content={readMode ? "Switch to editing mode" : "Switch to clean reading view"}>
            <Button
              size="small"
              minimal
              active={readMode}
              icon={<AppIcon name={readMode ? "edit" : "eye"} size={13} />}
              text={readMode ? "Edit" : "Read"}
              onClick={onToggleMode}
            />
          </Tooltip>
        )}
        {trailing && <span className="ca-md-toolbar-trailing">{trailing}</span>}
      </span>
    </div>
  );
}
