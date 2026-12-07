// An isolated shell for the real Settings pages. Every mutation is recorded here, never sent to a host.
import { desktopShell as baseShell, memory as baseMemory } from "./projectFocus.neoastra.mount";
export * from "./projectFocus.neoastra.mount";

const initial = { status: "ok", platform: "windows", canKeepRunning: true, onClose: "keep", sessionWidth: 80,
  reconnectRemoteControl: true, keepAwake: true, reviewPermissions: true, inheritPermissions: false, sessionWidths: [], zoom: 100 };
const preferences = { ...initial, ...JSON.parse(localStorage.getItem("organizationShell") ?? "{}") };
const calls: { kind: string; request: unknown }[] = [];
function save(kind: string, request: unknown, change: object) {
  calls.push({ kind, request }); Object.assign(preferences, change);
  localStorage.setItem("organizationShell", JSON.stringify(preferences));
  return Promise.resolve({ ...preferences });
}
Object.assign(window, { settingsOrganization: { calls, preferences } });
// Memory answers with its settings and nothing remembered: its page shows its two tabs.
export const memory = {
  ...baseMemory,
  overview: async () => ({ status: "ok", settings: { enabled: true, defaultSessionMode: "read_write", indexMaxLines: 60, indexMaxBytes: 6144, autoRecall: false, autoRecallMaxItems: 3, autoExtract: false,
    extractIdleMinutes: 10, extractMinTurns: 2, autoConsolidate: false, consolidateMinHours: 24, consolidateMinSessions: 5, ignoreExternalContext: true, trustedMcpServers: [],
    allowCrossProviderBackground: false, maxBackgroundRunsPerDay: 20 }, spaceId: "personal", spaceEnabled: true, projectKey: null, projectDisabled: false, activeCount: 0, pendingCount: 0, trashCount: 0,
    snapshotLines: 0, snapshotMaxLines: 60, snapshotBytes: 0, snapshotMaxBytes: 6144, snapshotTruncated: false, proposals: [], recentLog: [], claudeImportAvailable: false, diagnostics: [] }),
  list: async () => ({ status: "ok", items: [], diagnostics: [] }),
};
export const desktopShell = {
  ...baseShell,
  preferences: async () => localStorage.getItem("organizationNoShell") === "true" ? { status: "unavailable" } : { ...preferences },
  setSessionWidth: (request: { percent: number }) => save("width", request, { sessionWidth: request.percent }),
  setReconnectRemoteControl: (request: { reconnect: boolean }) => save("remote", request, { reconnectRemoteControl: request.reconnect }),
  setKeepAwake: (request: { keepAwake: boolean }) => save("awake", request, { keepAwake: request.keepAwake }),
  setOnClose: (request: { onClose: string }) => save("close", request, { onClose: request.onClose }),
  setReviewPermissions: (request: { review: boolean }) => save("review", request, { reviewPermissions: request.review }),
  setInheritPermissions: (request: { inherit: boolean }) => save("inherit", request, { inheritPermissions: request.inherit }),
};
