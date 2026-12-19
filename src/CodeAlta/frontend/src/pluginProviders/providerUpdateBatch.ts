import type { ClaudeCliStatusResponse, GlobalConfigPluginProviderType, GlobalConfigProvider } from "#neoastra";
import type { ConfigNotice } from "../configEditor";
import { claudeCliNeedsUpdate, cliInstallFailure, cliInstalling, type CliInstallView } from "../claudeCli/claudeCli";
import type { ClaudeCliInstallOutcome } from "../claudeCli/cliDownload";
import type { Locale, MessageKey } from "../localization";
import { runsOwnCli } from "../providerForm";
import { storageSize } from "../storage/storage";
import { pluginType } from "./pluginProviderForm";
import { providerUpdateProgressText, type ProviderUpdateState, type ProviderUpdateStore } from "./providerUpdates";

export type Translator = (key: MessageKey, parameters?: Readonly<Record<string, string>>) => string;

export type ProviderRowUpdate =
  | Readonly<{ kind: "plugin"; phase: "available"; version: string }>
  | Readonly<{ kind: "plugin"; phase: "updating" | "probing"; state: ProviderUpdateState }>
  | Readonly<{ kind: "claude"; phase: "available"; version: string; installedVersion: string | null; hasInstalled: boolean }>
  | Readonly<{ kind: "claude"; phase: "updating"; version: string; install: CliInstallView }>;

export type ProviderRowUpdateBadge = Readonly<{
  phase: "available" | "updating" | "probing";
  label: string;
  title: string;
}>;

export type ProviderUpdateRef = Readonly<{ key: string; name: string }>;

export type ProviderUpdateBatchTask =
  | Readonly<{ kind: "claude"; providers: readonly ProviderUpdateRef[]; version: string; size: string }>
  | Readonly<{ kind: "plugin"; key: string; name: string; version: string; runtimeKey: string }>;

export type ProviderUpdateBatchPlan = Readonly<{
  tasks: readonly ProviderUpdateBatchTask[];
  providers: readonly ProviderUpdateRef[];
  totalProviders: number;
}>;

export type ProviderUpdateBatchProgress = Readonly<{
  current: number;
  total: number;
  totalTasks: number;
  /** Provider name when updating a single provider, or null when updating the shared Claude Code CLI for multiple providers. */
  currentLabel: string | null;
}>;

export type ProviderUpdateBatchFailure =
  | Readonly<{ kind: "claude"; providers: readonly ProviderUpdateRef[]; errorCode: string | null; canceled: boolean }>
  | Readonly<{ kind: "plugin"; key: string; name: string; error: string }>;

export type ProviderUpdateBatchResult = Readonly<{
  succeeded: readonly ProviderUpdateRef[];
  failures: readonly ProviderUpdateBatchFailure[];
  failedProviderCount: number;
  pluginUpdated: boolean;
  claudeUpdated: boolean;
  aborted: boolean;
}>;

/**
 * Runtime identity key for a plugin provider so sequential updates can re-check a second provider sharing the same
 * runtime and skip a redundant update when the first already satisfied it.
 */
export function pluginRuntimeKey(provider: Pick<GlobalConfigProvider, "type" | "plugin">): string {
  const agent = provider.plugin?.values?.find(value => value.key.toLowerCase() === "agent")?.text?.trim().toLowerCase();
  return agent ? `${provider.type.toLowerCase()}:${agent}` : provider.type.toLowerCase();
}

/**
 * Update badge state for one provider row in Settings -> Providers, or null when the provider is disabled,
 * up to date, unsupported, or configured with a custom CLI command.
 */
export function providerRowUpdate(
  provider: Pick<GlobalConfigProvider, "enabled" | "type" | "command">,
  pluginTypes: readonly GlobalConfigPluginProviderType[],
  pluginUpdate: ProviderUpdateState,
  claudeStatus: Pick<ClaudeCliStatusResponse, "status" | "supported" | "version" | "pinnedPath" | "installedPath" | "installedVersion"> | null | undefined,
  claudeInstall: CliInstallView | null,
): ProviderRowUpdate | null {
  if (!provider.enabled) return null;
  if (runsOwnCli(provider.type)) {
    if (provider.command?.trim()) return null;
    if (!claudeStatus || claudeStatus.status !== "ok" || !claudeStatus.supported || !claudeStatus.version) return null;
    if (claudeStatus.pinnedPath) return null;
    if (cliInstalling(claudeInstall)) {
      return { kind: "claude", phase: "updating", version: claudeStatus.version, install: claudeInstall! };
    }
    if (claudeCliNeedsUpdate(claudeStatus, provider.command)) {
      return {
        kind: "claude",
        phase: "available",
        version: claudeStatus.version,
        installedVersion: claudeStatus.installedVersion,
        hasInstalled: !!claudeStatus.installedPath,
      };
    }
    return null;
  }
  if (!pluginType(pluginTypes, provider.type)?.hasCatalog) return null;
  if (pluginUpdate.phase === "updating" || pluginUpdate.phase === "probing") {
    return { kind: "plugin", phase: pluginUpdate.phase, state: pluginUpdate };
  }
  if (pluginUpdate.version) {
    return { kind: "plugin", phase: "available", version: pluginUpdate.version };
  }
  return null;
}

/** Short label and informative tooltip for a provider row's update badge. */
export function providerRowUpdateBadge(
  update: ProviderRowUpdate,
  t: Translator,
  locale: Locale,
): ProviderRowUpdateBadge {
  if (update.kind === "claude") {
    if (update.phase === "updating") {
      const title = update.install.state === "installing"
        ? t("Installing Claude Code {version}…", { version: update.version })
        : update.install.total > 0
          ? t("Downloading Claude Code {version} — {received} of {total}", {
              version: update.version,
              received: storageSize(Math.min(update.install.received, update.install.total), locale),
              total: storageSize(update.install.total, locale),
            })
          : t("Updating…");
      return { phase: "updating", label: t("Updating…"), title };
    }
    if (!update.hasInstalled) {
      return {
        phase: "available",
        label: t("Download"),
        title: t("Download {version}", { version: update.version }),
      };
    }
    return {
      phase: "available",
      label: t("Update"),
      title: update.installedVersion
        ? t("Update from {installed} to {version}", { installed: update.installedVersion, version: update.version })
        : t("Update to {version}", { version: update.version }),
    };
  }

  if (update.phase !== "available") {
    return update.phase === "probing"
      ? { phase: "probing", label: t("Probing…"), title: t("Probing…") }
      : { phase: "updating", label: t("Updating…"), title: providerUpdateProgressText(update.state, t) };
  }
  return {
    phase: "available",
    label: t("Update"),
    title: t("Update to {version}", { version: update.version }),
  };
}

/**
 * Plans an Update all run in display order, grouping all enabled managed Claude Code providers into a single shared
 * Claude CLI download task and deduplicating plugin provider keys.
 */
export function planProviderUpdates(
  orderedProviders: readonly Pick<GlobalConfigProvider, "key" | "effectiveName" | "enabled" | "type" | "command" | "plugin">[],
  pluginTypes: readonly GlobalConfigPluginProviderType[],
  getPluginUpdate: (providerKey: string) => ProviderUpdateState,
  claudeStatus: Pick<ClaudeCliStatusResponse, "status" | "supported" | "version" | "size" | "pinnedPath" | "installedPath" | "installedVersion"> | null | undefined,
  claudeInstall: CliInstallView | null,
): ProviderUpdateBatchPlan {
  const tasks: ProviderUpdateBatchTask[] = [];
  const providers: ProviderUpdateRef[] = [];
  const seenKeys = new Set<string>();
  const claudeProviders: ProviderUpdateRef[] = [];
  let claudeInsertIndex = -1;

  for (const provider of orderedProviders) {
    const normalized = provider.key.toLowerCase();
    if (seenKeys.has(normalized)) continue;
    const row = providerRowUpdate(provider, pluginTypes, getPluginUpdate(provider.key), claudeStatus, claudeInstall);
    if (!row || row.phase !== "available") continue;
    seenKeys.add(normalized);
    const ref: ProviderUpdateRef = { key: provider.key, name: provider.effectiveName };
    providers.push(ref);
    if (row.kind === "claude") {
      if (claudeInsertIndex < 0) claudeInsertIndex = tasks.length;
      claudeProviders.push(ref);
    } else {
      tasks.push({
        kind: "plugin",
        key: provider.key,
        name: provider.effectiveName,
        version: row.version,
        runtimeKey: pluginRuntimeKey(provider),
      });
    }
  }

  if (claudeProviders.length > 0 && claudeStatus?.status === "ok" && claudeStatus.version) {
    tasks.splice(claudeInsertIndex, 0, {
      kind: "claude",
      providers: claudeProviders,
      version: claudeStatus.version,
      size: claudeStatus.size,
    });
  }

  return { tasks, providers, totalProviders: providers.length };
}

/**
 * Executes a planned batch of provider updates sequentially so shared runtimes never collide on install locks or
 * config writes, failures on one provider never abort the rest, and shared plugin runtimes skip redundant work.
 */
export async function runProviderUpdateBatch(options: {
  plan: ProviderUpdateBatchPlan;
  epoch: string;
  store: ProviderUpdateStore | null;
  installClaudeCli: (size: string | null | undefined) => Promise<ClaudeCliInstallOutcome>;
  onProgress: (progress: ProviderUpdateBatchProgress) => void;
  shouldContinue: () => boolean;
}): Promise<ProviderUpdateBatchResult> {
  const { plan, epoch, store, installClaudeCli, onProgress, shouldContinue } = options;
  const succeeded: ProviderUpdateRef[] = [];
  const failures: ProviderUpdateBatchFailure[] = [];
  const updatedRuntimeKeys = new Set<string>();
  let failedProviderCount = 0;
  let completedProviders = 0;
  let pluginUpdated = false;
  let claudeUpdated = false;
  let aborted = false;

  const run = store?.beginUpdates(epoch);
  try {
    if (store && !run) return { succeeded, failures, failedProviderCount, pluginUpdated, claudeUpdated, aborted: true };
    for (const task of plan.tasks) {
      if (!shouldContinue()) {
        aborted = true;
        break;
      }
      const currentLabel = task.kind === "claude"
        ? (task.providers.length === 1 ? task.providers[0].name : null)
        : task.name;
      onProgress({
        current: Math.min(completedProviders + 1, plan.totalProviders),
        total: plan.totalProviders,
        totalTasks: plan.tasks.length,
        currentLabel,
      });

      if (task.kind === "claude") {
        let outcome: ClaudeCliInstallOutcome;
        try { outcome = await installClaudeCli(task.size); }
        catch { outcome = { status: "failed", error: "network" }; }
        if (outcome.status === "ok") {
          claudeUpdated = true;
          succeeded.push(...task.providers);
        } else {
          failures.push({
            kind: "claude",
            providers: task.providers,
            errorCode: outcome.status === "failed" ? outcome.error : null,
            canceled: outcome.status === "canceled",
          });
          failedProviderCount += task.providers.length;
        }
        completedProviders += task.providers.length;
        continue;
      }

      const outcome = await run?.update(task.key, updatedRuntimeKeys.has(task.runtimeKey), shouldContinue);
      if (outcome?.status === "skipped" && !shouldContinue()) {
        aborted = true;
        break;
      }
      if (outcome?.status === "ok") {
        pluginUpdated = true;
        updatedRuntimeKeys.add(task.runtimeKey);
        succeeded.push({ key: task.key, name: task.name });
      } else {
        failures.push({ kind: "plugin", key: task.key, name: task.name, error: outcome?.status === "failed" ? outcome.error : "unavailable" });
        failedProviderCount++;
      }
      completedProviders++;
    }
  } finally {
    run?.release();
  }

  return { succeeded, failures, failedProviderCount, pluginUpdated, claudeUpdated, aborted };
}

/** Summarizes a completed Update all batch into a top-level Settings notice and optional diagnostic lines. */
export function providerUpdateBatchNotice(
  result: ProviderUpdateBatchResult,
  t: Translator,
): Readonly<{ notice: ConfigNotice; diagnostic: string | null }> | null {
  const succeededCount = result.succeeded.length;
  const failedCount = result.failedProviderCount;
  const total = succeededCount + failedCount;
  if (total === 0) return null;

  const diagnosticLines = result.failures.map(failure => {
    if (failure.kind === "claude") {
      const label = failure.providers.length === 1 ? failure.providers[0].name : t("Claude Code CLI");
      const reason = failure.canceled ? t("Update canceled.") : t(cliInstallFailure(failure.errorCode));
      return `${label}: ${reason}`;
    }
    return `${failure.name}: ${failure.error}`;
  });
  const diagnostic = diagnosticLines.length > 0 ? diagnosticLines.join("\n") : null;

  if (failedCount === 0) {
    return {
      notice: succeededCount === 1
        ? { key: "Updated {name}.", parameters: { name: result.succeeded[0].name }, intent: "success" }
        : { key: "Updated {count} providers.", parameters: { count: String(succeededCount) }, intent: "success" },
      diagnostic: null,
    };
  }

  if (result.failures.some(item => item.kind === "claude" && item.canceled)) {
    if (result.failures.length === 1 && !succeededCount) return { notice: { key: "Update canceled.", intent: "warning" }, diagnostic: null };
    return {
      notice: { key: "Updated {succeeded} of {total} providers.", parameters: { succeeded: String(succeededCount), total: String(total) }, intent: "warning" },
      diagnostic,
    };
  }

  if (succeededCount > 0) {
    return {
      notice: {
        key: "Updated {succeeded} of {total} providers; {failed} failed.",
        parameters: { succeeded: String(succeededCount), total: String(total), failed: String(failedCount) },
        intent: "warning",
      },
      diagnostic,
    };
  }

  if (result.failures.length === 1 && failedCount === 1) {
    const only = result.failures[0];
    const reason = only.kind === "claude" ? t(cliInstallFailure(only.errorCode)) : only.error;
    return {
      notice: { key: "The update did not complete: {reason}", parameters: { reason }, intent: "danger" },
      diagnostic: null,
    };
  }

  return {
    notice: { key: "Could not update {count} providers.", parameters: { count: String(failedCount) }, intent: "danger" },
    diagnostic,
  };
}
