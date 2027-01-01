// The isolated bridge of the session window, with a host that says what it runs on: a tool installed for the user, run by a
// preview of .NET of the account, from a folder with a very long path. The host does not answer the first time it is
// asked, as one that is busy.
import { boot as baseBoot, appUpdate as baseUpdate } from "./selectedSessionMenu.neoastra.mount";
export * from "./selectedSessionMenu.neoastra.mount";

/** The path of the program: longer than the window is wide, without a space to break it at. */
export const longExecutable = `~/.dotnet/tools/${"a-folder-with-a-long-name/".repeat(24)}alta`;
const facts = [{ label: "CodeAlta", value: "5.5.0" }, { label: ".NET runtime", value: ".NET 11.0.0-rc.1.25451.107" }, { label: ".NET installation", value: "~/.dotnet" }, { label: "Executable", value: longExecutable }];
const state = { asked: 0, runtimeChecks: 0, release: () => {} };
export const appUpdate = { ...baseUpdate, runtimeStatus: async () => {
  if (++state.runtimeChecks === 1) throw new Error("unavailable at startup");
  return baseUpdate.runtimeStatus();
} };
Object.assign(window, { aboutRuntimeFixture: state });

export const boot = {
  ...baseBoot,
  status: async () => ({ ...await baseBoot.status(), version: "5.5.0" }),
  systemInfo: async () => {
    const request = ++state.asked;
    if (request === 1 || request === 3) {
      await new Promise<void>(resolve => { state.release = resolve; });
      if (request === 3) throw new Error("refresh failed");
      return { status: "ok", facts: [{ label: "GPU", value: "obsolete" }] };
    }
    return { status: "ok", facts: [...facts, { label: "Drawing variables", value: "hidden\ntext" }] };
  },
};
