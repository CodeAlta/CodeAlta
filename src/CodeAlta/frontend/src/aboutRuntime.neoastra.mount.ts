// The isolated bridge of the session window, with a host that says which .NET it runs on: a tool installed for the user,
// run by the .NET of the account while the system has another one.
import { appUpdate as demoUpdate } from "./demo-api";
export * from "./selectedSessionMenu.neoastra.mount";

export const appUpdate = {
  ...demoUpdate,
  runtimeStatus: async () => ({ status: "current", version: "11.0.2", minimumVersion: "11.0.0", directory: "/Users/me/.dotnet/shared/Microsoft.NETCore.App/11.0.2",
    dotnetRoot: "/Users/me/.dotnet", executable: "/Users/me/.dotnet/tools/alta" }),
};
