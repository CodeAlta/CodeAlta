import { useEffect, useRef, useState, type DragEvent, type KeyboardEvent, type ReactElement } from "react";
import { Alert, Button, Callout, Checkbox, Dialog, DialogBody, DialogFooter, FormGroup, InputGroup, Menu, MenuDivider, MenuItem, NumericInput, PopoverNext, Switch, Tag } from "@blueprintjs/core";
import { globalConfig, type ModelCatalogModel, type ModelCatalogProvider } from "#neoastra";
import { AppIcon } from "./AppIcon";
import { matchingModels } from "./modelPicker";
import { addCustomTier, addTierTarget, editCustomTier, emptyTiers, maximumCustomTiers, maximumMaxResumes, maximumTierDescriptionLength, maximumTierLabelLength, maximumTierNameLength,
  moveCustomTier, moveEffort, moveTierTarget, readTierState, removeCustomTier, removeTierTarget, replaceTierTarget, setTierReasoning, startingEfforts, tierDescriptionWritten, tierLabel,
  tierLists, tierNameProblem, tierStore, useTierReading, type TierEntry, type TierName, type TierReading, type TierState, type TierStore, type TierTarget } from "./modelTiers";
import { ProviderIcon } from "./ProviderIcon";
import { useShellLanguage } from "./shellLanguage";
import { inSpace } from "./spaces/spaces";

type Save = Pick<typeof globalConfig, "saveModelTiers">;
type Drag = Readonly<{ tier: TierName; index: number }>;
const dragType = "application/x-codealta-model-tier";

/** The spaces of the providers: the spaces each is assigned to (none for every space), and the name of a space. */
export type TierProviderSpaces = Readonly<{ of: (providerKey: string) => readonly string[]; name: (spaceId: string) => string }>;

/**
 * What stands in the place of the tiers, or of Adaptive, until the host said what it holds: that they load, or that they
 * could not be read, with a way to read them again.
 */
export function TiersNotRead({ reading }: { reading: TierReading }) {
  const { t } = useShellLanguage();
  return reading.failed
    ? <Callout compact intent="warning" role="alert" className="model-tiers-unread">{t("The model tiers could not be read.")}
      <Button size="small" icon={<AppIcon name="refresh" size={14} />} text={t("Try again")} loading={reading.retrying} onClick={reading.retry} /></Callout>
    : <p role="status" className="model-tiers-unread">{t("Loading…")}</p>;
}

/**
 * What is said when the settings file writes the tiers wrong, with what is wrong as the host found it. The host then
 * answers no tier for every scope. `here`: above the global tiers, where a change writes them again, which repairs
 * them. Elsewhere it stands in the place of what would save over them without repairing anything: Adaptive, which the
 * host refuses to save until then, and the tiers of a space, which would be replaced by none.
 */
export function TiersProblem({ tiers, here }: { tiers: TierState; here: boolean }) {
  const { t } = useShellLanguage();
  return tiers.problem === null ? null : <Callout compact intent="warning" role="alert" className="model-tiers-problem">
    {t(!here ? "The settings file writes the model tiers wrong. Repair them on the Tiers tab of Settings > Models."
      : tiers.source === "space" ? "The space file writes the model tiers wrong: invalid entries were left out, and a change here writes them again."
      : "The settings file writes the model tiers wrong: they are shown as none, and a change here writes them again.")}
    {tiers.problem && <div className="muted-text">{tiers.problem}</div>}</Callout>;
}

/**
 * The tiers of models on the Tiers tab of Settings > Models and on the page of a space: an ordered list for each tier,
 * the three of CodeAlta and then those of the user's own, a row for each model of a configured provider with its
 * reasoning efforts in order, and the fallback. A tier of the user's own is added with "Add a tier", described with
 * Edit, moved among the others of the user's with its arrows and removed with its cross (asked first while it has
 * models); its name stays as it was created, as sessions, skills and automations keep it. A change is saved at once;
 * rows move by drag or with Alt+Arrow keys on their handle, and change their model in place from the button of their
 * name. The tiers of a space offer the providers it has; the global tiers, the usual settings of every space, offer
 * every provider and name the spaces of one that is not in all of them. Until the tiers are read, and when the host no
 * longer confirms them, it shows that they load or could not be read, and nothing that would save over them.
 */
export function ModelTierSettings({ epoch, providers, models, spaceId = null, spaces = null, api = globalConfig, store = tierStore }: {
  epoch: string; providers: readonly ModelCatalogProvider[]; models: ReadonlyMap<string, readonly ModelCatalogModel[]>;
  /** The space whose own tiers are edited, in its file; null for the global tiers of the settings. */
  spaceId?: string | null;
  /** The spaces of the providers; null when the host keeps no spaces. */
  spaces?: TierProviderSpaces | null;
  api?: Save; store?: TierStore;
}) {
  const { t } = useShellLanguage();
  const spacesOf = (key: string) => spaces?.of(key) ?? [];
  const offered = (key: string) => !spaceId || inSpace(spacesOf(key), spaceId);
  // What a row and the picker say of a provider that is not in every space.
  const providerNote = (key: string) => {
    const listed = spacesOf(key);
    if (listed.length === 0) return null;
    if (spaceId) return inSpace(listed, spaceId) ? null : t("Not in this space");
    return t("Only in {spaces}", { spaces: listed.map(id => spaces!.name(id)).join(", ") });
  };
  const scope = spaceId ? { spaceId } : null;
  const reading = useTierReading(epoch, scope, store);
  const read = reading.tiers;
  // What a change shows until the host answers it, for the tiers it was made on: the component may show other tiers (of
  // another space) by the time the answer comes.
  const place = `${epoch}|${spaceId ?? ""}`;
  const shownPlace = useRef(place);
  shownPlace.current = place;
  const [shown, setShown] = useState<Readonly<{ place: string; state: TierState }> | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [over, setOver] = useState<string | null>(null);
  // The tier being added (null) or described (its entry), and the tier of the user's own whose removal is asked.
  const [defining, setDefining] = useState<Readonly<{ entry: TierEntry | null }> | null>(null);
  const [removing, setRemoving] = useState<TierEntry | null>(null);
  // The last change asked of each tiers shown here, and whether it is answered: until then, what it shows stays.
  const asked = useRef(new Map<string, Readonly<{ ticket: number; answered: boolean }>>());
  const drag = useRef<Drag | null>(null);
  const section = useRef<HTMLElement>(null);
  // The row whose model was changed: it is drawn anew under its new model, and its button gets the focus back.
  const refocus = useRef<string | null>(null);
  // A reading shows as it comes, except while a change waits for its answer: showing the reading then would offer the
  // tiers without that change, and the next one would save them so.
  useEffect(() => { if (asked.current.get(place)?.answered !== false) setShown(null); }, [read]);
  useEffect(() => { setNotice(null); setDefining(null); setRemoving(null); }, [place]);
  const state = (shown?.place === place ? shown.state : null) ?? read ?? emptyTiers;
  useEffect(() => {
    const place = refocus.current;
    refocus.current = null;
    if (place) section.current?.querySelector<HTMLElement>(`[data-tier-model="${place}"]`)?.focus();
  }, [state]);

  async function save(next: TierState | null) {
    if (!next) return;
    // The store keeps the answers of these tiers in the order their saves were asked, whoever asked them.
    const ticket = store.begin(epoch, scope);
    asked.current.set(place, { ticket, answered: false });
    setShown({ place, state: next }); setNotice(null);
    let saved: TierState | null = null, problem: string | null = null;
    try {
      const reply = await api.saveModelTiers({ expectedEpoch: epoch, tiers: tierLists(next), fallback: next.fallback, spaceId, useGlobal: false },
        { timeoutMilliseconds: 30_000 });
      saved = reply.status === "ok" ? readTierState(reply) : null;
      if (!saved) problem = reply.message ?? t("The model tiers were not saved ({status}).", { status: reply.status });
    } catch {
      problem = t("The model tiers were not saved ({status}).", { status: "no_answer" });
    }
    if (saved) store.set(epoch, saved, scope, ticket);
    // A later change of these tiers is still asked: what it shows stays until it is answered.
    if (asked.current.get(place)?.ticket !== ticket) return;
    asked.current.set(place, { ticket, answered: true });
    // The answer may come once other tiers are shown: it is kept for the tiers it is of, and shown nowhere.
    if (shownPlace.current !== place) return;
    // A change that was not saved shows the tiers as the host last gave them, which a reading may have renewed meanwhile.
    setShown(saved ? { place, state: saved } : null);
    if (problem) setNotice(problem);
  }

  const providerOf = (key: string) => providers.find(provider => provider.id.toLowerCase() === key.toLowerCase());
  const modelOf = (target: TierTarget) => models.get(providerOf(target.providerKey)?.id ?? target.providerKey)?.find(model => model.id.toLowerCase() === target.modelId.toLowerCase());
  const key = (place: Drag) => `${place.tier}:${place.index}`;
  const dropZone = (place: Drag) => ({
    "data-over": over === key(place) ? "true" : undefined,
    onDragOver: (event: DragEvent) => {
      if (!drag.current || !event.dataTransfer.types.includes(dragType)) return;
      event.preventDefault(); event.stopPropagation();
      event.dataTransfer.dropEffect = "move";
      if (over !== key(place)) setOver(key(place));
    },
    onDragLeave: (event: DragEvent) => {
      if (event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget)) return;
      setOver(current => current === key(place) ? null : current);
    },
    onDrop: (event: DragEvent) => {
      const from = drag.current;
      setOver(null); drag.current = null;
      if (!from) return;
      event.preventDefault(); event.stopPropagation();
      const moved = moveTierTarget(state, from, place);
      if (moved) void save(moved);
      else if (from.tier !== place.tier) setNotice(t("The tier has this model already."));
    },
  });
  // Alt+Arrow on the handle moves the row up or down its tier, and into the tier before or after it with Left and Right.
  function moveWithKeys(event: KeyboardEvent, tier: TierName, index: number) {
    if (!event.altKey || event.ctrlKey || event.metaKey) return;
    const column = state.tiers.findIndex(entry => entry.tier === tier);
    const beside = (at: number) => state.tiers[at] ? { tier: state.tiers[at].tier, index: state.tiers[at].targets.length } : null;
    const to = event.key === "ArrowUp" ? { tier, index: index - 1 } : event.key === "ArrowDown" ? { tier, index: index + 2 }
      : event.key === "ArrowLeft" && column > 0 ? beside(column - 1)
      : event.key === "ArrowRight" ? beside(column + 1) : null;
    if (!to) return;
    event.preventDefault();
    if (to.index < 0) return;
    const moved = moveTierTarget(state, { tier, index }, to);
    if (moved) void save(moved);
  }

  if (!read) return <TiersNotRead reading={reading} />;
  if (spaceId && read.source === "global" && read.problem !== null) return <TiersProblem tiers={read} here={false} />;
  const firstCustom = state.tiers.findIndex(entry => !entry.builtIn);
  const customCount = firstCustom < 0 ? 0 : state.tiers.length - firstCustom;
  return <section ref={section} className="model-tier-settings" data-space={spaceId ? "true" : undefined}
    {...(spaceId ? { "aria-label": t("Model tiers") } : { "aria-labelledby": "model-tiers-title" })}>
    {/* The tiers of a space are shown under its own heading, with its own fallback. */}
    <header className="model-tier-header" data-setting={spaceId ? undefined : "models.tiers"}>
      {!spaceId && <div>
        <h2 id="model-tiers-title">{t("Model tiers")}</h2>
        <p className="settings-field-help">{t("The models you prefer for complex, standard and quick work, in order.")}</p>
      </div>}
      <div className="model-tier-fallback" data-setting={spaceId ? undefined : "models.fallback.enabled models.fallback.on_quota models.fallback.on_unavailable models.fallback.resume models.fallback.max_resumes"}>
        <Switch className="settings-checkbox" checked={state.fallback.enabled} label={t("Fall back to the next model of the tier when a provider fails")}
          onChange={event => void save({ ...state, fallback: { ...state.fallback, enabled: event.currentTarget.checked } })} />
        {state.fallback.enabled && <span className="model-tier-triggers">
          <Checkbox inline checked={state.fallback.onQuota} label={t("Quota reached")}
            onChange={event => void save({ ...state, fallback: { ...state.fallback, onQuota: event.currentTarget.checked } })} />
          <Checkbox inline checked={state.fallback.onUnavailable} label={t("Provider unavailable")}
            onChange={event => void save({ ...state, fallback: { ...state.fallback, onUnavailable: event.currentTarget.checked } })} />
        </span>}
        {/* A session that stopped on a limit, with no model of its tier to take over, can wait for the reset. */}
        {state.fallback.enabled && state.fallback.onQuota && <span className="model-tier-resume">
          <Switch className="settings-checkbox" checked={state.fallback.resume} label={t("Resume when the limit resets")}
            onChange={event => void save({ ...state, fallback: { ...state.fallback, resume: event.currentTarget.checked } })} />
          {state.fallback.resume && <MaxResumes value={state.fallback.maxResumes}
            onChange={maxResumes => void save({ ...state, fallback: { ...state.fallback, maxResumes } })} />}
        </span>}
      </div>
    </header>
    <TiersProblem tiers={state} here />
    {notice && <p role="alert" className="error-text">{notice}</p>}
    <div className="model-tier-columns">
      {state.tiers.map((entry, column) => {
        const { tier, targets, choice } = entry;
        const label = tierLabel(entry, t);
        const first = column === firstCustom, last = column === state.tiers.length - 1;
        return <section key={tier} className="model-tier" aria-label={label} data-custom={entry.builtIn ? undefined : "true"} {...dropZone({ tier, index: targets.length })}>
          <h3><span title={entry.builtIn ? undefined : [tier, entry.description].filter(Boolean).join("\n")}>{label}</span>
            {targets.length > 0 && <span className="model-tier-gives" title={choice ? `${choice.providerName} · ${choice.modelName}` : undefined}>
              {choice ? t("Gives {model}", { model: `${choice.modelName}${choice.reasoning ? ` · ${choice.reasoning}` : ""}` }) : t("No model ready")}</span>}
            {/* A tier of the user's own: described, moved among the others of the user's, removed. */}
            {!entry.builtIn && <span className="model-tier-actions">
              <Button variant="minimal" size="small" icon={<AppIcon name="edit" size={13} />} aria-label={t("Edit {tier}", { tier: label })} title={t("Edit {tier}", { tier: label })}
                onClick={() => setDefining({ entry })} />
              <Button variant="minimal" size="small" icon={<AppIcon name="chevronLeft" size={13} />} disabled={first}
                aria-label={t("Move {tier} earlier", { tier: label })} title={t("Move {tier} earlier", { tier: label })} onClick={() => void save(moveCustomTier(state, tier, -1))} />
              <Button variant="minimal" size="small" icon={<AppIcon name="chevronRight" size={13} />} disabled={last}
                aria-label={t("Move {tier} later", { tier: label })} title={t("Move {tier} later", { tier: label })} onClick={() => void save(moveCustomTier(state, tier, 1))} />
              <Button variant="minimal" size="small" icon={<AppIcon name="close" size={13} />} aria-label={t("Remove the tier {tier}", { tier: label })} title={t("Remove the tier {tier}", { tier: label })}
                onClick={() => { if (targets.length > 0) setRemoving(entry); else void save(removeCustomTier(state, tier)); }} />
            </span>}
          </h3>
          {entry.description && <p className="model-tier-description">{entry.description}</p>}
          <ol className="model-tier-targets">
            {targets.map((target, index) => {
              const provider = providerOf(target.providerKey);
              const model = modelOf(target);
              const name = model?.name ?? target.modelId;
              const efforts = model?.efforts ?? [];
              const note = providerNote(target.providerKey);
              return <li key={`${target.providerKey}:${target.modelId}`} className="model-tier-target" draggable
                onDragStart={event => { drag.current = { tier, index }; event.dataTransfer.setData(dragType, `${tier}:${index}`); event.dataTransfer.effectAllowed = "move"; }}
                onDragEnd={() => { drag.current = null; setOver(null); }} {...dropZone({ tier, index })}>
                <span className="model-tier-grip" role="button" tabIndex={0} aria-label={t("Move {name}", { name })} title={t("Move {name}", { name })}
                  onKeyDown={event => moveWithKeys(event, tier, index)}><AppIcon name="grip" size={13} /></span>
                <ProviderIcon providerKey={provider?.id ?? target.providerKey} known={provider ? { type: provider.type, name: provider.name } : undefined} size={14} />
                {/* The model of the row is changed in its place, with the picker of "Add a model". */}
                <TierModelPicker providers={providers} models={models} offered={offered} note={providerNote} taken={targets} current={target} className="model-tier-model-target"
                  onChoose={(chosen, choice) => {
                    if (sameTarget(target, chosen.id, choice.id)) return;
                    const next = replaceTierTarget(state, tier, index, { providerKey: chosen.id, modelId: choice.id }, choice);
                    if (!next) { setNotice(t("The tier has this model already.")); return; }
                    refocus.current = key({ tier, index });
                    void save(next);
                  }}>
                  <button type="button" className="model-tier-model" data-tier-model={key({ tier, index })}
                    aria-label={t("Change the model of {name}", { name })} title={`${t("Change the model of {name}", { name })}\n${target.providerKey}:${target.modelId}`}>
                    <span className="model-tier-model-text">
                      <strong>{name}</strong>
                      <span className="model-tier-provider" data-missing={provider ? undefined : "true"} data-outside={provider && spaceId && note ? "true" : undefined}
                        title={provider ? note ?? undefined : t("Not a configured provider")}>{provider?.name ?? target.providerKey}{note && provider ? ` · ${note}` : ""}</span>
                    </span>
                    <AppIcon name="chevronDown" size={12} className="model-tier-model-chevron" />
                  </button>
                </TierModelPicker>
                <EffortChips efforts={target.reasoning} offered={efforts}
                  onChange={reasoning => void save(setTierReasoning(state, tier, index, reasoning))} />
                <Button variant="minimal" size="small" className="model-tier-remove" icon={<AppIcon name="close" size={13} />}
                  aria-label={t("Remove {name} from {tier}", { name, tier: label })} title={t("Remove {name} from {tier}", { name, tier: label })}
                  onClick={() => void save(removeTierTarget(state, tier, index))} />
              </li>;
            })}
            {targets.length === 0 && <li className="model-tier-empty">{t("No model yet.")}</li>}
          </ol>
          <TierModelPicker providers={providers} models={models} offered={offered} note={providerNote} taken={targets}
            onChoose={(provider, model) => {
              const next = addTierTarget(state, tier, { providerKey: provider.id, modelId: model.id, reasoning: startingEfforts(model) });
              if (next) void save(next); else setNotice(t("The tier has this model already."));
            }}>
            <Button variant="minimal" size="small" className="model-tier-add-button" icon={<AppIcon name="plus" size={14} />}
              aria-label={t("Add a model to {tier}", { tier: label })}>{t("Add a model")}</Button>
          </TierModelPicker>
        </section>;
      })}
    </div>
    <Button variant="minimal" size="small" className="model-tier-add-tier" icon={<AppIcon name="plus" size={14} />}
      disabled={customCount >= maximumCustomTiers}
      title={customCount >= maximumCustomTiers ? t("At most {count} tiers of your own.", { count: String(maximumCustomTiers) }) : undefined}
      onClick={() => setDefining({ entry: null })}>{t("Add a tier")}</Button>
    {defining && <TierDefinitionDialog state={state} entry={defining.entry} onClose={() => setDefining(null)}
      onSave={next => { setDefining(null); void save(next); }} />}
    <Alert isOpen={!!removing} intent="danger" icon={null} cancelButtonText={t("Cancel")} confirmButtonText={t("Remove")}
      canEscapeKeyCancel canOutsideClickCancel onCancel={() => setRemoving(null)}
      onConfirm={() => { const asked = removing; setRemoving(null); if (asked) void save(removeCustomTier(state, asked.tier)); }}>
      <p>{removing && t("Remove the tier “{tier}” with its models? Sessions on it keep their model, without a tier.", { tier: tierLabel(removing, t) })}</p>
    </Alert>
  </section>;
}

/**
 * Adds a tier of the user's own (`entry` null): its name, fixed once it is created, what the user calls it and when agents
 * take it. With an entry, changes what the user calls it and its description.
 */
function TierDefinitionDialog({ state, entry, onClose, onSave }: { state: TierState; entry: TierEntry | null; onClose: () => void; onSave: (next: TierState) => void }) {
  const { t } = useShellLanguage();
  const [name, setName] = useState(entry?.tier ?? "");
  const [label, setLabel] = useState(entry?.label ?? "");
  const [description, setDescription] = useState(entry?.description ?? "");
  const problem = entry ? null : tierNameProblem(state, name);
  const nameHelp = !name || !problem ? t("Lower case letters, digits and hyphens, such as review. It cannot be changed later.")
    : problem === "builtIn" ? t("'{name}' is a tier of CodeAlta. Choose another name.", { name })
    : problem === "reserved" ? t("'{name}' is reserved. Choose another name.", { name })
    : problem === "taken" ? t("The tier '{name}' exists already.", { name })
    : t("Lower case letters, digits and hyphens, such as review. It cannot be changed later.");
  const describedWrong = !tierDescriptionWritten(description.trim());
  const next = describedWrong ? null : entry ? editCustomTier(state, entry.tier, { label, description }) : addCustomTier(state, { name, label, description });
  const submit = () => { if (next) onSave(next); };
  return <Dialog isOpen className="model-tier-dialog" title={entry ? t("Edit {tier}", { tier: tierLabel(entry, t) }) : t("Add a tier")} onClose={onClose}>
    <DialogBody>
      <FormGroup label={t("Name")} labelFor="model-tier-name" helperText={entry ? t("The name stays as it was created: sessions, skills and automations keep it.") : nameHelp}
        intent={name && problem ? "danger" : "none"}>
        <InputGroup id="model-tier-name" autoFocus={!entry} disabled={!!entry} value={name} maxLength={maximumTierNameLength + 1} intent={name && problem ? "danger" : "none"}
          onChange={event => setName(event.target.value)} onKeyDown={event => { if (event.key === "Enter") submit(); }} />
      </FormGroup>
      <FormGroup label={t("Display name")} labelFor="model-tier-label" helperText={t("Optional. Shown in the Agent chip and in Settings; the name when it is empty.")}>
        <InputGroup id="model-tier-label" autoFocus={!!entry} value={label} maxLength={maximumTierLabelLength}
          onChange={event => setLabel(event.target.value)} onKeyDown={event => { if (event.key === "Enter") submit(); }} />
      </FormGroup>
      <FormGroup label={t("Description")} labelFor="model-tier-description" intent={describedWrong ? "danger" : "none"}
        helperText={t("When agents should take this tier, on one line of {count} characters at most.", { count: String(maximumTierDescriptionLength) })}>
        <InputGroup id="model-tier-description" value={description} maxLength={maximumTierDescriptionLength} intent={describedWrong ? "danger" : "none"}
          onChange={event => setDescription(event.target.value)} onKeyDown={event => { if (event.key === "Enter") submit(); }} />
      </FormGroup>
    </DialogBody>
    <DialogFooter actions={<>
      <Button onClick={onClose}>{t("Cancel")}</Button>
      <Button intent="primary" disabled={!next} onClick={submit}>{entry ? t("Save") : t("Add tier")}</Button>
    </>} />
  </Dialog>;
}

// The reasoning efforts of a target in order: a chip each, removed with its cross, moved by drag or Alt+Left/Right,
// and the efforts its model offers to add after them.
function EffortChips({ efforts, offered, onChange }: { efforts: readonly string[]; offered: readonly string[]; onChange: (efforts: readonly string[]) => void }) {
  const { t } = useShellLanguage();
  const dragged = useRef<number | null>(null);
  const addable = offered.filter(effort => !efforts.includes(effort));
  return <span className="model-tier-efforts">
    {efforts.map((effort, index) => <Tag key={effort} minimal round className="model-tier-effort" tabIndex={0} draggable
      onDragStart={event => { event.stopPropagation(); dragged.current = index; event.dataTransfer.setData("text/plain", effort); }}
      onDragOver={event => { if (dragged.current !== null) { event.preventDefault(); event.stopPropagation(); } }}
      onDrop={event => {
        const from = dragged.current; dragged.current = null;
        if (from === null) return;
        event.preventDefault(); event.stopPropagation();
        onChange(moveEffort(efforts, from, from < index ? index + 1 : index));
      }}
      onKeyDown={event => {
        if (!event.altKey || (event.key !== "ArrowLeft" && event.key !== "ArrowRight")) return;
        event.preventDefault();
        const to = event.key === "ArrowLeft" ? index - 1 : index + 2;
        if (to >= 0 && to <= efforts.length) onChange(moveEffort(efforts, index, to));
      }}
      onRemove={() => onChange(efforts.filter(value => value !== effort))}
      htmlTitle={t("Remove {effort}", { effort })}>{effort}</Tag>)}
    {addable.length > 0 && <PopoverNext placement="bottom-start" content={<Menu aria-label={t("Add an effort")}>
      {addable.map(effort => <MenuItem key={effort} text={effort} onClick={() => onChange([...efforts, effort])} />)}
    </Menu>}>
      <Button variant="minimal" size="small" className="model-tier-add-effort" icon={<AppIcon name="plus" size={12} />}
        aria-label={t("Add an effort")} title={t("Add an effort")} />
    </PopoverNext>}
  </span>;
}

const sameTarget = (target: TierTarget, provider: string, model: string) =>
  target.providerKey.toLowerCase() === provider.toLowerCase() && target.modelId.toLowerCase() === model.toLowerCase();

/**
 * The models of the enabled providers it offers, by provider, with a search, opened by the button it is given; a model
 * the tier has is not offered again, except the current one of the row it changes. Adaptive chooses its models with it.
 */
export function TierModelPicker({ providers, models, offered, note, taken, current, className, onChoose, children }: {
  providers: readonly ModelCatalogProvider[]; models: ReadonlyMap<string, readonly ModelCatalogModel[]>;
  offered: (providerKey: string) => boolean; note: (providerKey: string) => string | null; taken: readonly TierTarget[];
  current?: TierTarget; className?: string; onChoose: (provider: ModelCatalogProvider, model: ModelCatalogModel) => void; children: ReactElement;
}) {
  const { t } = useShellLanguage();
  const [open, setOpen] = useState(false), [query, setQuery] = useState("");
  const anchor = useRef<HTMLSpanElement>(null), picker = useRef<HTMLDivElement>(null), refocus = useRef(false);
  const listed = providers.filter(provider => provider.enabled && offered(provider.id)).map(provider => ({ provider, models: matchingModels(models.get(provider.id) ?? [], query) }))
    .filter(group => group.models.length > 0);
  const has = (provider: string, model: string) => taken.some(target => target !== current && sameTarget(target, provider, model));
  const isCurrent = (provider: string, model: string) => current !== undefined && sameTarget(current, provider, model);
  // Closed from inside (Escape, a model chosen), the picker gives the focus back to its button once it is gone, unless
  // the focus went elsewhere. The popover's own return is off: it notes the focus after moving it into the search.
  function close() {
    refocus.current = picker.current?.contains(document.activeElement) === true;
    setOpen(false);
  }
  function closed() {
    const button = refocus.current ? anchor.current?.querySelector<HTMLElement>("button") : null;
    refocus.current = false;
    const focus = document.activeElement;
    if (button && (!focus || focus === document.body || picker.current?.contains(focus))) button.focus();
  }
  return <span ref={anchor} className={className}><PopoverNext placement="bottom-start" isOpen={open} shouldReturnFocusOnClose={false} onClosed={closed}
    onInteraction={next => { if (!next) close(); else { setOpen(true); setQuery(""); } }}
    content={<div ref={picker} className="model-tier-add">
      <InputGroup type="search" autoFocus size="small" aria-label={t("Search models")} placeholder={t("Search models")} value={query}
        leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />} onChange={event => setQuery(event.target.value)} />
      <Menu aria-label={t("Models")}>
        {listed.map(group => [
          <MenuDivider key={`${group.provider.id}-title`} title={<span className="with-logo"><ProviderIcon providerKey={group.provider.id} known={{ type: group.provider.type, name: group.provider.name }} size={13} />{group.provider.name}
            {note(group.provider.id) && <span className="model-tier-provider-note">{note(group.provider.id)}</span>}</span>} />,
          ...group.models.map(model => <MenuItem key={`${group.provider.id}:${model.id}`} text={model.name} label={model.name !== model.id ? model.id : undefined}
            disabled={has(group.provider.id, model.id)} active={isCurrent(group.provider.id, model.id)}
            onClick={() => { close(); onChoose(group.provider, model); }} />),
        ])}
      </Menu>
      {listed.length === 0 && <p role="status">{t("No models match this search.")}</p>}
    </div>}>
    {children}
  </PopoverNext></span>;
}

// How many times in a row a session resumes by itself: saved once the number is a whole number from 1 to 50.
function MaxResumes({ value, onChange }: { value: number; onChange: (value: number) => void }) {
  const { t } = useShellLanguage();
  const [draft, setDraft] = useState(String(value));
  useEffect(() => { setDraft(String(value)); }, [value]);
  const commit = (text: string) => {
    const count = Number(text.trim());
    if (Number.isInteger(count) && count >= 1 && count <= maximumMaxResumes) { if (count !== value) onChange(count); }
    else setDraft(String(value));
  };
  return <label className="model-tier-max-resumes">
    <span>{t("At most")}</span>
    <NumericInput aria-label={t("Automatic resumes in a row")} value={draft} min={1} max={maximumMaxResumes} stepSize={1} minorStepSize={null}
      majorStepSize={5} clampValueOnBlur={false} buttonPosition="right" size="small"
      onValueChange={(_value, text) => setDraft(text)} onButtonClick={(_value, text) => commit(text)} onBlur={event => commit(event.currentTarget.value)}
      onKeyUp={event => { if (event.key === "Enter") commit(event.currentTarget.value); }} />
    <span>{t("times in a row")}</span>
  </label>;
}
