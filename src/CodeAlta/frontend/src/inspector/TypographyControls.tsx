import { useCallback, useContext, useEffect, useMemo, useRef, useState } from "react";
import { Button, HTMLSelect, InputGroup, PopoverNext, Spinner, Tag } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { AltaReactContext } from "../pluginScript/PluginScript";
import { PropertyRow, ScrubNumericInput } from "./InspectorPrimitives";
import {
  buildCssFontStack,
  categoryBadgeLabel,
  clearFailedFontPreviews,
  createAltaFontPickerHost,
  FONT_CATEGORY_OPTIONS,
  isFontPreviewLoaded,
  primaryFontFamily,
  requestFontPreview,
  subscribeFontPreviews,
  SYSTEM_SAFE_FONTS,
  type FontCatalogItem,
  type FontCategoryFilter,
  type FontInstallInfo,
  type FontPickerHost,
} from "./fontPickerModel";

type LocalFontAccess = { queryLocalFonts?: () => Promise<readonly { family: string }[]> };

/** Row in the Web Fonts list that lazily loads its live WOFF2 preview as it scrolls into view. */
function RemoteFontRow({
  item,
  bundled,
  selected,
  installing,
  disabled,
  host,
  onSelect,
}: Readonly<{
  item: FontCatalogItem;
  bundled: boolean;
  selected: boolean;
  installing: boolean;
  disabled: boolean;
  host: FontPickerHost | null;
  onSelect: (item: FontCatalogItem) => void;
}>) {
  const rowRef = useRef<HTMLButtonElement | null>(null);
  const [previewReady, setPreviewReady] = useState(() => isFontPreviewLoaded(item.id));

  useEffect(() => {
    if (previewReady || !host) return;
    const unsub = subscribeFontPreviews(() => {
      if (isFontPreviewLoaded(item.id)) setPreviewReady(true);
    });
    const el = rowRef.current;
    if (!el || typeof IntersectionObserver === "undefined") {
      requestFontPreview(item.id, host);
      return unsub;
    }
    const observer = new IntersectionObserver(
      entries => {
        if (entries.some(e => e.isIntersecting)) {
          requestFontPreview(item.id, host);
          observer.disconnect();
        }
      },
      { rootMargin: "100px" },
    );
    observer.observe(el);
    return () => {
      observer.disconnect();
      unsub();
    };
  }, [item.id, host, previewReady]);

  const previewFamily = previewReady || bundled ? buildCssFontStack(item.family, item.category) : undefined;
  const weightHint = item.variable
    ? "Variable"
    : item.weights.length > 1
      ? `${item.weights.length} wts`
      : null;

  return (
    <button
      ref={rowRef}
      type="button"
      className={`ca-font-row${selected ? " is-selected" : ""}`}
      disabled={disabled || installing}
      title={`${item.family} · ${categoryBadgeLabel(item.category)}${item.license ? ` · ${item.license}` : ""}`}
      onClick={() => onSelect(item)}
    >
      <span className="ca-font-row-name" style={previewFamily ? { fontFamily: previewFamily } : undefined}>
        {item.family}
      </span>
      <span className="ca-font-row-meta">
        {weightHint && <span className="ca-font-row-sub">{weightHint}</span>}
        <Tag minimal className="ca-font-row-tag">{categoryBadgeLabel(item.category)}</Tag>
        {installing ? (
          <Spinner size={12} />
        ) : bundled ? (
          <span className="ca-font-row-icon is-bundled" title="Bundled in artifact">
            <AppIcon name="check" size={12} />
          </span>
        ) : (
          <span className="ca-font-row-icon" title="Download & bundle into artifact">
            <AppIcon name="download" size={12} />
          </span>
        )}
      </span>
    </button>
  );
}

/**
 * Reusable, artifact-agnostic font family picker.
 *
 * Automatically connects to the host's `artifact.fonts.*` RPC bridge via `AltaReactContext` (or an injected
 * `fontHost`), offering:
 * - Fonts already bundled in the artifact (`assets/fonts/`)
 * - 2,100+ open-source web fonts from Fontsource / Google Fonts with live CSP-safe WOFF2 previews and 1-click offline bundling
 * - Safe fallback stacks + optional system-installed fonts (`queryLocalFonts`) clearly badged as computer-local
 * - Direct local font file import (`.woff2`, `.woff`, `.ttf`, `.otf`) and custom CSS font stack entry
 */
export function FontPicker({
  value,
  localFonts = [],
  disabled = false,
  fontHost,
  onChange,
  onFontInstalled,
}: Readonly<{
  value: string;
  localFonts?: readonly string[];
  disabled?: boolean;
  fontHost?: FontPickerHost | null;
  onChange: (nextStack: string) => void;
  onFontInstalled?: (info: FontInstallInfo) => void;
}>) {
  const alta = useContext(AltaReactContext);
  const resolvedHost = useMemo<FontPickerHost | null>(() => {
    if (fontHost !== undefined) return fontHost;
    return alta?.rpc ? createAltaFontPickerHost(alta.rpc) : null;
  }, [fontHost, alta]);

  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const [category, setCategory] = useState<FontCategoryFilter>("all");
  const [limit, setLimit] = useState(60);
  const [catalogFonts, setCatalogFonts] = useState<readonly FontCatalogItem[]>([]);
  const [catalogTotal, setCatalogTotal] = useState(0);
  const [catalogOffline, setCatalogOffline] = useState(false);
  const [catalogLoading, setCatalogLoading] = useState(false);
  const [hostLocalFonts, setHostLocalFonts] = useState<readonly string[]>([]);
  const [installingId, setInstallingId] = useState<string | null>(null);
  const [importingFile, setImportingFile] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [systemFonts, setSystemFonts] = useState<readonly string[] | null>(null);
  const [systemFontsLoading, setSystemFontsLoading] = useState(false);
  const [systemFontsUnavailable, setSystemFontsUnavailable] = useState(false);
  const mountedRef = useRef(true);
  useEffect(() => {
    mountedRef.current = true;
    return () => { mountedRef.current = false; };
  }, []);

  // Retry any transiently failed previews whenever the picker reopens.
  useEffect(() => {
    if (open) clearFailedFontPreviews();
  }, [open]);

  const q = query.trim().toLowerCase();
  const activePrimary = primaryFontFamily(value);
  const canListSystemFonts = typeof window !== "undefined" && typeof (window as LocalFontAccess).queryLocalFonts === "function";

  // Merge prop-supplied localFonts with host-reported localFonts from assets/catalog.json.
  const mergedLocalFonts = useMemo(() => {
    const map = new Map<string, string>();
    for (const f of localFonts) {
      if (f.trim()) map.set(f.trim().toLowerCase(), f.trim());
    }
    for (const f of hostLocalFonts) {
      if (f.trim() && !map.has(f.trim().toLowerCase())) map.set(f.trim().toLowerCase(), f.trim());
    }
    return [...map.values()].sort((a, b) => a.localeCompare(b));
  }, [localFonts, hostLocalFonts]);

  const bundledSet = useMemo(
    () => new Set(mergedLocalFonts.map(f => f.toLowerCase())),
    [mergedLocalFonts],
  );

  // Reset pagination when search query or category changes.
  useEffect(() => { setLimit(60); }, [q, category]);

  // Fetch Fontsource catalog from host whenever the popover is open and filters change.
  useEffect(() => {
    if (!open || !resolvedHost) return;
    let cancelled = false;
    const timer = setTimeout(() => {
      setCatalogLoading(true);
      void resolvedHost.catalog({
        query: query.trim() || undefined,
        category: category === "all" ? undefined : category,
        limit,
      }).then(res => {
        if (cancelled) return;
        setCatalogLoading(false);
        if (res.status === "ok") {
          setCatalogFonts(res.fonts);
          setCatalogTotal(res.totalCount);
          setCatalogOffline(res.offline);
          setHostLocalFonts(res.localFonts);
        }
      }).catch(() => {
        if (!cancelled) setCatalogLoading(false);
      });
    }, query.trim() ? 140 : 0);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [open, resolvedHost, query, category, limit]);

  const filteredLocal = useMemo(
    () => mergedLocalFonts.filter(f => !q || f.toLowerCase().includes(q)),
    [mergedLocalFonts, q],
  );

  const filteredSafeStacks = useMemo(
    () => SYSTEM_SAFE_FONTS.filter(f =>
      (category === "all" || f.category === category)
      && (!q || f.name.toLowerCase().includes(q) || f.stack.toLowerCase().includes(q)),
    ),
    [q, category],
  );

  const filteredSystemInstalled = useMemo(
    () => (systemFonts ?? []).filter(f => !q || f.toLowerCase().includes(q)).slice(0, 80),
    [systemFonts, q],
  );

  const handleSelectRemote = useCallback(async (item: FontCatalogItem) => {
    if (installingId || importingFile) return;
    setError(null);
    const defaultStack = buildCssFontStack(item.family, item.category);
    if (bundledSet.has(item.family.toLowerCase()) || !resolvedHost) {
      setOpen(false);
      onChange(defaultStack);
      return;
    }

    setInstallingId(item.id);
    try {
      const res = await resolvedHost.install(item.id);
      if (res.status !== "ok") {
        if (mountedRef.current) setError(res.error || `Could not install ${item.family} (${res.status}).`);
        return;
      }
      onFontInstalled?.(res);
      if (!mountedRef.current) return;
      if (res.localFonts && res.localFonts.length > 0) {
        setHostLocalFonts(res.localFonts);
      } else {
        setHostLocalFonts(prev => prev.some(f => f.toLowerCase() === item.family.toLowerCase()) ? prev : [...prev, item.family]);
      }
      if (res.syncWarning) {
        setError(res.syncWarning);
        return;
      }
      setOpen(false);
      onChange(res.stack || defaultStack);
    } catch (err) {
      if (mountedRef.current) setError(err instanceof Error ? err.message : `Could not install ${item.family}.`);
    } finally {
      if (mountedRef.current) setInstallingId(null);
    }
  }, [bundledSet, importingFile, installingId, onChange, onFontInstalled, resolvedHost]);

  const handleImportFontFile = useCallback(async () => {
    if (!resolvedHost?.importFile || importingFile || installingId) return;
    setError(null);
    setImportingFile(true);
    try {
      const res = await resolvedHost.importFile();
      if (res.status === "canceled") return;
      if (res.status !== "ok") {
        if (mountedRef.current) setError(res.error || `Could not import font file (${res.status}).`);
        return;
      }
      onFontInstalled?.(res);
      if (!mountedRef.current) return;
      if (res.family) {
        setHostLocalFonts(prev => prev.some(f => f.toLowerCase() === res.family!.toLowerCase()) ? prev : [...prev, res.family!]);
      }
      if (res.syncWarning) {
        setError(res.syncWarning);
        return;
      }
      if (res.stack) {
        setOpen(false);
        onChange(res.stack);
      }
    } catch (err) {
      if (mountedRef.current) setError(err instanceof Error ? err.message : "Could not import font file.");
    } finally {
      if (mountedRef.current) setImportingFile(false);
    }
  }, [importingFile, installingId, onChange, onFontInstalled, resolvedHost]);

  const handleLoadSystemFonts = useCallback(async () => {
    if (!canListSystemFonts || systemFontsLoading) return;
    setSystemFontsLoading(true);
    setSystemFontsUnavailable(false);
    try {
      const raw = await (window as LocalFontAccess).queryLocalFonts!();
      const unique = [...new Set(raw.map(f => f.family?.trim()).filter((f): f is string => Boolean(f)))]
        .sort((a, b) => a.localeCompare(b));
      setSystemFonts(unique);
    } catch {
      setSystemFontsUnavailable(true);
    } finally {
      setSystemFontsLoading(false);
    }
  }, [canListSystemFonts, systemFontsLoading]);

  const primaryLabel = activePrimary || "System Sans";
  const busy = Boolean(installingId) || importingFile;

  return (
    <PopoverNext
      isOpen={open}
      onInteraction={next => { if (!disabled && !busy) { setOpen(next); if (!next) setError(null); } }}
      placement="left-start"
      content={
        <div className="ca-font-popover">
          <InputGroup
            size="small"
            leftIcon="search"
            placeholder={resolvedHost ? "Search 2,100+ fonts or enter stack…" : "Search or enter font stack…"}
            value={query}
            onValueChange={setQuery}
            rightElement={query ? (
              <Button size="small" variant="minimal" icon={<AppIcon name="close" size={12} />} aria-label="Clear font search" onClick={() => setQuery("")} />
            ) : undefined}
          />

          <div className="ca-font-categories" role="tablist" aria-label="Font categories">
            {FONT_CATEGORY_OPTIONS.map(opt => (
              <button
                key={opt.id}
                type="button"
                role="tab"
                aria-selected={category === opt.id}
                className={`ca-font-cat-pill${category === opt.id ? " is-active" : ""}`}
                onClick={() => setCategory(opt.id)}
              >
                {opt.label}
              </button>
            ))}
          </div>

          {error && <div className="ca-font-error" role="alert">{error}</div>}

          <div className="ca-font-list">
            {filteredLocal.length > 0 && (
              <>
                <div className="ca-font-group-label">Artifact Fonts</div>
                {filteredLocal.map(f => {
                  const selected = activePrimary.toLowerCase() === f.toLowerCase();
                  return (
                    <button
                      key={`local:${f}`}
                      type="button"
                      className={`ca-font-row${selected ? " is-selected" : ""}`}
                      disabled={busy}
                      onClick={() => { setOpen(false); onChange(buildCssFontStack(f)); }}
                    >
                      <span className="ca-font-row-name" style={{ fontFamily: buildCssFontStack(f) }}>{f}</span>
                      <span className="ca-font-row-meta">
                        <Tag minimal intent="primary" className="ca-font-row-tag">Local</Tag>
                        {selected && <span className="ca-font-row-icon is-bundled"><AppIcon name="check" size={12} /></span>}
                      </span>
                    </button>
                  );
                })}
              </>
            )}

            {resolvedHost && (
              <>
                <div className="ca-font-group-head">
                  <span className="ca-font-group-label">
                    {q ? "Web Fonts" : "Featured & Web Fonts"}
                    {catalogTotal > 0 ? ` (${catalogTotal.toLocaleString()})` : ""}
                  </span>
                  {catalogOffline && <Tag minimal className="ca-font-row-tag">Offline</Tag>}
                  {catalogLoading && <Spinner size={11} />}
                </div>
                {catalogFonts.map(item => (
                  <RemoteFontRow
                    key={item.id}
                    item={item}
                    bundled={bundledSet.has(item.family.toLowerCase())}
                    selected={activePrimary.toLowerCase() === item.family.toLowerCase()}
                    installing={installingId === item.id}
                    disabled={busy}
                    host={resolvedHost}
                    onSelect={it => void handleSelectRemote(it)}
                  />
                ))}
                {!catalogLoading && catalogFonts.length === 0 && q && (
                  <div className="ca-font-empty">No web fonts match “{query.trim()}”.</div>
                )}
                {catalogTotal > catalogFonts.length && catalogFonts.length < 200 && (
                  <button
                    type="button"
                    className="ca-font-more-btn"
                    disabled={catalogLoading || busy}
                    onClick={() => setLimit(prev => Math.min(200, prev + 60))}
                  >
                    Show more web fonts ({catalogFonts.length} of {catalogTotal.toLocaleString()})
                  </button>
                )}
              </>
            )}

            {filteredSafeStacks.length > 0 && (
              <>
                <div className="ca-font-group-label">System & Safe Stacks</div>
                {filteredSafeStacks.map(f => (
                  <button
                    key={f.name}
                    type="button"
                    className={`ca-font-row${value.trim() === f.stack ? " is-selected" : ""}`}
                    disabled={busy}
                    onClick={() => { setOpen(false); onChange(f.stack); }}
                  >
                    <span className="ca-font-row-name" style={{ fontFamily: f.stack }}>{f.name}</span>
                    <Tag minimal className="ca-font-row-tag">{categoryBadgeLabel(f.category)}</Tag>
                  </button>
                ))}
              </>
            )}

            {canListSystemFonts && (
              <>
                <div className="ca-font-group-head">
                  <span className="ca-font-group-label">Installed on This Computer</span>
                  {systemFonts === null && (
                    <button
                      type="button"
                      className="ca-font-inline-link"
                      disabled={systemFontsLoading || busy}
                      onClick={() => void handleLoadSystemFonts()}
                    >
                      {systemFontsLoading ? "Loading…" : "Browse…"}
                    </button>
                  )}
                </div>
                {systemFontsUnavailable && (
                  <div className="ca-font-empty">Installed system fonts could not be listed.</div>
                )}
                {filteredSystemInstalled.map(fam => (
                  <button
                    key={`sys:${fam}`}
                    type="button"
                    className={`ca-font-row${activePrimary.toLowerCase() === fam.toLowerCase() ? " is-selected" : ""}`}
                    disabled={busy}
                    title={`${fam} — installed only on this computer (may fall back on other machines)`}
                    onClick={() => { setOpen(false); onChange(buildCssFontStack(fam, category === "all" ? undefined : category)); }}
                  >
                    <span className="ca-font-row-name" style={{ fontFamily: buildCssFontStack(fam) }}>{fam}</span>
                    <Tag minimal className="ca-font-row-tag">This PC</Tag>
                  </button>
                ))}
              </>
            )}
          </div>

          <div className="ca-font-footer">
            {resolvedHost?.importFile && (
              <Button
                size="small"
                variant="minimal"
                icon={<AppIcon name="folderInput" size={12} />}
                loading={importingFile}
                disabled={busy}
                onClick={() => void handleImportFontFile()}
              >
                Import font…
              </Button>
            )}
            {query.trim() && (
              <button
                type="button"
                className="ca-font-custom-btn"
                disabled={busy}
                onClick={() => { setOpen(false); onChange(query.trim()); }}
              >
                Use “{query.trim()}”
              </button>
            )}
          </div>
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
  fontHost,
  onChange,
  onFontInstalled,
}: Readonly<{
  fontFamily: string;
  fontSizePx: number;
  fontWeight: number;
  lineHeight: number;
  letterSpacingEm?: number;
  localFonts?: readonly string[];
  disabled?: boolean;
  fontHost?: FontPickerHost | null;
  onChange: (patch: Readonly<{ fontFamily?: string; fontSize?: string; fontWeight?: number; lineHeight?: number; letterSpacing?: string }>) => void;
  onFontInstalled?: (info: FontInstallInfo) => void;
}>) {
  return (
    <div className="ca-text-style-picker">
      <PropertyRow label="Family">
        <FontPicker
          value={fontFamily}
          localFonts={localFonts}
          disabled={disabled}
          fontHost={fontHost}
          onChange={ff => onChange({ fontFamily: ff })}
          onFontInstalled={onFontInstalled}
        />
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
