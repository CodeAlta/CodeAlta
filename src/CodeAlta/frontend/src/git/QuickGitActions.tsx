import { useCallback, useEffect, useRef, useState } from "react";
import { Button } from "@blueprintjs/core";
import { projectGit } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { actionRequest, gitStatusText, type GitAction, type GitOverview } from "./gitModel";
import { Track } from "./RefsSidebar";
import type { GitApi } from "./useGit";

export type QuickGitApi = Pick<GitApi, "overview" | "act">;

/**
 * What is done most with a branch, beside its name: copy the name, fetch, and pull when that only moves it forward.
 * Beside them, how far the branch is from the one it follows, and below, what git answered.
 */
export function QuickGitActions({ epoch, projectId, checkout, branch, onChanged, api = projectGit }: {
  epoch: string; projectId: string; checkout: string | null; branch: string; onChanged: () => void; api?: QuickGitApi;
}) {
  const { t } = useShellLanguage();
  const [overview, setOverview] = useState<GitOverview | null>(null);
  const [running, setRunning] = useState<"fetch" | "pull" | null>(null);
  const [said, setSaid] = useState<Readonly<{ ok: boolean; text: string }> | null>(null);
  const [copied, setCopied] = useState(false);
  const shown = useRef(true);
  useEffect(() => { shown.current = true; return () => { shown.current = false; }; }, []);
  useEffect(() => { if (!copied) return; const timer = setTimeout(() => setCopied(false), 1600); return () => clearTimeout(timer); }, [copied]);
  const read = useCallback(async () => {
    const value = await api.overview({ expectedEpoch: epoch, projectId, worktree: checkout, knownRevision: null }, { timeoutMilliseconds: 60_000 }).catch(() => null);
    if (shown.current) setOverview(value?.status === "ok" ? value : null);
  }, [api, epoch, projectId, checkout]);
  useEffect(() => { setSaid(null); void read(); }, [read, branch]);
  const run = async (kind: "fetch" | "pull", action: GitAction, done: string) => {
    setRunning(kind); setSaid(null);
    const reply = await api.act(actionRequest(epoch, projectId, checkout, action), { timeoutMilliseconds: 600_000 }).catch(() => null);
    await read();
    onChanged();
    if (!shown.current) return;
    setRunning(null); setSaid({ ok: reply?.status === "ok", text: reply?.status === "ok" ? done : t(gitStatusText(reply?.status ?? "failed")) });
  };
  const current = overview?.branches.find(item => item.current) ?? null;
  const remote = !!overview?.remotes.length, follows = !!current?.upstream && !current.gone;
  const pullLabel = t("Pull, fast-forward only");
  return <>
    <Button variant="minimal" size="small" icon={<AppIcon name={copied ? "check" : "copy"} size={14} />} aria-label={t("Copy the name of the branch")} title={t("Copy the name of the branch")}
      onClick={() => void navigator.clipboard.writeText(branch).then(() => setCopied(true), () => { })} />
    {remote && <Button variant="minimal" size="small" icon={running === "fetch" ? <ActivitySpinner size={14} /> : <AppIcon name="fetch" size={14} />} disabled={!!running} aria-label={t("Fetch")} title={t("Fetch every remote")}
      onClick={() => void run("fetch", { action: "fetch" }, t("Fetched"))} />}
    {remote && <Button variant="minimal" size="small" icon={running === "pull" ? <ActivitySpinner size={14} /> : <AppIcon name="pull" size={14} />} disabled={!!running || !follows || !!overview?.operation} aria-label={pullLabel}
      title={follows ? `${pullLabel}\n${t("Pull from {upstream}", { upstream: current.upstream! })}` : t("The branch follows no branch of a remote yet: publish it first.")}
      onClick={() => void run("pull", { action: "pull", mode: "ff" }, t("Pulled {name}", { name: branch }))} />}
    {current && <Track branch={current} />}
    {said && <small className="workspace-git-said" role="status" data-ok={said.ok}>{said.text}</small>}
  </>;
}
