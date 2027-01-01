/** The most reports of each kind per minute; the others are counted and said with the next one. */
export const reportsPerMinute = 30;

/** Discard oversized text whole: a prefix could contain part of a secret the host can only mask in full. */
export const maximumReport = 4096;
export const omittedText = "[oversized text omitted]";
export const boundedText = (text: string) => text.length > maximumReport ? omittedText : text;

export type HostReportLevel = "error" | "warning" | "information";

export type HostReport = (level: HostReportLevel, message: string) => void;

/**
 * Sends reports to the log of the host, within a limit of its own: a kind of report that comes too often takes nothing
 * from the others. A report waits for the host like any call: one written while the host is busy reaches the log once it
 * answers, with the times it measured. One the host refuses, for its own limit, is counted with those left out here.
 * Returns null when the local limit refused it, otherwise whether the host accepted it. Never throws.
 */
export function createHostReport(send: (level: string, message: string) => Promise<unknown>, now: () => number = () => Date.now()) {
  let windowStart = Number.NEGATIVE_INFINITY;
  let sent = 0;
  let dropped = 0;
  return (level: HostReportLevel, message: string): Promise<boolean> | null => {
    let carried = 0;
    const refused = () => { dropped += carried + 1; return false; };
    try {
      const time = now();
      if (time - windowStart >= 60_000) { windowStart = time; sent = 0; }
      if (sent >= reportsPerMinute) { dropped++; return null; }
      sent++;
      carried = dropped;
      dropped = 0;
      const suffix = carried ? ` (${carried} more reports were left out)` : "";
      const text = (message.length + suffix.length > maximumReport ? omittedText : message) + suffix;
      return send(level, text).then(answer => {
        const status = (answer as { status?: unknown } | null)?.status;
        return status === undefined || status === "ok" || refused();
      }, refused);
    } catch { return Promise.resolve(refused()); }
  };
}
