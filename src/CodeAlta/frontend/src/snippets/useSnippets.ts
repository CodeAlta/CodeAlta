import { useCallback, useEffect, useMemo, useState } from "react";
import { snippets as defaultSnippetsApi, type SnippetItem, type SnippetMutationResponse } from "#neoastra";
import type { SnippetScope } from "./snippetModel";
import { SnippetsContext, useSnippetsContext, type SnippetsController, type SnippetsPopupOptions } from "./snippetsContext";

export { SnippetsContext, useSnippetsContext, type SnippetsController, type SnippetsPopupOptions };

export type SnippetsApi = Pick<typeof defaultSnippetsApi, "list" | "save" | "delete" | "move" | "watch">;

/**
 * Maintains the live snippet list for the active `(epoch, projectId, spaceId)` context and automatically
 * re-lists whenever the host emits a change on `snippets.watch`.
 */
export function useSnippets({
  epoch,
  projectId,
  projectName,
  spaceId,
  spaceName,
  openSettings,
  openPopup,
  api = defaultSnippetsApi,
}: {
  epoch: string | null;
  projectId: string | null;
  projectName: string | null;
  spaceId: string | null;
  spaceName: string | null;
  openSettings: () => void;
  openPopup: (options?: SnippetsPopupOptions) => void;
  api?: SnippetsApi;
}): SnippetsController {
  const context = useMemo(() => ({ epoch, projectId, spaceId }), [epoch, projectId, spaceId]);
  const [listing, setListing] = useState<{ context: typeof context; items: readonly SnippetItem[] } | null>(null);
  const [loading, setLoading] = useState(false);
  const [generation, setGeneration] = useState(0);
  const refresh = useCallback(() => setGeneration(value => value + 1), []);

  useEffect(() => {
    if (!epoch) return;
    const controller = new AbortController();
    setLoading(true);
    void api.list({ expectedEpoch: epoch, projectId, spaceId }, { signal: controller.signal })
      .then(response => {
        if (!controller.signal.aborted) setListing({ context, items: response.status === "ok" ? response.items : [] });
      })
      .catch(() => {
        if (!controller.signal.aborted) setListing(null);
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [api, context, epoch, projectId, spaceId, generation]);

  useSnippetWatch(api, epoch, refresh);

  const mutate = useCallback(async (call: (epoch: string) => Promise<SnippetMutationResponse>): Promise<SnippetMutationResponse> => {
    if (!epoch) return { status: "unavailable", snippet: null, displaced: null, message: null };
    try {
      const reply = await call(epoch);
      if (reply.status === "ok" || reply.status === "conflict") refresh();
      return reply;
    } catch {
      return { status: "write_failed", snippet: null, displaced: null, message: null };
    }
  }, [epoch, refresh]);

  const save: SnippetsController["save"] = useCallback(input => mutate(expectedEpoch => api.save({
    expectedEpoch,
    scope: input.scope,
    projectId: input.scope === "project" ? projectId : null,
    spaceId: input.scope === "space" ? spaceId : null,
    id: input.id ?? null,
    title: input.title,
    body: input.body,
    shortcut: input.shortcut ?? null,
    expectedRevision: input.expectedRevision ?? null,
    replaceShortcut: input.replaceShortcut ?? false,
  })), [api, mutate, projectId, spaceId]);

  const remove: SnippetsController["remove"] = useCallback((snippet, displaced) => mutate(expectedEpoch => api.delete({
    expectedEpoch, projectId, spaceId, scope: snippet.scope, ...removalOf(snippet, displaced),
  })), [api, mutate, projectId, spaceId]);

  const move: SnippetsController["move"] = useCallback((snippet, displaced, targetScope, title) => mutate(expectedEpoch => api.move({
    expectedEpoch, projectId, spaceId, sourceScope: snippet.scope, targetScope,
    targetProjectId: targetScope === "project" ? projectId : null,
    targetSpaceId: targetScope === "space" ? spaceId : null,
    replaceShortcut: true,
    edits: { title, body: snippet.body, shortcut: snippet.shortcut },
    ...removalOf(snippet, displaced),
  })), [api, mutate, projectId, spaceId]);

  return useMemo(() => ({
    available: !!epoch,
    epoch, projectId, projectName, spaceId, spaceName,
    items: listing?.context === context ? listing.items : [],
    loading: !!epoch && loading,
    refresh, save, remove, move, openSettings, openPopup,
  }), [epoch, projectId, projectName, spaceId, spaceName, listing, context, loading, refresh, save, remove, move, openSettings, openPopup]);
}

function removalOf(snippet: SnippetItem, displaced: SnippetItem | null) {
  return {
    id: snippet.id, expectedRevision: snippet.revision,
    restoreId: displaced?.id ?? null, restoreRevision: displaced?.revision ?? null,
  };
}

export function useSnippetWatch(api: SnippetsApi, epoch: string | null, refresh: () => void) {
  useEffect(() => {
    if (!epoch) return;
    const controller = new AbortController();
    void (async () => {
      try {
        const stream = await api.watch({ expectedEpoch: epoch }, { signal: controller.signal });
        for await (const _event of stream) {
          if (controller.signal.aborted) break;
          // The initial notification closes the gap between the first list and subscribing.
          refresh();
        }
      } catch {
        // Stream closed or host unavailable; manual refresh or next epoch recovers.
      }
    })();
    return () => controller.abort();
  }, [api, epoch, refresh]);
}
