import { registerStageAdapter, type StageAdapterActions, type StageAdapterContext, type StageHostAdapter } from "./stageAdapter";

/** Stage host adapter for `type: "slides"` presentation deck artifacts. */
export const slidesStageAdapter: StageHostAdapter = {
  typeId: "slides",
  loadsBoardManifest: true,
  supportsPresent: true,
  supportsSpeakerNotes: true,
  supportsSlideInsertBar: true,
  supportsSlideSorter: true,
  supportsInlineDocEdit: false,
  bindActions(ctx: StageAdapterContext, editable: boolean): StageAdapterActions {
    if (!editable) return {};

    return {
      onAddSlide: async afterSlideId => {
        const res = await ctx.invokeOperation("insert-slide", {
          after: afterSlideId ?? null,
          layout: "content",
          title: "New Slide",
        }).catch(() => null) as { output?: { slideId?: string } } | null;
        if (res?.output?.slideId) {
          ctx.setSelection([`board:${res.output.slideId}`]);
        }
      },
      onDuplicateSlide: async slideId => {
        const res = await ctx.invokeOperation("duplicate-slides", { ids: [slideId] }).catch(() => null) as { output?: { createdIds?: readonly string[] } } | null;
        const createdId = res?.output?.createdIds?.[0];
        if (createdId) {
          ctx.setSelection([`board:${createdId}`]);
        }
      },
      onDuplicateSlides: async slideIds => {
        if (slideIds.length === 0) return;
        const res = await ctx.invokeOperation("duplicate-slides", { ids: [...slideIds] }).catch(() => null) as { output?: { createdIds?: readonly string[] } } | null;
        const createdIds = res?.output?.createdIds;
        if (createdIds && createdIds.length > 0) {
          ctx.setSelection(createdIds.map(id => `board:${id}`));
        }
      },
      onToggleSkipSlide: async slide => {
        await ctx.invokeOperation("set-slide", { id: slide.id, skip: !slide.skipped }).catch(() => undefined);
      },
      onToggleExtractSlide: async slide => {
        const isIncluded = Boolean(slide.sourceFile && slide.sourceFile !== "deck.md");
        if (isIncluded) {
          await ctx.invokeOperation("inline-slide", { id: slide.id }).catch(() => undefined);
        } else {
          await ctx.invokeOperation("extract-slide", { id: slide.id }).catch(() => undefined);
        }
      },
      onDeleteSlide: async slideId => {
        await ctx.invokeOperation("delete-slides", { ids: [slideId] }).catch(() => undefined);
      },
      onDeleteSlides: async slideIds => {
        if (slideIds.length === 0) return;
        await ctx.invokeOperation("delete-slides", { ids: [...slideIds] }).catch(() => undefined);
      },
      onReorderSlide: async (slideId, beforeSlideId) => {
        await ctx.invokeOperation("move-slides", {
          ids: [slideId],
          before: beforeSlideId,
        }).catch(() => undefined);
        ctx.setSelection([`board:${slideId}`]);
      },
      onInsertBlock: async (slideId, kind) => {
        let src: string | undefined;
        if ((kind === "image" || kind === "video") && ctx.pickAndImportAsset) {
          const imported = await ctx.pickAndImportAsset(kind);
          if (imported.status !== "ok") return;
          src = imported.path;
        }
        const payload: Record<string, unknown> = src ? { slideId, kind, src } : { slideId, kind };
        const res = await ctx.invokeOperation("insert-block", payload).catch(() => null) as { output?: { nodeId?: string } } | null;
        if (res?.output?.nodeId) {
          ctx.setSelection([`board:${slideId}`, res.output.nodeId]);
        }
      },
      onArtboardMove: (moves, baseRevision) => {
        if (moves.length === 0) return;
        ctx.optimisticMoveArtboards(moves);
        const positions = moves.map(m => ({ id: m.id, x: Math.round(m.x), y: Math.round(m.y) }));
        void ctx.invokeOperation("save-storyboard", { positions }, baseRevision || ctx.getRevision())
          .then(res => {
            const reply = res as { status?: string; error?: string } | null;
            if (reply && reply.status && reply.status !== "ok") {
              void ctx.reloadBoard?.();
              ctx.reportError?.(reply.error || `Could not save storyboard layout (${reply.status}).`);
            }
          })
          .catch(() => {
            void ctx.reloadBoard?.();
            ctx.reportError?.("Could not save storyboard layout; reloaded authoritative board.");
          });
      },
      onPreviewApplyBoardOrder: async orderedIds => {
        if (orderedIds.length === 0) return null;
        const rev = ctx.getRevision();
        const res = await ctx.invokeOperation("apply-storyboard-order", { orderedIds: [...orderedIds], dryRun: true }, rev)
          .catch(() => null) as { output?: { changedCount?: number; beforeOrder?: readonly string[]; afterOrder?: readonly string[] } } | null;
        if (!res?.output) return null;
        return {
          changedCount: res.output.changedCount ?? 0,
          beforeOrder: res.output.beforeOrder ?? [],
          afterOrder: res.output.afterOrder ?? [],
          revision: rev,
        };
      },
      onConfirmApplyBoardOrder: async (orderedIds, expectedRevision) => {
        if (orderedIds.length === 0) return false;
        const res = await ctx.invokeOperation("apply-storyboard-order", { orderedIds: [...orderedIds], dryRun: false }, expectedRevision)
          .catch(() => null) as { status?: string; error?: string } | null;
        if (res && (!res.status || res.status === "ok")) return true;
        void ctx.reloadBoard?.();
        ctx.reportError?.(res?.error || "Could not apply board order to deck.md.");
        return false;
      },
    };
  },
};

registerStageAdapter(slidesStageAdapter);
