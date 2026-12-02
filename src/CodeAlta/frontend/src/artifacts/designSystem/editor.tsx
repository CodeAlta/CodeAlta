import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Button, Callout, HTMLSelect, InputGroup, NonIdealState, Spinner, Tab, Tabs, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import { useAlta } from "../../pluginScript/PluginScript";
import { AltaError } from "../../pluginScript/alta";
import type { ArtifactEditorState } from "../artifactEditorCalls";
import { findTokenDependents, formatApcaLc, formatWcagRatio, isContrastAttention, safePreviewColor } from "./auditModel";
import {
  FontPicker,
  InspectorHeader,
  PropertyPanel,
  PropertyRow,
  PropertySection,
  ScrubNumericInput,
  SegmentedProperty,
  SizeAxisInput,
  TextStylePicker,
  TokenColorPicker,
  TokenMatrixTable,
  usePropertyGesture,
  type GestureConflictState,
  type InspectorTokenOption,
  type TokenMatrixRow,
} from "../../inspector";

type DsToken = Readonly<{
  path: string;
  id: string;
  type: string;
  group: string;
  cssVariable: string;
  cssValue: string;
  isAlias: boolean;
  aliasTarget?: string | null;
  aliasChain?: readonly string[];
  description?: string | null;
  provenance?: string | null;
  contrastAgainst?: string | null;
  contrastRole?: string | null;
  sourceFile?: string;
}>;

type DsContrastEntry = Readonly<{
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

type DsDiagnostic = Readonly<{ code: string; severity: string; message: string; path?: string | null }>;
type DsDecision = Readonly<{ id: string; group: string; title: string; status: string; notes?: string | null }>;
type DsBoardArtboard = Readonly<{ id: string; page: string; title: string; file: string; x: number; y: number; width: number; height: number; sizing: "fixed" | "flow"; radius: number; mode?: string | null }>;

type DsModel = Readonly<{
  title: string;
  defaultMode: string;
  modes: readonly string[];
  tokensByMode: Readonly<Record<string, readonly DsToken[]>>;
  audit: Readonly<{ contrast: readonly DsContrastEntry[]; diagnostics: readonly DsDiagnostic[]; wcagFailureCount?: number }>;
  drift: Readonly<{ hasReceipt: boolean; hasManualEdits?: boolean; manualEdits: readonly string[]; inputsChanged: readonly string[] }>;
  assets: Readonly<{ assets: readonly Readonly<{ path: string; kind: string; family?: string | null; rights: string }>[] }>;
  decisions: Readonly<{ decisions: readonly DsDecision[] }>;
  board?: Readonly<{ artboards: readonly DsBoardArtboard[] }> | null;
  guidelines?: string;
}>;

function parseDimension(cssValue: string): Readonly<{ num: number; unit: string }> | null {
  const m = /^(-?[0-9]+(?:\.[0-9]+)?)\s*(px|rem|em|%|ms|s)?$/iu.exec(cssValue.trim());
  if (!m) return null;
  const num = Number(m[1]);
  if (!Number.isFinite(num)) return null;
  return { num, unit: m[2] ?? "px" };
}

function parseTypographyCss(cssValue: string): Readonly<{ fontFamily: string; fontSizePx: number; fontWeight: number; lineHeight: number }> {
  // Typography shorthand like "600 1.5rem/1.25 Inter, sans-serif" or fallback defaults.
  const m = /^(\d{3})\s+([0-9.]+)(px|rem)\/([0-9.]+)\s+(.+)$/u.exec(cssValue.trim());
  if (m) {
    const rawSize = Number(m[2]);
    const fontSizePx = m[3] === "rem" ? Math.round(rawSize * 16) : Math.round(rawSize);
    return { fontWeight: Number(m[1]), fontSizePx, lineHeight: Number(m[4]), fontFamily: m[5]!.trim() };
  }
  return { fontWeight: 400, fontSizePx: 16, lineHeight: 1.5, fontFamily: "Inter, system-ui, sans-serif" };
}

export default function DesignSystemEditor() {
  const alta = useAlta();
  const [editorState, setEditorState] = useState<ArtifactEditorState | null>(null);
  const [model, setModel] = useState<DsModel | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [tab, setTab] = useState<"properties" | "tokens" | "audit" | "export">("properties");
  const [mode, setMode] = useState("light");
  const [conflict, setConflict] = useState<GestureConflictState | null>(null);
  const [exportFormat, setExportFormat] = useState("css");
  const [exportOutput, setExportOutput] = useState<string>("");
  const [exportLoading, setExportLoading] = useState(false);
  const [copied, setCopied] = useState(false);
  const [addingToken, setAddingToken] = useState(false);
  const [newPath, setNewPath] = useState("color.highlight");
  const [newType, setNewType] = useState("color");
  const [newVal, setNewVal] = useState("#0EA5E9");
  const [auditModeFilter, setAuditModeFilter] = useState<string>("all");
  const [showPassingPairs, setShowPassingPairs] = useState(false);
  const [confirmDeletePath, setConfirmDeletePath] = useState<string | null>(null);

  const sendPreview = useCallback((patch: Record<string, unknown>) => {
    void alta.rpc.invoke("artifact.preview", patch).catch(() => undefined);
  }, [alta]);

  const gesture = usePropertyGesture<string>(sendPreview);
  const revisionRef = useRef("");
  const loadGenRef = useRef(0);

  const loadModel = useCallback(async () => {
    const gen = ++loadGenRef.current;
    try {
      const res = await alta.rpc.invoke("get-model", {}) as { output?: DsModel | null };
      if (gen !== loadGenRef.current) return;
      if (res?.output) {
        setModel(res.output);
        setMode(prev => (res.output!.modes.includes(prev) ? prev : res.output!.defaultMode));
        setError(null);
      }
    } catch (err) {
      if (gen !== loadGenRef.current) return;
      setError(err instanceof Error ? err.message : "Could not load design system model.");
    } finally {
      if (gen === loadGenRef.current) setLoading(false);
    }
  }, [alta]);

  useEffect(() => {
    let active = true;
    let stop: (() => void) | null = null;
    void alta.rpc.invoke("artifact.state").then(s => {
      if (!active) return;
      const st = s as ArtifactEditorState;
      revisionRef.current = st.revision;
      setEditorState(st);
      void loadModel();
    }).catch(() => undefined);

    void alta.rpc.subscribe("artifact.state", next => {
      if (!active) return;
      const st = next as ArtifactEditorState;
      const revChanged = st.revision !== revisionRef.current;
      revisionRef.current = st.revision;
      setEditorState(st);
      if (revChanged) void loadModel();
    }).then(unsub => {
      if (!active) unsub();
      else stop = unsub;
    }).catch(() => undefined);

    return () => { active = false; stop?.(); };
  }, [alta, loadModel]);

  // Refresh export preview when Export tab or format changes.
  useEffect(() => {
    if (tab !== "export" || !model) return;
    let active = true;
    setExportLoading(true);
    void alta.rpc.invoke("export-format", { format: exportFormat, mode }).then(res => {
      if (!active) return;
      const out = (res as { output?: { content?: string; text?: string } | string | null })?.output;
      if (typeof out === "string") setExportOutput(out);
      else if (out && typeof out === "object") setExportOutput(out.content ?? out.text ?? JSON.stringify(out, null, 2));
      else setExportOutput("");
      setExportLoading(false);
    }).catch(() => { if (active) setExportLoading(false); });
    return () => { active = false; };
  }, [tab, exportFormat, mode, model, alta]);

  const currentTokens = useMemo(() => model?.tokensByMode[mode] ?? [], [model, mode]);
  const tokenMap = useMemo(() => {
    const map = new Map<string, DsToken>();
    for (const t of currentTokens) map.set(t.path, t);
    return map;
  }, [currentTokens]);

  const tokenOptions = useMemo<InspectorTokenOption[]>(() =>
    currentTokens.map(t => ({ path: t.path, cssVar: t.cssVariable, value: t.cssValue, type: t.type, group: t.group, description: t.description })),
    [currentTokens],
  );

  const localFonts = useMemo(() =>
    (model?.assets?.assets ?? []).filter(a => a.kind === "font" && a.family).map(a => a.family!),
    [model],
  );

  const matrixRows = useMemo<TokenMatrixRow[]>(() => {
    if (!model) return [];
    const defaultTokens = model.tokensByMode[model.defaultMode] ?? [];
    const allPaths = new Set<string>(defaultTokens.map(t => t.path));
    for (const list of Object.values(model.tokensByMode)) for (const t of list) allPaths.add(t.path);
    return [...allPaths].sort().map(path => {
      const sample = model.tokensByMode[model.defaultMode]?.find(t => t.path === path)
        ?? Object.values(model.tokensByMode).flat().find(t => t.path === path)!;
      const valuesByMode: Record<string, { authored: string; resolved: string; isAlias?: boolean }> = {};
      for (const m of model.modes) {
        const tok = model.tokensByMode[m]?.find(t => t.path === path);
        if (tok) {
          valuesByMode[m] = {
            authored: tok.isAlias && tok.aliasTarget ? `{${tok.aliasTarget}}` : tok.cssValue,
            resolved: tok.cssValue,
            isAlias: tok.isAlias,
          };
        }
      }
      return { path, type: sample.type, group: sample.group, cssVariable: sample.cssVariable, valuesByMode };
    });
  }, [model]);

  const runTokenCommit = useCallback(async (tok: DsToken, nextValue: unknown, baseRevision?: string, originalValue?: unknown, targetMode?: string) => {
    const rev = baseRevision || revisionRef.current;
    const opMode = targetMode ?? mode;
    const payload = { path: tok.path, value: nextValue, type: tok.type, mode: opMode };
    try {
      await alta.rpc.invoke("artifact.operate", { operation: "set-token", input: payload, expectedRevision: rev });
      setConflict(null);
      await loadModel();
    } catch (err) {
      if (err instanceof AltaError && err.code === "artifact.conflict") {
        // Refresh state to obtain the authoritative latest revision before presenting reconciliation choices.
        const latestState = await alta.rpc.invoke("artifact.state").catch(() => null) as ArtifactEditorState | null;
        const authoritativeRev = latestState?.revision || revisionRef.current;
        if (authoritativeRev) revisionRef.current = authoritativeRev;
        await loadModel();
        setConflict({
          label: tok.path,
          baseRevision: rev,
          currentRevision: authoritativeRev,
          originalValue: originalValue ?? tok.cssValue,
          mineValue: nextValue,
          onKeepCurrent: () => {
            sendPreview({ clear: true });
            setConflict(null);
            void loadModel();
          },
          onApplyMine: () => {
            void runTokenCommit(tok, nextValue, authoritativeRev, originalValue, opMode);
          },
          onRestoreBefore: () => {
            void runTokenCommit(tok, originalValue ?? tok.cssValue, authoritativeRev, originalValue, opMode);
          },
        });
      } else {
        setError(err instanceof Error ? err.message : "Could not update token.");
      }
    }
  }, [alta, loadModel, mode, sendPreview]);

  const handleDeleteToken = useCallback(async (path: string) => {
    try {
      setConfirmDeletePath(null);
      await alta.rpc.invoke("delete-token", { path });
      const curSel = editorState?.selection?.[0];
      if (curSel === `tok:${path}` || curSel === path) {
        await alta.rpc.invoke("artifact.select", { ids: [] });
      }
      await loadModel();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not delete token.");
    }
  }, [alta, editorState?.selection, loadModel]);

  const handleAddToken = useCallback(async () => {
    const cleanPath = newPath.trim();
    const cleanVal = newVal.trim();
    if (!cleanPath || !cleanVal) return;
    try {
      await alta.rpc.invoke("set-token", { path: cleanPath, value: cleanVal, type: newType, mode });
      setAddingToken(false);
      await loadModel();
      await alta.rpc.invoke("artifact.select", { ids: [`tok:${cleanPath}`] });
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not add token.");
    }
  }, [alta, loadModel, mode, newPath, newType, newVal]);

  const primarySelection = editorState?.selection?.[0] ?? null;
  const selectedToken = useMemo(() => {
    if (!primarySelection) return null;
    if (primarySelection.startsWith("tok:")) return tokenMap.get(primarySelection.slice(4)) ?? null;
    if (primarySelection.startsWith("type:")) return tokenMap.get(`typography.${primarySelection.slice(5)}`) ?? null;
    return tokenMap.get(primarySelection) ?? null;
  }, [primarySelection, tokenMap]);

  useEffect(() => { setConfirmDeletePath(null); }, [selectedToken?.path]);

  const selectedTokenDependents = useMemo(
    () => (selectedToken ? findTokenDependents(model?.tokensByMode, selectedToken.path) : []),
    [model?.tokensByMode, selectedToken],
  );

  const selectedArtboard = useMemo(() => {
    if (!primarySelection || !primarySelection.startsWith("board:") || !model?.board) return null;
    const id = primarySelection.slice(6);
    return model.board.artboards.find(a => a.id === id) ?? null;
  }, [primarySelection, model]);

  const coreColorTokens = useMemo(() => {
    const priority = ["color.surface", "color.surface-alt", "color.ink", "color.ink-muted", "color.accent", "color.secondary", "color.danger", "color.success", "color.border"];
    const found: DsToken[] = [];
    for (const p of priority) {
      const t = tokenMap.get(p);
      if (t) found.push(t);
    }
    if (found.length === 0) {
      return currentTokens.filter(t => t.type === "color").slice(0, 8);
    }
    return found;
  }, [tokenMap, currentTokens]);

  const coreSpaceTokens = useMemo(() => {
    const order = ["xs", "sm", "md", "lg", "xl", "2xl", "3xl"];
    return currentTokens
      .filter(t => t.group === "space")
      .sort((a, b) => {
        const ka = a.path.replace(/^space\./u, "");
        const kb = b.path.replace(/^space\./u, "");
        const ia = order.indexOf(ka);
        const ib = order.indexOf(kb);
        if (ia !== -1 || ib !== -1) return (ia === -1 ? 99 : ia) - (ib === -1 ? 99 : ib);
        return ka.localeCompare(kb);
      });
  }, [currentTokens]);

  const coreRadiusTokens = useMemo(() => {
    const order = ["none", "xs", "sm", "md", "lg", "xl", "full", "pill"];
    return currentTokens
      .filter(t => t.group === "radius")
      .sort((a, b) => {
        const ka = a.path.replace(/^radius\./u, "");
        const kb = b.path.replace(/^radius\./u, "");
        const ia = order.indexOf(ka);
        const ib = order.indexOf(kb);
        if (ia !== -1 || ib !== -1) return (ia === -1 ? 99 : ia) - (ib === -1 ? 99 : ib);
        return ka.localeCompare(kb);
      });
  }, [currentTokens]);

  const wcagFailures = useMemo(
    () => (model?.audit.contrast ?? []).filter(c => c.wcagStatus === "fail"),
    [model],
  );
  const manualReviewPairs = useMemo(
    () => (model?.audit.contrast ?? []).filter(c => c.wcagStatus === "manual-review"),
    [model],
  );

  const renderColorTokenRow = (tok: DsToken) => {
    const bgColor = tok.contrastAgainst ? tokenMap.get(tok.contrastAgainst)?.cssValue ?? null : null;
    return (
      <PropertyRow key={tok.path} label={tok.path.replace(/^color\./u, "")} hint={`${tok.path} · ${tok.cssVariable}`}>
        <TokenColorPicker
          value={tok.isAlias && tok.aliasTarget ? `{${tok.aliasTarget}}` : tok.cssValue}
          resolvedColor={tok.cssValue}
          isAlias={tok.isAlias}
          aliasTarget={tok.aliasTarget}
          tokens={tokenOptions.filter(o => o.path !== tok.path)}
          contrastAgainstColor={bgColor}
          contrastRole={tok.contrastRole ?? "normal-text"}
          onBegin={() => gesture.begin(revisionRef.current, tok.cssValue)}
          onPreview={next => gesture.preview(next, { cssVars: { [tok.cssVariable]: next } })}
          onCancel={() => gesture.cancel({ cssVars: { [tok.cssVariable]: null } })}
          onCommit={next => {
            void gesture.commit(next, (v, rev, orig) => runTokenCommit(tok, v, rev, orig));
          }}
        />
      </PropertyRow>
    );
  };

  const renderDimensionTokenRow = (tok: DsToken, prefix = "↔") => {
    const dim = parseDimension(tok.cssValue);
    return (
      <PropertyRow key={tok.path} label={tok.path.replace(/^(?:space|radius)\./u, "")} hint={`${tok.path} · ${tok.cssVariable}`}>
        <ScrubNumericInput
          prefix={prefix}
          value={dim?.num ?? null}
          unit={dim?.unit ?? "px"}
          min={0}
          max={256}
          step={dim?.unit === "rem" ? 0.125 : 2}
          onBegin={() => gesture.begin(revisionRef.current, tok.cssValue)}
          onPreview={n => {
            const css = `${n}${dim?.unit ?? "px"}`;
            gesture.preview(css, { cssVars: { [tok.cssVariable]: css } });
          }}
          onCancel={() => gesture.cancel({ cssVars: { [tok.cssVariable]: null } })}
          onCommit={n => {
            const css = `${n}${dim?.unit ?? "px"}`;
            void gesture.commit(css, (v, rev, orig) => runTokenCommit(tok, v, rev, orig));
          }}
        />
      </PropertyRow>
    );
  };

  if (loading && !model) {
    return (
      <div className="ca-ds-editor" style={{ alignItems: "center", justifyContent: "center" }}>
        <Spinner size={24} />
      </div>
    );
  }

  if (!model) {
    return <NonIdealState icon="warning-sign" title="Design system unavailable" description={error ?? "Could not read tokens."} />;
  }

  const headerKind = selectedToken ? selectedToken.type : selectedArtboard ? "Artboard" : "System";
  const headerTitle = selectedToken ? selectedToken.path : selectedArtboard ? selectedArtboard.title : model.title;
  const headerSubtitle = selectedToken
    ? selectedToken.cssVariable
    : selectedArtboard
      ? `${selectedArtboard.width} × ${selectedArtboard.height}`
      : `${currentTokens.length} tokens · ${model.modes.length} mode${model.modes.length === 1 ? "" : "s"}`;

  return (
    <div className="ca-ds-editor">
      <PropertyPanel
        conflict={conflict}
        header={
          <InspectorHeader
            kind={headerKind}
            title={headerTitle}
            subtitle={headerSubtitle}
            canUndo={editorState?.canUndo}
            canRedo={editorState?.canRedo}
            onUndo={() => void alta.rpc.invoke("artifact.undo").then(() => loadModel())}
            onRedo={() => void alta.rpc.invoke("artifact.redo").then(() => loadModel())}
            actions={
              selectedToken || selectedArtboard ? (
                <Tooltip content="Clear selection">
                  <Button size="small" minimal icon={<AppIcon name="close" size={12} />} aria-label="Clear selection" onClick={() => void alta.rpc.invoke("artifact.select", { ids: [] })} />
                </Tooltip>
              ) : undefined
            }
          />
        }
      >
        {error && (
          <Callout intent="danger" compact style={{ margin: 8 }}>
            {error}
          </Callout>
        )}

        {model.drift.manualEdits.length > 0 && (
          <Callout intent="warning" compact style={{ margin: 8 }} title="Manual edits detected">
            <div style={{ marginBottom: 6 }}>
              Generated file(s) changed externally: <code>{model.drift.manualEdits.join(", ")}</code>
            </div>
            <Button size="small" intent="warning" onClick={() => void alta.rpc.invoke("sync", { force: true }).then(() => loadModel())}>
              Regenerate outputs
            </Button>
          </Callout>
        )}

        <Tabs
          id="ds-editor-tabs"
          className="ca-ds-editor-tabs"
          selectedTabId={tab}
          onChange={id => setTab(id as typeof tab)}
          renderActiveTabPanelOnly
        >
          <Tab
            id="properties"
            title="Properties"
            panel={
              <div>
                <PropertySection title="Mode" defaultOpen>
                  <PropertyRow label="Theme mode">
                    <SegmentedProperty
                      value={mode}
                      options={model.modes.map(m => ({ value: m, label: m[0]!.toUpperCase() + m.slice(1) }))}
                      onChange={next => {
                        setMode(next);
                        sendPreview({ mode: next });
                      }}
                    />
                  </PropertyRow>
                </PropertySection>

                {selectedArtboard && (
                  <PropertySection
                    title="Artboard Frame"
                    defaultOpen
                    action={
                      <Tooltip content="Clear selection">
                        <Button size="small" minimal icon={<AppIcon name="close" size={12} />} aria-label="Clear artboard selection" onClick={() => void alta.rpc.invoke("artifact.select", { ids: [] })} />
                      </Tooltip>
                    }
                  >
                    <PropertyRow label="Size">
                      <SizeAxisInput
                        width={selectedArtboard.width}
                        height={selectedArtboard.height}
                        sizing={selectedArtboard.sizing}
                        onChange={patch => void alta.rpc.invoke("resize-artboard", { id: selectedArtboard.id, ...patch }).then(() => loadModel())}
                      />
                    </PropertyRow>
                    <PropertyRow label="Position">
                      <div className="ca-size-axis" style={{ gridTemplateColumns: "1fr 1fr" }}>
                        <ScrubNumericInput prefix="X" value={selectedArtboard.x} unit="px" step={16} onCommit={x => void alta.rpc.invoke("move-artboard", { id: selectedArtboard.id, x, y: selectedArtboard.y }).then(() => loadModel())} />
                        <ScrubNumericInput prefix="Y" value={selectedArtboard.y} unit="px" step={16} onCommit={y => void alta.rpc.invoke("move-artboard", { id: selectedArtboard.id, x: selectedArtboard.x, y }).then(() => loadModel())} />
                      </div>
                    </PropertyRow>
                    <PropertyRow label="Radius">
                      <ScrubNumericInput prefix="R" value={selectedArtboard.radius} unit="px" min={0} max={64} step={2} onCommit={radius => void alta.rpc.invoke("resize-artboard", { id: selectedArtboard.id, radius }).then(() => loadModel())} />
                    </PropertyRow>
                  </PropertySection>
                )}

                {selectedToken && (
                  <PropertySection
                    title="Selected Token"
                    defaultOpen
                    action={
                      <Tooltip content="Clear selection">
                        <Button size="small" minimal icon={<AppIcon name="close" size={12} />} aria-label="Clear token selection" onClick={() => void alta.rpc.invoke("artifact.select", { ids: [] })} />
                      </Tooltip>
                    }
                  >
                    {selectedToken.type === "color" && renderColorTokenRow(selectedToken)}
                    {(selectedToken.type === "dimension" || selectedToken.type === "number") && renderDimensionTokenRow(selectedToken)}
                    {selectedToken.type === "fontFamily" && (
                      <PropertyRow label="Font stack">
                        <FontPicker
                          value={selectedToken.cssValue}
                          localFonts={localFonts}
                          onChange={ff => void runTokenCommit(selectedToken, ff)}
                        />
                      </PropertyRow>
                    )}
                    {selectedToken.type === "typography" && (() => {
                      const parsed = parseTypographyCss(selectedToken.cssValue);
                      return (
                        <TextStylePicker
                          fontFamily={parsed.fontFamily}
                          fontSizePx={parsed.fontSizePx}
                          fontWeight={parsed.fontWeight}
                          lineHeight={parsed.lineHeight}
                          localFonts={localFonts}
                          onChange={patch => void alta.rpc.invoke("set-typography-style", { name: selectedToken.path, mode, ...patch }).then(() => loadModel())}
                        />
                      );
                    })()}
                    {!["color", "dimension", "number", "fontFamily", "typography"].includes(selectedToken.type) && (
                      <PropertyRow label="Value">
                        <InputGroup
                          size="small"
                          fill
                          defaultValue={selectedToken.cssValue}
                          onKeyDown={e => {
                            if (e.key === "Enter") void runTokenCommit(selectedToken, (e.currentTarget as HTMLInputElement).value);
                          }}
                        />
                      </PropertyRow>
                    )}
                    {selectedToken.provenance && (
                      <PropertyRow label="Source">
                        <Tag minimal>{selectedToken.provenance}</Tag>
                      </PropertyRow>
                    )}
                    {selectedToken.description && (
                      <PropertyRow label="Notes">
                        <span style={{ opacity: 0.8 }}>{selectedToken.description}</span>
                      </PropertyRow>
                    )}
                    <div className="ca-ds-token-danger-footer">
                      {confirmDeletePath === selectedToken.path ? (
                        <Callout intent="danger" compact className="ca-ds-delete-confirm" title={`Delete ${selectedToken.path}?`}>
                          <p>
                            {selectedTokenDependents.length > 0
                              ? `Referenced by ${selectedTokenDependents.join(", ")}. Deleting it will leave unresolved reference(s). `
                              : "Removes this token from all modes. "}
                            You can restore it with Undo (Ctrl+Z).
                          </p>
                          <div className="ca-ds-delete-confirm-actions">
                            <Button size="small" minimal onClick={() => setConfirmDeletePath(null)}>Cancel</Button>
                            <Button size="small" intent="danger" onClick={() => void handleDeleteToken(selectedToken.path)}>Delete</Button>
                          </div>
                        </Callout>
                      ) : (
                        <Tooltip content="Permanently delete this token from all modes">
                          <Button
                            size="small"
                            minimal
                            intent="danger"
                            alignText="start"
                            icon={<AppIcon name="trash" size={12} />}
                            onClick={() => setConfirmDeletePath(selectedToken.path)}
                          >
                            Delete token…
                          </Button>
                        </Tooltip>
                      )}
                    </div>
                  </PropertySection>
                )}

                <PropertySection title="Core Palette" badge={coreColorTokens.length} defaultOpen={!selectedArtboard}>
                  {coreColorTokens.map(renderColorTokenRow)}
                </PropertySection>

                {coreSpaceTokens.length > 0 && (
                  <PropertySection title="Spacing" badge={coreSpaceTokens.length} defaultOpen={!selectedToken && !selectedArtboard}>
                    {coreSpaceTokens.map(t => renderDimensionTokenRow(t, "↔"))}
                  </PropertySection>
                )}

                {coreRadiusTokens.length > 0 && (
                  <PropertySection title="Border Radius" badge={coreRadiusTokens.length} defaultOpen={false}>
                    {coreRadiusTokens.map(t => renderDimensionTokenRow(t, "⌜"))}
                  </PropertySection>
                )}
              </div>
            }
          />

          <Tab
            id="tokens"
            title={`Tokens (${matrixRows.length})`}
            panel={
              <div style={{ display: "flex", flexDirection: "column", height: "100%" }}>
                {addingToken && (
                  <div style={{ padding: 8, borderBottom: "1px solid var(--ca-border-subtle, rgba(128,128,128,0.2))", display: "flex", flexDirection: "column", gap: 6 }}>
                    <InputGroup size="small" placeholder="Token path (e.g. color.highlight)" value={newPath} onValueChange={setNewPath} />
                    <div style={{ display: "flex", gap: 6 }}>
                      <HTMLSelect minimal value={newType} onChange={e => setNewType(e.currentTarget.value)}>
                        <option value="color">color</option>
                        <option value="dimension">dimension</option>
                        <option value="fontFamily">fontFamily</option>
                        <option value="number">number</option>
                      </HTMLSelect>
                      <InputGroup size="small" fill placeholder="Value" value={newVal} onValueChange={setNewVal} />
                    </div>
                    <div style={{ display: "flex", justifyContent: "flex-end", gap: 6 }}>
                      <Button size="small" minimal onClick={() => setAddingToken(false)}>Cancel</Button>
                      <Button size="small" intent="primary" onClick={() => void handleAddToken()}>Add</Button>
                    </div>
                  </div>
                )}
                <TokenMatrixTable
                  modes={model.modes}
                  rows={matrixRows}
                  selectedPath={selectedToken?.path ?? null}
                  onSelect={path => {
                    void alta.rpc.invoke("artifact.select", { ids: [`tok:${path}`] });
                    setTab("properties");
                  }}
                  onEditCell={(path, targetMode, nextValue) => {
                    const tok = model.tokensByMode[targetMode]?.find(t => t.path === path);
                    if (tok) void runTokenCommit(tok, nextValue, undefined, undefined, targetMode);
                  }}
                  onDelete={path => void handleDeleteToken(path)}
                  onAddToken={() => setAddingToken(v => !v)}
                />
              </div>
            }
          />

          <Tab
            id="audit"
            title={(wcagFailures.length + manualReviewPairs.length) > 0 ? `Audit (${wcagFailures.length + manualReviewPairs.length})` : "Audit"}
            panel={tab === "audit" ? (() => {
              const allPairs = (model.audit?.contrast ?? []).filter(c => auditModeFilter === "all" || c.mode === auditModeFilter);
              const attentionPairs = allPairs.filter(isContrastAttention).sort((a, b) => (a.wcagRatio ?? -1) - (b.wcagRatio ?? -1));
              const passingPairs = allPairs.filter(c => !isContrastAttention(c));
              const renderPair = (entry: DsContrastEntry, idx: number, showFix: boolean) => {
                const ratioText = formatWcagRatio(entry.wcagRatio);
                const apcaText = formatApcaLc(entry.apcaLc);
                const fgPreview = safePreviewColor(entry.foregroundColor, "var(--text, #e2e8f0)");
                const bgPreview = safePreviewColor(entry.backgroundColor, "var(--panel-2, #1e242c)");
                const canJumpToToken = (model.tokensByMode[entry.mode] ?? []).some(t => t.path === entry.foregroundToken);
                return (
                  <div key={`${entry.mode}-${entry.foregroundToken}-${entry.backgroundToken}-${idx}`} className="ca-ds-audit-item" title={entry.note ?? undefined}>
                    <div className="ca-ds-audit-pair">
                      <span
                        className="ca-color-contrast-sample"
                        style={{ background: bgPreview, color: fgPreview, width: 28, height: 22, fontSize: 11 }}
                      >
                        Aa
                      </span>
                      <div style={{ minWidth: 0 }}>
                        <div
                          style={{ fontWeight: 500, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}
                          title={`${entry.foregroundToken} on ${entry.backgroundToken}`}
                        >
                          {entry.foregroundToken.replace(/^color\./u, "")} <span style={{ opacity: 0.55 }}>on</span> {entry.backgroundToken.replace(/^color\./u, "")}
                        </div>
                        <div style={{ fontSize: 10.5, opacity: 0.72, whiteSpace: "nowrap", overflow: "hidden", textOverflow: "ellipsis" }}>
                          {entry.mode} · {ratioText}
                          {apcaText ? ` · ${apcaText}` : ""}
                        </div>
                      </div>
                    </div>
                    <div className="ca-ds-audit-actions">
                      <Tag
                        minimal
                        intent={entry.wcagStatus === "fail" ? "danger" : entry.wcagStatus === "manual-review" ? "warning" : "success"}
                      >
                        {entry.wcagStatus === "pass-aaa" ? "AAA" : entry.wcagStatus === "pass-aa" ? "AA" : entry.wcagStatus === "fail" ? "FAIL" : "Review"}
                      </Tag>
                      {showFix && canJumpToToken && (
                        <Button
                          size="small"
                          minimal
                          onClick={() => {
                            setMode(entry.mode);
                            sendPreview({ mode: entry.mode });
                            void alta.rpc.invoke("artifact.select", { ids: [`tok:${entry.foregroundToken}`] });
                            setTab("properties");
                          }}
                        >
                          Fix
                        </Button>
                      )}
                    </div>
                  </div>
                );
              };

              return (
                <div className="ca-ds-audit-list">
                  <Callout intent={wcagFailures.length > 0 ? "danger" : manualReviewPairs.length > 0 ? "warning" : "success"} compact>
                    {wcagFailures.length > 0
                      ? `${wcagFailures.length} WCAG 2.2 AA contrast failure(s) need attention.`
                      : manualReviewPairs.length > 0
                        ? `${manualReviewPairs.length} contrast pair(s) require manual review (unresolved alias or translucent color).`
                        : `All ${model.audit.contrast.length} checked contrast pairs meet WCAG 2.2 AA.`}
                  </Callout>

                  {model.modes.length > 1 && (
                    <div className="ca-ds-audit-toolbar">
                      <SegmentedProperty
                        value={auditModeFilter}
                        options={[
                          { value: "all", label: "All" },
                          ...model.modes.map(m => ({ value: m, label: m[0]!.toUpperCase() + m.slice(1) })),
                        ]}
                        onChange={setAuditModeFilter}
                      />
                    </div>
                  )}

                  {attentionPairs.map((entry, idx) => renderPair(entry, idx, true))}

                  {passingPairs.length > 0 && (
                    <>
                      <Button
                        size="small"
                        minimal
                        alignText="start"
                        icon={<AppIcon name={showPassingPairs ? "chevronDown" : "chevronRight"} size={12} />}
                        onClick={() => setShowPassingPairs(v => !v)}
                      >
                        {showPassingPairs ? "Hide" : "Show"} {passingPairs.length} passing pair{passingPairs.length === 1 ? "" : "s"}
                      </Button>
                      {showPassingPairs && passingPairs.map((entry, idx) => renderPair(entry, idx, false))}
                    </>
                  )}

                  {model.audit.diagnostics.length > 0 && (
                    <PropertySection title="Diagnostics" badge={model.audit.diagnostics.length} defaultOpen>
                      {model.audit.diagnostics.map((d, i) => (
                        <Callout key={`${d.code}-${i}`} compact intent={d.severity === "error" ? "danger" : d.severity === "warning" ? "warning" : "none"}>
                          <strong>{d.code}:</strong> {d.message}
                        </Callout>
                      ))}
                    </PropertySection>
                  )}

                  {model.decisions.decisions.length > 0 && (
                    <PropertySection title="Extraction Decisions" badge={model.decisions.decisions.length} defaultOpen>
                      {model.decisions.decisions.map(dec => (
                        <div key={dec.id} className="ca-ds-audit-item">
                          <div>
                            <div style={{ fontWeight: 500 }}>{dec.title}</div>
                            <div style={{ fontSize: 10.5, opacity: 0.7 }}>{dec.group}</div>
                          </div>
                          <Tag minimal intent={dec.status === "accepted" ? "success" : "warning"}>{dec.status}</Tag>
                        </div>
                      ))}
                    </PropertySection>
                  )}

                  <div className="ca-ds-audit-legend">
                    WCAG 2.2 AA is normative (≥ 4.5:1 normal text, ≥ 3.0:1 UI). Lc is advisory APCA W3 0.0.98G-4g perceptual lightness contrast.
                  </div>
                </div>
              );
            })() : undefined}
          />

          <Tab
            id="export"
            title="Code"
            panel={
              <div className="ca-ds-export-pane">
                <div className="ca-ds-export-bar">
                  <HTMLSelect fill value={exportFormat} aria-label="Export format" onChange={e => setExportFormat(e.currentTarget.value)}>
                    <option value="css">CSS Custom Properties (tokens.css)</option>
                    <option value="tailwind-v4">Tailwind CSS v4 (@theme inline)</option>
                    <option value="design-md">DESIGN.md Brief</option>
                    <option value="dtcg">W3C DTCG Tokens JSON</option>
                    <option value="tokens-json">Resolved Flat Tokens JSON</option>
                  </HTMLSelect>
                  <Button
                    size="small"
                    className="ca-ds-export-copy"
                    icon={<AppIcon name={copied ? "check" : "copy"} size={13} />}
                    onClick={() => {
                      void navigator.clipboard?.writeText(exportOutput);
                      setCopied(true);
                      setTimeout(() => setCopied(false), 1500);
                    }}
                  >
                    {copied ? "Copied" : "Copy"}
                  </Button>
                </div>
                {exportLoading ? (
                  <Spinner size={18} />
                ) : (
                  <pre className="ca-ds-export-pre">{exportOutput || "(empty)"}</pre>
                )}
              </div>
            }
          />
        </Tabs>
      </PropertyPanel>
    </div>
  );
}
