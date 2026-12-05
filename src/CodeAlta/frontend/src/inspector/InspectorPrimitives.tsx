import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { Button, ButtonGroup, Callout, Collapse, HTMLSelect, InputGroup, SegmentedControl, Slider, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { GestureConflictState } from "./types";
import { evaluateNumericExpression } from "./usePropertyGesture";

/** Scrollable Blueprint v6 Inspector panel container with optional sticky header and conflict reconciliation banner. */
export function PropertyPanel({ header, conflict, children, className }: Readonly<{
  header?: ReactNode;
  conflict?: GestureConflictState | null;
  children: ReactNode;
  className?: string;
}>) {
  return (
    <div className={`ca-inspector-panel${className ? ` ${className}` : ""}`}>
      {header && <div className="ca-inspector-panel-head">{header}</div>}
      {conflict && (
        <Callout intent="warning" compact className="ca-inspector-conflict" title={`Concurrent edit on ${conflict.label}`}>
          <p className="ca-inspector-conflict-text">
            The artifact changed while you were editing. Choose which value to keep:
          </p>
          <ButtonGroup size="small" className="ca-inspector-conflict-actions">
            <Button onClick={conflict.onRestoreBefore}>Before</Button>
            <Button intent="primary" onClick={conflict.onApplyMine}>Mine</Button>
            <Button onClick={conflict.onKeepCurrent}>Current</Button>
          </ButtonGroup>
        </Callout>
      )}
      <div className="ca-inspector-panel-body">{children}</div>
    </div>
  );
}

/** Sticky inspector header showing selection kind badge, name, Undo/Redo, and optional actions. */
export function InspectorHeader({ kind, title, subtitle, canUndo, canRedo, onUndo, onRedo, actions }: Readonly<{
  kind?: string;
  title: string;
  subtitle?: string | null;
  canUndo?: boolean;
  canRedo?: boolean;
  onUndo?: () => void;
  onRedo?: () => void;
  actions?: ReactNode;
}>) {
  return (
    <div className="ca-inspector-header">
      <div className="ca-inspector-header-main">
        {kind && <Tag minimal round className="ca-inspector-kind-tag">{kind}</Tag>}
        <div className="ca-inspector-title-wrap">
          <h4 className="ca-inspector-title" title={title}>{title}</h4>
          {subtitle && <span className="ca-inspector-subtitle" title={subtitle}>{subtitle}</span>}
        </div>
      </div>
      <div className="ca-inspector-header-actions">
        {(onUndo || onRedo) && (
          <ButtonGroup minimal>
            {onUndo && (
              <Tooltip content="Undo (Ctrl+Z)">
                <Button size="small" disabled={!canUndo} icon={<AppIcon name="reset" size={13} />} aria-label="Undo" onClick={onUndo} />
              </Tooltip>
            )}
            {onRedo && (
              <Tooltip content="Redo (Ctrl+Shift+Z)">
                <Button size="small" disabled={!canRedo} icon={<AppIcon name="repeat" size={13} />} aria-label="Redo" onClick={onRedo} />
              </Tooltip>
            )}
          </ButtonGroup>
        )}
        {actions}
      </div>
    </div>
  );
}

/** Collapsible Blueprint v6 property group section. */
export function PropertySection({ title, collapsible = true, defaultOpen = true, action, badge, children }: Readonly<{
  title: string;
  collapsible?: boolean;
  defaultOpen?: boolean;
  action?: ReactNode;
  badge?: string | number | null;
  children: ReactNode;
}>) {
  const [open, setOpen] = useState(defaultOpen);
  return (
    <section className="ca-prop-section">
      <div className="ca-prop-section-head">
        <button
          type="button"
          className="ca-prop-section-toggle"
          disabled={!collapsible}
          aria-expanded={open}
          onClick={() => collapsible && setOpen(v => !v)}
        >
          {collapsible && <AppIcon name={open ? "chevronDown" : "chevronRight"} size={12} />}
          <span className="ca-prop-section-title">{title}</span>
          {badge !== undefined && badge !== null && <Tag minimal round className="ca-prop-section-badge">{badge}</Tag>}
        </button>
        {action && <div className="ca-prop-section-action">{action}</div>}
      </div>
      {collapsible ? (
        <Collapse isOpen={open}>
          <div className="ca-prop-section-body">{children}</div>
        </Collapse>
      ) : (
        <div className="ca-prop-section-body">{children}</div>
      )}
    </section>
  );
}

/** Compact 2-column inspector row (`Label` | `Control` + optional reset button), or stacked when `stacked` is set. */
export function PropertyRow({ label, htmlFor, hint, overridden, stacked, onReset, children }: Readonly<{
  label: string;
  htmlFor?: string;
  hint?: string;
  overridden?: boolean;
  stacked?: boolean;
  onReset?: () => void;
  children: ReactNode;
}>) {
  return (
    <div className="ca-prop-row" data-overridden={overridden || undefined} data-stacked={stacked || undefined}>
      <label className="ca-prop-label" htmlFor={htmlFor} title={hint ?? label}>
        <span>{label}</span>
        {overridden && <span className="ca-prop-override-dot" title="Local override" />}
      </label>
      <div className="ca-prop-control">
        {children}
        {overridden && onReset && (
          <Tooltip content="Reset to theme default">
            <Button size="small" minimal icon={<AppIcon name="refresh" size={12} />} aria-label={`Reset ${label}`} onClick={onReset} />
          </Tooltip>
        )}
      </div>
    </div>
  );
}

/**
 * Tactile Blueprint numeric input supporting:
 * - Horizontal pointer-capture scrubbing on the prefix label (`Shift` ×10, `Alt` ×0.1)
 * - Inline arithmetic expressions (`1500/2`, `16*1.5`)
 * - Mixed multi-selection placeholder (`"Mixed"`)
 * - `Escape` cancel reverting cleanly with 0 commits.
 */
export function ScrubNumericInput({
  id, prefix, value, unit, min = -10000, max = 10000, step = 1, mixed = false, disabled = false,
  onBegin, onPreview, onCommit, onCancel,
}: Readonly<{
  id?: string;
  prefix?: string;
  value: number | null;
  unit?: string;
  min?: number;
  max?: number;
  step?: number;
  mixed?: boolean;
  disabled?: boolean;
  onBegin?: () => void;
  onPreview?: (next: number) => void;
  onCommit: (next: number) => void;
  onCancel?: () => void;
}>) {
  const autoId = useId();
  const inputId = id ?? autoId;
  const format = (n: number | null) => (n === null || !Number.isFinite(n) ? "" : String(Math.round(n * 1000) / 1000));
  const [draft, setDraft] = useState(() => (mixed ? "" : format(value)));
  const [scrubbing, setScrubbing] = useState(false);
  const focusedRef = useRef(false);
  const committedRef = useRef(false);
  const startValRef = useRef<number>(value ?? 0);
  const startXRef = useRef(0);
  const lastPreviewRef = useRef<number>(value ?? 0);

  useEffect(() => {
    if (!focusedRef.current && !scrubbing) {
      setDraft(mixed ? "" : format(value));
    }
  }, [value, mixed, scrubbing]);

  const clamp = (n: number) => Math.max(min, Math.min(max, Math.round(n * 1000) / 1000));

  const tryCommitText = () => {
    if (committedRef.current) return;
    committedRef.current = true;
    const parsed = evaluateNumericExpression(draft);
    if (parsed === null) {
      setDraft(mixed ? "" : format(value));
      onCancel?.();
      return;
    }
    const clamped = clamp(parsed);
    setDraft(format(clamped));
    if (value === null || Math.abs(clamped - value) > 1e-6) {
      onCommit(clamped);
    }
  };

  return (
    <div className="ca-scrub-numeric" data-scrubbing={scrubbing || undefined}>
      {prefix && (
        <span
          className="ca-scrub-prefix"
          title={`Drag horizontally to scrub ${prefix} (Shift ×10, Alt ×0.1)`}
          onPointerDown={e => {
            if (disabled || e.button !== 0) return;
            e.preventDefault();
            (e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
            startValRef.current = value ?? 0;
            lastPreviewRef.current = startValRef.current;
            startXRef.current = e.clientX;
            committedRef.current = false;
            setScrubbing(true);
            onBegin?.();
          }}
          onPointerMove={e => {
            if (!scrubbing) return;
            const multiplier = e.shiftKey ? 10 : e.altKey ? 0.1 : 1;
            const dx = e.clientX - startXRef.current;
            const next = clamp(startValRef.current + Math.round(dx / 2) * step * multiplier);
            lastPreviewRef.current = next;
            setDraft(format(next));
            onPreview?.(next);
          }}
          onPointerUp={e => {
            if (!scrubbing) return;
            if ((e.currentTarget as HTMLElement).hasPointerCapture(e.pointerId)) {
              (e.currentTarget as HTMLElement).releasePointerCapture(e.pointerId);
            }
            setScrubbing(false);
            if (!committedRef.current) {
              committedRef.current = true;
              if (Math.abs(lastPreviewRef.current - startValRef.current) > 1e-6) {
                onCommit(lastPreviewRef.current);
              } else {
                onCancel?.();
              }
            }
          }}
          onPointerCancel={() => {
            if (!scrubbing) return;
            setScrubbing(false);
            setDraft(mixed ? "" : format(startValRef.current));
            onCancel?.();
          }}
        >
          {prefix}
        </span>
      )}
      <InputGroup
        id={inputId}
        size="small"
        fill
        disabled={disabled}
        value={draft}
        placeholder={mixed ? "Mixed" : "0"}
        rightElement={unit ? <span className="ca-scrub-unit">{unit}</span> : undefined}
        onFocus={() => {
          focusedRef.current = true;
          committedRef.current = false;
          startValRef.current = value ?? 0;
          onBegin?.();
        }}
        onValueChange={next => {
          setDraft(next);
          const parsed = evaluateNumericExpression(next);
          if (parsed !== null) onPreview?.(clamp(parsed));
        }}
        onKeyDown={e => {
          if (e.key === "Enter") {
            e.preventDefault();
            tryCommitText();
            (e.currentTarget as HTMLInputElement).blur();
          } else if (e.key === "Escape") {
            e.preventDefault();
            committedRef.current = true;
            setDraft(mixed ? "" : format(startValRef.current));
            onCancel?.();
            (e.currentTarget as HTMLInputElement).blur();
          } else if (e.key === "ArrowUp" || e.key === "ArrowDown") {
            e.preventDefault();
            const mult = e.shiftKey ? 10 : e.altKey ? 0.1 : 1;
            const delta = (e.key === "ArrowUp" ? 1 : -1) * step * mult;
            const cur = evaluateNumericExpression(draft) ?? value ?? 0;
            const next = clamp(cur + delta);
            setDraft(format(next));
            onPreview?.(next);
          }
        }}
        onBlur={() => {
          focusedRef.current = false;
          tryCommitText();
        }}
      />
    </div>
  );
}

/** Dual W / H axis input with optional `Fixed | Fill | Hug` sizing mode selector. */
export function SizeAxisInput({ width, height, sizing, disabled, onChange }: Readonly<{
  width: number;
  height: number;
  sizing?: "fixed" | "fill" | "hug" | "flow";
  disabled?: boolean;
  onChange: (next: Readonly<{ width?: number; height?: number; sizing?: string }>) => void;
}>) {
  return (
    <div className="ca-size-axis">
      <ScrubNumericInput prefix="W" value={width} unit="px" min={120} max={4096} step={8} disabled={disabled} onCommit={w => onChange({ width: w })} />
      <ScrubNumericInput prefix="H" value={height} unit="px" min={120} max={4096} step={8} disabled={disabled} onCommit={h => onChange({ height: h })} />
      {sizing && (
        <HTMLSelect
          minimal
          disabled={disabled}
          value={sizing}
          aria-label="Sizing mode"
          onChange={e => onChange({ sizing: e.currentTarget.value })}
        >
          <option value="fixed">Fixed</option>
          <option value="flow">Flow</option>
          <option value="fill">Fill</option>
          <option value="hug">Hug</option>
        </HTMLSelect>
      )}
    </div>
  );
}

/** Returns true when a segmented control's options need a full-width stacked row to stay readable in narrow (260–320px) inspectors. */
export function shouldStackSegmentedOptions(options: readonly Readonly<{ label: string }>[]): boolean {
  if (options.length >= 3) return true;
  let totalChars = 0;
  for (const option of options) {
    if (option.label.length > 9) return true;
    totalChars += option.label.length;
  }
  return totalChars > 16;
}

/** Returns true when too many options exist for a single-row segmented bar and a compact select is clearer. */
export function shouldUseSelectForSegmented(options: readonly Readonly<{ label: string }>[]): boolean {
  return options.length > 4;
}

/** Segmented option control wrapping Blueprint's `SegmentedControl` (falls back to a compact select for 5+ options). */
export function SegmentedProperty({ value, options, disabled, onChange }: Readonly<{
  value: string;
  options: readonly Readonly<{ value: string; label: string }>[];
  disabled?: boolean;
  onChange: (value: string) => void;
}>) {
  if (shouldUseSelectForSegmented(options)) {
    return (
      <HTMLSelect
        className="ca-segmented-select"
        minimal
        fill
        disabled={disabled}
        value={value}
        onChange={e => onChange(e.currentTarget.value)}
      >
        {options.map(o => <option key={o.value} value={o.value}>{o.label}</option>)}
      </HTMLSelect>
    );
  }
  return (
    <SegmentedControl
      className="ca-segmented-prop"
      size="small"
      fill
      disabled={disabled}
      value={value}
      options={options.map(o => ({ value: o.value, label: o.label }))}
      onValueChange={v => onChange(v)}
    />
  );
}

/** Slider + numeric readout with distinct `preview` (onChange) and `commit` (onRelease) phases. */
export function SliderProperty({ value, min, max, step = 1, unit, disabled, onBegin, onPreview, onCommit }: Readonly<{
  value: number;
  min: number;
  max: number;
  step?: number;
  unit?: string;
  disabled?: boolean;
  onBegin?: () => void;
  onPreview?: (next: number) => void;
  onCommit: (next: number) => void;
}>) {
  const [local, setLocal] = useState(value);
  const draggingRef = useRef(false);
  useEffect(() => { if (!draggingRef.current) setLocal(value); }, [value]);

  return (
    <div className="ca-slider-prop">
      <div
        className="ca-slider-track"
        onPointerDown={() => {
          if (!disabled) {
            draggingRef.current = true;
            onBegin?.();
          }
        }}
      >
        <Slider
          min={min}
          max={max}
          stepSize={step}
          labelRenderer={false}
          disabled={disabled}
          value={Math.max(min, Math.min(max, local))}
          onChange={v => {
            setLocal(v);
            onPreview?.(v);
          }}
          onRelease={v => {
            draggingRef.current = false;
            setLocal(v);
            onCommit(v);
          }}
        />
      </div>
      <span className="ca-slider-readout">{Math.round(local * 100) / 100}{unit ?? ""}</span>
    </div>
  );
}

/** Compact 4-side spacing box (`Top / Right / Bottom / Left`) with a linked-axis lock toggle. */
export function SpacingBoxInput({ top, right, bottom, left, unit = "px", disabled, onChange }: Readonly<{
  top: number;
  right: number;
  bottom: number;
  left: number;
  unit?: string;
  disabled?: boolean;
  onChange: (next: Readonly<{ top: number; right: number; bottom: number; left: number }>) => void;
}>) {
  const [linked, setLinked] = useState(top === right && right === bottom && bottom === left);
  const update = (side: "top" | "right" | "bottom" | "left", v: number) => {
    if (linked) onChange({ top: v, right: v, bottom: v, left: v });
    else onChange({ top, right, bottom, left, [side]: v });
  };
  return (
    <div className="ca-spacing-box">
      <div className="ca-spacing-grid">
        <ScrubNumericInput prefix="T" value={top} unit={unit} min={0} max={256} step={2} disabled={disabled} onCommit={v => update("top", v)} />
        <ScrubNumericInput prefix="R" value={right} unit={unit} min={0} max={256} step={2} disabled={disabled} onCommit={v => update("right", v)} />
        <ScrubNumericInput prefix="B" value={bottom} unit={unit} min={0} max={256} step={2} disabled={disabled} onCommit={v => update("bottom", v)} />
        <ScrubNumericInput prefix="L" value={left} unit={unit} min={0} max={256} step={2} disabled={disabled} onCommit={v => update("left", v)} />
      </div>
      <Tooltip content={linked ? "Unlock individual sides" : "Link all 4 sides"}>
        <Button size="small" minimal active={linked} icon={<AppIcon name={linked ? "lock" : "edit"} size={12} />} aria-label="Toggle linked spacing" onClick={() => setLinked(v => !v)} />
      </Tooltip>
    </div>
  );
}

/** Ordered list editor with add/remove actions (for shadows, chart series, font fallbacks). */
export function PropertyList<T>({ items, emptyLabel = "No items", addLabel = "Add", onAdd, onRemove, renderItem }: Readonly<{
  items: readonly T[];
  emptyLabel?: string;
  addLabel?: string;
  onAdd?: () => void;
  onRemove?: (index: number) => void;
  renderItem: (item: T, index: number) => ReactNode;
}>) {
  return (
    <div className="ca-prop-list">
      {items.length === 0 ? (
        <div className="ca-prop-list-empty">{emptyLabel}</div>
      ) : (
        items.map((item, idx) => (
          <div key={idx} className="ca-prop-list-row">
            <div className="ca-prop-list-item">{renderItem(item, idx)}</div>
            {onRemove && (
              <Button size="small" minimal icon={<AppIcon name="close" size={12} />} aria-label={`Remove item ${idx + 1}`} onClick={() => onRemove(idx)} />
            )}
          </div>
        ))
      )}
      {onAdd && (
        <Button size="small" minimal icon={<AppIcon name="plus" size={12} />} onClick={onAdd}>{addLabel}</Button>
      )}
    </div>
  );
}
