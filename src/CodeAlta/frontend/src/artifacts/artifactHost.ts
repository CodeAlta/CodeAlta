/** An open view of an artifact, as the host returns it: the address of its frame, and what the artifact is. */
export type ArtifactViewOpened = Readonly<{
  token: string; url: string; prefix: string; folder: string; id?: string | null; title?: string | null; description?: string | null;
  typeId?: string | null; revision: string; trust: string; hasCode: boolean; scope?: string | null; projectId?: string | null; network: readonly string[];
  /** What its files were when the view opened: see `ArtifactsHost.changed`. */
  stamp: string;
  /** What a trust of this copy covers; null when nothing of it needs trust. */
  asks?: ArtifactViewAsks | null;
}>;

/** What a trust of a copy of an artifact covers: what a person is shown before they decide. */
export type ArtifactViewAsks = Readonly<{
  hash: string; canBeTrusted: boolean; pluginFiles: readonly string[]; packages: readonly string[]; network: readonly string[]; downloads: boolean; sessions: boolean;
  problems: readonly string[];
}>;

/** What became of a request to trust an artifact: the person confirmed, said no, could not be asked, or the artifact is no longer what was shown. */
export type ArtifactTrustAnswer = "trusted" | "declined" | "unavailable" | "changed" | "failed";

type ViewReply = Readonly<{ status: string; view?: ArtifactViewOpened | null }>;

/** The requests of the views of artifacts of the host (the `artifacts` service), injected for tests. */
export type ArtifactsApi = Readonly<{
  open(request: { expectedEpoch: string; folder: string }): Promise<ViewReply>;
  reload(request: { expectedEpoch: string; token: string }): Promise<ViewReply>;
  close(request: { expectedEpoch: string; token: string }): Promise<unknown>;
  stamp(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; stamp?: string | null }>>;
  trust(request: { expectedEpoch: string; token: string; hash: string }): Promise<Readonly<{ status: string }>>;
  revoke(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string }>>;
  browse(request: { expectedEpoch: string; token: string }): Promise<Readonly<{ status: string; url?: string | null }>>;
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
  changed(view: ArtifactViewOpened): Promise<boolean>;
  /** Asks the person at the computer to trust what a view showed: the system asks them, and the page cannot answer for them. */
  trust(view: ArtifactViewOpened): Promise<ArtifactTrustAnswer>;
  /** Takes back the trust of the artifact of a view; false when it could not be. */
  revoke(view: ArtifactViewOpened): Promise<boolean>;
  /** The address at which a web browser of this computer shows the artifact of a view; null when the host serves none. */
  browse(view: ArtifactViewOpened): Promise<string | null>;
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
        // Only an address of this computer, as the host says it serves: nothing else is opened in its name.
        return reply.status === "ok" && typeof reply.url === "string" && /^http:\/\/127\.0\.0\.1:\d{1,5}\/a\/[0-9a-f]{32}\/$/u.test(reply.url) ? reply.url : null;
      } catch { return null; }
    },
    async changed(view) {
      try {
        const reply = await api.stamp({ expectedEpoch: epoch, token: view.token });
        return reply.status === "closed" || (reply.status === "ok" && typeof reply.stamp === "string" && reply.stamp !== view.stamp);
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
