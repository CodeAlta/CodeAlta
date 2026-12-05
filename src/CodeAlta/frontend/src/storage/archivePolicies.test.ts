import assert from "node:assert/strict";
import test from "node:test";
import { translate } from "../localization";
import { archivePolicyChanges, archivePolicyText, automationTarget, draftArchivePolicy, labelTarget, policyNumber, readArchivePolicies, undoArchivePolicyChange,
  type ArchivePoliciesApi, type ArchivePolicy } from "./archivePolicies";

const t = (key: Parameters<typeof translate>[1], parameters?: Readonly<Record<string, string | number>>) => translate("en", key, parameters);
const policy = (values: Partial<ArchivePolicy>): ArchivePolicy => ({ scope: "Global", index: -1, labels: [], automations: [], olderThanDays: null, keepLast: null, applied: true, ...values });

test("a policy reads as the names of what it archives, then when", () => {
  const names = new Map([["audit", "Audit"]]);
  assert.equal(archivePolicyText(policy({ labels: ["audit", "pr-review"], olderThanDays: 7 }), names, t), "Audit, pr-review · after 7 days");
  assert.equal(archivePolicyText(policy({ automations: ["Nightly review"], keepLast: 10 }), names, t), "Nightly review · keeps the last 10");
  assert.equal(archivePolicyText(policy({ labels: ["audit"], automations: ["Nightly review"], olderThanDays: 1, keepLast: 5 }), names, t), "Audit, Nightly review · after 1 day · keeps the last 5");
  assert.equal(archivePolicyText(policy({ labels: ["audit"], olderThanDays: 7 }), names, (key, parameters) => translate("fr", key, parameters)), "Audit · après 7 jours");
});

test("the row that adds a policy gives one only for a label or an automation and whole numbers in their bounds", () => {
  assert.deepEqual([policyNumber("", 10), policyNumber(" 7 ", 10), policyNumber("0", 10), policyNumber("11", 10), policyNumber("1.5", 10), policyNumber("-1", 10), policyNumber("1e1", 10)],
    [undefined, 7, null, null, null, null, null]);
  assert.deepEqual(draftArchivePolicy(labelTarget("audit"), "7", "", "Global"), policy({ labels: ["audit"], olderThanDays: 7 }));
  assert.deepEqual(draftArchivePolicy(automationTarget("Nightly: review"), "", "10", "Project"), policy({ scope: "Project", automations: ["Nightly: review"], keepLast: 10 }));
  assert.equal(draftArchivePolicy("", "7", "", "Global"), null, "no session named");
  assert.equal(draftArchivePolicy(labelTarget("audit"), "", "", "Global"), null, "no time given");
  assert.equal(draftArchivePolicy(labelTarget("audit"), "3651", "", "Global"), null);
  assert.equal(draftArchivePolicy(labelTarget("audit"), "7", "10001", "Global"), null, "one number that is not one refuses the policy, not the number alone");
});

test("a change of the policies says what was added and what was removed, and leaves out what is no policy", () => {
  const audit = { labels: ["audit"], automations: [], olderThanDays: 7, keepLast: null, applied: true };
  const nightly = { labels: [], automations: ["Nightly review"], olderThanDays: null, keepLast: 10 };
  assert.deepEqual(readArchivePolicies([audit, nightly, "text", { labels: "audit" }, { labels: [], automations: [], olderThanDays: "7" }, null]),
    [policy({ labels: ["audit"], olderThanDays: 7 }), policy({ automations: ["Nightly review"], keepLast: 10 })]);
  assert.deepEqual(readArchivePolicies("[]"), []);
  assert.deepEqual(archivePolicyChanges([audit], [audit, nightly]), { added: [policy({ automations: ["Nightly review"], keepLast: 10 })], removed: [] });
  assert.deepEqual(archivePolicyChanges([audit, nightly], [nightly]), { added: [], removed: [policy({ labels: ["audit"], olderThanDays: 7 })] });
  assert.deepEqual(archivePolicyChanges([audit, audit], [audit]).removed.length, 1, "a policy written twice counts twice");
  assert.deepEqual(archivePolicyChanges([audit], [audit]), { added: [], removed: [] });
});

test("undoing a change removes what it added from the user's file and adds again what it removed", async () => {
  const calls: string[] = [];
  let status = "ok";
  const api = {
    archivePolicies: async () => ({ status: "ok", policies: [] }),
    addArchivePolicy: async (request: { scope: string | null; projectId: string | null; policy: ArchivePolicy | null }) => { calls.push(`add ${request.scope} ${request.projectId} ${request.policy?.labels}`); return { status, policies: [] }; },
    removeArchivePolicy: async (request: { scope: string | null; projectId: string | null; policy: ArchivePolicy | null }) => { calls.push(`remove ${request.scope} ${request.projectId} ${request.policy?.labels}`); return { status, policies: [] }; },
  } as unknown as ArchivePoliciesApi;
  assert.equal(await undoArchivePolicyChange(api, "host", { added: [policy({ labels: ["audit"], olderThanDays: 7 })], removed: [policy({ labels: ["bug"], keepLast: 3 })] }), true);
  assert.deepEqual(calls, ["remove Global null audit", "add Global null bug"]);
  status = "write_failed";
  assert.equal(await undoArchivePolicyChange(api, "host", { added: [policy({ labels: ["audit"], olderThanDays: 7 })], removed: [] }), false);
  const failing = { ...api, removeArchivePolicy: async () => { throw new Error("closed"); } } as unknown as ArchivePoliciesApi;
  assert.equal(await undoArchivePolicyChange(failing, "host", { added: [policy({ labels: ["audit"], olderThanDays: 7 })], removed: [] }), false);
});
