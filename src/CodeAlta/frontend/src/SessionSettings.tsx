import { Card, HTMLSelect, Switch } from "@blueprintjs/core";
import { globalConfig } from "#neoastra";
import { AttributionFields, type AttributionChange } from "./AttributionFields";
import { SettingsField as Field } from "./SettingsField";
import { SettingsFileLocations } from "./SettingsFileLocation";
import { useSettingsFiles, type SettingsFilesApi } from "./settingsFiles";
import { SettingsPage, SettingsUnavailable, useSettingsEditor } from "./SettingsPage";
import { sessionTitleChoice, sessionTitleModes } from "./sessionTitles";
import { useShellLanguage } from "./shellLanguage";

/**
 * Settings page for the sessions: how a session nobody named is titled, whether the model suggests the next prompt,
 * whether the Explorer lists the Claude Code conversations started elsewhere (where a provider shares them),
 * whether the user reviews the changes of the sessions before an agent commits them, whether agents name CodeAlta as
 * a co-author of their commits and say that what they write elsewhere comes from CodeAlta (with the texts the user
 * writes for both), and whether the sessions share a single tab. The title, the suggestion, the review and the
 * attribution choices are saved at once, in the configuration file of the user; a session takes them with its next
 * prompt (the review at once for its commits), unless it has a choice of its own. The single tab is a preference of
 * the window, which keeps it.
 */
export function SessionSettings({ epoch, api = globalConfig, onOpenFile, filesApi, tabs, onClaudeCodeConversationsSaved }: {
  epoch: string | null;
  api?: Pick<typeof globalConfig, "sessionTitles" | "saveSessionTitles" | "reviewSettings" | "saveReviewSettings" | "attributionSettings" | "saveAttributionSettings"
    | "promptSuggestionSettings" | "savePromptSuggestionSettings">
    & Partial<Pick<typeof globalConfig, "claudeCodeConversationSettings" | "saveClaudeCodeConversationSettings">>;
  /** Called once the choice to list the Claude Code conversations was saved: the Explorer reads them again, or hides them. */
  onClaudeCodeConversationsSaved?: () => void;
  /** Session tab preferences of the window; absent where the window has no tabs to set. */
  tabs?: { single: boolean; setSingle: (value: boolean) => void; keepHidden: boolean; setKeepHidden: (value: boolean) => void };
  /** Called once the code editor was asked to show the configuration file: the window leaves Settings. */
  onOpenFile?: () => void;
  /** Says where the configuration file is and opens it; the host by default. */
  filesApi?: SettingsFilesApi;
}) {
  const { t } = useShellLanguage();
  const { listing, loading, busy, notice, setNotice, reload, mutate } = useSettingsEditor(async options => {
    // The choices are in the configuration file of the user; the suggestion, the review and the attribution ones are
    // null where the host has none.
    const [titles, suggestions, review, attribution, claudeCode] = await Promise.all([api.sessionTitles({ expectedEpoch: epoch }, options),
      api.promptSuggestionSettings({ expectedEpoch: epoch }, options).catch(() => null),
      api.reviewSettings({ expectedEpoch: epoch }, options).catch(() => null),
      api.attributionSettings({ expectedEpoch: epoch }, options).catch(() => null),
      // Null, and no card, where no provider shares its conversations (no_provider): the choice would change nothing.
      api.claudeCodeConversationSettings?.({ expectedEpoch: epoch }, options).catch(() => null) ?? null]);
    return { ...titles, promptSuggestions: suggestions?.status === "ok" ? suggestions.enabled : null,
      claudeCodeConversations: claudeCode?.status === "ok" ? claudeCode.enabled : null,
      beforeCommit: review?.status === "ok" ? review.beforeCommit : null, attribution: attribution?.status === "ok" ? attribution : null };
  }, `${epoch}`);
  // The choice is kept in the configuration file of the user: the page says where that file is.
  const files = useSettingsFiles({ page: "config", epoch, projectId: null, revision: listing, onOpened: onOpenFile, setNotice, api: filesApi });
  const choice = sessionTitleChoice(listing?.mode);
  // Saves one attribution choice; the others stay as the file has them.
  const saveAttribution = (change: AttributionChange) =>
    void mutate(() => api.saveAttributionSettings({ expectedEpoch: epoch, coAuthor: null, coAuthorTrailer: null, externalWriting: null, externalWritingInstruction: null, ...change },
      { timeoutMilliseconds: 30_000 }), "Saved.");
  const attribution = listing?.attribution ?? null;

  return <SettingsPage className="session-settings" label={t("Sessions")} group="Agent & models" title="Sessions"
    description="How CodeAlta titles your sessions, reviews their changes and shows them in tabs." notice={notice} loading={loading} busy={busy} onReload={reload}>
    {/* The tabs are the window's own: they are set also where the configuration file cannot be read. */}
    {!listing && (loading || !tabs) ? <SettingsUnavailable loading={loading} icon="chat" title="Session settings unavailable" /> : <>
      {listing && <SettingsFileLocations files={files} disabled={busy} />}
      <div className="settings-grid">{listing && <Card className="appearance-settings" aria-labelledby="settings-session-titles-title">
        <h2 id="settings-session-titles-title">{t("Session titles")}</h2>
        <Field setting="sessions.title" label={t("Title of a session you did not name")} htmlFor="settings-session-title-mode"
          notice={<p className="settings-field-help">{choice && <>{t(choice.help)} </>}{t("A title you give stays.")}</p>}>
          <HTMLSelect id="settings-session-title-mode" value={choice?.value ?? ""} disabled={busy}
            onChange={event => {
              const mode = event.target.value;
              void mutate(() => api.saveSessionTitles({ expectedEpoch: epoch, mode }, { timeoutMilliseconds: 30_000 }), "Saved.");
            }}>
            {!choice && <option value="" disabled>{listing.mode}</option>}
            {sessionTitleModes.map(mode => <option key={mode.value} value={mode.value}>{t(mode.label)}</option>)}
          </HTMLSelect>
        </Field>
      </Card>}
      {listing && listing.promptSuggestions !== null && <Card className="appearance-settings" aria-labelledby="settings-session-suggestions-title">
        <h2 id="settings-session-suggestions-title">{t("Prompt suggestions")}</h2>
        <Field setting="sessions.prompt_suggestions" label={t("Suggest the next prompt")} htmlFor="settings-prompt-suggestions"
          notice={<p className="settings-field-help">{t("After a turn, the model suggests what you may write next, in the empty prompt: Tab or → takes it.")}</p>}>
          <Switch id="settings-prompt-suggestions" className="settings-checkbox" checked={listing.promptSuggestions} disabled={busy}
            onChange={event => {
              const enabled = event.currentTarget.checked;
              void mutate(() => api.savePromptSuggestionSettings({ expectedEpoch: epoch, enabled }, { timeoutMilliseconds: 30_000 }), "Saved.");
            }} />
        </Field>
      </Card>}
      {listing && listing.beforeCommit !== null && <Card className="appearance-settings" aria-labelledby="settings-session-review-title">
        <h2 id="settings-session-review-title">{t("Reviews")}</h2>
        <Field setting="review.before_commit" label={t("Review changes before commit")} htmlFor="settings-review-before-commit"
          notice={<p className="settings-field-help">{t("An agent asks for your review of its changes and commits only what you approve. A session can turn this on or off for itself, in its composer.")}</p>}>
          <Switch id="settings-review-before-commit" className="settings-checkbox" checked={listing.beforeCommit} disabled={busy}
            onChange={event => {
              const beforeCommit = event.currentTarget.checked;
              void mutate(() => api.saveReviewSettings({ expectedEpoch: epoch, beforeCommit }, { timeoutMilliseconds: 30_000 }), "Saved.");
            }} />
        </Field>
      </Card>}
      {tabs && <Card className="appearance-settings" aria-labelledby="settings-session-tabs-title">
        <h2 id="settings-session-tabs-title">{t("Session tabs")}</h2>
        <Field setting="sessions.single_tab" label={t("Single tab for sessions")} htmlFor="settings-single-session-tab"
          notice={<p className="settings-field-help">{t("A session you open takes the place of the one shown.")}</p>}>
          <Switch id="settings-single-session-tab" className="settings-checkbox" checked={tabs.single} onChange={event => tabs.setSingle(event.currentTarget.checked)} />
        </Field>
        <Field setting="sessions.keep_hidden_tabs" label={t("Keep hidden session tabs mounted")} htmlFor="settings-keep-hidden-session-tabs"
          notice={<p className="settings-field-help">{t("Keep hidden session tabs in memory so switching back preserves expanded cards, loaded history, search and scroll state without reloading. Uses more memory with many long sessions.")}</p>}>
          <Switch id="settings-keep-hidden-session-tabs" className="settings-checkbox" checked={tabs.keepHidden} onChange={event => tabs.setKeepHidden(event.currentTarget.checked)} />
        </Field>
      </Card>}
      {listing && listing.claudeCodeConversations !== null && api.saveClaudeCodeConversationSettings
        && <Card className="appearance-settings" aria-labelledby="settings-session-claude-code-title">
        <h2 id="settings-session-claude-code-title">{t("Claude Code")}</h2>
        <Field setting="sessions.claude_code_conversations" label={t("Claude Code conversations from VS Code and the terminal")} htmlFor="settings-claude-code-conversations"
          notice={<p className="settings-field-help">{t("List the Claude Code conversations that no session continues, under the projects and in the search. Turn it off once you imported what you need.")}</p>}>
          <Switch id="settings-claude-code-conversations" className="settings-checkbox" checked={listing.claudeCodeConversations} disabled={busy}
            onChange={event => {
              const enabled = event.currentTarget.checked;
              const save = api.saveClaudeCodeConversationSettings!;
              void mutate(() => save({ expectedEpoch: epoch, enabled }, { timeoutMilliseconds: 30_000 }), "Saved.")
                .then(saved => { if (saved) onClaudeCodeConversationsSaved?.(); });
            }} />
        </Field>
      </Card>}
      {attribution && <AttributionFields attribution={attribution} busy={busy} saveAttribution={saveAttribution} />}
      </div>
    </>}
  </SettingsPage>;
}
