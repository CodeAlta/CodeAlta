/** Four-state authored value distinguishing inheritance, token references, literal overrides, and explicit absence. */
export type AuthoredValue<T> =
  | Readonly<{ kind: "inherit" }>
  | Readonly<{ kind: "token"; ref: string; resolved: T; cssVar?: string }>
  | Readonly<{ kind: "literal"; value: T }>
  | Readonly<{ kind: "none" }>;

/** One semantic token choice offered by TokenColorPicker or other token-aware controls. */
export type InspectorTokenOption = Readonly<{
  path: string;
  cssVar?: string;
  value: string;
  type: string;
  group?: string;
  description?: string | null;
}>;

/** Declarative inspector field descriptor returned by `inspect` operations. */
export type InspectField = Readonly<{
  id: string;
  label: string;
  kind: "color" | "number" | "dimension" | "text" | "select" | "boolean" | "slider" | "segmented" | "font" | "typography" | "spacing";
  value: unknown;
  resolved?: string | null;
  isAlias?: boolean;
  aliasTarget?: string | null;
  cssVar?: string | null;
  unit?: string | null;
  min?: number;
  max?: number;
  step?: number;
  options?: readonly string[];
  contrastAgainst?: string | null;
  contrastAgainstColor?: string | null;
  contrastRole?: "normal-text" | "large-text" | "ui" | string | null;
  operation?: string;
  readOnly?: boolean;
  mixed?: boolean;
}>;

/** Declarative inspector section grouping related fields. */
export type InspectSection = Readonly<{
  id: string;
  title: string;
  collapsible?: boolean;
  defaultOpen?: boolean;
  fields: readonly InspectField[];
}>;

/** Top-level declarative descriptor returned by an artifact type's `inspect` operation. */
export type InspectDescriptor = Readonly<{
  schemaVersion: number;
  kind?: string;
  title: string;
  subtitle?: string | null;
  mode?: string;
  modes?: readonly string[];
  selection?: readonly string[];
  sections: readonly InspectSection[];
}>;

/** Reconciliation banner state when a gesture commit collides with a concurrent revision change. */
export type GestureConflictState = Readonly<{
  label: string;
  baseRevision: string;
  currentRevision?: string | null;
  originalValue: unknown;
  mineValue: unknown;
  onKeepCurrent: () => void;
  onApplyMine: () => void;
  onRestoreBefore: () => void;
}>;

/** Parsed sRGB color with alpha in `[0, 1]`. */
export type Rgba = Readonly<{ r: number; g: number; b: number; a: number }>;

/** Parses `#rgb`, `#rrggbb`, `#rrggbbaa`, `rgb(...)`, or `rgba(...)` into normalized sRGB `[0, 1]`. */
export function parseCssColor(raw: string | null | undefined): Rgba | null {
  if (!raw || typeof raw !== "string") return null;
  const s = raw.trim();
  const hex = /^#([0-9a-f]{3}|[0-9a-f]{4}|[0-9a-f]{6}|[0-9a-f]{8})$/iu.exec(s);
  if (hex) {
    const h = hex[1]!;
    if (h.length === 3 || h.length === 4) {
      const r = parseInt(h[0]! + h[0]!, 16) / 255;
      const g = parseInt(h[1]! + h[1]!, 16) / 255;
      const b = parseInt(h[2]! + h[2]!, 16) / 255;
      const a = h.length === 4 ? parseInt(h[3]! + h[3]!, 16) / 255 : 1;
      return { r, g, b, a };
    }
    const r = parseInt(h.slice(0, 2), 16) / 255;
    const g = parseInt(h.slice(2, 4), 16) / 255;
    const b = parseInt(h.slice(4, 6), 16) / 255;
    const a = h.length === 8 ? parseInt(h.slice(6, 8), 16) / 255 : 1;
    return { r, g, b, a };
  }

  const rgb = /^rgba?\(\s*([0-9.]+)\s*[,\s]\s*([0-9.]+)\s*[,\s]\s*([0-9.]+)(?:\s*[,/]\s*([0-9.]+%?))?\s*\)$/iu.exec(s);
  if (rgb) {
    const r = Math.min(1, Math.max(0, Number(rgb[1]) / 255));
    const g = Math.min(1, Math.max(0, Number(rgb[2]) / 255));
    const b = Math.min(1, Math.max(0, Number(rgb[3]) / 255));
    let a = 1;
    if (rgb[4]) a = rgb[4].endsWith("%") ? Number(rgb[4].slice(0, -1)) / 100 : Number(rgb[4]);
    return { r, g, b, a: Math.min(1, Math.max(0, Number.isFinite(a) ? a : 1)) };
  }

  return null;
}

/** Alpha-composites `fg` over opaque `bg`. */
export function compositeOver(fg: Rgba, bg: Rgba): Rgba {
  const a = Math.min(1, Math.max(0, fg.a));
  return {
    r: fg.r * a + bg.r * (1 - a),
    g: fg.g * a + bg.g * (1 - a),
    b: fg.b * a + bg.b * (1 - a),
    a: 1,
  };
}

function relativeLuminance(c: Rgba): number {
  const lin = (ch: number) => (ch <= 0.04045 ? ch / 12.92 : Math.pow((ch + 0.055) / 1.055, 2.4));
  return 0.2126 * lin(c.r) + 0.7152 * lin(c.g) + 0.0722 * lin(c.b);
}

/** Computes exact unrounded WCAG 2.2 contrast ratio (`1..21`), returning `null` if either color cannot be parsed or background is translucent without backdrop. */
export function computeWcagRatio(fgCss: string | null | undefined, bgCss: string | null | undefined, backdrop?: Rgba | null): number | null {
  const fgRaw = parseCssColor(fgCss);
  const bgRaw = parseCssColor(bgCss);
  if (!fgRaw || !bgRaw) return null;
  let bg = bgRaw;
  if (bg.a < 1) {
    if (!backdrop || backdrop.a < 1) return null;
    bg = compositeOver(bg, backdrop);
  }
  const fg = fgRaw.a < 1 ? compositeOver(fgRaw, bg) : fgRaw;
  const l1 = relativeLuminance(fg);
  const l2 = relativeLuminance(bg);
  return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
}

/** Computes advisory APCA W3 0.0.98G-4g signed lightness contrast (`Lc`). Never used as the normative WCAG pass/fail gate. */
export function computeApcaLc(fgCss: string | null | undefined, bgCss: string | null | undefined, backdrop?: Rgba | null): number | null {
  const fgRaw = parseCssColor(fgCss);
  const bgRaw = parseCssColor(bgCss);
  if (!fgRaw || !bgRaw) return null;
  let bg = bgRaw;
  if (bg.a < 1) {
    if (!backdrop || backdrop.a < 1) return null;
    bg = compositeOver(bg, backdrop);
  }
  const fg = fgRaw.a < 1 ? compositeOver(fgRaw, bg) : fgRaw;
  const apcaY = (c: Rgba) => {
    const y = 0.2126729 * Math.pow(c.r, 2.4) + 0.7151522 * Math.pow(c.g, 2.4) + 0.0721750 * Math.pow(c.b, 2.4);
    return y > 0.022 ? y : y + Math.pow(0.022 - y, 1.414);
  };
  const yTxt = apcaY(fg);
  const yBg = apcaY(bg);
  if (Math.abs(yBg - yTxt) < 0.0005) return 0;
  if (yBg > yTxt) {
    const sapc = (Math.pow(yBg, 0.56) - Math.pow(yTxt, 0.57)) * 1.14;
    return sapc < 0.1 ? 0 : (sapc - 0.027) * 100;
  }
  const sapc = (Math.pow(yBg, 0.65) - Math.pow(yTxt, 0.62)) * 1.14;
  return sapc > -0.1 ? 0 : (sapc + 0.027) * 100;
}

/** Formats `#rrggbb` from normalized RGB channels. */
export function rgbaToHex(c: Rgba): string {
  const byte = (n: number) => Math.round(Math.min(1, Math.max(0, n)) * 255).toString(16).padStart(2, "0");
  return `#${byte(c.r)}${byte(c.g)}${byte(c.b)}`;
}
