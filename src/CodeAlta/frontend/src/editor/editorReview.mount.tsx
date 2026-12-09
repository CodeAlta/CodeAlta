// Disposable page; a real code editor of a project over two Markdown files in memory, whose files take the comments of
// a review, over a reviews hub whose host is in memory. The page drives it through `editorReviewFixture`.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import type { FileTab } from "../fileTabs";
import { createReviewsHub } from "../review/reviewsHub";
import { createReviewServer } from "../review/reviewServer.mount";
import { ReviewsHubContext } from "../review/useReviews";
import { ShellLanguageContext } from "../shellLanguage";
import type { EditorRequest } from "./editorWorkbench";
import { createFileEditors } from "./fileEditors";
import { ProjectEditor } from "./ProjectEditor";
// The page of the review tests has the styles of the window and of the reviews; the editor is laid out by its own.
import "./editor.css";

const page = (name: string) => `# Page ${name}\n\nFirst paragraph of ${name}.\n\nSecond paragraph of ${name}.\n\nThird paragraph of ${name}.\n`;
const code = [
  "export function sample() {",
  "  const first = 1;",
  "  const second = 2;",
  "  return first + second;",
  "}",
  "",
  "export const tail = sample();",
  "",
].join("\n");
const texts: Readonly<Record<string, string>> = { "docs/a.md": page("A"), "docs/b.md": page("B"), "src/sample.ts": code };
const tab: FileTab = { projectId: "p", projectPath: "/work/project", view: "editor" };
const refused = async () => ({ status: "unavailable" }) as never;
const api = {
  read: async (request: { path: string }) => {
    const text = texts[request.path];
    return text === undefined ? { status: "not_found" } : { status: "ok", content: text, revision: "1", readOnly: false, stamp: "1", encoding: "utf-8", length: text.length, path: request.path };
  },
  stat: async () => ({ status: "ok", files: [] }) as never,
  write: refused, list: refused, create: refused, rename: refused, delete: refused, image: refused, reveal: refused, search: refused,
};
const git = { changes: refused };
const server = createReviewServer(texts["docs/a.md"]);
const hub = createReviewsHub(server.api);
hub.connect("epoch");
const review = { sessions: [], current: null, openSession: () => { } };
const editors = createFileEditors();
const state = { open: (_: string, __: NonNullable<EditorRequest["view"]>) => { } };

function Fixture() {
  const [request, setRequest] = useState<EditorRequest>({ path: "docs/a.md", line: null, column: null, explorer: false, view: "preview" });
  state.open = (path, view) => setRequest({ path, line: null, column: null, explorer: null, view });
  return <ReviewsHubContext.Provider value={hub}>
    <div style={{ width: 1000, height: 800 }}>
      <ProjectEditor tab={tab} projectName="project" epoch="epoch" visible active platform="windows" editors={editors} request={request}
        onActivate={() => { }} review={review} api={api as never} git={git as never} />
    </div>
  </ReviewsHubContext.Provider>;
}

localStorage.clear();
createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => { } }}><Fixture /></ShellLanguageContext.Provider>
</StrictMode>);
Object.assign(window, { editorReviewFixture: {
  server,
  /** Shows a file in a view, as a request of the window does. */
  open(path: string, view: "preview" | "source") { state.open(path, view); },
  /** The rendered block of the preview that comes from these lines. */
  block: (lines: string) => document.querySelector<HTMLElement>(`.editor-markdown .markdown-content [data-source-lines="${lines}"]`),
} });
document.documentElement.classList.add("bp6-dark");
