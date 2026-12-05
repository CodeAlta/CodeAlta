import { HTMLSelect, InputGroup, Switch } from "@blueprintjs/core";
import { PropertyRow, PropertySection, ScrubNumericInput, SegmentedProperty, shouldStackSegmentedOptions, SliderProperty } from "./InspectorPrimitives";
import { TokenColorPicker } from "./TokenColorPicker";
import { FontPicker } from "./TypographyControls";
import type { InspectDescriptor, InspectField, InspectorTokenOption } from "./types";

/**
 * Renders any declarative `InspectDescriptor` (returned by an artifact type's `inspect` operation) using the shared
 * Blueprint v6 Inspector primitives. Zero raw HTML or executable expressions from artifacts are ever evaluated.
 */
export function SchemaPropertyPanel({
  descriptor,
  tokens = [],
  localFonts = [],
  onBegin,
  onPreview,
  onCommit,
  onCancel,
}: Readonly<{
  descriptor: InspectDescriptor;
  tokens?: readonly InspectorTokenOption[];
  localFonts?: readonly string[];
  onBegin?: (field: InspectField) => void;
  onPreview?: (field: InspectField, value: unknown) => void;
  onCommit: (field: InspectField, value: unknown) => void;
  onCancel?: (field: InspectField) => void;
}>) {
  return (
    <div className="ca-schema-panel">
      {descriptor.sections.map(section => (
        <PropertySection
          key={section.id}
          title={section.title}
          collapsible={section.collapsible !== false}
          defaultOpen={section.defaultOpen !== false}
          badge={section.fields.length}
        >
          {section.fields.map(field => {
            const stacked = field.kind === "segmented"
              && shouldStackSegmentedOptions((field.options ?? []).map(label => ({ label })));
            return (
              <PropertyRow key={field.id} label={field.label} hint={field.cssVar ?? field.id} stacked={stacked}>
                {renderField(field, tokens, localFonts, onBegin, onPreview, onCommit, onCancel)}
              </PropertyRow>
            );
          })}
        </PropertySection>
      ))}
    </div>
  );
}

function renderField(
  field: InspectField,
  tokens: readonly InspectorTokenOption[],
  localFonts: readonly string[],
  onBegin?: (field: InspectField) => void,
  onPreview?: (field: InspectField, value: unknown) => void,
  onCommit?: (field: InspectField, value: unknown) => void,
  onCancel?: (field: InspectField) => void,
) {
  const strVal = field.value === null || field.value === undefined ? "" : String(field.value);
  const numVal = typeof field.value === "number" ? field.value : parseFloat(strVal);

  switch (field.kind) {
    case "color":
      return (
        <TokenColorPicker
          value={strVal}
          resolvedColor={field.resolved ?? strVal}
          isAlias={field.isAlias}
          aliasTarget={field.aliasTarget}
          tokens={tokens}
          contrastAgainstColor={field.contrastAgainstColor}
          contrastRole={field.contrastRole}
          disabled={field.readOnly}
          onBegin={() => onBegin?.(field)}
          onPreview={next => onPreview?.(field, next)}
          onCommit={next => onCommit?.(field, next)}
          onCancel={() => onCancel?.(field)}
        />
      );
    case "number":
    case "dimension":
      return (
        <ScrubNumericInput
          prefix={field.kind === "dimension" ? "↔" : "#"}
          value={Number.isFinite(numVal) ? numVal : null}
          unit={field.unit ?? undefined}
          min={field.min}
          max={field.max}
          step={field.step ?? 1}
          mixed={field.mixed}
          disabled={field.readOnly}
          onBegin={() => onBegin?.(field)}
          onPreview={next => onPreview?.(field, field.unit ? `${next}${field.unit}` : next)}
          onCommit={next => onCommit?.(field, field.unit ? `${next}${field.unit}` : next)}
          onCancel={() => onCancel?.(field)}
        />
      );
    case "slider":
      return (
        <SliderProperty
          value={Number.isFinite(numVal) ? numVal : (field.min ?? 0)}
          min={field.min ?? 0}
          max={field.max ?? 100}
          step={field.step ?? 1}
          unit={field.unit ?? undefined}
          disabled={field.readOnly}
          onBegin={() => onBegin?.(field)}
          onPreview={next => onPreview?.(field, next)}
          onCommit={next => onCommit?.(field, next)}
        />
      );
    case "boolean":
      return (
        <Switch
          checked={field.value === true || strVal === "true"}
          disabled={field.readOnly}
          onChange={e => onCommit?.(field, e.currentTarget.checked)}
        />
      );
    case "segmented":
      return (
        <SegmentedProperty
          value={strVal}
          options={(field.options ?? []).map(o => ({ value: o, label: o }))}
          disabled={field.readOnly}
          onChange={next => onCommit?.(field, next)}
        />
      );
    case "select":
      return (
        <HTMLSelect
          minimal
          fill
          disabled={field.readOnly}
          value={strVal}
          onChange={e => onCommit?.(field, e.currentTarget.value)}
        >
          {(field.options ?? []).map(opt => <option key={opt} value={opt}>{opt}</option>)}
        </HTMLSelect>
      );
    case "font":
      return (
        <FontPicker
          value={strVal}
          localFonts={localFonts}
          disabled={field.readOnly}
          onChange={next => onCommit?.(field, next)}
        />
      );
    default:
      return (
        <InputGroup
          size="small"
          fill
          disabled={field.readOnly}
          defaultValue={strVal}
          onKeyDown={e => {
            if (e.key === "Enter") onCommit?.(field, (e.currentTarget as HTMLInputElement).value);
          }}
          onBlur={e => {
            if (e.currentTarget.value !== strVal) onCommit?.(field, e.currentTarget.value);
          }}
        />
      );
  }
}
