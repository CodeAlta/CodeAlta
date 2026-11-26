/** An open view of an artifact, as the host returns it: the address of its frame, and what the artifact is. */
export type ArtifactViewOpened = Readonly<{
  token: string; url: string; prefix: string; folder: string; id?: string | null; title?: string | null; description?: string | null;
  typeId?: string | null; revision: string; trust: string; hasCode: boolean; scope?: string | null; projectId?: string | null; network: readonly string[];
  /** What its files were when the view opened: see `ArtifactsHost.changed`. */
  stamp: string;
}>;

type ViewReply = Readonly<{ status: string; view?: ArtifactViewOpened | null }>;

/** The requests of the views of artifacts of the host (the `artifacts` service), injected for tests. */
export type ArtifactsApi = Readonly<{
  open(request: { expectedEpoch: string; folder: string }): Promise<ViewReply>;
  reload(request: { expectedEpoch: string; token: string }): Promise<ViewReply>;
  close(request: { expectedEpoch: string; token: string }): Promise<unknown>;
  stamp(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; stamp?: string | null }>>;
}>;

/** A view that opened, or why it did not: the status the host gave (`not_found`, `invalid_artifact`, `failed`…). */
export type ArtifactViewResult = { view: ArtifactViewOpened; error?: undefined } | { view?: undefined; error: string };

/** What an artifact tab asks its host. */
export type ArtifactsHost = Readonly<{
  open(folder: string): Promise<ArtifactViewResult>;
  /** Opens the view of a token again, under a new one: the artifact is read again. A view the host no longer has is opened from its folder. */
  reload(view: ArtifactViewOpened): Promise<ArtifactViewResult>;
  close(token: string): void;
  /** Whether the files of a view are no longer the ones it opened with. False when the host cannot say: the next question tells. */
  changed(view: ArtifactViewOpened): Promise<boolean>;
}>;

/** The host of the artifact views of a window of an owned host. */
export function createArtifactsHost(api: ArtifactsApi, epoch: string): ArtifactsHost {
  const result = (reply: ViewReply): ArtifactViewResult => reply.status === "ok" && reply.view ? { view: reply.view } : { error: reply.status };
  return {
    open: async folder => result(await api.open({ expectedEpoch: epoch, folder })),
    async reload(view) {
      const reply = await api.reload({ expectedEpoch: epoch, token: view.token });
      return reply.status === "closed" ? result(await api.open({ expectedEpoch: epoch, folder: view.folder })) : result(reply);
    },
    close(token) { void api.close({ expectedEpoch: epoch, token }).catch(() => undefined); },
    async changed(view) {
      try {
        const reply = await api.stamp({ expectedEpoch: epoch, token: view.token });
        return reply.status === "ok" && typeof reply.stamp === "string" && reply.stamp !== view.stamp;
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
