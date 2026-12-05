// The isolated bridge of the session window, with a host that says which .NET it runs on: a tool installed for the user,
// run by a preview of .NET of the account while the system has another one, from a folder with a very long path. The
// host does not answer the first time it is asked, as one that is busy when the window starts.
import { appUpdate as demoUpdate } from "./demo-api";
export * from "./selectedSessionMenu.neoastra.mount";

/** The path of the program: longer than the window is wide, without a space to break it at. */
export const longExecutable = `/Users/me/.dotnet/tools/${"a-folder-with-a-long-name/".repeat(24)}alta`;
const state = { asked: 0 };
Object.assign(window, { aboutRuntimeFixture: state });

export const appUpdate = {
  ...demoUpdate,
  runtimeStatus: async () => {
    if (state.asked++ === 0) throw new Error("the host did not answer");
    return { status: "current", version: "11.0.0", fullVersion: "11.0.0-rc.1.25451.107", minimumVersion: "11.0.0",
      directory: "/Users/me/.dotnet/shared/Microsoft.NETCore.App/11.0.0-rc.1.25451.107", dotnetRoot: "/Users/me/.dotnet", executable: longExecutable };
  },
};
