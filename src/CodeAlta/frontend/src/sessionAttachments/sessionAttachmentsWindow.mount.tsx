import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { inlineImageSource } from "../timelineImages";
import { SessionAttachmentsWindow } from "./SessionAttachmentsWindow";
import type { SessionAttachment } from "./sessionAttachments";

// The attachments window of a session with four images in three records over two days, two pasted into a prompt and two
// that tools gave the model, and a PDF attached to the first prompt. It records where "Go to message" goes, the files it
// asked to show, and when the window closes.
function picture(color: string, width: number, height: number) {
  const canvas = document.createElement("canvas");
  canvas.width = width; canvas.height = height;
  const context = canvas.getContext("2d")!;
  context.fillStyle = color; context.fillRect(0, 0, width, height);
  return canvas.toDataURL("image/png");
}

const attachments: SessionAttachment[] = [
  { kind: "image", offset: "100", index: 0, title: "Login page", mediaType: "image/png", fromUser: true, tool: null, timestamp: "2026-12-14T09:00:00" },
  { kind: "image", offset: "100", index: 1, title: "Error dialog", mediaType: "image/png", fromUser: true, tool: null, timestamp: "2026-12-14T09:00:00" },
  { kind: "file", offset: "100", index: 0, title: "report.pdf", mediaType: "application/pdf", fromUser: true, tool: null, timestamp: "2026-12-14T09:00:00" },
  { kind: "image", offset: "200", index: 0, title: "Boss wave", mediaType: "image/png", fromUser: false, tool: "take_screenshot", timestamp: "2026-12-15T07:00:00" },
  { kind: "image", offset: "300", index: 0, title: "Blender study", mediaType: "image/png", fromUser: false, tool: "render", timestamp: "2026-12-15T08:00:00" },
];
const pictures: Record<string, string[]> = {
  "100": [picture("#4f8cff", 640, 400), picture("#e05050", 300, 200)],
  "200": [picture("#50c050", 1200, 800)],
  "300": [picture("#c050e0", 200, 1600)],
};
const state = { revealed: [] as string[], files: [] as string[], closed: 0, lists: 0 };
const read = (offset: string) => inlineImageSource(`record:${offset}`, (pictures[offset] ?? []).map(url => ({ url })));
Object.assign(window, { sessionAttachmentsFixture: { state } });

function Host() {
  const [open, setOpen] = useState(true);
  return open ? <SessionAttachmentsWindow title="Wave Crusher" read={read} platform="macos"
    list={async () => { state.lists++; return { status: "ok", attachments, truncated: false, canReveal: true }; }}
    onRevealFile={async file => { state.files.push(`${file.offset}/${file.index}`); return true; }}
    onReveal={offset => state.revealed.push(offset)} onClose={() => { state.closed++; setOpen(false); }} /> : null;
}

createRoot(document.getElementById("root")!).render(<StrictMode><div className="ide-shell" style={{ height: "100%" }}><Host /></div></StrictMode>);
