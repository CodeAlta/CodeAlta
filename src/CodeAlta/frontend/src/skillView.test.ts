import assert from "node:assert/strict";
import test from "node:test";
import type { SkillsEntry, SkillsMcpEntry, SkillsMcpServer } from "#neoastra";
import { arrangeSkills, filterMcpServers, filterSkills, groupSkills, localSkillOrigins, originSources, persistSkillArrangement, restoreSkillArrangement, skillInStatus, skillLayout,
  skillMatchesText, skillOrigin, skillOrigins, skillStats, textWidensHostFilter, type SkillFilter } from "./skillView";

const entry = (name: string, source: string, change: Partial<SkillsEntry> = {}): SkillsEntry => ({ id: `${source}-${name}`, name, title: name, description: `What ${name} is for.`, source,
  scope: source.startsWith("Project") ? "Project" : "User", enabledGlobal: true, enabledProject: true, enabled: true, valid: true, shadowed: false, trusted: true,
  folder: null, path: `/skills/${name}`, disabledByRepository: false, modelVisible: true, disableModelInvocation: false, userInvocable: true, argumentHint: null, origin: null, recentUses: 0, ...change });
const mcpEntry = (server: string, name: string, enabled = true): SkillsMcpEntry => ({ server, name, description: `What ${name} is for.`, uri: `skill://${server}/${name}/SKILL.md`, enabled,
  inheritedServer: false, disabledByRepository: null, namedLikeLocal: false, approval: "not_approved", dynamic: false, fileCount: 1, totalBytes: 10, files: [], frontmatter: [] });
const all = (change: Partial<SkillFilter> = {}): SkillFilter => ({ text: "", origin: "all", status: "all", ...change });
const names = (skills: readonly SkillsEntry[]) => skills.map(skill => skill.name);

// The skills of a project with every layout: in the order a host lists them, which is not the order of the page.
const skills = [
  entry("release-notes", "UserAlta", { recentUses: 7 }),
  entry("Zeta", "Builtin"),
  entry("triage", "ProjectAlta"),
  entry("commit", "ProjectClaude", { disableModelInvocation: true, recentUses: 3 }),
  entry("house", "ProjectCommon", { enabled: false }),
  entry("review", "UserClaude", { shadowed: true }),
  entry("summary", "UserCopilot"),
  entry("deploy", "ProjectFolder", { origin: "tools/skills" }),
  entry("shared", "SpaceFolder"),
  entry("jira", "Plugin", { origin: "atlassian", valid: false }),
];

test("every source of the host has one origin, and each origin names its sources to the host", () => {
  const sources = ["ProjectAlta", "ProjectCommon", "ProjectFolder", "UserAlta", "UserCommon", "UserFolder", "SpaceFolder", "ProjectClaude", "UserClaude", "ProjectCopilot", "UserCopilot", "Plugin", "Builtin"];
  assert.deepEqual(sources.map(skillOrigin), ["project", "project", "project", "user", "user", "user", "user", "claude", "claude", "copilot", "copilot", "plugin", "builtin"]);
  // The sources of the origins are the sources of the host, each once: a filter by origin loses none of them.
  assert.deepEqual(localSkillOrigins.flatMap(origin => originSources(origin)).sort(), [...sources].sort());
  for (const origin of localSkillOrigins) for (const source of originSources(origin)) assert.equal(skillOrigin(source), origin, source);
  assert.equal(skillOrigin("SomethingNew"), "plugin", "a source the page does not know is listed with the plugins, as its tag says");
  assert.deepEqual(skillOrigins, [...localSkillOrigins, "mcp"], "the MCP servers come last");
});

test("the layout of a source says whose folder it is, with the folder CodeAlta reads for it", () => {
  assert.deepEqual(["ProjectAlta", "UserAlta", "ProjectCommon", "UserCommon", "ProjectClaude", "UserClaude", "ProjectCopilot", "UserCopilot"].map(source => skillLayout(source)), [
    { layout: "alta", path: ".alta/skills" }, { layout: "alta", path: "~/.alta/skills" }, { layout: "agents", path: ".agents/skills" }, { layout: "agents", path: "~/.agents/skills" },
    { layout: "claude", path: ".claude/skills" }, { layout: "claude", path: "~/.claude/skills" }, { layout: "copilot", path: ".github/skills" }, { layout: "copilot", path: "~/.copilot/skills" }]);
  // A folder the user added is anywhere, and so are those of a plugin and of CodeAlta itself.
  for (const source of ["ProjectFolder", "SpaceFolder", "UserFolder"]) assert.deepEqual(skillLayout(source), { layout: "folder", path: null });
  assert.deepEqual(skillLayout("Builtin"), { layout: "builtin", path: null });
  assert.deepEqual(skillLayout("Plugin"), { layout: "plugin", path: null });
  assert.deepEqual(skillLayout("SomethingNew"), { layout: "plugin", path: null });
});

test("a skill is in a state as the host decides it for the bulk switches", () => {
  const states = ["all", "enabled", "disabled", "manual", "issues"] as const;
  const inStates = (skill: SkillsEntry) => states.filter(state => skillInStatus(skill, state));
  assert.deepEqual(inStates(entry("a", "UserAlta")), ["all", "enabled"]);
  assert.deepEqual(inStates(entry("a", "UserAlta", { enabled: false })), ["all", "disabled"]);
  assert.deepEqual(inStates(entry("a", "UserAlta", { disableModelInvocation: true })), ["all", "enabled", "manual"]);
  assert.deepEqual(inStates(entry("a", "UserAlta", { shadowed: true })), ["all", "enabled", "issues"]);
  assert.deepEqual(inStates(entry("a", "UserAlta", { valid: false, enabled: false })), ["all", "disabled", "issues"]);
  // A skill the model alone loads is not one that is wrong.
  assert.equal(skillInStatus(entry("a", "UserAlta", { userInvocable: false }), "issues"), false);
});

test("the filter keeps the skills of an origin, in a state, that have the text, in the order of the host", () => {
  assert.deepEqual(names(filterSkills(skills, all())), names(skills));
  assert.deepEqual(names(filterSkills(skills, all({ origin: "project" }))), ["triage", "house", "deploy"]);
  assert.deepEqual(names(filterSkills(skills, all({ origin: "user" }))), ["release-notes", "shared"]);
  assert.deepEqual(names(filterSkills(skills, all({ origin: "claude" }))), ["commit", "review"]);
  assert.deepEqual(names(filterSkills(skills, all({ origin: "copilot" }))), ["summary"]);
  assert.deepEqual(names(filterSkills(skills, all({ origin: "plugin" }))), ["jira"]);
  assert.deepEqual(names(filterSkills(skills, all({ origin: "builtin" }))), ["Zeta"]);
  assert.deepEqual(filterSkills(skills, all({ origin: "mcp" })), [], "a skill of a server is not a local one");
  assert.deepEqual(names(filterSkills(skills, all({ status: "disabled" }))), ["house"]);
  assert.deepEqual(names(filterSkills(skills, all({ status: "manual" }))), ["commit"]);
  assert.deepEqual(names(filterSkills(skills, all({ status: "issues" }))), ["review", "jira"]);
  assert.deepEqual(names(filterSkills(skills, all({ origin: "claude", status: "issues" }))), ["review"]);
  assert.deepEqual(names(filterSkills(skills, all({ origin: "claude", status: "issues", text: "commit" }))), []);
  // The text is found in the name, the title and the description, whatever its case and the blanks around it.
  assert.deepEqual(names(filterSkills(skills, all({ text: "  RELEASE " }))), ["release-notes"]);
  assert.deepEqual(names(filterSkills([entry("a", "UserAlta", { title: "Weekly digest" }), entry("b", "UserAlta", { description: "Writes the digest." })], all({ text: "digest" }))), ["a", "b"]);
});

test("a text finds a skill by where it comes from too, which the host would not: the bulk switches then name the skills", () => {
  // By the plugin or the folder the host names, and by the source.
  assert.deepEqual(names(filterSkills(skills, all({ text: "atlassian" }))), ["jira"]);
  assert.deepEqual(names(filterSkills(skills, all({ text: "tools/skills" }))), ["deploy"]);
  assert.deepEqual(names(filterSkills(skills, all({ text: "claude" }))), ["commit", "review"]);
  assert.deepEqual(names(filterSkills(skills, all({ text: "copilot" }))), ["summary"]);
  assert.equal(skillMatchesText(skills[0], ""), true);
  for (const [text, widens] of [["", false], ["release", false], ["what", false], ["atlassian", true], ["claude", true]] as const)
    assert.equal(textWidensHostFilter(filterSkills(skills, all({ text })), text), widens, text);
  // A text found in the name of one skill and in the origin of another widens what the host would find.
  const mixed = [entry("claude-notes", "UserAlta"), entry("commit", "UserClaude")];
  assert.equal(textWidensHostFilter(filterSkills(mixed, all({ text: "claude" })), "claude"), true);
  assert.equal(textWidensHostFilter([mixed[0]], "claude"), false);
});

test("the skills of the MCP servers are filtered by text and by enabled or not, and listed with every origin or alone", () => {
  const servers: SkillsMcpServer[] = [
    { server: "billing", listedAt: "", problems: [], skills: [mcpEntry("billing", "refunds"), mcpEntry("billing", "invoices", false)] },
    { server: "docs", listedAt: "", problems: ["A skill has no name."], skills: [] }];
  const shown = (filter: SkillFilter) => filterMcpServers(servers, filter).map(server => [server.server, server.skills.map(skill => skill.name)]);
  assert.deepEqual(shown(all()), [["billing", ["refunds", "invoices"]], ["docs", []]], "a server that only has problems is shown when nothing is filtered");
  assert.deepEqual(shown(all({ origin: "mcp" })), [["billing", ["refunds", "invoices"]], ["docs", []]]);
  assert.deepEqual(shown(all({ text: "refund" })), [["billing", ["refunds"]]]);
  assert.deepEqual(shown(all({ text: "BILLING" })), [["billing", ["refunds", "invoices"]]], "the name of the server finds its skills");
  assert.deepEqual(shown(all({ status: "enabled" })), [["billing", ["refunds"]]]);
  assert.deepEqual(shown(all({ status: "disabled" })), [["billing", ["invoices"]]]);
  // A skill of a server is enabled or not, and nothing else; a local origin lists none.
  for (const status of ["manual", "issues"] as const) assert.deepEqual(shown(all({ status })), []);
  for (const origin of localSkillOrigins) assert.deepEqual(shown(all({ origin })), [], origin);
  assert.equal(filterMcpServers(servers, all())[0], servers[0], "a server nothing filters is the one of the host");
});

test("the overview counts every skill listed, by origin and by state, with those of the MCP servers", () => {
  const stats = skillStats(skills, [mcpEntry("billing", "refunds"), mcpEntry("billing", "invoices", false)]);
  assert.deepEqual(stats, { total: 12, enabled: 10, disabled: 2, manual: 1, issues: 2, used: 2,
    origins: { project: 3, user: 2, claude: 2, copilot: 1, plugin: 1, builtin: 1, mcp: 2 } });
  assert.equal(Object.values(stats.origins).reduce((sum, count) => sum + count, 0), stats.total, "every skill has one origin");
  assert.deepEqual(skillStats([]), { total: 0, enabled: 0, disabled: 0, manual: 0, issues: 0, used: 0, origins: { project: 0, user: 0, claude: 0, copilot: 0, plugin: 0, builtin: 0, mcp: 0 } });
});

test("the list is in groups by origin in the order of the page, by name, or the most used first", () => {
  const groups = groupSkills(skills);
  assert.deepEqual(groups.map(group => [group.origin, names(group.skills), group.enabled]), [
    ["project", ["triage", "house", "deploy"], 2], ["user", ["release-notes", "shared"], 2], ["claude", ["commit", "review"], 2], ["copilot", ["summary"], 1],
    ["plugin", ["jira"], 1], ["builtin", ["Zeta"], 1]]);
  assert.deepEqual(groupSkills(skills.filter(skill => skill.source === "Builtin")).map(group => group.origin), ["builtin"], "an origin without a skill has no group");
  assert.deepEqual(groupSkills([]), []);
  // The order of the list is the order of its groups: the first row is the first skill selected.
  assert.deepEqual(names(arrangeSkills(skills, "grouped")), groups.flatMap(group => names(group.skills)));
  assert.deepEqual(names(arrangeSkills(skills, "name")), ["commit", "deploy", "house", "jira", "release-notes", "review", "shared", "summary", "triage", "Zeta"], "whatever the case");
  assert.deepEqual(names(arrangeSkills(skills, "used")).slice(0, 4), ["release-notes", "commit", "deploy", "house"], "the most used first, then by name");
  // A skill is sorted by the title its row shows, and numbers in their order.
  assert.deepEqual(names(arrangeSkills([entry("b", "UserAlta", { title: "Step 10" }), entry("a", "UserAlta", { title: "Step 2" }), entry("c", "UserAlta", { title: "" })], "name")), ["c", "a", "b"]);
  assert.deepEqual(names(skills)[0], "release-notes", "the list of the host is left as it is");
});

test("how the list is arranged is kept for the next time, and a window that keeps nothing arranges it in groups", () => {
  for (const arrangement of ["grouped", "name", "used"] as const) {
    let stored = "";
    persistSkillArrangement(value => { stored = value; }, arrangement);
    assert.equal(restoreSkillArrangement(() => stored), arrangement);
  }
  assert.equal(restoreSkillArrangement(() => null), "grouped");
  assert.equal(restoreSkillArrangement(() => "something else"), "grouped");
  assert.equal(restoreSkillArrangement(() => { throw new Error("no storage"); }), "grouped");
  assert.doesNotThrow(() => persistSkillArrangement(() => { throw new Error("no storage"); }, "name"));
});
