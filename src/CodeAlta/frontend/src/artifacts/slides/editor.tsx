import { useCallback, useEffect, useRef, useState } from "react";
import { Button, Callout, InputGroup, NonIdealState, NumericInput, Spinner, Switch, Tab, Tabs, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import { useAlta } from "../../pluginScript/PluginScript";
import { useArtifactAction } from "../../pluginScript/codealta";
import type { ArtifactEditorState } from "../artifactEditorCalls";
import { FontPicker, InspectorHeader, MenuSelect, PropertyPanel, PropertyRow, PropertySection } from "../../inspector";

type SlideNodeFrame = Readonly<{
  x: number;
  y: number;
  w: number;
  h: number;
  layer: number;
  rotation: number;
}>;

type SlideTableCellInfo = Readonly<{
  row: number;
  column: number;
  text: string;
  spanSha256: string;
  structuralGuardSha256?: string | null;
}>;

type SlideNodeMotion = Readonly<{
  step?: number | null;
  enter?: string | null;
  delay?: string | null;
  duration?: string | null;
  match?: string | null;
  stillMs?: number | null;
  poster?: string | null;
}>;

type SlideNodeShader = Readonly<{
  preset: string;
  image?: string | null;
  poster?: string | null;
  speed: number;
  intensity: number;
  opacity: number;
  stillMs: number;
  hasCustomGlsl?: boolean;
}>;

type SlideNodeDetail = Readonly<{
  id: string;
  kind: string;
  slotName?: string | null;
  markdown: string;
  spanSha256: string;
  structuralGuardSha256?: string | null;
  textEditable: boolean;
  frame?: SlideNodeFrame | null;
  motion?: SlideNodeMotion | null;
  shader?: SlideNodeShader | null;
  cells?: readonly SlideTableCellInfo[] | null;
}>;

type SlideInspectDetail = Readonly<{
  id: string;
  index: number;
  title: string;
  layout: string;
  recipe: string;
  section?: string | null;
  skipped: boolean;
  transition: string;
  tone: string;
  mode: string;
  sourceFile: string;
  startLine?: number | null;
  isIncluded: boolean;
  hasNotes: boolean;
  notesMarkdown: string;
  unmappedSlots: readonly string[];
  nodes?: readonly SlideNodeDetail[];
}>;

type SlidesInspectPayload = Readonly<{
  title: string;
  themeId: string;
  canvasWidth: number;
  canvasHeight: number;
  slideCount: number;
  defaultLayout: string;
  defaultTransition: string;
  defaultMode: string;
  header?: string | null;
  footer?: string | null;
  number: boolean;
  availableLayouts: readonly string[];
  availableThemes: readonly string[];
  /** Whether a design system gives the deck its theme (the built-in theme then only fills what it leaves). */
  themeBound?: boolean;
  fontDisplay?: string | null;
  fontBody?: string | null;
  fontMono?: string | null;
  effectiveFontDisplay?: string | null;
  effectiveFontBody?: string | null;
  effectiveFontMono?: string | null;
  localFonts?: readonly string[];
  slide?: SlideInspectDetail | null;
}>;

const optionNames: Readonly<Record<string, string>> = {
  "title": "Title",
  "section": "Section divider",
  "content": "Title and content",
  "two-column": "Two columns",
  "content-chart": "Content and visual",
  "table": "Table",
  "quote": "Quote",
  "blank": "Blank",
  "surface": "Surface",
  "surface-alt": "Alternate surface",
  "accent": "Accent",
  "inverted": "Inverted",
  "magic": "Magic Move",
  "slide-in": "Slide in",
  "kenburns": "Ken Burns",
};

/** How an id of the deck format reads in a list: its name when it has one, else its words with a capital. */
export function optionLabel(id: string): string {
  return optionNames[id] ?? id.split(/[-_]/u).filter(Boolean).map(word => word[0]!.toUpperCase() + word.slice(1)).join(" ");
}

const labelled = (ids: readonly string[]) => ids.map(id => ({ label: optionLabel(id), value: id }));

/**
 * A text field of the inspector that writes when the person leaves it or presses Enter, and only when its text
 * changed; Escape gives back what the deck says. What the deck says replaces the draft whenever it changes, so a
 * field never shows (or writes) the value of another slide or element.
 */
function CommitField({ value, placeholder, disabled, onCommit }: Readonly<{
  value: string;
  placeholder?: string;
  disabled?: boolean;
  onCommit: (next: string) => void;
}>) {
  const [draft, setDraft] = useState(value);
  useEffect(() => { setDraft(value); }, [value]);
  const commit = () => {
    const next = draft.trim();
    if (next !== value.trim()) onCommit(next);
  };
  return (
    <InputGroup
      size="small"
      disabled={disabled}
      value={draft}
      placeholder={placeholder}
      onValueChange={setDraft}
      onBlur={commit}
      onKeyDown={e => {
        if (e.key === "Enter") { e.preventDefault(); commit(); }
        else if (e.key === "Escape") { e.stopPropagation(); setDraft(value); }
      }}
    />
  );
}

/** Unwraps the `{ revision, changed, output }` envelope returned by `alta.rpc.invoke(opName, input)`. */
export function unwrapInspectPayload(raw: unknown): SlidesInspectPayload | null {
  if (!raw || typeof raw !== "object") return null;
  const candidate = "output" in raw ? (raw as { output?: unknown }).output : raw;
  if (!candidate || typeof candidate !== "object") return null;
  const obj = candidate as Partial<SlidesInspectPayload>;
  if (typeof obj.title !== "string" || !Array.isArray(obj.availableLayouts) || !Array.isArray(obj.availableThemes)) {
    return null;
  }
  return obj as SlidesInspectPayload;
}

/**
 * Blueprint v6 Property Inspector for `type: "slides"` artifacts.
 * Supports Slide layout/tone/transition/notes/unmapped slots, direct Element editing (`replace-text`, `set-cell`,
 * `set-frames` with 60fps preview patches, `promote-to-frame`/`return-to-flow`, `set-node-style`, `delete-nodes`),
 * and Deck Master settings (theme, chrome, custom layout hygiene).
 */
export default function SlidesEditor() {
  const alta = useAlta();
  const [state, setState] = useState<ArtifactEditorState | null>(null);
  const [data, setData] = useState<SlidesInspectPayload | null>(null);
  const [tab, setTab] = useState<"slide" | "element" | "motion" | "deck">("slide");
  useArtifactAction("slides.inspector", raw => {
    const requested = raw && typeof raw === "object" ? (raw as { tab?: unknown }).tab : undefined;
    if (requested !== "slide" && requested !== "element" && requested !== "motion" && requested !== "deck") {
      throw new Error("tab must be one of 'slide', 'element', 'motion', or 'deck'.");
    }
    setTab(requested);
    return { tab: requested };
  });
  const [selectedNodeId, setSelectedNodeId] = useState<string>("");
  const [styleColor, setStyleColor] = useState("");
  const [styleBg, setStyleBg] = useState("");
  const [styleFontFamily, setStyleFontFamily] = useState("");
  const [styleFontSize, setStyleFontSize] = useState("");
  const [styleAlign, setStyleAlign] = useState("");
  const [frameDraft, setFrameDraft] = useState<SlideNodeFrame | null>(null);
  const [frameDirty, setFrameDirty] = useState(false);
  const [frameBaseHash, setFrameBaseHash] = useState<string | null>(null);
  const [frameBaseStructureHash, setFrameBaseStructureHash] = useState<string | null>(null);
  const [frameConflictIncoming, setFrameConflictIncoming] = useState<SlideNodeFrame | null>(null);
  const [customLayoutName, setCustomLayoutName] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const lastOwnedSlideIdRef = useRef<string | undefined>(undefined);
  const activeDraftKeyRef = useRef<string>("");

  const explicitSlideId = (() => {
    const sel = state?.selection ?? [];
    for (const item of sel) {
      if (item.startsWith("board:")) return item.slice(6);
    }
    return undefined;
  })();
  if (explicitSlideId) {
    lastOwnedSlideIdRef.current = explicitSlideId;
  }
  const selectedSlideId = explicitSlideId ?? lastOwnedSlideIdRef.current;

  const selectedElementFromStage = (() => {
    const sel = state?.selection ?? [];
    for (const item of sel) {
      if (!item.startsWith("board:")) return item;
    }
    return undefined;
  })();

  const refresh = useCallback(async (slideId?: string) => {
    try {
      const raw = await alta.rpc.invoke("inspect", slideId ? { slideId } : {});
      const result = unwrapInspectPayload(raw);
      if (!result) {
        setError("Slides inspector returned an unexpected response shape.");
        return;
      }
      setData(result);
      setError(null);
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    }
  }, [alta]);

  useEffect(() => {
    let active = true;
    let stop: (() => void) | null = null;
    void alta.rpc.invoke("artifact.state").then(s => {
      if (active) setState(s as ArtifactEditorState);
    }).catch(() => undefined);
    void alta.rpc.subscribe("artifact.state", next => {
      if (active) setState(next as ArtifactEditorState);
    }).then(unsub => {
      if (!active) unsub();
      else stop = unsub;
    }).catch(() => undefined);
    return () => {
      active = false;
      stop?.();
    };
  }, [alta]);

  useEffect(() => {
    void refresh(selectedSlideId);
  }, [refresh, selectedSlideId, state?.revision]);

  const slide = data?.slide ?? null;
  const nodes = slide?.nodes ?? [];

  useEffect(() => {
    if (selectedElementFromStage && nodes.some(n => n.id === selectedElementFromStage)) {
      setSelectedNodeId(selectedElementFromStage);
      setTab("element");
      return;
    }
    if (!nodes.some(n => n.id === selectedNodeId)) {
      setSelectedNodeId(nodes[0]?.id ?? "");
    }
  }, [nodes, selectedElementFromStage, selectedNodeId]);

  const activeNode = nodes.find(n => n.id === selectedNodeId) ?? null;
  const activeDraftKey = slide && activeNode ? `${slide.id}:${activeNode.id}` : "";

  useEffect(() => {
    if (!activeNode) {
      activeDraftKeyRef.current = "";
      setFrameDraft(null);
      setFrameDirty(false);
      setFrameBaseHash(null);
      setFrameBaseStructureHash(null);
      setFrameConflictIncoming(null);
      return;
    }

    const switchedNode = activeDraftKeyRef.current !== activeDraftKey;
    activeDraftKeyRef.current = activeDraftKey;
    if (switchedNode) {
      setStyleColor("");
      setStyleBg("");
      setStyleFontFamily("");
      setStyleFontSize("");
      setStyleAlign("");
      setFrameDraft(activeNode.frame ?? null);
      setFrameDirty(false);
      setFrameBaseHash(activeNode.spanSha256);
      setFrameBaseStructureHash(activeNode.structuralGuardSha256 ?? null);
      setFrameConflictIncoming(null);
      return;
    }

    // Same node refreshed after an external/concurrent edit: preserve dirty drafts + original guards!
    if (frameDirty) {
      if (frameBaseHash && activeNode.spanSha256 !== frameBaseHash && activeNode.frame) {
        setFrameConflictIncoming(activeNode.frame);
      }
    } else {
      setFrameDraft(activeNode.frame ?? null);
      setFrameBaseHash(activeNode.spanSha256);
      setFrameBaseStructureHash(activeNode.structuralGuardSha256 ?? null);
      setFrameConflictIncoming(null);
    }
  }, [activeDraftKey, activeNode?.spanSha256, activeNode?.frame, activeNode?.structuralGuardSha256]);

  const runOp = useCallback(async (op: string, input: Record<string, unknown>) => {
    setBusy(true);
    setError(null);
    try {
      await alta.rpc.invoke(op, input);
      await refresh(selectedSlideId);
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }, [alta, refresh, selectedSlideId]);

  const previewFrame = useCallback((nodeId: string, next: SlideNodeFrame) => {
    void alta.rpc.invoke("artifact.preview", {
      targetBoardId: slide?.id ?? "__focused__",
      frameRects: { [nodeId]: { x: next.x, y: next.y, width: next.w, height: next.h, layer: next.layer, rotation: next.rotation } },
    }).catch(() => undefined);
  }, [alta, slide?.id]);

  if (!data) {
    return (
      <PropertyPanel>
        {error ? (
          <Callout intent="danger" title="Slides Inspector Error">{error}</Callout>
        ) : (
          <NonIdealState icon={<Spinner size={24} />} title="Loading deck..." />
        )}
      </PropertyPanel>
    );
  }

  return (
    <PropertyPanel>
      <InspectorHeader
        title={data.title}
        subtitle={`${data.slideCount} slides · ${data.canvasWidth}×${data.canvasHeight}`}
        actions={<Tag minimal intent="primary">{data.themeId}</Tag>}
      />

      {error && <Callout intent="danger" style={{ marginBottom: 8 }}>{error}</Callout>}

      <Tabs
        id="slides-inspector-tabs"
        className="slides-inspector-tabs"
        selectedTabId={tab}
        onChange={next => setTab(next as "slide" | "element" | "motion" | "deck")}
        renderActiveTabPanelOnly
      >
        <Tab
          id="slide"
          title="Slide"
          panel={slide ? (
            <>
              <PropertySection title={`Slide ${slide.index + 1}: ${slide.title}`} defaultOpen>
                <PropertyRow label="Layout">
                  <MenuSelect
                    disabled={busy}
                    value={slide.layout}
                    options={labelled(data.availableLayouts.includes(slide.layout) ? data.availableLayouts : [...data.availableLayouts, slide.layout])}
                    onChange={next => void runOp("change-layout", { slideId: slide.id, layout: next })}
                  />
                </PropertyRow>
                <PropertyRow label="Tone">
                  <MenuSelect
                    disabled={busy}
                    value={slide.tone}
                    options={labelled(["surface", "surface-alt", "accent", "inverted"])}
                    onChange={next => void runOp("set-slide", { id: slide.id, tone: next })}
                  />
                </PropertyRow>
                <PropertyRow label="Mode">
                  <MenuSelect
                    disabled={busy}
                    value={slide.mode}
                    options={labelled(["dark", "light"])}
                    onChange={next => void runOp("set-slide", { id: slide.id, mode: next })}
                  />
                </PropertyRow>
                <PropertyRow label="Transition" hint="How this slide arrives when presenting">
                  <MenuSelect
                    disabled={busy}
                    value={slide.transition}
                    options={labelled(["fade", "push", "magic", "none"])}
                    onChange={next => void runOp("set-slide", { id: slide.id, transition: next })}
                  />
                </PropertyRow>
                <PropertyRow label="Skip in show">
                  <Switch
                    checked={slide.skipped}
                    disabled={busy}
                    style={{ marginBottom: 0 }}
                    onChange={e => void runOp("set-slide", { id: slide.id, skip: e.currentTarget.checked })}
                  />
                </PropertyRow>
                <PropertyRow label="Source">
                  <div style={{ display: "flex", alignItems: "center", gap: 6, width: "100%", flexWrap: "wrap" }}>
                    <Tag minimal>{slide.sourceFile}{slide.startLine ? `:${slide.startLine}` : ""}</Tag>
                    <Tooltip content={slide.isIncluded ? "Move the slide back into deck.md" : `Move the slide to its own file, slides/${slide.id}.md`} placement="top">
                      <Button
                        size="small"
                        variant="minimal"
                        disabled={busy}
                        onClick={() => void runOp(slide.isIncluded ? "inline-slide" : "extract-slide", { id: slide.id })}
                      >
                        {slide.isIncluded ? "Inline" : "Extract"}
                      </Button>
                    </Tooltip>
                  </div>
                </PropertyRow>
                {slide.unmappedSlots.length > 0 && (
                  <Callout intent="warning" compact style={{ marginTop: 8 }}>
                    This layout has no place for {slide.unmappedSlots.join(", ")}: that content is kept in the Markdown and hidden on the slide. Choose a layout that has it to show it again.
                  </Callout>
                )}
              </PropertySection>

            </>
          ) : (
            <NonIdealState title="No slide selected" />
          )}
        />

        <Tab
          id="element"
          title={`Elements (${nodes.length})`}
          panel={slide && nodes.length > 0 ? (
            <>
              <PropertySection title="Selected Element" defaultOpen>
                <PropertyRow label="Node">
                  <MenuSelect
                    disabled={busy}
                    value={activeNode?.id ?? ""}
                    options={nodes.map(n => ({ label: `${n.id} (${n.kind})`, value: n.id }))}
                    onChange={next => {
                      setSelectedNodeId(next);
                      if (slide) {
                        void alta.rpc.invoke("artifact.select", { ids: [`board:${slide.id}`, next] }).catch(() => undefined);
                      }
                    }}
                  />
                </PropertyRow>

                {activeNode && (
                  <>
                    <PropertyRow label="Kind">
                      <div style={{ display: "flex", alignItems: "center", gap: 6, flexWrap: "wrap" }}>
                        <Tag minimal intent="primary">{activeNode.kind}</Tag>
                        {activeNode.slotName && <Tag minimal>slot: {activeNode.slotName}</Tag>}
                        {activeNode.frame && <Tag minimal>frame</Tag>}
                      </div>
                    </PropertyRow>
                    {activeNode.markdown.trim() && (
                      <PropertyRow label="Content">
                        <span style={{ fontSize: 12, opacity: 0.8, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", display: "block", width: "100%" }} title="Edit content in the slide Markdown editor">
                          {activeNode.markdown.replace(/<[^>]+>/gu, " ").replace(/\s+/gu, " ").trim().slice(0, 80)}
                        </span>
                      </PropertyRow>
                    )}
                  </>
                )}

                {activeNode?.frame && frameDraft && (
                  <PropertySection title="Frame Geometry" defaultOpen>
                    {frameConflictIncoming && (
                      <Callout intent="warning" style={{ marginBottom: 8 }}>
                        <div style={{ fontSize: 12, marginBottom: 6 }}>
                          Frame changed concurrently ({frameConflictIncoming.x}, {frameConflictIncoming.y}, {frameConflictIncoming.w}×{frameConflictIncoming.h}). Your draft was preserved.
                        </div>
                        <div style={{ display: "flex", gap: 6 }}>
                          <Button size="small" onClick={() => {
                            setFrameDraft(activeNode.frame ?? null);
                            setFrameDirty(false);
                            setFrameBaseHash(activeNode.spanSha256);
                            setFrameBaseStructureHash(activeNode.structuralGuardSha256 ?? null);
                            setFrameConflictIncoming(null);
                          }}>Use incoming</Button>
                          <Button size="small" intent="warning" onClick={() => {
                            setFrameBaseHash(activeNode.spanSha256);
                            setFrameBaseStructureHash(activeNode.structuralGuardSha256 ?? null);
                            setFrameConflictIncoming(null);
                          }}>Keep my draft</Button>
                        </div>
                      </Callout>
                    )}
                    <PropertyRow label="X / Y">
                      <div style={{ display: "flex", gap: 4 }}>
                        <NumericInput size="small" fill value={frameDraft.x} onValueChange={v => {
                          if (!Number.isFinite(v)) return;
                          const next = { ...frameDraft, x: v };
                          setFrameDraft(next);
                          setFrameDirty(true);
                          previewFrame(activeNode.id, next);
                        }} />
                        <NumericInput size="small" fill value={frameDraft.y} onValueChange={v => {
                          if (!Number.isFinite(v)) return;
                          const next = { ...frameDraft, y: v };
                          setFrameDraft(next);
                          setFrameDirty(true);
                          previewFrame(activeNode.id, next);
                        }} />
                      </div>
                    </PropertyRow>
                    <PropertyRow label="W / H">
                      <div style={{ display: "flex", gap: 4 }}>
                        <NumericInput size="small" fill min={40} value={frameDraft.w} onValueChange={v => {
                          if (!Number.isFinite(v)) return;
                          const next = { ...frameDraft, w: Math.max(40, v) };
                          setFrameDraft(next);
                          setFrameDirty(true);
                          previewFrame(activeNode.id, next);
                        }} />
                        <NumericInput size="small" fill min={32} value={frameDraft.h} onValueChange={v => {
                          if (!Number.isFinite(v)) return;
                          const next = { ...frameDraft, h: Math.max(32, v) };
                          setFrameDraft(next);
                          setFrameDirty(true);
                          previewFrame(activeNode.id, next);
                        }} />
                      </div>
                    </PropertyRow>
                    <PropertyRow label="Layer / Rot">
                      <div style={{ display: "flex", gap: 4 }}>
                        <NumericInput size="small" fill value={frameDraft.layer} onValueChange={v => {
                          if (!Number.isFinite(v)) return;
                          const next = { ...frameDraft, layer: Math.round(v) };
                          setFrameDraft(next);
                          setFrameDirty(true);
                          previewFrame(activeNode.id, next);
                        }} />
                        <NumericInput size="small" fill value={frameDraft.rotation} onValueChange={v => {
                          if (!Number.isFinite(v)) return;
                          const next = { ...frameDraft, rotation: v };
                          setFrameDraft(next);
                          setFrameDirty(true);
                          previewFrame(activeNode.id, next);
                        }} />
                      </div>
                    </PropertyRow>
                    <div style={{ display: "flex", gap: 6, justifyContent: "space-between", marginTop: 6 }}>
                      <Button size="small" minimal disabled={busy} onClick={() => void runOp("return-to-flow", { slideId: slide.id, nodeId: activeNode.id })}>
                        Return to flow
                      </Button>
                      <Button size="small" intent="primary" disabled={busy} onClick={async () => {
                        setBusy(true);
                        setError(null);
                        try {
                          await alta.rpc.invoke("set-frames", {
                            slideId: slide.id,
                            frames: [{
                              nodeId: activeNode.id,
                              beforeHash: frameBaseHash ?? activeNode.spanSha256,
                              structuralGuard: frameBaseStructureHash ?? activeNode.structuralGuardSha256 ?? null,
                              x: frameDraft.x,
                              y: frameDraft.y,
                              w: frameDraft.w,
                              h: frameDraft.h,
                              layer: frameDraft.layer,
                              rotation: frameDraft.rotation,
                            }],
                          });
                          setFrameDirty(false);
                          setFrameConflictIncoming(null);
                          await refresh(slide.id);
                        } catch (err) {
                          setError(err instanceof Error ? err.message : String(err));
                          await refresh(slide.id);
                        } finally {
                          setBusy(false);
                        }
                      }}>
                        Commit Frame
                      </Button>
                    </div>
                  </PropertySection>
                )}

                {activeNode && !activeNode.frame && (
                  <div style={{ display: "flex", gap: 6, marginTop: 8 }}>
                    <Button size="small" minimal disabled={busy} onClick={() => void runOp("promote-to-frame", { slideId: slide.id, nodeId: activeNode.id })}>
                      Promote to frame
                    </Button>
                    <Button size="small" minimal intent="danger" disabled={busy} onClick={() => void runOp("delete-nodes", { slideId: slide.id, nodeIds: [activeNode.id] })}>
                      Delete
                    </Button>
                  </div>
                )}
              </PropertySection>

              {activeNode && (
                <PropertySection title="Style Override (deck.css)" defaultOpen={false}>
                  <PropertyRow label="Color">
                    <InputGroup size="small" placeholder="#38bdf8 or var(--ds-accent)" value={styleColor} onValueChange={setStyleColor} />
                  </PropertyRow>
                  <PropertyRow label="Background">
                    <InputGroup size="small" placeholder="rgba(15,23,42,0.7)" value={styleBg} onValueChange={setStyleBg} />
                  </PropertyRow>
                  <PropertyRow label="Font">
                    <FontPicker
                      key={activeDraftKey}
                      value={styleFontFamily || data.fontBody || data.effectiveFontBody || "Inter, system-ui, sans-serif"}
                      localFonts={data.localFonts ?? []}
                      disabled={busy}
                      onChange={next => setStyleFontFamily(next)}
                      onFontInstalled={() => void refresh(selectedSlideId)}
                    />
                  </PropertyRow>
                  <PropertyRow label="Font size">
                    <InputGroup size="small" placeholder="32px" value={styleFontSize} onValueChange={setStyleFontSize} />
                  </PropertyRow>
                  <PropertyRow label="Align">
                    <MenuSelect value={styleAlign} options={[{ label: "Inherit", value: "" }, { label: "Left", value: "left" }, { label: "Center", value: "center" }, { label: "Right", value: "right" }]} onChange={next => setStyleAlign(next)} />
                  </PropertyRow>
                  <div style={{ display: "flex", gap: 6, justifyContent: "flex-end", marginTop: 6 }}>
                    <Button size="small" minimal disabled={busy} onClick={() => { setStyleColor(""); setStyleBg(""); setStyleFontFamily(""); setStyleFontSize(""); setStyleAlign(""); void runOp("set-node-style", { slideId: slide.id, nodeId: activeNode.id, styles: null }); }}>
                      Reset
                    </Button>
                    <Button size="small" intent="primary" disabled={busy} onClick={() => {
                      const styles: Record<string, string> = {};
                      if (styleColor.trim()) styles.color = styleColor.trim();
                      if (styleBg.trim()) styles.background = styleBg.trim();
                      if (styleFontFamily.trim()) styles["font-family"] = styleFontFamily.trim();
                      if (styleFontSize.trim()) styles["font-size"] = styleFontSize.trim();
                      if (styleAlign.trim()) styles["text-align"] = styleAlign.trim();
                      void runOp("set-node-style", { slideId: slide.id, nodeId: activeNode.id, styles });
                    }}>
                      Apply Style
                    </Button>
                  </div>
                </PropertySection>
              )}
            </>
          ) : (
            <NonIdealState title="Nothing on this slide yet" description="Add text, a picture, a table or a chart with the bar at the bottom of the slide." />
          )}
        />

        <Tab
          id="motion"
          title="Motion"
          panel={slide ? (
            <>
              <PropertySection title="Slide Transition & Magic Move" defaultOpen>
                <PropertyRow label="Transition" hint="How this slide arrives when presenting">
                  <MenuSelect
                    disabled={busy}
                    value={slide.transition}
                    options={labelled(["fade", "push", "magic", "none"])}
                    onChange={next => void runOp("set-slide", { id: slide.id, transition: next })}
                  />
                </PropertyRow>
                <div style={{ display: "flex", gap: 6, marginTop: 6 }}>
                  <Button
                    size="small"
                    fill
                    disabled={busy}
                    onClick={() => void runOp("duplicate-for-magic-move", { slideId: slide.id })}
                  >
                    Duplicate for Magic Move
                  </Button>
                </div>
              </PropertySection>

              {activeNode && (activeNode.kind === "Frame" || activeNode.kind === "Block" || activeNode.kind === "Shader") && (
                <PropertySection title={`Element Motion (${activeNode.id})`} defaultOpen>
                  <PropertyRow label="Entrance">
                    <MenuSelect
                      disabled={busy}
                      value={activeNode.motion?.enter ?? "none"}
                      options={labelled(["none", "fade", "rise", "pop", "slide-in", "grow"])}
                      onChange={next => void runOp("set-motion", { slideId: slide.id, nodeId: activeNode.id, enter: next === "none" ? null : next })}
                    />
                  </PropertyRow>
                  <PropertyRow label="Click Step">
                    <NumericInput
                      size="small"
                      fill
                      min={0}
                      max={20}
                      disabled={busy}
                      value={activeNode.motion?.step ?? 0}
                      onValueChange={v => {
                        if (!Number.isFinite(v) || Math.round(v) === (activeNode.motion?.step ?? 0)) return;
                        void runOp("set-motion", { slideId: slide.id, nodeId: activeNode.id, step: v <= 0 ? null : Math.round(v) });
                      }}
                    />
                  </PropertyRow>
                  <PropertyRow label="Match Key">
                    <CommitField
                      key={`${slide.id}:${activeNode.id}`}
                      disabled={busy}
                      value={activeNode.motion?.match ?? ""}
                      placeholder="e.g. hero-card"
                      onCommit={next => void runOp("set-motion", { slideId: slide.id, nodeId: activeNode.id, match: next || null })}
                    />
                  </PropertyRow>
                </PropertySection>
              )}

              {activeNode?.shader && (
                <PropertySection title={`Shader Background (${activeNode.id})`} defaultOpen>
                  <PropertyRow label="Preset">
                    <MenuSelect
                      disabled={busy}
                      value={activeNode.shader.preset}
                      options={labelled(["aurora", "ripple", "kenburns", "mesh", "waves", "custom"])}
                      onChange={next => void runOp("set-motion", { slideId: slide.id, nodeId: activeNode.id, preset: next })}
                    />
                  </PropertyRow>
                  <PropertyRow label="Image">
                    <CommitField
                      key={`${slide.id}:${activeNode.id}`}
                      disabled={busy}
                      value={activeNode.shader.image ?? ""}
                      placeholder="assets/images/hero.jpg"
                      onCommit={next => void runOp("set-motion", { slideId: slide.id, nodeId: activeNode.id, image: next || null })}
                    />
                  </PropertyRow>
                  <PropertyRow label="Speed / Int">
                    <div style={{ display: "flex", gap: 4 }}>
                      <NumericInput
                        size="small"
                        fill
                        min={0}
                        max={4}
                        stepSize={0.1}
                        disabled={busy}
                        value={activeNode.shader.speed}
                        onValueChange={v => { if (Number.isFinite(v)) void runOp("set-motion", { slideId: slide.id, nodeId: activeNode.id, speed: v }); }}
                      />
                      <NumericInput
                        size="small"
                        fill
                        min={0}
                        max={2}
                        stepSize={0.1}
                        disabled={busy}
                        value={activeNode.shader.intensity}
                        onValueChange={v => { if (Number.isFinite(v)) void runOp("set-motion", { slideId: slide.id, nodeId: activeNode.id, intensity: v }); }}
                      />
                    </div>
                  </PropertyRow>
                  <PropertyRow label="Still (ms)">
                    <NumericInput
                      size="small"
                      fill
                      min={0}
                      max={60000}
                      stepSize={250}
                      disabled={busy}
                      value={activeNode.shader.stillMs}
                      onValueChange={v => { if (Number.isFinite(v)) void runOp("set-motion", { slideId: slide.id, nodeId: activeNode.id, stillMs: v }); }}
                    />
                  </PropertyRow>
                </PropertySection>
              )}
            </>
          ) : (
            <NonIdealState title="No slide selected" />
          )}
        />

        <Tab
          id="deck"
          title="Deck"
          panel={
            <>
              <PropertySection title="Theme & Chrome" defaultOpen>
                <PropertyRow label="Theme">
                  <MenuSelect
                    disabled={busy}
                    value={data.themeId}
                    options={labelled(data.availableThemes)}
                    onChange={next => void runOp("update-master", { theme: next })}
                  />
                </PropertyRow>
                {data.themeBound && (
                  <Callout compact style={{ margin: "4px 0 8px" }}>
                    <div style={{ fontSize: 12, marginBottom: 6 }}>
                      A design system gives this deck its colors and type; the theme above only fills what it leaves.
                    </div>
                    <Tooltip content="Copy the look into deck.css and assets/, then stop following the design system" placement="top">
                      <Button size="small" disabled={busy} onClick={() => void runOp("detach-theme-keeping-look", {})}>
                        Detach and keep the look
                      </Button>
                    </Tooltip>
                  </Callout>
                )}
                <PropertyRow label="Header" hint="Shown at the top of every slide">
                  <CommitField disabled={busy} value={data.header ?? ""} placeholder="None" onCommit={next => void runOp("update-master", { header: next || null })} />
                </PropertyRow>
                <PropertyRow label="Footer" hint="Shown at the bottom of every slide">
                  <CommitField disabled={busy} value={data.footer ?? ""} placeholder="None" onCommit={next => void runOp("update-master", { footer: next || null })} />
                </PropertyRow>
                <PropertyRow label="Slide numbers">
                  <Switch
                    checked={data.number}
                    disabled={busy}
                    style={{ marginBottom: 0 }}
                    onChange={e => void runOp("update-master", { number: e.currentTarget.checked })}
                  />
                </PropertyRow>
              </PropertySection>

              <PropertySection title="Typography" defaultOpen>
                <PropertyRow label="Display" hint="Headings and slide titles">
                  <FontPicker
                    value={data.fontDisplay || data.effectiveFontDisplay || "Inter, system-ui, sans-serif"}
                    localFonts={data.localFonts ?? []}
                    disabled={busy}
                    onChange={next => void runOp("update-master", { fontDisplay: next })}
                    onFontInstalled={() => void refresh(selectedSlideId)}
                  />
                  {data.fontDisplay && (
                    <Tooltip content="Reset Display font to theme default" placement="top">
                      <Button
                        size="small"
                        variant="minimal"
                        disabled={busy}
                        icon={<AppIcon name="close" size={11} />}
                        aria-label="Reset Display font"
                        onClick={() => void runOp("update-master", { fontDisplay: "" })}
                      />
                    </Tooltip>
                  )}
                </PropertyRow>
                <PropertyRow label="Body" hint="Paragraphs, bullets, and tables">
                  <FontPicker
                    value={data.fontBody || data.effectiveFontBody || "Inter, system-ui, sans-serif"}
                    localFonts={data.localFonts ?? []}
                    disabled={busy}
                    onChange={next => void runOp("update-master", { fontBody: next })}
                    onFontInstalled={() => void refresh(selectedSlideId)}
                  />
                  {data.fontBody && (
                    <Tooltip content="Reset Body font to theme default" placement="top">
                      <Button
                        size="small"
                        variant="minimal"
                        disabled={busy}
                        icon={<AppIcon name="close" size={11} />}
                        aria-label="Reset Body font"
                        onClick={() => void runOp("update-master", { fontBody: "" })}
                      />
                    </Tooltip>
                  )}
                </PropertyRow>
                <PropertyRow label="Code" hint="Code blocks and inline code">
                  <FontPicker
                    value={data.fontMono || data.effectiveFontMono || "JetBrains Mono, monospace"}
                    localFonts={data.localFonts ?? []}
                    disabled={busy}
                    onChange={next => void runOp("update-master", { fontMono: next })}
                    onFontInstalled={() => void refresh(selectedSlideId)}
                  />
                  {data.fontMono && (
                    <Tooltip content="Reset Code font to theme default" placement="top">
                      <Button
                        size="small"
                        variant="minimal"
                        disabled={busy}
                        icon={<AppIcon name="close" size={11} />}
                        aria-label="Reset Code font"
                        onClick={() => void runOp("update-master", { fontMono: "" })}
                      />
                    </Tooltip>
                  )}
                </PropertyRow>
              </PropertySection>

              {slide && (
                <PropertySection title="Save Custom Layout" defaultOpen={false}>
                  <PropertyRow label="Name">
                    <InputGroup
                      size="small"
                      placeholder="e.g. hero-kpi"
                      value={customLayoutName}
                      onValueChange={setCustomLayoutName}
                    />
                  </PropertyRow>
                  <div style={{ display: "flex", justifyContent: "flex-end", marginTop: 6 }}>
                    <Button
                      size="small"
                      disabled={busy || !customLayoutName.trim()}
                      onClick={() => {
                        const name = customLayoutName.trim();
                        setCustomLayoutName("");
                        void runOp("save-layout", { name, recipe: slide.recipe, tone: slide.tone, chrome: "inherit" });
                      }}
                    >
                      Save Layout
                    </Button>
                  </div>
                </PropertySection>
              )}
            </>
          }
        />
      </Tabs>
    </PropertyPanel>
  );
}
