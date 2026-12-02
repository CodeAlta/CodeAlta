import { useMemo, useState } from "react";
import { HTMLSelect, InputGroup, PopoverNext, Tag } from "@blueprintjs/core";
import { PropertyRow, ScrubNumericInput } from "./InspectorPrimitives";

const SYSTEM_SAFE_FONTS: readonly Readonly<{ name: string; stack: string; category: string }>[] = [
  { name: "Inter / System Sans", stack: "Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif", category: "Sans" },
  { name: "IBM Plex Sans", stack: "'IBM Plex Sans', 'Segoe UI', system-ui, sans-serif", category: "Sans" },
  { name: "Newsreader / Editorial Serif", stack: "Newsreader, Georgia, 'Times New Roman', serif", category: "Serif" },
  { name: "Georgia", stack: "Georgia, 'Times New Roman', serif", category: "Serif" },
  { name: "JetBrains Mono / Code", stack: "'JetBrains Mono', 'Cascadia Code', ui-monospace, monospace", category: "Mono" },
];

/** Searchable Blueprint font family picker separating local artifact fonts from system/safe fallback stacks. */
export function FontPicker({
  value,
  localFonts = [],
  disabled = false,
  onChange,
}: Readonly<{
  value: string;
  localFonts?: readonly string[];
  disabled?: boolean;
  onChange: (nextStack: string) => void;
}>) {
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const q = query.trim().toLowerCase();

  const filteredLocal = useMemo(
    () => localFonts.filter(f => !q || f.toLowerCase().includes(q)),
    [localFonts, q],
  );
  const filteredSystem = useMemo(
    () => SYSTEM_SAFE_FONTS.filter(f => !q || f.name.toLowerCase().includes(q) || f.stack.toLowerCase().includes(q)),
    [q],
  );

  const primaryLabel = value.split(",")[0]?.replace(/['"]/g, "").trim() || "System Sans";

  return (
    <PopoverNext
      isOpen={open}
      onInteraction={next => { if (!disabled) setOpen(next); }}
      placement="left-start"
      content={
        <div className="ca-font-popover">
          <InputGroup size="small" leftIcon="search" placeholder="Search or enter font stack…" value={query} onValueChange={setQuery} />
          <div className="ca-font-list">
            {filteredLocal.length > 0 && (
              <>
                <div className="ca-font-group-label">Local Artifact Fonts</div>
                {filteredLocal.map(f => (
                  <button
                    key={f}
                    type="button"
                    className="ca-font-row"
                    onClick={() => { setOpen(false); onChange(`'${f}', sans-serif`); }}
                  >
                    <span style={{ fontFamily: f }}>{f}</span>
                    <Tag minimal intent="primary">Local</Tag>
                  </button>
                ))}
              </>
            )}
            <div className="ca-font-group-label">System & Safe Stacks</div>
            {filteredSystem.map(f => (
              <button
                key={f.name}
                type="button"
                className="ca-font-row"
                onClick={() => { setOpen(false); onChange(f.stack); }}
              >
                <span style={{ fontFamily: f.stack }}>{f.name}</span>
                <Tag minimal>{f.category}</Tag>
              </button>
            ))}
          </div>
          {query.trim() && (
            <button
              type="button"
              className="ca-font-custom-btn"
              onClick={() => { setOpen(false); onChange(query.trim()); }}
            >
              Use custom stack “{query.trim()}”
            </button>
          )}
        </div>
      }
    >
      <button type="button" className="ca-font-trigger" disabled={disabled} title={value}>
        <span className="ca-font-trigger-name" style={{ fontFamily: value }}>{primaryLabel}</span>
      </button>
    </PopoverNext>
  );
}

/** Composite typography style editor (font family, size, weight, line-height, tracking). */
export function TextStylePicker({
  fontFamily,
  fontSizePx,
  fontWeight,
  lineHeight,
  letterSpacingEm,
  localFonts,
  disabled = false,
  onChange,
}: Readonly<{
  fontFamily: string;
  fontSizePx: number;
  fontWeight: number;
  lineHeight: number;
  letterSpacingEm?: number;
  localFonts?: readonly string[];
  disabled?: boolean;
  onChange: (patch: Readonly<{ fontFamily?: string; fontSize?: string; fontWeight?: number; lineHeight?: number; letterSpacing?: string }>) => void;
}>) {
  return (
    <div className="ca-text-style-picker">
      <PropertyRow label="Family">
        <FontPicker value={fontFamily} localFonts={localFonts} disabled={disabled} onChange={ff => onChange({ fontFamily: ff })} />
      </PropertyRow>
      <PropertyRow label="Weight">
        <HTMLSelect
          minimal
          fill
          disabled={disabled}
          value={String(fontWeight)}
          aria-label="Font weight"
          onChange={e => onChange({ fontWeight: Number(e.currentTarget.value) })}
        >
          {[300, 400, 500, 600, 700, 800].map(w => (
            <option key={w} value={String(w)}>{w}</option>
          ))}
        </HTMLSelect>
      </PropertyRow>
      <div className="ca-text-style-grid">
        <ScrubNumericInput prefix="Sz" value={fontSizePx} unit="px" min={8} max={128} step={1} disabled={disabled} onCommit={v => onChange({ fontSize: `${v}px` })} />
        <ScrubNumericInput prefix="LH" value={lineHeight} min={0.9} max={2.5} step={0.05} disabled={disabled} onCommit={v => onChange({ lineHeight: v })} />
        <ScrubNumericInput prefix="Tr" value={letterSpacingEm ?? 0} unit="em" min={-0.1} max={0.3} step={0.005} disabled={disabled} onCommit={v => onChange({ letterSpacing: `${v}em` })} />
      </div>
    </div>
  );
}
