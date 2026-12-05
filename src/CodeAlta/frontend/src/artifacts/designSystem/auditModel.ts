/** Pure, null/undefined-safe helpers for the Design System studio inspector and contrast audit UI. */

export type AuditContrastLike = Readonly<{
  mode: string;
  foregroundToken: string;
  foregroundColor?: string | null;
  backgroundToken: string;
  backgroundColor?: string | null;
  role: string;
  wcagRatio?: number | null;
  requiredRatio?: number | null;
  wcagStatus: string;
  apcaLc?: number | null;
  note?: string | null;
}>;

export type TokenRefLike = Readonly<{
  path: string;
  aliasTarget?: string | null;
  contrastAgainst?: string | null;
}>;

export function isFiniteNumber(value: unknown): value is number {
  return typeof value === "number" && Number.isFinite(value);
}

/** Formats a normative WCAG 2.2 AA ratio safely even when omitted (`undefined`) or `null` in serialized JSON. */
export function formatWcagRatio(ratio: number | null | undefined, locale?: string): string {
  return isFiniteNumber(ratio) ? `${ratio.toLocaleString(locale, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}:1` : "n/a";
}

/** Formats an advisory APCA Lc score safely, returning null when unavailable. */
export function formatApcaLc(apcaLc: number | null | undefined, locale?: string): string | null {
  if (!isFiniteNumber(apcaLc)) return null;
  return `Lc ${apcaLc.toLocaleString(locale, { maximumFractionDigits: 0, signDisplay: apcaLc > 0 ? "always" : "auto" })}`;
}

/** Returns true when a contrast audit row requires attention (failure, manual review, or narrow < +0.5 margin). */
export function isContrastAttention(entry: AuditContrastLike): boolean {
  if (entry.wcagStatus === "fail" || entry.wcagStatus === "manual-review") return true;
  if (!isFiniteNumber(entry.wcagRatio)) return true;
  const required = isFiniteNumber(entry.requiredRatio) ? entry.requiredRatio : 4.5;
  return entry.wcagRatio < required + 0.5;
}

/** Returns a CSS-safe color value for preview swatches, falling back when a token is missing or unresolved. */
export function safePreviewColor(color: string | null | undefined, fallback: string): string {
  const trimmed = (color ?? "").trim();
  if (!trimmed || trimmed === "(missing)" || trimmed.startsWith("{")) return fallback;
  return trimmed;
}

/** Finds all other token paths across all modes that alias or contrast-reference `targetPath`. */
export function findTokenDependents(
  tokensByMode: Readonly<Record<string, readonly TokenRefLike[]>> | null | undefined,
  targetPath: string,
): readonly string[] {
  if (!tokensByMode || !targetPath) return [];
  const dependents = new Set<string>();
  for (const list of Object.values(tokensByMode)) {
    for (const tok of list) {
      if (tok.path === targetPath) continue;
      if (tok.aliasTarget === targetPath || tok.contrastAgainst === targetPath) {
        dependents.add(tok.path);
      }
    }
  }
  return [...dependents].sort();
}
