import { Tag, type Intent } from "@blueprintjs/core";
import { formatLocale, type MessageKey } from "./localization";
import { useShellLanguage } from "./shellLanguage";

/**
 * What became of one instruction file when a system prompt was built: its path as the host shows it, what kind of
 * source it is, whether it was loaded, cut to its limit, left to the provider, skipped or blocked, why, and its size in the prompt.
 */
export type PromptReceipt = Readonly<{ path: string; kind: string; status: string; reason: string | null; bytes: number }>;

/** The most receipts a window shows; a prompt has a few dozen at most. */
export const maximumPromptReceipts = 200;

/** Reads the receipts of a prompt record as the host sends them; an entry that is not one is left out. */
export function readPromptReceipts(value: unknown): readonly PromptReceipt[] {
  if (!Array.isArray(value)) return [];
  const receipts: PromptReceipt[] = [];
  for (const entry of value) {
    if (receipts.length === maximumPromptReceipts) break;
    if (!entry || typeof entry !== "object") continue;
    const { displayPath, kind, status, reason, bytes } = entry as Record<string, unknown>;
    if (typeof displayPath !== "string" || !displayPath || typeof kind !== "string" || typeof status !== "string") continue;
    receipts.push({ path: displayPath, kind, status, reason: typeof reason === "string" && reason ? reason : null, bytes: typeof bytes === "number" && bytes > 0 ? bytes : 0 });
  }
  return receipts;
}

const statusLabels: Readonly<Record<string, MessageKey>> = Object.freeze({ loaded: "Loaded", imported: "Imported", delegated: "Left to the provider", skipped: "Skipped", blocked: "Blocked",
  truncated: "Truncated" });
const statusIntents: Readonly<Record<string, Intent>> = Object.freeze({ loaded: "success", imported: "success", delegated: "primary", skipped: "none", blocked: "danger", truncated: "warning" });
const kindLabels: Readonly<Record<string, MessageKey>> = Object.freeze({ shared: "Project instructions", local: "Personal instructions", user: "User instructions",
  rule: "Rule", scoped_rule: "Rule for some paths", import: "Imported file" });
// The order of the counts of the summary: what did not reach the prompt first.
const statusOrder = ["blocked", "skipped", "truncated", "delegated", "imported", "loaded"];

/** How many receipts have each status, in the order the summary shows them; a status the page does not know comes last. */
export function receiptCounts(receipts: readonly PromptReceipt[]): readonly Readonly<{ status: string; count: number }>[] {
  const counts = new Map<string, number>();
  for (const receipt of receipts) counts.set(receipt.status, (counts.get(receipt.status) ?? 0) + 1);
  const rank = (status: string) => { const index = statusOrder.indexOf(status); return index < 0 ? statusOrder.length : index; };
  return [...counts].map(([status, count]) => ({ status, count })).sort((left, right) => rank(left.status) - rank(right.status) || left.status.localeCompare(right.status));
}

/**
 * The instruction files of a system prompt: which ones CodeAlta loaded into it, which ones it left to the provider's own
 * loader, and which ones it skipped or blocked, with the reason. It is open when a file was blocked.
 */
export function SystemPromptReceipts({ receipts }: { receipts: readonly PromptReceipt[] }) {
  const { t, locale } = useShellLanguage();
  if (receipts.length === 0) return null;
  const label = (labels: Readonly<Record<string, MessageKey>>, value: string) => Object.hasOwn(labels, value) ? t(labels[value]) : value;
  const size = (bytes: number) => bytes <= 0 ? "" : bytes < 1024 ? `${bytes} B` : `${(bytes / 1024).toLocaleString(formatLocale(locale), { maximumFractionDigits: 1 })} KiB`;
  const counts = receiptCounts(receipts);
  return <details className="prompt-receipts" open={receipts.some(receipt => receipt.status === "blocked") || undefined} data-receipts={receipts.length}>
    <summary><strong>{t("Instruction files")}</strong>
      <span className="prompt-receipts-counts">{counts.map(({ status, count }) => <Tag key={status} minimal round intent={statusIntents[status] ?? "none"} data-status={status}>
        {`${count} · ${label(statusLabels, status)}`}</Tag>)}</span></summary>
    <p className="prompt-receipts-help">{t("The files CodeAlta read to build this prompt. One left to the provider is loaded by the provider's own program, once; a blocked one never reached the model.")}</p>
    <ul className="prompt-receipt-list" aria-label={t("Instruction files")}>
      {receipts.map((receipt, index) => <li key={index} className="prompt-receipt" data-status={receipt.status} data-kind={receipt.kind}>
        <Tag minimal round className="prompt-receipt-status" intent={statusIntents[receipt.status] ?? "none"}>{label(statusLabels, receipt.status)}</Tag>
        <code className="prompt-receipt-path" title={receipt.path}><bdi>{receipt.path}</bdi></code>
        <span className="prompt-receipt-kind">{label(kindLabels, receipt.kind)}</span>
        <span className="prompt-receipt-reason" title={receipt.reason ?? undefined}>{receipt.reason ?? ""}</span>
        <span className="prompt-receipt-size">{size(receipt.bytes)}</span>
      </li>)}
    </ul>
  </details>;
}
