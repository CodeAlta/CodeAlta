import type { ArtifactOperated } from "./artifactEditorCalls";
/** An open view of an artifact, as the host returns it: the address of its frame, and what the artifact is. */
export type ArtifactViewOpened = Readonly<{
  token: string; url: string; prefix: string; folder: string; id?: string | null; title?: string | null; description?: string | null;
  typeId?: string | null; revision: string; trust: string; hasCode: boolean; scope?: string | null; projectId?: string | null; network: readonly string[];
  /** Whether its page may save files where the person says. */
  downloads?: boolean | null;
  /** Whether the copy came from outside the projects: its page says nothing to a session. */
  fromOutside?: boolean | null;
  /** The libraries its manifest names that are nowhere (`name@major`): its page is served nothing for them. */
  missingLibraries?: readonly string[] | null;
  /** Whether the artifact already has a valid preview banner on disk (or a custom declared banner). */
  hasBanner?: boolean | null;
  /** Whether the artifact's manifest declares a custom banner path other than `card/banner.jpg`. */
  hasCustomBanner?: boolean | null;
  /** What its files were when the view opened: see `ArtifactsHost.changed`. */
  stamp: string;
  /** What a trust of this copy covers; null when nothing of it needs trust. */
  asks?: ArtifactViewAsks | null;
  /** The tweaks its manifest declares, with the values its page starts with. */
  tweaks?: readonly ArtifactViewTweak[] | null;
  /** The editor of its type, a script of the plugin of the type shown beside the page; null when the type has none or the copy is not changed here. */
  editor?: Readonly<{ path: string; pluginKey: string }> | null;
  /**
   * The name of the document in `folder`, when the view shows a plain HTML file of a project and no artifact: nothing
   * of it is commented, exported or saved.
   */
  document?: string | null;
}>;

/**
 * A tweak of an artifact: a control (`number`, `boolean`, `select`, `color` or `text`), and the value the page starts
 * with, as a text. `fromPage` is set for a control the page declared while it ran, which no manifest has: its value is
 * tried in the tab, and not saved.
 */
export type ArtifactViewTweak = Readonly<{
  id: string; label: string; kind: string; value?: string | null; min?: number | null; max?: number | null; step?: number | null; options: readonly string[];
  fromPage?: boolean;
}>;

/** What a trust of a copy of an artifact covers: what a person is shown before they decide. */
export type ArtifactViewAsks = Readonly<{
  hash: string; canBeTrusted: boolean; pluginFiles: readonly string[]; packages: readonly string[]; network: readonly string[]; downloads: boolean; sessions: boolean;
  problems: readonly string[];
}>;

/** What became of a request to trust an artifact: the person confirmed, said no, could not be asked, or the artifact is no longer what was shown. */
export type ArtifactTrustAnswer = "trusted" | "declined" | "unavailable" | "changed" | "failed";

type ViewReply = Readonly<{ status: string; view?: ArtifactViewOpened | null }>;

/** A comment of a thread of the review of an artifact. */
export type ArtifactComment = Readonly<{ id: string; author: string; authorKind: string; createdAt: string; updatedAt?: string | null; body: string }>;

/** A thread of the review of an artifact: what it is about, and its comments. */
export type ArtifactThread = Readonly<{
  id: string; status: string; kind: string; page?: string | null; selector?: string | null; text?: string | null; comments: readonly ArtifactComment[];
  /** The area of the page a thread about no element is about, in the pixels of the page. */
  rect?: Readonly<{ x: number; y: number; width: number; height: number }> | null;
  /** Whether the review keeps a picture of what the thread is about. */
  hasPicture?: boolean | null;
  /** Optional persisted JSON type-specific anchor (e.g. `{ slideId, nodeId, step }`). */
  typeAnchor?: string | null;
  /** What says that the thread is the one that was shown: a request to send it gives this back. */
  stamp?: string | null;
}>;

/** What a comment is about: an element of a document of the artifact, as its page described it, or an area of it (no selector, and a rectangle). */
export type ArtifactCommentAnchor = Readonly<{
  page: string; selector: string; text: string; rect: Readonly<{ x: number; y: number; width: number; height: number }> | null;
  typeAnchor?: string | null;
}>;

/** A format an artifact is exported to. */
export type ArtifactExportFormat = Readonly<{
  id: string;
  name: string;
  extension: string;
  description?: string | null;
  optionsSchema?: string | null;
}>;

/** Live progress snapshot of an active artifact export. */
export type ArtifactExportProgress = Readonly<{
  active: boolean;
  message?: string | null;
  completed?: number | null;
  total?: number | null;
}>;

/** Preflight loss preview for an export format and options at a specific revision. */
export type ArtifactExportPreviewResult = Readonly<{
  status: string;
  revision?: string | null;
  losses: readonly string[];
  totalLossCount: number;
}>;

/**
 * A place of a store an artifact can be kept in; `location` is null for where the store keeps the artifact already,
 * which then gets a new revision. `choice` names the place as the list showed it, with the sign-in of its store: a push
 * gives it back, and a place that is no longer that one is not written. `account` is who the store is signed in as,
 * when the store shows it.
 */
export type ArtifactExportPlace = Readonly<{ store: string; storeName: string; location?: string | null; name: string; kept: boolean; choice: string; account?: string | null }>;

/** Where an artifact can go: the formats of a file, the places of the stores the person connected, and the store it is kept in already. */
export type ArtifactLeaving = Readonly<{
  formats: readonly ArtifactExportFormat[];
  places: readonly ArtifactExportPlace[];
  kept: Readonly<{ store: string; storeName: string; revision?: string | null }> | null;
}>;

/** A revision of an artifact in its store. */
export type ArtifactRevision = Readonly<{ id: string; modifiedAt?: string | null; author?: string | null; summary?: string | null; pinned: boolean; current: boolean }>;

/** The revisions a store keeps of an artifact, the latest first, or why they are not there (`not_kept`, `failed`…). */
export type ArtifactRevisionsResult = Readonly<{ status: string; storeName?: string | null; revisions: readonly ArtifactRevision[] }>;

/** A secret found in what would leave: where it is, never the secret. */
export type ArtifactExportFinding = Readonly<{ path: string; line: number; rule: string; preview?: string | null }>;

/**
 * What became of an export: `ok` with the file, `cancelled`, `secrets` (it waits for the decision of the person: where
 * the secrets are, and the id that names it), `too_many`, `declined`, `invalid_name`, `failed`… For an artifact kept
 * in a store, `file` names the place, `stored` tells the revision that was written and whether somebody else saved at
 * the same time (the store then keeps both), and the status is also `conflict` (somebody saved a newer revision:
 * nothing was written), `refused`, or `changed` (the store or the artifact was no longer what the person chose once
 * they answered: nothing left).
 */
export type ArtifactExportResult = Readonly<{
  status: string; file?: string | null; findings: readonly ArtifactExportFinding[]; losses: readonly string[]; exportId?: string | null;
  totalLossCount?: number;
  stored?: Readonly<{ revision: string | null; currentRevision: string | null; conflict: boolean }>;
}>;

/** Bounded stage presence reported beside an agent session (never notes or draft text). */
export type ArtifactStagePresence = Readonly<{
  activeSlideId?: string | null;
  viewMode?: string | null;
  selectedSlideCount?: number;
  selectedNodeCount?: number;
}>;

/**
 * What a tab shows of an artifact: the document, whether the person comments, what they point at, what went wrong in
 * the page, and whether they try values of tweaks that are not saved.
 */
export type ArtifactShown = Readonly<{
  page: string | null; commenting: boolean; selector: string | null; text: string | null; problems: readonly string[]; dirty?: boolean; selection?: readonly string[];
  presence?: ArtifactStagePresence | null;
}>;

/** The most problems of a page the host is told of, and the most characters of each: the host looks at them whole, then keeps less. */
const shownProblems = 3, shownProblemLength = 2000;

/** The threads of a review, or why they are not there: the status the host gave (`read_only`, `failed`…). */
export type ArtifactThreadsResult = { threads: readonly ArtifactThread[]; error?: undefined } | { threads?: undefined; error: string };

type ThreadsReply = Readonly<{ status: string; threads?: readonly ArtifactThread[] | null }>;
type ExportReply = Readonly<{
  status: string; file?: string | null; findings?: readonly ArtifactExportFinding[] | null; losses?: readonly string[] | null; exportId?: string | null;
  totalLossCount?: number | null;
  store?: boolean | null; revision?: string | null; currentRevision?: string | null; conflict?: boolean | null;
}>;

/** The requests of the views of artifacts of the host (the `artifacts` service), injected for tests. */
export type ArtifactsApi = Readonly<{
  open(request: { expectedEpoch: string; folder: string; space?: string | null }): Promise<ViewReply>;
  reload(request: { expectedEpoch: string; token: string }): Promise<ViewReply>;
  close(request: { expectedEpoch: string; token: string }): Promise<unknown>;
  stamp(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; stamp?: string | null }>>;
  trust(request: { expectedEpoch: string; token: string; hash: string }): Promise<Readonly<{ status: string }>>;
  revoke(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string }>>;
  browse(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; url?: string | null }>>;
  viewState?(request: { expectedEpoch: string; token: string; active?: boolean | null; presenting?: boolean | null; stateJson?: string | null; registeredActions?: readonly string[] | null }): Promise<{ status: string }>;
  context(request: { expectedEpoch: string; token: string; sessionId: string | null; page: string | null; commenting: boolean; selector: string | null; text: string | null;
    problemCount: number; problems: string[] | null; dirty: boolean; selection: string[] | null;
    presence: { activeSlideId: string | null; viewMode: string | null; selectedSlideCount: number; selectedNodeCount: number } | null }): Promise<unknown>;
  formats(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; formats?: readonly ArtifactExportFormat[] | null;
    places?: readonly ArtifactExportPlace[] | null; kept?: ArtifactLeaving["kept"] }>>;
  export(request: { expectedEpoch: string; token: string; format: string; includeReview: boolean; options?: string | null; expectedRevision?: string | null; attemptId?: string | null }): Promise<ExportReply>;
  previewExport?(request: { expectedEpoch: string; token: string; format: string; includeReview: boolean; options?: string | null; expectedRevision?: string | null }): Promise<Readonly<{
    status: string; revision?: string | null; losses?: readonly string[] | null; totalLossCount?: number | null;
  }>>;
  push(request: { expectedEpoch: string; token: string; choice: string; includeReview: boolean; attemptId?: string | null }): Promise<ExportReply>;
  revisions(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; storeName?: string | null; revisions?: readonly ArtifactRevision[] | null }>>;
  exportDecide(request: { expectedEpoch: string; token: string; exportId: string; allow: boolean }): Promise<ExportReply>;
  exportProgress?(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; active?: boolean; message?: string | null; completed?: number | null; total?: number | null }>>;
  exportCancel?(request: { expectedEpoch: string; token: string; attemptId?: string | null }): Promise<Readonly<{ status: string }>>;
  exportReveal?(request: { expectedEpoch: string; token: string; path: string }): Promise<Readonly<{ status: string }>>;
  exportOpen?(request: { expectedEpoch: string; token: string; path: string }): Promise<Readonly<{ status: string }>>;
  saveTweaks(request: { expectedEpoch: string; token: string; values: { id: string; value: string }[] }): Promise<Readonly<{ status: string }>>;
  operate(request: { expectedEpoch: string; token: string; operation: string; input: string | null; expectedRevision: string }): Promise<ArtifactOperated>;
  invoke(request: { expectedEpoch: string; token: string; handler: string; input: string | null }): Promise<Readonly<{ status: string; output?: string | null }>>;
  download(request: { expectedEpoch: string; token: string; name: string; content: string }): Promise<Readonly<{ status: string }>>;
  comments(request: { expectedEpoch: string; token: string }): Promise<ThreadsReply>;
  comment(request: { expectedEpoch: string; token: string; page: string | null; selector: string | null; text: string | null;
    rect: { x: number; y: number; width: number; height: number } | null; body: string; picture?: string | null; typeAnchor?: string | null }): Promise<ThreadsReply>;
  capture(request: { expectedEpoch: string; token: string; x: number; y: number; width: number; height: number; viewportWidth?: number; viewportHeight?: number }): Promise<Readonly<{ status: string; id?: string | null }>>;
  captureBanner?(request: { expectedEpoch: string; token: string; x: number; y: number; width: number; height: number; viewportWidth?: number; viewportHeight?: number; force?: boolean }): Promise<Readonly<{ status: string }>>;
  refreshBanner?(request: { expectedEpoch: string; folder: string }): Promise<Readonly<{ status: string; error?: string | null }>>;
  picture(request: { expectedEpoch: string; token: string; thread: string }): Promise<Readonly<{ status: string; png?: string | null }>>;
  reply(request: { expectedEpoch: string; token: string; thread: string; body: string }): Promise<ThreadsReply>;
  editComment(request: { expectedEpoch: string; token: string; thread: string; comment: string; body: string }): Promise<ThreadsReply>;
  deleteComment(request: { expectedEpoch: string; token: string; thread: string; comment?: string | null }): Promise<ThreadsReply>;
  resolve(request: { expectedEpoch: string; token: string; thread: string }): Promise<ThreadsReply>;
  sendReview(request: { expectedEpoch: string; token: string; sessionId: string; threads: { id: string; stamp: string }[] }): Promise<Readonly<{ status: string; threads?: number | null }>>;
  inputsStatus?(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; slots?: readonly ArtifactInputSlotStatus[] | null }>>;
  inputsUpdate?(request: { expectedEpoch: string; token: string; slot: string; key?: string | null; expectedRevision?: string | null }): Promise<Readonly<{ status: string; revision?: string | null; error?: string | null }>>;
  inputsDetach?(request: { expectedEpoch: string; token: string; slot: string; key?: string | null; expectedRevision?: string | null }): Promise<Readonly<{ status: string; revision?: string | null; error?: string | null }>>;
  importAsset?(request: { expectedEpoch: string; token: string; sourcePath?: string | null; rights?: string; family?: string | null; weight?: string | null; license?: string | null; fileName?: string | null; contentBase64?: string | null }): Promise<Readonly<{ status: string; path?: string | null; revision?: string | null; error?: string | null }>>;
  fontCatalog?(request: { expectedEpoch: string; token?: string | null; query?: string | null; category?: string | null; limit?: number | null; curatedOnly?: boolean }): Promise<Readonly<{
    status: string;
    fonts?: readonly ArtifactFontCatalogItem[] | null;
    totalCount?: number;
    source?: string | null;
    offline?: boolean;
    localFonts?: readonly string[] | null;
  }>>;
  fontPreview?(request: { expectedEpoch: string; fontId: string }): Promise<Readonly<{
    status: string;
    fontId?: string | null;
    family?: string | null;
    format?: string | null;
    dataBase64?: string | null;
    fromCache?: boolean;
  }>>;
  installFont?(request: { expectedEpoch: string; token: string; fontId: string; weights?: readonly number[] | null; styles?: readonly string[] | null; subsets?: readonly string[] | null }): Promise<Readonly<{
    status: string;
    fontId?: string | null;
    family?: string | null;
    category?: string | null;
    stack?: string | null;
    license?: string | null;
    rights?: string | null;
    files?: readonly string[] | null;
    revision?: string | null;
    stamp?: string | null;
    localFonts?: readonly string[] | null;
    synced?: boolean;
    syncWarning?: string | null;
    error?: string | null;
  }>>;
  board?(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; boardJson?: string | null }>>;
  presentStart?(request: { expectedEpoch: string; token: string }): Promise<Readonly<{
    status: string; showId?: string | null; frozenRevision?: string | null; slideCount?: number | null; audienceUrl?: string | null; error?: string | null;
    slides?: readonly ArtifactPresentSpeakerSlide[] | null;
  }>>;
  presentStop?(request: { expectedEpoch: string; showId: string }): Promise<Readonly<{ status: string }>>;
  presentDisplays?(request: { expectedEpoch: string }): Promise<Readonly<{ status: string; displays?: readonly ArtifactPresentDisplay[] | null }>>;
  presentOpenAudienceWindow?(request: { expectedEpoch: string; showId: string; audienceUrl: string; title?: string | null; displayId?: string | null }): Promise<Readonly<{ status: string; displayId?: string | null; error?: string | null }>>;
  presentCommand?(request: { expectedEpoch: string; showId: string; commandJson: string }): Promise<Readonly<{ status: string; stateJson?: string | null }>>;
}>;

export type ArtifactPresentDisplay = Readonly<{
  id: string;
  name: string;
  isPrimary: boolean;
}>;

/** An open-source font family from the host's Fontsource catalog. */
export type ArtifactFontCatalogItem = Readonly<{
  id: string;
  family: string;
  category: string;
  weights: readonly number[];
  styles: readonly string[];
  subsets: readonly string[];
  defSubset: string;
  variable: boolean;
  license: string;
  curated: boolean;
}>;

/** Result of searching/browsing the host font catalog. */
export type ArtifactFontCatalogResult = Readonly<{
  status: string;
  fonts: readonly ArtifactFontCatalogItem[];
  totalCount: number;
  source: string;
  offline: boolean;
  localFonts: readonly string[];
}>;

/** Cached/fetched single-weight WOFF2 preview bytes for live picker rendering. */
export type ArtifactFontPreviewResult = Readonly<{
  fontId: string;
  family: string;
  format: string;
  dataBase64: string;
  fromCache: boolean;
}>;

/** Result of installing a remote font family into an artifact's `assets/fonts/`. */
export type ArtifactFontInstallResult = Readonly<{
  status: string;
  fontId?: string | null;
  family?: string | null;
  category?: string | null;
  stack?: string | null;
  license?: string | null;
  rights?: string | null;
  files?: readonly string[] | null;
  revision?: string | null;
  stamp?: string | null;
  localFonts?: readonly string[] | null;
  synced?: boolean;
  syncWarning?: string | null;
  error?: string | null;
}>;

export type ArtifactPresentAudienceState = Readonly<{
  slideId: string;
  index: number;
  step: number;
  maxStep: number;
  slideCount: number;
  blackout: boolean;
  paused: boolean;
}>;

/** Speaker-console slide summary returned strictly to the Desktop host (never on the audience route). */
export type ArtifactPresentSpeakerSlide = Readonly<{
  id: string;
  title: string;
  stepCount: number;
  notesMarkdown?: string | null;
  transition: string;
  previewUrl?: string | null;
  width: number;
  height: number;
  mode: string;
}>;

/** Frozen audience-only presentation show started via `presentStart`. */
export type ArtifactPresentShow = Readonly<{
  showId: string;
  frozenRevision: string;
  slideCount: number;
  audienceUrl: string;
  slides?: readonly ArtifactPresentSpeakerSlide[];
}>;

/** Live status of one bound input on a consumer artifact. */
export type ArtifactInputBindingStatus = Readonly<{
  slot: string;
  key: string;
  protocol: string;
  providerId: string;
  providerName: string;
  providerProject?: string | null;
  providerKey?: string | null;
  mountPath: string;
  pinnedDigest?: string | null;
  upstreamDigest?: string | null;
  upstreamFolder?: string | null;
  state: string;
  hasUpstreamUpdate: boolean;
}>;

/** Live status of one declared input slot on a consumer artifact. */
export type ArtifactInputSlotStatus = Readonly<{
  slot: string;
  displayName: string;
  description?: string | null;
  required: boolean;
  maxCount: number;
  accepts: readonly string[];
  bindings: readonly ArtifactInputBindingStatus[];
}>;

/** A view that opened, or why it did not: the status the host gave (`not_found`, `invalid_artifact`, `failed`…). */
export type ArtifactViewResult = { view: ArtifactViewOpened; error?: undefined } | { view?: undefined; error: string };

/** What an artifact tab asks its host. */
export type ArtifactsHost = Readonly<{
  open(folder: string): Promise<ArtifactViewResult>;
  /** Opens the view of a token again, under a new one: the artifact is read again. A view the host no longer has is opened from its folder. */
  reload(view: ArtifactViewOpened): Promise<ArtifactViewResult>;
  close(token: string): void;
  /**
   * Whether a view no longer shows what it opened with: its files changed, what its artifact is trusted with changed,
   * or the host closed it for that. False when the host cannot say: the next question tells.
   */
  changed(view: ArtifactViewOpened, knownStamp?: string): Promise<boolean>;
  /** Lists input slots and upstream drift status for an open view. */
  inputsStatus?(view: ArtifactViewOpened): Promise<readonly ArtifactInputSlotStatus[]>;
  /** Atomically updates a pinned input slot from its resolved upstream provider. */
  inputsUpdate?(view: ArtifactViewOpened, slot: string, key?: string | null, expectedRevision?: string | null): Promise<Readonly<{ status: string; revision?: string | null; error?: string | null }>>;
  /** Atomically detaches an optional input slot. */
  inputsDetach?(view: ArtifactViewOpened, slot: string, key?: string | null, expectedRevision?: string | null): Promise<Readonly<{ status: string; revision?: string | null; error?: string | null }>>;
  /** Imports a local or dropped media asset into `assets/` with magic-byte checks, deduplication, and rights tracking. */
  importAsset?(view: ArtifactViewOpened, request: Readonly<{ sourcePath?: string; fileName?: string; contentBase64?: string; rights?: string; family?: string; weight?: string; license?: string }>): Promise<Readonly<{ status: string; path: string | null; revision: string | null; error: string | null }>>;
  /** Searches/browses the open-source Fontsource font catalog (and lists fonts bundled in `view`). */
  fontCatalog?(view: ArtifactViewOpened | null, request?: Readonly<{ query?: string; category?: string; limit?: number; curatedOnly?: boolean }>): Promise<ArtifactFontCatalogResult>;
  /** Fetches a cached WOFF2 preview payload for one Fontsource font family. */
  fontPreview?(fontId: string): Promise<ArtifactFontPreviewResult | null>;
  /** Downloads and installs a Fontsource font family into `view`'s `assets/fonts/` and `assets/catalog.json`. */
  installFont?(view: ArtifactViewOpened, fontId: string, options?: Readonly<{ weights?: readonly number[]; styles?: readonly string[]; subsets?: readonly string[] }>): Promise<ArtifactFontInstallResult>;
  /** Reads a bounded, link-safe `generated/board.json` via RPC without violating Desktop's connect-src CSP. */
  board?(view: ArtifactViewOpened): Promise<unknown | null>;
  /** Starts a frozen, allowlisted audience-only presentation snapshot (`/p/<showToken>/index.html`). */
  presentStart?(view: ArtifactViewOpened): Promise<Readonly<{ show: ArtifactPresentShow; error?: undefined } | { show?: undefined; error: string }>>;
  /** Stops an active presentation show and immediately revokes its `/p/<showToken>/` audience route. */
  presentStop?(showId: string): Promise<void>;
  /** Lists connected OS displays for dual-window Speaker View. */
  presentDisplays?(): Promise<readonly ArtifactPresentDisplay[]>;
  /** Opens a separate RPC-free audience OS window for an active show. */
  presentOpenAudienceWindow?(showId: string, audienceUrl: string, title: string, displayId?: string | null): Promise<Readonly<{ ok: boolean; displayId?: string | null; error?: string }>>;
  /** Sends a command to the separate RPC-free audience window and returns acknowledged audience state (or null if closed). */
  presentCommand?(showId: string, command: Record<string, unknown>): Promise<ArtifactPresentAudienceState | null>;
  /** Asks the person at the computer to trust what a view showed: the system asks them, and the page cannot answer for them. */
  trust(view: ArtifactViewOpened): Promise<ArtifactTrustAnswer>;
  /** Takes back the trust of the artifact of a view; false when it could not be. */
  revoke(view: ArtifactViewOpened): Promise<boolean>;
  /** The address at which a web browser of this computer shows the artifact of a view, or why there is none (`from_outside`, `failed`…). */
  browse(view: ArtifactViewOpened): Promise<Readonly<{ url: string; error?: undefined } | { url?: undefined; error: string }>>;
  /**
   * Says what the tab of a view shows beside a session, for the note the runs of that session carry; null when it
   * shows beside none (the tab is hidden, or the user is in no session). Nothing is waited for: the host is told.
   */
  shows(view: ArtifactViewOpened, sessionId: string | null, shown?: ArtifactShown): void;
  /** Reports the tab's live UI state and registered view actions for `alta artifact view`. */
  viewState?(view: ArtifactViewOpened, payload: Readonly<{ active: boolean; presenting: boolean; stateJson: string | null; registeredActions: readonly string[] }>): void;
  /** Where the artifact of a view can go: the formats of a file and the places of the stores the person connected; nothing when the host cannot say. */
  leaving(view: ArtifactViewOpened): Promise<ArtifactLeaving>;
  /**
   * Writes the artifact of a view to a file the person chooses. When secrets are found in what would leave, the export
   * waits: the answer says where they are, and names the export (`exportDecide`).
   */
  export(view: ArtifactViewOpened, format: string, includeReview: boolean, options?: string | null, expectedRevision?: string | null, attemptId?: string | null): Promise<ArtifactExportResult>;
  /** Previews fidelity losses for a format + options at the current revision without writing a file. */
  previewExport?(view: ArtifactViewOpened, format: string, includeReview?: boolean, options?: string | null, expectedRevision?: string | null): Promise<ArtifactExportPreviewResult>;
  /**
   * Keeps the artifact of a view in a place of a store: a new artifact there, or a new revision of the one the store
   * keeps. It waits for the person as an export does when secrets are found (`exportDecide`).
   */
  push(view: ArtifactViewOpened, place: ArtifactExportPlace, includeReview: boolean, attemptId?: string | null): Promise<ArtifactExportResult>;
  /** The decision of the person for what waits to leave: let what was found leave, which the system then asks them to confirm, or not. */
  exportDecide(view: ArtifactViewOpened, exportId: string, allow: boolean): Promise<ArtifactExportResult>;
  /** Reads the latest progress snapshot for an in-flight export of this view. */
  exportProgress?(view: ArtifactViewOpened): Promise<ArtifactExportProgress | null>;
  /** Cancels an in-flight export of this view (matching `attemptId` when supplied). */
  exportCancel?(view: ArtifactViewOpened, attemptId?: string | null): Promise<boolean>;
  /** Reveals a file previously exported by this view in the OS file manager (Explorer/Finder). */
  exportReveal?(view: ArtifactViewOpened, path: string): Promise<boolean>;
  /** Opens a file previously exported by this view with the OS default application. */
  exportOpen?(view: ArtifactViewOpened, path: string): Promise<boolean>;
  /** The revisions the store of the artifact of a view keeps of it. */
  revisions(view: ArtifactViewOpened): Promise<ArtifactRevisionsResult>;
  /** Saves values of the tweaks of the artifact of a view: `ok`, or why not (`invalid`, `read_only`, `failed`…). */
  saveTweaks(view: ArtifactViewOpened, values: readonly { id: string; value: string }[]): Promise<string>;
  /** Runs an operation of the type of the artifact of a view, for the editor of that type, when the artifact still has the revision given. */
  operate(view: ArtifactViewOpened, operation: string, input: unknown, revision: string): Promise<ArtifactOperated>;
  /** Calls a handler of the plugin the artifact of a view carries, for its page, with an input as JSON: `ok` and what it answered as JSON, or why not (`untrusted`, `unknown`, `busy`, `failed`…). */
  invoke(view: ArtifactViewOpened, handler: string, input: string | null): Promise<Readonly<{ status: string; output?: string | null }>>;
  /** Saves a file the page of a view made (its bytes in base64) where the person says: `ok`, or why not (`cancelled`, `untrusted`, `busy`, `failed`…). */
  download(view: ArtifactViewOpened, name: string, content: string): Promise<string>;
  /** The threads of the review of the artifact of a view. */
  comments(view: ArtifactViewOpened): Promise<ArtifactThreadsResult>;
  /** Opens a thread with a comment of the person: on an element of a page, or on the artifact as a whole (no anchor). */
  comment(view: ArtifactViewOpened, anchor: ArtifactCommentAnchor | null, body: string, picture?: string | null): Promise<ArtifactThreadsResult>;
  /** Takes a picture of a part of the page of the window, for the comment the person writes next: what names it, or null when none was taken. */
  capture(view: ArtifactViewOpened, region: Readonly<{ x: number; y: number; width: number; height: number; viewportWidth?: number; viewportHeight?: number }>): Promise<string | null>;
  /** Captures and saves an automatic preview thumbnail (`card/banner.jpg`) for the artifact's catalog card. Returns the RPC status (`ok`, `exists`, `custom`, `unavailable`, …). */
  captureBanner?(view: ArtifactViewOpened, region: Readonly<{ x: number; y: number; width: number; height: number; viewportWidth?: number; viewportHeight?: number }>, options?: Readonly<{ force?: boolean }>): Promise<string>;
  /** Force-renders the artifact's preview banner (`card/banner.jpg`) off-screen from its primary surface. */
  refreshBanner?(folder: string): Promise<Readonly<{ status: string; error?: string | null }>>;
  /** The picture of what a thread is about, as the address of an image; null when the thread has none that can be read. */
  picture(view: ArtifactViewOpened, thread: string): Promise<string | null>;
  reply(view: ArtifactViewOpened, thread: string, body: string): Promise<ArtifactThreadsResult>;
  /** Changes the text of a comment of the person in a thread. */
  editComment(view: ArtifactViewOpened, thread: string, comment: string, body: string): Promise<ArtifactThreadsResult>;
  /** Removes a comment of the person from a thread, or the whole thread when `comment` is omitted. */
  deleteComment(view: ArtifactViewOpened, thread: string, comment?: string | null): Promise<ArtifactThreadsResult>;
  /** Resolves a thread, which only the person does. */
  resolve(view: ArtifactViewOpened, thread: string): Promise<ArtifactThreadsResult>;
  /**
   * Sends threads to a session, as a prompt of the person: the ones they were shown, as they were shown. How many
   * went, or why none did (`nothing`, `changed`, `secrets`, `from_outside`, `send_failed`, `failed`…).
   */
  sendReview(view: ArtifactViewOpened, sessionId: string, shown: readonly ArtifactThread[]): Promise<Readonly<{ sent: number; error?: string }>>;
}>;

/** What a view was opened on: the folder of its artifact, or the path of the plain file it shows. */
export function targetOfView(view: Pick<ArtifactViewOpened, "folder" | "document">): string {
  return view.document ? `${view.folder}${view.folder.includes("\\") ? "\\" : "/"}${view.document}` : view.folder;
}

/** The host of the artifact views of a window of an owned host. */
export function createArtifactsHost(api: ArtifactsApi, epoch: string, space: () => string | null = () => null): ArtifactsHost {
  const result = (reply: ViewReply): ArtifactViewResult => reply.status === "ok" && reply.view ? { view: reply.view } : { error: reply.status };
  const exported = (reply: ExportReply): ArtifactExportResult => ({
    status: reply.status, file: reply.file ?? null, findings: reply.findings ?? [], losses: reply.losses ?? [], exportId: reply.exportId ?? null,
    ...(typeof reply.totalLossCount === "number" && reply.totalLossCount > 0 ? { totalLossCount: reply.totalLossCount } : {}),
    // (What went to a store says so, whatever the store told of its revision.)
    ...(reply.store ? { stored: { revision: reply.revision ?? null, currentRevision: reply.currentRevision ?? null, conflict: reply.conflict === true } } : {}),
  });
  const threads = async (ask: () => Promise<ThreadsReply>): Promise<ArtifactThreadsResult> => {
    try {
      const reply = await ask();
      return reply.status === "ok" ? { threads: reply.threads ?? [] } : { error: reply.status };
    } catch { return { error: "failed" }; }
  };
  return {
    viewState(view, payload) {
      if (!api.viewState) return;
      void api.viewState({
        expectedEpoch: epoch,
        token: view.token,
        active: payload.active,
        presenting: payload.presenting,
        stateJson: payload.stateJson,
        registeredActions: [...payload.registeredActions],
      }).catch(() => undefined);
    },
    shows(view, sessionId, shown) {
      const p = shown?.presence;
      void api.context({
        expectedEpoch: epoch, token: view.token, sessionId, page: shown?.page ?? null, commenting: shown?.commenting ?? false, selector: shown?.selector || null,
        text: shown?.text || null, problemCount: shown?.problems.length ?? 0,
        problems: shown && shown.problems.length > 0 ? shown.problems.slice(-shownProblems).map(problem => problem.slice(0, shownProblemLength)) : null,
        dirty: shown?.dirty === true, selection: shown?.selection && shown.selection.length > 0 ? [...shown.selection] : null,
        presence: p ? {
          activeSlideId: p.activeSlideId ?? null,
          viewMode: p.viewMode ?? null,
          selectedSlideCount: p.selectedSlideCount ?? 0,
          selectedNodeCount: p.selectedNodeCount ?? 0,
        } : null,
      }).catch(() => undefined);
    },
    async leaving(view) {
      const nothing: ArtifactLeaving = { formats: [], places: [], kept: null };
      try {
        const reply = await api.formats({ expectedEpoch: epoch, token: view.token });
        return reply.status === "ok" ? { formats: reply.formats ?? [], places: reply.places ?? [], kept: reply.kept ?? null } : nothing;
      } catch { return nothing; }
    },
    async push(view, place, includeReview, attemptId) {
      const req: { expectedEpoch: string; token: string; choice: string; includeReview: boolean; attemptId?: string | null } = {
        expectedEpoch: epoch, token: view.token, choice: place.choice, includeReview,
      };
      if (attemptId) req.attemptId = attemptId;
      try {
        return exported(await api.push(req));
      } catch { return { status: "failed", findings: [], losses: [] }; }
    },
    async revisions(view) {
      try {
        const reply = await api.revisions({ expectedEpoch: epoch, token: view.token });
        return { status: reply.status, storeName: reply.storeName ?? null, revisions: reply.status === "ok" ? reply.revisions ?? [] : [] };
      } catch { return { status: "failed", revisions: [] }; }
    },
    async export(view, format, includeReview, options, expectedRevision, attemptId) {
      const req: { expectedEpoch: string; token: string; format: string; includeReview: boolean; options?: string | null; expectedRevision?: string | null; attemptId?: string | null } = {
        expectedEpoch: epoch, token: view.token, format, includeReview,
      };
      if (options !== undefined) req.options = options;
      if (expectedRevision !== undefined) req.expectedRevision = expectedRevision;
      if (attemptId) req.attemptId = attemptId;
      try { return exported(await api.export(req)); } catch { return { status: "failed", findings: [], losses: [] }; }
    },
    async previewExport(view, format, includeReview = false, options, expectedRevision) {
      if (!api.previewExport) return { status: "unavailable", revision: null, losses: [], totalLossCount: 0 };
      const req: { expectedEpoch: string; token: string; format: string; includeReview: boolean; options?: string | null; expectedRevision?: string | null } = {
        expectedEpoch: epoch, token: view.token, format, includeReview,
      };
      if (options !== undefined) req.options = options;
      if (expectedRevision !== undefined) req.expectedRevision = expectedRevision;
      try {
        const reply = await api.previewExport(req);
        return {
          status: reply.status,
          revision: reply.revision ?? null,
          losses: reply.losses ?? [],
          totalLossCount: reply.totalLossCount ?? (reply.losses?.length ?? 0),
        };
      } catch {
        return { status: "failed", revision: null, losses: [], totalLossCount: 0 };
      }
    },
    async exportDecide(view, exportId, allow) {
      try { return exported(await api.exportDecide({ expectedEpoch: epoch, token: view.token, exportId, allow })); } catch { return { status: "failed", findings: [], losses: [] }; }
    },
    async exportProgress(view) {
      if (!api.exportProgress) return null;
      try {
        const reply = await api.exportProgress({ expectedEpoch: epoch, token: view.token });
        if (reply.status !== "ok") return null;
        return { active: reply.active === true, message: reply.message ?? null, completed: reply.completed ?? null, total: reply.total ?? null };
      } catch {
        return null;
      }
    },
    async exportCancel(view, attemptId) {
      if (!api.exportCancel) return false;
      try {
        const req: { expectedEpoch: string; token: string; attemptId?: string | null } = { expectedEpoch: epoch, token: view.token };
        if (attemptId) req.attemptId = attemptId;
        return (await api.exportCancel(req)).status === "ok";
      } catch {
        return false;
      }
    },
    async exportReveal(view, path) {
      if (!api.exportReveal) return false;
      try {
        return (await api.exportReveal({ expectedEpoch: epoch, token: view.token, path })).status === "ok";
      } catch {
        return false;
      }
    },
    async exportOpen(view, path) {
      if (!api.exportOpen) return false;
      try {
        return (await api.exportOpen({ expectedEpoch: epoch, token: view.token, path })).status === "ok";
      } catch {
        return false;
      }
    },
    async board(view) {
      if (!api.board) return null;
      try {
        const reply = await api.board({ expectedEpoch: epoch, token: view.token });
        if (reply.status !== "ok" || !reply.boardJson) return null;
        return JSON.parse(reply.boardJson) as unknown;
      } catch {
        return null;
      }
    },
    async presentStart(view) {
      if (!api.presentStart) return { error: "unavailable" };
      try {
        const reply = await api.presentStart({ expectedEpoch: epoch, token: view.token });
        if (reply.status !== "ok" || !reply.showId || !reply.audienceUrl) {
          return { error: reply.error || reply.status };
        }
        // Only accept a frozen `/p/<32-hex>/index.html` URL on the artifact scheme.
        if (!/^artifact:\/\/[a-z0-9.-]+\/p\/[0-9a-f]{32}\/index\.html$/u.test(reply.audienceUrl)) {
          return { error: "invalid_audience_url" };
        }
        return {
          show: {
            showId: reply.showId,
            frozenRevision: reply.frozenRevision ?? "",
            slideCount: reply.slideCount ?? 0,
            audienceUrl: reply.audienceUrl,
            ...(reply.slides ? { slides: reply.slides } : {}),
          },
        };
      } catch {
        return { error: "failed" };
      }
    },
    async presentStop(showId) {
      if (!api.presentStop || !showId) return;
      try {
        await api.presentStop({ expectedEpoch: epoch, showId });
      } catch {
        // Best-effort revoke; closing the view also revokes any show owned by the view.
      }
    },
    async presentDisplays() {
      if (!api.presentDisplays) return [];
      try {
        const res = await api.presentDisplays({ expectedEpoch: epoch });
        return res.status === "ok" && res.displays ? res.displays : [];
      } catch {
        return [];
      }
    },
    async presentOpenAudienceWindow(showId, audienceUrl, title, displayId) {
      if (!api.presentOpenAudienceWindow) return { ok: false, error: "unavailable" };
      try {
        const res = await api.presentOpenAudienceWindow({ expectedEpoch: epoch, showId, audienceUrl, title, displayId: displayId ?? null });
        return res.status === "ok" ? { ok: true, displayId: res.displayId } : { ok: false, error: res.error || res.status };
      } catch {
        return { ok: false, error: "failed" };
      }
    },
    async presentCommand(showId, command) {
      if (!api.presentCommand || !showId) return null;
      try {
        const res = await api.presentCommand({ expectedEpoch: epoch, showId, commandJson: JSON.stringify(command) });
        if (res.status !== "ok" || !res.stateJson) return null;
        // NeoAstra EvaluateScriptAsync wraps JSON string returns in quotes when script returns a JS string.
        const raw = res.stateJson.startsWith('"') ? JSON.parse(res.stateJson) : res.stateJson;
        const parsed = typeof raw === "string" ? JSON.parse(raw) : raw;
        if (!parsed || typeof parsed !== "object") return null;
        return parsed as ArtifactPresentAudienceState;
      } catch {
        return null;
      }
    },
    async operate(view, operation, input, revision) {
      // Always at a revision: without one, nothing says that the artifact is the one the editor shows.
      if (!revision) return { status: "invalid" };
      try {
        return await api.operate({ expectedEpoch: epoch, token: view.token, operation, input: input === null || input === undefined ? null : JSON.stringify(input), expectedRevision: revision });
      } catch { return { status: "failed" }; }
    },
    async invoke(view, handler, input) {
      try { return await api.invoke({ expectedEpoch: epoch, token: view.token, handler, input }); } catch { return { status: "failed" }; }
    },
    async download(view, name, content) {
      try { return (await api.download({ expectedEpoch: epoch, token: view.token, name, content })).status; } catch { return "failed"; }
    },
    async importAsset(view, request) {
      if (!api.importAsset) return { status: "unavailable", path: null, revision: null, error: null };
      try {
        const reply = await api.importAsset({
          expectedEpoch: epoch,
          token: view.token,
          sourcePath: request.sourcePath ?? null,
          rights: request.rights ?? "unknown",
          family: request.family ?? null,
          weight: request.weight ?? null,
          license: request.license ?? null,
          fileName: request.fileName ?? null,
          contentBase64: request.contentBase64 ?? null,
        });
        return {
          status: reply.status,
          path: reply.path ?? null,
          revision: reply.revision ?? null,
          error: reply.error ?? null,
        };
      } catch {
        return { status: "failed", path: null, revision: null, error: "Could not import asset." };
      }
    },
    async fontCatalog(view, request) {
      if (!api.fontCatalog) return { status: "unavailable", fonts: [], totalCount: 0, source: "none", offline: true, localFonts: [] };
      try {
        const reply = await api.fontCatalog({
          expectedEpoch: epoch,
          token: view?.token ?? null,
          query: request?.query ?? null,
          category: request?.category ?? null,
          limit: request?.limit ?? 60,
          curatedOnly: request?.curatedOnly ?? false,
        });
        return {
          status: reply.status,
          fonts: reply.fonts ?? [],
          totalCount: reply.totalCount ?? (reply.fonts?.length ?? 0),
          source: reply.source ?? "none",
          offline: reply.offline === true,
          localFonts: reply.localFonts ?? [],
        };
      } catch {
        return { status: "failed", fonts: [], totalCount: 0, source: "none", offline: true, localFonts: [] };
      }
    },
    async fontPreview(fontId) {
      if (!api.fontPreview || !fontId) return null;
      try {
        const reply = await api.fontPreview({ expectedEpoch: epoch, fontId });
        if (reply.status !== "ok" || !reply.dataBase64 || !reply.fontId) return null;
        return {
          fontId: reply.fontId,
          family: reply.family ?? reply.fontId,
          format: reply.format ?? "woff2",
          dataBase64: reply.dataBase64,
          fromCache: reply.fromCache === true,
        };
      } catch {
        return null;
      }
    },
    async installFont(view, fontId, options) {
      if (!api.installFont) return { status: "unavailable", error: "Font installation is unavailable." };
      try {
        return await api.installFont({
          expectedEpoch: epoch,
          token: view.token,
          fontId,
          weights: options?.weights ?? null,
          styles: options?.styles ?? null,
          subsets: options?.subsets ?? null,
        });
      } catch {
        return { status: "failed", error: "Could not install font." };
      }
    },
    async saveTweaks(view, values) {
      try { return (await api.saveTweaks({ expectedEpoch: epoch, token: view.token, values: values.map(value => ({ id: value.id, value: value.value })) })).status; } catch { return "failed"; }
    },
    comments: view => threads(() => api.comments({ expectedEpoch: epoch, token: view.token })),
    comment: (view, anchor, body, picture) => threads(() => api.comment({
      expectedEpoch: epoch, token: view.token, page: anchor?.page ?? null, selector: anchor?.selector || null, text: anchor?.text || null, rect: anchor?.rect ?? null, body,
      picture: picture ?? null, typeAnchor: anchor?.typeAnchor ?? null,
    })),
    async capture(view, region) {
      try {
        const reply = await api.capture({ expectedEpoch: epoch, token: view.token, ...region });
        return reply.status === "ok" && reply.id ? reply.id : null;
      } catch { return null; }
    },
    async captureBanner(view, region, options) {
      if (!api.captureBanner) return "unavailable";
      try {
        const reply = await api.captureBanner({ expectedEpoch: epoch, token: view.token, ...region, ...(options?.force ? { force: true } : {}) });
        return reply.status;
      } catch { return "unavailable"; }
    },
    async refreshBanner(folder) {
      if (!api.refreshBanner) return { status: "unavailable" };
      try {
        const reply = await api.refreshBanner({ expectedEpoch: epoch, folder });
        return { status: reply.status, error: reply.error ?? null };
      } catch { return { status: "unavailable" }; }
    },
    async picture(view, thread) {
      try {
        const reply = await api.picture({ expectedEpoch: epoch, token: view.token, thread });
        return reply.status === "ok" && reply.png ? `data:image/png;base64,${reply.png}` : null;
      } catch { return null; }
    },
    reply: (view, thread, body) => threads(() => api.reply({ expectedEpoch: epoch, token: view.token, thread, body })),
    editComment: (view, thread, comment, body) => threads(() => api.editComment({ expectedEpoch: epoch, token: view.token, thread, comment, body })),
    deleteComment: (view, thread, comment = null) => threads(() => api.deleteComment({ expectedEpoch: epoch, token: view.token, thread, comment })),
    resolve: (view, thread) => threads(() => api.resolve({ expectedEpoch: epoch, token: view.token, thread })),
    async inputsStatus(view) {
      if (!api.inputsStatus) return [];
      try {
        const reply = await api.inputsStatus({ expectedEpoch: epoch, token: view.token });
        return reply.status === "ok" ? reply.slots ?? [] : [];
      } catch { return []; }
    },
    async inputsUpdate(view, slot, key = null, expectedRevision = null) {
      if (!api.inputsUpdate) return { status: "unavailable" };
      try {
        return await api.inputsUpdate({ expectedEpoch: epoch, token: view.token, slot, key, expectedRevision });
      } catch { return { status: "failed" }; }
    },
    async inputsDetach(view, slot, key = null, expectedRevision = null) {
      if (!api.inputsDetach) return { status: "unavailable" };
      try {
        return await api.inputsDetach({ expectedEpoch: epoch, token: view.token, slot, key, expectedRevision });
      } catch { return { status: "failed" }; }
    },
    async sendReview(view, sessionId, shown) {
      try {
        const threads = shown.filter(thread => thread.status === "open" && thread.stamp).map(thread => ({ id: thread.id, stamp: thread.stamp! }));
        if (threads.length === 0) return { sent: 0, error: "nothing" };
        const reply = await api.sendReview({ expectedEpoch: epoch, token: view.token, sessionId, threads });
        return reply.status === "ok" ? { sent: reply.threads ?? 0 } : { sent: 0, error: reply.status };
      } catch { return { sent: 0, error: "failed" }; }
    },
    // (With the space the window shows: what the plugins bring for the artifact is what they bring to that space.)
    open: async folder => result(await api.open({ expectedEpoch: epoch, folder, space: space() })),
    async reload(view) {
      const reply = await api.reload({ expectedEpoch: epoch, token: view.token });
      // A view the host no longer has is opened again from what it was opened on: the folder of an artifact, or the plain file.
      return reply.status === "closed" ? result(await api.open({ expectedEpoch: epoch, folder: targetOfView(view), space: space() })) : result(reply);
    },
    close(token) { void api.close({ expectedEpoch: epoch, token }).catch(() => undefined); },
    async trust(view) {
      if (!view.asks) return "failed";
      try {
        const status = (await api.trust({ expectedEpoch: epoch, token: view.token, hash: view.asks.hash })).status;
        return status === "trusted" || status === "declined" || status === "unavailable" || status === "changed" ? status : "failed";
      } catch { return "failed"; }
    },
    async revoke(view) {
      try { const status = (await api.revoke({ expectedEpoch: epoch, token: view.token })).status; return status === "ok" || status === "none"; } catch { return false; }
    },
    async browse(view) {
      try {
        const reply = await api.browse({ expectedEpoch: epoch, token: view.token });
        if (reply.status !== "ok") return { error: reply.status };
        // Only an address of this computer, as the host says it serves: nothing else is opened in its name.
        return typeof reply.url === "string" && /^http:\/\/127\.0\.0\.1:\d{1,5}\/a\/[0-9a-f]{32}\/$/u.test(reply.url) ? { url: reply.url } : { error: "failed" };
      } catch { return { error: "failed" }; }
    },
    async changed(view, knownStamp) {
      try {
        const reply = await api.stamp({ expectedEpoch: epoch, token: view.token });
        return reply.status === "closed" || (reply.status === "ok" && typeof reply.stamp === "string" && reply.stamp !== (knownStamp ?? view.stamp));
      } catch { return false; }
    },
  };
}

/**
 * Whether an address is one of a document of a view: under its prefix, and nothing that leaves it. A frame of an
 * artifact shows only such addresses.
 */
export function isOfView(view: Pick<ArtifactViewOpened, "prefix">, url: string): boolean {
  if (!url.startsWith(view.prefix)) return false;
  try {
    const parsed = new URL(url);
    return parsed.href.startsWith(view.prefix) && !parsed.username && !parsed.password;
  } catch { return false; }
}
