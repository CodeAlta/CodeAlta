import { useEffect, useMemo, useState } from "react";
import { settings, type SettingsToolFolder } from "#neoastra";
import { SettingsPage } from "../SettingsPage";
import { useShellLanguage } from "../shellLanguage";
import { SettingsCards } from "./PluginSettingsForm";
import { settingText, type SettingEntry } from "./settingsCatalog";
import type { SettingValueSource } from "./settingValues";

export function OtherToolsSettings({ entries, source, revision, epoch }: {
  entries: readonly SettingEntry[]; source: SettingValueSource; revision: unknown; epoch: string | null;
}) {
  const { t, locale } = useShellLanguage();
  const [reload, setReload] = useState(0);
  const [folders, setFolders] = useState<readonly SettingsToolFolder[]>([]);
  useEffect(() => {
    if (!epoch) return;
    let current = true;
    void settings.otherTools({ expectedEpoch: epoch }).then(reply => {
      if (current) setFolders(reply.folders);
    }, () => { if (current) setFolders([]); });
    return () => { current = false; };
  }, [epoch, reload, revision]);

  const version = useMemo(() => ({ reload, revision }), [reload, revision]);
  const values = useMemo<SettingValueSource>(() => ({
    get: source.get,
    async set(entry, value) {
      const result = await source.set(entry, value);
      if (result.status === "ok" && entry.id.endsWith(".folder")) setReload(count => count + 1);
      return result;
    },
  }), [source]);

  function folderInfo(entry: SettingEntry) {
    const tool = folders.find(item => item.id === entry.id.split(".")[1]);
    if (!tool) return null;
    if (!tool.folder) return <p>{t("Not available here")}</p>;
    const origin = tool.origin === "Setting" ? t("Custom setting") : tool.origin === "Variable" ? t("Environment variable") : t("Default");
    return <p className="settings-field-help" style={{ overflowWrap: "anywhere" }}>
      {origin}: <code>{tool.folder}</code>
      {tool.error ? <span className="error-text" role="alert"> · {settingText(locale, tool.error, true)}</span> : !tool.exists && <> · {t("Not found")}</>}
    </p>;
  }

  return <SettingsPage label={t("Other tools")} group="Agent & models" title="Other tools"
    description="Choose what CodeAlta reads from your home folder. Project files are not affected."
    notice={null} loading={false} busy={false} onReload={() => setReload(value => value + 1)}>
    <p>{t("Leave a folder blank to use CLAUDE_CONFIG_DIR or COPILOT_HOME, then the default. Restart CodeAlta after changing environment variables.")}</p>
    <SettingsCards entries={entries.filter(entry => entry.page === "otherTools")} source={values} revision={version} sectionInfo={folderInfo} />
  </SettingsPage>;
}
