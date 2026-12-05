import type { SettingsCatalogResponse, SettingsDescriptor, SettingsEvent, SettingsReportResponse, SettingsSetResponse, SettingsValueResponse, SettingsWindowValue } from "#neoastra";

/** What the hub asks of the host: the `settings` service, or a fixture of it. */
export type SettingsApi = Readonly<{
  catalog(request: { expectedEpoch: string }, options?: { timeoutMilliseconds?: number }): Promise<SettingsCatalogResponse>;
  get(request: { expectedEpoch: string; id: string | null; projectId: string | null }, options?: { timeoutMilliseconds?: number }): Promise<SettingsValueResponse>;
  set(request: { expectedEpoch: string; id: string | null; value: string | null; projectId: string | null }, options?: { timeoutMilliseconds?: number }): Promise<SettingsSetResponse>;
  reportWindow(request: { expectedEpoch: string; values: SettingsWindowValue[]; requestId: string | null; error: string | null }, options?: { timeoutMilliseconds?: number }): Promise<SettingsReportResponse>;
  told(request: { expectedEpoch: string; change: string | null }, options?: { timeoutMilliseconds?: number }): Promise<SettingsReportResponse>;
  watch(request: { expectedEpoch: string }, options?: { signal?: AbortSignal }): Promise<AsyncIterable<SettingsEvent>>;
}>;

/** A value as the host read it: the JSON value, where it comes from, and the choices of a choice whose choices change. */
export type SettingRead = Readonly<{ status: string; value: unknown; source: string | null; message: string | null; choices: readonly { value: string; label: string | null }[] | null }>;

/** How a change ended: the value now and the one before. */
export type SettingWrite = Readonly<{ status: string; value: unknown; previous: unknown; message: string | null }>;

/** What the hub knows: the settings the host lists (null until it answered, or without a host). */
export type SettingsHubSnapshot = Readonly<{ descriptors: readonly SettingsDescriptor[] | null }>;

// As many changes as the host keeps for a page (one per setting), with room for those that follow.
const maximumWaiting = 512;

/** What listens to the events of the registry; true says a `changed` was shown to the user. */
export type SettingsEventListener = (event: SettingsEvent) => boolean | void;

type Timers = Readonly<{ set(callback: () => void, milliseconds: number): unknown; clear(handle: unknown): void }>;

const parse = (text: string | null | undefined): unknown => {
  if (text === null || text === undefined) return null;
  try { return JSON.parse(text) as unknown; } catch { return null; }
};

/**
 * The link of the window with the settings of the host: the catalog (read again when the plugins change it), a value,
 * a change, and the events of the registry, which the window handles (`show` opens a setting, `changed` tells of a
 * change an agent made, `write` changes a setting the page keeps). The host keeps a `changed` until a page showed it:
 * the hub tells the host once a listener says it did, and never shows one twice. A change that cannot be shown yet
 * (the catalog is not read, nobody listens) waits, and the host gives it again to a page that watches after one that
 * went away before it read it. One hub for the window, connected to one host.
 */
export function createSettingsHub(api: SettingsApi, options: { reconnectMilliseconds?: number; timers?: Timers } = {}) {
  const reconnectMilliseconds = options.reconnectMilliseconds ?? 2000;
  const timers: Timers = options.timers ?? { set: (callback, milliseconds) => setTimeout(callback, milliseconds), clear: handle => clearTimeout(handle as ReturnType<typeof setTimeout>) };
  const listeners = new Set<() => void>();
  const eventListeners = new Set<SettingsEventListener>();
  let snapshot: SettingsHubSnapshot = Object.freeze({ descriptors: null });
  let epoch: string | null = null;
  let catalogRequest = 0;
  // Whether the host said which settings exist, or failed to: before that, a change of a setting of a plugin cannot be shown.
  let catalogAnswered = false;
  // The changes this page showed, by their id: the host gives a change again until it is told, and a page shows it once.
  const shown = new Set<string>();
  // The changes no listener could show yet: given again once the catalog is read, or a listener is there.
  let waiting: SettingsEvent[] = [];

  function publish(next: SettingsHubSnapshot) {
    snapshot = next;
    for (const listener of [...listeners]) listener();
  }

  function tell(change: string) {
    if (!epoch) return;
    void api.told({ expectedEpoch: epoch, change }, { timeoutMilliseconds: 15_000 }).catch(() => { /* The host gives it again; it is not shown again. */ });
  }

  // A change the host keeps until a page showed it: given to the listeners, and the host is told only when one of them
  // showed it. Until then it waits here, and the host still keeps it for the page that will be.
  function give(event: SettingsEvent) {
    const change = event.change!;
    // The host gave it twice: its first answer may not have arrived.
    if (shown.has(change)) { tell(change); return; }
    // The host keeps one change per setting: this one takes the place of an older one of the same setting that waits,
    // which would otherwise be shown after it.
    waiting = waiting.filter(other => other.id !== event.id || (other.projectId ?? null) !== (event.projectId ?? null));
    let showed = false;
    if (catalogAnswered) for (const listener of [...eventListeners]) showed = listener(event) === true || showed;
    if (!showed) {
      waiting = [...waiting, event].slice(-maximumWaiting);
      return;
    }
    shown.add(change);
    if (shown.size > 64) shown.delete(shown.values().next().value!);
    tell(change);
  }

  // Later, once what was just published or registered is in place: the window has then rendered with the catalog it was given.
  function giveWaitingSoon() {
    if (waiting.length === 0) return;
    timers.set(() => { const events = waiting; waiting = []; for (const event of events) give(event); }, 0);
  }

  // Whether the host answered: false when the question got no answer, and is to be asked again.
  async function readCatalog(): Promise<boolean> {
    const expected = epoch;
    if (!expected) return true;
    const request = ++catalogRequest;
    let answered = true;
    try {
      const reply = await api.catalog({ expectedEpoch: expected }, { timeoutMilliseconds: 15_000 });
      if (request !== catalogRequest || epoch !== expected) return true;
      if (reply.status === "ok") publish(Object.freeze({ descriptors: reply.settings }));
    } catch { answered = false; /* The built-in settings stay what the window shows meanwhile. */ }
    if (request !== catalogRequest || epoch !== expected) return true;
    catalogAnswered = true;
    giveWaitingSoon();
    return answered;
  }

  return Object.freeze({
    subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; },
    getSnapshot: () => snapshot,
    /**
     * Listens to the events of the registry: `show`, `changed`, `write`, `catalog`. A listener answers true to a `changed`
     * it showed to the user, or had nothing to show of: the host is then told, and gives that change to no page again.
     */
    onEvent(listener: SettingsEventListener) {
      eventListeners.add(listener);
      giveWaitingSoon();
      return () => { eventListeners.delete(listener); };
    },
    /** Listens to one host until the returned function is called. */
    connect(hostEpoch: string) {
      const abort = new AbortController();
      let timer: unknown = null, again: unknown = null;
      epoch = hostEpoch;
      catalogAnswered = false;
      waiting = [];
      publish(Object.freeze({ descriptors: null }));
      // A read that got no answer is made again: nothing else would tell the window what the host lists.
      async function read() {
        if (again !== null) { timers.clear(again); again = null; }
        if (!await readCatalog() && !abort.signal.aborted && again === null) again = timers.set(() => { again = null; void read(); }, reconnectMilliseconds);
      }
      async function watch() {
        try {
          const events = await api.watch({ expectedEpoch: hostEpoch }, { signal: abort.signal });
          // The host tells a change once, to who listens then: what changed before this page listened, or between two
          // times it did, is in the catalog that is read now.
          void read();
          for await (const event of events) {
            if (abort.signal.aborted) return;
            if (event.kind === "catalog") void read();
            if (event.kind === "changed" && event.change) give(event);
            else for (const listener of [...eventListeners]) listener(event);
          }
        } catch { /* Watched again below. */ }
        if (!abort.signal.aborted) timer = timers.set(() => void watch(), reconnectMilliseconds);
      }
      void read();
      void watch();
      return () => {
        abort.abort();
        if (timer !== null) timers.clear(timer);
        if (again !== null) timers.clear(again);
        // What waited is the host's to give again, to the page that watches next.
        if (epoch === hostEpoch) { epoch = null; catalogAnswered = false; waiting = []; publish(Object.freeze({ descriptors: null })); }
      };
    },
    /** Reads a value of the host; `unavailable` without a host. */
    async get(id: string, projectId: string | null = null): Promise<SettingRead> {
      if (!epoch) return Object.freeze({ status: "unavailable", value: null, source: null, message: null, choices: null });
      try {
        const reply = await api.get({ expectedEpoch: epoch, id, projectId }, { timeoutMilliseconds: 15_000 });
        return Object.freeze({ status: reply.status, value: parse(reply.value), source: reply.source ?? null, message: reply.message ?? null, choices: reply.choices ?? null });
      } catch { return Object.freeze({ status: "failed", value: null, source: null, message: null, choices: null }); }
    },
    /** Changes a value as the user does in the window; undefined gives the setting back its default. */
    async set(id: string, value: unknown, projectId: string | null = null): Promise<SettingWrite> {
      if (!epoch) return Object.freeze({ status: "unavailable", value: null, previous: null, message: null });
      try {
        const reply = await api.set({ expectedEpoch: epoch, id, value: value === undefined ? null : JSON.stringify(value), projectId }, { timeoutMilliseconds: 30_000 });
        return Object.freeze({ status: reply.status, value: parse(reply.value), previous: parse(reply.previous), message: reply.message ?? null });
      } catch { return Object.freeze({ status: "failed", value: null, previous: null, message: null }); }
    },
    /** Reports values of the settings the page keeps, with the answer to a change it was asked for. */
    async report(values: readonly { id: string; value: unknown; choices?: readonly { value: string; label: string | null }[] | null }[], requestId: string | null = null, error: string | null = null) {
      if (!epoch) return;
      try {
        await api.reportWindow({ expectedEpoch: epoch, values: values.map(item => ({ id: item.id, value: JSON.stringify(item.value ?? null), choices: item.choices ? item.choices.map(choice => ({ ...choice })) : null })),
          requestId, error }, { timeoutMilliseconds: 15_000 });
      } catch { /* The next change reports them again. */ }
    },
  });
}

export type SettingsHub = ReturnType<typeof createSettingsHub>;
