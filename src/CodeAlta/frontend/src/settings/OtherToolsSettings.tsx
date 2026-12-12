import { useState } from "react";
import { SettingsPage } from "../SettingsPage";
import { useShellLanguage } from "../shellLanguage";
import { SettingsCards } from "./PluginSettingsForm";
import type { SettingEntry } from "./settingsCatalog";
import type { SettingValueSource } from "./settingValues";

export function OtherToolsSettings({ entries, source, revision }: {
  entries: readonly SettingEntry[]; source: SettingValueSource; revision: unknown;
}) {
  const { t } = useShellLanguage();
  const [reload, setReload] = useState(0);
  return <SettingsPage label={t("Other tools")} group="Agent & models" title="Other tools"
    description="Choose what CodeAlta reads from your home folder. Project files are not affected."
    notice={null} loading={false} busy={false} onReload={() => setReload(value => value + 1)}>
    <SettingsCards key={reload} entries={entries.filter(entry => entry.page === "otherTools")} source={source} revision={revision} />
  </SettingsPage>;
}
