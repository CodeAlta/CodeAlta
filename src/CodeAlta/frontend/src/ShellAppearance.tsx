import { useLayoutEffect, useMemo, useRef, useSyncExternalStore } from "react";
import { Classes } from "@blueprintjs/core";
import { boot } from "#neoastra";
import type { AppearancePreviewStore } from "./appearancePreview";
import { schemePalette, showAppearance, type ShownAppearance } from "./colorSchemes";
import { currentAppearance, rememberSplash } from "./startupScreen";

const noPreview = () => null;
const neverChanges = () => () => {};

function show(appearance: ShownAppearance) {
  showAppearance(document.documentElement, Classes.DARK, appearance);
}
function notifyNative(theme: ShownAppearance["theme"], persist: boolean, last: { current: string }) {
  const colors = currentAppearance(theme);
  if (persist) rememberSplash(colors);
  const key = `${theme}|${colors.background}`;
  if (!persist && last.current === key) return;
  last.current = key;
  void boot.appearance({ theme, background: colors.background, persist }, { timeoutMilliseconds: 8_000 }).catch(() => { if (last.current === key) last.current = ""; });
}

/** Only the main window supplies a committed baseline; scoped appearances and editor previews are display-only. */
export function ShellAppearance({ appearance, baseline = appearance, preview }: { appearance: ShownAppearance; baseline?: ShownAppearance | null; preview?: AppearancePreviewStore }) {
  const last = useRef("");
  const previewed = useSyncExternalStore(preview?.subscribe ?? neverChanges, preview?.get ?? noPreview);
  const shown: ShownAppearance = useMemo(() => previewed
    ? { theme: previewed.variant === "light" ? "light" : "dark", scheme: appearance.scheme, palette: schemePalette(previewed.scheme, previewed.variant) }
    : appearance, [appearance, previewed]);
  useLayoutEffect(() => {
    if (baseline) { show(baseline); notifyNative(baseline.theme, true, last); }
  }, [baseline]);
  useLayoutEffect(() => {
    show(shown);
    // Always restore the native frame too, even if the splash already has these colors.
    if (!previewed) { notifyNative(shown.theme, false, last); return; }
    const timer = window.setTimeout(() => notifyNative(shown.theme, false, last), 300);
    return () => window.clearTimeout(timer);
  }, [shown, previewed, baseline]);
  return null;
}
