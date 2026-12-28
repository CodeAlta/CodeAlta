import { useEffect, useId, useRef, useState } from "react";
import { Button, Callout, Checkbox, FormGroup, HTMLSelect, InputGroup, Radio, RadioGroup, TextArea } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { ActivitySpinner } from "../ActivitySpinner";
import { Counts } from "../changes/ChangeCounts";
import { changeLabel, changeLetter, changeListReply, orderChanges, type ChangedFile, type ChangeList } from "../changes/projectChanges";
import { useShellLanguage } from "../shellLanguage";
import { referenceName, worktreeFailure } from "../worktrees/worktrees";
import { currentName, pushAction, type GitDialog } from "./gitCommands";
import { GitForm, useGitWork, type GitDialogHost } from "./GitForm";
import { gitStatusText, remoteRef, type GitOverview } from "./gitModel";
import { InteractiveRebaseDialog } from "./InteractiveRebaseDialog";

/** The name of a branch or a tag, with what is wrong with it once something was typed. */
function NameField({ label, value, taken, helper, onChange }: { label: string; value: string; taken: ReadonlySet<string>; helper?: string; onChange: (value: string) => void }) {
  const { t } = useShellLanguage();
  const id = useId();
  const problem = value && !referenceName(value) ? t("Git does not accept this name.") : taken.has(value) ? t("The name is already taken.") : null;
  return <FormGroup label={label} labelFor={id} helperText={problem ?? helper} intent={problem ? "danger" : "none"}>
    <InputGroup id={id} value={value} spellCheck={false} autoComplete="off" intent={problem ? "danger" : "none"} onValueChange={text => onChange(text.replace(/\s/gu, "-"))} /></FormGroup>;
}

const branchNames = (overview: GitOverview) => new Set(overview.branches.map(branch => branch.name));

function BranchDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "branch" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [name, setName] = useState(""), [checkout, setCheckout] = useState(!host.overview.busy && !host.overview.operation);
  const taken = branchNames(host.overview);
  return <GitForm title={t("Create a branch")} subject={t("From {name}", { name: dialog.label })} submit={t("Create")} busy={work.busy} failure={work.failure} valid={referenceName(name) && !taken.has(name)}
    onClose={host.onClose} onSubmit={() => void work.act({ action: "branchCreate", name, target: dialog.target, checkout }, t("Creating {name}…", { name }), t("Created {name}", { name }))}>
    <NameField label={t("Name")} value={name} taken={taken} onChange={setName} />
    <Checkbox checked={checkout} disabled={host.overview.busy || !!host.overview.operation} label={t("Check it out")} onChange={event => setCheckout(event.currentTarget.checked)} />
  </GitForm>;
}

function RenameDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "rename" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [name, setName] = useState(dialog.branch);
  const taken = branchNames(host.overview); taken.delete(dialog.branch);
  return <GitForm title={t("Rename the branch")} subject={dialog.branch} submit={t("Rename")} busy={work.busy} failure={work.failure} valid={referenceName(name) && !taken.has(name) && name !== dialog.branch}
    onClose={host.onClose} onSubmit={() => void work.act({ action: "branchRename", name: dialog.branch, newName: name }, t("Renaming {name}…", { name: dialog.branch }), t("Renamed to {name}", { name }))}>
    <NameField label={t("New name")} value={name} taken={taken} helper={t("Its branch on the remote keeps its name.")} onChange={setName} />
  </GitForm>;
}

function UpstreamDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "upstream" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const names = host.overview.remoteBranches.map(branch => branch.name);
  const same = names.find(name => name.endsWith(`/${dialog.branch}`));
  const [target, setTarget] = useState(dialog.upstream && names.includes(dialog.upstream) ? dialog.upstream : same ?? "");
  const id = useId();
  return <GitForm title={t("Set the upstream")} subject={dialog.branch} submit={t("Set")} busy={work.busy} failure={work.failure} valid={(target || null) !== dialog.upstream} onClose={host.onClose}
    onSubmit={() => void work.act({ action: "branchUpstream", name: dialog.branch, target: target ? remoteRef(target) : null }, t("Changing {name}…", { name: dialog.branch }),
      target ? t("{name} follows {upstream}", { name: dialog.branch, upstream: target }) : t("{name} follows no branch", { name: dialog.branch }))}>
    <FormGroup label={t("Branch it follows")} labelFor={id} helperText={t("Pull takes its commits and push sends yours there.")}>
      <HTMLSelect id={id} fill value={target} onChange={event => setTarget(event.target.value)}>
        <option value="">{t("None")}</option>
        {names.map(name => <option key={name} value={name}>{name}</option>)}
      </HTMLSelect></FormGroup>
  </GitForm>;
}

function PublishDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "publish" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const remotes = host.overview.remotes;
  const [remote, setRemote] = useState((remotes.find(item => item.name === "origin") ?? remotes[0])?.name ?? "");
  const id = useId();
  return <GitForm title={t("Publish the branch")} subject={dialog.branch} submit={t("Publish")} busy={work.busy} failure={work.failure} valid={!!remote} onClose={host.onClose}
    onSubmit={() => void work.act({ action: "push", name: dialog.branch, remote, setUpstream: true }, t("Pushing {name}…", { name: dialog.branch }), t("Pushed {name}", { name: dialog.branch }))}>
    <FormGroup label={t("Remote")} labelFor={id} helperText={t("The branch is pushed under its name, and follows the one made there.")}>
      <HTMLSelect id={id} fill value={remote} onChange={event => setRemote(event.target.value)}>
        {remotes.map(item => <option key={item.name} value={item.name}>{`${item.name} · ${item.url}`}</option>)}
      </HTMLSelect></FormGroup>
  </GitForm>;
}

function TagDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "tag" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [name, setName] = useState(""), [message, setMessage] = useState("");
  const taken = new Set(host.overview.tags.map(tag => tag.name));
  const id = useId();
  return <GitForm title={t("Create a tag")} subject={t("On {name}", { name: dialog.label })} submit={t("Create")} busy={work.busy} failure={work.failure} valid={referenceName(name) && !taken.has(name)}
    onClose={host.onClose} onSubmit={() => void work.act({ action: "tagCreate", name, target: dialog.target, message: message.trim() || null }, t("Creating {name}…", { name }), t("Created {name}", { name }))}>
    <NameField label={t("Name")} value={name} taken={taken} onChange={setName} />
    <FormGroup label={t("Message (optional)")} labelFor={id} helperText={t("With a message, the tag records who made it and when.")}>
      <TextArea id={id} fill rows={2} value={message} onChange={event => setMessage(event.target.value)} /></FormGroup>
  </GitForm>;
}

function RemoteDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "remote" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [name, setName] = useState(dialog.name ?? (host.overview.remotes.length ? "" : "origin")), [url, setUrl] = useState(dialog.url);
  const taken = new Set(host.overview.remotes.map(remote => remote.name));
  const id = useId();
  const add = dialog.name === null;
  return <GitForm title={add ? t("Add a remote") : t("Change the address")} subject={dialog.name ?? undefined} submit={add ? t("Add and fetch") : t("Change")} busy={work.busy} failure={work.failure}
    valid={!!url.trim() && (add ? referenceName(name) && !taken.has(name) : url.trim() !== dialog.url)} onClose={host.onClose}
    onSubmit={() => void work.act({ action: add ? "remoteAdd" : "remoteUrl", name, url: url.trim() }, t("Changing {name}…", { name }), add ? t("Added {name}", { name }) : t("Changed {name}", { name }))
      .then(done => { if (done && add) void host.perform({ action: "fetch", remote: name }, t("Fetching {remote}…", { remote: name }), t("Fetched {remote}", { remote: name })); })}>
    {add && <NameField label={t("Name")} value={name} taken={taken} onChange={setName} />}
    <FormGroup label={t("Address")} labelFor={id}><InputGroup id={id} value={url} spellCheck={false} autoComplete="off" placeholder="https://… / git@…:…" onValueChange={setUrl} /></FormGroup>
  </GitForm>;
}

function StashDialog({ host }: { host: GitDialogHost }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [message, setMessage] = useState(""), [untracked, setUntracked] = useState(true);
  const id = useId();
  return <GitForm title={t("Stash the changes")} subject={host.git.uncommitted ? <Counts insertions={host.git.uncommitted.insertions} deletions={host.git.uncommitted.deletions} /> : undefined} submit={t("Stash")} busy={work.busy} failure={work.failure}
    onClose={host.onClose} onSubmit={() => void work.act({ action: "stashPush", message: message.trim() || null, untracked }, t("Stashing…"), t("The changes are in a stash"))}>
    <FormGroup label={t("Message (optional)")} labelFor={id} helperText={t("The changes are set aside, and the checkout is as the last commit left it.")}>
      <InputGroup id={id} value={message} onValueChange={setMessage} /></FormGroup>
    <Checkbox checked={untracked} label={t("With the new files")} onChange={event => setUntracked(event.currentTarget.checked)} />
  </GitForm>;
}

function WorktreeDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "worktree" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [name, setName] = useState("");
  const taken = branchNames(host.overview);
  // Without a commit that was picked, it starts from the one this checkout is at: the project can be at another one.
  const existing = dialog.branch !== null;
  const create = () => work.run(() => host.git.run("worktree", t("Creating the worktree…"), async () => {
    const reply = await host.trees.create({ expectedEpoch: host.epoch, projectId: host.projectId, branch: existing ? dialog.branch : name || null, existing, base: existing ? null : dialog.base ?? host.overview.head }, { timeoutMilliseconds: 600_000 });
    if (reply.status !== "ok") return { status: "worktree", message: worktreeFailure(reply.status, reply.message, t) };
    host.onWorktreesChanged?.();
    if (reply.folder) host.onWorktreeCreated(reply.folder);
    return { status: "ok", message: reply.message };
  }), t("The worktree is ready"));
  return <GitForm title={t("Create a worktree")} subject={existing ? t("On the branch {branch}", { branch: dialog.branch! }) : t("From {name}", { name: dialog.label ?? currentName(host.overview) })} submit={t("Create")}
    busy={work.busy} failure={work.failure} valid={existing || !name || referenceName(name) && !taken.has(name)} onClose={host.onClose} onSubmit={() => void create()}>
    <p className="git-form-about">{t("A worktree is another folder with a checkout of this repository: two branches are worked on at once.")}</p>
    {!existing && <NameField label={t("New branch")} value={name} taken={taken} helper={t("Without a name, the branch is named after the worktree.")} onChange={setName} />}
  </GitForm>;
}

function RemoveWorktreeDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "removeWorktree" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const { worktree } = dialog;
  const [force, setForce] = useState(false);
  const remove = () => work.run(() => host.git.run("worktree", t("Removing {name}…", { name: worktree.name }), async () => {
    const reply = await host.trees.remove({ expectedEpoch: host.epoch, projectId: host.projectId, path: worktree.path, force }, { timeoutMilliseconds: 600_000 });
    if (reply.status === "dirty" && !force) setForce(true);
    if (reply.status !== "ok") return { status: "worktree", message: worktreeFailure(reply.status, reply.message, t) };
    host.onWorktreeRemoved(worktree.path); host.onWorktreesChanged?.();
    return { status: "ok", message: null };
  }), t("Removed {name}", { name: worktree.name }));
  return <GitForm title={t("Remove this worktree?")} subject={<><strong>{worktree.name}</strong><code>{worktree.path}</code></>} submit={force ? t("Remove with its changes") : t("Remove")} intent="danger"
    busy={work.busy} failure={work.failure} onClose={host.onClose} onSubmit={() => void remove()}>
    <p className="git-form-about">{worktree.missing ? t("Git still lists this worktree, and its folder is gone.")
      : force ? t("“{name}” holds changes that are not committed. Remove it with them?", { name: worktree.name })
      : t("Remove the worktree “{name}”? Its folder is deleted, and its sessions continue in the folder of the project.", { name: worktree.name })}</p>
  </GitForm>;
}

function MergeDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "merge" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [mode, setMode] = useState(""), [autostash, setAutostash] = useState(true);
  const current = currentName(host.overview);
  return <GitForm title={t("Merge into {branch}", { branch: current })} subject={dialog.label} submit={t("Merge")} busy={work.busy} failure={work.failure} onClose={host.onClose}
    onSubmit={() => void work.act({ action: "merge", target: dialog.target, mode: mode || null, autostash: autostash && mode !== "squash" }, t("Merging {name}…", { name: dialog.label }),
      mode === "squash" ? t("The changes are ready to be committed") : t("Merged {name}", { name: dialog.label }))}>
    <RadioGroup selectedValue={mode} onChange={event => setMode(event.currentTarget.value)}>
      <Radio value="" label={t("Fast-forward when it can, with a merge commit otherwise")} />
      <Radio value="noff" label={t("Always a merge commit")} />
      <Radio value="ff" label={t("Only a fast-forward")} />
      <Radio value="squash" label={t("Squash: take the changes, to be committed as one")} />
    </RadioGroup>
    {/* The changes a squash leaves would be mixed with those put back. */}
    {mode !== "squash" && <Checkbox checked={autostash} disabled={work.busy} label={t("Set aside changes that are not committed, and put them back after")} onChange={event => setAutostash(event.currentTarget.checked)} />}
  </GitForm>;
}

function RebaseDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "rebase" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const current = currentName(host.overview);
  const branch = host.overview.branches.find(item => item.current);
  return <GitForm title={t("Rebase {branch}", { branch: current })} subject={t("Onto {name}", { name: dialog.label })} submit={t("Rebase")} busy={work.busy} failure={work.failure} onClose={host.onClose}
    onSubmit={() => void work.act({ action: "rebase", target: dialog.target, autostash: true }, t("Rebasing {branch}…", { branch: current }), t("Rebased {branch} onto {name}", { branch: current, name: dialog.label }))}>
    <p className="git-form-about">{t("The commits of {branch} are made again on top of it. Changes that are not committed are set aside and put back.", { branch: current })}</p>
    {branch?.upstream && !branch.gone && <Callout intent="warning" compact>{t("The branch was pushed: after the rebase it has to be force pushed, and others who work on it are affected.")}</Callout>}
  </GitForm>;
}

function ResetDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "reset" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [mode, setMode] = useState("mixed");
  const current = currentName(host.overview);
  return <GitForm title={t("Reset {branch}", { branch: current })} subject={t("To {name}", { name: dialog.label })} submit={t("Reset")} intent={mode === "hard" ? "danger" : "primary"} busy={work.busy} failure={work.failure}
    onClose={host.onClose} onSubmit={() => void work.act({ action: "reset", target: dialog.commit, mode }, t("Resetting {branch}…", { branch: current }), t("{branch} is at {name}", { branch: current, name: dialog.label }))}>
    <RadioGroup selectedValue={mode} onChange={event => setMode(event.currentTarget.value)}>
      <Radio value="soft" label={t("Soft: keep the changes, ready to be committed")} />
      <Radio value="mixed" label={t("Mixed: keep the changes in the files")} />
      <Radio value="hard" label={t("Hard: discard the changes")} />
    </RadioGroup>
    {mode === "hard" && <Callout intent="danger" compact>{t("Changes that are not committed are lost for good.")}</Callout>}
  </GitForm>;
}

function ConfirmDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "confirm" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [forced, setForced] = useState(false);
  const force = dialog.force;
  const submit = async () => {
    if (!force || forced) { await work.act(forced ? { ...dialog.action, force: true } : dialog.action, dialog.running, dialog.done); return; }
    // What git refuses for a reason that can be overruled is asked again, not shown as a failure.
    await work.run(async () => {
      const outcome = await host.git.act(dialog.action, dialog.running);
      if (outcome.status === force.status) setForced(true);
      return outcome;
    }, dialog.done);
  };
  const asked = forced && force ? force : dialog;
  return <GitForm title={dialog.title} subject={dialog.subject} submit={asked.confirm} intent={dialog.danger ? "danger" : "primary"} busy={work.busy}
    failure={forced && work.failure?.status === force?.status ? null : work.failure} onClose={host.onClose} onSubmit={() => void submit()}>
    {forced ? <Callout intent="warning" compact>{asked.detail}</Callout> : <p className="git-form-about">{asked.detail}</p>}
  </GitForm>;
}

function CommitDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "commit" }> }) {
  const { t } = useShellLanguage();
  const work = useGitWork(host);
  const [files, setFiles] = useState<ChangeList | string | null>(null);
  const [left, setLeft] = useState<ReadonlySet<string>>(() => new Set());
  const [message, setMessage] = useState(""), [amend, setAmend] = useState(dialog.amend);
  const last = useRef<string | null>(null);
  const id = useId();
  const { api, epoch, projectId, checkout, overview } = host;
  useEffect(() => {
    const abort = new AbortController();
    void api.changes({ expectedEpoch: epoch, projectId, comparison: "head", commit: null, knownRevision: null, worktree: checkout }, { signal: abort.signal, timeoutMilliseconds: 60_000 })
      .then(reply => { const read = changeListReply(reply, projectId, null); return read.kind === "list" ? { ...read.list, files: orderChanges(read.list.files) } : read.kind === "failed" ? read.status : "read_failed"; }, () => "read_failed")
      .then(value => { if (!abort.signal.aborted) setFiles(value); });
    return () => abort.abort();
  }, [api, epoch, projectId, checkout]);
  // The message of the last commit is there to be changed, unless something else was typed already.
  useEffect(() => {
    if (!amend || !overview.head) return;
    const abort = new AbortController();
    void api.commit({ expectedEpoch: epoch, projectId, worktree: checkout, commit: overview.head }, { signal: abort.signal }).then(reply => {
      if (abort.signal.aborted || reply.status !== "ok" || !reply.message) return;
      last.current = reply.message;
      setMessage(current => current.trim() ? current : reply.message!);
    }, () => { });
    return () => abort.abort();
  }, [amend, api, epoch, projectId, checkout, overview.head]);
  const listed = files && typeof files !== "string" ? files.files : [];
  const chosen = listed.filter(file => !left.has(file.path));
  const valid = !!message.trim() && (chosen.length > 0 || amend) && files !== null;
  const branch = overview.branches.find(item => item.current);
  const canPush = !!branch && overview.remotes.length > 0;
  const commit = () => work.run(() => host.git.run("commit", t("Committing…"), () => api.commitChanges({ expectedEpoch: epoch, projectId, worktree: checkout, message: message.trim(), amend,
    // A renamed file is committed under both its names.
    paths: chosen.flatMap(file => file.originalPath && file.status === "renamed" ? [file.originalPath, file.path] : [file.path]) }, { timeoutMilliseconds: 600_000 })), amend ? t("The commit was amended") : t("Committed"));
  const push = async () => {
    if (!await commit() || !branch) return;
    const remote = overview.remotes.find(item => item.name === "origin") ?? overview.remotes[0];
    const running = t("Pushing {name}…", { name: branch.name }), done = t("Pushed {name}", { name: branch.name });
    await host.perform(pushAction(overview, branch, false) ?? { action: "push", name: branch.name, remote: remote.name, setUpstream: true }, running, done);
  };
  const toggle = (file: ChangedFile) => setLeft(current => { const next = new Set(current); if (!next.delete(file.path)) next.add(file.path); return next; });
  return <GitForm wide title={amend ? t("Amend the last commit") : t("Commit")} subject={<><AppIcon name="branch" size={13} />{currentName(overview)}</>} submit={amend ? t("Amend") : t("Commit")} valid={valid} busy={work.busy}
    failure={work.failure} onClose={host.onClose} onSubmit={() => void commit()}
    extra={canPush && !amend && <Button disabled={!valid || work.busy} onClick={() => void push()}>{t("Commit and push")}</Button>}>
    <FormGroup label={t("Message")} labelFor={id}>
      <TextArea id={id} fill rows={5} value={message} className="git-message" onChange={event => setMessage(event.target.value)}
        onKeyDown={event => { if (event.key === "Enter" && (event.ctrlKey || event.metaKey) && valid && !work.busy) { event.preventDefault(); void commit(); } }} /></FormGroup>
    <div className="git-commit-files-header">
      <Checkbox checked={listed.length > 0 && chosen.length === listed.length} indeterminate={chosen.length > 0 && chosen.length < listed.length} disabled={!listed.length}
        label={t("{chosen} of {count} files", { chosen: chosen.length, count: listed.length })} onChange={() => setLeft(chosen.length === listed.length ? new Set(listed.map(file => file.path)) : new Set())} />
      <Checkbox checked={amend} disabled={!overview.head} label={t("Amend the last commit")} onChange={event => {
        const next = event.currentTarget.checked;
        setAmend(next);
        // The message of the last commit goes with the choice, unless it was changed.
        if (!next && message === last.current) setMessage("");
      }} />
    </div>
    <div className="git-commit-files" role="group" aria-label={t("Files")}>
      {files === null ? <div className="git-loading"><ActivitySpinner size={18} /></div> : typeof files === "string" ? <p className="git-empty">{t(gitStatusText(files))}</p>
        : !listed.length ? <p className="git-empty">{t("The work tree matches the last commit.")}</p>
        : listed.map(file => <Checkbox key={file.path} checked={!left.has(file.path)} onChange={() => toggle(file)} labelElement={<span className="git-commit-file" title={file.path}>
          <span className="changes-status" data-status={file.status} title={t(changeLabel(file.status))}>{changeLetter(file.status)}</span><bdi>{file.path}</bdi></span>} />)}
    </div>
    {files && typeof files !== "string" && files.truncated && <Callout intent="warning" compact>{t("More files changed than are listed: a commit made here leaves the others out.")}</Callout>}
    {amend && branch?.upstream && branch.ahead === 0 && !branch.gone && <Callout intent="warning" compact>{t("The last commit was pushed: after this it has to be force pushed.")}</Callout>}
  </GitForm>;
}

/** The dialog that is open, if one is. */
export function GitDialogs({ host, dialog }: { host: GitDialogHost; dialog: GitDialog }) {
  switch (dialog.kind) {
    case "branch": return <BranchDialog host={host} dialog={dialog} />;
    case "rename": return <RenameDialog host={host} dialog={dialog} />;
    case "upstream": return <UpstreamDialog host={host} dialog={dialog} />;
    case "publish": return <PublishDialog host={host} dialog={dialog} />;
    case "tag": return <TagDialog host={host} dialog={dialog} />;
    case "remote": return <RemoteDialog host={host} dialog={dialog} />;
    case "stash": return <StashDialog host={host} />;
    case "worktree": return <WorktreeDialog host={host} dialog={dialog} />;
    case "removeWorktree": return <RemoveWorktreeDialog host={host} dialog={dialog} />;
    case "commit": return <CommitDialog host={host} dialog={dialog} />;
    case "merge": return <MergeDialog host={host} dialog={dialog} />;
    case "rebase": return <RebaseDialog host={host} dialog={dialog} />;
    case "interactive": return <InteractiveRebaseDialog host={host} dialog={dialog} />;
    case "reset": return <ResetDialog host={host} dialog={dialog} />;
    case "confirm": return <ConfirmDialog host={host} dialog={dialog} />;
  }
}
