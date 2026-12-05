/** Structured error thrown by a live artifact view action handler (for example `view.unavailable` or `view.invalidInput`). */
export class ArtifactViewActionError extends Error {
  readonly code: string;
  constructor(code: string, message: string) {
    super(message);
    this.name = "ArtifactViewActionError";
    this.code = code;
  }
}

export type ArtifactActionHandler = (input: unknown) => unknown | Promise<unknown>;

export type ArtifactLiveActionOutcome = Readonly<{
  status: "ok" | "error";
  errorCode?: string | null;
  errorMessage?: string | null;
  outputJson?: string | null;
  stateJson?: string | null;
}>;

/** Per-tab registry for dynamic live view actions (registered by plugin editor scripts via `useArtifactAction`). */
export class ArtifactActionRegistry {
  private readonly handlers = new Map<string, ArtifactActionHandler>();
  private readonly listeners = new Set<() => void>();

  register(name: string, handler: ArtifactActionHandler): () => void {
    this.handlers.set(name, handler);
    this.notify();
    return () => {
      if (this.handlers.get(name) === handler) {
        this.handlers.delete(name);
        this.notify();
      }
    };
  }

  unregister(name: string, handler?: ArtifactActionHandler): void {
    if (!handler || this.handlers.get(name) === handler) {
      if (this.handlers.delete(name)) this.notify();
    }
  }

  has(name: string): boolean {
    return this.handlers.has(name);
  }

  list(): string[] {
    return [...this.handlers.keys()].sort();
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => { this.listeners.delete(listener); };
  }

  waitFor(name: string, timeoutMs = 2000): Promise<boolean> {
    if (this.handlers.has(name)) return Promise.resolve(true);
    return new Promise<boolean>(resolve => {
      let settled = false;
      const done = (found: boolean) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        unsubscribe();
        resolve(found);
      };
      const unsubscribe = this.subscribe(() => {
        if (this.handlers.has(name)) done(true);
      });
      const timer = setTimeout(() => done(this.handlers.has(name)), timeoutMs);
    });
  }

  async invoke(name: string, input: unknown): Promise<unknown> {
    const handler = this.handlers.get(name);
    if (!handler) {
      throw new ArtifactViewActionError("view.unavailable", `No handler is currently mounted for action '${name}'.`);
    }
    return await handler(input);
  }

  private notify(): void {
    for (const listener of [...this.listeners]) {
      try { listener(); } catch { /* A failing listener never blocks others. */ }
    }
  }
}

export type LiveArtifactTabController = Readonly<{
  token: string;
  folder: string;
  readState(): Record<string, unknown>;
  invoke(action: string, input: unknown): Promise<ArtifactLiveActionOutcome>;
  close?(): void;
}>;

const mountedTabs = new Map<string, LiveArtifactTabController>();

function normalizeFolder(folder: string): string {
  return folder.replace(/\\/gu, "/").replace(/\/+$/u, "").toLowerCase();
}

export function registerLiveArtifactTab(controller: LiveArtifactTabController): () => void {
  mountedTabs.set(controller.token, controller);
  return () => {
    if (mountedTabs.get(controller.token) === controller) {
      mountedTabs.delete(controller.token);
    }
  };
}

export function findLiveArtifactTab(token?: string | null, folder?: string | null): LiveArtifactTabController | null {
  if (token && mountedTabs.has(token)) return mountedTabs.get(token)!;
  if (folder) {
    const needle = normalizeFolder(folder);
    for (const tab of mountedTabs.values()) {
      if (normalizeFolder(tab.folder) === needle) return tab;
    }
  }
  return null;
}

export async function dispatchLiveArtifactAction(
  token: string | null | undefined,
  folder: string | null | undefined,
  action: string,
  inputJson: string | null | undefined,
): Promise<ArtifactLiveActionOutcome> {
  const controller = findLiveArtifactTab(token, folder);
  if (!controller) {
    return {
      status: "error",
      errorCode: "view.notOpen",
      errorMessage: "No mounted artifact tab matched this view request.",
    };
  }
  let parsedInput: unknown = {};
  if (inputJson && inputJson.trim().length > 0) {
    try {
      parsedInput = JSON.parse(inputJson);
    } catch {
      return {
        status: "error",
        errorCode: "view.invalidInput",
        errorMessage: "Action input is not valid JSON.",
      };
    }
  }
  try {
    return await controller.invoke(action, parsedInput);
  } catch (err) {
    if (err instanceof ArtifactViewActionError) {
      return {
        status: "error",
        errorCode: err.code,
        errorMessage: err.message,
        stateJson: safeJson(controller.readState()),
      };
    }
    return {
      status: "error",
      errorCode: "view.unavailable",
      errorMessage: err instanceof Error ? err.message : String(err),
      stateJson: safeJson(controller.readState()),
    };
  }
}

export function closeLiveArtifactTab(
  token: string | null | undefined,
  folder: string | null | undefined,
): ArtifactLiveActionOutcome {
  const controller = findLiveArtifactTab(token, folder);
  if (!controller) {
    return { status: "error", errorCode: "view.notOpen", errorMessage: "No mounted artifact tab matched this close request." };
  }
  if (!controller.close) {
    return { status: "error", errorCode: "view.unavailable", errorMessage: "This host tab cannot be closed programmatically." };
  }
  controller.close();
  return { status: "ok", outputJson: JSON.stringify({ closed: true }) };
}

export function safeJson(value: unknown): string | null {
  if (value === undefined) return null;
  try {
    return JSON.stringify(value);
  } catch {
    return null;
  }
}
