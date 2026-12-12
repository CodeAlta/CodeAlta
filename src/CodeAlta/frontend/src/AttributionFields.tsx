import { lazy, Suspense } from "react";
import { Button, Card, InputGroup, Switch } from "@blueprintjs/core";
import type { GlobalConfigAttributionSettingsResponse, GlobalConfigSaveAttributionSettingsRequest } from "#neoastra";
import { SettingsField as Field } from "./SettingsField";
import { useShellLanguage } from "./shellLanguage";
import { useAttributionDraft, type ConfirmTextRemoval } from "./attributionText";
import { AttributionWhy, useAttributionConfirmation } from "./AttributionWhy";

// The Markdown editor loads with the card that shows it: the rest of the page does not wait for Monaco.
const AttributionMarkdown = lazy(() => import("./AttributionMarkdown").then(module => ({ default: module.AttributionMarkdown })));

export type AttributionChange = Partial<Omit<GlobalConfigSaveAttributionSettingsRequest, "expectedEpoch">>;

/** The same controls and confirmations in Settings > Sessions and inside a space's Attribution card. */
export function AttributionFields({ attribution, busy, saveAttribution, space = false }: {
  attribution: GlobalConfigAttributionSettingsResponse;
  busy: boolean;
  saveAttribution: (change: AttributionChange) => void;
  space?: boolean;
}) {
  const { t } = useShellLanguage();
  // Turning off a line of CodeAlta, or saving a text that leaves it out, asks once first.
  const confirmation = useAttributionConfirmation();
  const confirmText: ConfirmTextRemoval = (proceed, keep) => confirmation.confirm("text", proceed, keep);

  const commits = <>
    <Field setting={space ? undefined : "commits.co_author"} label={t("Add CodeAlta as co-author")} htmlFor="settings-commit-co-author"
      notice={<p className="settings-field-help">{t("Agents end the message of each commit with a Co-authored-by line for CodeAlta, beside the lines their provider adds.")}</p>}>
      <Switch id="settings-commit-co-author" className="settings-checkbox" checked={attribution.coAuthor} disabled={busy}
        onChange={event => {
          const coAuthor = event.currentTarget.checked;
          if (coAuthor) saveAttribution({ coAuthor });
          else confirmation.confirm("co-author", () => saveAttribution({ coAuthor }));
        }} />
    </Field>
    <Field setting={space ? undefined : "commits.co_author_trailer"} label={t("Co-author line")} htmlFor="settings-commit-co-author-trailer"
      notice={<p className="settings-field-help">{t("The trailer agents add, such as Co-authored-by: Name <email>. Empty for the one of CodeAlta.")}</p>}>
      <AttributionText id="settings-commit-co-author-trailer" value={attribution.coAuthorTrailer} defaultValue={attribution.defaultCoAuthorTrailer}
        maxLength={200} disabled={busy || !attribution.coAuthor} onSave={coAuthorTrailer => saveAttribution({ coAuthorTrailer })} confirm={confirmText} />
    </Field>
  </>;
  const writing = <>
    <Field setting={space ? undefined : "external_writing.attribution"} label={t("Say that CodeAlta wrote it")} htmlFor="settings-external-writing-attribution"
      notice={<p className="settings-field-help">{t("When an agent writes a pull request comment, an issue, a chat message or an email for you, it ends the text with a line saying that it comes from CodeAlta.")}</p>}>
      <Switch id="settings-external-writing-attribution" className="settings-checkbox" checked={attribution.externalWriting} disabled={busy}
        onChange={event => {
          const externalWriting = event.currentTarget.checked;
          if (externalWriting) saveAttribution({ externalWriting });
          else confirmation.confirm("external-writing", () => saveAttribution({ externalWriting }));
        }} />
    </Field>
    {/* The instruction is Markdown, often long: its editor is as wide as the card, under its label and its help. */}
    <div className="settings-field attribution-instruction" data-setting={space ? undefined : "external_writing.instruction"}>
      <span className="settings-field-label">{t("Instruction to agents")}</span>
      <p className="settings-field-help">{t("What agents are told about that line, in Markdown. Its line breaks become spaces.")}</p>
      <Suspense fallback={<div className="settings-field-wide attribution-markdown"><div className="attribution-markdown-editor" /></div>}>
        <AttributionMarkdown label={t("Instruction to agents")} value={attribution.externalWritingInstruction} defaultValue={attribution.defaultExternalWritingInstruction}
          maxLength={1000} disabled={busy || !attribution.externalWriting} onSave={externalWritingInstruction => saveAttribution({ externalWritingInstruction })}
          confirm={confirmText} />
      </Suspense>
    </div>
  </>;
  return <>
    <AttributionWhy />
    {space ? <>{commits}{writing}</> : <>
      <Card className="appearance-settings" aria-labelledby="settings-session-commits-title">
        <h2 id="settings-session-commits-title">{t("Commits")}</h2>
        {commits}
      </Card>
      <Card className="appearance-settings" aria-labelledby="settings-session-external-writing-title">
        <h2 id="settings-session-external-writing-title">{t("Comments and messages")}</h2>
        {writing}
      </Card>
    </>}
    {confirmation.dialog}
  </>;
}

/**
 * A text of the user on one line that takes the place of the one of CodeAlta. The field starts with the text agents get,
 * the one of CodeAlta until the user writes another, so that a change is a tweak of it; the button at its end goes back
 * to the one of CodeAlta. It is saved on Enter or when the field loses the focus, if it changed; an empty field, or the
 * text of CodeAlta, saves no text of the user.
 */
export function AttributionText({ id, value, defaultValue, maxLength, disabled, onSave, confirm }: {
  id: string; value: string; defaultValue: string; maxLength: number; disabled: boolean; onSave: (text: string) => void;
  /** Asks before a text that no longer names CodeAlta is saved. */
  confirm?: ConfirmTextRemoval;
}) {
  const { t } = useShellLanguage();
  const text = useAttributionDraft(value, defaultValue, onSave, confirm);
  const restore = text.own || text.draft !== defaultValue
    ? <Button variant="minimal" icon="reset" aria-label={t("Use CodeAlta's text")} title={t("Use CodeAlta's text")} disabled={disabled}
      // The press comes before the blur of the field, which would save the draft first.
      onMouseDown={event => event.preventDefault()} onClick={text.restore} />
    : undefined;
  return <InputGroup id={id} value={text.draft} placeholder={defaultValue} maxLength={maxLength} disabled={disabled} fill rightElement={restore}
    onValueChange={text.setDraft} onBlur={text.save}
    // Enter saves on its release: pressed, it would open the confirmation, whose focused button the release then clicks.
    onKeyDown={event => { if (event.key === "Enter") event.preventDefault(); }}
    onKeyUp={event => { if (event.key === "Enter") text.save(); }} />;
}
