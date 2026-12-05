import { SessionWidthGrips } from "./SessionWidthGrips";
import { useMemo, type ReactNode } from "react";
import type { WorkspaceProject } from "#neoastra";
import font from "../../../CodeAlta.Tui/Assets/3d.flf?raw";
import { ComposerSplitter, useComposerLayout } from "./ComposerLayout";
import { ComposerChrome, type ComposerChromeValue } from "./composerChrome";
import { useShellLanguage } from "./shellLanguage";
import { welcomeLogo } from "./welcomeLogo";

const noChrome: ComposerChromeValue = {};

export function NewSessionWorkspace({ project, worktree = false, existingWorktree = null, cloud = false, machine = null, machineSetup, preferredHeight, onHeight, chrome, starting, worktreeStatus, shellSlot, onActivate, children }: {
  project?: WorkspaceProject; preferredHeight?: number; onHeight: (height: number | undefined) => void; children: ReactNode;
  /** The keyboard or the pointer came into the pane: it is the one shown from then on, as the pane of a session is. */
  onActivate?: () => void;
  /** The next session of the project works in a new git worktree, not in the folder of the project. */
  worktree?: boolean;
  /** The name of the worktree that exists the next session of the project works in. */
  existingWorktree?: string | null;
  /** The next session of the project runs in the cloud, with Claude Code. */
  cloud?: boolean;
  /** The name of the paired machine the next session runs on; null for this computer. */
  machine?: string | null;
  /** Opens the providers of that machine, when it has none ready: the welcome offers it. */
  machineSetup?: () => void;
  /** Shown around the composer: the working folder, the MCP status. */
  chrome?: ComposerChromeValue;
  /** A session starts here: what the host does to create it, in the place of the welcome. */
  starting?: ReactNode;
  /** Where the worktree of the next session is while its prompt is typed, under the welcome. */
  worktreeStatus?: ReactNode;
  /** Takes the place over the welcome where the prompt shows its shell commands, as a session shows them over its timeline. */
  shellSlot?: (element: HTMLDivElement | null) => void;
}) {
  const { t } = useShellLanguage();
  const logo = useMemo(() => welcomeLogo(font), []);
  const composer = useComposerLayout(preferredHeight, onHeight);
  return <div className="session-workspace blank-project" data-active="true" data-cloud={cloud || undefined} ref={composer.workspaceRef}
    onFocusCapture={onActivate} onPointerDownCapture={onActivate}>
    <div className="session-timeline-area">
    <div className="timeline-scroll new-session-welcome">
      {starting ?? <div className="welcome-content">
        <div className="blank-project-logo" role="img" aria-label="CodeAlta">
          <LogoWord text={logo.code} /><LogoWord text={logo.alta} className="logo-alta" />
        </div>
        <p className="welcome-subtitle">{machine ? t("Next session will start on {machine}.", { machine })
          : project ? cloud ? t("Next session will run in the cloud, from {project}.", { project: project.name })
          : existingWorktree ? t("Next session will start in {project}, in the worktree {name}.", { project: project.name, name: existingWorktree })
          : worktree ? t("Next session will start in {project}, in a new git worktree.", { project: project.name })
          : t("Next session will start in {project} from folder {folder}.", { project: project.name, folder: project.path })
          : t("Ready for a new chat, in no project.")}</p>
        {machine && machineSetup && <p className="welcome-machine-setup">{t("{machine} has no provider ready to run it.", { machine })}{" "}
          <button type="button" className="welcome-link" onClick={machineSetup}>{t("Set up a provider on {machine}…", { machine })}</button></p>}
        {worktreeStatus}
        {cloud && project ? <p>{t("Describe the task below and send it to the cloud.")}</p> : <>
        <p>{project ? t("Use the prompt below to start a new session for {project}.", { project: project.name })
          : t("Use the prompt below to start a new chat.")}</p>
        <p>{t("Switch projects in the sidebar before sending if you want a different scope.")}</p>
        <p>{t("Reopen any session tab to continue previous work.")}</p></>}
      </div>}
    </div>
    {shellSlot && <div className="shell-command-slot" ref={shellSlot} />}
    </div>
    <div className="composer-resize-bar" ref={composer.barRef}><ComposerSplitter {...composer.splitter} /></div>
    <div ref={composer.regionRef} className={`composer-region${composer.height === undefined ? "" : " resized"}`}
      style={composer.regionStyle}><SessionWidthGrips /><ComposerChrome.Provider value={chrome ?? noChrome}>{children}</ComposerChrome.Provider></div>
  </div>;
}

function LogoWord({ text, className }: { text: string; className?: string }) {
  // Box-drawing glyphs may come from a proportional fallback font on the WebView.
  // Allocate FIGlet cells explicitly so both words share the same columns/baseline.
  const rows = text.split("\n"), columns = Math.max(...rows.map(row => Array.from(row).length));
  return <div className={`welcome-logo-word${className ? ` ${className}` : ""}`} aria-hidden="true">
    {rows.map((row, index) => <div className="welcome-logo-row" key={index} style={{ width: `${columns}ch` }}>
      {Array.from(row, (character, column) => <span key={column}>{character}</span>)}
    </div>)}
  </div>;
}
