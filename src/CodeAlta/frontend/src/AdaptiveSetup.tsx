import { Alert } from "@blueprintjs/core";
import { modelsPageLink } from "./modelCatalog/modelsTabs";
import { settingsNavigation } from "./settingsNavigation";
import { useShellLanguage } from "./shellLanguage";
import { spacePageLink } from "./spaces/spaceSummary";

/**
 * Says that Adaptive is not set up when it is chosen in the model list, and offers its settings: a session is never put
 * on Adaptive before the user chose the models of its levels.
 */
export function AdaptiveSetupDialog({ isOpen, onClose, spaceId, openSettings = () => settingsNavigation.open(spaceId
  ? { page: spacePageLink(spaceId, "newSessions"), setting: "spaces.adaptive" } : modelsPageLink("adaptive")) }: {
  isOpen: boolean; spaceId?: string | null; onClose: () => void; openSettings?: () => void;
}) {
  const { t } = useShellLanguage();
  return <Alert isOpen={isOpen} className="adaptive-setup" intent="primary"
    confirmButtonText={t("Open Settings")} cancelButtonText={t("Cancel")} canEscapeKeyCancel canOutsideClickCancel
    onConfirm={() => { onClose(); openSettings(); }} onCancel={onClose}>
    <h3 className="adaptive-setup-title">{t("Adaptive is not set up")}</h3>
    <p>{spaceId ? t("Choose the models of Adaptive in the New sessions section of this space.") : t("With Adaptive, CodeAlta runs each turn on the model of a level and has models of another family review each change of code. Choose the models of its levels in Settings > Models.")}</p>
  </Alert>;
}
