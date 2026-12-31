// The HTTP API of the Mobile plugin's server (src/CodeAlta.Plugin.Mobile), as the phone page reads it. Same origin as the page.

/** A command CodeAlta runs for a session, independently of its agent's turn. */
export type BackgroundJob = Readonly<{
  id: string;
  state: "running" | "succeeded" | "failed" | "timed_out" | "cancelled";
  title?: string | null;
  command: string;
  folder: string;
  startedAt: string;
  endedAt?: string | null;
  exitCode?: number | null;
}>;

/** Running jobs and the jobs that ended in the last ten minutes. */
export type JobPage = Readonly<{ jobs: readonly BackgroundJob[]; error: string | null }>;

/** A bounded tail of a job's output, read while it runs or after it ends. */
export type JobOutput = Readonly<{ job: BackgroundJob; text: string; truncated: boolean; error: string | null }>;

/** What the computer reaches of a machine now: online and answering, being reached, out of reach, or not letting this computer in. */
export type MachineState = "online" | "connecting" | "offline" | "unauthorized";

/** How a machine is reached: straight from the computer, or relayed by the server of the person. Null while it is not reached. */
export type MachinePath = "direct" | "relayed";

/** What the person may do on a machine: read its sessions, drive them, start new ones. */
export type MachineCan = Readonly<{ view: boolean; drive: boolean; start: boolean }>;

/** A machine of `GET /api/machines`: this computer (`this`, id `local`) or one it reaches. `features` lists what it offers the phone. */
export type Machine = Readonly<{
  id: string;
  /** For this computer (`id` stays `local`): its id in the fleet, which the sessions of other machines name it by (`parentMachineId`). */
  deviceId?: string | null;
  name: string;
  this: boolean;
  state: MachineState;
  path: MachinePath | null;
  /** When the machine was last reached: what an offline machine says of itself. */
  lastSeen: string | null;
  can: MachineCan;
  features: readonly string[];
  /** How many of its sessions wait for the person. */
  waiting: number;
}>;

/** `GET /api/machines`. */
export type MachinePage = Readonly<{ machines: readonly Machine[]; error: string | null }>;

/** What a session is doing: working, running tools, thinking, or nothing. */
export type LiveState = "idle" | "running" | "tools" | "thinking";

/** The folded activity of a session's last turn, as the server sums it up for the one line of its card. */
export type ActivityFacts = Readonly<{
  state?: "running" | "done" | "failed";
  headline: string;
  names?: string | null;
  thoughts: number;
  tools: number;
  succeeded: number;
  failed: number;
  running?: number;
  /** What the running tool works on, as the line of a running activity says it. */
  current?: string | null;
  startedAt?: string | null;
  endedAt?: string | null;
}>;

/** The live state of a session, as the list and the `session` events of `/api/events` give it. */
export type Live = Readonly<{
  id: string;
  /** The machine of the session; absent from an older CodeAlta, which lists this computer only. */
  machineId?: string | null;
  projectId?: string | null;
  live: LiveState;
  kind: "user" | "assistant" | "writing" | "activity" | "error" | null;
  line: string | null;
  at: string | null;
  activity: ActivityFacts | null;
  canSteer: boolean;
  /** The ask the session waits on, which the page reads again when it changes; null when it waits for none (an older CodeAlta does not say). */
  asking?: AskMark | null;
  /** The permission requests the session waits on, which the page reads again when they change; null when it waits for none (an older CodeAlta does not say). */
  approving?: ApprovalMark | null;
  /** What the model suggested as the next prompt once the last turn ended; null once another one started (an older CodeAlta does not say). */
  suggestion?: string | null;
}>;

/** The ask of a session, as the live stream says it: what changes when an answer goes, or did not reach the session. */
export type AskMark = Readonly<{ id: string; revision: string; state: Ask["state"]; immediate: boolean; kind?: string | null }>;

/** The permission requests of a session, as the live stream says them: the first one and how many were read. */
export type ApprovalMark = Readonly<{ id: string; count: number }>;

/** What a session asks permission for, with what the desktop shows of it. */
export type ApprovalRequest = Readonly<{
  id: string;
  kind: "commandExecution" | "fileChange" | "skill" | "sessionDeletion";
  command: string | null;
  workingDirectory: string | null;
  grantRoot: string | null;
  reason: string | null;
  /** Too long to show in full: allowing it allows more than what is shown. */
  shortened: boolean;
  /** A sandboxed session asks to run the command outside its sandbox. */
  outsideSandbox: boolean;
  skill: Readonly<{ server: string | null; name: string }> | null;
  /** The lines that say what a request of another kind asks: the sessions of a `sessionDeletion`, one per line. */
  detail?: string | null;
  /** How many sessions a `sessionDeletion` deletes, the sessions below included. */
  count?: number;
}>;

/** The first permission requests of a session. */
export type ApprovalPage = Readonly<{ requests: readonly ApprovalRequest[]; hasMore: boolean; error: string | null; automation?: ApprovalAutomation | null }>;

/** The run of the automation that started a session, and whether it waits for the person: they can take it over. */
export type ApprovalAutomation = Readonly<{ runId: string | null; name: string | null; waiting: boolean }>;

/** A run that waits for the person: of this computer, or of a machine of their server that told them, such as a run of their team. */
export type WaitingRun = Readonly<{ runId: string; automationId: string; name: string | null; machineId: string | null; machine: string | null; sessionId: string | null; since: string | null }>;

/** The runs that wait for the person. */
export type WaitingPage = Readonly<{ runs: readonly WaitingRun[]; error: string | null }>;

/** What became of a take-over of a run. */
export type TakeOverResult = Readonly<{ ok: boolean; error: string | null }>;

/** An answer to a permission request. */
export type ApprovalAnswer = Readonly<{ requestId: string; decision: "allow_once" | "deny" }>;

/** What became of an answer to a permission request. */
export type ApprovalResult = Readonly<{ ok: boolean; status: string; error: string | null }>;

/** A space of the computer: its name, and the color and icon the desktop shows it with. */
export type Space = Readonly<{ id: string; name: string; color: string | null; icon: string | null }>;

/** What a session runs on: the provider, the model and the reasoning effort, with the names the desktop shows. */
export type SessionModel = Readonly<{ provider: string; providerName: string | null; id: string | null; name: string | null; reasoning: string | null }>;

/** A session of the list, or one read alone. */
export type Session = Readonly<{
  id: string;
  /**
   * The machine the session is on, and its display name; absent from an older CodeAlta, and for this computer (`local`).
   * The page names a session by its machine and its id together (`machines.ts`).
   */
  machineId?: string | null;
  machine?: string | null;
  /** The machine of `parentId` when it is another one than the session's own. */
  parentMachineId?: string | null;
  /** What the machine of the session is now, what the person may do there and what it offers: the page prefers `GET /api/machines` when it has it. */
  machineState?: MachineState | null;
  can?: Partial<MachineCan> | null;
  features?: readonly string[] | null;
  title: string | null;
  projectId: string | null;
  project: string | null;
  space?: Space | null;
  model?: SessionModel | null;
  /** The agent prompt. */
  agent?: Readonly<{ id: string; name: string | null }> | null;
  /** The folder name of the git worktree the session works in. */
  worktree?: string | null;
  /** The session that started this one: a sub-agent. */
  parentId?: string | null;
  /** The title of that session, when the phone sees it. */
  parentTitle?: string | null;
  summary: string | null;
  lastActivity: string | null;
  live: Live | null;
  /** The session is archived: out of the list, found by a search, read with Restore in place of the prompt. */
  archived?: boolean | null;
}>;

/** A page of `GET /api/sessions`. */
export type SessionPage = Readonly<{
  sessions: readonly Session[];
  next: number;
  hasMore: boolean;
  /** The parents of sub-agents of the page that no page gave yet, which the list shows them under; not counted in `next`. */
  parents?: readonly Session[];
  /** The projects the page keeps to; empty for every project. */
  projects: readonly string[];
  machine: string;
  /** The spaces the phone sees; empty when it sees every space. */
  spaces?: readonly Space[];
  error: string | null;
}>;

/** A message of a conversation that the index of search found: a prompt or a final answer. */
export type SearchMessage = Readonly<{
  sessionId: string;
  /** The timeline message to reveal, even if a more recent message contains the same words. */
  contentId?: string | null;
  /** The title of its session. */
  title: string | null;
  project: string | null;
  /** The part of the message around what was found, as plain text. */
  snippet: string;
  at: string | null;
  role: string | null;
}>;

/** What `GET /api/search` found on this computer, in the projects the phone keeps to. */
export type SearchPage = Readonly<{
  query: string;
  /** The sessions whose title, project or id holds every word, the best first. */
  sessions: readonly Session[];
  /** The archived sessions found the same way, which the phone opens to read without restoring them. */
  archived: readonly Session[];
  messages: readonly SearchMessage[];
  /** The index of search is off on this computer: only the titles were searched. */
  searchOff: boolean;
  machine: string;
  error: string | null;
}>;

/**
 * A file of a user message: its title, its type and the id of its saved copy, a name without a folder (never a path of the
 * computer), by which a later page can ask for an image.
 */
export type EventAttachment = Readonly<{ title: string; mediaType: string; id: string }>;

/**
 * An image of the timeline. A saved copy of the session (an image a tool gave the model) has the `id` the page asks
 * `GET /api/sessions/<id>/images/<image>` for; a picture of the disk that an answer shows has its position in the answer
 * (`GET /api/sessions/<id>/linked-images/<seq>/<position>`) and `src`, its target as the Markdown writes it.
 */
export type EventImage = Readonly<{ title: string; mediaType?: string | null; id: string; src?: string | null }>;

/** A step a script of Code Mode declares (`meta.steps`). */
export type WorkflowStepDeclaration = Readonly<{ id: string; title: string }>;

/**
 * The facts of a record of a run of a script of Code Mode (`workflow.*` events): its run, the tool call that runs it, and
 * what the record says of a step, of a session the script started, of a wait or of its end.
 */
export type WorkflowFacts = Readonly<{
  runId: string; callId?: string | null; stepId?: string | null; childSessionId?: string | null; status?: string | null; title?: string | null;
  message?: string | null; durationMs?: number | null; wakeAt?: string | null; steps?: readonly WorkflowStepDeclaration[] | null;
  /** For the start of a run: the host started it to run a script of the library for the user, so its value is for the user. */
  forUser?: boolean | null;
}>;

/**
 * An event of a session's timeline (`GET /api/sessions/<id>/events`); a user message names its files in `attachments`. A
 * message the host sent names what it is (`provenance`) and the session it comes from (`sourceSessionId`); a call of a
 * script names the call that runs it (`parentId`); a `tool.*` event comes for the `images` a tool gave the model, an answer
 * lists the pictures of the disk it shows; a `workflow.*` event has the facts of a run of a script.
 */
export type TimelineEvent = Readonly<{
  seq: number; at: string | null; kind: string; text: string | null; activityId: string | null; attachments?: readonly EventAttachment[] | null;
  /** The identity of a prompt or answer that can be found by the search index. */
  contentId?: string | null;
  provenance?: string | null; sourceSessionId?: string | null; parentId?: string | null; images?: readonly EventImage[] | null; workflow?: WorkflowFacts | null;
  /** For a tool call: what it works on, on one line (its command, its file...). The rest is read when the phone opens it. */
  subject?: string | null;
}>;

/** The events of a session after a sequence number. */
export type EventPage = Readonly<{ since: number; events: readonly TimelineEvent[]; error: string | null }>;

/**
 * A page of a session's timeline from its end (`GET /api/sessions/<id>/events/latest`): `since` is the last sequence number
 * read, `before` the first one of the page, which the next page asks for, and `hasMore` says whether events come before it.
 */
export type LatestEventPage = EventPage & Readonly<{ before: number | null; hasMore: boolean }>;

/** A project a session can be started in. */
export type Project = Readonly<{ id: string; path: string; name: string; /** The space a new session of the project goes to. */ space?: Space | null }>;

/** A label and the visible projects under it, including its sub-labels. */
export type ProjectLabel = Readonly<{ id: string; name: string; projects: readonly string[]; space?: Space | null }>;

/** `GET /api/projects`. */
export type ProjectList = Readonly<{ projects: readonly Project[]; labels?: readonly ProjectLabel[]; default: string | null; error: string | null }>;

/** A model a session can be started with. `imageInput` is true only when the model says it reads images. */
export type ModelOption = Readonly<{ provider: string; id: string; name: string; providerName: string; efforts: readonly string[]; defaultEffort: string | null; imageInput?: boolean | null }>;

/** An agent prompt. */
export type PromptOption = Readonly<{ id: string; name: string; description: string | null }>;

/** A model tier of the settings: its model, or why it has none. */
export type TierOption = Readonly<{ tier: string; label?: string | null; description?: string | null; provider: string | null; model: string | null; reasoning: string | null; error: string | null }>;

/** Model tiers for the destination of a new session. */
export type TierOptions = Readonly<{ tiers?: readonly TierOption[]; error: string | null }>;

/** A permission mode a session can be given: its id, and the name and description alta gives it (the page names those it knows). */
export type PermissionModeOption = Readonly<{ id: string; name?: string | null; description?: string | null }>;

/** `GET /api/options`. */
export type Options = Readonly<{
  models: readonly ModelOption[];
  prompts: readonly PromptOption[];
  tiers: readonly TierOption[];
  /** Whether the phone can read the tiers for the destination project or chat. */
  scopedTiers?: boolean;
  defaultTier: string | null;
  defaults: Readonly<{ provider: string | null; model: string | null; reasoning: string | null; prompt: string | null }> | null;
  /** The modes a new session of each provider can start in; a provider that offers none is not there. */
  permissionModes?: Readonly<Record<string, readonly PermissionModeOption[]>>;
  /** The order the settings of each provider put its models in (`provider`, `name`, `name_version`); a provider not there keeps the order given. */
  modelsOrders?: Readonly<Record<string, string>>;
  error: string | null;
}>;

/** A model of the provider of a session, as its composer offers it. `imageInput` is true only when the model says it reads images. */
export type ChoiceModel = Readonly<{ id: string; name: string; efforts: readonly string[]; startEffort: string | null; imageInput?: boolean | null }>;

/** `GET /api/sessions/<id>/choices`: what the composer of the session offers, as the desktop's does. */
export type SessionChoices = Readonly<{
  /** What the session runs on now; a null permission mode is the provider's. */
  current: Readonly<{
    provider: string | null; providerName: string | null; model: string | null; modelName: string | null; reasoning: string | null;
    agent: string | null; agentName: string | null; permissionMode: string | null;
  }>;
  models: readonly ChoiceModel[];
  /** The order the settings of the provider put the models in (`provider`, `name`, `name_version`); null keeps the order given. */
  modelsOrder?: string | null;
  prompts: readonly Readonly<{ id: string; name: string }>[];
  /** Empty when the provider offers no mode. */
  permissionModes: readonly PermissionModeOption[];
  /** The providers of its space it can be moved to while it is idle; absent from an older CodeAlta, which moves none. */
  providers?: readonly Readonly<{ id: string; name: string }>[];
  error: string | null;
}>;

/** A file sent with a prompt: its name, its type and its content, as the desktop composer sends them. */
export type PromptAttachment = Readonly<{ title: string; mediaType: string; base64: string }>;

/** How a prompt goes to a session. */
export type PromptMode = "send" | "steer" | "queue";

/** What a send or a queue changes of the session, chosen on the phone: each stays the session's. */
export type PromptSelection = Readonly<{ model?: string; reasoning?: string; agent?: string; permissionMode?: string }>;

/** `POST /api/sessions`: a session in `project`, or a chat (in no project) with `chat`. */
export type NewSessionRequest = Readonly<{
  project?: string; chat?: boolean; text: string; tier?: string; provider?: string; model?: string; reasoning?: string; prompt?: string; permissionMode?: string; worktree?: boolean;
  attachments?: readonly PromptAttachment[];
}>;

/** What `POST /api/sessions` answers; `machineId` says where the session was started when it was not this computer. */
export type NewSessionResult = Readonly<{ id: string; machineId?: string | null; pending?: boolean; sendError?: string | null; warning?: string | null; error?: string | null }>;

/** What the commands of a session answer. */
export type ActionResult = Readonly<{
  ok?: boolean; mode?: PromptMode; pending?: boolean; error?: string | null;
  /** The prompt waits in the queue of the session, under this id: it can be removed. */
  queueItemId?: string | null;
  /** The prompt was steered into the run: this id takes it back, until the run gives it to the model. */
  withdrawalId?: string | null;
}>;

/**
 * A prompt that waits in the queue of a session. `by` is `agent` for the next step an agent session queued (its own, or
 * another's), with the session that queued it in `sourceSessionId`; null for a person.
 */
export type QueuedPrompt = Readonly<{
  id: string; text: string; at?: string | null; state?: string | null; files?: readonly Readonly<{ title: string; mediaType?: string | null }>[];
  by?: "agent" | null; sourceSessionId?: string | null;
}>;

/** `GET /api/sessions/<id>/queue`: the prompts in the order they will be sent. */
export type QueuePage = Readonly<{ items: readonly QueuedPrompt[]; error: string | null }>;

/** What became of a removal from the queue: `sending` when the session is taking the prompt. */
export type UnqueueResult = Readonly<{ status: "removed" | "sending" | "not_found" | null; error: string | null }>;

/** What became of taking back a steered prompt: false when the model has it, or the run ended. */
export type UnsteerResult = Readonly<{ withdrawn: boolean; error: string | null }>;

/** One tool call, read when the phone opens it (`GET /api/sessions/<id>/tools/<activity id>`). */
export type ToolCallDetail = Readonly<{
  activityId?: string; kind?: string; phase?: string; name?: string | null; startedAt?: string | null; at?: string | null;
  command?: string | null;
  /** The folder the call asked to run in, when it names one. */
  workingDirectory?: string | null;
  /** The folder the session works in: its worktree, when it has one. */
  sessionFolder?: string | null;
  exitCode?: number | null;
  /** What the call reported when it failed. */
  failure?: string | null;
  /** The start of its arguments. */
  arguments?: string | null; argumentsLength?: number;
  /** A short part of its output: the end of what a command printed, the start of anything else. */
  output?: string | null; outputOffset?: number; outputLength?: number;
  /** The start of its diff. */
  diff?: string | null; diffLength?: number;
  readFiles?: readonly string[]; modifiedFiles?: readonly string[];
  error: string | null;
}>;

/** Which page of an output to read: where it says the most, the page from a character, or the page before one. */
export type ToolOutputPlace = Readonly<{ offset?: number; before?: number }>;

/** A page of the output of a tool call, from its character `outputOffset` (`GET /api/sessions/<id>/tools/<activity id>/output`). */
export type ToolOutputPage = Readonly<{ output?: string | null; outputOffset?: number; outputLength?: number; error: string | null }>;

/** A page of a file that a message links, with its full path and, on the page around them, where in the file the lines the link names are (`GET /api/sessions/<id>/file`). */
export type LinkedFilePage = ToolOutputPage & Readonly<{ path?: string | null; markStart?: number; markEnd?: number }>;

/** A question of an ask: answered with one or more of its choices, with text, or both. */
export type AskQuestion = Readonly<{
  title: string;
  question: string;
  description: string | null;
  choices: readonly Readonly<{ title: string; description: string | null }>[];
  allowMultiSelect?: boolean;
  isOptional?: boolean;
  freeform: Readonly<{ title: string | null; placeholder: string | null }> | null;
}>;

/** What a review request asks the user to review. */
export type AskReview = Readonly<{
  kind: "file" | "changes" | "branch" | "elsewhere";
  /** The file of a `file` review, relative to the folder of the session. */
  path: string | null;
  title: string | null;
  /** The message of the agent, in Markdown. */
  message: string | null;
  /** The comments the user wrote on the computer that the answer sends; null when the computer cannot say. */
  comments: number | null;
}>;

/** The ask a session waits on: the questions an agent asks the user, or a review it requests. */
export type Ask = Readonly<{
  id: string;
  /**
   * What the ask is: `questions` (or nothing, as an older CodeAlta says it) to answer on the phone, `review` of a file or of
   * changes, or `elsewhere` for any other kind of a machine that the phone does not know how to answer: that one is never
   * offered as a question.
   */
  kind?: "questions" | "review" | "elsewhere" | (string & {}) | null;
  /** The revision an answer names: it changes when the ask waits again after an answer the session did not take. */
  revision: string;
  state: "pending" | "submitting" | "indeterminate";
  /** A question of a script, which waits for the answer while its turn runs: shown at once (an older CodeAlta does not say). */
  immediate?: boolean;
  questions: readonly AskQuestion[];
  review: AskReview | null;
}>;

/** `GET /api/sessions/<id>/ask`. */
export type AskPage = Readonly<{ ask: Ask | null; error: string | null }>;

/** `GET /api/sessions/<id>/ask/file?ask=<askId>`: the file of a `file` review, or why the computer cannot read it. */
export type AskFile = Readonly<{ text?: string | null; truncated?: boolean; error: string | null }>;

/** The verdict of a review. */
export type AskVerdict = "approved" | "changes_requested" | "commented";

/** `POST /api/sessions/<id>/ask/answer`; a cancel sends the first three only. */
export type AskAnswerRequest = Readonly<{
  actionId: string;
  askId: string;
  revision: string;
  answers: readonly Readonly<{ question: number; choices: readonly number[]; text: string | null }>[];
  review?: Readonly<{ verdict: AskVerdict; overall: string | null }>;
}>;

/** What an answer or a cancel became: `admitted` and `cancelled` reached the session; `pending` while the session takes it. */
export type AskResult = Readonly<{ ok: boolean; status: string; pending?: boolean; error: string | null }>;

/** Where a work item is for the person: waiting for a decision, being done, set aside, or closed. */
export type WorkStage = "todo" | "running" | "later" | "closed";

/** How many work items are in each stage, across the projects the phone keeps to. */
export type WorkStageCounts = Readonly<Record<WorkStage, number>>;

/** Which work items `GET /api/work` lists: the open stages (`todo`, `running`, `later`) or `closed`. */
export type WorkItemListStatus = "open" | "closed";

/**
 * A task or a plan of a project of this computer (`.alta/tasks`, `.alta/plans`). `status` is what its file says (a task:
 * `pending`, `later`, `done`, `dismissed`; a plan: `draft`, `approved`, `in-progress`, `blocked`, `done`); `category` is why a
 * task exists (`gap`, `problem`, `improvement`); `session` is the session that carries it out, when the phone sees it.
 */
export type WorkItem = Readonly<{
  projectId: string; project: string | null; kind: "task" | "plan"; id: string; shortId: string | null; title: string; summary: string | null;
  category: string | null; status: string; statusText: string | null; stage: WorkStage; tags: readonly string[]; created: string | null; file: string | null;
  session: Readonly<{ id: string; title: string | null }> | null;
}>;

/** `GET /api/work`: the open or closed work items of the projects the phone keeps to, with the count of each stage. */
export type WorkItemList = Readonly<{ items: readonly WorkItem[]; counts?: WorkStageCounts; projects?: readonly string[]; plansFolders?: Readonly<Record<string, string>>; truncated?: boolean; error: string | null }>;

/** `GET /api/work/<project>/<kind>/<id>`: an item with its Markdown. */
export type WorkItemPage = Readonly<{ item: WorkItem; markdown: string; truncated: boolean; error: string | null }>;

/** What the phone does to a work item, as the Work items tab of the desktop does. */
export type WorkItemAction = "later" | "reopen" | "complete" | "dismiss" | "ready";

/** `POST /api/work/<project>/<kind>/<id>/act`: the item as it is now; none when its file is gone. */
export type WorkItemActResult = Readonly<{ ok?: boolean; error?: string | null; item?: WorkItem | null }>;

/** `POST /api/work/<project>/<kind>/<id>/start`: what the new session runs with, as a new session of the phone. */
export type WorkItemStartRequest = Readonly<{ tier?: string; provider?: string; model?: string; reasoning?: string; prompt?: string; permissionMode?: string; worktree?: boolean }>;

/** Whether a session works now. */
export const isBusy = (state: LiveState | null | undefined): boolean => state === "running" || state === "tools" || state === "thinking";

/** A project or session key in the merged list. Ids on this computer keep their original form. */
export const machineKey = (machine: string | null | undefined, id: string): string =>
  !machine || machine === "local" ? id : `@${encodeURIComponent(machine)}/${id}`;
