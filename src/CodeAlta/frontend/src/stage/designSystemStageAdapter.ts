import { registerStageAdapter, type StageAdapterActions, type StageAdapterContext, type StageHostAdapter } from "./stageAdapter";

const PROTECTED_DESIGN_SYSTEM_PAGES = new Set(["overview", "foundations", "specimens", "guidelines"]);

/** Stage host adapter for `type: "design-system"` artifacts. */
export const designSystemStageAdapter: StageHostAdapter = {
  typeId: "design-system",
  loadsBoardManifest: true,
  supportsPresent: false,
  supportsSpeakerNotes: false,
  supportsSlideInsertBar: false,
  supportsSlideSorter: false,
  supportsInlineDocEdit: true,
  bindActions(ctx: StageAdapterContext, editable: boolean): StageAdapterActions {
    if (!editable) {
      return {
        canDeletePage: pageId => !PROTECTED_DESIGN_SYSTEM_PAGES.has(pageId),
      };
    }

    return {
      canDeletePage: pageId => !PROTECTED_DESIGN_SYSTEM_PAGES.has(pageId),
      onEditArtboard: artboard => {
        ctx.startEditArtboard(artboard);
      },
      onStartEditBoard: artboard => {
        ctx.startEditArtboard(artboard);
      },
      onAddPage: async name => {
        const res = await ctx.invokeOperation("upsert-page", { name }).catch(() => null) as { output?: { id?: string } } | null;
        if (res?.output?.id) ctx.setActivePage(res.output.id);
      },
      onRenamePage: async (pageId, nextName) => {
        await ctx.invokeOperation("upsert-page", { id: pageId, name: nextName }).catch(() => undefined);
      },
      onDeletePage: async pageId => {
        await ctx.invokeOperation("delete-page", { id: pageId }).catch(() => undefined);
      },
      onAddArtboard: async (pageId, boardTitle) => {
        const res = await ctx.invokeOperation("upsert-artboard", { page: pageId, title: boardTitle, kind: "doc" }).catch(() => null) as { output?: { id?: string } } | null;
        ctx.setActivePage(pageId);
        if (res?.output?.id) {
          ctx.setSelection([`board:${res.output.id}`]);
          ctx.setPendingEditBoardId(res.output.id);
        }
      },
      onRenameArtboard: async (boardId, nextTitle) => {
        await ctx.invokeOperation("upsert-artboard", { id: boardId, title: nextTitle }).catch(() => undefined);
      },
      onDeleteArtboard: async boardId => {
        const target = ctx.board.artboards.find(b => b.id === boardId);
        if (ctx.editingBoardId === boardId) ctx.discardEditArtboard();
        if (target?.docKind === "doc" && target.docId && target.docId !== "overview") {
          await ctx.invokeOperation("delete-doc", { id: target.docId }).catch(() => undefined);
        } else {
          await ctx.invokeOperation("delete-artboard", { id: boardId }).catch(() => undefined);
        }
      },
      onReorderPages: async pageIds => {
        await ctx.invokeOperation("reorder-pages", { pageIds }).catch(() => undefined);
      },
      onOrganizeArtboard: async (boardId, targetPageId, beforeBoardId) => {
        const input = beforeBoardId
          ? { id: boardId, targetPage: targetPageId, beforeId: beforeBoardId }
          : { id: boardId, targetPage: targetPageId };
        await ctx.invokeOperation("organize-artboard", input).catch(() => undefined);
        ctx.setActivePage(targetPageId);
        ctx.setSelection([`board:${boardId}`]);
      },
      onArtboardMove: (moves, baseRevision) => {
        if (moves.length === 0) return;
        ctx.optimisticMoveArtboards(moves);
        void ctx.invokeOperation("move-artboards", { moves }, baseRevision || ctx.getRevision()).catch(() => undefined);
      },
      onArtboardResize: (id, width, height, baseRevision) => {
        void ctx.invokeOperation("resize-artboard", { id, width, height }, baseRevision || ctx.getRevision()).catch(() => undefined);
      },
    };
  },
};

registerStageAdapter(designSystemStageAdapter);
