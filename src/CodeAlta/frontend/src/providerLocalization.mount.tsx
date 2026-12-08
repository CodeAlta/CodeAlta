import { useLayoutEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { CommandPermissionPanel } from "./CommandPermissionPanel";
import { PaneObservingContext } from "./hostReadsContext";
import { UserInputPanel } from "./UserInputPanel";
import { createPermissionReviewer } from "./sessionPermissions";
import { createUserInputReviewer } from "./sessionUserInput";
import { createMutationCapability } from "./sessionOperations";
import { ShellLanguageContext } from "./shellLanguage";
import type { Locale } from "./localization";

const epoch = "11111111-1111-4111-8111-111111111111";
function transport<Request, Response>() {
  const calls: { request: Request; resolve: (value: Response) => void; reject: (error: Error) => void }[] = [];
  return { calls, invoke: (request: Request) => new Promise<Response>((resolve, reject) => calls.push({ request, resolve, reject })) };
}
const permissions = transport<Parameters<Parameters<typeof createPermissionReviewer>[0]>[0], Awaited<ReturnType<Parameters<typeof createPermissionReviewer>[0]>>>();
const decisions = transport<Parameters<Parameters<typeof createPermissionReviewer>[1]>[0], Awaited<ReturnType<Parameters<typeof createPermissionReviewer>[1]>>>();
const inputs = transport<Parameters<Parameters<typeof createUserInputReviewer>[0]>[0], unknown>();
const answers = transport<Parameters<Parameters<typeof createUserInputReviewer>[1]>[0], unknown>();
const cancels = transport<Parameters<Parameters<typeof createUserInputReviewer>[2]>[0], unknown>();
const instructions: ["Steer" | "Queue" | "Draft", string][] = [];
// For each instruction, whether the card still showed the session it was written for.
const instructionsShown: boolean[] = [];
// The checks that a shown request still waits are recorded apart from the reads of the requests.
const checks = transport<Parameters<Parameters<typeof createPermissionReviewer>[0]>[0], Awaited<ReturnType<Parameters<typeof createPermissionReviewer>[0]>>>();
// The reads of the SKILL.md a request to load a skill of an MCP server asks for.
const skillReads = transport<Parameters<NonNullable<Parameters<typeof CommandPermissionPanel>[0]["showSkill"]>>[0], string | null>();
const permission = createPermissionReviewer(permissions.invoke, decisions.invoke, checks.invoke);
const input = createUserInputReviewer(inputs.invoke, answers.invoke, cancels.invoke);
const capability = createMutationCapability(epoch);
const handle = { operationId: epoch, runtimeInstanceId: epoch, attachmentGeneration: "1", sessionId: "Settings",
  runId: null, interactionId: "Streaming", attemptId: epoch };
const inputPage = { status: "ok", hostEpoch: epoch, sessionId: "Settings", hasMore: false, entries: [{ handle, providerId: "Deny", prompts: [
  { id: "choice", header: "Cancel", question: "Allow once", options: [{ label: "Settings", description: "Complete" }], allowFreeform: false },
  { id: "free", header: null, question: "Copy failed", options: [], allowFreeform: true },
] }] };
const permissionPage = { status: "ok", hostEpoch: epoch, sessionId: "Settings", hasMore: false, entries: [{ handle, providerId: "Settings",
  kind: "commandExecution", grantRoot: null,
  command: "  echo 'Allow once'\n# 日本語 <script>literal</script>  " + "x".repeat(3000), workingDirectory: "Q:\\fixture\\Settings", reason: "Deny", shortened: false, outsideSandbox: false, denialTakesFeedback: false, skill: null, browser: null, credential: null, sessionDeletion: null }] };
// A request to load a skill of an MCP server whose files can be checked: it can be allowed from now on.
const skillPage = { ...permissionPage, entries: [{ handle, providerId: "Settings", kind: "skill", command: null, workingDirectory: null, grantRoot: null, reason: null, shortened: false, outsideSandbox: false, denialTakesFeedback: false,
  skill: { server: "billing", name: "refunds", uri: "skill://acme/billing/refunds/SKILL.md", fileCount: 2, totalBytes: 2048, dynamic: false }, browser: null, credential: null, sessionDeletion: null }] };
// A request of an agent to delete archived sessions: allowed once, or denied.
const deletionPage = { ...permissionPage, entries: [{ handle, providerId: "Settings", kind: "sessionDeletion", command: null, workingDirectory: null, grantRoot: null, reason: null, shortened: false,
  outsideSandbox: false, denialTakesFeedback: false, skill: null, browser: null, credential: null,
  sessionDeletion: { count: 3, detail: "\"Old <b>work</b>\" — chat, updated 2026-11-01, 1 session below\n\"Spike\" — project \"Site\", updated 2026-10-02" } }] };
function Fixture() {
  const [locale, language] = useState<Locale>("en");
  const [sessionId, select] = useState("Settings");
  const [running, run] = useState(true);
  const [focusable, focus] = useState(false);
  const [observing, observe] = useState(true);
  useLayoutEffect(() => { Object.assign(window, { providerFixture: { language, select, run, focus, observe, epoch, handle, inputPage, permissionPage, skillPage, skillReads: skillReads.calls,
    permissions: permissions.calls, decisions: decisions.calls, inputs: inputs.calls, answers: answers.calls, cancels: cancels.calls,
    checks: checks.calls, instructions, instructionsShown, permission, input, capability, deletionPage } }); }, []);
  return <ShellLanguageContext value={{ locale, choice: locale, setLanguage: () => {} }}>
    <main className="configuration-page">
      <PaneObservingContext value={observing}><CommandPermissionPanel reviewer={permission} epoch={epoch} sessionId={sessionId} canReview={() => capability.canMutate()} running={running}
        instruct={(kind, text, shown) => { instructions.push([kind, text]); instructionsShown.push(shown); }} takeFocus={() => focusable}
        showSkill={entry => skillReads.invoke(entry)} /></PaneObservingContext>
      <UserInputPanel reviewer={input} capability={capability} epoch={epoch} sessionId={sessionId} />
    </main>
  </ShellLanguageContext>;
}
createRoot(document.getElementById("app")!).render(<Fixture />);
