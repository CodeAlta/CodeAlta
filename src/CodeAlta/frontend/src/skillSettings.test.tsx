import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { SkillsDetailResponse, SkillsEntry, SkillsMcpEntry } from "#neoastra";
import { formatFileSize } from "./editor/editorDocuments";
import { locales, translate } from "./localization";
import { McpSkillDetail, McpSkillRows, mcpApprovalLabels, mcpGroupKey, mcpSkillKey, SkillDetail, SkillOverview, SkillRows, skillRemovable, skillToggleable } from "./SkillSettings";
import { ShellLanguageContext } from "./shellLanguage";
import { readAssignments, readSpaces } from "./spaces/spaces";

const never = () => assert.fail("rendering must not act");
const entry = (name: string, source: string): SkillsEntry => ({ id: `${source}-${name}`, name, title: name, description: "What it is for.", source,
  scope: source.startsWith("Project") ? "Project" : source.startsWith("User") ? "User" : source, enabledGlobal: true, enabledProject: true, enabled: true, valid: true, shadowed: false, trusted: true,
  folder: `skill:global:${source}:${name}`, path: `/skills/${name}`, disabledByRepository: false,
  modelVisible: true, disableModelInvocation: false, userInvocable: true, argumentHint: null, origin: null, recentUses: 0 });
const detail = (skill: SkillsEntry, change: Partial<SkillsDetailResponse> = {}): SkillsDetailResponse => ({ status: "ok", name: skill.name, source: skill.source,
  skillFilePath: `/skills/${skill.name}/SKILL.md`, skillRootPath: `/skills/${skill.name}`, sourceId: "source", shadowedBy: null, modelVisible: true, license: null,
  // The instructions are Markdown, which only a browser renders: the text of the file is left out.
  compatibility: null, allowedTools: null, content: null, contentTruncated: false, relatedFiles: [{ category: "scripts", path: "scripts/run.ps1" }],
  diagnostics: [], relatedFilesOmitted: 0, folder: `skill:global:${skill.source}:${skill.name}`, linked: false,
  disableModelInvocation: false, userInvocable: true, argumentHint: null, whenToUse: null, paths: [], context: null, agent: null, model: null, tier: null, effort: null, ...change });
function render(skill: SkillsEntry, value: SkillsDetailResponse | undefined, change: { locale?: typeof locales[number]; edit?: boolean } = {}) {
  const locale = change.locale ?? "en";
  return renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
    createElement(SkillDetail, { skill, detail: value, failed: false, onEdit: change.edit === false ? undefined : never })));
}

test("the folder of a skill opens in the code editor: to be edited when it is the user's or a project's, to be read otherwise", () => {
  for (const locale of locales) {
    for (const source of ["UserAlta", "UserCommon", "ProjectAlta", "ProjectCommon"]) {
      const skill = entry("release-notes", source);
      const html = render(skill, detail(skill), { locale });
      assert.ok(html.includes(`aria-label="${translate(locale, "Edit {name}", { name: "release-notes" })}"`) && html.includes(`title="${translate(locale, "Edit in the code editor")}"`), html);
      assert.ok(html.includes(`>${translate(locale, "Edit")}<`) && !html.includes(translate(locale, "View files")), html);
    }
    for (const source of ["Builtin", "Plugin"]) {
      const skill = entry("codealta-plugins", source);
      const html = render(skill, detail(skill), { locale });
      assert.ok(html.includes(`aria-label="${translate(locale, "View the files of {name}", { name: "codealta-plugins" })}"`) && html.includes(`title="${translate(locale, "Open in the code editor")}"`), html);
      assert.ok(html.includes(`>${translate(locale, "View files")}<`) && !html.includes(`>${translate(locale, "Edit")}<`), html);
    }
  }
});

test("the details of a skill say where its folder and its SKILL.md are, with the buttons that open, copy and show them", () => {
  const skill = entry("release-notes", "UserAlta");
  const html = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(SkillDetail, { skill, detail: detail(skill), failed: false, onEdit: never, platform: "windows", onReveal: never })));
  const rows = html.split('class="settings-file-location"').slice(1);
  assert.deepEqual(rows.map(row => /<code title="([^"]*)"/.exec(row)?.[1]), ["/skills/release-notes", "/skills/release-notes/SKILL.md"]);
  for (const row of rows) assert.deepEqual([...row.matchAll(/<button[^>]*title="([^"]*)"/g)].map(match => match[1]), ["Edit in the code editor", "Copy path", "Reveal in File Explorer"], row);
  assert.ok(html.includes("<dt>Folder</dt>") && html.includes("<dt>Skill file</dt>"), html);
  // A skill that ships with CodeAlta is read: its files are opened, not edited.
  const builtin = entry("codealta-plugins", "Builtin");
  assert.ok(render(builtin, detail(builtin)).includes('title="Open in the code editor"') && !render(builtin, detail(builtin)).includes('title="Edit in the code editor"'));
});

test("the row of a skill opens its folder in the code editor, as the row of a plugin does, in every language", () => {
  const skills = [entry("release-notes", "UserAlta"), entry("codealta-plugins", "Builtin"), { ...entry("odd", "ProjectAlta"), folder: null }];
  const rows = (change: { locale?: typeof locales[number]; edit?: boolean; disabled?: boolean } = {}) => {
    const locale = change.locale ?? "en";
    return renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
      createElement(SkillRows, { skills, empty: "No skills were found.", selected: skills[0], disabled: change.disabled ?? false, onSelect: never, onToggle: never,
        onEdit: change.edit === false ? undefined : never }))).split('<div class="bp6-card').slice(1);
  };
  for (const locale of locales) {
    const [mine, shipped, odd] = rows({ locale });
    assert.ok(mine.includes(`aria-label="${translate(locale, "Edit {name}", { name: "release-notes" })}"`) && mine.includes(`title="${translate(locale, "Edit in the code editor")}"`), mine);
    assert.ok(shipped.includes(`aria-label="${translate(locale, "View the files of {name}", { name: "codealta-plugins" })}"`) && shipped.includes(`title="${translate(locale, "Open in the code editor")}"`), shipped);
    // A skill whose folder the host could not name has its switch and no button.
    assert.ok(!odd.includes("<button") && odd.includes(translate(locale, "Enable {name}", { name: "odd" })), odd);
  }
  assert.ok(rows({ edit: false }).every(row => !row.includes("<button")), "A page without an owned host opens no editor.");
  assert.ok(rows()[0].includes('aria-current="true"') && !rows()[1].includes("aria-current"));
  const empty = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(SkillRows, { skills: [], empty: "No skill matches the filter.", selected: undefined, disabled: false, onSelect: never, onToggle: never })));
  assert.ok(empty.includes("No skill matches the filter."), empty);
});

test("a skill of the user or of a project is removed with a red button, in its row and in its details; any other skill is not", () => {
  assert.deepEqual(["UserAlta", "ProjectAlta", "UserCommon", "ProjectCommon", "UserClaude", "ProjectClaude", "UserCopilot", "ProjectCopilot", "Plugin", "Builtin"].filter(skillRemovable),
    ["UserAlta", "ProjectAlta", "UserCommon", "ProjectCommon"]);
  const skills = [entry("release-notes", "UserAlta"), entry("house", "ProjectCommon"), entry("codealta-plugins", "Builtin"), entry("copilot-skill", "UserCopilot"), entry("pack", "Plugin")];
  for (const locale of locales) {
    const rows = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
      createElement(SkillRows, { skills, empty: "No skills were found.", selected: undefined, disabled: false, onSelect: never, onToggle: never, onEdit: never, onDelete: never })))
      .split('<div class="bp6-card').slice(1);
    for (const [index, name] of [[0, "release-notes"], [1, "house"]] as const) {
      assert.ok(rows[index].includes("bp6-intent-danger") && rows[index].includes(`aria-label="${translate(locale, "Remove {name}", { name })}"`), rows[index]);
    }
    for (const index of [2, 3, 4]) assert.ok(!rows[index].includes("bp6-intent-danger"), rows[index]);
    // The details have the same button, with its label.
    const mine = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
      createElement(SkillDetail, { skill: skills[0], detail: detail(skills[0]), failed: false, onEdit: never, onDelete: never })));
    assert.match(mine, new RegExp(`<button[^>]*bp6-intent-danger[^>]*>.*?>${translate(locale, "Remove")}<`), mine);
    const shipped = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } },
      createElement(SkillDetail, { skill: skills[2], detail: detail(skills[2]), failed: false, onEdit: never, onDelete: never })));
    assert.ok(!shipped.includes("bp6-intent-danger"), shipped);
  }
  assert.ok(!render(skills[0], detail(skills[0])).includes("bp6-intent-danger"), "A page that removes nothing has no red button.");
});

test("a skill has no button while its details are read, when its folder has no id, and where no editor opens", () => {
  const skill = entry("release-notes", "UserAlta");
  const button = translate("en", "Edit {name}", { name: "release-notes" });
  assert.ok(render(skill, detail(skill)).includes(button));
  assert.ok(!render(skill, undefined).includes(button), "The details are not read yet.");
  assert.ok(!render(skill, detail(skill, { folder: null })).includes(button), "The host did not name the folder.");
  assert.ok(!render(skill, detail(skill, { skillRootPath: null })).includes(button));
  assert.ok(!render(skill, detail(skill), { edit: false }).includes(button), "A page without an owned host opens no editor.");
});

test("the repository's disablement is explained and the skill cannot be switched on here", () => {
  const skill = { ...entry("release-notes", "UserAlta"), enabled: false, enabledProject: false, disabledByRepository: true };
  assert.match(render(skill, detail(skill, { modelVisible: false })), /Disabled by repository/);
  const row = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(SkillRows, { skills: [skill], empty: "No skills were found.", selected: skill, disabled: false, onSelect: never, onToggle: never })));
  assert.match(row, /Disabled by repository/);
  assert.match(row, /<input(?=[^>]*disabled="")(?=[^>]*aria-label="Enable release-notes")/);
});

test("a skill from an inherited root is previewable but has no edit or remove action", () => {
  const skill = { ...entry("repo-skill", "ProjectAlta"), scope: "Inherited", folder: null };
  const row = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(SkillRows, { skills: [skill], empty: "No skills were found.", selected: skill, disabled: false,
      onSelect: never, onToggle: never, onEdit: never, onDelete: never })));
  assert.match(row, /Inherited/);
  assert.match(row, /<input(?=[^>]*disabled="")(?=[^>]*aria-label="Enable repo-skill")/);
  assert.doesNotMatch(row, /Edit repo-skill|Remove repo-skill/);
  assert.match(render(skill, detail(skill, { folder: null })), /Inherited/);
});

test("invalid or missing names cannot write name-based enablement, but keep their selection and removal", () => {
  for (const name of ["", " ", "Not A Slug", "../skill", "-skill", "skill-", "two--dashes", "a".repeat(65), "name:tool", "bad_name"])
    assert.equal(skillToggleable(name), false, name);
  for (const name of ["valid-name", "UPPERCASE", "écrire", "计划", "١-٢", " spaced ", "a".repeat(64)])
    assert.equal(skillToggleable(name), true, name);
  const skills = [
    { ...entry("", "ProjectAlta"), id: "first-file", title: "Broken first", valid: false, folder: null },
    { ...entry("", "ProjectAlta"), id: "second-file", title: "Broken second", valid: false, folder: null },
  ];
  const rows = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(SkillRows, { skills, empty: "No skills were found.", selected: skills[1], disabled: false, onSelect: never, onToggle: never, onDelete: never })))
    .split('<div class="bp6-card').slice(1);
  assert.equal(rows.length, 2);
  assert.ok(!rows[0].includes("aria-current") && rows[1].includes('aria-current="true"'));
  for (const [index, title] of ["Broken first", "Broken second"].entries()) {
    assert.match(rows[index], /<input[^>]*disabled=""/);
    assert.ok(rows[index].includes(`aria-label="Enable ${title}"`));
    assert.ok(rows[index].includes(`aria-label="Remove ${title}"`));
  }
});

test("a skill of the user shows its spaces beside its switch; a skill of a project follows its project and shows none", () => {
  const spaces = readSpaces([{ id: "default", name: "Default", description: null, icon: null, color: null, isDefault: true, projectIds: [], file: null, agentPrompt: null, disabledTools: [], ownTiers: false, ownAdaptive: false, identityEmail: null, identityParts: [] },
    { id: "work", name: "Work", description: null, icon: "briefcase", color: null, isDefault: false, projectIds: [], file: null, agentPrompt: null, disabledTools: [], ownTiers: false, ownAdaptive: false, identityEmail: null, identityParts: [] }]);
  const assignments = readAssignments({ status: "ok", providers: [], mcpServers: [], plugins: [], skills: [{ key: "terraform", spaces: ["work"] }], prompts: [] });
  const html = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(SkillRows, { skills: [entry("terraform", "UserAlta"), entry("notes", "UserCommon"), entry("local", "ProjectAlta")], empty: "No skills were found.",
      selected: undefined, disabled: false, onSelect: never, onToggle: never, spaceScope: { spaces, assignments, assign: never } })));
  assert.match(html, /aria-label="Spaces of terraform"/);
  assert.match(html, /class="space-scope-name">Only: Work</);
  assert.match(html, /aria-label="Spaces of notes"[\s\S]*All spaces/);
  assert.doesNotMatch(html, /Spaces of local/);
  // With the default space alone there is nothing to say.
  const alone = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(SkillRows, { skills: [entry("terraform", "UserAlta")], empty: "No skills were found.", selected: undefined, disabled: false, onSelect: never, onToggle: never, spaceScope: null })));
  assert.doesNotMatch(alone, /space-scope/);
});

// The text of a translation as static markup writes it.
const text = (...args: Parameters<typeof translate>) => translate(...args).replace(/&/g, "&amp;").replace(/'/g, "&#x27;").replace(/"/g, "&quot;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
const mcpEntry = (server: string, name: string, change: Partial<SkillsMcpEntry> = {}): SkillsMcpEntry => ({ server, name, description: "What it is for.",
  uri: `skill://${server}/${name}/SKILL.md`, enabled: true, inheritedServer: false, disabledByRepository: null, namedLikeLocal: false, approval: "not_approved", dynamic: false, fileCount: 2, totalBytes: 3072,
  files: [{ path: "SKILL.md", size: 1024 }, { path: "scripts/run.ps1", size: 2048 }],
  frontmatter: [{ name: "name", value: name, ignored: false }, { name: "description", value: "What it is for.", ignored: false },
    { name: "license", value: "MIT", ignored: false }, { name: "allowed-tools", value: "Bash Read", ignored: true }], ...change });
const inLocale = (locale: typeof locales[number], element: Parameters<typeof renderToStaticMarkup>[0]) =>
  renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: never } }, element));

test("the skills of the MCP servers are listed by server, each with the logo of its server, its mark and its switch, in every language", () => {
  const servers = [
    { server: "billing", listedAt: "2026-10-23T10:00:00Z", problems: [], skills: [mcpEntry("billing", "refunds"), mcpEntry("billing", "release-notes", { namedLikeLocal: true })] },
    { server: "docs", listedAt: "2026-10-23T10:00:00Z", problems: ["The frontmatter of skill://docs/broken/SKILL.md has no name."], skills: [mcpEntry("docs", "search", { enabled: false, disabledByRepository: "shop" })] }];
  for (const locale of locales) {
    const html = inLocale(locale, createElement(McpSkillRows, { servers, selected: mcpSkillKey(servers[0].skills[1]), disabled: false, onSelect: never, onToggle: never }));
    assert.deepEqual([...html.matchAll(/<h3 class="settings-editor-group">([^<]*)<\/h3>/g)].map(match => match[1]),
      ["billing", "docs"].map(server => text(locale, "From the MCP server {server}", { server })), html);
    assert.ok(html.includes(`aria-label="${text(locale, "Skills from MCP servers")}"`), html);
    assert.ok(html.includes("The frontmatter of skill://docs/broken/SKILL.md has no name."), html);
    const rows = html.split('data-mcp-skill="').slice(1);
    assert.deepEqual(rows.map(row => row.slice(0, row.indexOf('"'))), ["mcp:billing:skill://billing/refunds/SKILL.md", "mcp:billing:skill://billing/release-notes/SKILL.md",
      "mcp:docs:skill://docs/search/SKILL.md"]);
    for (const [index, [server, name]] of [["billing", "refunds"], ["billing", "release-notes"], ["docs", "search"]].entries()) {
      // The heading names the server: a row has its logo, which says so, and no tag that would say it again.
      assert.ok(rows[index].includes(`title="${text(locale, "Skill published by the MCP server {server}", { server })}" data-skill-layout="mcp"`), rows[index]);
      assert.ok(!rows[index].slice(0, rows[index].indexOf("</label>")).includes(text(locale, "MCP · {server}", { server })), rows[index]);
      assert.ok(rows[index].includes(`aria-label="${text(locale, "Enable {name} from {server}", { name, server })}"`), rows[index]);
      // Nothing of a skill of a server is edited or removed here.
      assert.ok(!rows[index].includes("<button"), rows[index]);
    }
    assert.deepEqual(rows.map(row => /<input[^>]*disabled=""/.test(row)), [false, false, true]);
    assert.ok(rows[2].includes(text(locale, "Disabled by {repo}", { repo: "shop" })));
    assert.deepEqual(rows.map(row => row.includes(text(locale, "Named like a local skill"))), [false, true, false]);
    assert.deepEqual(rows.map(row => row.includes('aria-current="true"')), [false, true, false]);
    assert.deepEqual(rows.map(row => /<input[^>]*checked=""/.test(row.slice(0, row.indexOf("</label>")))), [true, true, false]);
  }
  assert.equal(inLocale("en", createElement(McpSkillRows, { servers: [], selected: null, disabled: false, onSelect: never, onToggle: never })), "", "No server, no list.");
  const disabled = inLocale("en", createElement(McpSkillRows, { servers, selected: null, disabled: true, onSelect: never, onToggle: never }));
  assert.equal([...disabled.matchAll(/<input[^>]*disabled=""/g)].length, 3, "a write in progress disables the switches");
});

test("the details of a skill of an MCP server say its fields, allowed-tools ignored, its files and its approval, in every language", () => {
  for (const locale of locales) {
    for (const approval of ["approved", "not_approved", "changed", "once_only"]) {
      const html = inLocale(locale, createElement(McpSkillDetail, { skill: mcpEntry("billing", "refunds", { approval }), onForget: never, readContent: never }));
      assert.ok(html.includes(`data-mcp-approval="${approval}">${text(locale, mcpApprovalLabels[approval])}<`), html);
      // An approval is forgotten only where there is one.
      assert.equal(html.includes(`>${text(locale, "Forget approval")}<`), approval === "approved" || approval === "changed", `${locale} ${approval}`);
    }
    const html = inLocale(locale, createElement(McpSkillDetail, { skill: mcpEntry("billing", "refunds"), readContent: never }));
    assert.ok(html.includes(`aria-label="${text(locale, "Details for {name}", { name: "refunds" })}"`) && html.includes(text(locale, "MCP · {server}", { server: "billing" })), html);
    assert.ok(html.includes(`>${text(locale, "Show content")}<`), html);
    const fields = [...html.matchAll(/<div data-mcp-field="([^"]*)"><dt>[^<]*<\/dt><dd>([\s\S]*?)<\/dd><\/div>/g)].map(match => [match[1], match[2].includes(text(locale, "Ignored"))]);
    assert.deepEqual(fields, [["license", false], ["allowed-tools", true]], "name and description are said above; only allowed-tools is ignored");
    assert.ok(html.includes(text(locale, "{count} files, {size}", { count: 2, size: formatFileSize(3072, locale) })), html);
    const single = inLocale(locale, createElement(McpSkillDetail, { skill: mcpEntry("billing", "one", { fileCount: 1, totalBytes: 1024, files: [{ path: "SKILL.md", size: 1024 }] }) }));
    assert.ok(single.includes(text(locale, "1 file, {size}", { size: formatFileSize(1024, locale) })), single);
    assert.ok(html.includes(`data-mcp-file="scripts/run.ps1"><code>scripts/run.ps1</code> <span class="bp6-text-muted">${formatFileSize(2048, locale)}</span>`), html);
    // A skill its server generates has no files to list.
    const dynamic = inLocale(locale, createElement(McpSkillDetail, { skill: mcpEntry("docs", "search", { dynamic: true, approval: "once_only", fileCount: 0, totalBytes: 0, files: [] }) }));
    assert.ok(dynamic.includes(text(locale, "Generated by its server")) && !dynamic.includes(`<dt>${text(locale, "Files")}</dt>`), dynamic);
  }
  // Without a host to read from or to write to, the details have no button.
  assert.ok(!inLocale("en", createElement(McpSkillDetail, { skill: mcpEntry("billing", "refunds", { approval: "approved" }) })).includes("<button"));
});

test("a skill reached through a symbolic link says it is linked, and is neither edited nor removed through its link", () => {
  for (const locale of locales) {
    const skill = entry("shared", "UserAlta");
    const html = render(skill, detail(skill, { linked: true, folder: null }), { locale });
    assert.ok(html.includes(`>${translate(locale, "Linked")}<`), html);
    assert.ok(!html.includes(`>${translate(locale, "Edit")}<`), html);
    assert.ok(!render(skill, detail(skill), { locale }).includes(`>${translate(locale, "Linked")}<`));
  }
});

// The skills of a project with every layout, in the order a host lists them.
const estate = [
  { ...entry("release-notes", "UserAlta"), recentUses: 7 },
  entry("triage", "ProjectAlta"),
  { ...entry("house", "ProjectCommon"), enabled: false },
  { ...entry("commit", "ProjectClaude"), disableModelInvocation: true, modelVisible: false, recentUses: 3 },
  entry("review", "UserClaude"),
  entry("summary", "UserCopilot"),
  { ...entry("deploy", "ProjectFolder"), origin: "tools/skills" },
  { ...entry("shared", "SpaceFolder"), scope: "User" },
  { ...entry("jira-triage", "Plugin"), origin: "jira" },
  entry("pack", "Plugin"),
  entry("artifact-page", "Builtin"),
];
const cards = (html: string) => html.split('<div class="bp6-card').slice(1);
const cueOf = (row: string) => /<span class="skill-row-cue"[^>]*>([^<]*)<\/span>/.exec(row)?.[1] ?? null;
const logoOf = (row: string) => { const match = /<span class="settings-editor-logo skill-row-logo" role="img" aria-label="([^"]*)" title="([^"]*)" data-skill-layout="([^"]*)">(.*?)<\/span><span class="settings-editor-name">/.exec(row);
  return match && { label: match[1], title: match[2], layout: match[3], brand: /data-brand="([^"]*)"/.exec(match[4])?.[1] ?? null }; };

test("the row of a skill has the icon of the folder it is read from, whose tooltip names that folder, and says whose it is, in every language", () => {
  const expected: [string, string, string | null, Parameters<typeof translate>[1], Record<string, string> | undefined, string][] = [
    ["release-notes", "alta", null, "Skill of the user, read from {path}", { path: "~/.alta/skills" }, "User"],
    ["triage", "alta", null, "Skill of the project, read from {path}", { path: ".alta/skills" }, "Project"],
    ["house", "agents", null, "Skill of the project, read from {path}", { path: ".agents/skills" }, "Project"],
    ["commit", "claude", "claudecode", "Skill of the project, read from {path}", { path: ".claude/skills" }, "Project"],
    ["review", "claude", "claudecode", "Skill of the user, read from {path}", { path: "~/.claude/skills" }, "User"],
    ["summary", "copilot", "githubcopilot", "Skill of the user, read from {path}", { path: "~/.copilot/skills" }, "User"],
    ["deploy", "folder", null, "Skill of an added folder: {path}", { path: "tools/skills" }, "Project"],
    ["shared", "folder", null, "Skill of an added folder", undefined, "Space"],
    ["jira-triage", "plugin", null, "Skill of the plugin {name}", { name: "jira" }, "jira"],
    ["pack", "plugin", null, "Skill of a plugin", undefined, "Plugin"],
    ["artifact-page", "builtin", null, "Skill that ships with CodeAlta", undefined, "Built-in"]];
  for (const locale of locales) {
    const rows = cards(inLocale(locale, createElement(SkillRows, { skills: estate, empty: "No skills were found.", selected: undefined, disabled: false, onSelect: never, onToggle: never })));
    assert.equal(rows.length, estate.length);
    for (const [index, [name, layout, brand, key, parameters, cue]] of expected.entries()) {
      const title = text(locale, key, parameters);
      assert.deepEqual(logoOf(rows[index]), { label: title, title, layout, brand }, `${locale} ${name}`);
      // A plugin is named as the host names it; every other skill says whose it is, in the language of the window.
      assert.equal(cueOf(rows[index]), name === "jira-triage" ? "jira" : text(locale, cue as Parameters<typeof translate>[1]), `${locale} ${name}`);
      assert.ok(rows[index].includes(`<strong>${name}</strong>`) && !rows[index].includes("<button"), rows[index]);
    }
    // The marks of a row: how often its skill was loaded, and that the model does not load it by itself.
    assert.deepEqual(rows.map(row => /<span class="skill-row-uses"[^>]*>([^<]*)</.exec(row)?.[1] ?? null), ["7×", null, null, "3×", null, null, null, null, null, null, null]);
    assert.ok(rows[0].includes(`title="${text(locale, "Times loaded in the last 28 days in this space: {count}", { count: 7 })}"`), rows[0]);
    assert.deepEqual(rows.map(row => row.includes('data-skill-mark="manual"')), [false, false, false, true, false, false, false, false, false, false, false]);
    assert.ok(rows[3].includes(`title="${text(locale, "The model does not load this skill by itself: call it with /{name}.", { name: "commit" })}"`) && rows[3].includes(`>${text(locale, "Manual only")}<`), rows[3]);
  }
});

test("the list in groups has a heading per origin, in the order of the page, with its icon and how many of its skills are enabled", () => {
  const grouped = (change: Partial<Parameters<typeof SkillRows>[0]> = {}, locale: typeof locales[number] = "en") =>
    inLocale(locale, createElement(SkillRows, { skills: estate, empty: "No skills were found.", selected: undefined, disabled: false, onSelect: never, onToggle: never, grouped: true, ...change }));
  const headings = (html: string) => [...html.matchAll(/<div data-row-key="([^"]*)" data-skill-group="([^"]*)" class="skill-group-heading"([^>]*)>(.*?)<h3 class="settings-editor-group">([^<]*)<\/h3><span class="skill-group-count" title="([^"]*)">([^<]*)<\/span><\/div>/g)]
    .map(match => ({ key: match[1], group: match[2], attributes: match[3], brand: /data-brand="([^"]*)"/.exec(match[4])?.[1] ?? null, button: match[4].includes("<button"), title: match[5], countTitle: match[6], count: match[7] }));
  for (const locale of locales) {
    const html = grouped({}, locale);
    assert.deepEqual(headings(html).map(heading => [heading.group, heading.title, heading.count, heading.brand]), [
      ["#group:project", text(locale, "Project"), "2/3", null], ["#group:user", text(locale, "User"), "2/2", null], ["#group:claude", "Claude Code", "2/2", "claudecode"],
      ["#group:copilot", "GitHub Copilot", "1/1", "githubcopilot"], ["#group:plugin", text(locale, "Plugins"), "2/2", null], ["#group:builtin", text(locale, "Built-in"), "1/1", null]]);
    assert.equal(headings(html)[0].countTitle, text(locale, "{enabled} of {total} enabled", { enabled: 2, total: 3 }));
    // The rows follow their heading, and say whose their skill is only when the heading does not.
    const rows = cards(html);
    assert.deepEqual(rows.map(row => /<strong>([^<]*)<\/strong>/.exec(row)?.[1]), ["triage", "house", "deploy", "release-notes", "shared", "commit", "review", "summary", "jira-triage", "pack", "artifact-page"]);
    assert.deepEqual(rows.map(cueOf), [null, null, null, null, text(locale, "Space"), text(locale, "Project"), text(locale, "User"), text(locale, "User"), "jira", null, null]);
  }
  // A heading does not fold unless the page folds it: then it has a button that says what it does, and its rows go.
  assert.ok(headings(grouped()).every(heading => !heading.button && !heading.attributes.includes("data-collapsible")));
  for (const locale of locales) {
    const folded = grouped({ collapsed: new Set(["project", "claude"]), onCollapse: never }, locale);
    assert.deepEqual(cards(folded).map(row => /<strong>([^<]*)<\/strong>/.exec(row)?.[1]), ["release-notes", "shared", "summary", "jira-triage", "pack", "artifact-page"]);
    assert.deepEqual(headings(folded).map(heading => [heading.count, heading.attributes.includes('data-collapsed="true"'), heading.button]),
      [["2/3", true, true], ["2/2", false, true], ["2/2", true, true], ["1/1", false, true], ["2/2", false, true], ["1/1", false, true]], "a folded group still counts its skills");
    assert.ok(folded.includes(`aria-expanded="false" aria-label="${text(locale, "Expand {name}", { name: translate(locale, "Project") })}"`), folded);
    assert.ok(folded.includes(`aria-expanded="true" aria-label="${text(locale, "Collapse {name}", { name: translate(locale, "User") })}"`), folded);
  }
  // An inherited skill says so under the heading of the project; a list without a skill has no heading.
  const inherited = grouped({ skills: [{ ...entry("repo-skill", "ProjectAlta"), scope: "Inherited" }] });
  assert.equal(cueOf(cards(inherited)[0]), "Inherited");
  const empty = grouped({ skills: [], empty: "No skill matches the filter." });
  assert.ok(empty.includes("No skill matches the filter.") && !empty.includes("skill-group-heading"), empty);
});

test("the overview counts the skills by origin and by state, leaves out an origin that has none, and marks what filters the list", () => {
  const stats = { total: 14, enabled: 12, disabled: 2, manual: 1, issues: 0, used: 2, origins: { project: 3, user: 2, claude: 2, copilot: 0, plugin: 2, builtin: 1, mcp: 4 } };
  const overview = (change: Partial<Parameters<typeof SkillOverview>[0]> = {}, locale: typeof locales[number] = "en") => inLocale(locale, createElement(SkillOverview,
    { stats, origin: "all", status: "all", arrangement: "grouped", onOrigin: never, onStatus: never, onArrangement: never, ...change }));
  const chips = (html: string, group: string) => [...html.matchAll(new RegExp(`<button type="button" class="skill-chip" data-skill-${group}="([^"]*)" aria-pressed="([^"]*)"(?: title="([^"]*)")?>(.*?)</button>`, "g"))]
    .map(match => ({ value: match[1], pressed: match[2] === "true", title: match[3] ?? null, brand: /data-brand="([^"]*)"/.exec(match[4])?.[1] ?? null,
      label: /<span>([^<]*)<\/span><span class="skill-chip-count">(\d+)<\/span>$/.exec(match[4])?.slice(1) ?? null }));
  for (const locale of locales) {
    const html = overview({}, locale);
    assert.ok(html.includes(`role="group" aria-label="${text(locale, "Where skills come from")}"`) && html.includes(`role="group" aria-label="${text(locale, "State of the skills")}"`), html);
    assert.deepEqual(chips(html, "origin").map(chip => [chip.value, ...chip.label!, chip.pressed, chip.brand]), [
      ["all", text(locale, "All"), "14", true, null], ["project", text(locale, "Project"), "3", false, null], ["user", text(locale, "User"), "2", false, null],
      ["claude", "Claude Code", "2", false, "claudecode"], ["plugin", text(locale, "Plugins"), "2", false, null], ["builtin", text(locale, "Built-in"), "1", false, null], ["mcp", "MCP", "4", false, null]]);
    // Enabled and disabled are always counted; the other states only when a skill is in them.
    assert.deepEqual(chips(html, "status").map(chip => [chip.value, ...chip.label!, chip.pressed]), [
      ["enabled", text(locale, "Enabled"), "12", false], ["disabled", text(locale, "Disabled"), "2", false], ["manual", text(locale, "Manual only"), "1", false]]);
    assert.equal(chips(html, "status")[2].title, text(locale, "Skills the model does not load by itself: they are called with /name."));
    assert.deepEqual(chips(html, "arrangement").map(chip => [chip.value, ...chip.label!, chip.pressed, chip.title]),
      [["used", text(locale, "Used recently"), "2", false, text(locale, "Skills loaded in the last 28 days in this space. Lists the most used first.")]]);
  }
  // What filters the list is pressed; an origin or a state the list is filtered by stays, with no skill too.
  const filtered = overview({ origin: "copilot", status: "issues", arrangement: "used" });
  assert.deepEqual(chips(filtered, "origin").filter(chip => chip.pressed).map(chip => [chip.value, ...chip.label!, chip.brand]), [["copilot", "GitHub Copilot", "0", "githubcopilot"]]);
  assert.deepEqual(chips(filtered, "status").filter(chip => chip.pressed).map(chip => [chip.value, ...chip.label!, chip.title]), [["issues", "Needs attention", "0", "Skills that are overridden or invalid."]]);
  assert.deepEqual(chips(filtered, "arrangement").map(chip => chip.pressed), [true]);
  // No skill was used lately: nothing to count.
  assert.deepEqual(chips(overview({ stats: { ...stats, used: 0 } }), "arrangement"), []);
});

test("the details of a skill name where it comes from, how it is called and how much, in every language", () => {
  const badges = (html: string) => [.../<span class="skill-detail-badges">(.*?)<\/span><\/header>/.exec(html)![1].matchAll(/<span[^>]*class="bp6-tag[^"]*"[^>]*>.*?<span[^>]*class="bp6-text-overflow-ellipsis bp6-fill"[^>]*>([^<]*)<\/span><\/span>/g)].map(match => match[1]);
  const logo = (html: string) => { const match = /<span class="skill-detail-logo" role="img" aria-label="([^"]*)" title="([^"]*)">(.*?)<\/span><h2>/.exec(html)!;
    return [match[1], match[2], /data-brand="([^"]*)"/.exec(match[3])?.[1] ?? null]; };
  for (const locale of locales) {
    const provenance: [SkillsEntry, string, string | null][] = [
      [estate[0], `CodeAlta · ${text(locale, "User")}`, null], [estate[2], `.agents · ${text(locale, "Project")}`, null],
      [estate[3], `Claude Code · ${text(locale, "Project")}`, "claudecode"], [estate[5], `GitHub Copilot · ${text(locale, "User")}`, "githubcopilot"],
      [estate[6], `${text(locale, "Added folder")} · ${text(locale, "Project")}`, null], [estate[7], `${text(locale, "Added folder")} · ${text(locale, "Space")}`, null],
      [estate[8], `${text(locale, "Plugin")} · jira`, null], [estate[9], text(locale, "Plugin"), null], [estate[10], text(locale, "Built-in"), null],
      [{ ...entry("repo-skill", "ProjectClaude"), scope: "Inherited" }, `Claude Code · ${text(locale, "Inherited")}`, "claudecode"]];
    for (const [skill, label, brand] of provenance) {
      const html = render(skill, detail(skill), { locale });
      assert.equal(badges(html)[0], label, `${locale} ${skill.name}`);
      assert.equal(logo(html)[2], brand, `${locale} ${skill.name}`);
      assert.equal(logo(html)[0], logo(html)[1]);
    }
    assert.deepEqual(logo(render(estate[3], detail(estate[3]), { locale })).slice(0, 1), [text(locale, "Skill of the project, read from {path}", { path: ".claude/skills" })]);
    // A skill called by hand says so, and is not said to be kept from the model by mistake.
    const manual = render(estate[3], detail(estate[3], { modelVisible: false, disableModelInvocation: true }), { locale });
    assert.deepEqual(badges(manual), [`Claude Code · ${text(locale, "Project")}`, text(locale, "Enabled"), text(locale, "Manual only"), text(locale, "Used {count}×", { count: 3 })]);
    assert.ok(manual.includes(`title="${text(locale, "Times loaded in the last 28 days in this space: {count}", { count: 3 })}"`), manual);
    // A skill the model alone loads, and one that is kept from the model for another reason.
    const modelOnly = { ...entry("guard", "UserAlta"), userInvocable: false };
    assert.deepEqual(badges(render(modelOnly, detail(modelOnly, { modelVisible: false }), { locale })),
      [`CodeAlta · ${text(locale, "User")}`, text(locale, "Enabled"), text(locale, "Model only"), text(locale, "Not offered to the model")]);
    assert.ok(render(modelOnly, detail(modelOnly), { locale }).includes(`title="${text(locale, "Not offered in the / picker: the model loads it when a task matches.")}"`));
    const plain = badges(render(estate[1], detail(estate[1]), { locale }));
    assert.deepEqual(plain, [`CodeAlta · ${text(locale, "Project")}`, text(locale, "Enabled")], "a skill with nothing to say has two tags");
  }
});

test("the facts of a skill are its folder, its file and the fields of its SKILL.md that are set, in every language", () => {
  const skill = estate[3];
  const facts = (html: string) => [...html.matchAll(/<div(?: data-skill-fact="([^"]*)")?><dt>([^<]*)<\/dt><dd>(.*?)<\/dd><\/div>/g)].map(match => ({ fact: match[1] ?? null, label: match[2], value: match[3] }));
  for (const locale of locales) {
    const html = render(skill, detail(skill, { argumentHint: "[message] [--amend]", whenToUse: "When the work is ready to commit.", paths: ["src/**/*.ts", "docs/**"],
      context: "fork", agent: "Explore", model: "sonnet", tier: "complex", effort: "high", shadowedBy: "/other/commit/SKILL.md", license: "MIT", compatibility: "git", allowedTools: "Bash(git:*)" }), { locale });
    const rows = facts(html);
    assert.deepEqual(rows.map(row => row.label), ["Folder", "Skill file", "Argument hint", "When to use", "Applies to", "Execution", "Overridden by", "License", "Compatibility", "Allowed tools", "Related files"]
      .map(key => text(locale, key as Parameters<typeof translate>[1])), "in this order");
    // The folder and the file keep their rows, which the pictures of the site hide by this very shape.
    assert.ok(rows.slice(0, 2).every(row => row.fact === null && row.value.startsWith('<span class="settings-file-location"')), html);
    assert.deepEqual(rows.slice(2, 6).map(row => row.fact), ["argument-hint", "when-to-use", "paths", "execution"]);
    assert.equal(rows[2].value, "<code>[message] [--amend]</code>");
    assert.equal(rows[3].value, "When the work is ready to commit.", "a sentence is not code");
    assert.equal(rows[4].value, "<code>src/**/*.ts</code><code>docs/**</code>");
    assert.deepEqual([...rows[5].value.matchAll(/<span class="skill-detail-pair"><span class="bp6-text-muted">([^<]*)<\/span> <code>([^<]*)<\/code><\/span>/g)].map(match => [match[1], match[2]]),
      [["context", "fork"], ["agent", "Explore"], ["model", "sonnet"], ["tier", "complex"], ["effort", "high"]], "the fields of the frontmatter, by their names");
    assert.deepEqual(rows.slice(6, 10).map(row => row.value), ["<code>/other/commit/SKILL.md</code>", "<code>MIT</code>", "<code>git</code>", "<code>Bash(git:*)</code>"]);
  }
  // A field that is not set has no row; one field of the execution is enough for its row.
  assert.deepEqual(facts(render(skill, detail(skill))).map(row => row.label), ["Folder", "Skill file", "Related files"]);
  const model = facts(render(skill, detail(skill, { model: "opus" })));
  assert.deepEqual(model.map(row => row.label), ["Folder", "Skill file", "Execution", "Related files"]);
  assert.ok(model[2].value.includes("<code>opus</code>") && !model[2].value.includes("context"), model[2].value);
});

test("the skills of an MCP server are under a heading with its logo and its count, which folds them, and their details have the logo too", () => {
  const servers = [
    { server: "github", listedAt: "", problems: ["A skill has no name."], skills: [mcpEntry("github", "pull-requests"), mcpEntry("github", "issues", { enabled: false })] },
    { server: "billing", listedAt: "", problems: [], skills: [mcpEntry("billing", "refunds")] }];
  const groups = (html: string) => html.split('class="skill-group-heading"').slice(1).map(part => ({ brand: /^[^>]*>(?:<button.*?<\/button>)?<span class="skill-group-icon"><svg[^>]*data-brand="([^"]*)"/.exec(part)?.[1] ?? null,
    count: /<span class="skill-group-count"[^>]*>([^<]*)</.exec(part)?.[1], rows: part.split('data-mcp-skill="').length - 1, problem: part.includes("skill-settings-mcp-problem"),
    expanded: /aria-expanded="([^"]*)"/.exec(part)?.[1] ?? null }));
  for (const locale of locales) {
    const html = inLocale(locale, createElement(McpSkillRows, { servers, selected: null, disabled: false, onSelect: never, onToggle: never, collapsed: new Set([mcpGroupKey("billing")]), onCollapse: never }));
    assert.deepEqual(groups(html), [{ brand: "github", count: "1/2", rows: 2, problem: true, expanded: "true" }, { brand: null, count: "1/1", rows: 0, problem: false, expanded: "false" }]);
    assert.ok(html.includes(`aria-label="${text(locale, "Collapse {name}", { name: translate(locale, "From the MCP server {server}", { server: "github" }) })}"`), html);
    // Each row has the logo of its server, which says where the skill comes from.
    const title = text(locale, "Skill published by the MCP server {server}", { server: "github" });
    assert.ok(html.includes(`<span class="settings-editor-logo skill-row-logo" role="img" aria-label="${title}" title="${title}" data-skill-layout="mcp"><svg class="brand-icon" data-brand="github"`), html);
    const details = inLocale(locale, createElement(McpSkillDetail, { skill: servers[0].skills[0] }));
    assert.ok(details.includes(`<span class="skill-detail-logo" role="img" aria-label="${title}" title="${title}"><svg class="brand-icon" data-brand="github"`), details);
  }
  // A server that is not named after a product has the drawing of a server.
  const plain = inLocale("en", createElement(McpSkillDetail, { skill: servers[1].skills[0] }));
  assert.ok(/<span class="skill-detail-logo"[^>]*><svg(?![^>]*brand-icon)/.test(plain), plain);
  // A folded group whose problems are hidden still counts; a page that folds nothing has no button.
  assert.ok(!inLocale("en", createElement(McpSkillRows, { servers, selected: null, disabled: false, onSelect: never, onToggle: never })).includes("<button"));
});
