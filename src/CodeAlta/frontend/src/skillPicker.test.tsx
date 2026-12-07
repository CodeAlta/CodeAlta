import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { locales, translate } from "./localization";
import type { SkillChoice } from "./search/skillResults";
import { ShellLanguageContext } from "./shellLanguage";
import { SkillChoiceCells } from "./SkillPromptPicker";

const never = () => assert.fail("rendering must not act");
const choice = (name: string, source: string, argumentHint: string | null = null): SkillChoice => ({ name, title: name, description: `What ${name} is for.`, source, argumentHint });
const cells = (skill: SkillChoice, locale: typeof locales[number] = "en") => renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
  createElement(SkillChoiceCells, { skill })));

test("a row of the / picker says what goes with a skill after its name, when its SKILL.md hints it", () => {
  const hinted = cells(choice("commit", "ProjectAlta", "[message] [--amend]"));
  assert.ok(hinted.includes('<span class="plugin-picker-label"><code class="global-search-skill-name">/commit</code><span class="skill-picker-hint">[message] [--amend]</span></span>'), hinted);
  assert.ok(hinted.includes('<span class="plugin-picker-description">What commit is for.</span>'), hinted);
  // Without a hint the name is alone, as before; a host that does not send the field is one without a hint.
  for (const skill of [choice("tdd", "Builtin"), choice("tdd", "Builtin", ""), { name: "tdd", title: "tdd", description: "What tdd is for.", source: "Builtin" }])
    assert.ok(cells(skill).includes('<span class="plugin-picker-label"><code class="global-search-skill-name">/tdd</code></span>'), cells(skill));
  // A hint is text, whatever it holds.
  assert.ok(cells(choice("odd", "UserAlta", "<file> & more")).includes('<span class="skill-picker-hint">&lt;file&gt; &amp; more</span>'));
});

test("a row of the / picker has the logo of Claude Code or of GitHub Copilot beside where their skills come from, in every language", () => {
  const source = (html: string) => { const part = /<span class="skill-picker-source">(.*)<\/span>$/.exec(html)![1];
    return { brands: [...part.matchAll(/<svg class="brand-icon" data-brand="([^"]*)"[^>]*role="img" aria-label="([^"]*)"/g)].map(match => [match[1], match[2]]),
      tag: /<span class="global-search-tag">([^<]*)<\/span>/.exec(part)?.[1] }; };
  for (const locale of locales) {
    for (const [name, label] of [["ProjectClaude", "Project"], ["UserClaude", "User"]] as const)
      assert.deepEqual(source(cells(choice("commit", name), locale)), { brands: [["claudecode", translate(locale, "From the Claude Code layout")]], tag: translate(locale, label) });
    for (const [name, label] of [["ProjectCopilot", "Project"], ["UserCopilot", "User"]] as const)
      assert.deepEqual(source(cells(choice("summary", name), locale)), { brands: [["githubcopilot", translate(locale, "From the GitHub Copilot layout")]], tag: translate(locale, label) });
    // Any other skill has the tag of where it comes from, and no logo.
    for (const [name, label] of [["ProjectAlta", "Project"], ["UserCommon", "User"], ["SpaceFolder", "Space"], ["Plugin", "Plugin"], ["Builtin", "Built-in"], ["ArtifactType", "Type of artifact"], ["SomethingNew", "Plugin"]] as const)
      assert.deepEqual(source(cells(choice("skill", name), locale)), { brands: [], tag: translate(locale, label) }, `${locale} ${name}`);
  }
});
