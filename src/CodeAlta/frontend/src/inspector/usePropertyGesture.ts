import { useCallback, useRef } from "react";
import type { ArtifactPreviewPatch } from "../artifacts/artifactBridge";

/**
 * Safe recursive-descent arithmetic evaluator supporting `+`, `-`, `*`, `/`, unary signs, and parentheses
 * (for example `1500/2`, `16*1.5`, `(1200-48)/2`). Never uses `eval` or `Function`.
 */
export function evaluateNumericExpression(raw: string): number | null {
  const cleaned = raw.trim().replace(/(?:px|rem|em|%|pt|ms|s|deg)$/iu, "").trim();
  if (!cleaned || cleaned.length > 64) return null;
  if (!/^[0-9+\-*/().\s]+$/u.test(cleaned)) return null;

  let index = 0;
  const skipWs = () => { while (index < cleaned.length && cleaned[index] === " ") index++; };

  const parseExpr = (): number | null => {
    let left = parseTerm();
    if (left === null) return null;
    while (true) {
      skipWs();
      const ch = cleaned[index];
      if (ch !== "+" && ch !== "-") break;
      index++;
      const right = parseTerm();
      if (right === null) return null;
      left = ch === "+" ? left + right : left - right;
    }
    return left;
  };

  const parseTerm = (): number | null => {
    let left = parseFactor();
    if (left === null) return null;
    while (true) {
      skipWs();
      const ch = cleaned[index];
      if (ch !== "*" && ch !== "/") break;
      index++;
      const right = parseFactor();
      if (right === null) return null;
      if (ch === "/" && Math.abs(right) < 1e-12) return null;
      left = ch === "*" ? left * right : left / right;
    }
    return left;
  };

  const parseFactor = (): number | null => {
    skipWs();
    const ch = cleaned[index];
    if (ch === "+") { index++; return parseFactor(); }
    if (ch === "-") { index++; const v = parseFactor(); return v === null ? null : -v; }
    if (ch === "(") {
      index++;
      const inner = parseExpr();
      skipWs();
      if (inner === null || cleaned[index] !== ")") return null;
      index++;
      return inner;
    }
    const start = index;
    let sawDot = false;
    while (index < cleaned.length) {
      const c = cleaned[index]!;
      if (c >= "0" && c <= "9") { index++; continue; }
      if (c === "." && !sawDot) { sawDot = true; index++; continue; }
      break;
    }
    if (index === start) return null;
    const value = Number(cleaned.slice(start, index));
    return Number.isFinite(value) ? value : null;
  };

  const result = parseExpr();
  skipWs();
  if (result === null || index !== cleaned.length || !Number.isFinite(result)) return null;
  return result;
}

/** Active gesture state captured at `pointerdown` / `focus`. */
export type ActiveGesture<T> = Readonly<{
  baseRevision: string;
  originalValue: T;
  latestValue: T;
}>;

/**
 * Shared 3-phase visual property gesture controller:
 * 1. `begin(baseRevision, originalValue)` captures the revision and pre-gesture value at pointerdown/focus.
 * 2. `preview(nextValue, patch)` sends rAF-throttled 60fps `host/preview-patch` updates (0 disk writes).
 * 3. `commit(nextValue, writer)` performs one deduplicated atomic commit against `baseRevision`
 *    (preventing double commits across `Enter`+`blur` or `pointerup`+`blur`), or `cancel(revertPatch)` restores cleanly.
 */
export function usePropertyGesture<T>(sendPreview?: (patch: ArtifactPreviewPatch) => void) {
  const activeRef = useRef<ActiveGesture<T> | null>(null);
  const rafRef = useRef<number | null>(null);
  const pendingPatchRef = useRef<ArtifactPreviewPatch | null>(null);
  const committedRef = useRef(false);

  const flushPreview = useCallback(() => {
    rafRef.current = null;
    const patch = pendingPatchRef.current;
    pendingPatchRef.current = null;
    if (patch && sendPreview) sendPreview(patch);
  }, [sendPreview]);

  const schedulePreview = useCallback((patch: ArtifactPreviewPatch) => {
    if (!sendPreview) return;
    pendingPatchRef.current = patch;
    if (typeof requestAnimationFrame === "function") {
      if (rafRef.current === null) rafRef.current = requestAnimationFrame(flushPreview);
    } else {
      flushPreview();
    }
  }, [flushPreview, sendPreview]);

  const begin = useCallback((baseRevision: string, originalValue: T) => {
    committedRef.current = false;
    activeRef.current = { baseRevision, originalValue, latestValue: originalValue };
  }, []);

  const preview = useCallback((nextValue: T, patch: ArtifactPreviewPatch) => {
    if (activeRef.current) {
      activeRef.current = { ...activeRef.current, latestValue: nextValue };
    }
    schedulePreview(patch);
  }, [schedulePreview]);

  const cancel = useCallback((revertPatch?: ArtifactPreviewPatch) => {
    if (rafRef.current !== null && typeof cancelAnimationFrame === "function") {
      cancelAnimationFrame(rafRef.current);
      rafRef.current = null;
    }
    pendingPatchRef.current = null;
    const captured = activeRef.current;
    activeRef.current = null;
    committedRef.current = true;
    if (revertPatch && sendPreview) sendPreview(revertPatch);
    return captured?.originalValue;
  }, [sendPreview]);

  const commit = useCallback(async <R,>(
    nextValue: T,
    writer: (value: T, baseRevision: string, originalValue: T) => Promise<R>,
  ): Promise<R | null> => {
    if (committedRef.current) return null;
    committedRef.current = true;
    if (rafRef.current !== null && typeof cancelAnimationFrame === "function") {
      cancelAnimationFrame(rafRef.current);
      rafRef.current = null;
    }
    pendingPatchRef.current = null;
    const captured = activeRef.current;
    activeRef.current = null;
    if (!captured) return null;
    return writer(nextValue, captured.baseRevision, captured.originalValue);
  }, []);

  return {
    begin,
    preview,
    commit,
    cancel,
    isActive: () => activeRef.current !== null,
    current: () => activeRef.current,
  };
}
