import { useCallback, useEffect, useState } from "react";
import { Button, Callout, HTMLSelect, InputGroup, NonIdealState, Spinner, Switch, Tag, TextArea } from "@blueprintjs/core";
import { useAlta } from "../../pluginScript/PluginScript";
import type { ArtifactEditorState } from "../artifactEditorCalls";
import { InspectorHeader, PropertyPanel, PropertyRow, PropertySection } from "../../inspector";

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
  isIncluded: boolean;
  hasNotes: boolean;
  notesMarkdown: string;
  unmappedSlots: readonly string[];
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
  slide?: SlideInspectDetail | null;
}>;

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
 * Slice 1 minimal Blueprint Inspector panel for `type: "slides"` artifacts.
 * Enables Desktop `artifacts.operate` admission (`Contribution.Editor.HasEntry`) while providing immediate controls for
 * slide layout, tone, skip, speaker notes, extract/inline, and deck master settings.
 */
export default function SlidesEditor() {
  const alta = useAlta();
  const [state, setState] = useState<ArtifactEditorState | null>(null);
  const [data, setData] = useState<SlidesInspectPayload | null>(null);
  const [notesDraft, setNotesDraft] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const selectedSlideId = (() => {
    const sel = state?.selection ?? [];
    for (const item of sel) {
      if (item.startsWith("board:")) return item.slice(6);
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
      setNotesDraft(result.slide?.notesMarkdown ?? "");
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

  if (!data) {
    return error
      ? <Callout intent="danger" title="Slides inspector unavailable">{error}</Callout>
      : <NonIdealState icon={<Spinner size={24} />} title="Loading deck..." />;
  }

  const slide = data.slide ?? null;

  return (
    <PropertyPanel>
      <InspectorHeader
        title={slide ? slide.title : data.title}
        subtitle={slide ? `Slide ${slide.index + 1} of ${data.slideCount} · ${slide.sourceFile}` : `${data.slideCount} slides · ${data.canvasWidth}×${data.canvasHeight}`}
      />
      {error && <Callout intent="danger" compact>{error}</Callout>}

      {slide && (
        <PropertySection title="Slide" defaultOpen>
          <PropertyRow label="Layout">
            <HTMLSelect
              fill
              minimal
              disabled={busy}
              value={slide.layout}
              options={data.availableLayouts.map(id => ({ label: id, value: id }))}
              onChange={e => void runOp("change-layout", { slideId: slide.id, layout: e.currentTarget.value })}
            />
          </PropertyRow>
          <PropertyRow label="Tone">
            <HTMLSelect
              fill
              minimal
              disabled={busy}
              value={slide.tone}
              options={[
                { label: "Surface", value: "surface" },
                { label: "Surface Alt", value: "surface-alt" },
                { label: "Accent", value: "accent" },
              ]}
              onChange={e => void runOp("set-slide", { id: slide.id, tone: e.currentTarget.value })}
            />
          </PropertyRow>
          <PropertyRow label="Mode">
            <HTMLSelect
              fill
              minimal
              disabled={busy}
              value={slide.mode}
              options={[
                { label: "Dark", value: "dark" },
                { label: "Light", value: "light" },
              ]}
              onChange={e => void runOp("set-slide", { id: slide.id, mode: e.currentTarget.value })}
            />
          </PropertyRow>
          <PropertyRow label="Skip in show">
            <Switch
              checked={slide.skipped}
              disabled={busy}
              onChange={e => void runOp("set-slide", { id: slide.id, skip: e.currentTarget.checked })}
            />
          </PropertyRow>
          <PropertyRow label="Source file">
            <div style={{ display: "flex", gap: 6, alignItems: "center" }}>
              <Tag minimal>{slide.isIncluded ? slide.sourceFile : "deck.md"}</Tag>
              <Button
                size="small"
                minimal
                disabled={busy}
                text={slide.isIncluded ? "Inline" : "Extract"}
                onClick={() => void runOp(slide.isIncluded ? "inline-slide" : "extract-slide", { id: slide.id })}
              />
            </div>
          </PropertyRow>
          {slide.unmappedSlots.length > 0 && (
            <Callout intent="warning" compact title="Unslotted content preserved">
              Slots not in <code>{slide.recipe}</code>: {slide.unmappedSlots.join(", ")}
            </Callout>
          )}
        </PropertySection>
      )}

      {slide && (
        <PropertySection title="Speaker Notes (Private)" defaultOpen={slide.hasNotes}>
          <TextArea
            fill
            autoResize
            rows={4}
            placeholder="Private notes — never shown to the audience or exported by default..."
            value={notesDraft}
            disabled={busy}
            onChange={e => setNotesDraft(e.currentTarget.value)}
          />
          <div style={{ display: "flex", justifyContent: "flex-end", marginTop: 6 }}>
            <Button
              size="small"
              intent="primary"
              disabled={busy || notesDraft === slide.notesMarkdown}
              text="Save notes"
              onClick={() => void runOp("set-notes", { slideId: slide.id, markdown: notesDraft })}
            />
          </div>
        </PropertySection>
      )}

      <PropertySection title="Deck Master" defaultOpen={!slide}>
        <PropertyRow label="Theme">
          <HTMLSelect
            fill
            minimal
            disabled={busy}
            value={data.themeId}
            options={data.availableThemes.map(id => ({ label: id, value: id }))}
            onChange={e => void runOp("update-master", { theme: e.currentTarget.value })}
          />
        </PropertyRow>
        <PropertyRow label="Footer">
          <InputGroup
            small
            disabled={busy}
            defaultValue={data.footer ?? ""}
            placeholder="Optional slide footer"
            onBlur={e => {
              if (e.currentTarget.value !== (data.footer ?? "")) {
                void runOp("update-master", { footer: e.currentTarget.value || null });
              }
            }}
          />
        </PropertyRow>
        <PropertyRow label="Slide numbers">
          <Switch
            checked={data.number}
            disabled={busy}
            onChange={e => void runOp("update-master", { number: e.currentTarget.checked })}
          />
        </PropertyRow>
      </PropertySection>
    </PropertyPanel>
  );
}
