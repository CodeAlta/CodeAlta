// Disposable page: ArtifactComments sidebar and ArtifactInlineThreadPopover mounted side by side.
// Driven by artifactComments.browser.test.ts.
import { StrictMode, createElement, useState } from "react";
import { createRoot } from "react-dom/client";
import type { ArtifactThread } from "./artifactHost";
import { ArtifactComments } from "./ArtifactComments";
import { ArtifactInlineThreadPopover } from "./ArtifactInlineComment";

const initialThreads: ArtifactThread[] = [
  {
    id: "t1",
    status: "open",
    kind: "element",
    page: "index.html",
    selector: "#hero",
    text: "Hero title",
    stamp: "s1",
    comments: [
      { id: "c1", author: "user", authorKind: "user", createdAt: "2026-12-05T10:00:00Z", body: "Make the title shorter." },
      { id: "c2", author: "codex", authorKind: "agent", createdAt: "2026-12-05T10:01:00Z", body: "Shortened to 4 words." },
      { id: "c3", author: "user", authorKind: "user", createdAt: "2026-12-05T10:02:00Z", body: "Also tighten spacing." },
    ],
  },
];

const fixture = {
  edits: [] as { source: string; threadId: string; commentId: string; body: string }[],
  deletes: [] as { source: string; threadId: string; commentId: string | null }[],
  selected: [] as string[],
  popoverClosed: 0,
  failNext: false,
};

function Harness() {
  const [threads, setThreads] = useState<readonly ArtifactThread[]>(initialThreads);

  const edit = (source: string) => async (threadId: string, commentId: string, body: string): Promise<boolean> => {
    fixture.edits.push({ source, threadId, commentId, body });
    if (fixture.failNext) {
      fixture.failNext = false;
      return false;
    }
    setThreads(current => current.map(thread => thread.id !== threadId ? thread : {
      ...thread,
      comments: thread.comments.map(comment => comment.id !== commentId ? comment : {
        ...comment,
        body,
        updatedAt: "2026-12-05T10:05:00Z",
      }),
    }));
    return true;
  };

  const remove = (source: string) => async (threadId: string, commentId: string | null = null): Promise<boolean> => {
    fixture.deletes.push({ source, threadId, commentId });
    if (fixture.failNext) {
      fixture.failNext = false;
      return false;
    }
    setThreads(current => current.flatMap(thread => {
      if (thread.id !== threadId) return [thread];
      if (commentId === null) return [];
      const next = thread.comments.filter(comment => comment.id !== commentId);
      return next.length === 0 ? [] : [{ ...thread, comments: next }];
    }));
    return true;
  };

  return createElement(
    "div",
    { style: { display: "flex", gap: "16px", position: "relative", width: "900px", height: "520px" } },
    createElement(
      "div",
      { "data-surface": "sidebar", style: { width: "340px", height: "500px", display: "flex" } },
      createElement(ArtifactComments, {
        threads,
        problem: null,
        pointing: false,
        draft: null,
        sessions: [],
        busy: false,
        onPoint: () => undefined,
        onWhole: () => undefined,
        onCancelDraft: () => undefined,
        onAdd: () => undefined,
        onReply: async () => true,
        onEdit: edit("sidebar"),
        onDelete: remove("sidebar"),
        onResolve: () => undefined,
        onSend: () => undefined,
        onSelectThread: thread => { fixture.selected.push(thread.id); },
      }),
    ),
    createElement(
      "div",
      { "data-surface": "inline", style: { position: "relative", width: "520px", height: "500px" } },
      createElement(ArtifactInlineThreadPopover, {
        threads,
        anchorBox: { x: 40, y: 40, width: 120, height: 32 },
        containerSize: { width: 520, height: 500 },
        busy: false,
        onReply: async () => true,
        onEdit: edit("inline"),
        onDelete: remove("inline"),
        onResolve: () => undefined,
        onClose: () => { fixture.popoverClosed++; },
      }),
    ),
  );
}

createRoot(document.getElementById("root")!).render(createElement(StrictMode, null, createElement(Harness)));
Object.assign(window, { commentsFixture: fixture });
