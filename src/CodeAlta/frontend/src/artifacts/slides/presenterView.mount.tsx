// Disposable page: a show of many slides in the presenter view, over a player and an audience window the fixture
// plays. Driven by presenterView.browser.test.ts.
import { StrictMode, createElement, type MutableRefObject } from "react";
import { createRoot } from "react-dom/client";
import type { ArtifactPresentAudienceState, ArtifactPresentShow } from "../artifactHost";
import { PresenterView, type PresenterControllerHandle } from "./PresenterView";
import "../../stage/stage.css";

/** What only the speaker may read: the test looks for it in the page. */
const notesMark = "PRIVATE-NOTES";
const titles = ["Your agents. One workspace.", "Not another chat box.", "CodeAlta at a glance", "Where did we leave that change?", "This is CodeAlta Desktop.", "More minds. One clear view."];
const titleOf = (index: number) => index < titles.length ? titles[index]! : index === 23 ? "What may the agent see and do?" : index === 29 ? "One fleet, encrypted end to end." : `Topic ${index + 1}`;

// The player of the fixture: a page that keeps the slide it shows, takes the commands of the window around it and
// tells it its state, the pointer and the keys it gets, as the player of a deck does.
const player = (count: number) => `data:text/html,${encodeURIComponent(`<!doctype html><body style="margin:0;height:100vh;display:grid;place-items:center;background:#0b2545;color:#fff;font:600 64px system-ui"><h1 id="shown"></h1><script>
  let index = 0, host = false;
  const tell = () => {
    document.getElementById("shown").textContent = "Audience slide " + (index + 1);
    parent.postMessage({ type: "codealta.slides.present.state", slideId: "s" + (index + 1), index, step: 0, maxStep: 0, slideCount: ${count}, blackout: false, paused: false }, "*");
  };
  addEventListener("message", event => {
    const message = event.data;
    if (!message || message.type !== "codealta.slides.present.command") return;
    if (message.cmd === "host") { host = message.overview === true; document.body.dataset.host = String(host); return; }
    if (message.cmd === "next") index = Math.min(${count - 1}, index + 1);
    else if (message.cmd === "prev") index = Math.max(0, index - 1);
    else if (message.cmd === "jump") index = typeof message.slideId === "string" ? Number(message.slideId.slice(1)) - 1 : Number(message.index);
    tell();
  });
  addEventListener("keydown", event => {
    if (event.key === "Escape") parent.postMessage({ type: "codealta.slides.present.exit" }, "*");
    else if (event.key === "g" && host) parent.postMessage({ type: "codealta.slides.present.overview" }, "*");
    else if (event.key === "ArrowRight") { index = Math.min(${count - 1}, index + 1); tell(); }
  });
  tell();
</script></body>`)}`;

const fixture = {
  notesMark,
  /** How many times the show was asked to end. */
  exits: 0,
  /** The commands the audience window of the speaker view got. */
  commands: [] as Record<string, unknown>[],
  controller: { current: null } as MutableRefObject<PresenterControllerHandle | null>,
  /** How many pictures of slides were asked for, by slide. */
  previews: new Map<string, number>(),
  /** Shows a deck of `count` slides from its first slide. */
  mount(count = 38) { run += 1; audience = 0; fixture.commands.length = 0; root.render(createElement(StrictMode, null, createElement(Shown, { count, showId: `show-${run}` }))); },
  /** The theme of the application around the show. */
  theme(name: "dark" | "light") {
    document.documentElement.classList.toggle("bp6-dark", name === "dark");
    if (name === "light") document.documentElement.dataset.theme = "light";
    else delete document.documentElement.dataset.theme;
  },
};
let run = 0;
// The slide the audience window of the speaker view shows.
let audience = 0;

function Shown({ count, showId }: { count: number; showId: string }) {
  const show: ArtifactPresentShow = {
    showId,
    frozenRevision: "r1",
    slideCount: count,
    audienceUrl: player(count),
    slides: Array.from({ length: count }, (_, index) => ({ id: `s${index + 1}`, title: titleOf(index), stepCount: 0, notesMarkdown: `${notesMark} of slide ${index + 1}`, transition: "none" })),
  };
  const state = (): ArtifactPresentAudienceState => ({ slideId: `s${audience + 1}`, index: audience, step: 0, maxStep: 0, slideCount: count, blackout: false, paused: false });
  return createElement(PresenterView, {
    title: "Fixture deck",
    show,
    controllerRef: fixture.controller,
    previewOf: (slideId: string) => {
      fixture.previews.set(slideId, (fixture.previews.get(slideId) ?? 0) + 1);
      const number = Number(slideId.slice(1));
      const page = `<!doctype html><body data-preview="${slideId}" style="margin:0;height:100vh;display:grid;place-items:center;background:hsl(${(number * 47) % 360} 55% 28%);color:#fff;font:700 420px system-ui">${number}</body>`;
      return { src: `data:text/html,${encodeURIComponent(page)}`, width: 1920, height: 1080, mode: "dark" };
    },
    onListDisplays: async () => [{ id: "d1", name: "Built-in display", isPrimary: true }, { id: "d2", name: "Projector", isPrimary: false }],
    onOpenAudienceWindow: async () => ({ ok: true, displayId: "d2" }),
    onAudienceCommand: async (_showId: string, command: Record<string, unknown>) => {
      if (command.cmd !== "state") fixture.commands.push(command);
      if (command.cmd === "next") audience = Math.min(count - 1, audience + 1);
      else if (command.cmd === "prev") audience = Math.max(0, audience - 1);
      else if (command.cmd === "jump") audience = typeof command.slideId === "string" ? Number(command.slideId.slice(1)) - 1 : Number(command.index);
      return state();
    },
    onExit: () => { fixture.exits += 1; },
  });
}

fixture.theme("dark");
const root = createRoot(document.getElementById("root")!);
fixture.mount();
Object.assign(window, { presenterFixture: fixture });
