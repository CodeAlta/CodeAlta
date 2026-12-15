import { Button, Callout } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { maxExternalPromptLength, showsCharacterCount, type ExternalPromptNotice } from "./deepLinks";

/**
 * Visible warning shown above/inside the composer whenever its text was prefilled by an external `codealta://` link.
 * Stays visible until the user sends, clears, or dismisses it; never sends automatically.
 */
export function ExternalLinkPromptBanner({ notice, currentLength, onClear, onDismiss }: {
  notice: ExternalPromptNotice;
  /** Current length of the draft text in the composer. */
  currentLength: number;
  /** Clears the composer text and dismisses this banner. */
  onClear: () => void;
  /** Dismisses this banner while keeping the prompt text for editing or sending. */
  onDismiss: () => void;
}) {
  const { t } = useShellLanguage();
  const displayLength = currentLength > 0 ? currentLength : notice.length;
  const showCount = showsCharacterCount({ ...notice, length: displayLength });
  return <Callout compact intent="warning" role="status" className="external-link-prompt-notice" data-external-link-prompt="true"
    icon={<AppIcon name="openExternal" size={14} />}>
    <div className="external-link-prompt-body">
      <div className="external-link-prompt-text">
        <strong>{t("Prompt from an external link")}</strong>
        <span>{t("Review before sending. Nothing is sent until you press Enter.")}</span>
        {showCount && <span className="external-link-prompt-meta">
          {notice.truncated && notice.originalLength > maxExternalPromptLength
            ? t("{count} characters (truncated from {original}).", { count: displayLength, original: notice.originalLength })
            : t("{count} characters.", { count: displayLength })}
        </span>}
      </div>
      <div className="external-link-prompt-actions">
        <Button size="small" variant="minimal" text={t("Clear")} onClick={onClear} />
        <Button size="small" variant="minimal" icon={<AppIcon name="close" size={14} />} aria-label={t("Dismiss")} title={t("Dismiss")} onClick={onDismiss} />
      </div>
    </div>
  </Callout>;
}
