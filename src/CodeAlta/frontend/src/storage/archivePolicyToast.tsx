import { showToast } from "../appToaster";
import type { MessageKey } from "../localization";
import { archivePoliciesSetting, archivePolicyChanges, archivePolicyText, undoArchivePolicyChange, type ArchivePoliciesApi } from "./archivePolicies";

/**
 * Tells of a change someone but the user made to the archive policies of the user's file (an agent, with
 * `alta session archive-policy`): a toast names the policy added or removed, or says that the policies changed when
 * several did, **Show** opens them in Settings, and **Undo** removes what was added and adds again what was removed,
 * except for a removed policy that was not applied. Says nothing when the two lists hold the same policies.
 */
export function announceArchivePolicyChange({ previous, value, who, labelNames, t, api, epoch, onShow, onUndone }: {
  /** The policies before and now, as the event of the settings carries them. */
  previous: unknown; value: unknown;
  /** The title of the session that made the change; null when it is not known. */
  who: string | null;
  labelNames: ReadonlyMap<string, string>;
  t: (key: MessageKey, parameters?: Readonly<Record<string, string | number>>) => string;
  api: ArchivePoliciesApi; epoch: string | null;
  onShow: () => void;
  /** After Undo took the change back: what lists the policies reads them again. */
  onUndone: () => void;
}): void {
  const changes = archivePolicyChanges(previous, value);
  const count = changes.added.length + changes.removed.length;
  if (count === 0) return;
  // One policy is named; several changes that followed each other before the window showed them are told as one.
  const added = changes.added.length > 0;
  const policy = count === 1 ? archivePolicyText(changes.added[0] ?? changes.removed[0], labelNames, t) : null;
  const message = policy === null ? (who ? t("{who} changed the archive policies", { who }) : t("The archive policies were changed"))
    : who ? t(added ? "{who} added the archive policy {policy}" : "{who} removed the archive policy {policy}", { who, policy })
    : t(added ? "The archive policy {policy} was added" : "The archive policy {policy} was removed", { policy });
  showToast({ intent: "primary", icon: "cog", timeout: 12_000,
    message: <span className="settings-change-toast">{message} <button type="button" className="settings-change-show" onClick={onShow}>{t("Show")}</button></span>,
    // A policy that was not applied cannot be added again as it was: its removal has no Undo.
    action: changes.removed.every(removed => removed.applied) ? { text: t("Undo"), onClick: () => {
      void (epoch ? undoArchivePolicyChange(api, epoch, changes) : Promise.resolve(false)).then(undone => {
        if (undone) onUndone();
        else showToast({ intent: "warning", icon: "warning-sign", timeout: 6000, message: t("The change could not be undone.") });
      });
    } } : undefined }, `setting-change-${archivePoliciesSetting}`);
}
