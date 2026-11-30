import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { AgentPromptEntry } from "#neoastra";
import { PromptRows, promptHasSpaces } from "./PromptRows";
import { locales, translate } from "./localization";
import { ShellLanguageContext } from "./shellLanguage";

const never = () => assert.fail("rendering must not act");
const prompt = (id: string, scope: string, change: Partial<AgentPromptEntry> = {}): AgentPromptEntry =>
  ({ id, name: id, description: null, kind: "Agent", scope, readOnly: scope !== "Global" && scope !== "Project", shadowed: false, shadowedByScope: null, systemPromptId: null, append: true, inherits: [], ...change });
function rows(prompts: readonly AgentPromptEntry[], change: { locale?: typeof locales[number]; open?: boolean; disabled?: boolean } = {}) {
  const locale = change.locale ?? "en";
  return renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
    createElement(PromptRows, { prompts, title: "Agent prompts", selected: null, disabled: change.disabled ?? false, onSelect: never, onOpen: change.open === false ? undefined : never })));
}
const cards = (html: string) => html.split('<div class="bp6-card').slice(1);

test("prompt rows distinguish inheritance bases, targets and bound skills", () => {
  const html = rows([prompt("house", "Global", { isAbstract: true, targets: ["artifact/page"], skills: ["brand-kit"] })]);
  for (const badge of ["abstract", "target: artifact/page", "skill: brand-kit"]) assert.ok(html.includes(badge));
});

test("the row of a prompt opens its file in the code editor, as the row of a plugin does, in every language", () => {
  const prompts = [prompt("reviewer", "Global", { name: "Reviewer" }), prompt("house", "Project"), prompt("default", "BuiltIn", { name: "Default" }), prompt("planner", "CopilotGlobal")];
  for (const locale of locales) {
    const html = rows(prompts, { locale });
    assert.ok(html.includes(`>${translate(locale, "Agent prompts")}</h3>`), html);
    const [mine, local, shipped, copilot] = cards(html);
    for (const [row, name] of [[mine, "Reviewer"], [local, "house"], [copilot, "planner"]] as const) {
      assert.ok(row.includes(`aria-label="${translate(locale, "Edit {name}", { name })}"`) && row.includes(`title="${translate(locale, "Edit in the code editor")}"`), row);
    }
    // A prompt that ships with CodeAlta is read: its file is opened, not edited.
    assert.ok(shipped.includes(`title="${translate(locale, "Open in the code editor")}"`) && !shipped.includes(translate(locale, "Edit {name}", { name: "Default" })), shipped);
    assert.ok(shipped.includes(`aria-label="${translate(locale, "Open in the code editor")}: Default"`), shipped);
  }
});

test("a list without prompts shows nothing, and a page that opens no editor has rows without a button", () => {
  assert.equal(rows([]), "");
  const closed = rows([prompt("reviewer", "Global")], { open: false });
  assert.ok(closed.includes("<strong>reviewer</strong>") && !closed.includes("<button"), closed);
  assert.match(rows([prompt("reviewer", "Global")], { disabled: true }), /<button[^>]*disabled=""/);
});

test("the row of an inherited prompt identifies its scope and opens a read-only file", () => {
  const inherited = prompt("review", "Inherited:0");
  const [row] = cards(rows([inherited]));
  assert.match(row, />Inherited</);
  assert.match(row, /aria-label="Open in the code editor: review"/);
  assert.doesNotMatch(row, /Edit review/);
  assert.ok(!promptHasSpaces(inherited));
});

test("an agent of a project, of CodeAlta, GitHub Copilot or Claude Code, follows the spaces of its project", () => {
  for (const scope of ["Global", "CopilotGlobal", "ClaudeGlobal", "BuiltIn"]) assert.ok(promptHasSpaces({ kind: "Agent", scope }), scope);
  for (const scope of ["Project", "CopilotProject", "ClaudeProject"]) assert.ok(!promptHasSpaces({ kind: "Agent", scope }), scope);
  assert.ok(!promptHasSpaces({ kind: "System", scope: "Global" }));
});
