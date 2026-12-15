import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { inlineImageSource } from "../timelineImages";
import { SessionImagesWindow } from "./SessionImagesWindow";
import type { SessionImage } from "./sessionImages";

// The images window of a session with four images in three records over two days: two pasted into a prompt and two
// that tools gave the model. It records where "Go to message" goes and when the window closes.
function picture(color: string, width: number, height: number) {
  const canvas = document.createElement("canvas");
  canvas.width = width; canvas.height = height;
  const context = canvas.getContext("2d")!;
  context.fillStyle = color; context.fillRect(0, 0, width, height);
  return canvas.toDataURL("image/png");
}

const images: SessionImage[] = [
  { offset: "100", index: 0, title: "Login page", mediaType: "image/png", fromUser: true, tool: null, timestamp: "2026-12-14T09:00:00" },
  { offset: "100", index: 1, title: "Error dialog", mediaType: "image/png", fromUser: true, tool: null, timestamp: "2026-12-14T09:00:00" },
  { offset: "200", index: 0, title: "Boss wave", mediaType: "image/png", fromUser: false, tool: "take_screenshot", timestamp: "2026-12-15T07:00:00" },
  { offset: "300", index: 0, title: "Blender study", mediaType: "image/png", fromUser: false, tool: "render", timestamp: "2026-12-15T08:00:00" },
];
const pictures: Record<string, string[]> = {
  "100": [picture("#4f8cff", 640, 400), picture("#e05050", 300, 200)],
  "200": [picture("#50c050", 1200, 800)],
  "300": [picture("#c050e0", 200, 300)],
};
const state = { revealed: [] as string[], closed: 0, lists: 0 };
const read = (offset: string) => inlineImageSource(`record:${offset}`, (pictures[offset] ?? []).map(url => ({ url })));
Object.assign(window, { sessionImagesFixture: { state } });

function Host() {
  const [open, setOpen] = useState(true);
  return open ? <SessionImagesWindow title="Wave Crusher" read={read}
    list={async () => { state.lists++; return { status: "ok", images, truncated: false }; }}
    onReveal={offset => state.revealed.push(offset)} onClose={() => { state.closed++; setOpen(false); }} /> : null;
}

createRoot(document.getElementById("root")!).render(<StrictMode><div className="ide-shell" style={{ height: "100%" }}><Host /></div></StrictMode>);
