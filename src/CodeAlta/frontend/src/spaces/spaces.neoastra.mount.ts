// Isolated bridge for mounting the actual main.tsx with spaces: the catalog of the project fixture, and a host
// that keeps two spaces in memory. No native bridge or user data is touched.
import type { SpaceAssignRequest, SpaceCreateRequest, SpaceIdentityCheckRequest, SpaceIdentityItem, SpaceIdentityUpdateRequest, SpaceItem, SpaceLinksItem, SpaceLinksUpdateRequest,
  SpaceShownRequest, SpacesEvent, WorkspaceMoveToSpaceRequest, WorkspaceMoveToSpaceResponse } from "#neoastra";
export * from "../projectFocus.neoastra.mount";
import { mcpServers as fixtureServers, modelCatalog as fixtureCatalog, skills as fixtureSkills, workspace as fixtureWorkspace } from "../projectFocus.neoastra.mount";
// The real editor can open an in-memory file; disk and git operations remain unavailable.
export { projectFiles, projectGit } from "../demo-api";
import { globalConfig as demoConfig } from "../demo-api";

const space = (id: string, name: string, projectIds: string[], look: Partial<SpaceItem> = {}): SpaceItem =>
  ({ id, name, description: null, icon: null, color: null, isDefault: id === "default", projectIds, file: id === "default" ? null : `/fixture/spaces/${id}.md`, agentPrompt: null, disabledTools: [], ownTiers: false, ownAdaptive: false, identityEmail: null, identityParts: [], ...look });
// The default space holds both projects of the fixture; Work has the second one.
const listed: SpaceItem[] = [space("default", "Default", ["project", "other"]), space("work", "Work",
  localStorage.getItem("settingsFixtureEmptySpace") === "true" ? [] : ["other"], { icon: "briefcase", color: "#2d72d2" }),
  // A second space without projects, for the drags from a card to another.
  ...localStorage.getItem("settingsFixtureThirdSpace") === "true" ? [space("home", "Home", [])] : []];
const moves: { request: WorkspaceMoveToSpaceRequest; resolve: (reply: WorkspaceMoveToSpaceResponse) => void }[] = [];
const fixture: { shown: string[]; assigned: SpaceAssignRequest[]; created: SpaceCreateRequest[]; tell: (event: SpacesEvent) => void; sessions: object[]; serverReads: number; providerReads: number;
  assignmentReads: number; moves: typeof moves } = { shown: [], assigned: [], created: [], tell: () => { }, sessions: [], serverReads: 0, providerReads: 0, assignmentReads: 0, moves };
Object.assign(window, { spacesFixture: fixture });
export const workspace = { ...fixtureWorkspace,
  moveSessionToSpace: (request: WorkspaceMoveToSpaceRequest) => new Promise<WorkspaceMoveToSpaceResponse>(resolve => moves.push({ request, resolve })),
};
// How many times the page of a space read the MCP servers: once when it opens, not at each render.
// One MCP server of the user, in every space: its page says so in the same words as the page of a space.
export const mcpServers = { ...fixtureServers, list: async (..._args: Parameters<typeof fixtureServers.list>) => (fixture.serverReads++, {
  status: "ok", projectId: null, globalConfigState: null, projectConfigState: null, mcpEnabled: true, policyReadError: false, omitted: 0, unsupported: [],
  servers: [{ key: "docs", scope: "Global", origin: "global", source: "mcp.json", transport: "Stdio", command: "npx", arguments: ["docs-mcp"], argumentsRedacted: false,
    workingDirectory: null, url: null, urlRedacted: false, environment: [], headers: [], enabled: true, disabledTools: [], overridesGlobal: false, shadowed: false,
    authorized: false, authorizationExpiresAt: null, tools: [], toolsListedAt: null, toolsOmitted: 0 }] }) };
const done = async () => ({ status: "ok", message: null, space: null });
// The user has no skill yet: the page of a space points to the page that adds one.
export const skills = { ...fixtureSkills, list: async () => ({ status: "ok", projectId: null, skills: [], omitted: 0 }) };

// The providers of the user: an account of Work, one of the default space, and one of every space.
const account = (key: string, name: string) => ({ key, type: "claude-code", enabled: true, displayName: name, effectiveName: name, model: null, reasoningEffort: null,
  apiUrl: null, effectiveApiUrl: null, apiKeyEnv: null, hasApiKey: false, defaults: { displayName: name, model: null, reasoningEffort: null, apiUrl: null, apiKeyEnv: null },
  icon: null, color: null, anthropicApiKey: null, permissionMode: null, configDir: null, command: null });
// The model list includes an account assigned to another space, which neither Adaptive picker may offer here.
export const modelCatalog = { ...fixtureCatalog, providers: async () => {
  const page = await fixtureCatalog.providers();
  return { ...page, providers: [...page.providers, { ...page.providers[0], id: "claude-home", name: "Claude Home" }] };
} };
void demoConfig.saveAdaptive({ expectedEpoch: "epoch", spaceId: null, adaptive: { level: "high", levels: [
  { level: "high", model: { providerKey: "fixture", modelId: "new", reasoning: ["High"] }, critics: [], choice: null, criticNames: null },
] } });
export const globalConfig = { ...demoConfig, saveAdaptive: async (request: Parameters<typeof demoConfig.saveAdaptive>[0]) => {
  const result = await demoConfig.saveAdaptive(request);
  const index = listed.findIndex(space => space.id === request.spaceId);
  if (index >= 0) listed[index] = { ...listed[index], ownAdaptive: result.adaptiveSource === "space" };
  return result;
}, providers: async () => (fixture.providerReads++, { status: "ok", revision: "revision", defaultProvider: "claude-business", startingProvider: "claude-business",
  providers: [account("claude-business", "Claude Business"), account("claude-home", "Claude Home"), account("codex", "Codex")],
  providerTypes: ["claude-code"], reasoningEfforts: [], permissionModes: [], typeDefaults: [], builtIn: [], unsupported: [] }) };

// The identity of the spaces, kept in memory: what the page saved and checked is recorded for the test.
const identityFixture: { identity: SpaceIdentityItem | null; updates: SpaceIdentityUpdateRequest[]; checks: SpaceIdentityCheckRequest[] } = { identity: null, updates: [], checks: [] };
Object.assign(window, { identityFixture });
export const spaceIdentity = {
  get: async () => ({ status: "ok", message: null, identity: identityFixture.identity, usual: { gitName: "Usual Name", gitEmail: "usual@example.com", signingKey: null,
    signingFormat: null, gitHubFolder: "C:\\Users\\me\\AppData\\Roaming\\GitHub CLI", jiraEmail: null, jiraTokenVariable: "JIRA_API_TOKEN", home: "C:\\Users\\me", platform: "windows" } }),
  update: async (request: SpaceIdentityUpdateRequest) => {
    identityFixture.updates.push(request);
    const known = identityFixture.identity ?? { git: null, gitHub: null, jira: null, cli: null };
    identityFixture.identity = { ...known, ...(request.part === "git" ? { git: request.git } : request.part === "github" ? { gitHub: request.gitHub }
      : request.part === "cli" ? { cli: request.cli } : { jira: request.jira }) };
    return { status: "ok", message: null, identity: identityFixture.identity, usual: null };
  },
  check: async (request: SpaceIdentityCheckRequest) => {
    identityFixture.checks.push(request);
    return { status: "ok", lines: [{ kind: "ok", text: request.part === "cli" ? `Checked ${request.profile?.name}` : `Commits as A. Mutel <${request.git?.email ?? "usual@example.com"}>` }] };
  },
  session: async () => ({ status: "unavailable", spaceId: null, gitAuthor: null, signing: null, signOff: false, gitHubProfile: null, jiraSite: null, jiraEmail: null, cli: [] }),
};

// Where the links of the spaces open, kept in memory, and the browsers of the computer: Chrome by default, with two
// profiles, Firefox with one, and Safari, which takes none.
const linksFixture: { links: SpaceLinksItem | null; updates: SpaceLinksUpdateRequest[] } = { links: null, updates: [] };
Object.assign(window, { linksFixture });
const linkBrowsers = [
  { id: "chrome", name: "Google Chrome", supportsProfiles: true, profiles: ["Privat", "Work"], isDefault: true },
  { id: "firefox", name: "Firefox", supportsProfiles: true, profiles: ["default-release"], isDefault: false },
  { id: "safari", name: "Safari", supportsProfiles: false, profiles: [], isDefault: false },
];
export const spaceLinks = {
  // A test can hide the profiles, as macOS does when it keeps the folders of the browsers out of reach.
  get: async () => ({ status: "ok", message: null, links: linksFixture.links,
    browsers: localStorage.getItem("linksFixtureHidden") === "true" ? linkBrowsers.map(browser => ({ ...browser, profiles: [] })) : linkBrowsers }),
  update: async (request: SpaceLinksUpdateRequest) => {
    linksFixture.updates.push(request);
    linksFixture.links = request.browser || request.profile ? { browser: request.browser, profile: request.profile } : null;
    return { status: "ok", message: null, links: linksFixture.links, browsers: [] };
  },
};

export const spaces = {
  list: async () => ({ status: "ok", spaces: listed }),
  activity: async () => ({ status: "ok", sessions: fixture.sessions, truncated: false }),
  // A space made from the window is kept with what it was asked to start from.
  create: async (request: SpaceCreateRequest) => {
    fixture.created.push(request);
    const made = space((request.name ?? "space").toLowerCase(), request.name ?? "Space", [...request.projectIds ?? []]);
    listed.push(made);
    return { status: "ok", message: null, space: made };
  },
  update: done, delete: done, reorder: done,
  assign: async (request: SpaceAssignRequest) => {
    fixture.assigned.push(request);
    for (const item of listed) {
      const index = listed.indexOf(item);
      const joins = request.join?.includes(item.id), leaves = request.leave?.includes(item.id);
      if (joins || leaves) listed[index] = { ...item, projectIds: [...item.projectIds.filter(id => id !== request.projectId), ...(joins ? [request.projectId!] : [])] };
    }
    // A move of its sessions from the default space finds one at work, which stays.
    if (request.sessionsFrom === "default") return { ...await done(), movedSessions: 2, leftSessions: [{ sessionId: "busy", title: "Busy session" }], sessionsStatus: "ok" };
    return request.sessionsFrom ? { ...await done(), movedSessions: 1, leftSessions: [], sessionsStatus: "ok" } : done();
  },
  shown: async (request: SpaceShownRequest) => { fixture.shown.push(request.id ?? ""); return done(); },
  assignments: async () => (fixture.assignmentReads++, { status: "ok", providers: [{ key: "claude-business", spaces: ["work"] }, { key: "claude-home", spaces: ["default"] }],
    mcpServers: [], plugins: [], skills: [], prompts: [] }),
  assignResource: done, setAgentPrompt: done, setDisabledTools: done,
  sessionResources: async () => ({ status: "unavailable", spaceId: null, mcpServers: [], skills: [], prompts: [], plugins: [] }),
  watch: async (_request: object, options?: { signal?: AbortSignal }) => {
    const waiting: SpacesEvent[] = [];
    let wake = () => { };
    fixture.tell = event => { waiting.push(event); wake(); };
    options?.signal?.addEventListener("abort", () => wake(), { once: true });
    return (async function* () {
      while (!options?.signal?.aborted) {
        if (waiting.length === 0) await new Promise<void>(resolve => { wake = resolve; });
        while (waiting.length > 0) yield waiting.shift()!;
      }
    })();
  },
};
