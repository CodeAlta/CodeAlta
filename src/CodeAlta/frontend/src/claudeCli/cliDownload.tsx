import { useCallback, useEffect, useRef, useState } from "react";
import { Button, Callout } from "@blueprintjs/core";
import { PaintedProgressBar } from "../PaintedProgressBar";
import { claudeCli as ClaudeCliClient, type ClaudeCliStatusResponse } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { storageSize } from "../storage/storage";
import { cliBytes, cliInstallFailure, cliInstalling, cliInstallView, type CliInstallView } from "./claudeCli";

export type ClaudeCliDownloadApi = Pick<typeof ClaudeCliClient, "install" | "cancelInstall" | "watch">;
export type ClaudeCliSharedApi = Pick<typeof ClaudeCliClient, "read" | "install" | "cancelInstall" | "watch">;

export type ClaudeCliInstallOutcome =
  | Readonly<{ status: "ok" }>
  | Readonly<{ status: "canceled" }>
  | Readonly<{ status: "failed"; error: string | null }>;

export type SharedClaudeCli = Readonly<{
  status: ClaudeCliStatusResponse | null | undefined;
  install: CliInstallView | null;
  running: boolean;
  start: (size: string | null | undefined) => Promise<void>;
  cancel: () => void;
  refresh: () => void;
  installAndWait: (size: string | null | undefined) => Promise<ClaudeCliInstallOutcome>;
}>;

/**
 * Follows the download of the pinned Claude Code CLI, which belongs to the application: another window or page may
 * have started it. `onDone` is called when a download that ran here or elsewhere ends installed.
 */
export function useClaudeCliDownload(api: ClaudeCliDownloadApi, epoch: string, onDone: () => void) {
  const [install, setInstall] = useState<CliInstallView | null>(null);
  const previous = useRef<CliInstallView | null>(null);
  const done = useRef(onDone);
  done.current = onDone;
  useEffect(() => {
    const abort = new AbortController();
    void (async () => {
      try {
        const events = await api.watch({ expectedEpoch: epoch }, { signal: abort.signal });
        for await (const event of events) {
          if (abort.signal.aborted) return;
          const view = cliInstallView(event);
          if (view.state === "done" && cliInstalling(previous.current)) done.current();
          previous.current = view;
          setInstall(view);
        }
      } catch { /* The page keeps what it read: the download goes on without it. */ }
    })();
    return () => abort.abort();
  }, [api, epoch]);

  return {
    install,
    running: cliInstalling(install),
    /** Starts the download; `size` is shown until the host says how far it is. */
    start: async (size: string | null | undefined) => {
      const reply = await api.install({ expectedEpoch: epoch }, { timeoutMilliseconds: 15000 }).catch(() => null);
      if (reply?.status === "ok") setInstall({ state: "downloading", received: 0, total: cliBytes(size), error: null });
      // Refused: the page says why instead of doing nothing.
      else if (reply?.status === "disabled" || reply?.status === "unsupported") setInstall({ state: "failed", received: 0, total: 0, error: reply.status === "disabled" ? "disabled" : "unsupported_platform" });
    },
    cancel: () => void api.cancelInstall({ expectedEpoch: epoch }, { timeoutMilliseconds: 15000 }).catch(() => null),
  };
}

/**
 * Shared Claude Code CLI status + download watcher for ProviderSettings and ClaudeCodeCli so they share one `read`
 * and one `watch` stream and stay in sync during both individual downloads and Update all.
 */
export function useClaudeCli(api: ClaudeCliSharedApi, epoch: string, active: boolean, onInstalled?: () => void): SharedClaudeCli {
  const [status, setStatus] = useState<ClaudeCliStatusResponse | null | undefined>(undefined);
  const [install, setInstall] = useState<CliInstallView | null>(null);
  const installed = useRef(onInstalled);
  installed.current = onInstalled;
  const session = useRef<Pick<SharedClaudeCli, "installAndWait" | "refresh"> | null>(null);

  useEffect(() => {
    setStatus(undefined);
    setInstall(null);
    if (!active) return;
    const lifetime = new AbortController();
    const { signal } = lifetime;
    let readId = 0;
    let stream: AbortController | null = null;
    let running = false;
    let pinned: boolean | undefined;
    let pending: Promise<ClaudeCliInstallOutcome> | null = null;
    let settle: ((outcome: ClaudeCliInstallOutcome) => void) | null = null;

    async function read() {
      const id = ++readId;
      const reply = await api.read({ expectedEpoch: epoch }, { signal, timeoutMilliseconds: 20000 }).catch(() => null);
      const value = reply?.status === "ok" ? reply : null;
      if (!signal.aborted && id === readId) {
        pinned = value ? !!value.pinnedPath : undefined;
        setStatus(value);
      }
      return value;
    }

    function finish(outcome: ClaudeCliInstallOutcome) {
      settle?.(outcome);
      pending = null;
      settle = null;
    }

    function fail(error: string | null) {
      running = false;
      setInstall({ state: "failed", received: 0, total: 0, error });
      finish({ status: "failed", error });
    }

    async function watch(refused = false) {
      const controller = new AbortController();
      stream = controller;
      // Reconnect once on a dropped channel. A permanently closed host must not spin or strand a batch.
      for (let attempt = 0; attempt < 2; attempt++) {
        try {
          const events = await api.watch({ expectedEpoch: epoch }, { signal: controller.signal });
          for await (const event of events) {
            if (controller.signal.aborted) return;
            const view = cliInstallView(event);
            // A refused request does not change the host snapshot. Keep its failure visible until a new run.
            if (refused && !cliInstalling(view)) continue;
            refused = false;
            const wasRunning = running;
            running = cliInstalling(view);
            if (wasRunning && view.state === "idle") {
              fail("busy_elsewhere");
              continue;
            }
            if (view.state === "done") {
              // An external install may be so fast that only its final snapshot arrives. Distinguish it
              // from replay on mount by confirming a transition from a known missing pin.
              const wasMissing = pinned === false;
              if (wasRunning || !pinned) await read();
              if (controller.signal.aborted) return;
              if (wasRunning) finish({ status: "ok" });
              if (wasRunning || wasMissing && pinned) installed.current?.();
            } else if (wasRunning && !running) {
              finish(view.state === "canceled" ? { status: "canceled" } : { status: "failed", error: view.error });
            }
            setInstall(view);
          }
        } catch { /* Reopen below to get the host's latest snapshot. */ }
        if (controller.signal.aborted) return;
      }
      if (!running) { stream = null; return; }
      const latest = await read();
      if (controller.signal.aborted) return;
      stream = null;
      if (!latest?.pinnedPath) fail("network");
      else {
        running = false;
        setInstall(null);
        finish({ status: "ok" });
        installed.current?.();
      }
    }

    async function start(size: string | null | undefined) {
      // Install sets the host snapshot synchronously. Subscribe *after* its reply so a queued terminal
      // event from the previous download cannot satisfy this one. The replay also covers fast installs
      // whose intermediate states the host's single-slot channel dropped, and a busy install we join.
      stream?.abort();
      running = true;
      setInstall({ state: "downloading", received: 0, total: cliBytes(size), error: null });
      const reply = await api.install({ expectedEpoch: epoch }, { signal, timeoutMilliseconds: 15000 }).catch(() => null);
      if (signal.aborted) return;
      const refused = reply?.status !== "ok" && reply?.status !== "busy";
      if (refused) fail(reply?.status === "unsupported" ? "unsupported_platform" : reply?.status ?? "network");
      void watch(refused);
    }

    session.current = {
      refresh: () => { void read(); if (!stream) void watch(); },
      installAndWait: size => {
        if (pinned) return Promise.resolve({ status: "ok" });
        if (!pending) {
          pending = new Promise(resolve => { settle = resolve; });
          if (!running) void start(size);
        }
        return pending;
      },
    };
    void read();
    void watch();
    return () => {
      session.current = null;
      lifetime.abort();
      stream?.abort();
      finish({ status: "canceled" });
    };
  }, [api, epoch, active]);

  const installAndWait = useCallback<SharedClaudeCli["installAndWait"]>(size =>
    session.current?.installAndWait(size) ?? Promise.resolve({ status: "canceled" }), []);
  const start = useCallback(async (size: string | null | undefined) => { await installAndWait(size); }, [installAndWait]);
  const cancel = useCallback(() => {
    void api.cancelInstall({ expectedEpoch: epoch }, { timeoutMilliseconds: 15000 }).catch(() => null);
  }, [api, epoch]);
  const refresh = useCallback(() => session.current?.refresh(), []);
  return { status, install, running: cliInstalling(install), start, cancel, refresh, installAndWait };
}

/** The progress of a download that runs, with its bar, or the reason of one that failed. */
export function CliDownloadProgress({ install, version }: { install: CliInstallView | null; version: string }) {
  const { t, locale } = useShellLanguage();
  if (install?.state === "failed") return <Callout compact intent="danger" role="alert">{t(cliInstallFailure(install.error))}</Callout>;
  if (!cliInstalling(install)) return null;
  const known = install!.state === "downloading" && install!.total > 0;
  return <div className="provider-claude-cli-progress" role="status">
    <span>{install!.state === "installing" ? t("Installing Claude Code {version}…", { version })
      : t("Downloading Claude Code {version} — {received} of {total}", { version,
        received: storageSize(Math.min(install!.received, install!.total), locale), total: storageSize(install!.total, locale) })}</span>
    <PaintedProgressBar intent="primary" stripes={!known} animate={!known} value={known ? Math.min(1, install!.received / install!.total) : undefined} />
  </div>;
}

/** The button that starts the download, with its size, or the one that cancels it. */
export function CliDownloadButton({ running, version, size, primary = true, disabled, onStart, onCancel }: {
  running: boolean; version: string; size: string; primary?: boolean; disabled?: boolean; onStart: () => void; onCancel: () => void;
}) {
  const { t, locale } = useShellLanguage();
  return running
    ? <Button size="small" onClick={onCancel}>{t("Cancel")}</Button>
    : <Button size="small" disabled={disabled} intent={primary ? "primary" : "none"} icon={<AppIcon name="download" size={14} />} onClick={onStart}>
        {t("Download {version} ({size})", { version, size: storageSize(cliBytes(size), locale) })}</Button>;
}
