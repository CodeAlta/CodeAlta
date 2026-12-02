import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Button, Callout, HTMLSelect, InputGroup, NonIdealState, PopoverNext, Spinner, Tab, Tabs, Tag, TextArea, Tooltip } from "@blueprintjs/core";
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
  shouldStackSegmentedOptions,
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
type DsDoc = Readonly<{ id: string; title: string; path: string; markdown: string; isOverview?: boolean }>;
type DsPreset = Readonly<{ id: string; displayName: string; summary: string; mood: string; accentHex: string }>;

type DsModel = Readonly<{
  title: string;
  isEmpty?: boolean;
  defaultMode: string;
  modes: readonly string[];
  tokensByMode: Readonly<Record<string, readonly DsToken[]>>;
  audit: Readonly<{ contrast: readonly DsContrastEntry[]; diagnostics: readonly DsDiagnostic[]; wcagFailureCount?: number }>;
  drift: Readonly<{ hasReceipt: boolean; hasManualEdits?: boolean; manualEdits: readonly string[]; inputsChanged: readonly string[] }>;
  assets: Readonly<{ assets: readonly Readonly<{ path: string; kind: string; family?: string | null; rights: string }>[] }>;
  decisions: Readonly<{ decisions: readonly DsDecision[] }>;
  board?: Readonly<{ artboards: readonly DsBoardArtboard[] }> | null;
  docs?: readonly DsDoc[];
  presets?: readonly DsPreset[];
  guidelines?: string;
}>;

const SUGGESTED_GROUPS: readonly Readonly<{ id: string; label: string; type: string; sampleName: string; sampleValue: string }>[] = [
  { id: "space", label: "Spacing", type: "dimension", sampleName: "md", sampleValue: "16px" },
  { id: "radius", label: "Corner radius", type: "dimension", sampleName: "md", sampleValue: "6px" },
  { id: "shadow", label: "Shadows", type: "shadow", sampleName: "sm", sampleValue: "0px 1px 2px 0px rgba(15, 23, 42, 0.08)" },
  { id: "border-width", label: "Border width", type: "dimension", sampleName: "hairline", sampleValue: "1px" },
  { id: "size", label: "Size", type: "dimension", sampleName: "control-md", sampleValue: "36px" },
  { id: "opacity", label: "Opacity", type: "number", sampleName: "disabled", sampleValue: "0.48" },
  { id: "z-index", label: "Z-index", type: "number", sampleName: "modal", sampleValue: "50" },
  { id: "duration", label: "Duration", type: "duration", sampleName: "quick", sampleValue: "140ms" },
  { id: "easing", label: "Easing", type: "string", sampleName: "standard", sampleValue: "cubic-bezier(0.2, 0, 0, 1)" },
  { id: "breakpoint", label: "Breakpoint", type: "dimension", sampleName: "md", sampleValue: "960px" },
];

const GROUP_ORDER: readonly string[] = ["space", "radius", "shadow", "border-width", "size", "opacity", "z-index", "duration", "easing", "breakpoint"];

function prettyGroupLabel(group: string): string {
  const match = SUGGESTED_GROUPS.find(g => g.id === group);
  if (match) return match.label;
  return group.split(/[-_.]/u).filter(Boolean).map(w => w[0]!.toUpperCase() + w.slice(1)).join(" ") || "Tokens";
}

function parseDimension(cssValue: string): Readonly<{ num: number; unit: string }> | null {
  const m = /^(-?[0-9]+(?:\.[0-9]+)?)\s*(px|rem|em|%|ms|s)?$/iu.exec(cssValue.trim());
  if (!m) return null;
  const num = Number(m[1]);
  if (!Number.isFinite(num)) return null;
  return { num, unit: m[2] ?? "px" };
}

function parseTypographyCss(cssValue: string): Readonly<{ fontFamily: string; fontSizePx: number; fontWeight: number; lineHeight: number }> {
  const m = /^(\d{3})\s+([0-9.]+)(px|rem)\/([0-9.]+)\s+(.+)$/u.exec(cssValue.trim());
  if (m) {
    const rawSize = Number(m[2]);
    const fontSizePx = m[3] === "rem" ? Math.round(rawSize * 16) : Math.round(rawSize);
    return { fontWeight: Number(m[1]), fontSizePx, lineHeight: Number(m[4]), fontFamily: m[5]!.trim() };
  }
  return { fontWeight: 400, fontSizePx: 16, lineHeight: 1.5, fontFamily: "Inter, system-ui, sans-serif" };
}

function slugSegment(raw: string): string {
  return raw.trim().toLowerCase().replace(/[^a-z0-9._-]+/gu, "-").replace(/^[.-]+|[.-]+$/gu, "");
}

/** Compact popover icon button for viewing and editing a token's DTCG `$description` usage notes. */
function TokenNoteButton({
  tokenPath,
  note,
  onSave,
}: Readonly<{
  tokenPath: string;
  note?: string | null;
  onSave: (nextNote: string) => void | Promise<void>;
}>) {
  const [open, setOpen] = useState(false);
  const [draft, setDraft] = useState(note ?? "");
  const hasNote = Boolean(note && note.trim().length > 0);

  useEffect(() => {
    if (open) setDraft(note ?? "");
  }, [open, note]);

  return (
    <PopoverNext
      isOpen={open}
      onInteraction={setOpen}
      placement="left-start"
      content={
        <div className="ca-ds-note-popover" onClick={e => e.stopPropagation()}>
          <div className="ca-ds-note-popover-head">
            <span>Usage notes</span>
            <span style={{ opacity: 0.6, fontWeight: 400, fontSize: 10.5 }}>{tokenPath}</span>
          </div>
          <TextArea
            fill
            rows={3}
            autoFocus
            placeholder="Where should this token be used (or avoided)?"
            value={draft}
            onChange={e => setDraft(e.currentTarget.value)}
            onKeyDown={e => {
              if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
                e.preventDefault();
                setOpen(false);
                void onSave(draft.trim());
              }
            }}
          />
          <div style={{ display: "flex", justifyContent: "space-between", gap: 6 }}>
            {hasNote ? (
              <Button size="small" minimal intent="danger" onClick={() => { setOpen(false); void onSave(""); }}>
                Clear
              </Button>
            ) : <span />}
            <div style={{ display: "flex", gap: 6 }}>
              <Button size="small" minimal onClick={() => setOpen(false)}>Cancel</Button>
              <Button size="small" intent="primary" onClick={() => { setOpen(false); void onSave(draft.trim()); }}>Save</Button>
            </div>
          </div>
        </div>
      }
    >
      <Tooltip content={hasNote ? `Usage notes: ${note}` : "Add usage notes"}>
        <Button
          size="small"
          minimal
          className={`ca-ds-note-btn${hasNote ? " has-note" : ""}`}
          icon={<AppIcon name="chat" size={11} />}
          aria-label={`Usage notes for ${tokenPath}`}
          onClick={e => { e.stopPropagation(); setOpen(v => !v); }}
        />
      </Tooltip>
    </PopoverNext>
  );
}

export default function DesignSystemEditor() {
  const alta = useAlta();
  const [editorState, setEditorState] = useState<ArtifactEditorState | null>(null);
  const [model, setModel] = useState<DsModel | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [tab, setTab] = useState<"properties" | "tokens" | "docs" | "audit" | "export">("properties");
  const [mode, setMode] = useState("light");
  const [conflict, setConflict] = useState<GestureConflictState | null>(null);
  const [exportFormat, setExportFormat] = useState("css");
  const [exportOutput, setExportOutput] = useState<string>("");
  const [exportLoading, setExportLoading] = useState(false);
  const [copied, setCopied] = useState(false);

  // Tokens tab quick-add
  const [addingToken, setAddingToken] = useState(false);
  const [newPath, setNewPath] = useState("color.highlight");
  const [newType, setNewType] = useState("color");
  const [newVal, setNewVal] = useState("#0EA5E9");
  const [newNote, setNewNote] = useState("");

  // Properties tab inline authoring states
  const [applyingPreset, setApplyingPreset] = useState<string | null>(null);
  const [addingMode, setAddingMode] = useState(false);
  const [newModeName, setNewModeName] = useState("high-contrast");
  const [addingColor, setAddingColor] = useState(false);
  const [newColorName, setNewColorName] = useState("");
  const [newColorHex, setNewColorHex] = useState("#2563EB");
  const [newColorNote, setNewColorNote] = useState("");

  const [addingType, setAddingType] = useState(false);
  const [newTypeKind, setNewTypeKind] = useState<"typography" | "fontFamily">("typography");
  const [newTypeName, setNewTypeName] = useState("");
  const [newTypeFamily, setNewTypeFamily] = useState("Inter, system-ui, sans-serif");
  const [newTypeSize, setNewTypeSize] = useState(20);
  const [newTypeWeight, setNewTypeWeight] = useState(600);
  const [newTypeLineHeight, setNewTypeLineHeight] = useState(1.3);
  const [newTypeNote, setNewTypeNote] = useState("");
  const [expandedTypePath, setExpandedTypePath] = useState<string | null>(null);

  const [addingInGroup, setAddingInGroup] = useState<string | null>(null);
  const [groupTokName, setGroupTokName] = useState("");
  const [groupTokVal, setGroupTokVal] = useState("");
  const [groupTokNote, setGroupTokNote] = useState("");

  const [addingGroup, setAddingGroup] = useState(false);
  const [newGroupId, setNewGroupId] = useState("size");
  const [newGroupType, setNewGroupType] = useState("dimension");
  const [newGroupTokName, setNewGroupTokName] = useState("control-md");
  const [newGroupTokVal, setNewGroupTokVal] = useState("36px");
  const [newGroupTokNote, setNewGroupTokNote] = useState("");

  // Selected token notes & delete confirm
  const [selectedNoteDraft, setSelectedNoteDraft] = useState("");
  const [confirmDeletePath, setConfirmDeletePath] = useState<string | null>(null);

  // Docs tab state (documents are edited inline on the artboard via WYSIWYG Markdown editor)
  const [activeDocId, setActiveDocId] = useState("overview");
  const [savingDoc, setSavingDoc] = useState(false);
  const [addingDoc, setAddingDoc] = useState(false);
  const [newDocTitle, setNewDocTitle] = useState("");
  const [confirmDeleteDocId, setConfirmDeleteDocId] = useState<string | null>(null);

  // Audit tab state
  const [auditModeFilter, setAuditModeFilter] = useState<string>("all");
  const [showPassingPairs, setShowPassingPairs] = useState(false);

  const sendPreview = useCallback((patch: Record<string, unknown>) => {
    void alta.rpc.invoke("artifact.preview", patch).catch(() => undefined);
  }, [alta]);

  const gesture = usePropertyGesture<string>(sendPreview);
  const revisionRef = useRef("");
  const loadGenRef = useRef(0);
  const retryTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  useEffect(() => () => {
    if (retryTimerRef.current !== null) clearTimeout(retryTimerRef.current);
  }, []);

  const loadModel = useCallback(async (attempt = 0) => {
    if (retryTimerRef.current !== null) {
      clearTimeout(retryTimerRef.current);
      retryTimerRef.current = null;
    }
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
      const msg = err instanceof Error ? err.message : "Could not load design system model.";
      const isTransientReload = (err instanceof AltaError && (err.retryable || err.code === "artifact.conflict")) || /\(closed\)/iu.test(msg);
      if (isTransientReload) {
        // View is reloading (e.g. while an AI session edits the design system): keep showing the current model without
        // flashing a scary error banner, and retry cleanly until the new view settles.
        if (attempt < 6) {
          const delay = Math.min(1500, 250 * (attempt + 1));
          retryTimerRef.current = setTimeout(() => {
            retryTimerRef.current = null;
            if (gen === loadGenRef.current) void loadModel(attempt + 1);
          }, delay);
        }
        return;
      }
      setError(msg);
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

  // Refresh export preview when Code tab or format changes.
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

  const docs = useMemo<readonly DsDoc[]>(() => {
    if (model?.docs && model.docs.length > 0) return model.docs;
    if (model) return [{ id: "overview", title: "Overview (DESIGN.md)", path: "DESIGN.md", markdown: model.guidelines ?? "", isOverview: true }];
    return [];
  }, [model]);

  const activeDoc = useMemo(() => docs.find(d => d.id === activeDocId) ?? docs[0] ?? null, [docs, activeDocId]);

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

  const runTokenCommit = useCallback(async (
    tok: DsToken,
    nextValue: unknown,
    baseRevision?: string,
    originalValue?: unknown,
    targetMode?: string,
    description?: string,
  ) => {
    const rev = baseRevision || revisionRef.current;
    const opMode = targetMode ?? mode;
    const payload: Record<string, unknown> = { path: tok.path, value: nextValue, type: tok.type, mode: opMode };
    if (description !== undefined) payload.description = description;
    try {
      await alta.rpc.invoke("artifact.operate", { operation: "set-token", input: payload, expectedRevision: rev });
      setConflict(null);
      await loadModel();
    } catch (err) {
      if (err instanceof AltaError && err.code === "artifact.conflict") {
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
            void runTokenCommit(tok, nextValue, authoritativeRev, originalValue, opMode, description);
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

  const saveTokenNote = useCallback(async (tok: DsToken, nextNote: string) => {
    try {
      if (tok.type === "typography") {
        await alta.rpc.invoke("set-typography-style", { name: tok.path, mode, description: nextNote });
      } else {
        const authored = tok.isAlias && tok.aliasTarget ? `{${tok.aliasTarget}}` : tok.cssValue;
        await alta.rpc.invoke("set-token", { path: tok.path, value: authored, type: tok.type, mode, description: nextNote });
      }
      await loadModel();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not update usage notes.");
    }
  }, [alta, loadModel, mode]);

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
      const payload: Record<string, unknown> = { path: cleanPath, value: cleanVal, type: newType, mode };
      if (newNote.trim()) payload.description = newNote.trim();
      await alta.rpc.invoke("set-token", payload);
      setAddingToken(false);
      setNewNote("");
      await loadModel();
      await alta.rpc.invoke("artifact.select", { ids: [`tok:${cleanPath}`] });
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not add token.");
    }
  }, [alta, loadModel, mode, newNote, newPath, newType, newVal]);

  const handleAddColor = useCallback(async () => {
    const seg = slugSegment(newColorName);
    const val = newColorHex.trim();
    if (!seg || !val) return;
    const path = seg.startsWith("color.") ? seg : `color.${seg}`;
    try {
      const payload: Record<string, unknown> = { path, value: val, type: "color", mode };
      if (newColorNote.trim()) payload.description = newColorNote.trim();
      await alta.rpc.invoke("set-token", payload);
      setAddingColor(false);
      setNewColorName("");
      setNewColorNote("");
      await loadModel();
      await alta.rpc.invoke("artifact.select", { ids: [`tok:${path}`] });
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not add color token.");
    }
  }, [alta, loadModel, mode, newColorHex, newColorName, newColorNote]);

  const handleAddTypography = useCallback(async () => {
    const seg = slugSegment(newTypeName);
    if (!seg) return;
    try {
      if (newTypeKind === "fontFamily") {
        const path = seg.startsWith("font.") ? seg : `font.${seg}`;
        const payload: Record<string, unknown> = { path, value: newTypeFamily.trim() || "Inter, system-ui, sans-serif", type: "fontFamily", mode };
        if (newTypeNote.trim()) payload.description = newTypeNote.trim();
        await alta.rpc.invoke("set-token", payload);
        await loadModel();
        await alta.rpc.invoke("artifact.select", { ids: [`tok:${path}`] });
      } else {
        const name = seg.startsWith("typography.") ? seg : `typography.${seg}`;
        const payload: Record<string, unknown> = {
          name,
          fontFamily: newTypeFamily.trim() || "Inter, system-ui, sans-serif",
          fontSize: `${newTypeSize}px`,
          fontWeight: newTypeWeight,
          lineHeight: newTypeLineHeight,
          mode,
        };
        if (newTypeNote.trim()) payload.description = newTypeNote.trim();
        await alta.rpc.invoke("set-typography-style", payload);
        await loadModel();
        setExpandedTypePath(name);
      }
      setAddingType(false);
      setNewTypeName("");
      setNewTypeNote("");
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not add typography token.");
    }
  }, [alta, loadModel, mode, newTypeFamily, newTypeKind, newTypeLineHeight, newTypeName, newTypeNote, newTypeSize, newTypeWeight]);

  const handleAddInGroup = useCallback(async (group: string, defaultType: string) => {
    const seg = slugSegment(groupTokName);
    const val = groupTokVal.trim();
    if (!seg || !val) return;
    const path = `${group}.${seg}`;
    try {
      const payload: Record<string, unknown> = { path, value: val, type: defaultType, mode };
      if (groupTokNote.trim()) payload.description = groupTokNote.trim();
      await alta.rpc.invoke("set-token", payload);
      setAddingInGroup(null);
      setGroupTokName("");
      setGroupTokVal("");
      setGroupTokNote("");
      await loadModel();
      await alta.rpc.invoke("artifact.select", { ids: [`tok:${path}`] });
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not add token.");
    }
  }, [alta, groupTokName, groupTokNote, groupTokVal, loadModel, mode]);

  const handleAddCustomGroup = useCallback(async () => {
    const grp = slugSegment(newGroupId);
    const seg = slugSegment(newGroupTokName);
    const val = newGroupTokVal.trim();
    if (!grp || !seg || !val) return;
    const path = `${grp}.${seg}`;
    try {
      const payload: Record<string, unknown> = { path, value: val, type: newGroupType, mode };
      if (newGroupTokNote.trim()) payload.description = newGroupTokNote.trim();
      await alta.rpc.invoke("set-token", payload);
      setAddingGroup(false);
      setNewGroupTokNote("");
      await loadModel();
      await alta.rpc.invoke("artifact.select", { ids: [`tok:${path}`] });
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not create token group.");
    }
  }, [alta, loadModel, mode, newGroupId, newGroupTokName, newGroupTokNote, newGroupTokVal, newGroupType]);

  const handleApplyPreset = useCallback(async (presetId: string) => {
    setApplyingPreset(presetId);
    setError(null);
    try {
      await alta.rpc.invoke("apply-preset", { preset: presetId, force: true });
      await loadModel();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not apply sample preset.");
    } finally {
      setApplyingPreset(null);
    }
  }, [alta, loadModel]);

  const handleAddMode = useCallback(async () => {
    const clean = slugSegment(newModeName);
    if (!clean) return;
    try {
      await alta.rpc.invoke("set-mode", { mode: clean });
      setAddingMode(false);
      setMode(clean);
      sendPreview({ mode: clean });
      await loadModel();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not add mode.");
    }
  }, [alta, loadModel, newModeName, sendPreview]);

  const handleEditDocOnArtboard = useCallback((doc: DsDoc) => {
    const boardId = doc.isOverview ? "guidelines" : `doc-${doc.id}`;
    const matchingBoard = model?.board?.artboards.find(a => a.id === boardId);
    void alta.rpc.invoke("artifact.stage.set", {
      activePage: matchingBoard?.page ?? "guidelines",
      editBoardId: matchingBoard?.id ?? doc.id,
    }).catch(() => undefined);
  }, [alta, model?.board?.artboards]);

  const handleCreateDoc = useCallback(async () => {
    const cleanTitle = newDocTitle.trim();
    if (!cleanTitle) return;
    setSavingDoc(true);
    try {
      const res = await alta.rpc.invoke("upsert-doc", {
        title: cleanTitle,
        markdown: `# ${cleanTitle}\n\nDocument guidance, usage rules, and examples here.\n`,
      }) as { output?: { id?: string } } | null;
      setAddingDoc(false);
      setNewDocTitle("");
      await loadModel();
      if (res?.output?.id) {
        setActiveDocId(res.output.id);
        void alta.rpc.invoke("artifact.stage.set", {
          activePage: "guidelines",
          editBoardId: `doc-${res.output.id}`,
        }).catch(() => undefined);
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not create document.");
    } finally {
      setSavingDoc(false);
    }
  }, [alta, loadModel, newDocTitle]);

  const handleDeleteDoc = useCallback(async (id: string) => {
    setConfirmDeleteDocId(null);
    try {
      await alta.rpc.invoke("delete-doc", { id });
      setActiveDocId("overview");
      await loadModel();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not delete document.");
    }
  }, [alta, loadModel]);

  const primarySelection = editorState?.selection?.[0] ?? null;
  const selectedToken = useMemo(() => {
    if (!primarySelection) return null;
    if (primarySelection.startsWith("tok:")) return tokenMap.get(primarySelection.slice(4)) ?? null;
    if (primarySelection.startsWith("type:")) return tokenMap.get(`typography.${primarySelection.slice(5)}`) ?? null;
    return tokenMap.get(primarySelection) ?? null;
  }, [primarySelection, tokenMap]);

  useEffect(() => {
    setConfirmDeletePath(null);
    setSelectedNoteDraft(selectedToken?.description ?? "");
  }, [selectedToken?.path, selectedToken?.description]);

  const selectedTokenDependents = useMemo(
    () => (selectedToken ? findTokenDependents(model?.tokensByMode, selectedToken.path) : []),
    [model?.tokensByMode, selectedToken],
  );

  const selectedArtboard = useMemo(() => {
    if (!primarySelection || !primarySelection.startsWith("board:") || !model?.board) return null;
    const id = primarySelection.slice(6);
    return model.board.artboards.find(a => a.id === id) ?? null;
  }, [primarySelection, model]);

  // Keep the Inspector Docs tab synced with whichever Markdown artboard is selected on the stage.
  useEffect(() => {
    if (!primarySelection || !primarySelection.startsWith("board:")) return;
    const id = primarySelection.slice(6);
    if (id === "guidelines") {
      setActiveDocId("overview");
    } else if (id.startsWith("doc-")) {
      const docId = id.slice(4);
      if (docs.some(d => d.id === docId)) setActiveDocId(docId);
    }
  }, [primarySelection, docs]);

  const allColorTokens = useMemo(() => {
    const priority = ["color.surface", "color.surface-elevated", "color.surface-subtle", "color.ink", "color.ink-muted", "color.accent", "color.on-accent", "color.secondary", "color.border", "color.border-strong", "color.success", "color.warning", "color.danger", "color.on-danger"];
    return currentTokens
      .filter(t => t.type === "color")
      .sort((a, b) => {
        const ia = priority.indexOf(a.path);
        const ib = priority.indexOf(b.path);
        if (ia !== -1 || ib !== -1) return (ia === -1 ? 999 : ia) - (ib === -1 ? 999 : ib);
        return a.path.localeCompare(b.path);
      });
  }, [currentTokens]);

  const fontStackTokens = useMemo(
    () => currentTokens.filter(t => t.type === "fontFamily").sort((a, b) => a.path.localeCompare(b.path)),
    [currentTokens],
  );

  const typographyStyleTokens = useMemo(() => {
    const order = ["display", "heading", "subheading", "body", "label", "caption", "code"];
    return currentTokens
      .filter(t => t.type === "typography")
      .sort((a, b) => {
        const ka = a.path.replace(/^typography\./u, "");
        const kb = b.path.replace(/^typography\./u, "");
        const ia = order.findIndex(k => ka.startsWith(k));
        const ib = order.findIndex(k => kb.startsWith(k));
        if (ia !== -1 || ib !== -1) return (ia === -1 ? 99 : ia) - (ib === -1 ? 99 : ib);
        return ka.localeCompare(kb);
      });
  }, [currentTokens]);

  const dynamicTokenGroups = useMemo(() => {
    const map = new Map<string, DsToken[]>();
    for (const tok of currentTokens) {
      if (tok.type === "color" || tok.type === "fontFamily" || tok.type === "typography") continue;
      const list = map.get(tok.group);
      if (list) list.push(tok);
      else map.set(tok.group, [tok]);
    }
    const dimOrder = ["none", "xs", "sm", "md", "lg", "xl", "2xl", "3xl", "full", "pill"];
    return [...map.entries()]
      .sort(([a], [b]) => {
        const ia = GROUP_ORDER.indexOf(a);
        const ib = GROUP_ORDER.indexOf(b);
        if (ia !== -1 || ib !== -1) return (ia === -1 ? 99 : ia) - (ib === -1 ? 99 : ib);
        return a.localeCompare(b);
      })
      .map(([group, tokens]) => ({
        group,
        label: prettyGroupLabel(group),
        defaultType: tokens[0]?.type ?? "dimension",
        tokens: [...tokens].sort((a, b) => {
          const ka = a.path.replace(new RegExp(`^${group}\\.`, "u"), "");
          const kb = b.path.replace(new RegExp(`^${group}\\.`, "u"), "");
          const ia = dimOrder.indexOf(ka);
          const ib = dimOrder.indexOf(kb);
          if (ia !== -1 || ib !== -1) return (ia === -1 ? 99 : ia) - (ib === -1 ? 99 : ib);
          return ka.localeCompare(kb);
        }),
      }));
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
      <PropertyRow key={tok.path} label={tok.path.replace(/^color\./u, "")} hint={`${tok.path} · ${tok.cssVariable}${tok.description ? `\n${tok.description}` : ""}`}>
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
        <TokenNoteButton tokenPath={tok.path} note={tok.description} onSave={next => saveTokenNote(tok, next)} />
      </PropertyRow>
    );
  };

  const renderGenericTokenRow = (tok: DsToken, groupPrefix: string) => {
    const dim = (tok.type === "dimension" || tok.type === "number") ? parseDimension(tok.cssValue) : null;
    const label = tok.path.startsWith(`${groupPrefix}.`) ? tok.path.slice(groupPrefix.length + 1) : tok.path;
    const prefix = groupPrefix === "radius" ? "⌜" : groupPrefix === "space" ? "↔" : "#";
    return (
      <PropertyRow key={tok.path} label={label} hint={`${tok.path} · ${tok.cssVariable}${tok.description ? `\n${tok.description}` : ""}`}>
        {dim ? (
          <ScrubNumericInput
            prefix={prefix}
            value={dim.num}
            unit={tok.type === "number" ? undefined : dim.unit}
            min={0}
            max={tok.type === "number" ? 10000 : 2048}
            step={dim.unit === "rem" ? 0.125 : tok.type === "number" && dim.num <= 1 ? 0.05 : 2}
            onBegin={() => gesture.begin(revisionRef.current, tok.cssValue)}
            onPreview={n => {
              const css = tok.type === "number" ? String(n) : `${n}${dim.unit}`;
              gesture.preview(css, { cssVars: { [tok.cssVariable]: css } });
            }}
            onCancel={() => gesture.cancel({ cssVars: { [tok.cssVariable]: null } })}
            onCommit={n => {
              const css = tok.type === "number" ? String(n) : `${n}${dim.unit}`;
              void gesture.commit(css, (v, rev, orig) => runTokenCommit(tok, v, rev, orig));
            }}
          />
        ) : (
          <InputGroup
            size="small"
            fill
            defaultValue={tok.cssValue}
            key={`${tok.path}:${tok.cssValue}`}
            onBlur={e => {
              const v = e.currentTarget.value.trim();
              if (v && v !== tok.cssValue) void runTokenCommit(tok, v);
            }}
            onKeyDown={e => {
              if (e.key === "Enter") {
                const v = e.currentTarget.value.trim();
                if (v && v !== tok.cssValue) void runTokenCommit(tok, v);
              }
            }}
          />
        )}
        <TokenNoteButton tokenPath={tok.path} note={tok.description} onSave={next => saveTokenNote(tok, next)} />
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
      : currentTokens.length === 0
        ? "Empty design system"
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
                {currentTokens.length === 0 && (
                  <PropertySection title="Get Started" defaultOpen>
                    <p style={{ margin: "0 0 8px", fontSize: 11.5, opacity: 0.78, lineHeight: 1.45 }}>
                      Ask CodeAlta in the session beside this tab to create or extract your design system, add tokens below, or start from a curated sample:
                    </p>
                    {model.presets && model.presets.length > 0 && (
                      <div className="ca-ds-starter-grid">
                        {model.presets.map(preset => (
                          <button
                            key={preset.id}
                            type="button"
                            className="ca-ds-starter-card"
                            disabled={applyingPreset !== null}
                            title={preset.summary}
                            onClick={() => void handleApplyPreset(preset.id)}
                          >
                            <span className="ca-ds-starter-head">
                              <span className="ca-ds-starter-dot" style={{ background: preset.accentHex }} />
                              <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
                                {applyingPreset === preset.id ? "Applying…" : preset.displayName}
                              </span>
                            </span>
                            <span className="ca-ds-starter-mood">{preset.mood}</span>
                          </button>
                        ))}
                      </div>
                    )}
                  </PropertySection>
                )}

                <PropertySection
                  title="Mode"
                  defaultOpen
                  action={
                    <Tooltip content="Add theme mode (e.g. high-contrast)">
                      <Button size="small" minimal icon={<AppIcon name="plus" size={12} />} aria-label="Add theme mode" onClick={() => setAddingMode(v => !v)} />
                    </Tooltip>
                  }
                >
                  {addingMode && (
                    <div className="ca-ds-inline-add">
                      <div className="ca-ds-inline-row">
                        <InputGroup size="small" fill placeholder="Mode name (e.g. high-contrast)" value={newModeName} onValueChange={setNewModeName} />
                        <Button size="small" intent="primary" onClick={() => void handleAddMode()}>Add</Button>
                      </div>
                    </div>
                  )}
                  {(() => {
                    const modeOptions = model.modes.map(m => ({ value: m, label: m[0]!.toUpperCase() + m.slice(1) }));
                    return (
                      <PropertyRow label="Theme mode" stacked={shouldStackSegmentedOptions(modeOptions)}>
                        <SegmentedProperty
                          value={mode}
                          options={modeOptions}
                          onChange={next => {
                            setMode(next);
                            sendPreview({ mode: next });
                          }}
                        />
                      </PropertyRow>
                    );
                  })()}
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
                    <PropertyRow label="Title">
                      <InputGroup
                        size="small"
                        fill
                        key={`${selectedArtboard.id}:${selectedArtboard.title}`}
                        defaultValue={selectedArtboard.title}
                        onBlur={e => {
                          const v = e.currentTarget.value.trim();
                          if (v && v !== selectedArtboard.title) {
                            void alta.rpc.invoke("upsert-artboard", { id: selectedArtboard.id, title: v }).then(() => loadModel());
                          }
                        }}
                        onKeyDown={e => {
                          if (e.key === "Enter") {
                            const v = e.currentTarget.value.trim();
                            if (v && v !== selectedArtboard.title) {
                              void alta.rpc.invoke("upsert-artboard", { id: selectedArtboard.id, title: v }).then(() => loadModel());
                            }
                          }
                        }}
                      />
                    </PropertyRow>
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
                    {(selectedToken.type === "dimension" || selectedToken.type === "number") && renderGenericTokenRow(selectedToken, selectedToken.group)}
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
                          key={`${selectedToken.path}:${selectedToken.cssValue}`}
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
                    <PropertyRow label="Usage notes">
                      <TextArea
                        fill
                        rows={2}
                        placeholder="Add usage notes…"
                        value={selectedNoteDraft}
                        onChange={e => setSelectedNoteDraft(e.currentTarget.value)}
                        onBlur={() => {
                          if (selectedNoteDraft.trim() !== (selectedToken.description ?? "").trim()) {
                            void saveTokenNote(selectedToken, selectedNoteDraft.trim());
                          }
                        }}
                      />
                    </PropertyRow>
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

                <PropertySection
                  title="Colors"
                  badge={allColorTokens.length}
                  defaultOpen={!selectedArtboard}
                  action={
                    <Tooltip content="Add color token">
                      <Button size="small" minimal icon={<AppIcon name="plus" size={12} />} aria-label="Add color" onClick={() => setAddingColor(v => !v)} />
                    </Tooltip>
                  }
                >
                  {addingColor && (
                    <div className="ca-ds-inline-add">
                      <div className="ca-ds-inline-row">
                        <input
                          type="color"
                          className="ca-ds-color-native"
                          aria-label="Pick color"
                          value={/^#[0-9a-f]{6}$/iu.test(newColorHex) ? newColorHex : "#2563eb"}
                          onChange={e => setNewColorHex(e.currentTarget.value)}
                        />
                        <InputGroup size="small" fill placeholder="Name (e.g. brand, surface)" value={newColorName} onValueChange={setNewColorName} />
                        <InputGroup size="small" style={{ width: 82 }} placeholder="#2563EB" value={newColorHex} onValueChange={setNewColorHex} />
                      </div>
                      <InputGroup size="small" fill placeholder="Usage notes (optional)" value={newColorNote} onValueChange={setNewColorNote} />
                      <div style={{ display: "flex", justifyContent: "flex-end", gap: 6 }}>
                        <Button size="small" minimal onClick={() => setAddingColor(false)}>Cancel</Button>
                        <Button size="small" intent="primary" disabled={!newColorName.trim()} onClick={() => void handleAddColor()}>Add color</Button>
                      </div>
                    </div>
                  )}
                  {allColorTokens.length > 0 ? (
                    allColorTokens.map(renderColorTokenRow)
                  ) : !addingColor ? (
                    <span style={{ opacity: 0.62, fontSize: 11.5 }}>No colors yet. Click + to add one.</span>
                  ) : null}
                </PropertySection>

                <PropertySection
                  title="Typography"
                  badge={fontStackTokens.length + typographyStyleTokens.length}
                  defaultOpen={fontStackTokens.length + typographyStyleTokens.length > 0 && !selectedToken && !selectedArtboard}
                  action={
                    <Tooltip content="Add typography style or font stack">
                      <Button size="small" minimal icon={<AppIcon name="plus" size={12} />} aria-label="Add typography" onClick={() => setAddingType(v => !v)} />
                    </Tooltip>
                  }
                >
                  {addingType && (
                    <div className="ca-ds-inline-add">
                      <SegmentedProperty
                        value={newTypeKind}
                        options={[
                          { value: "typography", label: "Text style" },
                          { value: "fontFamily", label: "Font stack" },
                        ]}
                        onChange={v => setNewTypeKind(v as "typography" | "fontFamily")}
                      />
                      <InputGroup
                        size="small"
                        fill
                        placeholder={newTypeKind === "typography" ? "Style name (e.g. display, heading, body)" : "Stack name (e.g. display, sans, mono)"}
                        value={newTypeName}
                        onValueChange={setNewTypeName}
                      />
                      <FontPicker value={newTypeFamily} localFonts={localFonts} onChange={setNewTypeFamily} />
                      {newTypeKind === "typography" && (
                        <div className="ca-text-style-grid">
                          <ScrubNumericInput prefix="Sz" value={newTypeSize} unit="px" min={8} max={128} step={1} onCommit={setNewTypeSize} />
                          <ScrubNumericInput prefix="Wt" value={newTypeWeight} min={100} max={900} step={100} onCommit={setNewTypeWeight} />
                          <ScrubNumericInput prefix="LH" value={newTypeLineHeight} min={0.9} max={2.5} step={0.05} onCommit={setNewTypeLineHeight} />
                        </div>
                      )}
                      <InputGroup size="small" fill placeholder="Usage notes (optional)" value={newTypeNote} onValueChange={setNewTypeNote} />
                      <div style={{ display: "flex", justifyContent: "flex-end", gap: 6 }}>
                        <Button size="small" minimal onClick={() => setAddingType(false)}>Cancel</Button>
                        <Button size="small" intent="primary" disabled={!newTypeName.trim()} onClick={() => void handleAddTypography()}>Add</Button>
                      </div>
                    </div>
                  )}

                  {fontStackTokens.map(tok => (
                    <PropertyRow key={tok.path} label={tok.path.replace(/^font\./u, "")} hint={`${tok.path} · ${tok.cssValue}`}>
                      <FontPicker value={tok.cssValue} localFonts={localFonts} onChange={ff => void runTokenCommit(tok, ff)} />
                      <TokenNoteButton tokenPath={tok.path} note={tok.description} onSave={next => saveTokenNote(tok, next)} />
                    </PropertyRow>
                  ))}

                  {typographyStyleTokens.map(tok => {
                    const parsed = parseTypographyCss(tok.cssValue);
                    const isOpen = expandedTypePath === tok.path;
                    const shortName = tok.path.replace(/^typography\./u, "");
                    return (
                      <div key={tok.path} className="ca-ds-type-item">
                        <div className="ca-ds-inline-row" style={{ gap: 2 }}>
                          <button
                            type="button"
                            className="ca-ds-type-item-head"
                            onClick={() => setExpandedTypePath(prev => prev === tok.path ? null : tok.path)}
                          >
                            <span style={{ fontWeight: 600, fontSize: 11.5 }}>{shortName}</span>
                            <span style={{ opacity: 0.7, fontSize: 10.5, fontFamily: "var(--ca-mono-font, monospace)" }}>
                              {parsed.fontSizePx}px · {parsed.fontWeight} · {parsed.lineHeight}
                            </span>
                          </button>
                          <TokenNoteButton tokenPath={tok.path} note={tok.description} onSave={next => saveTokenNote(tok, next)} />
                        </div>
                        {isOpen && (
                          <div className="ca-ds-type-item-body">
                            <TextStylePicker
                              fontFamily={parsed.fontFamily}
                              fontSizePx={parsed.fontSizePx}
                              fontWeight={parsed.fontWeight}
                              lineHeight={parsed.lineHeight}
                              localFonts={localFonts}
                              onChange={patch => void alta.rpc.invoke("set-typography-style", { name: tok.path, mode, ...patch }).then(() => loadModel())}
                            />
                          </div>
                        )}
                      </div>
                    );
                  })}

                  {fontStackTokens.length === 0 && typographyStyleTokens.length === 0 && !addingType && (
                    <span style={{ opacity: 0.62, fontSize: 11.5 }}>No font stacks or text styles yet. Click + to add one.</span>
                  )}
                </PropertySection>

                {dynamicTokenGroups.map(section => (
                  <PropertySection
                    key={section.group}
                    title={section.label}
                    badge={section.tokens.length}
                    defaultOpen={section.group === "space" && !selectedToken && !selectedArtboard}
                    action={
                      <Tooltip content={`Add token to ${section.label}`}>
                        <Button
                          size="small"
                          minimal
                          icon={<AppIcon name="plus" size={12} />}
                          aria-label={`Add token to ${section.label}`}
                          onClick={() => {
                            setAddingInGroup(prev => prev === section.group ? null : section.group);
                            setGroupTokName("");
                            setGroupTokVal(section.defaultType === "dimension" ? "16px" : "");
                            setGroupTokNote("");
                          }}
                        />
                      </Tooltip>
                    }
                  >
                    {addingInGroup === section.group && (
                      <div className="ca-ds-inline-add">
                        <div className="ca-ds-inline-row">
                          <InputGroup size="small" fill placeholder="Token name" value={groupTokName} onValueChange={setGroupTokName} />
                          <InputGroup size="small" style={{ width: 96 }} placeholder="Value" value={groupTokVal} onValueChange={setGroupTokVal} />
                        </div>
                        <InputGroup size="small" fill placeholder="Usage notes (optional)" value={groupTokNote} onValueChange={setGroupTokNote} />
                        <div style={{ display: "flex", justifyContent: "flex-end", gap: 6 }}>
                          <Button size="small" minimal onClick={() => setAddingInGroup(null)}>Cancel</Button>
                          <Button size="small" intent="primary" disabled={!groupTokName.trim() || !groupTokVal.trim()} onClick={() => void handleAddInGroup(section.group, section.defaultType)}>Add</Button>
                        </div>
                      </div>
                    )}
                    {section.tokens.map(tok => renderGenericTokenRow(tok, section.group))}
                  </PropertySection>
                ))}

                <PropertySection
                  title="Token Groups"
                  defaultOpen={currentTokens.length === 0}
                  action={
                    <Tooltip content="Add custom token group">
                      <Button size="small" minimal icon={<AppIcon name="plus" size={12} />} aria-label="Add token group" onClick={() => setAddingGroup(v => !v)} />
                    </Tooltip>
                  }
                >
                  {addingGroup ? (
                    <div className="ca-ds-inline-add">
                      <div className="ca-ds-group-chips">
                        {SUGGESTED_GROUPS.map(g => (
                          <Button
                            key={g.id}
                            size="small"
                            minimal
                            active={newGroupId === g.id}
                            onClick={() => {
                              setNewGroupId(g.id);
                              setNewGroupType(g.type);
                              setNewGroupTokName(g.sampleName);
                              setNewGroupTokVal(g.sampleValue);
                            }}
                          >
                            {g.label}
                          </Button>
                        ))}
                      </div>
                      <div className="ca-ds-inline-row">
                        <InputGroup size="small" fill placeholder="Group (e.g. size, opacity)" value={newGroupId} onValueChange={setNewGroupId} />
                        <HTMLSelect minimal value={newGroupType} onChange={e => setNewGroupType(e.currentTarget.value)}>
                          <option value="dimension">dimension</option>
                          <option value="number">number</option>
                          <option value="duration">duration</option>
                          <option value="shadow">shadow</option>
                          <option value="string">string</option>
                        </HTMLSelect>
                      </div>
                      <div className="ca-ds-inline-row">
                        <InputGroup size="small" fill placeholder="First token name" value={newGroupTokName} onValueChange={setNewGroupTokName} />
                        <InputGroup size="small" style={{ width: 96 }} placeholder="Value" value={newGroupTokVal} onValueChange={setNewGroupTokVal} />
                      </div>
                      <InputGroup size="small" fill placeholder="Usage notes (optional)" value={newGroupTokNote} onValueChange={setNewGroupTokNote} />
                      <div style={{ display: "flex", justifyContent: "flex-end", gap: 6 }}>
                        <Button size="small" minimal onClick={() => setAddingGroup(false)}>Cancel</Button>
                        <Button size="small" intent="primary" disabled={!newGroupId.trim() || !newGroupTokName.trim() || !newGroupTokVal.trim()} onClick={() => void handleAddCustomGroup()}>
                          Create group
                        </Button>
                      </div>
                    </div>
                  ) : (
                    <Button size="small" minimal alignText="start" icon={<AppIcon name="plus" size={12} />} onClick={() => setAddingGroup(true)}>
                      Add token group (Size, Opacity, Border width, Motion…)
                    </Button>
                  )}
                </PropertySection>
              </div>
            }
          />

          <Tab
            id="tokens"
            title="Tokens"
            panel={
              <div style={{ display: "flex", flexDirection: "column", height: "100%" }}>
                {addingToken && (
                  <div style={{ padding: 8, borderBottom: "1px solid var(--ca-border-subtle, rgba(128,128,128,0.2))", display: "flex", flexDirection: "column", gap: 6 }}>
                    <InputGroup size="small" placeholder="Token path (e.g. color.highlight or size.control-md)" value={newPath} onValueChange={setNewPath} />
                    <div style={{ display: "flex", gap: 6 }}>
                      <HTMLSelect minimal value={newType} onChange={e => setNewType(e.currentTarget.value)}>
                        <option value="color">color</option>
                        <option value="dimension">dimension</option>
                        <option value="fontFamily">fontFamily</option>
                        <option value="number">number</option>
                        <option value="duration">duration</option>
                        <option value="shadow">shadow</option>
                        <option value="string">string</option>
                      </HTMLSelect>
                      <InputGroup size="small" fill placeholder="Value" value={newVal} onValueChange={setNewVal} />
                    </div>
                    <InputGroup size="small" fill placeholder="Usage notes (optional)" value={newNote} onValueChange={setNewNote} />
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
            id="docs"
            title={docs.length > 1 ? `Docs (${docs.length})` : "Docs"}
            panel={
              <div className="ca-ds-docs-pane">
                <div className="ca-ds-docs-list">
                  {docs.map(doc => (
                    <Button
                      key={doc.id}
                      size="small"
                      minimal
                      active={activeDoc?.id === doc.id}
                      icon={<AppIcon name="file" size={11} />}
                      onClick={() => {
                        setActiveDocId(doc.id);
                        setConfirmDeleteDocId(null);
                      }}
                    >
                      {doc.isOverview ? "Overview" : doc.title}
                    </Button>
                  ))}
                  <Tooltip content="Add Markdown guide under docs/">
                    <Button size="small" minimal icon={<AppIcon name="plus" size={12} />} onClick={() => setAddingDoc(v => !v)}>
                      New doc
                    </Button>
                  </Tooltip>
                </div>

                {addingDoc && (
                  <div className="ca-ds-inline-add">
                    <InputGroup
                      size="small"
                      autoFocus
                      placeholder="Document title (e.g. Writing, Patterns, Accessibility)"
                      value={newDocTitle}
                      onValueChange={setNewDocTitle}
                      onKeyDown={e => {
                        if (e.key === "Enter") { e.preventDefault(); void handleCreateDoc(); }
                        else if (e.key === "Escape") setAddingDoc(false);
                      }}
                    />
                    <div style={{ display: "flex", justifyContent: "flex-end", gap: 6 }}>
                      <Button size="small" minimal onClick={() => setAddingDoc(false)}>Cancel</Button>
                      <Button size="small" intent="primary" disabled={!newDocTitle.trim()} loading={savingDoc} onClick={() => void handleCreateDoc()}>Create</Button>
                    </div>
                  </div>
                )}

                {activeDoc && (
                  <div className="ca-ds-doc-summary-card">
                    <div style={{ fontSize: 12, fontWeight: 600 }}>{activeDoc.isOverview ? "Overview (DESIGN.md)" : activeDoc.title}</div>
                    <div style={{ fontSize: 11, opacity: 0.72 }}>
                      <code>{activeDoc.path}</code>
                      {activeDoc.isOverview ? " · YAML token front matter syncs automatically" : ""}
                    </div>
                    <p style={{ fontSize: 12, opacity: 0.82, margin: "4px 0 8px", lineHeight: 1.45 }}>
                      Edit Markdown pages directly on their artboard using the inline WYSIWYG editor.
                    </p>
                    <div className="ca-ds-docs-footer">
                      {!activeDoc.isOverview ? (
                        confirmDeleteDocId === activeDoc.id ? (
                          <div style={{ display: "flex", gap: 6, alignItems: "center" }}>
                            <span style={{ fontSize: 11 }}>Delete {activeDoc.path}?</span>
                            <Button size="small" minimal onClick={() => setConfirmDeleteDocId(null)}>Cancel</Button>
                            <Button size="small" intent="danger" onClick={() => void handleDeleteDoc(activeDoc.id)}>Delete</Button>
                          </div>
                        ) : (
                          <Button size="small" minimal intent="danger" icon={<AppIcon name="trash" size={12} />} onClick={() => setConfirmDeleteDocId(activeDoc.id)}>
                            Delete doc…
                          </Button>
                        )
                      ) : <span />}
                      <Button size="small" intent="primary" icon={<AppIcon name="edit" size={12} />} onClick={() => handleEditDocOnArtboard(activeDoc)}>
                        Edit on artboard
                      </Button>
                    </div>
                  </div>
                )}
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
                        : model.audit.contrast.length === 0
                          ? "Add color tokens with contrast roles to run WCAG 2.2 AA checks."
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
                    <option value="tailwind">Tailwind CSS v4 (@theme inline)</option>
                    <option value="design-md">DESIGN.md Brief</option>
                    <option value="dtcg">W3C DTCG Tokens JSON</option>
                    <option value="tokens-json">Resolved Flat Tokens JSON</option>
                    <option value="shadcn">shadcn/ui Theme JSON</option>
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
