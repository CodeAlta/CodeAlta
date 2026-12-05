import assert from "node:assert/strict";
import test from "node:test";
import type { PseudonymizerModelsResponse } from "#neoastra";
import {
  canSaveProjectSecurity, defaultSecurityLanguage, makeProjectNormal, pseudonymizationOffered, pseudonymizerPluginId, pseudonymizerRuns, readProjectSecurity, saveProjectSecurity, secureProject,
  securityLines, type ProjectSecurityApi,
} from "./projectSecurity";
import { locales, translate } from "../localization";
import { noAssignments } from "../spaces/spaces";

const epoch = "11111111-1111-4111-8111-111111111111";
const models = (state = "idle", language: string | null = null): PseudonymizerModelsResponse => ({
  status: "ok", languages: [{ id: "french", model: "CamemBERT-NER", sizeMegabytes: 420, installed: false }],
  download: { state, language, percent: 0, error: null },
});

function host(fail: Partial<Record<"setting" | "secure" | "read", string>> & { ignored?: boolean;
  /** The repository of the project is pseudonymized: the project is secure whatever it says itself. */
  repository?: boolean } = {}) {
  const calls: string[] = [];
  const values = new Map<string, string>();
  const api: ProjectSecurityApi = {
    setSetting: async request => {
      calls.push(`set ${request.id} ${request.value}`);
      if (!fail.setting) values.set(`${request.projectId}/${request.id}`, request.value ?? "null");
      return { status: fail.setting ?? "ok", message: null, previous: null, value: request.value };
    },
    getSetting: async request => ({ status: fail.read ?? "ok", value: values.get(`${request.projectId}/${request.id}`) ?? null, message: null, source: null, choices: null }),
    setProjectSecure: async request => { calls.push(`secure ${request.projectId} ${request.secure}`); return { status: fail.secure ?? "ok", secure: !fail.secure && !fail.ignored && (request.secure || !!fail.repository) }; },
    models: async () => models(),
    install: async request => { calls.push(`install ${request.language}`); return request.language === "identifiers" ? models() : models("downloading", request.language); },
  };
  return { api, calls };
}

const choice = { language: "french", alwaysHide: ["Sylvie Durand"], neverHide: [] };

test("the pseudonymization of a project is offered while the plugin that does it runs: its settings are then listed", () => {
  const builtIn = { plugin: pseudonymizerPluginId, page: "plugin/builtin:pseudonymizer" };
  assert.equal(pseudonymizerRuns([]), false);
  assert.equal(pseudonymizerRuns([{ plugin: null, page: "general" }, { plugin: "statistics", page: "plugin/builtin:statistics" }]), false);
  assert.equal(pseudonymizerRuns([{ plugin: null, page: "general" }, builtIn]), true);
  // A plugin of the user or of a project with the same id is another plugin: its settings are on another page.
  assert.equal(pseudonymizerRuns([{ plugin: pseudonymizerPluginId, page: "plugin/source:pseudonymizer" }, { plugin: pseudonymizerPluginId, page: "plugin/builtin:pseudonymizer-extra" }]), false);
});

test("a plugin that lists spaces is offered in those spaces alone: elsewhere the sessions of a pseudonymized project send nothing", () => {
  const settings = [{ plugin: pseudonymizerPluginId, page: "plugin/builtin:pseudonymizer" }];
  const limited = { ...noAssignments, plugin: new Map([[pseudonymizerPluginId, ["work"]], ["statistics", ["home"]]]) };
  assert.equal(pseudonymizationOffered(settings, noAssignments, "home"), true, "a plugin that lists no space is in every space");
  assert.equal(pseudonymizationOffered(settings, limited, "work"), true);
  assert.equal(pseudonymizationOffered(settings, limited, "home"), false);
  assert.equal(pseudonymizationOffered([], limited, "work"), false, "a space does not turn the plugin on");
});

test("a project is made secure in order: its choices saved, the project secure, then its model downloaded", async () => {
  const { api, calls } = host();
  assert.deepEqual(await secureProject(api, epoch, "p1", choice), { status: "ok", downloading: true });
  assert.deepEqual(calls, [
    'set plugins.pseudonymizer.language "french"', 'set plugins.pseudonymizer.always_hide ["Sylvie Durand"]', "set plugins.pseudonymizer.never_hide []",
    "secure p1 true", "install french"]);
  assert.deepEqual(await readProjectSecurity(api, epoch, "p1"), choice, "what was saved is read back");
});

test("choices that are not saved leave the project normal: the plugin stopped meanwhile, or refuses them", async () => {
  for (const setting of ["unavailable", "invalid"]) {
    const { api, calls } = host({ setting });
    assert.deepEqual(await secureProject(api, epoch, "p1", choice), { status: "settings_failed" });
    assert.ok(!calls.some(call => call.startsWith("secure")), `${setting}: the project is not made secure`);
  }
});

test("a host that answers ok without making the project secure is a failure", async () => {
  const { api, calls } = host({ ignored: true });
  assert.deepEqual(await secureProject(api, epoch, "p1", choice), { status: "not_secured" });
  assert.ok(!calls.some(call => call.startsWith("install")), "no model is downloaded for a project that is not secure");
});

test("the choices of a secure project are not saved before they are read, nor when they cannot be", async () => {
  const shown = { language: "english", alwaysHide: [], neverHide: [] };
  assert.equal(await readProjectSecurity(host({ read: "unavailable" }).api, epoch, "p1"), null);
  assert.equal(canSaveProjectSecurity(null, shown, false), false, "what shows before the read is not what the project saved");
  assert.equal(canSaveProjectSecurity(null, shown, true), false, "not even to download a model");
  assert.equal(canSaveProjectSecurity(choice, choice, false), false);
  assert.equal(canSaveProjectSecurity(choice, choice, true), true);
  assert.equal(canSaveProjectSecurity(choice, { ...choice, alwaysHide: [] }, false), true);
});

test("identifiers only downloads nothing, and a project is made normal again by itself", async () => {
  const { api, calls } = host();
  assert.deepEqual(await saveProjectSecurity(api, epoch, "p1", { ...choice, language: "identifiers" }), { status: "ok", downloading: false });
  assert.deepEqual(await makeProjectNormal(api, epoch, "p1"), { status: "ok", downloading: false });
  assert.equal(calls.at(-1), "secure p1 false");
});

test("a sub-project whose repository is pseudonymized is not made normal by itself, and the answer says so", async () => {
  const { api, calls } = host({ repository: true });
  // The host removes the choice of the project and answers that it is still secure: no success is told.
  assert.deepEqual(await makeProjectNormal(api, epoch, "p1"), { status: "still_secured" });
  assert.deepEqual(calls, ["secure p1 false"]);
  // A host that refuses says why, as before.
  assert.deepEqual(await makeProjectNormal(host({ secure: "write_failed" }).api, epoch, "p1"), { status: "write_failed" });
  // The message of the form has its text in every language.
  const message = "This project is still pseudonymized: a project that contains it says so. Stop pseudonymizing that project to stop it here.";
  for (const locale of locales) if (locale !== "en") assert.notEqual(translate(locale, message), message, locale);
});

test("the language offered first follows the language of CodeAlta, and the lists drop empty lines and repeats", () => {
  assert.deepEqual([defaultSecurityLanguage("fr"), defaultSecurityLanguage("en"), defaultSecurityLanguage("de")], ["french", "english", "multilingual"]);
  assert.deepEqual(securityLines(" Sylvie Durand \n\nMe Martin\r\nSylvie Durand"), ["Sylvie Durand", "Me Martin"]);
});
