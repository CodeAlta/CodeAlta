import { useMemo, useState } from "react";
import { Button, Menu, MenuDivider, MenuItem, PopoverNext, Tag } from "@blueprintjs/core";
import type { ModelCatalogModel, ModelCatalogProvider } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { DataTable, type DataColumn } from "../fleet/console/DataTable";
import { FilterBar, type FilterFacet } from "../fleet/console/FilterBar";
import { inventoryNotice, type InventoryNotice } from "../inventoryNotice";
import { formatLocale, type MessageKey } from "../localization";
import { ModelPickerSettings } from "../ModelPickerSettings";
import { adaptiveLevelLabels, tierLabels, type TierState } from "../modelTiers";
import { ModelIcon, ProviderIcon } from "../ProviderIcon";
import { useShellLanguage } from "../shellLanguage";
import { ModelDetails, type ModelNextSend } from "./ModelDetails";
import { changedFacetValues, changedModelColumns, changedModelListPreferences, filterModels, modelCapabilities, modelFacetCounts, modelListKey, modelRows, modelSortValue, nextModelSort, offeredFacetValues, optionalModelColumns, orderModels,
  persistModelListPreferences, restoreModelListPreferences, useModelListPreferences, type ModelCapability, type ModelFacetId, type ModelListPreferences, type ModelRow, type ModelUse, type OptionalModelColumn } from "./modelRows";
import type { ModelsTab } from "./modelsTabs";

/** What a refresh of the models said: of one provider, or of the whole run (no provider). */
export type ModelRefreshNotice = Readonly<{ providerId: string | null; notice: InventoryNotice; failed: boolean }>;

const columnLabels: Readonly<Record<OptionalModelColumn, MessageKey>> = Object.freeze({
  id: "ID", context: "Context tokens", input: "Input tokens", output: "Output tokens", inputPrice: "Input $/M", outputPrice: "Output $/M",
  reasoning: "Reasoning", tools: "Tools", image: "Image input", structured: "Structured output", effort: "Default effort",
  release: "Release date", knowledge: "Knowledge cutoff", weights: "Open weights", used: "Used by",
});
const capabilityLabels: Readonly<Record<ModelCapability, MessageKey>> = Object.freeze({ reasoning: "Reasoning", tools: "Tools", image: "Image input", structured: "Structured output" });
// The words of the values of the facets whose values are not names of the catalog.
const valueLabels: Readonly<Record<string, MessageKey>> = Object.freeze({
  ...capabilityLabels, current: "Current", deprecated: "Deprecated", tiers: "Tiers", adaptive: "Adaptive", price: "Known price", openWeights: "Open weights",
});
// How many models the list draws at first, and adds at each "Show more".
const pageSize = 200;

/**
 * The Models tab of Settings > Models: the models of every provider in one table that fills the tab, filtered by a text
 * and by facets (providers, capabilities, status, what uses them, properties), sorted by a column, grouped by provider
 * or flat, with the columns a person chooses; the details of the selected model beside it; and the refresh of the models
 * of one provider or of all. The filters, the sort, the grouping and the columns are remembered.
 */
export function ModelList({ epoch, providers, providersError, models, errors, truncated, loading, tiers, refreshing, refreshNotices, onRefresh, nextSend, onOpenTab, storage }: {
  epoch: string;
  /** The providers of the host; undefined until they are read. */
  providers: readonly ModelCatalogProvider[] | undefined; providersError: InventoryNotice;
  models: ReadonlyMap<string, readonly ModelCatalogModel[]>;
  /** Why the models of a provider could not be listed. */
  errors: ReadonlyMap<string, InventoryNotice>;
  /** A provider reported more models than the host lists. */
  truncated: boolean;
  /** The first read of the models runs. */
  loading: boolean;
  tiers: TierState | null;
  /** The providers a refresh still has to read. */
  refreshing: ReadonlySet<string>; refreshNotices: readonly ModelRefreshNotice[];
  onRefresh: (providerIds: readonly string[]) => void;
  nextSend: ModelNextSend; onOpenTab: (tab: ModelsTab) => void;
  storage?: Pick<Storage, "getItem" | "setItem"> | null;
}) {
  const { t, locale } = useShellLanguage();
  const [sharedPreferences, updateSharedPreferences] = useModelListPreferences();
  const [localPreferences, setLocalPreferences] = useState(() => storage !== undefined ? restoreModelListPreferences(() => storage?.getItem(modelListKey) ?? null) : sharedPreferences);
  const preferences = storage !== undefined ? localPreferences : sharedPreferences;
  const [query, setQuery] = useState("");
  const [selected, setSelected] = useState<string | null>(null);
  // A change is made over what is stored, which another window may have changed since this one read it.
  const change = (update: (stored: ModelListPreferences) => ModelListPreferences) => {
    if (storage === undefined) { updateSharedPreferences(update); return; }
    const value = changedModelListPreferences(localPreferences, () => storage?.getItem(modelListKey) ?? null, update);
    setLocalPreferences(value);
    persistModelListPreferences(text => storage?.setItem(modelListKey, text), value);
  };
  const rows = useMemo(() => modelRows(providers ?? [], models, tiers), [providers, models, tiers]);
  const counts = useMemo(() => modelFacetCounts(rows), [rows]);
  const values = useMemo(() => offeredFacetValues(preferences.values, counts), [preferences.values, counts]);
  const visible = useMemo(() => orderModels(filterModels(rows, values, query), preferences.sort, preferences.grouped, locale),
    [rows, values, query, preferences.sort, preferences.grouped, locale]);
  const shownOf = useMemo(() => {
    const shown = new Map<string, number>();
    for (const row of visible) shown.set(row.provider.id, (shown.get(row.provider.id) ?? 0) + 1);
    return shown;
  }, [visible]);
  const selectedRow = selected === null ? undefined : visible.find(row => row.key === selected);
  const enabled = (providers ?? []).filter(provider => provider.enabled);
  const busy = loading || refreshing.size > 0;
  const nameOf = (id: string) => providers?.find(provider => provider.id === id)?.name ?? id;

  const facet = (id: ModelFacetId, label: MessageKey, icon: FilterFacet["icon"], name: (value: string) => string = value => t(valueLabels[value])): FilterFacet =>
    ({ id, label, icon, options: [...counts[id]].map(([value, count]) => ({ value, label: name(value), count })) });
  const capabilities = facet("capability", "Capabilities", "brain");
  const facets: FilterFacet[] = [
    facet("provider", "Provider", "provider", nameOf),
    // The capabilities in their own order, not the one the first models happen to have them in.
    { ...capabilities, options: modelCapabilities.flatMap(capability => capabilities.options.filter(option => option.value === capability)) },
    facet("status", "Status", "info"), facet("used", "Used by", "plan"), facet("property", "Properties", "tag"),
  ];

  const count = (value: number | null | undefined) => value == null ? "" : value.toLocaleString(formatLocale(locale));
  const mark = (value: boolean | null | undefined) => value == null ? "" : value ? "✓" : "–";
  // A price per million tokens, in US dollars as models.dev gives it.
  const dollars = (value: number | null | undefined) => value == null ? "" : value.toLocaleString(formatLocale(locale), { style: "currency", currency: "USD", minimumFractionDigits: 0, maximumFractionDigits: 4 });
  const useName = (use: ModelUse) => use.kind === "tier" ? t(tierLabels[use.tier])
    : t(use.critic ? "Critic of Adaptive {level}" : "Adaptive {level}", { level: t(adaptiveLevelLabels[use.level]) });
  const column = (id: OptionalModelColumn | "model" | "provider", label: MessageKey, cell: DataColumn<ModelRow>["cell"], align?: "end"): DataColumn<ModelRow> =>
    ({ id, label, cell, align, sort: modelSortValue(id) ?? undefined });
  const optional: Readonly<Record<OptionalModelColumn, DataColumn<ModelRow>>> = {
    id: column("id", columnLabels.id, row => <code title={row.model.id}>{row.model.id}</code>),
    context: column("context", columnLabels.context, row => count(row.model.contextTokens), "end"),
    input: column("input", columnLabels.input, row => count(row.model.inputTokens), "end"),
    output: column("output", columnLabels.output, row => count(row.model.outputTokens), "end"),
    inputPrice: column("inputPrice", columnLabels.inputPrice, row => dollars(row.model.price?.input), "end"),
    outputPrice: column("outputPrice", columnLabels.outputPrice, row => dollars(row.model.price?.output), "end"),
    reasoning: column("reasoning", columnLabels.reasoning, row => mark(row.model.reasoning)),
    tools: column("tools", columnLabels.tools, row => mark(row.model.tools)),
    image: column("image", columnLabels.image, row => mark(row.model.imageInput)),
    structured: column("structured", columnLabels.structured, row => mark(row.model.structuredOutput)),
    effort: column("effort", columnLabels.effort, row => row.model.defaultEffort ?? ""),
    release: column("release", columnLabels.release, row => row.model.releaseDate ?? ""),
    knowledge: column("knowledge", columnLabels.knowledge, row => row.model.knowledge ?? ""),
    weights: column("weights", columnLabels.weights, row => mark(row.model.openWeights)),
    used: column("used", columnLabels.used, row => { const names = row.uses.map(useName).join(", "); return <span title={names}>{names}</span>; }),
  };
  const columns: DataColumn<ModelRow>[] = [
    column("model", "Model", row => <span className="with-logo model-list-name" title={row.model.name}>
      <ModelIcon modelId={row.model.id} providerKey={row.provider.id} size={14} /><strong>{row.model.name}</strong>
      {row.model.deprecated && <Tag minimal className="model-list-deprecated">{t("Deprecated")}</Tag>}</span>),
    // Grouped, the heading of each group names the provider.
    ...(preferences.grouped ? [] : [column("provider", "Provider", row => <span className="with-logo">
      <ProviderIcon providerKey={row.provider.id} known={{ type: row.provider.type, name: row.provider.name }} size={14} />{row.provider.name}</span>)]),
    ...optionalModelColumns.filter(id => preferences.columns.includes(id)).map(id => optional[id]),
  ];
  const refreshButton = (provider: ModelCatalogProvider) => provider.enabled && <Button size="small" variant="minimal" className="model-list-group-refresh"
    icon={<AppIcon name="refresh" size={13} />} loading={refreshing.has(provider.id)} disabled={busy} data-refresh-provider={provider.id}
    aria-label={t("Refresh the models of {name}", { name: provider.name })} title={t("Refresh the models of {name}", { name: provider.name })}
    onClick={() => onRefresh([provider.id])} />;

  return <section className="fleet-table-section model-list" aria-label={t("Provider models")} data-setting="models.inventory">
    {!providers && !providersError && <p role="status">{t("Loading providers…")}</p>}
    {providersError && <p role="alert" className="error-text">{inventoryNotice(locale, providersError)}</p>}
    {providers?.length === 0 && <p role="status">{t("No providers are registered with this host.")}</p>}
    {providers && providers.length > 0 && <>
      <FilterBar label={t("Provider models")} query={query} onQuery={setQuery} placeholder="Search models" facets={facets} values={values} onValues={next => change(stored => ({ ...stored, values: changedFacetValues(stored.values, values, next) }))}
        shown={visible.length} total={rows.length} actions={<>
          <Button size="small" variant="minimal" active={preferences.grouped} aria-pressed={preferences.grouped} icon={<AppIcon name="tree" size={13} />}
            className="model-list-group-toggle" data-setting="models.group_by_provider" onClick={() => change(stored => ({ ...stored, grouped: !preferences.grouped }))}>{t("Group by provider")}</Button>
          <PopoverNext placement="bottom-end" content={<Menu className="fleet-filters-menu" role="listbox" aria-multiselectable aria-label={t("Columns")}>
            {optionalModelColumns.map(id => <MenuItem key={id} roleStructure="listoption" shouldDismissPopover={false} selected={preferences.columns.includes(id)} text={t(columnLabels[id])}
              data-model-column={id} onClick={() => change(stored => ({ ...stored, columns: changedModelColumns(stored.columns, id, !preferences.columns.includes(id)) }))} />)}
          </Menu>}>
            <Button size="small" variant="minimal" icon={<AppIcon name="columns" size={13} />} endIcon={<AppIcon name="chevronDown" size={12} />} className="model-list-columns">{t("Columns")}</Button>
          </PopoverNext>
          <PopoverNext placement="bottom-end" disabled={busy || enabled.length === 0} content={<Menu className="fleet-filters-menu" aria-label={t("Refresh models")}>
            <MenuItem icon={<AppIcon name="refresh" size={14} />} text={t("All providers")} data-refresh="all" onClick={() => onRefresh(enabled.map(provider => provider.id))} />
            <MenuDivider />
            {enabled.map(provider => <MenuItem key={provider.id} data-refresh={provider.id} text={provider.name} onClick={() => onRefresh([provider.id])}
              icon={<ProviderIcon providerKey={provider.id} known={{ type: provider.type, name: provider.name }} size={14} />} />)}
          </Menu>}>
            <Button size="small" icon={<AppIcon name="refresh" size={13} />} endIcon={<AppIcon name="chevronDown" size={12} />} className="model-list-refresh"
              loading={refreshing.size > 0} disabled={busy || enabled.length === 0}>{t("Refresh models")}</Button>
          </PopoverNext>
        </>} />
      {/* Many providers may fail at once: what they say scrolls in a few lines, and the table keeps the tab. */}
      {(refreshNotices.length > 0 || errors.size > 0) && <div className="model-list-notices">
        {refreshNotices.map(({ providerId, notice, failed }) => <p key={providerId ?? ""} className={`model-list-notice${failed ? " error-text" : ""}`} role={failed ? "alert" : "status"}>
          {providerId !== null && <><strong>{nameOf(providerId)}</strong>: </>}{inventoryNotice(locale, notice)}</p>)}
        {[...errors].map(([id, notice]) => <p key={id} role="alert" className="model-list-notice error-text"><strong>{nameOf(id)}</strong>: {inventoryNotice(locale, notice)}</p>)}
      </div>}
      <div className="model-list-split" data-details={selectedRow ? "" : undefined}>
        <DataTable label={t("Models")} rows={visible} columns={columns} rowKey={row => row.key} ordered sort={preferences.sort}
          onSort={next => change(stored => ({ ...stored, sort: nextModelSort(preferences.sort, next.column) }))} selected={selected} onSelect={setSelected} pageSize={pageSize}
          rowProps={row => ({ data: { provider: row.provider.id, model: row.model.id } })}
          group={preferences.grouped ? row => ({ key: row.provider.id, label: <span className="model-list-group">
            <ProviderIcon providerKey={row.provider.id} known={{ type: row.provider.type, name: row.provider.name }} size={14} /><span>{row.provider.name}</span>
            <span className="muted-text">{shownOf.get(row.provider.id)}</span>{refreshButton(row.provider)}</span> }) : null}
          // A provider whose models could not be listed says why above the table.
          empty={<span className="muted-text">{rows.length > 0 ? t("No models match this search.") : loading ? t("Loading models…")
            : errors.size > 0 ? null : t("This provider reported no models. A configured default is not inventory.")}</span>} />
        {selectedRow && <ModelDetails epoch={epoch} row={selectedRow} nextSend={nextSend} onClose={() => setSelected(null)} onOpenTab={onOpenTab} />}
      </div>
    </>}
    <footer className="model-list-footer">
      {truncated && <span className="muted-text" role="status">{t("Some provider inventories are bounded; more models may exist.")}</span>}
      <ModelPickerSettings />
    </footer>
  </section>;
}
