import { registerStageAdapter, type StageAdapterActions, type StageAdapterContext, type StageHostAdapter } from "./stageAdapter";

/** Stage host adapter for `type: "slides"` presentation deck artifacts. */
export const slidesStageAdapter: StageHostAdapter = {
  typeId: "slides",
  loadsBoardManifest: true,
  supportsPresent: true,
  supportsSpeakerNotes: true,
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
      onReorderSlide: async (slideId, beforeSlideId) => {
        await ctx.invokeOperation("move-slides", {
          ids: [slideId],
          before: beforeSlideId,
        }).catch(() => undefined);
        ctx.setSelection([`board:${slideId}`]);
      },
    };
  },
};

registerStageAdapter(slidesStageAdapter);
