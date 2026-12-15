import { Button, Callout, Dialog, DialogBody, DialogFooter } from "@blueprintjs/core";
import type { DesktopShellDeepLinkConfirm } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { maxExternalPromptLength } from "./deepLinks";

/**
 * Explicit confirmation dialog before adding an unknown folder requested by an external `codealta://` link.
 * Shows the exact resolved folder path and any prefilled prompt preview; never sends automatically.
 */
export function DeepLinkFolderDialog({ request, busy, error, onApprove, onCancel, usePortal = true }: {
  request: DesktopShellDeepLinkConfirm | null;
  busy: boolean;
  error: string | null;
  onApprove: () => void;
  onCancel: () => void;
  usePortal?: boolean;
}) {
  const { t } = useShellLanguage();
  return <Dialog key={request?.requestId} isOpen={request !== null} usePortal={usePortal} title={t("Open folder from external link?")}
    icon={<AppIcon name="open" size={16} />}
    canOutsideClickClose={!busy} canEscapeKeyClose={!busy}
    onClose={() => { if (!busy) onCancel(); }}
    className="deep-link-folder-dialog">
    {request && <>
      <DialogBody>
        <Callout compact intent="warning" className="deep-link-folder-callout">
          {t("An external codealta:// link wants to add a folder that is not yet a project in CodeAlta.")}
        </Callout>
        <div className="deep-link-folder-field">
          <div className="deep-link-folder-label">{t("Folder")}</div>
          <code className="deep-link-folder-path" data-deep-link-folder={request.folder}>{request.folder}</code>
        </div>
        {request.spaceName && <div className="deep-link-folder-field">
          <div className="deep-link-folder-label">{t("Space")}</div>
          <span className="deep-link-folder-space">{request.spaceName}</span>
        </div>}
        {request.prompt && <div className="deep-link-folder-field">
          <div className="deep-link-folder-label">
            {t("Prefilled prompt")}
            {" · "}
            {request.promptTruncated && (request.originalPromptLength ?? 0) > maxExternalPromptLength
              ? t("{count} characters (truncated from {original}).", { count: request.prompt.length, original: request.originalPromptLength ?? request.prompt.length })
              : t("{count} characters.", { count: request.prompt.length })}
          </div>
          <pre className="deep-link-folder-prompt">{request.prompt}</pre>
          <p className="muted-text deep-link-folder-hint">{t("The prompt will be prefilled in the composer and will not be sent automatically.")}</p>
        </div>}
        {error && <Callout compact intent="danger" role="alert">{error}</Callout>}
      </DialogBody>
      <DialogFooter actions={<>
        <Button disabled={busy} text={t("Cancel")} onClick={onCancel} />
        <Button intent="primary" loading={busy} text={t("Add project and open")} onClick={event => { if (event.detail <= 1) onApprove(); }} />
      </>} />
    </>}
  </Dialog>;
}
