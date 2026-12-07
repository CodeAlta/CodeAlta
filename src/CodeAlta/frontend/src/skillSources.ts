import type { MessageKey } from "./localization";

/** The name of the place a skill comes from, by the source the host reports, as Settings and the search show it. */
export const skillSourceLabels: Record<string, MessageKey> = { ProjectAlta: "Project", ProjectCommon: "Project", ProjectClaude: "Project", ProjectCopilot: "Project",
  UserAlta: "User", UserCommon: "User", UserClaude: "User", UserCopilot: "User",
  UserFolder: "User", SpaceFolder: "Space", ProjectFolder: "Project", Plugin: "Plugin", Builtin: "Built-in",
  // Another name of a skill: the command of a type of artifact, such as `/page`.
  ArtifactType: "Type of artifact" };
